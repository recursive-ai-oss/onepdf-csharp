using System.Runtime.InteropServices;

namespace OnePdf.Internal;

/// <summary>
/// Counts the values (array elements and dictionary entries) of the parsed objects a document has in memory at the same
/// time, for <see cref="PdfLimits.MaxValues"/>. Each parsed object is tracked weakly by its outermost array or dictionary,
/// which those inside it refer to: it counts for as long as anything still refers to any of them, whether that is the object
/// cache, a list of the document or the caller. Only a full collection shows what is still held, so the running total
/// includes objects already let go until one is run.
/// </summary>
/// <remarks>
/// A collection runs when the total passes the limit, and after one the next waits until at least another quarter of the
/// limit has been read, so the cost is in proportion to what is read however close to the limit a document stays. What is
/// held can exceed the limit by that quarter and one object before it is noticed.
/// </remarks>
internal sealed class ValueLedger(long maximum, Action dropCached, DiagnosticBag diagnostics)
{
    private readonly List<(GCHandle Object, int Values)> _tracked = [];
    private readonly object _gate = new();
    private long _total;
    private readonly long limit = maximum;
    private long _checkAbove = maximum;

    ~ValueLedger()
    {
        foreach ((GCHandle handle, _) in _tracked)
        {
            handle.Free();
        }
    }

    /// <summary>Full collections run so far.</summary>
    public int Collections { get; private set; }

    private bool _reported;

    /// <summary>Adds an object's values; throws <see cref="PdfLimitException"/> when more than the limit would be held.</summary>
    public void Add(PdfObject parsed, int values, int objectNumber)
    {
        lock (_gate)
        {
            _tracked.Add((GCHandle.Alloc(parsed, GCHandleType.Weak), values));
            _total += values;
            if (_total > _checkAbove)
            {
                Collect();
                if (_total > limit)
                {
                    // What the cache alone keeps does not have to stay.
                    dropCached();
                    Collect();
                }

                bool over = _total > limit;
                if (over)
                {
                    // The object that does not fit is not handed out, so it does not count. It is the last one added,
                    // and still alive here.
                    _tracked[^1].Object.Free();
                    _tracked.RemoveAt(_tracked.Count - 1);
                    _total -= values;
                }

                _checkAbove = Math.Max(limit, _total + (limit / 4));
                if (over)
                {
                    var error = new PdfLimitException($"The objects held in memory would have more than {limit} values together (PdfLimits.MaxValues).") { ObjectNumber = objectNumber };
                    if (!_reported)
                    {
                        _reported = true;
                        diagnostics.ErrorThrownByCaller(error.Message + " The object was not read.", objectNumber);
                    }

                    throw error;
                }
            }
        }

        GC.KeepAlive(parsed);
    }

    private void Collect()
    {
        Collections++;
        GC.Collect();
        int kept = 0;
        _total = 0;
        for (int i = 0; i < _tracked.Count; i++)
        {
            (GCHandle handle, int values) = _tracked[i];
            if (handle.Target is null)
            {
                handle.Free();
            }
            else
            {
                _tracked[kept++] = (handle, values);
                _total += values;
            }
        }

        _tracked.RemoveRange(kept, _tracked.Count - kept);
    }
}
