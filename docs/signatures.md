# Signatures: verifying, signing, two-phase signing and the signed bytes

OnePDF reads the signatures in a PDF as data, checks them, and writes new ones. It never runs anything in the file and never touches a
network: no certificate downloads, no OCSP or CRL fetches, no time-stamp requests (the time-stamp authority and any remote signer are
reached only through callbacks you supply). Verification is on demand; opening a document does no signature work.

- [Verifying](#verifying) (`VerifySignatures`): what is checked, changes after signing, known attacks, limits.
- [Signing](#signing) (`Sign`, `AddDocumentTimestamp`): PAdES and `adbe.pkcs7.detached`, certification, visible signatures.
- [Two-phase signing](#two-phase-and-external-cms-signing) (`AddSignaturePlaceholder`, `PdfSignatureHole`): you build the CMS.
- [The signed bytes and the whole file](#reading-the-signed-bytes) (`OpenSignedData`, `OpenRead`).

## Verifying

    using var doc = PdfDocument.Open("contract.pdf");
    var options = new PdfSignatureVerifyOptions { TrustAnchors = [rootCertificate] };
    PdfSignatureReport report = doc.VerifySignatures(options);
    foreach (PdfSignatureVerification v in report.Signatures)
    {
        Console.WriteLine($"{v.Signature.FieldName}: valid={v.IsValid} integrity={v.Integrity} signature={v.SignatureCheck} chain={v.Chain} coverage={v.Coverage}");
    }

`doc.GetSignatures()` lists `PdfSignature` objects without verifying (name, reason, location, contact, `/M`, `/SubFilter`, `/ByteRange`,
`Contents`, `CertificationLevel`, `FieldLock`, `CoveredRevision`). `PdfFormField.GetSignature()` gives one field's.

### What is checked

Each check has its own result; `IsValid` is true only when the byte range is valid, the digest matches, the signature verifies, the chain is
`Trusted` at the validation time, any time-stamp is valid (its imprint and signature check out and its authority chain is `Trusted` at the token's time), revocation is not `Revoked`, and nothing after the signature makes the result not valid (see [changes after signing](#changes-after-signing)). A weak algorithm and
unchecked revocation are warnings, not failures.

| Result | Meaning |
|---|---|
| `ByteRange` | `Valid`, or why not (`Missing`, `Malformed`, `DoesNotStartAtZero`, `OverlapOrGap`, `OutsideFile`, `ContentsMismatch`, `DoesNotCoverRevision`) |
| `Integrity` | the digest of the signed bytes equals the digest the signature commits to (`messageDigest`, or the signed content for the legacy forms) |
| `SignatureCheck` | the signature over the signed attributes verifies with the signer certificate's key |
| `Chain`, `ChainElements` | the chain from the signer certificate at `ValidationTime`: `Trusted`, `UntrustedRoot`, `Expired`, `NotYetValid`, `Incomplete`, `Revoked`, `Invalid` |
| `Timestamp` | the RFC 3161 token: imprint, the authority's signature, its chain at the token's time, the time itself |
| `Revocation` | `NotChecked` unless `RevocationCheck` was supplied |
| `Coverage`, `Changes` | see below |
| `Warnings` | everything that went wrong or could not be checked, in words |

A check that cannot run (an unsupported algorithm, no signer certificate) is `NotChecked` with a warning, never a crash.

#### Byte range (ISO 32000-2 12.8.1)

The range must be four non-negative integers `[0 b c d]`; the bytes from `b` to `c` must be exactly the hex string `<...>` that is the value
of `/Contents` (a range that leaves out only the digits between the brackets is accepted with a warning); `c + d` must be where a revision
ends (an update's `%%EOF`), possibly followed only by white space, or the end of the file. All offsets are checked as `long` against the file
length before anything is read. Linearized files chain their first-page cross-reference section after the main one although it lies earlier
in the file; it counts as the same revision, not as an update. `CoveredRevision` is the index in `PdfDocument.Revisions`.

#### Algorithms

| Kind | Supported |
|---|---|
| Sub-filters | `adbe.pkcs7.detached`, `ETSI.CAdES.detached`, `ETSI.RFC3161`; `adbe.pkcs7.sha1` (weak); `adbe.x509.rsa_sha1` is reported unsupported and weak |
| Digests | SHA-1 (weak), SHA-256, SHA-384, SHA-512. SHA-224 is reported unsupported |
| Signatures | RSA PKCS#1 v1.5 (`rsaEncryption` or `shaNWithRSA`), RSASSA-PSS (hash and MGF1 hash equal, salt as long as the hash is what the platform checks), ECDSA (DER, any curve the platform has) |
| CAdES | the signing-certificate attribute (v1 and v2) must name the signing certificate |

The signature algorithm must agree with the digest algorithm of the signer info; if they differ the signature is `Invalid`. RSA keys below
2048 bits are flagged weak. The CMS reader accepts BER (including indefinite lengths) and checks every length before slicing; it is bounded
(nesting 32, 16 signers, 256 certificates, 64 attributes per set, 1 MiB of embedded content).

#### Time and chains

The validation time is, in order: `PdfSignatureVerifyOptions.ValidationTime` if set; the time of a verified time-stamp token
(`TimePolicy.Auto`); the `signingTime` attribute (or `/M`), flagged as the signer's unverified claim; otherwise now. `TimePolicy.Now` forces now.
The chain is built with the platform's `X509Chain` with downloads and revocation checking off, using the certificates in the signature, the
`ExtraCertificates` and the trust anchors. Without anchors (and without `UseSystemTrustStore`) no chain is trusted. Where the runtime has no X.509 (`PdfCryptoProvider.SupportsCertificates` is false) no chain is built and `Chain` is `Unknown`; see [crypto.md](crypto.md).

Revocation: pass `RevocationCheck`, a function that answers for a certificate and its issuer from CRLs or OCSP responses you already hold.
Without it the result says revocation was not checked. Revocation data embedded in a signature is not used.

### Changes after signing

What stays allowed after signing:

- further signatures that show nothing, or whose signer the caller trusts;
- time-stamps that show nothing, and validation data;
- the document's information, such as its title and dates;
- filling in text and list fields that were empty and showed nothing when the document was signed (ticking a check box or choosing a
  radio button isn't covered);
- additions that show nothing, such as an empty form field without a box.

The signer's own permissions can narrow this further. Anything else that could change what a page shows makes the result not valid: it
isn't allowed, or it couldn't be checked. That includes comments, highlights and other markup. Anyone can fill in an empty field, and a
trusted later signer can cover page content. Some tools change more than the value when they fill in a form; that can make the result
not valid.

The rules are the library's own, and a viewer may judge a file differently. Don't take a valid result as proof that no viewer can show
anything but what was signed.

#### Results

| Result | `Coverage` | What tells it apart | `IsValid` |
|---|---|---|---|
| Nothing follows the signed bytes | `WholeDocument` | | can be true |
| Later changes, all allowed | `EarlierRevisionAllowedChanges` | every entry of `Changes` has `Allowed = true` | can be true |
| A change that isn't allowed | `EarlierRevisionDisallowedChanges` | a change with `Allowed = false` and `IsUncheckedVisibleContent = false` | false |
| Visible content that couldn't be checked | `EarlierRevisionDisallowedChanges` | changes with `IsUncheckedVisibleContent = true`; `HasOnlyUncheckedVisibleContent` is true when nothing else stands against the changes | false |
| Unknown | `Unknown` | the check couldn't account for all bytes, readers may resolve the file differently, or the analysis stopped early; a warning says which | false |

If several apply, "not allowed" comes before "couldn't be checked", and both before "unknown". All changes stay listed, and all warnings
stay. `IsValid` also needs every other check in the table above to pass.

**The option `AllowUncheckedVisibleContent`** (off by default) turns "couldn't be checked" back into allowed, for callers who show the
listed changes to a person. The changes keep `IsUncheckedVisibleContent = true`. It never accepts a change that isn't allowed, or a file
whose changes couldn't all be read. **The risk:** anybody, without a signing key, can make such a change, and it can cover or replace
what the signer saw. Turn it on only when a person looks at the listed changes and at the pages before relying on the result.

Set `AnalyzeModifications = false` to skip the comparison: a file that was changed after signing then gets `Unknown`, so it is not
valid. `Integrity` and `SignatureCheck` still say whether the signature itself is intact.

#### What to know before relying on a valid result

- **Anyone can fill in an empty field**, without a key. The fill can put anything inside that field's box, however large the box is, and
  it replaces the field's own background and border.
- **A later signer you trust** can cover page content with the appearance of their signature.
- **Put all signature fields into the document before the first signature.** An empty signature field with a visible box that is added
  later makes the earlier signature not valid.

#### How the check works

**Unchanged means written exactly as before:** the same tokens, byte for byte, apart from the white space between them, and the same
stream data. A comment counts as a difference. The order of the keys in a dictionary is free, the order of an array counts, and in
encrypted files strings are compared after decryption. In an object that may change (the catalog, a page whose `/Annots` grows, a
filled field, the form) every entry that isn't an allowed change must be written as before. The same value written differently is not
allowed, except in the document information dictionary.

Two comparisons are made, and whatever either of them refuses is refused:

1. **What was written.** Every object written by later revisions is compared with its state in the signed revision (writing an object
   again, unchanged, is not a change).
2. **What the document resolves to.** The signed bytes are opened as a document of their own, and it is walked side by side with the
   current one from the catalog and the encryption dictionary. What an object is follows from where the signed document reaches it,
   never from what a later update says about it. An object reached in several places is judged in each. Page content, resources, the
   page tree and anything else not named below must resolve to the same values and stream data, whether or not an update lists the
   objects in its cross-reference data.

**What follows the signed bytes must read one way only.** Readers repair, search and guess differently, so everything after the signed
range is read a second time with no tolerance. It must be a chain of complete incremental updates: indirect objects, a cross-reference
table or stream that lists exactly those objects where they lie, `startxref`, its exact offset and `%%EOF`, with `/Prev` naming the
section before. Only white space and short comments may lie between, and the last `startxref` must be within the last 1,024 bytes of the
file. Among the things that give `Unknown`: a key written twice in a dictionary with different values, an object defined twice with
different bytes or not listed, a wrong `/Length`, a missing `endobj`, a `/Size` below the object numbers, a changed generation number,
an object that is only a reference to another, a number that isn't plainly written or is longer than 32 bytes, a hybrid `/XRefStm`, and a later trailer that
changes `/Root`, `/Encrypt` or an encrypted file's identifier.

**A viewer that rebuilds the file** ignores the cross-reference tables and collects objects itself. So once any byte follows the signed
part, the whole file is searched for other definitions of the objects in use; a second, different one gives `Unknown`. So does an
object stream that can't be decoded or is larger than the search reads (32 MiB decoded, far beyond what PDF writers produce). Blanks and NUL
bytes alone after the signed part, within the 1,024 bytes, don't start the search.

**What the check relies on must be readable as written.** Once something was changed after signing, the objects compared must not need
repair, in the signed revision or in an update: the changed objects and, for a change in a form, the fields above and below with what
holds their entries. When an update adds an object, this covers every object of the signed revision, because any of them could refer to
it. Needing repair means, for example: something left over where a value has ended, a missing `endobj`, a stray or unclosed bracket, a
malformed string, name or number, a key twice with different values, a comment with bytes other than printable ASCII and tab, a value that
is only a reference, or a wrong `/Length`. The result is then `Unknown`.

The result is also `Unknown` if a form's value or one of its form-wide entries may have changed and any field or widget has an entry of
the wrong type, such as a `/Ff` that is not an integer. After a change to the form's default resources or settings, every field must be
readable without repair.

An honest file that needs tolerance in any of these places gets `Unknown` too. A document time-stamp counts as one only when a signature
field holds it and its digest and signature match the bytes it covers.

#### Permission level and locks

The level is the `/P` of the DocMDP transform of the certifying signature (`/Perms /DocMDP` in the signed revision): 1 no changes, 2
form filling and signing, 3 also annotations. A field lock's `/P` can lower it. With no certification the level is taken as 2.

- **At every level:** `/DSS` validation data and document time-stamps that show nothing, in any order and number; the document information dictionary; a catalog
  `/Metadata` entry that names a new stream. A rewritten metadata stream that was signed is **not allowed**, although some tools rewrite
  it on every save.
  Also the catalog's `/Version`, added or raised to a version from 1.0 to 1.7 or 2.0, never below the one the header or the signed
  catalog gave, and never removed (ISO 32000-2 7.7.2).
  Also the catalog's `/Extensions`: it may be added, and may gain developer entries, such as the `/ESIC` that ETSI EN 319 142-1 5.6
  asks for (ISO 32000-2 7.12). A new entry is a dictionary, or an array of dictionaries, holding nothing but `Type`, `BaseVersion`,
  `ExtensionLevel`, `URL` and `ExtensionRevision`. Entries that were there when signed stay as they were.
- **Level 2:** also filling in empty text and list fields, adding further signatures, and adding form fields that show nothing.
- **Level 3:** also adding annotations that show nothing, removing ones that showed nothing, and changing an annotation's `/M`, `/NM`
  or `/CreationDate`. Any other added or changed annotation couldn't be checked.
- **Field locks:** a `/Lock` dictionary on a signature field, or a FieldMDP transform in the signature's `/Reference`, of this or an
  earlier signature: `All`, `Include` or `Exclude` with field names. A name in an `Include` list also covers the
  fields below it. A change to a locked field is not allowed whatever the level. `All` and `Exclude` do not cover a new
  signature field that one update adds to the form's `/Fields` or signs there, with a signature or document time-stamp
  that matches the bytes of that update (the certificate need not be trusted) and that no other field holds. The permission level and the rules for what
  shows on the page still apply. A field or widget that is new, has no widget or no `/T`, and
  holds a `/V`, and any new field or widget without a `/T`, are judged by the same lock: without a name, `All` and `Exclude`
  cover it. A `/Fields` list that cannot be read in full
  (not an array, a name that is not a string, or more than 100,000 names) locks every field. So does a `/Lock` or
  FieldMDP transform that does not say what it locks (no `/Action` of the three, or a `/Lock` that is not a dictionary).
- **What limits changes has to be readable.** A changed file is `Unknown` where a `/P` of a DocMDP or FieldMDP transform or of a
  `/Lock` is not 1, 2 or 3; where `/Lock`, the catalog's `/Perms` or its `/DocMDP` is not a dictionary; or where `/Reference` is
  not an array of dictionaries whose `/TransformMethod` is a name and `/TransformParams` a dictionary, with, for those two
  methods, a name as `/Action` and an array of strings as `/Fields`. A missing entry is not affected.

#### What counts as showing nothing

Viewers draw annotations and fields that have no appearance from their other entries, so a missing appearance is not enough. A new
form field shows nothing when its rectangle has no area, it has no appearance, and it has no value or other entry that a viewer would
draw from. A new signature field, signature or time-stamp shows nothing when its rectangle has no area and its appearance, if it has
one, paints nothing. Of other annotations only a Link without a border and a closed Popup, both without an appearance, show nothing. An added annotation with an action other than one plain URI or GoTo, or a reply to
another annotation, couldn't be checked, and so couldn't an annotation or widget that existed before and is listed once more.

Highlight, underline, strike-out, squiggly, caret and all other markup added after signing couldn't be checked. See
[markup-annotations.md](markup-annotations.md).

#### Further signatures

A signature that shows nothing is allowed. A visible one is allowed and listed when its cryptography is valid, it chains to one of your
trust anchors, it covers the update that adds its appearance, and that appearance brings along every resource it names. Key usage and
revocation count as your options say; a broken embedded time-stamp doesn't count against it. The check judges only that signature's
cryptography and chain, not the changes made after it. A visible document time-stamp couldn't be checked.

Without trust anchors (or `UseSystemTrustStore`) no later signer is trusted, so a file with a later visible signature is not valid.

#### Appearances

Appearances that have to paint nothing, and those a form fill brings, are read strictly: an unfiltered or
Flate-compressed form of up to 1 MiB decoded. Anything the check doesn't know couldn't be checked.

#### Form fields

- **Filling in** is allowed for a field that had no value and showed nothing when signed: its appearances paint nothing (a field whose
  signed appearance draws a background or border couldn't be checked) and a list box has no selection. The new appearance may hold
  only what ordinary form tools write (text, paths and colours, no images or other objects) and must stay in the field's box. A later
  update may correct the value again.
- **Fields with the same full name** are one field and are judged together: filling one is allowed only if each of them may be
  filled, and a lock on the name covers all of them. Names are compared part by part, so `total.` is `total`. An update that adds a
  field under the full name of a field that is already there is not allowed, whatever the new field holds. A mapping name (`/TM`) counts as a name, and adding, changing or removing that of an existing
  field is not allowed. An entry of the form's `/Fields` is named from the top as well as through its `/Parent`. An update may not
  give, change or remove a `/V` of its own on a widget without a `/T` under a field, whether the widget is new, reuses an
  object number or was there before. A value on a kid of an added field, at any depth, is judged like a value on an added field:
  it couldn't be checked. The result is unknown when an added field has a name that is not a well-formed, printable text string, is
  not linked to its parent and kids by references, or has a reference that leads nowhere.
- **Check boxes and radio buttons:** any change to the value or state (`/V`, `/AS`) after signing couldn't be checked.
- **Changing a value that was already there**, or an appearance without the value, couldn't be checked.
- **Not allowed:** changing a read-only field, a push button's appearance, or an unsigned signature field's appearance. A field
  below a read-only field or a push button is one, whatever its own entries say.
- **The form itself:** `/SigFlags` may gain bits and `/DR` may gain resources, unless something signed uses the new name without
  bringing it along. A changed `/DA`, `/Q` or existing `/DR` entry makes the result not valid. Setting `/NeedAppearances` to false is allowed;
  setting it to true, or adding a `/DA` or `/Q`, is allowed only if the signed form has no fields other than signature fields. Some
  form libraries set `/NeedAppearances` by default: turn that off when filling a signed file.
- Entries removed, replaced or reordered in a page's `/Annots` or the form's `/Fields` are refused, apart from removing entries that
  showed nothing where the level allows it.

**Added objects** have to be accounted for: each object that an update adds must be reached, in that update, through the entries
that an understood change brings with it (information, metadata, validation data, form fields, annotations, signatures and
appearances with their resources). Otherwise the result is unknown. An empty form and a leftover cross-reference stream that
nothing names, as some writers leave behind, are accepted.

New objects take the category of the changed object that refers to them. Each `PdfSignatureChange` has the object number, a
`PdfChangeCategory` (`FormFieldValue`, `NewSignature`, `Annotation`, `PageContent`, `ValidationData`, `Other`), whether it is allowed,
whether it is unchecked visible content, and a reason.

### Known attacks and what the result says

The published attacks on PDF signature validation (universal signature forgery, incremental saving, signature wrapping, shadow and
certification attacks) are reproduced by crafted files in `tests/OnePdf.Tests/Signatures/`. **Detected** means `IsValid` is false.
**Advisory** means the permission level of the document lets the change through, so `IsValid` stays true and the change is listed in
`Changes` (with its category and `Allowed = true`); callers who show a document as "signed and unchanged" should show those entries.
**Not checked** means `IsValid` is false with `IsUncheckedVisibleContent` set, unless you turn `AllowUncheckedVisibleContent` on.
The tables cover the variants tested; they are not a claim that every trick is caught.

| Class | Variants tested | Outcome |
|---|---|---|
| Universal signature forgery | `/ByteRange` or `/Contents` absent, null, empty, all zeros, wrong type, `[0 0 0 0]`, negative, real numbers, wrong count, shifted gap, indirect object or indirect number | Detected. An indirect `/ByteRange` or `/Contents` is refused (`Malformed`) even when it is correct, because the specification requires direct values |
| Incremental saving | rewritten content, page, page tree, catalog, font; objects appended after `%%EOF` with no table, with a trailer only, or with a bad `startxref`; a trailer that points at a new catalog; an update stretched into the signed range; a rewritten signature dictionary or catalog to lower the certification | Detected. Data after the last `%%EOF` is reported as an unsigned change; a later `/Root` that differs from the signed one is a disallowed change |
| Signature wrapping | second range starting early or inside the first, extra objects or a new table hidden in the excluded area, range moved past them, wrong lengths, more than one gap | Detected: the gap must be exactly the `/Contents` string and the range must end at a revision boundary |
| Shadow: hide and replace | page content, page objects, font replaced by an update; xref switching to a second definition prepared before signing | Detected |
| Shadow: form values | a field's value or appearance replaced, or pointed at a prepared appearance stream | A field that already showed something: not checked at P=2 or 3, detected at P=1. Filling an empty field: **advisory** at P=2 or 3 |
| Evil annotation | annotation added that shows on the page | Detected at P=1 and 2; not checked at P=3 |
| Evil annotation as a form widget | a widget with an appearance added | Detected at P=1; not checked at P=2 |
| Sneaky signature | an unsigned signature field with an appearance added; a signature added under P=1 | The field is not checked at P=2 and detected at P=1; the added signature is detected at P=1 |
| Certificate | untrusted root, expired signer at the validation time, key usage without `digitalSignature`/`nonRepudiation`, extended key usage for TLS or time-stamping only, a time-stamp signed by a certificate without the time-stamping purpose | Detected (`Chain`, `KeyUsage`, `Timestamp`) |

`RequireSigningKeyUsage` (default true) makes a certificate that may not sign documents fail `IsValid`; with it off the problem is still
in `KeyUsage` and the warnings. A key usage extension needs `digitalSignature` or `nonRepudiation`; an extended key usage, when present,
must include document signing, e-mail protection, Adobe PDF signing or any purpose.

Two things the result does not do: it reads signatures from the newest catalog only, so a later `/Root` whose catalog has no `/AcroForm`
shows no signatures (the report says so and is never "all valid"); and a field whose `/FT` is not `/Sig` is not treated as a signature.

### Limits

A signature value larger than the file cannot occur; the excluded area is capped by `PdfLimits.MaxMetadataBytes`; object comparison is capped
at 2^18 nodes per object and 2^20 changed objects, and the walk of the two documents in proportion to the file size; reaching a
cap never gives an accepted result. More than 1 GiB after the signed bytes, or a changed file larger than 1 GiB, gives `Unknown`. Cancellation is checked while the byte ranges are hashed and between signatures.

### Not done in verification

The public-key security handler, long-term validation data (`/DSS`) beyond noting it, CRL/OCSP parsing, and Ed25519/Ed448 (the platform
has no such primitive) are not part of verification.

## Signing

Signing is always an incremental update (ISO 32000-2 7.5.6), so the original bytes are an exact prefix of the output. An earlier
signature stays valid only if everything the update changes is allowed (see [changes after signing](#changes-after-signing)). The
document must be opened with `PdfOpenOptions.AllowEditing`; changes made through the mutable view before the call (a filled field, say)
are part of the signed update.

    using var doc = PdfDocument.Open("contract.pdf", new PdfOpenOptions { AllowEditing = true });
    var credential = PdfSigningCredential.FromCertificate(signerWithKey, [intermediate]);
    doc.Sign("contract-signed.pdf", credential, new PdfSigningOptions
    {
        FieldName = "Approval",                           // an unsigned signature field, or a new name
        Rectangle = new PdfRectangle(72, 72, 272, 132),   // omit for an invisible signature
        Reason = "I approve this contract",
        Timestamp = request => MyTsaClient.Post(request.RequestDer.ToArray()),   // makes it PAdES B-T
    });

`Sign` takes a `Stream` or a path and writes nothing unless the whole signature succeeded. It holds the output in memory (about the
file size). After a call, successful or failed, the document holds the pending signature objects: reopen the output (or the file) to
sign again; a second call on the same instance throws `PdfSigningException` (`DocumentUsed`). To sign more than once, chain the outputs:
sign, open the result with `AllowEditing`, fill a field if you like, sign again, add a document time-stamp.

### Profiles

| `PdfSigningOptions.Format` | Sub-filter | Signed attributes | Notes |
|---|---|---|---|
| `PadesBaseline` (default) | `ETSI.CAdES.detached` | `contentType` (id-data), `messageDigest`, `signingCertificateV2` | No `signingTime` (ETSI EN 319 142-1 6.3: the time is `/M`). The signer certificate and the chain you gave are embedded. With `Timestamp`: B-T, the token is the `signatureTimeStampToken` unsigned attribute. |
| `Pkcs7Detached` | `adbe.pkcs7.detached` | `contentType`, `messageDigest`, `signingTime` | For older consumers. |

Both use `issuerAndSerialNumber`, an empty detached `encapContentInfo`, digest identifiers with absent parameters (RFC 5754), and
`sha*WithRSAEncryption`, RSASSA-PSS (hash = MGF1 hash, salt = hash length) or `ecdsa-with-SHA*`. A pre-2.0 file that has no signatures
yet also gets `/Extensions /ESIC` (level 2 for CAdES, 1 for a document time-stamp; EN 319 142-1 5.6); a file that is already signed is not
touched there, since a catalog change would count against the earlier signature.

### Keys and external signers

`PdfSigningCredential.FromCertificate(cert, chain)` needs an RSA or ECDSA private key the process can use (`NoPrivateKey` otherwise).
`FromDer(certificateDer, signer, chainDer)` and `FromPkcs8(certificateDer, pkcs8Key, chainDer)` do the same from certificate bytes, without `X509Certificate2` (see [crypto.md](crypto.md)).

`FromExternalSigner(cert, signer, chain)` calls `signer(PdfSignRequest)` with the digest of the DER signed attributes, the hash algorithm,
the key type and the RSA padding; it returns the signature value (RSA: the raw signature; ECDSA: DER or IEEE P1363). OnePDF checks the
value with the certificate's public key and refuses a wrong one (`SignerFailed`). OnePDF does not build chains: `chain` is what gets
embedded after the signer certificate.

### Time-stamps

`PdfTimestampCallback` gets a `PdfTimestampRequest` (hash algorithm, message imprint, nonce, and the DER `TimeStampReq` with `certReq`
set) and returns the `TimeStampResp` or the bare token. OnePDF checks the status (granted or granted with modifications), that the token
is SignedData holding a TSTInfo, that its imprint equals the one sent and that it echoes the nonce; otherwise `TimestampRejected`. It does
not verify the authority's signature or trust at signing time; `VerifySignatures` does. `AddDocumentTimestamp` writes a `/DocTimeStamp`
field (`Timestamp1`, ...) whose token covers the whole file before it.

### Certification and locks

`PdfSigningOptions.Certify` adds the DocMDP transform (`/Reference`) and `/Perms /DocMDP`; only the first signature of a document may
certify (`CertificationNotFirst`). `FieldLock` writes a `/Lock` dictionary on the signature field.

**Signing a certified document.** The level is read from the certifying signature's own revision, as verification does, so a later
update cannot lower it (the lowest level wins if several signatures declare one). At levels 2 and 3 signing is permitted
(ISO 32000-2 12.8.2.2, Table 257) and nothing changes. At level 1 (`PdfCertificationLevel.NoChanges`) every change invalidates the
certification, so `Sign` and `AddSignaturePlaceholder` refuse up front with `PdfSigningException` and
`PdfSigningError.CertificationForbidsChanges`, before anything is written or the document is marked used. Set
`PdfSigningOptions.AllowBreakingCertification = true` to sign anyway, knowing viewers will report the certification as broken.
`AddDocumentTimestamp` is **allowed** at every level: Table 257 says that updates holding only the data needed to add a document
time-stamp (or DSS) are not changes. `VerifySignatures` agrees: the signature-shaped changes (new signature field and widget, the
appends to `/Annots` and `/Fields`, `/SigFlags`) made by an update that holds a document time-stamp are allowed at every level, so the
certification stays valid. Only those changes: a form value, a non-signature field or an annotation in the same update is still flagged,
and a regular signature added at P=1 (with `AllowBreakingCertification`) is flagged.

**What is refused on a certified or locked document.** `SaveIncremental`, `Sign`, `AddSignaturePlaceholder` and
`AddDocumentTimestamp` run the signature check on the update before writing it. With a certification, or a field lock with `/P`,
they refuse what the check would then call forbidden. With a lock without `/P` they refuse only what touches a locked field; other
changes are written, also those the check refuses on any signed file, such as new page content. What the check only can't confirm
is not refused. The update is compared with the newest signature that still holds, which is checked under every earlier lock and
the certification; the cost of a save therefore does not grow with the number of signatures. Nothing is written when a call is refused. Each of the three options classes has `AllowBreakingCertification` to
write anyway. Signing that is refused after the update was built leaves the document used: open it again to retry. A full `Save`
breaks every signature and is not checked.

**Warning when a signature loses its result.** An update can also cost an earlier signature its good result without being refused:
new page content on a file that is neither certified nor locked, a change that the check can only call unchecked, or a file whose
structure the check cannot account for once something is appended. `SaveIncremental`, `Sign`, `AddSignaturePlaceholder` and
`AddDocumentTimestamp` then list those signatures in `PdfDocument.SignaturesAtRisk` and add a warning to `Diagnostics`; the file is
written all the same, also in strict mode. Read the property right after the call. A signature that was not good before the call is not
listed. While nothing is lost, comparing the update costs about as much as verifying one signature of the file; once a signature is lost,
at most eight older ones are compared (fewer in a large file) and the rest are listed without a comparison.

None of this needs RSA or ECDSA. On a platform without them (a browser) the changes alone decide, as if the signatures were intact,
for the refusal and the warning alike.

**Documents with no pages.** A new signature field is a widget annotation on a page, even an invisible one, so a document whose page
tree is empty is refused with `PdfSigningError.NoPage` by `Sign`, `AddSignaturePlaceholder` and `AddDocumentTimestamp`. Signing an
existing unsigned signature field (`FieldName`) does not need a page and still works. A `PageIndex` outside a document that has
pages is an `ArgumentOutOfRangeException`.

### Visible signatures

A rectangle (or an existing field with one) gives a visible signature. Its normal appearance is a Form XObject built with the content
builder: an optional frame, an optional image on the left (a `PdfCreatedImage` of the same document, at most 40 percent of the width) and
text lines (default: signer name, date, reason, location), in Helvetica sized to fit up to 10 points. An existing field that already has an
appearance keeps it unless `Appearance` is given.

### Space for `/Contents`

The placeholder is `ContentsReserve` bytes (default: an estimate from the certificates, key size and, for a time-stamp, 8 KiB; 12 KiB for a
document time-stamp), written as twice as many hex digits and patched in place after the byte range is known. If the CMS does not fit,
`ContentsTooSmall` carries `RequiredBytes`; `PdfSigningResult.ContentsUsed` tells what an earlier signature of the same kind took. The
`/Contents` string of a signature dictionary is never encrypted (ISO 32000-2 7.6.2), and the reader does not decrypt it: the string of a dictionary with `/Type /Sig` or `/DocTimeStamp`, or one holding `/ByteRange`, is returned as stored. The rest of the update is encrypted like the document.

### Not done in signing

The time-stamp authority's own signature is not checked when signing. A time-stamp token is embedded as the callback returned it (a BER
token is not re-encoded to DER). Long-term validation data (`/DSS`, PAdES B-LT and B-LTA), several signers in one CMS, signature policies,
commitment types and `/Prop_Build` are not written. `Sign` does not support Ed25519 and Ed448 keys (the platform has no such primitive); build that CMS yourself with `AddSignaturePlaceholder`.

## Two-phase and external CMS signing

`Sign` builds the CMS itself and only knows RSA and ECDSA keys. When the CMS comes from somewhere else (an Ed25519, Ed448 or post-quantum
key, a hardware or remote signer that returns whole CMS structures, long-term-validation data added by another library, or a signer in
another process), use `AddSignaturePlaceholder`. It writes the same incremental update as `Sign`, with the same field handling (new or
existing field, appearance, `Certify`, `FieldLock`, `/Filter Adobe.PPKLite`) and the same one-attempt-per-instance and hardening rules, but
leaves `/Contents` as an empty reserved hex string and tells you where it is:

    using var doc = PdfDocument.Open("contract.pdf", new PdfOpenOptions { AllowEditing = true });
    PdfSignaturePlaceholder p = doc.AddSignaturePlaceholder("contract-signed.pdf", new PdfSigningOptions
    {
        FieldName = "Approval",
        SubFilter = "ETSI.CAdES.detached",     // or "adbe.pkcs7.detached"; any plain name is written as given
        Hash = HashAlgorithmName.SHA384,        // the digest returned in p.Digest
        SignerName = "Example Signer",
    }, contentsReserve: 20_000);

    byte[] cms = MyCmsBuilder.Build(p.Digest, p.HashAlgorithm);   // detached CMS over p.Digest, any algorithm
    p.Fill("contract-signed.pdf", cms);                           // or PdfSignatureHole.Fill(path, p.HoleStart, p.HoleEnd, cms)

The second step needs only the file and two numbers, so it can run in another process or on another machine: keep `p.HoleStart` and
`p.HoleEnd`, recompute the digest with `PdfSignatureHole.ComputeDigest(stream, start, end, hash)` if you did not keep `p.Digest`, and call
`PdfSignatureHole.Fill`. The signature of an existing document is read back with `PdfSignature.OpenSignedData()` (below).

**The hole.** `HoleStart` is the offset of the `<` that opens the `/Contents` hex string and `HoleEnd` is the offset just after the closing
`>`: both delimiters belong to the hole and are not signed. `/ByteRange` is `[0 HoleStart HoleEnd SignedLength-HoleEnd]` (ISO 32000-2
12.8.1, the form `VerifySignatures` accepts), so the signed bytes are the file with exactly the hole cut out. Between the delimiters are
`2 * contentsReserve` hex digits, all `0`; so `contentsReserve` counts **bytes of CMS**, the hole is `2 * contentsReserve + 2` bytes long,
and it can be 64 bytes to 4 MiB. `Fill` writes the CMS as uppercase hex from the first digit and leaves the rest `0`, which readers
ignore as trailing zero bytes after the DER. Nothing else in the file changes, so no offset moves.

`Fill` checks before it writes: the stream must seek, read and write; the offsets must be a hole of the right shape holding only
`0` digits (`PdfSigningError.BadHole`: wrong offsets, a file that is not the placeholder output, or a hole already filled); and the CMS must
fit, otherwise `PdfSigningException` with `ContentsTooSmall` and `RequiredBytes`. A failed `Fill` has written nothing and the stream
position is restored, so you can retry with a smaller CMS; if the CMS can never fit, run `AddSignaturePlaceholder` again on a freshly
opened document with a larger reserve. The output is not a valid signature until the hole is filled; `Sign`'s memory use applies (the update
is built in memory), while `Fill` and `ComputeDigest` stream.

`PdfSigningOptions.SubFilter` (placeholder only) overrides the sub-filter that `Format` implies; names starting `ETSI.` also declare
`/Extensions /ESIC` on a first signature. `Timestamp`, `RsaPadding` and `ContentsReserve` are not used by the placeholder; the CMS you
build decides them. Without a certificate the visible appearance and `/Name` use `SignerName` only.

## Reading the signed bytes

`PdfSignature.OpenSignedData()` returns a read-only, seekable `Stream` over the two byte ranges concatenated, the bytes the CMS digest
covers. It reads through the document's source on demand (nothing is copied into memory, however large the file), the ranges were
already checked against the file length, and it returns `null` when `/ByteRange` is missing, malformed, does not start at 0, overlaps or
reaches beyond the file. It does not say whether the signature verifies; `Verify` does. `PdfSignature.Contents` holds the raw
`/Contents` bytes (DER followed by the zero padding).

## The whole file as a stream

`PdfDocument.OpenRead()` returns a read-only, seekable `Stream` over the document's bytes exactly as they were when it was opened: the
file, the seekable stream, the copy made from a non-seekable stream, or the `ReadOnlyMemory<byte>`. In-memory edits and signing updates
are never in it, so it is the input a two-phase signer or a hash of the original needs. It reads on demand through the document's
source and holds no copy, so a large file is not loaded a second time. A file or stream that changed length since open throws
`PdfSourceChangedException` on the next read. After the document is disposed, reading or seeking throws `ObjectDisposedException`, as does
the stream's own disposal; disposing the stream does not affect the document. Memory the caller passed in is referenced, so changing
it while the document is open is the caller's error.
