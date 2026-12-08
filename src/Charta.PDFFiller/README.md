# Charta.PDFFiller

Fill existing PDF forms (AcroForm) with [Charta](https://www.nuget.org/packages/Charta): set text, check boxes,
radio groups and choices, regenerate the field appearances, flatten what should no longer be editable, and save the
result as an incremental update or a full rewrite. Permanently MIT licensed, written from the ISO 32000-2
specification, no native dependencies, NativeAOT-ready.

```
dotnet add package Charta.PDFFiller
```

The package uses internal parts of `Charta`, so it depends on a single minor version of it: `Charta.PDFFiller 1.0.x`
needs `Charta` `[1.15.0, 1.16.0)`. NuGet picks the right one for you.

## Quick start

```csharp
using Charta.PDFFiller;

using var form = PdfForm.Open("application.pdf");

form.Text("applicant.name").SetValue("Ağrı Dağı İş Şubesi");
form.CheckBox("newsletter").Check();
form.RadioGroup("plan").Select("monthly");
form.Choice("country").Select("TR");

var result = form.Save("application-filled.pdf");

foreach (var diagnostic in result.Diagnostics)
{
    Console.WriteLine(diagnostic);   // e.g. "Warning ValueExceedsMaxLen [applicant.name]: ..."
}
```

`Open` takes a path, a stream or a byte array; `Save` writes to a path or a stream (the stream stays open). The file
is built in memory first, so a save that fails, or that strict mode stops, leaves your output untouched. You can fill
and save the same `PdfForm` again.

Problems in the input never throw. They are reported as `FormDiagnostic` entries on `form.Diagnostics` (what was
found while opening) and on the `FormSaveResult` (what happened while saving). Programming errors do throw: an unknown
field name (`KeyNotFoundException`, with the closest names in the message), a field of another kind
(`InvalidOperationException`), a value that is not an option of a choice field, or an invalid option combination
(`ArgumentException`).

## The field API

Fields are looked up by their fully qualified name (`parent.child`, as Acrobat shows it). Setting a value sets it
for every widget of that field.

| Accessor | Field | Members |
|---|---|---|
| `form.Text(name)` | text field | `SetValue(text)`, `SetValue(text, style)`, `MaxLength`, `IsMultiline`, `IsComb`, `IsPassword` |
| `form.CheckBox(name)` | check box | `Check()`, `Uncheck()`, `SetChecked(bool)`, `SetExportValue(onState)`, `IsChecked`, `OnStates` |
| `form.RadioGroup(name)` | radio group | `Select(exportValue)`, `Clear()`, `SelectedValue`, `Options` |
| `form.Choice(name)` | combo or list box | `Select(params values)`, `Clear()`, `Options`, `SelectedValues`, `IsMultiSelect`, `IsEditable` |
| `form.PushButton(name)` | push button | `SetCaption(text)`, `Caption` |
| `form.Signature(name)` | signature field | `IsSigned` (it can be inspected, never filled) |

Every field also has `FullName`, `PartialName`, `Kind`, `Value`, `ToolTip`, `WidgetCount`, `IsReadOnly`,
`IsRequired` and `IsNoExport`. `form.Fields` lists the terminal fields in document order, and
`form.TryGetField(name, out var field)` looks one up without throwing. `form.IsSigned`, `form.IsEncrypted` and
`form.IsXfaForm` describe the document. `IsSigned` is true for a signed signature field (also one that
`/AcroForm /Fields` does not reach, or one of an XFA-only form) and for a certification signature (`/Perms /DocMDP`).

How values are written:

- **Text.** `/V` is a PDF text string: PDFDocEncoding when every character has a code there, otherwise UTF-16BE.
  A single-line field gets each line break replaced by a space. A value longer than `/MaxLen` is stored whole and
  reported as `ValueExceedsMaxLen`. A comb needs a `/MaxLen` and a single-line field; otherwise it is drawn as plain
  text (`CombIgnored`). A password field gets a masked appearance. A text containing an unpaired UTF-16 surrogate is
  not text, so `SetValue`, `Select` and `SetCaption` throw `ArgumentException` for it.
- **Check box.** `Check()` uses each widget's own on-state (`/Yes` when it has no appearance). `SetExportValue` takes
  one of `OnStates`; an unknown state throws and the message lists the valid ones. A `/V` that is no state name, such
  as an empty string, reads as unchecked.
- **Radio group.** You select by export value. When the group has `/Opt`, the buttons' states are indices into it and
  `Select` maps your export value to them. `NoToggleToOff` (`Clear()` throws) and `RadiosInUnison` are respected.
- **Choice.** A value is matched against the export values first and the display texts second, always in that
  order. `/V` gets the export value, and a multi-select field also gets `/I`, numbered in the raw `/Opt` array (an
  `/Opt` entry that cannot be read is not shown, but it keeps its number). A value that is not an option throws,
  unless the field is an editable combo box.
- **Push button.** Only the caption (`/MK /CA`) is set; image buttons are left as they are.
- **Read-only fields** can be filled from code, and stay read-only.
- **Rich text.** Setting a plain value removes `/RV`, also when the field only inherits it from an ancestor
  (`RichTextRemoved`).
- **Styles.** `SetValue(text, s => s.FontSize(9).FontColor(Color.FromHex(0x1E5AA8)).FontFamily("Noto Sans"))` applies
  to the appearance generated for that call.

Appearances are generated at save for every field you changed. A check box or radio button that already has an
on/off pair keeps its own look and only has its state switched; a missing appearance is generated from `/MK /CA` (a
ZapfDingbats character, the check mark by default). Combo boxes draw the selected display text, list boxes the visible
rows from `/TI` with the selection highlighted, and `/MK` and `/BS` (background, border colour, solid, dashed,
beveled, inset and underline borders) are drawn. An existing `/NeedAppearances true` is left as it is unless you set
`ClearNeedAppearances`; Charta never sets it.

## Save modes and the protection rules

`PdfFormSaveOptions.Mode`:

| Mode | What it writes |
|---|---|
| `Auto` (default) | An incremental update when the document is protected, otherwise a full rewrite. |
| `Incremental` | The original bytes followed by the changes (ISO 32000-2 §7.5.6). Existing signatures stay byte-valid. |
| `FullRewrite` | A new file with the whole document: smaller, and it drops garbage. |

A document is **protected** when it has a signed signature field, usage rights (`/Perms /UR3`, or the legacy `/UR`),
a certification (`/Perms /DocMDP`), or `/SigFlags` with AppendOnly. A form whose field tree could not be read in full
(a broken entry, a cycle, a subtree past the depth or name limits, reported as `ObjectSkipped`) may hide a signature,
so it is treated as protected too; a skip that only affects one field's own name or type does not count. `Auto` never
picks a path that invalidates a signature, a certification or usage rights when a path that keeps them exists (except
malformed files whose catalog is not an indirect object, see below); a save that does invalidate one always says so
with an error diagnostic.

On an incremental save of a protected file Charta changes only the filled fields' values (`/V`, `/I`, `/AS`, and the
removal of `/RV`), their widgets and the new appearance streams. It leaves `/AcroForm` alone: the XFA data is kept
(`XfaStale`), `/DR` and `/NeedAppearances` are not touched (`ClearNeedAppearances` is ignored with
`NeedAppearancesKept`), and no field's `/DA` changes. A fallback font therefore lives only in the appearance's own
resources (`FallbackNotEditable`). Before anything is written, the objects the update will write are checked against
what protects the document:

