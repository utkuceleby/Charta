# Charta.Html

HTML/CSS **subset** rendering for [Charta](https://www.nuget.org/packages/Charta) — turn a fragment of
HTML into a laid-out PDF. Parsing is done by [AngleSharp](https://anglesharp.io/); the CSS cascade and
the layout are Charta's own. There is no browser and no native code.

```csharp
using Charta;
using Charta.Html;

Document.Create(doc => doc.Page(page =>
{
    page.Margin(2, Unit.Centimeter);
    page.Content().Html("""
        <style>h1 { color: #003366 } .lead { color: #555 }</style>
        <h1>Hello</h1>
        <p class="lead">A <b>bold</b> word, an <i>italic</i> one, and a
        <a href="https://example.com">link</a>.</p>
        <ul><li>first</li><li>second</li></ul>
        """);
})).GeneratePdf("page.pdf");
```

## What it maps

| Area | Supported |
|---|---|
| **Block flow** | `h1`–`h6`, `p`, `div`, `section`/`article`/`header`/`footer`/`main`/`nav`/`figure`, `blockquote`, `pre`, `hr` |
| **Inline** | `b`/`strong`, `i`/`em`, `u`, `s`/`del`, `span`, `a`, `sub`, `sup`, `small`, `code`, `br` |
| **Lists** | `ul`, `ol`, `li` with disc/circle/square/decimal markers |
| **Tables** | `table`, `thead`, `tbody`, `tr`, `th`, `td`, including `colspan`/`rowspan` |
| **Images** | `img` from `data:` URIs, files under `BasePath`, or a `ResourceResolver` (block-level) |
| **Flexbox** | `display: flex` with `flex-direction`, `flex`/`flex-grow`, `gap`, and `justify-content` — mapped to a row or column |
| **Sizing** | absolute widths, and percentage widths when `HtmlRenderOptions.ContentWidth` is set (resolved against parent widths when nested) |
| **Selectors** | type, `.class`, `#id`, `*`, and comma groups — from `<style>` blocks and inline `style` |
| **Properties** | `display`, `color`, `background-color`, `font-size/family/weight/style`, `text-align`, `text-decoration`, `text-transform`, `white-space` (`pre`), `letter-spacing`, `line-height`, `vertical-align`, `width` (incl. `%`), `margin`, `padding`, `border`, `list-style-type`, and the flex properties above |

## Images

`<img src>` accepts PNG and JPEG. `data:` URIs always work. Other sources are read from disk only
under `HtmlRenderOptions.BasePath`: a relative path such as `img/logo.png` or `./img/logo.png` is
resolved under that directory, and paths that leave it (absolute, rooted, UNC, device, `file:` or
`..` escapes) are not read, nor are files over 50 MB. Without `BasePath` no file is read. This keeps
markup from untrusted sources from pulling arbitrary files into the PDF.

- A `src` that starts with `\` or `/`, or contains `:`, is refused on every OS.
- Symbolic links, junctions and other reparse points below `BasePath` are refused. That includes
  OneDrive files-on-demand placeholders and deduplicated files; serve those through a
  `ResourceResolver`.
- On Windows the check ignores letter case; folders with per-directory case sensitivity are not
  distinguished.

```csharp
page.Content().Html(markup, new HtmlRenderOptions { BasePath = "templates/invoice" });
```

To load images from somewhere else (embedded resources, a cache, a web client you control), set
`ResourceResolver`. Every non-`data:` `src` is passed to it verbatim, and Charta reads no files.
It is called once per `<img>` each time the document is generated, without caching:

```csharp
page.Content().Html(markup, new HtmlRenderOptions
{
    ResourceResolver = src => src == "logo" ? File.ReadAllBytes("assets/logo.png") : null,
});
```

Return `null` when the source is unknown. Results over 50 MB are not used. An exception thrown by
the resolver is not caught: it propagates out of `GeneratePdf`.

An image that is not found or not allowed is reported through `OnUnsupported` as
`could not load <img src="…">`; bytes that are not a PNG or JPEG are reported as
`could not decode <img src="…">`. In both cases the image is skipped and generation continues.

## Links

A block-level `<a href>` becomes a clickable link when its target is an absolute URI with an
allowed scheme: `http`, `https` and `mailto` by default, matched without regard to case. Set
`HtmlRenderOptions.AllowedLinkSchemes` to replace that list:

```csharp
page.Content().Html(markup, new HtmlRenderOptions { AllowedLinkSchemes = ["https", "ftp"] });
```

Any other target (`javascript:`, `file:`, a UNC path, or a relative path such as `page.html`) is
not linked: the content is drawn as plain text and reported through `OnUnsupported` as
`link target "…" is not allowed; rendered as plain text`. Fragment links (`#top`) are drawn as
plain text without a report.

## Limits

Nesting deeper than 256 levels, more than 1000 columns and more than 65534 rows are capped and reported
through `OnUnsupported`. A `colspan` over 1000 and a `rowspan` over 65534 are clamped without a report.

## What it does not

No combinators (`>`, `+`, descendant), pseudo-classes, most at-rules (`@media`, `@font-face`,
`@page`), grid, floats, positioning, flex cross-axis alignment (`align-items`), or the `font`
shorthand. Grid and `@page` are reported with guidance (use flexbox/tables; set the page via
`page.Size`/`page.Margin`). **These never throw** — each distinct
unsupported feature is reported once through `HtmlRenderOptions.OnUnsupported` and skipped:

```csharp
page.Content().Html(markup, new HtmlRenderOptions
{
    BaseFontFamily = "Arial",
    OnUnsupported = message => Console.WriteLine(message),
});
```

Register the fonts you use with `FontManager.RegisterFont` for deterministic, server-side output.

MIT licensed, forever.
