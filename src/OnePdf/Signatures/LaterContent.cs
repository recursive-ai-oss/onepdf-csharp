using System.Linq;
using OnePdf.Content;

namespace OnePdf.Internal;

/// <summary>The numbers behind the rules for what may be added after signing. They are first choices, meant to be tuned.</summary>
internal static class LaterContentLimits
{
    public const int MaxAppearanceBytes = 1 << 20;
    public const int MaxTrustedAppearanceBytes = 16 << 20;
    public const long MaxAllAppearanceBytes = 64 << 20;
    public const int MaxForms = 256;
    public const int MaxNodes = 1 << 16;
    public const int MaxDepth = 32;

    /// <summary>Most later signatures verified for the sake of their visible appearance.</summary>
    public const int MaxSignatureChecks = 64;
}

/// <summary>
/// What has been worked out about the signatures of one document under one set of options: each is verified once, however many
/// earlier signatures ask about it. It lives for one call, so that nothing is reused after the options, the time or the
/// revocation data may have changed.
/// </summary>
internal sealed class SignatureChecks
{
    public IReadOnlyList<PdfSignature>? Signatures { get; set; }

    /// <summary>
    /// Set where only the changes are judged (before a save): a platform without RSA or ECDSA then does not stop the check, and a
    /// signature value it cannot check is taken to hold. Never set for a result the caller sees.
    /// </summary>
    public bool TolerateMissingCryptography { get; init; }

    /// <summary>
    /// Where an update is judged before its signature is made: the start of the /Contents hole of that signature, which is then
    /// taken to verify, as a signing call makes sure of every value it writes. Otherwise -1.
    /// </summary>
    public long PendingHole { get; init; } = -1;

    /// <summary>By signature dictionary: the revision it covers when it proves its signer, else -1.</summary>
    public Dictionary<int, int> Covered { get; } = [];

    /// <summary>By signature dictionary: whether it covers the revision of the given index and matches its bytes.</summary>
    public Dictionary<(int Number, int Revision), bool> Matches { get; } = [];
}

/// <summary>
/// Judges what a viewer would draw from things added or changed after signing: the answer is "shows nothing", "a kind of addition
/// that leaves the page readable", or neither, in which case the change is reported as one that could not be checked. A viewer also
/// draws annotations and fields that have no <c>/AP</c>, from their other entries, so a missing appearance is never enough by itself.
/// </summary>
internal sealed partial class LaterContent
{
    private static readonly string[] FieldContent = ["V", "DV", "RV", "MK", "Opt", "AS"];

    private readonly PdfDocument _doc;
    private readonly PdfRevision _signed;
    private readonly PdfRevision _current;
    private readonly IReadOnlyList<PdfRevision> _revs;
    private readonly PdfSignatureVerifyOptions _options;
    private readonly SignatureChecks _checks;
    private readonly CancellationToken _ct;
    private readonly Dictionary<int, int> _verified = [];
    private readonly SortedSet<int> _rejected = [];
    private readonly Dictionary<int, Dictionary<int, int>> _firstListed = []; // Per page (-1: the field list): object, revision.
    private (bool Read, bool OnlySignatures, bool UsesDefaults, HashSet<string> Settings, HashSet<string> Drawn)? _signedForm;
    private readonly Dictionary<(PdfRevision, int, AppearanceAllows), PdfStream[]?> _read = []; // Per stream: what it draws, or null.
    private long _appearanceBytes; // What may still be decoded to judge appearances.
    private long _nodes;
    private readonly long _walkBudget;
    private readonly Dictionary<int, ValueSet?> _valuesSet = [];
    private static readonly string[] ValueEntries = ["V", "RV", "I"];

    private sealed record ValueSet(PdfObject? Value, bool FitsText, bool FitsChoice);

    private bool _cutShort; // some fields were not followed to the end
    private readonly Dictionary<object, bool> _showedNothing = [];

    /// <summary>
    /// Why the values set on fields could not be judged for every field they reach; null when they could. A limit that was
    /// reached leaves open what was not looked at, so the result cannot rest on what was.
    /// </summary>
    public string? Unfinished => _cutShort || _nodes < 0 ? "the fields cannot all be compared: a limit was reached" : null;

    public LaterContent(PdfDocument doc, PdfRevision signed, PdfRevision current, IReadOnlyList<PdfRevision> revs, PdfSignatureVerifyOptions options, SignatureChecks checks, CancellationToken ct)
    {
        _checks = checks;
        _doc = doc;
        _signed = signed;
        _current = current;
        _revs = revs;
        _options = options;
        _ct = ct;
        _nodes = _walkBudget = (1L << 22) + doc.FileLength;
        _appearanceBytes = LaterContentLimits.MaxAllAppearanceBytes + doc.FileLength;
    }

    /// <summary>
    /// The later signatures that were asked to justify something visible and did not: the object number of the signature dictionary,
    /// or of the field holding it when the dictionary is direct.
    /// </summary>
    public IReadOnlyCollection<int> RejectedSignatures => _rejected;

    /// <summary>The entries added to a list that could not be checked because of what they are.</summary>
    public HashSet<int> RefusedAdditions { get; } = [];

    // ---- Lists of annotations and fields --------------------------------------------------------------------------------

    /// <summary>
    /// Why the difference between a signed list of annotations or fields and the current one could not be checked, or null when
    /// everything added may be added and nothing that shows was removed or moved. <paramref name="page"/> is the page's object
    /// number, or -1 for a list of fields.
    /// </summary>
    public string? ListProblem(PdfArray? before, PdfArray? after, int page)
    {
        _ct.ThrowIfCancellationRequested();
        int old = before?.Count ?? 0;
        int now = after?.Count ?? 0;
        _nodes -= old + (long)now;
        if (_nodes < 0)
        {
            NamesToJudge = true;
            return "has too many entries to check";
        }

        var unmatched = new Dictionary<int, int>();
        var direct = new List<PdfObject>();
        for (int i = 0; i < old; i++)
        {
            if (before!.GetRaw(i) is PdfReference r)
            {
                unmatched[r.Number] = unmatched.GetValueOrDefault(r.Number) + 1;
            }
            else
            {
                direct.Add(before.GetRaw(i));
            }
        }

        var added = new List<PdfObject>();
        var kept = new List<int>();
        int nextDirect = 0;
        for (int i = 0; i < now; i++)
        {
            PdfObject raw = after!.GetRaw(i);
            if (raw is PdfReference r && unmatched.GetValueOrDefault(r.Number) > 0 && !ModificationAnalyzer.IsFilled(r.Number))
            {
                unmatched[r.Number]--;
                kept.Add(r.Number);
            }
            else if (raw is not PdfReference && nextDirect < direct.Count && ModificationAnalyzer.DeepEqual(direct[nextDirect], raw))
            {
                nextDirect++;
            }
            else
            {
                added.Add(raw);
            }
        }

        // An added or removed field or widget can bring or take a value of a name.
        NamesToJudge |= added.Count > 0 || kept.Count + nextDirect < old;

        // Where the list is refused before its additions are judged, those that show something are refused with it.
        string Refuse(string why)
        {
            foreach (PdfObject raw in added)
            {
                _ct.ThrowIfCancellationRequested();
                if (raw is PdfReference r && !ShowsNothing(_current, raw))
                {
                    RefusedAdditions.Add(r.Number);
                }
            }

            return why;
        }

        for (int i = nextDirect; i < direct.Count; i++)
        {
            if (!ShowsNothing(_signed, direct[i]))
            {
                return Refuse("had an entry that shows on the page removed");
            }
        }

        var order = new List<int>(kept.Count);
        for (int i = 0; i < old; i++)
        {
            if (before!.GetRaw(i) is not PdfReference r)
            {
                continue;
            }

            if (unmatched.GetValueOrDefault(r.Number) > 0)
            {
                unmatched[r.Number]--;
                if (!ShowsNothing(_signed, r))
                {
                    return Refuse("had an entry that shows on the page removed");
                }
            }
            else
            {
                order.Add(r.Number);
            }
        }

        // Later entries are painted over earlier ones.
        if (page >= 0 && !order.SequenceEqual(kept))
        {
            return Refuse("was reordered");
        }

        // Every entry is judged, so that each later signature among them gets its own verdict.
        bool refused = false;
        var times = new Dictionary<int, int>();
        for (int i = 0; i < now; i++)
        {
            if (after!.GetRaw(i) is PdfReference r)
            {
                times[r.Number] = times.GetValueOrDefault(r.Number) + 1;
            }
        }

        foreach (PdfObject raw in added)
        {
            _ct.ThrowIfCancellationRequested();

            // Asked first, and also of a trusted signature's widget: drawn once more, a translucent appearance covers more.
            if (raw is PdfReference r && !ShowsNothing(_current, raw) && (times[r.Number] > 1 || ExistedBeforeListed(r.Number, page)))
            {
                refused = true;
                RefusedAdditions.Add(r.Number);
                continue;
            }

            if (!MayBeAdded(raw, page) || HoldsValueBelow(raw))
            {
                refused = true;
                if (raw is PdfReference entry)
                {
                    RefusedAdditions.Add(entry.Number);
                }
            }
        }

        return refused ? "gained an entry that could change what the page shows" : null;
    }

