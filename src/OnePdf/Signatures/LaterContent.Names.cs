using System.Linq;
using System.Runtime.InteropServices;

namespace OnePdf.Internal;

// ISO 32000-2 12.7.4.2: fields with the same full name are the same field. So a value set on one of them is judged for every
// field and widget of that name, and for every one below the name, in the signed revision and in the newest one.
internal sealed partial class LaterContent
{
    // What a name may be before it is no longer compared: it then matches every name, and counts as locked where anything is.
    private const int MaxNameSegments = 33;
    private const int MaxNameChars = 4096;
    private const int MaxNameBytes = 4 * MaxNameChars;
    private const int MaxNameChain = 32; // dictionaries from a field up to the top
    private const int MaxNamesOrListers = 4;

    private const int TextType = 1, ChoiceType = 2, ButtonType = 4, SignatureType = 8, OtherType = 16;

    private readonly HashSet<int> _alsoRead = [];

    /// <summary>
    /// Numbered objects a judgement read that need not be changed ones or of a changed field: those of a field judged because of
    /// its name, and signed appearances with what they draw and use.
    /// </summary>
    public IReadOnlyCollection<int> AlsoRead => _alsoRead;

    /// <summary>A field may hold another value than when signed by another way than changing a signed field.</summary>
    public bool NamesToJudge { get; set; }

    // A full name, held as one part and the name it extends, so that names that share a start share it.
    private sealed class FullName
    {
        public FullName? Up;
        public int Segments;
        public int Chars;
        public bool Included;
        public int Excluded;
        public int ExcludedBy = -1;
        public ValuesSet? Set;
    }

    // What the updates set on the fields of a name, taken together.
    private sealed class ValuesSet
    {
        private object? _only;
        private bool _several;

        public bool NotNull, NotText, NotChoice, NotSignature;

        public void Add(object setter, ValuesSet other)
        {
            _several |= _only is not null && !_only.Equals(setter);
            _only = setter;
            Take(other);
        }

        public void Take(ValuesSet other)
        {
            NotNull |= other.NotNull;
            NotText |= other.NotText;
            NotChoice |= other.NotChoice;
            NotSignature |= other.NotSignature;
        }

        public bool OnlyBy(object field) => !_several && field.Equals(_only);
    }

    private sealed class FieldNode(PdfDictionary dictionary)
    {
        public readonly PdfDictionary Dictionary = dictionary;
        public List<FullName> Names = [];
        public bool Open;
        public bool Done;
        public bool Unnamed = true; // no /T here or above
        public bool Wild; // the name is too long or too deep to compare
        public bool Incomplete; // not everything above could be followed
        public int Depth;
        public long Bytes;
        public long Flags;
        public int Types;
        public bool AnyValue; // a /V here or above
        public bool Filled; // one that is not empty for any type
        public bool EmptyList; // an empty array, which only a choice field takes as empty
        public int Number = -1; // of this dictionary, or of the nearest one above that has one
    }

    private sealed class Fields
    {
        public required PdfRevision Revision;
        public required List<PdfDictionary> Reached;
        public required Dictionary<object, List<PdfDictionary>> Listers;
        public readonly Dictionary<object, FieldNode> Nodes = [];

        // The entries of the form's /Fields: each is also named from the top, whatever its /Parent says.
        public readonly HashSet<object> Entries = [];
    }

    private readonly record struct Title(int Bytes, string[]? Parts);

    private sealed class NameTable
    {
        public readonly FullName Root = new();

        // The objects a name was read from besides the fields: they have to be readable as written.
        public required HashSet<int> Reads { get; set; }
        public readonly Dictionary<(FullName, string), FullName> Children = [];
        public readonly Dictionary<(PdfRevision, int), Title> Titles = [];
        public readonly ValuesSet Any = new();
        public readonly ValuesSet Wild = new();
        public bool HasSets, HasWild;
        public int Excludes;
        public bool All;

