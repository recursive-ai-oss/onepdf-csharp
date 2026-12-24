using System.Runtime.InteropServices;
using System.Text;

namespace OnePdf.Internal;

// ISO 32000-2 12.7.4.2: fields with the same full name are one field. So an update may not add a field under a name that a
// field or widget of the revision just before it already has. A mapping name (/TM, Table 226) is a second name of a field.
internal sealed partial class LaterContent
{
    /// <summary>What one update adds under names in use. It depends on the two revisions alone, so it is worked out once.</summary>
    internal sealed record NameTaking(long Cost, int[] Taken, int[] Remapped, int[] Widgets, int[] Reads, bool Complete, string? Unclear);

    private const string UnclearName = "an added field name is not a well-formed text string";
    private const string UnclearTree = "an added field or widget is not linked to its field tree by references";
    private const string BrokenEntry = "an added field or widget has a reference that leads nowhere, kids that are no array, or parents in a loop";

    private readonly record struct Entry(FieldNode Node, PdfDictionary Dictionary, bool Titled, bool Valued, PdfObject? Mapping,
        FullName? Mapped, bool MappedWild)
    {
        public bool Numbered => Dictionary.Reference is not null;

        public bool Wild => (Titled && Node.Wild) || MappedWild;
    }

    // The fields of one revision and what they are called.
    private sealed class Names
    {
        public required int Revision;
        public required int[] Reads;
        public readonly List<Entry> Entries = [];
        public readonly Dictionary<int, Entry> ByNumber = [];
        public readonly HashSet<FullName> Held = [];

        // The dictionaries written inside a list, which have no number: how many there are of each kind.
        public readonly Dictionary<(FullName, bool, bool, FullName?), int> Direct = [];
        public int Wild;
        public int DirectWild;
    }

    // What one update does that the rules for names are about.
    private sealed class Findings
    {
        public readonly SortedSet<int> Taken = [];
        public readonly SortedSet<int> Remapped = [];
        public readonly SortedSet<int> Widgets = [];
        public string? Unclear;
    }

    /// <summary>
    /// The fields that the updates <paramref name="first"/> to <paramref name="last"/> add, or rename, to a name another field
    /// has, and those whose mapping name they add, change or remove: the number of each one's object, or of the nearest one
    /// above that has a number, else -1. Each update is held against the revision just before it.
    /// <see cref="Unfinished"/> says when not all fields could be followed. <c>Widgets</c> are the dictionaries without a
    /// name of their own under the name of a field whose own <c>/V</c> an update gives, changes or takes away.
    /// </summary>
    public (IReadOnlyCollection<int> Taken, IReadOnlyCollection<int> Remapped, IReadOnlyCollection<int> Widgets, string? Unclear) TakenNames(int first, int last)
    {
        var taken = new SortedSet<int>();
        var remapped = new SortedSet<int>();
        var widgets = new SortedSet<int>();
        string? unclear = null;
        var table = new NameTable { Reads = [] };
        Names? previous = null;
        for (int k = Math.Max(1, first); k <= last; k++)
        {
            _ct.ThrowIfCancellationRequested();
            if (_doc.NameTakings.TryGetValue(k, out NameTaking? known))
            {
                WorkMeter.Charge(known.Cost); // every signature pays for what its result rests on
            }
            else
            {
                long used = WorkMeter.UsedSoFar;
                bool cutBefore = _cutShort;
                _cutShort = false;
                Names? before = previous?.Revision == k - 1 ? previous : NamesIn(_revs[k - 1].Sharing(), k - 1, table);
                Names? after = before is null ? null : NamesIn(_revs[k].Sharing(), k, table);
                var found = new Findings();
                if (after is not null)
                {
                    Compare(_revs[k - 1].Sharing(), _revs[k].Sharing(), table, before!, after, found);
                }

                bool complete = after is not null && !_cutShort;
                int[] reads = after is null ? [] : [.. before!.Reads, .. after.Reads];
                known = new NameTaking(WorkMeter.UsedSoFar - used, [.. found.Taken], [.. found.Remapped], [.. found.Widgets], reads, complete, found.Unclear);
                _doc.NameTakings.TryAdd(k, known);
                _cutShort = cutBefore;
                previous = after;
            }

            taken.UnionWith(known.Taken);
            remapped.UnionWith(known.Remapped);
            widgets.UnionWith(known.Widgets);
            unclear ??= known.Unclear;
            _alsoRead.UnionWith(known.Reads);
            _cutShort |= !known.Complete;
        }

        return (taken, remapped, widgets, unclear);
    }

