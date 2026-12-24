using System.Text;

namespace OnePdf.Tests.Signatures;

/// <summary>
/// What follows the signed bytes must read one way only: readers repair and search damaged or unusual files differently, so
/// anything that cannot be accounted for leaves the signature not valid, with a warning that says why.
/// </summary>
public class AppendedBytesTests
{
    private const string NewContent = "4 0 obj\n<< /Length 9 >>\nstream\n0 0 m h S\nendstream\nendobj\n";

    private static byte[] Signed(int level = 0) => ChangeCases.Get("ok-dss").Build(level).Signed;

    private static byte[] Raw(byte[] file, string text) => [.. file, .. Encoding.Latin1.GetBytes(text)];

    // One update written by hand: the objects, a table listing the first 'listed' of them, and whatever the case adds.
    private static byte[] Update(byte[] file, (int Number, string Text)[] objects, int? listed = null, int size = 100, string trailer = "",
        string beforeStartXref = "", string beforeEnd = "", int skip = 0)
    {
        var sb = new StringBuilder("\n");
        var offsets = new List<(int, long, int)>();
        foreach ((int number, string text) in objects)
        {
            offsets.Add((number, file.Length + sb.Length, int.Parse(text.Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture)));
            sb.Append(text);
        }

        long xref = file.Length + sb.Length;
        sb.Append("xref\n0 1\n0000000000 65535 f \n");
        foreach ((int number, long offset, int generation) in offsets.Skip(skip).Take(listed ?? offsets.Count))
        {
            sb.Append(number).Append(" 1\n").Append($"{offset:D10} {generation:D5} n \n");
        }

        sb.Append($"trailer\n<< /Size {size} /Root 1 0 R /Prev {SignedPdf.LastStartXref(file)}{trailer} >>\n{beforeStartXref}startxref\n{xref}\n{beforeEnd}%%EOF\n");
        return Raw(file, sb.ToString());
    }

    private static (int, string) Note(string body = "<< /Note (x) >>") => (50, $"50 0 obj\n{body}\nendobj\n");

    // A catalog that holds object 'number' as validation data: an added object has to be accounted for by something.
    private static (int, string) Holding(int number = 50, string entry = "", int generation = 0) => (1,
        $"1 0 obj\n<< /Type /Catalog /Pages 2 0 R /AcroForm 5 0 R /DSS {(entry.Length > 0 ? entry : $"{number} {generation} R")} >>\nendobj\n");

    private static PdfSignatureVerification Refused(byte[] file, string why)
    {
        PdfSignatureVerification v = SignedPdf.VerifyOne(file);
        Assert.Equal(PdfSignatureCoverage.Unknown, v.Coverage);
        Assert.False(v.IsValid);
        Assert.True(v.Warnings.Any(w => w.Contains(why, StringComparison.Ordinal)), string.Join(" | ", v.Warnings));
        return v;
    }

    // Signed over one extra object, number 40.
    private static byte[] SignedWith(string body) => SignedPdf.SignWith(
        SignedPdf.BaseFile(new SignedPdf.Options { ExtraObjects = new Dictionary<int, string> { [40] = body } }, out _),
        TestPki.Shared.RsaSigner, new CmsSpec { Cades = false });

    private static (int, string) Object(int number, int generation, string body) => (number, $"{number} {generation} obj\n{body}\nendobj\n");

    private static void Accepted(byte[] file)
    {
        PdfSignatureVerification v = SignedPdf.VerifyOne(file);
        Assert.True(v.IsValid, $"{v.Coverage} | {string.Join(" | ", v.Warnings)} | {string.Join(" | ", v.Changes)}");
    }

    [Fact]
    public void ASignedObjectUnderAnotherGeneration()
    {
        byte[] signed = SignedWith("<< /Note (a) >>");
        Accepted(Update(signed, [Object(40, 0, "<< /Note (a) >>")]));
        Refused(Update(signed, [Object(40, 1, "<< /Note (a) >>")]), "another generation number than when it was signed");
    }

