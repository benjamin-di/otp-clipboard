using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using Microsoft.Win32.SafeHandles;
using OtpClipboard.Core;
using OtpClipboard.Desktop;

namespace OtpClipboard.Services;

/// <summary>
/// Fast cached UIA reader and StructureChanged event watcher for Phone Link's NotificationsList.
/// All UIA operations run on MTA worker threads and never navigate, focus, or modify Phone Link.
/// </summary>
internal sealed class PhoneLinkNotificationReader : IDisposable
{
    internal const int DefaultMaxCards = 5;
    internal const int FastPollMaxCards = 3;
    internal const string NotificationsListAutomationId = "NotificationsList";
    internal const string NotificationsListScrollHostAutomationId = "NotificationsListScrollHost";
    internal const string CardClassName = "RepeaterItemUserControl";
    internal static readonly TimeSpan ReattachInterval = TimeSpan.FromSeconds(10);

    private readonly object _stateLock = new();
    private AutomationElement? _cachedList;
    private int _cachedProcessId;
    private IntPtr _cachedWindowHandle;
    private Process? _watchedProcess;
    private AutomationElement? _subscribedElement;
    private StructureChangedEventHandler? _structureHandler;
    private Action<long>? _onStructureChanged;
    private Action? _onAttached;
    private Timer? _reattachTimer;
    private long _watchGeneration;
    private bool _monitoring;
    private bool _attaching;
    private bool _disposed;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetPackageFamilyName(SafeProcessHandle process, ref uint length, StringBuilder family);

    internal bool IsAttached
    {
        get { lock (_stateLock) return _subscribedElement is not null; }
    }

    internal bool HasCachedHandle
    {
        get { lock (_stateLock) return _cachedList is not null; }
    }

