using static OnePdf.Tests.Signatures.SigningFixture;

namespace OnePdf.Tests.Signatures;

/// <summary>
/// An update that a signature in the file forbids is refused by signing and by incremental save, with nothing written; one it allows
/// still works. Every row is held against the signature check: what is written without refusal leaves the signature free of refused
/// changes, and what is refused is reported by the check when written anyway.
/// </summary>
public class EarlierSignatureLockTests
{
    // Whether the signature check forbids a new signature field after a lock on all fields. The rows that depend on it follow the
    // check, so this is the one line to change with it.
    private const bool NewFieldsForbidden = true;

    private const string All1 = "/Lock << /Type /SigFieldLock /Action /All /P 1 >>";
    private const string All = "/Lock << /Type /SigFieldLock /Action /All >>";
    private const string IncludeName = "/Lock << /Type /SigFieldLock /Action /Include /Fields [(Name)] >>";
    private const string ExcludeOther = "/Lock << /Type /SigFieldLock /Action /Exclude /Fields [(Other)] >>";
    private const string IncludeSig2 = "/Lock << /Type /SigFieldLock /Action /Include /Fields [(Sig2)] >>";
    private const string IncludeName2 = "/Lock << /Type /SigFieldLock /Action /Include /Fields [(Name)] /P 2 >>";
    private const string IncludeName3 = "/Lock << /Type /SigFieldLock /Action /Include /Fields [(Name)] /P 3 >>";

    private static byte[] Signed(string lockEntry, int? certify = null)
    {
        var options = new SignedPdf.Options { ExtraFieldEntries = lockEntry, CertifyLevel = certify };
        byte[] file = SignedPdf.SignWith(SignedPdf.BaseFile(options, out _), TestPki.Shared.RsaSigner, new CmsSpec());
        Assert.True(SignedPdf.VerifyOne(file, Trust).IsValid);
        return file;
    }

    // Does one thing to the document and writes it; what was written is in the stream even when the call throws.
    private static void Do(PdfDocument doc, string action, MemoryStream output, bool breaking)
    {
        var save = new PdfSaveOptions { AllowBreakingCertification = breaking };
        var sign = new PdfSigningOptions { AllowBreakingCertification = breaking, FieldName = action == "sign-sig2" ? "Sig2" : "New" };
        switch (action)
        {
            case "fill-other":
                doc.Form!.SetValue("Other", "Ada");
                break;
            case "fill-name":
                doc.Form!.SetValue("Name", "Ada");
                break;
            case "markup":
                doc.Pages[0].AddMarkupAnnotation(new PdfMarkupAnnotationOptions
                {
                    Kind = PdfMarkupKind.Highlight,
                    Quads = [PdfMarkupQuad.FromRectangle(new PdfRectangle(20, 195, 80, 212))],
                });
                break;
            case "content":
                using (PdfPageContentBuilder b = doc.Pages[0].BeginContent())
                {
                    b.Rectangle(20, 20, 50, 50);
                    b.Fill();
                    b.Commit();
                }

                break;
            case "rotate":
                doc.RotatePage(0, 90);
                break;
            case "sign-new" or "sign-sig2":
                doc.Sign(output, Credential(TestPki.Shared.EcSigner), sign);
                return;
            case "placeholder":
                doc.AddSignaturePlaceholder(output, sign);
                return;
            case "timestamp":
                doc.AddDocumentTimestamp(output, new TestTsa().Callback, new PdfTimestampOptions { AllowBreakingCertification = breaking });
                return;
        }

        doc.SaveIncremental(output, save);
    }

