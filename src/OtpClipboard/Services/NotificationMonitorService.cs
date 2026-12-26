using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using OtpClipboard.Core;
using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;

namespace OtpClipboard.Services;

/// <summary>
/// Event-driven Windows UserNotificationListener monitor.
/// Zero-disk-secret policy: notification text and OTPs live strictly in memory.
/// Adapted from wzp100/OtpClipboard (MIT).
/// </summary>
public sealed class NotificationMonitorService : IDisposable
{
    private const int SeenCapacity = 512;
    private const int PendingCapacity = 200;
    internal static readonly TimeSpan FallbackDebounceDelay = TimeSpan.FromMilliseconds(25);
    internal static readonly TimeSpan UiaDebounceDelay = TimeSpan.FromMilliseconds(15);
    internal static readonly TimeSpan UiaPollFastInterval = TimeSpan.FromMilliseconds(1000);
    internal static readonly TimeSpan UiaPollBackoffInterval = PhoneLinkNotificationReader.ReattachInterval;
    internal static readonly TimeSpan UiaPollErrorBackoffThreshold = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan OutlookToastDebounceDelay = TimeSpan.FromMilliseconds(150);
    public static readonly TimeSpan BridgeDedupeWindow = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan OutlookDedupeWindow = TimeSpan.FromMinutes(2);

    private readonly INotificationFeed _listener;
    private readonly ClipboardService _clipboard;
    private readonly Func<uint> _clipboardSequence;
    private readonly SynchronizationContext _uiContext;
    private readonly string _localBridgePipeName;
    private readonly object _bridgeGate = new();
    private readonly object _unlockLeaseGate = new();
    private long _unlockLeaseExpiresAt;
    private int _unlockLeaseUsesRemaining;
    private readonly HashSet<uint> _seen = [];
    private readonly Queue<uint> _seenOrder = new();
    private readonly object _fallbackGate = new();
    private readonly SemaphoreSlim _phoneLinkReader = new(1, 1);
    private readonly PhoneLinkNotificationReader _phoneLinkUia = new();
    private readonly SemaphoreSlim _outlookReadGate = new(1, 1);
    private readonly ILocalOutlookReader _outlookReader;
    private readonly bool _ownsOutlookReader;
    private readonly RecentCodeDeduplicator _recentCodes = new();
    private LocalBridgePipeServer? _localBridgeServer;
    private FileSystemWatcher? _wpnWatcher;
    private Timer? _fallbackTimer;
    private Timer? _uiaDebounceTimer;
    private Timer? _uiaPollTimer;
    private Timer? _outlookPollTimer;
    private Timer? _outlookToastTimer;
    private long _fallbackEventAt;
    private long _uiaEventAt;
    private long _outlookToastEventAt;
    private long _pollFailureStartedAt;
    private volatile MonitoringSession? _session;
    private bool _manualScanRunning;
    private bool _pausedByUser;
    private volatile bool _sessionLocked;
    private bool _notificationSubscribed;
    private bool _disposed;

    // Queues, dedupe and their owners share a lifetime. Late continuations from a
    // stopped session cannot consume or unlock the resumed session's work.
    private sealed class MonitoringSession
    {
        internal readonly DateTimeOffset StartedAt = DateTimeOffset.Now;
        internal readonly PhoneLinkCardHistory Cards;
        internal OutlookEmailHistory OutlookEmails;
        internal readonly RecentCodeDeduplicator RecentCodes;
        internal readonly Queue<(UserNotification Notification, long EventAt, uint Sequence)> Pending = new();
        internal readonly CancellationTokenSource Stop = new();
        internal readonly CancellationToken Token;
        internal bool Processing;
        internal bool Scanning;
        internal bool ScanningOutlook;
        internal long RescanPhoneLinkAt;
        internal long RescanToastsAt;
        internal long RescanOutlookAt;
        internal string RescanTrigger = "UIA-WPN";
        internal string RescanOutlookTrigger = "Outlook-Toast";
        internal int RescanMaxCards = PhoneLinkNotificationReader.DefaultMaxCards;

        internal readonly bool Windows;
        internal MonitoringSession(RecentCodeDeduplicator recentCodes, bool windows)
        {
            Windows = windows;
            Cards = new(StartedAt);
            OutlookEmails = new(StartedAt);
            RecentCodes = recentCodes;
            Token = Stop.Token;
        }
    }

    public NotificationMonitorService(
        SynchronizationContext uiContext,
        ClipboardService clipboard,
        string? localBridgePipeName = null)
        : this(uiContext, clipboard, localBridgePipeName, outlookReader: null)
    {
    }

    internal NotificationMonitorService(
        SynchronizationContext uiContext,
        ClipboardService clipboard,
        string? localBridgePipeName,
        ILocalOutlookReader? outlookReader,
        INotificationFeed? listener = null, Func<uint>? clipboardSequence = null)
    {
        _listener = listener ?? new NotificationFeed();
        _clipboardSequence = clipboardSequence ?? Desktop.NativeMethods.GetClipboardSequenceNumber;
        _uiContext = uiContext ?? throw new ArgumentNullException(nameof(uiContext));
        _clipboard = clipboard ?? throw new ArgumentNullException(nameof(clipboard));
        _localBridgePipeName = string.IsNullOrWhiteSpace(localBridgePipeName)
            ? LocalBridgeProtocol.DefaultPipeName
            : localBridgePipeName.Trim();
        _ownsOutlookReader = outlookReader is null;
        _outlookReader = outlookReader ?? new ClassicOutlookReader();
        _clipboard.AutoClearElapsed += OnClipboardAutoClearElapsed;
    }

    internal bool IsLocalBridgeRunning
    {
        get
        {
            lock (_bridgeGate)
            {
                return _localBridgeServer?.IsRunning == true;
            }
        }
    }

    public event Action? StateChanged;
    public event Action<string, string>? CodeCopied;
    public event Action<string, string>? LockedCodeReceived;
    public TimeSpan? LastEventToClipboard { get; private set; }
    public string? LastCopyTrigger { get; private set; }
    public string? LastPopupOutcome { get; private set; }
    private string _lastSource = "Windows";
    private bool _lastBypassUnlockGate;

    public AppPreferences Preferences { get; private set; } = new();
    public bool IsMonitoring => _session is not null;
    public bool IsPaused => _pausedByUser;
    public bool IsSessionLocked => _sessionLocked;
    public string? LastCopiedCode { get; private set; }
    public string? LastCopiedMasked => LastCopiedCode is null ? null : OtpParser.Mask(LastCopiedCode);
    public string LastStatusText { get; private set; } = "Starting…";