        public FullName Extend(FullName up, string part)
        {
            ref FullName? child = ref CollectionsMarshal.GetValueRefOrAddDefault(Children, (up, part), out _);
            if (child is null)
            {
                WorkMeter.Charge(64);
                child = new FullName { Up = up, Segments = up.Segments + 1, Chars = up.Chars + part.Length + (up.Segments > 0 ? 1 : 0) };
            }

            return child;
        }
    }

    // ---- Reaching the fields ---------------------------------------------------------------------------------------------

    private enum Listed
    {
        Page,
        Annotation,
        Field,
    }

    // Every field and widget reachable from the form's /Fields or from a page's /Annots, and which fields list which. For names,
    // /Parent is followed too and annotations that are no widgets are left out. Null when something cannot be read.
    private Fields? Reach(PdfRevision rev, bool forNames)
    {
        if (rev.Catalog is not { } catalog || Get(rev, catalog, "Pages") is not PdfDictionary root)
        {
            return null;
        }

        long left = _walkBudget; // Every annotation of every page is visited, however many there are.
        var work = new Stack<(PdfObject Raw, Listed As)>();
        var seen = new HashSet<(int, Listed)>();
        bool Push(PdfObject? list, Listed kind)
        {
            if (list is null or PdfNull)
            {
                return true;
            }

            if (list is not PdfArray a || a.Count > left)
            {
                return false;
            }

            left -= a.Count;
            if (forNames)
            {
                WorkMeter.Charge(16L * a.Count);
            }

            for (int i = 0; i < a.Count; i++)
            {
                work.Push((a.GetRaw(i), kind));
            }

            return true;
        }

        // A widget belongs below a field that lists it, whether or not it names that field as its /Parent. So every list is read
        // before any field is judged.
        var fields = new Fields { Revision = rev, Reached = [], Listers = [] };
        PdfObject? acroForm = Get(rev, catalog, "AcroForm");
        PdfObject? listedFields = acroForm is PdfDictionary form ? Get(rev, form, "Fields") : null;
        bool read = !IsOdd(acroForm) && Push(listedFields, Listed.Field);
        if (read && forNames && listedFields is PdfArray entries)
        {
            for (int i = 0; i < entries.Count; i++)
            {
                if (rev.Resolve(entries.GetRaw(i)) is PdfDictionary entry)
                {
                    fields.Entries.Add(Identity(entry));
                }
            }
        }

        work.Push((root.Reference is { } top ? top : root, Listed.Page));
        while (read && work.Count > 0)
        {
            _ct.ThrowIfCancellationRequested();
            (PdfObject raw, Listed kind) = work.Pop();
            // For names an annotation that is no widget is passed over, so the same object listed as a field is still entered.
            if (raw is PdfReference r && !seen.Add((r.Number, forNames || kind == Listed.Page ? kind : Listed.Field)))
            {
                continue;
            }

            PdfObject? node = rev.Resolve(raw);
            if (node is not PdfDictionary d)
            {
                read = node is not PdfStream; // a reader may take its dictionary; a stray number or name is nothing
                continue;
            }

            // Page tree nodes lead to the annotations; fields lead to their kids.
            if (kind == Listed.Page)
            {
                read = d.GetRaw("Kids") is not null
                    ? Push(Get(rev, d, "Kids"), Listed.Page)
                    : Push(Get(rev, d, "Annots"), Listed.Annotation);
                continue;
            }

            if (forNames && kind == Listed.Annotation && !IsWidget(rev, d))
            {
                continue;
            }

            PdfObject? kids = Get(rev, d, "Kids");
            read = Push(kids, Listed.Field);
            if (read && kids is PdfArray listed)
            {
                for (int i = 0; i < listed.Count; i++)
                {
                    if (rev.Resolve(listed.GetRaw(i)) is PdfDictionary kid)
                    {
                        ref List<PdfDictionary>? listers = ref CollectionsMarshal.GetValueRefOrAddDefault(fields.Listers, Identity(kid), out _);
                        listers ??= [];

                        // One beyond the limit is kept, to tell that there are more.
                        if (listers.Count <= MaxNamesOrListers && !listers.Exists(l => Identity(l).Equals(Identity(d))))
                        {
                            listers.Add(d);
                        }
                    }
                }
            }

            if (forNames && d.GetRaw("Parent") is { } parent && Get(rev, d, "Parent") is PdfDictionary)
            {
                work.Push((parent, Listed.Field));
            }

            fields.Reached.Add(d);
        }

        return read ? fields : null;
    }

