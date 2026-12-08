"""Generates form-200.pdf, the fixture of FormFillBenchmarks.

Requires reportlab 5.1.x. Run from anywhere:
    python benchmarks/Charta.Benchmarks/Data/make_form_200.py

200 single-line text fields (field000 .. field199, /DA /Helv 8 Tf, /Helv in /DR), laid out in 4 columns of 50 rows
on one US Letter page. reportlab is an independent producer, so the benchmark has no form-building code of its own.
Output is deterministic (invariant=1).
"""
from pathlib import Path

from reportlab.lib.colors import black, white
from reportlab.lib.pagesizes import letter
from reportlab.pdfgen import canvas

HERE = Path(__file__).resolve().parent
COUNT = 200
COLUMNS = 4
ROWS = COUNT // COLUMNS


def main() -> None:
    c = canvas.Canvas(str(HERE / "form-200.pdf"), pagesize=letter, invariant=1)
    form = c.acroForm
    width, height = 135, 12
    for i in range(COUNT):
        column, row = divmod(i, ROWS)
        form.textfield(name=f"field{i:03d}", x=24 + column * 146, y=750 - row * 14.5, width=width, height=height,
                       fontName="Helvetica", fontSize=8, borderColor=black, fillColor=white, textColor=black,
                       borderWidth=0.5, forceBorder=True, maxlen=None)
    c.showPage()
    c.save()


if __name__ == "__main__":
    main()
