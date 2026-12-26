using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;

namespace OtpClipboard.Services;

// Keep WinRT activation lazy. Opening setup or choosing only the pipe needs no listener.
internal interface INotificationFeed
{
    UserNotificationListenerAccessStatus GetAccessStatus();
    Task RequestAccessAsync();
    void Subscribe(Action<uint> added);
    void Unsubscribe();
    UserNotification? GetNotification(uint id);
    Task<IReadOnlyList<UserNotification>> GetToastsAsync();
}

internal sealed class NotificationFeed : INotificationFeed
{
    private UserNotificationListener? _listener;
    private UserNotificationListener Listener => _listener ??= UserNotificationListener.Current;
    private Action<uint>? _added;

    public UserNotificationListenerAccessStatus GetAccessStatus() => Listener.GetAccessStatus();
    public async Task RequestAccessAsync() => await Listener.RequestAccessAsync();
    public UserNotification? GetNotification(uint id) => Listener.GetNotification(id);
    public async Task<IReadOnlyList<UserNotification>> GetToastsAsync() =>
        await Listener.GetNotificationsAsync(NotificationKinds.Toast);

    public void Subscribe(Action<uint> added)
    {
        _added = added;
        Listener.NotificationChanged += Changed;
    }

    public void Unsubscribe()
    {
        _added = null;
        Listener.NotificationChanged -= Changed;
    }

    private void Changed(UserNotificationListener sender, UserNotificationChangedEventArgs args)
    {
        if (args.ChangeKind == UserNotificationChangedKind.Added)
            _added?.Invoke(args.UserNotificationId);
    }
}
