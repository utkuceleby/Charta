"""Generates the encrypted reader fixtures from the unencrypted golden hello-classic.pdf.

Requires pypdf 6.x with the `cryptography` package (for AES). Run from anywhere:
    python tests/Charta.Tests/Data/Reading/make_fixtures.py
Prints /V and /R of each written file so the security revision can be checked.
pypdf picks fresh random IDs / salts, so re-running produces different (equally valid) bytes.
"""
from pathlib import Path

from pypdf import PdfReader, PdfWriter

HERE = Path(__file__).resolve().parent
GOLDEN = HERE.parent.parent / "Golden" / "hello-classic.pdf"

# (file name, pypdf algorithm, user password, owner password)
FIXTURES = [
    ("enc-rc4-40.pdf", "RC4-40", "user", "owner"),
    ("enc-rc4-128.pdf", "RC4-128", "user", "owner"),
    ("enc-aes-128.pdf", "AES-128", "user", "owner"),
    # pypdf: "AES-256" is revision 6, "AES-256-R5" is the deprecated revision 5.
    ("enc-aes-256-r6.pdf", "AES-256", "user", "owner"),
    ("enc-aes-256-r5.pdf", "AES-256-R5", "user", "owner"),
    ("enc-empty-user.pdf", "RC4-128", "", "owner"),
]


def main() -> None:
    written = 0
    for name, algorithm, user, owner in FIXTURES:
        writer = PdfWriter(clone_from=PdfReader(GOLDEN))
        writer.encrypt(user_password=user, owner_password=owner, algorithm=algorithm)
        out = HERE / name
        with open(out, "wb") as f:
            writer.write(f)
        enc = PdfReader(out).trailer["/Encrypt"].get_object()
        print(f"{name}: /V {enc['/V']} /R {enc['/R']} ({algorithm}, user={user!r}, owner={owner!r})")
        written += 1
    print(f"{written} files written")


if __name__ == "__main__":
    main()
