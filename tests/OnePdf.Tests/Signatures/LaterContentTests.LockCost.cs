using System.Diagnostics;

namespace OnePdf.Tests.Signatures;

/// <summary>Judging which fields a lock covers stays affordable however the names are written.</summary>
public partial class LaterContentTests
{
    // The limits are many times what a loaded machine needs, and well below what a quadratic walk takes.
    private static readonly TimeSpan LockLimit = TimeSpan.FromSeconds(30);

    private static string LockingSignature(string names) =>
        $"<< /Type /Annot /Subtype /Widget /FT /Sig /T (Sig1) /Rect [0 0 0 0] /P 3 0 R /F 132 /V 6 0 R /Lock << /Action /Include /Fields [{names}] >> >>";

    private static void ExpectInTime(Verdict expected, byte[] file)
    {
        var clock = Stopwatch.StartNew();
        PdfSignatureVerification v = SignedPdf.VerifyOne(file, Pki.Trusting());
        TestContext.Current.TestOutputHelper?.WriteLine($"verified in {clock.Elapsed.TotalSeconds:F1} s");
        Assert.True(v.IsValid == (expected == Verdict.Accepted), Dump(v));
        Assert.True(clock.Elapsed < LockLimit, $"verification took {clock.Elapsed.TotalSeconds:F1} s");
    }

    [Fact]
    public void ManyLockedNamesAndManyFields()
    {
        const int fields = 8_000, names = 100_000, first = 100; // as many names as a lock is read to
        string list = string.Join(' ', Enumerable.Range(first, fields).Select(static n => $"{n} 0 R"));
        (int, string)[] objects =
        [
            (3, Page("4 0 R " + list)), (4, LockingSignature(string.Concat(Enumerable.Range(0, names).Select(static i => $"(n{i})")))),
            (5, Form("4 0 R " + list)),
            .. Enumerable.Range(first, fields).Select(static n => (n, $"<< /Type /Annot /Subtype /Widget /FT /Tx /T (f.{n}) /Rect [10 100 100 120] /P 3 0 R /F 4 >>")),
        ];
        string filled = $"<< /Type /Annot /Subtype /Widget /FT /Tx /T (f.{first}) /Rect [10 100 100 120] /P 3 0 R /F 4 /V (999) >>";
        byte[] file = SignedPdf.Append(Signed(0, objects), new Dictionary<int, string> { [first] = filled }, first + fields);
        ExpectInTime(Verdict.Accepted, file);
    }

    // Such a name is taken to be locked rather than looked up part by part.
    [Fact]
    public void AVeryLongNameWithManyPeriods()
    {
        string name = string.Concat(Enumerable.Repeat("a.", 100_000)) + "a";
        string Field(string value) => $"<< /Type /Annot /Subtype /Widget /FT /Tx /T ({name}) /Rect [10 100 100 120] /P 3 0 R /F 4 {value} >>";
        byte[] file = Signed(0, (3, Page("4 0 R 8 0 R")), (4, LockingSignature($"({name}x)")), (5, Form("4 0 R 8 0 R")), (8, Field(string.Empty)));
        ExpectInTime(Verdict.Refused, Update(file, (8, Field("/V (999)"))));
    }
}
