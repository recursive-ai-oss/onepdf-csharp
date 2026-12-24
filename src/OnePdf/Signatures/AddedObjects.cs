namespace OnePdf.Internal;

// Every object that an update adds to a signed file has to be accounted for: it is reached, in the revision of the update that
// wrote it, through the entries that a change the check understands brings with it, or it is one of a few things that
// writers leave behind. The entries followed are a closed list; an object reached only by another one is not accounted for.
internal sealed class AddedObjects
{
    /// <summary>What one update wrote and accounts for. It depends on the revisions up to it alone, so it is worked out once.</summary>
    internal sealed record Accounted(long Cost, HashSet<int> Numbers, HashSet<int> EmptyForms);

    private enum Kind
    {
        Info,
        Metadata,
        Extensions,
        Extension,
        Dss,
        StreamArray,
        Vri,
        VriEntry,
        Stream,
        Form,
        Fields,
        Field,
        Annots,
        Annotation,
        PageNode,
        Nodes,
        Value,
        Signature,
        Deep,
    }

    private const int MaxChain = 32;

    private static readonly string[] LeftoverXrefKeys = ["Type", "Size", "Index", "W", "Prev", "Root", "Info", "ID", "Encrypt", "Length", "Filter", "DecodeParms"];
    private static readonly string[] DecodingKeys = ["Filter", "DecodeParms", "W", "Index", "Size"];
    private static readonly string[] TrailerKeys = ["Root", "Info", "ID", "Encrypt", "Prev", "Size"];

    private readonly PdfDocument _doc;
    private readonly IReadOnlyList<PdfRevision> _revs;
    private readonly CancellationToken _ct;

    // The walk through one revision.
    private PdfRevision _rev = null!;
    private readonly HashSet<int> _found = [];
    private readonly HashSet<(object, Kind, bool)> _seen = [];
    private readonly HashSet<object> _scanned = [];
    private readonly Stack<(PdfObject Raw, Kind As, bool Explains)> _work = new();
    // Worked out for a revision once it is first asked for, however many objects ask.
    private HashSet<int>? _referred; // every number that something in the revision refers to
    private HashSet<long>? _namedSections; // where a startxref, /Prev or /XRefStm of any revision points
    private Dictionary<long, (long Type, long Second, long Third)>? _table; // the update's classic table as written
    private bool _tableRead;

    // What the rows of a leftover cross-reference stream say against the table, by how they are stored: many may be copies.
    private readonly Dictionary<string, long?> _rows = [];

    public AddedObjects(PdfDocument doc, IReadOnlyList<PdfRevision> revs, CancellationToken ct)
    {
        _doc = doc;
        _revs = revs;
        _ct = ct;
    }

    /// <summary>
    /// The first object, in the order of the updates after revision <paramref name="signed"/>, that one of them adds and that is
    /// not accounted for, or -1. The numbers of the empty forms that nothing refers to are put into
    /// <paramref name="emptyForms"/>.
    /// </summary>
    public int FirstUnaccounted(int signed, ISet<int> emptyForms)
    {
        int first = -1;
        for (int k = signed + 1; k < _revs.Count; k++)
        {
            _ct.ThrowIfCancellationRequested();
            PdfRevision rev = _revs[k];
            var added = new List<int>();
            foreach (int n in rev.ChangedObjectNumbers)
            {
                WorkMeter.Charge(16);
                if (_doc.IsInUse(n, rev.View) && (!_doc.IsInUse(n, _revs[k - 1].View) || !_doc.IsInUse(n, _revs[signed].View)))
                {
                    added.Add(n);
                }
            }

            if (added.Count == 0)
            {
                continue;
            }

            if (_doc.AccountedObjects.TryGetValue(k, out Accounted? known))
            {
                WorkMeter.Charge(known.Cost); // every signature pays for what its result rests on
            }
            else
            {
                long used = WorkMeter.UsedSoFar;
                (HashSet<int> numbers, HashSet<int> forms) = Account(k);
                known = new Accounted(WorkMeter.UsedSoFar - used, numbers, forms);
                _doc.AccountedObjects.TryAdd(k, known);
            }

            added.Sort();
            foreach (int n in added)
            {
                if (known.EmptyForms.Contains(n) && !_doc.IsInUse(n, _revs[k - 1].View))
                {
                    emptyForms.Add(n);
                }
                else if (!known.Numbers.Contains(n) && first < 0)
                {
                    first = n;
                }
            }
        }

        return first;
    }

