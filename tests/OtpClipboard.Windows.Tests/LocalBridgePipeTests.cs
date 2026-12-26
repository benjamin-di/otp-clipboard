using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using OtpClipboard.Core;
using OtpClipboard.Services;
using Xunit;

namespace OtpClipboard.Windows.Tests;

[Collection("WindowsClipboard")]
public class LocalBridgePipeTests
{
    private static string ResolveSendCliExePath()
    {
        string exe = Path.Combine(AppContext.BaseDirectory, "otp-clipboard-send.exe");
        Assert.True(File.Exists(exe), $"Expected otp-clipboard-send.exe alongside test assembly at '{exe}'.");
        return exe;
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunSendCliAsync(
        string[] args,
        string? stdinText = null,
        int timeoutMs = 5000)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ResolveSendCliExePath(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdinText is not null,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (string arg in args)
            psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start otp-clipboard-send.exe");
        if (stdinText is not null)
        {
            await using var writer = new StreamWriter(process.StandardInput.BaseStream, new UTF8Encoding(false));
            await writer.WriteAsync(stdinText);
            await writer.FlushAsync();
        }

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = process.StandardError.ReadToEndAsync();

        using var cts = new CancellationTokenSource(timeoutMs);
        await process.WaitForExitAsync(cts.Token);

        return (process.ExitCode, (await stdoutTask).Trim(), (await stderrTask).Trim());
    }

    [Fact]
    public void PipeSecurityGrantsCurrentUserReadWriteAndDeniesNetworkSid()
    {
        PipeSecurity security = LocalBridgePipeServer.CreatePipeSecurity();
        AuthorizationRuleCollection rules = security.GetAccessRules(
            includeExplicit: true,
            includeInherited: false,
            targetType: typeof(SecurityIdentifier));

        using var identity = WindowsIdentity.GetCurrent();
        SecurityIdentifier currentUser = identity.User!;
        var networkSid = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);

        bool hasUserAllow = false;
        bool hasNetworkDeny = false;

        foreach (PipeAccessRule rule in rules)
        {
            if (rule.IdentityReference.Equals(currentUser) &&
                rule.AccessControlType == AccessControlType.Allow &&
                (rule.PipeAccessRights & PipeAccessRights.ReadWrite) == PipeAccessRights.ReadWrite)
            {
                hasUserAllow = true;
            }

            if (rule.IdentityReference.Equals(networkSid) &&
                rule.AccessControlType == AccessControlType.Deny &&
                (rule.PipeAccessRights & PipeAccessRights.FullControl) == PipeAccessRights.FullControl)
            {
                hasNetworkDeny = true;
            }
        }

        Assert.True(hasUserAllow, "Expected explicit Allow ReadWrite rule for current Windows user SID.");
        Assert.True(hasNetworkDeny, "Expected explicit Deny FullControl rule for NetworkSid.");

        // Also verify the live kernel ACL on an instantiated server stream.
        string pipeName = "OtpClipboard.Test.Acl." + Guid.NewGuid().ToString("N");
        using var stream = NamedPipeServerStreamAcl.Create(
            pipeName,
            PipeDirection.InOut,
            LocalBridgePipeServer.MaxServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            0,
            0,
            security);

        PipeSecurity liveAcl = stream.GetAccessControl();
        AuthorizationRuleCollection liveRules = liveAcl.GetAccessRules(true, false, typeof(SecurityIdentifier));
        bool liveUserAllow = false;
        bool liveNetworkDeny = false;
        foreach (PipeAccessRule rule in liveRules)
        {
            if (rule.IdentityReference.Equals(currentUser) &&
                rule.AccessControlType == AccessControlType.Allow &&
                (rule.PipeAccessRights & PipeAccessRights.ReadWrite) == PipeAccessRights.ReadWrite)
            {
                liveUserAllow = true;
            }

            if (rule.IdentityReference.Equals(networkSid) &&
                rule.AccessControlType == AccessControlType.Deny &&
                (rule.PipeAccessRights & PipeAccessRights.FullControl) == PipeAccessRights.FullControl)
            {
                liveNetworkDeny = true;
            }
        }

        Assert.True(liveUserAllow, "Expected live kernel pipe ACL to allow current user ReadWrite.");
        Assert.True(liveNetworkDeny, "Expected live kernel pipe ACL to deny NetworkSid FullControl.");
    }

