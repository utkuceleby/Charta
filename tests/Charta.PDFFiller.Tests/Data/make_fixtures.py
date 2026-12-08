"""Generates the RC4-128 fixtures of the filler tests whose /P restricts form filling.

Requires pypdf 6.x. Run from anywhere:
    python tests/Charta.PDFFiller.Tests/Data/make_fixtures.py
Each file is the core golden hello-classic.pdf encrypted with user password "user" and owner password "owner";
only /P differs (ISO 32000-2 Table 22, bits are 1-based):
  enc-rc4-128-nofill.pdf   print only (bit 3): neither bit 6 (modify annotations) nor bit 9 (fill in forms)
  enc-rc4-128-annots.pdf   print + bit 6
  enc-rc4-128-fillin.pdf   print + bit 9
pypdf picks fresh random IDs, so re-running gives different (equally valid) bytes.
"""
from pathlib import Path

from pypdf import PdfReader, PdfWriter
from pypdf.constants import UserAccessPermissions as P

HERE = Path(__file__).resolve().parent
GOLDEN = HERE.parent.parent / "Charta.Tests" / "Golden" / "hello-classic.pdf"

FIXTURES = [
    ("enc-rc4-128-nofill.pdf", P.PRINT),
    ("enc-rc4-128-annots.pdf", P.PRINT | P.ADD_OR_MODIFY),
    ("enc-rc4-128-fillin.pdf", P.PRINT | P.FILL_FORM_FIELDS),
]


def main() -> None:
    for name, flags in FIXTURES:
        writer = PdfWriter(clone_from=PdfReader(GOLDEN))
        writer.encrypt(user_password="user", owner_password="owner", algorithm="RC4-128", permissions_flag=flags)
        out = HERE / name
        with open(out, "wb") as f:
            writer.write(f)
        enc = PdfReader(out).trailer["/Encrypt"].get_object()
        print(f"{name}: /P {enc['/P']} (0x{enc['/P'] & 0xFFFFFFFF:08x}) /R {enc['/R']}")


if __name__ == "__main__":
    main()