    [Theory]
    [InlineData("<< /Ref 40 0 R >>", "<< /Ref 40 1 R >>")]
    [InlineData("<< /A [[<< /Ref 1 0 R >>]] >>", "<< /A [[<< /Ref 1 1 R >>]] >>")]
    [InlineData("<< /Ref 77 3 R >>", "<< /Ref 50 1 R >>")]
    public void AReferenceThatNamesAnotherGeneration(string accepted, string refused)
    {
        byte[] signed = SignedWith("<< /Note (a) >>");
        Accepted(Update(signed, [Holding(), Note(accepted)]));
        Refused(Update(signed, [Note(refused)]), "names another generation number");
    }

    [Fact]
    public void AReferenceInTheTrailerThatNamesAnotherGeneration()
    {
        byte[] signed = SignedWith("<< /Title (a) >>");
        Refused(Update(signed, [Note()], trailer: " /Info 40 1 R"), "names another generation number");
    }

    // Number 60 does not exist when signed. It may come into use unless the signed file could be read as meaning it.
    [Theory]
    [InlineData("<< /Later 61 0 R >>", 0, null)]
    [InlineData("<< /Later 61 0 R >>", 1, null)]
    [InlineData("<< /Later 60 0 R >>", 0, "refers to a number that was not in use")]
    [InlineData("<< /Later 60 1 R >>", 0, "under a generation number that readers may not match")]
    [InlineData("<< /Later 60 0 R >>", 1, "under a generation number that readers may not match")]
    [InlineData("<< /Later 60 1 R >>", 1, "under a generation number that readers may not match")]
    public void ANumberBroughtIntoUse(string signedBody, int generation, string? refused)
    {
        byte[] file = Update(SignedWith(signedBody), [Holding(60, generation: generation), Object(60, generation, "<< /Note (x) >>")]);
        if (refused is null)
        {
            Accepted(file);
        }
        else
        {
            Refused(file, refused);
        }
    }

    [Theory]
    [InlineData(100)]
    [InlineData(5000)]
    public void UnlistedObjectFollowedByPadding(int padding)
    {
        byte[] file = Update(Signed(1), [(7, NewContent.Replace("4 0 obj", "7 0 obj", StringComparison.Ordinal))], listed: 0,
            beforeEnd: "%" + new string('A', padding) + "\n");
        Refused(file, "was expected");
    }

    [Fact]
    public void UnlistedObject() => Refused(Update(Signed(), [(7, NewContent.Replace("4 0 obj", "7 0 obj", StringComparison.Ordinal))], listed: 0), "not listed");

    [Theory]
    [InlineData("<< /A 1 /A 2 >>")]
    [InlineData("<< /A 1 /A null >>")]
    [InlineData("<< /A 1 /#41 null >>")]
    [InlineData("[<< /In << /A null /A 1 >> >>]")]
    public void KeyWrittenTwice(string body) => Refused(Update(Signed(), [Note(body)]), "twice");

    [Theory]
    [InlineData("<< /Length 2 >>\nstream\nabc\nendstream", "expected")]
    [InlineData("<< >> junk", "expected")]
    [InlineData("<< /A 1.2.3 >>", "syntax")]
    [InlineData("<< /BBox [0 0 100-1000000 14] >>", "syntax")]
    [InlineData("<< /BBox [-1e20 0 1 1] >>", "syntax")]
    public void DamagedObject(string body, string why) => Refused(Update(Signed(), [Note(body)]), why);

    [Fact]
    public void ANumberIsAtMost32Bytes()
    {
        static string Padded(int length) => new string('0', length - 1) + "1";
        Accepted(Update(Signed(), [Holding(), Note($"<< /A {Padded(32)} >>")]));
        Refused(Update(Signed(), [Note($"<< /A {Padded(33)} >>")]), "longer than 32 bytes");
        Refused(Update(Signed(), [(50, $"{Padded(31)}50 0 obj\n<< >>\nendobj\n")]), "longer than 32 bytes");
        Refused(Update(Signed(), [Note()], trailer: $" /A {Padded(33)}"), "longer than 32 bytes");
    }

    // ISO 32000-2 7.5.7 and 7.5.8: object streams and cross-reference streams have generation 0.
    [Theory]
    [InlineData("ObjStm")]
    [InlineData("XRef")]
    public void AStreamOfTheFileStructureUnderAnotherGeneration(string type) =>
        Refused(Update(Signed(), [Object(60, 1, $"<< /Type /{type} /N 0 /First 0 /Length 0 >>\nstream\n\nendstream")]), "generation other than 0");

