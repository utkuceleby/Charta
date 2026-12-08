using System.Globalization;

namespace Charta.Reading;

/// <summary>Thrown when a PDF file is malformed beyond repair. The message includes the byte offset.</summary>
internal sealed class PdfFormatException(string message, long offset)
    : Exception(string.Create(CultureInfo.InvariantCulture, $"{message} (offset {offset})"))
{
    /// <summary>Byte offset in the file where the problem was detected.</summary>
    public long Offset { get; } = offset;
}

/// <summary>Thrown when an encrypted document cannot be opened with the supplied password (ISO 32000-2 §7.6).</summary>
internal sealed class PdfPasswordException(string message) : Exception(message);