    // Which of the numbers in update k's table are accounted for in that revision.
    private (HashSet<int> Numbers, HashSet<int> EmptyForms) Account(int k)
    {
        _rev = _revs[k].Sharing();
        _referred = null;
        _namedSections = null;
        _table = null;
        _tableRead = false;
        _rows.Clear();
        _found.Clear();
        _seen.Clear();
        _scanned.Clear();
        _work.Clear();
        Walk();

        var numbers = new HashSet<int>();
        var forms = new HashSet<int>();
        var rest = new List<(int Number, PdfStream Stream)>();
        var containers = new HashSet<long>();
        foreach (int n in _rev.ChangedObjectNumbers)
        {
            if (_rev.Entry(n) is { Type: 2 } compressed)
            {
                containers.Add(compressed.A);
            }
        }

        // Streams that are accounted for by their use hold simple values like any object the walk reaches.
        if (_rev.IsXrefStream)
        {
            ScanSimple(_rev.Trailer); // the dictionary of the cross-reference stream
        }

        foreach (long container in containers)
        {
            if (_rev.GetObject((int)Math.Min(container, int.MaxValue)) is PdfStream objects)
            {
                ScanSimple(objects);
            }
        }

        foreach (int n in _rev.ChangedObjectNumbers)
        {
            _ct.ThrowIfCancellationRequested();
            WorkMeter.Charge(16);
            if (!_doc.IsInUse(n, _rev.View) || _rev.GetObject(n) is not PdfStream stream)
            {
                continue;
            }

            // Cross-reference and object streams are accounted for by their use, whatever their /Type says.
            if (containers.Contains(n) || IsNamedCrossReference(n))
            {
                numbers.Add(n);
            }
            else if (_rev.Entry(n) is { Type: 1 })
            {
                rest.Add((n, stream));
            }
        }

        foreach ((int n, PdfStream stream) in rest)
        {
            if (_found.Contains(n))
            {
                continue;
            }

            if (NameOf(stream.Dictionary, "Type") == "XRef")
            {
                if (IsLeftoverCrossReference(k, n, stream))
                {
                    numbers.Add(n);
                    ScanSimple(stream);
                }
            }
            else if (!_doc.IsInUse(n, _revs[k - 1].View) && IsEmptyForm(n, stream) && !IsReferredTo(n))
            {
                forms.Add(n);
            }
        }

        // An object that reads as nothing is never accounted for.
        foreach (int n in _found)
        {
            if (_rev.Entry(n) is not null && _doc.IsInUse(n, _rev.View))
            {
                numbers.Add(n);
            }
        }

        return (numbers, forms);
    }

    // ---- The walk --------------------------------------------------------------------------------------------------------

    private void Walk()
    {
        PdfDictionary trailer = _rev.Trailer;
        if (trailer.GetRaw("Info") is { } info)
        {
            Visit(info, Kind.Info);
        }

        // The catalog is never an added object that is accounted for.
        if (_rev.Catalog is { } catalog)
        {
            ScanSimple(catalog);
            Follow(catalog, "Metadata", Kind.Metadata);
            Follow(catalog, "DSS", Kind.Dss);
            Follow(catalog, "Extensions", Kind.Extensions);
            Follow(catalog, "AcroForm", Kind.Form);
            Follow(catalog, "Pages", Kind.PageNode, explains: false);
        }

        while (_work.Count > 0)
        {
            _ct.ThrowIfCancellationRequested();
            (PdfObject raw, Kind kind, bool explains) = _work.Pop();
            WorkMeter.Charge(32);
            PdfObject? o = raw;
            if (raw is PdfReference r)
            {
                o = _rev.Resolve(r);
                if (o is null)
                {
                    continue;
                }

                if (explains && MayBe(kind, o))
                {
                    _found.Add(r.Number);
                }

                if (!_seen.Add((r.Number, kind, false)))
                {
                    continue;
                }
            }
            else if (!_seen.Add((o, kind, true)))
            {
                continue;
            }

            ScanSimple(o);
            Expand(o, kind);
        }
    }

