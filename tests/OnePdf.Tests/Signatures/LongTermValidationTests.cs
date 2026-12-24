using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace OnePdf.Tests.Signatures;

/// <summary>Updates that raise a signature to long-term validation, and changes dressed up as one.</summary>
public class LongTermValidationTests
{
    private const string Esic = "<< /BaseVersion /1.7 /ExtensionLevel 2 >>";
    private const string Adbe = "/ADBE << /BaseVersion /1.7 /ExtensionLevel 3 >>";

    private static readonly TestPki Pki = TestPki.Shared;

    private static byte[] Signed(int? level, string catalog = "", params (int Number, string Body)[] objects)
    {
        var extra = objects.ToDictionary(static o => o.Number, static o => o.Body);
        extra[1] = Catalog(level, catalog);
        return SignedPdf.SignWith(SignedPdf.BaseFile(new SignedPdf.Options { CertifyLevel = level, ExtraObjects = extra }, out _), Pki.RsaSigner, new CmsSpec { Cades = false });
    }

    private static string Catalog(int? level, string entries) =>
        $"<< /Type /Catalog /Pages 2 0 R /AcroForm 5 0 R {(level is null ? string.Empty : "/Perms << /DocMDP 6 0 R >>")} {entries} >>";

    private static byte[] Update(byte[] file, params (int Number, string Body)[] objects) =>
        SignedPdf.Append(file, objects.ToDictionary(static o => o.Number, static o => o.Body), 100);

    private static void Verdict(byte[] file, bool valid, string what)
    {
        foreach (bool option in new[] { false, true })
        {
            var options = new PdfSignatureVerifyOptions { TrustAnchors = Pki.Trusting().TrustAnchors, AllowUncheckedVisibleContent = option };
            PdfSignatureVerification v = SignedPdf.VerifyOne(file, options);
            Assert.True(v.IsValid == valid, $"{what} (option {option}): {v.Coverage}, [{string.Join("; ", v.Changes.Select(static c => $"{c.ObjectNumber} {c.Allowed} {c.Description}"))}]");
        }
    }

    public static TheoryData<int> Levels => [0, 1, 2, 3];

    private static int? Level(int level) => level == 0 ? null : level;

    [Theory]
    [MemberData(nameof(Levels))]
    public void DeveloperEntriesMayBeAdded(int level)
    {
        int? l = Level(level);
        byte[] plain = Signed(l);
        Verdict(Update(plain, (1, Catalog(l, $"/Extensions << /ESIC {Esic} >>"))), true, "direct");
        Verdict(Update(plain, (1, Catalog(l, "/Extensions << /Type /Extensions /ESIC << /Type /DeveloperExtensions /BaseVersion /1.7 /ExtensionLevel 2 /URL (u) /ExtensionRevision (r) >> >>"))), true, "every key");
        Verdict(Update(plain, (1, Catalog(l, $"/Extensions << /ESIC [{Esic} 40 0 R] >>")), (40, Esic)), true, "array");
        Verdict(Update(plain, (1, Catalog(l, "/Extensions 30 0 R")), (30, "<< /ESIC 31 0 R >>"), (31, "<< /BaseVersion 32 0 R /ExtensionLevel 33 0 R >>"), (32, "/1.7"), (33, "2")), true, "objects of their own");
        Verdict(Update(Signed(l, $"/Extensions << {Adbe} >>"), (1, Catalog(l, $"/Extensions << {Adbe} /ESIC {Esic} >>"))), true, "beside another");
        byte[] own = Signed(l, "/Extensions 30 0 R", (30, $"<< {Adbe} >>"));
        Verdict(Update(own, (30, $"<< {Adbe} /ESIC {Esic} >>")), true, "into the signed object");
        byte[] array = Signed(l, "/Extensions 30 0 R", (30, $"<< /ADBE 31 0 R >>"), (31, "[<< /BaseVersion /1.7 /ExtensionLevel 3 >>]"));
        Verdict(Update(array, (30, $"<< /ADBE 31 0 R /ESIC {Esic} >>")), true, "beside an array");
    }

