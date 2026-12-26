using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using OtpClipboard.Core;
using OtpClipboard.Desktop;

namespace OtpClipboard.Services;

internal readonly record struct PhoneLinkReadResult(IReadOnlyList<string>? Cards, bool PhoneLinkRunning);

/// <summary>
/// Fast cached native COM UIA3 reader and StructureChanged event watcher for Phone Link's NotificationsList.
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
    private readonly object _conditionsLock = new();
    private readonly Lazy<IUIAutomation> _uia;
    private CachedListConditions? _listConditions;
    private bool _conditionsDisposed;
    private IUIAutomationElement? _cachedList;
    private int _cachedProcessId;
    private IntPtr _cachedWindowHandle;
    private Process? _watchedProcess;
    private IUIAutomationElement? _subscribedElement;
    private IUIAutomationStructureChangedEventHandler? _structureHandler;
    private Action<long>? _onStructureChanged;
    private Action? _onAttached;
    private Timer? _reattachTimer;
    private bool _reattachScheduled;
    private long _watchGeneration;
    private bool _monitoring;
    private bool _attaching;
    private bool _disposed;

    internal PhoneLinkNotificationReader(Func<IUIAutomation>? uiaFactory = null)
    {
        _uia = new Lazy<IUIAutomation>(uiaFactory ?? Uia3.Create, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    internal sealed class CachedListConditions : IDisposable
    {
        internal IUIAutomationCondition ListCondition { get; }
        internal IUIAutomationCondition ScrollHostCondition { get; }
        internal IUIAutomationCondition ListOrHostCondition { get; }

        internal CachedListConditions(IUIAutomation uia)
        {
            IUIAutomationCondition? listCondition = null;
            IUIAutomationCondition? scrollHostCondition = null;
            IUIAutomationCondition? listOrHostCondition = null;
            try
            {
                listCondition = uia.CreatePropertyCondition(UiaPropertyIds.AutomationId, NotificationsListAutomationId);
                scrollHostCondition = uia.CreatePropertyCondition(UiaPropertyIds.AutomationId, NotificationsListScrollHostAutomationId);
                listOrHostCondition = uia.CreateOrCondition(listCondition, scrollHostCondition);

                ListCondition = listCondition;
                ScrollHostCondition = scrollHostCondition;
                ListOrHostCondition = listOrHostCondition;
            }
            catch
            {
                Uia3.Release(listOrHostCondition);
                Uia3.Release(scrollHostCondition);
                Uia3.Release(listCondition);
                throw;
            }
        }

        public void Dispose()
        {
            Uia3.Release(ListOrHostCondition);
            Uia3.Release(ScrollHostCondition);
            Uia3.Release(ListCondition);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetPackageFamilyName(SafeProcessHandle process, ref uint length, StringBuilder family);

    private sealed class StructureChangedSink(PhoneLinkNotificationReader owner, long generation)
        : IUIAutomationStructureChangedEventHandler
    {
        public void HandleStructureChangedEvent(IntPtr sender, UiaStructureChangeType changeType, IntPtr runtimeId)
            => owner.OnStructureChanged(generation, changeType);
    }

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
            _reattachScheduled = false;
        }

        QueueAttach(generation);
    }

    internal void StopWatching()
    {
        IUIAutomationElement? subscribed;
        IUIAutomationStructureChangedEventHandler? handler;
        Process? watchedProcess;

        lock (_stateLock)
        {
            _monitoring = false;
            _watchGeneration++;
            _onStructureChanged = null;
            _onAttached = null;
            _reattachTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _reattachScheduled = false;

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
    internal PhoneLinkReadResult ReadCards(int maxCards = DefaultMaxCards, CancellationToken cancellation = default)
    {
        if (maxCards <= 0) return new PhoneLinkReadResult([], PhoneLinkRunning: true);
        if (IsDisposed()) return new PhoneLinkReadResult(null, PhoneLinkRunning: false);

        bool phoneLinkRunning = false;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (cancellation.IsCancellationRequested) return new(null, false);
            var (resolved, running) = GetOrResolveNotificationsList();
            phoneLinkRunning = running;
            if (resolved is null)
            {
                InvalidateCacheAndReattachIfMonitoring();
                return new PhoneLinkReadResult(null, phoneLinkRunning);
            }

            try
            {
                if (cancellation.IsCancellationRequested) return new(null, false);
                var cards = ReadTopCards(_uia.Value, resolved.Value.Element, maxCards, cancellation);
                if (cancellation.IsCancellationRequested) return new(null, false);
                EnsureSubscribedIfMonitoring(resolved.Value.Element, resolved.Value.ProcessId, resolved.Value.WindowHandle);
                return new PhoneLinkReadResult(cards, PhoneLinkRunning: true);
            }
            catch (Exception ex) when (IsTransientUiaException(ex))
            {
                InvalidateCacheAndReattachIfMonitoring();
            }
        }

        return new PhoneLinkReadResult(null, phoneLinkRunning);
    }

    internal static bool ShouldInvalidateCache(int cachedPid, IntPtr cachedHwnd, int currentPid, IntPtr currentHwnd) =>
        cachedPid <= 0 || cachedHwnd == IntPtr.Zero || cachedPid != currentPid || cachedHwnd != currentHwnd;

    internal static bool IsRelevantStructureChange(UiaStructureChangeType changeType) =>
        changeType is UiaStructureChangeType.ChildAdded
            or UiaStructureChangeType.ChildrenBulkAdded
            or UiaStructureChangeType.ChildrenInvalidated
            or UiaStructureChangeType.ChildrenReordered;

    internal static bool IsNotificationCard(int controlTypeId, string? className, string? automationId)
    {
        if (string.Equals(className, CardClassName, StringComparison.Ordinal))
            return controlTypeId == 0 || controlTypeId == UiaControlTypeIds.ListItem;
        if (controlTypeId == UiaControlTypeIds.ListItem &&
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

    internal CachedListConditions? GetOrCreateListConditions()
    {
        lock (_conditionsLock)
        {
            if (_conditionsDisposed) return null;
            return _listConditions ??= new CachedListConditions(_uia.Value);
        }
    }

    private ((IUIAutomationElement Element, int ProcessId, IntPtr WindowHandle)? Resolved, bool PhoneLinkRunning) GetOrResolveNotificationsList()
    {
        IUIAutomationElement? cached;
        int cachedPid;
        IntPtr cachedHwnd;
        lock (_stateLock)
        {
            if (_disposed) return (null, false);
            cached = _cachedList;
            cachedPid = _cachedProcessId;
            cachedHwnd = _cachedWindowHandle;
        }

        if (cached is not null && IsCachedWindowValid(cachedPid, cachedHwnd))
            return ((cached, cachedPid, cachedHwnd), true);

        var (resolved, phoneLinkRunning) = ResolveNotificationsList();
        if (resolved is null) return (null, phoneLinkRunning);

        lock (_stateLock)
        {
            if (_disposed) return (null, false);
            _cachedList = resolved.Value.Element;
            _cachedProcessId = resolved.Value.ProcessId;
            _cachedWindowHandle = resolved.Value.WindowHandle;
        }

        return (resolved, true);
    }

    private static bool IsCachedWindowValid(int cachedPid, IntPtr cachedHwnd)
    {
        if (cachedPid <= 0 || cachedHwnd == IntPtr.Zero) return false;
        if (!NativeMethods.IsWindow(cachedHwnd)) return false;
        _ = NativeMethods.GetWindowThreadProcessId(cachedHwnd, out uint windowPid);
        return windowPid == (uint)cachedPid;
    }

    private ((IUIAutomationElement Element, int ProcessId, IntPtr WindowHandle)? Resolved, bool PhoneLinkRunning) ResolveNotificationsList()
    {
        bool phoneLinkRunning = false;
        Process[] processes = Process.GetProcessesByName("PhoneExperienceHost");
        if (processes.Length == 0)
            return (null, false);

        try
        {
            foreach (Process process in processes)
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

                    phoneLinkRunning = true;

                    // Process.MainWindowHandle returns 0 when Phone Link is minimized or cloaked.
                    // Enumerate all top-level windows for the process as a fallback.
                    var windows = EnumerateProcessWindows(process);
                    if (windows.Count == 0)
                        continue;

                    var conditions = GetOrCreateListConditions();
                    if (conditions is null)
                        return (null, phoneLinkRunning);

                    var uia = _uia.Value;
                    foreach (IntPtr hwnd in windows)
                    {
                        IUIAutomationElement? root = null;
                        try
                        {
                            root = uia.ElementFromHandle(hwnd);
                            if (root is null || root.CurrentProcessId != process.Id) continue;

                            var match = root.FindFirst(UiaTreeScope.Descendants, conditions.ListOrHostCondition);
                            if (match is null) continue;

                            // Prefer the inner NotificationsList when NotificationsListScrollHost was matched first.
                            if (string.Equals(match.CurrentAutomationId, NotificationsListScrollHostAutomationId, StringComparison.Ordinal))
                            {
                                var innerList = match.FindFirst(UiaTreeScope.Descendants, conditions.ListCondition);
                                if (innerList is not null)
                                {
                                    Uia3.Release(match);
                                    match = innerList;
                                }
                            }

                            return ((match, process.Id, hwnd), true);
                        }
                        catch (Exception ex) when (IsTransientUiaException(ex))
                        {
                            // Try next top-level window for this process.
                        }
                        finally
                        {
                            Uia3.Release(root);
                        }
                    }
                }
                catch (Exception ex) when (IsTransientUiaException(ex))
                {
                    return (null, phoneLinkRunning);
                }
            }
        }
        finally
        {
            foreach (Process process in processes)
                process.Dispose();
        }

        return (null, phoneLinkRunning);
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

    private static List<string> ReadTopCards(IUIAutomation uia, IUIAutomationElement listElement, int maxCards, CancellationToken cancellation)
    {
        IUIAutomationCacheRequest? walkCache = null;
        IUIAutomationTreeWalker? walker = null;
        IUIAutomationElement? node = null;
        var rows = new List<string>(maxCards);

        try
        {
            walkCache = CreateCardCacheRequest(uia, UiaTreeScope.Element | UiaTreeScope.Children);
            walker = uia.ControlViewWalker;
            int maxSiblings = Math.Max(maxCards * 8, 20);
            int visited = 0;

            if (cancellation.IsCancellationRequested) return rows;
            node = walker.GetFirstChildElementBuildCache(listElement, walkCache);
            for (; node is not null && visited < maxSiblings && rows.Count < maxCards; visited++)
            {
                if (IsNotificationCard(node.CachedControlType, node.CachedClassName, node.CachedAutomationId))
                {
                    string? label = ExtractCardLabel(uia, node, cancellation);
                    if (label is not null)
                        rows.Add(label);
                }
                else
                {
                    // Support grouped or wrapped notification containers without extra IPC.
                    IUIAutomationElementArray? children = null;
                    try
                    {
                        children = node.GetCachedChildren();
                        if (children is not null)
                        {
                            int count = children.Length;
                            for (int i = 0; i < count && rows.Count < maxCards; i++)
                            {
                                IUIAutomationElement? child = null;
                                try
                                {
                                    child = children.GetElement(i);
                                    if (!IsNotificationCard(child.CachedControlType, child.CachedClassName, child.CachedAutomationId))
                                        continue;

                                    string? label = ExtractCardLabel(uia, child, cancellation);
                                    if (label is not null)
                                        rows.Add(label);
                                }
                                finally
                                {
                                    Uia3.Release(child);
                                }
                            }
                        }
                    }
                    finally
                    {
                        Uia3.Release(children);
                    }
                }

                if (rows.Count >= maxCards) break;
                if (cancellation.IsCancellationRequested) return rows;
                IUIAutomationElement? next = walker.GetNextSiblingElementBuildCache(node, walkCache);
                Uia3.Release(node);
                node = next;
            }

            // Safety net only if the container has nested wrapper elements deeper than 2 levels.
            if (rows.Count == 0 && visited > 0)
            {
                IUIAutomationCacheRequest? fallbackCache = null;
                IUIAutomationCondition? controlTypeCond = null;
                IUIAutomationCondition? classNameCond = null;
                IUIAutomationCondition? andCond = null;
                IUIAutomationElementArray? cards = null;
                try
                {
                    fallbackCache = uia.CreateCacheRequest();
                    fallbackCache.AutomationElementMode = UiaAutomationElementMode.None;
                    fallbackCache.AddProperty(UiaPropertyIds.Name);

                    controlTypeCond = uia.CreatePropertyCondition(UiaPropertyIds.ControlType, UiaControlTypeIds.ListItem);
                    classNameCond = uia.CreatePropertyCondition(UiaPropertyIds.ClassName, CardClassName);
                    andCond = uia.CreateAndCondition(controlTypeCond, classNameCond);

                    if (cancellation.IsCancellationRequested) return rows;
                    cards = listElement.FindAllBuildCache(UiaTreeScope.Descendants, andCond, fallbackCache);
                    if (cards is not null)
                    {
                        int count = cards.Length;
                        for (int i = 0; i < count && rows.Count < maxCards; i++)
                        {
                            IUIAutomationElement? card = null;
                            try
                            {
                                card = cards.GetElement(i);
                                string? label = BuildCardLabel(card.CachedName, null);
                                if (label is not null)
                                    rows.Add(label);
                            }
                            finally
                            {
                                Uia3.Release(card);
                            }
                        }
                    }
                }
                finally
                {
                    Uia3.Release(cards);
                    Uia3.Release(andCond);
                    Uia3.Release(classNameCond);
                    Uia3.Release(controlTypeCond);
                    Uia3.Release(fallbackCache);
                }
            }

            return rows;
        }
        finally
        {
            Uia3.Release(node);
            Uia3.Release(walker);
            Uia3.Release(walkCache);
        }
    }

    private static string? ExtractCardLabel(IUIAutomation uia, IUIAutomationElement card, CancellationToken cancellation)
    {
        string? direct = BuildCardLabel(card.CachedName, null);
        if (direct is not null) return direct;

        // Fall back to direct cached Text children (0 extra IPC when populated).
        List<string?>? childTexts = null;
        IUIAutomationElementArray? children = null;
        try
        {
            children = card.GetCachedChildren();
            if (children is not null)
            {
                int count = children.Length;
                for (int i = 0; i < count; i++)
                {
                    IUIAutomationElement? child = null;
                    try
                    {
                        child = children.GetElement(i);
                        if (child.CachedControlType == UiaControlTypeIds.Text)
                            (childTexts ??= []).Add(child.CachedName);
                    }
                    finally
                    {
                        Uia3.Release(child);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or COMException) { }
        finally
        {
            Uia3.Release(children);
        }

        string? fromChildren = BuildCardLabel(null, childTexts);
        if (fromChildren is not null) return fromChildren;

        // Targeted subtree cache fetch for this single card only when direct children had no text.
        IUIAutomationCacheRequest? subtreeCache = null;
        IUIAutomationElement? refreshed = null;
        try
        {
            subtreeCache = CreateCardCacheRequest(uia, UiaTreeScope.Element | UiaTreeScope.Subtree, UiaAutomationElementMode.None);
            if (cancellation.IsCancellationRequested) return null;
            refreshed = card.BuildUpdatedCache(subtreeCache);
            List<string?>? nestedTexts = null;
            CollectCachedTextNames(refreshed, ref nestedTexts);
            return BuildCardLabel(refreshed.CachedName, nestedTexts);
        }
        finally
        {
            Uia3.Release(refreshed);
            Uia3.Release(subtreeCache);
        }
    }

    private static void CollectCachedTextNames(IUIAutomationElement element, ref List<string?>? texts)
    {
        IUIAutomationElementArray? children = null;
        try
        {
            children = element.GetCachedChildren();
            if (children is null) return;

            int count = children.Length;
            for (int i = 0; i < count; i++)
            {
                IUIAutomationElement? child = null;
                try
                {
                    child = children.GetElement(i);
                    if (child.CachedControlType == UiaControlTypeIds.Text)
                        (texts ??= []).Add(child.CachedName);
                    CollectCachedTextNames(child, ref texts);
                }
                finally
                {
                    Uia3.Release(child);
                }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or COMException) { }
        finally
        {
            Uia3.Release(children);
        }
    }

    private static IUIAutomationCacheRequest CreateCardCacheRequest(
        IUIAutomation uia,
        UiaTreeScope scope,
        UiaAutomationElementMode mode = UiaAutomationElementMode.Full)
    {
        var cache = uia.CreateCacheRequest();
        cache.AutomationElementMode = mode;
        cache.TreeScope = scope;
        cache.AddProperty(UiaPropertyIds.AutomationId);
        cache.AddProperty(UiaPropertyIds.Name);
        cache.AddProperty(UiaPropertyIds.ControlType);
        cache.AddProperty(UiaPropertyIds.ClassName);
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
            var (resolved, _) = ResolveNotificationsList();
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
                {
                    if (!_reattachScheduled)
                    {
                        _reattachTimer?.Change(ReattachInterval, ReattachInterval);
                        _reattachScheduled = true;
                    }
                }
                else
                {
                    _reattachTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                    _reattachScheduled = false;
                }
            }
        }

        if (attached)
            onAttached?.Invoke();
    }

    private void EnsureSubscribedIfMonitoring(IUIAutomationElement element, int pid, IntPtr hwnd)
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
        IUIAutomationElement element,
        int pid,
        IntPtr hwnd,
        long generation,
        out Action? onAttached)
    {
        onAttached = null;
        var handler = new StructureChangedSink(this, generation);

        try
        {
            _uia.Value.AddStructureChangedEventHandler(element, UiaTreeScope.Subtree, null, handler);
        }
        catch (Exception ex) when (IsTransientUiaException(ex))
        {
            return false;
        }

        IUIAutomationElement? oldSubscribed = null;
        IUIAutomationStructureChangedEventHandler? oldHandler = null;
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
                _reattachScheduled = false;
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
        IUIAutomationElement? subscribed = null;
        IUIAutomationStructureChangedEventHandler? handler = null;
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

            if (_monitoring && !_disposed && generation == _watchGeneration && _subscribedElement is null && !_reattachScheduled)
            {
                _reattachTimer?.Change(ReattachInterval, ReattachInterval);
                _reattachScheduled = true;
            }
        }

        DetachWatchedProcess(watchedProcess);
        RemoveHandlerInBackground(subscribed, handler);
    }

    private void OnStructureChanged(long generation, UiaStructureChangeType changeType)
    {
        if (!IsRelevantStructureChange(changeType))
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
        IUIAutomationElement? subscribed;
        IUIAutomationStructureChangedEventHandler? handler;
        Process? watchedProcess;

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

            if (_monitoring && !_disposed && !_attaching && !_reattachScheduled)
            {
                _reattachTimer?.Change(ReattachInterval, ReattachInterval);
                _reattachScheduled = true;
            }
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

    private void RemoveHandlerInBackground(IUIAutomationElement? element, IUIAutomationStructureChangedEventHandler? handler)
    {
        if (element is null || handler is null || !_uia.IsValueCreated) return;
        var uia = _uia.Value;
        _ = Task.Run(() => RemoveHandlerQuietly(uia, element, handler));
    }

    private void RemoveHandlerQuietly(IUIAutomationElement element, IUIAutomationStructureChangedEventHandler handler)
    {
        if (!_uia.IsValueCreated) return;
        RemoveHandlerQuietly(_uia.Value, element, handler);
    }

    private static void RemoveHandlerQuietly(IUIAutomation uia, IUIAutomationElement element, IUIAutomationStructureChangedEventHandler handler)
    {
        try { uia.RemoveStructureChangedEventHandler(element, handler); }
        catch { }
    }

    private static bool IsTransientUiaException(Exception ex) =>
        ex is InvalidOperationException
            or COMException
            or Win32Exception
            or UnauthorizedAccessException
            or ArgumentException;

    public void Dispose()
    {
        Timer? timer;
        CachedListConditions? conditions;
        lock (_stateLock)
        {
            if (_disposed) return;
            _disposed = true;
            timer = _reattachTimer;
            _reattachTimer = null;
            _reattachScheduled = false;
        }

        StopWatching();
        try { timer?.Dispose(); } catch { }

        lock (_conditionsLock)
        {
            _conditionsDisposed = true;
            conditions = _listConditions;
            _listConditions = null;
        }

        conditions?.Dispose();
    }
}
