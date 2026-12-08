using System.Globalization;
using System.Text;

// Generates src/Charta/Text/Generated/LineBreakData.g.cs from the Unicode Character Database files
// in ./data. Run manually after a Unicode version bump:
//   dotnet run --project tools/Charta.CodeGen
//
// LB1 class resolution (AI/SG/XX → AL, CJ → NS, SA → CM or AL by general category) happens here,
// at generation time, so the runtime table is already resolved and immune to ICU version drift.

var dataDirectory = args.Length > 0 ? args[0] : Path.Combine(FindRepoRoot(), "tools", "Charta.CodeGen", "data");
var outputPath = args.Length > 1 ? args[1] : Path.Combine(FindRepoRoot(), "src", "Charta", "Text", "Generated", "LineBreakData.g.cs");

// Class names must match the runtime LineBreakClass enum ordinals.
string[] classNames =
[
    "OP", "CL", "CP", "QU", "GL", "NS", "EX", "SY", "IS", "PR", "PO", "NU", "AL", "HL", "ID", "IN",
    "HY", "BA", "BB", "B2", "ZW", "CM", "WJ", "H2", "H3", "JL", "JV", "JT", "RI", "EB", "EM", "ZWJ",
    "CB", "AK", "AP", "AS", "VF", "VI", "BK", "CR", "LF", "NL", "SP",
];
var classIndex = classNames.Select((name, i) => (name, i)).ToDictionary(p => p.name, p => (byte)p.i);

const int MaxCodepoint = 0x110000;
var classes = new byte[MaxCodepoint];
var flags = new byte[MaxCodepoint];
Array.Fill(classes, classIndex["AL"]); // final default after LB1 (XX → AL)

// Track raw values that need general-category-dependent resolution.
var rawSa = new bool[MaxCodepoint];
var generalCategory = new string[MaxCodepoint];

// Pass 1: @missing defaults from LineBreak.txt (ID ranges for unassigned CJK planes, PR for currency).
foreach (var line in File.ReadLines(Path.Combine(dataDirectory, "LineBreak.txt")))
{
    if (line.StartsWith("# @missing:", StringComparison.Ordinal))
    {
        var payload = line["# @missing:".Length..].Trim();
        ApplyRange(payload, value =>
        {
            return value switch
            {
                "Unknown" or "XX" => classIndex["AL"],
                "ID" => classIndex["ID"],
                "PR" => classIndex["PR"],
                _ => classIndex["AL"],
            };
        }, classes);
    }
}

// Pass 2: explicit LineBreak.txt assignments.
foreach (var line in File.ReadLines(Path.Combine(dataDirectory, "LineBreak.txt")))
{
    var (range, value) = ParseLine(line);
    if (range is null)
    {
        continue;
    }

    var (start, end) = range.Value;
    byte resolved;
    var isSa = false;
    switch (value)
    {
        case "AI" or "SG" or "XX":
            resolved = classIndex["AL"];
            break;
        case "CJ":
            resolved = classIndex["NS"];
            break;
        case "SA":
            resolved = classIndex["AL"]; // refined to CM below when GC is Mn/Mc
            isSa = true;
            break;
        default:
            if (!classIndex.TryGetValue(value, out resolved))
            {
                throw new InvalidOperationException($"Unknown line break class '{value}' — update the class list.");
            }

            break;
    }

    for (var cp = start; cp <= end; cp++)
    {
        classes[cp] = resolved;
        rawSa[cp] = isSa;
    }
}

// Pass 3: general categories (SA refinement + Pi/Pf flags + Cn for the ExtPict flag).
foreach (var line in File.ReadLines(Path.Combine(dataDirectory, "DerivedGeneralCategory.txt")))
{
    var (range, value) = ParseLine(line);
    if (range is null)
    {
        continue;
    }

    for (var cp = range.Value.Start; cp <= range.Value.End; cp++)
    {
        generalCategory[cp] = value;
    }
}

