namespace ReelBolt.Engine.Local;

/// <summary>Deletes timelines whose 30 day trash window has passed, a bounded batch at a time: first after <see cref="StartupDelay"/>, then every <see cref="Interval"/>, and after a failed pass again with a growing delay. No failure stops it.</summary>
public sealed class TimelineTrashPurger(
    TimelineStore timelines,
    IClock clock,
    Action<int>? purged = null,
    Action<string>? log = null,
    Func<DateTimeOffset, int, Action, int>? step = null)
{
    public const int BatchSize = 50;
    public const int Failed = -1;

    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);
    public static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(30);

    private bool _reportedUnreadable;

    public int PurgeDue()
    {
        var total = 0;
        int batch;
        do
        {
            batch = (step ?? Default)(clock.Now, BatchSize, ReportUnreadable);
            total += batch;
        }
        while (batch == BatchSize);

        return total;
    }

    public Task RunAsync(CancellationToken cancellationToken)
    {
        var first = clock.DelayAsync(StartupDelay, cancellationToken);
        return LoopAsync(first, cancellationToken);
    }

    private async Task LoopAsync(Task wait, CancellationToken cancellationToken)
    {
        var failures = 0;
        while (true)
        {
            try
            {
                await wait.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            var result = Failed;
            try
            {
                result = PurgeDue();
                failures = 0;
            }
            catch (Exception exception)
            {
                failures++;
                log?.Invoke($"trash purge failed ({exception.GetType().Name}); retrying later");
            }

            var next = result == Failed ? Backoff(failures) : Interval;
            try
            {
                wait = clock.DelayAsync(next, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                purged?.Invoke(result);
            }
            catch (Exception)
            {
            }
        }
    }

    private static TimeSpan Backoff(int failures) =>
        TimeSpan.FromTicks(Math.Min(Interval.Ticks, FirstRetry.Ticks << Math.Min(failures - 1, 7)));

    private int Default(DateTimeOffset now, int limit, Action unreadable) => timelines.PurgeExpired(now, limit, unreadable);

    private void ReportUnreadable()
    {
        if (_reportedUnreadable)
        {
            return;
        }

        _reportedUnreadable = true;
        log?.Invoke("trash purge skipped a row with an unreadable deletion time");
    }
}
