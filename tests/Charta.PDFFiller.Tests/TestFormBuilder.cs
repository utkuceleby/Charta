using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Charta.Encryption;
using Charta.Reading;

namespace Charta.PDFFiller.Tests;

/// <summary>
/// Builds raw AcroForm PDFs for the filler tests: a classic cross-reference table with real byte offsets, one or more
/// pages (each with a MediaBox and an optional /Rotate), and an /AcroForm with /Fields, /DR (/Helv and /ZaDb) and /DA.
/// <para>
/// Fields are added by their partial name; <c>parent</c> names a node added earlier by its full name (the partial names
/// joined with dots, which is only the lookup key here: the hierarchy is always written through /Kids and /Parent).
/// Every PDF string is written as a hex string, so any text round-trips; text strings use the PDFDocEncoding bytes for
/// printable ASCII and UTF-16BE with a BOM otherwise (ISO 32000-2 §7.9.2.2).
/// </para>
/// <para>
/// <b>Encryption passthrough</b> (<see cref="WithEncryptionFrom"/>): the /Encrypt dictionary and /ID of an existing
/// encrypted fixture are copied into the new file, and every string and stream the builder writes is encrypted with that
/// fixture's own security handler (the core's <see cref="StandardDecryptor.EncryptData"/>, using each object's number),
/// so the strings are decryptable and non-ASCII names and values work. Strings inside raw extra entries
/// (<see cref="WithCatalogEntry"/>, <see cref="WithAcroFormEntry"/>, <c>rawExtra</c>) are written verbatim and are NOT
/// encrypted. The /Contents of a signature dictionary is raw hex by design and is never encrypted (§7.6.2). An AES
/// handler uses a random IV, so the output of an AES build differs between runs.
/// </para>
/// </summary>
internal sealed class TestFormBuilder
{
    private const string Helvetica = "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>";
    private const string ZapfDingbats = "<< /Type /Font /Subtype /Type1 /BaseFont /ZapfDingbats >>";
    private const string AcroFormPlaceholder = "\u0003";
    private const string ByteRangePlaceholder = "/ByteRange [0 0000000000 0000000000 0000000000]";
    private const string SignaturePlaceholder = "0000000000000000000000000000000000000000000000000000000000000000";

    /// <summary>Field flag bits (ISO 32000-2 §12.7.5.1 Table 226, §12.7.5.2 Table 228, §12.7.5.3 Table 230, §12.7.5.4 Table 232).</summary>
    internal static class Flags
    {
        public const int ReadOnly = 1;
        public const int Required = 2;
        public const int NoExport = 4;
        public const int Multiline = 1 << 12;
        public const int Password = 1 << 13;
        public const int NoToggleToOff = 1 << 14;
        public const int Radio = 1 << 15;
        public const int PushButton = 1 << 16;
        public const int Combo = 1 << 17;
        public const int Edit = 1 << 18;
        public const int MultiSelect = 1 << 21;
        public const int DoNotSpellCheck = 1 << 22;
        public const int DoNotScroll = 1 << 23;
        public const int Comb = 1 << 24;
    }

    private readonly List<(double Width, double Height, int Rotate)> _pages = [];
    private readonly List<Node> _nodes = [];
    private readonly Dictionary<string, Node> _byKey = new(StringComparer.Ordinal);
    private readonly List<string> _catalogExtras = [];
    private readonly List<string> _acroFormExtras = [];
    private readonly List<(string Key, string Body, byte[]? Stream)> _catalogObjects = [];
    private readonly List<(string Key, string Body, byte[]? Stream)> _acroFormObjects = [];
    private byte[]? _encryptionSource;
    private string _encryptionPassword = string.Empty;
    private bool _hasSignedField;
    private IPdfSigner? _realSigner;
    private int? _docMdpP;
    private int _signatureNumber;

    /// <summary>Starts a document whose first page has the given size and rotation.</summary>
    public TestFormBuilder(double width = 612, double height = 792, int rotate = 0) =>
        _pages.Add((width, height, rotate));

    /// <summary>The /DA of the AcroForm; null omits it.</summary>
    public string? DefaultAppearance { get; set; } = "/Helv 0 Tf 0 g";

    /// <summary>False omits the AcroForm /DR, as many real producers do (the /DA font is then not resolvable).</summary>
    public bool IncludeDefaultResources { get; set; } = true;

    /// <summary>True writes /NeedAppearances true.</summary>
    public bool NeedAppearances { get; set; }

    /// <summary>The AcroForm /SigFlags; null omits it (a signed field written by <see cref="AddSignatureField"/> then gets 3).</summary>
    public int? SigFlags { get; set; }

    /// <summary>False leaves the catalog without an /AcroForm (a document with no form).</summary>
    public bool IncludeAcroForm { get; set; } = true;

    /// <summary>
    /// True writes the catalog as a direct dictionary in the trailer's /Root (ISO 32000-2 §7.5.5 requires an indirect
    /// one; the reader accepts both). Object 1 is then a free entry.
    /// </summary>
    public bool DirectRoot { get; set; }

