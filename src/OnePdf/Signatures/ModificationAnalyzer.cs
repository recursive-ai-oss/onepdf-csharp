using System.Text;
using System.Linq;

namespace OnePdf.Internal;

/// <summary>
/// Compares the revision a signature covers with the newest one, object by object, and classifies what changed. The rules
/// follow ISO 32000-2 12.8.2.2 (DocMDP) and 12.7.5.5 (FieldMDP) and are advisory: a viewer may be stricter or looser.
/// <list type="bullet">
/// <item>Permission level: the <c>/P</c> of the DocMDP transform of the certifying signature recorded in <c>/Perms /DocMDP</c>
/// of the signed revision (1 no changes, 2 form fill and signing, 3 also annotations). A lock dictionary's <c>/P</c> lowers it.
/// With no certification the level is taken as 2, so form fill, signing and validation data pass and anything else is flagged,
/// except that an approval signature also tolerates appended text markup annotations (see below).</item>
/// <item>Always allowed: <c>/DSS</c> validation data, document time-stamps, the cross-reference and object-stream objects
/// themselves, and a changed document information dictionary or catalog <c>/Metadata</c> (reported as "other", since tools
/// refresh both whenever they save).</item>
/// <item>Level 2 allows: changing <c>/V</c>, <c>/AP</c>, <c>/AS</c> or <c>/I</c> of a field, and adding a signature, judged by its
/// shape: appending new signature fields, form fields or widgets at the end of a page's <c>/Annots</c> and of the form's
/// <c>/Fields</c> (each list may be absent, direct or indirect), an empty signature field gaining <c>/V</c> and <c>/Lock</c>,
/// <c>/SigFlags</c> bits set, and <c>/DR</c> that only gains resources. An entry removed, replaced or reordered, an existing object
/// appended, or a new annotation that is not a form widget is an annotation change and needs level 3.</item>
/// <item>Level 3 also allows adding, removing and changing annotations.</item>
/// <item>With no certification at all (an approval signature), a revision that only appends new Highlight, StrikeOut, Underline,
/// Squiggly or Caret annotations, and Popup annotations whose <c>/Parent</c> is one of those new annotations, to a page's
/// <c>/Annots</c> is allowed (category <c>Annotation</c>). ISO 32000-2 12.8.2.2 and Table 257: certification sets the permitted
/// changes and an approval signature carries none, so this limit is this library's own conservative default. Every other annotation
/// subtype and every other change is judged as at level 2.</item>
/// <item>A field covered by a lock (<c>/Action /All</c>, <c>/Include</c>, <c>/Exclude</c>) of this or an earlier signature may not
/// change at all.</item>
/// <item>Everything else (page content, resources, the page tree, the catalog, deleted objects) is a disallowed change.</item>
/// </list>
/// New objects take the category of the changed object that refers to them.
/// <para>Those rules sort the changed objects. <see cref="SignedContentComparer"/> then compares what the signed and the current
/// document resolve to, and whatever either refuses is refused. When any part of this cannot be completed, the result is
/// "not allowed" and says so.</para>
/// </summary>
internal static partial class ModificationAnalyzer
{
    private const int MaxChangedObjects = 1 << 20;
    private const int MaxCompareNodes = 1 << 18;
    private const int MaxReferences = 16;
    private const int MaxFieldDepth = 32;
    private const int MaxTimestampChecks = 64;
    private const string UnreadablePrefix = "unreadable ";
    private const string InfoReason = "document information";
    private const string ApprovalMarkup = " (allowed after an approval signature)";
    private const string TooDeepField = "\0too deep";
    private const string ListsTooLong = "the annotation and field lists are too long to compare";

    internal static readonly HashSet<string> FillKeys = ["V", "AP", "AS", "I"];
    internal static readonly HashSet<string> AnnotKeys = ["Rect", "F", "C", "Border", "BS", "Contents", "NM", "M", "CA", "MK", "DA", "Q", "BE", "RC", "IC", "L", "LE", "QuadPoints", "Popup", "State", "StateModel", "Vertices", "InkList", "RD", "Subj", "T", "CreationDate", "IRT", "RT", "Name", "Open", "Popup"];
    private static readonly HashSet<string> AcroFormKeys = ["Fields", "SigFlags", "DA", "DR", "NeedAppearances", "Q"];

    // What one signature's check may load and decode: a floor, or so many times the file when that is more. Ordinary signed
    // files stay far below it.
    private const long MinWorkBudget = 1L << 30;
    private const int WorkPerFileByte = 32;

    // While one check runs: the numbers that the signed document refers to although it has no object there, or only null, and
    // that a later update gave one. A reference to such a number reads differently although it is written as before, so
    // DeepEqual does not take it for equal, and what holds it is judged as if the content had been written into it.
    [ThreadStatic]
    private static HashSet<int>? t_filled;

    /// <summary>Whether the check that runs found this number referred to when signed and given an object since.</summary>
    internal static bool IsFilled(int number) => t_filled?.Contains(number) == true;

    public static void Analyze(PdfSignature sig, PdfSignatureVerification v, List<string> warnings, PdfSignatureVerifyOptions options, SignatureChecks checks, CancellationToken ct)
    {
        v.WorkBudget = options.WorkBudget ?? Math.Max(MinWorkBudget, WorkPerFileByte * sig.Document.FileLength);
        using var meter = new WorkMeter(v.WorkBudget, ct);

        // A check can run inside another on the same thread, so each starts with nothing filled and puts back what it found.
        HashSet<int>? outer = t_filled;
        t_filled = null;
        try
        {
            Compare(sig, v, warnings, options, checks, ct);
        }
        catch (WorkBudgetException)
        {
        }
        finally
        {
            t_filled = outer;
        }

        v.WorkUsed = meter.Used;
        if (meter.Exhausted)
        {
            v.Changes = [];
            v.HasOnlyUncheckedVisibleContent = false;
            v.Coverage = PdfSignatureCoverage.Unknown;
            Warn(warnings, [meter.Refusal?.TrimEnd('.') ?? "the check reached its limit for loading and decoding objects"]);
        }
    }

