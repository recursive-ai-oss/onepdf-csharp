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

    private const string Range = "[0 0000000000 0000000000 0000000000]";
    private const string Helv = "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>";

    private static string Fields(string more) =>
        $"<< /Fields [4 0 R 8 0 R 9 0 R 10 0 R {more}] /SigFlags 3 /DA (/Helv 0 Tf 0 g) /DR << /Font << /Helv {Helv} >> >> >>";

    private static string InlineCatalog(int? level, string entries, string stamps) =>
        $"<< /Type /Catalog /Pages 2 0 R /AcroForm {Fields(stamps)} {(level is null ? string.Empty : "/Perms << /DocMDP 6 0 R >>")} {entries} >>";

    // A certified or ordinary signature over a catalog that holds the form itself.
    private static byte[] InlineSigned(int? level)
    {
        var extra = new Dictionary<int, string> { [1] = InlineCatalog(level, string.Empty, string.Empty) };
        return SignedPdf.SignWith(SignedPdf.BaseFile(new SignedPdf.Options { CertifyLevel = level, ExtraObjects = extra }, out _), Pki.RsaSigner, new CmsSpec { Cades = false });
    }

    private static string Page(string annots) =>
        $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 7 0 R /Resources << /Font << /F1 {Helv} >> >> /Annots [4 0 R 8 0 R 9 0 R 10 0 R {annots}] >>";

    private sealed class Chain(int? level, bool inline)
    {
        private readonly List<string> _stamps = [];
        private int _next = 20;

        public byte[] File { get; private set; } = inline ? InlineSigned(level) : Signed(level);

        public string Entries { get; private set; } = string.Empty;

        private (int, string) Catalog(string entries) => (1, inline
            ? InlineCatalog(level, entries, string.Join(' ', _stamps))
            : LongTermValidationTests.Catalog(level, entries));

        // Validation data; a second call adds to the first.
        public Chain Store(string more = "", params (int, string)[] objects)
        {
            int cert = _next++;
            Entries = $"/DSS << /Certs [{(Entries.Length > 0 ? "20 0 R " : string.Empty)}{cert} 0 R] >> {more}";
            File = Update(File, [Catalog(Entries), (cert, "<< /Length 4 >>\nstream\ncert\nendstream"), .. objects]);
            return this;
        }

        public Chain Stamp(string rect = "[0 0 0 0]", string subFilter = "ETSI.RFC3161", bool badDigest = false, string? store = null,
            (int, string)[]? objects = null)
        {
            int sig = _next++;
            int widget = _next++;
            _stamps.Add($"{widget} 0 R");
            Entries = store ?? Entries;
            var all = new Dictionary<int, string>
            {
                [sig] = $"<< /Type /DocTimeStamp /Filter /Adobe.PPKLite /SubFilter /{subFilter} /ByteRange {Range} /Contents <{new string('0', SignedPdf.ContentsBytes * 2)}> >>",
                [widget] = $"<< /Type /Annot /Subtype /Widget /FT /Sig /T (TS{widget}) /Rect {rect} /P 3 0 R /F 132 /V {sig} 0 R >>",
                [3] = Page(string.Join(' ', _stamps)),
            };
            (int number, string body) = Catalog(Entries);
            all[number] = body;
            if (!inline)
            {
                all[5] = Fields(string.Join(' ', _stamps));
            }

            foreach ((int n, string o) in objects ?? [])
            {
                all[n] = o;
            }

            File = SignedPdf.Sign(
                SignedPdf.Append(File, all, 100),
                digest => CmsKit.Timestamp(
                    badDigest ? new byte[32] : digest(HashAlgorithmName.SHA256), HashAlgorithmName.SHA256, DateTimeOffset.UtcNow.AddMinutes(-1)));
            return this;
        }
    }

    public static TheoryData<int, bool> Forms
    {
        get
        {
            var data = new TheoryData<int, bool>();
            foreach (int level in new[] { 0, 1, 2, 3 })
            {
                data.Add(level, false);
                data.Add(level, true);
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public void ValidationDataAndTimeStampsInAnyOrder(int level, bool inline)
    {
        Chain New() => new(Level(level), inline);
        Verdict(New().Store().File, true, "store");
        Verdict(New().Store().Store().File, true, "two stores");
        Verdict(New().Stamp().File, true, "stamp");
        Verdict(New().Store().Stamp().File, true, "store, stamp");
        Verdict(New().Stamp().Store().File, true, "stamp, store");
        Verdict(New().Store().Stamp().Store().Stamp().File, true, "long term");
        Verdict(New().Stamp().Stamp().File, true, "two stamps");
        Verdict(New().Stamp(store: "/DSS << >>").File, true, "both in one");
        Verdict(New().Store($"/Extensions << /ESIC {Esic} >>").Stamp().File, true, "with extensions");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WhatOnlyLooksLikeLongTermValidation(bool inline)
    {
        Chain New() => new(1, inline);
        const string changed = "<< /Type /Annot /Subtype /Widget /FT /Tx /T (Name) /Rect [10 100 100 120] /P 3 0 R /F 4 /V (changed) /DA (/Helv 10 Tf 0 g) >>";
        const string content = "<< /Length 0 >>\nstream\n\nendstream";
        Verdict(New().Stamp(subFilter: "adbe.pkcs7.detached", badDigest: true).File, false, "wrong SubFilter");
        Verdict(New().Stamp(badDigest: true).File, false, "digest");
        Verdict(New().Store().Stamp(badDigest: true).File, false, "store, bad digest");

        // A time-stamp that shows on the page couldn't be checked, which the option accepts.
        byte[] visible = New().Stamp(rect: "[10 200 100 240]").File;
        Assert.False(SignedPdf.VerifyOne(visible).IsValid);
        Assert.True(SignedPdf.VerifyOne(visible, new PdfSignatureVerifyOptions { TrustAnchors = Pki.Trusting().TrustAnchors, AllowUncheckedVisibleContent = true }).IsValid);

        Verdict(New().Store().Stamp(objects: [(8, changed)]).File, false, "field with the stamp");
        Verdict(New().Store(objects: (8, changed)).Stamp().File, false, "field with the store");
        Verdict(New().Store(objects: (7, content)).Stamp().File, false, "content with the store");
        Verdict(New().Stamp(objects: [(7, content)]).File, false, "content with the stamp");
        Verdict(New().Store("/OpenAction << /S /JavaScript /JS (1) >>").Stamp().File, false, "catalog with the store");

        // A field that arrives with the validation data, not with a time-stamp.
        byte[] early = New().Store().File;
        const string field = "<< /Type /Annot /Subtype /Widget /FT /Sig /T (Late) /Rect [0 0 0 0] /P 3 0 R /F 132 >>";
        string listed = inline ? InlineCatalog(1, "/DSS << >>", "40 0 R") : Catalog(1, "/DSS << >>");
        (int, string)[] more = inline ? [(1, listed), (40, field)] : [(1, listed), (5, Fields("40 0 R")), (40, field)];
        Verdict(Update(early, more), false, "field without a stamp");
        Verdict(new Chain(1, inline).Store().Stamp().File is { } done ? Update(done, more) : [], false, "field after the stamp");
    }

    // The header of these files says 1.7.
    [Theory]
    [MemberData(nameof(Levels))]
    public void VersionMayBeAddedOrRaised(int level)
    {
        int? l = Level(level);
        Verdict(Update(Signed(l), (1, Catalog(l, "/Version /1.7"))), true, "the header's");
        Verdict(Update(Signed(l), (1, Catalog(l, "/Version /2.0"))), true, "added");
        Verdict(Update(Signed(l, "/Version /1.4"), (1, Catalog(l, "/Version /2.0"))), true, "raised");
        Verdict(Update(Signed(l), (1, Catalog(l, "/Version 30 0 R")), (30, "/2.0")), true, "own object");
        Verdict(Update(Signed(l, "/Version 30 0 R", (30, "/1.7")), (30, "/2.0")), true, "into the signed object");
    }

    [Theory]
    [InlineData("below-header", "", "/Version /1.6")]
    [InlineData("lowered", "/Version /2.0", "/Version /1.7")]
    [InlineData("raised-but-below-header", "/Version /1.4", "/Version /1.5")]
    [InlineData("removed", "/Version /2.0", "")]
    [InlineData("removed-low", "/Version /1.4", "")]
    [InlineData("no-such-version", "", "/Version /1.8")]
    [InlineData("string", "", "/Version (2.0)")]
    [InlineData("number", "", "/Version 2.0")]
    [InlineData("signed-junk", "/Version (x)", "/Version /2.0")]
    public void OtherVersionChangesStayRefused(string name, string before, string after)
    {
        foreach (int? l in new int?[] { null, 1 })
        {
            Verdict(Update(Signed(l, before), (1, Catalog(l, after))), false, name);
        }
    }

    [Fact]
    public void ARaisedVersionMakesNothingElseAcceptable()
    {
        Verdict(Update(Signed(1), (1, Catalog(1, "/Version /2.0")), (7, "<< /Length 0 >>\nstream\n\nendstream")), false, "content");
        Verdict(Update(Signed(1), (1, Catalog(1, "/Version /2.0 /OpenAction << /S /JavaScript /JS (1) >>"))), false, "action");
        Verdict(new Chain(1, true).Store("/Version /2.0").Stamp().File, true, "with long-term validation");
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
