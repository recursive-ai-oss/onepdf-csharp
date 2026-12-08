using System.Text;
using OnePdf.Tests.Writing;

namespace OnePdf.Tests.Pages;

/// <summary>The optional content configuration (<c>/AS</c>, <c>/Order</c>, <c>/RBGroups</c>, <c>/Locked</c>) travels with imported pages.</summary>
public class OptionalContentConfigTests
{
    /// <summary>
    /// One page, text in each of the groups named by <paramref name="used"/>, plus plain text. Groups {p}a, {p}b and {p}c are objects 5 to 7,
    /// each off in the View usage; the default configuration lists all three in every entry.
    /// </summary>
    private static byte[] Source(string p, bool order, string used = "ab")
    {
        var b = new PdfBuilder();
        string orderEntry = order ? $"/Order [({p}Group) [5 0 R 6 0 R] 7 0 R]" : string.Empty;
        b.Obj(1, $"<< /Type /Catalog /Pages 2 0 R /OCProperties << /OCGs [5 0 R 6 0 R 7 0 R] /D << /AS [<< /Event /View /Category [/View] /OCGs [5 0 R 6 0 R 7 0 R] >>] {orderEntry} /RBGroups [[5 0 R 6 0 R 7 0 R]] /Locked [6 0 R 7 0 R] >> >> >>");
        b.Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 200 200] /Resources << /Font << /F1 << /Type /Font /Subtype /Type1 /BaseFont /Helvetica >> >> >> >>");
        string props = string.Join(' ', used.Select(c => $"/{c} {5 + (c - 'a')} 0 R"));
        b.Obj(3, $"<< /Type /Page /Parent 2 0 R /Contents 4 0 R /Resources << /Font << /F1 << /Type /Font /Subtype /Type1 /BaseFont /Helvetica >> >> /Properties << {props} >> >> >>");
        var content = new StringBuilder("BT /F1 12 Tf 10 190 Td (plain) Tj ET ");
        foreach (char c in used)
        {
            content.Append($"/OC /{c} BDC BT /F1 12 Tf 10 {150 - ((c - 'a') * 30)} Td ({p}{c}) Tj ET EMC ");
        }

        b.Stream(4, string.Empty, Encoding.ASCII.GetBytes(content.ToString()));
        foreach (char c in "abc")
        {
            b.Obj(5 + (c - 'a'), $"<< /Type /OCG /Name ({p}{c}) /Usage << /View << /ViewState /OFF >> >> >>");
        }

