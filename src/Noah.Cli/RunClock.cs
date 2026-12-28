namespace Noah.Cli;

/// <summary>Time since Noah was opened, leaving out any time spent stopped.</summary>
internal sealed class RunClock(TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly long _openedAt = (clock ?? TimeProvider.System).GetTimestamp();
    private TimeSpan _skipped;
    private long? _stoppedAt;

    public bool Stopped => _stoppedAt is not null;

    public TimeSpan Elapsed
        => _clock.GetElapsedTime(_openedAt, _stoppedAt ?? _clock.GetTimestamp()) - _skipped;

    public void Stop() => _stoppedAt ??= _clock.GetTimestamp();

    public void Resume()
    {
        if (_stoppedAt is not { } stoppedAt) return;
        _skipped += _clock.GetElapsedTime(stoppedAt);
        _stoppedAt = null;
    }
}
