namespace OnePdf.Internal;

/// <summary>Thrown when a <see cref="WorkMeter"/> runs out. Not a <see cref="PdfException"/>: no handler for damaged input may take it.</summary>
internal sealed class WorkBudgetException : Exception
{
}

/// <summary>
/// Counts the bytes that loading objects decodes and parses on this thread, for as long as the meter is in place, and stops the
/// work when they pass a budget. A load is charged each time it runs, so an object dropped from the cache and read again is
/// paid for again; an object found in the cache costs nothing. Cancellation is looked at after each charge.
/// </summary>
internal sealed class WorkMeter : IDisposable
{
    [ThreadStatic]
    private static WorkMeter? _current;

    private readonly WorkMeter? _outer;
    private readonly long _budget;
    private readonly CancellationToken _ct;

    public WorkMeter(long budget, CancellationToken ct)
    {
        _budget = budget;
        _ct = ct;
        _outer = _current;
        _current = this;
    }

    public long Used { get; private set; }

    public bool Exhausted => Used > _budget || Refusal is not null;

    /// <summary>Why the work stopped on an object over a limit; null when none was met.</summary>
    public string? Refusal { get; private set; }

    /// <summary>
    /// Ends the metered work, if there is any, because it needs an object that a limit refuses. It could not come to a result
    /// without it, and going on would read one such object after another.
    /// </summary>
    public static void Refuse(string why)
    {
        if (_current is { } meter && meter._budget != long.MaxValue)
        {
            meter.Refusal = why;
            throw new WorkBudgetException();
        }
    }

    /// <summary>What the meter in force on this thread has counted, or 0 without one.</summary>
    public static long UsedSoFar => _current?.Used ?? 0;

    public static void Charge(long bytes)
    {
        if (_current is { } meter)
        {
            meter.Used += bytes;
            if (meter.Exhausted)
            {
                throw new WorkBudgetException();
            }

            meter._ct.ThrowIfCancellationRequested();
        }
    }

    public void Dispose() => _current = _outer;
}
