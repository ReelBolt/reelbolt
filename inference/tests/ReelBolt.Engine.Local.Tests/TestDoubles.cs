namespace ReelBolt.Engine.Local.Tests;

internal sealed class FakeSource : IChangeSource
{
    public event Action<string>? Changed;

    public void Raise(string path) => Changed?.Invoke(path);

    public void Dispose()
    {
    }
}

internal sealed class FakeClock : IClock
{
    private readonly List<(DateTimeOffset Due, TaskCompletionSource Source)> _waiters = [];
    private readonly List<(int Count, TaskCompletionSource Source)> _countWaiters = [];
    private DateTimeOffset _now = DateTimeOffset.UnixEpoch;

    public DateTimeOffset Now
    {
        get
        {
            lock (_waiters)
            {
                return _now;
            }
        }
    }

    public int Pending
    {
        get
        {
            lock (_waiters)
            {
                return _waiters.Count;
            }
        }
    }

    public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cancellationToken.Register(() => source.TrySetCanceled(cancellationToken));
        List<TaskCompletionSource> reached;
        lock (_waiters)
        {
            _waiters.Add((_now + delay, source));
            reached = _countWaiters.Where(w => _waiters.Count >= w.Count).Select(w => w.Source).ToList();
            _countWaiters.RemoveAll(w => _waiters.Count >= w.Count);
        }

        reached.ForEach(s => s.TrySetResult());
        return source.Task;
    }

    public Task WhenPendingAsync(int count)
    {
        lock (_waiters)
        {
            if (_waiters.Count >= count)
            {
                return Task.CompletedTask;
            }

            var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _countWaiters.Add((count, source));
            return source.Task;
        }
    }

    public void Advance(TimeSpan span)
    {
        List<TaskCompletionSource> due;
        lock (_waiters)
        {
            _now += span;
            due = _waiters.Where(w => w.Due <= _now).Select(w => w.Source).ToList();
            _waiters.RemoveAll(w => w.Due <= _now);
        }

        due.ForEach(s => s.TrySetResult());
    }
}
