using System.Security.Cryptography;
using System.Text;

namespace OnePdf.Tests.Signatures;

/// <summary>Signatures and document time-stamps added after a lock on fields (ISO 32000-2 12.7.5.5).</summary>
public partial class LaterContentTests
{
    // ---- New signatures after a lock ------------------------------------------------------------------------------------

    private const string LockAll = "<< /Action /All >>";
    private const string LockExclude = "<< /Action /Exclude /Fields [(other)] >>";
    private const string Hole = "/ByteRange [0 0000000000 0000000000 0000000000] /Contents <";

    // A level is part of a /Lock dictionary (Table 236); a FieldMDP transform has none.
    private static byte[] Locked(string parameters, int? permission = null) => permission is { } p
        ? SignedForm("/Lock " + parameters.Replace(">>", $"/P {p} >>", StringComparison.Ordinal), string.Empty)
        : SignedForm(string.Empty, Transform("FieldMDP", parameters));

    private static string SignatureObject(bool stamp) => stamp
        ? $"<< /Type /DocTimeStamp /Filter /Adobe.PPKLite /SubFilter /ETSI.RFC3161 {Hole}{new string('0', SignedPdf.ContentsBytes * 2)}> >>"
        : $"<< /Type /Sig /Filter /Adobe.PPKLite /SubFilter /adbe.pkcs7.detached {Hole}{new string('0', SignedPdf.ContentsBytes * 2)}> >>";

    private static string SignatureWidget(string name, string value, string extra = "") =>
        $"<< /Type /Annot /Subtype /Widget /FT /Sig /T ({name}) /Rect [0 0 0 0] /P 3 0 R /F 132 {value} {extra} >>";

    // The field, object 40, joins the page and the form.
    private static byte[] WithField(byte[] file, string field, params (int Number, string Body)[] more) =>
        Update(file, [(3, Page("4 0 R 9 0 R 40 0 R")), (5, Form("4 0 R 9 0 R 40 0 R")), (40, field), .. more]);

    // Signs the placeholder that the last update holds.
    private static byte[] Complete(byte[] file, bool stamp) => stamp
        ? SignedPdf.Sign(file, digest => CmsKit.Timestamp(digest(HashAlgorithmName.SHA256), HashAlgorithmName.SHA256, DateTimeOffset.UtcNow))
        : SignedPdf.SignWith(file, Pki.RsaSigner, new CmsSpec { Cades = false });

    private static byte[] NewSignature(byte[] file, bool stamp, string name = "New") =>
        Complete(WithField(file, SignatureWidget(name, "/V 41 0 R"), (41, SignatureObject(stamp))), stamp);

    private static Verdict Allowed(bool allowed) => allowed ? Verdict.Accepted : Verdict.Refused;

    [Theory]
    [InlineData(LockAll, null, false, true)]
    [InlineData(LockAll, null, true, true)]
    [InlineData(LockExclude, null, false, true)]
    [InlineData(LockExclude, null, true, true)]
    [InlineData(LockAll, 2, false, true)]
    [InlineData(LockExclude, 2, true, true)]
    [InlineData(LockAll, 1, false, false)]
    [InlineData(LockAll, 1, true, true)]
    [InlineData(LockExclude, 1, false, false)]
    [InlineData(LockExclude, 1, true, true)]
    public void ANewSignatureChangesNoLockedField(string parameters, int? permission, bool stamp, bool allowed) =>
        Expect(Allowed(allowed), NewSignature(Locked(parameters, permission), stamp));

    [Theory]
    [InlineData(LockAll)]
    [InlineData(LockExclude)]
    public void TheFieldsOwnLockIsReadTheSameWay(string action) =>
        Expect(Verdict.Accepted, NewSignature(SignedForm($"/Lock {action}", string.Empty), stamp: true));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFieldMayBeSignedInALaterUpdateThanTheOneThatAddsIt(bool stamp)
    {
        byte[] empty = WithField(Locked(LockAll), SignatureWidget("New", string.Empty));
        Expect(Verdict.Refused, empty);
        byte[] filled = Update(empty, (40, SignatureWidget("New", "/V 41 0 R")), (41, SignatureObject(stamp)));
        Expect(Verdict.Accepted, Complete(filled, stamp));

        // At level 1 only a time-stamp's one update may bring a field.
        byte[] level1 = WithField(Locked(LockAll, 1), SignatureWidget("New", string.Empty));
        byte[] later = Update(level1, (40, SignatureWidget("New", "/V 41 0 R")), (41, SignatureObject(stamp)));
        Expect(Verdict.Refused, Complete(later, stamp));
    }

    [Theory]
    [InlineData("/V (900)")]
    [InlineData("/V << /Type /Sig >>")]
    [InlineData("/V 41 0 R")] // a dictionary that signs nothing
    [InlineData("/V 99 0 R")]
    [InlineData("/V 6 0 R")] // the earlier signature
    public void AValueThatIsNoSignatureOfTheFieldsOwnDoesNotCount(string value)
    {
        byte[] file = WithField(Locked(LockAll), SignatureWidget("New", value),
            [.. OnlyIfNamed(value, (41, "<< /Type /Sig /Filter /Adobe.PPKLite >>"))]);
        Expect(Verdict.Refused, file);
    }