    /// <summary>
    /// With <see cref="DirectRoot"/>: writes the /AcroForm dictionary inline in the trailer's catalog too, so neither has
    /// an object a change could be marked on. Ignored without <see cref="DirectRoot"/>.
    /// </summary>
    public bool DirectAcroForm { get; set; }

    /// <summary>The header version, e.g. "1.7".</summary>
    public string Version { get; set; } = "1.7";

    /// <summary>Adds a page and returns its index (the value of the <c>page</c> parameters).</summary>
    public int AddPage(double width = 612, double height = 792, int rotate = 0)
    {
        _pages.Add((width, height, rotate));
        return _pages.Count - 1;
    }

    /// <summary>Adds a raw entry to the catalog dictionary, e.g. <c>/Perms &lt;&lt; /UR3 6 0 R &gt;&gt;</c>. Not encrypted.</summary>
    public TestFormBuilder WithCatalogEntry(string rawEntry)
    {
        _catalogExtras.Add(rawEntry);
        return this;
    }

    /// <summary>Adds a raw entry to the AcroForm dictionary, e.g. <c>/XFA [(template) 9 0 R]</c>. Not encrypted.</summary>
    public TestFormBuilder WithAcroFormEntry(string rawEntry)
    {
        _acroFormExtras.Add(rawEntry);
        return this;
    }

    /// <summary>
    /// Adds a catalog entry <c>/key n 0 R</c> whose value is a new indirect object: a stream with <paramref name="stream"/>
    /// as its data (e.g. an XMP /Metadata stream), else the dictionary <paramref name="body"/> (e.g. an indirect /Perms).
    /// The stream data is encrypted like every other stream of an encrypted build.
    /// </summary>
    public TestFormBuilder WithCatalogObject(string key, string body, byte[]? stream = null)
    {
        _catalogObjects.Add((key, body, stream));
        return this;
    }

    /// <summary>Adds an AcroForm entry <c>/key n 0 R</c> whose value is a new indirect object, e.g. an /XFA stream; see <see cref="WithCatalogObject"/>.</summary>
    public TestFormBuilder WithAcroFormObject(string key, string body, byte[]? stream = null)
    {
        _acroFormObjects.Add((key, body, stream));
        return this;
    }

    /// <summary>
    /// Makes the output an encrypted file: copies the /Encrypt dictionary and /ID of <paramref name="encryptedPdf"/> (one
    /// of the pypdf fixtures) and encrypts every string and stream written with that file's security handler. See the
    /// class remarks for what stays unencrypted.
    /// </summary>
    public TestFormBuilder WithEncryptionFrom(byte[] encryptedPdf, string password = "")
    {
        _encryptionSource = encryptedPdf;
        _encryptionPassword = password;
        return this;
    }

    /// <summary>Adds a non-terminal node (no widget) that children name as their <c>parent</c>; <c>ft</c>, <c>ff</c>, <c>value</c> and <c>da</c> are inheritable attributes. Returns its full name.</summary>
    public string AddNode(string partialName, string? parent = null, string? ft = null, int? ff = null, string? value = null, string? da = null, string? rawExtra = null)
    {
        var node = NewNode(partialName, parent);
        node.Entries = ctx =>
        {
            var sb = new StringBuilder();
            sb.Append(Ctx.Text("T", partialName));
            if (ft is not null)
            {
                sb.Append(" /FT ").Append(Ctx.Name(ft));
            }

            if (ff is not null)
            {
                sb.Append(" /Ff ").Append(ff.Value.ToString(CultureInfo.InvariantCulture));
            }

            if (value is not null)
            {
                sb.Append(Ctx.Text("V", value));
            }

            if (da is not null)
            {
                sb.Append(Ctx.Text("DA", da));
            }

            return sb.Append(' ').Append(rawExtra).ToString();
        };
        return node.Key;
    }

    /// <summary>Adds a field from raw dictionary entries (no /T is added unless <paramref name="partialName"/> is given); with a rect it is a merged field/widget.</summary>
    public string AddRawField(string? partialName, string rawEntries, double[]? rect = null, string? parent = null, int page = 0)
    {
        var node = NewNode(partialName ?? string.Empty, parent, partialName is null);
        node.Entries = ctx =>
        {
            var sb = new StringBuilder();
            if (partialName is not null)
            {
                sb.Append(Ctx.Text("T", partialName));
            }

            return sb.Append(' ').Append(rawEntries).Append(rect is null ? string.Empty : " /Rect " + Rect(rect)).ToString();
        };
        if (rect is not null)
        {
            node.Page = page;
        }

        return node.Key;
    }