    // Whether the object was already there before the update that put it on this list: it then is listed once more, or brought
    // onto the page after the fact. True when that cannot be told.
    private bool ExistedBeforeListed(int number, int page)
    {
        if (_signed.GetObject(number) is not null)
        {
            return true;
        }

        if (!_firstListed.TryGetValue(page, out Dictionary<int, int>? first))
        {
            _firstListed[page] = first = [];
            for (int k = 0; k < _revs.Count; k++)
            {
                _ct.ThrowIfCancellationRequested();
                PdfDictionary? holder = page < 0
                    ? _revs[k].Catalog is { } catalog ? Get(_revs[k], catalog, "AcroForm") as PdfDictionary : null
                    : _revs[k].GetObject(page) as PdfDictionary;
                if (holder is null || Get(_revs[k], holder, page < 0 ? "Fields" : "Annots") is not PdfArray list)
                {
                    continue;
                }

                if ((_nodes -= list.Count + 1) < 0)
                {
                    break;
                }

                for (int i = 0; i < list.Count; i++)
                {
                    if (list.GetRaw(i) is PdfReference entry)
                    {
                        first.TryAdd(entry.Number, k);
                    }
                }
            }
        }

        return !first.TryGetValue(number, out int listed) || (listed > 0 && _revs[listed - 1].GetObject(number) is not null);
    }

    // Markup counts as visible content like anything else: a mark over text can change what it says.
    private bool MayBeAdded(PdfObject raw, int page) =>
        ShowsNothing(_current, raw)
        || (DictionaryOf(_current, raw) is { } d && IsWidget(_current, d) && FieldType(_current, d) == "Sig" && HasPlainActions(_current, d)
            && SignatureMayShow(raw is PdfReference w ? w.Number : -1, d, page));

    private static readonly string[] ValueContent = ["V", "DV", "RV"];
    private readonly HashSet<object> _below = [];
    private bool _valueBelow;

    // A value counts the same wherever it sits: a kid, at any depth, of an added field that holds one is judged as a new field
    // with that value would be. Each kid is looked at once, and after one has been found the answer is already open.
    private bool HoldsValueBelow(PdfObject added)
    {
        if (_valueBelow || DictionaryOf(_current, added) is not { } top || Get(_current, top, "Kids") is not PdfArray first)
        {
            return false;
        }

        var lists = new Stack<PdfArray>();
        lists.Push(first);
        while (lists.Count > 0)
        {
            _ct.ThrowIfCancellationRequested();
            PdfArray kids = lists.Pop();
            for (int i = 0; i < kids.Count; i++)
            {
                if (--_nodes < 0)
                {
                    NamesToJudge = true;
                    return true; // too many to look at
                }

                WorkMeter.Charge(64);
                if (DictionaryOf(_current, kids.GetRaw(i)) is not { } kid || !_below.Add(Identity(kid)))
                {
                    continue;
                }

                if (!HasPlainActions(_current, kid) || !HasShortChain(_current, kid) || !Array.TrueForAll(ValueContent,
                    k => _current.Resolve(Inherited(_current, kid, k)) is not { } value || (k == "V" && IsSignature(_current, kid, value))))
                {
                    return _valueBelow = true;
                }

                if (Get(_current, kid, "Kids") is PdfArray more)
                {
                    lists.Push(more);
                }
            }
        }

        return false;
    }

    // ---- What shows -----------------------------------------------------------------------------------------------------

    /// <summary>Whether a viewer would draw nothing for this annotation or field, and runs nothing for it.</summary>
    public bool ShowsNothing(bool signed, PdfObject raw) => ShowsNothing(signed ? _signed : _current, raw);

    private bool ShowsNothing(PdfRevision rev, PdfObject raw) => Noting(rev, () => ShowsNothingUnnoted(rev, raw));

    // What a judgement reads of the signed revision has to be readable as written, so its object numbers are noted.
    private T Noting<T>(PdfRevision rev, Func<T> read)
    {
        if (rev != _signed)
        {
            return read();
        }

        HashSet<int>? outer = rev.Reads;
        rev.Reads = _alsoRead;
        try
        {
            return read();
        }
        finally
        {
            rev.Reads = outer;
        }
    }

    private bool ShowsNothingUnnoted(PdfRevision rev, PdfObject raw)
    {
        if (DictionaryOf(rev, raw) is not { } d)
        {
            return true;
        }

        if (!HasPlainActions(rev, d) || !HasShortChain(rev, d))
        {
            return false;
        }

        bool appearance = Get(rev, d, "AP") is not null;
        if (!IsWidget(rev, d))
        {
            return !appearance && d.GetRaw("IRT") is null && Name(rev, d, "Subtype") switch
            {
                "Link" => BorderWidth(rev, d) == 0,
                // A reference to a missing object does not say closed: a later update could define it.
                "Popup" => d.GetRaw("Open") is null || Get(rev, d, "Open") is PdfBoolean { Value: false },
                _ => false,
            };
        }

        // Viewers make a frame or a flag of their own as large as the box of a button or a signature field, whatever its
        // appearance says, and whatever a signature that was not judged holds. A signature field's appearance is drawn even where
        // /Rect is a point, so it has to paint nothing as well.
        if (HasBox(rev, d) || (appearance && !(FieldType(rev, d) == "Sig" && SignatureLookIsBlank(rev, d))))
        {
            return false;
        }

        // Viewers redraw from these when the form asks for it. A signature's own /V draws nothing.
        return Array.TrueForAll(FieldContent, k => rev.Resolve(Inherited(rev, d, k)) is not { } value || (k == "V" && IsSignature(rev, d, value)));
    }

    private static bool IsSignature(PdfRevision rev, PdfDictionary field, PdfObject? value) =>
        FieldType(rev, field) == "Sig" && value is PdfDictionary v && (v.ContainsKey("ByteRange") || Name(rev, v, "Type") is "Sig" or "DocTimeStamp");

    // A link or a destination, and nothing that runs by itself.
    private static bool HasPlainActions(PdfRevision rev, PdfDictionary d) =>
        Get(rev, d, "AA") is null && Get(rev, d, "PA") is null
        && (Get(rev, d, "A") is not { } a
            || (a is PdfDictionary action && Name(rev, action, "S") is "URI" or "GoTo" && Get(rev, action, "Next") is null));

