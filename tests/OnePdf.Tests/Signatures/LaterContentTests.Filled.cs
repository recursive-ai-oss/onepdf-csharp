namespace OnePdf.Tests.Signatures;

/// <summary>
/// An update that gives an object to a number which the signed document refers to, where that number had no object or only
/// null, changes what refers to it. Each case is judged beside the direct form, which writes the same content into the holder.
/// </summary>
public partial class LaterContentTests
{
    private const string Referred = "90 0 R";

    private static string Field(string name, string extra, int y = 100) =>
        $"<< /Type /Annot /Subtype /Widget /FT /Tx /T ({name}) /Rect [10 {y} 100 {y + 20}] /P 3 0 R /F 4 /DA (/Helv 10 Tf 0 g) {extra} >>";

    // The objects of the signed file that hold the reference, as written with 'x' in its place.
    private static (int Number, string Body)[] Holding(string kind, string x) => kind switch
    {
        "value" => [(8, Field("Name", $"/V {x}"))],
        "shared" => [(8, Field("Name", $"/V {x}")), (9, Field("Other", $"/V {x}", 130))],
        "fieldentry" => [(5, Form($"4 0 R {x}"))],
        "takenname" => [(5, Form($"4 0 R 8 0 R {x}"))],
        "indirectfields" => [(5, "<< /Fields 20 0 R /SigFlags 3 >>"), (20, $"[4 0 R {x}]")],
        "widgetap" => [(8, Field("Name", $"/AP << /N {x} >>"))],
        "sharedap" => [(8, Field("Name", $"/AP << /N {x} >>")), (9, Field("Other", $"/AP << /N {x} >>", 130))],
        "annots" => [(3, Page($"4 0 R 8 0 R 9 0 R 10 0 R {x}"))],
        "mediabox" => [(3, Page("4 0 R 8 0 R 9 0 R 10 0 R").Replace("0 300 300]", $"0 {x} 300]", StringComparison.Ordinal))],
        "needappearances" => [(5, Form(Fields, $" /NeedAppearances {x}"))],
        _ => throw new ArgumentException(kind),
    };

    private static string Content(string kind) => kind switch
    {
        "value" or "shared" => "(900)",
        "fieldentry" or "indirectfields" => "<< /FT /Tx /T (amount) /V (900) >>",
        "takenname" => "<< /FT /Tx /T (Name) /V (900) >>",
        "widgetap" or "sharedap" => Appearance("0 g 0 0 90 20 re f"),
        "annots" => "<< /Type /Annot /Subtype /Stamp /Rect [0 0 300 300] /F 4 >>",
        "mediabox" => "120",
        _ => "true",
    };

    // What can only be reached by reference is written as a new object 91 in the direct form.
    private static bool ByReference(string kind) => kind is "takenname" or "fieldentry" or "indirectfields" or "widgetap" or "sharedap" or "annots";

    private static byte[] SignedHolding(string kind, int level, string lockAction, bool isNull)
    {
        var objects = Holding(kind, Referred).ToDictionary(static o => o.Number, static o => o.Body);
        if (isNull)
        {
            objects[90] = "null";
        }

        string fieldLock = lockAction.Length == 0 ? string.Empty : $"/Lock << /Type /SigFieldLock {lockAction} >>";
        var options = new SignedPdf.Options { CertifyLevel = level > 0 ? level : null, ExtraObjects = objects, ExtraFieldEntries = fieldLock };
        return SignedPdf.SignWith(SignedPdf.BaseFile(options, out _), Pki.RsaSigner, new CmsSpec { Cades = false });
    }

    private static (PdfSignatureVerification Strict, PdfSignatureVerification Lenient) VerifyBoth(byte[] file) =>
        (SignedPdf.VerifyOne(file, Pki.Trusting()), SignedPdf.VerifyOne(file, new PdfSignatureVerifyOptions
        {
            TrustAnchors = Pki.Trusting().TrustAnchors,
            RevocationCheck = Pki.Trusting().RevocationCheck,
            AllowUncheckedVisibleContent = true,
        }));

    private static void SameAsDirect(string kind, int level, string lockAction, bool isNull)
    {
        byte[] signed = SignedHolding(kind, level, lockAction, isNull);
        byte[] throughNumber = Update(signed, (90, Content(kind)));
        byte[] direct = ByReference(kind)
            ? Update(signed, [.. Holding(kind, "91 0 R"), (91, Content(kind))])
            : Update(signed, Holding(kind, Content(kind)));

        var (strict, lenient) = VerifyBoth(throughNumber);
        var (directStrict, directLenient) = VerifyBoth(direct);
        string where = $"{kind} L{level} {lockAction} null={isNull}\n number: {Dump(strict)}\n direct: {Dump(directStrict)}";

        if (isNull)
        {
            Assert.True(strict.IsValid == directStrict.IsValid && lenient.IsValid == directLenient.IsValid
                && strict.HasOnlyUncheckedVisibleContent == directStrict.HasOnlyUncheckedVisibleContent && strict.Coverage == directStrict.Coverage, where);
        }
        else
        {
            // A number that had no object at all also leaves open how other programs read the signed bytes.
            Assert.True(!strict.IsValid && !lenient.IsValid, where);
        }

        // Each holder is listed as in the direct form, and the object that was filled takes its place from them.
        foreach (PdfSignatureChange expected in directStrict.Changes.Where(static c => c.ObjectNumber != 91))
        {
            Assert.True(strict.Changes.Any(c => c.ObjectNumber == expected.ObjectNumber && c.Category == expected.Category
                && (!isNull || (c.Allowed == expected.Allowed && c.IsUncheckedVisibleContent == expected.IsUncheckedVisibleContent))), where);
        }

        Assert.True(strict.Changes.Any(static c => c.ObjectNumber == 90), where);
        Assert.True(strict.Changes.All(static c => !c.Description.Contains("nothing refers", StringComparison.Ordinal)), where);
    }

