namespace LLMAutocorrect.Logging;

internal readonly record struct InputActivityTiming(long? KeyboardHookAgeMs, long? InputWorkerAgeMs, long? WindowsResumeAgeMs)
{
    internal void AddTo(IDictionary<string, object?> fields)
    {
        fields["KeyboardHookAgeMs"] = KeyboardHookAgeMs;
        fields["InputWorkerAgeMs"] = InputWorkerAgeMs;
        fields["WindowsResumeAgeMs"] = WindowsResumeAgeMs;
    }
}

// Timing only: never retain the key, character, active window title, or editor contents.
internal sealed class InputActivityTracker(Func<long>? getTicks = null)
{
    internal const long IdleThresholdMs = 60_000;
    private readonly Func<long> _getTicks = getTicks ?? (() => Environment.TickCount64);
    private long _lastKeyboardHook = -1;
    private long _lastInputWorker = -1;
    private long _lastWindowsResume = -1;
    // Only the single-reader input worker reads or writes this field.
    private long _reportedWindowsResume = -1;

    internal void SawKeyboardHook() => Volatile.Write(ref _lastKeyboardHook, _getTicks());
    internal void SawWindowsResume() => Volatile.Write(ref _lastWindowsResume, _getTicks());
    internal InputActivityTiming Snapshot() => Snapshot(_getTicks(), Volatile.Read(ref _lastInputWorker),
        Volatile.Read(ref _lastWindowsResume));

    internal string? ProcessedKeyboardInput(out InputActivityTiming timing)
    {
        var now = _getTicks();
        var previous = Interlocked.Exchange(ref _lastInputWorker, now);
        var resume = Volatile.Read(ref _lastWindowsResume);
        timing = Snapshot(now, previous, resume);
        if (resume >= 0 && resume != _reportedWindowsResume)
        {
            _reportedWindowsResume = resume;
            return "after-windows-resume";
        }
        if (previous < 0) return "first-input";
        return now - previous >= IdleThresholdMs ? "after-keyboard-idle" : null;
    }

    private InputActivityTiming Snapshot(long now, long previous, long resume) =>
        new(Age(now, Volatile.Read(ref _lastKeyboardHook)), Age(now, previous), Age(now, resume));

    private static long? Age(long now, long stamp) => stamp < 0 ? null : Math.Max(0, now - stamp);
}