    // A value that a viewer may still read as a dictionary, or as something else than what belongs there.
    private static bool IsOdd(PdfObject? value) => value is not (null or PdfNull or PdfDictionary);

    // Viewers follow /Parent further than this library reads it, and may read a stream as a parent.
    private static bool HasShortChain(PdfRevision rev, PdfDictionary d)
    {
        PdfDictionary? current = d;
        for (int i = 0; i < LaterContentLimits.MaxDepth && current is not null; i++)
        {
            PdfObject? parent = Get(rev, current, "Parent");
            if (IsOdd(parent))
            {
                return false;
            }

            current = parent as PdfDictionary;
        }

        return current is null;
    }

    // A field that only groups others has no box of its own.
    private static bool HasBox(PdfRevision rev, PdfDictionary d) =>
        !(Get(rev, d, "Subtype") is null && Get(rev, d, "Rect") is null && d.ContainsKey("Kids")) && HasArea(rev, d);

    private static bool IsWidget(PdfRevision rev, PdfDictionary d) => Name(rev, d, "Subtype") is null or "Widget";

    // A rectangle that is missing or cannot be read is taken to cover something.
    private static bool HasArea(PdfRevision rev, PdfDictionary d)
    {
        if (Get(rev, d, "Rect") is not { } rect)
        {
            return true;
        }

        return Numbers(rev, rect, 4) is not { } r || (r[0] != r[2] && r[1] != r[3]);
    }

    private static double BorderWidth(PdfRevision rev, PdfDictionary d)
    {
        if (Get(rev, d, "BS") is PdfDictionary bs)
        {
            return Number(Get(rev, bs, "W")) ?? 1;
        }

        return Get(rev, d, "Border") is PdfArray { Count: >= 3 } b ? Number(rev.Resolve(b.GetRaw(2))) ?? 1 : 1;
    }

    // ---- Later signatures -----------------------------------------------------------------------------------------------

    /// <summary>
    /// Whether the signature a field or widget holds lets it show something: its cryptography is valid, it leads to a trust anchor
    /// of the caller's under the caller's options, and it covers the appearance as it is now. A document time-stamp never does.
    /// </summary>
    public bool SignatureMayShow(int number, PdfDictionary widget, int page)
    {
        if (Justifies(number, widget, page))
        {
            return true;
        }

        // Name what the caller would have to verify: the signature dictionary, or the field that holds a direct one.
        PdfDictionary? holder = widget;
        int at = number;
        for (int i = 0; i < LaterContentLimits.MaxDepth && holder is not null; i++)
        {
            if (holder.GetRaw("V") is { } value)
            {
                if (value is PdfReference r)
                {
                    at = r.Number;
                }

                if (at >= 0 && _current.Resolve(value) is PdfDictionary)
                {
                    _rejected.Add(at);
                }

                break;
            }

            at = holder.GetRaw("Parent") is PdfReference parent ? parent.Number : -1;
            holder = Get(_current, holder, "Parent") as PdfDictionary;
        }

        return false;
    }

    private bool Justifies(int number, PdfDictionary widget, int page)
    {
        if (number < 0 || Inherited(_current, widget, "V") is not PdfReference value || _current.Resolve(value) is not PdfDictionary signature
            || Name(_current, signature, "Type") == "DocTimeStamp")
        {
            return false;
        }

        int covered = VerifiedRevision(value.Number);
        if (covered < 0 || !Unchanged(_revs[covered], number) || !BringsItsOwnResources(widget))
        {
            return false;
        }

        return page < 0
            || (_revs[covered].GetObject(page) is PdfDictionary then && _revs[covered].Resolve(then.GetRaw("Annots")) is PdfArray annots
                && Enumerable.Range(0, Math.Min(annots.Count, LaterContentLimits.MaxNodes)).Any(i => annots.GetRaw(i) is PdfReference r && r.Number == number));
    }

    // A name the appearance does not bring along is looked up in the form's /DR, which can change later.
    private bool BringsItsOwnResources(PdfDictionary widget)
    {
        var missing = new HashSet<string>(StringComparer.Ordinal);
        return CollectAppearances(_current, widget, missing, wellFormed: true) && missing.Count == 0;
    }

    // The revision a later signature covers when it verifies, or -1.
    private int VerifiedRevision(int number)
    {
        if (_verified.TryGetValue(number, out int known))
        {
            return known;
        }

        int covered = -1;
        // The bound stays per analysis, whether or not a verdict is already there.
        bool allowed = _verified.Count < LaterContentLimits.MaxSignatureChecks;
        if (allowed && _checks.Covered.TryGetValue(number, out int shared))
        {
            covered = shared;
        }
        else if (allowed)
        {
            try
            {
                _checks.Signatures ??= _doc.GetSignatures();
                foreach (PdfSignature s in _checks.Signatures)
                {
                    if (s.Kind == PdfSignatureKind.Signature && s.Dictionary.Reference?.Number == number)
                    {
                        PdfSignatureVerification v = SignatureVerifier.Verify(s, _options, _ct, compareRevisions: false, checks: _checks);
                        if (v.ProvesSigner && v.CoveredRevision >= 0 && v.CoveredRevision < _revs.Count)
                        {
                            covered = v.CoveredRevision;
                        }

                        break;
                    }
                }
            }
            catch (PdfException e) when (e is not PdfSourceChangedException)
            {
                // A signature that cannot be read allows nothing.
            }

            _checks.Covered[number] = covered;
        }

        _verified[number] = covered;
        return covered;
    }

    // The widget and everything it draws with is as it was in the revision the signature covers.
    private bool Unchanged(PdfRevision then, int number)
    {
        var seen = new HashSet<int>();
        var stack = new Stack<PdfObject>();
        stack.Push(new PdfReference(number, 0));
        bool widget = true; // The first dictionary reached: only its own /P, /Parent and /V lead elsewhere.
        int left = LaterContentLimits.MaxNodes;
        while (stack.Count > 0)
        {
            _ct.ThrowIfCancellationRequested();
            if (--left < 0 || --_nodes < 0)
            {
                return false;
            }

            switch (stack.Pop())
            {
                case PdfReference r when seen.Add(r.Number):
                    PdfObject? was = then.GetObject(r.Number);
                    PdfObject? now = _current.GetObject(r.Number);
                    if (was is null || now is null)
                    {
                        if (was is null && now is null)
                        {
                            break;
                        }

                        return false;
                    }

                    if (!ModificationAnalyzer.DeepEqual(was, now))
                    {
                        return false;
                    }

                    stack.Push(now);
                    break;
                case PdfStream s:
                    stack.Push(s.Dictionary);
                    break;
                case PdfDictionary d:
                    foreach (KeyValuePair<string, PdfObject> kv in d.Entries)
                    {
                        if (!widget || kv.Key is not ("P" or "Parent" or "V"))
                        {
                            stack.Push(kv.Value);
                        }
                    }

                    widget = false;

                    break;
                case PdfArray a:
                    for (int i = 0; i < a.Count && stack.Count <= LaterContentLimits.MaxNodes; i++)
                    {
                        stack.Push(a.GetRaw(i));
                    }

                    if (a.Count > LaterContentLimits.MaxNodes)
                    {
                        return false;
                    }

                    break;
            }
        }

        return true;
    }

    // ---- Form fields ----------------------------------------------------------------------------------------------------

    private Fields? _signedFields;
    private Fields? _parentsOnly;
    private bool _signedFieldsUnread;
    private NameTable? _signedNames;

