using System.Linq;
using OnePdf.Internal;

namespace OnePdf;

/// <summary>
/// Where anything changed after signing, every object the comparison relies on must be readable as it is written, in the
/// signed revision and in each update: readers repair differently. Relied on are the changed objects, for a change in the
/// form the fields above and below with what holds their entries, and, where an update brings a new object number into use,
/// every object of the signed revision, because any of them could be what refers to it.
/// </summary>
internal sealed class RepairCheck
{
    // Kinds that are accepted all the same. This is the one place that lists them.
    private const RepairKinds Tolerated = RepairKinds.None;

    // The entries a judgement about a field reads; what they hold in objects of their own is relied on with the field.
    private static readonly string[] JudgedEntries = ["T", "V", "RV", "I", "Ff", "FT", "Kids", "Parent", "AP", "DA", "MaxLen", "Opt", "Q"];

    private readonly PdfRevision _revision;
    private readonly IReadOnlySet<int> _changed;
    private readonly CancellationToken _ct;
    private readonly HashSet<int> _relied;
    // Fields are told apart by object number: the same object read again need not be the same instance.
    private readonly Dictionary<object, (List<int> Held, bool Changed)> _held = [];
    private readonly Dictionary<int, (List<int> Listed, bool Changed)> _inside = [];
    private readonly HashSet<int> _expanded = [];
    private readonly HashSet<object> _reliedFields = [];

    private RepairCheck(PdfRevision revision, IReadOnlySet<int> changed, CancellationToken ct)
    {
        _revision = revision;
        _changed = changed;
        _ct = ct;
        _relied = [.. changed];
    }

    /// <summary>Why the check cannot rely on what it read; empty when every such object is soundly written.</summary>
    public static List<string> Find(PdfDocument doc, PdfDocument signed, IReadOnlyList<PdfRevision> revs, int r, IReadOnlySet<int> changed, IReadOnlyCollection<int> alsoRead,
        CancellationToken ct)
    {
        // The fields as they are now and as they were: what held an entry when signed may no longer be what holds it.
        var check = new RepairCheck(revs[^1], changed, ct);
        var before = new RepairCheck(signed.Revisions[^1], changed, ct);
        bool formWide = ChangesTheForm(signed, revs, changed, ct);
        check.AddForm(formWide);
        before.AddForm(formWide);
        check._relied.UnionWith(before._relied);
        check._relied.UnionWith(alsoRead);

        int asSigned = signed.Revisions[^1].View;

        // The numbers an update brought into use that the signed revision did not use. A signed reference to one of them
        // pointed nowhere when signed (ISO 32000-2 7.3.10) and now leads to an object, so what holds it reads differently.
        var added = new HashSet<int>();
        foreach (int n in check._relied)
        {
            ct.ThrowIfCancellationRequested();
            WorkMeter.Charge(4L * (revs.Count - r)); // each later update is asked about each object
            for (int k = r + 1; k < revs.Count; k++)
            {
                if (revs[k].Changes(n) && doc.IsInUse(n, revs[k].View) && !signed.IsInUse(n, asSigned))
                {
                    added.Add(n);
                    break;
                }
            }
        }

        var signedMemo = new PdfDocument.StrictMemo { Wanted = added.Count > 0 ? added : null };
        var memo = new PdfDocument.StrictMemo();
        var found = new RepairKinds[2];
        var first = new int[2];
        void Note(int which, int number, RepairKinds kinds)
        {
            kinds &= ~Tolerated;
            if (kinds != RepairKinds.None)
            {
                first[which] = found[which] == RepairKinds.None ? number : first[which];
                found[which] |= kinds;
            }
        }

        foreach (int n in check._relied)
        {
            ct.ThrowIfCancellationRequested();
            Note(0, n, signed.CheckWriting(n, asSigned, signedMemo));
            for (int k = r + 1; k < revs.Count; k++)
            {
                if (revs[k].Changes(n))
                {
                    Note(0, n, doc.CheckWriting(n, revs[k].View, memo));
                }
            }
        }

        // Every object of the signed revision is read for this, whether anything leads to it or not.
        if (added.Count > 0)
        {
            foreach (int n in signed.NumbersInUse)
            {
                ct.ThrowIfCancellationRequested();
                if (!check._relied.Contains(n))
                {
                    Note(1, n, signed.CheckWriting(n, asSigned, signedMemo));
                }
            }
        }

        var why = new List<string>();
        if ((signedMemo.Referrer ?? InTrailer(signed.Trailer, added, ct)) is { } referrer)
        {
            string by = referrer.By < 0 ? "the trailer" : $"object {referrer.By}";
            why.Add($"the signed revision refers to a number that was not in use when signed and now is ({by} refers to object {referrer.To})");
        }

        if (found[0] != RepairKinds.None)
        {
            why.Add($"an object the check relies on can only be read with repair (object {first[0]}; {found[0]})");
        }

        if (found[1] != RepairKinds.None)
        {
            why.Add($"an object that could refer to what was added can only be read with repair (object {first[1]}; {found[1]})");
        }

        return why;
    }

