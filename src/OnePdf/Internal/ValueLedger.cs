using System.Runtime.InteropServices;

namespace OnePdf.Internal;

/// <summary>
/// Counts the values (array elements and dictionary entries) of the parsed objects a document has in memory at the same
/// time, and the bytes of their strings and names, for <see cref="PdfLimits.MaxValues"/>. Each parsed object is tracked weakly by its outermost array or dictionary,
/// which those inside it refer to: it counts for as long as anything still refers to any of them, whether that is the object
/// cache, a list of the document or the caller. Only a full collection shows what is still held, so the running total
/// includes objects already let go until one is run.
/// </summary>
/// <remarks>
/// A collection, with the object cache emptied first, runs when the total passes the limit, and after one the next waits until at least another quarter of the
/// limit has been read, so the cost is in proportion to what is read however close to the limit a document stays. Nothing
/// is watched until the document has read an eighth of a limit in all. What is held can exceed a limit by these two shares
/// and one object before it is noticed. After a refusal there is no such slack until a collection shows the held objects
/// below three quarters of the limits: only small objects are read past what was then held, a sixteenth of a limit more.
/// </remarks>
internal sealed class ValueLedger(long maximum, ObjectCache cache, DiagnosticBag diagnostics)
{
    private const int TextBytesPerValue = 32;

    // The first eighth of each limit is read without watching it: what is held can pass a limit by that much more.
    private const int UnwatchedShare = 8;

    // While full, at least this share of a limit is read between two collections.
    private const int CollectShareWhenFull = 16;

    // What counts as a small object while full.
    private const int SmallValues = 256;
    private const int SmallTextBytes = 8192;

    /// <summary>The bytes of strings and names that <paramref name="values"/> allow.</summary>
    public static long TextBytesFor(long values) => values > long.MaxValue / TextBytesPerValue ? long.MaxValue : values * TextBytesPerValue;

    // Its own finalizable object, so that a dropped document does not keep its cache alive until a finalizer has run.
    private sealed class Handles : List<(GCHandle Object, int Values, long TextBytes)>
    {
        ~Handles()
        {
            foreach ((GCHandle handle, _, _) in this)
            {
                handle.Free();
            }
        }
    }

    // Null while the document has read so little that nothing needs watching: most documents never read more.
    private Handles? _tracked;
    private long _read;
    private long _readText;
    private readonly object _gate = new();
    private long _total;
    private readonly long limit = maximum;
    private long _checkAbove = maximum;
    private long _text;
    private readonly long _textLimit = TextBytesFor(maximum);
    private long _textCheckAbove = TextBytesFor(maximum);

    /// <summary>Full collections run so far.</summary>
    public int Collections { get; private set; }

    private bool _reported;

    // Set by a refusal, until a collection shows the held objects well below both limits. While it is set nothing is
    // admitted past a limit, so a caller that goes on after the error cannot hold more and more.
    private bool _full;

    // What was held when it became full; small objects are measured from there.
    private long _heldValues;
    private long _heldText;

    // Read since the last collection, refused objects included: what paces the collections while full.
    private long _sinceValues;
    private long _sinceText;

    /// <summary>Adds an object; throws <see cref="PdfLimitException"/> when more than a limit would be held.</summary>
    public void Add(PdfObject parsed, int values, long textBytes, int objectNumber)
    {
        lock (_gate)
        {
            if (_tracked is null)
            {
                _read += values;
                _readText += textBytes;
                if (_read <= limit / UnwatchedShare && _readText <= _textLimit / UnwatchedShare)
                {
                    return;
                }

                _tracked = [];
            }

            _tracked.Add((GCHandle.Alloc(parsed, GCHandleType.Weak), values, textBytes));
            _total += values;
            _text += textBytes;
            _sinceValues += values;
            _sinceText += textBytes;
            // Small objects may go a little past a limit while full, so that a document that refused a large one can still
            // be read; what they add is bounded by the same share.
            bool small = _full && values <= SmallValues && textBytes <= SmallTextBytes;
            long valueBound = small ? Math.Max(limit, _heldValues) + (limit / CollectShareWhenFull) : limit;
            long textBound = small ? Math.Max(_textLimit, _heldText) + (_textLimit / CollectShareWhenFull) : _textLimit;
            if (small ? _total > valueBound || _text > textBound : _total > _checkAbove || _text > _textCheckAbove)
            {
                // While full, a collection is run only after enough has been read since the last one; until then what
                // does not fit the count as it stands is refused.
                if (_full && _sinceValues < limit / CollectShareWhenFull && _sinceText < _textLimit / CollectShareWhenFull)
                {
                    Refuse(values, textBytes, objectNumber);
                }

                // What the cache alone keeps does not have to stay, and one collection then shows the rest.
                cache.Drop(static v => v is PdfObject);
                Collect();

                if (_total > valueBound || _text > textBound)
                {
                    // Measured once, on becoming full: moved by every refusal it would let small objects add up without end.
                    if (!_full)
                    {
                        _full = true;
                        _heldValues = _total - values;
                        _heldText = _text - textBytes;
                    }

                    Refuse(values, textBytes, objectNumber);
                }

                _full = _full && (_total > limit - (limit / 4) || _text > _textLimit - (_textLimit / 4));
                _checkAbove = _full ? limit : Math.Max(limit, _total + (limit / 4));
                _textCheckAbove = _full ? _textLimit : Math.Max(_textLimit, _text + (_textLimit / 4));
            }
        }

        GC.KeepAlive(parsed);
    }

    // The object that does not fit is not handed out, so it does not count. It is the last one added, and still alive.
    private void Refuse(int values, long textBytes, int objectNumber)
    {
        _tracked![^1].Object.Free();
        _tracked.RemoveAt(_tracked.Count - 1);
        string over = _total > limit ? $"The objects held in memory would have more than {limit} values together (PdfLimits.MaxValues)."
            : Lexer.TooMuchText(_textLimit);
        _total -= values;
        _text -= textBytes;
        bool alone = values > limit || textBytes > _textLimit;
        _checkAbove = limit;
        _textCheckAbove = _textLimit;
        var error = new PdfLimitException(over) { ObjectNumber = objectNumber, OverHeld = true, PerObject = alone };
        if (!_reported)
        {
            _reported = true;
            diagnostics.ErrorThrownByCaller(error.Message + " The object was not read.", objectNumber);
        }

        WorkMeter.Refuse(over);
        throw error;
    }

    private void Collect()
    {
        Handles tracked = _tracked!;
        Collections++;
        _sinceValues = 0;
        _sinceText = 0;
        GC.Collect();
        int kept = 0;
        _total = 0;
        _text = 0;
        for (int i = 0; i < tracked.Count; i++)
        {
            (GCHandle handle, int values, long textBytes) = tracked[i];
            if (handle.Target is null)
            {
                handle.Free();
            }
            else
            {
                tracked[kept++] = (handle, values, textBytes);
                _total += values;
                _text += textBytes;
            }
        }

        tracked.RemoveRange(kept, tracked.Count - kept);
    }
}
