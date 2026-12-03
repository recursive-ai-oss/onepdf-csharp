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
    // veraPDF's own AES-256 reader now and then fails to decrypt a string of a file that qpdf and OnePDF read correctly (the ciphertext
    // decrypts to the right text with an independent AES implementation); it shows up as spurious 7.2-29, 5-1 and 7.1-9 findings and
    // a "Can't decrypt" line in its log. Such a run says nothing about the file, so it is repeated with a fresh key.
    private static List<string> ValidateUa1(Func<byte[]> make)
    {
        List<string> found = [];
        for (int attempt = 0; attempt < 6; attempt++)
        {
            found = VeraPdf.Validate(make(), "ua1");
            if (found.Count == 0 || VeraPdf.LastLog?.Contains("decrypt", StringComparison.OrdinalIgnoreCase) != true)
            {
                break;
            }
        }

        return found;
    }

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
            Assert.Empty(ValidateUa1(() => Save(PdfUAPart.Part1, PdfCipher.Aes256)));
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

    private static byte[] KeepSave(byte[] encrypted, PdfSaveOptions? opts = null)
    {
        using PdfDocument doc = PdfDocument.Open(encrypted, new PdfOpenOptions { AllowEditing = true, Password = "owner" });
        using var ms = new MemoryStream();
        doc.Save(ms, opts ?? new PdfSaveOptions { PdfUA = new PdfUAOptions() });
        return ms.ToArray();
    }

    [Fact]
    public void KeepingAnAes256FileUnderPdfUA1WritesPdf17WithTheExtension()
    {
        // Our writer's plain AES-256 output is PDF 2.0.
        byte[] aes256 = Save(PdfUAPart.Part1, PdfCipher.Aes256, ua: false);
        Assert.Equal("%PDF-2.0", Header(aes256));

        byte[] pdf = KeepSave(aes256);
        Assert.Equal("%PDF-1.7", Header(pdf));
        foreach (string pw in new[] { "", "owner" })
        {
            using PdfDocument d = PdfDocument.Open(pdf, new PdfOpenOptions { Password = pw });
            Assert.Single(d.Pages);
            Assert.Equal(8, d.Catalog.GetDictionary("Extensions")!.GetDictionary("ADBE")!.GetInt("ExtensionLevel"));
        }

        if (VeraPdf.Path is not null)
        {
            Assert.Empty(ValidateUa1(() => KeepSave(Save(PdfUAPart.Part1, PdfCipher.Aes256, ua: false))));
        }
    }

    [Fact]
    public void APlainPdf20FileUnderPdfUA1WritesPdf17()
    {
        string text = Encoding.Latin1.GetString(Input()).Replace("%PDF-1.7", "%PDF-2.0", StringComparison.Ordinal);
        byte[] pdf2 = Encoding.Latin1.GetBytes(text);
        Assert.Equal("%PDF-2.0", Header(pdf2));
        using PdfDocument doc = Editable(pdf2);
        using var ms = new MemoryStream();
        doc.Save(ms, new PdfSaveOptions { PdfUA = new PdfUAOptions() });
        Assert.Equal("%PDF-1.7", Header(ms.ToArray()));
    }

    [Fact]
    public void TheExtensionStaysInTheInstanceAfterAPdfUA1Save()
    {
        // The save prepares the open document in memory (as it does for the tagged marker and language), so the ADBE entry stays on
        // that instance; a later plain AES-256 save of it is PDF 2.0, where the entry is allowed and harmless.
        using PdfDocument doc = Editable(Input());
        using var first = new MemoryStream();
        doc.Save(first, new PdfSaveOptions { PdfUA = new PdfUAOptions(), Encryption = PdfEncryptionAction.Set, NewEncryption = new PdfEncryptionOptions { UserPassword = "", OwnerPassword = "owner" } });
        using var second = new MemoryStream();
        doc.Save(second, new PdfSaveOptions { Encryption = PdfEncryptionAction.Set, NewEncryption = new PdfEncryptionOptions { UserPassword = "", OwnerPassword = "owner" } });
        Assert.Equal("%PDF-2.0", Header(second.ToArray()));
        using PdfDocument d = PdfDocument.Open(second.ToArray());
        Assert.Single(d.Pages);
    }
}
