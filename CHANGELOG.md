# Changelog

All notable changes are listed here. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and versions follow [Semantic Versioning](https://semver.org/).

## [Unreleased]

## [1.29.0] - 2026-12-24

**Update if your program relies on the signature check, or opens PDFs from people you don't know.** Earlier versions called some signed documents valid although a form value had been added to them, and with `AllowUncheckedVisibleContent` some where another program could show a changed value. A small file could also make reading its form or signatures take gigabytes of memory.

**Two things can need a change in your code.** Saving into a certified or locked document now throws when the certification or lock forbids the change. And a document that holds more values in memory than the new limits allow throws `PdfLimitException` until you raise them.

### Security

- When an update gives content to an object number that the signed document already refers to, where there was no object or only `null`, the signature check judges and lists what refers to it, as if the content had been written there. Before, a filled field could go unnamed, and with `AllowUncheckedVisibleContent` an added field or appearance could leave the signature valid.
- Two new limits bound the memory that reading takes. `PdfLimits.MaxValuesPerObject` (default 1,048,576) limits the array elements and dictionary entries in one object, and `PdfLimits.MaxValues` (by default one for each byte of the file, at least 4,194,304 and at most 16,777,216) limits those of all objects held in memory at the same time, together with the bytes of their strings and names (32 per value, 128 to 512 MiB by default). Past a limit, `PdfLimitException` names it. Both can be raised. A very large document that is held in memory as a whole can still reach the second limit, for example when it is edited and saved; raise `PdfLimits.MaxValues` for that. With the default limits, reading a file made to use as much memory as possible took about 1.5 GB for a file of up to 4 MiB and about 4.5 GB for one of 16 MiB or more (measured on 64-bit Linux). Checking signatures reads the signed part a second time and took more: about 2.5 GB for a file of up to 4 MiB and about 7 GB for one of 16 MiB or more. A program that opens files from strangers can set a lower `MaxValues`.
- Signature verification: a change to a field below a read-only field or a push button is judged as a change to a read-only field or a push button.
- Signature verification: an update that adds a form field under the full name of an existing field is not allowed.
- Signature verification: an entry of the form's field list is named from the top as well as through its `/Parent`, and the value that a widget without a name holds of its own under a field may not be given, changed or removed.
- Signature verification: a value on a kid of an added field, at any depth, is judged as a value on an added field.
- Signature verification: a mapping name counts as a field name and may not change; an added field must have well-formed names and sound references.
- Signature verification: the result is unknown when an update adds an object that no understood change accounts for.

### Added

- `PdfDocument.SignaturesAtRisk` names the signatures that the last signing call or `SaveIncremental` cost their good result, and `Diagnostics` gets a warning for each.

### Changed

- A program that saves changes a certification or a field lock forbids into a signed document now gets `PdfSigningException` (`CertificationForbidsChanges`) and nothing is written: `SaveIncremental`, `Sign`, `AddSignaturePlaceholder` and `AddDocumentTimestamp`. Before, `SaveIncremental` wrote them and the signature became invalid. Set `AllowBreakingCertification` in the save, signing or time-stamp options to write them anyway.
- The signature check does a bounded amount of work on every file. Where it cannot follow something to the end, the result is unknown.

### Fixed

- Signature verification: developer extensions (`/Extensions`, such as `/ESIC`) declared after signing no longer make a signature not valid.
- Signature verification: a certification that allows no changes stays valid when validation data is added besides a document time-stamp, also where the form is written inside the catalog.
- Signature verification: a catalog `/Version` added or raised after signing no longer makes a signature not valid.
- A page whose `/Type` is damaged was dropped, and a file with no other page could not be loaded. It is read as a page again.
- Signature verification: after a lock on all fields, or all but a list, a new signature or document time-stamp no longer costs the earlier signature its valid result.
- Signature verification: a new field that a lock covers may not hold a value, also without a widget or a name, and no field without a name may be added under it, whatever the options.

### Known issues

- **Redaction can leave removed text in the saved file.** Affects 1.6.0 to 1.29.0. `Redact` and `ApplyRedactAnnotations` clean the page content, but not: the XFA copy of a form (the IRS Form W-9 has one); the original of tagged content in a form XObject, and its replacement text; tags of removed links, fields and file attachments, and tag titles; tooltips, choices and files of kept annotations; other widgets of a cleared field; files listed by a page's `/AF`; scripts chained behind an action or on a bookmark; document properties, unless `MetadataTerms` names the text; XMP values written with entities; a page's `/PieceInfo` and `/Metadata`. For XFA, call `doc.Catalog.GetDictionary("AcroForm")?.RemoveEntry("XFA")` before saving. For tags, call `doc.RemoveTags()` (1.12.0 and later) after searching for the text and before `Redact`; before the search it can change the reading order, and a phrase may not be found. Search the saved file for the text again before you pass it on. The other ways around are in `docs/redaction.md`.
- **A damaged file whose page tree is lost can open with no pages and no report of lost ones** (from 1.0.0). `ApplyRedactAnnotations` then does nothing without a warning; check `PageCount`.

## [1.28.3] - 2026-12-24

### Security

- A form field's value could still be changed after signing in some cases without making the signature invalid.

### Changed

- Signature verification can now report a file as not valid when something was changed after signing and an object the check relies on can only be read by repairing it, a form field has an entry of the wrong type, an object was added that the signed file already referred to, or a permission, lock or signature reference entry cannot be read.

### Fixed

- **Some fax-compressed images were decoded wrongly.** `CCITTFaxDecode` data in Group 3 (`/K` 0 or more) with fill bits before its end-of-line codes came out with wrong rows unless the file also set `/EndOfLine true`. Fill bits are now accepted before any end-of-line code, as ITU-T T.4 and ISO 32000-2 7.4.6 allow. Zero bytes after the last row no longer cause a warning about damaged data or a wrong last row. With `/EncodedByteAlign true`, four padding bits before a row without an end-of-line code could be read as part of such a code, so rows were lost or damaged. All earlier versions are affected.

## [1.28.2] - 2026-12-23

### Security

- The look of a signed form field could still be changed in some viewers without making the signature invalid.
- Fields below a locked parent field now count as locked.

### Fixed

- **Fixes the known issue in 1.28.1:** adding a signature or filling in a field with OnePDF could make an earlier signature count as not valid although nothing else had changed. Saving a document opened with `AllowEditing` no longer rewrites what it did not change. Numbers (`612.00`, `576.0`, `+5`), strings (hexadecimal or literal, escapes, line breaks), names (`/A#42`) and entries with the value `null` are written back as the file had them, so filling in a form, adding a signature or adding a time-stamp no longer makes an earlier signature fail its check only because something was written differently. Encrypted strings are encrypted again from their value. PDF/A and PDF/UA saves write everything in the normal form, as before.

  Not covered: a comment inside an object is not written back when the object is rewritten, and an earlier signature can then be reported as not valid.

## [1.28.1] - 2026-12-23

### Security

- **Signature verification: a changed PDF could be reported as valid.** In versions 1.4.0 to 1.28.0, `PdfSignatureVerification.IsValid` could be true for a PDF whose visible content was changed after it was signed. The check of what follows a signature is now much stricter. **If you relied on `IsValid` for PDFs you received, verify them again with this version.** Signing PDFs was not affected.

  What stays allowed after signing:

  - further signatures that show nothing, or whose signer the caller trusts;
  - time-stamps that show nothing, and validation data;
  - the document's information, such as its title and dates;
  - filling in text and list fields that were empty and showed nothing when the document was signed (ticking a check box or choosing a radio button isn't covered);
  - additions that show nothing, such as an empty form field without a box.

  The signer's own permissions can narrow this further. Anything else that could change what a page shows makes the result not valid: it isn't allowed, or it couldn't be checked. That includes comments, highlights and other markup. Anyone can fill in an empty field, and a trusted later signer can cover page content. Don't take a valid result as proof that no viewer can show anything but what was signed; see `docs/signatures.md`.

### Added

- `PdfSignatureChange.IsUncheckedVisibleContent` and `PdfSignatureVerification.HasOnlyUncheckedVisibleContent` tell "couldn't be checked" apart from "not allowed".
- `PdfSignatureVerifyOptions.AllowUncheckedVisibleContent` (off by default) accepts such changes, for applications that show them to a person. Anyone can make such a change without a signing key, so read its documentation before turning it on. With it on, markup added after signing is accepted whether or not a later signature follows; before, a later signature made the same markup count as not allowed.

### Changed

Honest files that were valid before can now be reported as not valid:

- **A later visible signature** counts only if its signer chains to one of your `TrustAnchors` (or to the system store, if you use it). If you trust only the first signer, a document signed by several people can become not valid.
- **An empty signature field with a visible box**, added after the first signature, makes that signature not valid. Put all signature fields into the document before the first signature.
- **Check boxes and radio buttons:** ticking or changing one after signing couldn't be checked, so the file isn't valid.
- **Form filling:** some tools change more than the field's value, for example they ask viewers to redraw the whole form or write its settings differently. Files filled in with such tools after signing are no longer valid.
- **Markup** such as comments and highlights added after signing couldn't be checked, so the file isn't valid.
- **Files that readers could take in more than one way** after signing get `PdfSignatureCoverage.Unknown`, for example if an older version of an object still in use can be found in the file.
- **`AnalyzeModifications = false`:** a file that was changed after signing now gets `Unknown` and isn't valid. `Integrity` and `SignatureCheck` still tell whether the signature itself is intact.

## [1.28.0] - 2026-12-17

### Added

- `PdfPage.UserSpaceToPageSpace`, `PageSpaceToUserSpace`, `ToPageSpace` and `ToUserSpace` (points and rectangles), and `PdfMatrix.TryInvert`: convert between default user space (annotation `/Rect`, redaction regions, stamps) and the upright page space that text extraction reports its bounds in, with `/Rotate`, the crop box and `/UserUnit` handled exactly as extraction does. The docs now define both spaces (`docs/reading.md`).

### Fixed

- Tagging happy path: a link annotation on a page with `/UserUnit` other than 1 is matched to the text block under it (the conversion ignored the unit).

## [1.27.0] - 2026-12-11

### Added

- `PdfCryptoProvider` (with `PdfIncrementalHash` and `PdfCryptoUnavailableException`): the cryptography OnePdf uses where security depends on it (standard security handler hashes, random keys and salts, AES; signature digests and time-stamp nonces). `PdfCryptoProvider.Current` defaults to the runtime's cryptography; a platform whose runtime has none (Android under NativeAOT, where any `System.Security.Cryptography` call ends the process) sets it once to a provider backed by its own API. Without one, those operations throw a typed error instead of ending the process. `SupportsCertificates` lets such a platform have signing and signature checks refused up front.
- Layout: opt-in synthetic bold for families that have no bold face. `TextStyle.SyntheticBold`, `TextDescriptor.SyntheticBold(bool)` and `TextSpanDescriptor.SyntheticBold(bool)` draw runs that ask for a weight of 600 or more but got a lighter face filled and stroked (text rendering mode 2, line width 4% of the size). Off by default; advances, extracted text and tagging do not change.
- Layout: `LayoutDocument.Diagnostics` now carries the paragraph engine's warnings (a word wider than its line) and one entry for every code point no font of the text can draw, naming the families tried, once per document.

- Signing and checking signatures without the runtime's X.509 support. `PdfSigningCredential.FromDer(certificateDer, signer, chainDer)` and `FromPkcs8(certificateDer, privateKeyPkcs8, chainDer)` take certificate bytes (read in managed code, RFC 5280) instead of an `X509Certificate2`, and the CMS (RFC 5652, PAdES) is built the same way as before. `PdfCryptoProvider` gains `RsaVerify`, `EcdsaVerify`, `RsaSign`, `EcdsaSign` (SubjectPublicKeyInfo and PKCS #8 keys, PKCS#1 v1.5 and PSS) and `SupportsPublicKeySignatures`; the defaults use the runtime's RSA and ECDSA, and a platform overrides them. Verification reads the signer certificate in managed code (key, key usage, extended key usage, validity, name). Where `SupportsCertificates` is false the chain is not built and `PdfChainStatus.Unknown` is reported instead of an exception; `PdfSignatureVerification.SignerCertificateDer`, `SignerName` and `PdfTimestampResult.CertificateDer` give the certificate without an `X509Certificate2`. The existing `X509Certificate2` paths are unchanged, and the new signatures verify with the runtime's `SignedCms`.

### Changed

- Layout: text with no line height set, in a font whose own line is taller than 1.2 em, now gets a line box that covers the ink of its shaped glyphs (outline bounds plus cursive and mark placement) instead of always the 1.2 em box, so Nastaliq lines no longer overlap. Text whose glyphs fit 1.2 em (including all Latin text in the bundled fonts) and every explicit line height are unchanged; Arabic text whose marks or tall letters reach past the box gets taller lines.
- Extraction groups glyphs into lines by the baseline their run was set on, not the text-rise-shifted position, so scripts that step letters along a slope with `Ts` (Nastaliq) read back as whole words and lines. Text with ordinary superscript rises reads the same.
- Layout: a run is shaped with the face that has most of its letters and marks put first in the font chain, so spaces, commas and digits inside Urdu or Arabic text come from the script's own font rather than from a Latin family listed before it (which cut words apart and spaced them with the wrong space). Runs the first face covers are unchanged.
- Layout now uses `RecursiveAI.OneFont` 1.9.0 (was 1.1.0): cursive attachment and mark placement of Nastaliq are corrected there (words sit on their baseline and no longer break into pieces), the font's distance adjustments (`dist`) apply to Arabic-script text so spaces, word ends and the comma keep their widths, and combining marks are zero-width in fonts whose GDEF table does not class them.
- Saving no longer touches the runtime's cryptography: the trailer `/ID`, font subset tags, image de-duplication keys, PDF/A conversion and redaction bookkeeping use a managed SHA-256 (FIPS 180-4) and a non-cryptographic unique-bytes source, so a document with fonts and images saves on platforms with no cryptography library. Content-derived values are byte-identical to before.
- The MD5 of the revision 2 to 4 security handlers is now managed (RFC 1321), so reading RC4 documents needs no cryptography library either.

## [1.26.3] - 2026-12-08

### Fixed

- Importing pages: a source whose optional content configuration has an explicitly empty `/Order []` (no groups in the layer panel, visibility unchanged) now gives the target an `/Order` that does not list those groups, whatever order the sources are imported in; before, the empty order was dropped and the groups appeared in the panel. An `/Order` made of indirect arrays that are shared (each level referencing the next one several times) was expanded into a tree and failed with a limit error; each indirect array is now copied once and stays shared in the target, and an array that contains itself is cut at the repeat.

## [1.26.2] - 2026-12-05

### Fixed

- Importing pages (`ImportPages`, merge, split and the other page operations) now carries the source's optional content configuration along with the groups: the `/AS` auto-state rules, `/Order`, `/RBGroups` and `/Locked`, with every group reference moved to the imported copy. Before, only each group's on/off state was kept, so groups that a View auto-state rule hides were drawn after import, and the layer order, radio-button groups and locks were lost. Entries for groups that did not come along are dropped. Entries from several sources are appended to the target's, and groups from a source without `/Order` are listed in the target's `/Order` when it has one. Alternate configurations (`/Configs`) are not carried.

## [1.26.1] - 2026-12-04

### Fixed

- PDF/A conversion: a file that had no XMP packet now lists `MetadataWritten` among the changes, as the packet is written. A simple font whose embedded CFF program was labelled `CIDFontType0C` (or the reverse) is relabelled to match its font kind (ISO 19005-2 6.2.11.4.1). Level U conversion maps a Type 3 glyph whose name carries no character to a private-use code, so the `/ToUnicode` map is complete (6.2.11.7). A JPEG 2000 image without its signature box or JP2 Header box is refused instead of passing the check (6.2.8.3).
- PDF/A check: a signature reference dictionary with `/DigestMethod`, `/DigestValue` or `/DigestLocation` is reported (ISO 19005-2 6.1.12). Fonts named only in the AcroForm `/DR` are not checked as used fonts; a Type 1, MMType1 or Type 3 font whose `/Differences` names are all in the Adobe Glyph List needs no `/ToUnicode` even when it is not marked symbolic; the `/ColorSpace` of a page thumbnail or of an image's `/SMask` is no longer reported as a use of a device colour space without an output intent (6.2.4.3).
- Substitute fonts: a Symbol or ZapfDingbats stand-in is reached through the Unicode of the glyph, not through the Latin cmap with the code, so Greek and math glyphs are drawn instead of the Latin letter of the same code. The documentation of `EmbeddingRights` now states the OS/2 `fsType` rule for versions 0 to 2 (the least restrictive bit wins).
- Tagging: an element with neither content nor children is reported as a warning. A Form XObject whose several text objects all belong to one element is wrapped whole at its `Do` and no longer warns about having several owners.
- Layout: Knuth-Plass breaking's last-resort pass no longer adds emergency stretch and counts a line with nothing to stretch as the worst possible (badness is not capped at 10000 there for lines that stretch), so it returns the cheapest set of breaks that the documented demerits allow; paragraphs that an earlier pass sets are unchanged. Lowercase and uppercase list letters repeat after `z` as page labels do (`aa`, `bb`, ..., `zz`, `aaa`), where they used to continue as `aa`, `ab`. Table of contents entries skip headings inside tables. A fixed line height keeps its line box when a synthesized superscript or subscript is in the line. A space before a page number in a wrapping text has the width of the text's own space. `Language` set on an element is used by a figure's tags and by a heading inside it. A `DefaultTextStyle` family list names fallbacks as it does on a text.
- `PdfStream.GetRawBytes` returned the AES ciphertext (initialisation vector and padding included) for a stream in an AES-encrypted file, because it read the bytes as they lie in the file. It now returns the stored (still filtered) bytes with the encryption removed, for RC4 and AES alike, as its description for other files always said. `GetDecodedBytes` and everything built on it were not affected. **Code that took raw bytes from an encrypted file with 1.0.0 through 1.26.0 got ciphertext (AES) and should read them again.**
- A number with a second decimal point or a minus after its digits was read as one number with the extra digits joined on (`1.2.3` as 1.23, `5-3` as 53); the rest after the stray character is now ignored, so they read as 1.2 and 5, as `docs/repair.md` says. The smallest 64-bit integer, -9223372036854775808, was read as a real and is now an integer.
- `PdfDate.TryParse` accepted a seconds field up to 99 (read as 59); only 00 to 60 are accepted now (ISO 32000-2 7.9.4), 60 still becomes 59.
- `PdfDocument.GetNamedDestination` did not find a name that `NamedDestinationNames` listed when the name-tree key was written as UTF-16 (or contained non-ASCII text), because it looked the name up as UTF-8 bytes. A GoToR or GoToE action whose `/D` is a name or string now reports a `PdfAction.Destination` carrying that name with `IsRemotePage` true, instead of none (ISO 32000-2 12.6.4.3).
- CCITTFaxDecode, Group 3 with `/EncodedByteAlign true`: the return-to-control code (six EOLs, each preceded by fill bits so that it ends on a byte boundary) was read as five more blank rows. It now ends the data.
- `SaveIncremental` on a document with no changes wrote a cross-reference section with no subsection (`xref` straight into `trailer`), which ISO 32000-2 7.5.4 does not allow and which qpdf treats as damage. It now lists the free-list head, so the section is valid.
- Interpreter: the `DefaultGray`, `DefaultRGB` and `DefaultCMYK` entries of a resource dictionary were ignored. When `g`, `rg`, `k`, `G`, `RG`, `K` or `cs`/`CS` with a device space select a colour, the entry for that device space is now used as the colour space (ISO 32000-2 8.6.5.6), if its component count matches. Images that use a device space are not remapped yet.
- A TrueType font recognised as MingLiU, PMingLiU or DFKai-SB by its name table, whose subset dropped `fpgm`, `prep` and `cvt `, was drawn with the stored component offsets of its composite glyphs, because its glyph programs only ran when one of those tables was present. They now run with empty font programs.
- Generated check box and radio button appearances: a `/MK /CA` such as `(3)` is a ZapfDingbats string, so its characters are font codes, but the code was looked up as Unicode and nothing was drawn (an Info diagnostic said the character was not in the font). The glyph of the code is now drawn.
- `docs/text-layout.md` described the glyphs of a replaced `/ActualText` span after the first as keeping their own geometry; extraction has always given them zero advance at the first glyph's origin, so the first glyph's box covers the span and the words stay whole. The description now says so.

## [1.26.0] - 2026-12-03

### Added

- `PdfLimits.MaxDrawCallsPerPage` (default 2^21) and `PdfLimits.MaxGlyphsPerPage` (default 2^19). They bound what one page can make the interpreter hand to a device and what text extraction keeps, whatever the content does. `PdfLimits.Unrestricted` lifts both. No page in about 14,000 sample files reaches either.
- `PdfLimits.MaxFilterChainLength` (default 32, lifted by `PdfLimits.Unrestricted`): the most filters a stream's `/Filter` array may list. Real files use one to three; none of the committed files or about 13,700 sample files has more than six. A longer chain makes `PdfStream.GetDecodedBytes` throw `PdfLimitException` (an inline image stops its page with the same error) before any stage runs.
- `PdfShading.FunctionLimitExceeded`: true once a Type 4 function in the shading ran past `PdfLimits.MaxType4Operations` and was stopped, so a device can tell that the colours are not reliable.

### Fixed

- A page could fill memory without reaching any limit. Thirty nested forms that each drew the next one twice made a billion draws; the operator limit was the only bound and the display list passed 1.5 GiB. A string of five million characters made text extraction hold every glyph and pass 1.5 GiB in about a second. Interpretation now stops with an error diagnostic at the draw-call and glyph limits above; the page's earlier content, and the text before the glyph limit, are kept.
- A Type 4 function that ran past `PdfLimits.MaxType4Operations` as a Separation or DeviceN tint transform was stopped silently and the page was drawn with a wrong colour. It now records a warning (an error in a strict document), once per transform; the same goes for a soft-mask `/TR` function, which falls back to identity.
- A Type 4 function in a shading (axial, radial, function-based, or the parameter function of a mesh) that ran past `PdfLimits.MaxType4Operations` was stopped silently. It now records one warning per shading (an error in a strict document) and sets `PdfShading.FunctionLimitExceeded`.
- A `/Filter` array of thousands of names took about a second and allocated more than 256 MB, because every stage allocated its own buffers and each stage's message was appended to an ever longer string. The array length is now bounded (`PdfLimits.MaxFilterChainLength`) and a chain's messages are cut at 1,024 characters, so decoding a long chain is linear in its length.
- SVG in Layout: `SvgLimits.MaxLayerDepth` was never applied and a `use` chain deeper than `SvgLimits.MaxReferenceDepth` silently dropped the rest. Both now fail the document with `PdfLimitException`, as `docs/layout-svg.md` says. A document that nests more than 32 opacity groups, or chains more than 32 `use` references, which used to draw (the first without a limit, the second without its deepest part), now fails.
- PDF/UA-1 save with new AES-256 encryption (`PdfSaveOptions.PdfUA` with `PdfUAPart.Part1`, `Encryption = Set`, `Cipher = Aes256`) wrote a `%PDF-2.0` header, but ISO 14289-1 6.1 requires a `%PDF-1.n` header, so veraPDF failed the file. It is now written as PDF 1.7 and the catalog declares the Adobe AES-256 extension (`/Extensions << /ADBE << /BaseVersion /1.7 /ExtensionLevel 8 >> >> >>`), so readers that know PDF 1.7 can still open it. The same applies when a PDF/UA-1 save keeps an existing AES-256 (revision 6) file, and to a file whose own header says 2.0 (written as 1.7). AES-128 was not affected. AES-256 saves without PDF/UA-1 keep the PDF 2.0 header, and PDF/UA-2 stays PDF 2.0; PDF/A files cannot be encrypted. Files written by 1.0.0 through 1.25.2 with this combination should be saved again.
- Redaction: rewritten content keeps its tokens apart. When `Redact` or `ApplyRedactAnnotations` rewrote a content stream it sometimes wrote two tokens with no white space between them (ISO 32000-2 7.8.2 needs it), which a reader sees as one unknown operator. A text line shown with `'` was written as `TdT*`, so the line was drawn 20 pt too far left; a line shown with `"` was written as `'0 Tw 0 Tc`, so the lines after it were no longer drawn; and with `PdfRedactionVectorMode.ClipOut` the colour operator ran into the inserted `q` (`1 0 0 rgq`), so the path that was kept came out black instead of its own colour. Every piece the rewrite inserts is now separated from what is before it. **Redacted files written by 1.6.0 through 1.25.2 can be affected** (text moved or missing, paths in the wrong colour; the glued writes were there from the first redaction release): run redaction again on the original documents with 1.26.0 and replace the old output. The removal of the redacted content itself was not affected.
- Redaction: a page whose content stream cannot be decoded (or a form or annotation appearance stream on it that is cut short or invalid) now stops the call with `PdfRedactionException` naming the page, and the document stays unchanged, as `docs/redaction.md` says. Before, the page was written back with an empty content stream, so everything on it was lost, including the content that was not meant to go.
- `PdfDocument.IsRedacted` stays false when `ApplyRedactAnnotations` (or `Redact` with no areas) found nothing to do and changed nothing.
- `PdfFlattenResult.FormRemoved` is true when the document has no `/AcroForm` after flattening, also when it never had one.
- **Security: signature verification.** A signature whose RFC 3161 time-stamp came from an authority the caller does not trust was reported valid (`PdfSignatureVerification.IsValid` true, `PdfTimestampResult.IsValid` true) whenever the signer's own chain was trusted; only `Timestamp.Chain` said `UntrustedRoot`. `PdfTimestampResult.IsValid` now also requires the authority's chain to be `Trusted` at the time-stamp's time, so `IsValid` is false for signatures and document time-stamps with an untrusted, expired, not-yet-valid, incomplete or revoked authority chain, and an untrusted time is no longer used as the validation time. Versions 1.4.0 to 1.25.2 are affected; if you relied on `IsValid` for signed files that carry time-stamps, verify them again. A time-stamp authority's certificate must be valid at the time in its token, and its root must be in `TrustAnchors`.
- `PdfSignatureVerification.SignerCertificate` returned a certificate that was disposed when verification ended (`GetNameInfo` threw `NullReferenceException`, `RawData` threw `CryptographicException`). It is now an independent, usable copy.
- An indirect `/ByteRange` that cannot be resolved is reported as `Malformed` (ISO 32000-2 12.8.1 requires a direct array), not `Missing`.
- `PdfSignatureHole.Fill` with offsets whose span is not a possible hole (an odd number of hex digits) throws `PdfSigningException` with `PdfSigningError.BadHole`, like other offsets that do not hold an empty hole, instead of `ArgumentException`.

## [1.25.2] - 2026-12-03

### Fixed

- Text extraction: Arabic lam-alef words in layout text (`PdfTextMode.Layout`). When a font draws the hamza of lam-alef-hamza as its own glyph with no advance at the ligature's position, glyphs at equal positions were put in an arbitrary order, so the hamza came before the lam and the next letter was split off as a separate word (`الإسكندرية` came out as two words). Glyphs at the same position now keep the order they were drawn in. Layout text also reverses the letters of a single glyph that stands for several right-to-left letters (lam-alef, lam-yeh) as reading-order text already did, so a ligature glyph no longer swaps its letters.

## [1.25.1] - 2026-11-26

### Fixed

- Layout: a picture placed more than once is embedded once per document, as documented. `Image(bytes)` created one image XObject per call, so a logo repeated on every page was stored once per page. Pictures are now shared when they are the same memory or equal in content (compared byte for byte), across pages, sections, inline images and SVG-embedded rasters; an alpha PNG shares its soft mask. Documents without repeated pictures are byte-identical to before. (#6)
- Layout: an explicit page size keeps its orientation. `Size(1260, 810)` gave a portrait 810 by 1260 page because the default orientation always turned the size; the size is now used as given unless `Landscape()`, `Portrait()` or `LayoutPage.Orientation` is set. A4 and the other portrait constants are unchanged. (#7)
- Text extraction: lines of text set a few degrees off the page axes (a text layer over a slightly rotated scan, an invisible word-by-word OCR layer, a page placed on a sheet at a small angle) are now grouped along their own baselines, so they come out as whole lines in reading order instead of fragments. A page counts as skewed when at least three quarters of its near-axis glyphs are turned by 0.25 to 12 degrees and lie within 1.5 degrees of their median angle; each glyph then joins its line by its own slope, so lines whose angles differ by a few tenths of a degree still read as one. Pages with upright text, text on an arc, 90/180/270-degree pages and vertical writing are laid out as before.
- Text extraction: a column that goes on after the next column has ended is read to its end before that column. On a two-column page where the second column is shorter (a title across both columns, a second column of 20 to 75 percent of the first), the last paragraphs of the first column used to be read after the second column. Such a paragraph block is now joined to the columns above it when it keeps clear of their gutter, has at least three lines of running text at the same size, follows within three text heights, and the two columns above have at least two wide lines each; footers, figure captions, equation numbers and advertisements below a gap are left as before. In a sweep of 2,688 files, 28 pages in 24 files changed: 26 read more like the page, one is unchanged in meaning, and one poster-like page with boxed sidebars reads one box later than before.

## [1.25.0] - 2026-11-20

### Added

- Layout: links on a span of a text. `TextSpanDescriptor.Hyperlink(uri)` and `LinkToAnchor(anchorId)` link exactly the span's glyphs, with one annotation rectangle per line the span wraps over and per page it is split over. In tagged output each stretch is a `Link` structure element holding the span's text with its annotation as the object reference, and the annotation has `/Contents` (ISO 14289-1 7.18.5). A `TextStyle.Link` set on a span of a `Text` element now produces the same annotations.
- Layout: page numbers inside wrapping paragraphs. A text with `CurrentPageNumber()`, `TotalPages()` or `SectionPages()` that does not fit one line (or has a line break or an inline object) wraps, justifies and splits across pages like any text, with the right number on each page. Each number reserves `ReservedDigits` digits (default 4) because lines are broken before the page count is known; more digits are squeezed into the room with a note. A text that fits on one line keeps its previous layout and bytes.
- Layout: `Slot.ShowOnce()`, `Slot.SkipOnce()` and `Slot.ShowIf(bool)` / `Slot.ShowIf(Func<PagePosition, bool>)` (element classes `ShowOnce`, `SkipOnce`, `ShowIf`, and the `PagePosition` struct). Content shown only on the first page of a section (or the first piece of a table) or only on the repeats of a header, footer, background, foreground or repeated table header and footer row, and content included by a condition or per page. Left-out content takes no space and writes no structure elements. `docs/layout.md` defines what "once" means for each kind of repeated content.
- Layout: `DocumentComposer.Keywords(IEnumerable<string>)` and `LayoutDocument.SetKeywords(IEnumerable<string>)` take keywords as a list (joined with `, `).
- Layout: barcodes drawn as vector rectangles, with encoders written from the standards and no new dependency. `Slot.QrCode(value)` and `Slot.Barcode(BarcodeSymbology, value)` (and the `Barcode` element class) draw QR Code (ISO/IEC 18004: byte, numeric and alphanumeric segments, versions 1 to 40, levels L/M/Q/H, automatic or bounded version, all eight masks scored), Code 128 with automatic code set switching, GS1-128, EAN-13, EAN-8, UPC-A and Code 39 (optional modulo-43 check). Options: module size or `Contain()`, quiet zone, bar height, colours and background, human-readable text under linear symbols (EAN and UPC in the layout of the standard). In a tagged document a barcode is a `Figure` whose alternate text is the value. Invalid data raises the new `PdfBarcodeException`. Works in `RecursiveAI.OnePdf.Layout` and `RecursiveAI.OnePdf.Layout.Core` (a QR Code needs no font). See `docs/layout.md`.
- Documents that use none of these produce the same bytes as before.

### Fixed

- Layout: a `TextStyle.Link` set on a span of a `Text` element was ignored; it now makes a link on that span.
- Layout: a text that mixed an inline object (`Inline`, `InlineImage`, `InlineCanvas`) with a page number (`CurrentPageNumber()`, `TotalPages()`, `SectionPages()`) threw `InvalidOperationException`; it now lays out.

## [1.24.1] - 2026-11-19

### Fixed

- Layout: short texts that carry OpenType features share their shaping and line layout with equal texts again. Since 1.24.0 a text with `Feature`, `Ligatures` or `Kerning`, or one that inherited features, underline, strike or letter spacing from a `DefaultTextStyle`, missed the per-document cache and was shaped every time (a document of 1,200 texts from 8 distinct strings took several times as long and allocated about twice as much). Texts share when their effective settings are the same; a feature set to the shaper's default (`Kerning(true)`) counts as no feature. Output is byte-identical.

## [1.24.0] - 2026-11-19

### Added

- New package `RecursiveAI.OnePdf.Layout.Core` (assembly `OnePdf.Layout.Core`, namespace `OnePdf.Layout`): the Layout API without the bundled Liberation fonts and without a dependency on `RecursiveAI.OnePdf.Fonts`, for applications that register their own fonts. `TextFontRegistry.CreateDefault()` and `Shared` are empty there, and the standard-14 names do not resolve. Text that resolves to no registered font throws the new `PdfFontNotRegisteredException`, which names the requested family and says how to fix it. `RecursiveAI.OnePdf.Layout` is unchanged. See `docs/layout.md`.
- Layout wrappers: `Slot.ScaleToFit()` scales a child down uniformly until it fits the space offered (never up; text stays text, and tags and links inside still work), `Slot.Shrink()` makes a box no larger than its content, and `Slot.Unconstrained()` lays a child out in unlimited space and draws it from the slot's corner, taking no room (or the room offered, `UnconstrainedSpace.Offered`) in the parent.
- Layout default text style: `PageComposer.DefaultTextStyle` and `DocumentComposer.DefaultTextStyle` give all text on a page (or in the document) a font family, size, colour, weight, italic, letter spacing, line height, underline, strike and OpenType features, inherited field by field and overridden by explicit settings.
- Layout OpenType feature switches: `TextStyle.Features` with `TextFeature`, and `Feature`, `Ligatures` and `Kerning` on text and span descriptors, turn individual features such as `liga`, `kern`, `calt`, `smcp`, `tnum` and `onum` on or off through the shaper.
- Documents that use none of these produce the same bytes as before.

### Changed

- `IHyphenator` now lives in the core assembly (still in the `OnePdf.Layout` namespace) so that `RecursiveAI.OnePdf.Hyphenation` works with both layout packages. `RecursiveAI.OnePdf.Layout` forwards the type, so code and binaries built against `IHyphenator` keep working. `RecursiveAI.OnePdf.Hyphenation` no longer depends on `RecursiveAI.OnePdf.Layout`: a project that referenced only `RecursiveAI.OnePdf.Hyphenation` and got the layout types through it loses them on upgrade, and must add `RecursiveAI.OnePdf.Layout` (or `RecursiveAI.OnePdf.Layout.Core`) itself.

## [1.23.0] - 2026-11-17

### Added

- Form field rename: `PdfAcroForm.RenameField(oldFullName, newName)` and `PdfFormField.Rename(newName)` change a field's partial name (terminal, merged field/widget, or parent with every descendant), keep the widgets attached, and refuse empty names, names with a period and full-name collisions with `PdfFormValueException` (new reasons `InvalidName` and `NameInUse`).
- Form field appearance: `PdfFormField.SetAppearance` and `PdfAcroForm.SetFieldAppearance` with `PdfFieldAppearance` and `PdfFieldColor` set the background (or none), border colour, default font size and text colour (gray, RGB, CMYK), write them into `/MK` and an own `/DA` that keeps the inherited font and operators, and rebuild the stored appearances (`docs/forms.md`).
- Layout `PageNumberText` (`Slot.PageNumberText(format)`): one line of text with `{page}`, `{total}` and `{sectionTotal}` placeholders, shaped as a single run once the counts are known and aligned by its real width, so "3/17" has no reserved gap and no squeeze, in one layout pass. `TotalPages()`, `SectionPages()`, `CurrentPageNumber()` and `ReservedDigits` are unchanged.

### Changed

- Layout allocates much less per short text. Equal short plain texts in a document share their shaping and line layout (per document, bounded), the fluent text and table-cell builders make fewer temporary objects, and a table cell keeps its look properties in one lazily made object.
- Tagged output is cheaper to write: structure and marked-content writing reuse buffers and reference objects, and object streams reuse their buffers. Output bytes are unchanged.

## [1.22.0] - 2026-11-10

### Added

- Per-side bleed and slug: `PdfPrintMargins` (left, bottom, right, top) overloads of `PdfPage.SetPrintGeometry`, `PdfDocument.SetPrintGeometry` and `PdfDocumentWriter.BeginPrintPage`, and `PrintSetup.BleedSides`/`SlugSides` plus `Print(...)` overloads in Layout. Equal sides write the same bytes as the number forms.
- Opt-in printer's marks: `PdfPrinterMarks` (crop and registration marks in the slug, registration colour, `/Artifact` of type Page, outside the bleed box). Accepted by the page, document and writer print-geometry calls and `PrintSetup.Marks`; a slug below `PdfPrinterMarks.MinimumSlug` is refused. `PdfContentBuilder.SetFillRegistration`/`SetStrokeRegistration` set registration colour (`/Separation /All`) and the builders write the `/ColorSpace` resource.
- Layout `PrintSetup` writes `/BoxColorInfo` per box (`CropBoxColor`, `BleedBoxColor`, `TrimBoxColor`, `ArtBoxColor`).

## [1.21.0] - 2026-11-10

### Added

- Slug margins: `PdfPage.SetPrintGeometry(trim, bleed, slug)`, `PdfDocument.SetPrintGeometry(bleed, slug)` and `PdfDocumentWriter.BeginPrintPage(trimWidth, trimHeight, bleed, slug, rotate)`. The media box is the bleed box grown by the slug; the crop box is cleared so printer's marks show (`docs/page-geometry.md`).
- `PdfStreamPageBuilder.SetBoxColorInfo`, writing `/BoxColorInfo` for pages made by the streaming writer exactly as `PdfPage.SetBoxColorInfo` does.
- Layout print geometry: `PrintSetup` (bleed, slug, background bleed, explicit crop and art boxes), `LayoutDocument.Print`, `LayoutPage.Print`, `Print(...)` on `DocumentComposer` and `PageComposer`, and `LayoutDocument.ViewerPreferences` / `DocumentComposer.ViewerPreferences`. Content is laid out relative to the trim box (`docs/layout.md`).

### Fixed

- `LayoutDocument.Save` dropped `PdfDocumentWriterOptions.ViewerPreferences` on some paths; they now survive every save overload.

## [1.20.0] - 2026-11-09

### Added

- Page geometry (`docs/page-geometry.md`): `PdfPage.SetMediaBox`, `SetCropBox`, `SetBleedBox`, `SetTrimBox`, `SetArtBox`, their `Clear*` counterparts, `SetRotate`/`ClearRotate`, `SetUserUnit`/`ClearUserUnit`, and `SetPrintGeometry` (also `PdfDocument.SetPrintGeometry` for every page). Boxes are written normalized on the page, overriding inherited values, and page objects update in place.
- `PdfPage.GetBox`, `HasExplicitBox` and `GetDisplaySize` (`PdfPageSize`, in points, inches and millimetres after `/Rotate` and `/UserUnit`).
- `PdfPage.GetBoxColorInfo`/`SetBoxColorInfo` with `PdfBoxColorInfo` and `PdfBoxLineStyle` for `/BoxColorInfo`.
- `PdfDocumentWriter.BeginPrintPage`, and `SetCropBox`, `SetBleedBox`, `SetTrimBox`, `SetArtBox` and `SetUserUnit` on `PdfStreamPageBuilder`.
- Print preferences: `PdfDocument.ViewerPreferences`, `SetViewerPreferences` and `SetPrintPreferences` read and write the catalog's `/ViewerPreferences` (`PrintScaling`, `Duplex`, `PrintPageRange`, `NumCopies`, `PickTrayByPDFSize`, the deprecated `PrintArea`/`PrintClip`/`ViewArea`/`ViewClip`, and the window flags), with `PdfViewerPreferences`, `PdfPrintScaling`, `PdfDuplex`, `PdfViewerBox` and `PdfPrintPageRange` (one-based pages, as stored). `PdfDocumentWriterOptions.ViewerPreferences` writes them for new documents. Unknown entries are kept; invalid values throw `ArgumentException` on write and are ignored with a diagnostic on read. See `docs/print-preferences.md`.

### Changed

- `PdfPage.BleedBox`, `TrimBox` and `ArtBox` are now clipped to the media box when read (ISO 32000-2 14.11.2), as the crop box already was.

## [1.19.0] - 2026-11-06

### Added

- `PdfDocument.LostPages`, with `PdfLostPage` and `PdfLostPageReason`: the page-tree entries a repaired file declares but no longer holds (null or missing `/Kids` entries, dictionaries that are not pages, repeated nodes), with their declared index, object number and reason. See `docs/repair.md`.

### Fixed

- Shaped text (`PdfContentBuilder.DrawGlyphRun`, so everything `RecursiveAI.OnePdf.Layout` draws) now gives every used character code of an embedded font a `/ToUnicode` entry. Glyphs inside multi-glyph clusters (Arabic base letters with marks, Thai sara am and stacked marks, Indic syllables) and glyphs drawn only inside `/ActualText` spans had none, which failed PDF/UA-1 rule 7.21.7 (ISO 14289-1). The first glyph of such a cluster maps to the cluster's text and the others to U+200C; a glyph's own text from another use replaces a stand-in. See `docs/content-creation.md`.
- Text extraction put gaps inside words whose glyphs sit in an `/ActualText` span: `سَلَامٌ` extracted as `سَ لَا مٌ`, Thai and Devanagari syllables split in the same way. The span's text now sits on one box covering the whole cluster, and the span's other glyphs are points at its start.
- `Save` of a file whose page tree lists entries that are not pages (a damaged file that open recovered only partly) wrote the tree as it was, with a stale `/Count` and null `/Kids` entries. The saved tree now holds only pages that exist, with matching `/Count` values. A leaf dictionary whose `/Type` is not `/Page` (a font, say) is no longer counted as a page.
- `SaveIncremental` throws `PdfFormatException` for such a file instead of appending to the inconsistent tree; use `Save`.

### Documentation

- README and `docs/text-layout.md`: a warning that text extracted from untrusted files keeps bidirectional override and isolate characters by default; set `PdfTextOptions.RemoveBidiControls` before display or processing.
- The PdfPig, PDFsharp and QuestPDF migration guides no longer say OnePDF lacks shaping, layout, multi-column flow, a table of contents, SVG or inline elements; `docs/structure.md` lost a duplicate heading.
- README: the note that new text is not shaped now applies only to the core builder's `DrawText`; `RecursiveAI.OnePdf.Layout` shapes Arabic, Devanagari and other complex scripts.

## [1.18.0] - 2026-11-05

### Added

- `PdfTextOptions.RemoveBidiControls` (default false): leaves U+202A–U+202E, U+2066–U+2069, U+200E, U+200F and U+061C out of the word, line, block and page texts, the plain-text modes and the extraction JSON. U+200C and U+200D are never removed and `Glyphs` is unchanged. Extraction keeps these characters by default, as it does on left-to-right lines. See `docs/text-layout.md`.
- `PdfPage.AddMarkupAnnotation(PdfMarkupAnnotationOptions)`: writes Highlight, StrikeOut, Underline, Squiggly and Caret annotations onto pages of an editable document, with `/QuadPoints`, colour, opacity, `/Contents`, `/T`, `/NM`, `/M` supplied by the caller, an optional linked Popup, and a generated normal appearance. New types: `PdfMarkupKind`, `PdfCaretSymbol`, `PdfMarkupQuad`, `PdfMarkupPopup`, `PdfMarkupAnnotationOptions`. See `docs/markup-annotations.md`.
- Generated appearances for Caret annotations (a filled wedge in `/Rect` inset by `/RD`); the interpreter draws them too when a Caret has no appearance.
- Fuzz target `markup`.

### Fixed

- Tagging: a split text operator (`TJ`, `Tj`, `'`, `"`) wrote its kerning numbers and `Tw`/`Tc` values rounded to six decimals and added neighbouring numbers together, so a glyph after the split could sit up to 5e-10 em from where it was; they are now written with 15 significant digits, one number at a time. Visible output does not change.
- Text extraction, right-to-left text: a left-to-right line that quotes Arabic or Hebrew (`abc <Arabic words> def`) is no longer read as a right-to-left line when the quoted letters outnumber the rest of the block; it came out with the whole line reversed (`def <words> abc`). A mixed block's direction now comes from its words rather than its letters; a single line, or a block with as many words each way, is judged by the first and last strong letters of each line, and a page of at least 85% right-to-left letters keeps its own direction (`PdfTextLine.Direction` follows). A bracket pair that encloses a right-to-left run and stands closing-first on the page stays with the run. See `docs/text-layout.md`.
- Text extraction: an Arabic word drawn with tatweel (U+0640), or with a kashida that is only a stretch between connected letters, is one word again instead of several fragments; U+0640 stays in the text.
- Text extraction: Persian `می‌خواهم` (ZWNJ, U+200C) and other words with U+200C or U+200D are one word with the character kept. A joining control is treated as a point at the junction of its neighbours, and the gap a non-joining form leaves does not end the word.
- Text extraction: U+200C, U+200D (emoji ZWJ sequences included) and other characters that the bidirectional algorithm removes (X9) are no longer dropped from `Text` of lines that go through reordering, and `PdfPage.ExtractText().Text`, line, block and word text and the plain-text modes keep them.

### Changed

- `VerifySignatures`: after an approval signature (no DocMDP), a revision that only appends new Highlight, StrikeOut, Underline, Squiggly or Caret annotations and Popups whose `/Parent` is one of them is an allowed change. Other annotation subtypes and every other change are judged as before; certified documents are unchanged.
- Saving is reproducible without a `PdfSaveOptions.DocumentId`: a full save of a document with no trailer `/ID` derives one from the bytes written (it was random), and an incremental save derives the new second `/ID` string from the previous one and the update (it was random). `DocumentId` now also sets the second string of an incremental save. Encrypted output still varies.
- Package validation against the last published version (1.17.1) runs on every pack.

## [1.17.1] - 2026-10-31

### Fixed

- `VerifySignatures` no longer reports an earlier signature as invalid (`EarlierRevisionDisallowedChanges`) when a signature is added to the document after it. The page's `/Annots` and the form's `/Fields` are compared as lists: appending new signature fields is allowed whether the list is absent, direct or an indirect array (an indirect `/Annots` array used to count as an annotation change, which only level 3 allows), and an empty signature field gaining `/V` and `/Lock` is part of signing.
- A document time-stamp added to a document certified with `PdfCertificationLevel.NoChanges` no longer breaks the certification in `VerifySignatures`: the signature-shaped changes of a time-stamp's own update are allowed at every level (ISO 32000-2 Table 257). A regular signature at that level is still flagged.
- Modification analysis is stricter where it was too loose: an update that appended a signature field but also dropped or reordered other fields or annotations, cleared `/SigFlags`, or replaced `/DR` resources was accepted at levels 2 and below; it is now flagged.

## [1.17.0] - 2026-10-31

### Added

- `PdfDocument.OpenRead()`: a read-only, seekable stream over the document's original source bytes as opened (file, stream, copied non-seekable stream or memory), read in place. In-memory edits are not in it; `PdfSourceChangedException` applies; reading after the document is disposed throws `ObjectDisposedException`.
- `PdfSigningOptions.AllowBreakingCertification`, `PdfSigningError.CertificationForbidsChanges` and `PdfSigningError.NoPage`.
- Fuzz target `placeholder` for two-phase signing.

### Changed

- `Sign` and `AddSignaturePlaceholder` on a document certified with `PdfCertificationLevel.NoChanges` (DocMDP `/P 1`) now throw `PdfSigningException` (`CertificationForbidsChanges`) before writing anything, unless `AllowBreakingCertification` is set. Levels 2 and 3 are unchanged. `AddDocumentTimestamp` stays allowed at every level (ISO 32000-2 Table 257).

### Fixed

- `AddSignaturePlaceholder`, `Sign` and `AddDocumentTimestamp` on a document with no pages threw `ArgumentOutOfRangeException`; they now throw `PdfSigningException` (`NoPage`). A page index outside a document that has pages is still an `ArgumentOutOfRangeException`, and an existing signature field no longer needs a valid `PageIndex`.
- Signing a document in which a rewritten object held a string spelling the signature placeholder text threw `InvalidOperationException`. The real placeholder is now picked by its `/Contents` hole, and a complete lookalike is refused with `PdfFormatException`.
- `docs/signatures.md` is retitled and reorganised (verifying, signing, two-phase, signed bytes) and no longer names an internal type; `docs/repair.md` describes the missing-catalog fallback.

## [1.16.0] - 2026-10-31

### Added

- `PdfDocument.AddSignaturePlaceholder` (stream and path overloads), `PdfSignaturePlaceholder` and `PdfSignatureHole` (`Fill`, `ComputeDigest`): two-phase signing. The incremental update is written with `/ByteRange` filled and `/Contents` as a zero-filled reserved hex string; the caller hashes the ranges, builds the CMS with any key type (Ed25519, Ed448, post-quantum, a remote signer) and writes it into the hole, possibly in another process, from the offsets alone. `PdfSigningOptions.SubFilter` chooses the `/SubFilter` name. See `docs/signatures.md`.
- `PdfSignature.OpenSignedData()`: a bounded, read-only, seekable stream over the two signed byte ranges, read in place from the source.
- `PdfSigningError.BadHole`.

### Fixed

- `PdfDocument.TryOpen` accepted a damaged file whose trailer `/Root` led nowhere and that had no catalog, so `GetSignatures`, `Pages`, `Form` and the other catalog-based accessors then threw `PdfFormatException` ("The document has no catalog"). Opening now falls back to the last `/Type /Catalog` object with a diagnostic, and rejects the file when there is none.

## [1.15.1] - 2026-10-31

### Fixed

- PDF/A conversion: the `DefaultRGB`/`DefaultCMYK` colour spaces are now also written into the resource dictionaries created while the file is prepared for saving (generated field appearances). Forms with fields that had no appearance, such as the IRS 1040-ES and OPM SF 2823, were refused under 6.2.4.3 although the converter had covered every other resource dictionary.
- PDF/A conversion: text that draws glyph 0 (`.notdef`) is refused under ISO 19005-2 6.2.11.8 with a message that says so, instead of under 6.2.11.4.1 ("no glyph").
- Documentation: the PDF/A conversion bullet in the README names 3u, and `docs/pdfa.md` describes when a default colour space covers a device space.

## [1.15.0] - 2026-10-31

### Added

- `PdfAConverter.Convert` and `PdfDocument.ConvertToPdfA` (`PdfAConversionOptions`, `PdfAConversionResult`, `PdfAChange`, `PdfAChangeKind`): convert an arbitrary existing PDF to PDF/A-2b, 2u, 3b or 3u. The converter removes encryption, JavaScript and other forbidden actions, forbidden annotations, part 2 attachments and external stream references, stores LZW streams with Flate, embeds substitute fonts with the PDF's widths, corrects small width disagreements, repairs font dictionaries, writes `/ToUnicode` maps for level U, brings device colours under a generated sRGB or CMYK output intent, and removes graphics-state entries PDF/A forbids. A file that cannot be converted is refused with `PdfAException` listing every reason, and nothing is written. See `docs/pdfa.md`.

## [1.14.0] - 2026-10-29

### Added

- `PdfDocument.AddMissingToUnicode(PdfToUnicodeOptions)` with `PdfToUnicodeOptions.CodeToText`: the caller supplies the text for shown codes whose Unicode cannot be derived (embedded CFF subsets with `gidNNNNN` glyph names, subsets without a character map, composite fonts whose map lacks codes). It is written into `/ToUnicode` for any font kind, so ISO 14289-1 7.21.7 can be met without a new font program. `PdfToUnicodeEntry` gains `Font`, `Unmapped` (`PdfUnmappedCode`: code, glyph id, glyph name, width), `CodesFromCaller` and `MapRewritten`.
- `AddMissingToUnicode` writes a `/ToUnicode` again when it has a `bfrange` across a boundary of the last code byte (for example `<0000> <FFFF> <0000>`), which readers that follow ISO 32000-2 9.10.3 read wrongly beyond the first 256 codes. The mapping is the same, so extraction does not change.
- `PdfDocument.MatchEmbeddedFontWidths` (`PdfWidthMatchOptions`, `PdfWidthMatchReport`, `PdfWidthMatchEntry`, `PdfWidthMatchOutcome`): rewrites the width operand of the shown glyphs of embedded CFF programs (`Type1C`, `CIDFontType0C`; simple and composite) to the PDF's `/Widths` or `/W`, for ISO 14289-1 7.21.5. Outlines, names and text positions are unchanged, and the new program is compared with the old one before it replaces it. TrueType, OpenType and Type 1 programs are only examined.
- `PdfSubstituteEmbedOptions.FaceForFont` (`PdfSubstituteRequest`) and `PdfSubstituteEntry.FromCaller`: the caller supplies a TrueType face for a font the provider has no substitute for (Verdana, Calibri), embedded with the PDF's widths like a provider face.
- `fontembed` fuzz target: bit 7 of the mode byte runs the CFF width and caller-text path.
- Tagging: an annotation written directly in a page's `/Annots` (a dictionary, not a reference) can be tagged. `ApplyTagging` makes it an indirect object, keeping the same dictionary instance and replacing the `/Annots` entry with the reference; `PdfTaggingResult.AnnotationsMadeIndirect` counts them. Before, the happy path skipped such annotations without a word, so ISO 14289-1 7.18.5 stayed unmet.
- Tagging: the happy path (`PlanTagging`, `Tag`) tags an annotation listed several times in `/Annots` once, at its first entry, and adds one warning per page counting the repeated entries (they are left as they are). Before, the plan was built and `ApplyTagging` then threw `DuplicateContent`. A plan built by hand that gives one annotation to two elements still throws, now naming the page.
- Tagging: an annotation that is not a link or widget and has no `/Contents` gets one when it is tagged, from the element's `Alt`. The happy path sets `Alt` from the text the annotation's appearance shows (for `HeaderFooter` annotations without text, `Page header or footer`), so tagged files meet ISO 14289-1 7.18.1. Existing `/Contents` is never replaced.
- `PdfDocument.FindNotdefText()` (`PdfNotdefRun`) reports the text-showing operators that select a `.notdef` glyph of an embedded font: page, stream, offset, font, codes, render mode, whether drawn, optional content groups and the text it extracts as.
- `PdfDocument.RemoveNotdefText(PdfNotdefRemoveOptions)` (`PdfNotdefRemoval`, `PdfNotdefKept`, `PdfNotdefScope`) removes exactly those codes, keeping the advance with `TJ` adjustments. The default scope is text that is never drawn; shared forms are edited only when every use agrees; `DryRun` reports only. `PdfUAOptions.RemoveInvisibleNotdefText` (default false) does it during `PreparePdfUA`.
- `CheckPdfUA` reports `.notdef` text (ISO 14289-1 7.21.8), header cells whose data cells cannot find a header (7.5) and optional content configurations without a `/Name` (7.10).

### Changed

- `PdfSubstituteEntry.MissingCodes` (and `PdfFontEmbedResult.MissingCodes`) now lists only the codes the pages show that the substitute lacks. It used to list every code the encoding names when the font was kept whole, for example a ZapfDingbats form default that no page shows (about 100 codes). A font whose use cannot be traced still counts every code its encoding names as possibly shown. What was embedded is unchanged.
- Text extraction: glyph matrices are rounded to a fixed grid (1e-6 for the origin, 1e-9 for the scale part). The same text reached through different operator splits, which is what tagging does when it wraps runs in marked content, differed in the last bits, and an exact tie in position then sorted another way: overlapping text (fake bold drawn twice, rows printed over each other) came out in a different glyph order after tagging. Extraction is now identical before and after `Tag`. Glyph coordinates in the extraction JSON are rounded the same way.
- `docs/fonts.md` says that the substitute report (`WidthChanges`, `WidthConflicts`, `MissingCodes`) covers metrics and coverage, not glyph shapes, so it cannot stand in for a render comparison, and documents the additions above.
- `PreparePdfUA` sets `/Scope` on the header cells of a table in breach where the row makes it plain (a row of only `TH` heads columns; the first cell of a row with `TD` cells heads the row), and gives optional content configurations without one a `/Name`.
- `CheckPdfUA` reports an `/AS` entry in optional content configuration dictionaries (ISO 14289-1 7.10) and `PreparePdfUA` removes it for PDF/UA-1.
- The `InsertChild` documentation says that an inserted `TH` needs its `Scope`.

## [1.13.0] - 2026-10-29

### Added

- `PdfSubstituteOutcome.NoFontProvider`, `PdfSubstituteEmbedReport.FontProviderMissing` and `ProviderMessage`: `EmbedSubstituteFonts` with no font provider (the Fonts package neither registered nor set on the document) now says so, naming `RecursiveAI.OnePdf.Fonts` and the call to make, instead of reporting `NoSubstitute` for every font. A PDF/UA or PDF/A save with `EmbedSubstituteFonts` and no provider throws `InvalidOperationException` with the same message. `NoSubstitute` stays for fonts that have no substitute.
- `PdfSubstituteEntry.WidthChanges`, `WidthConflicts` and `MissingCodes` on embedded entries: what changed visibly per font.
- `PdfDocument.AddMissingToUnicode()` writes `/ToUnicode` entries for the shown codes whose Unicode the font chain already knows (encoding and `/Differences` glyph names, the embedded font's character map), for fonts whose encoding does not determine Unicode (ISO 14289-1 7.21.7). Codes with no known Unicode are never guessed; they are listed in the `PdfToUnicodeReport`.
- `PdfStructureNode.InsertChild(type, index)` inserts a new empty structure element, for example a `TD` for a missing table cell.
- `PdfDocument.RefreshStructureTree()` re-reads the typed tree after changes made through its dictionaries, and `PdfStructureTree.IsStale`: a tree dropped by a refresh, `RemoveTags`, tagging or a PDF/UA-2 preparation throws `InvalidOperationException` when its children are read or it is edited, instead of showing old data. `PdfDocument.StructureTree` also re-reads when the catalog's `/StructTreeRoot` was replaced by another object.
- `PdfRemoveTagsOptions.DryRun`: reports what `RemoveTags` would remove (marked-content sequences with an `/MCID`, `/StructTreeRoot`, `/MarkInfo`, `/StructParents`) without changing the document, and without needing `AllowEditing`.
- `PdfDocument.ArtifactUntaggedGraphics()` marks painted content that is neither tagged nor an artifact as an artifact in a document that is already tagged: paths, images, shadings, inline images and Form XObjects drawn outside marked content are wrapped in `/Artifact BMC … EMC` in the page content, the way the PDF/UA check (ISO 14289-1 7.1) counts them. Only the two operators are inserted, so pages paint and extract as before. Text is never wrapped; it is counted per page in `PdfArtifactResult`, and forms that show text, tag content of their own or cannot be read are left and counted. See `docs/structure.md`.

### Changed

- `docs/fonts.md` says what the caller must do to get the substitutes, which face each standard font maps to (Noto Sans Math for Symbol, Noto Sans Symbols 2 for ZapfDingbats) and where their notices ship; `docs/structure.md` notes that the typed attribute properties resolve classes and return null when absent, and how `RemoveTags` `Drop` and `ConvertToBmc` differ for a later `Tag`.

## [1.12.0] - 2026-10-29

### Added

- Embedding a font program into an existing font dictionary (`docs/fonts.md`). `PdfFontFile.Open` reads TrueType, OpenType-CFF and CFF programs (metrics, `fsType` rights, cmap and glyph-name lookups). `PdfDocument.EmbedFontProgram` writes a subset of a TrueType program into a simple TrueType/Type1 font or a Type0/CIDFontType2 font, setting the subset's advances to the document's `/Widths` (ISO 14289-1 7.21.5) without rewriting `/Widths`, and `PdfDocument.SetToUnicode` extends `/ToUnicode`. `PdfDocument.EmbedSubstituteFonts` does it for non-embedded Arial, Times New Roman, Courier New and the standard 14 with the Liberation, Noto Sans Math and Noto Sans Symbols 2 faces from the Fonts package. `PdfUAOptions.EmbedSubstituteFonts` and `PdfAOptions.EmbedSubstituteFonts` (off by default) run it during a save. Refusals are `PdfFontEmbedException`.
- `PdfTagRole.Annot` and `PdfTagOptions.TagAnnotations` (default true): the tagging happy path tags annotations other than links, widgets and popups as `Annot`.
- `PdfDocument.RemoveTags(options)` takes the tags out of an editable document: the structure tree (`/StructTreeRoot` with its parent tree, id tree, role map and class map), `/MarkInfo`, every `/StructParents` and `/StructParent`, and the marked-content sequences that carry an `/MCID` in pages, form XObjects (nested, shared, used on several pages), patterns, Type 3 glyph procedures, soft-mask groups and annotation appearances. Pages paint and extract exactly as before (checked on display lists, extraction and two renderers). `/Artifact`, optional-content and other marked content stay by default; `PdfRemoveTagsOptions` can turn the sequences into `BMC` instead of dropping them, or drop artifact marks as well. Sequences with an `/ActualText` keep a `BDC` with the text alone, so extraction reads the same. It also cleans half-tagged files (a tree without `/MarkInfo`, identifiers without a tree), after which `Tag` and `ApplyTagging` accept the file. See `docs/structure.md`.
- `PdfDocument.StructureTree` reads the structure tree into typed objects (`PdfStructureTree`, `PdfStructureNode`, `PdfMarkedContentReference`, `PdfObjectReference`): the type and the standard type it resolves to through the role map, `/Alt`, `/ActualText`, `/E`, `/Lang`, `/T`, `/ID`, the table and list attributes (`Scope`, `ColSpan`, `RowSpan`, `Headers`, `ListNumbering`, and the raw attribute dictionaries), parent and children in order, the page, and the text of an element's marked content. Reading is lenient and bounded and records cycles, shared elements, a `/P` that disagrees with `/K`, duplicate content and the like in `Diagnostics`; `FindMissingContent` lists references to marked content that is not there. For an editable document the same objects edit the tree: set the type, text properties and attributes, add role-map entries, move an element or a content reference, wrap children in a new element, and remove an element either keeping its children (`Unwrap`) or with its subtree, turning the marked content below it into artifacts (`ToArtifacts`). Every edit keeps `/K`, `/P`, the parent tree, `/StructParents` and the id tree consistent, and the result saves normally, incrementally and as PDF/UA. A tree that is only read is never changed. See `docs/structure.md`.

## [1.11.1] - 2026-10-27

### Fixed

- The PDF/UA-1 table check (`CheckPdfUA` and the check made by a PDF/UA save) refused tables whose rows are regular once row spans are counted, whenever a row span covered the trailing columns of a later row, for example a last-column cell with `RowSpan` 2 above a row that lists one cell fewer. Such a row was counted as too short, and the save failed with "The rows of a table do not all cover the same number of columns". Columns still covered by a row span from earlier rows now count towards the width of the row (ISO 32000-1 14.8.5.7). Tables that really are ragged are still refused, and the check now agrees with veraPDF on both. Spanned cells need their `ColSpan`/`RowSpan` set: `PdfStructureAttributes.Table(columnSpan, rowSpan)` for a `TD` and `PdfStructureAttributes.TableHeader(scope, columnSpan, rowSpan)` for a `TH`, passed as `PdfStructureElementOptions.Attributes`, or `ColSpan`/`RowSpan` on a tagging-plan element.
- Text extraction read columns of running text row by row when a few glyphs crossed the gutter: a word running on into it from the end of a line, or a stray word such as a page number standing in it. The narrow-gutter search needed a completely empty stripe. For regions of at least 30 lines that still have no cut, it now also accepts a stripe at least 0.5 em wide that at most a tenth of the lines cross, with text standing up to it on both sides, and the resulting columns must be running text of similar width. Pages that were already cut by an earlier rule read exactly as before.

## [1.11.0] - 2026-10-26

### Added

- Tagging of existing untagged PDFs, in two layers. The happy path, `PdfDocument.Tag(text, block => role, options)` (and `PlanTagging`, which returns the plan without applying it), takes the role a caller gives each block of an extraction (`PdfBlockRole`: headings, paragraphs, list items, tables, continued tables, figures, artifacts) and builds the structure by documented rules: list items grouped into one `L` with `Lbl` and `LBody`, table rows and cells from the lines and their cells with a header row, headers and footers as pagination artifacts, link annotations as `Link` elements with object references, figures by area, everything else an artifact. Each default is a `PdfTagOptions` setting, and `Customize` can change every generated element. The plan API underneath, `PdfDocument.CreateTaggingPlan()` returns a plan in which a caller (typically an accessibility remediation tool) gives blocks, lines, words, table cells, graphics areas and link annotations of a text extraction a structure role; `PdfDocument.ApplyTagging(plan)` then writes the marked content, the structure tree, the parent tree, `/StructParents`, `/MarkInfo`, the language and the title into the editable document, and marks everything the plan leaves out as an artifact. Pages look and extract the same afterwards: only marked-content operators are added, text-showing operators are split at glyph boundaries without moving a glyph, and Form XObjects are wrapped whole or, when their content belongs to several elements, copied for that use. OnePDF does not choose roles or invent alternate text. Files that already have a structure tree, declare `/MarkInfo /Marked true` or contain marked content with an `/MCID` are refused with `PdfTaggingException`, as are references that come from another document, content referenced twice, impossible nesting and pages that cannot be rewritten safely. A link annotation without `/Contents` gets the link's alternate text or its words. See `docs/tagging.md`.

### Changed

- `CheckPdfUA` follows a Form XObject drawn by a `Do` outside marked content: it reports the form only when it paints something unmarked, and checks the form's own marked content against `MCR` entries with `/Stm` in the structure tree and its `/StructParents`. Before, any such `Do` was reported as untagged content.

## [1.10.2] - 2026-10-26

### Fixed

- Text extraction read columns of running text row by row when the gutter between them was narrower than 1.25 em (typically 0.5 to 1.25 em on tightly set pages). Words closer than that are joined into one fragment, so the gutter was never seen and each line came out as the left and right column text joined together. A region with no wide gutter and no gap between blocks is now also cut at an empty stripe of at least 0.5 em that runs clear through at least 10 lines, when every column it leaves has at least 5 lines and its typical line is at least 12 em wide (running text, not labels, bullets or table cells). The columns are read one after another. Regions that already had a wide gutter or a gap between blocks are cut exactly as before.

## [1.10.1] - 2026-10-24

### Added

- `CheckPdfUA(PdfUAPart.Part2)` and the part-2 save check the structure rules for `Ruby` (ISO 14289-2 8.2.5.23), `Warichu` (8.2.5.24), `Caption` position (8.2.5.27), MathML placement and associated files (8.2.5.29), and the parent/child structure type table (Table 5), which keeps `Em` and `Strong` inline. The MathML namespace is accepted. Part 1 is unchanged. See `docs/pdfua.md` for what stays unchecked.

### Fixed

- Flate decoding could fail or lose its place in some valid streams. The decoder's fast loop reads up to three symbols after one refill of its bit buffer, and assumed that 56 bits were enough. A literal followed by a length/distance pair with long Huffman codes can need up to 63, so the bit count went negative and the stream desynchronised. Depending on the data this raised a spurious "invalid code" or "distance" error, or produced wrong output that only a trailing Adler-32 would reveal. The decoder now refills before such a pair. Streams are checked against the platform's inflate at every split point and under random chunking.
- PNG images that are decoded (interlaced images and images with an alpha channel, and embedded ICC profiles) now fail when the zlib checksum at the end of the data does not match, instead of accepting damaged pixels. Flate streams in PDF files stay lenient: the data is kept and a mismatch is recorded as a diagnostic, as before.

### Changed

- Less memory when interpreting and extracting large documents; output is unchanged (display-list text, snapshots and extraction JSON are byte-identical). A `PdfDisplayList` stores glyph runs more compactly: glyphs keep only their own fields (vertical-writing fields and outlines live in side tables, and repeated library-owned outlines are shared), and the font, size, spacing and mode of a run are stored once and shared between runs. A large Flate stream with no known size (typically a content stream) is measured by a first inflate pass and then decoded into one array of exactly that size, instead of growing segments that were joined and discarded, so it allocates about once its size. Compressed input under 128 KiB is unaffected. On two large corpus files, whole-document extraction plus interpretation of every page into a display list allocated 12 % and 22 % less, and each phase's peak working set fell by 14 to 19 %.

## [1.10.0] - 2026-10-24

### Fixed

- Redaction reaches content that is not drawn by the page's own operators. Text, paths and image samples in the group of a soft mask are edited like page content, in the mask's own coordinate system, on copies of the graphics state and group. A tiling pattern's cell cannot be cut, so a path that meets an area and is painted with a tiling pattern is removed whole even with `PdfRedactionVectorMode.ClipOut`, and a pattern that no remaining paint uses is replaced by an empty cell. A Type 3 glyph is removed when anything its procedure paints meets an area, wherever the glyph stands, and the font is copied without the procedures of glyphs the page no longer shows (and the resources only they used). On a page something was removed from, fonts, XObjects, graphics states, patterns and shadings that the rewritten content no longer refers to are dropped from the page's resource dictionary and from the copies it makes; a font nothing remaining uses becomes a bare Helvetica reference, so its program is unreachable. Shared dictionaries and objects are copied, never changed. The Limits section of `docs/redaction.md` shrinks accordingly. A resource category stored as its own object (`/Font 7 0 R`) used to be dropped when redaction added an entry to it; it is now copied entry by entry.

- A PDF/A or PDF/UA save never drops content. A PDF/UA-1 save of a damaged file used to pass the check and then write `null` for an embedded font program that did not exist (and keep unreadable streams without saying so). `CheckPdfA`, `CheckPdfUA`, `PreparePdfA`, `PreparePdfUA` and the conformance saves now share one scan that names every object a save would lose, by number, generation and kind (font program or other font part, ICC profile, image, content stream, XMP stream, embedded file, annotation, structure node): streams whose bytes cannot be read, cannot be decrypted cleanly, or whose filter data is truncated or invalid, and references to needed parts that lead to no object. Check and save agree, a save that would lose content throws `PdfAException`/`PdfUAException` with the finding and writes nothing, and an unreadable XMP packet is no longer replaced by one built from Info. Saves without `PdfA`/`PdfUA` are byte-identical to before. See `docs/pdfa.md`.

- A stream's dictionary now reports the object identity of its stream: `PdfStream.Dictionary.Reference` and `SourceOffset` equal the stream's. Until now they were null and -1, so code that tells "the same object" from "a copy" through the dictionary (`GetDictionary(key)` on a stream-valued entry, or a stream's `.Dictionary` stored in a container) treated a shared stream's dictionary as a direct one: storing it copied the dictionary instead of referring to the stream, and identity checks keyed on `Reference` missed it. Saves, incremental saves, merge, split, import, redaction and flattening already shared streams through the stream's own reference and are unchanged; plain saves of the test files are byte-identical.
- Structure destinations (ISO 32000-2 12.3.2.3) report a page. `PdfDestination.PageIndex` and `Page` were -1 and the structure element; they are now the page of the element's content (its `/Pg`, else the first page found in its marked-content and object references and descendants, else the nearest ancestor's `/Pg`), and stay -1 when none is a page of the document. New `PdfDestination.IsStructureDestination` and `StructureElement`; `Page` is now the page dictionary for these destinations. A GoTo action's `/SD` is preferred over `/D` (PDF 2.0 GoTo actions).
- A PDF/A or PDF/UA check and save treat a string damaged by decryption (bad padding, partial last block) as lost content, like a damaged stream: the finding names the key and object and the save refuses. Saves without `PdfA`/`PdfUA` are unchanged. See `docs/pdfa.md`.

### Added

- SVG pictures in layout, as vector PDF content. `SvgImage` (`Parse` from bytes or text, `Width`, `Height`, `Title`, `Description`, `Draw` into any `PdfContentBuilder`), `SvgDrawOptions`, `SvgLimits`, the `SvgPicture` element, the fluent `Slot.Svg(...)` with `SvgDescriptor` (fit modes, DPI, alignment, `AltText`, `Artifact`) and `CanvasSurface.DrawSvg`. Output is paths, strokes with dashes, caps and joins, linear and radial gradients as PDF shadings (spread methods unrolled into stops), gradients and patterns on fills and strokes, clip paths, masks as soft masks, group opacity, blend modes, `use`/`symbol`/nested `svg`, markers, `viewBox` and `preserveAspectRatio`, a CSS subset (presentation attributes, `style`, `<style>` sheets with selectors), PNG and JPEG data URIs, and text shaped through OneFont with the layout's fonts, so it extracts as text. A tagged document writes the picture as a `Figure` whose alternate text is the author's, else the SVG `<title>`, else its `<desc>`; PDF/UA-1 output with an SVG passes veraPDF. Scripts, animation, `foreignObject`, external references and filters are dropped (filters draw the unfiltered content), each with a diagnostic; nothing is fetched or run. The XML reader refuses entity expansion and every size, depth, instance, path, stop, CSS, data-URI and text bound is a `SvgLimits` setting that raises `PdfLimitException`. There is an `svg` fuzz target. See `docs/layout-svg.md`.
- Core: transparency groups and soft masks on the content builder. `PdfFormContentBuilder.SetTransparencyGroup(isolated, knockout)` marks a form as a transparency group, `PdfContentBuilder.SetSoftMask(form, PdfSoftMaskKind)` and `ClearSoftMask()` apply and remove a soft mask made from a form, and `PdfSoftMaskKind` chooses alpha or luminosity. The SVG renderer needs them for group opacity and masks; existing output does not change.
- PDF/UA-2 (ISO 14289-2, on PDF 2.0) output and checking. `PdfUAOptions.Part` (`PdfUAPart.Part1`, the default and unchanged, or `Part2`), `PdfDocument.CheckPdfUA(PdfUAPart, CancellationToken)`, `PdfUAViolation.Part`, `XmpMetadata.PdfUARevision`. A part-2 save writes PDF 2.0, lists the PDF 2.0 and PDF 1.7 structure namespaces on the structure tree root and names one in `/NS` on every element (`Note` becomes `FENote`), fills `/Ref` on table-of-contents items from the link inside them, and identifies the file with `pdfuaid:part` 2 and `pdfuaid:rev` 2024. It refuses what a person has to supply or what OnePDF cannot choose, with the clause of ISO 14289-2 for each finding: the unnumbered `H`, a list with labels and no `ListNumbering`, irregular tables, figures without alternate text, page destinations inside the document (PDF/UA-2 needs structure destinations), custom or unnamespaced structure types, and the part-1 findings that still apply. Combining it with PDF/A-2 or PDF/A-3 (PDF 1.7 formats) throws `PdfAException`. `PdfDocumentWriter.SetBookmarkElement` and `SetDestinationElement` write structure destinations in a PDF 2.0 writer; layout uses them so bookmarks, anchors and table-of-contents links work out of the box. Layout gains `StructureGroup` and `Slot.Aside()`, `Footnote()`, `Title()` and `Group(type)` for the 2.0 structure types. Checked with veraPDF's `ua2` flavour as a black box. See `docs/pdfua.md`.
- Colour glyphs in layout: OpenType `COLR` version 0 glyphs with `CPAL` palettes are drawn as their layers in palette colours, the foreground entry in the text colour. `ColorPalette` (`Default`, `Light`, `Dark`, `FromIndex`) chosen by `TextStyle.Palette`, `Text.Palette`, the fluent `Palette(...)` or `LayoutOptions.ColorPalette`. Each glyph's layers sit in one `/ActualText` span, so extraction returns the character once; PDF/A-2b and PDF/UA-1 output with colour glyphs passes veraPDF. Tables that are not valid, and glyphs described only in `COLR` version 1, are drawn in one colour with one diagnostic per font. See `docs/layout-text.md`.
- Inline objects in layout text: an icon, a small picture, a badge with its own text or a drawn checkbox sits in a line of text and flows with it. `TextSpan.Inline`/`TextSpan.ForInline`, `InlineObject` (`InlineBox` for a drawn or picture box, `InlineElement` for an element subtree in a layout `Text`), `InlineAlignment` (baseline with an offset, top, middle, bottom, text top, text bottom), `InnerBaseline`, `GrowsLine`, `KeepWithNeighbours`, `AltText`, `Artifact` and `Link`; the fluent `TextDescriptor.Inline`, `InlineImage` and `InlineCanvas` with `InlineDescriptor`. An object is one unbreakable character (U+FFFC: line break class CB, bidi class ON) with breaks around it by first fit and Knuth-Plass, justification spreads the spaces and leaves it alone, the line grows to hold it unless the line height is fixed, and right-to-left lines place it with its neighbours. In tagged output it is a `Figure` inside the paragraph with `/Alt` (or an artifact), the text extractor returns its description through `/ActualText` and never a U+FFFC, and links and anchors work on it; PDF/A-2a/3a and PDF/UA-1 output stays compliant. A literal U+FFFC in span text is now dropped. Documents without inline objects are byte-identical to before. See `docs/layout.md` and `docs/layout-text.md`.
- Per-page values in layout: `Accumulate` adds a `decimal` to a named account and `Marker` records a text under a key, both wrapping content (`Slot.Accumulate`, `Slot.Marker`); `DynamicText` (`Slot.DynamicText`, styled by `DynamicTextDescriptor`) is a line of text computed for each page by a callback from `PageValues`: `Sum`, `Total`, `BroughtForward`, `First`, `Last`, `Current`, `Entering`, page index, number, label and section. Values come from what actually landed on the page after page breaking, so "Carried forward" and "Brought forward" lines, page subtotals and running headers move with the rows that keep rules push to the next page. They work in headers, footers and the body, in tables, multi-column flow, sections, right-to-left documents and documents with a table of contents (no double counting), are artifacts in headers and footers and tagged text in the body, and are deterministic. See `docs/layout.md`.

## [1.9.0] - 2026-10-24

### Added

- Knuth–Plass line breaking in layout, opt in per paragraph and as a document default. `LineBreakMode` (`Greedy`, the default, and `KnuthPlass`), `KnuthPlassOptions` (tolerance, pre-tolerance, line, hyphen and explicit-hyphen penalties, consecutive-hyphen, final-hyphen and fitness demerits, looseness, emergency stretch), `TextParagraph.LineBreakMode`/`KnuthPlass`, `Text.LineBreakMode`/`KnuthPlass`, `LayoutOptions.LineBreakMode`/`KnuthPlass`, `TextDescriptor.OptimalLineBreaks`/`GreedyLineBreaks` and `DocumentComposer.LineBreaking`. After Knuth and Plass, 1981: the breaks of a whole paragraph are chosen together, with hyphenation points, mixed fonts and sizes and bidi text; a paragraph with no setting in tolerance is retried with emergency stretch and then accepts any line, and one beyond its search bounds is broken greedily with a warning. Greedy output is unchanged. See `docs/layout-text.md`.
- `RecursiveAI.OnePdf.Hyphenation`, a new package: `PatternHyphenator` (Liang's pattern algorithm with exception lists, minimum word length and left/right minimums) and `Hyphenators` (`For`, `Auto`, `Resolve`, `IsSupported`, `Languages`), with bundled patterns for 26 language variants loaded lazily from compressed resources: English (US, GB), German (1996, 1901, Swiss 1901), French, Spanish, Italian, Dutch, Portuguese, Polish, Danish, Norwegian (no, nb, nn), Bulgarian, Slovak, Slovenian, Lithuanian, Estonian, Ukrainian, Galician, Greek (monotonic), Latin, Welsh and Irish. Plug it into layout with `TextDescriptor.Hyphenator(Hyphenators.Auto())`; layout itself does not depend on it and hyphenation stays opt-in. Pattern data is generated by `tools/hyphenation/generate.py` from pinned upstream files, each under its own permissive licence (notices in the package). Swedish, Finnish, Icelandic, Catalan, Croatian, Russian, Turkish, Esperanto, Czech, Hungarian, Latvian and Romanian are not bundled because their pattern files are copyleft, LPPL-only or have unclear terms. See `docs/layout-text.md`.
- Gradient backgrounds in layout: `LayoutGradient` (`Linear` at any angle, `Horizontal`, `Vertical`, `Circle` with a centre and `RadialExtent`) and `LayoutGradientStop`, taken by `Slot.Background`, `Box.BackgroundGradient`, table rows and cells (`TableRowDescriptor.Background`, `CellBackground`, `TableRow.BackgroundGradient`, `TableCell.BackgroundGradient`) and page backgrounds. Clipped to rounded corners, faded by opacity, carried by transforms, drawn as artifacts. A box split over pages paints the whole gradient in each piece. See `docs/layout.md`.
- Multi-column flow in layout: `MultiColumn` (element) and `Slot.MultiColumn(cols => ...)` pour paragraphs, lists, tables and pictures through 1 to 32 equal columns, down each column, then across, then onto the next page. Column count, gap, an optional rule between columns, balanced (default) or sequential fill (`ColumnFill`), `Spacing` between items, and `ColumnBreak`. Content breaks between columns as it breaks between pages: widows and orphans, keep-together, keep-with-next, ensure-space, headings never ending a column, table rows splitting with repeated header rows. Balancing the last region is a bisection of at most 12 trial layouts, so it is bounded whatever the content, and it never breaks a rule to even the columns out. Right-to-left documents fill columns right to left; the structure tree and text extraction follow the flow. See `docs/layout.md`.
- Content builder: `PdfGradient` (`Axial`, `Radial`), `PdfGradientStop`, `PdfGradientColor` (DeviceGray, DeviceRGB, DeviceCMYK), `PdfContentBuilder.PaintGradient` and `FillRectangle`. Written as axial and radial shadings with exponential and stitching functions. See `docs/content-creation.md`.

- Generated table of contents in layout: `TableOfContents` (levels, leader, indent, gap, spacing, per-level `TocLevelStyle`), `TocEntry` for explicit entries, `Heading.InToc` and `Heading.TocTitle`, `LayoutOptions.TableOfContents`, and the fluent `Slot.TableOfContents`, `Slot.TocEntry`, `Slot.Heading(level, inToc, tocTitle)` and `TocDescriptor`. Entries show the page label of their target (roman and prefixed numbering included), wrap long titles with the number on the last line, link to their heading and are tagged `TOC`/`TOCI`/`Reference`/`Link`. Page numbers are settled by laying the document out without drawing until the entries stop changing, then once more for real; documents without a table are unaffected. See `docs/layout.md`.

### Changed

- Faster first document in a managed process (JIT included): about 16 ms less for the layout invoice (about 130 to 114 ms on the benchmark host). `PdfDocument.CreateEmpty` (and with it every `PdfDocumentWriter`) builds its cross-reference data directly instead of reading a generated file back, and the first document no longer compiles struct-keyed concurrent and sorted collections: the editable document's object table, the layout font-chain and shaping-option caches, the writer's information, destination and role maps, and the TrueType subsetter's table set and composite check now use plain dictionaries, arrays and snapshots. Output is byte-identical. Peak memory of the first document is about 1 MB lower.
- Much less memory when recording large pages into a `PdfDisplayList`. The recording now grows in fixed-size chunks instead of doubling and copying its arrays, stores each distinct graphics state once, and shares the outline of a glyph between all its uses instead of copying it for every occurrence (`PdfPath.ToOwned` returns a library-owned, never-modified path as it is). Replay output and the text format are unchanged. On two large real-world files (open, extract text, interpret every page): allocation 2.3 GiB to 0.9 GiB and peak working set about 1.07 GiB to 0.43 GiB for a 137-page, 135,000-item-per-page file; 3.3 GiB to 1.5 GiB and 1.0 GiB to 0.47 GiB for a 154-page file with 300,000 items on a page. A text-heavy page into a display list: 15 ms to 2.2 ms and 32 MB to 4.8 MB allocated.
- PDF/A saves embed the standard-14 substitutes (Liberation) as subsets of the characters the document actually shows, not of the whole encoding. The pages, form XObjects, patterns, soft-mask groups, Type 3 glyph procedures and annotation appearances are read to find the codes in use; a font that is never shown, is listed in the form's default resources, or sits where the scan cannot follow keeps its whole encoding. A two-font PDF/A-2b document went from 63,030 to 14,856 bytes.
- CFF subsets (`AddFont` with an OpenType-CFF or bare CFF font) no longer copy the source String INDEX; the subset's own two ROS strings are all it holds.
- A glyph that ends in the old accented-character form of `endchar` (`adx ady bchar achar`, Type 2 charstring appendix C) can now be subset. Its composed outline and width are written as a plain path charstring, because a CID-keyed subset has no glyph names to resolve the two StandardEncoding parts with, so the base and accent glyphs are not needed in the subset. A base or accent that is itself composed is still refused with a `FontProgramException`.
- Signing: a time-stamp token returned with indefinite lengths or constructed OCTET STRINGs is re-encoded to DER before it is embedded (ETSI EN 319 142-1 wants a DER SignedData in `/Contents`). Only the length framing changes; certificates, signed attributes and every value are copied byte for byte.

### Fixed

- Flattening a form in a tagged document left `OBJR` entries in the structure tree pointing at the removed widgets, and their entries in the parent tree. Both are removed now, and a structure element that held nothing else (a `Form` element, say) goes with them, so the tree stays valid and PDF/UA-1 output stays compliant. The baked-in appearance is marked as an artifact in a tagged document.
- Overlays and stamps count the page's open graphics states with the content-stream lexer instead of a scan of the raw bytes, so `q` and `Q` inside strings, comments, names, dictionaries and inline image data are no longer counted, and a damaged or unbalanced stream cannot throw the count off.
- Text stamps (and any text) set on a diagonal came out of extraction in reversed letter order, and at 135 degrees as single letters. Text rotated by more than 12 degrees from its quantized reading direction is now measured along its own baseline, so its glyphs share one line. Axis-aligned text is unchanged.

## [1.8.0] - 2026-10-24

### Added

- PDF/UA-1 (ISO 14289-1): `PdfSaveOptions.PdfUA` (`PdfUAOptions`), `PdfDocument.PreparePdfUA` and `CheckPdfUA`, `PdfUAException` and `PdfUAViolation` (Matterhorn checkpoint and ISO clause per finding). A save repairs `/MarkInfo`, `/Lang` (from `PdfUAOptions.Language`), `DisplayDocTitle`, `/Tabs /S`, link `/Contents` and the XMP identification, and refuses with every violation listed: missing title or language, figures without alternate text, untagged content, skipped heading levels, tables without header cells or with irregular rows, malformed lists, unmapped structure types, links and widgets outside their structure elements, unembedded fonts and encryption that blocks assistive technology. Only for documents that are already tagged; a clean result is not proof of conformance. See `docs/pdfua.md`.
- PDF/A level A: `PdfAConformance.A` for parts 2 and 3 (PDF/A-2a, 3a), alone or combined with PDF/UA-1 (the `pdfuaid` schema is declared as an XMP extension schema); `PdfAOptions.Language`. `XmpMetadata.PdfUAPart`.
- Layout: `LayoutDocument.Author`, `Subject` and `Keywords` (and the same on the fluent `DocumentComposer`); `LayoutDocument.Save(stream, PdfSaveOptions)` takes `PdfUA` and level A.

## [1.7.0] - 2026-10-24

### Added

- `PdfFontSource`: parses a font once and shares it between documents (`PdfDocument.AddFont` and `PdfDocumentWriter.AddFont` overloads), so producing many documents with the same face does not parse and validate it each time.
- `PdfDocumentWriter` packs dictionaries and arrays into compressed object streams (the catalog stays plain) unless the cross-reference format is a table. A tagged 250-page table went from 8.0 MB to 2.0 MB.

- `PdfDocument.AddPngImage`: a minimal PNG reader for image XObjects. Plain non-interlaced PNGs (gray, RGB, palette, 1 to 16 bits) are passed through with their IDAT data unchanged (`FlateDecode`, `/Predictor 15`); interlaced PNGs and PNGs with alpha are decoded, alpha becoming a soft mask; `tRNS` becomes a colour-key mask where it can, and a matching `iCCP` profile becomes an `ICCBased` colour space. A `png` fuzz target covers it. See `docs/content-creation.md`.
- `PdfContentBuilder.DrawGlyphRun` and `PdfShapedGlyph`: draw glyphs chosen by a shaping engine, by glyph index with advances, offsets and clusters, from an embedded font. Each cluster maps to text through the font's `/ToUnicode` map, or through `/ActualText` where one glyph cannot carry it (reordered or split clusters, a glyph reused for other text), so extraction returns the logical text.
- Marked content on the content builder: `BeginMarkedContent`, `BeginSpan`, `BeginArtifact`, `EndMarkedContent`, `MarkedContentDepth`. Marked content and `Save`/`Restore` must nest.
- `PdfDocumentWriter`: streaming creation. Each page is written when committed, so a 10,000-page document needs a few hundred bytes of memory per page. It brings `PdfStreamPageBuilder`, reserved forms for "page X of Y" (`ReserveForm`), links, bookmarks and named destinations, and a tagged structure tree (`BeginStructureElement`, `PdfStructureElement`, `PdfStructureElementOptions`, `PdfStructureAttributes`, `MapRole`) with marked-content ids, `OBJR` entries for links, a parent tree and `/Tabs /S`.
- `PdfDocumentWriter.AddPageLabelRange`: page labels (ISO 32000-2 12.4.2) for streamed documents: decimal, roman and letter styles, prefixes and start numbers.

- `PdfDocumentWriter.BeginStructureElement(parent, type, options)` and `EndStructureElement(element)`: begin a structure element under an explicit parent and end any open element once its own children have ended, so a producer whose content continues on later pages (a table row split over pages) can keep several branches open at once. The earlier overloads are unchanged.

- `RecursiveAI.OnePdf.Layout`, a new package that depends on `RecursiveAI.OnePdf`, `RecursiveAI.OnePdf.Fonts` and `RecursiveAI.OneFont` 1.1.0: a fluent layout layer. `LayoutDocument.Compose` takes nested delegates for pages, header, content and footer slots, decorators (padding, border, background, rounded corners, size limits, alignment, rotate/scale/translate), columns, rows, layers, lists, tables with spans and repeated header and footer rows, images, canvas, shaped rich text with page numbers and totals, links, bookmarks, tagging and right-to-left documents; `IComponent` for reuse; `Save` streams page by page, `Save(stream, PdfSaveOptions)` adds PDF/A and encryption, `ToPdfDocument` hands the result to the core API. The element objects stay public as the lower layer. See `docs/layout.md` and `docs/migrating-from-questpdf.md`.
- `layout` fuzz target and a set of layout reference documents with page images (`testdata/layout-references`, `tools/OnePdf.Layout.References`).

### Changed

- Layout: shaping is done once per text and released after its last line; fonts are parsed once per face; `Table.MeasuredRows` is `int?` (null: every row when a column is automatic, otherwise the first 100 body rows). Producing documents is about twice as fast and allocates about half as much.
- Layout: page totals ("page X of Y") are shaped and drawn with the embedded font, so documents with totals pass PDF/A-2b and PDF/UA-1 font checks. `Row.Compact` makes a row as wide as its items. `Rotate` and `Scale` throw `PdfLayoutException` when their child would need a page break, instead of dropping the content after it.

## [1.6.0] - 2026-10-23

### Highlights

- True redaction: text, paths, images, annotations and metadata under given areas are removed from the file, not covered.
- Reading order on multi-column pages: the reading-order error on the real-world multi-column category drops from 16.8 % to 7.6 % (PdfPig, best of its pipelines: 16.8 %); overall from 15.2 % to 14.0 %.

### Added

- True redaction. `PdfDocument.Redact` removes glyphs, vector paths, shadings and image samples inside given areas by rewriting page, form and annotation-appearance content (remaining glyphs keep their places), blanks and re-encodes images as Flate, removes or redacts annotations and form values under the areas, strips alternate text and structure text of the removed content, and clears metadata (Info, XMP, outline titles) that matches given terms. `ApplyRedactAnnotations` applies the `/Redact` annotations in a file. A page that cannot be read completely fails the call with `PdfRedactionException` and leaves the document unchanged. A `redact` fuzz target covers it. See `docs/redaction.md`.
- `PdfSoftMaskInfo.TransferTable`: the soft mask's `/TR` transfer function (ISO 32000-2 11.6.5.2) evaluated by OnePDF into 256 bytes (entry `i` is the output for `i / 255`, rounded half up and clamped), null for no `/TR` or `/Identity`. Function types 0, 2, 3 and 4 are supported; an unusable function is ignored with a warning. The display-list text format is version 6: `begin-softmask` gains `trtable=`.

### Changed

- Documented that viewers disagree on whether `/NeedAppearances` regenerates check box, radio button and push button art, and pinned OnePDF's behaviour (stored art is kept) with a test. No behaviour change.

### Fixed

- Reading order: columns whose paragraph gaps fall at the same heights are no longer read band by band when something spanning both columns (a full-width note or caption) stops the vertical cut. The horizontal cut now keeps successive bands together when each holds multi-line columns and they share a gutter, and the columns are cut apart afterwards. On the committed and local real-world set the reading-order error is 13.8 % overall (was 15.2 %): multi-column 7.6 % (was 16.8 %), table 0.6 % (3.0 %), form 4.2 % (6.5 %), rotated 9.3 % (12.2 %); math moves from 11.9 % to 12.5 %. The generated set is unchanged. See `docs/text-layout.md`.
- Editable documents: a new object never takes the number of a reference that points at an undefined object, so a dangling reference no longer starts to resolve to unrelated content added later.
- Encrypted files: the `/Contents` string of a signature dictionary (`/Type /Sig` or `/DocTimeStamp`, or any dictionary with `/ByteRange`) is no longer decrypted on read (ISO 32000-2 7.6.2), so the raw bytes, `PdfSignature.Contents` and a full save of a signed encrypted file all carry the stored signature.
- CFF subsets (CID-keyed) write the leading ROS operands of the Top DICT in their shortest integer form, which strict readers need to recognise the Top DICT as CID-keyed (veraPDF warned "The Top DICT does not begin with ROS operator").
- The TrueType subsetter can write a (3,1) format 4 `cmap`, and PDF/A production now subsets the Liberation faces it embeds for standard fonts (the four-font test file went from 834 KB to 112 KB) instead of embedding them whole.

## [1.5.0] - 2026-10-23

### Added

- PDF/A production. `PdfSaveOptions.PdfA` (`PdfAOptions`: part 2 or 3, level B or U) writes ISO 19005-2/-3 files from a full save: it first adds an sRGB output intent (a version 2 ICC profile OnePDF generates from the published sRGB parameters) and an XMP packet built from the Info dictionary, sets the Print flag and stores generated appearances on annotations, clears `/NeedAppearances` once every widget has an appearance, and embeds Liberation faces (from `RecursiveAI.OnePdf.Fonts`) for standard fonts OnePDF itself added. What is still wrong is refused with `PdfAException`, whose `Violations` list every problem with its clause, object and page: non-embedded fonts, CMYK, encryption, JavaScript and other forbidden actions, LZW, embedded files in part 2, missing appearances, level U fonts without Unicode mapping and more. `PdfDocument.CheckPdfA` reports without changing anything, `PreparePdfA` makes the repairs, and `PdfDocument.AttachFile` adds attachments for part 3. Output is deterministic with `PdfSaveOptions.DocumentId`. A `pdfa` fuzz target covers it. See `docs/pdfa.md`.
- `XmpMetadata.PdfAPart` and `PdfAConformance` read the PDF/A identification of a packet.

### Fixed

- Importing pages from a document whose fonts were added with `AddFont` copied the font before its subset had been built; the imported text drew with an empty font program. The source's fonts are now finished before pages are copied.

## [1.4.0] - 2026-10-23

### Added

- Signature verification, read-only. `PdfDocument.GetSignatures()` lists signature fields and document time-stamps with signer name, reason, location, contact, `/M`, sub-filter, `/ByteRange`, the CMS bytes, the `/DocMDP` certification level and the field lock; `PdfFormField.GetSignature()` returns one field's signature. `PdfSignature.Verify` and `PdfDocument.VerifySignatures` check, with the platform's hashes, RSA (PKCS#1 v1.5 and PSS) and ECDSA and its X.509 chain builder (no `System.Security.Cryptography.Pkcs`):
  - the byte range (starts at 0, leaves out exactly `/Contents`, no gaps or overlaps, ends at a revision boundary) and which revision it covers;
  - the digest, the signed attributes and the signature, for `adbe.pkcs7.detached`, `ETSI.CAdES.detached` (with the signing-certificate attribute), `ETSI.RFC3161` document time-stamps, and the legacy `adbe.pkcs7.sha1` (flagged weak); `adbe.x509.rsa_sha1` is reported as unsupported and weak;
  - an RFC 3161 signature time-stamp, itself verified, and the certificate chain against `TrustAnchors` (or, if asked, the system store) at a validation time chosen from the time-stamp, the signing time or now, or given explicitly;
  - revocation, which is never fetched: reported as not checked unless a `RevocationCheck` callback answers from data the caller holds;
  - changes after signing, object by object and classified (form field value, new signature, annotation, page content, validation data, other) against the DocMDP level and FieldMDP locks.
  The result (`PdfSignatureVerification`) keeps every check separate; `IsValid` is a convenience. See `docs/signatures.md`.
- A `signature` fuzz target (ASN.1/CMS parsing, certificates, chain building, byte ranges and change analysis; also time-stamp responses).
- Signing. `PdfDocument.Sign` writes an incremental update holding an approval or certification signature (`PdfCertificationLevel` 1 to 3, an optional field `/Lock`), and `PdfDocument.AddDocumentTimestamp` adds an `ETSI.RFC3161` document time-stamp; both need a document opened with `AllowEditing`, keep the original bytes as an exact prefix and keep encryption (the `/Contents` string is never encrypted, ISO 32000-2 7.6.2).
  - Formats: PAdES baseline B-B (`ETSI.CAdES.detached` with `contentType`, `messageDigest` and `signingCertificateV2`, no `signingTime`, and the ESIC extensions entry for pre-2.0 files), B-T when `PdfSigningOptions.Timestamp` is set, or `adbe.pkcs7.detached`. Digests SHA-256, SHA-384, SHA-512; RSA PKCS#1 or PSS, and ECDSA.
  - Keys: `PdfSigningCredential.FromCertificate` (a certificate with a private key) or `FromExternalSigner`, a callback that receives the digest of the signed attributes and returns the signature value, for HSMs and remote signing. Every signature value is checked with the certificate's public key before it is embedded.
  - Time-stamps only through a `PdfTimestampCallback` that receives the RFC 3161 request and returns a response or token; OnePDF opens no connection. The token's status, imprint and nonce are checked before it is embedded.
  - Visible signatures get an appearance built with the content builder (name, date, reason, location, optional image). Failures throw `PdfSigningException` with a `PdfSigningError` reason and write nothing. Our own DER writer builds the CMS; no `System.Security.Cryptography.Pkcs`.
  - `PdfSigningResult` reports the reserved and used `/Contents` size. See `docs/signatures.md`.

### Fixed

- Signature verification checked too little in several attack cases found by crafting the published PDF signature attacks (see `docs/signatures.md`, "Known attacks"):
  - Data appended after the last `%%EOF` (objects with no cross-reference section, or a bare trailer) is now an unsigned change; before, a file whose signature covered its last revision still counted as the whole document.
  - An update whose trailer points `/Root` at a different catalog is a disallowed change.
  - The certification level is read from the signed revision, not from the newest dictionary.
  - An indirect `/ByteRange` or `/Contents` is refused.
  - A signer certificate whose key usage lacks `digitalSignature`/`nonRepudiation`, or whose extended key usage is only for other purposes, now fails `IsValid` (`PdfSignatureVerification.KeyUsage`; `PdfSignatureVerifyOptions.RequireSigningKeyUsage = false` allows it). A time-stamp signed by a certificate without the time-stamping purpose is invalid.
- Signature verification no longer throws on a damaged embedded certificate on macOS, where the platform accepts certificate bytes and fails only when a property is read. Every certificate from the file, the extra certificates and the trust anchors is read once on load; one that fails is left out with a warning (the signer then counts as missing). Signing checks the credential's certificates the same way and reports `PdfSigningException` instead of a platform exception.

## [1.3.0] - 2026-10-23

### Added

- Form filling. `PdfFormField.SetValue`, `SetValues`, `SetChecked` and `Reset`, and `PdfAcroForm.SetValue`, `SetValues`, `SetChecked`, `ResetAll` and `GenerateMissingAppearances`, for documents opened with `AllowEditing`: text (with `/MaxLen`), combo and list boxes (export or display values, multi-select), check boxes and radio groups. `/V` and `/AS` are updated, generated normal appearances are stored in `/AP`, and `/NeedAppearances` is cleared once every widget has one. Refused values throw `PdfFormValueException` (an `ArgumentException`) with a `PdfFormValueError` reason; `PdfFillOptions` controls read-only fields, truncation and appearance generation. Scripts never run. See `docs/forms.md`.
- Flattening. `PdfDocument.Flatten(PdfFlattenOptions?)` bakes widget appearances (and optionally other annotations) into page content as Form XObjects, removes the annotations and fields, and drops an empty `/AcroForm`; it returns a `PdfFlattenResult`.
- The `appearance` fuzz target also fills, flattens, saves and reopens.
- Page operations on editable documents: `RemovePage`/`RemovePages`, `MovePage`, `ReorderPages`, `RotatePage`/`SetPageRotation`, `InsertBlankPage`, `DuplicatePage`, and `PdfDocument.CreateEmpty`. Deleting a page repairs the bookmarks, links, named destinations, open action, form fields and page labels that referred to it.
- Pages across documents: `PdfDocument.ImportPages` copies pages with their whole dependency graph (resources, fonts, images, annotations with appearances; inherited `/Resources`, `/MediaBox`, `/CropBox` and `/Rotate` written into the page), each shared object once. Bookmarks, named destinations used by links, form fields (clashing names renamed), optional content, page labels and the structure tree of tagged files come along (`PdfImportOptions`). `PdfDocument.Merge` joins documents; `PdfDocument.Split` cuts one into several (`PdfPageRange`, or a number of pages per part). See `docs/page-operations.md`.
- Content creation. `PdfPage.BeginContent` returns a `PdfPageContentBuilder` that adds content over or under a page's own (the existing content is wrapped so its graphics state cannot leak in); `PdfDocument.BeginForm` builds a reusable Form XObject. `PdfContentBuilder` writes paths (fill, stroke, clip, dashes, caps, joins), DeviceGray/RGB/CMYK colours, opacity and blend modes (ExtGState), a transform stack, text (character and word spacing, render modes, `MeasureText`, `WrapText`, `DrawTextAligned`, `DrawTextBox`), JPEG bytes embedded as they are, raw 8-bit images with an alpha plane, and images and forms already in the document. Fonts: `PdfDocument.AddStandardFont` (WinAnsi, Adobe metrics) and `AddFont` for TrueType and OpenType (CFF) files, written as Type 0 fonts with Identity-H, a `/W` array and a `/ToUnicode` map, subset to the glyphs used (own `glyf`/`loca` and CFF subsetters; ISO 32000-2 9.6.4 tags; the `OS/2` `fsType` embedding and no-subsetting bits are honoured, with `PdfFontEmbeddingException` and an explicit override). `AddTextStamp` and `AddImageStamp` watermark chosen pages through one shared form. `PdfSaveOptions.DocumentId` fixes the trailer `/ID` so saves are reproducible. See `docs/content-creation.md`.
- A `fontsubset` fuzz target.
- `docs/migrating-from-pdfsharp.md`, a guide for moving from PDFsharp.
- The `save` fuzz target also runs page operations, merge and split.
- `PdfImageDecodeRequest.TargetWidth` and `TargetHeight`: the size in device pixels the image covers on the page (the unit square under the CTM and output transform, rounded up, never above the image's own size), or 0 when unknown. A JPEG 2000 decoder can use it to decode at a reduced resolution. `PdfImage.TargetWidth`/`TargetHeight` expose the same values to devices. Decoding outside a page leaves them 0; existing decoders can ignore them.
- A decoder may return fewer pixels than the dictionary declares. OnePDF passes the reduced size through (`PdfImageData.Width`/`Height`) without resampling; placement is unchanged because the image fills the unit square. No warning is recorded when a target size was given and the result is not larger than declared.

### Fixed

- TrueType instructions (fonts whose composites need their programs): ISECT now uses exact 128-bit arithmetic instead of treating a discriminant of -1 as degenerate. A glyph program that fails on its own now leaves only its own component unhinted; the whole glyph is drawn from its plain outline only when the shared per-glyph instruction budget is spent.

## [1.2.0] - 2026-10-23

### Added

- Knockout data for devices. `PdfGraphicsState.TextKnockout` carries the ExtGState `/TK` flag (default true; saved and restored with `q`/`Q`). `IPdfDevice.FillStrokePath` (a default interface method, also virtual on `PdfDevice`) receives `B`, `B*`, `b` and `b*` as one call; its default calls `FillPath` then `StrokePath`, so existing devices behave as before. `PdfDisplayList` records it as one item and replays it as `FillStrokePath`. The display-list text format is version 5 (`fillstroke` record, `tk=0` in `gs`).
- Writing. `PdfOpenOptions.AllowEditing` opens a document for changing; `PdfDictionary.SetEntry`/`RemoveEntry`, `PdfArray.Append`/`Insert`/`SetItem`/`RemoveAt`/`Clear`, `PdfStream.SetData`/`SetStoredBytes`, `PdfDocument.AddObject`/`SetObject`/`RemoveObject`/`CreateStream`/`SetInfo`/`SetXmp`, and public constructors for the simple COS types. See `docs/writing.md`.
- `PdfDocument.Save` writes a complete new file (classic table, or cross-reference and object streams; optional Flate for unfiltered streams; unreachable objects dropped, numbers compact) and can keep, remove or set encryption (AES-128 revision 4, AES-256 revision 6). `PdfDocument.SaveIncremental` appends an update that leaves the original bytes untouched. Options are in `PdfSaveOptions` and `PdfEncryptionOptions`.
- A `save` fuzz target (open, change, save, reopen).

### Fixed

- `PdfImage` encoded data of an encrypted document (`GetEncodedData`) was the ciphertext; it is now the stored bytes with the encryption removed.
- A `startxref` that pointed exactly at a cross-reference section was passed over for a reading that landed on white space in front of another object, in files with junk before the header; an exact hit now wins.
- Composite glyphs of MingLiU, PMingLiU and DFKai-SB fonts (and subsets of them) were drawn with displaced or missing strokes, because their component placement is done by the font's own instructions. For fonts recognised from their names or program-table checksums, the glyph instructions now run (at one pixel per font unit, without grid fitting), in a budgeted interpreter; a failing program falls back to the plain outline with a diagnostic. All other fonts are unchanged and never execute font code. See `docs/pdf-fonts.md`.

## [1.1.0] - 2026-10-23

### Added

- Appearance generation. An annotation with no usable normal appearance, and every text or choice field of a form that sets `/NeedAppearances true`, is now drawn from its own data instead of being skipped: widgets (text, multi-line, comb, password, combo box, list box, check box, radio button, push button, with `/MK` and `/BS` borders and rotation) and the Square, Circle, Line, Polygon, PolyLine, Ink, Highlight, Underline, StrikeOut, Squiggly, FreeText and Text annotations. See `docs/appearance-generation.md`.
- `PdfAnnotation.GenerateAppearance()` returns the synthesised appearance as data (`PdfGeneratedAppearance`: form dictionary, content bytes, rectangle) without touching the document.
- `PdfInterpretOptions.GenerateAppearances` (default true); set it to false for the 1.0 behaviour. Each generated appearance is recorded as an Info diagnostic.
- `PdfLimits.MaxAppearanceText` and `PdfLimits.MaxAppearanceItems` bound the text and the item counts of a generated appearance.

### Changed

- Pages whose annotations lacked an appearance now interpret to more content than before; pages with stored appearances (and no `/NeedAppearances`) are unchanged. Text extraction is unchanged.

## [1.0.1] - 2026-10-23

### Fixed

- The package README's links to documentation, benchmarks, licenses and notices are absolute, so they work on the nuget.org package page.

## [1.0.0] - 2026-10-23

First release. Two packages, `RecursiveAI.OnePdf` (the library, `net10.0`, no dependencies beyond .NET itself) and `RecursiveAI.OnePdf.Fonts` (substitute fonts for the standard 14), tested on Windows x64, Linux x64 and arm64, and macOS arm64, with NativeAOT and trimming supported.

### Added

- Reading: cross-reference tables and streams, object streams, hybrid and incremental files, and a documented repair chain for damaged files (trust the xref, fix offsets and lengths by scanning, rebuild by scanning for object headers). Repairs are reported as diagnostics. Lenient by default, `PdfOpenOptions.Strict` for errors.
- Filters: Flate, LZW, ASCIIHex, ASCII85, RunLength, PNG and TIFF predictors, CCITT fax and Crypt; DCT, JPX and JBIG2 through the `IPdfImageDecoder` registry.
- Encryption: the standard security handler, revisions 2 to 6 (RC4 40/128, AES-128, AES-256), with user or owner password.
- Document model: public COS objects and typed wrappers for pages, Info and XMP metadata, outlines, page labels, links, annotations, embedded files, AcroForm field values and permissions. Objects parse lazily into a byte-budgeted cache; any number of threads can read one document.
- Fonts: Type 1, CFF and CID-keyed CFF, TrueType, OpenType-CFF and Type 3, encodings and `/Differences`, ToUnicode, predefined CMaps for the Adobe CJK collections, the standard 14 metrics and a font-provider interface.
- Text extraction: glyphs, words, lines and blocks in reading order (structure tree for tagged files, geometry otherwise), right-to-left text, vertical text, three plain-text modes and a versioned JSON form.
- Content interpreter: `page.Interpret(device)` drives `IPdfDevice` with paths, glyph runs, images, shadings, patterns, transparency groups, soft masks, optional content and annotation appearances; `PdfDisplayList` records and replays calls, with a versioned text format.
- Limits on by default (`PdfLimits`) and fuzzed parsers, filters and font readers; no `unsafe` code. OnePDF never runs code or touches the network.
- `RecursiveAI.OnePdf.Fonts`: Liberation and Noto substitute outlines under the SIL Open Font License 1.1, registered with `FontsPackage.Register()`.

[1.29.0]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.29.0
[1.28.3]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.28.3
[1.28.2]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.28.2
[1.28.1]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.28.1
[1.28.0]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.28.0
[1.27.0]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.27.0
[1.26.3]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.26.3
[1.26.2]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.26.2
[1.26.1]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.26.1
[1.26.0]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.26.0
[1.25.2]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.25.2
[1.25.1]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.25.1
[1.25.0]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.25.0
[1.24.1]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.24.1
[1.24.0]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.24.0
[1.23.0]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.23.0
[1.22.0]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.22.0
[1.21.0]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.21.0
[1.20.0]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.20.0
[1.19.0]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.19.0
[1.18.0]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.18.0
[1.17.1]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.17.1
[1.17.0]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.17.0
[1.16.0]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.16.0
[1.15.1]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.15.1
[1.15.0]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.15.0
[1.14.0]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.14.0
[1.13.0]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.13.0
[1.12.0]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.12.0
[1.11.1]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.11.1
[1.11.0]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.11.0
[1.10.2]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.10.2
[1.10.1]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.10.1
[1.10.0]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.10.0
[1.9.0]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.9.0
[1.8.0]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.8.0
[1.7.0]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.7.0
[1.6.0]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.6.0
[1.5.0]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.5.0
[1.4.0]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.4.0
[1.3.0]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.3.0
[1.2.0]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.2.0
[1.1.0]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.1.0
[1.0.1]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.0.1
[1.0.0]: https://github.com/recursive-ai-oss/onepdf-csharp/releases/tag/v1.0.0