    /// <summary>
    /// What a signed field or widget is, the stricter answer counting: every /Ff bit and every /FT of the dictionary and of
    /// those above it, by /Parent and by the lists that name it.
    /// </summary>
    public FieldKind KindOf(PdfDictionary signed)
    {
        NameTable names = _signedNames ??= new NameTable { Reads = _alsoRead };
        // Where not every field can be followed, only /Parent leads upwards. The walk over the names of the same revisions
        // then leaves the result unknown. That is found out once.
        if (_signedFields is null && !_signedFieldsUnread)
        {
            _signedFields = Reach(_signed, forNames: true);
            _signedFieldsUnread = _signedFields is null;
        }

        FieldNode node = NodeOf(_signedFields ?? _parentsOnly ?? (_parentsOnly = new Fields { Revision = _signed, Reached = [], Listers = [] }), names, signed);
        bool pushButton = (node.Types & ButtonType) != 0 && (node.Flags & (1 << 16)) != 0;
        return new FieldKind(node.Types, (node.Flags & 1) != 0, pushButton, node.Incomplete);
    }

    internal readonly record struct FieldKind(int Types, bool ReadOnly, bool PushButton, bool Incomplete)
    {
        public bool AnySignature => (Types & SignatureType) != 0;

        public bool OnlySignature => Types == SignatureType;
    }

    /// <summary>
    /// Narrows what the permission level frees on a signed field or widget. Keys taken out of <paramref name="free"/> are compared
    /// again: those also returned can only be reported as not checked, the others as not allowed.
    /// </summary>
    public HashSet<string> RestrictField(HashSet<string> free, FieldKind kind, PdfDictionary signed, PdfDictionary current, int number, IReadOnlySet<string> fillKeys, IReadOnlySet<string> annotationKeys)
    {
        var unchecked_ = new HashSet<string>();
        if (free.Count == 0)
        {
            return unchecked_;
        }

        // Only a signature field may be signed although it is read-only.
        if (kind.ReadOnly && !kind.OnlySignature)
        {
            free.Clear();
            return unchecked_;
        }

        if (kind.PushButton)
        {
            free.ExceptWith(fillKeys); // a push button has no value to fill in
        }

        if (kind.Incomplete || !HasShortChain(_signed, signed) || !HasShortChain(_current, current))
        {
            unchecked_.UnionWith(free);
            free.Clear();
            return unchecked_;
        }

        PdfObject? before = _signed.Resolve(Inherited(_signed, signed, "V"));
        PdfObject? after = _current.Resolve(Inherited(_current, current, "V"));
        bool filling = false;

        // Where the dictionaries on the way up disagree about the type, the rules of every one of them apply.
        if (kind.AnySignature)
        {
            if (before is not null)
            {
                unchecked_.UnionWith(["AP", "AS"]);
            }
            else if (after is PdfDictionary v && (v.ContainsKey("ByteRange") || Name(_current, v, "Type") is "Sig" or "DocTimeStamp"))
            {
                // A signature without area whose appearance paints nothing needs no trust: it shows nothing.
                bool unseen = !current.ContainsKey("Kids") && !HasArea(_signed, signed) && !HasArea(_current, current) && SignatureLookIsBlank(_current, current);
                if (!unseen && !SignatureMayShow(number, current, -1))
                {
                    unchecked_.UnionWith(["V", "AP", "AS", "I"]);
                }
            }
            else
            {
                free.ExceptWith(["AP", "AS", "I"]); // the appearance of an unsigned signature field
                if (after is not null)
                {
                    unchecked_.Add("V");
                }
            }
        }

        if ((kind.Types & ButtonType) != 0)
        {
            // A viewer may draw a check box or radio button that is switched with something the signed file did not hold, so no
            // change to its value or state is checked.
            unchecked_.UnionWith(["V", "AP", "AS", "I"]);
        }

        foreach (string? type in ValueTypes(kind, signed))
        {
            bool changed = ValueChanged(before, after, type);
            bool fill = changed && IsEmpty(before, type);
            filling |= fill;
            if (!changed)
            {
                unchecked_.UnionWith(["AP", "AS", "I"]);
            }
            else if (!IsEmpty(before, type) || !ShowedNothing(signed) || !Fits(type, after))
            {
                unchecked_.UnionWith(["V", "I"]);
            }
            else if (fill && !FillStaysInItsBox(signed, current))
            {
                unchecked_.UnionWith(["V", "AP", "AS", "I"]);
            }
        }

        foreach (string key in free)
        {
            // A fill may restyle the border: the new appearance can already draw anything inside the rectangle.
            if (annotationKeys.Contains(key) && key is not ("M" or "NM" or "CreationDate")
                && !(key == "BS" && filling && Get(_current, current, "AP") is not null && !NeedsAppearances(signed: false)))
            {
                unchecked_.Add(key);
            }
        }

        unchecked_.IntersectWith(free);
        free.ExceptWith(unchecked_);

        // Signing software locks the field it fills: where the level lets /F change, a later signature the caller trusts may add
        // Locked and LockedContents (ISO 32000-2 Table 167) to the widget of the field it signs. Neither draws anything.
        if (kind.OnlySignature && before is null && after is PdfDictionary filled && IsSignature(_current, current, filled)
            && unchecked_.Contains("F") && OnlyLocks(signed, current) && Justifies(number, current, -1))
        {
            unchecked_.Remove("F");
            free.Add("F");
        }

        return unchecked_;
    }

    // The types whose values are filled in: all but signature and button fields. A field with no type at all is one of them.
    private IEnumerable<string?> ValueTypes(FieldKind kind, PdfDictionary signed)
    {
        if ((kind.Types & TextType) != 0)
        {
            yield return "Tx";
        }

        if ((kind.Types & ChoiceType) != 0)
        {
            yield return "Ch";
        }

        if (kind.Types == 0 || (kind.Types & OtherType) != 0)
        {
            yield return FieldType(_signed, signed);
        }
    }

    private bool OnlyLocks(PdfDictionary signed, PdfDictionary current)
    {
        const long locks = 128 | 512;
        long before = (long)(Number(Get(_signed, signed, "F")) ?? 0);
        long after = (long)(Number(Get(_current, current, "F")) ?? 0);
        return before != after && (before & ~after) == 0 && (after & ~before & ~locks) == 0;
    }

    private static bool ValueChanged(PdfObject? before, PdfObject? after, string? type) =>
        !(IsEmpty(before, type) && IsEmpty(after, type))
        && (before is null || after is null || !ModificationAnalyzer.DeepEqual(before, after));

    // An empty array says that nothing is selected, which only a choice field can say.
    private static bool IsEmpty(PdfObject? value, string? type) => value switch
    {
        null => true,
        // A byte-order mark alone is a text string with no text (ISO 32000-2 7.9.2.2).
        PdfString s => s.Bytes.Span is [] or [0xFE, 0xFF] or [0xFF, 0xFE] or [0xEF, 0xBB, 0xBF],
        PdfArray a => type == "Ch" && a.Count == 0,
        _ => false,
    };

    /// <summary>Whether the value a field or widget holds, its own or inherited, is not the one it held when signed.</summary>
    public bool HoldsAnotherValue(PdfDictionary signed, PdfDictionary current) =>
        ValueChanged(_signed.Resolve(Inherited(_signed, signed, "V")), _current.Resolve(Inherited(_current, current, "V")), FieldType(_signed, signed));

