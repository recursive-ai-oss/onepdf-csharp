namespace OnePdf.Internal;

internal sealed partial class LaterContent
{
    /// <summary>
    /// The fields and widgets that hold a <c>/V</c> of their own in the newest revision and held none in the signed one, and
    /// the signature fields and widgets without a name that the signed revision does not have. Each with the number of its
    /// object, or of the nearest one above that has a number, else -1.
    /// </summary>
    public IEnumerable<(PdfDictionary Field, int Number)> NewForLocks()
    {
        if ((_signedFields ??= Reach(_signed, forNames: true)) is not { } signed || Reach(_current, forNames: true) is not { } current)
        {
            _cutShort = true;
            yield break;
        }

        // A dictionary written inside a list has no number: it is told by its name.
        var numbers = new HashSet<int>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        var nameless = new HashSet<int>();
        foreach (PdfDictionary d in signed.Reached)
        {
            _ct.ThrowIfCancellationRequested();
            if (d.Reference is { } held && IsNamelessSignature(_signed, d))
            {
                nameless.Add(held.Number);
            }

            if (Get(_signed, d, "V") is not (null or PdfNull))
            {
                if (d.Reference is { } r)
                {
                    numbers.Add(r.Number);
                }
                else
                {
                    names.Add(TitleIn(_signed, d));
                }
            }
        }

        foreach (PdfDictionary d in current.Reached)
        {
            _ct.ThrowIfCancellationRequested();
            WorkMeter.Charge(16);
            bool valued = Get(_current, d, "V") is not (null or PdfNull)
                && !(d.Reference is { } r ? numbers.Contains(r.Number) : names.Contains(TitleIn(_current, d)));
            if (!valued && !(IsNamelessSignature(_current, d) && !(d.Reference is { } n && nameless.Contains(n.Number))))
            {
                continue;
            }

            PdfDictionary? at = d;
            for (int i = 0; at is not null && at.Reference is null && i < MaxNameChain; i++)
            {
                at = Get(_current, at, "Parent") as PdfDictionary;
            }

            yield return (d, at?.Reference?.Number ?? -1);
        }
    }

    // A signature field or widget with no /T here or above: no name a lock could leave out.
    private static bool IsNamelessSignature(PdfRevision rev, PdfDictionary d)
    {
        PdfDictionary? at = d;
        for (int i = 0; at is not null && i < MaxNameChain; i++)
        {
            WorkMeter.Charge(16);
            if (Get(rev, at, "T") is PdfString)
            {
                return false;
            }

            at = Get(rev, at, "Parent") as PdfDictionary;
        }

        return Inherited(rev, d, "FT") is { } type && rev.Resolve(type) is PdfName { Value: "Sig" };
    }

    // The dictionary's own /T as written, or nothing. One that is very long is told by its length.
    private static string TitleIn(PdfRevision rev, PdfDictionary d)
    {
        if (Get(rev, d, "T") is not PdfString t)
        {
            return string.Empty;
        }

        WorkMeter.Charge(t.Bytes.Length);
        return t.Bytes.Length > MaxNameBytes ? "#" + t.Bytes.Length : Convert.ToHexString(t.Bytes.Span);
    }
}