    // The trailer is no object, so it is looked through apart. By is -1.
    private static (int By, int To)? InTrailer(PdfDictionary trailer, HashSet<int> wanted, CancellationToken ct)
    {
        if (wanted.Count == 0)
        {
            return null;
        }

        var work = new Stack<PdfObject>();
        work.Push(trailer);
        while (work.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            switch (work.Pop())
            {
                case PdfReference r when wanted.Contains(r.Number):
                    return (-1, r.Number);
                case PdfArray a:
                    Charge(a.Count);
                    for (int i = 0; i < a.Count; i++)
                    {
                        work.Push(a.GetRaw(i));
                    }

                    break;
                case PdfDictionary d:
                    Charge(d.Count);
                    foreach (KeyValuePair<string, PdfObject> entry in d.Entries)
                    {
                        work.Push(entry.Value);
                    }

                    break;
            }
        }

        return null;
    }

    /// <summary>Whether an entry of the form that counts for every field may have changed after signing.</summary>
    public static bool ChangesTheForm(PdfDocument signed, IReadOnlyList<PdfRevision> revs, IReadOnlySet<int> changed, CancellationToken ct)
    {
        var now = new RepairCheck(revs[^1], changed, ct);
        var before = new RepairCheck(signed.Revisions[^1], changed, ct);
        return now.ChangesTheForm() || before.ChangesTheForm() || now.FormNumber() != before.FormNumber();
    }

    private int? FormNumber() => (_revision.Catalog?.GetRaw("AcroForm") as PdfReference)?.Number;

    // Whether the form dictionary, or an object that holds one of the entries that count for every field, changed.
    private bool ChangesTheForm()
    {
        if (_revision.Catalog is not { } catalog || catalog.GetRaw("AcroForm") is not { } raw)
        {
            return false;
        }

        PdfObject? holder = raw is PdfReference ? raw : catalog.Reference;
        return (holder is PdfReference h && _changed.Contains(h.Number))
            || (Resolve(raw) is PdfDictionary form && FormWideObjects(form).Any(_changed.Contains));
    }

    // The objects behind /DR, its categories and their entries, /DA, /Q and /NeedAppearances.
    private IEnumerable<int> FormWideObjects(PdfDictionary form)
    {
        foreach (string key in (string[])["DR", "DA", "Q", "NeedAppearances"])
        {
            if (form.GetRaw(key) is PdfReference r)
            {
                yield return r.Number;
            }
        }

        if (Resolve(form.GetRaw("DR")) is not PdfDictionary resources)
        {
            yield break;
        }

        foreach (KeyValuePair<string, PdfObject> category in resources.Entries)
        {
            if (category.Value is PdfReference r)
            {
                yield return r.Number;
            }

            if (Resolve(category.Value) is PdfDictionary names)
            {
                Charge(names.Count);
                foreach (KeyValuePair<string, PdfObject> name in names.Entries)
                {
                    if (name.Value is PdfReference entry)
                    {
                        yield return entry.Number;
                    }
                }
            }
        }
    }