    /// <summary>
    /// The signed fields and widgets that may not take a value an update set, changed or removed: those below the field it is set
    /// on, and those of the same full name or below that name. Each with the number of the object, and whether that is only not
    /// checked rather than not allowed. A value of its own does not take a field out, and new names are the business of the rules
    /// for additions, except that the value of a new field counts for the signed fields it lists. Ends with number -1 where
    /// fields are nested too deeply; where a limit stopped the work, <see cref="Unfinished"/> says so.
    /// </summary>
    public IEnumerable<(int Number, bool Unchecked)> InheritedFills(Func<PdfDictionary, bool> isLocked,
        IReadOnlyList<PdfSignatureLock> locks, IReadOnlyList<HashSet<string>> lockNames) =>
        FillsBelow(isLocked).Concat(SameNameFills(locks, lockNames));

    private IEnumerable<(int Number, bool Unchecked)> FillsBelow(Func<PdfDictionary, bool> isLocked)
    {
        if (Reach(_current, forNames: false) is not { } fields)
        {
            _cutShort = true;
            yield break;
        }

        bool read = true;
        foreach (PdfDictionary d in fields.Reached)
        {
            _ct.ThrowIfCancellationRequested();
            if (!IsWidget(_current, d) || (Get(_current, d, "Parent") is null or PdfNull && !fields.Listers.ContainsKey(Identity(d))))
            {
                continue;
            }

            if (!HasShortChain(_current, d))
            {
                read = false;
            }
            else if (InheritedFill(d, fields.Listers, isLocked) is { } finding)
            {
                yield return finding;
            }
        }

        if (!read)
        {
            yield return (-1, true); // nested too deeply to be followed
        }
    }

    /// <summary>Whether a field's own /V, /RV or /I is set, changed or removed: what the fields below it are then judged for.</summary>
    public bool SetsValueEntry(PdfDictionary signed, PdfDictionary current) =>
        Array.Exists(ValueEntries, k => !Same(Get(_signed, signed, k), Get(_current, current, k)));

    // Many fields may share what they hold, so each comparison is paid for.
    private static bool Same(PdfObject? a, PdfObject? b) => a is null || b is null ? a is null && b is null : ModificationAnalyzer.DeepEqual(a, b, paid: true);

    // What an update set on a numbered field, or null when it left the value as signed. Read once however many fields are below.
    private ValueSet? ValueSetOn(PdfDictionary field)
    {
        if (field.Reference is not { } reference)
        {
            return null; // written inside another object, which is compared as a whole
        }

        if (!_valuesSet.TryGetValue(reference.Number, out ValueSet? set))
        {
            PdfDictionary signed = _signed.Resolve(reference) as PdfDictionary ?? new PdfDictionary();
            if (SetsValueEntry(signed, field))
            {
                PdfObject? value = Get(_current, field, "V");
                _nodes -= value is PdfArray a ? a.Count : 0;
                set = new ValueSet(value, Fits("Tx", value), Fits("Ch", value));
            }

            _valuesSet.Add(reference.Number, set);
        }

        return set;
    }

    private static object Identity(PdfDictionary d) => d.Reference is { } r ? r.Number : d;

    // The dictionary itself and every field above it, by /Parent and by the lists that name it; null when that goes too far.
    private List<PdfDictionary>? Above(PdfDictionary node, Dictionary<object, List<PdfDictionary>> listedUnder)
    {
        var chain = new List<PdfDictionary> { node };
        var seen = new HashSet<object> { Identity(node) };
        for (int i = 0; i < chain.Count; i++)
        {
            _nodes--;
            if (chain.Count > 2 * LaterContentLimits.MaxDepth)
            {
                return null;
            }

            if (Get(_current, chain[i], "Parent") is PdfDictionary parent && seen.Add(Identity(parent)))
            {
                chain.Add(parent);
            }

            if (listedUnder.TryGetValue(Identity(chain[i]), out List<PdfDictionary>? listers))
            {
                _cutShort |= listers.Count > MaxNamesOrListers;
                foreach (PdfDictionary lister in listers)
                {
                    if (seen.Add(Identity(lister)))
                    {
                        chain.Add(lister);
                    }
                }
            }
        }

        return chain;
    }

    // ISO 32000-2 12.7.4.1 gives a field's own entry precedence over one above it, but not every reader goes by that. So a value
    // set on a field is judged for every field below it, one with a value of its own included, and where the dictionaries on the
    // way up disagree about what the field is, the stricter of them counts.
    private (int Number, bool Unchecked)? InheritedFill(PdfDictionary node, Dictionary<object, List<PdfDictionary>> listedUnder, Func<PdfDictionary, bool> isLocked)
    {
        if (Above(node, listedUnder) is not { } chain)
        {
            _cutShort = true;
            return null;
        }

        // A dictionary written directly in a list has no number of its own: what it held is what the field around it held.
        PdfDictionary? held = chain.Find(static d => d.Reference is not null);
        if (held?.Reference is not { } reference || _signed.Resolve(reference) is not PdfDictionary signed)
        {
            return null;
        }

        var set = new List<ValueSet>();
        var types = new HashSet<string?>();
        long flags = 0;
        foreach (PdfDictionary current in chain)
        {
            if (current != node && ValueSetOn(current) is { } above)
            {
                set.Add(above);
            }

            if (Name(_current, current, "FT") is { } own)
            {
                types.Add(own);
            }

            flags |= (long)(Number(Get(_current, current, "Ff")) ?? 0);
        }

        if (set.Count == 0)
        {
            return null;
        }

        // Only a signature field may be signed although it is read-only; any other value set there is a value like any other.
        bool signing = types.Count == 1 && types.Contains("Sig") && set.TrueForAll(s => IsSignature(_current, node, s.Value));
        bool readOnly = (flags & 1) != 0 && !signing;
        if (readOnly || ((flags & (1 << 16)) != 0 && types.Contains("Btn")) || isLocked(node))
        {
            return (reference.Number, false);
        }

        if (types.Count == 0)
        {
            types.Add(null);
        }

        PdfObject? before = _signed.Resolve(held == node ? Inherited(_signed, signed, "V") : node.GetRaw("V") ?? Inherited(_signed, signed, "V"));
        bool fits = types.All(type => type switch
        {
            // Signing a field that is split from its widget: the signature rules judge the field.
            "Sig" => before is null && set.TrueForAll(s => IsSignature(_current, node, s.Value)),
            "Btn" => false,
            _ => IsEmpty(before, type) && set.TrueForAll(s => s.Value is null || (type == "Tx" && s.FitsText) || (type == "Ch" && s.FitsChoice)),
        });

        // What the field and everything below it showed when signed; a signature field is judged by the rules for signatures.
        if (fits && !types.Contains("Sig"))
        {
            fits = ShowedNothing(signed) && (held == node || ShowedNothing(node));
        }

        return fits ? null : (reference.Number, true);
    }

    // A field counts as empty only when it also showed nothing: every appearance of it and of its widgets paints nothing.
    // Asked once for each field, however many widgets lie below it.
    private bool ShowedNothing(PdfDictionary field)
    {
        if (!_showedNothing.TryGetValue(Identity(field), out bool nothing))
        {
            _showedNothing[Identity(field)] = nothing = ShowedNothingBelow(field);
        }

        return nothing;
    }

    private bool ShowedNothingBelow(PdfDictionary field)
    {
        var stack = new Stack<PdfDictionary>();
        var seen = new HashSet<PdfDictionary>();
        stack.Push(field);
        while (stack.Count > 0)
        {
            _ct.ThrowIfCancellationRequested();
            PdfDictionary d = stack.Pop();
            if (!seen.Add(d))
            {
                continue;
            }

            if (Get(_signed, d, "Kids") is PdfArray kids)
            {
                if ((_nodes -= kids.Count) < 0)
                {
                    return false;
                }

                for (int i = 0; i < kids.Count; i++)
                {
                    if (DictionaryOf(_signed, kids.GetRaw(i)) is not { } kid)
                    {
                        return false;
                    }

                    stack.Push(kid);
                }
            }

            // A list box shows its selection from /I also without a /V.
            if (Get(_signed, d, "I") is PdfArray { Count: > 0 })
            {
                return false;
            }

            if (!PaintsNothing(_signed, d))
            {
                return false;
            }
        }

        return true;
    }

