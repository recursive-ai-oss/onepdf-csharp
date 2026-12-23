using System;
using System.Collections.Generic;

namespace OnePdf.Tests.Signatures;

/// <summary>Accepting unchecked content must not accept a change that was refused outright before there was an option.</summary>
public class OptionNeverWidensTests
{
    [Theory]
    [InlineData("replaced")]
    [InlineData("removed")]
    public void AFontOfTheFormsDefaultResourcesStaysRefused(string name)
    {
        string fonts = name == "removed" ? string.Empty : "/Helv << /Type /Font /Subtype /Type1 /BaseFont /Courier >>";
        byte[] signed = SignedPdf.SignWith(SignedPdf.BaseFile(new SignedPdf.Options(), out _), TestPki.Shared.RsaSigner, new CmsSpec { Cades = false });
        byte[] updated = SignedPdf.Append(signed, new Dictionary<int, string>
        {
            [5] = $"<< /Fields [4 0 R 8 0 R 9 0 R 10 0 R] /SigFlags 3 /DA (/Helv 0 Tf 0 g) /DR << /Font << {fonts} >> >> >>",
        }, 20);
        PdfSignatureVerifyOptions trusting = TestPki.Shared.Trusting();
        var options = new PdfSignatureVerifyOptions { TrustAnchors = trusting.TrustAnchors, AllowUncheckedVisibleContent = true };
        Assert.False(SignedPdf.VerifyOne(updated, options).IsValid);
    }
}