- A certification with `/P 1` (no changes permitted), or a PDF 2.0 `/Lock /P 1`, makes any fill a
  `ChangeNotPermittedBySignature`. `/P 2` and `/P 3` permit form filling. A DocMDP entry in a signature's own
  `/Reference` counts too, also when `/Perms` has no `/DocMDP`.
- A field covered by a FieldMDP lock (the `/Lock` of a signature field, or a `/Reference` entry) that you fill is a
  `ChangeNotPermittedBySignature` too.
- Usage rights whose form rights (`/TransformParams /Form`) do not include `/FillIn` make any fill a
  `ChangeNotPermittedBySignature` ("usage rights do not permit form fill-in").
- Any object other than the filled fields and their widgets and appearances is reported the same way.

Without strict mode the incremental output is still written, and the diagnostic warns that Acrobat will flag it.
Charta does not validate signatures or revisions; use an external PDF signature validator for that.

A `FullRewrite` of a protected file (or flattening, which always rewrites) invalidates its signatures:
`SignatureInvalidated` is reported once per signature, and `/Perms /UR3` or `/UR` is removed from the output
(`UsageRightsRemoved`), so that Acrobat does not announce usage rights that no longer validate. Strict mode throws
instead of writing.

Things to know:

- After a full rewrite of a protected file, reopen the output before further incremental saves. The full rewrite
  leaves its edits in your session (fonts added to `/DR`, a switched `/DA`), which an incremental update of a
  protected file must not write, so a later incremental save of the same session reports unexpected changes, and the
  message says so ("earlier full-rewrite save in this session changed shared form resources").
