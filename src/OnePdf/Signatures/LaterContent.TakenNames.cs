using System.Runtime.InteropServices;

namespace OnePdf.Internal;

// ISO 32000-2 12.7.4.2: fields with the same full name are one field. So an update may not add a field under a name that a
// field or widget of the revision just before it already has.
internal sealed partial class LaterContent
{
    /// <summary>What one update adds under names in use. It depends on the two revisions alone, so it is worked out once.</summary>
    internal sealed record NameTaking(long Cost, int[] Numbers, int[] Reads, bool Complete);

    // The fields of one revision and what they are called.
    private sealed class Names
    {
        public required int Revision;
        public required int[] Reads;
        public readonly List<(FieldNode Node, bool Numbered, bool Titled)> Entries = [];
        public readonly Dictionary<int, FieldNode> ByNumber = [];
        public readonly Dictionary<FullName, int> Held = []; // how many dictionaries have the name
        public readonly Dictionary<FullName, int> Direct = []; // and how many of those with a /T of their own are written in a list
        public int Wild;
        public int DirectWild;
    }

    /// <summary>
    /// The fields that the updates <paramref name="first"/> to <paramref name="last"/> add, or rename, to a full name another
    /// field has: the number of each one's object, or of the nearest one above that has a number, else -1. Each update is held
    /// against the revision just before it. <see cref="Unfinished"/> says when not all fields could be followed.
    /// </summary>
    public IReadOnlyCollection<int> TakenNames(int first, int last)
    {
        var taken = new SortedSet<int>();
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
                Names? before = previous?.Revision == k - 1 ? previous : NamesIn(_revs[k - 1], k - 1, table);
                Names? after = before is null ? null : NamesIn(_revs[k], k, table);
                int[] numbers = after is null ? [] : [.. Taking(table, before!, after)];
                bool complete = after is not null && !_cutShort;
                int[] reads = after is null ? [] : [.. before!.Reads, .. after.Reads];
                known = new NameTaking(WorkMeter.UsedSoFar - used, numbers, reads, complete);
                _doc.NameTakings.TryAdd(k, known);
                _cutShort = cutBefore;
                previous = after;
            }

            taken.UnionWith(known.Numbers);
            _alsoRead.UnionWith(known.Reads);
            _cutShort |= !known.Complete;
        }

        return taken;
    }

    private Names? NamesIn(PdfRevision rev, int index, NameTable table)
    {
        if (Reach(rev, forNames: true) is not { } fields)
        {
            return null;
        }

        var reads = new HashSet<int>();
        table.Reads = reads;
        var nodes = new List<(PdfDictionary, FieldNode)>(fields.Reached.Count);
        var seen = new HashSet<object>();
        foreach (PdfDictionary d in fields.Reached)
        {
            _ct.ThrowIfCancellationRequested();
            if (seen.Add(Identity(d)))
            {
                nodes.Add((d, NodeOf(fields, table, d)));
            }
        }

        var names = new Names { Revision = index, Reads = [.. reads] };
        foreach ((PdfDictionary d, FieldNode node) in nodes)
        {
            WorkMeter.Charge(64);
            bool numbered = d.Reference is not null;
            bool titled = TitleOf(rev, table, d).Parts is not null;
            names.Entries.Add((node, numbered, titled));
            if (d.Reference is { } r)
            {
                names.ByNumber.TryAdd(r.Number, node);
            }

            if (node.Wild)
            {
                names.Wild++;
                names.DirectWild += !numbered && titled ? 1 : 0;
                continue;
            }

            foreach (FullName name in node.Names)
            {
                // A field without a name takes none and matches none.
                if (name != table.Root)
                {
                    CollectionsMarshal.GetValueRefOrAddDefault(names.Held, name, out _)++;
                    if (!numbered && titled)
                    {
                        CollectionsMarshal.GetValueRefOrAddDefault(names.Direct, name, out _)++;
                    }
                }
            }
        }

        return names;
    }

    // Only a dictionary with a /T of its own takes a name: a widget without one belongs to its field.
    private List<int> Taking(NameTable table, Names before, Names after)
    {
        var taken = new List<int>();
        var introduced = new HashSet<FullName>();
        bool introducedWild = false;
        var matched = new Dictionary<FullName, int>(); // direct dictionaries of the earlier revision found again
        int matchedWild = 0;
        foreach ((FieldNode node, bool numbered, bool titled) in after.Entries)
        {
            _ct.ThrowIfCancellationRequested();
            if (!titled)
            {
                continue;
            }

            FieldNode? old = numbered && before.ByNumber.TryGetValue(node.Number, out FieldNode? had) ? had : null;
            bool takes = false;
            if (node.Wild)
            {
                // A name too long or too deep to compare counts as any name.
                if (old is { Wild: true } || (!numbered && matchedWild++ < before.DirectWild))
                {
                    continue;
                }

                takes = before.Held.Count > 0 || before.Wild > 0 || introduced.Count > 0 || introducedWild;
                introducedWild = true;
            }
            else
            {
                foreach (FullName name in node.Names)
                {
                    WorkMeter.Charge(16);
                    if (name == table.Root || (old?.Names.Contains(name) ?? false))
                    {
                        continue;
                    }

                    if (!numbered && before.Direct.TryGetValue(name, out int count))
                    {
                        ref int found = ref CollectionsMarshal.GetValueRefOrAddDefault(matched, name, out _);
                        if (found < count)
                        {
                            found++;
                            continue;
                        }
                    }

                    takes |= before.Held.ContainsKey(name) || before.Wild > (old is { Wild: true } ? 1 : 0)
                        || introducedWild || !introduced.Add(name);
                }
            }

            if (takes)
            {
                taken.Add(node.Number);
            }
        }

        return taken;
    }
}