    private void Visit(PdfObject raw, Kind kind, bool explains = true) => _work.Push((raw, kind, explains));

    private void Follow(PdfDictionary d, string key, Kind kind, bool explains = true)
    {
        if (d.GetRaw(key) is { } raw)
        {
            Visit(raw, kind, explains);
        }
    }

    private void Each(PdfObject o, Kind kind, bool explains = true)
    {
        if (o is PdfArray a)
        {
            WorkMeter.Charge(16L * a.Count);
            for (int i = 0; i < a.Count; i++)
            {
                Visit(a.GetRaw(i), kind, explains);
            }
        }
    }

    private void Values(PdfDictionary d, Kind kind)
    {
        foreach (KeyValuePair<string, PdfObject> kv in d.Entries)
        {
            WorkMeter.Charge(16);
            Visit(kv.Value, kind);
        }
    }

    // What an added object has to be to be accounted for where it stands. Only the information dictionary, the metadata, the
    // extensions and the validation data are held to a shape here; what else a change may hold is judged elsewhere.
    private bool MayBe(Kind kind, PdfObject o)
    {
        PdfDictionary? d = o as PdfDictionary ?? (o as PdfStream)?.Dictionary;
        if (d is not null && (NameOf(d, "Type") is "Catalog" or "Pages" or "Page" or "XRef" or "ObjStm"
            || (kind is not (Kind.Field or Kind.Annotation or Kind.Signature) && IsFieldOrAnnotation(d))))
        {
            return false;
        }

        return kind switch
        {
            Kind.Info => o is PdfDictionary info && All(info, static v => v is PdfString or PdfName or PdfInteger or PdfReal or PdfBoolean),
            Kind.Metadata => o is PdfStream m && NameOf(m.Dictionary, "Type") == "Metadata" && NameOf(m.Dictionary, "Subtype") == "XML",
            Kind.Extensions => o is PdfDictionary e && All(e, v => v is PdfArray or PdfName || (v is PdfDictionary one && IsExtension(one))),
            Kind.Extension => o is PdfArray || (o is PdfDictionary x && IsExtension(x)),
            Kind.Dss or Kind.Vri or Kind.VriEntry => o is PdfDictionary,
            Kind.StreamArray => o is PdfArray a && AllStreams(a),
            Kind.Stream => o is PdfStream,
            Kind.Fields or Kind.Annots => o is PdfArray,
            Kind.PageNode or Kind.Nodes => false,
            Kind.Signature => d is not null && NameOf(d, "Subtype") != "Widget",
            Kind.Value => d is null || !IsSignatureLike(d),
            _ => d is not null,
        };
    }

    private bool IsExtension(PdfDictionary d) => All(d, static v => v is PdfName or PdfInteger or PdfReal or PdfString);

    private bool All(PdfDictionary d, Func<PdfObject?, bool> test)
    {
        foreach (KeyValuePair<string, PdfObject> kv in d.Entries)
        {
            WorkMeter.Charge(16);
            if (!test(_rev.Resolve(kv.Value)))
            {
                return false;
            }
        }

        return true;
    }

    private bool AllStreams(PdfArray a)
    {
        WorkMeter.Charge(16L * a.Count);
        for (int i = 0; i < a.Count; i++)
        {
            if (_rev.Resolve(a.GetRaw(i)) is not PdfStream)
            {
                return false;
            }
        }

        return true;
    }

    private string? NameOf(PdfDictionary d, string key) => (_rev.Resolve(d.GetRaw(key)) as PdfName)?.Value;

    private bool IsSignatureLike(PdfDictionary d) => d.ContainsKey("ByteRange") || NameOf(d, "Type") is "Sig" or "DocTimeStamp";