    // ---- Names -----------------------------------------------------------------------------------------------------------

    // The fields a dictionary takes its name and entries from: its /Parent, and any other field that lists it.
    private static List<PdfDictionary> Uppers(Fields fields, PdfDictionary d, out bool complete)
    {
        var uppers = new List<PdfDictionary>(1);
        PdfObject? parent = Get(fields.Revision, d, "Parent");
        complete = parent is not PdfStream;
        if (parent is PdfDictionary p)
        {
            uppers.Add(p);
        }

        if (fields.Listers.TryGetValue(Identity(d), out List<PdfDictionary>? listers))
        {
            complete &= listers.Count <= MaxNamesOrListers;
            foreach (PdfDictionary lister in listers)
            {
                if (uppers.Count == 0 || !Identity(uppers[0]).Equals(Identity(lister)))
                {
                    uppers.Add(lister);
                }
            }
        }

        return uppers;
    }

    // Every dictionary is worked out once, after those above it, without recursion.
    private FieldNode NodeOf(Fields fields, NameTable names, PdfDictionary dictionary)
    {
        if (fields.Nodes.TryGetValue(Identity(dictionary), out FieldNode? known) && known.Done)
        {
            return known;
        }

        var stack = new Stack<(FieldNode Node, List<PdfDictionary>? Uppers)>();
        FieldNode first = known ?? new FieldNode(dictionary);
        fields.Nodes[Identity(dictionary)] = first;
        stack.Push((first, null));
        while (stack.Count > 0)
        {
            _ct.ThrowIfCancellationRequested();
            (FieldNode node, List<PdfDictionary>? uppers) = stack.Pop();
            if (uppers is not null)
            {
                Finish(fields, names, node, uppers);
                continue;
            }

            // One that is open already is above itself: it is not entered again, and whoever asked for it finds it unfinished.
            if (node.Done || node.Open)
            {
                continue;
            }

            node.Open = true;
            WorkMeter.Charge(64);
            _cutShort |= fields.Listers.TryGetValue(Identity(node.Dictionary), out List<PdfDictionary>? all) && all.Count > MaxNamesOrListers;
            if (node.Dictionary.GetRaw("Parent") is PdfReference parent)
            {
                names.Reads.Add(parent.Number);
            }

            uppers = Uppers(fields, node.Dictionary, out bool complete);
            node.Incomplete = !complete;
            stack.Push((node, uppers));
            foreach (PdfDictionary upper in uppers)
            {
                if (!fields.Nodes.TryGetValue(Identity(upper), out FieldNode? above))
                {
                    fields.Nodes.Add(Identity(upper), above = new FieldNode(upper));
                }

                if (!above.Done)
                {
                    stack.Push((above, null));
                }
            }
        }

        return first;
    }