    [Theory]
    [InlineData(All1, "fill-other", true)]
    [InlineData(All1, "markup", true)]
    [InlineData(All1, "rotate", true)]
    [InlineData(All1, "sign-new", true)]
    [InlineData(All1, "sign-sig2", true)]
    [InlineData(All1, "placeholder", true)]
    [InlineData(All1, "timestamp", NewFieldsForbidden)]
    [InlineData(IncludeName2, "timestamp", false)]
    [InlineData(All1, "nothing", false)]
    [InlineData(All, "fill-other", true)]
    [InlineData(All, "sign-sig2", true)]
    [InlineData(All, "sign-new", NewFieldsForbidden)]
    [InlineData(All, "timestamp", NewFieldsForbidden)]
    [InlineData(All, "placeholder", NewFieldsForbidden)]
    [InlineData(All, "rotate", false)]
    [InlineData(All, "markup", false)]
    [InlineData(IncludeName, "fill-name", true)]
    [InlineData(IncludeName, "fill-other", false)]
    [InlineData(IncludeName, "sign-new", false)]
    [InlineData(IncludeName, "sign-sig2", false)]
    [InlineData(IncludeName, "markup", false)]
    [InlineData(IncludeName, "rotate", false)]
    [InlineData(ExcludeOther, "fill-name", true)]
    [InlineData(ExcludeOther, "fill-other", false)]
    [InlineData(ExcludeOther, "sign-sig2", true)]
    [InlineData(ExcludeOther, "sign-new", NewFieldsForbidden)]
    [InlineData(IncludeSig2, "sign-sig2", true)]
    [InlineData(IncludeSig2, "fill-other", false)]
    [InlineData(IncludeName2, "fill-name", true)]
    [InlineData(IncludeName2, "fill-other", false)]
    [InlineData(IncludeName2, "sign-new", false)]
    [InlineData(IncludeName2, "markup", true)]
    [InlineData(IncludeName2, "rotate", true)]
    [InlineData(IncludeName3, "fill-name", true)]
    [InlineData(IncludeName3, "fill-other", false)]
    [InlineData(IncludeName3, "rotate", true)]
    [InlineData("", "fill-other", false)]
    [InlineData("", "markup", false)]
    [InlineData("", "rotate", false)]
    public void TheLockOfAnEarlierSignatureDecides(string lockEntry, string action, bool refused) => Check(Signed(lockEntry), action, refused, lockEntry.Contains("/P "));

    [Theory]
    [InlineData(1, "fill-other", true)]
    [InlineData(1, "markup", true)]
    [InlineData(1, "content", true)]
    [InlineData(1, "sign-new", true)]
    [InlineData(1, "timestamp", false)]
    [InlineData(1, "nothing", false)]
    [InlineData(2, "fill-other", false)]
    [InlineData(2, "sign-new", false)]
    [InlineData(2, "markup", true)]
    [InlineData(2, "rotate", true)]
    [InlineData(3, "markup", false)]
    [InlineData(3, "rotate", true)]
    public void TheLevelOfACertificationDecides(int level, string action, bool refused) => Check(Signed(string.Empty, level), action, refused, limited: true);

    private static void Check(byte[] signed, string action, bool refused, bool limited)
    {
        using var output = new MemoryStream();
        using (PdfDocument doc = Editable(signed))
        {
            if (refused)
            {
                PdfSigningException e = Assert.Throws<PdfSigningException>(() => Do(doc, action, output, breaking: false));
                Assert.Equal(PdfSigningError.CertificationForbidsChanges, e.Reason);
                Assert.Contains("AllowBreakingCertification", e.Message);
                Assert.Equal(0, output.Length);
            }
            else
            {
                Do(doc, action, output, breaking: false);
                Assert.True(output.Length > signed.Length);
            }
        }

        if (refused)
        {
            using PdfDocument doc = Editable(signed);
            Do(doc, action, output, breaking: true);
            Assert.True(output.Length > signed.Length);
        }

        using PdfDocument check = PdfDocument.Open(output.ToArray());
        PdfSignatureVerification v = check.VerifySignatures(Trust).Signatures.First(static s => s.Signature.FieldName == "Sig1");
        bool forbidden = v.Changes.Any(static c => !c.Allowed && !c.IsUncheckedVisibleContent);
        string changes = string.Join("; ", v.Changes.Select(static c => $"{c.ObjectNumber} {c.Allowed} {c.Description}"));
        if (refused)
        {
            Assert.True(action is "placeholder" or "timestamp" || forbidden, changes);
        }
        else if (limited)
        {
            Assert.False(forbidden, changes);
        }
    }

    [Theory]
    [InlineData(IncludeName2, "markup")]
    [InlineData(IncludeName, "fill-name")]
    public void WhatWasChangedBeforeSigningIsRefusedBeforeTheDocumentIsUsed(string lockEntry, string action)
    {
        byte[] signed = Signed(lockEntry);
        using PdfDocument doc = Editable(signed);
        if (action == "markup")
        {
            doc.Pages[0].AddMarkupAnnotation(new PdfMarkupAnnotationOptions
            {
                Kind = PdfMarkupKind.Highlight,
                Quads = [PdfMarkupQuad.FromRectangle(new PdfRectangle(20, 195, 80, 212))],
            });
        }
        else
        {
            doc.Form!.SetValue("Name", "Ada");
        }

        using var output = new MemoryStream();
        var options = new PdfSigningOptions { FieldName = "New" };
        Assert.Throws<PdfSigningException>(() => doc.Sign(output, Credential(TestPki.Shared.EcSigner), options));
        Assert.Throws<PdfSigningException>(() => doc.AddDocumentTimestamp(output, new TestTsa().Callback));
        Assert.Equal(0, output.Length);
        doc.Sign(output, Credential(TestPki.Shared.EcSigner), new PdfSigningOptions { FieldName = "New", AllowBreakingCertification = true });
        Assert.True(output.Length > signed.Length);
    }
}