    [Fact]
    public void SizeBelowTheObjectNumbers() => Refused(Update(Signed(), [Note()], size: 8), "/Size");

    [Fact]
    public void TableThatReadersNumberInTwoWays()
    {
        byte[] file = Signed();
        string text = $"\nxref\n1 1\n0000000000 65535 f \ntrailer\n<< /Size 100 /Root 1 0 R /Prev {SignedPdf.LastStartXref(file)} >>\nstartxref\n{file.Length + 1}\n%%EOF\n";
        Refused(Raw(file, text), "two ways");
    }

    [Fact]
    public void HybridUpdate()
    {
        byte[] file = Signed();
        string table = "51 0 obj\n<< /Type /XRef /Size 100 /W [1 4 2] /Index [0 1] /Length 7 >>\nstream\n\0\0\0\0\0\0\0\nendstream\nendobj\n";
        Refused(Update(file, [(51, table), Note()], trailer: $" /XRefStm {file.Length + 1}"), "hybrid");
    }

    [Theory]
    [InlineData(" ", 5000, "padding")]
    [InlineData("\0", 1100, "padding")]
    public void PaddingAfterTheSignedFile(string unit, int count, string why) =>
        Refused(Raw(Signed(), string.Concat(Enumerable.Repeat(unit, count))), why);

    // The last 'startxref' keyword has to start within the last 1,024 bytes, with or without an update after the signed part.
    [Theory]
    [InlineData(' ', false)]
    [InlineData('\0', false)]
    [InlineData(' ', true)]
    [InlineData('\0', true)]
    public void PaddingAtTheEndUpToTheWindowReadersSearch(char unit, bool afterAnUpdate)
    {
        byte[] file = afterAnUpdate ? Update(Signed(), [Holding(), Note()]) : Signed();
        int tail = file.Length - file.AsSpan().LastIndexOf("startxref"u8);
        Accepted(Raw(file, new string(unit, 1024 - tail)));
        Refused(Raw(file, new string(unit, 1025 - tail)), "padding");
    }

    private const string Copied = "<< /Note (x) >>";

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void AnIdenticalSecondCopyOfAnObject(int listedCopy) =>
        Accepted(Update(Signed(), [Note(Copied), Note(Copied)], listed: 1, skip: listedCopy, trailer: " /Info 50 0 R"));

    [Theory]
    [InlineData(0, "<< /Note (y) >>", 1, "defined twice")]
    [InlineData(0, "<< /Note  (x) >>", 1, "defined twice")]
    [InlineData(1, Copied, 1, "defined twice")]
    [InlineData(0, Copied, 0, "not listed")]
    public void ASecondCopyThatReadersCouldTellApart(int generation, string body, int listed, string why) =>
        Refused(Update(Signed(), [Note(Copied), Object(50, generation, body)], listed: listed), why);

    [Theory]
    [InlineData("<< /A 1 /A 1 >>")]
    [InlineData("<< /A [1 0 R]\n/A  [1 0 R] >>")]
    [InlineData("<< /A null /B 2 /A null >>")]
    public void AnEntryWrittenTwiceWithTheSameBytes(string body) => Accepted(Update(Signed(), [Holding(), Note(body)]));

    [Theory]
    [InlineData("<< /A 1 /A 01 >>")]
    [InlineData("<< /A 1 /#41 1 >>")]
    [InlineData("<< /A (A) /A <41> >>")]
    [InlineData("<< /A [1 2] /A [1  2] >>")]
    public void AnEntryWrittenTwiceInDifferentBytes(string body) => Refused(Update(Signed(), [Note(body)]), "twice");

    // Signing software writes names with a raw byte such as 0xAE; in an object that is new that replaces no spelling.
    [Theory]
    [InlineData("<< /Prop_Build << /App << /Name /Signer#AE >> >> >>")]
    [InlineData("<< /Prop_Build << /App << /Name /Signer\u00a9 >> >> /Cl\u00e9 1 >>")]
    public void ANewObjectWithNamesOutsideAscii(string body)
    {
        byte[] file = Update(Signed(), [Holding(), Note(body)]);
        Accepted(file);
        Accepted(InObjectStream(Signed(), body, held: true));
    }