    /// <summary>
    /// Records whether the floating popup card succeeded or failed for the most recent copy.
    /// Never includes OTP digits.
    /// </summary>
    public void RecordPopupOutcome(bool shown, string? failureReason = null)
    {
        LastPopupOutcome = shown
            ? "Popup OK"
            : string.IsNullOrWhiteSpace(failureReason)
                ? "Popup failed"
                : $"Popup failed ({failureReason})";
        RaiseStateChanged();
    }

    /// <summary>
    /// Returns a concise, secret-free diagnostic line for the tray tooltip and status header.
    /// </summary>
    public string? FormatDiagnosticSummary()
    {
        if (LastCopyTrigger is null && LastEventToClipboard is null && LastPopupOutcome is null)
            return null;

        var parts = new List<string>(3);
        if (!string.IsNullOrEmpty(LastCopyTrigger)) parts.Add(LastCopyTrigger);
        if (LastEventToClipboard is { } latency) parts.Add($"{latency.TotalMilliseconds:F0} ms");
        if (!string.IsNullOrEmpty(LastPopupOutcome)) parts.Add(LastPopupOutcome);
        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }

    internal static TimeSpan ComputePollInterval(bool readSucceeded, bool phoneLinkRunning, TimeSpan consecutiveErrorDuration)
    {
        if (readSucceeded)
            return UiaPollFastInterval;
        if (!phoneLinkRunning || consecutiveErrorDuration >= UiaPollErrorBackoffThreshold)
            return UiaPollBackoffInterval;
        return UiaPollFastInterval;
    }

    public UserNotificationListenerAccessStatus AccessStatus
    {
        get
        {
            try { return _listener.GetAccessStatus(); }
            catch { return UserNotificationListenerAccessStatus.Unspecified; }
        }
    }

    private bool _saving;
    private bool _saveFailed;
    private Timer? _permissionTimer;
    private long _lastEventAt;
    private PendingApproval? _pending;
    private sealed record PendingApproval(NotificationCode Candidate, MonitoringSession Owner, bool Bridge);
    private bool _lastBridge;
    public event Action? Invalidated;
    public bool CanScan => _session?.Windows == true;
    public bool SaveFailed => _saveFailed;
    public bool NeedsAccess => Preferences.ConsentConfirmed && Preferences.NeedsNotificationAccess &&
        AccessStatus != UserNotificationListenerAccessStatus.Allowed;

    public async Task InitializeAsync()
    {
        try { Preferences = await AppPreferences.LoadAsync(); }
        catch (Exception ex)
        {
            BackgroundWork.Report("Load preferences", ex);
            Preferences = new AppPreferences();
        }
        RefreshAccess();
    }

    // All transitions run on the UI dispatcher. A save is a barrier: old work
    // is cancelled before disk I/O and no provider starts on a failed write.
    internal async Task ApplyAsync(AppPreferences next, Func<AppPreferences, Task>? persist = null)
    {
        if (_saving || _disposed) throw new InvalidOperationException("Settings are unavailable.");
        if (!next.ConsentConfirmed || (!Preferences.ConsentConfirmed &&
            !next.NeedsNotificationAccess && !next.AllowLocalBridgePipe))
            throw new InvalidOperationException("Choose a source to finish setup.");

        _saving = true;
        StopMonitoring();
        SyncLocalBridgeServer();
        try
        {
            try
            {
                await (persist is null ? next.SaveAsync() : persist(next));
                Preferences = next;
                _saveFailed = false;
            }
            catch (Exception ex)
            {
                _saveFailed = true;
                BackgroundWork.Report("Save preferences", ex);
                throw new InvalidOperationException("Monitoring stopped. Could not save. Retry or revoke notification access in Windows settings. Previous choices may return after restart.");
            }

            if (!_disposed && !_sessionLocked && next.NeedsNotificationAccess &&
                AccessStatus == UserNotificationListenerAccessStatus.Unspecified)
            {
                try { await _listener.RequestAccessAsync(); }
                catch (Exception ex) { BackgroundWork.Report("Request notification access", ex); }
            }
        }
        finally
        {
            _saving = false;
            RefreshAccess();
        }
    }

    public void RefreshAccess()
    {
        if (_disposed || _saving) return;
        bool ready = Preferences.ConsentConfirmed && !_saveFailed;
        bool active = ready && !_pausedByUser && !_sessionLocked;
        bool windows = active && Preferences.NeedsNotificationAccess && !NeedsAccess;
        bool bridge = active && Preferences.AllowLocalBridgePipe;
        if (_session is { } old && (old.Windows != windows || !active || (!windows && !bridge)))
            StopMonitoring();
        SyncLocalBridgeServer();
        if (windows || bridge) StartMonitoring(windows);

        LastStatusText = _saveFailed ? "Save failed. Monitoring stopped. Retry in Settings."
            : !ready ? "Choose your sources to begin."
            : _sessionLocked ? "Locked"
            : _pausedByUser ? "Paused"
            : bridge && !IsLocalBridgeRunning ? "Local bridge unavailable. Check Settings."
            : !windows && Preferences.NeedsNotificationAccess
                ? bridge ? "Only the bridge is active." : "Notification monitoring stopped."
            : !windows && !bridge ? "All sources are off."
            : "Listening. Use the tray icon to pause or change settings.";
        RaiseStateChanged();
    }

    private bool CanRead(MonitoringSession session)
    {
        if (session != _session || !session.Windows || session.Token.IsCancellationRequested ||
            _disposed || _saving || _saveFailed || _pausedByUser || _sessionLocked) return false;
        if (AccessStatus == UserNotificationListenerAccessStatus.Allowed) return true;
        StopMonitoring();
        RefreshAccess();
        return false;
    }

    public void TogglePause()
    {
        _pausedByUser = !_pausedByUser;
        RefreshAccess();
    }

    public void SetSessionLocked(bool locked)
    {
        if (_disposed) return;
        // A rapid unlock must never overtake the lock's invalidation.
        void ApplyLock()
        {
            if (_disposed) return;
            _sessionLocked = locked;
            if (locked) StopMonitoring();
            RefreshAccess();
        }
        if (SynchronizationContext.Current == _uiContext) ApplyLock();
        else _uiContext.Send(_ => ApplyLock(), null);
    }

    private void OnClipboardAutoClearElapsed(string clearedCode)
    {
        if (_disposed) return;
        if (string.Equals(LastCopiedCode, clearedCode, StringComparison.Ordinal))
        {
            LastCopiedCode = null;
            RaiseStateChanged();
        }
    }

    internal void DiscardApproval() => _pending = null;

    internal Task<bool> CommitUnlockedCodeAsync(string code, string source, Func<bool> currentCard)
    {
        var pending = _pending;
        if (pending is null || pending.Owner != _session || !currentCard() ||
            pending.Candidate.Code != code || pending.Candidate.Source != source)
            return Task.FromResult(false);
        _pending = null;
        return CopyCodeAsync(pending.Candidate, false, pending.Owner.Token, trigger: "Unlocked",
            bridge: pending.Bridge, currentCard: currentCard);
    }

