namespace OnePdf.Tests.Signatures;

/// <summary>Locks and permission levels that cannot be read as they should be are not passed over.</summary>
public partial class LaterContentTests
{
    private static byte[] SignedForm(string fieldEntries, string sigEntries, params (int Number, string Body)[] more)
    {
        (int Number, string Body)[] objects = [(3, Page("4 0 R 9 0 R")), (5, Form("4 0 R 9 0 R")), (9, Named("total")), .. more];
        var options = new SignedPdf.Options
        {
            ExtraFieldEntries = fieldEntries,
            ExtraSigEntries = sigEntries,
            ExtraObjects = objects.ToDictionary(static o => o.Number, static o => o.Body),
        };
        return SignedPdf.SignWith(SignedPdf.BaseFile(options, out _), Pki.RsaSigner, new CmsSpec { Cades = false });
    }

    private static byte[] Filled(byte[] file) => Update(file, (9, Named("total", "/V (999)")));

    private static string Transform(string method, string parameters) =>
        $"/Reference [ << /Type /SigRef /TransformMethod /{method} /TransformParams {parameters} >> ]";

    [Theory]
    [InlineData("", "Accepted")]
    [InlineData("/Lock null", "Accepted")]
    [InlineData("/Lock << /Action /Include /Fields [(other)] >>", "Accepted")]
    [InlineData("/Lock << /Action /Some /Fields [(other)] >>", "Refused")]
    [InlineData("/Lock << /Action (Include) /Fields [(other)] >>", "Refused")]
    [InlineData("/Lock << /Fields [(other)] >>", "Refused")]
    [InlineData("/Lock [/All]", "Refused")]
    public void ALockThatDoesNotSayWhatItLocksLocksEveryField(string entries, string expected) =>
        Expect(Enum.Parse<Verdict>(expected), Filled(SignedForm(entries, string.Empty)));

    [Theory]
    [InlineData("<< /Action /Include /Fields [(other)] >>", "Accepted")]
    [InlineData("<< /Action /Some >>", "Refused")]
    [InlineData("<< >>", "Refused")]
    [InlineData("5", "Refused")]
    public void ATransformThatDoesNotSayWhatItLocksLocksEveryField(string parameters, string expected) =>
        Expect(Enum.Parse<Verdict>(expected), Filled(SignedForm(string.Empty, Transform("FieldMDP", parameters))));

    [Theory]
    [InlineData("/Lock << /Action /Include /Fields [(other)] /P (2) >>", "", true)]
    [InlineData("/Lock << /Action /Include /Fields [(other)] /P 2.0 >>", "", true)]
    [InlineData("/Lock << /Action /Include /Fields [(other)] /P 2 >>", "", false)]
    [InlineData("", "<< /P /Two >>", true)]
    [InlineData("", "<< /P 2 >>", false)]
    [InlineData("", "<< >>", false)]
    public void APermissionLevelThatIsNoIntegerMakesAChangedFileUnknown(string fieldEntries, string certification, bool unknown)
    {
        byte[] file = SignedForm(fieldEntries, certification.Length > 0 ? Transform("DocMDP", certification) : string.Empty);
        ExpectUnknownOrNot(false, file);
        ExpectUnknownOrNot(unknown, Filled(file));
    }

    [Theory]
    [InlineData("<< /Action /Include /Fields [(other)] >>", false)]
    [InlineData("<< /Action /Include /Fields [(other)] >> junk", true)]
    public void AnObjectThatHoldsALockMustBeReadableAsWritten(string body, bool unknown)
    {
        byte[] file = SignedForm("/Lock 20 0 R", string.Empty, (20, body));
        ExpectUnknownOrNot(unknown, Filled(file));
    }
}
