using System.IO.Enumeration;
using Charta.Fonts;
using Charta.Reading;

namespace Charta.FontDiscovery;

/// <summary>
/// Resolves family names to font faces. Explicitly registered fonts always win — the documented,
/// reproducible path for servers and containers. System discovery is the interactive fallback and
/// scans lazily on first use.
/// </summary>
internal sealed class FontRegistry
{
    private static readonly string[] FontExtensions = [".ttf", ".ttc", ".otf"];

    private readonly List<FontFace> _registered = [];
    private readonly object _gate = new();
    private List<FontFace>? _system;
    private readonly bool _useSystemFonts;
    private readonly LruCache<(string Family, int Weight, bool Italic), FontFace?> _resolved = new(ResolutionCacheCapacity, ResolutionKeyComparer.Instance);
    private readonly HashSet<FontFace> _unloadable = [];

    /// <summary>How many directory levels below each font directory the system scan descends.</summary>
    internal const int MaxScanDepth = 32;

    /// <summary>The most (family, weight, italic) resolutions <see cref="ResolveCovering"/> keeps.</summary>
    internal const int ResolutionCacheCapacity = 256;

    public FontRegistry(bool useSystemFonts = true) => _useSystemFonts = useSystemFonts;

    /// <summary>The number of resolutions currently cached (at most <see cref="ResolutionCacheCapacity"/>).</summary>
    internal int CachedResolutionCount
    {
        get
        {
            lock (_gate)
            {
                return (int)_resolved.TotalSize;
            }
        }
    }

    /// <summary>Registers every face in the given font data. Returns the faces found.</summary>
    public IReadOnlyList<FontFace> Register(ReadOnlyMemory<byte> fontData)
    {
        var faces = FontScanner.Scan(fontData);
        lock (_gate)
        {
            _registered.AddRange(faces);
            _resolved.Clear();
        }

        return faces;
    }

    public IReadOnlyList<FontFace> Register(string path)
    {
        var faces = FontScanner.Scan(File.ReadAllBytes(path), path);
        lock (_gate)
        {
            _registered.AddRange(faces);
            _resolved.Clear();
        }

        return faces;
    }

    /// <summary>
    /// Removes every registered face of <paramref name="familyName"/>, matched case-insensitively as
    /// <see cref="Resolve"/> matches it, and clears the resolution cache. System faces are not affected. Returns
    /// whether any face was removed.
    /// </summary>
    internal bool Unregister(string familyName)
    {
        ArgumentNullException.ThrowIfNull(familyName);
        lock (_gate)
        {
            Predicate<FontFace> matches = face => string.Equals(face.FamilyName, familyName, StringComparison.OrdinalIgnoreCase);
            var removed = _registered.FindAll(matches);
            _registered.RemoveAll(matches);
            _unloadable.ExceptWith(removed);
            _resolved.Clear();
            return removed.Count > 0;
        }
    }

    /// <summary>
    /// Finds the best face for a family: exact family match, then nearest weight and italic agreement.
    /// Registered faces are searched before system faces. Returns null when nothing matches —
    /// the caller decides the fallback policy (diagnostic, chain, or error).
    /// </summary>
    public FontFace? Resolve(string familyName, int weight = 400, bool italic = false)
    {
        lock (_gate)
        {
            return ResolveIn(_registered, familyName, weight, italic)
                ?? (_useSystemFonts ? ResolveIn(SystemFaces(), familyName, weight, italic) : null);
        }
    }

    /// <summary>
    /// The face of the first family in <paramref name="families"/> (list order) that resolves and whose cmap maps
    /// <paramref name="codepoint"/> — per-character fallback. Each family resolves as <see cref="Resolve"/> does (nearest
    /// weight, then italic agreement). The result per (family, weight, italic), with the family compared
    /// case-insensitively as <see cref="Resolve"/> does, is cached until the registered fonts next change, in an LRU cache of
    /// <see cref="ResolutionCacheCapacity"/> entries (the registry is process-wide). A face whose font data cannot be
    /// loaded or parsed counts as not covering, and the failure is remembered for that face, so it is not retried on
    /// every call. Returns null when no family covers the codepoint.
    /// </summary>
    public FontFace? ResolveCovering(IReadOnlyList<string> families, int codepoint, int weight = 400, bool italic = false)
    {
        ArgumentNullException.ThrowIfNull(families);
        foreach (var family in families)
        {
            if (ResolveCached(family, weight, italic) is { } face && Covers(face, codepoint))
            {
                return face;
            }
        }

        return null;
    }

