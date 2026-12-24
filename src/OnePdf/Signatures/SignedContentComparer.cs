using System.Linq;

namespace OnePdf.Internal;

/// <summary>One place where the document no longer resolves to what was signed, and the change is not a permitted one.</summary>
/// <remarks><c>Unchecked</c> marks a change that shows on a page and could not be confirmed to leave it readable.</remarks>
internal readonly record struct SignedDifference(int ObjectNumber, PdfChangeCategory Category, string Description, bool Unchecked = false);

/// <summary>
/// Walks the signed document and the current one side by side, from the catalog and the encryption dictionary, and reports
/// every difference that no rule permits. What an object is follows from where the signed document reaches it, never from what a
/// later update says about it, and an object reached in several places is judged in each. Which objects the updates list in their
/// cross-reference data plays no part: only what a reference resolves to.
/// <list type="bullet">
/// <item>The signed side is read from the signed bytes alone, so nothing appended later can affect how it reads.</item>
/// <item>Page content, resources and anything else not named below must resolve to the same values and stream data.</item>
/// <item>Page annotation lists, the form, fields and annotations may change as the permission level allows (ISO 32000-2 Table 257).
/// Where such a change could alter what a page shows, <see cref="LaterContent"/> decides; what it cannot confirm is reported as
/// not checked.</item>
/// <item><c>/DSS</c>, a new metadata stream and the document information dictionary are not compared.</item>
/// </list>
/// The walk is iterative and bounded in proportion to the file; reaching a bound is itself a difference.
/// </summary>
internal sealed class SignedContentComparer
{
    private const int BaseNodeBudget = 1 << 23;
    private const long BaseByteBudget = 1L << 30;
    private const int MaxDifferences = 1 << 16;

    private enum Mode
    {
        /// <summary>Painted content and what it uses: compared completely.</summary>
        Shown,

        /// <summary>Other catalog and dictionary entries: compared completely, but pages, fields and annotations by identity.</summary>
        Linked,
        PageNode,
        Annotation,
        Field,
        Form,
    }

    private readonly record struct Item(PdfObject? Signed, PdfObject? Current, Mode Mode, PdfChangeCategory Category, int SignedNumber, int Number, bool Unchecked = false);

    private readonly PdfRevision _signed;
    private readonly PdfRevision _current;
    private readonly PdfDocument _doc;
    private readonly ModificationAnalyzer.Context _judge;
    private readonly int _level;
    private readonly CancellationToken _ct;
    private readonly Stack<Item> _work = new();
    private bool _valueChanged; // Some field or widget holds a value it did not hold when signed.
    private readonly HashSet<(int, int, Mode, bool)> _visited = [];
    private readonly LaterContent _later;
    private readonly HashSet<int> _pageNodes = [];
    private readonly HashSet<int> _owned = [];
    private readonly Dictionary<int, SignedDifference> _differences = [];
    private readonly bool _encrypted;
    private long _nodes;
    private long _bytes;

    private SignedContentComparer(PdfDocument doc, PdfRevision signed, PdfRevision current, LaterContent later, ModificationAnalyzer.Context judge, int level, CancellationToken ct)
    {
        _later = later;
        _doc = doc;
        _signed = signed;
        _current = current;
        _judge = judge;
        _level = level;
        _ct = ct;
        _encrypted = doc.IsEncrypted;
        _nodes = BaseNodeBudget + doc.FileLength;
        _bytes = BaseByteBudget + (8 * doc.FileLength);
    }

    /// <summary>The differences, or null when the walk reached a bound and its result is incomplete.</summary>
    public static IReadOnlyCollection<SignedDifference>? Compare(PdfDocument doc, PdfDocument signed, PdfRevision current,
        IReadOnlyList<PdfRevision> revisions, PdfSignatureVerifyOptions options, SignatureChecks checks, ModificationAnalyzer.Context judge, int level, ISet<int> refusedAdditions, ISet<int> alsoRead, bool formChanged, List<string> gaveUp, CancellationToken ct)
    {
        var later = new LaterContent(doc, signed.Revisions[^1], current, revisions, options, checks, ct);
        var comparer = new SignedContentComparer(doc, signed.Revisions[^1], current, later, judge, level, ct);
        bool complete = comparer.Run(signed);
        refusedAdditions.UnionWith(later.RefusedAdditions);
        if ((formChanged || comparer._valueChanged || later.NamesToJudge) && later.WrongEntryType() is { } wrong)
        {
            gaveUp.Add(wrong);
        }

        if (comparer._unfinished is { } unfinished)
        {
            gaveUp.Add(unfinished);
        }

        alsoRead.UnionWith(later.AlsoRead);
        return complete ? comparer._differences.Values : null;
    }

