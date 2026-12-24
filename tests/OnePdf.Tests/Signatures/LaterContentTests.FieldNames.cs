namespace OnePdf.Tests.Signatures;

/// <summary>Every name the field tree gives a field (ISO 32000-2 12.7.4.2), and widgets without a name that hold a value.</summary>
public partial class LaterContentTests
{
    // "a" and the group "grp" with "grp.b".
    private static byte[] WithGroup() => Signed(0,
        (3, Page("4 0 R 9 0 R 11 0 R")), (5, Form("4 0 R 9 0 R 8 0 R")),
        (8, "<< /T (grp) /Kids [11 0 R] >>"), (9, Named("a", "/V (1)")), (11, Named("b", "/Parent 8 0 R /V (2)")));

    private static string Nameless(string extra) => $"<< /Type /Annot /Subtype /Widget /P 3 0 R /Rect [0 0 0 0] /F 4 {extra} >>";

    [Theory]
    [InlineData("a", "/Parent 8 0 R", "Refused")] // the group does not list it
    [InlineData("new", "/Parent 8 0 R", "Accepted")]
    public void AnEntryOfTheFieldListIsNamedFromTheTopToo(string name, string extra, string expected) =>
        Expect(Enum.Parse<Verdict>(expected), Adding(WithGroup(), (40, Hidden(name, extra))));

    [Fact]
    public void ANamelessEntryPassesTheNameOnToItsKids()
    {
        Expect(Verdict.Refused, Adding(WithGroup(), (40, "<< /Parent 8 0 R /Kids [41 0 R] >>"), (41, Hidden("a", "/Parent 40 0 R"))));
        Expect(Verdict.Refused, Adding(WithGroup(), (40, "<< /Kids [41 0 R] >>"), (41, Hidden("a", "/Parent 40 0 R"))));
    }

    [Fact]
    public void ANodeReachedByTwoPathsHasBothNames()
    {
        // "c" below a new node that is an entry of the list and names "grp" as its parent: "x.c" and "grp.x.c".
        byte[] file = Adding(WithGroup(), (40, "<< /T (grp) /Kids [41 0 R] >>"), (41, "<< /T (b) /FT /Tx /Parent 40 0 R >>"));
        Expect(Verdict.Refused, file);
    }