    // The signed signature dictionary, object 6, as written.
    private static string EarlierSignature(byte[] file)
    {
        string text = Encoding.Latin1.GetString(file);
        int at = text.IndexOf("\n6 0 obj\n", StringComparison.Ordinal) + 9;
        return text[at..text.IndexOf("\nendobj", at, StringComparison.Ordinal)];
    }

    [Theory]
    [InlineData(LockAll)]
    [InlineData(LockExclude)]
    public void ACopyOfAnEarlierSignatureDoesNotCount(string parameters)
    {
        byte[] file = Locked(parameters);
        Expect(Verdict.Refused, WithField(file, SignatureWidget("New", "/V 41 0 R"), (41, EarlierSignature(file))));
    }

    [Fact]
    public void ASignatureThatAnEarlierUpdateAddedDoesNotCountForASecondField()
    {
        byte[] once = NewSignature(Locked(LockAll), stamp: true);
        byte[] twice = Update(once, (3, Page("4 0 R 9 0 R 40 0 R 42 0 R")), (5, Form("4 0 R 9 0 R 40 0 R 42 0 R")),
            (42, SignatureWidget("Again", "/V 41 0 R")));
        Expect(Verdict.Refused, twice);
    }

    [Fact]
    public void TwoFieldsMayNotShareOneNewSignature()
    {
        byte[] file = Update(Locked(LockAll), (3, Page("4 0 R 9 0 R 40 0 R 42 0 R")), (5, Form("4 0 R 9 0 R 40 0 R 42 0 R")),
            (40, SignatureWidget("New", "/V 41 0 R")), (41, SignatureObject(true)), (42, SignatureWidget("Again", "/V 41 0 R")));
        Expect(Verdict.Refused, Complete(file, stamp: true));
    }