    private bool PaintsNothing(PdfRevision rev, PdfDictionary d) => Noting(rev, () => PaintsNothingUnnoted(rev, d));

    private bool PaintsNothingUnnoted(PdfRevision rev, PdfDictionary d) => Get(rev, d, "AP") switch
    {
        null => true,
        PdfDictionary ap when Paid(ap.Count) => ap.Keys.All(k => Streams(rev, Get(rev, ap, k)).All(s => Passes(rev, s, AppearanceReader.Nothing))),
        _ => false,
    };

    // /N is one stream, every other entry of /AP is a stream too, and none of them paints: a signature has no states.
    private bool SignatureLookIsBlank(PdfRevision rev, PdfDictionary d) => Get(rev, d, "AP") switch
    {
        null => true,
        PdfDictionary ap => Get(rev, ap, "N") is PdfStream
            && ap.Keys.All(k => Get(rev, ap, k) is PdfStream s && Passes(rev, s, AppearanceReader.Nothing)),
        _ => false,
    };

    // Whether the stream, and the forms it draws, hold only what 'allows' lets through, read the strict way.
    private bool Passes(PdfRevision rev, PdfStream appearance, AppearanceAllows allows)
    {
        var streams = new Stack<PdfStream>();
        var seen = new HashSet<PdfStream>();
        streams.Push(appearance);
        while (streams.Count > 0)
        {
            _ct.ThrowIfCancellationRequested();
            PdfStream stream = streams.Pop();
            if (!seen.Add(stream))
            {
                continue;
            }

            if (--_nodes < 0 || seen.Count > LaterContentLimits.MaxForms || Draws(rev, stream, allows) is not { } drawn)
            {
                return false;
            }

            foreach (PdfStream inner in drawn)
            {
                streams.Push(inner);
            }
        }

        return true;
    }

    // Many widgets may share one stream, so each is read once.
    private PdfStream[]? Draws(PdfRevision rev, PdfStream stream, AppearanceAllows allows)
    {
        if (stream.Reference is not { } at)
        {
            return Read(rev, stream, allows);
        }

        if (!_read.TryGetValue((rev, at.Number, allows), out PdfStream[]? drawn))
        {
            _read[(rev, at.Number, allows)] = drawn = Read(rev, stream, allows);
        }

        return drawn;
    }

    // The forms the stream draws, or null when it does not pass.
    private PdfStream[]? Read(PdfRevision rev, PdfStream stream, AppearanceAllows allows)
    {
        bool trusted = (allows & AppearanceAllows.AnyWellFormed) != 0;
        int limit = trusted ? LaterContentLimits.MaxTrustedAppearanceBytes : LaterContentLimits.MaxAppearanceBytes;
        if (_appearanceBytes < 0 || !HasPlainData(rev, stream, allows))
        {
            return null;
        }

        // A stream that is too long was still decoded up to the limit.
        ReadOnlyMemory<byte>? data = stream.DecodeAtMost(limit, _ct);
        _appearanceBytes -= data?.Length ?? limit;
        var forms = new List<string>();
        var fonts = new List<string>();
        if (data is not { } content || _appearanceBytes < 0 || !AppearanceReader.Reads(content.Span, allows, forms, fonts))
        {
            return null;
        }

        // A trusted signer's names are looked up by their own rule.
        if (trusted)
        {
            return [];
        }

        var resources = Get(rev, stream.Dictionary, "Resources") as PdfDictionary;
        if (!fonts.Distinct().All(name => IsPlainFont(rev, resources, name)))
        {
            return null;
        }

        var drawn = new List<PdfStream>();
        foreach (string name in forms.Distinct())
        {
            if (drawn.Count == LaterContentLimits.MaxForms || resources is null || Get(rev, resources, "XObject") is not PdfDictionary objects
                || Get(rev, objects, name) is not PdfStream inner || Name(rev, inner.Dictionary, "Subtype") != "Form")
            {
                return null;
            }

            drawn.Add(inner);
        }

        return [.. drawn];
    }

    // No data outside the file, and no filter or parameter that one viewer applies and another does not. A trusted signer's
    // stream may use any filter of its own.
    private static bool HasPlainData(PdfRevision rev, PdfStream stream, AppearanceAllows allows)
    {
        PdfDictionary d = stream.Dictionary;
        // Some viewers draw an image that is given as an appearance.
        if ((d.ContainsKey("Subtype") && Name(rev, d, "Subtype") != "Form") || d.ContainsKey("F") || d.ContainsKey("FFilter") || d.ContainsKey("FDecodeParms") || d.ContainsKey("DP"))
        {
            return false;
        }

        return (allows & AppearanceAllows.AnyWellFormed) != 0 || (!d.ContainsKey("DecodeParms") && Get(rev, d, "Filter") switch
        {
            null => true,
            PdfName name => name.Value == "FlateDecode",
            PdfArray { Count: 1 } filters => rev.Resolve(filters.GetRaw(0)) is PdfName { Value: "FlateDecode" },
            _ => false,
        });
    }

    // The font is in the appearance's own resources or else in the form's /DR, and is not one that draws with content (Type 3).
    private bool IsPlainFont(PdfRevision rev, PdfDictionary? resources, string name)
    {
        PdfObject? Find(PdfDictionary? from) => from is not null && Get(rev, from, "Font") is PdfDictionary fonts ? Get(rev, fonts, name) : null;
        var form = rev.Catalog is { } catalog ? Get(rev, catalog, "AcroForm") as PdfDictionary : null;
        PdfObject? font = Find(resources);
        if (font is null && form is not null)
        {
            // What /DR gives may well be unchanged, signed objects, so their numbers are noted.
            HashSet<int>? outer = rev.Reads;
            rev.Reads = _alsoRead;
            try
            {
                font = Find(Get(rev, form, "DR") as PdfDictionary);
            }
            finally
            {
                rev.Reads = outer;
            }
        }

        return font is PdfDictionary f && Name(rev, f, "Subtype") is "Type1" or "MMType1" or "TrueType" or "Type0";
    }

    // ISO 32000-2 12.5.5 fits the /BBox, after /Matrix, into /Rect. A fill's appearance must be one that no viewer draws outside
    // the field; a field without area may only get one that paints nothing.
    private bool FillStaysInItsBox(PdfDictionary signed, PdfDictionary current)
    {
        if (Get(_current, current, "AP") is not { } entry)
        {
            return true;
        }

        // /N is one stream and every other entry a stream too: a text or choice field has no states.
        if (entry is not PdfDictionary ap || Get(_current, ap, "N") is not PdfStream)
        {
            return false;
        }

        bool area = HasArea(_signed, signed);
        return ap.Keys.All(k => Get(_current, ap, k) is PdfStream form && IsContained(_current, form, AppearanceReader.FillLook)
            && (area || Passes(_current, form, AppearanceReader.Nothing)));
    }

    private bool IsContained(PdfRevision rev, PdfStream form, AppearanceAllows allows)
    {
        static bool Small(double[] numbers) => Array.TrueForAll(numbers, static n => Math.Abs(n) <= AppearanceReader.MaxContainedNumber);
        return Get(rev, form.Dictionary, "BBox") is { } bbox && Numbers(rev, bbox, 4) is { } b && Small(b)
            && Math.Abs(b[2] - b[0]) >= 1 && Math.Abs(b[3] - b[1]) >= 1 // a thinner box lets some viewers draw outside it
            && (Get(rev, form.Dictionary, "Matrix") is not { } matrix
                || (Numbers(rev, matrix, 6) is { } m && Small(m) && (m[0] * m[3]) - (m[1] * m[2]) != 0))
            && Passes(rev, form, allows);
    }

