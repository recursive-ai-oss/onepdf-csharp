using System.Diagnostics;

namespace OnePdf.Tests.Signatures;

/// <summary>
/// Where something changed after signing, the objects the check relies on must be readable as written. An update that brings
/// a new object into use relies on every signed object, because any of them could be what refers to it.
/// </summary>
public partial class LaterContentTests
{
    // A catalog that holds the object as validation data: an added object has to be accounted for by something.
    private static (int, string) Holding(int number) => (1, $"<< /Type /Catalog /Pages 2 0 R /AcroForm 5 0 R /DSS {number} 0 R >>");

    private static void ExpectUnknownOrNot(bool unknown, byte[] file)
    {
        foreach (bool option in new[] { false, true })
        {
            PdfSignatureVerification v = SignedPdf.VerifyOne(file, new PdfSignatureVerifyOptions { TrustAnchors = Pki.Trusting().TrustAnchors, AllowUncheckedVisibleContent = option });
            Assert.True(v.IsValid != unknown, Dump(v));
            Assert.True((v.Coverage == PdfSignatureCoverage.Unknown) == unknown, Dump(v));
        }
    }

    // An object of the signed revision that nothing leads to, and an update that only adds an object.
    [Theory]
    [InlineData("<< /A [1 0 R (x\\) 90 0 R)] /B <41 42> /C%note\n-1.5 >>", false)]
    [InlineData("<< /A 90%note\n0%note\nR >>", false)]
    [InlineData("<< /A 090 00 R >>", false)]
    [InlineData("<< /Q x /Parent 90 0 R >>", true)] // a word where nothing belongs
    [InlineData("[90.0 0 R]", true)]
    [InlineData("[+90 0 R]", true)]
    [InlineData("[90 -0 R]", true)]
    [InlineData("[90 65536 R]", true)]
    [InlineData("[4294967386 0 R]", true)]
    [InlineData("[000000000000000000000000000000090 0 R]", true)]
    [InlineData("[90\v0 R]", true)]
    [InlineData("<< /A 1 >> /B 90 0 R", true)]
    [InlineData("<< /A 1 >> >>", true)]
    [InlineData("<< /A [1 >>", true)]
    [InlineData("<< /A { /B 1 } >>", true)]
    [InlineData("<< /A >> >>", true)]
    [InlineData("<< /A 1 2 >>", true)]
    [InlineData("<< /A /B#0 >>", true)]
    [InlineData("<< /A /B#00 >>", true)]
    [InlineData("<< /A (open >>", true)]
    [InlineData("<< /A <4G> >>", true)]
    [InlineData("<< /A null /A 2 >>", true)]
    [InlineData("<< /A 1 /B 2 /A  1 >>", false)] // a key twice, written the same both times
    [InlineData("<< /A << /B [1 0 R] >> /A << /B [1 0 R] >> >>", false)]
    [InlineData("<< /A [1 2] /A [12] >>", true)]
    [InlineData("<< /A 1 /A 1.0 >>", true)]
    [InlineData("<< /A 1 /#41 1 >>", true)]
    [InlineData("<< /A Null >>", true)]
    [InlineData("<< /A 1 %\f/B 90 0 R\n>>", true)]
    [InlineData("<< /A 1 >>\nendobj\n91 0 obj\n<< >>", false)] // two sound objects, the second one unlisted
    [InlineData("<< /A 1 >>\n91 0 obj\n<< >>", true)] // no endobj between them
    [InlineData("91 0 R", true)]
    [InlineData("", true)]
    [InlineData("<< /Length 3 >>\nstream\nabc\nendstream", false)]
    [InlineData("<< /Length 1 >>\nstream\nabc\nendstream", true)]
    [InlineData("<< /Length 3 >>\nstream\nabc\nendstream\n90 0 R", true)]
    public void ASignedObjectThatNeedsRepair(string body, bool unknown)
    {
        byte[] file = Signed(0, (20, body));
        ExpectUnknownOrNot(unknown, Update(file, Holding(95), (95, "<< >>"))); // a number that no body refers to
    }