        long x = b.XrefTable(8);
        b.Trailer("/Size 8 /Root 1 0 R", x);
        return b.ToArray();
    }

    private static int Items(PdfDocument d)
    {
        var list = new PdfDisplayList();
        d.Pages[0].Interpret(list);
        return list.ItemCount;
    }

    private static string Name(PdfObject? o) => ((PdfDictionary)o!).GetString("Name")!.GetText();

    /// <summary>The names of the groups in an array, nested arrays in brackets and labels in parentheses.</summary>
    private static string Flat(PdfArray? a)
    {
        if (a is null)
        {
            return "<none>";
        }

        var parts = new List<string>();
        foreach (PdfObject? item in a.Items)
        {
            parts.Add(item switch
            {
                PdfArray n => Flat(n),
                PdfString s => $"({s.GetText()})",
                _ => Name(item),
            });
        }

        return "[" + string.Join(' ', parts) + "]";
    }

    private static PdfDictionary Config(PdfDocument d) => d.Catalog.GetDictionary("OCProperties")!.GetDictionary("D")!;

    private static string Usage(PdfDictionary config) =>
        string.Join(";", config.GetArray("AS")?.Items.Select(i => Flat(((PdfDictionary)i!).GetArray("OCGs"))) ?? []);

    private static string Radio(PdfDictionary config) =>
        string.Join(";", config.GetArray("RBGroups")?.Items.Select(i => Flat((PdfArray)i!)) ?? []);

    [Fact]
    public void ConfigurationEntriesAreRemappedAndHiddenGroupsStayHidden()
    {
        using PdfDocument source = PdfDocument.Open(Source("s", order: true));
        int expected = Items(source);
        using PdfDocument target = PdfDocument.CreateEmpty();
        target.ImportPages(source);
        using PdfDocument again = PageEditTests.Reopen(target);

        PdfDictionary d = Config(again);
        Assert.Equal("[sa sb]", Usage(d));
        Assert.Equal("[(sGroup) [sa sb]]", Flat(d.GetArray("Order")));
        Assert.Equal("[sa sb]", Radio(d));
        Assert.Equal("[sb]", Flat(d.GetArray("Locked")));
        Assert.Equal(expected, Items(again));

        // The same pages again bring no new groups, so nothing is repeated.
        target.ImportPages(source);
        using PdfDocument twice = PageEditTests.Reopen(target);
        PdfDictionary d2 = Config(twice);
        Assert.Single(d2.GetArray("AS")!.Items);
        Assert.Single(d2.GetArray("RBGroups")!.Items);
        Assert.Equal("[sb]", Flat(d2.GetArray("Locked")));
        Assert.Equal("[(sGroup) [sa sb]]", Flat(d2.GetArray("Order")));
        Assert.Equal(expected, Items(twice));
    }

    [Fact]
    public void SeveralSourcesAreAppendedAndEveryGroupIsListed()
    {
        using PdfDocument one = PdfDocument.Open(Source("x", order: true));
        using PdfDocument two = PdfDocument.Open(Source("y", order: true, used: "ac"));
        using PdfDocument three = PdfDocument.Open(Source("z", order: false));
        using PdfDocument target = PdfDocument.CreateEmpty();
        target.ImportPages(one);
        target.ImportPages(two);
        target.ImportPages(three);
        using PdfDocument again = PageEditTests.Reopen(target);
        PdfDictionary d = Config(again);

        Assert.Equal("[xa xb];[ya yc];[za zb]", Usage(d));
        Assert.Equal("[xa xb];[ya yc];[za zb]", Radio(d));
        Assert.Equal("[xb yc zb]", Flat(d.GetArray("Locked")));
        string order = Flat(d.GetArray("Order"));
        Assert.Equal("[(xGroup) [xa xb] (yGroup) [ya] yc za zb]", order);
        foreach (PdfOptionalContentGroup g in again.OptionalContentGroups)
        {
            Assert.Contains(g.Name, order);
        }

        Assert.Equal(6, again.OptionalContentGroups.Count);
        Assert.Equal(Items(one), Items(again));
    }

    [Fact]
    public void EntriesForGroupsThatDidNotComeAlongAreDropped()
    {
        using PdfDocument source = PdfDocument.Open(Source("p", order: true, used: "a"));
        using PdfDocument target = PdfDocument.CreateEmpty();
        target.ImportPages(source);
        using PdfDocument again = PageEditTests.Reopen(target);
        PdfDictionary d = Config(again);
        Assert.Equal("[pa]", Usage(d));
        Assert.Equal("[pa]", Radio(d));
        Assert.False(d.ContainsKey("Locked"));
        Assert.Equal("[(pGroup) [pa]]", Flat(d.GetArray("Order")));
        Assert.Equal(Items(source), Items(again));
    }

    /// <summary>A page using groups {p}a and {p}b (objects 5 and 6) with the given /Order text; extra objects start at 10.</summary>
    private static byte[] OrderSource(string p, string? orderEntry, Action<PdfBuilder>? extra = null, int size = 10)
    {
        var b = new PdfBuilder();
        string order = orderEntry is null ? string.Empty : "/Order " + orderEntry;
        b.Obj(1, $"<< /Type /Catalog /Pages 2 0 R /OCProperties << /OCGs [5 0 R 6 0 R] /D << {order} >> >> >>");
        b.Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 200 200] >>");
        b.Obj(3, "<< /Type /Page /Parent 2 0 R /Contents 4 0 R /Resources << /Font << /F1 << /Type /Font /Subtype /Type1 /BaseFont /Helvetica >> >> /Properties << /a 5 0 R /b 6 0 R >> >> >>");
        b.Stream(4, string.Empty, Encoding.ASCII.GetBytes($"BT /F1 12 Tf 10 190 Td ({p}) Tj ET /OC /a BDC BT /F1 12 Tf 10 150 Td ({p}a) Tj ET EMC /OC /b BDC BT /F1 12 Tf 10 120 Td ({p}b) Tj ET EMC"));
        b.Obj(5, $"<< /Type /OCG /Name ({p}a) >>");
        b.Obj(6, $"<< /Type /OCG /Name ({p}b) >>");
        extra?.Invoke(b);
        long x = b.XrefTable(size);
        b.Trailer($"/Size {size} /Root 1 0 R", x);
        return b.ToArray();
    }

    private static string OrderAfter(params byte[][] sources)
    {
        using PdfDocument target = PdfDocument.CreateEmpty();
        foreach (byte[] bytes in sources)
        {
            using PdfDocument s = PdfDocument.Open(bytes);
            target.ImportPages(s);
        }

        using PdfDocument again = PageEditTests.Reopen(target);
        return Flat(Config(again).GetArray("Order"));
    }

    private static byte[] Listed => OrderSource("s", "[(S) [5 0 R 6 0 R]]");

    private static byte[] Empty => OrderSource("e", "[]");

    private static byte[] Absent => OrderSource("n", null);

    [Fact]
    public void AnEmptyOrderStaysEmpty() => Assert.Equal("[]", OrderAfter(Empty));

    [Fact]
    public void AnEmptyOrderSourceIsNeverListedBesideAListedOne()
    {
        Assert.Equal("[(S) [sa sb]]", OrderAfter(Listed, Empty));
        Assert.Equal("[(S) [sa sb]]", OrderAfter(Empty, Listed));
    }

    [Fact]
    public void AnEmptyOrderSourceIsNeverListedBesideASourceWithoutOrder()
    {
        Assert.Equal("[na nb]", OrderAfter(Empty, Absent));
        Assert.Equal("[na nb]", OrderAfter(Absent, Empty));
    }

    private static byte[] SharedLevels(int levels)
    {
        // Object 10 + i is an array that holds the next one twice; the last holds the two groups.
        return OrderSource("s", "10 0 R", b =>
        {
            for (int i = 0; i < levels; i++)
            {
                int next = 11 + i;
                b.Obj(10 + i, i == levels - 1 ? "[5 0 R 6 0 R]" : $"[{next} 0 R {next} 0 R]");
            }
        }, size: 10 + levels);
    }

    [Fact]
    public void SharedOrderArraysStaySharedAndAreNotExpanded()
    {
        const int levels = 64;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        using PdfDocument source = PdfDocument.Open(SharedLevels(levels));
        using PdfDocument target = PdfDocument.CreateEmpty();
        target.ImportPages(source);
        using PdfDocument again = PageEditTests.Reopen(target);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), watch.Elapsed.ToString());

        PdfArray level = Config(again).GetArray("Order")!;
        int depth = 0;
        while (level[0] is PdfArray && level.GetRaw(0) is PdfReference first)
        {
            Assert.Equal(first.Number, Assert.IsType<PdfReference>(level.GetRaw(1)).Number);
            level = (PdfArray)level[0]!;
            depth++;
        }

        Assert.Equal(levels - 1, depth); // the root's own entries, then one array per remaining level
        Assert.Equal(2, level.Count);
        Assert.Equal("[sa sb]", Flat(level));
    }

    [Fact]
    public void SelfReferencingOrderArraysAreCut()
    {
        byte[] direct = OrderSource("s", "10 0 R", b => b.Obj(10, "[5 0 R 10 0 R 6 0 R]"), size: 11);
        Assert.Equal("[sa sb]", OrderAfter(direct));

        byte[] indirect = OrderSource("t", "10 0 R", b =>
        {
            b.Obj(10, "[5 0 R 11 0 R]");
            b.Obj(11, "[10 0 R 6 0 R]");
        }, size: 12);
        Assert.Equal("[ta [tb]]", OrderAfter(indirect));
    }
}
