using System.Linq;
using OnePdf.Internal;

namespace OnePdf;

// What a certification or a field lock of a signature in the file forbids an incremental update to do, as the signature check itself
// sees it: the update is checked before it is written.
public partial class PdfDocument
{
    private const int MaxLockedNameParts = 32;
    private const int MaxLockedNameLength = 4096;

    private EarlierSignatures? _earlier;

    // Read once from the file as it was opened, so that edits to the signatures or locks do not lift what they forbid.
    private EarlierSignatures ReadEarlierSignatures(CancellationToken ct)
    {
        ThrowIfDisposed();
        if (_earlier is not null)
        {
            return _earlier;
        }

        using PdfDocument original = OpenPrefix(_source.Length);
        IReadOnlyList<PdfSignature> signatures = original.GetSignatures();
        var locks = new List<(PdfSignatureLock Lock, string Holder)>();
        int? level = null;
        string rule = string.Empty;
        foreach (PdfSignature s in signatures)
        {
            ct.ThrowIfCancellationRequested();
            if (s.Range.Status != PdfByteRangeStatus.Valid)
            {
                continue;
            }

            string holder = s.FieldName is { } f ? $"the signature in field '{f}'" : "a signature";
            if (s.LocksEveryField)
            {
                locks.Add((new PdfSignatureLock(PdfLockAction.All, [], null), holder));
            }

            if (s.FieldLock is { } l)
            {
                locks.Add((l, holder));
                if (l.Permission is { } p && p < (level ?? 4))
                {
                    level = p;
                    rule = $"the field lock of {holder} (/P {p})";
                }
            }
        }

        if (original.CertificationLevelOf(signatures) is { } certified && certified < (level ?? 4))
        {
            level = certified;
            rule = $"the certification (DocMDP /P {certified})";
        }

        // Without a certification or a lock nothing is refused, so the signatures need not be checked.
        Verdict[] verdicts = level is null && locks.Count == 0 ? [] : Judge(original, ct);
        return _earlier = new EarlierSignatures(level, rule, locks, verdicts);
    }

    private static Verdict[] Judge(PdfDocument document, CancellationToken ct) =>
    [
        .. document.VerifySignatures(null, ct).Signatures.Select(static v => new Verdict(
            string.Join(' ', v.Signature.ByteRange ?? []),
            v.Signature.FieldName ?? string.Empty,
            [.. v.Changes.Where(static c => !c.Allowed && !c.IsUncheckedVisibleContent)])),
    ];

    // Checks the update at the end of these bytes, and throws when a certification or a lock forbids it.
    private void RefuseForbiddenUpdate(EarlierSignatures earlier, ReadOnlyMemory<byte> updated, CancellationToken ct)
    {
        using PdfDocument output = Create(new MemorySource(updated), _options with { AllowEditing = false, Strict = false });
        Verdict[] now = Judge(output, ct);
        foreach (Verdict before in earlier.Verdicts)
        {
            Verdict? after = now.FirstOrDefault(v => v.ByteRange == before.ByteRange && v.Field == before.Field);
            if (after is null)
            {
                throw Forbidden($"This update removes the signature in field '{before.Field}' from a certified or locked document");
            }

            // Only what this update adds counts: the check may already refuse something in the file as it was.
            PdfSignatureChange[] added = [.. after.Forbidden.Where(c => !before.Forbidden.Any(b => b.ObjectNumber == c.ObjectNumber && b.Description == c.Description))];
            if (added.Length == 0)
            {
                continue;
            }

            // Under a level every forbidden change is the protection's. A lock without one forbids only what touches its fields:
            // other changes the check refuses on any signed file, and they are reported like those on an unlocked one.
            if (earlier.Level is not null)
            {
                throw Forbidden($"This update is not allowed by {earlier.Rule}: the signature in field '{before.Field}' would not allow object {added[0].ObjectNumber}, {added[0].Description}");
            }

            foreach (PdfSignatureChange change in added)
            {
                if (LockedBy(earlier, output, change.ObjectNumber) is { } holder)
                {
                    throw Forbidden($"This update is not allowed by the field lock of {holder}: object {change.ObjectNumber}, {change.Description}");
                }
            }

            // A removed field or widget shows as a change of the form or the page that listed it.
            using PdfDocument original = OpenPrefix(_source.Length);
            if (RemovedUnderLock(earlier, original, output) is { } removed)
            {
                throw Forbidden($"This update is not allowed by the field lock of {removed.Holder}: it removes field '{removed.Field}' or a widget of it");
            }
        }

    }

    private static PdfSigningException Forbidden(string what) => new(PdfSigningError.CertificationForbidsChanges,
        what + "; set AllowBreakingCertification (in the signing, time-stamp or save options) to write it anyway.");