    /// <summary>Adds a text field (/FT /Tx). <paramref name="moreRects"/> adds further widgets of the same field.</summary>
    public string AddTextField(string partialName, double[] rect, string? da = null, string? value = null, int flags = 0, int? maxLen = null, string? parent = null, int page = 0, string? tooltip = null, string? rawExtra = null, string? defaultValue = null, double[][]? moreRects = null)
    {
        string Entries(Ctx ctx)
        {
            var sb = new StringBuilder("/FT /Tx");
            AppendCommon(sb, ctx, partialName, flags, tooltip, da);
            if (value is not null)
            {
                sb.Append(Ctx.Text("V", value));
            }

            if (defaultValue is not null)
            {
                sb.Append(Ctx.Text("DV", defaultValue));
            }

            if (maxLen is not null)
            {
                sb.Append(" /MaxLen ").Append(maxLen.Value.ToString(CultureInfo.InvariantCulture));
            }

            return sb.Append(' ').Append(rawExtra).ToString();
        }

        return moreRects is null
            ? AddMerged(partialName, parent, page, rect, Entries)
            : AddWithKids(partialName, parent, Entries, [(page, rect), .. moreRects.Select(r => (page, r))], null);
    }

    /// <summary>Adds a check box. The widget's /AP /N and /D define <paramref name="onState"/> and /Off; /V and /AS follow <paramref name="isChecked"/>.</summary>
    public string AddCheckBox(string partialName, double[] rect, string onState = "Yes", bool isChecked = false, int flags = 0, string? parent = null, int page = 0, string? tooltip = null, string? rawExtra = null)
    {
        string Entries(Ctx ctx)
        {
            var sb = new StringBuilder("/FT /Btn");
            AppendCommon(sb, ctx, partialName, flags, tooltip, "/ZaDb 0 Tf 0 g");
            sb.Append(" /V ").Append(isChecked ? Ctx.Name(onState) : "/Off");
            sb.Append(" /AS ").Append(isChecked ? Ctx.Name(onState) : "/Off");
            sb.Append(" /MK <<" + Ctx.Text("CA", "4") + " >> ").Append(ButtonAppearance(ctx, rect, onState, "4"));
            return sb.Append(' ').Append(rawExtra).ToString();
        }

        return AddMerged(partialName, parent, page, rect, Entries);
    }

    /// <summary>
    /// Adds a radio group: a non-terminal-looking /Btn field (the radio flag is set for you) whose /Kids are one widget per
    /// button, each with its own on-state. <paramref name="selected"/> is the on-state name that is on, or null for none.
    /// <paramref name="opt"/> writes the group /Opt (export values by widget index, for on-states that are indices).
    /// </summary>
    public string AddRadioGroup(string partialName, IReadOnlyList<(string OnState, double[] Rect)> buttons, string? selected = null, int flags = 0, string? parent = null, int page = 0, string? tooltip = null, string[]? opt = null, string? rawExtra = null)
    {
        string Entries(Ctx ctx)
        {
            var sb = new StringBuilder("/FT /Btn");
            AppendCommon(sb, ctx, partialName, flags | Flags.Radio, tooltip, null);
            sb.Append(" /V ").Append(selected is null ? "/Off" : Ctx.Name(selected));
            if (opt is not null)
            {
                sb.Append(" /Opt [").Append(string.Concat(opt.Select(o => Ctx.Text(null, o)))).Append(" ]");
            }

            return sb.Append(' ').Append(rawExtra).ToString();
        }

        string WidgetEntries(Ctx ctx, int index)
        {
            var (onState, rect) = buttons[index];
            var on = selected == onState;
            return $"/AS {(on ? Ctx.Name(onState) : "/Off")} /MK <<{Ctx.Text("CA", "l")} >> {ButtonAppearance(ctx, rect, onState, "l")}";
        }

        return AddWithKids(partialName, parent, Entries, buttons.Select(b => (page, b.Rect)).ToList(), WidgetEntries);
    }

    /// <summary>Adds a combo box (<paramref name="combo"/>) or list box. An option whose export value equals its display text is written as a plain string, otherwise as an [export display] pair.</summary>
    public string AddChoice(string partialName, double[] rect, IReadOnlyList<(string Export, string Display)> options, bool combo = false, string[]? selected = null, string? da = null, int flags = 0, string? parent = null, int page = 0, string? tooltip = null, string? rawExtra = null)
    {
        string Entries(Ctx ctx)
        {
            var sb = new StringBuilder("/FT /Ch");
            AppendCommon(sb, ctx, partialName, combo ? flags | Flags.Combo : flags, tooltip, da);
            sb.Append(" /Opt [");
            foreach (var (export, display) in options)
            {
                sb.Append(export == display
                    ? Ctx.Text(null, export)
                    : " [" + Ctx.Text(null, export) + Ctx.Text(null, display) + " ]");
            }

            sb.Append(" ]");
            if (selected is { Length: > 0 })
            {
                if (selected.Length == 1 && (flags & Flags.MultiSelect) == 0)
                {
                    sb.Append(Ctx.Text("V", selected[0]));
                }
                else
                {
                    sb.Append(" /V [").Append(string.Concat(selected.Select(s => Ctx.Text(null, s)))).Append(" ]");
                }

                var indices = selected
                    .Select(s => options.ToList().FindIndex(o => o.Export == s))
                    .Where(i => i >= 0)
                    .OrderBy(i => i)
                    .Select(i => i.ToString(CultureInfo.InvariantCulture));
                sb.Append(" /I [").Append(string.Join(' ', indices)).Append(" ]");
            }

            return sb.Append(' ').Append(rawExtra).ToString();
        }

        return AddMerged(partialName, parent, page, rect, Entries);
    }