    private Names? NamesIn(PdfRevision rev, int index, NameTable table)
    {
        if (Reach(rev, forNames: true) is not { } fields)
        {
            return null;
        }

        var reads = new HashSet<int>();
        table.Reads = reads;
        var entries = new List<Entry>(fields.Reached.Count);
        var seen = new HashSet<object>();
        foreach (PdfDictionary d in fields.Reached)
        {
            _ct.ThrowIfCancellationRequested();
            if (seen.Add(Identity(d)))
            {
                WorkMeter.Charge(64);
                FieldNode node = NodeOf(fields, table, d);
                bool titled = TitleOf(rev, table, d).Parts is not null;
                if (d.GetRaw("TM") is PdfReference own)
                {
                    reads.Add(own.Number);
                }

                PdfObject? mapping = Get(rev, d, "TM");
                (FullName? mapped, bool wild) = MappedName(table, mapping);
                bool valued = !titled && Get(rev, d, "V") is not (null or PdfNull);
                entries.Add(new Entry(node, d, titled, valued, mapping, mapped, wild));
            }
        }

        var names = new Names { Revision = index, Reads = [.. reads] };
        foreach (Entry entry in entries)
        {
            WorkMeter.Charge(64);
            FieldNode node = entry.Node;
            names.Entries.Add(entry);
            if (entry.Dictionary.Reference is { } r)
            {
                names.ByNumber.TryAdd(r.Number, entry);
            }

            if (node.Wild || entry.MappedWild)
            {
                names.Wild++;
                names.DirectWild += entry.Numbered ? 0 : 1;
            }

            // A field without a name takes none and matches none.
            if (entry.Mapped is { } mapped)
            {
                names.Held.Add(mapped);
            }

            if (node.Wild)
            {
                continue;
            }

            foreach (FullName name in node.Names)
            {
                if (name != table.Root)
                {
                    names.Held.Add(name);
                }

                if (!entry.Numbered)
                {
                    CollectionsMarshal.GetValueRefOrAddDefault(names.Direct, (name, entry.Titled, entry.Valued, entry.Mapped), out _)++;
                }
            }
        }

        return names;
    }

    // A mapping name is split as a full name is. Null when there is none; wild when it is too long or too deep to compare.
    private static (FullName? Name, bool Wild) MappedName(NameTable table, PdfObject? mapping)
    {
        if (mapping is not PdfString s)
        {
            return (null, false);
        }

        WorkMeter.Charge(s.Bytes.Length);
        if (s.Bytes.Length > MaxNameBytes)
        {
            return (null, true);
        }

        string[] parts = s.GetText().Split('.', MaxNameSegments + 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > MaxNameSegments)
        {
            return (null, true);
        }

        FullName name = table.Root;
        foreach (string part in parts)
        {
            WorkMeter.Charge(16 + part.Length);
            name = table.Extend(name, part);
        }

        return name.Chars > MaxNameChars ? (null, true) : (parts.Length == 0 ? null : name, false);
    }

