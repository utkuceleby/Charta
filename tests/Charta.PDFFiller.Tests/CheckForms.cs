using System.Diagnostics;
using System.Globalization;
using System.Text;
using Charta.Fonts;
using Charta.PDFFiller.Appearance;
using Xunit;

namespace Charta.PDFFiller.Tests;

/// <summary>
/// Runs <c>Data/check_forms.py</c> (pypdf and pypdfium2): an independent reader and renderer for the files the filler
/// writes. The outputs are kept under <c>bin/.../filler-out/</c> for inspection.
/// </summary>
internal static class CheckForms
{
    /// <summary>How long one run of Python may take before it is killed and the test fails.</summary>
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(120);

    private static readonly Lazy<string?> Python = new(FindPython);

    /// <summary>True when a Python with pypdf and pypdfium2 is on the PATH.</summary>
    internal static bool Available => Python.Value is not null;

    /// <summary>The folder the tests write their filled files to.</summary>
    internal static string OutputFolder => Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "filler-out")).FullName;

    /// <summary>Writes <paramref name="pdf"/> to the output folder and returns its path.</summary>
    internal static string Keep(string fileName, byte[] pdf)
    {
        var path = Path.Combine(OutputFolder, fileName);
        File.WriteAllBytes(path, pdf);
        return path;
    }

    /// <summary>The field values pypdf reads (full name to /V; a name value without its slash).</summary>
    internal static Dictionary<string, string> Values(string pdf)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in Run(pdf, "--values"))
        {
            if (line.StartsWith("value ", StringComparison.Ordinal))
            {
                var body = line["value ".Length..];
                var separator = body.IndexOf('=', StringComparison.Ordinal);
                values[Unescape(body[..separator])] = Unescape(body[(separator + 1)..]);
            }
        }

        return values;
    }

    /// <summary>The share of dark pixels pypdfium2 renders in the rectangle [x0 y0 x1 y1] (points) of page <paramref name="page"/>.</summary>
    internal static double Ink(string pdf, int page, double[] rect)
    {
        var png = Path.ChangeExtension(pdf, null) + "-" + string.Join('_', rect.Select(v => v.ToString("0", CultureInfo.InvariantCulture))) + ".png";
        var spec = string.Create(CultureInfo.InvariantCulture, $"{page}:{rect[0]},{rect[1]},{rect[2]},{rect[3]}:{png}");
        var line = Run(pdf, "--render", spec).Single(l => l.StartsWith("ink ", StringComparison.Ordinal));
        return double.Parse(line["ink ".Length..], CultureInfo.InvariantCulture);
    }

    /// <summary>The number of fields pypdf finds.</summary>
    internal static int Count(string pdf)
    {
        var line = Run(pdf, "--count").Single(l => l.StartsWith("count ", StringComparison.Ordinal));
        return int.Parse(line["count ".Length..], CultureInfo.InvariantCulture);
    }

    /// <summary>True when pypdf finds /AcroForm in the catalog.</summary>
    internal static bool HasAcroForm(string pdf) =>
        Run(pdf, "--acroform").Single(l => l.StartsWith("acroform ", StringComparison.Ordinal)) == "acroform yes";

    /// <summary>
    /// What pdfium draws around the rectangle [x0 y0 x1 y1] (points) of page <paramref name="page"/>: the share of dark
    /// pixels inside it, and the number of dark pixels on the rest of the page beyond the rectangle grown by
    /// <paramref name="margin"/> points (the outside ring). The whole page is also kept as a PNG next to the file.
    /// </summary>
    internal static (double Inside, long Outside) Probe(string pdf, int page, double[] rect, double margin)
    {
        var png = string.Create(CultureInfo.InvariantCulture, $"{Path.ChangeExtension(pdf, null)}-page{page}.png");
        var spec = string.Create(CultureInfo.InvariantCulture, $"{page}:{rect[0]},{rect[1]},{rect[2]},{rect[3]}:{margin}");
        var lines = Run(pdf, "--probe", spec, "--render-page", string.Create(CultureInfo.InvariantCulture, $"{page}:{png}"));
        var inside = lines.Single(l => l.StartsWith("inside ", StringComparison.Ordinal));
        var outside = lines.Single(l => l.StartsWith("outside ", StringComparison.Ordinal));
        return (double.Parse(inside["inside ".Length..], CultureInfo.InvariantCulture), long.Parse(outside["outside ".Length..], CultureInfo.InvariantCulture));
    }

    /// <summary>Decodes Python's unicode_escape output (\\, \xhh, \uhhhh, \Uhhhhhhhh, \t, \n, \r).</summary>
    internal static string Unescape(string text)
    {
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '\\' || i + 1 >= text.Length)
            {
                sb.Append(text[i]);
                continue;
            }

            var kind = text[++i];
            var digits = kind switch { 'x' => 2, 'u' => 4, 'U' => 8, _ => 0 };
            if (digits > 0)
            {
                sb.Append(char.ConvertFromUtf32(int.Parse(text.AsSpan(i + 1, digits), NumberStyles.HexNumber, CultureInfo.InvariantCulture)));
                i += digits;
            }
            else
            {
                sb.Append(kind switch { 't' => '\t', 'n' => '\n', 'r' => '\r', _ => kind });
            }
        }

        return sb.ToString();
    }

    private static string[] Run(params string[] args)
    {
        var script = Path.Combine(AppContext.BaseDirectory, "Data", "check_forms.py");
        var (exit, output, error) = Execute(Python.Value ?? throw new InvalidOperationException("Python is not available."), [script, .. args]);
        Assert.True(exit == 0, $"check_forms.py failed ({exit}): {error}");
        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static string? FindPython()
    {
        foreach (var candidate in new[] { "python", "python3" })
        {
            try
            {
                if (Execute(candidate, ["-c", "import pypdf, pypdfium2"]).Exit == 0)
                {
                    return candidate;
                }
            }
            catch (System.ComponentModel.Win32Exception)
            {
                // Not on the PATH.
            }
        }

        return null;
    }

    /// <summary>
    /// Runs <paramref name="fileName"/> with <paramref name="args"/> and returns its exit code and output. A process that
    /// is still running after <paramref name="timeout"/> (default <see cref="Timeout"/>) is killed, with its children,
    /// and <see cref="TimeoutException"/> is thrown.
    /// </summary>
    internal static (int Exit, string Output, string Error) Execute(string fileName, string[] args, TimeSpan? timeout = null)
    {
        var limit = timeout ?? Timeout;
        var info = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        using var process = Process.Start(info) ?? throw new InvalidOperationException($"Could not start {fileName}.");

        // Both streams are read asynchronously, so a process that never ends cannot block the wait below.
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit(limit))
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
            throw new TimeoutException(string.Create(
                CultureInfo.InvariantCulture,
                $"'{fileName} {string.Join(' ', args)}' did not finish within {limit.TotalSeconds} s; the process was killed."));
        }

        // The wait with a timeout does not wait for the redirected streams to close; this one does.
        process.WaitForExit();
        return (process.ExitCode, output.Result, error.Result);
    }
}