    [Theory]
    [InlineData("New")]
    [InlineData(null)] // without a /T
    public void ANewFieldMayNotShareItsSignatureWithAnExistingField(string? name)
    {
        (int Number, string Body)[] objects = [(3, Page("4 0 R 9 0 R 20 0 R")), (5, Form("4 0 R 9 0 R 20 0 R")), (9, Named("total")),
            (20, SignatureWidget("Empty", string.Empty))];
        var options = new SignedPdf.Options
        {
            ExtraSigEntries = Transform("FieldMDP", "<< /Action /Exclude /Fields [(Empty)] >>"),
            ExtraObjects = objects.ToDictionary(static o => o.Number, static o => o.Body),
        };
        byte[] signed = SignedPdf.SignWith(SignedPdf.BaseFile(options, out _), Pki.RsaSigner, new CmsSpec { Cades = false });
        string added = SignatureWidget("New", "/V 41 0 R");
        if (name is null)
        {
            added = added.Replace("/T (New)", string.Empty, StringComparison.Ordinal);
        }

        byte[] file = Update(signed, (3, Page("4 0 R 9 0 R 20 0 R 40 0 R")), (5, Form("4 0 R 9 0 R 20 0 R 40 0 R")),
            (20, SignatureWidget("Empty", "/V 41 0 R")), (40, added), (41, SignatureObject(false)));
        Expect(Verdict.Refused, Complete(file, stamp: false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASignatureWhoseBytesDoNotMatchDoesNotCount(bool stamp)
    {
        byte[] file = NewSignature(Locked(LockAll), stamp);
        int at = Encoding.Latin1.GetString(file).LastIndexOf("/P 3 0 R /F 132", StringComparison.Ordinal);
        file[at + "/P 3 0 R /F 13".Length] = (byte)'6';
        Expect(Verdict.Refused, file);
    }

    [Theory]
    [InlineData("<< /Type /Annot /Subtype /Widget /FT /Tx /T (New) /Rect [0 0 0 0] /P 3 0 R /F 4 /V (900) >>")]
    [InlineData("<< /Type /Annot /Subtype /Widget /FT /Tx /T (New) /Rect [10 100 100 120] /P 3 0 R /F 4 /V (900) >>")]
    public void AnyOtherNewFieldStaysLocked(string field) =>
        Assert.False(SignedPdf.VerifyOne(WithField(Locked(LockAll), field), Pki.Trusting()).IsValid);

    [Theory]
    [InlineData(LockAll, "<< /FT /Tx /T (New) /V (900) >>", true)] // no widget
    [InlineData(LockExclude, "<< /FT /Tx /T (New) /V (900) >>", true)]
    [InlineData(LockAll, "<< /T (New) /V (900) >>", true)]
    [InlineData(LockAll, "<< /V (900) >>", true)]
    [InlineData(LockAll, "<< /Type /Annot /Subtype /Widget /FT /Tx /Rect [0 0 0 0] /P 3 0 R /F 2 /V (900) >>", true)] // no /T
    [InlineData(LockExclude, "<< /Type /Annot /Subtype /Widget /FT /Tx /Rect [0 0 0 0] /P 3 0 R /F 2 /V () >>", true)]
    [InlineData(LockExclude, "<< /FT /Tx /T (other) /V (900) >>", false)] // excluded from the lock
    [InlineData("<< /Action /Include /Fields [(New)] >>", "<< /FT /Tx /T (New) /V (900) >>", true)]
    [InlineData("<< /Action /Include /Fields [(New)] >>", "<< /FT /Tx /T (Fresh) /V (900) >>", false)]
    [InlineData(LockAll, "<< /Type /Annot /Subtype /Widget /FT /Sig /Rect [0 0 0 0] /P 3 0 R /F 2 >>", true)] // an empty one
    [InlineData(LockExclude, "<< /Type /Annot /Subtype /Widget /FT /Sig /Rect [0 0 0 0] /P 3 0 R /F 2 >>", true)]
    [InlineData(LockAll, "<< /Type /Annot /Subtype /Widget /FT /Sig /Rect [0 0 0 0] /P 3 0 R /F 2 /V 6 0 R >>", true)] // an older one
    [InlineData(LockExclude, "<< /Type /Annot /Subtype /Widget /FT /Sig /Rect [0 0 0 0] /P 3 0 R /F 2 /V 6 0 R >>", true)]
    [InlineData(LockAll, "<< /Type /Annot /Subtype /Widget /FT /Tx /Rect [0 0 0 0] /P 3 0 R /F 2 >>", true)] // no name, no value
    [InlineData(LockExclude, "<< /FT /Btn >>", true)]
    public void ALockedFieldIsNotGivenAValueByANewOne(string parameters, string field, bool refused)
    {
        byte[] file = WithField(Locked(parameters), field);
        PdfSignatureVerification v = SignedPdf.VerifyOne(file, new PdfSignatureVerifyOptions
        {
            TrustAnchors = Pki.Trusting().TrustAnchors,
            AllowUncheckedVisibleContent = true,
        });
        Assert.True(v.IsValid != refused, Dump(v));

        // A new time-stamp beside it changes nothing about this.
        byte[] stamped = Complete(Update(Locked(parameters), (3, Page("4 0 R 9 0 R 40 0 R 42 0 R")), (5, Form("4 0 R 9 0 R 40 0 R 42 0 R")),
            (40, SignatureWidget("Stamp", "/V 41 0 R")), (41, SignatureObject(true)), (42, field)), stamp: true);
        PdfSignatureVerification both = SignedPdf.VerifyOne(stamped, new PdfSignatureVerifyOptions
        {
            TrustAnchors = Pki.Trusting().TrustAnchors,
            AllowUncheckedVisibleContent = true,
        });
        Assert.True(!refused || !both.IsValid, Dump(both));
    }

    [Fact]
    public void AnIncludedNameStaysLockedForANewSignature()
    {
        const string include = "<< /Action /Include /Fields [(New) (order)] >>";
        Expect(Verdict.Refused, NewSignature(Locked(include), stamp: true));
        Expect(Verdict.Refused, NewSignature(Locked(include), stamp: false, name: "order.more"));
        Expect(Verdict.Accepted, NewSignature(Locked(include), stamp: true, name: "Fresh"));
    }

    [Fact]
    public void ALockThatDoesNotSayWhatItLocksStillCoversANewSignature() =>
        Expect(Verdict.Refused, NewSignature(Locked("<< /Action /Some >>"), stamp: true));

    [Fact]
    public void ASignatureFieldBelowAFieldStaysLocked() => Expect(Verdict.Refused,
        Complete(WithField(Locked(LockAll), SignatureWidget("New", "/V 41 0 R", "/Parent 9 0 R"), (41, SignatureObject(true)),
            (9, Named("total", "/Kids [40 0 R]"))), stamp: true));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnEmptyFieldThatWasSignedOverStaysLocked(bool stamp)
    {
        (int Number, string Body)[] objects = [(3, Page("4 0 R 9 0 R 20 0 R")), (5, Form("4 0 R 9 0 R 20 0 R")), (9, Named("total")),
            (20, SignatureWidget("Empty", string.Empty))];
        var options = new SignedPdf.Options
        {
            ExtraSigEntries = Transform("FieldMDP", LockAll),
            ExtraObjects = objects.ToDictionary(static o => o.Number, static o => o.Body),
        };
        byte[] file = SignedPdf.SignWith(SignedPdf.BaseFile(options, out _), Pki.RsaSigner, new CmsSpec { Cades = false });
        byte[] signed = Complete(Update(file, (20, SignatureWidget("Empty", "/V 41 0 R")), (41, SignatureObject(stamp))), stamp);
        Expect(Verdict.Refused, signed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ANewSignatureDoesNotCoverForAChangedValue(bool stamp)
    {
        byte[] file = WithField(Locked(LockAll), SignatureWidget("New", "/V 41 0 R"), (41, SignatureObject(stamp)),
            (9, Named("total", "/V (999)")));
        Expect(Verdict.Refused, Complete(file, stamp));
    }
}