    private static void Compare(PdfSignature sig, PdfSignatureVerification v, List<string> warnings, PdfSignatureVerifyOptions options, SignatureChecks checks, CancellationToken ct)
    {
        PdfDocument doc = sig.Document;
        if (v.ByteRange != PdfByteRangeStatus.Valid)
        {
            v.Coverage = PdfSignatureCoverage.Unknown;
            return;
        }

        IReadOnlyList<PdfRevision> revs = doc.Revisions;
        int r = v.CoveredRevision;
        int last = revs.Count - 1;
        // The level is read as the signed revision had it: a later update must not be able to raise it by rewriting the dictionary.
        int? level = DocMdpLevel(revs[r]) ?? sig.CertificationLevel;
        v.DocMdpPermission = level;
        long fileLength = doc.FileLength;
        long signedEnd = sig.Range.SecondStart + sig.Range.SecondLength;
        bool unsignedTail = signedEnd < fileLength && revs[last].EndOffset < fileLength && HasNonWhitespace(doc, revs[last].EndOffset, fileLength, ct);
        // Readers differ over damaged or unusual structure, so what follows the signed bytes must be accounted for completely.
        var gaveUp = new List<string>();
        using PdfDocument? prefix = signedEnd < fileLength ? OpenSigned(doc, signedEnd, gaveUp) : null;
        var respelled = new SortedSet<int>();
        if (prefix is not null)
        {
            try
            {
                if (AppendedBytesCheck.Check(doc, prefix, signedEnd, respelled, ct) is { } why)
                {
                    gaveUp.Add("what follows the signed bytes can be read in more than one way (" + why + ")");
                }
            }
            catch (PdfException e) when (e is not PdfSourceChangedException)
            {
                gaveUp.Add(e.Message);
            }
        }

        // Readers that drop the cross-reference tables collect objects themselves and may take another definition than they list.
        // Padding alone (white space and NUL bytes, held to its own limit above) does not make them do that.
        if (signedEnd < fileLength && HasNonWhitespace(doc, signedEnd, fileLength, ct) && doc.FindLeftoverVersion(ct) is { } leftover)
        {
            gaveUp.Add("a viewer that rebuilds the file could show another version of an object (" + leftover + ")");
        }

        if (r >= last && !unsignedTail)
        {
            Warn(warnings, gaveUp);
            v.Coverage = gaveUp.Count > 0 ? PdfSignatureCoverage.Unknown : PdfSignatureCoverage.WholeDocument;
            return;
        }

        var locks = new List<PdfSignatureLock>();
        var alsoRead = new HashSet<int>();
        bool permissionUnreadable = DocMdpPermissionUnreadable(revs[r]);
        foreach (PdfSignature other in doc.GetSignatures())
        {
            if (other.Range.Status == PdfByteRangeStatus.Valid && other.Range.Revision <= r)
            {
                alsoRead.UnionWith(other.LockHolders);
                permissionUnreadable |= other.PermissionUnreadable;
                if (other.LocksEveryField)
                {
                    locks.Add(EveryField);
                }
            }

            if (other.FieldLock is { } l && other.Range.Status == PdfByteRangeStatus.Valid && other.Range.Revision <= r)
            {
                locks.Add(l);
                if (l.Permission is { } lp)
                {
                    level = Math.Min(level ?? 3, lp);
                }
            }
        }

        bool approvalOnly = level is null;
        int effective = level ?? 2;
        PdfRevision signed = revs[r];
        PdfRevision newest = revs[last];
        var changes = new List<PdfSignatureChange>();
        var numbers = new SortedSet<int>();
        bool cut = false;
        for (int k = r + 1; k <= last && !cut; k++)
        {
            foreach (int n in revs[k].ChangedObjectNumbers)
            {
                if (numbers.Count >= MaxChangedObjects && !numbers.Contains(n))
                {
                    gaveUp.Add("too many objects changed after signing");
                    cut = true;
                    break;
                }

                numbers.Add(n);
            }
        }

        var ctx = new Context(doc, signed, newest, effective, approvalOnly, locks, revs, r + 1, last, checks, ct);
        if (unsignedTail)
        {
            // Bytes after the last %%EOF belong to no revision. A reader that rebuilds the cross-reference table by scanning (as
            // repair does) would take objects from them, so they count as an unsigned change, not as padding.
            changes.Add(new PdfSignatureChange(-1, PdfChangeCategory.Other, false, "data follows the last %%EOF and is not covered by any revision"));
        }

        PdfObject? signedRoot = RootOf(revs, r);
        for (int k = r + 1; k <= last; k++)
        {
            if (revs[k].Trailer.GetRaw("Root") is PdfReference moved && !SameReference(signedRoot, moved))
            {
                changes.Add(new PdfSignatureChange(moved.Number, PdfChangeCategory.Other, false, "a later trailer points at a different catalog"));
            }
        }
        var refusedAdditions = new HashSet<int>();
        var fresh = new List<(int Number, PdfObject Value)>();
        var rootCategory = new Dictionary<int, (PdfChangeCategory Cat, bool Allowed, string Why)>();
        var present = new List<(int Number, PdfObject Before, PdfObject? After)>();
        foreach (int n in numbers)
        {
            ct.ThrowIfCancellationRequested();
            PdfObject? before = Read(signed, n, warnings);
            PdfObject? after = Read(newest, n, warnings);
            if (before is not null)
            {
                present.Add((n, before, after));
            }
            else if (after is not null)
            {
                fresh.Add((n, after));
            }
        }

        // ISO 32000-2 7.3.10: a reference to an object that is not there is a reference to null. Giving that number an object
        // changes everything that refers to it, so those objects are judged too although no update wrote them.
        var holders = new SortedDictionary<int, int>();
        if (fresh.Count > 0)
        {
            var filled = new HashSet<int>();
            try
            {
                if (!FindHolders(prefix?.Revisions[^1] ?? signed, [.. fresh.Select(static f => f.Number)], holders, filled, out int throughReference, (1L << 23) + fileLength, ct))
                {
                    gaveUp.Add("the documents are too large to walk");
                }

                // No program writes an object that is only a reference to one it does not write, so this is not judged.
                if (throughReference >= 0)
                {
                    gaveUp.Add("the signed revision refers, through an object that is only a reference, to a number that had no content when signed and now has (object " + throughReference + ")");
                }
            }
            catch (PdfException e) when (e is not PdfSourceChangedException)
            {
                gaveUp.Add(e.Message);
            }

            if (filled.Count > 0)
            {
                t_filled = filled;
                foreach (int n in holders.Keys)
                {
                    if (!numbers.Contains(n) && Read(signed, n, warnings) is { } before)
                    {
                        present.Add((n, before, Read(newest, n, warnings)));
                    }
                }
            }
        }

        foreach ((int n, PdfObject before, PdfObject? after) in present)
        {
            ct.ThrowIfCancellationRequested();
            if (after is not null && DeepEqual(before, after))
            {
                // Two failed reads look alike but say nothing about the object.
                if (IsUnreadable(before))
                {
                    changes.Add(new PdfSignatureChange(n, PdfChangeCategory.Other, false, "the object could not be read"));
                }

                continue;
            }

            // What no update wrote was changed by the update that wrote what it refers to.
            ctx.Current = !numbers.Contains(n) && holders.TryGetValue(n, out int held) ? held : n;
            Verdict verdict = after is null ? ctx.Deleted(n, before) : ctx.Classify(n, before, after);
            changes.Add(new PdfSignatureChange(n, verdict.Category, verdict.Allowed, verdict.Description) { IsUncheckedVisibleContent = verdict.Unchecked });
            if (after is not null)
            {
                rootCategory[n] = (verdict.Category, verdict.Allowed || verdict.Unchecked, verdict.Description);
            }
        }

        ClassifyNewObjects(ctx, fresh, rootCategory, changes, newest, ct);
        if (permissionUnreadable)
        {
            gaveUp.Add(UnreadablePermission);
        }

        if (prefix is not null)
        {
            CompareWithSigned(doc, prefix, level, approvalOnly, locks, revs, r, changes, gaveUp, options, checks, refusedAdditions, alsoRead, numbers, ct);
        }

        if (ctx.GaveUp)
        {
            gaveUp.Add(ListsTooLong);
        }

        try
        {
            var later = new LaterContent(doc, signed, newest, revs, options, checks, ct);
            RefuseTakenNames(later, r, revs, changes, alsoRead, gaveUp);
            RefuseLockedValues(ctx, later, revs, changes, gaveUp);
            AccountForAddedObjects(new AddedObjects(doc, revs, ct), r, changes, gaveUp);
        }
        catch (PdfException e) when (e is not PdfSourceChangedException)
        {
            gaveUp.Add(e.Message);
        }

        if (prefix is not null)
        {
            try
            {
                gaveUp.AddRange(RepairCheck.Find(doc, prefix, revs, r, numbers, alsoRead, ct));
            }
            catch (PdfException e) when (e is not PdfSourceChangedException)
            {
                gaveUp.Add(e.Message);
            }
        }

        RefuseRespelled(doc, signed, respelled, changes);
        RefuseWithTheirEntries(signed, newest, refusedAdditions, changes, ct);
        changes.Sort(static (a, b) => a.ObjectNumber.CompareTo(b.ObjectNumber));
        if (options.AllowUncheckedVisibleContent)
        {
            for (int i = 0; i < changes.Count; i++)
            {
                if (changes[i].IsUncheckedVisibleContent)
                {
                    changes[i] = changes[i] with { Allowed = true };
                }
            }
        }

        v.Changes = changes;
        v.HasOnlyUncheckedVisibleContent = gaveUp.Count == 0 && changes.Exists(static c => !c.Allowed)
            && changes.TrueForAll(static c => c.Allowed || c.IsUncheckedVisibleContent);
        Warn(warnings, gaveUp);

        // A change that is refused says more than a part that could not be checked.
        v.Coverage = changes.Exists(static c => !c.Allowed) ? PdfSignatureCoverage.EarlierRevisionDisallowedChanges
            : gaveUp.Count > 0 ? PdfSignatureCoverage.Unknown
            : PdfSignatureCoverage.EarlierRevisionAllowedChanges;
    }

    // An object that an update adds and that no understood change accounts for leaves the result open.
    private static void AccountForAddedObjects(AddedObjects added, int r, List<PdfSignatureChange> changes, List<string> gaveUp)
    {
        var emptyForms = new HashSet<int>();
        if (added.FirstUnaccounted(r, emptyForms) is >= 0 and var number)
        {
            gaveUp.Add("an object was added that no change the check understands accounts for (object " + number + ")");
        }

        for (int i = 0; i < changes.Count && emptyForms.Count > 0; i++)
        {
            if (changes[i].Allowed && emptyForms.Contains(changes[i].ObjectNumber) && !IsFilled(changes[i].ObjectNumber))
            {
                changes[i] = changes[i] with { Description = "new object: an empty form that nothing refers to" };
            }
        }
    }

    private static void RefuseTakenNames(LaterContent later, int r, IReadOnlyList<PdfRevision> revs,
        List<PdfSignatureChange> changes, HashSet<int> alsoRead, List<string> gaveUp)
    {
        (IReadOnlyCollection<int> taken, IReadOnlyCollection<int> remapped, IReadOnlyCollection<int> widgets, string? unclear) =
            later.TakenNames(r + 1, revs.Count - 1);
        if (unclear is not null)
        {
            gaveUp.Add(unclear);
        }

        alsoRead.UnionWith(later.AlsoRead);
        if (later.Unfinished is { } unfinished && !gaveUp.Contains(unfinished))
        {
            gaveUp.Add(unfinished);
        }

        var index = new Dictionary<int, int>();
        for (int i = 0; i < changes.Count; i++)
        {
            index.TryAdd(changes[i].ObjectNumber, i);
        }

        Report(taken, "a field was added under the name of another field");
        Report(remapped, "the mapping name of a field was added, changed or removed");
        Report(widgets, "the value that a widget without a name holds of its own under a field was given, changed or removed");

        void Report(IReadOnlyCollection<int> numbers, string why)
        {
            foreach (int number in numbers)
            {
                int at = number >= 0 ? number : revs[^1].Trailer.GetRaw("Root") is PdfReference root ? root.Number : -1;
                Refuse(changes, index, at, PdfChangeCategory.FormFieldValue, why);
            }
        }
    }

    // ISO 32000-2 12.7.5.5: what a lock covers may not be given a value, also by a field or widget that is new. Without a widget,
    // or without a name, there may be nothing on the page for the other rules to judge.
    private static void RefuseLockedValues(Context ctx, LaterContent later, IReadOnlyList<PdfRevision> revs,
        List<PdfSignatureChange> changes, List<string> gaveUp)
    {
        if (ctx.Locks.Count == 0)
        {
            return;
        }

        var index = new Dictionary<int, int>();
        for (int i = 0; i < changes.Count; i++)
        {
            index.TryAdd(changes[i].ObjectNumber, i);
        }

        foreach ((PdfDictionary field, int number) in later.NewForLocks())
        {
            if (ctx.MayNotHoldValue(field))
            {
                int at = number >= 0 ? number : revs[^1].Trailer.GetRaw("Root") is PdfReference root ? root.Number : -1;
                Refuse(changes, index, at, PdfChangeCategory.FormFieldValue, "a locked field was given a value, or a field without a name was added");
                changes[index[at]] = changes[index[at]] with { ByLock = true };
            }
        }

        if (later.Unfinished is { } unfinished && !gaveUp.Contains(unfinished))
        {
            gaveUp.Add(unfinished);
        }
    }

