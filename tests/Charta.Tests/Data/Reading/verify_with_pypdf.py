"""Cross-checks a PDF written by FullRewriteWriter or IncrementalUpdateWriter with pypdf (an independent reader).

Usage: python verify_with_pypdf.py <pdf> [password] [--dump-obj N]
Prints the page count, whether the file is encrypted, the AcroForm field count and the number of warnings pypdf
logged (a repaired cross-reference shows up there). With --dump-obj N it also prints indirect object N as pypdf
resolves it (decrypted), so a value changed by an incremental update can be checked.
Exits non-zero on any pypdf error (including a page whose content stream cannot be decoded).
"""
import argparse
import logging
import sys

from pypdf import PdfReader


class _Collect(logging.Handler):
    def __init__(self) -> None:
        super().__init__(logging.WARNING)
        self.messages: list[str] = []

    def emit(self, record: logging.LogRecord) -> None:
        self.messages.append(record.getMessage())


def main() -> int:
    parser = argparse.ArgumentParser(add_help=True)
    parser.add_argument("pdf")
    parser.add_argument("password", nargs="?", default="")
    parser.add_argument("--dump-obj", type=int, default=None, metavar="N")
    args = parser.parse_args()

    collect = _Collect()
    logging.getLogger("pypdf").addHandler(collect)
    try:
        reader = PdfReader(args.pdf)
        encrypted = reader.is_encrypted
        if encrypted and reader.decrypt(args.password) == 0:
            print("error: password rejected", file=sys.stderr)
            return 1
        pages = len(reader.pages)
        for page in reader.pages:
            page.get_contents()
            page.extract_text()
        fields = reader.get_fields()
        print(f"pages={pages} encrypted={encrypted} fields={len(fields) if fields else 0} warnings={len(collect.messages)}")
        for message in collect.messages:
            print(f"warning: {message}")
        if args.dump_obj is not None:
            obj = reader.get_object(args.dump_obj)
            print(f"obj {args.dump_obj}: {obj!r}")
        return 0
    except Exception as e:  # noqa: BLE001 - any pypdf failure is a verification failure
        print(f"error: {type(e).__name__}: {e}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
