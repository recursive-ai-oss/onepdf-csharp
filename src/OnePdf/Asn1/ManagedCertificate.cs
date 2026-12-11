using System.Text;

namespace OnePdf.Asn1;

/// <summary>
/// The parts of an X.509 certificate (RFC 5280 4.1) that signing and signature checks use, read from the DER in safe managed code:
/// names, serial number, validity, the public key, key usage and extended key usage. Nothing here calls the runtime's X.509
/// support, so it works on a platform where that support is missing.
/// </summary>
internal sealed class ManagedCertificate
{
    private ManagedCertificate(byte[] der)
    {
        Der = der;
    }

    /// <summary>The certificate as given.</summary>
    public byte[] Der { get; }

    public CertificateIdentity Identity { get; private set; }

    /// <summary>The DER <c>Name</c> of the subject.</summary>
    public ReadOnlyMemory<byte> Subject { get; private set; }

    /// <summary>The DER <c>Name</c> of the issuer.</summary>
    public ReadOnlyMemory<byte> Issuer { get; private set; }

    public DateTimeOffset NotBefore { get; private set; }

    public DateTimeOffset NotAfter { get; private set; }

    /// <summary>The DER <c>SubjectPublicKeyInfo</c>.</summary>
    public byte[] SubjectPublicKeyInfo { get; private set; } = [];

    /// <summary>The key algorithm OID of the SubjectPublicKeyInfo.</summary>
    public string KeyAlgorithm { get; private set; } = string.Empty;

    public bool IsRsa => KeyAlgorithm == Oids.RsaEncryption;

    public bool IsEcdsa => KeyAlgorithm == Oids.EcPublicKey;

    /// <summary>The RSA modulus length in bits, or the size of the curve's field for ECDSA (256 for P-256), or 0 when unknown.</summary>
    public int KeyBits { get; private set; }

    /// <summary>The named curve of an EC key, as an OID.</summary>
    public string? Curve { get; private set; }

    /// <summary>Key usage bits (RFC 5280 4.2.1.3) with digitalSignature as 0x80 of the first octet, or null when the extension is absent.</summary>
    public int? KeyUsage { get; private set; }

    /// <summary>Extended key usage purposes (RFC 5280 4.2.1.12), or null when the extension is absent.</summary>
    public IReadOnlyList<string>? ExtendedKeyUsage { get; private set; }

    /// <summary>True when a key usage or extended key usage extension is present but cannot be decoded.</summary>
    public bool ExtensionsDamaged { get; private set; }

    /// <summary>The subject's common name, else organizational unit, else organization; empty when none of them is present.</summary>
    public string SimpleName { get; private set; } = string.Empty;

    public bool IsSelfIssued => Subject.Span.SequenceEqual(Issuer.Span);

    /// <summary>Reads <paramref name="der"/>; false when it is not a certificate this code understands.</summary>
    public static bool TryParse(ReadOnlyMemory<byte> der, out ManagedCertificate? certificate)
    {
        certificate = null;
        if (!CertificateIdentity.TryParse(der, out CertificateIdentity id))
        {
            return false;
        }

        var top = new List<Asn1Element>(3);
        if (!Asn1Reader.TryRead(der, out Asn1Element cert, out int consumed, out _) || consumed != der.Length)
        {
            return false;
        }

        if (!Asn1Reader.TryChildren(cert, 4, top, out _) || top.Count < 3)
        {
            return false;
        }

        var tbs = new List<Asn1Element>(12);
        if (!Asn1Reader.TryChildren(top[0], 16, tbs, out _))
        {
            return false;
        }

        int i = tbs.Count > 0 && tbs[0].IsContext(0) ? 1 : 0;
        // serial, signature, issuer, validity, subject, subjectPublicKeyInfo
        if (i + 5 >= tbs.Count || !tbs[i + 3].IsSequence || !tbs[i + 4].IsSequence || !tbs[i + 5].IsSequence)
        {
            return false;
        }

        var validity = new List<Asn1Element>(2);
        if (!Asn1Reader.TryChildren(tbs[i + 3], 3, validity, out _) || validity.Count != 2
            || !Asn1Reader.TryTime(validity[0], out DateTimeOffset notBefore) || !Asn1Reader.TryTime(validity[1], out DateTimeOffset notAfter))
        {
            return false;
        }

        var c = new ManagedCertificate(der.ToArray())
        {
            Identity = id,
            Issuer = tbs[i + 2].Encoded,
            Subject = tbs[i + 4].Encoded,
            NotBefore = notBefore,
            NotAfter = notAfter,
            SubjectPublicKeyInfo = tbs[i + 5].Encoded.ToArray(),
        };
        if (!c.ReadKey(tbs[i + 5]))
        {
            return false;
        }

        c.SimpleName = SimpleNameOf(tbs[i + 4]);
        foreach (Asn1Element t in tbs)
        {
            if (t.IsContext(3))
            {
                c.ReadExtensions(t);
            }
        }

        certificate = c;
        return true;
    }

