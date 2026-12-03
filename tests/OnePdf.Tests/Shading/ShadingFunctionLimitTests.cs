using System.Text;
using OnePdf.Tests.Content;

namespace OnePdf.Tests.Shading;

/// <summary>A Type 4 function inside a shading is held to <see cref="PdfLimits.MaxType4Operations"/> and says so when it is stopped (ISO 32000-2 7.10.5).</summary>
public class ShadingFunctionLimitTests
{
    private static (PdfDocument Doc, PdfShading Shading) Open(int multiplications, long limit, bool strict = false)
    {
        string program = "{ " + string.Concat(Enumerable.Repeat("1 mul ", multiplications)) + "dup dup }";
        byte[] file = TestPdf.Build(
            "/S sh",
            "/Resources << /Shading << /S 6 0 R >> >>",
            b =>
            {
                b.Obj(6, "<< /ShadingType 2 /ColorSpace /DeviceRGB /Coords [0 0 100 0] /Function 7 0 R >>");
                b.Stream(7, "/FunctionType 4 /Domain [0 1] /Range [0 1 0 1 0 1]", Encoding.Latin1.GetBytes(program));
            },
            objects: 8);
        var options = new PdfOpenOptions { Strict = strict, Limits = PdfLimits.Default with { MaxType4Operations = limit } };
        PdfDocument doc = PdfDocument.Open(file, options);
        PdfShading sh = Assert.IsType<PdfShading>(ShadingKit.FirstShading(doc));
        return (doc, sh);
    }

    [Fact]
    public void AShadingFunctionPastTheLimitIsFlaggedAndReported()
    {
        (PdfDocument doc, PdfShading sh) = Open(200, 20);
        using (doc)
        {
            Assert.False(sh.FunctionLimitExceeded);
            var color = new double[3];
            Assert.True(sh.EvaluateAt(50, 0, color));
            Assert.True(sh.FunctionLimitExceeded);
            Assert.Contains(doc.Diagnostics, d => d.Message.Contains("shading function ran past the limit of 20 operations"));
            int count = doc.Diagnostics.Count(d => d.Message.Contains("shading function ran past"));
            sh.Evaluate([0.2], color);
            Assert.Equal(count, doc.Diagnostics.Count(d => d.Message.Contains("shading function ran past")));
        }
    }

    [Fact]
    public void AShadingFunctionWithinTheLimitIsNotFlagged()
    {
        (PdfDocument doc, PdfShading sh) = Open(200, 100_000);
        using (doc)
        {
            Assert.True(sh.EvaluateAt(50, 0, new double[3]));
            Assert.False(sh.FunctionLimitExceeded);
            Assert.DoesNotContain(doc.Diagnostics, d => d.Message.Contains("shading function"));
        }
    }

    [Fact]
    public void AStrictDocumentRefusesAShadingFunctionPastTheLimit()
    {
        (PdfDocument doc, PdfShading sh) = Open(200, 20, strict: true);
        using (doc)
        {
            Assert.ThrowsAny<PdfException>(() => sh.EvaluateAt(50, 0, new double[3]));
        }
    }
}