    [Theory]
    [InlineData("value")]
    [InlineData("shared")]
    [InlineData("fieldentry")]
    [InlineData("indirectfields")]
    [InlineData("takenname")]
    [InlineData("widgetap")]
    [InlineData("sharedap")]
    [InlineData("annots")]
    [InlineData("mediabox")]
    [InlineData("needappearances")]
    public void FillingAReferredNumberIsJudgedAsWritingIntoItsHolders(string kind)
    {
        foreach (int level in new[] { 0, 1, 2, 3 })
        {
            foreach (bool isNull in new[] { true, false })
            {
                SameAsDirect(kind, level, string.Empty, isNull);
            }
        }
    }

    [Theory]
    [InlineData("value", "/Action /All")]
    [InlineData("value", "/Action /Include /Fields [(Name)]")]
    [InlineData("shared", "/Action /Include /Fields [(Other)]")]
    [InlineData("widgetap", "/Action /All")]
    [InlineData("widgetap", "/Action /Include /Fields [(Name)]")]
    [InlineData("fieldentry", "/Action /All")]
    [InlineData("fieldentry", "/Action /Include /Fields [(amount)]")]
    public void FillingAReferredNumberKeepsToLocks(string kind, string lockAction)
    {
        foreach (bool isNull in new[] { true, false })
        {
            SameAsDirect(kind, 0, lockAction, isNull);
            var (strict, lenient) = VerifyBoth(Update(SignedHolding(kind, 0, lockAction, isNull), (90, Content(kind))));
            Assert.False(strict.IsValid, Dump(strict));
            Assert.False(lenient.IsValid, Dump(lenient));
        }
    }

    [Fact]
    public void FilledFieldsAreNamed()
    {
        PdfSignatureVerification v = SignedPdf.VerifyOne(Update(SignedHolding("shared", 0, string.Empty, true), (90, "(900)")), Pki.Trusting());
        foreach (int field in new[] { 8, 9 })
        {
            Assert.Contains(v.Changes, c => c.ObjectNumber == field && c.Category == PdfChangeCategory.FormFieldValue);
        }
    }

    [Fact]
    public void FillingAReferredNumberAtLevel1IsRefused()
    {
        foreach (bool isNull in new[] { true, false })
        {
            var (strict, lenient) = VerifyBoth(Update(SignedHolding("value", 1, string.Empty, isNull), (90, "(900)")));
            Assert.False(strict.IsValid, Dump(strict));
            Assert.False(lenient.IsValid, Dump(lenient));
        }
    }

    // Each object of the chain is only a reference to the next; the last one is the number that the update writes.
    [Theory]
    [InlineData(new[] { 89, 90 }, false)]
    [InlineData(new[] { 90, 89 }, false)]
    [InlineData(new[] { 87, 88, 89, 90 }, false)]
    [InlineData(new[] { 90, 89, 88, 87 }, false)]
    [InlineData(new[] { 89, 90 }, true)]
    [InlineData(new[] { 87, 88, 89, 90 }, true)]
    public void ANumberReachedThroughReferencesIsNotJudged(int[] chain, bool loop)
    {
        foreach (string kind in new[] { "value", "shared", "fieldentry", "indirectfields", "widgetap", "annots", "mediabox", "needappearances" })
        {
            foreach (bool isNull in new[] { true, false })
            {
                foreach (int level in new[] { 0, 2 })
                {
                    Check(kind, level, chain, loop, isNull);
                }
            }
        }
    }

    [Fact]
    public void ALongChainOfReferencesIsNotJudged() => Check("value", 0, [.. Enumerable.Range(200, 2000)], false, true);

    private static void Check(string kind, int level, int[] chain, bool loop, bool isNull)
    {
        var objects = Holding(kind, $"{chain[0]} 0 R").ToDictionary(static o => o.Number, static o => o.Body);
        for (int i = 0; i + 1 < chain.Length; i++)
        {
            objects[chain[i]] = $"{chain[i + 1]} 0 R";
        }

        int end = chain[^1];
        if (loop)
        {
            objects[end] = $"{chain[0]} 0 R";
        }
        else if (isNull)
        {
            objects[end] = "null";
        }

        var options = new SignedPdf.Options { CertifyLevel = level > 0 ? level : null, ExtraObjects = objects };
        byte[] signed = SignedPdf.SignWith(SignedPdf.BaseFile(options, out _), Pki.RsaSigner, new CmsSpec { Cades = false });
        var (strict, lenient) = VerifyBoth(Update(signed, (end, Content(kind))));
        string where = $"{kind} L{level} loop={loop} null={isNull}: {Dump(strict)}";
        Assert.True(!strict.IsValid && !lenient.IsValid, where);
        Assert.True(strict.Changes.All(static c => !c.Description.Contains("nothing refers", StringComparison.Ordinal)), where);
    }
}
