using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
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
        CancellationToken cancellation);
}

/// <summary>
/// Zero-dependency late-bound COM reader for an already-running Classic Outlook (OUTLOOK.EXE).
/// Never launches Outlook, never modifies mail items, and releases every COM RCW immediately.
/// </summary>
internal sealed class ClassicOutlookReader : ILocalOutlookReader
{
    private const int OlFolderInbox = 6;
    private const int OlMailClass = 43;
    internal const int DefaultMaxItemsPerInbox = 5;
    internal static readonly TimeSpan FastPollInterval = TimeSpan.FromSeconds(3);
    internal static readonly TimeSpan BackoffPollInterval = TimeSpan.FromSeconds(15);

    private readonly object _workerGate = new();
    private BlockingCollection<ReadRequest>? _queue;
    private Thread? _staThread;
    private bool _disposed;

    private sealed record ReadRequest(
        DateTimeOffset MinReceivedAt,
        int MaxItemsPerInbox,
        CancellationToken Cancellation,
        TaskCompletionSource<OutlookReadResult> Completion);

    [DllImport("ole32.dll", CharSet = CharSet.Unicode)]
    private static extern int CLSIDFromProgID(string lpszProgID, out Guid lpclsid);

    [DllImport("oleaut32.dll")]
    private static extern int GetActiveObject(ref Guid rclsid, IntPtr pvReserved, [MarshalAs(UnmanagedType.IUnknown)] out object? ppunk);

    public Task<OutlookReadResult> ReadRecentInboxAsync(
        DateTimeOffset minReceivedAt,
        int maxItemsPerInbox,
        CancellationToken cancellation)
    {
        if (_disposed || cancellation.IsCancellationRequested)
            return Task.FromResult(new OutlookReadResult(null, OutlookRunning: false));

        if (!IsClassicOutlookRunning())
            return Task.FromResult(new OutlookReadResult(null, OutlookRunning: false));

        var tcs = new TaskCompletionSource<OutlookReadResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        BlockingCollection<ReadRequest>? queue = EnsureWorkerStarted();
        if (queue is null)
            return Task.FromResult(new OutlookReadResult(null, OutlookRunning: false));

        try
        {
            queue.Add(new ReadRequest(minReceivedAt, Math.Max(1, maxItemsPerInbox), cancellation, tcs));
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

            var queue = new BlockingCollection<ReadRequest>(boundedCapacity: 8);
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
                    request.Completion.TrySetResult(ReadRecentInboxOnSta(request.MinReceivedAt, request.MaxItemsPerInbox));
                }
                catch (Exception ex)
                {
                    BackgroundWork.Report("Read Classic Outlook inbox", ex);
                    request.Completion.TrySetResult(new OutlookReadResult(null, OutlookRunning: IsClassicOutlookRunning()));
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

    private static OutlookReadResult ReadRecentInboxOnSta(DateTimeOffset minReceivedAt, int maxItemsPerInbox)
    {
        if (!IsClassicOutlookRunning())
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
                    object? store = null;
                    object? inbox = null;
                    try
                    {
                        store = InvokeMethod(stores, "Item", i);
                        if (store is null) continue;
                        inbox = InvokeMethod(store, "GetDefaultFolder", OlFolderInbox);
                        if (inbox is null) continue;
                        ReadFolderItems(inbox, minReceivedAt, maxItemsPerInbox, results);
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

            if (!readAnyInbox)
            {
                object? defaultInbox = null;
                try
                {
                    defaultInbox = InvokeMethod(session, "GetDefaultFolder", OlFolderInbox);
                    if (defaultInbox is not null)
                    {
                        ReadFolderItems(defaultInbox, minReceivedAt, maxItemsPerInbox, results);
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

    private static void ReadFolderItems(
        object inbox,
        DateTimeOffset minReceivedAt,
        int maxItemsPerInbox,
        List<OutlookEmailMessage> results)
    {
        object? items = null;
        try
        {
            items = GetProperty(inbox, "Items");
            if (items is null) return;
            if (!TryGetIntProperty(items, "Count", out int count) || count <= 0) return;

            InvokeMethod(items, "Sort", "[ReceivedTime]", true);
            int limit = Math.Min(count, maxItemsPerInbox);
            for (int i = 1; i <= limit; i++)
            {
                object? item = null;
                try
                {
                    item = InvokeMethod(items, "Item", i);
                    if (item is null) continue;
                    if (!TryGetIntProperty(item, "Class", out int itemClass) || itemClass != OlMailClass)
                        continue;

                    if (GetProperty(item, "ReceivedTime") is not DateTime rawReceived)
                        continue;

                    DateTime localReceived = rawReceived.Kind == DateTimeKind.Utc
                        ? rawReceived.ToLocalTime()
                        : DateTime.SpecifyKind(rawReceived, DateTimeKind.Local);
                    var receivedAt = new DateTimeOffset(localReceived);
                    if (receivedAt < minReceivedAt)
                        break;

                    string? entryId = GetProperty(item, "EntryID") as string;
                    if (string.IsNullOrWhiteSpace(entryId))
                        continue;

                    string subject = GetProperty(item, "Subject") as string ?? string.Empty;
                    string body = GetProperty(item, "Body") as string ?? string.Empty;
                    if (body.Length > OtpParser.MaxInputLength)
                        body = body[..OtpParser.MaxInputLength];

                    results.Add(new OutlookEmailMessage(entryId, receivedAt, subject, body));
                }
                catch
                {
                    // Skip unreadable/encrypted/in-transit items without aborting the scan.
                }
                finally
                {
                    ReleaseCom(item);
                }
            }
        }
        finally
        {
            ReleaseCom(items);
        }
    }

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
            // Fall through to single-instance attach while OUTLOOK.EXE is confirmed running.
        }

        // Classic Outlook is a single-instance out-of-proc COM server; if ROT lookup
        // returns MK_E_UNAVAILABLE, CoCreateInstance attaches to the already-running instance.
        if (!IsClassicOutlookRunning())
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

    internal static bool IsClassicOutlookRunning()
    {
        Process[] processes = Process.GetProcessesByName("OUTLOOK");
        try
        {
            return processes.Length > 0;
        }
        finally
        {
            foreach (Process p in processes)
                p.Dispose();
        }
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