    [Fact]
    public void TwoKeysInANewObjectThatReadAlike() => Refused(Update(Signed(), [Note("<< /F#E9 1 /F#C3#A9 2 >>")]), "take for one");

    [Fact]
    public void AChangedObjectThatSpellsANameInOtherBytes()
    {
        byte[] signed = SignedWith("<< /Name /F#E9 >>");
        Accepted(Update(signed, [Object(40, 0, "<< /Name /F#E9 >>")]));
        Respelled(Update(signed, [Object(40, 0, "<< /Name /F#C3#A9 >>")]));
    }

    private static void Respelled(byte[] file)
    {
        PdfSignatureVerification v = SignedPdf.VerifyOne(file);
        Assert.False(v.IsValid);
        Assert.Contains(v.Changes, static c => c.ObjectNumber == 40 && !c.Allowed && c.Description.Contains("written differently", StringComparison.Ordinal));
    }

    private const string Written = "<< /A 1.5 /B [(x) 7 /N] /C << /D 1 0 R /E true >> /F <41> >>";

    // The same tokens, whatever the white space between them and the order of the keys.
    [Theory]
    [InlineData(Written)]
    [InlineData("<</A 1.5/B[(x)7/N]/C<</D 1 0 R/E true>>/F<41>>>")]
    [InlineData("<<\n/F <41>\n/C << /E true /D 1\n0\nR >> /B [ (x) 7 /N ] /A 1.5 >>")]
    public void AnObjectWrittenAsBefore(string again) => Accepted(Update(SignedWith(Written), [Object(40, 0, again)]));

    // The same value in other tokens is a change.
    [Theory]
    [InlineData("/A 1.5", "/A 1.50")]
    [InlineData("(x)", "<78>")]
    [InlineData("(x)", "(\\170)")]
    [InlineData(" 7 ", " +7 ")]
    [InlineData("/N]", "/#4E]")]
    [InlineData("/E true", "/#45 true")]
    [InlineData("1 0 R", "01 0 R")]
    [InlineData("<41>", "(A)")]
    [InlineData("/F <41>", "/F <41> /G null")]
    [InlineData("/E true", "/E true % a comment\n")]
    public void AnObjectWrittenDifferently(string from, string to) =>
        Respelled(Update(SignedWith(Written), [Object(40, 0, Written.Replace(from, to, StringComparison.Ordinal))]));

    [Fact]
    public void TheDocumentInformationMayBeWrittenDifferently()
    {
        byte[] file = Update(SignedPdf.BaseFile(new SignedPdf.Options(), out _), [Object(40, 0, "<< /Title (x) >>")], trailer: " /Info 40 0 R");
        byte[] signed = SignedPdf.SignWith(file, TestPki.Shared.RsaSigner, new CmsSpec { Cades = false });
        Accepted(Update(signed, [Object(40, 0, "<< /Title <78> >>")], trailer: " /Info 40 0 R"));
    }

    [Fact]
    public void AnObjectMovedIntoAnObjectStreamIsComparedByItsTokens()
    {
        byte[] signed = SignedPdf.SignWith(
            SignedPdf.BaseFile(new SignedPdf.Options { ExtraObjects = new Dictionary<int, string> { [51] = Written } }, out _),
            TestPki.Shared.RsaSigner, new CmsSpec { Cades = false });
        static bool Rewritten(PdfSignatureChange c) => c.ObjectNumber == 51 && c.Description.Contains("written differently", StringComparison.Ordinal);
        Assert.DoesNotContain(SignedPdf.VerifyOne(InObjectStream(signed, "<</F<41>/A 1.5/B[(x)7/N]/C<</D 1 0 R/E true>>>>")).Changes, Rewritten);
        Assert.Contains(SignedPdf.VerifyOne(InObjectStream(signed, Written.Replace("(x)", "<78>", StringComparison.Ordinal))).Changes, Rewritten);
    }