    private static void Finish(Fields fields, NameTable names, FieldNode node, List<PdfDictionary> uppers)
    {
        PdfRevision rev = fields.Revision;
        PdfDictionary d = node.Dictionary;
        node.Done = true;
        node.Number = d.Reference is { } reference ? reference.Number : -1;
        node.Flags = (long)(Number(Get(rev, d, "Ff")) ?? 0);
        node.Types = Name(rev, d, "FT") switch
        {
            null => 0,
            "Tx" => TextType,
            "Ch" => ChoiceType,
            "Btn" => ButtonType,
            "Sig" => SignatureType,
            _ => OtherType,
        };
        PdfObject? value = Get(rev, d, "V");
        node.AnyValue = value is not (null or PdfNull);
        node.EmptyList = value is PdfArray { Count: 0 };
        node.Filled = node.AnyValue && !node.EmptyList && !IsEmpty(value, null);

        long bytes = 0;
        var inherited = new List<FullName>(1);
        foreach (PdfDictionary upper in uppers)
        {
            FieldNode above = fields.Nodes[Identity(upper)];
            if (!above.Done)
            {
                node.Wild = node.Incomplete = true; // a cycle
                continue;
            }

            node.Wild |= above.Wild;
            node.Incomplete |= above.Incomplete;
            node.Unnamed &= above.Unnamed;
            node.Depth = Math.Max(node.Depth, above.Depth);
            bytes = Math.Max(bytes, above.Bytes);
            node.Flags |= above.Flags;
            node.Types |= above.Types;
            node.AnyValue |= above.AnyValue;
            node.Filled |= above.Filled;
            node.EmptyList |= above.EmptyList;
            node.Number = node.Number >= 0 ? node.Number : above.Number;
            foreach (FullName name in above.Names)
            {
                if (!inherited.Contains(name))
                {
                    inherited.Add(name);
                }
            }
        }

        Title t = TitleOf(rev, names, d);
        node.Unnamed &= t.Parts is null;
        node.Depth++;
        node.Bytes = bytes + t.Bytes;
        node.Wild |= node.Depth > MaxNameChain || node.Bytes > MaxNameBytes || inherited.Count > MaxNamesOrListers;
        if (node.Wild)
        {
            return;
        }

        // Without a /Parent, a field's own /T is a name of it, whatever lists it too.
        bool ownName = t.Parts is not null && uppers.Count > 0 && Get(rev, d, "Parent") is not PdfDictionary;
        if (inherited.Count == 0 || ((ownName || fields.Entries.Contains(Identity(d))) && !inherited.Contains(names.Root)))
        {
            inherited.Add(names.Root);
        }

        string[] parts = t.Parts ?? [];
        foreach (FullName start in inherited)
        {
            long chars = start.Chars;
            foreach (string part in parts)
            {
                chars += part.Length + 1;
            }

            if (start.Segments + parts.Length > MaxNameSegments || chars - 1 > MaxNameChars)
            {
                node.Wild = true;
                return;
            }

            FullName name = start;
            foreach (string part in parts)
            {
                // Many fields may share one name, and each looks all of it up.
                WorkMeter.Charge(16 + part.Length);
                name = names.Extend(name, part);
            }

            if (!node.Names.Contains(name))
            {
                node.Names.Add(name);
            }
        }
    }

    // A field's own /T. One that many fields share as an object is read and split once.
    private static Title TitleOf(PdfRevision rev, NameTable names, PdfDictionary d)
    {
        PdfObject? raw = d.GetRaw("T");
        if (raw is PdfReference own)
        {
            names.Reads.Add(own.Number);
        }

        (PdfRevision, int)? shared = raw is PdfReference r ? (rev, r.Number) : null;
        if (shared is { } key && names.Titles.TryGetValue(key, out Title known))
        {
            return known;
        }

        Title title = default;
        if (rev.Resolve(raw) is PdfString t)
        {
            // A name is split at every period, and empty parts are dropped. One this long is not decoded.
            WorkMeter.Charge(t.Bytes.Length);
            title = new Title(t.Bytes.Length, t.Bytes.Length > MaxNameBytes
                ? []
                : t.GetText().Split('.', MaxNameSegments + 2, StringSplitOptions.RemoveEmptyEntries));
        }

        if (shared is { } at)
        {
            names.Titles.Add(at, title);
        }

        return title;
    }

    // ---- Locks ------------------------------------------------------------------------------------------------------------

