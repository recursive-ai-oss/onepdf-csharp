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
/// and one object before it is noticed.
/// </remarks>
internal sealed class ValueLedger(long maximum, ObjectCache cache, DiagnosticBag diagnostics)
{
    private const int TextBytesPerValue = 32;

    // The first eighth of each limit is read without watching it: what is held can pass a limit by that much more.
    private const int UnwatchedShare = 8;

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
            if (_total > _checkAbove || _text > _textCheckAbove)
            {
                // What the cache alone keeps does not have to stay, and one collection then shows the rest.
                cache.Drop(static v => v is PdfObject);
                Collect();

                string? over = _total > limit ? $"The objects held in memory would have more than {limit} values together (PdfLimits.MaxValues)."
                    : _text > _textLimit ? Lexer.TooMuchText(_textLimit)
                    : null;
                if (over is not null)
                {
                    // The object that does not fit is not handed out, so it does not count. It is the last one added,
                    // and still alive here.
                    _tracked[^1].Object.Free();
                    _tracked.RemoveAt(_tracked.Count - 1);
                    _total -= values;
                    _text -= textBytes;
                }

                _checkAbove = Math.Max(limit, _total + (limit / 4));
                _textCheckAbove = Math.Max(_textLimit, _text + (_textLimit / 4));
                if (over is not null)
                {
                    var error = new PdfLimitException(over) { ObjectNumber = objectNumber };
                    if (!_reported)
                    {
                        _reported = true;
                        diagnostics.ErrorThrownByCaller(error.Message + " The object was not read.", objectNumber);
                    }

                    WorkMeter.Refuse(over);
                    throw error;
                }
            }
        }

        GC.KeepAlive(parsed);
    }

    private void Collect()
    {
        Handles tracked = _tracked!;
        Collections++;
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
