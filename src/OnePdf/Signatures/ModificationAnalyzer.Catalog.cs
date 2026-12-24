namespace OnePdf.Internal;

// Catalog entries that a later update may add to without changing what a page shows.
internal static partial class ModificationAnalyzer
{
    // A developer entry is a dictionary, or an array of them, above scalar values; nothing honest nests deeper.
    private const int MaxExtensionDepth = 4;

    /// <summary>
    /// Whether the extensions dictionary only gained developer entries: every entry it had when signed is still equal, and each
    /// new one has the form of ISO 32000-2 7.12. ETSI EN 319 142-1 5.6 asks a program that adds long-term validation to declare
    /// /ESIC this way, also after a signature.
    /// </summary>
    internal static bool OnlyAddsExtensions(PdfRevision signed, PdfObject? before, PdfRevision current, PdfObject? after)
    {
        PdfObject? x = Present(signed.Resolve(before));
        if (Present(current.Resolve(after)) is not PdfDictionary y || (x is not null && x is not PdfDictionary))
        {
            return false;
        }

        var had = x as PdfDictionary;
        bool added = had is null;
        if (had is not null)
        {
            foreach (KeyValuePair<string, PdfObject> kv in had.Entries)
            {
                WorkMeter.Charge(16);
                if (Present(signed.Resolve(kv.Value)) is not { } value)
                {
                    continue;
                }

                if (y.GetRaw(kv.Key) is not { } now || !SameValue(signed, value, current, now, 0))
                {
                    return false;
                }
            }
        }

        foreach (KeyValuePair<string, PdfObject> kv in y.Entries)
        {
            WorkMeter.Charge(16);
            if (Present(current.Resolve(kv.Value)) is not { } value)
            {
                continue;
            }

            if (had?.GetRaw(kv.Key) is { } old && Present(signed.Resolve(old)) is not null)
            {
                continue;
            }

            if (kv.Key == "Type" ? value is not PdfName { Value: "Extensions" } : !IsDeveloperEntry(current, value))
            {
                return false;
            }

            added = true;
        }

        return added;
    }

    /// <summary>
    /// Whether the catalog's <c>/Version</c> names a version (ISO 32000-2 7.7.2) that is not below the one that held when
    /// signed: the higher of the header's and the signed catalog's. A program that adds to a file may have to raise it.
    /// </summary>
    internal static bool KeepsOrRaisesVersion(string? header, PdfRevision signed, PdfObject? before, PdfRevision current, PdfObject? after)
    {
        PdfObject? x = Present(signed.Resolve(before));
        if (Present(current.Resolve(after)) is not PdfName { Value: "1.0" or "1.1" or "1.2" or "1.3" or "1.4" or "1.5" or "1.6" or "1.7" or "2.0" } version
            || (x is not null && x is not PdfName))
        {
            return false;
        }

        string held = header ?? string.Empty;
        if (x is PdfName had && string.CompareOrdinal(had.Value, held) > 0)
        {
            held = had.Value;
        }

        return held.Length > 0 && string.CompareOrdinal(version.Value, held) >= 0;
    }

    private static bool IsDeveloperEntry(PdfRevision rev, PdfObject value)
    {
        if (value is not PdfArray a)
        {
            return IsDeveloperDictionary(rev, value);
        }

        for (int i = 0; i < a.Count; i++)
        {
            WorkMeter.Charge(16);
            if (rev.Resolve(a.GetRaw(i)) is not { } one || !IsDeveloperDictionary(rev, one))
            {
                return false;
            }
        }

        return true;
    }

    // ISO 32000-2 Table 49, with the type it gives each key.
    private static bool IsDeveloperDictionary(PdfRevision rev, PdfObject value)
    {
        if (value is not PdfDictionary d)
        {
            return false;
        }

        foreach (KeyValuePair<string, PdfObject> kv in d.Entries)
        {
            WorkMeter.Charge(16);
            PdfObject? v = Present(rev.Resolve(kv.Value));
            bool fits = kv.Key switch
            {
                "Type" => v is null or PdfName { Value: "DeveloperExtensions" },
                "BaseVersion" => v is null or PdfName,
                "ExtensionLevel" => v is null or PdfInteger,
                "URL" or "ExtensionRevision" => v is null or PdfString,
                _ => false,
            };
            if (!fits)
            {
                return false;
            }
        }

        return true;
    }

    // Equal as resolved values. The depth is bounded here, not by the file.
    private static bool SameValue(PdfRevision signed, PdfObject? before, PdfRevision current, PdfObject? after, int depth)
    {
        WorkMeter.Charge(16);
        PdfObject? x = Present(signed.Resolve(before));
        PdfObject? y = Present(current.Resolve(after));
        if (x is null || y is null)
        {
            return x is null && y is null;
        }

        if (depth >= MaxExtensionDepth || x is PdfStream)
        {
            return false;
        }

        if (x is PdfDictionary a)
        {
            if (y is not PdfDictionary b || a.Count != b.Count)
            {
                return false;
            }

            foreach (KeyValuePair<string, PdfObject> kv in a.Entries)
            {
                if (b.GetRaw(kv.Key) is not { } other || !SameValue(signed, kv.Value, current, other, depth + 1))
                {
                    return false;
                }
            }

            return true;
        }

        if (x is PdfArray p)
        {
            if (y is not PdfArray q || p.Count != q.Count)
            {
                return false;
            }

            for (int i = 0; i < p.Count; i++)
            {
                if (!SameValue(signed, p.GetRaw(i), current, q.GetRaw(i), depth + 1))
                {
                    return false;
                }
            }

            return true;
        }

        return DeepEqual(x, y);
    }

    private static PdfObject? Present(PdfObject? o) => o is PdfNull ? null : o;
}
