namespace OnePdf.Layout.Tests;

/// <summary>Findings of an outside conformance suite against 1.26.0 for the layout package.</summary>
public class ProducerFixTests
{
    // ---- Knuth-Plass, last-resort pass ----

    private const double ExactSize = 6.0 * 2048 / 1229; // Courier: 6 pt per character

    public static TheoryData<string, int, string> LastResort => new()
    {
        { "aaaa a aa aaaaa", 36, "aaaa a|aa|aaaaa" },
        { "a aaa aa a aa aaaaaa", 36, "a|aaa aa|a aa|aaaaaa" },
        { "aaaa aa aaa aaaaa aaaaa", 42, "aaaa aa|aaa|aaaaa|aaaaa" },
        { "aaaaa aaa a aaaa aaa aaa", 36, "aaaaa|aaa|a aaaa|aaa|aaa" },
        { "aa aaa aaaa aaaa a aa aaaaa", 36, "aa aaa|aaaa|aaaa a|aa|aaaaa" },
        { "aaa a aaaaaa aaaaa aaaaaaaaa", 60, "aaa|a aaaaaa|aaaaa|aaaaaaaaa" },
        { "aa a aaaaa aaaaa aaaaaaa aaaa", 48, "aa|a aaaaa|aaaaa|aaaaaaa|aaaa" },
        { "aaaaaa aaaa aaaa a aaa aaaaaa", 36, "aaaaaa|aaaa|aaaa a|aaa|aaaaaa" },
        { "aaa aa-a aaaa aa", 36, "aaa|aa-|a aaaa|aa" },
        { "a aaaaaa aaa aaaa aa aa-aaaaaaa", 42, "a|aaaaaa|aaa|aaaa aa|aa-|aaaaaaa" },
        { "a aa\u00ADaaaa aaa\u00ADaaaa", 36, "a|aaaaaa|aaa~|aaaa" },
        { "aaaaaaa\u00ADaaa aaaaaa aaaaaaaa-aaaa", 60, "aaaaaaaaaa|aaaaaa|aaaaaaaa-|aaaa" },
        { "aaaaa\u00ADaaaa aa aa\u00ADaaa aa aaa aaa aaaaaa a a", 42, "aaaaa~|aaaa aa|aa~|aaa aa|aaa aaa|aaaaaa|a a" },
    };

    [Theory]
    [MemberData(nameof(LastResort))]
    public void TheLastResortPassFindsTheCheapestSetOfBreaks(string text, int width, string expected)
    {
        var p = new TextParagraph(text, new TextStyle { Families = ["Courier"], Size = ExactSize })
        {
            Alignment = TextAlignment.Justify,
            LineBreakMode = LineBreakMode.KnuthPlass,
        };
        ParagraphLayout l = p.Shape(ParaKit.Shared).Layout(width);
        var lines = new List<string>();
        for (int i = 0; i < l.Lines.Count; i++)
        {
            // A soft hyphen the line did not end at is not drawn; it stays in the text slice.
            lines.Add(ParaKit.LineText(l, i).Replace("\u00AD", "").TrimEnd());
            if (l.Lines[i].EndsWithHyphen)
            {
                lines[^1] += "~"; // the line ends in a hyphen the text does not have
            }
        }

        Assert.Equal(expected, string.Join('|', lines));
    }

    // ---- numbering ----

    [Theory]
    [InlineData(1, "a", "A")]
    [InlineData(26, "z", "Z")]
    [InlineData(27, "aa", "AA")]
    [InlineData(28, "bb", "BB")]
    [InlineData(52, "zz", "ZZ")]
    [InlineData(53, "aaa", "AAA")]
    public void LettersRepeatAfterZAsPageLabelsDo(long n, string lower, string upper)
    {
        // ISO 32000-2 12.4.2, Table 159.
        Assert.Equal(lower, Numbering.Format(n, NumberingStyle.LowerLetters));
        Assert.Equal(upper, Numbering.Format(n, NumberingStyle.UpperLetters));
    }

    // ---- table of contents ----

    private static Heading H(string text) => new() { Level = 1, Child = new Text { Content = text, Size = 12 } };

    [Fact]
    public void HeadingsInTableCellsAndRepeatedHeaderRowsAreNotListed()
    {
        var table = new Table();
        table.Columns.Add(TableColumn.Relative(1));
        var header = new TableRow();
        header.Cells.Add(new TableCell(H("In header row")));
        table.HeaderRows.Add(header);
        var row = new TableRow();
        row.Cells.Add(new TableCell(H("In cell")));
        table.Rows.Add(row);

        LayoutDocument doc = Support.Single(new Column { Items = { H("In body"), table } });
        List<Placed> pages = Support.Pages(doc, out _);
        var state = new TocState();
        state.Collect(pages[0], 0, "1", false);
        Assert.Equal(["In body"], state.Output.Select(static i => i.Title));
    }

