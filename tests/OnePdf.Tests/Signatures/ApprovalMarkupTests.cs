namespace OnePdf.Tests.Signatures;

/// <summary>
/// Markup added after an approval signature (no DocMDP), or where level 3 permits annotations, can change what a page says: it is
/// reported as visible content that could not be checked. Every other change is judged as before.
/// </summary>
public class ApprovalMarkupTests
{
    private static readonly TestPki Pki = TestPki.Shared;

    private static byte[] Approved() =>
        SignedPdf.SignWith(SignedPdf.BaseFile(new SignedPdf.Options(), out _), Pki.RsaSigner, new CmsSpec { Cades = false });

    private static byte[] Edit(byte[] file, Action<PdfDocument> change)
    {
        using var doc = PdfDocument.Open(file, new PdfOpenOptions { AllowEditing = true });
        change(doc);
        using var ms = new MemoryStream();
        // These tests are about what the check says of such a file, so it is written whatever it forbids.
        doc.SaveIncremental(ms, new PdfSaveOptions { AllowBreakingCertification = true });
        return ms.ToArray();
    }

    private static string Dump(PdfSignatureVerification v) => string.Join(" | ", v.Changes.Select(static c => $"{c.ObjectNumber} {c.Category} {c.Allowed} {c.Description}"));

    private static PdfSignatureVerification Verify(byte[] file)
    {
        PdfSignatureVerification v = SignedPdf.VerifyOne(file);
        Assert.Equal(PdfCheckStatus.Valid, v.Integrity);
        return v;
    }

    private static void AddMarkup(PdfDocument d, PdfMarkupKind kind, bool popup)
    {
        d.Pages[0].AddMarkupAnnotation(new PdfMarkupAnnotationOptions
        {
            Kind = kind,
            Quads = kind == PdfMarkupKind.Caret ? [] : [PdfMarkupQuad.FromRectangle(new PdfRectangle(20, 190, 100, 205))],
            Rectangle = kind == PdfMarkupKind.Caret ? new PdfRectangle(50, 50, 60, 62) : null,
            // A highlight must leave the text under it readable; the line kinds take any colour.
            Color = kind == PdfMarkupKind.Highlight ? [1, 1, 0] : [1, 0, 0],
            Contents = "note",
            Popup = popup ? new PdfMarkupPopup(new PdfRectangle(150, 150, 280, 250)) : null,
        });
    }

    private static PdfReference Append(PdfDocument d, PdfDictionary annot)
    {
        PdfReference r = d.AddObject(annot);
        ((PdfDictionary)d.GetObject(3)!).GetArray("Annots")!.Append(r);
        return r;
    }

    private static PdfDictionary Annot(string subtype)
    {
        var a = new PdfDictionary();
        a.SetEntry("Type", new PdfName("Annot"));
        a.SetEntry("Subtype", new PdfName(subtype));
        var rect = new PdfArray();
        foreach (int v in (int[])[200, 200, 240, 240])
        {
            rect.Append(new PdfInteger(v));
        }

        a.SetEntry("Rect", rect);
        return a;
    }

    private static void AssertFlagged(byte[] file)
    {
        PdfSignatureVerification v = Verify(file);
        Assert.False(v.IsValid, Dump(v));
        Assert.Equal(PdfSignatureCoverage.EarlierRevisionDisallowedChanges, v.Coverage);
        Assert.Contains(v.Changes, static c => !c.Allowed);
    }

    private static void AssertNotChecked(byte[] file)
    {
        PdfSignatureVerification v = Verify(file);
        Assert.False(v.IsValid, Dump(v));
        Assert.True(v.HasOnlyUncheckedVisibleContent, Dump(v));
        AssertNoMarkupEntryIsAllowed(v);
        Assert.True(SignedPdf.VerifyOne(file, new PdfSignatureVerifyOptions { TrustAnchors = Pki.Trusting().TrustAnchors, AllowUncheckedVisibleContent = true }).IsValid, Dump(v));
    }