    // An update supplies an object that a signed object already referred to, so that object now reads differently.
    [Theory]
    [InlineData("<< /Held 90 0 R >>", true)]
    [InlineData("[1 0 R [90 7 R]]", true)] // under any generation, however deep
    [InlineData("<< /Held 91 0 R >>", false)]
    public void ASignedReferenceToAnObjectAddedLater(string body, bool unknown)
    {
        byte[] file = Signed(0, (20, body));
        ExpectUnknownOrNot(unknown, Update(file, Holding(90), (90, "<< >>")));
    }

    // A field whose parent the signed file does not hold: the update supplies it, with entries that count for the field.
    [Theory]
    [InlineData("/Ff 1")]
    [InlineData("/Q 2")]
    public void ASignedParentThatIsAddedLater(string entry)
    {
        byte[] file = Signed(0, (3, Page("4 0 R 9 0 R")), (5, Form("4 0 R 9 0 R")), (9, Text("total", "/V (100) /Parent 90 0 R")));
        ExpectUnknownOrNot(false, file);

        // The field names another parent than when it was signed, so its definition changed, as if it had been rewritten.
        byte[] updated = Update(file, (90, $"<< /Kids [9 0 R] {entry} >>"));
        PdfSignatureVerification v = SignedPdf.VerifyOne(updated, Pki.Trusting());
        Assert.True(v.Coverage == PdfSignatureCoverage.EarlierRevisionDisallowedChanges, Dump(v));
        Assert.Contains(v.Changes, static c => c.ObjectNumber == 9 && !c.Allowed);
        Assert.DoesNotContain(v.Changes, static c => c.Description.Contains("nothing refers", StringComparison.Ordinal));
    }

    private static int Sized(int levels) => Math.Max(100, 200 + levels);

    private static byte[] Update(byte[] file, int size, params (int Number, string Body)[] objects) =>
        SignedPdf.Append(file, objects.ToDictionary(static o => o.Number, static o => o.Body), size);

    // A widget with so many dictionaries from itself to the top of its hierarchy: field 200 is the top one.
    private static byte[] SignedChain(int levels, string leaf = "/T (total)", string top = "")
    {
        var objects = new List<(int, string)> { (3, Page("4 0 R 9 0 R")), (5, Form("4 0 R 200 0 R")), (9, Child(leaf, parent: 198 + levels)) };
        for (int i = 0; i < levels - 1; i++)
        {
            string parent = i == 0 ? string.Empty : $"/Parent {199 + i} 0 R";
            int kid = i == levels - 2 ? 9 : 201 + i;
            objects.Add((200 + i, $"<< /T (l{i}) {(i == 0 ? $"/FT /Tx {top}" : string.Empty)} {parent} /Kids [{kid} 0 R] >>"));
        }

        return Signed(0, [.. objects]);
    }

    // What holds for a field is read all the way to the top, however far that is.
    [Theory]
    [InlineData(31)]
    [InlineData(32)]
    [InlineData(33)]
    [InlineData(34)]
    [InlineData(1000)]
    public void ADictionaryFarUpThatNeedsRepairIsSeen(int levels)
    {
        byte[] sound = SignedChain(levels);
        ExpectUnknownOrNot(false, Update(sound, Sized(levels), Holding(95), (95, "<< >>")));

        // The update changes the widget at the bottom; what is wrong lies at the very top.
        byte[] broken = SignedChain(levels, top: "/Q x");
        byte[] file = Update(broken, Sized(levels), (9, Child("/T (total) /V (999)", parent: 198 + levels)));
        ExpectNeverValid(file);
        Assert.Contains(SignedPdf.VerifyOne(file, Pki.Trusting()).Warnings, static w => w.Contains("(object 200;", StringComparison.Ordinal));
    }

