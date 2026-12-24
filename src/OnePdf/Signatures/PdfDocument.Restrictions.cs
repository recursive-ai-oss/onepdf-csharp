using System.Linq;
using OnePdf.Internal;

namespace OnePdf;

// What a certification or a field lock of a signature in the file forbids an incremental update to do, as the signature check itself
// sees it: the update is checked before it is written.
public partial class PdfDocument
{
    private const int MaxLockedNameParts = 32;
    private const int MaxLockedNameLength = 4096;
    private const int MaxFieldParts = 10_000;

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

        int? certification = original.CertificationLevelOf(signatures);
        if (certification is { } certified && certified < (level ?? 4))
        {
            level = certified;
            rule = $"the certification (DocMDP /P {certified})";
        }

        EarlierSignature[] found =
        [
            .. signatures.Select(s => new EarlierSignature(
                KeyOf(s),
                s.FieldName ?? string.Empty,
                s.Range.Status == PdfByteRangeStatus.Valid ? s.CoveredRevision : -1,
                s.CertificationLevel is not null)),
        ];
        return _earlier = new EarlierSignatures(level, rule, locks, found, certification);
    }

    private static string KeyOf(PdfSignature s) => string.Join(' ', s.ByteRange ?? []) + "/" + (s.FieldName ?? string.Empty);

    private static PdfSignature? Find(IReadOnlyList<PdfSignature> signatures, EarlierSignature wanted) =>
        signatures.FirstOrDefault(s => KeyOf(s) == wanted.Key);

    // What the check says about one signature, without any trust in certificates.
    private static Verdict Judge(PdfSignature signature, CancellationToken ct)
    {
        PdfSignatureVerification v = signature.Verify(null, ct);
        return new Verdict(
            IsIntact(v),
            v.Coverage is PdfSignatureCoverage.WholeDocument or PdfSignatureCoverage.EarlierRevisionAllowedChanges,
            v.HasOnlyUncheckedVisibleContent,
            [.. v.Changes.Where(static c => !c.Allowed && !c.IsUncheckedVisibleContent)]);
    }

    private static bool IsIntact(PdfSignatureVerification v) => v.Integrity == PdfCheckStatus.Valid && v.SignatureCheck == PdfCheckStatus.Valid;

    // The signatures whose verdicts decide about an update. Comparing revisions is the costly part of a check, and it is done for
    // every signature separately. A newer signature is compared under every earlier lock and the certification, so the newest one
    // that still counts before the update answers for the older ones.
    private static List<EarlierSignature> Deciding(EarlierSignatures earlier, UpdateCheck check, CancellationToken ct)
    {
        EarlierSignature[] newestFirst = [.. earlier.Signatures.Where(static s => s.Revision >= 0).OrderByDescending(static s => s.Revision)];
        if (newestFirst.Length == 0)
        {
            return [];
        }

        EarlierSignature? chosen = null;
        foreach (EarlierSignature s in newestFirst)
        {
            ct.ThrowIfCancellationRequested();

            // An acceptable result after the update means there was one before it, so the file need not be checked as it was.
            if (s == newestFirst[0])
            {
                if (check.After(s, ct) is { Counts: true, Acceptable: true } || check.Before(s, ct).Counts)
                {
                    chosen = s;
                    break;
                }
            }
            else if (check.IsIntactBefore(s, ct) && check.Before(s, ct).Counts)
            {
                chosen = s;
                break;
            }
        }

        // When none counts, the newest still shows what an update adds to what is already refused.
        chosen ??= newestFirst[0];
        List<EarlierSignature> deciding = [chosen];

        // A certification that the document permissions do not point at is known to its own signature only.
        if (earlier.Certification is { } certified && certified < (check.LevelSeenBy(chosen) ?? 4))
        {
            deciding.AddRange(newestFirst.Where(s => s.Certifies && s != chosen));
        }

        return deciding;
    }

    // Checks the update at the end of these bytes, and throws when a certification or a lock forbids it.
    private void RefuseForbiddenUpdate(EarlierSignatures earlier, ReadOnlyMemory<byte> updated, CancellationToken ct)
    {
        using var check = new UpdateCheck(this, earlier, updated);
        foreach (EarlierSignature s in earlier.Signatures)
        {
            if (Find(check.Signatures, s) is null)
            {
                throw Forbidden($"This update removes the signature in field '{s.Field}' from a certified or locked document");
            }
        }

        foreach (EarlierSignature s in Deciding(earlier, check, ct))
        {
            Verdict after = check.After(s, ct);

            // Only what this update adds counts: the check may already refuse something in the file as it was.
            PdfSignatureChange[] added = after.Forbidden.Length == 0 ? [] :
            [
                .. after.Forbidden.Where(c => !check.Before(s, ct).Forbidden.Any(b => b.ObjectNumber == c.ObjectNumber && b.Description == c.Description)),
            ];
            if (added.Length == 0)
            {
                continue;
            }

            // Under a level every forbidden change is the protection's. A lock without one forbids only what touches its fields:
            // other changes the check refuses on any signed file, and they are reported like those on an unlocked one.
            if (earlier.Level is not null)
            {
                throw Forbidden($"This update is not allowed by {earlier.Rule}: the signature in field '{s.Field}' would not allow object {added[0].ObjectNumber}, {added[0].Description}");
            }

            foreach (PdfSignatureChange change in added)
            {
                if (LockedBy(earlier, check.Output, change.ObjectNumber) is { } holder)
                {
                    throw Forbidden($"This update is not allowed by the field lock of {holder}: object {change.ObjectNumber}, {change.Description}");
                }
            }

            // A removed field or widget shows as a change of the form or the page that listed it.
            if (RemovedUnderLock(earlier, check.Original, check.Output) is { } removed)
            {
                throw Forbidden($"This update is not allowed by the field lock of {removed.Holder}: it removes field '{removed.Field}' or a widget of it");
            }
        }
    }

    private static PdfSigningException Forbidden(string what) => new(PdfSigningError.CertificationForbidsChanges,
        what + "; set AllowBreakingCertification (in the signing, time-stamp or save options) to write it anyway.");

    // Whose lock covers the field a changed object is, or is a part of.
    private static string? LockedBy(EarlierSignatures earlier, PdfDocument output, int number)
    {
        if (earlier.Locks.Count == 0)
        {
            return null;
        }

        if (output.GetObject(number) is PdfDictionary d && d.GetName("Subtype") is null or "Widget" && FieldNameOf(d) is { } name && LockHolder(earlier, name) is { } holder)
        {
            return holder;
        }

        foreach (PdfFormField field in output.Form?.AllFields ?? [])
        {
            if (LockHolder(earlier, NameParts(field.FullName)) is { } partHolder && IsPartOf(output, field, number))
            {
                return partHolder;
            }
        }

        return null;
    }

    // Whether the field or a widget of it reaches the object: its value, appearance, rectangle and the like may be objects of their
    // own. The page and the parent are not followed, and neither are fonts, which fields share with each other and with pages.
    private static bool IsPartOf(PdfDocument output, PdfFormField field, int number)
    {
        var pending = new Stack<PdfObject>();
        var seen = new HashSet<int>();
        void Push(PdfDictionary d)
        {
            foreach (string key in d.Keys)
            {
                if (key is not ("P" or "Parent" or "Kids") && d.GetRaw(key) is { } value)
                {
                    pending.Push(value);
                }
            }
        }

        Push(field.Dictionary);
        foreach (PdfDictionary widget in field.Widgets)
        {
            Push(widget);
        }

        for (int visited = 0; pending.Count > 0 && visited < MaxFieldParts; visited++)
        {
            PdfObject? value = pending.Pop();
            int referred = -1;
            if (value is PdfReference r)
            {
                if (!seen.Add(r.Number))
                {
                    continue;
                }

                referred = r.Number;
                value = output.GetObject(r.Number);
            }

            PdfDictionary? dictionary = value as PdfDictionary ?? (value as PdfStream)?.Dictionary;
            if (dictionary?.GetName("Type") is "Font" or "Page")
            {
                continue;
            }

            if (referred == number)
            {
                return true;
            }

            if (dictionary is not null)
            {
                Push(dictionary);
            }
            else if (value is PdfArray array)
            {
                for (int i = 0; i < array.Count && pending.Count < MaxFieldParts; i++)
                {
                    if (array.GetRaw(i) is { } item)
                    {
                        pending.Push(item);
                    }
                }
            }
        }

        return false;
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

        var listed = new HashSet<int>();
        for (int i = 0; i < output.Pages.Count; i++)
        {
            if (output.Pages[i].Dictionary.GetArray("Annots") is { } annots)
            {
                for (int k = 0; k < annots.Count; k++)
                {
                    if (annots.GetRaw(k) is PdfReference r)
                    {
                        listed.Add(r.Number);
                    }
                }
            }
        }

        for (int i = 0; i < original.Pages.Count; i++)
        {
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

    private sealed record Verdict(bool Intact, bool Acceptable, bool OnlyUnchecked, PdfSignatureChange[] Forbidden)
    {
        /// <summary>Whether this result can still get worse, so that the signature says something about an update.</summary>
        public bool Counts => Intact && (Acceptable || OnlyUnchecked);
    }

    // A signature of the file as opened. The byte range and the field tell signatures apart across revisions; the revision it covers
    // is -1 when the byte range is not valid.
    private sealed record EarlierSignature(string Key, string Field, int Revision, bool Certifies);

    private sealed record EarlierSignatures(int? Level, string Rule, IReadOnlyList<(PdfSignatureLock Lock, string Holder)> Locks,
        IReadOnlyList<EarlierSignature> Signatures, int? Certification)
    {
        /// <summary>Results for the file as opened, filled as they are needed.</summary>
        public Dictionary<string, Verdict> Known { get; } = [];

        /// <summary>Whether the document is certified or locked, so that an update can be refused.</summary>
        public bool Protects => Level is not null || Locks.Count > 0;
    }

    // One written update beside the file as it was, with what the check says about each, worked out only when asked for.
    private sealed class UpdateCheck(PdfDocument document, EarlierSignatures earlier, ReadOnlyMemory<byte> updated) : IDisposable
    {
        private readonly Dictionary<string, Verdict> _after = [];
        private PdfDocument? _original;
        private PdfDocument? _output;
        private IReadOnlyList<PdfSignature>? _signatures;

        public PdfDocument Original => _original ??= document.OpenPrefix(document._source.Length);

        public PdfDocument Output => _output ??= Create(new MemorySource(updated), document._options with { AllowEditing = false, Strict = false });

        public IReadOnlyList<PdfSignature> Signatures => _signatures ??= Output.GetSignatures();

        public Verdict After(EarlierSignature s, CancellationToken ct)
        {
            if (!_after.TryGetValue(s.Key, out Verdict? v))
            {
                _after[s.Key] = v = Find(Signatures, s) is { } found ? Judge(found, ct) : new Verdict(false, false, false, []);
            }

            return v;
        }

        public Verdict Before(EarlierSignature s, CancellationToken ct)
        {
            if (!earlier.Known.TryGetValue(s.Key, out Verdict? v))
            {
                earlier.Known[s.Key] = v = Find(Original.GetSignatures(), s) is { } found ? Judge(found, ct) : new Verdict(false, false, false, []);
            }

            return v;
        }

        // The signature alone, without the costly comparison of revisions.
        public bool IsIntactBefore(EarlierSignature s, CancellationToken ct) =>
            Find(Original.GetSignatures(), s) is { } found
            && IsIntact(found.Verify(new PdfSignatureVerifyOptions { AnalyzeModifications = false }, ct));

        public int? LevelSeenBy(EarlierSignature s) =>
            (s.Revision >= 0 && s.Revision < Original.Revisions.Count ? ModificationAnalyzer.DocMdpLevel(Original.Revisions[s.Revision]) : null)
            ?? Find(Original.GetSignatures(), s)?.CertificationLevel;

        public void Dispose()
        {
            _output?.Dispose();
            _original?.Dispose();
        }
    }
}
