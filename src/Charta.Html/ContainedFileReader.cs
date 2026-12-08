using System.Security;

namespace Charta.Html;

/// <summary>
/// Reads image files for <c>&lt;img src&gt;</c> only when the source is a relative path that stays
/// inside the base directory. Every refusal yields null, with no hint as to which check failed.
/// </summary>
internal static class ContainedFileReader
{
    /// <summary>The largest image accepted, from a file or a resolver: 50 MB.</summary>
    public const long MaxBytes = 50L * 1024 * 1024;

    /// <summary>
    /// Maps <paramref name="src"/> to a full path under <paramref name="basePath"/> without touching the
    /// file system, or returns null when the source is not a relative path that stays inside it.
    /// </summary>
    public static string? Resolve(string? basePath, string src) =>
        TryResolve(basePath, src, out var full, out _) ? full : null;

    private static bool TryResolve(string? basePath, string src, out string full, out string baseFull)
    {
        full = baseFull = string.Empty;
        if (basePath is not { Length: > 0 } || src.Length == 0)
        {
            return false;
        }

        // Rooted paths, a leading slash or backslash, and any colon are refused on every OS. The colon
        // covers drive letters, URI schemes, device prefixes and NTFS alternate streams.
        if (Path.IsPathRooted(src) || src[0] is '\\' or '/' || src.Contains(':', StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            // GetFullPath leaves \\?\ paths unnormalized, so ".." in the source would survive the
            // prefix check below. The base is turned into its ordinary form first.
            baseFull = Path.GetFullPath(StripExtendedPrefix(basePath));
            if (!Path.EndsInDirectorySeparator(baseFull))
            {
                baseFull += Path.DirectorySeparatorChar;
            }

            full = Path.GetFullPath(Path.Combine(baseFull, src));

            // Windows paths compare case-insensitively; directories with per-directory case
            // sensitivity enabled are not distinguished.
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return full.Length > baseFull.Length && full.StartsWith(baseFull, comparison);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException or SecurityException)
        {
            return false;
        }
    }

    /// <summary>Reads the file <paramref name="src"/> names under <paramref name="basePath"/>, or returns null.</summary>
    public static byte[]? TryRead(string? basePath, string src)
    {
        if (!TryResolve(basePath, src, out var full, out var baseFull))
        {
            return null;
        }

        try
        {
            // Every entry below the base must be a plain directory or file: a symbolic link or junction
            // could point anywhere. OneDrive placeholders and deduplicated files are reparse points too.
            // The base itself is not checked; a base directory under a link is the caller's choice.
            for (var entry = full; entry.Length > baseFull.Length; entry = Path.GetDirectoryName(entry)!)
            {
                if (File.GetAttributes(entry).HasFlag(FileAttributes.ReparsePoint))
                {
                    return null;
                }
            }

            // Empty files are refused before opening, which also keeps FIFOs (length 0) from blocking
            // the open.
            var info = new FileInfo(full);
            if (!info.Exists
                || (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0
                || info.Length is <= 0 or > MaxBytes)
            {
                return null;
            }

            // The checks above go by path, so a link swapped in between them and this open is still
            // followed. That needs write access to the base directory, which already decides what the
            // document shows. The size is checked again on the open handle and the read is bounded.
            using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
            var length = stream.Length;
            if (length is <= 0 or > MaxBytes)
            {
                return null;
            }

            var bytes = new byte[length];
            var read = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            if (read != bytes.Length || stream.ReadByte() != -1)
            {
                return null; // the file changed size while it was read
            }

            return bytes;
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException
                                      or NotSupportedException or SecurityException)
        {
            return null;
        }
    }

    private static string StripExtendedPrefix(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return path;
        }

        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            return @"\\" + path[8..];
        }

        return path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
    }
}
