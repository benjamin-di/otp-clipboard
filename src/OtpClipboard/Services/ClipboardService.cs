using System.Diagnostics;
using Windows.ApplicationModel.DataTransfer;

namespace OtpClipboard.Services;

public readonly record struct ClipboardResult(bool Success, string? Error, string? FlushWarning);

/// <summary>
/// Privacy-first WinRT clipboard writer with retry on CLIPBRD_E_CANT_OPEN
/// and optional 60-second auto-clear (only clearing if clipboard still holds our OTP).
/// Must be called on the STA UI thread.
/// </summary>
public sealed class ClipboardService : IDisposable
{
    public static readonly TimeSpan AutoClearDelay = TimeSpan.FromSeconds(60);

    private const int Attempts = 3;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(25);

    private readonly SynchronizationContext _uiContext;
    private CancellationTokenSource? _autoClearCts;
    private bool _disposed;

    public bool LastCopyDisallowedHistory { get; private set; }
    public bool LastCopyDisallowedRoaming { get; private set; }

    public ClipboardService(SynchronizationContext uiContext)
    {
        _uiContext = uiContext ?? throw new ArgumentNullException(nameof(uiContext));
    }

    public async Task<ClipboardResult> TryCopyAsync(
        string code,
        bool autoClearAfterDelay,
        CancellationToken cancellation = default,
        Action<long>? onWritten = null)
    {
        long writtenAt = 0;
        Exception? lastFailure = null;
        for (int attempt = 0; attempt < Attempts; attempt++)
        {
            if (cancellation.IsCancellationRequested)
                return new(false, "Application is exiting.", null);

            try
            {
                var package = new DataPackage();
                package.SetText(code);
                var options = new ClipboardContentOptions
                {
                    IsAllowedInHistory = false,
                    IsRoamable = false,
                };
                if (!Clipboard.SetContentWithOptions(package, options))
                {
                    throw new InvalidOperationException("Windows rejected the clipboard content.");
                }

                LastCopyDisallowedHistory = !options.IsAllowedInHistory;
                LastCopyDisallowedRoaming = !options.IsRoamable;
                writtenAt = Stopwatch.GetTimestamp();
                lastFailure = null;
                // Transfer timer ownership only after Windows accepts the replacement.
                CancelPendingAutoClear();
                if (autoClearAfterDelay && !_disposed) ScheduleAutoClear(code);
                break;
            }
            catch (Exception ex)
            {
                lastFailure = ex;
                if (attempt < Attempts - 1)
                    await Task.Delay(RetryDelay, cancellation);
            }
        }

        if (lastFailure is not null)
            return new(false, lastFailure.Message, null);

        // The code is usable now. Let the STA paint the card before any flush retries.
        try { onWritten?.Invoke(writtenAt); }
        catch (Exception ex) { BackgroundWork.Report("Clipboard write notification", ex); }
        string? flushWarning = null;
        for (int attempt = 0; attempt < Attempts; attempt++)
        {
            try
            {
                Clipboard.Flush();
                flushWarning = null;
                break;
            }
            catch (Exception ex)
            {
                flushWarning = ex.Message;
                if (attempt < Attempts - 1)
                    await Task.Delay(RetryDelay, cancellation);
            }
        }

        return new(true, null, flushWarning);
    }

    public void CancelPendingAutoClear()
    {
        if (_autoClearCts is null) return;
        try { _autoClearCts.Cancel(); } catch { }
        _autoClearCts.Dispose();
        _autoClearCts = null;
    }

    private void ScheduleAutoClear(string expectedCode)
    {
        var cts = new CancellationTokenSource();
        _autoClearCts = cts;
        BackgroundWork.Run("Clipboard auto-clear", () => ClearAfterDelayAsync(expectedCode, cts.Token));
    }

    private async Task ClearAfterDelayAsync(string expectedCode, CancellationToken token)
    {
        await Task.Delay(AutoClearDelay, token).ConfigureAwait(false);
        _uiContext.Post(_ => BackgroundWork.Run("Clipboard auto-clear", () => TryClearIfUnchangedAsync(expectedCode, token)), null);
    }

    private async Task TryClearIfUnchangedAsync(string expectedCode, CancellationToken token)
    {
        if (_disposed || token.IsCancellationRequested) return;
        DataPackageView content = Clipboard.GetContent();
        if (!content.Contains(StandardDataFormats.Text)) return;

        string current = await content.GetTextAsync();
        if (!token.IsCancellationRequested &&
            string.Equals(current, expectedCode, StringComparison.Ordinal))
        {
            Clipboard.Clear();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelPendingAutoClear();
    }
}