    [Theory]
    [InlineData("extra-key", "<< /ESIC << /BaseVersion /1.7 /ExtensionLevel 2 /AA << >> >> >>")]
    [InlineData("extra-null-key", "<< /ESIC << /BaseVersion /1.7 /JS (1) >> >>")]
    [InlineData("wrong-type", "<< /ESIC << /Type /Annot /BaseVersion /1.7 >> >>")]
    [InlineData("wrong-level", "<< /ESIC << /BaseVersion /1.7 /ExtensionLevel (2) >> >>")]
    [InlineData("wrong-version", "<< /ESIC << /BaseVersion (1.7) >> >>")]
    [InlineData("string-entry", "<< /ESIC (1.7) >>")]
    [InlineData("action-beside", "<< /ESIC << /BaseVersion /1.7 >> /AA << /WC << /S /JavaScript /JS (1) >> >> >>")]
    [InlineData("nested-array", "<< /ESIC [[<< /BaseVersion /1.7 >>]] >>")]
    [InlineData("other-type", "<< /Type /Annot >>")]
    [InlineData("not-a-dictionary", "[1]")]
    [InlineData("field-as-value", "<< /ESIC << /BaseVersion 8 0 R >> >>")]
    [InlineData("field-as-entry", "<< /ESIC 8 0 R >>")]
    [InlineData("page-as-entry", "<< /ESIC 3 0 R >>")]
    [InlineData("content-as-value", "<< /ESIC << /ExtensionRevision 7 0 R >> >>")]
    public void OtherThingsInExtensionsStayRefused(string name, string extensions)
    {
        foreach (int? l in new int?[] { null, 1, 3 })
        {
            Verdict(Update(Signed(l), (1, Catalog(l, "/Extensions " + extensions))), false, name + " direct");
            Verdict(Update(Signed(l), (1, Catalog(l, "/Extensions 30 0 R")), (30, extensions)), false, name + " own");
        }
    }

    [Theory]
    [InlineData("removed", "/Extensions << /ESIC << /BaseVersion /1.7 >> >>")]
    [InlineData("all-removed", "")]
    [InlineData("lowered", "/Extensions << /ADBE << /BaseVersion /1.7 /ExtensionLevel 1 >> /ESIC << /BaseVersion /1.7 >> >>")]
    [InlineData("raised", "/Extensions << /ADBE << /BaseVersion /1.7 /ExtensionLevel 8 >> >>")]
    [InlineData("extended", "/Extensions << /ADBE << /BaseVersion /1.7 /ExtensionLevel 3 /URL (u) >> >>")]
    [InlineData("into-array", "/Extensions << /ADBE [<< /BaseVersion /1.7 /ExtensionLevel 3 >>] >>")]
    [InlineData("replaced", "/Extensions /ADBE")]
    public void SignedEntriesStay(string name, string entries)
    {
        foreach (int? l in new int?[] { null, 1 })
        {
            Verdict(Update(Signed(l, $"/Extensions << {Adbe} >>"), (1, Catalog(l, entries))), false, name);
        }
    }

    // A dictionary that is also something a page shows does not become free to change by being named as the extensions.
    [Fact]
    public void ExtensionsThatAreAlsoSomethingElse()
    {
        byte[] widget = Signed(null, "/Extensions 9 0 R");
        Verdict(Update(widget, (9, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (Other) /Rect [10 130 100 150] /P 3 0 R /F 4 /DA (/Helv 10 Tf 0 g) /ESIC << /BaseVersion /1.7 >> >>")), false, "widget");

        // An entry object that an annotation also draws from.
        byte[] shared = Signed(1);
        Verdict(Update(shared,
            (1, Catalog(1, "/Extensions << /ESIC 40 0 R >>")),
            (8, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (Name) /Rect [10 100 100 120] /P 3 0 R /F 4 /V (initial) /DA (/Helv 10 Tf 0 g) /MK 40 0 R >>"),
            (40, "<< /BaseVersion /1.7 >>")), false, "shared entry");
    }

    // Missing and null are the same thing (7.3.9).
    [Fact]
    public void NullAtSigningCountsAsMissing()
    {
        Verdict(Update(Signed(1, "/Extensions null"), (1, Catalog(1, $"/Extensions << /ESIC {Esic} >>"))), true, "null dictionary");
        Verdict(Update(Signed(1, "/Extensions << /ESIC null >>"), (1, Catalog(1, $"/Extensions << /ESIC {Esic} >>"))), true, "null entry");
        Verdict(Update(Signed(1, "/Extensions << /ESIC null >>"), (1, Catalog(1, "/Extensions << /ESIC (x) >>"))), false, "null entry, string");
    }

    [Theory]
    [InlineData("page", 3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 7 0 R /Rotate 90 /Annots [4 0 R 8 0 R 9 0 R 10 0 R] >>")]
    [InlineData("content", 7, "<< /Length 0 >>\nstream\n\nendstream")]
    [InlineData("field", 8, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (Name) /Rect [10 100 100 120] /P 3 0 R /F 4 /V (changed) /DA (/Helv 10 Tf 0 g) >>")]
    public void OtherChangesBesideTheEntryStayRefused(string name, int number, string body)
    {
        Verdict(Update(Signed(1), (1, Catalog(1, $"/Extensions << /ESIC {Esic} >>")), (number, body)), false, name);
    }
}
