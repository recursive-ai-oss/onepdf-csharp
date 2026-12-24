using System.Runtime.ExceptionServices;

namespace OnePdf.Internal;

/// <summary>
/// A value made on first use, once, whichever thread asks, like <see cref="Lazy{T}"/>; a failure is remembered too. The
/// exceptions are those that depend on the moment: more being held than <see cref="PdfLimits.MaxValues"/> allows, and the
/// work budget of a signature check running out. The next use tries again after those.
/// </summary>
internal sealed class Once<T>(Func<T> make)
{
    private readonly object _gate = new();
    private Func<T>? _make = make;
    private ExceptionDispatchInfo? _failed;
    private T _value = default!;
    private bool _running;
    private volatile bool _done;

    public bool IsValueCreated => _done;

    public T Value
    {
        get
        {
            if (_done)
            {
                return _value;
            }

            lock (_gate)
            {
                if (!_done)
                {
                    _failed?.Throw();
                    if (_running)
                    {
                        throw new InvalidOperationException("The value is needed to make itself.");
                    }

                    _running = true;
                    try
                    {
                        _value = _make!();
                        _make = null;
                        _done = true;
                    }
                    catch (Exception e) when (e is not (PdfLimitException { Passing: true } or WorkBudgetException or OperationCanceledException))
                    {
                        _failed = ExceptionDispatchInfo.Capture(e);
                        throw;
                    }
                    finally
                    {
                        _running = false;
                    }
                }

                return _value;
            }
        }
    }
}