/// <summary>A fact that needs Python with pypdf and pypdfium2 (see <see cref="CheckForms"/>); skipped, with the reason, when they are missing.</summary>
internal sealed class PythonFactAttribute : FactAttribute
{
    public PythonFactAttribute()
    {
        if (!CheckForms.Available)
        {
            Skip = "Python 3 with pypdf and pypdfium2 is not available (pip install pypdf pypdfium2).";
        }
    }
}

/// <summary>A theory that needs Python with pypdf and pypdfium2 (see <see cref="CheckForms"/>); skipped, with the reason, when they are missing.</summary>
internal sealed class PythonTheoryAttribute : TheoryAttribute
{
    public PythonTheoryAttribute()
    {
        if (!CheckForms.Available)
        {
            Skip = "Python 3 with pypdf and pypdfium2 is not available (pip install pypdf pypdfium2).";
        }
    }
}

/// <summary>
/// A fact that needs an installed font (from the default fallback list) with one face covering every character of
/// <see cref="Text"/>, in the <see cref="Weight"/> and <see cref="Italic"/> the test draws with, and optionally Python
/// (see <see cref="CheckForms"/>); skipped, with the reason, when either is missing. A face that cannot be parsed counts as not covering.
/// </summary>
internal sealed class CoveringFontFactAttribute : FactAttribute
{
    private int _weight = 400;
    private bool _italic;
    private bool _python;

    public CoveringFontFactAttribute(string text)
    {
        Text = text;
        Evaluate();
    }

    /// <summary>The characters one installed face must have.</summary>
    public string Text { get; }

    /// <summary>The weight of the face the test draws with (400 regular, 700 bold, as the field's /DA font name asks for).</summary>
    public int Weight
    {
        get => _weight;
        set
        {
            _weight = value;
            Evaluate();
        }
    }

    /// <summary>True when the face the test draws with is italic.</summary>
    public bool Italic
    {
        get => _italic;
        set
        {
            _italic = value;
            Evaluate();
        }
    }

    /// <summary>True when the test also needs Python with pypdf and pypdfium2.</summary>
    public bool Python
    {
        get => _python;
        set
        {
            _python = value;
            Evaluate();
        }
    }

    private void Evaluate()
    {
        var codepoints = Text.EnumerateRunes().Where(r => !System.Text.Rune.IsWhiteSpace(r)).Select(r => r.Value).Distinct().ToList();
        if (!AppearanceFontProvider.DefaultFamilies.Any(family => Covers(family, codepoints)))
        {
            Skip = $"No font of the default fallback list ({string.Join(", ", AppearanceFontProvider.DefaultFamilies)}) has every character of \"{Text}\" at weight {_weight.ToString(CultureInfo.InvariantCulture)}{(_italic ? " italic" : string.Empty)}.";
        }
        else if (_python && !CheckForms.Available)
        {
            Skip = "Python 3 with pypdf and pypdfium2 is not available (pip install pypdf pypdfium2).";
        }
        else
        {
            Skip = null;
        }
    }

    private bool Covers(string family, List<int> codepoints)
    {
        if (codepoints.Count == 0)
        {
            return true;
        }

        if (FontManager.ResolveCovering([family], codepoints[0], _weight, _italic) is not { } face)
        {
            return false;
        }

        try
        {
            var program = face.GetParsedFont();
            return codepoints.TrueForAll(cp => program.MapCodepoint(cp) != 0);
        }
        catch (Exception e) when (e is FontFormatException or IOException or UnauthorizedAccessException)
        {
            // A broken installed face is not one the filler could draw with either (it skips it as well).
            return false;
        }
    }
}