    private bool Fits(string? type, PdfObject? value) => value is null || type switch
    {
        "Tx" => value is PdfString or PdfStream,
        "Ch" => value is PdfString || (value is PdfArray a && a.Count <= LaterContentLimits.MaxNodes && Paid(a.Count)
            && Enumerable.Range(0, a.Count).All(i => _current.Resolve(a.GetRaw(i)) is PdfString)),
        _ => false,
    };

    private bool NeedsAppearances(bool signed)
    {
        PdfRevision rev = signed ? _signed : _current;
        PdfObject? acroForm = rev.Catalog is { } catalog ? Get(rev, catalog, "AcroForm") : null;
        return acroForm is PdfDictionary form
            ? Get(rev, form, "NeedAppearances") is not (null or PdfBoolean { Value: false })
            : IsOdd(acroForm);
    }

    /// <summary>
    /// Whether every field and widget of the signed revision, those that stand only on a page included, is a signature field
    /// through its whole parent chain, and no FreeText annotation is without its own <c>/DA</c>: nothing there then takes text
    /// settings from the form (ISO 32000-2 12.7.3.3), and a request to redraw the form changes nothing. False when that cannot
    /// be read completely.
    /// </summary>
    public bool HasOnlySignatureFields() => SignedForm() is { Read: true, OnlySignatures: true };

    /// <summary>
    /// Whether something signed refers to a resource of this name that it does not bring along, so that adding it to the form's
    /// default resources changes how it is drawn: an appearance, or a <c>/DA</c> where something other than a signature field may
    /// take its text settings from one. True when that cannot be read completely.
    /// </summary>
    public bool SignedUses(string name) =>
        SignedForm() is var form && (!form.Read || form.Drawn.Contains(name) || (!form.OnlySignatures && form.Settings.Contains(name)));

    /// <summary>
    /// Whether the signed revision has a field that may use the form's default resources (ISO 32000-2 12.7.4.3). True when that
    /// cannot be read completely.
    /// </summary>
    public bool SignedMayUseDefaultResources() => SignedForm() is not { Read: true, UsesDefaults: false };

    // The one test of that, for a widget of a field that is not a signature field: it has a box, and either the form asks for
    // new appearances or the widget has none stored for what it shows. A widget that keeps its size or direction on the page
    // (NoZoom, NoRotate: ISO 32000-2 Table 167) has a box whatever its rectangle says.
    private bool MayUseDefaultResources(PdfDictionary widget) =>
        (HasArea(_signed, widget) || ((long)(Number(Get(_signed, widget, "F")) ?? 0) & (8 | 16)) != 0)
        && (NeedsAppearances(signed: true) || !HasStoredAppearance(widget));

    // A normal appearance that is one stream, or states of which the current one is stored. The state Off is commonly left out.
    private bool HasStoredAppearance(PdfDictionary widget)
    {
        if (Get(_signed, widget, "AP") is not PdfDictionary ap)
        {
            return false;
        }

        return Get(_signed, ap, "N") switch
        {
            PdfStream => true,
            PdfDictionary states => states.Count > 0 && Name(_signed, widget, "AS") is { } state
                && (state == "Off" || Get(_signed, states, state) is PdfStream),
            _ => false,
        };
    }

    private (bool Read, bool OnlySignatures, bool UsesDefaults, HashSet<string> Settings, HashSet<string> Drawn) SignedForm()
    {
        if (_signedForm is { } known)
        {
            return known;
        }

        var settings = new HashSet<string>(StringComparer.Ordinal);
        var drawn = new HashSet<string>(StringComparer.Ordinal);
        bool only = true;
        bool usesDefaults = false;
        bool read;
        try
        {
            (read, only, usesDefaults) = Noting(_signed, () =>
            {
                bool signatures = true, defaults = false;
                bool all = ReadSignedForm(settings, drawn, ref signatures, ref defaults);
                return (all, signatures, defaults);
            });
        }
        catch (PdfException e) when (e is not PdfSourceChangedException)
        {
            read = false;
        }

        (bool, bool, bool, HashSet<string>, HashSet<string>) result = (read, only, usesDefaults, settings, drawn);
        _signedForm = result;
        return result;
    }

