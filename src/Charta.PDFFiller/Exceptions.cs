namespace Charta.PDFFiller;

/// <summary>
/// Thrown when a form cannot be opened (a file that cannot be read as PDF), when a save fails because a font cannot be
/// read, and, in strict mode, for any <see cref="FormDiagnosticSeverity.Error"/> diagnostic. Programming errors throw the
/// standard exceptions instead: <see cref="KeyNotFoundException"/> for an unknown field name,
/// <see cref="InvalidOperationException"/> for a field of another type than asked for (and for an operation the field
/// does not allow, such as clearing a radio group that cannot be toggled off), and <see cref="ArgumentException"/> for
/// an invalid value, export value or option.
/// </summary>
public class PdfFormException : Exception
{
    /// <summary>Creates the exception without a message.</summary>
    public PdfFormException()
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    public PdfFormException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and the exception that caused it.</summary>
    public PdfFormException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>Thrown when an encrypted form cannot be opened with the supplied password.</summary>
public sealed class PdfFormPasswordException : PdfFormException
{
    /// <summary>Creates the exception without a message.</summary>
    public PdfFormPasswordException()
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    public PdfFormPasswordException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and the exception that caused it.</summary>
    public PdfFormPasswordException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