    // A dictionary takes a name by its own /T or /TM: a widget without either belongs to its field.
    private void Compare(PdfRevision earlier, PdfRevision later, NameTable table, Names before, Names after, Findings found)
    {
        var introduced = new HashSet<FullName>();
        bool introducedWild = false;
        var matched = new Dictionary<(FullName, bool, bool, FullName?), int>(); // direct dictionaries of the earlier revision found again
        int matchedWild = 0;
        var checkedNames = new HashSet<PdfObject>(ReferenceEqualityComparer.Instance);
        var parents = new Dictionary<object, bool>(); // by dictionary: whether its parents end
        var still = new HashSet<int>();
        foreach (Entry entry in after.Entries)
        {
            if (entry.Dictionary.Reference is { } r)
            {
                still.Add(r.Number);
            }
        }

        foreach (Entry gone in before.Entries)
        {
            WorkMeter.Charge(16);
            if (gone.Valued && gone.Dictionary.Reference is { } r && !still.Contains(r.Number)
                && gone.Node.Names.Exists(before.Held.Contains))
            {
                found.Widgets.Add(gone.Node.Number);
            }
        }

        foreach (Entry entry in after.Entries)
        {
            _ct.ThrowIfCancellationRequested();
            FieldNode node = entry.Node;
            Entry? old = entry.Dictionary.Reference is { } r && before.ByNumber.TryGetValue(r.Number, out Entry had) ? had : null;
            bool kept = old is not null;
            if (!entry.Numbered)
            {
                if (node.Wild || entry.MappedWild)
                {
                    kept = matchedWild++ < before.DirectWild;
                }
                else
                {
                    kept = node.Names.Count > 0;
                    foreach (FullName name in node.Names)
                    {
                        (FullName, bool, bool, FullName?) kind = (name, entry.Titled, entry.Valued, entry.Mapped);
                        ref int again = ref CollectionsMarshal.GetValueRefOrAddDefault(matched, kind, out _);
                        kept &= again++ < before.Direct.GetValueOrDefault(kind);
                    }
                }
            }

            bool added = old is null && !kept;
            if (added && !ParentsEnd(later, entry.Dictionary, parents))
            {
                found.Unclear ??= BrokenEntry;
                continue; // what a field in a loop is called is open
            }

            if (added && !HasSoundEntries(later, entry.Dictionary))
            {
                found.Unclear ??= BrokenEntry;
            }

            // What an update writes anew as a name has to be plain: otherwise it may be read as another one.
            foreach (string key in NameKeys)
            {
                PdfObject? now = Get(later, entry.Dictionary, key);
                if (now is null or PdfNull || (old is { } o && Same(Get(earlier, o.Dictionary, key), now)) || (kept && old is null))
                {
                    continue;
                }

                if (checkedNames.Add(now) && !IsPlainName(now))
                {
                    found.Unclear ??= UnclearName;
                }
            }

            if (old is { } held && !Same(held.Mapping, entry.Mapping))
            {
                found.Remapped.Add(node.Number);
            }

            if (!LinkedByReferences(later, entry.Dictionary, old?.Dictionary, earlier, kept))
            {
                found.Unclear ??= UnclearTree;
            }

            if (kept && old is null)
            {
                continue; // written inside a list, as before
            }

            // ISO 32000-2 12.7.4.2: a widget without a /T is part of the field above it, so a /V of its own is a second value
            // of that field. It may not be given, changed or taken away.
            if (old is { Valued: true } was && UnderAField(was.Node))
            {
                if (!(entry.Valued && node.Names.TrueForAll(was.Node.Names.Contains)
                    && Same(Get(earlier, was.Dictionary, "V"), Get(later, entry.Dictionary, "V"))))
                {
                    found.Widgets.Add(node.Number);
                }
            }
            else if (entry.Valued && UnderAField(node))
            {
                found.Widgets.Add(node.Number);
            }

            bool takes = false;
            if (entry.Wild)
            {
                // A name too long or too deep to compare counts as any name.
                if (old is { Wild: true })
                {
                    continue;
                }

                takes = before.Held.Count > 0 || before.Wild > 0 || introduced.Count > 0 || introducedWild;
                introducedWild = true;
            }
            else
            {
                if (entry.Titled)
                {
                    foreach (FullName name in node.Names)
                    {
                        takes |= Takes(name);
                    }
                }

                if (entry.Mapped is { } mapped && !(entry.Titled && node.Names.Contains(mapped)))
                {
                    takes |= Takes(mapped);
                }
            }

            if (takes)
            {
                found.Taken.Add(node.Number);
            }

            bool UnderAField(FieldNode widget)
            {
                if (widget.Wild)
                {
                    return before.Held.Count > 0 || before.Wild > 0;
                }

                foreach (FullName name in widget.Names)
                {
                    WorkMeter.Charge(16);
                    if (before.Held.Contains(name))
                    {
                        return true;
                    }
                }

                return false;
            }

            bool Takes(FullName name)
            {
                WorkMeter.Charge(16);
                if (name == table.Root || (old is { } own && ((own.Titled && own.Node.Names.Contains(name)) || own.Mapped == name)))
                {
                    return false;
                }

                return before.Held.Contains(name) || before.Wild > (old is { Wild: true } ? 1 : 0) || introducedWild || !introduced.Add(name);
            }
        }
    }

    private static readonly string[] NameKeys = ["T", "TM"];

