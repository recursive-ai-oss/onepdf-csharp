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

            if (Get(rev, d, "V") is { } value and not PdfNull && !IsValueOfType(rev, value, TypeAbove(fields, d)))
            {
                yield return (number, "V");
            }
        }
    }

    // The nearest /FT from the dictionary up, by /Parent or else by the field that lists it.
    private static string? TypeAbove(Fields fields, PdfDictionary d)
    {
        PdfDictionary? current = d;
        for (int i = 0; current is not null && i < MaxNameChain; i++)
        {
            if (Name(fields.Revision, current, "FT") is { } type)
            {
                return type;
            }

            current = Get(fields.Revision, current, "Parent") as PdfDictionary
                ?? (fields.Listers.TryGetValue(Identity(current), out List<PdfDictionary>? listers) ? listers[0] : null);
        }

        return null;
    }

    // ISO 32000-2 12.7.5: what a value may be for each type of field. A button's value is also taken as a string, as some
    // software writes it.
    private static bool IsValueOfType(PdfRevision rev, PdfObject value, string? type) => type switch
    {
        "Tx" => value is PdfString or PdfStream,
        "Ch" => value is PdfString || IsStringList(rev, value),
        "Btn" => value is PdfName or PdfString,
        "Sig" => value is PdfDictionary,
        _ => value is PdfString or PdfStream or PdfName or PdfDictionary || IsStringList(rev, value),
    };

    private static bool IsStringList(PdfRevision rev, PdfObject value)
    {
        if (value is not PdfArray a)
        {
            return false;
        }

        WorkMeter.Charge(16L * a.Count); // many fields may share one list
        for (int i = 0; i < a.Count; i++)
        {
            if (rev.Resolve(a.GetRaw(i)) is not PdfString)
            {
                return false;
            }
        }

        return true;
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