    [Fact]
    public void ALoopThroughParentsIsReadOnceAndAllOfIt()
    {
        byte[] broken = SignedChain(3, top: "/Parent 201 0 R /Q x");
        byte[] file = Update(broken, Sized(3), (9, Child("/T (total) /V (999)", parent: 201)));
        ExpectNeverValid(file);
        Assert.Contains(SignedPdf.VerifyOne(file, Pki.Trusting()).Warnings, static w => w.Contains("(object 200;", StringComparison.Ordinal));
    }

    // Where a field lies too deep to be judged, the answer is never that the change is in order.
    [Theory]
    [InlineData(31)]
    [InlineData(32)]
    [InlineData(33)]
    [InlineData(1000)]
    public void AValueSetHighAboveAReadOnlyFieldIsNeverAccepted(int levels) =>
        ExpectNeverValid(Update(SignedChain(levels, "/T (total) /Ff 1"), Sized(levels), (200, "<< /T (l0) /FT /Tx /Kids [201 0 R] /V (999) >>")));

    [Theory]
    [InlineData(31)]
    [InlineData(32)]
    [InlineData(33)]
    [InlineData(1000)]
    public void AFillOfAFieldThatIsReadOnlyFarAboveIsNeverAccepted(int levels) =>
        ExpectNeverValid(Update(SignedChain(levels, top: "/Ff 1"), Sized(levels), (9, Child("/T (total) /V (999)", parent: 198 + levels))));

    private static void ExpectNeverValid(byte[] file)
    {
        foreach (bool option in new[] { false, true })
        {
            PdfSignatureVerification v = SignedPdf.VerifyOne(file, new PdfSignatureVerifyOptions { TrustAnchors = Pki.Trusting().TrustAnchors, AllowUncheckedVisibleContent = option });
            Assert.False(v.IsValid, Dump(v));
        }
    }

    // With no new object, only what the comparison reads for the change counts.
    [Fact]
    public void AnObjectNoJudgementReadsDoesNotCountForAFill()
    {
        byte[] file = Signed(0, (3, Page("4 0 R 9 0 R")), (5, Form("4 0 R 8 0 R")), (8, Parent("9 0 R")), (9, Child()), (20, "<< /Q x >>"));
        ExpectUnknownOrNot(false, Update(file, (8, Parent("9 0 R", "/V (999)"))));
    }

    [Theory]
    [InlineData("parent")]
    [InlineData("kid")]
    [InlineData("held")]
    [InlineData("update")]
    public void TheFieldsOfAChangedValueAreReadAsWritten(string broken)
    {
        string parent = Parent("9 0 R", "/Ff 30 0 R") + (broken == "parent" ? " ]" : string.Empty);
        string kid = Child() + (broken == "kid" ? " ]" : string.Empty);
        byte[] file = Signed(0, (3, Page("4 0 R 9 0 R")), (5, Form("4 0 R 8 0 R")), (8, parent), (9, kid),
            (30, broken == "held" ? "0 x" : "0"));
        string filled = Parent("9 0 R", "/Ff 30 0 R /V (999)") + (broken == "update" ? " ]" : string.Empty);
        ExpectUnknownOrNot(true, Update(file, (8, filled)));
    }

    // The update writes the value in place of the reference, so only the signed revision still names what held it.
    [Theory]
    [InlineData("() (1)")]
    [InlineData("{ null")]
    [InlineData("null x")]
    public void WhatHeldAValueWhenSignedIsReadAsWritten(string held)
    {
        byte[] file = Signed(0, (3, Page("4 0 R 9 0 R")), (5, Form("4 0 R 9 0 R")), (9, Text("total", "/V 30 0 R")), (30, held));
        ExpectUnknownOrNot(true, Update(file, (9, Text("total", "/V (999)"))));
    }

