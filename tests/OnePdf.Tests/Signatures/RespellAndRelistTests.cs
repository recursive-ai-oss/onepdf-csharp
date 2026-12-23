using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace OnePdf.Tests.Signatures;

/// <summary>Values respelled, appearances removed, additions that depend on a missing object, and signed entries listed again.</summary>
public class RespellAndRelistTests
{
    private const string Helvetica = "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>";

    private static readonly TestPki Pki = TestPki.Shared;

    private static string Stream(string data, string extra = "") => $"<< /Length {data.Length}{extra} >>\nstream\n{data}\nendstream";

    private static string Appearance(string data, string extra = "") =>
        Stream(data, $" /Type /XObject /Subtype /Form /BBox [0 0 220 30] /Resources << /Font << /F1 {Helvetica} >>{extra} >>");

    private static string Page(string annots) =>
        $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 7 0 R /Resources << /Font << /F1 {Helvetica} >> >> /Annots [{annots}] >>";

    private static string Form(string fields) =>
        $"<< /Fields [{fields}] /SigFlags 3 /DA (/Helv 0 Tf 0 g) /DR << /Font << /Helv {Helvetica} >> >> >>";

    private static byte[] Signed(int? level, params (int Number, string Body)[] objects) => SignedPdf.SignWith(
        SignedPdf.BaseFile(new SignedPdf.Options { TextFields = false, CertifyLevel = level, ExtraObjects = objects.ToDictionary(static o => o.Number, static o => o.Body) }, out _),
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

    private static string Widget(string entries) => $"<< /Type /Annot /Subtype /Widget /Rect [40 100 260 130] /P 3 0 R /F 4 {entries} >>";

    [Theory]
    [InlineData("utf16-escape", "<FEFF003100300030>", "<FEFF001B003900390039003900390039 0020001B003100300030>", "")]
    [InlineData("utf16-escape-readonly", "<FEFF003100300030>", "<FEFF001B003900390039003900390039 0020001B003100300030>", "/Ff 1")]
    [InlineData("pdfdoc-to-utf16", "(100)", "<FEFF003100300030>", "")]
    [InlineData("utf8-to-utf16", "<EFBBBF313030>", "<FEFF003100300030>", "")]
    [InlineData("undefined-bytes", "<319F>", "<31AD>", "")]
    public void ValueRespelled(string name, string before, string after, string flags)
    {
        string Field(string value) => Widget($"/FT /Tx /T (Amount) {flags} /V {value} /DA (/Helv 10 Tf 0 g)");
        byte[] signed = Signed(null, (3, Page("4 0 R 30 0 R")), (5, Form("4 0 R 30 0 R")), (30, Field(before)));
        NeverValid("respell-" + name, signed, Update(signed, (30, Field(after))));
    }

    [Theory]
    [InlineData("merged")]
    [InlineData("kid")]
    [InlineData("merged-as-off")]
    public void AppearanceOfAnUnsignedSignatureFieldRemoved(string name)
    {
        string With(string ap) => name == "kid"
            ? $"<< /Type /Annot /Subtype /Widget /Parent 32 0 R /Rect [40 100 260 130] /P 3 0 R /F 4 {ap} >>"
            : Widget($"/FT /Sig /T (S) {ap}");
        string field = name == "kid" ? "32 0 R" : "30 0 R";
        byte[] signed = Signed(null, (3, Page("4 0 R 30 0 R")), (5, Form("4 0 R " + field)), (30, With("/AP << /N 31 0 R >>")),
            (31, Appearance("BT /F1 18 Tf 2 8 Td (Not approved) Tj ET")), (32, "<< /FT /Sig /T (S) /Kids [30 0 R] >>"));
        NeverValid("sig-appearance-removed-" + name, signed, Update(signed, (30, With(string.Empty))));
    }

    // An addition judged through a reference to an object that only a later update defines.
    [Theory]
    [InlineData("popup-open", "/Subtype /Popup /Rect [0 0 300 300] /Open 150 0 R", "true")]
    [InlineData("link-border", "/Subtype /Link /Rect [0 0 300 300] /C [1 0 0] /BS 150 0 R", "<< /W 20 >>")]
    [InlineData("widget-value", "/Subtype /Widget /FT /Tx /T (N) /Rect [40 100 260 130] /V 150 0 R /DA (/Helv 18 Tf 0 g)", "(PAY 900)")]
    [InlineData("widget-ap", "/Subtype /Widget /FT /Tx /T (N) /Rect [40 100 260 130] /AP 150 0 R", "<< /N 151 0 R >>")]
    [InlineData("widget-rect", "/Subtype /Widget /FT /Tx /T (N) /Rect 150 0 R /AP << /N 151 0 R >>", "[40 100 260 130]")]
    public void AdditionThatALaterUpdateCompletes(string name, string entries, string later)
    {
        byte[] signed = Signed(3);
        bool widget = entries.Contains("/Widget", StringComparison.Ordinal);
        var first = new List<(int, string)>
        {
            (3, Page("4 0 R 40 0 R")),
            (40, $"<< /Type /Annot /P 3 0 R /F 4 {entries} >>"),
            (151, Appearance("BT /F1 18 Tf 2 8 Td (PAY 900) Tj ET")),
        };
        if (widget)
        {
            first.Add((5, Form("4 0 R 40 0 R")));
        }

        NeverValid("completed-later-" + name, signed, Update(Update(signed, [.. first]), (150, later)));
    }

    // Each listing paints the signed annotation once more.
    [Theory]
    [InlineData("highlight")]
    [InlineData("highlight-once")]
    [InlineData("signature-widget")]
    [InlineData("stamp")]
    public void SignedAnnotationListedAgain(string name)
    {
        const string half = "/ExtGState << /G << /ca 0.3 >> >>";
        const string cover = "/G gs 0 g 0 0 220 30 re f";
        (string body, string appearance) = name switch
        {
            "highlight" or "highlight-once" => ("<< /Type /Annot /Subtype /Highlight /Rect [18 196 100 214] /QuadPoints [18 214 100 214 18 196 100 196] /F 4 /C [0.6 0.6 0.6] >>", "<< >>"),
            "signature-widget" => ("<< /Type /Annot /Subtype /Widget /FT /Sig /T (Sig1) /Rect [10 196 120 214] /P 3 0 R /F 132 /V 6 0 R /AP << /N 31 0 R >> >>", Appearance(cover, " " + half)),
            _ => ("<< /Type /Annot /Subtype /Stamp /Rect [10 196 120 214] /F 4 /AP << /N 31 0 R >> >>", Appearance(cover, " " + half)),
        };
        int number = name == "signature-widget" ? 4 : 30;
        string once = name == "signature-widget" ? "4 0 R" : "4 0 R 30 0 R";
        byte[] signed = Signed(3, (3, Page(once)), (number, body), (31, appearance));
        NeverValid("listed-again-" + name, signed, Update(signed, (3, Page(once + string.Concat(Enumerable.Repeat($" {number} 0 R", name == "highlight-once" ? 1 : 12))))));
    }
}
