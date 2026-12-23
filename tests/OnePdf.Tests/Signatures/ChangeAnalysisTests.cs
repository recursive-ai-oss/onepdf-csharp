namespace OnePdf.Tests.Signatures;

/// <summary>
/// What an unsigned update may change after signing (ISO 32000-2 12.8.2.2): nothing a reader sees may be swapped and still be
/// accepted, while time-stamps, validation data, metadata, form filling and further signatures stay accepted.
/// </summary>
public class ChangeAnalysisTests
{
    private static readonly int[] Levels = [0, 1, 2, 3];

    public static TheoryData<string> Changes => [.. ChangeCases.All.Where(static c => c.Name is not "i-change-cap").Select(static c => c.Name)];

    public static TheoryData<string> Honest => [.. ChangeCases.Honest.Select(static c => c.Name)];

    [Theory]
    [MemberData(nameof(Changes))]
    public void ChangeAfterSigningIsRefused(string name) => Check(ChangeCases.Get(name), Levels);

    // The file is about 20 MB, so one level is enough.
    [Fact]
    public void ContentChangeListedAfterAMillionFreeEntriesIsRefused()
    {
        ChangeCase change = ChangeCases.Get("i-change-cap");
        Check(change, [0]);
        PdfSignatureVerification v = SignedPdf.VerifyOne(change.Build(0).Updated);
        Assert.Contains(v.Warnings, static w => w.Contains("could not be checked completely", StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Honest))]
    public void OrdinaryUpdateIsAccepted(string name) => Check(ChangeCases.Get(name), Levels);

    [Fact]
    public void RewritingTheSignedMetadataStreamIsReported() => Check(ChangeCases.MetadataRewritten, Levels);

    [Fact]
    public void ReferenceBeyondTheWalkLimitKeepsItsVerdict()
    {
        // A new annotation that a field value refers to needs level 3, however long the rest of the value is.
        foreach (int padding in new[] { 10, 1 << 16 })
        {
            ChangeFile f = ChangeCases.LongFieldValue(2, padding);
            PdfSignatureVerification v = SignedPdf.VerifyOne(f.Updated);
            Assert.True(v.Changes.Any(static c => c.ObjectNumber == 40 && !c.Allowed), $"padding {padding}: {Dump(v)}");
        }
    }

    [Fact]
    public void NewObjectsReferringToEachOtherUnderTwoVerdictsAreJudgedOnce()
    {
        // Reached from the catalog's metadata entry and from an added annotation, which are judged differently.
        PdfSignatureVerification v = SignedPdf.VerifyOne(ChangeCases.ConflictingCycle(2).Updated);
        Assert.False(v.IsValid);
        Assert.Contains(v.Changes, static c => c.ObjectNumber == 41 && !c.Allowed);
    }

    [Fact]
    public void TimeStampUpdateAtLevel1BringsNoOtherSignatureField()
    {
        byte[] signed = ChangeCases.Get("ok-document-time-stamp").Build(1).Signed;
        var extra = new Dictionary<int, string>
        {
            [3] = "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 7 0 R /Resources << /Font << /F1 << /Type /Font /Subtype /Type1 /BaseFont /Helvetica >> >> >> /Annots [4 0 R 8 0 R 9 0 R 10 0 R 61 0 R] >>",
            [5] = "<< /Fields [4 0 R 8 0 R 9 0 R 10 0 R 13 0 R 61 0 R] /SigFlags 3 /DA (/Helv 0 Tf 0 g) /DR << /Font << /Helv << /Type /Font /Subtype /Type1 /BaseFont /Helvetica >> >> >> >>",
            [61] = "<< /Type /Annot /Subtype /Widget /FT /Sig /T (Extra) /Rect [0 0 300 300] /F 4 >>",
        };
        PdfSignatureVerification v = SignedPdf.VerifyOne(SignedPdf.AppendDocumentTimestamp(signed, DateTimeOffset.UtcNow, extra));
        Assert.False(v.IsValid, Dump(v));
    }

    private static string Dump(PdfSignatureVerification v) => $"{v.Coverage}: " + string.Join(" | ", v.Changes.Select(static c => $"{c.ObjectNumber} {c.Category} {c.Allowed} {c.Description}"));

    private static string Read(byte[] file, Func<PdfDocument, string> read)
    {
        using var doc = PdfDocument.Open(file);
        return read(doc);
    }

    private static void Check(ChangeCase change, int[] levels)
    {
        var wrong = new List<string>();
        foreach (int level in levels)
        {
            ChangeFile f = change.Build(level);
            Assert.Equal(f.Before, Read(f.Signed, f.Read));
            Assert.Equal(f.After, Read(f.Updated, f.Read));
            PdfSignatureVerification v = SignedPdf.VerifyOne(f.Updated);
            Assert.Equal(PdfCheckStatus.Valid, v.SignatureCheck);
            bool allowed = change.AllowedAt.Contains(level);
            if (v.IsValid != allowed)
            {
                wrong.Add($"level {level}: expected {(allowed ? "accepted" : "refused")}, {Dump(v)}");
            }
        }

        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }
}