    // Whose lock covers the field a changed object is, or is the appearance of.
    private static string? LockedBy(EarlierSignatures earlier, PdfDocument output, int number)
    {
        if (earlier.Locks.Count == 0)
        {
            return null;
        }

        if (output.GetObject(number) is PdfDictionary d && FieldNameOf(d) is { } name && LockHolder(earlier, name) is { } holder)
        {
            return holder;
        }

        foreach (PdfFormField field in output.Form?.AllFields ?? [])
        {
            if (LockHolder(earlier, NameParts(field.FullName)) is not { } appearanceHolder)
            {
                continue;
            }

            foreach (PdfDictionary widget in field.Widgets)
            {
                if (widget.GetDictionary("AP") is not { } ap)
                {
                    continue;
                }

                foreach (string key in ap.Keys)
                {
                    if (ap.GetRaw(key) is PdfReference r && r.Number == number)
                    {
                        return appearanceHolder;
                    }

                    if (ap.Get(key) is PdfDictionary states && states.Keys.Any(k => states.GetRaw(k) is PdfReference s && s.Number == number))
                    {
                        return appearanceHolder;
                    }
                }
            }
        }

        return null;
    }

    private static (string Field, string Holder)? RemovedUnderLock(EarlierSignatures earlier, PdfDocument original, PdfDocument output)
    {
        var now = new HashSet<string>((output.Form?.AllFields ?? []).Select(static f => f.FullName), StringComparer.Ordinal);
        foreach (PdfFormField field in original.Form?.AllFields ?? [])
        {
            if (LockHolder(earlier, NameParts(field.FullName)) is not { } holder)
            {
                continue;
            }

            if (!now.Contains(field.FullName))
            {
                return (field.FullName, holder);
            }
        }

        for (int i = 0; i < original.Pages.Count; i++)
        {
            var listed = new HashSet<int>();
            if (i < output.Pages.Count && output.Pages[i].Dictionary.GetArray("Annots") is { } annots)
            {
                for (int k = 0; k < annots.Count; k++)
                {
                    if (annots.GetRaw(k) is PdfReference r)
                    {
                        listed.Add(r.Number);
                    }
                }
            }

            if (original.Pages[i].Dictionary.GetArray("Annots") is not { } before)
            {
                continue;
            }

            for (int k = 0; k < before.Count; k++)
            {
                if (before.GetRaw(k) is PdfReference r && !listed.Contains(r.Number) && before[k] is PdfDictionary d && d.GetName("Subtype") == "Widget"
                    && FieldNameOf(d) is { } name && LockHolder(earlier, name) is { } holder)
                {
                    return (name, holder);
                }
            }
        }

        return null;
    }

    // The full name of the field a dictionary is or belongs to, or null when it has none.
    private static string? FieldNameOf(PdfDictionary dictionary)
    {
        var parts = new List<string>();
        PdfDictionary? d = dictionary;
        for (int i = 0; i <= MaxLockedNameParts && d is not null; i++)
        {
            if (d.GetString("T") is { } t)
            {
                parts.Add(t.Bytes.Length > MaxLockedNameLength ? new string('.', MaxLockedNameParts + 1) : t.GetText());
            }

            d = d.GetDictionary("Parent");
        }

        parts.Reverse();
        string name = NameParts(string.Join('.', parts));
        return name.Length > 0 ? name : null;
    }

    // The holder of a lock that covers a field of this name, as the signature check reads names.
    private static string? LockHolder(EarlierSignatures earlier, string name)
    {
        bool tooDeep = name.Length > MaxLockedNameLength || name.AsSpan().Count('.') > MaxLockedNameParts;
        foreach ((PdfSignatureLock l, string holder) in earlier.Locks)
        {
            bool covers = tooDeep || l.Unreadable || l.Action switch
            {
                PdfLockAction.Include => Lists(l, name, below: true),
                PdfLockAction.Exclude => !Lists(l, name, below: false),
                _ => true,
            };
            if (covers)
            {
                return holder;
            }
        }

        return null;
    }

    // A listed name under Include covers the field and every field below it (ISO 32000-2 12.7.4.2: names are joined with periods).
    private static bool Lists(PdfSignatureLock l, string name, bool below)
    {
        foreach (string field in l.Fields)
        {
            string listed = NameParts(field);
            if (name == listed || (below && listed.Length > 0 && name.Length > listed.Length && name[listed.Length] == '.' && name.StartsWith(listed, StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }

    private static string NameParts(string name) => string.Join('.', name.Split('.', StringSplitOptions.RemoveEmptyEntries));

    // What the check forbids for one signature; the byte range tells signatures apart across revisions.
    private sealed record Verdict(string ByteRange, string Field, IReadOnlyList<PdfSignatureChange> Forbidden);

    private sealed record EarlierSignatures(int? Level, string Rule, IReadOnlyList<(PdfSignatureLock Lock, string Holder)> Locks, Verdict[] Verdicts)
    {
        /// <summary>Whether the document is certified or locked, so that an update can be refused.</summary>
        public bool Protects => Level is not null || Locks.Count > 0;
    }
}