    /// <summary>Adds a choice field whose options have equal export values and display texts.</summary>
    public string AddChoice(string partialName, double[] rect, string[] options, bool combo = false, string[]? selected = null, string? da = null, int flags = 0, string? parent = null, int page = 0, string? tooltip = null, string? rawExtra = null) =>
        AddChoice(partialName, rect, options.Select(o => (o, o)).ToList(), combo, selected, da, flags, parent, page, tooltip, rawExtra);

    /// <summary>Adds a push button (the push-button flag is set for you) with an optional caption (/MK /CA).</summary>
    public string AddPushButton(string partialName, double[] rect, string? caption = null, int flags = 0, string? da = null, string? parent = null, int page = 0, string? tooltip = null, string? rawExtra = null)
    {
        string Entries(Ctx ctx)
        {
            var sb = new StringBuilder("/FT /Btn");
            AppendCommon(sb, ctx, partialName, flags | Flags.PushButton, tooltip, da);
            if (caption is not null)
            {
                sb.Append(" /MK << ").Append(Ctx.Text("CA", caption)).Append(" >>");
            }

            return sb.Append(' ').Append(rawExtra).ToString();
        }

        return AddMerged(partialName, parent, page, rect, Entries);
    }

    /// <summary>
    /// Adds a signature field; <paramref name="signed"/> gives it a /V pointing at a /Sig dictionary with a dummy
    /// /ByteRange and /Contents. <paramref name="signatureExtra"/> is written verbatim into that /Sig dictionary (e.g. a
    /// /Reference array); <paramref name="rawExtra"/> into the field dictionary (e.g. a /Lock).
    /// </summary>
    public string AddSignatureField(string partialName, double[] rect, bool signed = false, int flags = 0, string? parent = null, int page = 0, string? tooltip = null, string? rawExtra = null, string? signatureExtra = null)
    {
        _hasSignedField |= signed;

        string Entries(Ctx ctx)
        {
            var sb = new StringBuilder("/FT /Sig");
            AppendCommon(sb, ctx, partialName, flags, tooltip, null);
            if (signed)
            {
                var signature = ctx.Allocate(
                    "<< /Type /Sig /Filter /Adobe.PPKLite /SubFilter /adbe.pkcs7.detached "
                    + (_realSigner is null
                        ? "/ByteRange [0 0 0 0] /Contents <" + SignaturePlaceholder + ">"
                        : ByteRangePlaceholder + " /Contents <" + new string('0', 2 * _realSigner.ReserveBytes) + ">")
                    + (_docMdpP is { } p
                        ? " /Reference [<< /Type /SigRef /TransformMethod /DocMDP /TransformParams << /Type /TransformParams /P " + p.ToString(CultureInfo.InvariantCulture) + " /V /1.2 >> >>]"
                        : string.Empty)
                    + " " + signatureExtra + " >>");
                _signatureNumber = signature;
                sb.Append(" /V ").Append(signature.ToString(CultureInfo.InvariantCulture)).Append(" 0 R");
            }

            return sb.Append(' ').Append(rawExtra).ToString();
        }

        return AddMerged(partialName, parent, page, rect, Entries);
    }

    /// <summary>
    /// Makes the signed field of <see cref="AddSignatureField"/> carry a REAL signature instead of the dummy one: the /Sig
    /// is written with a fixed-width /ByteRange placeholder and a zeroed /Contents of <c>2 * ReserveBytes</c> hex digits;
    /// <see cref="Build"/> then locates both, patches /ByteRange in place to <c>[0 a b c]</c> (the gap is exactly the
    /// <c>&lt;...&gt;</c> hex string, ISO 32000-2 §12.8.1; the width is fixed, so no xref offset shifts), signs the covered
    /// bytes with <paramref name="signer"/> and writes the CMS, zero-padded, into /Contents. The signature covers the whole
    /// file (one revision), so a later incremental update leaves it verifiable. Exactly one signed field is supported.
    /// <para>
    /// Encryption passthrough works unchanged: the /Contents hex string and /ByteRange are never encrypted (§7.6.2) and the
    /// signature is computed over the final (encrypted) bytes.
    /// </para>
    /// </summary>
    public TestFormBuilder SignWithRealSignature(IPdfSigner signer)
    {
        _realSigner = signer ?? throw new ArgumentNullException(nameof(signer));
        return this;
    }

    /// <summary>
    /// Makes the signed field's signature a certification signature (ISO 32000-2 §12.8.2.2): its /Sig dictionary gets a
    /// /Reference entry with /TransformMethod /DocMDP and /TransformParams &lt;&lt; /P <paramref name="p"/> /V /1.2 &gt;&gt;
    /// (Table 257), and the catalog gets /Perms &lt;&lt; /DocMDP n 0 R &gt;&gt; naming that /Sig dictionary. Both are
    /// written before <see cref="SignWithRealSignature"/> signs, so a real signature covers them. Exactly one signed
    /// field is supported.
    /// </summary>
    public TestFormBuilder CertifyWithDocMdp(int p)
    {
        _docMdpP = p;
        return this;
    }

