using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using OtpClipboard.Core;

namespace OtpClipboard.Services;

internal readonly record struct OutlookReadResult(
    IReadOnlyList<OutlookEmailMessage>? Messages,
    bool OutlookRunning);

internal interface ILocalOutlookReader : IDisposable
{
    Task<OutlookReadResult> ReadRecentInboxAsync(
        DateTimeOffset minReceivedAt,
        int maxItemsPerInbox,
        Func<string, bool>? isSeen,
        CancellationToken cancellation);
}

/// <summary>
/// Stateless, zero-dependency late-bound COM reader for an already-running Classic Outlook (OUTLOOK.EXE).
/// Never launches Outlook (requires a live rctrl_renwnd32 window in the current session),
/// uses folder.GetTable() + GetArray() for fast metadata scanning, skips GetItemFromID for seen
/// EntryIDs or subject-only OTPs, and releases every COM RCW immediately so Outlook exits cleanly.
/// </summary>
internal sealed class ClassicOutlookReader : ILocalOutlookReader
{
    private const int OlFolderInbox = 6;
    private const string OutlookWindowClass = "rctrl_renwnd32";
    internal const int DefaultMaxItemsPerInbox = 5;
    internal static readonly TimeSpan SafetyPollInterval = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan BackoffPollInterval = TimeSpan.FromSeconds(30);

    private readonly object _workerGate = new();
    private BlockingCollection<ReadRequest>? _queue;
    private Thread? _staThread;
    private bool _disposed;

