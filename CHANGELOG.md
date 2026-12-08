# Changelog

All notable changes to Charta are documented here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/); versions follow [SemVer](https://semver.org/).
From 1.0.0 the public API is frozen: any change shows up as a reviewable diff in the API approval
file, and breaking changes require a major version.

## [1.16.0]

`Charta.PDFFiller` 1.0.1 has no changes of its own; it moves to Charta [1.16.0, 1.17.0).

### Added

- `AlignTop()`, `AlignMiddle()` and `AlignBottom()` align a container's content vertically inside its
  bounds. A table cell aligns within the full height of its row.
- `KeepTogether()` moves a block to the next page when it fits on a fresh page and splits it as before when
  it does not. It works at column and page level, not inside a `Row` item or a table cell.

### Changed

- `Italic()` on a family without an italic face now slants the upright face by 12 degrees instead of drawing
  it upright. A registered italic face still takes precedence.

## [1.15.0]

### Security

- **`Charta.Html` 1.14.0** reads untrusted HTML more strictly.
  - `<img src>` loads only relative paths inside `BasePath`: no absolute, UNC, device or `file:` paths, no `..`
    escapes, and files up to 50 MB. A reparse point below `BasePath` is refused, which includes a OneDrive
    placeholder that is not downloaded; load such files through `ResourceResolver`. The new
    `HtmlRenderOptions.ResourceResolver` supplies image bytes yourself (also limited to 50 MB), and an image that
    cannot be decoded is reported as a diagnostic instead of thrown.
  - Links other than `http`, `https` and `mailto` render as plain text with a diagnostic, so relative links become
    text too. `HtmlRenderOptions.AllowedLinkSchemes` changes the list. Scheme matching is case-insensitive and
    fragments are still ignored.
  - Nesting deeper than 256 levels is capped and reported. A `colspan` over 1000 and a `rowspan` over 65534 are
    clamped, and tables with more than 1000 columns or 65534 rows are capped and reported. Rows of a nested table
    are no longer repeated in the outer table.
  - Content directly inside a `display: table` or `display: table-row` element that is not a row or cell is placed in
    an anonymous row instead of being lost. `<caption>` is now rendered, and `display: none` on a `td` or `tr`
    hides it.
  - CSS numbers that are not finite are ignored, and large stylesheets resolve in linear time.
  - Charta.Html uses AngleSharp 1.11.1.
- **`Charta` 1.15.0** hardens the writer, the decoders and the layout.
  - The signature value is written at the offsets recorded while the document was written, and
    `IPdfSigner.ReserveBytes` must be between 1 and 1,048,576.
  - PNG decoding is limited to 50 megapixels and 256 MB of pixel data, and throws only `ImageFormatException`.
  - SVG ignores `DOCTYPE` declarations (entities are not expanded and no external DTD is fetched), refuses groups
    nested deeper than 64 levels, and ignores numbers that are not finite. An `rgb()` value with a non-finite
    component no longer parses.
  - Fluent layouts nested deeper than 512 levels, or with more than 4,096 nested elements, are clipped with a
    diagnostic instead of overflowing the stack.
  - GPOS kerning reads each subtable once and is skipped for a font with more than 4,096 pair subtables. Table
    placement and long rich text are linear in their size.
  - A table header taller than half the page is drawn on its first page only; shorter headers keep repeating. A
    `rowspan` is limited to 65,534 rows.
  - Link targets with non-ASCII characters are percent-encoded. Characters that XMP metadata cannot hold are dropped.
  - Without an owner password, encryption uses a random one.
  - New `FontManager.Unregister` removes a registered family and clears the font resolution cache.
  - System font discovery skips unreadable folders and does not follow linked directories. Subset font names are no
    longer kept for the lifetime of the process.
- **`Charta.Signing` 1.8.1** uses `System.Security.Cryptography.Pkcs` 8.0.2. Timestamp requests carry a nonce that
  the response must echo, responses over 1 MB are refused, and credentials are sent only over https. A new
  `TimestampAuthorities.Http` overload takes your own `HttpClient`.
- **`Charta.Shaping.HarfBuzz` 1.5.1** shapes each face of a font collection with its own glyphs, releases shaped
  fonts together with the font, and computes cluster lengths in one pass.
- The CI, release and fuzz workflows pin their actions to commit SHAs, run with the least permissions they need and
  do not persist credentials.

### Upgrade notes

- **`Charta.Signing` 1.8.1:** `TimestampAuthorities.Http` with credentials now throws `ArgumentException` when it is
  created if the URL is `http`, because credentials are sent only over https.
- **`Charta.Html` 1.14.0:** a relative `<img src>` is no longer read when `BasePath` is not set (it used to be
  resolved against the working directory). Set `BasePath` or supply `ResourceResolver`.

### Added

- **`Charta.PDFFiller` 1.0.0**, a new add-on package that fills existing PDF forms (AcroForm).
  `PdfForm.Open(...)` reads a form; typed accessors (`Text`, `CheckBox`, `RadioGroup`, `Choice`, `PushButton`,
  `Signature`) set values by fully qualified name; `Save(...)` regenerates the appearances of the fields you changed
  and writes an incremental update or a full rewrite.
  - *Appearances and fonts.* Text, check boxes, radio buttons, combo boxes, list boxes and push buttons get
    appearances with `/MK` and `/BS` styling, comb fields, multi-line wrapping and auto-sized text. Characters the
    field's font cannot draw (most Turkish text with the standard Helvetica) use the first family of a fallback list
    that has them, embedded in full so the field stays editable; a character no font has is reported, never dropped.
  - *Signature-safe saving.* `SaveMode.Auto` appends an incremental update to a signed, certified or
    usage-rights document, so the original signature still verifies. On such a file only the filled fields, their
    widgets and the new appearances change, and the update is checked against the certification (DocMDP, also when
    it is recorded only in a signature's `/Reference`), the field locks (FieldMDP) and the form rights of the usage
    rights (`/FillIn`) before anything is written. A full rewrite of a protected file says what it invalidates, and a
    form whose damaged field tree may hide a signature is treated as protected.
  - *Flattening.* `PdfFormSaveOptions.Flatten` with `FlattenScope.All` or `FlattenScope.Fields(...)` draws the
    appearances into the page content, correct on rotated pages and rotated widgets, and removes the fields.
  - *XFA, PDF/A and PDF/UA.* The XFA data of a hybrid form is removed by default (or kept with `KeepXfa`), a PDF/A
    input gets embedded fonts only, and conformance is reported but not guaranteed.
  - *Diagnostics.* Problems in the input are `FormDiagnostic` entries (20 codes with fixed severities), never
    exceptions; strict mode turns any error into a `PdfFormException` before anything is written. At most 1,000
    diagnostics are reported per open and per save.
  - `PdfForm.IsSigned` is true for a signed signature field (including one that `/AcroForm /Fields` does not reach, and
    one of an XFA-only form) and for a certification signature (`/Perms /DocMDP`) even when no field carries it.
  - See the [package readme](src/Charta.PDFFiller/README.md). It depends on `Charta` `[1.15.0, 1.16.0)`, because it
    uses the internals described next.
- **Internal reader and writer infrastructure in `Charta`** for the add-on: a PDF reader (cross-reference tables
  and streams, object streams, repair of damaged files, the standard security handler for RC4 and AES), an
  incremental-update writer and a full-rewrite writer, the built-in Adobe metrics of the 14 standard fonts (also under the usual `Arial`,
  `TimesNewRoman` and `CourierNew` spellings of their names), and embedding of a TrueType font in full. All of it is
  internal: **there is no public API change**, and the existing output is byte-identical. A cross-reference stream
  whose offsets pass 4 GB uses 8-byte offset fields (`/W [1 8 2]`) instead of failing, and a real number outside the
  range of ISO 32000-2 Annex C is written clamped to it.
- **`THIRD-PARTY-NOTICES.md`**, shipped in both packages, with the notices for the built-in Adobe Core 14 AFM data and
  the Unicode data tables.

### Changed

- **A TrueType font with a truncated `hmtx` metrics array is rejected when it is loaded.** A font whose `hmtx` table is
  shorter than the `numberOfHMetrics` advance-width entries Charta reads is now an unusable font from the start, instead
  of failing later when a width is looked up. The trailing left side bearings are not required: Charta never reads
  them, and many shipped fonts cut them short.

## [1.14.0]

### Added

- **Semi-bold and weight-aware font resolution.** `.SemiBold()` on `ITextDescriptor` and
  `ITextSpanDescriptor` selects the family's weight-600 face (e.g. `.Text("Total").SemiBold()`).
  Font resolution now matches on the OS/2 `usWeightClass` axis (100–900) instead of a coarse
  bold/not-bold flag, so it can tell SemiBold (600) from Bold (700); when the exact weight is not
  registered it falls back to the nearest available weight (no synthetic thickening). In
  `Charta.Html`, `font-weight` is carried as a numeric weight, so `font-weight: 600` (and `semibold`
  via CSS) maps to the semi-bold face; `bolder`/`lighter` compute relative to the inherited weight.

## [1.13.0]

### Added

- **Password encryption (AES-256).** `new PdfSaveOptions { Encryption = new PdfEncryption { ... } }`
  encrypts the document with the PDF 2.0 standard security handler (V5, revision 6): Algorithm 2.B key
  derivation, a user and optional owner password, and `PdfPermissions` flags — all on the .NET crypto
  stack, no dependencies, core still zero-dependency. Every string and stream is encrypted with
  AES-256-CBC. Verified against pypdf (user/owner passwords authenticate, wrong passwords are
  rejected). Cannot be combined with a signature or a PDF/A / PDF/UA level, and encrypted output is
  not byte-reproducible (fresh random salts and keys each run).

## [1.12.0]

### Added

- **`Charta.Html`: percentage widths, `justify-content`, and clearer diagnostics.** Set
  `HtmlRenderOptions.ContentWidth` (usually the page width minus margins) and `width: 50%` resolves to
  points — against resolved parent widths when nested. Flex rows honor `justify-content` (`center`,
  `flex-end`, `space-between`, `space-around`, `space-evenly`) by distributing free space when items
  are fixed-width. `display: grid` and `@page` are now reported with guidance instead of being
  silently dropped, and resolve-time diagnostics (grid, cross-axis alignment, unresolved percentages)
  reliably reach `OnUnsupported`. Grid stays out of scope by design.

## [1.11.0]

### Added

- **`Charta.Html` grows a flexbox subset and more CSS.** `display: flex` maps to a row (or a column
  for `flex-direction: column`); items with a `width` become fixed columns and the rest share the
  space weighted by `flex-grow`, with `gap` honored. `white-space: pre` (and the `<pre>` element)
  now preserves runs of spaces and newlines instead of collapsing them, and `text-transform`
  (`uppercase`/`lowercase`/`capitalize`) is applied to text. Flex alignment/justification remain out
  of scope and are reported as usual.

## [1.10.1]

### Fixed

- **Parser robustness (found by fuzzing).** A malformed JPEG whose marker fill bytes run to the end
  of the file raised an `IndexOutOfRangeException`, and a PNG with an invalid zlib stream raised a raw
  `ZLibException`. Both now throw `ImageFormatException` like every other malformed-input case — the
  parsers' contract is upheld. Surfaced by the new SharpFuzz fuzzing of the SFNT/PNG/JPEG parsers.

## [1.10.0]

### Changed

- **Text shaping allocates far less.** The left-to-right shaping path no longer builds per-cluster
  lists (cluster grouping is only needed to reverse right-to-left runs), and font-run splitting slices
  by offset instead of rebuilding strings character by character. A 500-page text document now churns
  ~225 MB instead of ~850 MB — about 75% less — with byte-identical output. No API change.

## [1.9.0]

### Added

- **.notdef diagnostic for PDF/A and PDF/UA.** When generating with a conformance level, text drawn
  with a character the embedded font does not cover (which renders as .notdef — forbidden by both
  standards) now raises a `LayoutDiagnostic`, surfacing the most common compliance mistake before a
  validator does. At most one per page; outside PDF/A/UA nothing changes, and output bytes are
  unaffected either way.

## [1.8.0]

### Added

- **PAdES B-T signature timestamps** in `Charta.Signing`. Pass an `ITimestampAuthority` to
  `PdfSigners.FromCertificate(..., timestampAuthority: ...)` and the signer embeds an RFC 3161
  signature timestamp as an unsigned CMS attribute, raising the signature from PAdES B-B to B-T — the
  signing time is then asserted by a trusted third party rather than the signer. `TimestampAuthorities.Http(url)`
  reaches any RFC 3161 HTTP TSA; implement `ITimestampAuthority` yourself for offline or captured
  responses. Built on the .NET `Rfc3161TimestampRequest` stack — still no BouncyCastle, no native code.

## [1.7.0]

### Added

- **`Charta.Html`** — a new opt-in add-on that renders a subset of HTML/CSS to PDF. AngleSharp parses
  the markup; the CSS cascade (type/`.class`/`#id` selectors from `<style>` blocks and inline styles)
  and the layout are Charta's own — no browser, no native code. Covers block flow (headings,
  paragraphs, `div`/`section`, `blockquote`, `pre`, `hr`), inline styling (bold, italic, underline,
  strike-through, color, font size/family, super/subscript, links), lists, tables (with
  `colspan`/`rowspan`), and images (data URIs or file paths). Unsupported features are reported through
  `HtmlRenderOptions.OnUnsupported` and skipped — rendering never throws for unsupported markup.
  Entry point: `container.Html(html, options)`.

## [1.6.0]

### Added

- **PDF/UA-1** tagged, accessible PDF via `new PdfSaveOptions { Conformance = PdfConformance.PdfUA1, Language = "en-US" }`:
  a full structure tree (`StructTreeRoot`, `Document` root, `H1`–`H6`, `P`, `Figure`), marked
  content with a `ParentTree`, `/MarkInfo /Marked true`, `/Lang`, `/ViewerPreferences /DisplayDocTitle`,
  logical tab order, decorations (headers, footers, backgrounds, rules) emitted as artifacts, and
  pdfuaid XMP metadata. Verified compliant by the official veraPDF validator (106/106 rules) in CI.
  A document title is required. Tag text with `.Heading(1..6)` and give figures an alternate
  description via the new `altText` parameter on `.Image(...)`, `.Svg(...)`, and `.Canvas(...)`.
  Free accessibility conformance — another thing no other permissively-licensed .NET PDF library
  offers. (Provide a font covering all your text; like PDF/A, PDF/UA forbids showing the .notdef glyph.)

### Changed

- `ITextDescriptor` gained `Heading(int level)`; `Image`, `Svg`, and `Canvas` container extensions
  gained an optional `altText` argument; `PdfSaveOptions` gained a `Language` property.

## [1.5.0]

### Added

- **PDF/A-2b** archival conformance via `new PdfSaveOptions { Conformance = PdfConformance.PdfA2b }`:
  an embedded sRGB output intent (a compact ICC profile generated in code — no binary asset), pdfaid
  XMP metadata, print-flagged annotations, and always-embedded subset fonts. Verified compliant by
  the official veraPDF validator (144/144 rules) in CI. Free archival compliance — something no other
  permissively-licensed .NET PDF library offers. (Provide a font that covers all your text: PDF/A
  forbids showing the .notdef glyph.)

### Changed

- Link annotations now carry the Print flag.

## [1.4.0]

### Added

- Text polish: letter-spacing (tracking) on text and spans, superscript and subscript spans (shrunk
  and baseline-shifted), and `PdfSaveOptions.DebugLayout` — a development aid that marks clipped
  overflow regions with a red overlay in the output.

## [1.3.0]

### Added

- Vector graphics, all managed (no new dependency): a `Canvas(width, height, draw)` element with a
  path/paint drawing API (lines, cubic Béziers, rectangles, circles, ellipses; fill, stroke,
  fill-and-stroke), and `Svg(...)` / `SvgFile(...)` that render a practical SVG subset — paths,
  rect/circle/ellipse/line/polyline/polygon, groups with transforms, and fill/stroke presentation —
  scaled to the available width like a raster image.

## [1.2.0]

### Added

- **`Charta.Signing`** add-on package: PAdES digital signatures. `Document.GenerateSignedPdf(...)`
  with a signer from `PdfSigners.FromCertificate(cert)` produces an invisible PAdES B-B signature —
  a detached CMS SignedData over the whole document, SHA-256, with the ESS signing-certificate-v2
  attribute and the certificate chain. Built on the .NET cryptography stack only: no BouncyCastle,
  no native dependencies. Free digital signing is something no other permissively-licensed .NET PDF
  library offers.
- Core: `IPdfSigner` / `SignatureInfo` seam and `GenerateSignedPdf` overloads (stream and file). The
  core does only the PDF plumbing — the byte-range placeholder and patching — so it stays
  dependency-free; the cryptography lives in the add-on.

## [1.1.0]

### Added

- **`Charta.Shaping.HarfBuzz`** add-on package: full OpenType shaping for complex scripts. Call
  `ChartaHarfBuzz.Register()` and Arabic, Syriac, and Indic text joins, forms contextual glyphs,
  and positions marks correctly; ligatures still extract to their source text. The native HarfBuzz
  binary lives only in this opt-in package — the core stays managed and dependency-free.

### Changed

- Text shaping moved behind an internal `ITextShaper` seam (the add-on plugs into it). The built-in
  simple shaper is now cluster-aware for right-to-left text, and the RTL layout path shapes
  directional runs in logical order and orders them by rule L2. No public API change; left-to-right
  output is byte-identical.

## [1.0.0]

### Added

- Streaming PDF writer: classic and cross-reference-stream xref modes, Flate compression,
  deterministic output (content-derived file ID, no ambient clock).
- TrueType font pipeline: SFNT/TTC parsing, retain-GID subsetting with composite-glyph closure,
  Type0/Identity-H embedding with ToUnicode CMaps, GPOS pair kerning (glyph-pair and class-based).
- Cross-platform font discovery (Windows, macOS, fontconfig on Linux — no native calls) with
  `FontManager` registration taking precedence for reproducible server output.
- Managed PNG decoder (all filter types, 8/16-bit, indexed, transparency to SMask) and JPEG
  passthrough via DCTDecode.
- Layout engine: measure/draw element protocol with four-state pagination, never-throw overflow
  policy (clip + diagnostics; opt-in `Throw`), anti-hang circuit breakers, streaming page loop with
  flat memory, repeating header/footer bands.
- UAX#14 line breaking (Unicode 16.0), 100% conformant with the official test suite.
- UAX#9 bidirectional algorithm (Unicode 16.0), 100% conformant with both official test suites:
  Hebrew and mixed-direction text render and extract correctly, brackets mirror in RTL runs, and
  Arabic reading order is correct (letter joining ships later in the HarfBuzz add-on package).
- Tables: constant/relative columns, repeating headers, column and row spans with band pagination —
  spanned rows stay together, oversized bands clip with a diagnostic and the table continues.
- Rich text: styled spans in one paragraph, block alignment (left/center/right/justify),
  underline/strikethrough, per-page `CurrentPageNumber()` and `TotalPages()` (counting pre-pass).
- Fluent API: `Document.Create`, container extensions (padding, background, border, alignment,
  constraints, column, row, table, text, image, rules, page breaks, extend, layers), text styling,
  `IComponent`, hyperlinks, sections/internal links, outline bookmarks, document metadata
  (Info + XMP), `CancellationToken` support.
- Public API surface locked by an approval test.
- Benchmarks against QuestPDF and MigraDoc/PDFsharp (see `benchmarks/README.md`) and an examples
  gallery (`examples/`).