    internal void StartWatching(Action<long> onStructureChanged, Action? onAttached = null)
    {
        ArgumentNullException.ThrowIfNull(onStructureChanged);
        long generation;
        lock (_stateLock)
        {
            if (_disposed) return;
            _monitoring = true;
            _onStructureChanged = onStructureChanged;
            _onAttached = onAttached;
            generation = ++_watchGeneration;
            _reattachTimer ??= new Timer(OnReattachTimer);
            _reattachTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        QueueAttach(generation);
    }

    internal void StopWatching()
    {
        AutomationElement? subscribed;
        StructureChangedEventHandler? handler;
        Process? watchedProcess;

        lock (_stateLock)
        {
            _monitoring = false;
            _watchGeneration++;
            _onStructureChanged = null;
            _onAttached = null;
            _reattachTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

            subscribed = _subscribedElement;
            handler = _structureHandler;
            _subscribedElement = null;
            _structureHandler = null;

            _cachedList = null;
            _cachedProcessId = 0;
            _cachedWindowHandle = IntPtr.Zero;

            watchedProcess = _watchedProcess;
            _watchedProcess = null;
        }

        DetachWatchedProcess(watchedProcess);
        RemoveHandlerInBackground(subscribed, handler);
    }

    // Runs on an MTA worker. Only queries realized top-N notification cards.
    // Never navigates Phone Link, expands a conversation, or changes window state.
    internal IReadOnlyList<string>? ReadCards(int maxCards = DefaultMaxCards)
    {
        if (maxCards <= 0) return [];
        if (IsDisposed()) return null;

        for (int attempt = 0; attempt < 2; attempt++)
        {
            var resolved = GetOrResolveNotificationsList();
            if (resolved is null)
            {
                InvalidateCacheAndReattachIfMonitoring();
                return null;
            }

            try
            {
                var cards = ReadTopCards(resolved.Value.Element, maxCards);
                EnsureSubscribedIfMonitoring(resolved.Value.Element, resolved.Value.ProcessId, resolved.Value.WindowHandle);
                return cards;
            }
            catch (Exception ex) when (IsTransientUiaException(ex))
            {
                InvalidateCacheAndReattachIfMonitoring();
            }
        }

        return null;
    }

    internal static bool ShouldInvalidateCache(int cachedPid, IntPtr cachedHwnd, int currentPid, IntPtr currentHwnd) =>
        cachedPid <= 0 || cachedHwnd == IntPtr.Zero || cachedPid != currentPid || cachedHwnd != currentHwnd;

    internal static bool IsRelevantStructureChange(StructureChangeType changeType) =>
        changeType is StructureChangeType.ChildAdded
            or StructureChangeType.ChildrenBulkAdded
            or StructureChangeType.ChildrenInvalidated
            or StructureChangeType.ChildrenReordered;

    internal static bool IsNotificationCard(ControlType? controlType, string? className, string? automationId)
    {
        if (string.Equals(className, CardClassName, StringComparison.Ordinal))
            return controlType is null || controlType == ControlType.ListItem;
        if (controlType == ControlType.ListItem &&
            !string.IsNullOrEmpty(automationId) &&
            automationId.Contains("Notification", StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    internal static string? BuildCardLabel(string? name, IEnumerable<string?>? childTexts)
    {
        if (!string.IsNullOrWhiteSpace(name))
            return name.Trim();

        if (childTexts is null) return null;
        List<string>? parts = null;
        foreach (string? text in childTexts)
        {
            if (string.IsNullOrWhiteSpace(text)) continue;
            (parts ??= []).Add(text.Trim());
        }

        return parts is null ? null : string.Join("  ", parts);
    }

    internal static IReadOnlyList<string> TakeTopCardLabels(IEnumerable<string?> labels, int maxCards = DefaultMaxCards)
    {
        if (maxCards <= 0) return [];
        var rows = new List<string>(Math.Min(maxCards, 8));
        foreach (string? label in labels)
        {
            if (string.IsNullOrWhiteSpace(label)) continue;
            rows.Add(label.Trim());
            if (rows.Count >= maxCards) break;
        }
        return rows;
    }

    private (AutomationElement Element, int ProcessId, IntPtr WindowHandle)? GetOrResolveNotificationsList()
    {
        AutomationElement? cached;
        int cachedPid;
        IntPtr cachedHwnd;
        lock (_stateLock)
        {
            if (_disposed) return null;
            cached = _cachedList;
            cachedPid = _cachedProcessId;
            cachedHwnd = _cachedWindowHandle;
        }

        if (cached is not null && IsCachedWindowValid(cachedPid, cachedHwnd))
            return (cached, cachedPid, cachedHwnd);

        var resolved = ResolveNotificationsList();
        if (resolved is null) return null;

        lock (_stateLock)
        {
            if (_disposed) return null;
            _cachedList = resolved.Value.Element;
            _cachedProcessId = resolved.Value.ProcessId;
            _cachedWindowHandle = resolved.Value.WindowHandle;
        }

        return resolved;
    }

    private static bool IsCachedWindowValid(int cachedPid, IntPtr cachedHwnd)
    {
        if (cachedPid <= 0 || cachedHwnd == IntPtr.Zero) return false;
        if (!NativeMethods.IsWindow(cachedHwnd)) return false;
        _ = NativeMethods.GetWindowThreadProcessId(cachedHwnd, out uint windowPid);
        return windowPid == (uint)cachedPid;
    }

    private static (AutomationElement Element, int ProcessId, IntPtr WindowHandle)? ResolveNotificationsList()
    {
        var listOrHostCondition = new OrCondition(
            new PropertyCondition(AutomationElement.AutomationIdProperty, NotificationsListAutomationId),
            new PropertyCondition(AutomationElement.AutomationIdProperty, NotificationsListScrollHostAutomationId));
        var listCondition = new PropertyCondition(AutomationElement.AutomationIdProperty, NotificationsListAutomationId);

        foreach (Process process in Process.GetProcessesByName("PhoneExperienceHost"))
        {
            using (process)
            {
                try
                {
                    uint size = 128;
                    var family = new StringBuilder((int)size);
                    if (GetPackageFamilyName(process.SafeHandle, ref size, family) != 0 ||
                        family.ToString() != NotificationSource.PhoneLinkPackageFamilyName)
                    {
                        continue;
                    }

                    // Process.MainWindowHandle returns 0 when Phone Link is minimized or cloaked.
                    // Enumerate all top-level windows for the process as a fallback.
                    foreach (IntPtr hwnd in EnumerateProcessWindows(process))
                    {
                        try
                        {
                            var root = AutomationElement.FromHandle(hwnd);
                            if (root.Current.ProcessId != process.Id) continue;

                            var match = root.FindFirst(TreeScope.Descendants, listOrHostCondition);
                            if (match is null) continue;

                            // Prefer the inner NotificationsList when NotificationsListScrollHost was matched first.
                            if (string.Equals(match.Current.AutomationId, NotificationsListScrollHostAutomationId, StringComparison.Ordinal))
                            {
                                var innerList = match.FindFirst(TreeScope.Descendants, listCondition);
                                if (innerList is not null)
                                    match = innerList;
                            }

                            return (match, process.Id, hwnd);
                        }
                        catch (Exception ex) when (IsTransientUiaException(ex))
                        {
                            // Try next top-level window for this process.
                        }
                    }
                }
                catch (Exception ex) when (IsTransientUiaException(ex))
                {
                    return null;
                }
            }
        }

        return null;
    }

    internal static bool IsPhoneLinkProcessRunning()
    {
        var processes = Process.GetProcessesByName("PhoneExperienceHost");
        bool any = processes.Length > 0;
        foreach (Process p in processes)
            p.Dispose();
        return any;
    }

    private static List<IntPtr> EnumerateProcessWindows(Process process)
    {
        var handles = new List<IntPtr>(2);
        IntPtr main = process.MainWindowHandle;
        if (main != IntPtr.Zero)
            handles.Add(main);

        uint targetPid = (uint)process.Id;
        NativeMethods.EnumWindows((hwnd, lParam) =>
        {
            _ = NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == targetPid && hwnd != main)
                handles.Add(hwnd);
            return true;
        }, IntPtr.Zero);

        return handles;
    }

    private static List<string> ReadTopCards(AutomationElement listElement, int maxCards)
    {
        var walkCache = CreateCardCacheRequest(TreeScope.Element | TreeScope.Children);
        var rows = new List<string>(maxCards);
        var walker = TreeWalker.ControlViewWalker;
        int maxSiblings = Math.Max(maxCards * 8, 20);
        int visited = 0;

        AutomationElement? node = walker.GetFirstChild(listElement, walkCache);
        for (; node is not null && visited < maxSiblings && rows.Count < maxCards; visited++)
        {
            if (IsNotificationCard(node.Cached.ControlType, node.Cached.ClassName, node.Cached.AutomationId))
            {
                string? label = ExtractCardLabel(node);
                if (label is not null)
                    rows.Add(label);
            }
            else
            {
                // Support grouped or wrapped notification containers without extra IPC.
                AutomationElementCollection children = node.CachedChildren;
                for (int i = 0; i < children.Count && rows.Count < maxCards; i++)
                {
                    var child = children[i];
                    if (!IsNotificationCard(child.Cached.ControlType, child.Cached.ClassName, child.Cached.AutomationId))
                        continue;

                    string? label = ExtractCardLabel(child);
                    if (label is not null)
                        rows.Add(label);
                }
            }

            if (rows.Count >= maxCards) break;
            node = walker.GetNextSibling(node, walkCache);
        }

        // Safety net only if the container has nested wrapper elements deeper than 2 levels.
        if (rows.Count == 0 && visited > 0)
        {
            var fallbackCache = new CacheRequest { AutomationElementMode = AutomationElementMode.None };
            fallbackCache.Add(AutomationElement.NameProperty);
            using (fallbackCache.Activate())
            {
                var cards = listElement.FindAll(TreeScope.Descendants, new AndCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
                    new PropertyCondition(AutomationElement.ClassNameProperty, CardClassName)));
                for (int i = 0; i < cards.Count && rows.Count < maxCards; i++)
                {
                    string? label = BuildCardLabel(cards[i].Cached.Name, null);
                    if (label is not null)
                        rows.Add(label);
                }
            }
        }

        return rows;
    }

    private static string? ExtractCardLabel(AutomationElement card)
    {
        string? direct = BuildCardLabel(card.Cached.Name, null);
        if (direct is not null) return direct;

        // Fall back to direct cached Text children (0 extra IPC when populated).
        List<string?>? childTexts = null;
        try
        {
            AutomationElementCollection children = card.CachedChildren;
            for (int i = 0; i < children.Count; i++)
            {
                var child = children[i];
                if (child.Cached.ControlType == ControlType.Text)
                    (childTexts ??= []).Add(child.Cached.Name);
            }
        }
        catch (InvalidOperationException) { }

        string? fromChildren = BuildCardLabel(null, childTexts);
        if (fromChildren is not null) return fromChildren;

        // Targeted subtree cache fetch for this single card only when direct children had no text.
        var subtreeCache = CreateCardCacheRequest(TreeScope.Element | TreeScope.Subtree, AutomationElementMode.None);
        var refreshed = card.GetUpdatedCache(subtreeCache);
        List<string?>? nestedTexts = null;
        CollectCachedTextNames(refreshed, ref nestedTexts);
        return BuildCardLabel(refreshed.Cached.Name, nestedTexts);
    }

    private static void CollectCachedTextNames(AutomationElement element, ref List<string?>? texts)
    {
        AutomationElementCollection children;
        try { children = element.CachedChildren; }
        catch (InvalidOperationException) { return; }

        for (int i = 0; i < children.Count; i++)
        {
            var child = children[i];
            if (child.Cached.ControlType == ControlType.Text)
                (texts ??= []).Add(child.Cached.Name);
            CollectCachedTextNames(child, ref texts);
        }
    }

    private static CacheRequest CreateCardCacheRequest(TreeScope scope, AutomationElementMode mode = AutomationElementMode.Full)
    {
        var cache = new CacheRequest
        {
            AutomationElementMode = mode,
            TreeScope = scope,
        };
        cache.Add(AutomationElement.AutomationIdProperty);
        cache.Add(AutomationElement.NameProperty);
        cache.Add(AutomationElement.ControlTypeProperty);
        cache.Add(AutomationElement.ClassNameProperty);
        return cache;
    }

    private void OnReattachTimer(object? state)
    {
        long generation;
        lock (_stateLock)
        {
            if (!_monitoring || _disposed || _subscribedElement is not null || _attaching)
                return;
            generation = _watchGeneration;
        }

        QueueAttach(generation);
    }

    private void QueueAttach(long generation)
    {
        lock (_stateLock)
        {
            if (!_monitoring || _disposed || generation != _watchGeneration || _attaching)
                return;
            _attaching = true;
        }

        _ = Task.Run(() => AttachWorker(generation));
    }

    private void AttachWorker(long generation)
    {
        bool attached = false;
        Action? onAttached = null;
        try
        {
            var resolved = ResolveNotificationsList();
            if (resolved is not null)
            {
                attached = TrySubscribeToElement(resolved.Value.Element, resolved.Value.ProcessId, resolved.Value.WindowHandle, generation, out onAttached);
            }
        }
        catch (Exception ex) when (IsTransientUiaException(ex))
        {
            attached = false;
        }
        catch (Exception ex)
        {
            BackgroundWork.Report("Attach Phone Link UIA watcher", ex);
        }
        finally
        {
            lock (_stateLock)
            {
                _attaching = false;
                if (_monitoring && !_disposed && generation == _watchGeneration && _subscribedElement is null)
                    _reattachTimer?.Change(ReattachInterval, ReattachInterval);
                else
                    _reattachTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
        }

        if (attached)
            onAttached?.Invoke();
    }

    private void EnsureSubscribedIfMonitoring(AutomationElement element, int pid, IntPtr hwnd)
    {
        long generation;
        lock (_stateLock)
        {
            if (!_monitoring || _disposed) return;
            if (_subscribedElement is not null && !ShouldInvalidateCache(_cachedProcessId, _cachedWindowHandle, pid, hwnd))
                return;
            generation = _watchGeneration;
        }

        if (TrySubscribeToElement(element, pid, hwnd, generation, out var onAttached))
            onAttached?.Invoke();
    }

    private bool TrySubscribeToElement(
        AutomationElement element,
        int pid,
        IntPtr hwnd,
        long generation,
        out Action? onAttached)
    {
        onAttached = null;
        StructureChangedEventHandler handler = (_, args) => OnStructureChanged(generation, args);

        try
        {
            Automation.AddStructureChangedEventHandler(element, TreeScope.Subtree, handler);
        }
        catch (Exception ex) when (IsTransientUiaException(ex))
        {
            return false;
        }

        AutomationElement? oldSubscribed = null;
        StructureChangedEventHandler? oldHandler = null;
        Process? oldProcess = null;
        Process? newProcess = TryTrackProcessExit(pid, generation);

        bool committed = false;
        lock (_stateLock)
        {
            if (_monitoring && !_disposed && generation == _watchGeneration)
            {
                oldSubscribed = _subscribedElement;
                oldHandler = _structureHandler;
                oldProcess = _watchedProcess;

                _cachedList = element;
                _cachedProcessId = pid;
                _cachedWindowHandle = hwnd;
                _subscribedElement = element;
                _structureHandler = handler;
                _watchedProcess = newProcess;
                _reattachTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                onAttached = _onAttached;
                committed = true;
            }
        }

        if (!committed)
        {
            DetachWatchedProcess(newProcess);
            RemoveHandlerQuietly(element, handler);
            return false;
        }

        DetachWatchedProcess(oldProcess);
        RemoveHandlerInBackground(oldSubscribed, oldHandler);
        return true;
    }

    private Process? TryTrackProcessExit(int pid, long generation)
    {
        try
        {
            var process = Process.GetProcessById(pid);
            process.EnableRaisingEvents = true;
            process.Exited += (_, _) => OnPhoneLinkExited(pid, generation);
            if (process.HasExited)
            {
                process.Dispose();
                return null;
            }
            return process;
        }
        catch
        {
            return null;
        }
    }

    private void OnPhoneLinkExited(int pid, long generation)
    {
        AutomationElement? subscribed = null;
        StructureChangedEventHandler? handler = null;
        Process? watchedProcess = null;

        lock (_stateLock)
        {
            if (_cachedProcessId != pid && _subscribedElement is null) return;
            if (_cachedProcessId == pid)
            {
                _cachedList = null;
                _cachedProcessId = 0;
                _cachedWindowHandle = IntPtr.Zero;
                subscribed = _subscribedElement;
                handler = _structureHandler;
                _subscribedElement = null;
                _structureHandler = null;
                watchedProcess = _watchedProcess;
                _watchedProcess = null;
            }

            if (_monitoring && !_disposed && generation == _watchGeneration && _subscribedElement is null)
                _reattachTimer?.Change(ReattachInterval, ReattachInterval);
        }

        DetachWatchedProcess(watchedProcess);
        RemoveHandlerInBackground(subscribed, handler);
    }

    private void OnStructureChanged(long generation, StructureChangedEventArgs args)
    {
        if (!IsRelevantStructureChange(args.StructureChangeType))
            return;

        Action<long>? callback;
        lock (_stateLock)
        {
            if (!_monitoring || _disposed || generation != _watchGeneration)
                return;
            callback = _onStructureChanged;
        }

        // Never call UIA synchronously inside a UIA event callback.
        callback?.Invoke(Stopwatch.GetTimestamp());
    }

    private void InvalidateCacheAndReattachIfMonitoring()
    {
        AutomationElement? subscribed;
        StructureChangedEventHandler? handler;
        Process? watchedProcess;
        bool shouldScheduleReattach;

        lock (_stateLock)
        {
            _cachedList = null;
            _cachedProcessId = 0;
            _cachedWindowHandle = IntPtr.Zero;

            subscribed = _subscribedElement;
            handler = _structureHandler;
            _subscribedElement = null;
            _structureHandler = null;

            watchedProcess = _watchedProcess;
            _watchedProcess = null;

            shouldScheduleReattach = _monitoring && !_disposed;
            if (shouldScheduleReattach)
                _reattachTimer?.Change(ReattachInterval, ReattachInterval);
        }

        DetachWatchedProcess(watchedProcess);
        RemoveHandlerInBackground(subscribed, handler);
    }

    private bool IsDisposed()
    {
        lock (_stateLock) return _disposed;
    }

    private static void DetachWatchedProcess(Process? process)
    {
        if (process is null) return;
        try { process.Dispose(); } catch { }
    }

    private static void RemoveHandlerInBackground(AutomationElement? element, StructureChangedEventHandler? handler)
    {
        if (element is null || handler is null) return;
        _ = Task.Run(() => RemoveHandlerQuietly(element, handler));
    }

    private static void RemoveHandlerQuietly(AutomationElement element, StructureChangedEventHandler handler)
    {
        try { Automation.RemoveStructureChangedEventHandler(element, handler); }
        catch { }
    }

    private static bool IsTransientUiaException(Exception ex) =>
        ex is InvalidOperationException
            or COMException
            or ElementNotAvailableException
            or Win32Exception
            or UnauthorizedAccessException
            or ArgumentException;

    public void Dispose()
    {
        Timer? timer;
        lock (_stateLock)
        {
            if (_disposed) return;
            _disposed = true;
            timer = _reattachTimer;
            _reattachTimer = null;
        }

        StopWatching();
        try { timer?.Dispose(); } catch { }
    }
}