    // Visits the form, every field below it and every annotation of every page. False when something cannot be read.
    private bool ReadSignedForm(HashSet<string> settings, HashSet<string> drawn, ref bool only, ref bool usesDefaults)
    {
        if (_signed.Catalog is not { } catalog || Get(_signed, catalog, "Pages") is not PdfDictionary root)
        {
            return false;
        }

        int left = LaterContentLimits.MaxNodes;
        var seen = new HashSet<int>();
        var fields = new Stack<PdfObject>();
        var pages = new Stack<PdfObject>();
        bool Push(Stack<PdfObject> stack, PdfObject? list)
        {
            if (list is null)
            {
                return true;
            }

            if (list is not PdfArray a || a.Count > left)
            {
                return false;
            }

            left -= a.Count;
            for (int i = 0; i < a.Count; i++)
            {
                stack.Push(a.GetRaw(i));
            }

            return true;
        }

        // A signature field through its whole parent chain; the names its /DA and its parents' use are collected on the way.
        bool IsSignatureField(PdfDictionary node)
        {
            bool found = false, other = false;
            var chain = new HashSet<PdfDictionary>();
            for (PdfDictionary? d = node; d is not null; d = Get(_signed, d, "Parent") as PdfDictionary)
            {
                if (--left < 0 || !chain.Add(d) || IsOdd(Get(_signed, d, "Parent")) || !CollectDefaultAppearance(d, settings))
                {
                    return false;
                }

                if (Get(_signed, d, "FT") is { } type)
                {
                    found = true;
                    other |= type is not PdfName { Value: "Sig" };
                }
            }

            return found && !other;
        }

        PdfObject? acroForm = Get(_signed, catalog, "AcroForm");
        if (IsOdd(acroForm)
            || (acroForm is PdfDictionary form && (!CollectDefaultAppearance(form, settings) || !Push(fields, Get(_signed, form, "Fields")))))
        {
            return false;
        }

        while (fields.Count > 0)
        {
            _ct.ThrowIfCancellationRequested();
            PdfObject raw = fields.Pop();
            if (raw is PdfReference r && !seen.Add(r.Number))
            {
                continue;
            }

            if (_signed.Resolve(raw) is not PdfDictionary d)
            {
                return false;
            }

            bool signatureField = IsSignatureField(d);
            only &= signatureField;

            // A node that only groups other fields, or has no widget at all, has nothing on a page.
            if (!signatureField && (d.GetRaw("Subtype") is not null || d.GetRaw("Rect") is not null))
            {
                usesDefaults |= MayUseDefaultResources(d);
            }

            if (!CollectAppearances(_signed, d, drawn) || !Push(fields, Get(_signed, d, "Kids")))
            {
                return false;
            }
        }

        var visited = new HashSet<int>();
        pages.Push(root.Reference is { } top ? top : root);
        while (pages.Count > 0)
        {
            _ct.ThrowIfCancellationRequested();
            PdfObject raw = pages.Pop();
            if (raw is PdfReference r && !visited.Add(r.Number))
            {
                continue;
            }

            if (_signed.Resolve(raw) is not PdfDictionary node)
            {
                return false;
            }

            if (node.GetRaw("Kids") is not null)
            {
                if (!Push(pages, Get(_signed, node, "Kids")))
                {
                    return false;
                }

                continue;
            }

            if (Get(_signed, node, "Annots") is not { } list)
            {
                continue;
            }

            if (list is not PdfArray annots || annots.Count > left)
            {
                return false;
            }

            left -= annots.Count;
            for (int i = 0; i < annots.Count; i++)
            {
                PdfObject? entry = _signed.Resolve(annots.GetRaw(i));
                if (entry is PdfStream)
                {
                    return false;
                }

                if (entry is not PdfDictionary annot)
                {
                    continue;
                }

                PdfObject? subtype = Get(_signed, annot, "Subtype");
                if (subtype is PdfName { Value: "Widget" })
                {
                    bool signatureField = IsSignatureField(annot);
                    only &= signatureField;
                    usesDefaults |= !signatureField && MayUseDefaultResources(annot);
                }
                else if (!CollectDefaultAppearance(annot, settings))
                {
                    return false;
                }
                else if (subtype is PdfName { Value: "FreeText" } && Get(_signed, annot, "DA") is null)
                {
                    only = false;
                }

                if (!CollectAppearances(_signed, annot, drawn))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private bool CollectDefaultAppearance(PdfDictionary d, HashSet<string> names) =>
        Get(_signed, d, "DA") is not PdfString da || CollectNames(_signed, da.Bytes, null, names);

    // The names the streams of /AP, and the forms, patterns and Type 3 glyphs they draw with, use without having them in their
    // own resources.
    private bool CollectAppearances(PdfRevision rev, PdfDictionary d, HashSet<string> names, bool wellFormed = false)
    {
        PdfObject? appearances = Get(rev, d, "AP");
        if (appearances is not PdfDictionary ap)
        {
            return !IsOdd(appearances);
        }

        var streams = new Stack<(PdfStream Stream, PdfDictionary? Resources)>();
        void Draws(PdfStream stream) => streams.Push((stream, Get(rev, stream.Dictionary, "Resources") as PdfDictionary));
        foreach (PdfStream stream in ap.Keys.SelectMany(state => Streams(rev, Get(rev, ap, state))))
        {
            Draws(stream);
        }

        var visited = new HashSet<PdfStream>();
        while (streams.Count > 0)
        {
            _ct.ThrowIfCancellationRequested();
            (PdfStream current, PdfDictionary? resources) = streams.Pop();
            if (!visited.Add(current))
            {
                continue;
            }

            if (wellFormed && !Passes(rev, current, AppearanceReader.Trusted))
            {
                return false;
            }

            if (_nodes < 0 || visited.Count > LaterContentLimits.MaxForms || !CollectNames(rev, current.GetDecodedBytes(_ct), resources, names))
            {
                return false;
            }

            if (resources is null)
            {
                continue;
            }

            foreach (PdfStream inner in Entries(rev, resources, "XObject").OfType<PdfStream>().Where(x => Name(rev, x.Dictionary, "Subtype") == "Form")
                .Concat(Entries(rev, resources, "Pattern").OfType<PdfStream>()))
            {
                Draws(inner);
            }

            foreach (PdfDictionary state in Entries(rev, resources, "ExtGState").OfType<PdfDictionary>())
            {
                if (Get(rev, state, "SMask") is PdfDictionary mask && Get(rev, mask, "G") is PdfStream group)
                {
                    Draws(group);
                }
            }

            foreach (PdfDictionary font in Entries(rev, resources, "Font").OfType<PdfDictionary>())
            {
                var own = Get(rev, font, "Resources") as PdfDictionary;
                foreach (PdfStream glyph in Entries(rev, font, "CharProcs").OfType<PdfStream>())
                {
                    streams.Push((glyph, own));
                }
            }
        }

        return true;
    }

    private static IEnumerable<PdfObject?> Entries(PdfRevision rev, PdfDictionary d, string key) =>
        Get(rev, d, key) is PdfDictionary entries ? entries.Keys.Take(LaterContentLimits.MaxForms).Select(name => Get(rev, entries, name)) : [];

    // One appearance stream, or a dictionary of one per state.
    // Charges a walk through a list that many fields may share; always true.
    private static bool Paid(int entries)
    {
        WorkMeter.Charge(16L * entries);
        return true;
    }

    private static IEnumerable<PdfStream> Streams(PdfRevision rev, PdfObject? entry) => entry switch
    {
        PdfStream stream => [stream],
        PdfDictionary states when Paid(states.Count) => states.Keys.Select(state => Get(rev, states, state)).OfType<PdfStream>(),
        _ => [],
    };

    private bool CollectNames(PdfRevision rev, ReadOnlyMemory<byte> data, PdfDictionary? resources, HashSet<string> names)
    {
        if ((_nodes -= data.Length) < 0)
        {
            return false;
        }

        var lexer = new ContentLexer(data, LaterContentLimits.MaxDepth);
        string? last = null;
        while (true)
        {
            ContentToken token = lexer.Next(out Operand operand, out ContentOp op);
            if (token == ContentToken.End)
            {
                return true;
            }

            if (token == ContentToken.Operand)
            {
                last = operand.Kind switch { OperandKind.Name => operand.Name, OperandKind.Number => last, _ => null };
                continue;
            }

            string? category = op switch
            {
                ContentOp.TextFont => "Font",
                ContentOp.SetExtGState => "ExtGState",
                ContentOp.Do => "XObject",
                ContentOp.Shading => "Shading",
                ContentOp.FillSpaceName or ContentOp.StrokeSpaceName => "ColorSpace",
                ContentOp.FillColorN or ContentOp.StrokeColorN => "Pattern",
                ContentOp.BeginMarkedProps or ContentOp.MarkPointProps => "Properties",
                _ => null,
            };
            if (category is not null && last is not (null or "DeviceGray" or "DeviceRGB" or "DeviceCMYK" or "Pattern")
                && !(resources is not null && Get(rev, resources, category) is PdfDictionary own && own.ContainsKey(last)))
            {
                names.Add(last);
            }

            last = null;
        }
    }

    // ---- Reading --------------------------------------------------------------------------------------------------------

    private static PdfObject? Get(PdfRevision rev, PdfDictionary d, string key) => rev.Resolve(d.GetRaw(key));

    private static string? Name(PdfRevision rev, PdfDictionary d, string key) => (Get(rev, d, key) as PdfName)?.Value;

    private static PdfDictionary? DictionaryOf(PdfRevision rev, PdfObject raw) =>
        rev.Resolve(raw) switch { PdfDictionary d => d, PdfStream s => s.Dictionary, _ => null };

    // ISO 32000-2 12.7.4.1: field attributes are inherited through /Parent. The value comes back unresolved.
    private static PdfObject? Inherited(PdfRevision rev, PdfDictionary d, string key)
    {
        PdfDictionary? current = d;
        for (int i = 0; i < LaterContentLimits.MaxDepth && current is not null; i++)
        {
            if (current.GetRaw(key) is { } raw && rev.Resolve(raw) is not null)
            {
                return raw;
            }

            current = Get(rev, current, "Parent") as PdfDictionary;
        }

        return null;
    }

    private static string? FieldType(PdfRevision rev, PdfDictionary d) => (rev.Resolve(Inherited(rev, d, "FT")) as PdfName)?.Value;

    private static double? Number(PdfObject? o) => o switch
    {
        PdfInteger i => i.Value,
        PdfReal r when double.IsFinite(r.Value) => r.Value,
        _ => null,
    };

    private static double[]? Numbers(PdfRevision rev, PdfObject o, int count)
    {
        if (o is not PdfArray a || a.Count != count)
        {
            return null;
        }

        var values = new double[count];
        for (int i = 0; i < count; i++)
        {
            if (Number(rev.Resolve(a.GetRaw(i))) is not { } v)
            {
                return null;
            }

            values[i] = v;
        }

        return values;
    }
}
