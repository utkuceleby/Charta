namespace Charta.Reading;

/// <summary>Kinds of recoverable damage the reader repairs instead of failing.</summary>
internal enum PdfReadDiagnosticCode
{
    /// <summary>The cross-reference data was unusable and was rebuilt by scanning the file.</summary>
    XrefRepaired,

    /// <summary>Junk before the <c>%PDF-</c> header shifted every offset; offsets were corrected.</summary>
    HeaderOffsetCorrected,

    /// <summary>A stream's /Length was wrong; the real extent was found by searching for <c>endstream</c>.</summary>
    StreamLengthCorrected,

    /// <summary>An indirect object could not be parsed and was skipped (treated as null).</summary>
    BrokenObjectSkipped,

    /// <summary>
    /// A cross-reference entry gave a wrong byte offset for one object; the object was found by scanning the file.
    /// Other offsets are unaffected, so an incremental update is still possible.
    /// </summary>
    ObjectOffsetCorrected,
}

/// <summary>A repaired problem found while reading a file.</summary>
internal sealed record PdfReadDiagnostic(PdfReadDiagnosticCode Code, string Message);
