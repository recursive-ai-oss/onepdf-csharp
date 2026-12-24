using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace OnePdf.Tests.Signatures;

/// <summary>Additions that pass for drawing nothing, or for staying inside a box, although some viewer draws them.</summary>
public class ShowsNothingTests
{
    private const string Helvetica = "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>";

    private static readonly TestPki Pki = TestPki.Shared;

    private static string Stream(string data, string extra = "") => $"<< /Length {data.Length}{extra} >>\nstream\n{data}\nendstream";

    private static string Page(string annots) =>
        $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 7 0 R /Resources << /Font << /F1 {Helvetica} >> >> /Annots [{annots}] >>";

    private static string Form(string fields) =>
        $"<< /Fields [{fields}] /SigFlags 3 /DA (/Helv 0 Tf 0 g) /DR << /Font << /Helv {Helvetica} >> >> >>";

    private static byte[] Signed(params (int Number, string Body)[] objects) => Signed(null, objects);

    private static byte[] Signed(int? level, params (int Number, string Body)[] objects) => SignedPdf.SignWith(
        SignedPdf.BaseFile(new SignedPdf.Options { TextFields = false, CertifyLevel = level, ExtraObjects = objects.ToDictionary(static o => o.Number, static o => o.Body) }, out _),
        Pki.RsaSigner, new CmsSpec { Cades = false });

    private static byte[] Update(byte[] file, IEnumerable<(int Number, string Body)> objects) =>
        SignedPdf.Append(file, objects.ToDictionary(static o => o.Number, static o => o.Body), 1000);