    public async Task<string> IngestFromLocalBridgeAsync(
        LocalBridgeRequest request,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        long eventAt = Stopwatch.GetTimestamp();

        if (_disposed) return LocalBridgeProtocol.ResponseRejected;
        if (IsPaused || _sessionLocked) return LocalBridgeProtocol.ResponsePaused;
        var session = _session;
        if (session is null || !Preferences.AllowLocalBridgePipe || cancellation.IsCancellationRequested)
            return LocalBridgeProtocol.ResponseRejected;

        if (string.Equals(request.Action, LocalBridgeProtocol.ActionUnlock, StringComparison.OrdinalIgnoreCase))
        {
            return TryGrantUnlockLease(session, request.UnlockToken, request.UnlockTtlSeconds)
                ? LocalBridgeProtocol.ResponseOk
                : LocalBridgeProtocol.ResponseRejected;
        }

        string code;
        if (!string.IsNullOrWhiteSpace(request.Text))
        {
            string? extracted = OtpParser.Extract(request.Text);
            if (extracted is null)
                return LocalBridgeProtocol.ResponseNoOtp;
            code = extracted;
        }
        else if (LocalBridgeProtocol.IsValidCode(request.Code))
        {
            code = request.Code!;
        }
        else
        {
            return LocalBridgeProtocol.ResponseRejected;
        }

        uint sequence = _clipboardSequence();
        RecentCodeDeduplicator dedupe = _recentCodes;
        TimeSpan now = Stopwatch.GetElapsedTime(0);
        if (!dedupe.TryClaim(code, now, out long claimId, BridgeDedupeWindow))
            return LocalBridgeProtocol.ResponseDuplicate;

        string sourceLabel = $"{LocalBridgeProtocol.NormalizeSource(request.Source)} (Bridge)";
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(session.Token, cancellation);
        bool copied = await CopyCodeAsync(
            new NotificationCode(code, DateTimeOffset.Now, sourceLabel),
            showPopup: true,
            linked.Token,
            eventAt,
            trigger: "Bridge", bridge: true, expectedSequence: sequence).ConfigureAwait(false);

        if (!copied)
        {
            dedupe.Release(code, claimId);
            return LocalBridgeProtocol.ResponseRejected;
        }

        return LocalBridgeProtocol.ResponseOk;
    }

    private void SyncLocalBridgeServer()
    {
        lock (_bridgeGate)
        {
            if (_disposed || _saving || _saveFailed || !Preferences.ConsentConfirmed || !Preferences.AllowLocalBridgePipe)
            {
                StopLocalBridgeServerLocked();
                return;
            }

            if (_localBridgeServer is not null)
                return;

            var server = new LocalBridgePipeServer(IngestFromLocalBridgeAsync, _localBridgePipeName);
            try
            {
                server.Start();
                _localBridgeServer = server;
            }
            catch (Exception ex)
            {
                server.Dispose();
                BackgroundWork.Report("Start local bridge pipe server", ex);
            }
        }
    }

    private void StopLocalBridgeServerLocked()
    {
        if (_localBridgeServer is null) return;
        try { _localBridgeServer.Dispose(); }
        catch (Exception ex) { BackgroundWork.Report("Stop local bridge pipe server", ex); }
        _localBridgeServer = null;
    }

    public async Task ScanCurrentNotificationsAsync()
    {
        if (_disposed || _manualScanRunning || _sessionLocked) return;
        RefreshAccess();
        if (_session is not { Windows: true } session || !CanRead(session)) return;
        long scanAt = Stopwatch.GetTimestamp();
        uint sequence = _clipboardSequence();
        _manualScanRunning = true;
        try
        {
            bool unavailable = false;
            NotificationCode? newest = null;
            if (Preferences.WatchPhone)
            {
                var phoneLink = await ReadPhoneLinkAsync(session.Token);
                if (!CanRead(session)) return;
                unavailable = phoneLink.Cards is null;
                if (phoneLink.Cards is { } rows)
                    newest = NotificationCode.NewestVisible(rows, CultureInfo.CurrentCulture);
            }

            try
            {
                var notifications = await _listener.GetToastsAsync();
                foreach (var notification in notifications.OrderByDescending(n => n.CreationTime))
                {
                    if (!CanRead(session)) return;
                    newest = NotificationCode.Newest(newest, ReadCode(notification));
                }
            }
            catch (Exception ex)
            {
                BackgroundWork.Report("Scan current toasts", ex);
                unavailable = true;
            }

            if (!CanRead(session)) return;
            if (Preferences.WatchLocalOutlook)
            {
                DateTimeOffset now = DateTimeOffset.Now;
                var outlookRead = await ReadOutlookAsync(
                    now - OutlookEmailHistory.DefaultManualScanMaxAge,
                    ClassicOutlookReader.DefaultMaxItemsPerInbox,
                    isSeen: null,
                    session.Token);
                if (!CanRead(session)) return;
                newest = NotificationCode.Newest(
                    newest,
                    OutlookEmailHistory.NewestVisible(outlookRead.Messages, now));
            }

            if (!CanRead(session)) return;
            if (sequence != _clipboardSequence())
                LastStatusText = "The clipboard changed during the scan. Nothing copied.";
            else if (newest is null)
                LastStatusText = unavailable ? "Scan incomplete. Try again." : "No verification code found";
            else
            {
                bool handled = await CopyCodeAsync(newest, true, session.Token, scanAt, "Manual");
                if (!CanRead(session)) return;
                if (!handled) LastStatusText = "Scan ended without copying.";
                else if (_pending is null) LastStatusText = "Verification code copied";
            }
            RaiseStateChanged();
        }
        finally { _manualScanRunning = false; }
    }

    public async Task<bool> RecopyLastAsync()
    {
        if (_session is not { } session || _sessionLocked || string.IsNullOrEmpty(LastCopiedCode)) return false;

        string code = LastCopiedCode;
        return await CopyCodeAsync(
            new NotificationCode(code, null, _lastSource, _lastBypassUnlockGate),
            showPopup: true,
            session.Token,
            trigger: "Manual", bridge: _lastBridge);
    }

