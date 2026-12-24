namespace OnePdf.Tests.Signatures;

/// <summary>What limits later changes has to be readable; where it is not, a changed file is unknown.</summary>
public partial class LaterContentTests
{
    // Markup is an ordinary addition, so it stands for every kind of change.
    private static byte[] MarkedUp(byte[] file) => Update(file, (3, Page("4 0 R 9 0 R 40 0 R")), (40, Markup("Highlight")));

    private static void ExpectUnreadableLimit(bool unreadable, byte[] file)
    {
        foreach (byte[] changed in new[] { Filled(file), MarkedUp(file) })
        {
            foreach (bool option in new[] { false, true })
            {
                PdfSignatureVerification v = SignedPdf.VerifyOne(changed, new PdfSignatureVerifyOptions { TrustAnchors = Pki.Trusting().TrustAnchors, AllowUncheckedVisibleContent = option });
                Assert.True(unreadable == v.Warnings.Any(static w => w.Contains("what limits later changes", StringComparison.Ordinal)), Dump(v));
                Assert.True(!unreadable || (!v.IsValid && v.Coverage != PdfSignatureCoverage.EarlierRevisionAllowedChanges), Dump(v));
            }
        }
    }

    [Theory]
    [InlineData("<< /P 1 >>", false)]
    [InlineData("<< /P 3 >>", false)]
    [InlineData("<< /P 0 >>", true)]
    [InlineData("<< /P 4 >>", true)]
    [InlineData("<< /P -1 >>", true)]
    public void ALevelIsOneTwoOrThree(string parameters, bool unreadable) =>
        ExpectUnreadableLimit(unreadable, SignedForm(string.Empty, Transform("DocMDP", parameters)));

    [Theory]
    [InlineData("/Lock << /Action /All >>", false)]
    [InlineData("/Lock [1]", true)]
    [InlineData("/Lock 5", true)]
    public void ALockIsADictionary(string entry, bool unreadable) => ExpectUnreadableLimit(unreadable, SignedForm(entry, string.Empty));

    [Theory]
    [InlineData("/Reference [ << /TransformMethod /UR3 /TransformParams << /P true >> >> ]", false)]
    [InlineData("/Reference [ << /TransformMethod /FieldMDP /TransformParams << /Action /Include /Fields [(other)] >> >> ]", false)]
    [InlineData("/Reference 5", true)]
    [InlineData("/Reference [5]", true)]
    [InlineData("/Reference << /TransformMethod /FieldMDP >>", true)]
    [InlineData("/Reference [ << /TransformMethod (FieldMDP) >> ]", true)]
    [InlineData("/Reference [ << /TransformMethod /FieldMDP /TransformParams [1] >> ]", true)]
    [InlineData("/Reference [ << /TransformMethod /FieldMDP /TransformParams << /Action (Include) >> >> ]", true)]
    [InlineData("/Reference [ << /TransformMethod /FieldMDP /TransformParams << /Action /Include /Fields [/other] >> >> ]", true)]
    public void ReferencesAreWhatTheyHaveToBe(string entry, bool unreadable) => ExpectUnreadableLimit(unreadable, SignedForm(string.Empty, entry));

    [Theory]
    [InlineData("<< >>", false)]
    [InlineData("<< /DocMDP 6 0 R >>", false)]
    [InlineData("[/DocMDP 6 0 R]", true)]
    [InlineData("(x)", true)]
    [InlineData("<< /DocMDP [6 0 R] >>", true)]
    [InlineData("<< /DocMDP 5 >>", true)]
    public void PermissionsAreADictionaryThatNamesASignature(string perms, bool unreadable)
    {
        string catalog = $"<< /Type /Catalog /Pages 2 0 R /AcroForm 5 0 R /Perms {perms} >>";
        ExpectUnreadableLimit(unreadable, SignedForm(string.Empty, string.Empty, (1, catalog)));
    }
}
