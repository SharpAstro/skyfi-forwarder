using Microsoft.Extensions.Time.Testing;

namespace SkyFi.Forwarder.Tests;

/// <summary>
/// A clock that stands still until told to move, and that knows who waits on it. Moved before the code under test has
/// started its timer, or just as that timer is given up for another, a clock moves for nothing and the test hangs.
/// </summary>
internal sealed class TestClock : FakeTimeProvider
{
    private readonly Lock _gate = new();
    private readonly List<Timer> _running = [];
    private TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Moves the clock until a timer of this length has gone off, waiting for one to be started if need be.</summary>
    public async Task LetPassAsync(TimeSpan due)
    {
        while (true)
        {
            Timer? timer;
            Task started;
            lock (_gate)
            {
                timer = _running.Find(running => running.Due == due);
                started = _started.Task;
            }

            if (timer is null)
            {
                await started.WaitAsync(TestContext.Current.CancellationToken);
                continue;
            }

            // Runs the callbacks before it returns.
            Advance(due);
            if (timer.WentOff)
            {
                return;
            }
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new Timer(this, dueTime);
        timer.Inner = base.CreateTimer(
            _ =>
            {
                timer.WentOff = true;
                Stop(timer);
                callback(state);
            },
            null, dueTime, period);
        lock (_gate)
        {
            _running.Add(timer);
            _started.SetResult();
            _started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        return timer;
    }

    private void Stop(Timer timer)
    {
        lock (_gate)
        {
            _running.Remove(timer);
        }
    }

    private sealed class Timer(TestClock clock, TimeSpan due) : ITimer
    {
        private volatile bool _wentOff;

        public TimeSpan Due => due;

        public ITimer? Inner { get; set; }

        public bool WentOff
        {
            get => _wentOff;
            set => _wentOff = value;
        }

        public bool Change(TimeSpan dueTime, TimeSpan period) => Inner?.Change(dueTime, period) ?? false;

        public void Dispose()
        {
            clock.Stop(this);
            Inner?.Dispose();
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
