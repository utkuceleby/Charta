using System.Globalization;
using System.Text;
using Charta.PDFFiller;

namespace Charta.Smoke;

/// <summary>
/// A tiny AcroForm (a text field and a check box, both without appearance streams, in the standard Helvetica) that is
/// filled and saved as a full rewrite. It exercises Charta.PDFFiller under NativeAOT: the reader, the appearance pass
/// with the built-in Standard 14 metrics, and the writer. The output is deterministic, so the JIT and AOT builds must
/// print the same hash.
/// </summary>
internal static class FormFillSample
{
    /// <summary>Builds the empty form, fills it and writes the saved file to <paramref name="output"/>.</summary>
    public static void Write(Stream output)
    {
        using var form = PdfForm.Open(EmptyForm());
        form.Text("applicant").SetValue("Charta Smoke");
        form.CheckBox("agree").Check();
        form.Save(output, new PdfFormSaveOptions { Mode = SaveMode.FullRewrite });
    }

    /// <summary>The unfilled form: a classic cross-reference table with real byte offsets, no compression.</summary>
    internal static byte[] EmptyForm()
    {
        string[] bodies =
        [
            "<< /Type /Catalog /Pages 2 0 R /AcroForm 4 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 200] /Resources << >> /Annots [5 0 R 6 0 R] >>",
            "<< /Fields [5 0 R 6 0 R] /DA (/Helv 12 Tf 0 g) /DR << /Font << /Helv 7 0 R /ZaDb 8 0 R >> >> >>",
            "<< /Type /Annot /Subtype /Widget /F 4 /FT /Tx /T (applicant) /Rect [20 150 200 172] /P 3 0 R >>",
            "<< /Type /Annot /Subtype /Widget /F 4 /FT /Btn /T (agree) /Rect [20 110 38 128] /DA (/ZaDb 0 Tf 0 g) /P 3 0 R >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /ZapfDingbats >>",
        ];

        var file = new StringBuilder("%PDF-1.7\n");
        var offsets = new List<int>();
        for (var i = 0; i < bodies.Length; i++)
        {
            offsets.Add(file.Length);
            file.Append(CultureInfo.InvariantCulture, $"{i + 1} 0 obj\n{bodies[i]}\nendobj\n");
        }

        var xref = file.Length;
        file.Append(CultureInfo.InvariantCulture, $"xref\n0 {bodies.Length + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets)
        {
            file.Append(CultureInfo.InvariantCulture, $"{offset:D10} 00000 n \n");
        }

        file.Append(CultureInfo.InvariantCulture, $"trailer\n<< /Size {bodies.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(file.ToString());
    }
}