    // In an encrypted file strings are compared after decryption, so their spelling in the file says nothing.
    [Theory]
    [InlineData("<< /A (x) >>", "<< /A <78> >>", false, true)]
    [InlineData("<< /A (x) >>", "<< /A <78> >>", true, false)]
    [InlineData("<< /A 1 >>", "<< /A 01 >>", true, true)]
    public void StringsOfAnEncryptedFile(string before, string after, bool encrypted, bool differs) => Assert.Equal(
        differs,
        OnePdf.Internal.Spelling.Differs(
            OnePdf.Internal.Spelling.Read(Encoding.Latin1.GetBytes(before))!, OnePdf.Internal.Spelling.Read(Encoding.Latin1.GetBytes(after))!, encrypted));

    // A copy in an object stream is no second copy of a direct object, whichever of the two the table lists.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASecondCopyInAnObjectStream(bool directListed)
    {
        const string body = "<< /Note (x) >>";
        byte[] signed = Signed();
        const string header = "51 0 ";
        var sb = new StringBuilder("\n");
        long holder = signed.Length + sb.Length;
        sb.Append($"50 0 obj\n<< /Type /ObjStm /N 1 /First {header.Length} /Length {header.Length + body.Length} >>\nstream\n{header}{body}\nendstream\nendobj\n");
        long direct = signed.Length + sb.Length;
        sb.Append($"51 0 obj\n{body}\nendobj\n");
        long xref = signed.Length + sb.Length;
        var entries = new StringBuilder();
        foreach ((int type, long second) in new[] { (1, holder), directListed ? (1, direct) : (2, 50L), (1, xref) })
        {
            entries.Append((char)type);
            for (int shift = 24; shift >= 0; shift -= 8)
            {
                entries.Append((char)((second >> shift) & 255));
            }

            entries.Append('\0').Append('\0');
        }

        sb.Append($"52 0 obj\n<< /Type /XRef /W [1 4 2] /Index [50 3] /Size 100 /Root 1 0 R /Prev {SignedPdf.LastStartXref(signed)} /Length {entries.Length} >>\nstream\n{entries}\nendstream\nendobj\nstartxref\n{xref}\n%%EOF\n");
        byte[] file = Raw(signed, sb.ToString());
        PdfSignatureVerification v = SignedPdf.VerifyOne(file);
        Assert.False(v.IsValid);
        Assert.Equal(PdfSignatureCoverage.Unknown, v.Coverage);
    }

    [Fact]
    public void AnObjectInAnObjectStreamThatIsOnlyAReference() => Refused(InObjectStream(Signed(), "1 0 R"), "only a reference");

    // Object 51 holding the body, in an object stream (50) that a cross-reference stream (52) lists.
    private static byte[] InObjectStream(byte[] file, string body, bool held = false)
    {
        string header = "51 0 ";
        string data = header + body;
        var sb = new StringBuilder("\n");
        long holder = file.Length + sb.Length;
        sb.Append($"50 0 obj\n<< /Type /ObjStm /N 1 /First {header.Length} /Length {data.Length} >>\nstream\n{data}\nendstream\nendobj\n");
        long catalog = file.Length + sb.Length;
        if (held)
        {
            sb.Append(Holding(51).Item2);
        }

        long xref = file.Length + sb.Length;
        var entries = new StringBuilder();
        foreach ((int type, long second, int third) in new[] { (1, holder, 0), (2, 50L, 0), (1, xref, 0) })
        {
            entries.Append((char)type);
            for (int shift = 24; shift >= 0; shift -= 8)
            {
                entries.Append((char)((second >> shift) & 255));
            }

            entries.Append((char)(third >> 8)).Append((char)(third & 255));
        }

        string index = "50 3";
        if (held)
        {
            index += " 1 1";
            entries.Append((char)1);
            for (int shift = 24; shift >= 0; shift -= 8)
            {
                entries.Append((char)((catalog >> shift) & 255));
            }

            entries.Append('\0').Append('\0');
        }

        sb.Append($"52 0 obj\n<< /Type /XRef /W [1 4 2] /Index [{index}] /Size 100 /Root 1 0 R /Prev {SignedPdf.LastStartXref(file)} /Length {entries.Length} >>\nstream\n{entries}\nendstream\nendobj\nstartxref\n{xref}\n%%EOF\n");
        return Raw(file, sb.ToString());
    }

    [Fact]
    public void PaddingBeforeTheEndMarker() => Refused(Update(Signed(), [Note()], beforeEnd: new string(' ', 5000)), "padding");