    // Adds the fields above and below every field that changed, or whose entries did, with what holds their entries. Where an
    // entry of the form that counts for every field changed, every field and annotation is judged by it and is added.
    private void AddForm(bool formWide)
    {
        if (_revision.Catalog is not { } catalog)
        {
            return;
        }

        var nodes = new List<PdfDictionary>();
        var seen = new HashSet<object>();
        var work = new Stack<PdfObject>();
        void Push(PdfObject? o)
        {
            if (o is not null)
            {
                work.Push(o);
            }
        }

        if (Resolve(catalog.GetRaw("AcroForm")) is PdfDictionary form)
        {
            // The form's own /DA and /Q are judged with it.
            if (formWide || (catalog.Reference is { } c && _changed.Contains(c.Number)) || IsChanged(form))
            {
                Rely(form);
            }

            if (formWide)
            {
                _relied.UnionWith(FormWideObjects(form));
            }

            Push(form.GetRaw("Fields"));
        }

        Push(catalog.GetRaw("Pages"));
        while (work.Count > 0)
        {
            _ct.ThrowIfCancellationRequested();
            PdfObject raw = work.Pop();
            PdfObject? o = Resolve(raw);

            // A list of its own object is gone through once, however often it is named.
            if (o is PdfArray && raw is PdfReference named && !seen.Add((typeof(PdfArray), named.Number)))
            {
                continue;
            }

            if (o is PdfArray list)
            {
                Charge(list.Count);
                for (int i = 0; i < list.Count; i++)
                {
                    work.Push(list.GetRaw(i));
                }
            }
            else if (AsDictionary(o) is { } d && seen.Add(Identity(d)))
            {
                nodes.Add(d);
                Push(d.GetRaw("Kids"));
                Push(d.GetRaw("Annots"));
                Push(d.GetRaw("Parent"));
            }
        }

        // Every dictionary above a node is a node itself, so each is looked at once, however deep the hierarchy is.
        var below = new Stack<PdfDictionary>();
        var changedFrom = new Dictionary<object, bool>(); // whether it, or anything above it, changed
        var reliedFrom = new HashSet<object>(); // relied on together with everything above it
        var path = new List<PdfDictionary>();
        var onPath = new Dictionary<object, int>();
        foreach (PdfDictionary node in nodes)
        {
            _ct.ThrowIfCancellationRequested();
            if (node.GetRaw("Type") is PdfName { Value: "Page" or "Pages" })
            {
                continue;
            }

            path.Clear();
            onPath.Clear();
            bool changed = false;
            int loop = int.MaxValue; // where in the path a loop through /Parent begins
            for (PdfDictionary? d = node; d is not null; d = AsDictionary(Resolve(d.GetRaw("Parent"))))
            {
                if (changedFrom.TryGetValue(Identity(d), out bool known))
                {
                    changed = known;
                    break;
                }

                if (onPath.TryGetValue(Identity(d), out int at))
                {
                    loop = at;
                    break;
                }

                Charge(1);
                onPath.Add(Identity(d), path.Count);
                path.Add(d);
            }

            // In a loop, each one is above each other one.
            for (int i = loop; i < path.Count; i++)
            {
                changed |= IsChanged(path[i]);
            }

            for (int i = path.Count - 1; i >= 0; i--)
            {
                if (IsChanged(path[i]))
                {
                    changed = true;
                    below.Push(path[i]);
                }

                changedFrom[Identity(path[i])] = changed;
            }

            if (changedFrom[Identity(node)] || formWide)
            {
                for (PdfDictionary? d = node; d is not null && reliedFrom.Add(Identity(d)); d = AsDictionary(Resolve(d.GetRaw("Parent"))))
                {
                    Charge(1);
                    Rely(d);
                }
            }
        }

        // Down through /Kids too: a kid that is read wrongly may not lead back up.
        var visited = new HashSet<object>();
        while (below.Count > 0)
        {
            _ct.ThrowIfCancellationRequested();
            PdfDictionary d = below.Pop();
            if (!visited.Add(Identity(d)))
            {
                continue;
            }

            Rely(d);
            if (Resolve(d.GetRaw("Kids")) is PdfArray kids)
            {
                Charge(kids.Count);
                for (int i = 0; i < kids.Count; i++)
                {
                    if (AsDictionary(Resolve(kids.GetRaw(i))) is { } kid)
                    {
                        below.Push(kid);
                    }
                }
            }
        }
    }