for (var cp = 0; cp < MaxCodepoint; cp++)
{
    var gc = generalCategory[cp];
    if (rawSa[cp] && gc is "Mn" or "Mc")
    {
        classes[cp] = classIndex["CM"];
    }

    if (gc == "Pi")
    {
        flags[cp] |= 0x04;
    }
    else if (gc == "Pf")
    {
        flags[cp] |= 0x08;
    }
}

// Pass 4: East Asian width (F/W/H) flag.
foreach (var line in File.ReadLines(Path.Combine(dataDirectory, "EastAsianWidth.txt")))
{
    if (line.StartsWith("# @missing:", StringComparison.Ordinal))
    {
        var payload = line["# @missing:".Length..].Trim();
        ApplyRangeFlag(payload, value => value is "W" or "F" or "H", 0x01, flags);
        continue;
    }

    var (range, value) = ParseLine(line);
    if (range is null || value is not ("W" or "F" or "H"))
    {
        continue;
    }

    for (var cp = range.Value.Start; cp <= range.Value.End; cp++)
    {
        flags[cp] |= 0x01;
    }
}

// Pass 5: Extended_Pictographic ∩ Cn (LB30b's unassigned-emoji clause).
foreach (var line in File.ReadLines(Path.Combine(dataDirectory, "emoji-data.txt")))
{
    var (range, value) = ParseLine(line);
    if (range is null || value != "Extended_Pictographic")
    {
        continue;
    }

    for (var cp = range.Value.Start; cp <= range.Value.End; cp++)
    {
        if (generalCategory[cp] is null or "Cn")
        {
            flags[cp] |= 0x02;
        }
    }
}

// Compress to ranges of identical (class, flags).
var starts = new List<int>();
var payloadClasses = new List<byte>();
var payloadFlags = new List<byte>();
for (var cp = 0; cp < MaxCodepoint; cp++)
{
    if (cp == 0 || classes[cp] != classes[cp - 1] || flags[cp] != flags[cp - 1])
    {
        starts.Add(cp);
        payloadClasses.Add(classes[cp]);
        payloadFlags.Add(flags[cp]);
    }
}

var sb = new StringBuilder();
sb.Append("// <auto-generated>\n");
sb.Append("// Generated by tools/Charta.CodeGen from the Unicode 16.0.0 Character Database.\n");
sb.Append("// Do not edit; re-run the generator after a Unicode version bump.\n");
sb.Append("// </auto-generated>\n\n");
sb.Append("namespace Charta.Text;\n\n");
sb.Append("internal static partial class LineBreakData\n{\n");
sb.Append(CultureInfo.InvariantCulture, $"    public const int RangeCount = {starts.Count};\n\n");

sb.Append("    public static ReadOnlySpan<int> RangeStarts =>\n    [\n");
AppendInts(sb, starts);
sb.Append("    ];\n\n");

sb.Append("    public static ReadOnlySpan<byte> RangeClasses =>\n    [\n");
AppendBytes(sb, payloadClasses);
sb.Append("    ];\n\n");

sb.Append("    public static ReadOnlySpan<byte> RangeFlags =>\n    [\n");
AppendBytes(sb, payloadFlags);
sb.Append("    ];\n}\n");

Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
File.WriteAllText(outputPath, sb.ToString());
Console.WriteLine($"{starts.Count} ranges -> {outputPath}");

GenerateBidiData(dataDirectory, Path.Combine(Path.GetDirectoryName(outputPath)!, "BidiData.g.cs"));

var standard14Path = args.Length > 2 ? args[2] : Path.Combine(FindRepoRoot(), "src", "Charta", "Fonts", "Standard14", "Standard14Metrics.g.cs");
GenerateStandard14Metrics(Path.Combine(dataDirectory, "afm"), standard14Path);

