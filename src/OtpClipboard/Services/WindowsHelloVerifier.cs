using System.Runtime.InteropServices;
using Windows.Foundation;
using Windows.Security.Credentials.UI;

namespace OtpClipboard.Services;

public enum UnlockOutcome
{
    Verified,
    Canceled,
    Unavailable,
    Failed,
}

public interface IUnlockVerifier
{
    Task<UnlockOutcome> RequestUnlockAsync(IntPtr parentWindow, string promptMessage);
}

/// <summary>
/// Prompts for Windows Hello biometric/PIN verification via WinRT <see cref="UserConsentVerifier"/>,
/// parenting the dialog to the visible popup window when possible.
/// </summary>
public sealed class WindowsHelloVerifier : IUnlockVerifier
{
    private static readonly Guid IAsyncOperationConsentResultIid = new("FD596FFD-2318-55F1-9DBE-D21DF43764A5");

    [ComImport]
    [Guid("39E050C3-4E74-441A-8DC0-B81104DF949C")]
    [InterfaceType(ComInterfaceType.InterfaceIsIInspectable)]
    private interface IUserConsentVerifierInterop
    {
        [PreserveSig]
        int RequestVerificationForWindowAsync(
            IntPtr appWindow,
            IntPtr messageHString,
            ref Guid riid,
            out IntPtr asyncOperation);
    }

    public async Task<UnlockOutcome> RequestUnlockAsync(IntPtr parentWindow, string promptMessage)
    {
        try
        {
            UserConsentVerifierAvailability availability = await UserConsentVerifier.CheckAvailabilityAsync();
            if (availability != UserConsentVerifierAvailability.Available)
                return UnlockOutcome.Unavailable;

            UserConsentVerificationResult result = await RequestForWindowOrDefaultAsync(parentWindow, promptMessage);
            return result switch
            {
                UserConsentVerificationResult.Verified => UnlockOutcome.Verified,
                UserConsentVerificationResult.Canceled => UnlockOutcome.Canceled,
                UserConsentVerificationResult.DeviceNotPresent or
                UserConsentVerificationResult.NotConfiguredForUser or
                UserConsentVerificationResult.DisabledByPolicy => UnlockOutcome.Unavailable,
                _ => UnlockOutcome.Failed,
            };
        }
        catch (Exception ex)
        {
            BackgroundWork.Report("Windows Hello verification", ex);
            return UnlockOutcome.Failed;
        }
    }

    private static async Task<UserConsentVerificationResult> RequestForWindowOrDefaultAsync(
        IntPtr parentWindow,
        string promptMessage)
    {
        if (parentWindow != IntPtr.Zero)
        {
            try
            {
                var interop = UserConsentVerifier.As<IUserConsentVerifierInterop>();
                WinRT.MarshalString marshaled = WinRT.MarshalString.CreateMarshaler(promptMessage);
                try
                {
                    IntPtr hstring = WinRT.MarshalString.GetAbi(marshaled);
                    Guid riid = IAsyncOperationConsentResultIid;
                    int hr = interop.RequestVerificationForWindowAsync(parentWindow, hstring, ref riid, out IntPtr asyncOpPtr);
                    if (hr >= 0 && asyncOpPtr != IntPtr.Zero)
                    {
                        var op = WinRT.MarshalInterface<IAsyncOperation<UserConsentVerificationResult>>.FromAbi(asyncOpPtr);
                        if (op is not null)
                            return await op;
                    }
                }
                finally
                {
                    WinRT.MarshalString.DisposeMarshaler(marshaled);
                }
            }
            catch (Exception ex)
            {
                BackgroundWork.Report("Windows Hello interop fallback", ex);
            }
        }

        return await UserConsentVerifier.RequestVerificationAsync(promptMessage);
    }
}
