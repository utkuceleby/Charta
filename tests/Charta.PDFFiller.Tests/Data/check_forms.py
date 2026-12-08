"""Independent read-back of filled forms (field values, appearances and flattening probes).

Requires pypdf 6.x and pypdfium2 5.x. Usage:
    python check_forms.py <pdf> [--count] [--acroform] [--values] [--render page:x0,y0,x1,y1:out.png]
                          [--render-page page:out.png] [--probe page:x0,y0,x1,y1:margin] ...

  --count    prints "count <n>": the number of fields pypdf finds.
  --acroform prints "acroform yes" or "acroform no": whether pypdf finds /AcroForm in the catalog.
  --values   prints one line per field, "value <full name>=<value>", as pypdf reads /V (a name value is printed
             without its slash; a list as its items joined by "|"). Names and values are printed with Python's
             unicode_escape codec so a test can compare them byte for byte whatever the console encoding.
  --render   renders page <page> (0-based) at 4x with pypdfium2, crops the PDF-space rectangle x0,y0,x1,y1 (points,
             origin at the bottom left of the crop box, in the page's unrotated space; a page with /Rotate is
             rendered turned and the rectangle is mapped onto the turned image), saves it as a PNG and prints
             "ink <fraction>": the share of pixels darker than mid-grey (luminance < 128). Repeatable.
  --render-page
             renders page <page> (0-based) at 4x, as --render does, and saves the whole page as a PNG. Repeatable.
  --probe    renders page <page> at 4x and prints "inside <fraction>", the share of dark pixels in the rectangle
             x0,y0,x1,y1 (points, mapped as for --render), and "outside <count>", the number of dark pixels on the rest
             of the page beyond the rectangle grown by <margin> points on every side (the outside ring: anything drawn
             there missed the rectangle by more than the margin). Repeatable.

pdfium draws widgets only through its form environment, so forms are initialised. It then draws each widget's own
normal appearance stream (/AP /N), the one the filler generates; it regenerates an appearance from /V only when the
widget has none or /NeedAppearances is true (checked: a file whose /V was changed after the fill still renders the
generated appearance).
"""
import argparse
import sys

import pypdfium2 as pdfium
from pypdf import PdfReader

SCALE = 4


def esc(text: str) -> str:
    return text.encode("unicode_escape").decode("ascii")


def field_value(value) -> str:
    if value is None:
        return ""
    if isinstance(value, list):
        return "|".join(field_value(v) for v in value)
    text = str(value)
    return text[1:] if text.startswith("/") else text


def image_box(page, x0: float, y0: float, x1: float, y1: float, size) -> tuple:
    """The PDF-space rectangle (unrotated page space, points) as a pixel box of the page rendered at SCALE, clamped."""
    left, bottom, right, top = page.get_cropbox()
    # The rectangle in the crop box's own space (origin at its bottom left, y up), then onto the rendered image:
    # a page with /Rotate is drawn turned clockwise, so the image axes follow (u, v) as below.
    width, height = right - left, top - bottom
    u0, u1 = min(x0, x1) - left, max(x0, x1) - left
    v0, v1 = min(y0, y1) - bottom, max(y0, y1) - bottom
    rotation = page.get_rotation() % 360
    if rotation == 90:
        box = (v0, u0, v1, u1)
    elif rotation == 180:
        box = (width - u1, v0, width - u0, v1)
    elif rotation == 270:
        box = (height - v1, width - u1, height - v0, width - u0)
    else:
        box = (u0, height - v1, u1, height - v0)
    image_width, image_height = size
    a, b, c, d = (round(v * SCALE) for v in box)
    a, b = min(max(0, a), image_width), min(max(0, b), image_height)
    return (a, b, min(max(a, c), image_width), min(max(b, d), image_height))


def dark_pixels(image) -> int:
    return sum(image.histogram()[:128]) if image.width > 0 and image.height > 0 else 0


def render_page(pdf, index: int):
    page = pdf[index]
    return page, page.render(scale=SCALE, may_draw_forms=True).to_pil().convert("L")


def render(path: str, spec: str) -> None:
    page_part, rect_part, out = spec.split(":", 2)
    x0, y0, x1, y1 = (float(v) for v in rect_part.split(","))
    pdf = pdfium.PdfDocument(path)
    try:
        pdf.init_forms()
        page, image = render_page(pdf, int(page_part))
        crop = image.crop(image_box(page, x0, y0, x1, y1, image.size))
        crop.save(out)
        histogram = crop.histogram()
        total = sum(histogram)
        print(f"ink {sum(histogram[:128]) / max(1, total):.4f}")
    finally:
        pdf.close()


def render_whole_page(path: str, spec: str) -> None:
    page_part, out = spec.split(":", 1)
    pdf = pdfium.PdfDocument(path)
    try:
        pdf.init_forms()
        _, image = render_page(pdf, int(page_part))
        image.save(out)
        print(f"rendered {esc(out)}")
    finally:
        pdf.close()


def probe(path: str, spec: str) -> None:
    page_part, rect_part, margin_part = spec.split(":")
    x0, y0, x1, y1 = (float(v) for v in rect_part.split(","))
    margin = float(margin_part)
    pdf = pdfium.PdfDocument(path)
    try:
        pdf.init_forms()
        page, image = render_page(pdf, int(page_part))
        inside = image.crop(image_box(page, x0, y0, x1, y1, image.size))
        area = max(1, inside.width * inside.height)
        grown = image_box(page, min(x0, x1) - margin, min(y0, y1) - margin, max(x0, x1) + margin, max(y0, y1) + margin, image.size)
        outside = dark_pixels(image) - dark_pixels(image.crop(grown))
        print(f"inside {dark_pixels(inside) / area:.4f}")
        print(f"outside {outside}")
    finally:
        pdf.close()


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("pdf")
    parser.add_argument("--count", action="store_true")
    parser.add_argument("--acroform", action="store_true")
    parser.add_argument("--values", action="store_true")
    parser.add_argument("--render", action="append", default=[])
    parser.add_argument("--render-page", action="append", default=[])
    parser.add_argument("--probe", action="append", default=[])
    args = parser.parse_args()

    if args.acroform:
        reader = PdfReader(args.pdf)
        print("acroform yes" if "/AcroForm" in reader.trailer["/Root"] else "acroform no")

    if args.count or args.values:
        fields = PdfReader(args.pdf).get_fields() or {}
        if args.count:
            print(f"count {len(fields)}")
        if args.values:
            for name, field in fields.items():
                print(f"value {esc(name)}={esc(field_value(field.get('/V')))}")

    for spec in args.render:
        render(args.pdf, spec)
    for spec in args.render_page:
        render_whole_page(args.pdf, spec)
    for spec in args.probe:
        probe(args.pdf, spec)
    return 0


if __name__ == "__main__":
    sys.exit(main())