    // An entry of the form that counts for every field is judged by every field and what it draws, changed or not.
    [Theory]
    [InlineData(3, false)]
    [InlineData(1, true)]
    public void AChangeOfTheFormsResourcesReliesOnEveryField(int length, bool unknown)
    {
        string appearance = $"<< /Type /XObject /Subtype /Form /BBox [0 0 90 20] /Length {length} >>\nstream\nq Q\nendstream";
        byte[] file = Signed(0, (3, Page("4 0 R 9 0 R")), (5, Form("4 0 R 9 0 R")),
            (9, Text("total", "/V (100) /AP << /N 10 0 R >>")), (10, appearance));
        string grown = Form("4 0 R 9 0 R").Replace("/DR << ", "/DR << /Pattern << >> ", StringComparison.Ordinal);
        ExpectUnknownOrNot(unknown, Update(file, (5, grown)));
    }

    // Once a value changed, every field must have entries of their types, whatever its name.
    [Theory]
    [InlineData("/T /other", true)]
    [InlineData("/T (other) /FT (Tx)", true)]
    [InlineData("/T (other) /Ff 4096.0", true)]
    [InlineData("/T (other) /MaxLen (3)", true)]
    [InlineData("/T (other) /Q /Left", true)]
    [InlineData("/T (other) /Kids 5", true)]
    [InlineData("/T (other) /Kids [5]", true)]
    [InlineData("/T (other) /Parent 5", true)]
    [InlineData("/T (other) /AP 5", true)]
    [InlineData("/T (other) /DA /Helv", true)]
    [InlineData("/T (other) /Ff 4096", false)]
    [InlineData("/T null /Q 90 0 R", false)] // null and a missing object are no entry
    public void EveryFieldMustHaveEntriesOfTheirTypes(string entries, bool unknown)
    {
        byte[] file = Signed(0, (3, Page("4 0 R 9 0 R 10 0 R")), (5, Form("4 0 R 9 0 R 10 0 R")), (9, Text("total", string.Empty)),
            (10, $"<< /Type /Annot /Subtype /Widget /Rect [0 0 0 0] /P 3 0 R {(entries.Contains("/FT", StringComparison.Ordinal) ? string.Empty : "/FT /Tx ")}{entries} >>"));
        ExpectUnknownOrNot(false, file);
        byte[] filled = Update(file, (9, Text("total", "/V (999)")));
        if (unknown)
        {
            ExpectUnknownWithTheOption(filled);
        }
        else
        {
            ExpectUnknownOrNot(false, filled);
        }
    }

    // Never valid; a finding that says more may stand beside it, so the coverage is unknown where the option accepts that one.
    private static void ExpectUnknownWithTheOption(byte[] file)
    {
        Assert.False(SignedPdf.VerifyOne(file, Pki.Trusting()).IsValid);
        PdfSignatureVerification v = SignedPdf.VerifyOne(file, new PdfSignatureVerifyOptions { TrustAnchors = Pki.Trusting().TrustAnchors, AllowUncheckedVisibleContent = true });
        Assert.True(!v.IsValid && v.Coverage == PdfSignatureCoverage.Unknown, Dump(v));
    }

    // The first entry of a repeated key is gone through once, however long it is and however often the key comes again.
    [Theory]
    [InlineData(" /K 1", false)]
    [InlineData(" /K 2", true)]
    public void AKeyRepeatedAfterALongEntryIsCheckedQuickly(string last, bool unknown)
    {
        string body = "<< /K" + new string(' ', 200_000) + "1" + string.Concat(Enumerable.Repeat(" /K 1", 20_000)) + last + " >>";
        byte[] file = Update(Signed(0, (20, "<< >>")), Holding(90), (90, body));
        var clock = Stopwatch.StartNew();
        ExpectUnknownOrNot(unknown, file);
        Assert.True(clock.Elapsed < LockLimit, $"took {clock.Elapsed}");
    }

    [Fact]
    public void ASignatureWithNothingAfterItIsNotAffected() => ExpectUnknownOrNot(false, Signed(0, (20, "<< /Q x >>")));
}
