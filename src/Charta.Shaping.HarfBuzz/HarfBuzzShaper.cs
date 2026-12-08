using System.Runtime.CompilerServices;
using Charta.Fonts;
using HarfBuzzSharp;

namespace Charta.Shaping.HarfBuzz;

/// <summary>
/// Full OpenType shaping via HarfBuzz: cursive joining and contextual forms (Arabic, Syriac),
/// reordering (Indic), ligatures, and mark positioning. Fonts are set to their em scale so advances
/// and offsets come back in font units, matching Charta's glyph model. HarfBuzz objects are cached
/// per font since parsing and face creation are the expensive parts; the cache does not keep a font
/// alive, and the native handles are released once the font is collected.
/// </summary>
internal sealed class HarfBuzzShaper : ITextShaper
{
    private readonly ConditionalWeakTable<SfntFont, HarfBuzzFont> _fonts = new();

    public bool SupportsComplexScript => true;

    public IReadOnlyList<ShaperGlyph> Shape(SfntFont font, string text, ShaperDirection direction)
    {
        if (text.Length == 0)
        {
            return [];
        }

        var hb = _fonts.GetValue(font, static f => new HarfBuzzFont(f));

        using var buffer = new global::HarfBuzzSharp.Buffer();
        buffer.AddUtf16(text);
        buffer.GuessSegmentProperties(); // script + language from the text
        buffer.Direction = direction == ShaperDirection.RightToLeft ? Direction.RightToLeft : Direction.LeftToRight;

        hb.Font.Shape(buffer);

        var infos = buffer.GlyphInfos;
        var positions = buffer.GlyphPositions;
        var count = infos.Length;
        var glyphs = new ShaperGlyph[count];
        var clusterEnds = ClusterEnds(infos, direction, text.Length);

        for (var i = 0; i < count; i++)
        {
            var gid = (ushort)infos[i].Codepoint; // after shaping, Codepoint is the glyph id
            var clusterStart = (int)infos[i].Cluster;
            var clusterLength = clusterEnds[i] - clusterStart;

            var advance = positions[i].XAdvance;
            var natural = font.AdvanceWidth(gid);
            glyphs[i] = new ShaperGlyph(
                gid,
                advance - natural,
                positions[i].XOffset,
                positions[i].YOffset,
                clusterStart,
                clusterLength);
        }

        GC.KeepAlive(hb);
        return glyphs;
    }

    /// <summary>
    /// Source-text offset where each glyph's cluster ends: the nearest different cluster value in the
    /// reading direction, or the text length. Output is visual order: for RTL, cluster values decrease
    /// as the index increases. Each glyph reuses its neighbor's answer, so this is one linear pass.
    /// </summary>
    internal static int[] ClusterEnds(GlyphInfo[] infos, ShaperDirection direction, int textLength)
    {
        var ends = new int[infos.Length];
        if (direction == ShaperDirection.RightToLeft)
        {
            for (var i = 0; i < infos.Length; i++)
            {
                ends[i] = i == 0 ? textLength
                    : infos[i - 1].Cluster != infos[i].Cluster ? (int)infos[i - 1].Cluster
                    : ends[i - 1];
            }
        }
        else
        {
            for (var i = infos.Length - 1; i >= 0; i--)
            {
                ends[i] = i == infos.Length - 1 ? textLength
                    : infos[i + 1].Cluster != infos[i].Cluster ? (int)infos[i + 1].Cluster
                    : ends[i + 1];
            }
        }

        return ends;
    }

    /// <summary>
    /// A parsed HarfBuzz font scaled to font units. Cached for the lifetime of its SfntFont; the native
    /// handles are released when the SfntFont (and with it this entry) is collected.
    /// </summary>
    internal sealed class HarfBuzzFont : IDisposable
    {
        private byte[] _data = []; // pinned for the blob's lifetime so HarfBuzz's pointer stays valid
        private System.Runtime.InteropServices.GCHandle _handle;
        private Blob? _blob;
        private Face? _face;
        private global::HarfBuzzSharp.Font? _font;

        public global::HarfBuzzSharp.Font Font => _font!;

        /// <param name="font">The font to wrap.</param>
        /// <param name="afterFace">Runs once the face exists, before the font is created; lets tests exercise a failing construction.</param>
        internal HarfBuzzFont(SfntFont font, Action? afterFace = null)
        {
            try
            {
                Create(font, afterFace);
            }
            catch
            {
                // The finalizer still runs for a half-built object; release what exists now.
                Release();
                throw;
            }
        }

        private void Create(SfntFont font, Action? afterFace)
        {
            // Retain and pin the font bytes: HarfBuzz keeps a pointer into this memory, so it must
            // not move or be collected. A dangling pointer here is a native crash (seen only under
            // GC pressure on some runners), so ownership is explicit rather than left to Blob copies.
            _data = font.RawData.ToArray();
            _handle = System.Runtime.InteropServices.GCHandle.Alloc(_data, System.Runtime.InteropServices.GCHandleType.Pinned);
            _blob = new Blob(_handle.AddrOfPinnedObject(), _data.Length, MemoryMode.ReadOnly);
            _face = new Face(_blob, (uint)font.CollectionIndex);
            _face.UnitsPerEm = font.UnitsPerEm;
            afterFace?.Invoke();
            _font = new global::HarfBuzzSharp.Font(_face);
            _font.SetScale(font.UnitsPerEm, font.UnitsPerEm); // advances/offsets in font units
            _font.SetFunctionsOpenType();
        }

        ~HarfBuzzFont() => Release();

        public void Dispose()
        {
            Release();
            GC.SuppressFinalize(this);
        }

        private void Release()
        {
            _font?.Dispose();
            _face?.Dispose();
            _blob?.Dispose();
            _font = null;
            _face = null;
            _blob = null;
            if (_handle.IsAllocated)
            {
                _handle.Free();
            }
        }
    }
}