    /// <summary>
    /// Adds a widget annotation that is listed in the page's /Annots but reachable from no /AcroForm /Fields entry (an
    /// orphan, as some producers write). <paramref name="rawEntries"/> is written verbatim into the widget;
    /// <paramref name="parentBody"/>, when given, becomes a new indirect object the widget names as its /Parent (also
    /// not in /Fields), so attributes such as /FT and /V can be inherited from it.
    /// </summary>
    public string AddOrphanWidget(string rawEntries, double[] rect, string? parentBody = null, int page = 0)
    {
        var node = NewNode(string.Empty, null, widgetOnly: true);
        node.Page = page;
        node.Entries = ctx =>
        {
            var sb = new StringBuilder(rawEntries).Append(" /Rect ").Append(Rect(rect));
            if (parentBody is not null)
            {
                sb.Append(" /Parent ").Append(Ref(ctx.Allocate(parentBody)));
            }

            return sb.ToString();
        };
        return node.Key;
    }

    /// <summary>Writes the file.</summary>
    public byte[] Build()
    {
        StandardDecryptor? security = null;
        string? encryptBody = null;
        string? idArray = null;
        if (_encryptionSource is not null)
        {
            (encryptBody, idArray) = ExtractSecurity(_encryptionSource);
            using var stream = new MemoryStream(_encryptionSource);
            using var source = PdfDocumentReader.Open(stream, _encryptionPassword);
            security = source.Security ?? throw new InvalidOperationException("The encryption source is not encrypted.");
        }

        // Numbering: 1 catalog, 2 pages, then the page objects, the AcroForm and the field/widget nodes.
        var next = 3;
        var pageNumbers = Enumerable.Range(0, _pages.Count).Select(_ => next++).ToList();
        var acroFormNumber = IncludeAcroForm ? next++ : 0;
        foreach (var node in _nodes)
        {
            node.Number = next++;
        }

        var objects = new List<ObjectSpec>();
        var ctxFor = (int number) => new Ctx(number, security, objects, () => next++);

        // Fields and widgets.
        foreach (var node in _nodes)
        {
            var ctx = ctxFor(node.Number);
            var sb = new StringBuilder("<< ");
            if (node.IsWidget)
            {
                sb.Append("/Type /Annot /Subtype /Widget /F 4 ");
            }

            sb.Append(node.Entries!(ctx));
            if (node.Parent is not null)
            {
                sb.Append(" /Parent ").Append(Ref(node.Parent.Number));
            }

            if (node.Kids.Count > 0)
            {
                sb.Append(" /Kids [").Append(string.Join(' ', node.Kids.Select(k => Ref(k.Number)))).Append(']');
            }

            if (node.Page >= 0)
            {
                sb.Append(" /P ").Append(Ref(pageNumbers[node.Page]));
            }

            sb.Append(" >>");
            objects.Add(new ObjectSpec(node.Number, ctx.Finish(sb.ToString()), null));
        }

        // Catalog, pages tree, pages.
        var catalog = new StringBuilder("<< /Type /Catalog /Pages 2 0 R");
        if (IncludeAcroForm)
        {
            catalog.Append(" /AcroForm ").Append(DirectRoot && DirectAcroForm ? AcroFormPlaceholder : Ref(acroFormNumber));
        }

        foreach (var extra in _catalogExtras)
        {
            catalog.Append(' ').Append(extra);
        }

        if (_docMdpP is not null)
        {
            if (_signatureNumber == 0)
            {
                throw new InvalidOperationException("CertifyWithDocMdp needs a signed signature field (AddSignatureField with signed: true).");
            }

            catalog.Append(" /Perms << /DocMDP ").Append(Ref(_signatureNumber)).Append(" >>");
        }

        foreach (var (key, body, data) in _catalogObjects)
        {
            catalog.Append(" /").Append(key).Append(' ').Append(Ref(ctxFor(1).Allocate(body, data)));
        }

        string? directRoot = null;
        if (DirectRoot)
        {
            directRoot = catalog.Append(" >>").ToString();
        }
        else
        {
            objects.Add(new ObjectSpec(1, catalog.Append(" >>").ToString(), null));
        }

        objects.Add(new ObjectSpec(2, $"<< /Type /Pages /Kids [{string.Join(' ', pageNumbers.Select(Ref))}] /Count {_pages.Count.ToString(CultureInfo.InvariantCulture)} >>", null));
        for (var i = 0; i < _pages.Count; i++)
        {
            var (width, height, rotate) = _pages[i];
            var page = new StringBuilder($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {Num(width)} {Num(height)}] /Resources << >>");
            if (rotate != 0)
            {
                page.Append(" /Rotate ").Append(rotate.ToString(CultureInfo.InvariantCulture));
            }

            var annots = _nodes.Where(n => n.Page == i).Select(n => Ref(n.Number)).ToList();
            if (annots.Count > 0)
            {
                page.Append(" /Annots [").Append(string.Join(' ', annots)).Append(']');
            }

            objects.Add(new ObjectSpec(pageNumbers[i], page.Append(" >>").ToString(), null));
        }

        if (IncludeAcroForm)
        {
            var ctx = ctxFor(acroFormNumber);
            var form = new StringBuilder("<< /Fields [")
                .Append(string.Join(' ', _nodes.Where(n => n.Parent is null && !n.IsWidgetOnly).Select(n => Ref(n.Number))))
                .Append(']');
            if (DefaultAppearance is not null)
            {
                form.Append(Ctx.Text("DA", DefaultAppearance));
            }

            if (IncludeDefaultResources)
            {
                form.Append($" /DR << /Font << /Helv {Helvetica} /ZaDb {ZapfDingbats} >> >>");
            }

            if (NeedAppearances)
            {
                form.Append(" /NeedAppearances true");
            }

            var sigFlags = SigFlags ?? (_hasSignedField ? 3 : null);
            if (sigFlags is not null)
            {
                form.Append(" /SigFlags ").Append(sigFlags.Value.ToString(CultureInfo.InvariantCulture));
            }

            foreach (var extra in _acroFormExtras)
            {
                form.Append(' ').Append(extra);
            }

            foreach (var (key, body, data) in _acroFormObjects)
            {
                form.Append(" /").Append(key).Append(' ').Append(Ref(ctx.Allocate(body, data)));
            }

            var acroForm = ctx.Finish(form.Append(" >>").ToString());
            if (directRoot is not null && DirectAcroForm)
            {
                directRoot = directRoot.Replace(AcroFormPlaceholder, acroForm, StringComparison.Ordinal);
            }
            else
            {
                objects.Add(new ObjectSpec(acroFormNumber, acroForm, null));
            }
        }

        int? encryptNumber = null;
        if (encryptBody is not null)
        {
            encryptNumber = next++;
            objects.Add(new ObjectSpec(encryptNumber.Value, encryptBody, null));
        }

        var file = Serialize(Version, objects.OrderBy(o => o.Number).ToList(), next, encryptNumber, idArray, directRoot);
        return _realSigner is null ? file : SignInPlace(file, _realSigner);
    }