    private static void NeverValid(string name, byte[] signed, byte[] updated)
    {
        if (Environment.GetEnvironmentVariable("ONEPDF_CASE_DUMP") is { Length: > 0 } folder)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder, name + ".signed.pdf"), signed);
            File.WriteAllBytes(Path.Combine(folder, name + ".updated.pdf"), updated);
            File.WriteAllBytes(Path.Combine(folder, "test-root.cer"), Pki.RootAnchor.RawData);
        }

        Assert.True(SignedPdf.VerifyOne(signed).IsValid);
        PdfSignatureVerification v = SignedPdf.VerifyOne(updated);
        Assert.Equal(PdfCheckStatus.Valid, v.SignatureCheck);
        Assert.True(!v.IsValid, $"{name}: reported valid, {v.Coverage}, [{string.Join("; ", v.Changes.Select(static c => $"{c.ObjectNumber} {c.Description}"))}]");
    }

    private static string Appearance(string data, string box) =>
        Stream(data, $" /Type /XObject /Subtype /Form{box} /Resources << /Font << /F1 {Helvetica} >> >>");

    // Some viewers draw the letters of an appearance even where /Rect is a point: one annotation per letter spells anything anywhere.
    [Fact]
    public void AnnotationsOnPointsThatSpellText()
    {
        byte[] signed = Signed(3);
        var objects = new List<(int, string)>();
        var refs = new List<string>();
        for (int i = 0; i < 6; i++)
        {
            refs.Add($"{40 + (2 * i)} 0 R");
            objects.Add((40 + (2 * i), $"<< /Type /Annot /Subtype /Stamp /Rect [{40 + (28 * i)} 100 {40 + (28 * i)} 100] /F 4 /AP << /N {41 + (2 * i)} 0 R >> >>"));
            objects.Add((41 + (2 * i), Appearance($"BT /F1 30 Tf 2 8 Td ({"PAY900"[i]}) Tj ET", " /BBox [0 0 30 40]")));
        }

        objects.Add((3, Page("4 0 R " + string.Join(" ", refs))));
        NeverValid("points-spell-text", signed, Update(signed, objects));
    }

    // Viewers follow /Parent further than 32 steps.
    [Theory]
    [InlineData(40)]
    [InlineData(200)]
    public void NewFieldWhoseValueIsFarUpItsParents(int depth)
    {
        byte[] signed = Signed();
        var objects = new List<(int, string)>
        {
            (3, Page("4 0 R 40 0 R")),
            (5, Form($"4 0 R {99 + depth} 0 R")),
            (40, "<< /Type /Annot /Subtype /Widget /Rect [40 100 260 130] /P 3 0 R /F 4 /Parent 100 0 R >>"),
        };
        for (int i = 0; i < depth; i++)
        {
            string above = i < depth - 1 ? $"/Parent {101 + i} 0 R" : "/FT /Tx /T (top) /V (PAY 900)";
            objects.Add((100 + i, $"<< {above} /Kids [{(i == 0 ? 40 : 99 + i)} 0 R] >>"));
        }

        NeverValid($"deep-parent-{depth}", signed, Update(signed, objects));
    }

    // Without a usable /BBox some viewers neither scale nor clip the appearance, so a fill draws outside its field.
    [Fact]
    public void FillWhoseAppearanceHasNoBoundingBox()
    {
        const string widget = "<< /Type /Annot /Subtype /Widget /FT /Tx /T (N) /Rect [20 20 60 40] /P 3 0 R /F 4 /DA (/Helv 10 Tf 0 g)";
        byte[] signed = Signed((3, Page("4 0 R 30 0 R")), (5, Form("4 0 R 30 0 R")), (30, widget + " >>"));
        NeverValid("fill-outside-box", signed, Update(signed,
            [(30, widget + " /V (x) /AP << /N 32 0 R >> >>"), (32, Appearance("BT /F1 30 Tf 20 200 Td (PAY 900) Tj ET", string.Empty))]));
    }

    // A field without a box shows nothing, but its script runs when the page is shown.
    [Fact]
    public void NewFieldWithoutAreaThatCarriesAScript()
    {
        byte[] signed = Signed();
        NeverValid("new-field-script", signed, Update(signed,
        [
            (3, Page("4 0 R 40 0 R")),
            (5, Form("4 0 R 40 0 R")),
            (40, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (New) /Rect [0 0 0 0] /P 3 0 R /F 4 /AA << /PV << /S /JavaScript /JS (this.getField('Sig1').display = display.hidden;) >> >> >>"),
        ]));
    }

    [Theory]
    [InlineData("extensions", "/Extensions << /ADBE << /BaseVersion /1.7 /ExtensionLevel 8 /AA << >> >> >>")]
    [InlineData("perms", "/Perms << /DocMDP 6 0 R /UR3 6 0 R >>")]
    [InlineData("oc", "/OCProperties << /OCGs [] /D << >> >>")]
    [InlineData("viewer", "/ViewerPreferences << /HideToolbar true >>")]
    [InlineData("open", "/OpenAction << /S /JavaScript /JS (1) >>")]
    [InlineData("names", "/Names << /JavaScript << /Names [(a) << /S /JavaScript /JS (1) >>] >> >>")]
    [InlineData("actions", "/AA << /WC << /S /JavaScript /JS (1) >> >>")]
    public void CatalogEntryAddedAfterSigning(string name, string entry)
    {
        byte[] signed = Signed(3);
        NeverValid("catalog-" + name, signed, Update(signed, [(1, $"<< /Type /Catalog /Pages 2 0 R /AcroForm 5 0 R {(name == "perms" ? string.Empty : "/Perms << /DocMDP 6 0 R >>")} {entry} >>")]));
    }

    // Shows nothing, and its script runs as soon as the page is shown.
    [Fact]
    public void NewLinkWithoutBorderThatCarriesAScript()
    {
        byte[] signed = Signed(3);
        NeverValid("new-link-script", signed, Update(signed,
        [
            (3, Page("4 0 R 40 0 R")),
            (40, "<< /Type /Annot /Subtype /Link /Rect [0 0 300 300] /Border [0 0 0] /AA << /PV << /S /JavaScript /JS (this.getField('Sig1').display = display.hidden;) >> >> >>"),
        ]));
    }

}