    [Fact]
    public void ALineEndAfterTheSignedFileIsNothing()
    {
        PdfSignatureVerification v = SignedPdf.VerifyOne(Raw(Signed(), "\r\n"));
        Assert.Equal(PdfSignatureCoverage.WholeDocument, v.Coverage);
        Assert.True(v.IsValid);
    }

    [Fact]
    public void AProducerCommentAndAnIndirectLengthAreAccountedFor()
    {
        byte[] file = Update(Signed(), [Holding(entry: "<< /Certs [50 0 R] >>"), (50, "50 0 obj\n<< /Length 51 0 R >>\nstream\nabc\nendstream\nendobj\n"), (51, "51 0 obj\n3\nendobj\n")],
            beforeStartXref: "%iText-7.2.5\n");
        PdfSignatureVerification v = SignedPdf.VerifyOne(file);
        Assert.Equal(PdfSignatureCoverage.EarlierRevisionAllowedChanges, v.Coverage);
        Assert.True(v.IsValid);
    }

    [Theory]
    [InlineData(true, PdfSignatureCoverage.EarlierRevisionAllowedChanges)]
    [InlineData(false, PdfSignatureCoverage.EarlierRevisionDisallowedChanges)]
    public void TheFileIdentifierOfAnEncryptedFileStays(bool kept, PdfSignatureCoverage expected)
    {
        using var plain = PdfDocument.Open(Signed(), new PdfOpenOptions { AllowEditing = true });
        using var encrypted = new MemoryStream();
        plain.Save(encrypted, new PdfSaveOptions { Encryption = PdfEncryptionAction.Set, NewEncryption = new PdfEncryptionOptions() });
        using var toSign = PdfDocument.Open(encrypted.ToArray(), new PdfOpenOptions { AllowEditing = true });
        using var signed = new MemoryStream();
        TestPki pki = TestPki.Shared;
        toSign.Sign(signed, PdfSigningCredential.FromCertificate(pki.RsaSigner, [pki.Intermediate]), new PdfSigningOptions { FieldName = "Later" });
        byte[] file = signed.ToArray();

        using var doc = PdfDocument.Open(file);
        var trailer = doc.Trailer;
        var encrypt = (PdfReference)trailer.GetRaw("Encrypt")!;
        var root = (PdfReference)trailer.GetRaw("Root")!;
        var id = (PdfArray)trailer.GetRaw("ID")!;
        string first = kept ? Convert.ToHexString(((PdfString)id.GetRaw(0)).Bytes.Span) : "00";
        long xref = file.Length + 1;
        byte[] updated = Raw(file, $"\nxref\n0 1\n0000000000 65535 f \ntrailer\n<< /Size {trailer.GetInt("Size")} /Root {root.Number} 0 R /Encrypt {encrypt.Number} 0 R /ID [<{first}> <01>] /Prev {SignedPdf.LastStartXref(file)} >>\nstartxref\n{xref}\n%%EOF\n");
        using var after = PdfDocument.Open(updated);
        PdfSignature later = after.GetSignatures()[^1];
        Assert.Equal(expected, later.Verify(pki.Trusting()).Coverage);
    }

    [Fact]
    public void PagesSharingOneLongAnnotationListStayWithinABudget()
    {
        const int Pages = 2000;
        var objects = new Dictionary<int, string>
        {
            [2] = $"<< /Type /Pages /Kids [3 0 R {string.Join(' ', Enumerable.Range(100, Pages).Select(static n => $"{n} 0 R"))}] /Count {Pages + 1} >>",
            [90] = $"[{string.Concat(Enumerable.Repeat("91 0 R ", 5000))}]",
            [91] = "<< /Type /Annot /Subtype /Text /Rect [0 0 1 1] >>",
        };
        for (int i = 0; i < Pages; i++)
        {
            objects[100 + i] = "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 9 9] /Annots 90 0 R >>";
        }

        TestPki pki = TestPki.Shared;
        byte[] signed = SignedPdf.SignWith(SignedPdf.BaseFile(new SignedPdf.Options { ExtraObjects = objects }, out _), pki.RsaSigner, new CmsSpec());
        Refused(Update(signed, [(9999, "9999 0 obj\n<< >>\nendobj\n")], size: 10000), "could not be checked completely");
    }
}
