namespace SideSpan.Host.Services;

/// <summary>
/// Enforces single-instance execution using a named mutex and raises an activation event
/// so launching a second instance brings the existing window to the foreground.
/// Isolated modes (--self-test / --preview-capture) pass unique names to avoid interfering with live runs.
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _activateEvent;
    private readonly bool _ownsMutex;
    private CancellationTokenSource? _listenCts;
    private Task? _listenTask;

    public SingleInstanceGuard(
        string mutexName = @"Local\SideSpanHostSingleInstance",
        string eventName = @"Local\SideSpanHostActivateWindow")
    {
        _mutex = new Mutex(initiallyOwned: true, mutexName, out _ownsMutex);
        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, eventName);
    }

    public bool IsPrimaryInstance => _ownsMutex;

    public void SignalExistingInstance()
    {
        try { _activateEvent.Set(); } catch { }
    }

    public void StartListening(Action onActivate)
    {
        if (!_ownsMutex || _listenTask != null)
            return;

        _listenCts = new CancellationTokenSource();
        var ct = _listenCts.Token;
        _listenTask = Task.Run(() =>
        {
            WaitHandle[] handles = [_activateEvent, ct.WaitHandle];
            while (!ct.IsCancellationRequested)
            {
                int idx = WaitHandle.WaitAny(handles);
                if (idx == 0)
                    onActivate();
                else
                    break;
            }
        }, ct);
    }

    public void Dispose()
    {
        _listenCts?.Cancel();
        try { _listenTask?.Wait(500); } catch { }
        _listenCts?.Dispose();
        _activateEvent.Dispose();
        if (_ownsMutex)
        {
            try { _mutex.ReleaseMutex(); } catch { }
        }
        _mutex.Dispose();
    }
}