    // Added objects are first judged by the shape of the change that brought them. Where an added annotation that is no widget,
    // markup above all, could not be checked, its entry and those of the new objects it brings must not say that it is allowed.
    private static void RefuseWithTheirEntries(PdfRevision signed, PdfRevision newest, HashSet<int> refused,
        List<PdfSignatureChange> changes, CancellationToken ct)
    {
        var seen = new HashSet<int>();
        var stack = new Stack<int>(refused.Where(n => newest.GetObject(n) is PdfDictionary d && d.GetName("Subtype") is { } subtype && subtype != "Widget"));
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            int n = stack.Pop();
            if (signed.GetObject(n) is null && seen.Add(n) && newest.GetObject(n) is { } added)
            {
                foreach (int target in References(added))
                {
                    stack.Push(target);
                }
            }
        }

        for (int i = 0; i < changes.Count; i++)
        {
            PdfSignatureChange c = changes[i];
            if (c.Allowed && seen.Contains(c.ObjectNumber))
            {
                string description = c.Description.Replace(ApprovalMarkup, string.Empty, StringComparison.Ordinal) + "; it could not be checked";
                changes[i] = c with { Allowed = false, IsUncheckedVisibleContent = true, Description = description };
            }
        }
    }

    // The document information may be rewritten in any way. Elsewhere another spelling is a change that nothing permits.
    private static void RefuseRespelled(PdfDocument doc, PdfRevision signed, SortedSet<int> respelled, List<PdfSignatureChange> changes)
    {
        var index = new Dictionary<int, int>();
        for (int i = 0; i < changes.Count; i++)
        {
            index.TryAdd(changes[i].ObjectNumber, i);
        }

        foreach (int n in respelled)
        {
            if ((doc.Trailer.GetRaw("Info") as PdfReference)?.Number != n || (signed.Trailer.GetRaw("Info") as PdfReference)?.Number != n)
            {
                Refuse(changes, index, n, PdfChangeCategory.Other, "the object was written differently where it says the same");
            }
        }
    }

    // Whatever stops part of the check from being done must not leave the signature looking good (IsValid).
    private static void Warn(List<string> warnings, List<string> gaveUp)
    {
        foreach (string why in gaveUp)
        {
            warnings.Add("The changes after signing could not be checked completely: " + why + ".");
        }
    }

    private static PdfDocument? OpenSigned(PdfDocument doc, long signedEnd, List<string> gaveUp)
    {
        try
        {
            return doc.OpenPrefix(signedEnd);
        }
        catch (PdfException e) when (e is not PdfSourceChangedException)
        {
            gaveUp.Add("the signed bytes cannot be read on their own (" + e.Message + ")");
            return null;
        }
    }

    // The second half of the analysis: the signed bytes are opened as a document of their own and compared with the current one.
    private static void CompareWithSigned(PdfDocument doc, PdfDocument prefix, int? level, bool approvalOnly, List<PdfSignatureLock> locks,
        IReadOnlyList<PdfRevision> revs, int r, List<PdfSignatureChange> changes, List<string> gaveUp, PdfSignatureVerifyOptions options, SignatureChecks checks, HashSet<int> refusedAdditions, HashSet<int> alsoRead,
        IReadOnlySet<int> changed, CancellationToken ct)
    {
        int last = revs.Count - 1;
        try
        {
            PdfRevision asSigned = prefix.Revisions[^1];

            // The level and the locks as the signed bytes alone give them can only tighten what was read from the whole file.
            var allLocks = new List<PdfSignatureLock>(locks);
            if (DocMdpLevel(asSigned) is { } signedLevel)
            {
                level = Math.Min(level ?? 3, signedLevel);
                approvalOnly = false;
            }

            bool permissionUnreadable = DocMdpPermissionUnreadable(asSigned);
            foreach (PdfSignature other in prefix.GetSignatures())
            {
                alsoRead.UnionWith(other.LockHolders);
                permissionUnreadable |= other.PermissionUnreadable;
                if (other.LocksEveryField)
                {
                    allLocks.Add(EveryField);
                }

                if (other.FieldLock is { } l)
                {
                    allLocks.Add(l);
                    if (l.Permission is { } lp)
                    {
                        level = Math.Min(level ?? 3, lp);
                        approvalOnly = false;
                    }
                }
            }

            if (permissionUnreadable && !gaveUp.Contains(UnreadablePermission))
            {
                gaveUp.Add(UnreadablePermission);
            }

            int effective = level ?? 2;
            var judge = new Context(doc, asSigned, revs[last], effective, approvalOnly, allLocks, revs, r + 1, last, checks, ct);
            IReadOnlyCollection<SignedDifference>? differences = SignedContentComparer.Compare(doc, prefix, revs[last], revs, options, checks, judge, effective, refusedAdditions, alsoRead,
                RepairCheck.ChangesTheForm(prefix, revs, changed, ct), gaveUp, ct);
            if (differences is null)
            {
                gaveUp.Add("the documents are too large to compare");
                return;
            }

            if (judge.GaveUp)
            {
                gaveUp.Add(ListsTooLong);
            }

            var index = new Dictionary<int, int>();
            for (int i = 0; i < changes.Count; i++)
            {
                index.TryAdd(changes[i].ObjectNumber, i);
            }

            foreach (SignedDifference d in differences)
            {
                Refuse(changes, index, d.ObjectNumber, d.Category, d.Description, d.Unchecked);
            }

            // Being named as document information (or reached from it) excuses only what the catalog does not also reach.
            List<int> information = [.. changes.Where(static c => c.Allowed && c.Description.Contains(InfoReason, StringComparison.Ordinal)).Select(static c => c.ObjectNumber)];
            if (information.Count > 0)
            {
                long budget = (1L << 23) + doc.FileLength;
                HashSet<int>? before = SignedContentComparer.Reachable(asSigned, prefix.Trailer.GetRaw("Root"), budget, ct);
                HashSet<int>? now = SignedContentComparer.Reachable(revs[last], doc.Trailer.GetRaw("Root"), budget, ct);
                if (before is null || now is null)
                {
                    gaveUp.Add("the documents are too large to walk");
                    return;
                }

                foreach (int n in information)
                {
                    if (before.Contains(n) || now.Contains(n))
                    {
                        Refuse(changes, index, n, PdfChangeCategory.Other, "an object the document uses was changed; also naming it as document information does not permit that");
                    }
                }
            }
        }
        catch (PdfException e) when (e is not PdfSourceChangedException)
        {
            gaveUp.Add(e.Message);
        }
    }

    // Which objects of the signed document, reached from its trailer, refer to one of the wanted numbers: each with one of the
    // numbers it refers to, and all those numbers in 'found'. 'throughReference' is an object that is only a reference to a
    // wanted number, or -1: reading stops at null there, so what refers to it cannot be told apart. False when the walk reached
    // its bound.
    private static bool FindHolders(PdfRevision signed, HashSet<int> wanted, SortedDictionary<int, int> holders, HashSet<int> found,
        out int throughReference, long budget, CancellationToken ct)
    {
        throughReference = -1;
        var seen = new HashSet<int>();
        var stack = new Stack<(PdfObject Value, int Holder)>();
        foreach (string key in (ReadOnlySpan<string>)["Root", "Info", "Encrypt"])
        {
            if (signed.Trailer.GetRaw(key) is { } root)
            {
                stack.Push((root, -1));
            }
        }

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            if (--budget < 0)
            {
                return false;
            }

            (PdfObject value, int holder) = stack.Pop();
            switch (value)
            {
                case PdfReference r:
                    if (wanted.Contains(r.Number))
                    {
                        found.Add(r.Number);
                        if (holder >= 0)
                        {
                            holders.TryAdd(holder, r.Number);
                        }
                    }

                    // Every object is read as written and only once, so chains of references of any length and loops end.
                    if (seen.Add(r.Number))
                    {
                        try
                        {
                            PdfObject target = signed.GetWritten(r.Number);
                            if (target is PdfReference next && wanted.Contains(next.Number))
                            {
                                throughReference = r.Number;
                            }

                            stack.Push((target, r.Number));
                        }
                        catch (PdfFormatException)
                        {
                            // What cannot be read refers to nothing.
                        }
                    }

                    break;
                case PdfDictionary d:
                    foreach (KeyValuePair<string, PdfObject> kv in d.Entries)
                    {
                        stack.Push((kv.Value, holder));
                    }

                    break;
                case PdfStream s:
                    stack.Push((s.Dictionary, holder));
                    break;
                case PdfArray a:
                    for (int i = 0; i < a.Count; i++)
                    {
                        stack.Push((a.GetRaw(i), holder));
                    }

                    break;
            }
        }

        return true;
    }

    private static void Refuse(List<PdfSignatureChange> changes, Dictionary<int, int> index, int number, PdfChangeCategory category, string why, bool unchecked_ = false)
    {
        var change = new PdfSignatureChange(number, category, false, why) { IsUncheckedVisibleContent = unchecked_ };
        if (!index.TryGetValue(number, out int at))
        {
            index[number] = changes.Count;
            changes.Add(change);
        }
        else if (changes[at].Allowed
            || (changes[at].IsUncheckedVisibleContent && (!unchecked_ || category == PdfChangeCategory.NewSignature)))
        {
            changes[at] = change;
        }
    }

    private static PdfObject? RootOf(IReadOnlyList<PdfRevision> revs, int from)
    {
        for (int i = from; i >= 0; i--)
        {
            if (revs[i].Trailer.GetRaw("Root") is { } root)
            {
                return root;
            }
        }

        return null;
    }

    private static bool SameReference(PdfObject? a, PdfReference b) => a is PdfReference ra && ra.Number == b.Number && ra.Generation == b.Generation;

    internal static bool HasNonWhitespace(PdfDocument doc, long from, long to, CancellationToken ct)
    {
        const int chunk = 1 << 16;
        for (long pos = from; pos < to; pos += chunk)
        {
            ct.ThrowIfCancellationRequested();
            foreach (byte b in doc.ReadRange(pos, (int)Math.Min(chunk, to - pos)).Span)
            {
                if (b is not (0 or 9 or 10 or 12 or 13 or 32))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static PdfObject? Read(PdfRevision rev, int n, List<string> warnings)
    {
        try
        {
            return rev.GetObject(n);
        }
        catch (PdfFormatException e)
        {
            warnings.Add($"Object {n} could not be read in revision {rev.Index}: {e.Message}");
            return new PdfName(UnreadablePrefix + n);
        }
    }

    // /P and /Parent lead back up from annotations, fields and pages. Elsewhere they are names like any other, such as the
    // name of a resource.
    private static bool IsBackReference(PdfDictionary d, string key) =>
        key is "Parent" or "P"
        && (d.ContainsKey("Rect") || d.ContainsKey("FT") || d.ContainsKey("Kids") || d.GetRaw("Type") is PdfName { Value: "Page" or "Pages" });

    private static bool IsUnreadable(PdfObject o) => o is PdfName name && name.Value.StartsWith(UnreadablePrefix, StringComparison.Ordinal);

    private const string UnreadablePermission = "what limits later changes cannot be read: a /P, /Lock, /Reference or /Perms is not what it has to be";

    private static readonly PdfSignatureLock EveryField = new(PdfLockAction.All, [], null);

    // Whether /Perms, the certifying signature it names, or that signature's references cannot be read.
    private static bool DocMdpPermissionUnreadable(PdfRevision rev)
    {
        if (rev.Catalog?.Get("Perms") is not { } written || written is PdfNull)
        {
            return false;
        }

        if (written is not PdfDictionary perms)
        {
            return true;
        }

        return perms.Get("DocMDP") switch
        {
            null or PdfNull => false,
            PdfDictionary signature => PdfSignature.IsUnreadableReference(signature),
            _ => true,
        };
    }

    internal static int? DocMdpLevel(PdfRevision rev)
    {
        if (rev.Catalog?.GetDictionary("Perms")?.GetDictionary("DocMDP") is not { } sd || sd.Get("Reference") is not PdfArray refs)
        {
            return null;
        }

        for (int i = 0; i < Math.Min(refs.Count, MaxReferences); i++)
        {
            if (refs[i] is PdfDictionary t && t.GetName("TransformMethod") == "DocMDP")
            {
                return t.GetDictionary("TransformParams") is { } p ? PdfSignature.ClampLevel(p.GetInt("P", 2)) : 2;
            }
        }

        return refs.Count > MaxReferences ? 1 : 2;
    }

    internal readonly record struct Verdict(PdfChangeCategory Category, bool Allowed, string Description, bool Unchecked = false);

    private static int Severity(PdfChangeCategory c) => c switch
    {
        PdfChangeCategory.Other => 5,
        PdfChangeCategory.PageContent => 4,
        PdfChangeCategory.Annotation => 3,
        PdfChangeCategory.FormFieldValue => 2,
        PdfChangeCategory.NewSignature => 1,
        _ => 0,
    };

    // New objects: signatures stand on their own; the rest take the verdict of the changed object that reaches them.
    private static void ClassifyNewObjects(Context ctx, List<(int Number, PdfObject Value)> fresh, Dictionary<int, (PdfChangeCategory Cat, bool Allowed, string Why)> roots,
        List<PdfSignatureChange> changes, PdfRevision newest, CancellationToken ct)
    {
        var freshByNumber = new Dictionary<int, PdfObject>();
        foreach ((int n, PdfObject o) in fresh)
        {
            freshByNumber[n] = o;
        }

        var assigned = new Dictionary<int, (PdfChangeCategory Cat, bool Allowed, string Why)>();
        var work = new Queue<(int From, PdfObject Value, (PdfChangeCategory Cat, bool Allowed, string Why) V)>();
        foreach ((int n, (PdfChangeCategory, bool, string) verdict) in roots.Select(static kv => (kv.Key, kv.Value)))
        {
            if (newest.GetObject(n) is { } value)
            {
                work.Enqueue((n, value, verdict));
            }
        }

        // The document information dictionary may be replaced by an update.
        if (newest.Trailer.GetRaw("Info") is PdfReference info && freshByNumber.TryGetValue(info.Number, out PdfObject? infoObj))
        {
            assigned[info.Number] = (PdfChangeCategory.Other, true, "new document information dictionary");
            work.Enqueue((info.Number, infoObj, assigned[info.Number]));
        }

        // Each object is queued again only when a stricter verdict replaces the one it has, so the queue ends.
        while (work.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            (_, PdfObject value, (PdfChangeCategory Cat, bool Allowed, string Why) verdict) = work.Dequeue();
            foreach (int target in References(value))
            {
                if (!freshByNumber.TryGetValue(target, out PdfObject? obj))
                {
                    continue;
                }

                (PdfChangeCategory Cat, bool Allowed, string Why) mine = verdict;
                ctx.Current = target;
                if (IsSignatureDictionary(obj))
                {
                    mine = ctx.SignatureVerdict(obj);
                }
                else if (verdict.Cat == PdfChangeCategory.FormFieldValue && obj is PdfDictionary && ctx.Annotation(obj) is { } annot)
                {
                    mine = annot;
                }

                // Reached in several ways, an object takes the strictest of each part. A verdict can only get stricter, so this ends.
                if (assigned.TryGetValue(target, out var existing))
                {
                    (PdfChangeCategory Cat, bool Allowed, string Why) strictest = Severity(existing.Cat) >= Severity(mine.Cat) ? existing : mine;
                    strictest.Allowed = existing.Allowed && mine.Allowed;
                    if (strictest.Cat == existing.Cat && strictest.Allowed == existing.Allowed)
                    {
                        continue;
                    }

                    mine = strictest;
                }

                assigned[target] = mine;
                work.Enqueue((target, obj, mine));
            }
        }

        foreach ((int n, PdfObject o) in fresh)
        {
            if (IsStructural(o) && !assigned.ContainsKey(n))
            {
                changes.Add(new PdfSignatureChange(n, PdfChangeCategory.Other, true, "new cross-reference or object stream"));
                continue;
            }

            if (assigned.TryGetValue(n, out var a))
            {
                changes.Add(new PdfSignatureChange(n, a.Cat, a.Allowed, "new object: " + a.Why));
            }
            else if (IsSignatureDictionary(o))
            {
                ctx.Current = n;
                (PdfChangeCategory cat, bool allowed, string why) = ctx.SignatureVerdict(o);
                changes.Add(new PdfSignatureChange(n, cat, allowed, "new object: " + why));
            }
            else
            {
                changes.Add(new PdfSignatureChange(n, PdfChangeCategory.Other, true,
                    IsFilled(n) ? "new object that the signed document already refers to" : "new object that nothing refers to"));
            }
        }

    }

    private static bool IsStructural(PdfObject o) =>
        o is PdfStream s && s.Dictionary.GetName("Type") is "XRef" or "ObjStm";

    private static bool IsSignatureDictionary(PdfObject o) =>
        o is PdfDictionary d && (d.GetName("Type") is "Sig" or "DocTimeStamp" || (d.ContainsKey("ByteRange") && d.ContainsKey("Contents")));

    private static IEnumerable<int> References(PdfObject root)
    {
        var stack = new Stack<PdfObject>();
        stack.Push(root is PdfStream st ? st.Dictionary : root);
        while (stack.Count > 0)
        {
            PdfObject o = stack.Pop();
            switch (o)
            {
                case PdfReference r:
                    yield return r.Number;
                    break;
                case PdfDictionary d:
                    foreach (KeyValuePair<string, PdfObject> kv in d.Entries)
                    {
                        if (!IsBackReference(d, kv.Key) || (kv.Value is PdfReference back && IsFilled(back.Number)))
                        {
                            stack.Push(kv.Value);
                        }
                    }

                    break;
                case PdfArray a:
                    for (int i = 0; i < a.Count; i++)
                    {
                        stack.Push(a.GetRaw(i));
                    }

                    break;
            }
        }
    }

    // ---- Structural equality --------------------------------------------------------------------------------------------

    internal static bool DeepEqual(PdfObject a, PdfObject b, bool paid = false)
    {
        var stack = new Stack<(PdfObject A, PdfObject B)>();
        stack.Push((a, b));
        int nodes = 0;
        while (stack.Count > 0)
        {
            (PdfObject x, PdfObject y) = stack.Pop();
            if (++nodes > MaxCompareNodes)
            {
                return false;
            }

            // One and the same value reads differently on the two sides where it refers to a number that was given an object.
            if (t_filled is null && ReferenceEquals(x, y))
            {
                continue;
            }

            if (paid)
            {
                WorkMeter.Charge(Size(x));
            }

            switch (x)
            {
                case PdfReference rx when y is PdfReference ry:
                    if (rx.Number != ry.Number || rx.Generation != ry.Generation || IsFilled(rx.Number))
                    {
                        return false;
                    }

                    break;
                case PdfInteger ix when y is PdfInteger iy:
                    if (ix.Value != iy.Value)
                    {
                        return false;
                    }

                    break;
                case PdfReal fx when y is PdfReal fy:
                    if (fx.Value != fy.Value)
                    {
                        return false;
                    }

                    break;
                case PdfBoolean bx when y is PdfBoolean by:
                    if (bx.Value != by.Value)
                    {
                        return false;
                    }

                    break;
                case PdfName nx when y is PdfName ny:
                    if (nx.Value != ny.Value)
                    {
                        return false;
                    }

                    break;
                case PdfString sx when y is PdfString sy:
                    if (!sx.Bytes.Span.SequenceEqual(sy.Bytes.Span))
                    {
                        return false;
                    }

                    break;
                case PdfNull when y is PdfNull:
                    break;
                case PdfArray ax when y is PdfArray ay:
                    if (ax.Count != ay.Count)
                    {
                        return false;
                    }

                    for (int i = 0; i < ax.Count; i++)
                    {
                        stack.Push((ax.GetRaw(i), ay.GetRaw(i)));
                    }

                    break;
                case PdfDictionary dx when y is PdfDictionary dy:
                    if (!PushDictionary(dx, dy, stack))
                    {
                        return false;
                    }

                    break;
                case PdfStream tx when y is PdfStream ty:
                    if (!PushDictionary(tx.Dictionary, ty.Dictionary, stack))
                    {
                        return false;
                    }

                    try
                    {
                        if (paid)
                        {
                            WorkMeter.Charge(tx.GetRawBytes().Length);
                        }

                        if (!tx.GetRawBytes().Span.SequenceEqual(ty.GetRawBytes().Span))
                        {
                            return false;
                        }
                    }
                    catch (PdfLimitException)
                    {
                        return false;
                    }

                    break;
                default:
                    return false;
            }
        }

        return true;
    }

    // About what it costs to compare one object, its items not counted.
    private static long Size(PdfObject o) => o switch
    {
        PdfString s => 16 + s.Bytes.Length,
        PdfName n => 16 + n.Value.Length,
        PdfArray a => 16 + (16L * a.Count),
        PdfDictionary d => 16 + (16L * d.Count),
        PdfStream s => 16 + (16L * s.Dictionary.Count),
        _ => 16,
    };

    private static bool PushDictionary(PdfDictionary a, PdfDictionary b, Stack<(PdfObject, PdfObject)> stack)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        foreach (KeyValuePair<string, PdfObject> kv in a.Entries)
        {
            if (b.GetRaw(kv.Key) is not { } other)
            {
                return false;
            }

            stack.Push((kv.Value, other));
        }

        return true;
    }

    private static List<string> DiffKeys(PdfDictionary a, PdfDictionary b)
    {
        var keys = new List<string>();
        foreach (KeyValuePair<string, PdfObject> kv in a.Entries)
        {
            if (b.GetRaw(kv.Key) is not { } other || !DeepEqual(kv.Value, other))
            {
                keys.Add(kv.Key);
            }
        }

        foreach (string k in b.Keys)
        {
            if (!a.ContainsKey(k))
            {
                keys.Add(k);
            }
        }

        return keys;
    }

    // ---- Classification -------------------------------------------------------------------------------------------------

    internal sealed class Context
    {
        private readonly PdfDocument _doc;
        private readonly PdfRevision _signed;
        private readonly PdfRevision _newest;
        private readonly int _level;
        private readonly bool _approvalOnly;
        private readonly List<PdfSignatureLock> _locks;
        private HashSet<int>? _pageOwned;
        private HashSet<int>? _annotArrays;
        private HashSet<int>? _fieldArrays;
        private readonly IReadOnlyList<PdfRevision> _revs;
        private readonly int _first;
        private readonly int _lastRev;
        private readonly Dictionary<int, bool> _timestampRevision = [];
        private readonly CancellationToken _ct;
        private readonly SignatureChecks _checks;
        private int _timestampChecks;
        private int _fieldChecks;
        private readonly Dictionary<int, bool> _newSigned = [];
        private HashSet<int>? _listedFields;
        private readonly Dictionary<int, int> _holders = [];
        private readonly HashSet<string>[] _lockFields;
        private long _listBudget;

        /// <summary>Set when a list was not compared because the budget for them ran out.</summary>
        public bool GaveUp { get; private set; }

        /// <summary>The object number being classified; decides whether a document time-stamp's own update made it.</summary>
        public int Current = -1;

        public Context(PdfDocument doc, PdfRevision signed, PdfRevision newest, int level, bool approvalOnly, List<PdfSignatureLock> locks, IReadOnlyList<PdfRevision> revs, int first, int lastRev, SignatureChecks checks, CancellationToken ct)
        {
            _checks = checks;
            _ct = ct;
            _listBudget = (1L << 22) + doc.FileLength;
            _lockFields = [.. locks.Select(static l => l.Fields.Select(SplitAtPeriods).ToHashSet())];
            _revs = revs;
            _first = first;
            _lastRev = lastRev;
            _doc = doc;
            _signed = signed;
            _newest = newest;
            _level = level;
            _approvalOnly = approvalOnly;
            _locks = locks;
        }

        // The object that held the signed catalog's /Extensions, unless it is also something else.
        private bool IsSignedExtensions(int n, PdfDictionary signed) =>
            _signed.Catalog?.GetRaw("Extensions") is PdfReference r && r.Number == n
            && (signed.GetRaw("Type") is null || signed.GetName("Type") == "Extensions")
            && !Array.Exists(["FT", "Subtype", "Rect", "Parent", "Kids", "Fields", "Pages", "Contents", "Resources"], signed.ContainsKey);

        public Verdict Deleted(int n, PdfObject before)
        {
            PdfDictionary? d = Dict(before);
            if (d is not null && (d.GetName("Type") == "Page" || d.GetName("Type") == "Pages"))
            {
                return new Verdict(PdfChangeCategory.PageContent, false, "a page or page-tree node was deleted");
            }

            if (d is not null && d.ContainsKey("Subtype") && d.ContainsKey("Rect"))
            {
                return new Verdict(PdfChangeCategory.Annotation, _level >= 3, "an annotation was deleted");
            }

            return new Verdict(PdfChangeCategory.Other, false, "an object was deleted");
        }

        public Verdict Classify(int n, PdfObject before, PdfObject after)
        {
            if (_signed.Catalog?.GetRaw("Version") is PdfReference version && version.Number == n
                && KeepsOrRaisesVersion(_doc.Version, _signed, before, _newest, after))
            {
                return new Verdict(PdfChangeCategory.Other, true, "PDF version added or raised");
            }

            PdfDictionary? b = Dict(before);
            PdfDictionary? a = Dict(after);
            if (b is null || a is null)
            {
                return ClassifyNonDictionary(n, before, after);
            }

            if (IsSignatureDictionary(b))
            {
                return new Verdict(PdfChangeCategory.Other, false, "a signature dictionary was changed");
            }

            if (n == InfoNumber())
            {
                return new Verdict(PdfChangeCategory.Other, true, "document information changed");
            }

            if (IsSignedExtensions(n, b) && OnlyAddsExtensions(_signed, b, _newest, a))
            {
                return new Verdict(PdfChangeCategory.Other, true, "developer extensions added");
            }

            List<string> keys = DiffKeys(b, a);
            string type = a.GetName("Type") ?? b.GetName("Type") ?? string.Empty;
            if (type == "Catalog" || n == CatalogNumber())
            {
                return ClassifyCatalog(b, a, keys);
            }

            if (n == AcroFormNumber())
            {
                return AcroFormVerdict(b, a);
            }

            if (type == "Page")
            {
                return ClassifyPage(b, a, keys);
            }

            if (type == "Pages")
            {
                return new Verdict(PdfChangeCategory.PageContent, false, "the page tree changed");
            }

            if (IsFieldOrWidget(a))
            {
                string? name = FieldName(a);
                bool isSig = FieldType(a) == "Sig";
                // Signing an empty signature field sets /V and may add the field's lock (12.7.5.5); nothing else changes.
                bool newSig = isSig && b.Get("V") is null && a.Get("V") is PdfDictionary;
                if (newSig && !b.ContainsKey("Lock") && keys.TrueForAll(static k => FillKeys.Contains(k) || k == "Lock"))
                {
                    return Gate(PdfChangeCategory.NewSignature, 2, "signature field signed", name, signing: true);
                }

                if (keys.TrueForAll(FillKeys.Contains))
                {
                    return Gate(PdfChangeCategory.FormFieldValue, 2, "form field value or appearance changed", name);
                }

                if (keys.TrueForAll(static k => FillKeys.Contains(k) || AnnotKeys.Contains(k)))
                {
                    return Gate(PdfChangeCategory.Annotation, 3, "widget annotation changed", name);
                }

                return new Verdict(PdfChangeCategory.Other, false, "form field definition changed (" + string.Join(", ", keys) + ")");
            }

            if (a.ContainsKey("Subtype") && (a.ContainsKey("Rect") || b.ContainsKey("Rect")))
            {
                return Gate(PdfChangeCategory.Annotation, 3, "annotation changed", null);
            }

            if (IsPageOwned(n))
            {
                return new Verdict(PdfChangeCategory.PageContent, false, "page content or resources changed");
            }

            return new Verdict(PdfChangeCategory.Other, false, "object changed (" + string.Join(", ", keys) + ")");
        }

        private Verdict ClassifyNonDictionary(int n, PdfObject before, PdfObject after)
        {
            if (before is PdfArray ba && after is PdfArray aa)
            {
                if (IsAnnotArray(n))
                {
                    return JudgeAppended(ba, aa, "the page's annotation list");
                }

                if (IsFieldArray(n))
                {
                    return JudgeAppended(ba, aa, "the form's field list");
                }
            }

            if (IsPageOwned(n))
            {
                return new Verdict(PdfChangeCategory.PageContent, false, "page content or resources changed");
            }

            return new Verdict(PdfChangeCategory.Other, false, "object changed");
        }

        private Verdict ClassifyCatalog(PdfDictionary b, PdfDictionary a, List<string> keys)
        {
            PdfChangeCategory cat = PdfChangeCategory.ValidationData;
            bool allowed = true;
            bool refused = false;
            var why = new List<string>();
            foreach (string k in keys)
            {
                switch (k)
                {
                    case "DSS":
                        why.Add("validation data");
                        break;
                    case "Version" when KeepsOrRaisesVersion(_doc.Version, _signed, b.GetRaw(k), _newest, a.GetRaw(k)):
                        why.Add("PDF version added or raised");
                        if (Severity(PdfChangeCategory.Other) > Severity(cat))
                        {
                            cat = PdfChangeCategory.Other;
                        }

                        break;
                    case "Extensions" when OnlyAddsExtensions(_signed, b.GetRaw(k), _newest, a.GetRaw(k)):
                        why.Add("developer extensions added");
                        if (Severity(PdfChangeCategory.Other) > Severity(cat))
                        {
                            cat = PdfChangeCategory.Other;
                        }

                        break;
                    case "Metadata":
                        why.Add("metadata");
                        if (Severity(PdfChangeCategory.Other) > Severity(cat))
                        {
                            cat = PdfChangeCategory.Other;
                        }

                        break;
                    case "AcroForm":
                        {
                            PdfDictionary? old = _signed.Resolve(b.GetRaw("AcroForm")) as PdfDictionary;
                            PdfObject? nr = _newest.Resolve(a.GetRaw("AcroForm"));
                            Verdict form = nr is PdfDictionary nd
                                ? AcroFormVerdict(old, nd)
                                : new Verdict(PdfChangeCategory.Other, false, "the form definition was removed or replaced");
                            why.Add("form definition (" + form.Description + ")");
                            if (Severity(form.Category) > Severity(cat))
                            {
                                cat = form.Category;
                            }

                            allowed &= form.Allowed;
                            refused |= !form.Allowed && !form.Unchecked;
                            break;
                        }

                    default:
                        why.Add("/" + k);
                        cat = PdfChangeCategory.Other;
                        allowed = false;
                        refused = true;
                        break;
                }
            }

            return new Verdict(cat, allowed, "catalog changed: " + string.Join(", ", why), !allowed && !refused);
        }

        private Verdict ClassifyPage(PdfDictionary b, PdfDictionary a, List<string> keys)
        {
            if (keys.Count == 0 || !keys.TrueForAll(static k => k == "Annots"))
            {
                return new Verdict(PdfChangeCategory.PageContent, false, "page dictionary changed (" + string.Join(", ", keys.Where(static k => k != "Annots")) + ")");
            }

            // The list may be absent, direct or indirect in either revision; what matters is the list it resolves to.
            return JudgeAppended(_signed.Resolve(b.GetRaw("Annots")) as PdfArray, _newest.Resolve(a.GetRaw("Annots")) as PdfArray, "the page's annotation list");
        }

        // ISO 32000-2 12.8.2.2 Table 257 (P = 2): signing and filling in forms are permitted; a list that gained entries at its end,
        // all of them new signature fields or widgets, is exactly what signing does, and new form fields stay a permitted form
        // change at P = 2. Everything else about the list (an entry removed, replaced or reordered, an existing object appended,
        // a new annotation that is not a form widget) is an annotation change, which needs P = 3.
        public Verdict JudgeAppended(PdfArray? before, PdfArray? after, string what)
        {
            _ct.ThrowIfCancellationRequested();

            // Many pages can name one long list, so their lengths are counted together.
            _listBudget -= (before?.Count ?? 0) + (long)(after?.Count ?? 0);
            if (_listBudget < 0)
            {
                GaveUp = true;
                return new Verdict(PdfChangeCategory.Annotation, true, what + " was not compared");
            }

            var added = new List<PdfObject>();
            if (!AppendsOnly(before, after, added))
            {
                return Gate(PdfChangeCategory.Annotation, 3, what + " had entries removed, replaced or reordered", null);
            }

            if (added.Count == 0)
            {
                return new Verdict(PdfChangeCategory.FormFieldValue, true, what + " is unchanged");
            }

            // New fields are told apart from other new things; a new object is required, so that appending an annotation that
            // already existed elsewhere in the file (to make it appear on this page) is not mistaken for a field.
            bool allFields = true;
            bool allSignatures = true;
            foreach (PdfObject raw in added)
            {
                PdfDictionary? d = raw is PdfReference r && _signed.GetObject(r.Number) is null ? _newest.Resolve(raw) as PdfDictionary : null;
                if (d is null || !IsFieldOrWidget(d) || d.GetName("Subtype") is { } st && st != "Widget")
                {
                    allFields = false;
                    allSignatures = false;
                    break;
                }

                allSignatures &= IsSignatureField(d);
            }

            // Where nothing but a time-stamp may be added, the only signature field a time-stamp's update brings is its own.
            if (allSignatures && (_level >= 2 || added.TrueForAll(HoldsTimestamp)))
            {
                return Gate(PdfChangeCategory.FormFieldValue, 2, "signature fields were added to " + what, null, signing: true);
            }

            // A signature or time-stamp added later brings its widget to the same list; that must not change what the markup is.
            List<PdfObject> others = added.FindAll(raw => !(raw is PdfReference r && _signed.GetObject(r.Number) is null
                && _newest.Resolve(raw) is PdfDictionary d && IsFieldOrWidget(d) && IsSignatureField(d)));
            if (!allFields && _approvalOnly && others.Count > 0 && AllNewMarkup(others))
            {
                return new Verdict(PdfChangeCategory.Annotation, true, "text markup annotations were added to " + what + ApprovalMarkup);
            }

            if (allSignatures)
            {
                return Gate(PdfChangeCategory.FormFieldValue, 2, "signature fields were added to " + what, null);
            }

            return allFields
                ? Gate(PdfChangeCategory.FormFieldValue, 2, "form fields were added to " + what, null)
                : Gate(PdfChangeCategory.Annotation, 3, "annotations or existing objects were added to " + what, null);
        }

        // Every added entry is a reference to an object that did not exist in the signed revision and is either a text markup annotation
        // or a Popup whose /Parent is a text markup annotation added in this same list. A Popup that points at an existing annotation, a
        // new annotation of another subtype, or a markup annotation outside the list does not qualify.
        private bool AllNewMarkup(List<PdfObject> added)
        {
            var markup = new HashSet<int>();
            foreach (PdfObject raw in added)
            {
                if (raw is not PdfReference r || _signed.GetObject(r.Number) is not null || _newest.Resolve(raw) is not PdfDictionary d)
                {
                    return false;
                }

                if (d.GetName("Subtype") is "Highlight" or "StrikeOut" or "Underline" or "Squiggly" or "Caret")
                {
                    markup.Add(r.Number);
                }
            }

            foreach (PdfObject raw in added)
            {
                var r = (PdfReference)raw;
                var d = (PdfDictionary)_newest.Resolve(raw)!;
                if (markup.Contains(r.Number))
                {
                    continue;
                }

                if (d.GetName("Subtype") != "Popup" || d.GetRaw("Parent") is not PdfReference parent || !markup.Contains(parent.Number))
                {
                    return false;
                }
            }

            return true;
        }

        private bool HoldsTimestamp(PdfObject raw) =>
            _newest.Resolve(raw) is PdfDictionary d && _newest.Resolve(d.GetRaw("V")) is PdfDictionary v && v.GetName("Type") == "DocTimeStamp";

        /// <summary>
        /// The entries of a signed field or widget that may differ: none when it is locked; otherwise the filled value and its
        /// appearance from level 2, the annotation's own entries from level 3, and what signing an empty signature field sets.
        /// </summary>
        public HashSet<string> FreeFieldKeys(PdfDictionary signed, PdfDictionary current, int number, LaterContent.FieldKind kind)
        {
            var free = new HashSet<string>();
            if (FieldName(signed) is { } name && IsLocked(name))
            {
                return free;
            }

            if (_level >= 2)
            {
                free.UnionWith(FillKeys);
            }

            if (_level >= 3)
            {
                free.UnionWith(AnnotKeys);
            }

            if (!kind.AnySignature)
            {
                return free;
            }

            if (_signed.Resolve(signed.GetRaw("V")) is not null)
            {
                // A signature is not replaced.
                free.Remove("V");
                return free;
            }

            Current = number;
            if (_newest.Resolve(current.GetRaw("V")) is PdfDictionary v && IsSignatureDictionary(v)
                && (_level >= 2 || (kind.OnlySignature && v.GetName("Type") == "DocTimeStamp" && IsTimestampUpdate())))
            {
                free.UnionWith(FillKeys);
                if (kind.OnlySignature && !signed.ContainsKey("Lock"))
                {
                    free.Add("Lock");
                }
            }

            return free;
        }

        // A field or widget of type Sig that is empty or holds a signature dictionary.
        private static bool IsSignatureField(PdfDictionary d) =>
            FieldType(d) == "Sig" && (d.GetRaw("V") is null || (d.Get("V") is PdfDictionary v && IsSignatureDictionary(v)));

        private static bool AppendsOnly(PdfArray? before, PdfArray? after, List<PdfObject> added)
        {
            int old = before?.Count ?? 0;
            int now = after?.Count ?? 0;
            if (now < old || now > MaxCompareNodes)
            {
                return false;
            }

            for (int i = 0; i < old; i++)
            {
                if (!DeepEqual(before!.GetRaw(i), after!.GetRaw(i)))
                {
                    return false;
                }
            }

            for (int i = old; i < now; i++)
            {
                added.Add(after!.GetRaw(i));
            }

            return true;
        }

        // The form dictionary may gain signature fields, set /SigFlags bits and extend /DR; the other defaults are form-fill state.
        public Verdict AcroFormVerdict(PdfDictionary? before, PdfDictionary after)
        {
            List<string> keys = before is null ? [.. after.Keys] : DiffKeys(before, after);
            if (!keys.TrueForAll(AcroFormKeys.Contains))
            {
                return new Verdict(PdfChangeCategory.Other, false, "the form dictionary changed (" + string.Join(", ", keys.Where(static k => !AcroFormKeys.Contains(k))) + ")");
            }

            bool allowed = true;
            bool refused = false;
            var why = new List<string>();
            foreach (string k in keys)
            {
                Verdict v;
                switch (k)
                {
                    case "Fields":
                        v = JudgeAppended(_signed.Resolve(before?.GetRaw("Fields")) as PdfArray, _newest.Resolve(after.GetRaw("Fields")) as PdfArray, "the form's field list");
                        break;
                    case "SigFlags":
                        long was = before?.GetInt("SigFlags") ?? 0;
                        v = (was & ~after.GetInt("SigFlags")) == 0
                            ? Gate(PdfChangeCategory.FormFieldValue, 2, "signature flags set", null, signing: true)
                            : new Verdict(PdfChangeCategory.Other, false, "signature flags were cleared");
                        break;
                    case "DR":
                        v = DefaultResourcesGrow(before, after)
                            ? Gate(PdfChangeCategory.FormFieldValue, 2, "default resources extended", null, signing: true)
                            : new Verdict(PdfChangeCategory.Other, false, "the form's default resources were changed");
                        break;
                    default:
                        v = Gate(PdfChangeCategory.FormFieldValue, 2, "form defaults changed", null);
                        break;
                }

                allowed &= v.Allowed;
                refused |= !v.Allowed && !v.Unchecked;
                why.Add(v.Description);
            }

            return new Verdict(allowed ? PdfChangeCategory.FormFieldValue : PdfChangeCategory.Other, allowed, string.Join("; ", why), !allowed && !refused);
        }

        // /DR may gain resources (a font an appearance names); every resource it had must stay as it was.
        private bool DefaultResourcesGrow(PdfDictionary? before, PdfDictionary after)
        {
            if (before?.GetRaw("DR") is not { } oldRaw)
            {
                return true;
            }

            if (_signed.Resolve(oldRaw) is not PdfDictionary oldDr || _newest.Resolve(after.GetRaw("DR")) is not PdfDictionary newDr)
            {
                return false;
            }

            foreach (KeyValuePair<string, PdfObject> kv in oldDr.Entries)
            {
                if (newDr.GetRaw(kv.Key) is not { } now)
                {
                    return false;
                }

                if (_signed.Resolve(kv.Value) is PdfDictionary oldCat && _newest.Resolve(now) is PdfDictionary newCat)
                {
                    foreach (KeyValuePair<string, PdfObject> e in oldCat.Entries)
                    {
                        if (newCat.GetRaw(e.Key) is not { } same || !DeepEqual(e.Value, same))
                        {
                            return false;
                        }
                    }
                }
                else if (!DeepEqual(kv.Value, now))
                {
                    return false;
                }
            }

            return true;
        }

        // An annotation that is a new object, judged as the annotation it is.
        public (PdfChangeCategory Cat, bool Allowed, string Why)? Annotation(PdfObject o)
        {
            if (o is PdfDictionary d && d.ContainsKey("Subtype") && (d.GetName("Type") == "Annot" || d.ContainsKey("Rect")))
            {
                if (d.GetName("Subtype") == "Widget")
                {
                    Verdict w = IsSignatureField(d)
                        ? Gate(PdfChangeCategory.FormFieldValue, 2, "signature widget", IsNewSignedField(d) ? null : FieldName(d), signing: true)
                        : Gate(PdfChangeCategory.FormFieldValue, 2, "form widget", FieldName(d));
                    return (w.Category, w.Allowed, w.Description);
                }

                Verdict v = Gate(PdfChangeCategory.Annotation, 3, "annotation", null);
                return (v.Category, v.Allowed, v.Description);
            }

            return null;
        }

        public (PdfChangeCategory Cat, bool Allowed, string Why) SignatureVerdict(PdfObject o)
        {
            bool timestamp = o is PdfDictionary d && d.GetName("Type") == "DocTimeStamp";
            if (timestamp)
            {
                return (PdfChangeCategory.NewSignature, true, "document time-stamp");
            }

            return (PdfChangeCategory.NewSignature, _level >= 2, _level >= 2 ? "signature added" : "signature added, which the permission level forbids");
        }

        // A change that only adds a signature is part of signing: a document time-stamp's own update may make it at any level,
        // because ISO 32000-2 Table 257 does not count document time-stamps as changes.
        private Verdict Gate(PdfChangeCategory category, int minLevel, string description, string? field, bool signing = false)
        {
            bool allowed = _level >= minLevel || (signing && IsTimestampUpdate());
            if (!allowed)
            {
                description += $" (not allowed at permission level {_level})";
            }

            if (field is not null && IsLocked(field))
            {
                allowed = false;
                description += $" (field {field} is locked)";
            }

            return new Verdict(category, allowed, description);
        }

        // True when a document time-stamp's update after the signed revision changed the current object, and no other update did.
        // An update that only brings validation data may rewrite the catalog, and with it a form dictionary written directly in it:
        // ISO 32000-2 Table 257 counts neither that data nor the time-stamp as a change, in any order.
        public bool IsTimestampUpdate()
        {
            bool touched = false;
            for (int k = _first; k <= _lastRev; k++)
            {
                if (!_revs[k].Changes(Current))
                {
                    continue;
                }

                if (IsTimestampRevision(k))
                {
                    touched = true;
                }
                else if (!LeftAsItWas(k))
                {
                    return false;
                }
            }

            return touched;
        }

        // Whether revision k wrote the current object with what it held before; in the catalog, apart from the entries that are
        // judged by themselves, whoever writes them.
        private bool LeftAsItWas(int k)
        {
            try
            {
                PdfObject? before = _revs[k - 1].GetObject(Current);
                PdfObject? after = _revs[k].GetObject(Current);
                if (before is null || after is null)
                {
                    return false;
                }

                if (Current != CatalogNumber() || before is not PdfDictionary a || after is not PdfDictionary b)
                {
                    return DeepEqual(before, after);
                }

                return DiffKeys(a, b).TrueForAll(static key => key is "DSS" or "Metadata" or "Extensions" or "Version");
            }
            catch (PdfFormatException)
            {
                return false;
            }
        }

        private bool IsTimestampRevision(int k)
        {
            if (_timestampRevision.TryGetValue(k, out bool known))
            {
                return known;
            }

            // Only a time-stamp a signature field holds, covering exactly this update and matching its bytes, counts. The authority
            // need not be trusted here; its own verification says whether it is.
            bool found = false;
            _checks.Signatures ??= _doc.GetSignatures();
            foreach (PdfSignature s in _checks.Signatures)
            {
                if (s.Kind != PdfSignatureKind.DocumentTimestamp || s.Dictionary.Reference is not { } at || !_revs[k].Changes(at.Number)
                    || _timestampChecks >= MaxTimestampChecks)
                {
                    continue;
                }

                _timestampChecks++;
                if (Matches(s, at.Number, k))
                {
                    found = true;
                    break;
                }
            }

            _timestampRevision[k] = found;
            return found;
        }

        // Whether the signature, object 'number', covers exactly revision k and matches its bytes. Its certificate need not be trusted.
        private bool Matches(PdfSignature s, int number, int k)
        {
            if (_checks.Matches.TryGetValue((number, k), out bool matches))
            {
                return matches;
            }

            // The signature being made has no value yet, and will be one that verifies.
            if (_checks.PendingHole >= 0 && k == _lastRev && s.ByteRange is { Count: 4 } range && range[1] == _checks.PendingHole)
            {
                return true;
            }

            try
            {
                PdfSignatureVerification v = SignatureVerifier.Verify(s, new PdfSignatureVerifyOptions { AnalyzeModifications = false }, _ct, checks: _checks);
                matches = v.ByteRange == PdfByteRangeStatus.Valid && v.CoveredRevision == k && v.Integrity == PdfCheckStatus.Valid
                    && (v.SignatureCheck == PdfCheckStatus.Valid || (_checks.TolerateMissingCryptography && v.NotCheckable));
            }
            catch (PdfException e) when (e is not PdfSourceChangedException)
            {
                // A signature that cannot be read allows nothing.
            }

            _checks.Matches[(number, k)] = matches;
            return matches;
        }

        /// <summary>
        /// Whether a field or widget that is new, or now holds a value it did not have, is one a lock covers. A field without a name is
        /// covered by All and Exclude. A new signature field with a signature of its own is not.
        /// </summary>
        public bool MayNotHoldValue(PdfDictionary field)
        {
            string? name = FieldName(field);
            if (name is null ? !_locks.Exists(static l => l.Unreadable || l.Action != PdfLockAction.Include) : !IsLocked(name))
            {
                return false;
            }

            if (field.Reference is not { } reference)
            {
                return true;
            }

            Current = reference.Number;
            return !IsNewSignedField(field);
        }

        // ISO 32000-2 12.7.5.5: a lock keeps fields from being changed. A signature field added with a signature or document
        // time-stamp of its own changes none, so All and Exclude do not cover it; a name that an Include lock lists stays covered.
        // "Of its own" means that one update wrote the signature, gave it to the field and is what the signature covers, so an
        // older signature, or a copy of one, does not count. 'field' is object Current, which the signed revision does not have.
        private bool IsNewSignedField(PdfDictionary field)
        {
            if (!_newSigned.TryGetValue(Current, out bool known))
            {
                _newSigned[Current] = known = HasSignatureOfItsOwn(field);
            }

            return known;
        }

        private bool HasSignatureOfItsOwn(PdfDictionary field)
        {
            int number = Current;
            if (_locks.Count == 0 || field.Reference?.Number != number || _signed.GetObject(number) is not null
                || field.GetName("FT") != "Sig" || field.ContainsKey("Parent") || field.ContainsKey("Kids")
                || field.GetRaw("V") is not PdfReference value || _newest.Resolve(value) is not PdfDictionary signature
                || !IsSignatureDictionary(signature) || _fieldChecks >= MaxTimestampChecks || !IsListedField(number))
            {
                return false;
            }

            string? name = FieldName(field);
            if (name is not null && (name == TooDeepField || name.Length > MaxLockedName || name.AsSpan().Count('.') > MaxFieldDepth))
            {
                return false;
            }

            for (int i = 0; i < _locks.Count; i++)
            {
                WorkMeter.Charge(16 + (name?.Length ?? 0));
                if (ReferenceEquals(_locks[i], EveryField) || _locks[i].Unreadable || (_locks[i].Action == PdfLockAction.Include && name is not null && Covers(_lockFields[i], name)))
                {
                    return false;
                }
            }

            _fieldChecks++;
            _checks.Signatures ??= _doc.GetSignatures();
            foreach (PdfSignature s in _checks.Signatures)
            {
                WorkMeter.Charge(4);
                if (s.Dictionary.Reference is not { } at || at.Number != value.Number)
                {
                    continue;
                }

                // A signature in an object stream has no bytes of its own for a byte range to leave out.
                int k = s.Range.Status == PdfByteRangeStatus.Valid ? s.Range.Revision : -1;
                return k >= _first && k <= _lastRev && s.Dictionary.ContainerObjectNumber < 0
                    && s.Dictionary.SourceOffset >= _revs[k - 1].EndOffset && !_doc.IsInUse(value.Number, _revs[k - 1].View)
                    && _revs[k].GetObject(number) is PdfDictionary then && SameReference(then.GetRaw("V"), value)
                    && (_revs[k - 1].GetObject(number) is not PdfDictionary prior || prior.GetRaw("V") is null or PdfNull)
                    && _holders.GetValueOrDefault(value.Number) == 1 // no other field, new or old, may hold it
                    && ChargeBytes(_revs[k].EndOffset) && Matches(s, value.Number, k);
            }

            return false;
        }

        // Matching a signature reads all it covers: that counts as work, so many new fields in a large file reach the limit.
        private static bool ChargeBytes(long length)
        {
            WorkMeter.Charge(length);
            return true;
        }

        // Whether the field is an entry of the form's /Fields. The first call also counts, for every numbered signature
        // dictionary, the fields of the tree that hold it.
        private bool IsListedField(int number)
        {
            if (_listedFields is null)
            {
                _listedFields = [];
                if (_newest.Catalog is { } catalog && _newest.Resolve(catalog.GetRaw("AcroForm")) is PdfDictionary form
                    && _newest.Resolve(form.GetRaw("Fields")) is PdfArray fields)
                {
                    CountHolders(fields);
                }
            }

            return _listedFields.Contains(number);
        }

        private void CountHolders(PdfArray fields)
        {
            var seen = new HashSet<object>();
            var lists = new Stack<(PdfArray List, bool Top)>();
            lists.Push((fields, true));
            int left = MaxCompareNodes;
            while (lists.Count > 0)
            {
                _ct.ThrowIfCancellationRequested();
                (PdfArray list, bool top) = lists.Pop();
                for (int i = 0; i < list.Count; i++)
                {
                    if (--left < 0)
                    {
                        _holders.Clear(); // not all were seen: no signature counts as held once
                        return;
                    }

                    WorkMeter.Charge(16);
                    PdfObject raw = list.GetRaw(i);
                    if (top && raw is PdfReference listed)
                    {
                        _listedFields!.Add(listed.Number);
                    }

                    if (_newest.Resolve(raw) is not PdfDictionary field || !seen.Add(field.Reference is { } r ? r.Number : field))
                    {
                        continue;
                    }

                    if (_newest.Resolve(field.GetRaw("V")) is PdfDictionary { Reference: { } held })
                    {
                        _holders[held.Number] = _holders.GetValueOrDefault(held.Number) + 1;
                    }

                    if (_newest.Resolve(field.GetRaw("Kids")) is PdfArray kids)
                    {
                        lists.Push((kids, false));
                    }
                }
            }
        }

        /// <summary>The locks in force.</summary>
        public IReadOnlyList<PdfSignatureLock> Locks => _locks;

        /// <summary>The field names each lock lists, as they are compared.</summary>
        public IReadOnlyList<HashSet<string>> LockNames => _lockFields;

        /// <summary>Whether a signature's lock covers this field.</summary>
        public bool IsFieldLocked(PdfDictionary field) => _locks.Count > 0 && FieldName(field) is { } name && IsLocked(name);

        private const int MaxLockedName = 4096;

        private bool IsLocked(string field)
        {
            // A name too long or too deeply divided to look up part by part counts as locked wherever there is a lock.
            if (field == TooDeepField || field.Length > MaxLockedName || field.AsSpan().Count('.') > MaxFieldDepth)
            {
                return _locks.Count > 0;
            }

            for (int i = 0; i < _locks.Count; i++)
            {
                WorkMeter.Charge(16 + field.Length);
                PdfSignatureLock l = _locks[i];
                if (l.Action == PdfLockAction.All || l.Unreadable || (l.Action == PdfLockAction.Include && Covers(_lockFields[i], field))
                    || (l.Action == PdfLockAction.Exclude && !_lockFields[i].Contains(field)))
                {
                    return true;
                }
            }

            return false;
        }

        // A listed name covers that field and every field below it (ISO 32000-2 12.7.4.2: names are joined with periods).
        private static bool Covers(HashSet<string> names, string field)
        {
            if (names.Contains(field))
            {
                return true;
            }

            HashSet<string>.AlternateLookup<ReadOnlySpan<char>> lookup = names.GetAlternateLookup<ReadOnlySpan<char>>();
            for (int dot = field.IndexOf('.'); dot >= 0; dot = field.IndexOf('.', dot + 1))
            {
                if (lookup.Contains(field.AsSpan(0, dot)))
                {
                    return true;
                }
            }

            return false;
        }

        private static PdfDictionary? Dict(PdfObject o) => o as PdfDictionary ?? (o as PdfStream)?.Dictionary;

        private int CatalogNumber() => _newest.Trailer.GetRaw("Root") is PdfReference r ? r.Number : -1;

        private int InfoNumber() => _newest.Trailer.GetRaw("Info") is PdfReference r ? r.Number : -1;

        private int AcroFormNumber() => _newest.Catalog?.GetRaw("AcroForm") is PdfReference r ? r.Number : -1;

        private static bool IsFieldOrWidget(PdfDictionary d) =>
            d.ContainsKey("FT") || d.ContainsKey("T") || (d.GetName("Subtype") == "Widget");

        private static string? FieldType(PdfDictionary d)
        {
            PdfDictionary? cur = d;
            for (int i = 0; i < 32 && cur is not null; i++)
            {
                if (cur.GetName("FT") is { } ft)
                {
                    return ft;
                }

                cur = cur.GetDictionary("Parent");
            }

            return null;
        }

        private static string? FieldName(PdfDictionary d)
        {
            var parts = new List<string>();
            PdfDictionary? cur = d;
            int bytes = 0;
            for (int i = 0; i < MaxFieldDepth && cur is not null; i++)
            {
                if (cur.GetString("T") is { } t)
                {
                    // A name this long is not looked up part by part, so it is not decoded either; reading it is paid for.
                    bytes += t.Bytes.Length;
                    WorkMeter.Charge(t.Bytes.Length);
                    if (bytes > 4 * MaxLockedName)
                    {
                        return TooDeepField;
                    }

                    parts.Add(t.GetText());
                }

                cur = cur.GetDictionary("Parent");
            }

            if (cur is not null)
            {
                return TooDeepField;
            }

            if (parts.Count == 0)
            {
                return null;
            }

            parts.Reverse();
            return SplitAtPeriods(string.Join('.', parts));
        }

        // A full name is split at every period and empty parts are dropped, so that names compare alike however they are written.
        private static string SplitAtPeriods(string name)
        {
            ReadOnlySpan<char> rest = name.AsSpan().Trim('.');
            if (!rest.Contains("..", StringComparison.Ordinal))
            {
                return rest.Length == name.Length ? name : rest.ToString();
            }

            var kept = new StringBuilder();
            for (int twice = rest.IndexOf("..", StringComparison.Ordinal); twice >= 0; twice = rest.IndexOf("..", StringComparison.Ordinal))
            {
                kept.Append(rest[..(twice + 1)]);
                rest = rest[(twice + 1)..].TrimStart('.');
            }

            return kept.Append(rest).ToString();
        }

        private bool IsAnnotArray(int n)
        {
            EnsureOwnership();
            return _annotArrays!.Contains(n);
        }

        private bool IsFieldArray(int n)
        {
            EnsureOwnership();
            return _fieldArrays!.Contains(n);
        }

        private bool IsPageOwned(int n)
        {
            EnsureOwnership();
            return _pageOwned!.Contains(n);
        }

        // Objects reachable from the signed revision's pages (content, resources, fonts, images), without the tree around them.
        private void EnsureOwnership()
        {
            if (_pageOwned is not null)
            {
                return;
            }

            _pageOwned = [];
            _annotArrays = [];
            _fieldArrays = [];
            if (_signed.Catalog?.GetDictionary("AcroForm") is { } form && form.GetRaw("Fields") is PdfReference fr)
            {
                _fieldArrays.Add(fr.Number);
            }

            var stack = new Stack<PdfObject>();
            var resources = new HashSet<object>(ReferenceEqualityComparer.Instance);
            foreach (PdfPageNode page in _doc.WalkPages(_signed.Catalog, "signed revision"))
            {
                if (page.Dictionary.Reference is { } pr)
                {
                    _pageOwned.Add(pr.Number);
                }

                if (page.Dictionary.GetRaw("Annots") is PdfReference ar)
                {
                    _annotArrays.Add(ar.Number);
                }

                foreach (KeyValuePair<string, PdfObject> kv in page.Dictionary.Entries)
                {
                    if (kv.Key is not ("Parent" or "Annots" or "Thumb" or "B" or "StructParents" or "Dummy"))
                    {
                        stack.Push(kv.Value);
                    }
                }

                if (page.Resources is { } res && resources.Add(res))
                {
                    stack.Push(res);
                }
            }

            while (stack.Count > 0)
            {
                _ct.ThrowIfCancellationRequested();
                PdfObject o = stack.Pop();
                switch (o)
                {
                    case PdfReference r:
                        if (_pageOwned.Add(r.Number) && _signed.GetObject(r.Number) is { } target)
                        {
                            stack.Push(target);
                        }

                        break;
                    case PdfDictionary d:
                        foreach (KeyValuePair<string, PdfObject> kv in d.Entries)
                        {
                            if (!IsBackReference(d, kv.Key))
                            {
                                stack.Push(kv.Value);
                            }
                        }

                        break;
                    case PdfStream s:
                        stack.Push(s.Dictionary);
                        break;
                    case PdfArray a:
                        for (int i = 0; i < a.Count; i++)
                        {
                            stack.Push(a.GetRaw(i));
                        }

                        break;
                }
            }
        }
    }
}
