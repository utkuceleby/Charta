"""Generates the reportlab AcroForm fixtures of the filler tests.

Requires reportlab 5.1.x and pypdf 6.x. Run from anywhere:
    python tests/Charta.PDFFiller.Tests/Data/make_forms.py

reportlab is an independent producer: its forms use the Acrobat /Helv resource name, a /DR with Helvetica and
ZapfDingbats, and its own appearance streams. Outputs (US Letter, one page each):

  rl-text.pdf      text fields
                     name       single-line, /DA /Helv 12 Tf
                     notes      multiline (Ff bit 13)
                     code       comb with /MaxLen 6 (Ff bit 25)
                     amount     single-line, right-aligned (/Q 2, post-processed)
                     auto       single-line, auto-size (/DA font size 0, post-processed)
                     rotated    single-line with /MK /R 90 (post-processed)
  rl-checkbox.pdf  check boxes "agree" (unchecked) and "subscribe" (checked)
  rl-radio.pdf     radio group "color" with buttons red, green, blue (none selected)
  rl-choice.pdf    combo box "city" and list box "langs"

reportlab cannot write /Q, a zero /DA size or /MK /R, so those entries are added afterwards with pypdf (the
"post-processed" fields above). The rotated widget keeps reportlab's own (unrotated) appearance; the filler replaces
it. Output is deterministic: reportlab runs with invariant=1 and pypdf writes no time-based entries.
"""
from pathlib import Path

from pypdf import PdfReader, PdfWriter
from pypdf.generic import ArrayObject, DictionaryObject, NameObject, NumberObject, TextStringObject
from reportlab.lib.colors import black, white
from reportlab.lib.pagesizes import letter
from reportlab.pdfgen import canvas

HERE = Path(__file__).resolve().parent


def new_canvas(path: Path) -> canvas.Canvas:
    c = canvas.Canvas(str(path), pagesize=letter, invariant=1)
    c.setFont("Helvetica", 10)
    return c


def text_fields(path: Path) -> None:
    c = new_canvas(path)
    form = c.acroForm
    common = dict(fontName="Helvetica", fontSize=12, borderColor=black, fillColor=white, textColor=black,
                  borderWidth=1, forceBorder=True, maxlen=None)
    c.drawString(72, 700, "name")
    form.textfield(name="name", x=150, y=690, width=300, height=24, **common)
    c.drawString(72, 640, "notes")
    form.textfield(name="notes", x=150, y=580, width=300, height=72, fieldFlags="multiline", **common)
    c.drawString(72, 540, "code")
    form.textfield(name="code", x=150, y=530, width=180, height=24, fieldFlags="comb",
                   **{**common, "maxlen": 6})
    c.drawString(72, 490, "amount")
    form.textfield(name="amount", x=150, y=480, width=200, height=24, **common)
    c.drawString(72, 440, "auto")
    form.textfield(name="auto", x=150, y=430, width=200, height=30, **common)
    c.drawString(72, 390, "rotated")
    form.textfield(name="rotated", x=150, y=200, width=30, height=200, **common)
    c.showPage()
    c.save()

    # Entries reportlab cannot write.
    reader = PdfReader(path)
    writer = PdfWriter(clone_from=reader)
    for annot in writer.pages[0]["/Annots"]:
        widget = annot.get_object()
        name = widget.get("/T")
        if name == "amount":
            widget[NameObject("/Q")] = NumberObject(2)
        elif name == "auto":
            widget[NameObject("/DA")] = TextStringObject("/Helv 0 Tf 0 g")
        elif name == "rotated":
            mk = widget.get("/MK")
            mk = mk.get_object() if mk is not None else DictionaryObject()
            mk[NameObject("/R")] = NumberObject(90)
            widget[NameObject("/MK")] = mk
    with open(path, "wb") as f:
        writer.write(f)


def checkbox_fields(path: Path) -> None:
    c = new_canvas(path)
    form = c.acroForm
    c.drawString(72, 700, "agree")
    form.checkbox(name="agree", x=150, y=692, size=18, checked=False, buttonStyle="check",
                  borderColor=black, fillColor=white, textColor=black, forceBorder=True)
    c.drawString(72, 650, "subscribe")
    form.checkbox(name="subscribe", x=150, y=642, size=18, checked=True, buttonStyle="cross",
                  borderColor=black, fillColor=white, textColor=black, forceBorder=True)
    c.showPage()
    c.save()


def radio_fields(path: Path) -> None:
    c = new_canvas(path)
    form = c.acroForm
    for i, value in enumerate(["red", "green", "blue"]):
        y = 700 - i * 40
        c.drawString(72, y + 4, value)
        form.radio(name="color", value=value, selected=False, x=150, y=y, size=18, buttonStyle="circle",
                   borderColor=black, fillColor=white, textColor=black, forceBorder=True)
    c.showPage()
    c.save()


def choice_fields(path: Path) -> None:
    c = new_canvas(path)
    form = c.acroForm
    common = dict(fontName="Helvetica", fontSize=12, borderColor=black, fillColor=white, textColor=black,
                  borderWidth=1, forceBorder=True)
    c.drawString(72, 700, "city")
    form.choice(name="city", value="Ankara", options=["Ankara", "Izmir", "Istanbul"], x=150, y=690,
                width=200, height=24, **common)
    c.drawString(72, 640, "langs")
    form.listbox(name="langs", value="en", options=[("English", "en"), ("Turkish", "tr"), ("German", "de")],
                 x=150, y=570, width=200, height=80, fieldFlags="multiSelect", **common)
    c.showPage()
    c.save()


def main() -> None:
    outputs = {
        "rl-text.pdf": text_fields,
        "rl-checkbox.pdf": checkbox_fields,
        "rl-radio.pdf": radio_fields,
        "rl-choice.pdf": choice_fields,
    }
    for name, build in outputs.items():
        build(HERE / name)
        fields = PdfReader(HERE / name).get_fields() or {}
        print(f"{name}: {len(fields)} fields: {', '.join(sorted(fields))}")


if __name__ == "__main__":
    main()