    private bool ReadKey(in Asn1Element spki)
    {
        var parts = new List<Asn1Element>(3);
        var alg = new List<Asn1Element>(3);
        if (!Asn1Reader.TryChildren(spki, 3, parts, out _) || parts.Count != 2 || !parts[0].IsSequence || !Asn1Reader.TryChildren(parts[0], 3, alg, out _)
            || alg.Count < 1 || Asn1Reader.TryOid(alg[0]) is not { } oid || !parts[1].IsUniversal(Asn1Tags.BitString))
        {
            return false;
        }

        KeyAlgorithm = oid;
        ReadOnlyMemory<byte> bits = parts[1].Content;
        if (bits.Length < 2 || bits.Span[0] != 0)
        {
            return false;
        }

        if (oid == Oids.RsaEncryption)
        {
            var rsa = new List<Asn1Element>(3);
            if (!Asn1Reader.TryRead(bits[1..], out Asn1Element key, out _, out _) || !key.IsSequence || !Asn1Reader.TryChildren(key, 3, rsa, out _) || rsa.Count != 2
                || !rsa[0].IsUniversal(Asn1Tags.Integer) || !rsa[1].IsUniversal(Asn1Tags.Integer))
            {
                return false;
            }

            ReadOnlySpan<byte> n = Asn1Reader.IntegerMagnitude(rsa[0]);
            if (n.IsEmpty || n[0] == 0)
            {
                return false;
            }

            KeyBits = ((n.Length - 1) * 8) + (32 - System.Numerics.BitOperations.LeadingZeroCount((uint)n[0]));
        }
        else if (oid == Oids.EcPublicKey)
        {
            if (alg.Count != 2)
            {
                return false;
            }

            Curve = Asn1Reader.TryOid(alg[1]);
            KeyBits = Curve switch
            {
                Oids.CurveP256 => 256,
                Oids.CurveP384 => 384,
                Oids.CurveP521 => 521,
                _ => 0,
            };
        }

        return true;
    }