    private void StartMonitoring(bool windows)
    {
        if (_session is not null || _disposed) return;
        var session = new MonitoringSession(_recentCodes, windows);
        _session = session;
        if (!windows) return;
        _permissionTimer = new Timer(_ => _uiContext.Post(_ =>
        {
            if (session == _session && NeedsAccess) RefreshAccess();
        }, null), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
        try
        {
            _listener.Subscribe(id => OnNotificationChanged(session, id));
            _notificationSubscribed = true;
        }
        catch (Exception ex) { BackgroundWork.Report("Subscribe to notifications", ex); }
        StartToastRetry(session);
        if (Preferences.WatchPhone)
        {
            StartUiaWatcher(session);
            StartUiaPollTimer(session);
            BackgroundWork.Run("Seed Phone Link cards", () => ScanAsync(session, seedOnly: true, trigger: "UIA-Seed"));
        }
        if (Preferences.WatchLocalOutlook && CanRead(session))
            StartOutlookMonitoring(session);
    }

    private void StopMonitoring()
    {
        var session = _session;
        if (session is null) return;
        _session = null;
        session.Stop.Cancel();
        _permissionTimer?.Dispose();
        _permissionTimer = null;
        RevokeUnlockLease();
        _pending = null;
        string? previous = LastCopiedCode;
        LastCopiedCode = null;
        if (!_disposed)
        {
            Invalidated?.Invoke();
            _clipboard.ClearNowIfMatches(previous);
        }
        _seen.Clear();
        _seenOrder.Clear();
        StopOutlookMonitoring();
        StopUiaPollTimer();
        StopUiaWatcher();
        StopWpnWatcher();
        if (_notificationSubscribed)
        {
            _notificationSubscribed = false;
            try { _listener.Unsubscribe(); }
            catch (Exception ex) { BackgroundWork.Report("Unsubscribe notifications", ex); }
        }
        session.Stop.Dispose();
        session.Pending.Clear();
    }

    private void StartUiaPollTimer(MonitoringSession session)
    {
        lock (_fallbackGate)
        {
            if (_disposed) return;
            _uiaPollTimer?.Dispose();
            _pollFailureStartedAt = 0;
            _uiaPollTimer = new Timer(_ =>
            {
                if (session != _session || _disposed) return;
                long pollAt = Stopwatch.GetTimestamp();
                _uiContext.Post(_ => BackgroundWork.Run("Phone Link UIA poll",
                    () => PollPhoneLinkOnceAsync(session, pollAt)), null);
            }, null, UiaPollFastInterval, Timeout.InfiniteTimeSpan);
        }
    }

    private void StopUiaPollTimer()
    {
        lock (_fallbackGate)
        {
            _pollFailureStartedAt = 0;
            if (_uiaPollTimer is not null)
            {
                try { _uiaPollTimer.Dispose(); } catch { }
                _uiaPollTimer = null;
            }
        }
    }

    private void ScheduleNextUiaPoll(MonitoringSession session, bool readSucceeded, bool phoneLinkRunning)
    {
        TimeSpan delay;
        lock (_fallbackGate)
        {
            if (session != _session || _disposed || _uiaPollTimer is null) return;
            if (readSucceeded)
            {
                _pollFailureStartedAt = 0;
                delay = UiaPollFastInterval;
            }
            else
            {
                long now = Stopwatch.GetTimestamp();
                if (_pollFailureStartedAt == 0) _pollFailureStartedAt = now;
                TimeSpan errorDuration = Stopwatch.GetElapsedTime(_pollFailureStartedAt, now);
                delay = ComputePollInterval(readSucceeded: false, phoneLinkRunning: phoneLinkRunning, errorDuration);
            }

            try { _uiaPollTimer.Change(delay, Timeout.InfiniteTimeSpan); } catch { }
        }
    }

    private async Task PollPhoneLinkOnceAsync(MonitoringSession session, long pollAt)
    {
        if (session != _session || _disposed) return;
        if (!CanRead(session) || !Preferences.WatchPhone) return;
        if (session.Scanning)
        {
            ScheduleNextUiaPoll(session, readSucceeded: true, phoneLinkRunning: true);
            return;
        }

        (bool ReadSucceeded, bool PhoneLinkRunning) poll = (false, false);
        session.Scanning = true;
        try
        {
            poll = await ScanPhoneLinkAsync(session, pollAt, "UIA-Poll", PhoneLinkNotificationReader.FastPollMaxCards);
        }
        finally
        {
            session.Scanning = false;
        }

        ScheduleNextUiaPoll(session, poll.ReadSucceeded, poll.PhoneLinkRunning);

        if (session == _session && (session.RescanPhoneLinkAt != 0 || session.RescanToastsAt != 0))
        {
            long rescanAt = session.RescanPhoneLinkAt != 0 ? session.RescanPhoneLinkAt : session.RescanToastsAt;
            bool includeToasts = session.RescanToastsAt != 0;
            string trigger = session.RescanTrigger;
            int maxCards = session.RescanMaxCards;
            session.RescanPhoneLinkAt = 0;
            session.RescanToastsAt = 0;
            await ScanAsync(session, includeToasts: includeToasts, eventAt: rescanAt, trigger: trigger, maxCards: maxCards);
        }
    }

    private void StartUiaWatcher(MonitoringSession session)
    {
        lock (_fallbackGate)
        {
            if (_disposed) return;
            _uiaDebounceTimer?.Dispose();
            _uiaEventAt = 0;
            _uiaDebounceTimer = new Timer(_ =>
            {
                long eventAt;
                lock (_fallbackGate)
                {
                    if (session != _session) return;
                    eventAt = _uiaEventAt;
                    _uiaEventAt = 0;
                }
                _uiContext.Post(_ => BackgroundWork.Run("Phone Link UIA scan",
                    () => ScanAsync(session, includeToasts: false, eventAt: eventAt, trigger: "UIA-Event")), null);
            });
        }

        _phoneLinkUia.StartWatching(
            onStructureChanged: eventAt =>
            {
                lock (_fallbackGate)
                {
                    if (session != _session || _disposed) return;
                    _pollFailureStartedAt = 0;
                    if (_uiaEventAt == 0) _uiaEventAt = eventAt;
                    _uiaDebounceTimer?.Change(UiaDebounceDelay, Timeout.InfiniteTimeSpan);
                }
            },
            onAttached: () =>
            {
                lock (_fallbackGate)
                {
                    if (session == _session && !_disposed)
                    {
                        _pollFailureStartedAt = 0;
                        try { _uiaPollTimer?.Change(UiaPollFastInterval, Timeout.InfiniteTimeSpan); } catch { }
                    }
                }
                long attachedAt = Stopwatch.GetTimestamp();
                _uiContext.Post(_ => BackgroundWork.Run("Phone Link UIA attach scan",
                    () => ScanAsync(session, includeToasts: false, eventAt: attachedAt, trigger: "UIA-Event")), null);
            });
    }

    private void StopUiaWatcher()
    {
        _phoneLinkUia.StopWatching();
        lock (_fallbackGate)
        {
            _uiaEventAt = 0;
            if (_uiaDebounceTimer is not null)
            {
                try { _uiaDebounceTimer.Dispose(); } catch { }
                _uiaDebounceTimer = null;
            }
        }
    }

    private void StartToastRetry(MonitoringSession session)
    {
        lock (_fallbackGate)
        {
            if (_wpnWatcher is not null || _disposed) return;
            try
            {
                _fallbackTimer = new Timer(_ =>
                {
                    long eventAt;
                    lock (_fallbackGate)
                    {
                        if (session != _session) return;
                        eventAt = _fallbackEventAt;
                        _fallbackEventAt = 0;
                    }
                    _uiContext.Post(_ => BackgroundWork.Run("Notification scan",
                        () => ScanAsync(session, eventAt: eventAt, trigger: "UIA-WPN")), null);
                });
                if (!Preferences.WatchPhone) return;
                string wpnDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Microsoft", "Windows", "Notifications");
                if (!Directory.Exists(wpnDir)) return;

                var watcher = new FileSystemWatcher(wpnDir, "wpndatabase.db*")
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
                    IncludeSubdirectories = false,
                };
                watcher.Changed += OnWpnDatabaseActivity;
                watcher.Created += OnWpnDatabaseActivity;
                watcher.Renamed += OnWpnDatabaseActivity;
                _wpnWatcher = watcher;
                watcher.EnableRaisingEvents = true;
            }
            catch (Exception ex)
            {
                BackgroundWork.Report("Start WPN watcher", ex);
            }
        }
    }