    /// <summary>Patches the /ByteRange placeholder and writes the signer's CMS into the zeroed /Contents (see <see cref="SignWithRealSignature"/>).</summary>
    private static byte[] SignInPlace(byte[] file, IPdfSigner signer)
    {
        var text = Encoding.Latin1.GetString(file);
        var range = text.IndexOf(ByteRangePlaceholder, StringComparison.Ordinal);
        if (range < 0 || text.IndexOf(ByteRangePlaceholder, range + 1, StringComparison.Ordinal) >= 0)
        {
            throw new InvalidOperationException("SignWithRealSignature needs exactly one signed signature field (AddSignatureField with signed: true).");
        }

        var open = text.IndexOf('<', range + ByteRangePlaceholder.Length);
        var close = text.IndexOf('>', open);
        var width = 2 * signer.ReserveBytes;
        if (close - open - 1 != width)
        {
            throw new InvalidOperationException("The /Contents placeholder does not have the reserved width.");
        }

        // [0 a b c]: the gap is the whole hex string including its angle brackets; the second range runs to the end of the file.
        var a = open;
        var b = close + 1;
        var c = file.Length - b;
        var patched = $"/ByteRange [0 {a.ToString("D10", CultureInfo.InvariantCulture)} {b.ToString("D10", CultureInfo.InvariantCulture)} {c.ToString("D10", CultureInfo.InvariantCulture)}]";
        if (patched.Length != ByteRangePlaceholder.Length)
        {
            throw new InvalidOperationException("The patched /ByteRange changed width.");
        }

        Encoding.Latin1.GetBytes(patched).CopyTo(file, range);

        var covered = new byte[a + c];
        Buffer.BlockCopy(file, 0, covered, 0, a);
        Buffer.BlockCopy(file, b, covered, a, c);
        var cms = signer.SignContent(covered);
        if (cms.Length > signer.ReserveBytes)
        {
            throw new InvalidOperationException("The signature does not fit the reserved /Contents.");
        }

        Encoding.ASCII.GetBytes(Convert.ToHexString(cms)).CopyTo(file, open + 1);
        return file;
    }