    private void ReadExtensions(in Asn1Element wrapper)
    {
        var seq = new List<Asn1Element>(1);
        var exts = new List<Asn1Element>();
        if (!Asn1Reader.TryChildren(wrapper, 2, seq, out _) || seq.Count != 1 || !Asn1Reader.TryChildren(seq[0], 64, exts, out _))
        {
            ExtensionsDamaged = true;
            return;
        }

        foreach (Asn1Element ext in exts)
        {
            var parts = new List<Asn1Element>(3);
            if (!Asn1Reader.TryChildren(ext, 4, parts, out _) || parts.Count < 2 || Asn1Reader.TryOid(parts[0]) is not { } oid)
            {
                ExtensionsDamaged = true;
                continue;
            }

            if (oid is not (Oids.KeyUsageExtension or Oids.ExtendedKeyUsageExtension))
            {
                continue;
            }

            if (!Asn1Reader.TryRead(parts[^1].Content, out Asn1Element value, out _, out _))
            {
                ExtensionsDamaged = true;
            }
            else if (oid == Oids.KeyUsageExtension)
            {
                ReadOnlySpan<byte> b = value.Content.Span;
                if (!value.IsUniversal(Asn1Tags.BitString) || b.Length < 1 || b[0] > 7)
                {
                    ExtensionsDamaged = true;
                }
                else
                {
                    KeyUsage = b.Length > 1 ? b[1] : 0;
                }
            }
            else
            {
                var purposes = new List<Asn1Element>();
                if (!value.IsSequence || !Asn1Reader.TryChildren(value, 64, purposes, out _))
                {
                    ExtensionsDamaged = true;
                    continue;
                }

                var list = new List<string>(purposes.Count);
                foreach (Asn1Element p in purposes)
                {
                    if (Asn1Reader.TryOid(p) is { } purpose)
                    {
                        list.Add(purpose);
                    }
                }

                ExtendedKeyUsage = list;
            }
        }
    }

    // Name ::= SEQUENCE OF RelativeDistinguishedName; the simple name is the most specific CN, else OU, else O.
    private static string SimpleNameOf(in Asn1Element name)
    {
        string cn = string.Empty, ou = string.Empty, o = string.Empty;
        var rdns = new List<Asn1Element>();
        if (!Asn1Reader.TryChildren(name, 64, rdns, out _))
        {
            return string.Empty;
        }

        foreach (Asn1Element rdn in rdns)
        {
            var atvs = new List<Asn1Element>(4);
            if (!Asn1Reader.TryChildren(rdn, 8, atvs, out _))
            {
                continue;
            }

            foreach (Asn1Element atv in atvs)
            {
                var kv = new List<Asn1Element>(3);
                if (!Asn1Reader.TryChildren(atv, 3, kv, out _) || kv.Count != 2 || Asn1Reader.TryOid(kv[0]) is not { } oid)
                {
                    continue;
                }

                string? text = DecodeString(kv[1]);
                if (text is null)
                {
                    continue;
                }

                switch (oid)
                {
                    case "2.5.4.3": cn = text; break;
                    case "2.5.4.11": ou = text; break;
                    case "2.5.4.10": o = text; break;
                }
            }
        }

        return cn.Length > 0 ? cn : ou.Length > 0 ? ou : o;
    }

    private static string? DecodeString(in Asn1Element e)
    {
        if (e.TagClass != 0 || e.Constructed)
        {
            return null;
        }

        ReadOnlySpan<byte> s = e.Content.Span;
        try
        {
            return e.TagNumber switch
            {
                12 => new UTF8Encoding(false, true).GetString(s),
                19 or 22 or 20 or 26 => Encoding.Latin1.GetString(s),
                30 when s.Length % 2 == 0 => Encoding.BigEndianUnicode.GetString(s),
                _ => null,
            };
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Why this certificate may not sign documents (RFC 5280 4.2.1.3 key usage, 4.2.1.12 extended key usage, RFC 9336), or null.</summary>
    public string? KeyUsageProblem()
    {
        if (ExtensionsDamaged)
        {
            return "The signer certificate's extensions could not be read.";
        }

        // digitalSignature is bit 0 and nonRepudiation bit 1: 0x80 and 0x40 of the first octet.
        if (KeyUsage is { } ku && (ku & 0xC0) == 0)
        {
            return "The signer certificate's key usage does not include digitalSignature or nonRepudiation.";
        }

        if (ExtendedKeyUsage is { Count: > 0 } eku)
        {
            foreach (string purpose in eku)
            {
                if (Array.IndexOf(OnePdf.Internal.SignatureVerifier.DocumentSigningPurposes, purpose) >= 0)
                {
                    return null;
                }
            }

            return "The signer certificate's extended key usage does not allow signing documents.";
        }

        return null;
    }
}
