using System.Collections.Concurrent;

namespace OtpClipboard;

/// <summary>
/// Single-threaded SynchronizationContext for the STA Win32 message loop.
/// Ensures WinRT callbacks, async continuations, and tray/popup operations run on the UI thread.
/// Adapted from wzp100/OtpClipboard (MIT).
/// </summary>
internal sealed class BackgroundDispatcher : SynchronizationContext, IDisposable
{
    private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State, TaskCompletionSource? Completion)> _operations = new();
    private readonly AutoResetEvent _wake = new(false);
    private bool _disposed;

    public WaitHandle WaitHandle => _wake;

    public override void Post(SendOrPostCallback callback, object? state) => Enqueue(callback, state, null);

    public override void Send(SendOrPostCallback callback, object? state)
    {
        ArgumentNullException.ThrowIfNull(callback);
        if (Current == this)
        {
            callback(state);
            return;
        }

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(callback, state, completion);
        completion.Task.Wait();
    }

    private void Enqueue(SendOrPostCallback callback, object? state, TaskCompletionSource? completion)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (_wake)
        {
            if (_disposed)
            {
                completion?.SetCanceled();
                return;
            }
            _operations.Enqueue((callback, state, completion));
            _wake.Set();
        }
    }

    public void Drain()
    {
        while (_operations.TryDequeue(out var item))
        {
            try
            {
                item.Callback(item.State);
                item.Completion?.SetResult();
            }
            catch (Exception ex)
            {
                if (item.Completion is null) BackgroundWork.Report("Dispatcher callback", ex);
                else item.Completion.SetException(ex);
            }
        }
    }

    public void Dispose()
    {
        lock (_wake)
        {
            if (_disposed) return;
            _disposed = true;
            _wake.Dispose();
            while (_operations.TryDequeue(out var item)) item.Completion?.SetCanceled();
        }
    }
}