    private bool IsChanged(PdfDictionary d) => (d.Reference is { } r && _changed.Contains(r.Number)) || Held(d).Changed;

    // Once for each field, however many fields lie below it: it may hold long lists.
    private void Rely(PdfDictionary d)
    {
        if (!_reliedFields.Add(Identity(d)))
        {
            return;
        }

        if (d.Reference is { } r)
        {
            _relied.Add(r.Number);
        }

        foreach (int n in Held(d).Held)
        {
            _relied.Add(n);
            if (_expanded.Add(n) && _inside.TryGetValue(n, out var inner))
            {
                _relied.UnionWith(inner.Listed); // once is enough, however many fields share the list
            }
        }
    }

    // The numbers of the objects that hold the judged entries of a field, and whether any of them or of what they list changed.
    private (List<int> Held, bool Changed) Held(PdfDictionary d)
    {
        if (_held.TryGetValue(Identity(d), out var known))
        {
            return known;
        }

        var held = new List<int>();
        bool changed = false;
        foreach (string key in JudgedEntries)
        {
            if (d.GetRaw(key) is not { } raw)
            {
                continue;
            }

            if (raw is PdfReference r)
            {
                held.Add(r.Number);
                changed |= _changed.Contains(r.Number);
            }

            // A parent and a list of kids lead to other fields, which are followed as such.
            if (key is "Parent" or "Kids")
            {
                continue;
            }

            // A list that many fields share is read and looked through once.
            if (raw is PdfReference shared)
            {
                if (!_inside.TryGetValue(shared.Number, out var entry))
                {
                    List<int> listed = Inside(Resolve(raw), states: key == "AP");
                    _inside[shared.Number] = entry = (listed, listed.Exists(_changed.Contains));
                }

                changed |= entry.Changed;
            }
            else
            {
                List<int> listed = Inside(Resolve(raw), states: key == "AP");
                held.AddRange(listed);
                changed |= listed.Exists(_changed.Contains);
            }
        }

        return _held[Identity(d)] = (held, changed);
    }

    // The objects an array lists, or an appearance dictionary and its states name.
    private List<int> Inside(PdfObject? value, bool states)
    {
        var found = new List<int>();
        void Take(PdfObject? raw)
        {
            if (raw is PdfReference r)
            {
                found.Add(r.Number);
            }
        }

        if (value is PdfArray a)
        {
            Charge(a.Count);
            for (int i = 0; i < a.Count; i++)
            {
                // An option may be a pair, written inside the list.
                if (a.GetRaw(i) is PdfArray pair)
                {
                    Charge(pair.Count);
                    for (int j = 0; j < pair.Count; j++)
                    {
                        Take(pair.GetRaw(j));
                    }
                }
                else
                {
                    Take(a.GetRaw(i));
                }
            }
        }
        else if (states && value is PdfDictionary ap)
        {
            foreach (KeyValuePair<string, PdfObject> entry in ap.Entries)
            {
                Take(entry.Value);
                if (Resolve(entry.Value) is PdfDictionary looks)
                {
                    Charge(looks.Count);
                    foreach (KeyValuePair<string, PdfObject> look in looks.Entries)
                    {
                        Take(look.Value);
                    }
                }
            }
        }

        return found;
    }

    private static object Identity(PdfDictionary d) => d.Reference is { } r ? r.Number : d;

    private PdfObject? Resolve(PdfObject? o) => _revision.Resolve(o);

    private static PdfDictionary? AsDictionary(PdfObject? o) => o as PdfDictionary ?? (o as PdfStream)?.Dictionary;

    // Walking is paid for like reading, so that lists shared many times over stay within the signature's budget.
    private static void Charge(int entries) => WorkMeter.Charge(16L * entries);
}