    private void StopWpnWatcher()
    {
        lock (_fallbackGate)
        {
            if (_wpnWatcher is not null)
            {
                try
                {
                    _wpnWatcher.EnableRaisingEvents = false;
                    _wpnWatcher.Changed -= OnWpnDatabaseActivity;
                    _wpnWatcher.Created -= OnWpnDatabaseActivity;
                    _wpnWatcher.Renamed -= OnWpnDatabaseActivity;
                    _wpnWatcher.Dispose();
                }
                catch { }
                _wpnWatcher = null;
            }

            _fallbackEventAt = 0;
            if (_fallbackTimer is not null)
            {
                try { _fallbackTimer.Dispose(); } catch { }
                _fallbackTimer = null;
            }
        }
    }

    private void OnWpnDatabaseActivity(object sender, FileSystemEventArgs e)
    {
        lock (_fallbackGate)
        {
            if (sender == _wpnWatcher)
                ScheduleFallback(Stopwatch.GetTimestamp());
        }
    }

    // Called with _fallbackGate held. Include debounce time in the measurement.
    private void ScheduleFallback(long eventAt)
    {
        if (_fallbackEventAt == 0) _fallbackEventAt = eventAt;
        _fallbackTimer?.Change(FallbackDebounceDelay, Timeout.InfiniteTimeSpan);
    }

    private async Task ScanAsync(
        MonitoringSession session,
        bool seedOnly = false,
        bool includeToasts = true,
        long eventAt = 0,
        string trigger = "UIA-WPN",
        int maxCards = PhoneLinkNotificationReader.DefaultMaxCards)
    {
        if (session != _session) return;
        if (eventAt == 0) eventAt = Stopwatch.GetTimestamp();
        if (session.Scanning)
        {
            if (session.RescanPhoneLinkAt == 0)
            {
                session.RescanPhoneLinkAt = eventAt;
                session.RescanTrigger = trigger;
                session.RescanMaxCards = Math.Max(session.RescanMaxCards, maxCards);
            }
            if (includeToasts && !seedOnly && session.RescanToastsAt == 0) session.RescanToastsAt = eventAt;
            return;
        }

        session.Scanning = true;
        try
        {
            long phoneLinkAt = eventAt;
            long toastsAt = includeToasts && !seedOnly ? eventAt : 0;
            string currentTrigger = trigger;
            int currentMaxCards = maxCards;
            do
            {
                session.RescanPhoneLinkAt = 0;
                session.RescanToastsAt = 0;
                session.RescanMaxCards = PhoneLinkNotificationReader.DefaultMaxCards;
                if (!CanRead(session)) return;
                Task cards = Preferences.WatchPhone
                    ? ScanPhoneLinkAsync(session, phoneLinkAt, currentTrigger, currentMaxCards)
                    : Task.CompletedTask;
                var toasts = toastsAt != 0 ? ScanToastsAsync(session, toastsAt) : Task.CompletedTask;
                try { await Task.WhenAll(cards, toasts); }
                catch (Exception ex) { BackgroundWork.Report("Notification scan", ex); }
                seedOnly = false;
                phoneLinkAt = session.RescanPhoneLinkAt;
                toastsAt = session.RescanToastsAt;
                currentTrigger = session.RescanTrigger;
                currentMaxCards = session.RescanMaxCards;
                if (phoneLinkAt == 0 && toastsAt != 0) phoneLinkAt = toastsAt;
            } while (session == _session && (phoneLinkAt != 0 || toastsAt != 0));
        }
        finally { session.Scanning = false; }
    }

    private async Task<(bool ReadSucceeded, bool PhoneLinkRunning)> ScanPhoneLinkAsync(MonitoringSession session, long eventAt, string trigger, int maxCards)
    {
        uint sequence = _clipboardSequence();
        var read = await ReadPhoneLinkAsync(session.Token, maxCards);
        var rows = read.Cards;
        if (!CanRead(session) || !Preferences.WatchPhone)
            return (rows is not null, read.PhoneLinkRunning);
        var candidate = session.Cards.Observe(rows, CultureInfo.CurrentCulture);
        if (candidate is not null && CanFinishAutomaticRead(sequence, eventAt))
            await TryCopyAutomaticCodeAsync(session, candidate, showPopup: true, eventAt, trigger);
        return (rows is not null, read.PhoneLinkRunning);
    }

