# Adobe Core 14 AFM files

The 14 AFM files and `MustRead.html` in this folder are copied unmodified from Apache PDFBox:

| | |
|---|---|
| Repository | https://github.com/apache/pdfbox |
| Tag | `3.0.8` (commit `9286e47d89d6877005c9d2d0f2fd38793a62519a`) |
| Path | `pdfbox/src/main/resources/org/apache/pdfbox/resources/afm/` |
| Raw URL pattern | `https://raw.githubusercontent.com/apache/pdfbox/3.0.8/pdfbox/src/main/resources/org/apache/pdfbox/resources/afm/<Name>.afm` |
| Retrieved | 2026-12-08 |

Licence: Adobe's Core 14 AFM notice (see `NOTICE-Adobe-AFM.txt` and `MustRead.html`) — free use, copying and
distribution, provided the copyright notices are retained and the files travel with the notice.

`dotnet run --project tools/Charta.CodeGen` regenerates `src/Charta/Fonts/Standard14/Standard14Metrics.g.cs`
from these files.

## Symbol and ZapfDingbats Unicode tables

`symbol.txt` and `zdingbat.txt` (Adobe Symbol / ITC Zapf Dingbats encoding to Unicode, table version 1.0, 2011-07-12)
are copied unmodified from https://www.unicode.org/Public/MAPPINGS/VENDORS/ADOBE/ (retrieved 2026-12-08). Their own
header carries the Unicode, Inc. notice that permits use and redistribution as long as the notice stays attached.
The generator reads them for the Unicode side of the two fonts' built-in encodings.