    // ---- structure language ----

    private static List<SNode> Tree(LayoutDocument layout)
    {
        byte[] pdf = Support.Save(layout);
        using PdfDocument doc = PdfDocument.Open(pdf);
        return [.. TagSupport.ReadTree(doc).Descendants()];
    }

    [Fact]
    public void AFigureTakesTheLanguageOfTheContentItDescribes()
    {
        LayoutDocument layout = LayoutDocument.Compose(doc =>
        {
            doc.Title("t").Language("en");
            doc.Page(page => page.Content().AltText("une image").Language("fr").Text("Bonjour"));
        });
        SNode figure = Tree(layout).First(static n => n.Type == "Figure");
        Assert.Equal("une image", figure.Alt);
        Assert.Equal("fr", figure.Lang);
    }

    [Fact]
    public void AHeadingTakesTheLanguageSetInsideIt()
    {
        LayoutDocument layout = LayoutDocument.Compose(doc =>
        {
            doc.Title("t").Language("en");
            doc.Page(page => page.Content().Heading(1).Language("fr").Text("Bonjour"));
        });
        SNode h = Tree(layout).First(static n => n.Type == "H1");
        Assert.Equal("fr", h.Lang);
    }

    // ---- text details ----

    [Fact]
    public void ASpaceBeforeAPageNumberHasTheWidthOfTheTextsOwnSpace()
    {
        LayoutDocument layout = LayoutDocument.Compose(doc =>
        {
            doc.Page(page =>
            {
                page.Size(200, 100);
                page.Margin(0);
                page.Content().Text(t =>
                {
                    t.FontFamily("Liberation Mono").FontSize(10);
                    t.Span("A ");
                    t.CurrentPageNumber();
                });
            });
        });
        StyleSupport.Capture cap = StyleSupport.Interpret(StyleSupport.Save(layout));
        StyleSupport.Run a = StyleSupport.Find(cap, "A")[0];
        StyleSupport.Run number = StyleSupport.Find(cap, "1")[0];

        // A is 6 pt wide and so is the space (Liberation Mono advances 0.6 em).
        Assert.Equal(a.X + 12, number.X, 2);
    }

    [Fact]
    public void AFixedLineHeightKeepsTheLineBoxWhenASuperscriptIsInTheLine()
    {
        LayoutDocument layout = LayoutDocument.Compose(doc =>
        {
            doc.Page(page =>
            {
                page.Size(200, 200);
                page.Margin(0);
                page.Content().Column(c =>
                {
                    c.Item().Text(t =>
                    {
                        t.FontFamily("Liberation Mono").FontSize(10).LineHeight(1);
                        t.Span("a");
                        t.Span("b").Superscript();
                    });
                    c.Item().Text("Z").FontFamily("Liberation Mono").FontSize(10).LineHeight(1);
                });
            });
        });
        StyleSupport.Capture cap = StyleSupport.Interpret(StyleSupport.Save(layout));
        StyleSupport.Run first = StyleSupport.Find(cap, "a")[0];
        StyleSupport.Run z = StyleSupport.Find(cap, "Z")[0];
        Assert.Equal(10, Math.Abs(first.Y - z.Y), 2);
    }

    [Fact]
    public void ADefaultFamilyListNamesFallbacksAsOnATextDoes()
    {
        string Font(Action<PageComposer> style, Action<Slot> content)
        {
            LayoutDocument layout = LayoutDocument.Compose(doc =>
            {
                doc.Fonts.Add(File.ReadAllBytes(ParaKit.Font("NotoSansDevanagari-Subset-Regular.ttf")), "Noto Sans Devanagari");
                doc.Page(page =>
                {
                    page.Size(200, 100);
                    style(page);
                    content(page.Content());
                });
            });
            StyleSupport.Capture cap = StyleSupport.Interpret(StyleSupport.Save(layout));
            return StyleSupport.Find(cap, "ab")[0].Font;
        }

        string onText = Font(_ => { }, s => s.Text("ab").FontFamily("Noto Sans Devanagari", "Liberation Mono"));
        string onPage = Font(p => p.DefaultTextStyle(d => d.FontFamily("Noto Sans Devanagari", "Liberation Mono")), s => s.Text("ab"));
        Assert.Contains("LiberationMono", onText, StringComparison.Ordinal);
        Assert.Equal(onText, onPage);
    }
}