    // Such an object is accounted for only where it is listed: in /Fields, /Kids or /Annots.
    private bool IsFieldOrAnnotation(PdfDictionary d) =>
        d.GetRaw("FT") is PdfName || (d.ContainsKey("T") && d.ContainsKey("Kids")) || NameOf(d, "Type") == "Annot"
        || (d.ContainsKey("Subtype") && d.ContainsKey("Rect"));

    // An object that holds only a number, string, name or boolean, or an array of these, is accounted for by any reference to
    // it in an object that the walk reaches.
    private void ScanSimple(PdfObject o)
    {
        if (!_scanned.Add(o))
        {
            return;
        }

        foreach (PdfReference r in ReferencesIn(o))
        {
            if (!_found.Contains(r.Number) && _rev.Resolve(r) is { } target && IsSimple(target))
            {
                _found.Add(r.Number);
            }
        }
    }

    private static bool IsScalar(PdfObject o) => o is PdfInteger or PdfReal or PdfString or PdfName or PdfBoolean;

    private static bool IsSimple(PdfObject o)
    {
        if (o is not PdfArray a)
        {
            return IsScalar(o);
        }

        WorkMeter.Charge(4L * a.Count);
        for (int i = 0; i < a.Count; i++)
        {
            if (!IsScalar(a.GetRaw(i)))
            {
                return false;
            }
        }

        return true;
    }

    // The references written in an object itself, at any depth, without following any.
    private IEnumerable<PdfReference> ReferencesIn(PdfObject root)
    {
        var inside = new Stack<PdfObject>();
        inside.Push(root);
        while (inside.Count > 0)
        {
            _ct.ThrowIfCancellationRequested();
            PdfObject o = inside.Pop();
            WorkMeter.Charge(16);
            switch (o)
            {
                case PdfReference r:
                    yield return r;
                    break;
                case PdfDictionary d:
                    foreach (KeyValuePair<string, PdfObject> kv in d.Entries)
                    {
                        inside.Push(kv.Value);
                    }

                    break;
                case PdfStream s:
                    inside.Push(s.Dictionary);
                    break;
                case PdfArray a:
                    WorkMeter.Charge(16L * a.Count);
                    for (int i = 0; i < a.Count; i++)
                    {
                        inside.Push(a.GetRaw(i));
                    }

                    break;
            }
        }
    }

    private void Expand(PdfObject o, Kind kind)
    {
        if (o is PdfStream stream && stream.Dictionary.GetRaw("DecodeParms") is { } parameters)
        {
            Visit(parameters, Kind.Deep);
        }

        PdfDictionary? d = o as PdfDictionary ?? (o as PdfStream)?.Dictionary;
        switch (kind)
        {
            case Kind.Extensions when d is not null:
                Values(d, Kind.Extension);
                break;
            case Kind.Extension when o is PdfArray:
                Each(o, Kind.Extension);
                break;
            case Kind.Dss when d is not null:
                Follow(d, "Certs", Kind.StreamArray);
                Follow(d, "OCSPs", Kind.StreamArray);
                Follow(d, "CRLs", Kind.StreamArray);
                Follow(d, "VRI", Kind.Vri);
                break;
            case Kind.StreamArray:
                Each(o, Kind.Stream);
                break;
            case Kind.Vri when d is not null:
                Values(d, Kind.VriEntry);
                break;
            case Kind.VriEntry when d is not null:
                Follow(d, "Cert", Kind.StreamArray);
                Follow(d, "OCSP", Kind.StreamArray);
                Follow(d, "CRL", Kind.StreamArray);
                Follow(d, "TS", Kind.Stream);
                break;
            case Kind.Form when d is not null:
                Follow(d, "Fields", Kind.Fields);
                Follow(d, "DR", Kind.Deep);
                break;
            case Kind.Fields:
                Each(o, Kind.Field);
                break;
            case Kind.Field when d is not null:
                ExpandField(d);
                break;
            case Kind.Annots:
                if (o is PdfArray annots)
                {
                    for (int i = 0; i < annots.Count; i++)
                    {
                        WorkMeter.Charge(16);
                        PdfObject raw = annots.GetRaw(i);
                        bool field = _rev.Resolve(raw) is PdfDictionary a
                            && (NameOf(a, "Subtype") == "Widget" || a.ContainsKey("FT") || (a.ContainsKey("T") && a.ContainsKey("Kids")));
                        Visit(raw, field ? Kind.Field : Kind.Annotation);
                    }
                }

                break;
            case Kind.Annotation when d is not null:
                Follow(d, "AP", Kind.Deep);
                Follow(d, "A", Kind.Deep);
                Follow(d, "BS", Kind.Deep);
                Follow(d, "Border", Kind.Deep);
                Follow(d, "Popup", Kind.Annotation, explains: false);
                Follow(d, "Parent", Kind.Annotation, explains: false); // a back reference accounts for nothing
                break;
            case Kind.PageNode when d is not null:
                Follow(d, "Kids", Kind.Nodes, explains: false);
                Follow(d, "Annots", Kind.Annots);
                break;
            case Kind.Nodes:
                Each(o, Kind.PageNode, explains: false);
                break;
            case Kind.Signature:
            case Kind.Deep:
                ExpandDeep(o, kind);
                break;
        }
    }

