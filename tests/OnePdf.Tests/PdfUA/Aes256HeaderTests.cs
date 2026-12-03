using System.Diagnostics;
using System.Text;
using OnePdf.Tests.PdfA;

namespace OnePdf.Tests.PdfUA;

/// <summary>
/// ISO 14289-1 6.1: a PDF/UA-1 file has a %PDF-1.n header, so a PDF/UA-1 save with new AES-256 encryption is written as PDF 1.7 and
/// declares the Adobe AES-256 extension (level 8) instead of the PDF 2.0 stamp.
/// </summary>
[Collection("PdfUA structure and veraPDF")]
public class Aes256HeaderTests
{
    private static byte[] Input() => File.ReadAllBytes(Path.Combine(OnePdf.Tests.Writing.WriterSupport.Root(), "testdata", "repros", "pdfua-tagged-unencrypted.pdf"));

    private static byte[] Save(PdfUAPart part, PdfCipher cipher, bool ua = true)
    {
        using PdfDocument doc = Editable(Input());
        using var ms = new MemoryStream();
        doc.Save(ms, new PdfSaveOptions
        {
            PdfUA = ua ? new PdfUAOptions { Part = part } : null,
            Encryption = PdfEncryptionAction.Set,
            NewEncryption = new PdfEncryptionOptions { Cipher = cipher, UserPassword = "", OwnerPassword = "owner", Permissions = PdfPermissions.All },
        });
        return ms.ToArray();
    }

    private static PdfDocument Editable(byte[] pdf) => PdfDocument.Open(pdf, new PdfOpenOptions { AllowEditing = true });

    private static string Header(byte[] pdf) => Encoding.ASCII.GetString(pdf, 0, 8);

    [Fact]
    public void PdfUA1WithAes256IsPdf17WithTheAdobeExtension()
    {
        byte[] pdf = Save(PdfUAPart.Part1, PdfCipher.Aes256);
        Assert.Equal("%PDF-1.7", Header(pdf));
        foreach (string pw in new[] { "", "owner" })
        {
            using PdfDocument d = PdfDocument.Open(pdf, new PdfOpenOptions { Password = pw });
            Assert.Single(d.Pages);
            PdfDictionary adbe = d.Catalog.GetDictionary("Extensions")!.GetDictionary("ADBE")!;
            Assert.Equal("1.7", adbe.GetName("BaseVersion"));
            Assert.Equal(8, adbe.GetInt("ExtensionLevel"));
        }

        using PdfDocument anon = PdfDocument.Open(pdf);
        Assert.Single(anon.Pages);
    }

    [Fact]
    public void PdfUA1WithAes256PassesVeraPdfAndQpdf()
    {
        byte[] pdf = Save(PdfUAPart.Part1, PdfCipher.Aes256);
        if (VeraPdf.Path is not null)
        {
            Assert.Empty(VeraPdf.Validate(pdf, "ua1"));
        }

        string? qpdf = Environment.GetEnvironmentVariable("QPDF");
        if (qpdf is not null && File.Exists(qpdf))
        {
            string file = Path.Combine(Path.GetTempPath(), "aes256-ua1-" + Guid.NewGuid().ToString("N") + ".pdf");
            File.WriteAllBytes(file, pdf);
            try
            {
                foreach (string pw in new[] { "", "owner" })
                {
                    var psi = new ProcessStartInfo(qpdf, ["--check", "--password=" + pw, file]) { RedirectStandardOutput = true, RedirectStandardError = true };
                    using Process p = Process.Start(psi)!;
                    string all = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                    p.WaitForExit();
                    Assert.True(p.ExitCode == 0, all);
                }
            }
            finally
            {
                File.Delete(file);
            }
        }
    }

    [Fact]
    public void OtherCombinationsKeepTheirHeaders()
    {
        Assert.Equal("%PDF-1.7", Header(Save(PdfUAPart.Part1, PdfCipher.Aes128)));
        Assert.Equal("%PDF-2.0", Header(Save(PdfUAPart.Part2, PdfCipher.Aes256)));
        Assert.Equal("%PDF-2.0", Header(Save(PdfUAPart.Part1, PdfCipher.Aes256, ua: false)));
    }
}