- A file whose cross-reference had to be rebuilt while reading (`FileRepaired`), and a file whose `/Root` and
  `/AcroForm` are both direct dictionaries in the trailer, cannot take an incremental update. `Auto` rewrites such a
  protected file and says so (`IncrementalNotPossible`); an explicit `Incremental` throws `InvalidOperationException`
  before anything is written.
- An encrypted file keeps its security handler and keys: incremental objects are encrypted with the same algorithm,
  and a full rewrite encrypts again with the same algorithm and revision. With only the user password, filling needs
  the permission to fill in forms (or to modify annotations); otherwise `Open` throws `PdfFormPasswordException`, and
  the owner password is required.

## Flattening

`PdfFormSaveOptions.Flatten` draws the fields' appearances into the page content and removes the widgets and fields,
so the values can no longer be edited:

```csharp
form.Save("receipt.pdf", new PdfFormSaveOptions { Flatten = FlattenScope.All });
form.Save("receipt.pdf", new PdfFormSaveOptions { Flatten = FlattenScope.Fields("applicant.name", "plan") });
```

- `FlattenScope.Fields` takes fully qualified names and matches each one as a whole, so a dot inside a field's own
  name is never read as a separator. A name selects that field and its descendants, except the signature fields among
  the descendants: a signature field is flattened only by its own name or by `All`. When you save, an empty list, a
  null name, or a name that selects no field to flatten (no field has it, or all its descendants are signature
  fields) throws `ArgumentException`.
- The appearance is the widget's normal appearance (for a check box, the one its `/AS` selects), placed on its
  rectangle as ISO 32000-2 §12.5.5 describes, including pages with `/Rotate` and widgets with `/MK /R`. An
  appearance that another producer wrote and that relies on the form's `/DR` for a font gets that font merged into
  its own resources, because page content cannot fall back on `/DR` and `/DR` may leave with `/AcroForm`.
- A hidden widget (annotation flag Hidden or NoView) is removed without being drawn. A widget without the Print flag is
  still drawn: it was visible on screen.
- Unflattened fields stay fillable. When no field is left, `/AcroForm` is removed, and the XFA data goes with it:
  you get `XfaRemoved`, also when you asked for `KeepXfa`.
- Signature fields are flattened only by `All` or when named. A signed one loses its signature, and the save reports
  `SignatureInvalidated` once per signature, never twice for the same one (the full rewrite that flattening forces and
  the flattened field itself are one report).
- Flattening forces a full rewrite. With `SaveMode.Incremental` it throws `ArgumentException`.
- The fields stay in your `PdfForm`: flattening changes the output, not the session.

## Fonts and fallback