    private void ExpandField(PdfDictionary d)
    {
        Follow(d, "Kids", Kind.Fields);
        Follow(d, "Parent", Kind.Field, explains: false); // a back reference accounts for nothing
        if (d.GetRaw("V") is { } value)
        {
            Visit(value, IsSignatureField(d) && _rev.Resolve(value) is PdfDictionary ? Kind.Signature : Kind.Value);
        }

        Follow(d, "AP", Kind.Deep);
        Follow(d, "MK", Kind.Deep);
        Follow(d, "BS", Kind.Deep);
        Follow(d, "Border", Kind.Deep);
        Follow(d, "Lock", Kind.Deep);
        Follow(d, "SV", Kind.Deep);
        Follow(d, "DR", Kind.Deep);
        Follow(d, "A", Kind.Deep);
    }

    private bool IsSignatureField(PdfDictionary d)
    {
        PdfDictionary? current = d;
        for (int i = 0; i < MaxChain && current is not null; i++)
        {
            WorkMeter.Charge(16);
            if (_rev.Resolve(current.GetRaw("FT")) is PdfName type)
            {
                return type.Value == "Sig";
            }

            current = _rev.Resolve(current.GetRaw("Parent")) as PdfDictionary;
        }

        return false;
    }

    // Everything in a signature dictionary, an appearance or resources, apart from what only its list accounts for. In a typed
    // dictionary /P and /Parent point back and account for nothing; elsewhere they may be names of resources.
    private void ExpandDeep(PdfObject o, Kind kind)
    {
        if (o is PdfArray a)
        {
            Each(a, Kind.Deep);
            return;
        }

        if ((o as PdfDictionary ?? (o as PdfStream)?.Dictionary) is not { } d || !MayBe(kind, o))
        {
            return;
        }

        bool typed = d.ContainsKey("Type") || d.ContainsKey("Subtype");
        foreach (KeyValuePair<string, PdfObject> kv in d.Entries)
        {
            WorkMeter.Charge(16);
            if (kv.Value is (PdfReference or PdfDictionary or PdfArray) && !(typed && kv.Key is "P" or "Parent"))
            {
                Visit(kv.Value, Kind.Deep);
            }
        }
    }

    // ---- Cross-reference streams and forms that nothing names ------------------------------------------------------------

    // Whether a startxref, /Prev or /XRefStm of any revision names the object with this number.
    private bool IsNamedCrossReference(int number)
    {
        // By where the table says the object is: another object may carry the same number in its header.
        if (_rev.Entry(number) is not { Type: 1 } entry)
        {
            return false;
        }

        long at = _doc.HeaderPosition(_doc.FilePosition(entry.A));
        if (_rev.IsXrefStream && _doc.HeaderPosition(_rev.XrefOffset) == at)
        {
            return true;
        }

        long hybrid = _rev.Trailer.Get("XRefStm") is PdfInteger { Value: >= 0 } offset ? offset.Value : -1;
        return hybrid >= 0 && _doc.HeaderPosition(_doc.FilePosition(hybrid)) == at;
    }

