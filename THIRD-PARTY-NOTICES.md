# Third-party notices

Charta is MIT licensed (see [LICENSE](LICENSE)). The Charta and Charta.PDFFiller packages contain no third-party
code and have no third-party package dependencies (Charta.PDFFiller depends only on Charta); other add-ons of this
repository may have dependencies of their own, listed in their packages. The data below is built into the library,
as generated tables, and its notices are reproduced here as its terms require. This file ships inside the Charta and
Charta.PDFFiller packages.

## Adobe Core 14 AFM files

The widths, bounding boxes and vertical metrics of the 14 standard PDF fonts (Helvetica, Times, Courier, Symbol and
ZapfDingbats, with their bold and oblique variants) in `Standard14Metrics.g.cs` are derived from Adobe's Core 14 AFM
files (`tools/Charta.CodeGen/data/afm`), together with the file that accompanies them. Their notice, reproduced
verbatim from Adobe's `MustRead.html` ("Core 14 AFM Files - ReadMe", Adobe Systems Incorporated):

> This file and the 14 PostScript(R) AFM files it accompanies may be used, copied, and distributed for any purpose and without charge, with or without modification, provided that all copyright notices are retained; that the AFM files are not distributed without this file; that all modifications to this file or any of the AFM files are prominently noted in the modified file(s); and that this paragraph is not modified. Adobe Systems has no responsibility or obligation to support the use of the AFM files.

The AFM files retain their own copyright notices, for example "Copyright (c) 1985, 1987, 1989, 1990, 1997 Adobe
Systems Incorporated. All Rights Reserved." Helvetica and Times are trademarks of Linotype-Hell AG and/or its
subsidiaries. ITC Zapf Dingbats is a registered trademark of International Typeface Corporation.

## Unicode Character Database

The line-breaking, bidirectional, general-category, East Asian width and emoji tables in the generated sources under
`src/Charta/Text/Generated` are derived from the Unicode Character Database, version 16.0.0 (`LineBreak.txt`,
`EastAsianWidth.txt`, `DerivedGeneralCategory.txt`, `DerivedBidiClass.txt`, `BidiBrackets.txt`, `BidiMirroring.txt`
and `emoji-data.txt`), Copyright (c) 1991-2024 Unicode, Inc. Unicode and the Unicode Logo are registered trademarks of
Unicode, Inc. in the U.S. and other countries. The data is distributed under the Unicode License v3
(https://www.unicode.org/license.txt):

```text
UNICODE LICENSE V3

COPYRIGHT AND PERMISSION NOTICE

Copyright (c) 1991-2024 Unicode, Inc.

NOTICE TO USER: Carefully read the following legal agreement. BY
DOWNLOADING, INSTALLING, COPYING OR OTHERWISE USING DATA FILES, AND/OR
SOFTWARE, YOU UNEQUIVOCALLY ACCEPT, AND AGREE TO BE BOUND BY, ALL OF THE
TERMS AND CONDITIONS OF THIS AGREEMENT. IF YOU DO NOT AGREE, DO NOT
DOWNLOAD, INSTALL, COPY, DISTRIBUTE OR USE THE DATA FILES OR SOFTWARE.

Permission is hereby granted, free of charge, to any person obtaining a
copy of data files and any associated documentation (the "Data Files") or
software and any associated documentation (the "Software") to deal in the
Data Files or Software without restriction, including without limitation
the rights to use, copy, modify, merge, publish, distribute, and/or sell
copies of the Data Files or Software, and to permit persons to whom the
Data Files or Software are furnished to do so, provided that either (a)
this copyright and permission notice appear with all copies of the Data
Files or Software, or (b) this copyright and permission notice appear in
associated Documentation.

THE DATA FILES AND SOFTWARE ARE PROVIDED "AS IS", WITHOUT WARRANTY OF ANY
KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF
MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT OF
THIRD PARTY RIGHTS.

IN NO EVENT SHALL THE COPYRIGHT HOLDER OR HOLDERS INCLUDED IN THIS NOTICE
BE LIABLE FOR ANY CLAIM, OR ANY SPECIAL INDIRECT OR CONSEQUENTIAL DAMAGES,
OR ANY DAMAGES WHATSOEVER RESULTING FROM LOSS OF USE, DATA OR PROFITS,
WHETHER IN AN ACTION OF CONTRACT, NEGLIGENCE OR OTHER TORTIOUS ACTION,
ARISING OUT OF OR IN CONNECTION WITH THE USE OR PERFORMANCE OF THE DATA
FILES OR SOFTWARE.

Except as contained in this notice, the name of a copyright holder shall
not be used in advertising or otherwise to promote the sale, use or other
dealings in these Data Files or Software without prior written
authorization of the copyright holder.
```

## Adobe Symbol and ZapfDingbats encodings to Unicode

The Unicode side of the built-in encodings of Symbol and ZapfDingbats comes from the Unicode Consortium's mapping
tables for the Adobe fonts, `symbol.txt` and `zdingbat.txt` (table version 1.0, 2011 July 12). Their header carries
this notice, reproduced here as it requires:

```text
Copyright (c) 1991-2011 Unicode, Inc. All Rights Reserved.

This file is provided as-is by Unicode, Inc. (The Unicode Consortium). No
claims are made as to fitness for any particular purpose. No warranties of
any kind are expressed or implied. The recipient agrees to determine
applicability of information provided. If this file has been provided on
magnetic media by Unicode, Inc., the sole remedy for any claim will be
exchange of defective media within 90 days of receipt.

Unicode, Inc. hereby grants the right to freely use the information
supplied in this file in the creation of products supporting the
Unicode Standard, and to make copies of this file in any form for
internal or external distribution as long as this notice remains
attached.
```
