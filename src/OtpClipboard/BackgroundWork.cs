using System.Diagnostics;

namespace OtpClipboard;

internal static class BackgroundWork
{
    // Event and timer callbacks cannot await. Observe both synchronous and asynchronous faults.
    internal static void Run(string operation, Func<Task> action) => _ = ObserveAsync(operation, action);

    private static async Task ObserveAsync(string operation, Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Report(operation, ex); }
    }

    // Exception messages from providers may contain clipboard or notification text.
    internal static void Report(string operation, Exception ex) =>
        Trace.TraceError("OTP Clipboard: {0} failed ({1}, 0x{2:X8}).", operation, ex.GetType().Name, ex.HResult);
}