    // Lock names are split and compared as field names are (ISO 32000-2 Table 231).
    private void MarkLocks(NameTable names, IReadOnlyList<HashSet<string>> fields, IReadOnlyList<PdfSignatureLock> locks)
    {
        for (int i = 0; i < locks.Count; i++)
        {
            _ct.ThrowIfCancellationRequested();
            PdfLockAction action = locks[i].Action;
            if (action == PdfLockAction.All || locks[i].Unreadable)
            {
                names.All = true;
                continue;
            }

            names.Excludes += action == PdfLockAction.Exclude ? 1 : 0;
            foreach (string listed in fields[i])
            {
                WorkMeter.Charge(16 + listed.Length);
                if (listed.Length > MaxNameChars)
                {
                    continue; // no name that is compared is this long
                }

                string[] parts = listed.Split('.', MaxNameSegments + 2, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > MaxNameSegments)
                {
                    continue;
                }

                FullName name = names.Root;
                foreach (string part in parts)
                {
                    name = names.Extend(name, part);
                }

                if (action == PdfLockAction.Include)
                {
                    name.Included = true;
                }
                else if (name.ExcludedBy != i)
                {
                    name.ExcludedBy = i;
                    name.Excluded++;
                }
            }
        }
    }

    private static bool IsLockedByName(NameTable names, FieldNode node)
    {
        if (node.Wild)
        {
            return true;
        }

        if (node.Unnamed)
        {
            return false;
        }

        foreach (FullName name in node.Names)
        {
            // Beside other names, the empty one only says that names start over below this entry.
            if (name == names.Root && node.Names.Count > 1)
            {
                continue;
            }

            if (names.All || name.Excluded < names.Excludes)
            {
                return true;
            }

            // A listed name covers that name and every name below it.
            for (FullName? n = name; n is not null && (n == name || n.Segments > 0); n = n.Up)
            {
                if (n.Included)
                {
                    return true;
                }
            }
        }

        return false;
    }

    // ---- What was set, and who has to take it ------------------------------------------------------------------------------

    private static bool HasValueEntry(PdfRevision rev, PdfDictionary d) => Array.Exists(ValueEntries, k => Get(rev, d, k) is not (null or PdfNull));

    private bool SameValueEntries(PdfDictionary signed, PdfDictionary current)
    {
        _nodes -= Get(_current, current, "V") is PdfArray a ? a.Count : 0;
        return !SetsValueEntry(signed, current);
    }

    private void Record(NameTable names, FieldNode setter, IEnumerable<FullName> at, PdfObject? value)
    {
        _nodes -= value is PdfArray a ? a.Count : 0;
        var set = new ValuesSet
        {
            NotNull = value is not (null or PdfNull),
            NotText = value is not PdfNull && !Fits("Tx", value),
            NotChoice = value is not PdfNull && !Fits("Ch", value),
            NotSignature = value is not PdfDictionary v || !(v.ContainsKey("ByteRange") || Name(_current, v, "Type") is "Sig" or "DocTimeStamp"),
        };
        object identity = Identity(setter.Dictionary);
        names.HasSets = true;
        names.Any.Add(identity, set);
        if (setter.Wild)
        {
            names.HasWild = true;
            names.Wild.Add(identity, set);
            return;
        }

        foreach (FullName name in at)
        {
            WorkMeter.Charge(16);
            if (name == names.Root && setter.Names.Count > 1)
            {
                continue;
            }

            (name.Set ??= new ValuesSet()).Add(identity, set);
        }
    }