    private async Task<PhoneLinkReadResult> ReadPhoneLinkAsync(CancellationToken token, int maxCards = PhoneLinkNotificationReader.DefaultMaxCards)
    {
        // A hung provider retains its single worker until it actually exits, even if
        // the caller times out or pauses. Never reuse a pre-resume snapshot.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await _phoneLinkReader.WaitAsync(deadline.Token);
            var readToken = deadline.Token;
            var read = Task.Run(() =>
            {
                try
                {
                    if (deadline.IsCancellationRequested || !Preferences.WatchPhone ||
                        AccessStatus != UserNotificationListenerAccessStatus.Allowed) return new PhoneLinkReadResult(null, false);
                    return _phoneLinkUia.ReadCards(maxCards, readToken);
                }
                catch (Exception ex) { BackgroundWork.Report("Read Phone Link cards", ex); return new PhoneLinkReadResult(null, PhoneLinkRunning: false); }
                finally { _phoneLinkReader.Release(); }
            });
            return await read.WaitAsync(deadline.Token);
        }
        catch (OperationCanceledException) { return new PhoneLinkReadResult(null, PhoneLinkRunning: true); }
    }

    // A fallback batch is ordered oldest first. An earlier item in that
    // batch can advance the sequence. An external replacement always wins.
    internal static bool CanFinishAutomaticRead(uint start, uint current, uint owned, long eventAt, long lastAccepted) =>
        eventAt >= lastAccepted && (current == start || (owned != 0 && current == owned));

    private bool CanFinishAutomaticRead(uint start, long eventAt) =>
        CanFinishAutomaticRead(start, _clipboardSequence(), _clipboard.OwnedSequenceNumber, eventAt, _lastEventAt);

    private async Task ScanToastsAsync(MonitoringSession session, long eventAt)
    {
        if (!CanRead(session)) return;
        uint sequence = _clipboardSequence();
        var notifications = await _listener.GetToastsAsync();
        foreach (var notification in notifications.OrderBy(n => n.CreationTime))
            await QueueNotificationAsync(session, notification, eventAt, sequence);
    }

    private void OnNotificationChanged(MonitoringSession session, uint id)
    {
        long eventAt = Stopwatch.GetTimestamp();
        uint sequence = _clipboardSequence();
        _uiContext.Post(_ => BackgroundWork.Run("Notification delivery", async () =>
        {
            if (!CanRead(session) || _seen.Contains(id)) return;
            try
            {
                var notification = _listener.GetNotification(id);
                if (notification is not null)
                {
                    await QueueNotificationAsync(session, notification, eventAt, sequence);
                    return;
                }
            }
            catch (Exception ex) { BackgroundWork.Report("Read WPN notification", ex); }
            // The listener may fire before WPN commits its row.
            lock (_fallbackGate)
            {
                if (session == _session)
                    ScheduleFallback(eventAt);
            }
        }), null);
    }

    private async Task QueueNotificationAsync(MonitoringSession session, UserNotification notification, long eventAt, uint sequence)
    {
        if (!CanRead(session) || notification.CreationTime < session.StartedAt ||
            !RememberNotification(notification.Id)) return;
        if (session.Pending.Count >= PendingCapacity) session.Pending.Dequeue();
        session.Pending.Enqueue((notification, eventAt, sequence));
        if (session.Processing) return;
        session.Processing = true;
        try
        {
            while (CanRead(session) && session.Pending.TryDequeue(out var next))
            {
                try
                {
                    if (!CanFinishAutomaticRead(next.Sequence, next.EventAt)) continue;
                    var candidate = ReadCode(next.Notification, out bool isLocalOutlook);
                    if (candidate is not null)
                    {
                        await TryCopyAutomaticCodeAsync(session, candidate, DateTimeOffset.Now - next.Notification.CreationTime < TimeSpan.FromMinutes(2), next.EventAt, "Toast");
                    }
                    else if (isLocalOutlook && Preferences.WatchLocalOutlook)
                    {
                        // Outlook toasts truncate long email bodies; read the full message via local COM.
                        ScheduleOutlookToastScan(session, next.EventAt);
                    }
                }
                catch (OperationCanceledException) when (session.Token.IsCancellationRequested) { return; }
                catch (Exception ex) { BackgroundWork.Report("Process notification", ex); }
            }
        }
        finally { session.Processing = false; }
    }

    internal static bool SourceEnabled(AppPreferences prefs, bool phone, bool localOutlook) =>
        prefs.ConsentConfirmed && (phone ? prefs.WatchPhone : localOutlook ? prefs.WatchLocalOutlook : prefs.WatchOtherApps);

    private NotificationCode? ReadCode(UserNotification notification) =>
        ReadCode(notification, out _);

    private NotificationCode? ReadCode(UserNotification notification, out bool isLocalOutlook)
    {
        string appId = notification.AppInfo?.AppUserModelId ?? string.Empty;
        string family = notification.AppInfo?.PackageFamilyName ?? string.Empty;

        string? bridge = NotificationSource.MatchPhoneBridge(family, appId);
        isLocalOutlook = bridge is null && NotificationSource.IsLocalOutlook(family, appId);
        if (!SourceEnabled(Preferences, bridge is not null, isLocalOutlook))
            return null;

        string body = ReadText(notification);
        string? code = OtpParser.Extract(body);
        if (code is null)
            return null;

        bool bypassUnlock = isLocalOutlook && Preferences.WatchLocalOutlook;
        string source = bridge ?? (isLocalOutlook ? NotificationSource.OutlookDisplayName : "Windows");
        return new NotificationCode(code, notification.CreationTime, source, bypassUnlockGate: bypassUnlock);
    }

    private void StartOutlookMonitoring(MonitoringSession session)
    {
        lock (_fallbackGate)
        {
            if (_disposed || session != _session) return;
            _outlookPollTimer?.Dispose();
            _outlookToastTimer?.Dispose();
            _outlookToastEventAt = 0;

            _outlookToastTimer = new Timer(_ =>
            {
                long eventAt;
                lock (_fallbackGate)
                {
                    if (session != _session || _disposed) return;
                    eventAt = _outlookToastEventAt;
                    _outlookToastEventAt = 0;
                }
                _uiContext.Post(_ => BackgroundWork.Run("Outlook COM toast scan",
                    () => ScanOutlookAsync(session, eventAt, "Outlook-Toast")), null);
            });

            _outlookPollTimer = new Timer(_ =>
            {
                if (session != _session || _disposed || !Preferences.WatchLocalOutlook) return;
                long pollAt = Stopwatch.GetTimestamp();
                _uiContext.Post(_ => BackgroundWork.Run("Outlook COM poll",
                    () => PollOutlookOnceAsync(session, pollAt)), null);
            }, null, ClassicOutlookReader.SafetyPollInterval, Timeout.InfiniteTimeSpan);
        }

        BackgroundWork.Run("Seed Outlook inbox", () => ScanOutlookAsync(session, Stopwatch.GetTimestamp(), "Outlook-Seed"));
    }

    private void StopOutlookMonitoring()
    {
        lock (_fallbackGate)
        {
            _outlookToastEventAt = 0;
            if (_outlookPollTimer is not null)
            {
                try { _outlookPollTimer.Dispose(); } catch { }
                _outlookPollTimer = null;
            }
            if (_outlookToastTimer is not null)
            {
                try { _outlookToastTimer.Dispose(); } catch { }
                _outlookToastTimer = null;
            }
        }
    }

    private void ScheduleOutlookToastScan(MonitoringSession session, long eventAt)
    {
        lock (_fallbackGate)
        {
            if (session != _session || _disposed || !Preferences.WatchLocalOutlook) return;
            if (_outlookToastEventAt == 0) _outlookToastEventAt = eventAt;
            _outlookToastTimer?.Change(OutlookToastDebounceDelay, Timeout.InfiniteTimeSpan);
        }
    }

    private void ScheduleNextOutlookPoll(MonitoringSession session, bool outlookAvailable)
    {
        lock (_fallbackGate)
        {
            if (session != _session || _disposed || _outlookPollTimer is null || !Preferences.WatchLocalOutlook)
                return;
            TimeSpan delay = outlookAvailable
                ? ClassicOutlookReader.SafetyPollInterval
                : ClassicOutlookReader.BackoffPollInterval;
            try { _outlookPollTimer.Change(delay, Timeout.InfiniteTimeSpan); } catch { }
        }
    }

    private async Task PollOutlookOnceAsync(MonitoringSession session, long pollAt)
    {
        if (session != _session || _disposed || !Preferences.WatchLocalOutlook) return;
        bool available = await ScanOutlookAsync(session, pollAt, "Outlook-COM");
        ScheduleNextOutlookPoll(session, available);
    }

    private async Task<bool> ScanOutlookAsync(MonitoringSession session, long eventAt, string trigger)
    {
        if (session != _session || _disposed || !Preferences.WatchLocalOutlook)
            return false;

        if (session.ScanningOutlook)
        {
            if (session.RescanOutlookAt == 0)
            {
                session.RescanOutlookAt = eventAt;
                session.RescanOutlookTrigger = trigger;
            }
            return true;
        }

        session.ScanningOutlook = true;
        bool lastAvailable = false;
        try
        {
            long currentAt = eventAt;
            string currentTrigger = trigger;
            do
            {
                session.RescanOutlookAt = 0;
                if (!CanRead(session) || !Preferences.WatchLocalOutlook)
                    return false;

                uint sequence = _clipboardSequence();
                OutlookEmailHistory history = session.OutlookEmails;
                DateTimeOffset now = DateTimeOffset.Now;
                DateTimeOffset minReceivedAt = history.ComputeMinReceivedAt(now);
                var read = await ReadOutlookAsync(
                    minReceivedAt,
                    ClassicOutlookReader.DefaultMaxItemsPerInbox,
                    history.IsSeen,
                    session.Token);
                lastAvailable = read.Messages is not null;
                if (!CanRead(session) || !Preferences.WatchLocalOutlook)
                    return false;

                var candidate = history.Observe(read.Messages, DateTimeOffset.Now);
                if (candidate is not null && CanFinishAutomaticRead(sequence, currentAt))
                    await TryCopyAutomaticCodeAsync(session, candidate, showPopup: true, currentAt, currentTrigger);

                currentAt = session.RescanOutlookAt;
                currentTrigger = session.RescanOutlookTrigger;
            } while (session == _session && currentAt != 0);
        }
        finally
        {
            session.ScanningOutlook = false;
        }

        return lastAvailable;
    }

    private async Task<OutlookReadResult> ReadOutlookAsync(
        DateTimeOffset minReceivedAt,
        int maxItemsPerInbox,
        Func<string, bool>? isSeen,
        CancellationToken token)
    {
        // Release _outlookReadGate only when the underlying STA read completes, never prematurely on timeout,
        // so slow COM calls cannot pile up behind the semaphore.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await _outlookReadGate.WaitAsync(deadline.Token);
            Task<OutlookReadResult> readTask;
            try
            {
                if (deadline.IsCancellationRequested || !Preferences.WatchLocalOutlook ||
                    AccessStatus != UserNotificationListenerAccessStatus.Allowed)
                {
                    _outlookReadGate.Release();
                    return new OutlookReadResult(null, false);
                }
                readTask = _outlookReader.ReadRecentInboxAsync(minReceivedAt, maxItemsPerInbox, isSeen, deadline.Token);
            }
            catch
            {
                _outlookReadGate.Release();
                throw;
            }

            _ = readTask.ContinueWith(
                _ => _outlookReadGate.Release(),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            return await readTask.WaitAsync(deadline.Token);
        }
        catch (OperationCanceledException)
        {
            return new OutlookReadResult(null, OutlookRunning: true);
        }
        catch (Exception ex)
        {
            BackgroundWork.Report("Read Outlook inbox", ex);
            return new OutlookReadResult(null, OutlookRunning: false);
        }
    }

    internal async Task<bool> CopyCandidateForTestAsync(
        NotificationCode candidate,
        bool showPopup = true,
        string trigger = "Test",
        CancellationToken cancellation = default)
    {
        if (_session is not { } session) return false;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(session.Token, cancellation);
        return await CopyCodeAsync(candidate, showPopup, linked.Token, trigger: trigger);
    }

    private async Task TryCopyAutomaticCodeAsync(MonitoringSession session, NotificationCode candidate, bool showPopup, long eventAt, string trigger)
    {
        if (session != _session) return;
        TimeSpan now = Stopwatch.GetElapsedTime(0);
        TimeSpan? dedupeWindow = candidate.BypassUnlockGate ? OutlookDedupeWindow : null;
        if (!session.RecentCodes.TryClaim(candidate.Code, now, out long claimId, dedupeWindow))
            return;

        bool copied = await CopyCodeAsync(candidate, showPopup, session.Token, eventAt, trigger);
        if (!copied)
            session.RecentCodes.Release(candidate.Code, claimId);
    }

    private Task<bool> CopyCodeAsync(
        NotificationCode candidate,
        bool showPopup,
        CancellationToken token,
        long eventAt = 0,
        string trigger = "Toast",
        bool bridge = false,
        Func<bool>? currentCard = null, uint? expectedSequence = null)
    {
        // Both WinRT Clipboard and Win32 DesktopIntegration require the STA UI context.
        if (SynchronizationContext.Current == _uiContext)
            return CopyCodeOnUiThreadAsync(candidate, showPopup, token, eventAt, trigger, bridge, currentCard, expectedSequence);

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _uiContext.Post(_ => BackgroundWork.Run("Copy verification code", async () =>
        {
            try { tcs.TrySetResult(await CopyCodeOnUiThreadAsync(candidate, showPopup, token, eventAt, trigger, bridge, currentCard, expectedSequence)); }
            catch (OperationCanceledException) { tcs.TrySetResult(false); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        }), null);
        return tcs.Task;
    }

    private bool TryGrantUnlockLease(MonitoringSession session, string? token, int? ttlSeconds)
    {
        if (_disposed || _sessionLocked || !LocalBridgeProtocol.IsValidUnlockToken(token))
            return false;

        string? expectedHex = AppPreferences.NormalizeTokenHash(Preferences.UnlockTokenHash);
        if (expectedHex is null)
            return false;

        byte[] expectedBytes = Convert.FromHexString(expectedHex);
        byte[] actualBytes = SHA256.HashData(Encoding.UTF8.GetBytes(token!));
        if (!CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes))
            return false;

        int clampedTtl = Math.Clamp(
            ttlSeconds ?? LocalBridgeProtocol.DefaultUnlockTtlSeconds,
            LocalBridgeProtocol.MinUnlockTtlSeconds,
            LocalBridgeProtocol.MaxUnlockTtlSeconds);
        long now = Stopwatch.GetTimestamp();
        long expiresAt = now + (long)(clampedTtl * (double)Stopwatch.Frequency);

        lock (_unlockLeaseGate)
        {
            if (session != _session || session.Token.IsCancellationRequested) return false;
            _unlockLeaseExpiresAt = expiresAt;
            _unlockLeaseUsesRemaining = 1;
        }

        return true;
    }

    internal bool TryConsumeUnlockLease()
    {
        long now = Stopwatch.GetTimestamp();
        lock (_unlockLeaseGate)
        {
            if (_unlockLeaseUsesRemaining <= 0 || now > _unlockLeaseExpiresAt)
            {
                _unlockLeaseUsesRemaining = 0;
                _unlockLeaseExpiresAt = 0;
                return false;
            }

            _unlockLeaseUsesRemaining--;
            if (_unlockLeaseUsesRemaining == 0)
                _unlockLeaseExpiresAt = 0;
            return true;
        }
    }

    internal void RevokeUnlockLease()
    {
        lock (_unlockLeaseGate)
        {
            _unlockLeaseUsesRemaining = 0;
            _unlockLeaseExpiresAt = 0;
        }
    }

    private async Task<bool> CopyCodeOnUiThreadAsync(
        NotificationCode candidate,
        bool showPopup,
        CancellationToken token,
        long eventAt,
        string trigger,
        bool bridge,
        Func<bool>? currentCard, uint? expectedSequence)
    {
        var owner = _session;
        if (owner is null || token.IsCancellationRequested) return false;
        if (eventAt == 0) eventAt = Stopwatch.GetTimestamp();
        bool Current() =>
            !token.IsCancellationRequested && owner == _session && !_sessionLocked && !_pausedByUser &&
            (!expectedSequence.HasValue || expectedSequence == _clipboardSequence()) &&
            eventAt >= _lastEventAt && (currentCard?.Invoke() ?? true) &&
            (bridge ? Preferences.AllowLocalBridgePipe : CanRead(owner));
        if (!Current()) return false;
        _lastEventAt = eventAt;
        if (_pending is not null)
        {
            _pending = null;
            Invalidated?.Invoke();
        }
        bool skipUnlock = currentCard is not null || candidate.BypassUnlockGate;
        if (Preferences.RequireUnlock && !skipUnlock)
        {
            if (TryConsumeUnlockLease())
            {
                trigger = $"{trigger} (Lease)";
            }
            else
            {
                if (eventAt != 0) LastEventToClipboard = Stopwatch.GetElapsedTime(eventAt, Stopwatch.GetTimestamp());
                LastCopyTrigger = trigger;
                LastStatusText = "Unlock required";
                _pending = new(candidate, owner, bridge);
                RaiseLockedCodeReceived(candidate.Code, candidate.Source);
                RaiseStateChanged();
                return true;
            }
        }
        var result = await _clipboard.TryCopyAsync(candidate.Code, Preferences.AutoClearClipboard, token, writtenAt =>
        {
            if (token.IsCancellationRequested || _sessionLocked) return;
            if (eventAt != 0) LastEventToClipboard = Stopwatch.GetElapsedTime(eventAt, writtenAt);
            LastCopyTrigger = trigger;
            LastCopiedCode = candidate.Code;
            _lastBridge = bridge;
            _lastSource = candidate.Source;
            _lastBypassUnlockGate = candidate.BypassUnlockGate;
            if (Preferences.ShowPopup && showPopup)
            {
                RaiseCodeCopied(candidate.Code, candidate.Source);
            }
            else
            {
                LastPopupOutcome = !Preferences.ShowPopup
                    ? "Popup disabled"
                    : "Popup skipped (stale)";
            }
            RaiseStateChanged();
        }, Current);
        if (_sessionLocked)
        {
            LastCopiedCode = null;
            _clipboard.ClearNowIfMatches(candidate.Code);
            return false;
        }
        return result.Success && !token.IsCancellationRequested;
    }

    internal void RaiseCodeCopied(string code, string source)
    {
        if (_disposed) return;
        void InvokeCore()
        {
            if (_disposed) return;
            try
            {
                CodeCopied?.Invoke(code, source);
            }
            catch (Exception ex)
            {
                LastPopupOutcome = $"Popup failed ({ex.GetType().Name})";
                BackgroundWork.Report("Show verification popup", ex);
                RaiseStateChanged();
            }
        }

        if (SynchronizationContext.Current == _uiContext) InvokeCore();
        else _uiContext.Post(_ => InvokeCore(), null);
    }

    internal void RaiseLockedCodeReceived(string code, string source)
    {
        if (_disposed) return;
        void InvokeCore()
        {
            if (_disposed) return;
            try
            {
                LockedCodeReceived?.Invoke(code, source);
            }
            catch (Exception ex)
            {
                LastPopupOutcome = $"Popup failed ({ex.GetType().Name})";
                BackgroundWork.Report("Show locked verification popup", ex);
                RaiseStateChanged();
            }
        }

        if (SynchronizationContext.Current == _uiContext) InvokeCore();
        else _uiContext.Post(_ => InvokeCore(), null);
    }

    private bool RememberNotification(uint id)
    {
        if (!_seen.Add(id)) return false;
        _seenOrder.Enqueue(id);
        while (_seenOrder.Count > SeenCapacity)
            _seen.Remove(_seenOrder.Dequeue());
        return true;
    }

    private static string ReadText(UserNotification notification)
    {
        var visual = notification.Notification?.Visual;
        if (visual is null) return string.Empty;

        var binding = visual.GetBinding(KnownNotificationBindings.ToastGeneric)
                      ?? visual.Bindings.FirstOrDefault();
        if (binding is null) return string.Empty;
        return string.Join(
            "\n",
            binding.GetTextElements()
                .Select(e => e.Text)
                .Where(t => !string.IsNullOrWhiteSpace(t)))
            .Trim();
    }

    private void RaiseStateChanged()
    {
        if (_disposed) return;
        if (SynchronizationContext.Current == _uiContext) StateChanged?.Invoke();
        else _uiContext.Post(_ => { if (!_disposed) StateChanged?.Invoke(); }, null);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _clipboard.AutoClearElapsed -= OnClipboardAutoClearElapsed;
        LastCopiedCode = null;
        lock (_bridgeGate)
        {
            StopLocalBridgeServerLocked();
        }
        StopMonitoring();
        _phoneLinkUia.Dispose();
        if (_ownsOutlookReader) _outlookReader.Dispose();
    }
}