    // No entry of added markup says that it is allowed while the list that gained it is refused.
    private static void AssertNoMarkupEntryIsAllowed(PdfSignatureVerification v)
    {
        // The page's own entry and the added annotation's, at least.
        Assert.True(v.Changes.Count(static c => !c.Allowed && c.IsUncheckedVisibleContent) >= 2, Dump(v));
        Assert.DoesNotContain(v.Changes, static c => c.Allowed && c.Description.Contains("markup", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(PdfMarkupKind.Highlight, false)]
    [InlineData(PdfMarkupKind.StrikeOut, true)]
    [InlineData(PdfMarkupKind.Underline, true)]
    [InlineData(PdfMarkupKind.Squiggly, false)]
    [InlineData(PdfMarkupKind.Caret, true)]
    public void AppendedMarkupIsNotChecked(PdfMarkupKind kind, bool popup) => AssertNotChecked(Edit(Approved(), d => AddMarkup(d, kind, popup)));

    // What follows an unchecked change does not alter its verdict.
    [Theory]
    [InlineData("nothing")]
    [InlineData("validation data")]
    [InlineData("document time-stamp")]
    [InlineData("second signature")]
    public void TheVerdictOnMarkupDoesNotDependOnWhatFollows(string then)
    {
        const string markup = "<< /Type /Annot /Subtype /Highlight /Rect [20 196 120 212] /F 4 /QuadPoints [20 212 120 212 20 196 120 196] >>";
        const string widgets = "4 0 R 8 0 R 9 0 R 10 0 R";
        static string Page(string annots) =>
            $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 7 0 R /Resources << /Font << /F1 << /Type /Font /Subtype /Type1 /BaseFont /Helvetica >> >> >> /Annots [{annots}] >>";
        byte[] file = SignedPdf.Append(Approved(), new Dictionary<int, string> { [3] = Page(widgets + " 40 0 R"), [40] = markup }, 41);
        file = then switch
        {
            "validation data" => SignedPdf.Append(file, new Dictionary<int, string>
            {
                [1] = "<< /Type /Catalog /Pages 2 0 R /AcroForm 5 0 R /DSS 41 0 R >>",
                [41] = "<< /Type /DSS /Certs [] >>",
            }, 42),
            "document time-stamp" => SignedPdf.AppendDocumentTimestamp(file, DateTimeOffset.UtcNow,
                new Dictionary<int, string> { [3] = Page(widgets + " 40 0 R 13 0 R"), [41] = "<< >>" }), // keeps /Size above object 40
            "second signature" => SignedPdf.Sign(
                SignedPdf.Append(file, new Dictionary<int, string>
                {
                    [10] = "<< /Type /Annot /Subtype /Widget /FT /Sig /T (Sig2) /Rect [110 10 200 50] /P 3 0 R /F 132 /V 41 0 R >>",
                    [41] = $"<< /Type /Sig /Filter /Adobe.PPKLite /SubFilter /adbe.pkcs7.detached /ByteRange [0 0000000000 0000000000 0000000000] /Contents <{new string('0', SignedPdf.ContentsBytes * 2)}> >>",
                }, 42),
                digest => CmsKit.Build(digest(System.Security.Cryptography.HashAlgorithmName.SHA256), Pki.RsaSigner, [Pki.RsaSigner, Pki.Intermediate], new CmsSpec())),
            _ => file,
        };
        PdfSignatureVerification v = SignedPdf.VerifyOne(file, Pki.Trusting());
        Assert.Equal(PdfSignatureCoverage.EarlierRevisionDisallowedChanges, v.Coverage);
        Assert.True(v.HasOnlyUncheckedVisibleContent, Dump(v));
        Assert.Contains(v.Changes, static c => c.ObjectNumber == 40 && !c.Allowed && c.IsUncheckedVisibleContent);
        var lenient = new PdfSignatureVerifyOptions { TrustAnchors = Pki.Trusting().TrustAnchors, AllowUncheckedVisibleContent = true };
        Assert.True(SignedPdf.VerifyOne(file, lenient).IsValid, Dump(SignedPdf.VerifyOne(file, lenient)));
    }

    [Theory]
    [InlineData("FreeText")]
    [InlineData("Stamp")]
    [InlineData("Ink")]
    [InlineData("Square")]
    [InlineData("Text")]
    public void OtherAnnotationSubtypesAreStillFlagged(string subtype) =>
        AssertFlagged(Edit(Approved(), d => Append(d, Annot(subtype))));

    [Fact]
    public void AddedLinkIsStillFlagged()
    {
        AssertFlagged(Edit(Approved(), d =>
        {
            PdfDictionary link = Annot("Link");
            var action = new PdfDictionary();
            action.SetEntry("S", new PdfName("URI"));
            action.SetEntry("URI", PdfString.FromText("https://example.test/"));
            link.SetEntry("A", action);
            Append(d, link);
        }));
    }

    [Fact]
    public void MarkupPlusAnotherSubtypeIsFlagged() =>
        AssertFlagged(Edit(Approved(), d =>
        {
            AddMarkup(d, PdfMarkupKind.Highlight, popup: false);
            Append(d, Annot("FreeText"));
        }));

    [Fact]
    public void MarkupThatAlsoChangesAnExistingAnnotationIsFlagged() =>
        AssertFlagged(Edit(Approved(), d =>
        {
            AddMarkup(d, PdfMarkupKind.Highlight, popup: true);
            var rect = new PdfArray();
            foreach (int v in (int[])[0, 0, 300, 300])
            {
                rect.Append(new PdfInteger(v));
            }

            ((PdfDictionary)d.GetObject(8)!).SetEntry("Rect", rect);
        }));

    [Fact]
    public void MarkupThatAlsoChangesPageContentIsFlagged() =>
        AssertFlagged(Edit(Approved(), d =>
        {
            AddMarkup(d, PdfMarkupKind.Underline, popup: false);
            ((PdfStream)d.GetObject(7)!).SetData("BT /F1 12 Tf 20 200 Td (Evil text) Tj ET"u8);
        }));

    [Fact]
    public void MarkupThatAlsoChangesAnotherPageKeyIsFlagged() =>
        AssertFlagged(Edit(Approved(), d =>
        {
            AddMarkup(d, PdfMarkupKind.Underline, popup: false);
            ((PdfDictionary)d.GetObject(3)!).SetEntry("Rotate", new PdfInteger(90));
        }));

    [Fact]
    public void PopupWhoseParentIsAnExistingAnnotationIsFlagged() =>
        AssertFlagged(Edit(Approved(), d =>
        {
            PdfDictionary popup = Annot("Popup");
            popup.SetEntry("Parent", new PdfReference(8, 0));
            Append(d, popup);
        }));

    [Fact]
    public void PopupWithAnExistingParentBesideNewMarkupIsFlagged() =>
        AssertFlagged(Edit(Approved(), d =>
        {
            AddMarkup(d, PdfMarkupKind.Highlight, popup: false);
            PdfDictionary popup = Annot("Popup");
            popup.SetEntry("Parent", new PdfReference(8, 0));
            Append(d, popup);
        }));

    [Fact]
    public void PopupWithNoParentIsFlagged() =>
        AssertFlagged(Edit(Approved(), d => Append(d, Annot("Popup"))));

    [Fact]
    public void ExistingAnnotationAppendedToTheListIsFlagged() =>
        AssertFlagged(Edit(Approved(), d =>
        {
            // An annotation that already exists elsewhere is not a new markup annotation, whatever its subtype.
            PdfDictionary existing = (PdfDictionary)d.GetObject(8)!;
            ((PdfDictionary)d.GetObject(3)!).GetArray("Annots")!.Append(existing.Reference!);
        }));

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void CertifiedLevels1And2StillFlagMarkup(int level)
    {
        byte[] file = SignedPdf.SignWith(SignedPdf.BaseFile(new SignedPdf.Options { CertifyLevel = level }, out _), Pki.RsaSigner, new CmsSpec { Cades = false });
        AssertFlagged(Edit(file, d => AddMarkup(d, PdfMarkupKind.Highlight, popup: true)));
    }

    [Fact]
    public void CertifiedLevel3DoesNotCheckMarkup()
    {
        byte[] file = SignedPdf.SignWith(SignedPdf.BaseFile(new SignedPdf.Options { CertifyLevel = 3 }, out _), Pki.RsaSigner, new CmsSpec { Cades = false });
        AssertNotChecked(Edit(file, d => AddMarkup(d, PdfMarkupKind.Highlight, popup: true)));
    }
}