    [Theory]
    [InlineData("/Parent 9 0 R /V (999)", false, "Refused")] // by /Parent alone
    [InlineData("/Parent 9 0 R /V (999)", true, "Refused")] // listed by the field too
    [InlineData("/Parent 9 0 R /V ()", true, "Refused")]
    [InlineData("/Parent 11 0 R /V (999)", false, "Refused")]
    [InlineData("/Parent 8 0 R /V (999)", false, "Refused")] // a group
    [InlineData("/Parent 9 0 R", false, "Accepted")]
    public void AnAddedWidgetMayNotBringAValueToAField(string extra, bool listed, string expected)
    {
        (int Number, string Body)[] more = listed ? [(40, Nameless(extra)), (9, Named("a", "/V (1) /Kids [40 0 R]"))] : [(40, Nameless(extra))];
        byte[] file = Update(WithGroup(), [(3, Page("4 0 R 9 0 R 11 0 R 40 0 R")), .. more]);
        PdfSignatureVerification v = SignedPdf.VerifyOne(file, new PdfSignatureVerifyOptions
        {
            TrustAnchors = Pki.Trusting().TrustAnchors,
            AllowUncheckedVisibleContent = true,
        });
        if (expected == "Refused")
        {
            Assert.False(v.IsValid, Dump(v));
            Assert.True(listed || v.Changes.Any(static c => c.Description.Contains("holds of its own", StringComparison.Ordinal)), Dump(v));
        }
        else
        {
            Assert.DoesNotContain(v.Changes, static c => c.Description.Contains("holds of its own", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void AValueGivenToAnAddedWidgetByALaterUpdateCounts()
    {
        byte[] added = Update(WithGroup(), (3, Page("4 0 R 9 0 R 11 0 R 40 0 R")), (40, Nameless("/Parent 9 0 R")));
        Expect(Verdict.Refused, Update(added, (40, Nameless("/Parent 9 0 R /V (999)"))));

        byte[] apart = Update(WithGroup(), (3, Page("4 0 R 9 0 R 11 0 R 40 0 R")), (40, Nameless("/V (999)")));
        Expect(Verdict.Refused, Update(apart, (40, Nameless("/V (999) /Parent 9 0 R"))));
    }

    // Object 30 is in the signed file as something that is no field; 31 is a widget of "a" without a value of its own.
    private static byte[] WithSpare() => Signed(0,
        (3, Page("4 0 R 9 0 R 11 0 R 31 0 R")), (5, Form("4 0 R 9 0 R 8 0 R")),
        (8, "<< /T (grp) /Kids [11 0 R] >>"), (9, Named("a", "/V (1) /Kids [31 0 R]")), (11, Named("b", "/Parent 8 0 R /V (2)")),
        (30, "<< /Kind /Spare >>"), (31, Nameless("/Parent 9 0 R")));

    private static void ExpectOwnValueRefused(byte[] file)
    {
        PdfSignatureVerification v = SignedPdf.VerifyOne(file, new PdfSignatureVerifyOptions
        {
            TrustAnchors = Pki.Trusting().TrustAnchors,
            AllowUncheckedVisibleContent = true,
        });
        Assert.False(v.IsValid, Dump(v));
    }

    [Theory]
    [InlineData("/V (999)", "", "Refused")]
    [InlineData("", "", "Refused")] // taken away
    [InlineData("/V 30 0 R", "(999)", "Refused")] // through an object of its own
    [InlineData("/V 30 0 R", "(1)", "Accepted")] // the same value
    [InlineData("/V (1)", "", "Accepted")] // written again
    public void AValueThatAWidgetWithoutANameAlreadyHadMayNotChange(string value, string own, string expected)
    {
        byte[] signed = Signed(0, (3, Page("4 0 R 9 0 R 31 0 R")), (5, Form("4 0 R 9 0 R")),
            (9, Named("a", "/V (1) /Kids [31 0 R]")), (31, Nameless("/Parent 9 0 R /V (1)")));
        byte[] file = Update(signed, [(31, Nameless("/Parent 9 0 R " + value)), .. own.Length > 0 ? new[] { (30, own) } : []]);
        if (expected == "Refused")
        {
            ExpectOwnValueRefused(file);
        }
        else
        {
            PdfSignatureVerification v = SignedPdf.VerifyOne(file, Pki.Trusting());
            Assert.DoesNotContain(v.Changes, static c => c.Description.Contains("holds of its own", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData(30)] // an object that was something else
    [InlineData(31)] // the widget that was there
    [InlineData(11)] // another field
    public void ANumberWrittenOverCountsAsNew(int number) => ExpectOwnValueRefused(Update(WithSpare(),
        (3, Page("4 0 R 9 0 R 11 0 R 31 0 R 30 0 R")), (number, Nameless("/Parent 9 0 R /V (999)"))));

    [Fact]
    public void AFreedNumberUsedAgainCountsAsNew()
    {
        byte[] file = WithSpare();
        long at = file.Length + 1;
        byte[] freed = [.. file, .. System.Text.Encoding.Latin1.GetBytes(
            $"\nxref\n30 1\n0000000000 00001 f \ntrailer\n<< /Size 100 /Root 1 0 R /Prev {SignedPdf.LastStartXref(file)} >>\nstartxref\n{at}\n%%EOF\n")];
        ExpectOwnValueRefused(Update(freed, (3, Page("4 0 R 9 0 R 11 0 R 31 0 R 30 0 R")), (30, Nameless("/Parent 9 0 R /V (999)"))));
    }

    [Theory]
    [InlineData(30)]
    [InlineData(31)]
    [InlineData(11)]
    public void AnEntryUnderAWrittenOverNumberTakesTheNameAsANewOneDoes(int number) => Expect(Verdict.Refused, Update(WithSpare(),
        (3, Page("4 0 R 9 0 R 11 0 R 31 0 R")), (5, Form($"4 0 R 9 0 R 8 0 R {number} 0 R")), (number, Hidden("a", "/V (999)"))));

    [Fact]
    public void ManyEntriesAndLoopsAreFollowedInLinearTime()
    {
        var more = new List<(int Number, string Body)>();
        for (int i = 0; i < 3000; i++)
        {
            more.Add((100 + i, $"<< /T (n{i}) /Parent 8 0 R >>"));
        }

        // A chain of parents that loops, its members entries of the list as well.
        more.Add((40, "<< /T (x) /Parent 41 0 R /Kids [41 0 R] >>"));
        more.Add((41, "<< /T (y) /Parent 40 0 R /Kids [40 0 R] >>"));
        string listed = string.Concat(more.Select(static m => $" {m.Number} 0 R"));
        byte[] file = Update(WithGroup(), [(5, Form("4 0 R 9 0 R 8 0 R" + listed)), .. more]);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.False(SignedPdf.VerifyOne(file, Pki.Trusting()).IsValid);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), clock.Elapsed.ToString());
    }

    private const string Sig = "/Type /Annot /Subtype /Widget /FT /Sig /T (Late) /Rect [0 0 0 0] /P 3 0 R /F 132";

    // Object 40 is added to the form and the page, and 41 and 42 are what it has below it.
    private static byte[] AddingTree(string top, params (int Number, string Body)[] below) => Update(WithGroup(),
        [(3, Page("4 0 R 9 0 R 11 0 R 40 0 R")), (5, Form("4 0 R 9 0 R 8 0 R 40 0 R")), (40, top), .. below]);

    [Theory]
    [InlineData($"<< {Sig} /Kids [41 0 R] >>", "<< /Parent 40 0 R /FT /Tx /T (amount) /V (900) >>", "Unchecked")]
    [InlineData($"<< {Sig} /Kids [41 0 R] >>", "<< /Parent 40 0 R /FT /Tx /V (900) >>", "Unchecked")]
    [InlineData($"<< {Sig} /Kids [41 0 R] >>", "<< /Parent 40 0 R /FT /Tx /T (amount) /DV (900) >>", "Unchecked")]
    [InlineData($"<< {Sig} /Kids [41 0 R] >>", "<< /Parent 40 0 R /T (more) /Kids [42 0 R] >>", "Unchecked")]
    [InlineData("<< /FT /Tx /T (New) /Kids [41 0 R] >>", "<< /Parent 40 0 R /T (amount) /V (900) >>", "Unchecked")]
    [InlineData("<< /T (New) /Kids [41 0 R] >>", "<< /Parent 40 0 R /FT /Tx /T (amount) /V (900) >>", "Unchecked")]
    [InlineData("<< /FT /Tx /T (New) /V (900) /Kids [41 0 R] >>", $"<< /Parent 40 0 R {Sig} >>", "Unchecked")]
    [InlineData("<< /T (New) /Kids [41 0 R] >>", $"<< /Parent 40 0 R {Sig} >>", "Accepted")] // a signature field in a new group
    [InlineData($"<< {Sig} /Kids [41 0 R] >>", "<< /Parent 40 0 R /Type /Annot /Subtype /Widget /Rect [0 0 0 0] /P 3 0 R /F 132 /MK << >> >>", "Accepted")]
    public void AValueBelowAnAddedFieldCounts(string top, string below, string expected) => Expect(Enum.Parse<Verdict>(expected),
        AddingTree(top, [(41, below), .. OnlyIfNamed(below, (42, "<< /Parent 41 0 R /FT /Tx /V (900) >>"))]));

    [Fact]
    public void ManyAddedFieldsOverOneTreeAreFollowedOnce()
    {
        var more = new List<(int Number, string Body)>();
        string kids = string.Concat(Enumerable.Range(0, 600).Select(static i => $" {3000 + i} 0 R"));
        more.AddRange(Enumerable.Range(0, 600).Select(static i => (3000 + i, $"<< /T (k{i}) /Kids [3000 0 R] >>")));
        more.AddRange(Enumerable.Range(0, 600).Select(i => (100 + i, $"<< /T (n{i}) /Kids [{kids}] >>")));
        string listed = string.Concat(Enumerable.Range(0, 600).Select(static i => $" {100 + i} 0 R"));
        byte[] file = Update(WithGroup(), [(5, Form("4 0 R 9 0 R 8 0 R" + listed)), .. more]);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        SignedPdf.VerifyOne(file, Pki.Trusting());
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), clock.Elapsed.ToString());
    }
}