    private sealed record ReadRequest(
        DateTimeOffset MinReceivedAt,
        int MaxItemsPerInbox,
        Func<string, bool>? IsSeen,
        CancellationToken Cancellation,
        TaskCompletionSource<OutlookReadResult> Completion);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("ole32.dll", CharSet = CharSet.Unicode)]
    private static extern int CLSIDFromProgID(string lpszProgID, out Guid lpclsid);

    [DllImport("oleaut32.dll")]
    private static extern int GetActiveObject(ref Guid rclsid, IntPtr pvReserved, [MarshalAs(UnmanagedType.IUnknown)] out object? ppunk);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    public Task<OutlookReadResult> ReadRecentInboxAsync(
        DateTimeOffset minReceivedAt,
        int maxItemsPerInbox,
        Func<string, bool>? isSeen,
        CancellationToken cancellation)
    {
        if (_disposed || cancellation.IsCancellationRequested)
            return Task.FromResult(new OutlookReadResult(null, OutlookRunning: false));

        if (!HasLiveClassicOutlookWindow())
            return Task.FromResult(new OutlookReadResult(null, OutlookRunning: false));

        var tcs = new TaskCompletionSource<OutlookReadResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        BlockingCollection<ReadRequest>? queue = EnsureWorkerStarted();
        if (queue is null)
            return Task.FromResult(new OutlookReadResult(null, OutlookRunning: false));

        try
        {
            if (!queue.TryAdd(new ReadRequest(minReceivedAt, Math.Max(1, maxItemsPerInbox), isSeen, cancellation, tcs)))
                return Task.FromResult(new OutlookReadResult(null, OutlookRunning: true));
        }
        catch (InvalidOperationException)
        {
            return Task.FromResult(new OutlookReadResult(null, OutlookRunning: false));
        }

        return tcs.Task;
    }

    private BlockingCollection<ReadRequest>? EnsureWorkerStarted()
    {
        lock (_workerGate)
        {
            if (_disposed) return null;
            if (_queue is not null) return _queue;

            var queue = new BlockingCollection<ReadRequest>(boundedCapacity: 4);
            var thread = new Thread(() => WorkerLoop(queue))
            {
                IsBackground = true,
                Name = "OtpClipboard.OutlookCom",
            };
            thread.SetApartmentState(ApartmentState.STA);
            _queue = queue;
            _staThread = thread;
            thread.Start();
            return queue;
        }
    }

    private static void WorkerLoop(BlockingCollection<ReadRequest> queue)
    {
        try
        {
            foreach (ReadRequest request in queue.GetConsumingEnumerable())
            {
                if (request.Cancellation.IsCancellationRequested)
                {
                    request.Completion.TrySetResult(new OutlookReadResult(null, OutlookRunning: true));
                    continue;
                }

                try
                {
                    request.Completion.TrySetResult(
                        ReadRecentInboxOnSta(request.MinReceivedAt, request.MaxItemsPerInbox, request.IsSeen, request.Cancellation));
                }
                catch (Exception ex)
                {
                    BackgroundWork.Report("Read Classic Outlook inbox", ex);
                    request.Completion.TrySetResult(new OutlookReadResult(null, OutlookRunning: HasLiveClassicOutlookWindow()));
                }
            }
        }
        catch (ObjectDisposedException)
        {
            // Expected if the queue is torn down during shutdown.
        }
        finally
        {
            try { queue.Dispose(); } catch { }
        }
    }

    private static OutlookReadResult ReadRecentInboxOnSta(
        DateTimeOffset minReceivedAt,
        int maxItemsPerInbox,
        Func<string, bool>? isSeen, CancellationToken cancellation)
    {
        if (!HasLiveClassicOutlookWindow())
            return new OutlookReadResult(null, OutlookRunning: false);

        object? app = TryAttachRunningOutlook();
        if (app is null)
            return new OutlookReadResult(null, OutlookRunning: true);

        object? session = null;
        object? stores = null;
        var results = new List<OutlookEmailMessage>(maxItemsPerInbox);
        try
        {
            session = GetProperty(app, "Session");
            if (session is null)
                return new OutlookReadResult(null, OutlookRunning: true);

            bool readAnyInbox = false;
            stores = GetProperty(session, "Stores");
            if (stores is not null && TryGetIntProperty(stores, "Count", out int storeCount) && storeCount > 0)
            {
                for (int i = 1; i <= storeCount; i++)
                {
                    if (cancellation.IsCancellationRequested) return new(null, true);
                    object? store = null;
                    object? inbox = null;
                    try
                    {
                        store = InvokeMethod(stores, "Item", i);
                        if (store is null) continue;
                        inbox = InvokeMethod(store, "GetDefaultFolder", OlFolderInbox);
                        if (inbox is null) continue;
                        ReadFolderViaTable(session, inbox, minReceivedAt, maxItemsPerInbox, isSeen, results, cancellation);
                        readAnyInbox = true;
                    }
                    catch
                    {
                        // Shared/archive/public stores may not expose a default Inbox folder.
                    }
                    finally
                    {
                        ReleaseCom(inbox);
                        ReleaseCom(store);
                    }
                }
            }

            if (!readAnyInbox && !cancellation.IsCancellationRequested)
            {
                object? defaultInbox = null;
                try
                {
                    defaultInbox = InvokeMethod(session, "GetDefaultFolder", OlFolderInbox);
                    if (defaultInbox is not null)
                    {
                        ReadFolderViaTable(session, defaultInbox, minReceivedAt, maxItemsPerInbox, isSeen, results, cancellation);
                        readAnyInbox = true;
                    }
                }
                finally
                {
                    ReleaseCom(defaultInbox);
                }
            }

            return readAnyInbox
                ? new OutlookReadResult(results, OutlookRunning: true)
                : new OutlookReadResult(null, OutlookRunning: true);
        }
        finally
        {
            ReleaseCom(stores);
            ReleaseCom(session);
            ReleaseCom(app);
        }
    }

    /// <summary>
    /// Reads top-N Inbox metadata via folder.GetTable() + table.GetArray(N) in a single COM round-trip.
    /// Outlook Table ReceivedTime values are UTC (DateTimeKind.Unspecified) and are converted accordingly.
    /// </summary>
    private static void ReadFolderViaTable(
        object session,
        object inbox,
        DateTimeOffset minReceivedAt,
        int maxItemsPerInbox,
        Func<string, bool>? isSeen,
        List<OutlookEmailMessage> results, CancellationToken cancellation)
    {
        if (cancellation.IsCancellationRequested) return;
        string? storeId = GetProperty(inbox, "StoreID") as string;
        object? table = null;
        object? columns = null;
        try
        {
            table = InvokeMethod(inbox, "GetTable");
            if (table is null) return;

            columns = GetProperty(table, "Columns");
            if (columns is null) return;

            InvokeMethod(columns, "RemoveAll");
            InvokeMethod(columns, "Add", "EntryID");
            InvokeMethod(columns, "Add", "ReceivedTime");
            InvokeMethod(columns, "Add", "MessageClass");
            InvokeMethod(columns, "Add", "Subject");

            InvokeMethod(table, "Sort", "ReceivedTime", true);
            if (cancellation.IsCancellationRequested) return;
            object? rawArray = InvokeMethod(table, "GetArray", maxItemsPerInbox);
            if (rawArray is not Array rows || rows.Rank != 2) return;

            int rowStart = rows.GetLowerBound(0);
            int rowEnd = rows.GetUpperBound(0);
            int colStart = rows.GetLowerBound(1);
            if (rows.GetLength(1) < 4) return;

            for (int r = rowStart; r <= rowEnd; r++)
            {
                if (cancellation.IsCancellationRequested) return;
                string? entryId = rows.GetValue(r, colStart) as string;
                if (string.IsNullOrWhiteSpace(entryId)) continue;

                if (rows.GetValue(r, colStart + 1) is not DateTime rawReceived) continue;
                DateTimeOffset receivedAt = ParseTableReceivedTime(rawReceived);
                if (receivedAt < minReceivedAt) break;

                string messageClass = rows.GetValue(r, colStart + 2) as string ?? string.Empty;
                if (!messageClass.StartsWith("IPM.Note", StringComparison.OrdinalIgnoreCase)) continue;

                if (isSeen?.Invoke(entryId) == true) continue;

                string subject = rows.GetValue(r, colStart + 3) as string ?? string.Empty;

                // Fast path: if the OTP is already in the subject, skip GetItemFromID completely.
                if (OtpParser.ExtractFromEmail(subject, null) is not null)
                {
                    results.Add(new OutlookEmailMessage(entryId, receivedAt, subject, string.Empty));
                    continue;
                }

                if (cancellation.IsCancellationRequested) return;
                string body = ReadMailBody(session, entryId, storeId, cancellation);
                results.Add(new OutlookEmailMessage(entryId, receivedAt, subject, body));
            }
        }
        finally
        {
            ReleaseCom(columns);
            ReleaseCom(table);
        }
    }

    private static string ReadMailBody(object session, string entryId, string? storeId, CancellationToken cancellation)
    {
        object? item = null;
        try
        {
            item = string.IsNullOrEmpty(storeId)
                ? InvokeMethod(session, "GetItemFromID", entryId)
                : InvokeMethod(session, "GetItemFromID", entryId, storeId);
            if (item is null || cancellation.IsCancellationRequested) return string.Empty;

            string body = GetProperty(item, "Body") as string ?? string.Empty;
            return body.Length > OtpParser.MaxInputLength ? body[..OtpParser.MaxInputLength] : body;
        }
        catch
        {
            return string.Empty;
        }
        finally
        {
            ReleaseCom(item);
        }
    }

    internal static DateTimeOffset ParseTableReceivedTime(DateTime rawReceived) =>
        rawReceived.Kind switch
        {
            DateTimeKind.Utc => new DateTimeOffset(rawReceived),
            DateTimeKind.Local => new DateTimeOffset(rawReceived),
            // Outlook Table.GetArray returns PR_MESSAGE_DELIVERY_TIME in UTC with Kind=Unspecified.
            _ => new DateTimeOffset(DateTime.SpecifyKind(rawReceived, DateTimeKind.Utc)),
        };

    private static object? TryAttachRunningOutlook()
    {
        try
        {
            if (CLSIDFromProgID("Outlook.Application", out Guid clsid) == 0 &&
                GetActiveObject(ref clsid, IntPtr.Zero, out object? active) == 0 &&
                active is not null)
            {
                return active;
            }
        }
        catch
        {
            // Fall through to single-instance attach while a live Outlook window is confirmed.
        }

        if (!HasLiveClassicOutlookWindow())
            return null;

        try
        {
            Type? outlookType = Type.GetTypeFromProgID("Outlook.Application");
            return outlookType is null ? null : Activator.CreateInstance(outlookType);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Verifies that OUTLOOK.EXE is running in the current Windows session AND has a live
    /// top-level Outlook window (rctrl_renwnd32), avoiding TOCTOU headless launches during shutdown.
    /// </summary>
    internal static bool HasLiveClassicOutlookWindow()
    {
        int currentSessionId;
        using (var self = Process.GetCurrentProcess())
            currentSessionId = self.SessionId;

        var outlookPids = new HashSet<uint>();
        Process[] processes = Process.GetProcessesByName("OUTLOOK");
        try
        {
            foreach (Process p in processes)
            {
                try
                {
                    if (p.SessionId == currentSessionId)
                        outlookPids.Add((uint)p.Id);
                }
                catch { }
            }
        }
        finally
        {
            foreach (Process p in processes)
                p.Dispose();
        }

        if (outlookPids.Count == 0)
            return false;

        bool foundWindow = false;
        var className = new StringBuilder(64);
        EnumWindows((hWnd, _) =>
        {
            GetWindowThreadProcessId(hWnd, out uint pid);
            if (!outlookPids.Contains(pid))
                return true;

            className.Clear();
            int len = GetClassName(hWnd, className, className.Capacity);
            if (len > 0 && string.Equals(className.ToString(), OutlookWindowClass, StringComparison.OrdinalIgnoreCase))
            {
                foundWindow = true;
                return false;
            }
            return true;
        }, IntPtr.Zero);

        return foundWindow;
    }

    private static object? GetProperty(object target, string name) =>
        target.GetType().InvokeMember(name, BindingFlags.GetProperty, null, target, null);

    private static bool TryGetIntProperty(object target, string name, out int value)
    {
        object? raw = GetProperty(target, name);
        if (raw is int i) { value = i; return true; }
        if (raw is IConvertible c)
        {
            try { value = c.ToInt32(null); return true; }
            catch { }
        }
        value = 0;
        return false;
    }

    private static object? InvokeMethod(object target, string name, params object[] args) =>
        target.GetType().InvokeMember(name, BindingFlags.InvokeMethod, null, target, args);

    private static void ReleaseCom(object? comObject)
    {
        if (comObject is not null && Marshal.IsComObject(comObject))
        {
            try { Marshal.FinalReleaseComObject(comObject); }
            catch { }
        }
    }

    public void Dispose()
    {
        BlockingCollection<ReadRequest>? queue;
        lock (_workerGate)
        {
            if (_disposed) return;
            _disposed = true;
            queue = _queue;
            _queue = null;
            _staThread = null;
        }

        if (queue is not null)
        {
            // WorkerLoop owns queue.Dispose() after GetConsumingEnumerable() exits so
            // disposing never races with a blocked consumer on the STA thread.
            try { queue.CompleteAdding(); } catch { }
        }
    }
}