    // Finds what the updates set, removals included, and files it under the names of the fields it was set on.
    private void CollectSets(NameTable names, Fields signed, Fields current)
    {
        var signedByNumber = new Dictionary<int, PdfDictionary>();
        var signedDirect = new Dictionary<FullName, PdfDictionary>();
        var signedValued = new List<PdfDictionary>();
        foreach (PdfDictionary d in signed.Reached)
        {
            _ct.ThrowIfCancellationRequested();
            if (d.Reference is { } r)
            {
                signedByNumber.TryAdd(r.Number, d);
            }

            if (HasValueEntry(_signed, d))
            {
                signedValued.Add(d);
                if (d.Reference is null)
                {
                    foreach (FullName name in NodeOf(signed, names, d).Names)
                    {
                        signedDirect.TryAdd(name, d);
                    }
                }
            }
        }

        var currentByNumber = new Dictionary<int, PdfDictionary>();
        var currentValued = new Dictionary<FullName, PdfDictionary>();
        var seen = new HashSet<object>();
        foreach (PdfDictionary d in current.Reached)
        {
            _ct.ThrowIfCancellationRequested();
            if (!seen.Add(Identity(d)))
            {
                continue;
            }

            if (d.Reference is { } r)
            {
                currentByNumber.TryAdd(r.Number, d);
            }

            bool valued = HasValueEntry(_current, d);
            PdfDictionary? before = d.Reference is { } at && signedByNumber.TryGetValue(at.Number, out PdfDictionary? had) ? had : null;
            if (!valued && (before is null || !HasValueEntry(_signed, before)))
            {
                continue;
            }

            FieldNode node = NodeOf(current, names, d);
            if (valued)
            {
                foreach (FullName name in node.Names)
                {
                    currentValued.TryAdd(name, d);
                }
            }

            PdfObject? value = Get(_current, d, "V");
            if (d.Reference is null)
            {
                // Written inside a list, it has no number to tell it by: the same entries under the same name count as kept.
                var changed = node.Names.Where(n => !(signedDirect.TryGetValue(n, out PdfDictionary? kept) && SameValueEntries(kept, d))).ToList();
                if (changed.Count > 0 || node.Wild)
                {
                    Record(names, node, changed, value);
                }
            }
            else if (before is null || !SameValueEntries(before, d))
            {
                Record(names, node, node.Names, value);
            }
            else
            {
                // Unchanged, but a field that moved or is listed anew brings its value to another name.
                FieldNode old = NodeOf(signed, names, before);
                var moved = node.Names.Where(n => !old.Names.Contains(n)).ToList();
                if (moved.Count > 0 || (node.Wild && !old.Wild))
                {
                    Record(names, node, moved, value);
                }
            }
        }

        foreach (PdfDictionary d in signedValued)
        {
            _ct.ThrowIfCancellationRequested();
            FieldNode old = NodeOf(signed, names, d);
            FieldNode? now = d.Reference is { } r && currentByNumber.TryGetValue(r.Number, out PdfDictionary? same) ? NodeOf(current, names, same) : null;
            var gone = old.Names.Where(n => !(now?.Names.Contains(n) ?? false)
                && !(currentValued.TryGetValue(n, out PdfDictionary? held) && SameValueEntries(d, held))).ToList();
            if (gone.Count > 0 || (old.Wild && now is null))
            {
                Record(names, old, gone, null);
            }
        }
    }

    // What was set on any field this one is one with, or is below, apart from what it set itself.
    private static bool Covering(NameTable names, FieldNode node, ValuesSet covering, out bool bySelf)
    {
        object identity = Identity(node.Dictionary);
        bool byOthers = false, own = false;
        void Take(ValuesSet? set)
        {
            if (set is null)
            {
                return;
            }

            if (set.OnlyBy(identity))
            {
                own = true;
            }
            else
            {
                byOthers = true;
                covering.Take(set);
            }
        }

        if (node.Wild)
        {
            Take(names.Any);
        }
        else
        {
            if (names.HasWild)
            {
                Take(names.Wild);
            }

            foreach (FullName name in node.Names)
            {
                if (name == names.Root && node.Names.Count > 1)
                {
                    continue;
                }

                for (FullName? n = name; n is not null && (n == name || n.Segments > 0); n = n.Up)
                {
                    WorkMeter.Charge(4);
                    Take(n.Set);
                }
            }
        }

        bySelf = own;
        return byOthers;
    }