    [Fact]
    public async Task DisabledAllowLocalBridgePipeCreatesNoListeningPipe()
    {
        string pipeName = "OtpClipboard.Test.Disabled." + Guid.NewGuid().ToString("N");
        using var dispatcher = new BackgroundDispatcher();
        using var clipboard = new ClipboardService(dispatcher);
        using var monitor = new NotificationMonitorService(dispatcher, clipboard, pipeName);

        Assert.False(monitor.Preferences.AllowLocalBridgePipe);
        Assert.False(monitor.IsLocalBridgeRunning);

        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Assert.ThrowsAsync<TimeoutException>(() => client.ConnectAsync(200));
    }

    [Fact]
    public void NamedPipeRoundTripWithCliCoversTextCodeNoOtpPausedDuplicateOversizedAndClipboardFlags()
    {
        Exception? failure = null;

        var staThread = new Thread(() =>
        {
            try
            {
                string pipeName = "OtpClipboard.Test.RoundTrip." + Guid.NewGuid().ToString("N");
                using var dispatcher = new BackgroundDispatcher();
                SynchronizationContext.SetSynchronizationContext(dispatcher);
                using var clipboard = new ClipboardService(dispatcher);
                using var monitor = new NotificationMonitorService(dispatcher, clipboard, pipeName);
                monitor.Preferences.ShowPopup = true;

                var copiedEvents = new List<(string Code, string Source)>();
                monitor.CodeCopied += (code, source) => copiedEvents.Add((code, source));

                // Pump dispatcher while running async bridge verification on a worker task.
                Task testWork = Task.Run(async () =>
                {
                    dispatcher.Send(_ =>
                    {
                        monitor.Preferences.ConsentConfirmed = true;
                        monitor.Preferences.WatchPhone = false;
                        monitor.Preferences.AllowLocalBridgePipe = true;
                        monitor.RefreshAccess();
                    }, null);
                    Assert.True(monitor.IsLocalBridgeRunning);

                    // 1. Text mode -> OK, copies with IsAllowedInHistory=false & IsRoamable=false, source "<src> (Bridge)"
                    var r1 = await RunSendCliAsync(["--pipe", pipeName, "--source", "iPhone", "--text", "Your verification code is 482910."]);
                    Assert.True(r1.ExitCode == 0, $"r1 failed: exit={r1.ExitCode}, stdout='{r1.StdOut}', stderr='{r1.StdErr}', running={monitor.IsLocalBridgeRunning}, lastCode='{monitor.LastCopiedCode}', trigger='{monitor.LastCopyTrigger}'");
                    Assert.Equal(LocalBridgeProtocol.ResponseOk, r1.StdOut);
                    Assert.Equal("482910", monitor.LastCopiedCode);
                    Assert.Equal("Bridge", monitor.LastCopyTrigger);
                    Assert.True(clipboard.LastCopyDisallowedHistory);
                    Assert.True(clipboard.LastCopyDisallowedRoaming);

                    // 2. Same code again -> DUPLICATE (exit 0)
                    var r2 = await RunSendCliAsync(["--pipe", pipeName, "--source", "iPhone", "--text", "Your verification code is 482910."]);
                    Assert.True(r2.ExitCode == 0, $"r2 failed: exit={r2.ExitCode}, stdout='{r2.StdOut}', stderr='{r2.StdErr}'");
                    Assert.Equal(LocalBridgeProtocol.ResponseDuplicate, r2.StdOut);

                    // 3. Direct code mode -> OK (exit 0)
                    var r3 = await RunSendCliAsync(["--pipe", pipeName, "--source", "Android", "--code", "918273"]);
                    Assert.True(r3.ExitCode == 0, $"r3 failed: exit={r3.ExitCode}, stdout='{r3.StdOut}', stderr='{r3.StdErr}'");
                    Assert.Equal(LocalBridgeProtocol.ResponseOk, r3.StdOut);
                    Assert.Equal("918273", monitor.LastCopiedCode);

                    // 4. Stdin text with no OTP -> NO_OTP (exit 0)
                    var r4 = await RunSendCliAsync(["--pipe", pipeName, "--source", "iPhone"], stdinText: "Hello, dinner at seven?");
                    Assert.True(r4.ExitCode == 0, $"r4 failed: exit={r4.ExitCode}, stdout='{r4.StdOut}', stderr='{r4.StdErr}'");
                    Assert.Equal(LocalBridgeProtocol.ResponseNoOtp, r4.StdOut);

                    // 5. Paused -> PAUSED (exit 2)
                    dispatcher.Send(_ => monitor.TogglePause(), null);
                    Assert.True(monitor.IsPaused);
                    var r5 = await RunSendCliAsync(["--pipe", pipeName, "--source", "iPhone", "--code", "135791"]);
                    Assert.True(r5.ExitCode == 2, $"r5 failed: exit={r5.ExitCode}, stdout='{r5.StdOut}', stderr='{r5.StdErr}'");
                    Assert.Equal(LocalBridgeProtocol.ResponsePaused, r5.StdOut);
                    dispatcher.Send(_ => monitor.TogglePause(), null);
                    Assert.False(monitor.IsPaused);

                    // 6. Oversized raw frame (> 16 KiB) sent directly to pipe -> REJECTED
                    using (var rawClient = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
                    {
                        await rawClient.ConnectAsync(1500);
                        string prefix = "source=Raw\ntext=";
                        int padLen = LocalBridgeProtocol.MaxFrameBytes + 1 - prefix.Length;
                        byte[] oversized = Encoding.UTF8.GetBytes(prefix + new string('X', padLen));
                        Assert.Equal(LocalBridgeProtocol.MaxFrameBytes + 1, oversized.Length);
                        await rawClient.WriteAsync(oversized);

                        byte[] respBuf = new byte[64];
                        int read = await rawClient.ReadAsync(respBuf);
                        string resp = Encoding.UTF8.GetString(respBuf, 0, read).Trim();
                        Assert.Equal(LocalBridgeProtocol.ResponseRejected, resp);
                    }

                    // 7. Disabling preference stops listening pipe immediately.
                    dispatcher.Send(_ =>
                    {
                        monitor.Preferences.AllowLocalBridgePipe = false;
                        monitor.RefreshAccess();
                    }, null);
                    Assert.False(monitor.IsLocalBridgeRunning);
                    var r7 = await RunSendCliAsync(["--pipe", pipeName, "--source", "iPhone", "--code", "246810"]);
                    Assert.Equal(1, r7.ExitCode);
                });

                var deadline = DateTime.UtcNow.AddSeconds(20);
                while (!testWork.IsCompleted && DateTime.UtcNow < deadline)
                {
                    dispatcher.Drain();
                    while (Desktop.NativeMethods.PeekMessage(out var msg, IntPtr.Zero, 0, 0, Desktop.NativeMethods.PM_REMOVE))
                    {
                        Desktop.NativeMethods.TranslateMessage(ref msg);
                        Desktop.NativeMethods.DispatchMessage(ref msg);
                    }
                    Thread.Sleep(10);
                }

                dispatcher.Drain();
                Assert.True(testWork.IsCompleted, "Named pipe round-trip test timed out.");
                testWork.GetAwaiter().GetResult();

                Assert.Contains(("482910", "iPhone (Bridge)"), copiedEvents);
                Assert.Contains(("918273", "Android (Bridge)"), copiedEvents);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });

        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        Assert.True(staThread.Join(TimeSpan.FromSeconds(25)), "STA thread timed out.");
        if (failure is not null)
            throw failure;
    }
}
