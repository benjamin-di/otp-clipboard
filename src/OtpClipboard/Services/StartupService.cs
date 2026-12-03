using Windows.ApplicationModel;

namespace OtpClipboard.Services;

public sealed record StartupStatus(StartupTaskState? State, bool Succeeded, string Message)
{
    public bool? IsEnabled => State switch
    {
        StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy => true,
        StartupTaskState.Disabled or StartupTaskState.DisabledByUser or StartupTaskState.DisabledByPolicy => false,
        _ => null,
    };

    public bool CanChange => State is StartupTaskState.Enabled or StartupTaskState.Disabled;
}

/// <summary>
/// Manages the packaged Windows StartupTask ("OtpClipboardStartup").
/// Adapted from wzp100/OtpClipboard (MIT).
/// </summary>
public static class StartupService
{
    public const string TaskId = "OtpClipboardStartup";
    private static readonly SemaphoreSlim ChangeGate = new(1, 1);

    public static async Task<StartupStatus> QueryAsync()
    {
        try
        {
            var task = await StartupTask.GetAsync(TaskId);
            return Describe(task.State);
        }
        catch (Exception ex)
        {
            return new StartupStatus(null, false, $"Failed to query startup task: {ex.Message}");
        }
    }

    public static async Task<StartupStatus> SetEnabledAsync(bool enabled)
    {
        await ChangeGate.WaitAsync();
        try
        {
            var task = await StartupTask.GetAsync(TaskId);
            StartupTaskState state = task.State;

            if (enabled && state == StartupTaskState.Disabled)
            {
                state = await task.RequestEnableAsync();
            }
            else if (!enabled && state == StartupTaskState.Enabled)
            {
                task.Disable();
                state = (await StartupTask.GetAsync(TaskId)).State;
            }

            var status = Describe(state);
            bool succeeded = status.IsEnabled == enabled;
            return status with
            {
                Succeeded = succeeded,
                Message = !succeeded && state == StartupTaskState.Disabled
                    ? "Windows did not enable Start with Windows."
                    : status.Message,
            };
        }
        catch (Exception ex)
        {
            return new StartupStatus(null, false, $"Failed to update startup task: {ex.Message}");
        }
        finally
        {
            ChangeGate.Release();
        }
    }

    private static StartupStatus Describe(StartupTaskState state) => new(state, true, state switch
    {
        StartupTaskState.Disabled => "Start with Windows is disabled.",
        StartupTaskState.Enabled => "Start with Windows is enabled.",
        StartupTaskState.DisabledByUser => "Start with Windows was disabled in Windows Settings > Apps > Startup.",
        StartupTaskState.DisabledByPolicy => "Start with Windows is disabled by policy.",
        StartupTaskState.EnabledByPolicy => "Start with Windows is enforced by policy.",
        _ => "Unknown startup task state.",
    });
}