A text field's own font (`/DA` through `/DR`) is used when it can draw every character of the value: the standard
Helvetica is drawn with the built-in Adobe metrics and WinAnsi, and a complete embedded TrueType font by its `cmap`.
That is not always enough. WinAnsi lacks ğ, ş, ı, İ, Ğ and Ş, so most Turkish values take the fallback path.

When the field's font cannot draw the value, the first family of the fallback list that has every character does.
The default list is the core's default families (`Segoe UI`, `Arial`, `Helvetica Neue`, `Helvetica`, `DejaVu Sans`,
`Liberation Sans`), followed by `Noto Sans`. Families resolve the way they do in Charta itself: fonts you registered
explicitly first, then the operating system's. For reproducible output on servers and in containers, register the
fonts you rely on:

```csharp
using Charta;
using Charta.PDFFiller;

FontManager.RegisterFontFile("fonts/NotoSans-Regular.ttf");

form.Save("out.pdf", new PdfFormSaveOptions { FallbackFonts = ["Noto Sans"] });
```

- A fallback font is embedded in full and added to `/DR`, and the field's `/DA` is switched to it, so that typing in
  Acrobat later finds the glyphs (`FontSubstituted`). On a protected file `/DR` and `/DA` are not touched, and the
  font only lives in the appearance (`FallbackNotEditable`). In flattened output it is embedded as a subset.
- A font whose licence (OS/2 `fsType`) forbids embedding, or allows only preview and print where the output must stay
  editable, is skipped (`FontEmbeddingRestricted`).
- A character that no font has is never dropped silently: it is drawn as `.notdef` and reported as `MissingGlyph`,
  an error, which strict mode turns into an exception.
- A style can name a family for one value: `SetValue(text, s => s.FontFamily("Noto Sans"))`.

## XFA

A hybrid form (an AcroForm layer plus `/XFA`) is filled through its AcroForm layer. An XFA-aware viewer such as
Acrobat would show the old XFA data instead of your values, so by default Charta removes `/XFA` from the saved file
(`XfaRemoved`). `KeepXfa = true` keeps it, and the result then warns that it is stale (`XfaStale`). The same happens
on an incremental save of a protected file, where removing it would be a change the signature may not allow. The XFA
datasets are not synchronised with the filled values.

A form that exists only as XFA (it has no AcroForm fields) opens with an empty field list and
`XfaOnlyFormUnsupported`. `form.IsXfaForm` describes the document you opened, not a particular saved file.

## PDF/A and PDF/UA

When the input declares PDF/A (`pdfaid` in its XMP metadata), no standard font is used unembedded: every font of the
new appearances is embedded, which avoids the most common violation, and the marks of check boxes and radio buttons
are drawn as paths. Saving a PDF/A or PDF/UA input reports `ConformanceNotGuaranteed`, because the output is not
checked against the standard. Flattening a tagged document removes the flattened widgets' references from the
structure tree, so none dangles; the drawn content is not tagged again. Treat conformance as a property to validate
with your own checker (veraPDF, for example), not as something the package promises.

## Diagnostics

Each `FormDiagnostic` has a `Code`, a `Severity`, an optional `FieldName` (null for the document) and a `Message`.
At most 1,000 diagnostics are reported per open and per save; the rest are summarised in one final `ObjectSkipped`
warning ("N further diagnostics suppressed"). Errors are kept in preference to the other severities.