// Standard-14 font metrics (ISO 32000-2 §9.6.2.2) from Adobe's Core 14 AFM files (AFM format 4.1),
// plus the Unicode mappings of the Symbol and ZapfDingbats built-in encodings (unicode.org VENDORS/ADOBE).
static void GenerateStandard14Metrics(string afmDirectory, string outputPath)
{
    string[] fonts =
    [
        "Courier", "Courier-Bold", "Courier-BoldOblique", "Courier-Oblique",
        "Helvetica", "Helvetica-Bold", "Helvetica-BoldOblique", "Helvetica-Oblique",
        "Symbol",
        "Times-Bold", "Times-BoldItalic", "Times-Italic", "Times-Roman",
        "ZapfDingbats",
    ];

    var sb = new StringBuilder();
    sb.Append("// <auto-generated>\n");
    sb.Append("// Generated by tools/Charta.CodeGen from the Adobe Core 14 AFM files in tools/Charta.CodeGen/data/afm\n");
    sb.Append("// (see NOTICE-Adobe-AFM.txt there) and the Adobe Symbol / ZapfDingbats to Unicode tables from unicode.org.\n");
    sb.Append("// Do not edit; re-run the generator.\n");
    sb.Append("// </auto-generated>\n\n");
    sb.Append("namespace Charta.Fonts;\n\n");
    sb.Append("internal static partial class Standard14Metrics\n{\n");
    sb.Append("    /// <summary>The 14 font names; <see cref=\"Create\"/> takes an index into this list.</summary>\n");
    sb.Append("    public static readonly string[] FontNames =\n    [\n");
    foreach (var font in fonts)
    {
        sb.Append("        \"").Append(font).Append("\",\n");
    }

    sb.Append("    ];\n\n");
    sb.Append("    /// <summary>The metrics of the font at <paramref name=\"index\"/> in <see cref=\"FontNames\"/>.</summary>\n");
    sb.Append("    public static Standard14FontMetrics Create(int index) => index switch\n    {\n");
    for (var i = 0; i < fonts.Length; i++)
    {
        sb.Append(CultureInfo.InvariantCulture, $"        {i} => {Identifier(fonts[i])}(),\n");
    }

    sb.Append("        _ => throw new ArgumentOutOfRangeException(nameof(index)),\n    };\n");

    var glyphCount = 0;
    foreach (var font in fonts)
    {
        var afm = ParseAfm(Path.Combine(afmDirectory, font + ".afm"));
        if (afm.FontName != font)
        {
            throw new InvalidOperationException($"{font}.afm names the font '{afm.FontName}'.");
        }

        glyphCount += afm.Names.Count;
        var bbox = afm.FontBBox;

        // Symbol and ZapfDingbats carry no Ascender, Descender or CapHeight: the font bounding box stands in.
        var ascender = afm.Ascender ?? bbox[3];
        var descender = afm.Descender ?? bbox[1];
        var capHeight = afm.CapHeight ?? bbox[3];

        sb.Append('\n');
        sb.Append(CultureInfo.InvariantCulture, $"    private static Standard14FontMetrics {Identifier(font)}() => new(\n");
        sb.Append(CultureInfo.InvariantCulture, $"        \"{font}\",\n");
        sb.Append(CultureInfo.InvariantCulture, $"        fontBBox: [{bbox[0]}, {bbox[1]}, {bbox[2]}, {bbox[3]}],\n");
        sb.Append(CultureInfo.InvariantCulture, $"        ascender: {ascender},\n");
        sb.Append(CultureInfo.InvariantCulture, $"        descender: {descender},\n");
        sb.Append(CultureInfo.InvariantCulture, $"        capHeight: {capHeight},\n");
        sb.Append(CultureInfo.InvariantCulture, $"        italicAngle: {afm.ItalicAngle.ToString("R", CultureInfo.InvariantCulture)},\n");
        sb.Append(CultureInfo.InvariantCulture, $"        isFixedPitch: {(afm.IsFixedPitch ? "true" : "false")},\n");
        sb.Append(CultureInfo.InvariantCulture, $"        stdVW: {afm.StdVW},\n");
        sb.Append("        glyphNames:\n        [\n");
        for (var i = 0; i < afm.Names.Count; i++)
        {
            if (i % 8 == 0)
            {
                sb.Append("            ");
            }

            sb.Append('"').Append(afm.Names[i]).Append("\",");
            sb.Append(i % 8 == 7 || i == afm.Names.Count - 1 ? '\n' : ' ');
        }

        sb.Append("        ],\n        widths:\n        [\n");
        AppendShortRows(sb, afm.Widths);
        sb.Append("        ],\n        codes:\n        [\n");
        AppendShortRows(sb, afm.Codes);
        if (font is "Symbol" or "ZapfDingbats")
        {
            // The glyph boxes the symbol marks of form fields are centred by; the text fonts have no use for them.
            sb.Append("        ],\n        glyphBBoxes:\n        [\n");
            AppendShortRows(sb, afm.BBoxes.SelectMany(b => b).ToList());
        }

        sb.Append("        ]);\n");
    }

    foreach (var (name, file) in new[] { ("Symbol", "symbol.txt"), ("ZapfDingbats", "zdingbat.txt") })
    {
        var unicode = new List<int>();
        var codes = new List<byte>();
        foreach (var line in File.ReadLines(Path.Combine(afmDirectory, file)))
        {
            if (line.StartsWith('#') || line.Trim().Length == 0)
            {
                continue;
            }

            var fields = line.Split('\t');
            unicode.Add(int.Parse(fields[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture));
            codes.Add(byte.Parse(fields[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture));
        }

        sb.Append('\n');
        sb.Append(CultureInfo.InvariantCulture, $"    /// <summary>{name} built-in encoding: the Unicode values, in table order (the first per code is its primary one).</summary>\n");
        sb.Append(CultureInfo.InvariantCulture, $"    public static ReadOnlySpan<int> {name}Unicode =>\n    [\n");
        AppendInts(sb, unicode);
        sb.Append("    ];\n\n");
        sb.Append(CultureInfo.InvariantCulture, $"    /// <summary>{name} built-in encoding: the code of each entry of <see cref=\"{name}Unicode\"/>.</summary>\n");
        sb.Append(CultureInfo.InvariantCulture, $"    public static ReadOnlySpan<byte> {name}Codes =>\n    [\n");
        AppendBytes(sb, codes);
        sb.Append("    ];\n");
    }

    sb.Append("}\n");
    Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
    File.WriteAllText(outputPath, sb.ToString());
    Console.WriteLine($"standard-14: {fonts.Length} fonts, {glyphCount} glyph metrics -> {outputPath}");

    static string Identifier(string font) => font.Replace("-", string.Empty, StringComparison.Ordinal);

    static void AppendShortRows(StringBuilder sb, List<int> values)
    {
        for (var i = 0; i < values.Count; i++)
        {
            if (i % 16 == 0)
            {
                sb.Append("            ");
            }

            sb.Append(values[i].ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(i % 16 == 15 || i == values.Count - 1 ? '\n' : ' ');
        }
    }
}

static AfmFont ParseAfm(string path)
{
    var afm = new AfmFont();
    var inMetrics = false;
    foreach (var raw in File.ReadLines(path))
    {
        var line = raw.Trim();
        if (line.Length == 0)
        {
            continue;
        }

        if (line.StartsWith("StartCharMetrics", StringComparison.Ordinal))
        {
            inMetrics = true;
            continue;
        }

        if (line.StartsWith("EndCharMetrics", StringComparison.Ordinal))
        {
            inMetrics = false;
            continue;
        }

        if (inMetrics)
        {
            // C code ; WX width ; N name ; B llx lly urx ury ; (L successor ligature ;)*
            int? code = null, width = null;
            int[]? box = null;
            string? name = null;
            foreach (var part in line.Split(';'))
            {
                var tokens = part.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (tokens.Length < 2)
                {
                    continue;
                }

                switch (tokens[0])
                {
                    case "C":
                        code = int.Parse(tokens[1], CultureInfo.InvariantCulture);
                        break;
                    case "WX":
                        width = int.Parse(tokens[1], CultureInfo.InvariantCulture);
                        break;
                    case "N":
                        name = tokens[1];
                        break;
                    case "B" when tokens.Length >= 5:
                        box = tokens.Skip(1).Take(4).Select(t => int.Parse(t, CultureInfo.InvariantCulture)).ToArray();
                        break;
                }
            }

            if (code is null || width is null || name is null)
            {
                throw new InvalidOperationException($"{Path.GetFileName(path)}: incomplete metrics line '{line}'.");
            }

            afm.Names.Add(name);
            afm.Widths.Add(width.Value);
            afm.Codes.Add(code.Value);
            afm.BBoxes.Add(box ?? [0, 0, 0, 0]);
            continue;
        }

        var space = line.IndexOf(' ', StringComparison.Ordinal);
        if (space < 0)
        {
            continue;
        }

        var key = line[..space];
        var value = line[(space + 1)..].Trim();
        switch (key)
        {
            case "FontName":
                afm.FontName = value;
                break;
            case "FontBBox":
                afm.FontBBox = value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(v => int.Parse(v, CultureInfo.InvariantCulture)).ToArray();
                break;
            case "Ascender":
                afm.Ascender = int.Parse(value, CultureInfo.InvariantCulture);
                break;
            case "Descender":
                afm.Descender = int.Parse(value, CultureInfo.InvariantCulture);
                break;
            case "CapHeight":
                afm.CapHeight = int.Parse(value, CultureInfo.InvariantCulture);
                break;
            case "ItalicAngle":
                afm.ItalicAngle = double.Parse(value, CultureInfo.InvariantCulture);
                break;
            case "IsFixedPitch":
                afm.IsFixedPitch = value == "true";
                break;
            case "StdVW":
                afm.StdVW = int.Parse(value, CultureInfo.InvariantCulture);
                break;
        }
    }

    return afm;
}

static void GenerateBidiData(string dataDirectory, string outputPath)
{
    // Ordinals must match the runtime BidiClass enum.
    string[] bidiClassNames =
    [
        "L", "R", "AL", "EN", "ES", "ET", "AN", "CS", "NSM", "BN",
        "B", "S", "WS", "ON", "LRE", "LRO", "RLE", "RLO", "PDF", "LRI", "RLI", "FSI", "PDI",
    ];
    var bidiIndex = bidiClassNames.Select((name, i) => (name, i)).ToDictionary(p => p.name, p => (byte)p.i);

    const int Max = 0x110000;
    var classes = new byte[Max];
    Array.Fill(classes, bidiIndex["L"]);

    // @missing lines carry the crucial defaults (R and AL blocks for unassigned codepoints).
    foreach (var line in File.ReadLines(Path.Combine(dataDirectory, "DerivedBidiClass.txt")))
    {
        if (!line.StartsWith("# @missing:", StringComparison.Ordinal))
        {
            continue;
        }

        var payload = line["# @missing:".Length..].Trim().Split(';');
        if (payload.Length < 2 || ParseRangeToken(payload[0]) is not { } range)
        {
            continue;
        }

        var name = payload[1].Trim() switch
        {
            "Left_To_Right" => "L",
            "Right_To_Left" => "R",
            "Arabic_Letter" => "AL",
            "European_Terminator" => "ET",
            var other => other,
        };
        if (bidiIndex.TryGetValue(name, out var value))
        {
            for (var cp = range.Start; cp <= range.End; cp++)
            {
                classes[cp] = value;
            }
        }
    }

    foreach (var line in File.ReadLines(Path.Combine(dataDirectory, "DerivedBidiClass.txt")))
    {
        var (range, value) = ParseLine(line);
        if (range is null || !bidiIndex.TryGetValue(value, out var cls))
        {
            continue;
        }

        for (var cp = range.Value.Start; cp <= range.Value.End; cp++)
        {
            classes[cp] = cls;
        }
    }

    var starts = new List<int>();
    var payloadClasses = new List<byte>();
    for (var cp = 0; cp < Max; cp++)
    {
        if (cp == 0 || classes[cp] != classes[cp - 1])
        {
            starts.Add(cp);
            payloadClasses.Add(classes[cp]);
        }
    }

    // Bracket pairs: codepoint ; paired codepoint ; o|c
    var bracketCp = new List<int>();
    var bracketPaired = new List<int>();
    var bracketIsOpen = new List<byte>();
    foreach (var line in File.ReadLines(Path.Combine(dataDirectory, "BidiBrackets.txt")))
    {
        var stripped = line;
        var hash = stripped.IndexOf('#', StringComparison.Ordinal);
        if (hash >= 0)
        {
            stripped = stripped[..hash];
        }

        var parts = stripped.Split(';');
        if (parts.Length < 3)
        {
            continue;
        }

        bracketCp.Add(int.Parse(parts[0].Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
        bracketPaired.Add(int.Parse(parts[1].Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
        bracketIsOpen.Add(parts[2].Trim() == "o" ? (byte)1 : (byte)0);
    }

    // Mirrored glyph pairs: codepoint ; mirrored codepoint
    var mirrorCp = new List<int>();
    var mirrorTo = new List<int>();
    foreach (var line in File.ReadLines(Path.Combine(dataDirectory, "BidiMirroring.txt")))
    {
        var (range, value) = ParseLine(line);
        if (range is null || value.Length == 0)
        {
            continue;
        }

        mirrorCp.Add(range.Value.Start);
        mirrorTo.Add(int.Parse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture));
    }

    var sb = new StringBuilder();
    sb.Append("// <auto-generated>\n");
    sb.Append("// Generated by tools/Charta.CodeGen from the Unicode 16.0.0 Character Database.\n");
    sb.Append("// Do not edit; re-run the generator after a Unicode version bump.\n");
    sb.Append("// </auto-generated>\n\n");
    sb.Append("namespace Charta.Text;\n\n");
    sb.Append("internal static partial class BidiData\n{\n");

    sb.Append("    public static ReadOnlySpan<int> ClassRangeStarts =>\n    [\n");
    AppendInts(sb, starts);
    sb.Append("    ];\n\n");

    sb.Append("    public static ReadOnlySpan<byte> ClassRangeValues =>\n    [\n");
    AppendBytes(sb, payloadClasses);
    sb.Append("    ];\n\n");

    sb.Append("    public static ReadOnlySpan<int> BracketCodepoints =>\n    [\n");
    AppendInts(sb, bracketCp);
    sb.Append("    ];\n\n");

    sb.Append("    public static ReadOnlySpan<int> BracketPairedCodepoints =>\n    [\n");
    AppendInts(sb, bracketPaired);
    sb.Append("    ];\n\n");

    sb.Append("    public static ReadOnlySpan<byte> BracketIsOpen =>\n    [\n");
    AppendBytes(sb, bracketIsOpen);
    sb.Append("    ];\n\n");

    sb.Append("    public static ReadOnlySpan<int> MirrorCodepoints =>\n    [\n");
    AppendInts(sb, mirrorCp);
    sb.Append("    ];\n\n");

    sb.Append("    public static ReadOnlySpan<int> MirrorTargets =>\n    [\n");
    AppendInts(sb, mirrorTo);
    sb.Append("    ];\n}\n");

    File.WriteAllText(outputPath, sb.ToString());
    Console.WriteLine($"bidi: {starts.Count} class ranges, {bracketCp.Count} brackets, {mirrorCp.Count} mirrors -> {outputPath}");
}

static (int Start, int End)? ParseRangeToken(string token)
{
    token = token.Trim();
    if (token.Length == 0)
    {
        return null;
    }

    var dots = token.IndexOf("..", StringComparison.Ordinal);
    if (dots >= 0)
    {
        return (int.Parse(token[..dots], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                int.Parse(token[(dots + 2)..], NumberStyles.HexNumber, CultureInfo.InvariantCulture));
    }

    var single = int.Parse(token, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
    return (single, single);
}

static ((int Start, int End)? Range, string Value) ParseLine(string line)
{
    var hash = line.IndexOf('#', StringComparison.Ordinal);
    if (hash >= 0)
    {
        line = line[..hash];
    }

    var parts = line.Split(';');
    if (parts.Length < 2)
    {
        return (null, string.Empty);
    }

    return (ParseRangeToken(parts[0]), parts[1].Trim());
}

static void ApplyRange(string payload, Func<string, byte> map, byte[] target)
{
    var parts = payload.Split(';');
    if (parts.Length < 2 || ParseRangeToken(parts[0]) is not { } range)
    {
        return;
    }

    var value = map(parts[1].Trim());
    for (var cp = range.Start; cp <= range.End; cp++)
    {
        target[cp] = value;
    }
}

static void ApplyRangeFlag(string payload, Func<string, bool> predicate, byte flag, byte[] target)
{
    var parts = payload.Split(';');
    if (parts.Length < 2 || ParseRangeToken(parts[0]) is not { } range)
    {
        return;
    }

    if (!predicate(parts[1].Trim()))
    {
        return;
    }

    for (var cp = range.Start; cp <= range.End; cp++)
    {
        target[cp] |= flag;
    }
}

static void AppendInts(StringBuilder sb, List<int> values)
{
    for (var i = 0; i < values.Count; i++)
    {
        if (i % 16 == 0)
        {
            sb.Append("        ");
        }

        sb.Append("0x").Append(values[i].ToString("X", CultureInfo.InvariantCulture)).Append(',');
        sb.Append(i % 16 == 15 ? '\n' : ' ');
    }

    if (values.Count % 16 != 0)
    {
        sb.Append('\n');
    }
}

static void AppendBytes(StringBuilder sb, List<byte> values)
{
    for (var i = 0; i < values.Count; i++)
    {
        if (i % 24 == 0)
        {
            sb.Append("        ");
        }

        sb.Append(values[i].ToString(CultureInfo.InvariantCulture)).Append(',');
        sb.Append(i % 24 == 23 ? '\n' : ' ');
    }

    if (values.Count % 24 != 0)
    {
        sb.Append('\n');
    }
}

static string FindRepoRoot()
{
    var dir = AppContext.BaseDirectory;
    while (dir is not null && !File.Exists(Path.Combine(dir, "Charta.slnx")))
    {
        dir = Path.GetDirectoryName(dir);
    }

    return dir ?? throw new InvalidOperationException("Repository root not found.");
}

/// <summary>The parts of an AFM file the Standard-14 table needs.</summary>
internal sealed class AfmFont
{
    public string FontName { get; set; } = string.Empty;

    public int[] FontBBox { get; set; } = [0, 0, 0, 0];

    public int? Ascender { get; set; }

    public int? Descender { get; set; }

    public int? CapHeight { get; set; }

    public double ItalicAngle { get; set; }

    public bool IsFixedPitch { get; set; }

    public int StdVW { get; set; }

    public List<string> Names { get; } = [];

    public List<int> Widths { get; } = [];

    public List<int> Codes { get; } = [];

    /// <summary>The glyph bounding boxes [llx lly urx ury] (AFM "B"), per glyph.</summary>
    public List<int[]> BBoxes { get; } = [];
}