    private FontFace? ResolveCached(string family, int weight, bool italic)
    {
        lock (_gate)
        {
            var key = (family, weight, italic);
            if (!_resolved.TryGet(key, out var face))
            {
                face = ResolveIn(_registered, family, weight, italic)
                    ?? (_useSystemFonts ? ResolveIn(SystemFaces(), family, weight, italic) : null);
                _resolved.Add(key, face, 1);
            }

            return face;
        }
    }

    private bool Covers(FontFace face, int codepoint)
    {
        lock (_gate)
        {
            if (_unloadable.Contains(face))
            {
                return false;
            }
        }

        try
        {
            return face.GetParsedFont().MapCodepoint(codepoint) != 0;
        }
        catch (Exception ex) when (ex is FontFormatException or IOException or UnauthorizedAccessException)
        {
            lock (_gate)
            {
                // A face unregistered meanwhile is not remembered: nothing will ask about it again.
                if (_registered.Contains(face) || (_system?.Contains(face) ?? false))
                {
                    _unloadable.Add(face);
                }
            }

            return false;
        }
    }

    /// <summary>(family, weight, italic) keys with the family compared ordinal-ignore-case, as <see cref="ResolveIn"/> matches it.</summary>
    private sealed class ResolutionKeyComparer : IEqualityComparer<(string Family, int Weight, bool Italic)>
    {
        public static readonly ResolutionKeyComparer Instance = new();

        public bool Equals((string Family, int Weight, bool Italic) x, (string Family, int Weight, bool Italic) y) =>
            string.Equals(x.Family, y.Family, StringComparison.OrdinalIgnoreCase) && x.Weight == y.Weight && x.Italic == y.Italic;

        public int GetHashCode((string Family, int Weight, bool Italic) obj) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Family), obj.Weight, obj.Italic);
    }

    /// <summary>Best registered face regardless of family — the default when no family was requested.</summary>
    public FontFace? ResolveAnyRegistered(int weight = 400, bool italic = false)
    {
        lock (_gate)
        {
            FontFace? best = null;
            var bestScore = int.MinValue;
            foreach (var face in _registered)
            {
                if (!face.HasTrueTypeOutlines)
                {
                    continue;
                }

                var score = Score(face, weight, italic);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = face;
                }
            }

            return best;
        }
    }

    private static FontFace? ResolveIn(List<FontFace> faces, string familyName, int weight, bool italic)
    {
        FontFace? best = null;
        var bestScore = int.MinValue;
        foreach (var face in faces)
        {
            if (!face.HasTrueTypeOutlines || !string.Equals(face.FamilyName, familyName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var score = Score(face, weight, italic);
            if (score > bestScore)
            {
                bestScore = score;
                best = face;
            }
        }

        return best;
    }

    /// <summary>
    /// Nearest weight wins; italic agreement breaks ties. The ×8 keeps weight the primary axis so
    /// even a one-point weight difference outranks an italic match — matching CSS's nearest-weight rule.
    /// </summary>
    private static int Score(FontFace face, int weight, bool italic) =>
        (face.IsItalic == italic ? 1 : 0) - (Math.Abs(face.Weight - weight) * 8);

    private List<FontFace> SystemFaces()
    {
        if (_system is not null)
        {
            return _system;
        }

        _system = ScanDirectories(SystemFontDirectories.Get());
        return _system;
    }

    /// <summary>
    /// Every face in the font files under <paramref name="directories"/>, searched recursively up to
    /// <see cref="MaxScanDepth"/> levels. Subdirectories that cannot be read are skipped, and linked files (symbolic
    /// links) are read, but linked directories (symbolic links, junctions) are not entered, so one unreadable entry
    /// neither ends the scan nor sends it in a loop.
    /// </summary>
    internal static List<FontFace> ScanDirectories(IEnumerable<string> directories)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = 0,
            MaxRecursionDepth = MaxScanDepth,
        };

        var faces = new List<FontFace>();
        foreach (var directory in directories)
        {
            try
            {
                foreach (var file in EnumerateFiles(directory, options))
                {
                    if (!FontExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    try
                    {
                        faces.AddRange(FontScanner.Scan(File.ReadAllBytes(file), file));
                    }
                    catch (IOException)
                    {
                    }
                    catch (UnauthorizedAccessException)
                    {
                    }
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        return faces;
    }

    /// <summary>Files under <paramref name="directory"/>, entering subdirectories that are not links.</summary>
    private static FileSystemEnumerable<string> EnumerateFiles(string directory, EnumerationOptions options) =>
        new(directory, static (ref FileSystemEntry entry) => entry.ToSpecifiedFullPath(), options)
        {
            ShouldIncludePredicate = static (ref FileSystemEntry entry) => !entry.IsDirectory,
            ShouldRecursePredicate = static (ref FileSystemEntry entry) => (entry.Attributes & FileAttributes.ReparsePoint) == 0,
        };
}