| Code | Severity | Meaning |
|---|---|---|
| `FileRepaired` | Warning | The input file was damaged and the reader repaired it (a rebuilt cross-reference, a corrected offset). |
| `ObjectSkipped` | Warning | An unreadable object was skipped, a field name was repeated (lookup finds the first one), or diagnostics were suppressed. |
| `ValueExceedsMaxLen` | Warning | A value was longer than the field's `/MaxLen`; it was stored whole. |
| `CombIgnored` | Warning | A comb field could not be laid out as a comb (for example it has no `/MaxLen`). |
| `RichTextRemoved` | Warning | The rich text value (`/RV`) was removed because the plain value changed. |
| `MissingGlyph` | Error | No available font has a glyph for a character of the value; it is drawn as `.notdef`. |
| `FontSubstituted` | Info | A fallback font was used for characters the field's own font lacks. |
| `FontEmbeddingRestricted` | Warning | A fallback font's embedding permissions restrict its use in the document. |
| `FallbackNotEditable` | Warning | The fallback font is embedded in the appearance only, so a viewer cannot edit the field with it. |
| `AppearanceOverflow` | Warning | The text does not fit the widget even at the smallest font size (4 pt); it is clipped. |
| `AppearanceSkipped` | Info | No appearance was generated for a widget (for example its rectangle has zero size). |
| `SignatureInvalidated` | Error | Saving changed a signed document (a full rewrite, or flattening), which invalidates the signature or certification; also when a damaged field tree kept the signature detection from being complete. |
| `UsageRightsRemoved` | Error | Usage rights (`/Perms /UR3`, or `/UR`) were removed because the change invalidates them. |
| `ChangeNotPermittedBySignature` | Error | A certification (DocMDP `/P 1`), a signature's `/Lock /P 1`, a FieldMDP lock or usage rights without fill-in do not permit the requested change, or the update would change something a fill does not touch. |
| `XfaRemoved` | Warning | The XFA data was removed from the saved file. |
| `XfaStale` | Warning | The XFA data was kept, but it no longer matches the filled values. |
| `XfaOnlyFormUnsupported` | Error | The form exists only as XFA, which is not supported. |
| `ConformanceNotGuaranteed` | Warning | The result might not conform to the PDF/A or PDF/UA profile of the input. |
| `IncrementalNotPossible` | Warning | `Auto` needed an incremental save for a protected file, but the file cannot take one; a full rewrite was used. |
| `NeedAppearancesKept` | Info | `/NeedAppearances` was kept although `ClearNeedAppearances` asked to remove it: the document is protected. |

## Strict mode

`new PdfFormOpenOptions { Strict = true }` and `new PdfFormSaveOptions { Strict = true }` turn the first
error-severity diagnostic into a `PdfFormException`. At save the exception is thrown before anything is written to
your path or stream, so a strict save of a signed form with `FullRewrite` produces no file. The edits the appearance
pass already made to your session (new appearances, a switched `/DA`, fonts added to `/DR`) stay. A wrong password
throws `PdfFormPasswordException` (a `PdfFormException`) whatever the mode.

```csharp
try
{
    form.Save("out.pdf", new PdfFormSaveOptions { Strict = true });
}
catch (PdfFormException e)
{
    Console.Error.WriteLine(e.Message);   // the first error diagnostic
}
```

## Limitations

- **No JavaScript.** Calculation, format, keystroke and validation scripts are not run, so calculated fields are not
  recalculated and formatted values are not reformatted. Set the final text yourself.
- **No dynamic XFA rendering.** XFA-only forms are not supported (see above), and the XFA datasets are not updated.
- **Rich text is dropped.** Setting a plain value removes `/RV`; Charta does not generate rich text appearances.
- **Push button images** are left as they are; only the caption is set.
- **The Acrobat acceptance of usage-rights files is not verified.** A form with usage rights (`/Perms /UR3`) that is
  filled with an incremental update keeps its original bytes and signatures, and the tests check that the original
  signature still verifies cryptographically. Whether Adobe Acrobat or Reader accepts the appended revision without
  a warning has not been verified in Acrobat. Where Acrobat's behaviour matters, check your own files.
- **Conformance is not guaranteed.** PDF/A and PDF/UA input is handled with the safeguards above and reported, never
  certified.
- **Flattening** does not honour the NoRotate and NoZoom flags: the drawing is page content and turns and scales with
  the page.
- **Signing** is out of scope. Use the [`Charta.Signing`](https://www.nuget.org/packages/Charta.Signing) add-on for
  that.

## License

[MIT](https://github.com/utkuceleby/Charta/blob/main/LICENSE). The data tables built into the library are covered by
the notices in `THIRD-PARTY-NOTICES.md`, which ships in the package.