    private IEnumerable<(int Number, bool Unchecked)> SameNameFills(IReadOnlyList<PdfSignatureLock> locks, IReadOnlyList<HashSet<string>> lockNames)
    {
        if ((_signedFields ??= Reach(_signed, forNames: true)) is not { } signed || Reach(_current, forNames: true) is not { } current)
        {
            _cutShort = true;
            yield break;
        }

        NameTable names = _signedNames ??= new NameTable { Reads = _alsoRead };
        CollectSets(names, signed, current);
        if (_nodes < 0)
        {
            yield break;
        }

        if (!names.HasSets)
        {
            yield break;
        }

        MarkLocks(names, lockNames, locks);
        var signedNames = new HashSet<FullName>();
        var signedNumbers = new HashSet<int>();
        foreach (Fields fields in new[] { signed, current })
        {
            bool asSigned = fields == signed;
            var seen = new HashSet<object>();
            foreach (PdfDictionary d in fields.Reached)
            {
                _ct.ThrowIfCancellationRequested();
                if (!seen.Add(Identity(d)))
                {
                    continue;
                }

                FieldNode node = NodeOf(fields, names, d);
                if (asSigned)
                {
                    signedNames.UnionWith(node.Names);
                    if (d.Reference is { } held)
                    {
                        signedNumbers.Add(held.Number);
                    }
                }
                else if (!node.Wild && !(d.Reference is { } known && signedNumbers.Contains(known.Number)) && !node.Names.Exists(signedNames.Contains))
                {
                    continue; // a new field of a new name: the rules for additions judge it
                }

                var set = new ValuesSet();
                bool covered = Covering(names, node, set, out bool bySelf);

                // A field that was there when signed is locked for its own value too, whatever its name is taken from.
                bool locked = locks.Count > 0 && (covered || (bySelf && asSigned)) && IsLockedByName(names, node);
                if (!covered && !locked)
                {
                    continue;
                }

                NoteJudged(fields.Revision, d);
                if (Refusal(fields.Revision, node, covered ? set : null, asSigned, locked) is { } unchecked_)
                {
                    yield return (node.Number, unchecked_);
                }
            }
        }
    }

    private void NoteJudged(PdfRevision rev, PdfDictionary d)
    {
        PdfDictionary? current = d;
        for (int i = 0; current is not null && i < MaxNameChain; i++)
        {
            if (current.Reference is { } r && !_alsoRead.Add(r.Number))
            {
                return;
            }

            current = Get(rev, current, "Parent") as PdfDictionary;
        }
    }

    // Null for an ordinary fill; otherwise whether it is only not checked rather than not allowed.
    private bool? Refusal(PdfRevision rev, FieldNode node, ValuesSet? set, bool asSigned, bool locked)
    {
        if (locked)
        {
            return false;
        }

        if (set is null)
        {
            return null;
        }

        // Only a signature field may be signed although it is read-only.
        bool signing = node.Types == SignatureType && !set.NotSignature;
        if (((node.Flags & 1) != 0 && !signing) || ((node.Flags & (1 << 16)) != 0 && (node.Types & ButtonType) != 0))
        {
            return false;
        }

        bool held = asSigned && (node.Filled || (node.EmptyList && node.Types != ChoiceType));
        bool fits = !node.Incomplete && (node.Types & (ButtonType | OtherType)) == 0;
        fits &= (node.Types & TextType) == 0 || (!set.NotText && !held);
        fits &= (node.Types & ChoiceType) == 0 || (!set.NotChoice && !held);
        fits &= (node.Types & SignatureType) == 0 || (!set.NotSignature && !(asSigned && node.AnyValue));
        // A field that only groups others has no type of its own: the fields below it are judged by theirs.
        fits &= node.Types != 0 || (!held && (!set.NotNull || Get(rev, node.Dictionary, "Kids") is PdfArray { Count: > 0 }));

        // What the field showed when signed; a signature field is judged by the rules for signatures.
        if (fits && asSigned && (node.Types & SignatureType) == 0)
        {
            fits = Get(rev, node.Dictionary, "I") is not PdfArray { Count: > 0 } && PaintsNothing(rev, node.Dictionary);
        }

        return fits ? null : true;
    }
}