    // A cross-reference stream that an update's table lists as an object and that nothing names, as some writers leave behind.
    // It has to say what the table says.
    private bool IsLeftoverCrossReference(int k, int number, PdfStream stream)
    {
        if (_rev.IsXrefStream || _rev.Entry(number) is not { Type: 1 } own)
        {
            return false;
        }

        long at = _doc.FilePosition(own.A);
        if ((_namedSections ??= NamedSections()).Contains(at))
        {
            return false;
        }

        PdfDictionary d = stream.Dictionary;
        foreach (KeyValuePair<string, PdfObject> kv in d.Entries)
        {
            WorkMeter.Charge(16);
            if (Array.IndexOf(LeftoverXrefKeys, kv.Key) < 0)
            {
                return false;
            }
        }

        foreach (string key in TrailerKeys)
        {
            PdfObject? a = d.GetRaw(key);
            PdfObject? b = _rev.Trailer.GetRaw(key);
            if (a is null || b is null ? a is not null || b is not null : !ModificationAnalyzer.DeepEqual(a, b, paid: true))
            {
                return false;
            }
        }

        if (_doc.CheckWriting(number, _rev.View, new PdfDocument.StrictMemo()) != RepairKinds.None || Table() is not { } table)
        {
            return false;
        }

        // Every number of the table is listed, apart from the stream's own.
        ReadOnlyMemory<byte> stored = stream.GetRawBytes();
        WorkMeter.Charge(stored.Length);
        var rowsKey = new System.Text.StringBuilder(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stored.Span)));
        foreach (string name in DecodingKeys)
        {
            rowsKey.Append('/').Append(Spelled(d.GetRaw(name)));
        }

        if (!_rows.TryGetValue(rowsKey.ToString(), out long? missing))
        {
            missing = Unlisted(stream, table);
            _rows.Add(rowsKey.ToString(), missing);
        }

        return missing is { } left && (left < 0 || left == number) && !IsReferredTo(number);
    }

    // A value of the dictionary as far as it says how the rows are read.
    private string Spelled(PdfObject? value)
    {
        var text = new System.Text.StringBuilder();
        var inside = new Stack<PdfObject?>();
        inside.Push(value);
        while (inside.Count > 0)
        {
            PdfObject? o = _rev.Resolve(inside.Pop());
            WorkMeter.Charge(16);
            switch (o)
            {
                case PdfArray a:
                    text.Append('[').Append(a.Count);
                    for (int i = a.Count - 1; i >= 0; i--)
                    {
                        inside.Push(a.GetRaw(i));
                    }

                    break;
                case PdfDictionary d:
                    text.Append('<').Append(d.Count);
                    foreach (KeyValuePair<string, PdfObject> kv in d.Entries)
                    {
                        text.Append(' ').Append(kv.Key.Length).Append(':').Append(kv.Key);
                        inside.Push(kv.Value);
                    }

                    break;
                case PdfInteger i:
                    text.Append(' ').Append(i.Value);
                    break;
                case PdfName n:
                    text.Append('n').Append(n.Value.Length).Append(':').Append(n.Value);
                    break;
                default:
                    text.Append(o is null ? "-" : o.ToString());
                    break;
            }
        }

        return text.ToString();
    }

    // The number of the table that the rows leave out, -1 when they list all of it, or null when they say something else than
    // the table or leave out more.
    private long? Unlisted(PdfStream stream, Dictionary<long, (long Type, long Second, long Third)> table)
    {
        PdfDictionary d = stream.Dictionary;
        if (stream.DecodeAtMost(_doc.Limits.MaxDecodedStreamBytes, _ct) is not { } data
            || _rev.Resolve(d.GetRaw("W")) is not PdfArray { Count: 3 } w || _rev.Resolve(d.GetRaw("Size")) is not PdfInteger size)
        {
            return null;
        }

        WorkMeter.Charge(data.Length);
        Span<int> widths = stackalloc int[3];
        for (int i = 0; i < 3; i++)
        {
            if (_rev.Resolve(w.GetRaw(i)) is not PdfInteger { Value: >= 0 and <= 8 } width)
            {
                return null;
            }

            widths[i] = (int)width.Value;
        }

        int length = widths[0] + widths[1] + widths[2];
        if (length == 0 || data.Length % length != 0)
        {
            return null;
        }

        var ranges = new List<(long First, long Count)>();
        if (_rev.Resolve(d.GetRaw("Index")) is { } raw)
        {
            if (raw is not PdfArray index || index.Count % 2 != 0)
            {
                return null;
            }

            WorkMeter.Charge(16L * index.Count);
            for (int i = 0; i < index.Count; i += 2)
            {
                if (_rev.Resolve(index.GetRaw(i)) is not PdfInteger { Value: >= 0 and <= int.MaxValue } first
                    || _rev.Resolve(index.GetRaw(i + 1)) is not PdfInteger { Value: >= 0 and <= int.MaxValue } count)
                {
                    return null;
                }

                ranges.Add((first.Value, count.Value));
            }
        }
        else
        {
            ranges.Add((0, size.Value));
        }

        var listed = new HashSet<long>();
        ReadOnlySpan<byte> rest = data.Span;
        foreach ((long first, long count) in ranges)
        {
            if (count > rest.Length / length)
            {
                return null;
            }

            for (long n = first; n < first + count; n++, rest = rest[length..])
            {
                long type = widths[0] == 0 ? 1 : Field(rest[..widths[0]]);
                long second = Field(rest.Slice(widths[0], widths[1]));
                long third = Field(rest.Slice(widths[0] + widths[1], widths[2]));
                if (!listed.Add(n) || !table.TryGetValue(n, out (long Type, long Second, long Third) entry)
                    || entry.Type != type || entry.Second != second || (entry.Third != third && !(n == 0 && type == 0)))
                {
                    return null;
                }
            }
        }

        if (!rest.IsEmpty || listed.Count < table.Count - 1)
        {
            return null;
        }

        if (listed.Count == table.Count)
        {
            return -1;
        }

        WorkMeter.Charge(16L * table.Count);
        foreach (long n in table.Keys)
        {
            if (!listed.Contains(n))
            {
                return n;
            }
        }

        return null;
    }

    private HashSet<long> NamedSections()
    {
        var named = new HashSet<long>();
        foreach (PdfRevision rev in _revs)
        {
            WorkMeter.Charge(16);
            named.Add(rev.XrefOffset);
            if (rev.Trailer.Get("XRefStm") is PdfInteger { Value: >= 0 } hybrid)
            {
                named.Add(_doc.FilePosition(hybrid.Value));
            }
        }

        return named;
    }

    private Dictionary<long, (long Type, long Second, long Third)>? Table()
    {
        if (!_tableRead)
        {
            _table = TableAt(_rev.XrefOffset);
            _tableRead = true;
        }

        return _table;
    }

    private static long Field(ReadOnlySpan<byte> bytes)
    {
        long value = 0;
        foreach (byte b in bytes)
        {
            value = (value << 8) | b;
        }

        return value;
    }

    // The entries of a classic table as written: type 1 for one in use, 0 for a free one.
    private Dictionary<long, (long Type, long Second, long Third)>? TableAt(long position)
    {
        using Lexer lexer = _doc.LexerAt(position);
        if (!lexer.NextToken().IsKeyword("xref"))
        {
            return null;
        }

        var table = new Dictionary<long, (long, long, long)>();
        while (true)
        {
            _ct.ThrowIfCancellationRequested();
            Token first = lexer.NextToken();
            if (first.IsKeyword("trailer"))
            {
                return table;
            }

            Token count = lexer.NextToken();
            if (first.Kind != TokenKind.Integer || count.Kind != TokenKind.Integer || first.Int < 0 || count.Int < 0 || count.Int > _doc.FileLength / 10)
            {
                return null;
            }

            for (long i = 0; i < count.Int; i++)
            {
                Token second = lexer.NextToken();
                Token third = lexer.NextToken();
                Token use = lexer.NextToken();
                WorkMeter.Charge(32);
                if (second.Kind != TokenKind.Integer || third.Kind != TokenKind.Integer || !(use.IsKeyword("n") || use.IsKeyword("f"))
                    || !table.TryAdd(first.Int + i, (use.IsKeyword("n") ? 1 : 0, second.Int, third.Int)))
                {
                    return null;
                }
            }
        }
    }

    // A form XObject without any content and without resources, with no other entries than these, written soundly.
    private bool IsEmptyForm(int number, PdfStream stream)
    {
        if (NameOf(stream.Dictionary, "Subtype") != "Form" || _rev.Entry(number) is not { Type: 1 } own
            || _doc.CheckWriting(number, _rev.View, new PdfDocument.StrictMemo()) != RepairKinds.None)
        {
            return false;
        }

        // Read as written: a key may come once, and every value stands where it is.
        using Lexer lexer = _doc.LexerAt(_doc.FilePosition(own.A));
        if (lexer.NextToken().Kind != TokenKind.Integer || lexer.NextToken().Kind != TokenKind.Integer || !lexer.NextToken().IsKeyword("obj")
            || lexer.NextToken().Kind != TokenKind.DictOpen)
        {
            return false;
        }

        var keys = new HashSet<string>();
        while (true)
        {
            Token key = lexer.NextToken();
            WorkMeter.Charge(64);
            if (key.Kind == TokenKind.DictClose)
            {
                break;
            }

            if (key.Kind != TokenKind.Name || key.Text is not { } name || !keys.Add(name))
            {
                return false;
            }

            Token value = lexer.NextToken();
            bool fits = name switch
            {
                "Type" => value.Kind == TokenKind.Name && value.Text == "XObject",
                "Subtype" => value.Kind == TokenKind.Name && value.Text == "Form",
                "FormType" => value.Kind == TokenKind.Integer && value.Int == 1,
                "BBox" => Numbers(lexer, value, 4),
                "Matrix" => Numbers(lexer, value, 6),
                "Resources" => value.Kind == TokenKind.DictOpen && lexer.NextToken().Kind == TokenKind.DictClose,
                "Length" => value.Kind == TokenKind.Integer,
                "Filter" => value.Kind == TokenKind.Name && value.Text == "FlateDecode",
                _ => false,
            };

            // A reference would leave "0 R" where the next key belongs, which ends the reading there.
            if (!fits)
            {
                return false;
            }
        }

        return keys.Contains("Subtype") && keys.Contains("BBox") && keys.Contains("Length")
            && lexer.NextToken().IsKeyword("stream")
            && stream.DecodeAtMost(1, _ct) is { Length: 0 };
    }

    private static bool Numbers(Lexer lexer, Token open, int count)
    {
        if (open.Kind != TokenKind.ArrayOpen)
        {
            return false;
        }

        for (int i = 0; i < count; i++)
        {
            if (lexer.NextToken().Kind is not (TokenKind.Integer or TokenKind.Real))
            {
                return false;
            }
        }

        return lexer.NextToken().Kind == TokenKind.ArrayClose;
    }

    // Whether the trailer or any object in use in the revision refers to this number.
    private bool IsReferredTo(int number) => (_referred ??= AllReferred()).Contains(number);

    private HashSet<int> AllReferred()
    {
        var referred = new HashSet<int>();
        Collect(_rev.Trailer);
        var seen = new HashSet<int>();
        for (int i = 0; i <= _rev.Index; i++)
        {
            foreach (int n in _revs[i].ChangedObjectNumbers)
            {
                _ct.ThrowIfCancellationRequested();
                WorkMeter.Charge(16);
                if (seen.Add(n) && _doc.IsInUse(n, _rev.View) && _rev.GetObject(n) is { } o)
                {
                    Collect(o);
                }
            }
        }

        return referred;

        void Collect(PdfObject o)
        {
            foreach (PdfReference r in ReferencesIn(o))
            {
                referred.Add(r.Number);
            }
        }
    }
}