    /// <summary>Every object number reachable from a catalog, by any path. Null when a bound was reached.</summary>
    public static HashSet<int>? Reachable(PdfRevision revision, PdfObject? root, long budget, CancellationToken ct)
    {
        var seen = new HashSet<int>();
        var stack = new Stack<PdfObject>();
        if (root is not null)
        {
            stack.Push(root);
        }

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            if (--budget < 0)
            {
                return null;
            }

            switch (stack.Pop())
            {
                case PdfReference r:
                    if (seen.Add(r.Number) && revision.GetObject(r.Number) is { } target)
                    {
                        stack.Push(target);
                    }

                    break;
                case PdfDictionary d:
                    foreach (KeyValuePair<string, PdfObject> kv in d.Entries)
                    {
                        stack.Push(kv.Value);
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

        return seen;
    }

    private bool Run(PdfDocument signedDocument)
    {
        PdfDictionary signedCatalog = signedDocument.Catalog;
        PdfDictionary catalog = _doc.Catalog;
        CollectOwned(signedCatalog);
        CompareEncryption(signedDocument);
        CompareCatalog(signedCatalog, catalog);
        while (_work.Count > 0)
        {
            _ct.ThrowIfCancellationRequested();
            if (--_nodes < 0 || _bytes < 0 || _differences.Count >= MaxDifferences)
            {
                return false;
            }

            Process(_work.Pop());
        }

        if (_valueChanged || _later.NamesToJudge)
        {
            CompareInheritedValues(catalog);
        }

        foreach (int number in _later.RejectedSignatures)
        {
            Add(new SignedDifference(number, PdfChangeCategory.NewSignature,
                "a later signature that shows on the page does not count: it is not trusted, or does not cover what it shows; it could not be checked",
                Unchecked: true));
        }

        return true;
    }

    private string? _unfinished;

    // A value set on a field is judged for every field below it, and for every field of its name.
    private void CompareInheritedValues(PdfDictionary catalog)
    {
        foreach ((int number, bool unchecked_) in _later.InheritedFills(_judge.IsFieldLocked, _judge.Locks, _judge.LockNames))
        {
            Add(new SignedDifference(number >= 0 ? number : catalog.Reference?.Number ?? -1, PdfChangeCategory.FormFieldValue,
                "a value was set on a field above this one or of its name" + (unchecked_ ? ", which could not be checked" : " and may not be given"),
                unchecked_));
        }

        _unfinished = _later.Unfinished;
    }

    private void CompareEncryption(PdfDocument signedDocument)
    {
        PdfObject? before = signedDocument.Trailer.GetRaw("Encrypt");
        PdfObject? after = _doc.Trailer.GetRaw("Encrypt");
        if (before is null && after is null)
        {
            return;
        }

        Push(before, after, Mode.Shown, PdfChangeCategory.Other, default);

        // ISO 32000-2 7.6.4.3: the first file identifier enters the key of the older revisions of the standard handler.
        PdfObject? oldId = (_signed.Resolve(signedDocument.Trailer.GetRaw("ID")) as PdfArray) is { Count: > 0 } a ? a.GetRaw(0) : null;
        PdfObject? newId = (_current.Resolve(_doc.Trailer.GetRaw("ID")) as PdfArray) is { Count: > 0 } b ? b.GetRaw(0) : null;
        Push(oldId, newId, Mode.Shown, PdfChangeCategory.Other, default);
    }

    private void CompareCatalog(PdfDictionary b, PdfDictionary a)
    {
        var here = new Item(b, a, Mode.Linked, PdfChangeCategory.Other, b.Reference?.Number ?? -1, a.Reference?.Number ?? -1);
        foreach (string key in Keys(b, a))
        {
            PdfObject? x = b.GetRaw(key);
            PdfObject? y = a.GetRaw(key);
            switch (key)
            {
                case "Pages":
                    PushSameIdentity(x, y, Mode.PageNode, PdfChangeCategory.PageContent, here);
                    break;
                case "AcroForm":
                    Push(x, y, Mode.Form, PdfChangeCategory.FormFieldValue, here);
                    break;
                case "DSS":
                    break;
                case "Version" when ModificationAnalyzer.KeepsOrRaisesVersion(_doc.Version, _signed, x, _current, y):
                    break;
                case "Extensions" when ModificationAnalyzer.OnlyAddsExtensions(_signed, x, _current, y):
                    break;
                case "Metadata":
                    // Another metadata stream is for the revision rules to judge; the signed one, if still named, must be as it was.
                    if (x is PdfReference was && y is PdfReference now && was.Number == now.Number)
                    {
                        Push(x, y, Mode.Shown, PdfChangeCategory.Other, here);
                    }

                    break;
                default:
                    Push(x, y, Mode.Linked, PdfChangeCategory.Other, here);
                    break;
            }
        }
    }

    // ---- The walk -------------------------------------------------------------------------------------------------------

    private static IEnumerable<string> Keys(PdfDictionary a, PdfDictionary b) => a.Keys.Concat(b.Keys.Where(k => !a.ContainsKey(k)));

    private void Report(in Item at, string what)
    {
        int number = at.Number >= 0 ? at.Number : at.SignedNumber;
        Add(new SignedDifference(number, at.Category, what + " differs from what was signed" + (at.Unchecked ? " and could not be checked" : string.Empty), at.Unchecked));
    }

    // A change that is refused outright says more than one that could not be checked.
    private void Add(SignedDifference difference)
    {
        if (!_differences.TryGetValue(difference.ObjectNumber, out SignedDifference had)
            || (had.Unchecked && (!difference.Unchecked || difference.Category == PdfChangeCategory.NewSignature)))
        {
            _differences[difference.ObjectNumber] = difference;
        }
    }

    private void Push(PdfObject? signed, PdfObject? current, Mode mode, PdfChangeCategory category, in Item from, bool soft = false)
    {
        soft |= from.Unchecked;
        int signedNumber = from.SignedNumber;
        int number = from.Number;
        if (from.Signed is null && from.Current is null)
        {
            signedNumber = number = -1;
        }

        var sr = signed as PdfReference;
        var cr = current as PdfReference;
        if (sr is not null && cr is not null && _visited.Contains((sr.Number, cr.Number, mode, soft)))
        {
            return;
        }

        if (sr is not null)
        {
            signedNumber = sr.Number;
            signed = _signed.Resolve(sr);

            // Pages, and in non-painted places fields and annotations, have their own comparison: here they must be the same object.
            if (signed is PdfDictionary && (mode == Mode.Shown ? _pageNodes.Contains(sr.Number) : mode == Mode.Linked && _owned.Contains(sr.Number)))
            {
                if (cr is null || cr.Number != sr.Number)
                {
                    Report(new Item(null, null, mode, category, signedNumber, cr?.Number ?? number, soft), "a reference");
                }

                return;
            }
        }

        if (cr is not null)
        {
            number = cr.Number;
            current = _current.Resolve(cr);
        }

        if ((sr is not null || cr is not null) && !_visited.Add((signedNumber, number, mode, soft)))
        {
            return;
        }

        _work.Push(new Item(signed, current, mode, category, signedNumber, number, soft));
    }

    /// <summary>Like <see cref="Push"/>, for places where naming another object is a change even if the two look alike.</summary>
    private void PushSameIdentity(PdfObject? signed, PdfObject? current, Mode mode, PdfChangeCategory category, in Item from)
    {
        if ((signed as PdfReference)?.Number != (current as PdfReference)?.Number)
        {
            Report(new Item(null, null, mode, category, (signed as PdfReference)?.Number ?? from.SignedNumber, (current as PdfReference)?.Number ?? from.Number, from.Unchecked), "a reference");
        }

        Push(signed, current, mode, category, from);
    }

    private void Process(in Item item)
    {
        PdfObject? x = item.Signed is PdfNull ? null : item.Signed;
        PdfObject? y = item.Current is PdfNull ? null : item.Current;
        if (x is null && y is null)
        {
            return;
        }

        if (item.Mode is Mode.Annotation or Mode.Field)
        {
            // An entry that pointed nowhere when signed, or points nowhere now, adds or removes an annotation or a field.
            if (x is null || y is null)
            {
                _later.NamesToJudge = true;
                if (_level < (item.Mode == Mode.Field && x is null ? 2 : 3))
                {
                    Report(item, "an annotation or field");
                }
                else if (!_later.ShowsNothing(signed: y is null, (x ?? y)!))
                {
                    Report(item with { Unchecked = true }, "an annotation or field");
                }

                return;
            }

            if (x is PdfDictionary a && y is PdfDictionary b)
            {
                CompareWidgetOrAnnotation(a, b, item);
                return;
            }
        }

        if (item.Mode == Mode.Form)
        {
            CompareForm(x, y as PdfDictionary, item);
            return;
        }

        if (x is null || y is null)
        {
            Report(item, "an object");
            return;
        }

        if (item.Mode == Mode.PageNode && x is PdfDictionary node && y is PdfDictionary other)
        {
            ComparePageNode(node, other, item);
            return;
        }

        CompareValues(x, y, item);
    }

    private void CompareValues(PdfObject x, PdfObject y, in Item item)
    {
        Mode mode = item.Mode == Mode.Linked ? Mode.Linked : Mode.Shown;
        switch (x)
        {
            case PdfDictionary a when y is PdfDictionary b:
                foreach (string key in Keys(a, b))
                {
                    Push(a.GetRaw(key), b.GetRaw(key), mode, item.Category, item);
                }

                return;
            case PdfArray a when y is PdfArray b && a.Count == b.Count:
                _nodes -= a.Count;
                for (int i = 0; i < a.Count && _nodes >= 0; i++)
                {
                    Push(a.GetRaw(i), b.GetRaw(i), mode, item.Category, item);
                }

                return;
            case PdfStream a when y is PdfStream b:
                CompareStreams(a, b, mode, item);
                return;
            case PdfInteger a when y is PdfInteger b && a.Value == b.Value:
            case PdfReal c when y is PdfReal d && c.Value == d.Value:
            case PdfInteger e when y is PdfReal f && e.Value == f.Value:
            case PdfReal g when y is PdfInteger h && g.Value == h.Value:
            case PdfBoolean i when y is PdfBoolean j && i.Value == j.Value:
            case PdfName k when y is PdfName l && k.Value == l.Value:
            case PdfString m when y is PdfString n && m.Bytes.Span.SequenceEqual(n.Bytes.Span):
                return;
            default:
                Report(item, "a value");
                return;
        }
    }

    private void CompareStreams(PdfStream a, PdfStream b, Mode mode, in Item item)
    {
        // ISO 32000-2 7.6.3: the object and generation numbers enter the key, so equal stored bytes need not read the same.
        if (_encrypted && a.Reference is { } was && b.Reference is { } now && (was.Number != now.Number || was.Generation != now.Generation))
        {
            Report(item, "an encrypted stream");
            return;
        }

        foreach (string key in Keys(a.Dictionary, b.Dictionary))
        {
            if (key != "Length")
            {
                Push(a.Dictionary.GetRaw(key), b.Dictionary.GetRaw(key), mode, item.Category, item);
            }
        }

        ReadOnlySpan<byte> before = a.GetRawBytes().Span;
        ReadOnlySpan<byte> after = b.GetRawBytes().Span;
        _bytes -= before.Length + (long)after.Length;
        if (!before.SequenceEqual(after))
        {
            Report(item, "stream data");
        }
    }

    // ---- Pages ----------------------------------------------------------------------------------------------------------

    private void ComparePageNode(PdfDictionary a, PdfDictionary b, in Item item)
    {
        foreach (string key in Keys(a, b))
        {
            PdfObject? x = a.GetRaw(key);
            PdfObject? y = b.GetRaw(key);
            switch (key)
            {
                case "Kids" when _signed.Resolve(x) is PdfArray kids:
                    if (_current.Resolve(y) is not PdfArray now || now.Count != kids.Count)
                    {
                        Report(item, "the list of pages");
                        break;
                    }

                    _nodes -= kids.Count;
                    for (int i = 0; i < kids.Count && _nodes >= 0; i++)
                    {
                        PushSameIdentity(kids.GetRaw(i), now.GetRaw(i), Mode.PageNode, PdfChangeCategory.PageContent, item);
                    }

                    break;
                case "Parent":
                    // Attributes are inherited along /Parent, so that node is compared whether or not the tree lists it.
                    PushSameIdentity(x, y, Mode.PageNode, PdfChangeCategory.PageContent, item);
                    break;
                case "Annots":
                    CompareAnnotationList(x, y, item);
                    break;
                case "Contents" or "Resources" or "Group":
                    Push(x, y, Mode.Shown, PdfChangeCategory.PageContent, item);
                    break;
                default:
                    Push(x, y, Mode.Linked, PdfChangeCategory.PageContent, item);
                    break;
            }
        }
    }

    private void CompareAnnotationList(PdfObject? x, PdfObject? y, in Item page)
    {
        PdfObject? before = _signed.Resolve(x);
        PdfObject? after = _current.Resolve(y);
        if (before is not (null or PdfArray) || after is not (null or PdfArray))
        {
            Push(x, y, Mode.Shown, PdfChangeCategory.Annotation, page);
            return;
        }

        var a = before as PdfArray;
        var b = after as PdfArray;
        JudgeList(a, b, y, page, page.Number, "the page's annotation list");
        CompareEntries(a, b, Mode.Annotation, PdfChangeCategory.Annotation, page);
    }

    private void JudgeList(PdfArray? before, PdfArray? after, PdfObject? raw, in Item holder, int page, string what)
    {
        _judge.Current = (raw as PdfReference)?.Number ?? holder.Number;
        _nodes -= (before?.Count ?? 0) + (long)(after?.Count ?? 0);
        ModificationAnalyzer.Verdict verdict = _judge.JudgeAppended(before, after, what);
        int number = _judge.Current;
        if (!verdict.Allowed)
        {
            Add(new SignedDifference(number, verdict.Category, verdict.Description));
        }
        else if (_later.ListProblem(before, after, page) is { } problem)
        {
            Add(new SignedDifference(number, verdict.Category, what + " " + problem + "; it could not be checked", Unchecked: true));
        }
    }

    // Entries the signed list had and the current one still has; added and removed ones are the list's business.
    private void CompareEntries(PdfArray? before, PdfArray? after, Mode mode, PdfChangeCategory category, in Item holder)
    {
        if (before is null)
        {
            return;
        }

        var named = new Dictionary<int, PdfObject>();
        for (int i = 0; after is not null && i < after.Count && _nodes >= 0; i++)
        {
            if (after.GetRaw(i) is PdfReference r)
            {
                named[r.Number] = r;
            }
        }

        for (int i = 0; i < before.Count && _nodes >= 0; i++)
        {
            PdfObject x = before.GetRaw(i);
            if (x is PdfReference r)
            {
                if (named.TryGetValue(r.Number, out PdfObject? y))
                {
                    Push(x, y, mode, category, holder);
                }
            }
            else if (after is not null && i < after.Count)
            {
                Push(x, after.GetRaw(i), mode, category, holder);
            }
        }
    }

    // ---- Annotations, fields and the form -------------------------------------------------------------------------------

    private void CompareWidgetOrAnnotation(PdfDictionary a, PdfDictionary b, in Item item)
    {
        string? subtype = a.GetName("Subtype");
        bool field = subtype == "Widget" || (subtype is null && (item.Mode == Mode.Field || a.ContainsKey("FT") || a.ContainsKey("T")));
        // A list takes a dictionary for a widget on less than this comparison does.
        _later.NamesToJudge |= !field && _later.SetsValueEntry(a, b);
        if (!field && _level >= 3)
        {
            CompareChangedAnnotation(a, b, item);
            return;
        }

        HashSet<string> free = [];
        HashSet<string> soft = [];
        if (field)
        {
            LaterContent.FieldKind kind = _later.KindOf(a);
            free = _judge.FreeFieldKeys(a, b, item.Number, kind);
            soft = _later.RestrictField(free, kind, a, b, item.Number, ModificationAnalyzer.FillKeys, ModificationAnalyzer.AnnotKeys);
            _valueChanged |= _later.HoldsAnotherValue(a, b) || _later.SetsValueEntry(a, b);
        }

        foreach (string key in Keys(a, b))
        {
            if (free.Contains(key))
            {
                continue;
            }

            PdfObject? x = a.GetRaw(key);
            PdfObject? y = b.GetRaw(key);
            switch (key)
            {
                case "Parent":
                    PushSameIdentity(x, y, Mode.Field, PdfChangeCategory.FormFieldValue, item);
                    break;
                case "Kids" when _signed.Resolve(x) is PdfArray kids:
                    if (_current.Resolve(y) is not PdfArray now || now.Count != kids.Count)
                    {
                        Report(item, "the field's widgets");
                        break;
                    }

                    _nodes -= kids.Count;
                    for (int i = 0; i < kids.Count && _nodes >= 0; i++)
                    {
                        PushSameIdentity(kids.GetRaw(i), now.GetRaw(i), Mode.Field, PdfChangeCategory.FormFieldValue, item);
                    }

                    break;
                case "AP":
                    Push(x, y, Mode.Shown, item.Category, item, soft.Contains(key));
                    break;
                default:
                    Push(x, y, Mode.Linked, item.Category, item, soft.Contains(key));
                    break;
            }
        }
    }

    // Where annotations may change, a change to one that shows is only confirmed harmless when it touches nothing a viewer draws.
    private void CompareChangedAnnotation(PdfDictionary a, PdfDictionary b, in Item item)
    {
        foreach (string key in Keys(a, b))
        {
            // ISO 32000-2 Table 166: the date and the name of an annotation are bookkeeping; anything else may change what a
            // viewer draws or does. Values are compared resolved.
            if (key is not ("M" or "NM" or "CreationDate"))
            {
                Push(a.GetRaw(key), b.GetRaw(key), key == "AP" ? Mode.Shown : Mode.Linked, item.Category, item, soft: true);
            }
        }
    }

    private void CompareForm(PdfObject? signed, PdfDictionary? b, in Item item)
    {
        // A form that was something else than a dictionary when signed may still have been read as one.
        var a = signed as PdfDictionary;
        if (b is null || IsOdd(signed))
        {
            Report(item, "the form definition");
            return;
        }

        if (a is null)
        {
            _later.NamesToJudge |= b.GetRaw("Fields") is not null;
            _judge.Current = item.Number;
            ModificationAnalyzer.Verdict verdict = _judge.AcroFormVerdict(null, b);
            if (!verdict.Allowed)
            {
                Report(item, "the form definition");
            }
            else if (HoldsOddResources(b.GetRaw("DR")))
            {
                Report(item, "the form's default resources");
            }
            else if ((_level >= 2 && ChangesSignedDrawing(b)) || AddsUsableResources(null, b.GetRaw("DR")))
            {
                Report(item with { Unchecked = true }, "the form definition");
            }

            return;
        }

        _judge.Current = item.Number;
        bool signing = _level >= 2 || _judge.IsTimestampUpdate();
        foreach (string key in Keys(a, b))
        {
            PdfObject? x = a.GetRaw(key);
            PdfObject? y = b.GetRaw(key);
            switch (key)
            {
                case "Fields" when IsOddList(_signed.Resolve(x)) || IsOddList(_current.Resolve(y)):
                    Push(x, y, Mode.Shown, PdfChangeCategory.FormFieldValue, item);
                    break;
                case "Fields":
                    var before = _signed.Resolve(x) as PdfArray;
                    var after = _current.Resolve(y) as PdfArray;
                    JudgeList(before, after, y, item, -1, "the form's field list");
                    CompareEntries(before, after, Mode.Field, PdfChangeCategory.FormFieldValue, item);
                    break;
                case "SigFlags":
                    long was = a.GetInt("SigFlags");
                    long now = b.GetInt("SigFlags");
                    if (was != now && ((was & ~now) != 0 || !signing))
                    {
                        Report(item, "the form's signature flags");
                    }

                    break;
                case "DR":
                    CompareDefaultResources(x, y, signing, item);
                    break;
                case "DA" or "Q" when _level >= 2:
                    // These make viewers redraw fields that were signed. One that is new matters to no signature field.
                    if (x is null && _later.HasOnlySignatureFields())
                    {
                        break;
                    }

                    Push(x, y, Mode.Linked, PdfChangeCategory.FormFieldValue, item, soft: true);
                    break;
                case "NeedAppearances" when _level >= 2:
                    if (IsSet(_current.Resolve(y)) && !IsSet(_signed.Resolve(x)) && !_later.HasOnlySignatureFields())
                    {
                        Report(item with { Unchecked = true }, "the request to redraw the form");
                    }

                    break;
                case "XFA":
                    Push(x, y, Mode.Shown, PdfChangeCategory.Other, item);
                    break;
                default:
                    Push(x, y, Mode.Linked, PdfChangeCategory.Other, item);
                    break;
            }
        }
    }

    // A form that is new can still change how what was signed is drawn: by asking for a redraw, or by giving text settings or
// resources to what the signed pages hold.
private bool ChangesSignedDrawing(PdfDictionary form)
{
    if ((form.GetRaw("DA") is not null || form.GetRaw("Q") is not null || IsSet(_current.Resolve(form.GetRaw("NeedAppearances"))))
        && !_later.HasOnlySignatureFields())
    {
        return true;
    }

    return _current.Resolve(form.GetRaw("DR")) is PdfDictionary resources
        && resources.Keys.Any(category => _current.Resolve(resources.GetRaw(category)) is PdfDictionary names && names.Keys.Any(_later.SignedUses));
}

private static bool IsSet(PdfObject? flag) => flag is not (null or PdfBoolean { Value: false });

    // /DR may gain resources where signing is permitted; a change to one it had makes viewers redraw signed fields.
    private void CompareDefaultResources(PdfObject? x, PdfObject? y, bool mayGrow, in Item form)
    {
        var a = _signed.Resolve(x) as PdfDictionary;
        var b = _current.Resolve(y) as PdfDictionary;

        // Default resources that are not a plain dictionary may still be read as one. They must stay as they were, whatever the
        // signed fields are.
        if (IsOdd(_signed.Resolve(x)))
        {
            Push(x, y, Mode.Shown, PdfChangeCategory.Other, form);
            return;
        }

        if (IsOdd(_current.Resolve(y)))
        {
            Report(form, "the form's default resources");
            return;
        }

        // Not only where the form may grow: a document time-stamp's own update gets the same answer. A refusal still stands.
        if (AddsUsableResources(x, y))
        {
            Report(form with { Unchecked = true }, "the form's default resources");
        }

        if (a is null && b is not null && mayGrow)
        {
            a = new PdfDictionary(null);
        }

        if (a is null || b is null)
        {
            if (!(a is null && b is null))
            {
                Report(form, "the form's default resources");
            }

            return;
        }

        foreach (string category in Keys(a, b))
        {
            var had = _signed.Resolve(a.GetRaw(category)) as PdfDictionary;
            var has = _current.Resolve(b.GetRaw(category)) as PdfDictionary;
            bool odd = IsOddCategory(category, _current.Resolve(b.GetRaw(category)));
            if (a.GetRaw(category) is null && odd)
            {
                Report(form, "the form's default resources");
            }
            else if (a.GetRaw(category) is null || (had is not null && has is not null))
            {
                foreach (string name in Keys(had ?? new PdfDictionary(null), has ?? new PdfDictionary(null)))
                {
                    if (had?.GetRaw(name) is { } resource)
                    {
                        Push(resource, has?.GetRaw(name), Mode.Shown, PdfChangeCategory.Other, form, soft: true);
                    }
                    else if (!mayGrow)
                    {
                        Report(form, "the form's default resources");
                    }
                    else if (_later.SignedUses(name))
                    {
                        Report(form with { Unchecked = true }, "the form's default resources");
                    }
                }
            }
            else
            {
                odd |= IsOddCategory(category, _signed.Resolve(a.GetRaw(category)));
                Push(a.GetRaw(category), b.GetRaw(category), Mode.Shown, PdfChangeCategory.Other, form, soft: !odd);
            }
        }
    }

    private static bool IsOddList(PdfObject? value) => value is not (null or PdfNull or PdfArray);

    private static bool IsOdd(PdfObject? value) => value is not (null or PdfNull or PdfDictionary);

    // A category is a dictionary; /ProcSet is an array of names (ISO 32000-2 14.2).
    private static bool IsOddCategory(string category, PdfObject? value) => IsOdd(value) && !(category == "ProcSet" && value is PdfArray);

    // Whether default resources that are all new, or one of their categories, are something other than they should be.
    private bool HoldsOddResources(PdfObject? resources)
    {
        PdfObject? value = _current.Resolve(resources);
        return IsOdd(value)
            || (value is PdfDictionary d && d.Keys.Any(k => IsOddCategory(k, _current.Resolve(d.GetRaw(k)))));
    }

    // Whether the default resources gain anything (the first dictionary, a category or a name) while a signed field may use
    // them.
    private bool AddsUsableResources(PdfObject? signed, PdfObject? current) =>
        AddsResources(signed, current) && _later.SignedMayUseDefaultResources();

    private bool AddsResources(PdfObject? signed, PdfObject? current)
    {
        if (_current.Resolve(current) is not PdfDictionary now)
        {
            return false;
        }

        if (_signed.Resolve(signed) is not PdfDictionary had)
        {
            return true;
        }

        foreach (string category in now.Keys)
        {
            if (_current.Resolve(now.GetRaw(category)) is not { } added || added is PdfNull)
            {
                continue;
            }

            PdfObject? old = _signed.Resolve(had.GetRaw(category));
            if (old is null or PdfNull
                || (added is PdfDictionary names && old is PdfDictionary oldNames && names.Keys.Any(n => oldNames.GetRaw(n) is null)))
            {
                return true;
            }
        }

        return false;
    }

    // ---- What the signed revision's pages and form own ------------------------------------------------------------------

    private void CollectOwned(PdfDictionary catalog)
    {
        if (catalog.Reference is { } root)
        {
            _owned.Add(root.Number);
        }

        var stack = new Stack<(PdfObject? Value, bool IsField)>();
        stack.Push((catalog.GetRaw("Pages"), false));
        if (catalog.GetRaw("AcroForm") is { } rawForm)
        {
            if (rawForm is PdfReference fr)
            {
                _owned.Add(fr.Number);
            }

            if (_signed.Resolve(rawForm) is PdfDictionary form && _signed.Resolve(form.GetRaw("Fields")) is PdfArray fields)
            {
                for (int i = 0; i < fields.Count && _nodes >= 0; i++, _nodes--)
                {
                    stack.Push((fields.GetRaw(i), true));
                }
            }
        }

        var seen = new HashSet<(int, bool)>();
        while (stack.Count > 0 && _nodes-- >= 0)
        {
            _ct.ThrowIfCancellationRequested();
            (PdfObject? value, bool isField) = stack.Pop();
            var reference = value as PdfReference;
            if (reference is not null && !seen.Add((reference.Number, isField)))
            {
                continue;
            }

            if (_signed.Resolve(value) is not PdfDictionary d)
            {
                continue;
            }

            if (reference is not null)
            {
                _owned.Add(reference.Number);
                if (!isField && (d.GetName("Type") is "Page" or "Pages" || d.ContainsKey("Kids") || PdfDocument.IsPageLeaf(d)))
                {
                    _pageNodes.Add(reference.Number);
                }
            }

            if (_signed.Resolve(d.GetRaw("Kids")) is PdfArray kids)
            {
                for (int i = 0; i < kids.Count && _nodes >= 0; i++, _nodes--)
                {
                    stack.Push((kids.GetRaw(i), isField));
                }
            }

            if (isField)
            {
                continue;
            }

            if (d.GetRaw("Parent") is { } parent)
            {
                stack.Push((parent, false));
            }

            if (_signed.Resolve(d.GetRaw("Annots")) is PdfArray annots)
            {
                for (int i = 0; i < annots.Count && _nodes >= 0; i++, _nodes--)
                {
                    if (annots.GetRaw(i) is PdfReference r && _signed.Resolve(r) is PdfDictionary annot && annot.ContainsKey("Subtype") && annot.ContainsKey("Rect"))
                    {
                        _owned.Add(r.Number);
                    }
                }
            }
        }
    }
}