    // ISO 32000-2 Table 226: kids and parents are indirect references. Held to what an update adds: a new field or widget, and
    // a field that gains kids.
    private static bool LinkedByReferences(PdfRevision later, PdfDictionary d, PdfDictionary? old, PdfRevision earlier, bool kept)
    {
        bool added = old is null && !kept;
        if (added && d.GetRaw("Parent") is { } parent && parent is not (PdfReference or PdfNull))
        {
            return false;
        }

        if (Get(later, d, "Kids") is not PdfArray kids || (kept && old is null))
        {
            return true;
        }

        WorkMeter.Charge(16L * kids.Count);
        if (old is not null)
        {
            var had = new HashSet<int>();
            int direct = 0;
            if (Get(earlier, old, "Kids") is PdfArray before)
            {
                WorkMeter.Charge(16L * before.Count);
                for (int i = 0; i < before.Count; i++)
                {
                    if (before.GetRaw(i) is PdfReference kid)
                    {
                        had.Add(kid.Number);
                    }
                    else
                    {
                        direct++;
                    }
                }
            }

            bool gains = false;
            for (int i = 0; i < kids.Count; i++)
            {
                gains |= kids.GetRaw(i) is PdfReference kid ? !had.Contains(kid.Number) : --direct < 0;
            }

            if (!gains)
            {
                return true;
            }
        }

        for (int i = 0; i < kids.Count; i++)
        {
            if (kids.GetRaw(i) is not PdfReference kid || later.Resolve(kid) is not PdfDictionary)
            {
                return false;
            }
        }

        return true;
    }

    private static readonly string[] FieldKeys = ["T", "TM", "TU", "FT", "Ff", "V", "DV", "Kids", "Parent", "Opt", "AA"];

    // In an added field, a reference under one of these keys leads to an object that is not null, and /Kids is an array.
    private static bool HasSoundEntries(PdfRevision rev, PdfDictionary d)
    {
        WorkMeter.Charge(64);
        foreach (string key in FieldKeys)
        {
            if (d.GetRaw(key) is PdfReference r && rev.Resolve(r) is null)
            {
                return false;
            }
        }

        if (d.WrittenNullParent)
        {
            return false;
        }

        if (d.GetRaw("Kids") is not { } raw)
        {
            return !d.WrittenNullKids;
        }

        if (rev.Resolve(raw) is not PdfArray kids)
        {
            return false;
        }

        WorkMeter.Charge(16L * kids.Count);
        for (int i = 0; i < kids.Count; i++)
        {
            if (kids.GetRaw(i) is PdfReference kid && rev.Resolve(kid) is null)
            {
                return false;
            }
        }

        return true;
    }

    // Whether the chain of /Parent ends. Each dictionary is walked past once.
    private static bool ParentsEnd(PdfRevision rev, PdfDictionary d, Dictionary<object, bool> known)
    {
        var passed = new HashSet<object>();
        bool ends = true;
        for (PdfDictionary? at = d; at is not null; at = Get(rev, at, "Parent") as PdfDictionary)
        {
            WorkMeter.Charge(32);
            object identity = Identity(at);
            if (known.TryGetValue(identity, out bool before))
            {
                ends = before;
                break;
            }

            if (!passed.Add(identity))
            {
                ends = false;
                break;
            }
        }

        foreach (object identity in passed)
        {
            known[identity] = ends;
        }

        return ends;
    }

    // ISO 32000-2 7.9.2.2: a string in one of the three encodings, with every byte or code unit defined, and in it no control
    // character, byte-order mark or replacement character.
    private static bool IsPlainName(PdfObject name)
    {
        if (name is not PdfString s)
        {
            return false;
        }

        WorkMeter.Charge(s.Bytes.Length);
        ReadOnlySpan<byte> bytes = s.Bytes.Span;
        if (bytes is [0xFE, 0xFF, ..])
        {
            if (bytes.Length % 2 != 0)
            {
                return false;
            }

            for (int i = 2; i < bytes.Length;)
            {
                // An unpaired surrogate does not decode.
                if (Rune.DecodeFromUtf16([(char)((bytes[i] << 8) | bytes[i + 1]), i + 3 < bytes.Length ? (char)((bytes[i + 2] << 8) | bytes[i + 3]) : '\0'],
                    out Rune rune, out int used) != System.Buffers.OperationStatus.Done || !IsPlain(rune.Value))
                {
                    return false;
                }

                i += 2 * used;
            }

            return true;
        }

        if (bytes is [0xEF, 0xBB, 0xBF, ..])
        {
            for (int i = 3; i < bytes.Length;)
            {
                if (Rune.DecodeFromUtf8(bytes[i..], out Rune rune, out int used) != System.Buffers.OperationStatus.Done || !IsPlain(rune.Value))
                {
                    return false;
                }

                i += used;
            }

            return true;
        }

        if (bytes is [0xFF, 0xFE, ..])
        {
            return false;
        }

        foreach (byte b in bytes)
        {
            // PDFDocEncoding defines no 0x7F, 0x9F or 0xAD (Annex D.3); what it has below 0x18 are controls.
            if (b is < 0x18 or 0x7F or 0x9F or 0xAD)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsPlain(int c) => c is not (< 0x20 or >= 0x7F and <= 0x9F or 0xFEFF or 0xFFFD);
}
