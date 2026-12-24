using System.Text;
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
    private const bool NewFieldsForbidden = false;

    private const string All1 = "/Lock << /Type /SigFieldLock /Action /All /P 1 >>";
    private const string IncludeName1 = "/Lock << /Type /SigFieldLock /Action /Include /Fields [(Name)] /P 1 >>";
    private const string All = "/Lock << /Type /SigFieldLock /Action /All >>";
    private const string IncludeName = "/Lock << /Type /SigFieldLock /Action /Include /Fields [(Name)] >>";
    private const string ExcludeOther = "/Lock << /Type /SigFieldLock /Action /Exclude /Fields [(Other)] >>";
    private const string IncludeSig2 = "/Lock << /Type /SigFieldLock /Action /Include /Fields [(Sig2)] >>";
    private const string IncludeName2 = "/Lock << /Type /SigFieldLock /Action /Include /Fields [(Name)] /P 2 >>";
    private const string IncludeName3 = "/Lock << /Type /SigFieldLock /Action /Include /Fields [(Name)] /P 3 >>";

    internal static byte[] Signed(string lockEntry, int? certify = null, bool permissions = true)
    {
        var options = new SignedPdf.Options { ExtraFieldEntries = lockEntry, CertifyLevel = certify };
        byte[] unsigned = SignedPdf.BaseFile(options, out _);
        if (!permissions)
        {
            // The certification is then declared by the signature alone, so a later signature does not see it.
            int at = unsigned.AsSpan().IndexOf("/Perms"u8);
            "/Perm_"u8.CopyTo(unsigned.AsSpan(at));
        }

        byte[] file = SignedPdf.SignWith(unsigned, TestPki.Shared.RsaSigner, new CmsSpec());
        Assert.True(SignedPdf.VerifyOne(file, Trust).IsValid);
        return file;
    }

    // Does one thing to the document and writes it; what was written is in the stream even when the call throws.
    internal static void Do(PdfDocument doc, string action, MemoryStream output, bool breaking)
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

    // Only the newest signature that still counts is compared, so it has to see what the older ones and the certification forbid.
    [Theory]
    [InlineData(IncludeName, null, "sign", "fill-name", true)]
    [InlineData(IncludeName, null, "sign", "fill-other", false)]
    [InlineData("", 2, "sign", "markup", true)]
    [InlineData("", 2, "sign", "rotate", true)]
    [InlineData("", 2, "sign", "fill-other", false)]
    [InlineData("", 2, "sign-unlisted", "markup", true)]
    [InlineData("", 2, "sign-unlisted", "rotate", true)]
    [InlineData(IncludeName1, null, "timestamp", "fill-name", true)]
    [InlineData(IncludeName1, null, "timestamp", "fill-other", true)]
    [InlineData(IncludeName1, null, "timestamp", "markup", true)]
    [InlineData(IncludeName, null, "sign-lock-other", "fill-name", true)]
    [InlineData(IncludeName, null, "sign-lock-other", "fill-other", true)]
    [InlineData(IncludeName, null, "sign-damaged", "fill-name", true)]
    [InlineData("", 2, "sign-damaged", "rotate", true)]
    [InlineData(IncludeName, null, "sign-damaged", "fill-other", false)]
    public void ANewerSignatureDoesNotHideAnOlderProtection(string lockEntry, int? certify, string newer, string action, bool refused)
    {
        byte[] first = Signed(lockEntry, certify, permissions: newer != "sign-unlisted");
        using var second = new MemoryStream();
        using (PdfDocument doc = Editable(first))
        {
            if (newer == "timestamp")
            {
                doc.AddDocumentTimestamp(second, new TestTsa().Callback);
            }
            else
            {
                var options = new PdfSigningOptions
                {
                    FieldName = "Newer",
                    FieldLock = newer == "sign-lock-other" ? new PdfSignatureLock(PdfLockAction.Include, ["Other"], null) : null,
                };
                doc.Sign(second, Credential(TestPki.Shared.EcSigner), options);
            }
        }

        byte[] signed = second.ToArray();
        if (newer == "sign-damaged")
        {
            // A byte of the newer signature itself, so that it no longer verifies and says nothing about later updates.
            int hex = signed.AsSpan().LastIndexOf("/Contents<"u8) + "/Contents<".Length;
            int end = hex + signed.AsSpan(hex).IndexOf((byte)'>');
            while (signed[end - 1] == (byte)'0')
            {
                end--;
            }

            signed[end - 8] = signed[end - 8] == (byte)'1' ? (byte)'2' : (byte)'1';
            using PdfDocument damaged = PdfDocument.Open(signed);
            PdfSignatureVerification newest = damaged.VerifySignatures(Trust).Signatures.First(static s => s.Signature.FieldName == "Newer");
            Assert.False(newest.IsValid);
        }

        using var output = new MemoryStream();
        using (PdfDocument doc = Editable(signed))
        {
            if (refused)
            {
                PdfSigningException e = Assert.Throws<PdfSigningException>(() => Do(doc, action, output, breaking: false));
                Assert.Equal(PdfSigningError.CertificationForbidsChanges, e.Reason);
                Assert.Equal(0, output.Length);
            }
            else
            {
                Do(doc, action, output, breaking: false);
                Assert.True(output.Length > signed.Length);
            }
        }
    }

    [Fact]
    public void AWidgetMovedToAnotherPageIsNotTakenForRemoved()
    {
        byte[] signed = Signed(All);
        using var output = new MemoryStream();
        using (PdfDocument doc = Editable(signed))
        {
            doc.InsertBlankPage(1, 200, 200);
            doc.MovePage(1, 0);
            doc.SaveIncremental(output);
        }

        Assert.True(output.Length > signed.Length);
    }

    // A locked field's parts may be objects of their own; a font they use is shared and does not count as part of it.
    [Theory]
    [InlineData(30, true)]
    [InlineData(32, true)]
    [InlineData(34, true)]
    [InlineData(36, false)]
    public void AChangeToAPartOfALockedFieldIsRefused(int number, bool refused)
    {
        static string Stream(string data, string extra) =>
            $"<< /Length {data.Length} /Type /XObject /Subtype /Form /BBox [0 0 90 20]{extra} >>\nstream\n{data}\nendstream";
        var options = new SignedPdf.Options
        {
            ExtraFieldEntries = IncludeName,
            ExtraObjects = new Dictionary<int, string>
            {
                [8] = "<< /Type /Annot /Subtype /Widget /FT /Tx /T (Name) /Rect 30 0 R /P 3 0 R /F 4 /V (initial) /MK 32 0 R /AP << /N 33 0 R >> >>",
                [30] = "[10 100 100 120]",
                [32] = "<< /BG [1 1 1] >>",
                [33] = Stream("/X Do", " /Resources << /XObject << /X 34 0 R >> >>"),
                [34] = Stream("BT /F 10 Tf 2 5 Td (initial) Tj ET", " /Resources << /Font << /F 36 0 R >> >>"),
                [36] = "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
            },
        };
        byte[] signed = SignedPdf.SignWith(SignedPdf.BaseFile(options, out _), TestPki.Shared.RsaSigner, new CmsSpec());
        using PdfDocument doc = Editable(signed);
        switch (number)
        {
            case 30:
                var rectangle = new PdfArray();
                foreach (int v in (int[])[10, 200, 200, 240])
                {
                    rectangle.Add(new PdfInteger(v));
                }

                doc.SetObject(number, rectangle);
                break;
            case 32:
                doc.SetObject(number, new PdfDictionary());
                break;
            case 34:
                ((PdfStream)doc.GetObject(number)!).SetData("BT /F 10 Tf 2 5 Td (changed) Tj ET"u8);
                break;
            default:
                ((PdfDictionary)doc.GetObject(number)!).Set("BaseFont", new PdfName("Courier"));
                break;
        }

        using var output = new MemoryStream();
        if (refused)
        {
            Assert.Throws<PdfSigningException>(() => doc.SaveIncremental(output));
            Assert.Equal(0, output.Length);
        }
        else
        {
            doc.SaveIncremental(output);
            Assert.True(output.Length > signed.Length);
        }
    }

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

    private static void AssertRiskMatches(PdfDocument written, MemoryStream output)
    {
        using PdfDocument check = PdfDocument.Open(output.ToArray());
        PdfSignatureCoverage coverage = check.VerifySignatures().Signatures.First(static s => s.Signature.FieldName == "Sig1").Coverage;
        bool good = coverage is PdfSignatureCoverage.WholeDocument or PdfSignatureCoverage.EarlierRevisionAllowedChanges;
        Assert.Equal(good ? [] : ["Sig1"], written.SignaturesAtRisk);
        Assert.Equal(good ? 0 : 1, written.Diagnostics.Count(static d => d.Message.Contains("its good result")));
    }

    [Theory]
    [InlineData("stamp")]
    [InlineData("flatten")]
    [InlineData("markup")]
    public void AnOrdinarySignatureIsNotRefusedButNamed(string action)
    {
        byte[] signed = Signed(string.Empty);
        using PdfDocument doc = PdfDocument.Open(signed, new PdfOpenOptions { AllowEditing = true, Strict = true });
        Assert.Empty(doc.SignaturesAtRisk);
        switch (action)
        {
            case "stamp":
                doc.AddTextStamp("DRAFT", doc.AddStandardFont("Helvetica"), 24);
                break;
            case "flatten":
                doc.Flatten();
                break;
            default:
                doc.Pages[0].AddMarkupAnnotation(new PdfMarkupAnnotationOptions
                {
                    Kind = PdfMarkupKind.Highlight,
                    Quads = [PdfMarkupQuad.FromRectangle(new PdfRectangle(20, 195, 80, 212))],
                });
                break;
        }

        using var output = new MemoryStream();
        doc.SaveIncremental(output);
        Assert.Equal(["Sig1"], doc.SignaturesAtRisk);
        AssertRiskMatches(doc, output);

        // A signature that was already not good is not reported again.
        using PdfDocument again = Editable(output.ToArray());
        again.RotatePage(0, 90);
        again.SaveIncremental(Stream.Null);
        Assert.Empty(again.SignaturesAtRisk);
    }


    // A second definition of the page's content that the cross-reference table does not list.
    private static byte[] WithLeftover() => SignedPdf.SignWith(
        SignedPdf.BaseFile(new SignedPdf.Options { PreparedContent = true }, out _), TestPki.Shared.RsaSigner, new CmsSpec());

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASignatureThatALeftoverObjectVersionCostsIsNamed(bool strict)
    {
        byte[] signed = WithLeftover();
        using PdfDocument doc = PdfDocument.Open(signed, new PdfOpenOptions { AllowEditing = true, Strict = strict });
        using var output = new MemoryStream();
        doc.SaveIncremental(output);
        Assert.Equal(["Sig1"], doc.SignaturesAtRisk);
        doc.Sign(Stream.Null, Credential(TestPki.Shared.EcSigner), new PdfSigningOptions { FieldName = "New" });
        Assert.Equal(["Sig1"], doc.SignaturesAtRisk);
        PdfDiagnostic warning = Assert.Single(doc.Diagnostics, static d => d.Message.Contains("its good result"));
        Assert.Equal(PdfSeverity.Warning, warning.Severity);
        Assert.Contains("'Sig1'", warning.Message);

        using PdfDocument check = PdfDocument.Open(output.ToArray());
        Assert.Equal(PdfSignatureCoverage.Unknown, check.VerifySignatures(Trust).Signatures[0].Coverage);
    }

    [Fact]
    public void AFirstSignatureAndAFileWithoutSignaturesAreNotWarnedAbout()
    {
        byte[] unsigned = SignedPdf.BaseFile(new SignedPdf.Options { PreparedContent = true }, out _);
        unsigned = Encoding.Latin1.GetBytes(Encoding.Latin1.GetString(unsigned).Replace("/V 6 0 R", "        "));
        using PdfDocument doc = Editable(unsigned);
        doc.SaveIncremental(Stream.Null);
        doc.Sign(Stream.Null, Credential(TestPki.Shared.EcSigner), new PdfSigningOptions { FieldName = "Sig2" });
        Assert.Empty(doc.SignaturesAtRisk);
    }


    [Fact]
    public void EverySignatureThatLosesItsResultIsNamed()
    {
        using var second = new MemoryStream();
        using (PdfDocument doc = Editable(Signed(string.Empty)))
        {
            doc.Sign(second, Credential(TestPki.Shared.EcSigner), new PdfSigningOptions { FieldName = "Newer" });
            Assert.Empty(doc.SignaturesAtRisk);
        }

        using PdfDocument again = Editable(second.ToArray());
        again.RotatePage(0, 90);
        using var output = new MemoryStream();
        again.SaveIncremental(output);
        Assert.Equal(["Newer", "Sig1"], again.SignaturesAtRisk.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(2, "fill-other", false)]
    [InlineData(2, "rotate", true)]
    [InlineData(1, "timestamp", false)]
    public void TheWarningAlsoComesWithTheOptIn(int level, string action, bool warned)
    {
        using PdfDocument doc = Editable(Signed(string.Empty, level));
        using var output = new MemoryStream();
        Do(doc, action, output, breaking: true);
        Assert.Equal(warned ? ["Sig1"] : [], doc.SignaturesAtRisk);
    }

    [Fact]
    public void OnceASignatureIsLostOnlyAFewOlderOnesAreCompared()
    {
        byte[] signed = Signed(string.Empty);
        for (int i = 2; i <= 12; i++)
        {
            using var next = new MemoryStream();
            using (PdfDocument doc = Editable(signed))
            {
                doc.Sign(next, Credential(TestPki.Shared.EcSigner), new PdfSigningOptions { FieldName = $"Next{i}" });
                Assert.Empty(doc.SignaturesAtRisk);
            }

            signed = next.ToArray();
        }

        using PdfDocument last = Editable(signed);
        last.RotatePage(0, 90);
        last.SaveIncremental(Stream.Null);

        // The newest and eight older ones are compared; the last three are listed all the same.
        Assert.Equal(12, last.SignaturesAtRisk.Distinct().Count());
        Assert.Equal(9, last.Diagnostics.Count(static d => d.Message.StartsWith("What was written costs", StringComparison.Ordinal)));
        Assert.Equal(3, last.Diagnostics.Count(static d => d.Message.StartsWith("What was written may cost", StringComparison.Ordinal)));
    }

    // A new field is accepted for its own signature, which a placeholder and a signing call do not have yet when they are judged.
    [Theory]
    [InlineData(All, false)]
    [InlineData(ExcludeOther, false)]
    [InlineData(All1, true)]
    public void SigningIsJudgedByTheFinishedSignature(string lockEntry, bool refused)
    {
        byte[] signed = Signed(lockEntry);
        refused |= NewFieldsForbidden;
        foreach (string action in (string[])["sign-new", "placeholder"])
        {
            using var output = new MemoryStream();
            using PdfDocument doc = Editable(signed);
            if (refused)
            {
                Assert.Throws<PdfSigningException>(() => Do(doc, action, output, breaking: false));
                Assert.Equal(0, output.Length);
            }
            else
            {
                Do(doc, action, output, breaking: false);
                Assert.Empty(doc.SignaturesAtRisk);
            }
        }

        // A signer whose value does not verify makes a file the check refuses, so it is not written.
        using var broken = new MemoryStream();
        using PdfDocument last = Editable(signed);
        var credential = PdfSigningCredential.FromExternalSigner(TestPki.Shared.EcSigner, static _ => new byte[64]);
        Assert.ThrowsAny<PdfException>(() => last.Sign(broken, credential, new PdfSigningOptions { FieldName = "New" }));
        Assert.Equal(0, broken.Length);
    }

    // A new field that a lock covers is refused also when it holds no value, and when it has no name for the lock to list. The one
    // signature field that the call itself makes stays allowed.
    [Theory]
    [InlineData(All, "Tx", "nameless", true)]
    [InlineData(All, "Tx", "nameless-nowidget", true)]
    [InlineData(All, "Sig", "nameless", true)]
    [InlineData(All, "Sig", "nameless-nowidget", true)]
    [InlineData(All, "Sig", "named", true)]
    [InlineData(All, "Tx", "named", true)]
    [InlineData(All, "Tx", "group", true)]
    [InlineData(ExcludeOther, "Tx", "nameless", true)]
    [InlineData(ExcludeOther, "Tx", "nameless-nowidget", true)]
    [InlineData(ExcludeOther, "Sig", "nameless", true)]
    [InlineData(ExcludeOther, "Sig", "nameless-nowidget", true)]
    [InlineData(ExcludeOther, "Sig", "named", true)]
    [InlineData(ExcludeOther, "Tx", "named", true)]
    [InlineData(ExcludeOther, "Tx", "group", true)]
    [InlineData(IncludeName, "Tx", "nameless", false)]
    [InlineData(IncludeName, "Sig", "nameless", false)]
    [InlineData("", "Tx", "nameless", false)]
    [InlineData("", "Sig", "nameless", false)]
    public void ANewFieldThatALockCoversIsRefused(string lockEntry, string type, string shape, bool refused)
    {
        byte[] signed = Signed(lockEntry);
        foreach (string action in (string[])["nothing", "sign-new", "placeholder"])
        {
            using PdfDocument doc = Editable(signed);
            AddField(doc, type, shape);
            using var output = new MemoryStream();
            if (refused)
            {
                Assert.Throws<PdfSigningException>(() => Do(doc, action, output, breaking: false));
                Assert.Equal(0, output.Length);
            }
            else
            {
                Do(doc, action, output, breaking: false);
                Assert.True(output.Length > signed.Length);
            }
        }
    }

    private static void AddField(PdfDocument doc, string type, string shape)
    {
        var field = new PdfDictionary();
        field.SetEntry("FT", new PdfName(type));
        if (shape is "named" or "group")
        {
            field.SetEntry("T", PdfString.FromText("Added"));
        }

        bool widget = shape is "named" or "nameless" or "group";
        if (widget)
        {
            var rectangle = new PdfArray();
            for (int i = 0; i < 4; i++)
            {
                rectangle.Append(new PdfInteger(0));
            }

            field.SetEntry("Type", new PdfName("Annot"));
            field.SetEntry("Subtype", new PdfName("Widget"));
            field.SetEntry("Rect", rectangle);
            field.SetEntry("F", new PdfInteger(132));
        }

        PdfReference added = doc.AddObject(field);
        PdfReference listed = added;
        if (shape == "group")
        {
            var group = new PdfDictionary();
            group.SetEntry("T", PdfString.FromText("Group"));
            listed = doc.AddObject(group);
            field.SetEntry("Parent", listed);
            var kids = new PdfArray();
            kids.Append(added);
            group.SetEntry("Kids", kids);
        }

        doc.Catalog.GetDictionary("AcroForm")!.GetArray("Fields")!.Append(listed);
        if (widget)
        {
            doc.Pages[0].Dictionary.GetArray("Annots")!.Append(added);
        }
    }

    [Theory]
    [InlineData("save")]
    [InlineData("sign")]
    [InlineData("timestamp")]
    [InlineData("placeholder")]
    public void ACallThatThrowsNamesNoSignature(string call)
    {
        using PdfDocument doc = Editable(Signed(string.Empty));
        doc.RotatePage(0, 90);
        using var failing = new FailingStream();
        Assert.Throws<IOException>(() => Do(doc, call == "sign" ? "sign-new" : call == "save" ? "nothing" : call, failing, breaking: false));
        Assert.Empty(doc.SignaturesAtRisk);
        Assert.DoesNotContain(doc.Diagnostics, static d => d.Message.Contains("its good result"));

        doc.SaveIncremental(Stream.Null);
        Assert.Equal(["Sig1"], doc.SignaturesAtRisk);
        Assert.Throws<ArgumentNullException>(() => doc.SaveIncremental(null!));
        Assert.Empty(doc.SignaturesAtRisk);
        doc.SaveIncremental(Stream.Null);
        Assert.Throws<ArgumentNullException>(() => doc.Sign((Stream)null!, Credential(TestPki.Shared.EcSigner)));
        Assert.Empty(doc.SignaturesAtRisk);
    }

    private sealed class FailingStream : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("full");

        public override void Write(ReadOnlySpan<byte> buffer) => throw new IOException("full");
    }
}