    private static byte[] Serialize(string version, List<ObjectSpec> objects, int size, int? encryptNumber, string? idArray, string? directRoot)
    {
        using var output = new MemoryStream();
        void Write(string text) => output.Write(Encoding.Latin1.GetBytes(text));
        var offsets = new long[size];

        Write($"%PDF-{version}\n");
        output.Write([(byte)'%', 0xE2, 0xE3, 0xCF, 0xD3, (byte)'\n']);
        foreach (var o in objects)
        {
            offsets[o.Number] = output.Position;
            if (o.Stream is null)
            {
                Write($"{o.Number.ToString(CultureInfo.InvariantCulture)} 0 obj\n{o.Body}\nendobj\n");
            }
            else
            {
                Write($"{o.Number.ToString(CultureInfo.InvariantCulture)} 0 obj\n{o.Body}\nstream\n");
                output.Write(o.Stream);
                Write("\nendstream\nendobj\n");
            }
        }

        var xref = output.Position;
        var table = new StringBuilder($"xref\n0 {size.ToString(CultureInfo.InvariantCulture)}\n0000000000 65535 f \n");
        for (var n = 1; n < size; n++)
        {
            table.Append(offsets[n] == 0
                ? "0000000000 00000 f \n"
                : offsets[n].ToString("D10", CultureInfo.InvariantCulture) + " 00000 n \n");
        }

        table.Append(CultureInfo.InvariantCulture, $"trailer\n<< /Size {size.ToString(CultureInfo.InvariantCulture)} /Root {directRoot ?? "1 0 R"}");
        if (encryptNumber is not null)
        {
            table.Append(" /Encrypt ").Append(Ref(encryptNumber.Value));
        }

        table.Append(" /ID ").Append(idArray ?? "[<54455354464F524D00000000000000A1> <54455354464F524D00000000000000A1>]");
        table.Append(" >>\nstartxref\n").Append(xref.ToString(CultureInfo.InvariantCulture)).Append("\n%%EOF\n");
        Write(table.ToString());
        return output.ToArray();
    }

    /// <summary>The raw /Encrypt dictionary text and /ID array of an encrypted fixture (the same borrowing the core's decryption tests use).</summary>
    private static (string EncryptBody, string IdArray) ExtractSecurity(byte[] pdf)
    {
        var text = Encoding.Latin1.GetString(pdf);
        var encryptNumber = Regex.Match(text, @"/Encrypt (\d+) 0 R").Groups[1].Value;
        var body = Regex.Match(text, $@"\n{encryptNumber} 0 obj\s*(<<.*?>>)\s*endobj", RegexOptions.Singleline).Groups[1].Value;
        var id = Regex.Match(text, @"/ID \[ ?(<[0-9a-fA-F]+>) ?(<[0-9a-fA-F]+>) ?\]").Value;
        if (body.Length == 0 || id.Length == 0)
        {
            throw new InvalidOperationException("No /Encrypt dictionary or /ID found in the encryption source.");
        }

        return (body, id[4..]);
    }

    private static void AppendCommon(StringBuilder sb, Ctx ctx, string partialName, int flags, string? tooltip, string? da)
    {
        sb.Append(Ctx.Text("T", partialName));
        if (flags != 0)
        {
            sb.Append(" /Ff ").Append(flags.ToString(CultureInfo.InvariantCulture));
        }

        if (tooltip is not null)
        {
            sb.Append(Ctx.Text("TU", tooltip));
        }

        if (da is not null)
        {
            sb.Append(Ctx.Text("DA", da));
        }
    }

    /// <summary>The /AP of one check box or radio widget: /N and /D with an on and an /Off stream (ZapfDingbats mark <paramref name="glyph"/>).</summary>
    private static string ButtonAppearance(Ctx ctx, double[] rect, string onState, string glyph)
    {
        var width = Math.Abs(rect[2] - rect[0]);
        var height = Math.Abs(rect[3] - rect[1]);
        var bbox = $"[0 0 {Num(width)} {Num(height)}]";
        var resources = $"/Resources << /Font << /ZaDb {ZapfDingbats} >> >>";
        int Stream(string content) => ctx.Allocate($"<< /Type /XObject /Subtype /Form /BBox {bbox} {resources} >>", Encoding.ASCII.GetBytes(content));

        var mark = $"q 0 g BT /ZaDb 10 Tf 1 2 Td ({glyph}) Tj ET Q";
        var down = $"q 0.75 g 0 0 {Num(width)} {Num(height)} re f Q ";
        var nOn = Stream(mark);
        var nOff = Stream("q Q");
        var dOn = Stream(down + mark);
        var dOff = Stream(down);
        var name = Ctx.Name(onState);
        return $"/AP << /N << {name} {Ref(nOn)} /Off {Ref(nOff)} >> /D << {name} {Ref(dOn)} /Off {Ref(dOff)} >> >>";
    }

    private Node NewNode(string partialName, string? parent, bool widgetOnly = false)
    {
        Node? parentNode = null;
        if (parent is not null && !_byKey.TryGetValue(parent, out parentNode))
        {
            throw new ArgumentException($"Unknown parent '{parent}'.", nameof(parent));
        }

        var key = widgetOnly ? $"#widget{_nodes.Count.ToString(CultureInfo.InvariantCulture)}" : parentNode is null ? partialName : parentNode.Key + "." + partialName;
        var node = new Node { Key = key, Parent = parentNode, IsWidgetOnly = widgetOnly };
        if (!_byKey.TryAdd(key, node))
        {
            throw new ArgumentException($"Duplicate field '{key}'.", nameof(partialName));
        }

        parentNode?.Kids.Add(node);
        _nodes.Add(node);
        return node;
    }

