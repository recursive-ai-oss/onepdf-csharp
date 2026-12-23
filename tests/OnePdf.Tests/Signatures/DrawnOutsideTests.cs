using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace OnePdf.Tests.Signatures;

/// <summary>Allowed kinds of change that some viewer draws outside the box they belong to.</summary>
public class DrawnOutsideTests
{
    private const string Helvetica = "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>";

    private static readonly TestPki Pki = TestPki.Shared;

    private static string Stream(string data, string extra = "") => $"<< /Length {data.Length}{extra} >>\nstream\n{data}\nendstream";

    private static string Form(string data, string box = "[0 0 40 20]", string more = "") =>
        Stream(data, $" /Type /XObject /Subtype /Form /BBox {box} /Resources << /Font << /F1 {Helvetica} >>{more} >>");

    private static string Page(string annots) =>
        $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 7 0 R /Resources << /Font << /F1 {Helvetica} >> >> /Annots [{annots}] >>";

    private static string Fields(string fields) =>
        $"<< /Fields [{fields}] /SigFlags 3 /DA (/Helv 0 Tf 0 g) /DR << /Font << /Helv {Helvetica} >> >> >>";

    private static byte[] Signed(params (int Number, string Body)[] objects) => SignedPdf.SignWith(
        SignedPdf.BaseFile(new SignedPdf.Options { TextFields = false, ExtraObjects = objects.ToDictionary(static o => o.Number, static o => o.Body) }, out _),
        Pki.RsaSigner, new CmsSpec { Cades = false });

    private static byte[] Update(byte[] file, params (int Number, string Body)[] objects) =>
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

    // An empty 40 by 20 field in a corner is filled; the appearance lands on the page's text.
    [Theory]
    [InlineData("restore-below-start")] // Restores past the state that holds the field's clip and position.
    [InlineData("restore-in-nested-form")]
    [InlineData("huge-bbox")] // A box so large that it overflows; some viewers then neither scale nor clip.
    public void FillThatDrawsOutsideItsField(string name)
    {
        const string widget = "<< /Type /Annot /Subtype /Widget /FT /Tx /T (N) /Rect [200 20 240 40] /P 3 0 R /F 4 /DA (/Helv 10 Tf 0 g)";
        const string over = "Q 1 0 0 -1 0 0 cm 1 g 0 -125 200 45 re f 0 g BT /F1 30 Tf 20 -105 Td (Pay 900) Tj ET";
        byte[] signed = Signed((3, Page("4 0 R 30 0 R")), (5, Fields("4 0 R 30 0 R")), (30, widget + " >>"));
        const string huge = "99999999999999999999";
        (string appearance, string inner) = name switch
        {
            "restore-below-start" => (Form(over), Form(string.Empty)),
            "restore-in-nested-form" => (Form("/Fm Do", more: " /XObject << /Fm 33 0 R >>"), Form("Q Q Q " + over)),
            _ => (Form("BT /F1 30 Tf -180 100 Td (PAY 900) Tj ET", $"[-{huge} -{huge} {huge} {huge}]"), Form(string.Empty)),
        };
        NeverValid("fill-" + name, signed, Update(signed, (30, widget + " /V (x) /AP << /N 32 0 R >> >>"), (32, appearance), (33, inner)));
    }

    // Some viewers draw a flag of their own, as large as the box, over an unsigned signature field whatever its appearance is.
    [Theory]
    [InlineData("empty-stream", " /AP << /N 41 0 R >>")]
    [InlineData("empty-dictionary", " /AP << >>")]
    public void NewUnsignedSignatureFieldWithABox(string name, string appearance)
    {
        byte[] signed = Signed();
        NeverValid("new-sig-field-" + name, signed, Update(signed,
            (3, Page("4 0 R 40 0 R")),
            (5, Fields("4 0 R 40 0 R")),
            (40, $"<< /Type /Annot /Subtype /Widget /FT /Sig /T (New) /Rect [0 0 300 300] /P 3 0 R /F 4{appearance} >>"),
            (41, Form(string.Empty, "[0 0 300 300]"))));
    }

    // The "on" look was never seen at signing; switching the box on lets it paint over the page.
    [Fact]
    public void CheckBoxWhoseOnLookDrawsOutsideItsField()
    {
        const string widget = "<< /Type /Annot /Subtype /Widget /FT /Btn /T (C) /Rect [200 20 240 40] /P 3 0 R /F 4 /AP << /N << /Off 31 0 R /Yes 32 0 R >> >>";
        const string on = "Q 1 0 0 -1 0 0 cm 1 g 0 -125 200 45 re f 0 g BT /F1 30 Tf 20 -105 Td (Pay 900) Tj ET";
        byte[] signed = Signed((3, Page("4 0 R 30 0 R")), (5, Fields("4 0 R 30 0 R")), (30, widget + " /V /Off /AS /Off >>"), (31, Form(string.Empty)), (32, Form(on)));
        NeverValid("check-on-look", signed, Update(signed, (30, widget + " /V /Yes /AS /Yes >>")));
    }

}
