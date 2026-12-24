namespace OnePdf.Internal;

// Readers make different things of an entry that is not of its type (ISO 32000-2 Tables 226, 228 and 166). So once a value or
// an entry of the form may have changed, no field or widget, of the signed revision or the newest one, may hold one.
internal sealed partial class LaterContent
{
    /// <summary>Why the check cannot rely on the fields as they are written; null when every entry is of its type.</summary>
    public string? WrongEntryType()
    {
        foreach (PdfRevision rev in (PdfRevision[])[_signed, _current])
        {
            foreach ((int number, string entry) in WrongEntries(rev))
            {
                return entry.Length == 0
                    ? $"the fields cannot all be read ({RepairKinds.EntryType})"
                    : $"an object the check relies on can only be read with repair (object {number}, /{entry}; {RepairKinds.EntryType})";
            }
        }

        return null;
    }

    // Each with the object number, or -1 for one written inside another and for fields that cannot be reached.
    internal IEnumerable<(int Number, string Entry)> WrongEntries(PdfRevision rev)
    {
        if (Reach(rev, forNames: true) is not { } fields)
        {
            yield return (-1, string.Empty);
            yield break;
        }

        var seen = new HashSet<object>();
        foreach (PdfDictionary d in fields.Reached)
        {
            _ct.ThrowIfCancellationRequested();
            if (!seen.Add(Identity(d)))
            {
                continue;
            }

            WorkMeter.Charge(128);
            int number = d.Reference?.Number ?? -1;

            // An entry that resolves to null or to a missing object is absent (ISO 32000-2 7.3.9, 7.3.10).
            bool Is<T>(string key)
                where T : PdfObject => Get(rev, d, key) is null or T;
            if (!Is<PdfString>("T"))
            {
                yield return (number, "T");
            }

            if (!Is<PdfName>("FT"))
            {
                yield return (number, "FT");
            }

            if (!Is<PdfInteger>("Ff"))
            {
                yield return (number, "Ff");
            }

            if (!Is<PdfInteger>("MaxLen"))
            {
                yield return (number, "MaxLen");
            }

            if (!Is<PdfInteger>("Q"))
            {
                yield return (number, "Q");
            }

            if (!Is<PdfArray>("Kids") || !HoldsDictionaries(rev, Get(rev, d, "Kids") as PdfArray))
            {
                yield return (number, "Kids");
            }

            if (!Is<PdfDictionary>("Parent"))
            {
                yield return (number, "Parent");
            }

            if (!Is<PdfDictionary>("AP"))
            {
                yield return (number, "AP");
            }

            if (!Is<PdfString>("DA"))
            {
                yield return (number, "DA");
            }
        }
    }

    private static bool HoldsDictionaries(PdfRevision rev, PdfArray? kids)
    {
        WorkMeter.Charge(16L * (kids?.Count ?? 0));
        for (int i = 0; i < (kids?.Count ?? 0); i++)
        {
            if (rev.Resolve(kids!.GetRaw(i)) is not (null or PdfDictionary))
            {
                return false;
            }
        }

        return true;
    }
}