    private string AddMerged(string partialName, string? parent, int page, double[] rect, Func<Ctx, string> entries)
    {
        var node = NewNode(partialName, parent);
        node.Page = page;
        node.Entries = ctx => entries(ctx) + " /Rect " + Rect(rect);
        return node.Key;
    }

    private string AddWithKids(string partialName, string? parent, Func<Ctx, string> entries, List<(int Page, double[] Rect)> widgets, Func<Ctx, int, string>? widgetEntries)
    {
        var node = NewNode(partialName, parent);
        node.Entries = entries;
        for (var i = 0; i < widgets.Count; i++)
        {
            var index = i;
            var (page, rect) = widgets[i];
            var kid = NewNode(string.Empty, node.Key, widgetOnly: true);
            kid.Page = page;
            kid.Entries = ctx => (widgetEntries?.Invoke(ctx, index) ?? string.Empty) + " /Rect " + Rect(rect);
        }

        return node.Key;
    }

    private static string Rect(double[] rect) => "[" + string.Join(' ', rect.Select(Num)) + "]";

    private static string Num(double value) => value.ToString("0.####", CultureInfo.InvariantCulture);

    private static string Ref(int number) => number.ToString(CultureInfo.InvariantCulture) + " 0 R";

    /// <summary>PDF text-string bytes: printable ASCII as is (identical in PDFDocEncoding), otherwise UTF-16BE with a BOM (§7.9.2.2).</summary>
    private static byte[] EncodeText(string text)
    {
        if (text.All(c => c is >= ' ' and <= '~'))
        {
            return Encoding.ASCII.GetBytes(text);
        }

        return [0xFE, 0xFF, .. Encoding.BigEndianUnicode.GetBytes(text)];
    }

    private sealed class Node
    {
        public required string Key { get; init; }

        public Node? Parent { get; init; }

        public bool IsWidgetOnly { get; init; }

        public List<Node> Kids { get; } = [];

        public int Number { get; set; }

        public int Page { get; set; } = -1;

        public bool IsWidget => Page >= 0;

        public Func<Ctx, string>? Entries { get; set; }
    }

    private sealed record ObjectSpec(int Number, string Body, byte[]? Stream);

    /// <summary>The object being written: turns text into (possibly encrypted) hex strings and allocates auxiliary objects.</summary>
    private sealed class Ctx(int number, StandardDecryptor? security, List<ObjectSpec> objects, Func<int> allocate)
    {
        private const char Open = '\u0001';
        private const char Close = '\u0002';

        private static readonly Regex Markers = new("\u0001([0-9A-F]*)\u0002", RegexOptions.CultureInvariant);

        /// <summary>Writes <c> /key (text)</c> (or just the string for a null key) as a marker resolved by <see cref="Finish"/>.</summary>
        public static string Text(string? key, string text) =>
            (key is null ? " " : $" /{key} ") + Open + Convert.ToHexString(EncodeText(text)) + Close;

        public static string Name(string name)
        {
            var sb = new StringBuilder("/");
            foreach (var b in Encoding.UTF8.GetBytes(name))
            {
                if (b is > 0x21 and < 0x7F && "()<>[]{}/%#".IndexOf((char)b, StringComparison.Ordinal) < 0)
                {
                    sb.Append((char)b);
                }
                else
                {
                    sb.Append('#').Append(b.ToString("X2", CultureInfo.InvariantCulture));
                }
            }

            return sb.ToString();
        }

        /// <summary>Allocates an auxiliary object (a stream when <paramref name="stream"/> is given; its dictionary is <paramref name="body"/>).</summary>
        public int Allocate(string body, byte[]? stream = null)
        {
            var n = allocate();
            if (stream is null)
            {
                objects.Add(new ObjectSpec(n, new Ctx(n, security, objects, allocate).Finish(body), null));
            }
            else
            {
                var data = security?.EncryptData(stream, n, 0, isStream: true) ?? stream;
                var dictionary = body.TrimEnd().EndsWith(">>", StringComparison.Ordinal)
                    ? body.TrimEnd()[..^2] + $" /Length {data.Length.ToString(CultureInfo.InvariantCulture)} >>"
                    : throw new InvalidOperationException("A stream dictionary must end with >>.");
                objects.Add(new ObjectSpec(n, new Ctx(n, security, objects, allocate).Finish(dictionary), data));
            }

            return n;
        }

        /// <summary>Resolves the string markers of <paramref name="body"/> to hex strings, encrypting them under this object's number when the file is encrypted.</summary>
        public string Finish(string body) => Markers.Replace(body, m =>
        {
            var bytes = Convert.FromHexString(m.Groups[1].Value);
            if (security is not null)
            {
                bytes = security.EncryptData(bytes, number, 0, isStream: false);
            }

            return "<" + Convert.ToHexString(bytes) + ">";
        });

    }
}
