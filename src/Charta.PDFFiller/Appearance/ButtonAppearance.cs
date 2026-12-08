using System.Globalization;
using Charta.Cos;
using Charta.Fonts;
using Charta.PDFFiller.Model;
using Charta.Reading;

namespace Charta.PDFFiller.Appearance;

/// <summary>
/// The appearances of the button fields (ISO 32000-2 §12.7.5.2, §12.5.5). The pass only visits fields whose
/// value was set (<c>Check</c>, <c>Select</c>, <c>SetCaption</c>, ...).
/// <list type="bullet">
///   <item><b>Check box and radio button.</b> Their states live in /AP /N (and /D): one stream per on-state name and one
///     for /Off. A widget whose /AP /N already has the states it needs is left alone, because only /AS switches them
///     (the value writer set it); nothing is regenerated or marked. A state that is missing is generated: the border and
///     background of /MK, then, for the on-state, the /MK /CA character (a ZapfDingbats code; <c>4</c>, the check, for a
///     check box and <c>l</c>, the filled circle, for a radio button when there is none) in the /DA colour. The existing
///     states of the widget are kept, so a half-complete /N is only completed. The down (/D) states get the same
///     content on the darker <see cref="WidgetGeometry.PressedBackground"/>. When every font must be embedded (PDF/A,
///     <see cref="AppearancePass.ForceEmbedded"/>), ZapfDingbats is not used at all: the mark is a path of the same size
///     and position (<see cref="VectorMark"/>), and the appearance has no font resource.</item>
///   <item><b>Push button.</b> Its caption (/MK /CA) centred on the /MK /BG background, in the /DA font and colour; the
///     down appearance is the same on the darker background. A button with an icon laid out with its caption (/MK /TP 2 to
///     6 and an /MK /I icon) keeps its appearance, and so does an icon-only one (/TP 1): its icon is not touched and
///     cannot be laid out here; one <c>AppearanceSkipped</c> Info per field says so. /TP 0 (the default), and /TP 2 to 6
///     without an icon, mean the caption is all there is to draw.</item>
/// </list>
/// </summary>
internal sealed class ButtonAppearance(AppearancePass pass, AppearanceFontProvider fonts)
{
    /// <summary>The padding between the inside of the border and the mark, in points, for an automatic mark size.</summary>
    internal const double MarkPadding = 1;

    /// <summary>The mark of a check box without /MK /CA: the check (ZapfDingbats code 0x34, glyph a20).</summary>
    internal const byte DefaultCheckCode = (byte)'4';

    /// <summary>The mark of a radio button without /MK /CA: the filled circle (code 0x6C, glyph a71).</summary>
    internal const byte DefaultRadioCode = (byte)'l';

    private static readonly CosName CA = CosName.Get("CA");
    private static readonly CosName TP = CosName.Get("TP");
    private static readonly CosName IconKey = CosName.Get("I");
    private static readonly CosName D = CosName.Get("D");

    /// <summary>The /DA of a check box or radio button without one: ZapfDingbats at automatic size, black.</summary>
    private const string DefaultMarkDa = "/ZaDb 0 Tf 0 g";

    /// <summary>Completes the /AP /N and /D states of every widget of a check box or radio group that lacks them.</summary>
    internal void Toggle(FieldNode node)
    {
        var reader = pass.Form.Reader;
        var radio = node.Kind == FormFieldKind.RadioGroup;
        var hasOpt = radio && node.Inherited(FieldKeys.Opt) is CosArray;
        for (var i = 0; i < node.Widgets.Count; i++)
        {
            var widget = node.Widgets[i];
            var ap = DictionaryOf(reader, widget.Dict.Get(FieldKeys.AP));
            var normal = DictionaryOf(reader, ap?.Get(FieldKeys.N));
            var on = OnState(reader, node, widget, i, radio, hasOpt);
            var needOn = on is not null && normal?.ContainsKey(on) != true;
            var needOff = normal?.ContainsKey(FieldKeys.Off) != true;
            if (!needOn && !needOff)
            {
                // An existing pair is reused: the value writer already switched /AS.
                continue;
            }

            var geometry = WidgetGeometry.Read(reader, widget);
            if (geometry.IsEmpty)
            {
                pass.Skipped(node);
                continue;
            }

            var mark = MarkOf(reader, node, widget, radio);
            var states = new States(reader, fonts, geometry, mark, on);
            var newAp = new CosDictionary();
            if (ap is not null)
            {
                foreach (var entry in ap.Entries)
                {
                    newAp[entry.Key] = entry.Value;
                }
            }

            // Both dictionaries are completed; each keeps the states it already has.
            newAp[FieldKeys.N] = states.Complete(normal, pressed: false);
            newAp[D] = states.Complete(DictionaryOf(reader, ap?.Get(D)), pressed: true);
            pass.InstallStates(node, widget, newAp);
        }
    }

    /// <summary>Regenerates the appearance of every widget of a push button from its /MK /CA caption, unless an icon is laid out with it.</summary>
    internal void Push(FieldNode node)
    {
        var reader = pass.Form.Reader;
        var name = node.FullName;
        var daString = node.DA ?? AppearancePass.DefaultDa;
        var da = pass.ParseDa(node, daString);
        var format = new TextFormat(false, null, 1, da.Size, da.Color ?? ColorSpec.Black);
        var plans = new List<FontPlan>();
        var overflow = false;
        bool iconOnlyReported = false, iconLayoutReported = false;
        foreach (var widget in node.Widgets)
        {
            var mk = DictionaryOf(reader, widget.Dict.Get(FieldKeys.MK));
            var layoutMode = CosValues.AsInt(Resolve(reader, mk?.Get(TP))) ?? 0;
            var hasIcon = Resolve(reader, mk?.Get(IconKey)) is CosStream;
            if (layoutMode == 1)
            {
                // Icon only (§12.5.6.19 Table 192): the caption is never drawn, so the appearance has nothing to change.
                if (!iconOnlyReported)
                {
                    iconOnlyReported = true;
                    pass.Diagnostics.Add(new FormDiagnostic(
                        FormDiagnosticCode.AppearanceSkipped,
                        name,
                        "The push button's layout is icon only (/MK /TP 1); the caption is not drawn and its appearance was left as it was."));
                }

                continue;
            }

            if (layoutMode is >= 2 and <= 6 && hasIcon)
            {
                // The icon is not touched and cannot be laid out with the caption here, so the old appearance stays.
                if (!iconLayoutReported)
                {
                    iconLayoutReported = true;
                    pass.Diagnostics.Add(new FormDiagnostic(
                        FormDiagnosticCode.AppearanceSkipped,
                        name,
                        $"The push button lays its icon out with the caption (/MK /TP {layoutMode.ToString(CultureInfo.InvariantCulture)}); its appearance was left as it was, so the new caption is not visible until a viewer regenerates the appearance."));
                }

                continue;
            }

            // /TP 0 (caption only), and /TP 2 to 6 without an icon, have nothing but the caption to draw.
            var geometry = WidgetGeometry.Read(reader, widget);
            if (geometry.IsEmpty)
            {
                pass.Skipped(node);
                continue;
            }

            var caption = AppearancePass.DisplayText(pass.Form.TextOf(mk?.Get(CA)) ?? string.Empty, multiline: false, password: false);
            var plan = fonts.Plan(name, caption, da.FontResource, null);
            plans.Add(plan);
            var layout = new TextLayout(plan, multiline: false);
            var normal = TextAppearance.Build(geometry, layout, plan, format, fonts, out var clipped, markedContent: false);
            var down = TextAppearance.Build(geometry, layout, plan, format, fonts, out _, pressed: true, markedContent: false);
            overflow |= clipped;
            pass.Install(node, widget, normal, down);
        }

        pass.Report(name, plans);
        if (overflow)
        {
            pass.Diagnostics.Add(new FormDiagnostic(FormDiagnosticCode.AppearanceOverflow, name, "The caption does not fit the button at the font size used; it was clipped."));
        }

        if (plans.FirstOrDefault(p => p.Substitute is not null) is { } substituted)
        {
            pass.SwitchDaFont(node, fonts, substituted, daString);
        }
    }

    /// <summary>
    /// The state name a widget's on-appearance goes under: the on-state its /AP /N has, else the /AS it was switched to
    /// (the filling uses the on-state or /V's name), else for a check box /V's name or /Yes, and for a radio button its
    /// index when the group has /Opt (§12.7.5.2.4); null for a radio button that cannot be named (it gets /Off only).
    /// </summary>
    private static CosName? OnState(PdfDocumentReader reader, FieldNode node, WidgetInfo widget, int index, bool radio, bool hasOpt)
    {
        if (WidgetStates.OnState(reader, widget) is { } existing)
        {
            return existing;
        }

        if (Resolve(reader, widget.Dict.Get(FieldKeys.AS)) is CosName state && !state.Equals(FieldKeys.Off))
        {
            return state;
        }

        if (radio)
        {
            return hasOpt ? WidgetStates.RadioStates(reader, node.Widgets, hasOpt: true)[index] : null;
        }

        return WidgetStates.StateOf(node.V) is { } value && !value.Equals(FieldKeys.Off) ? value : FieldKeys.Yes;
    }

    /// <summary>
    /// The mark of a widget: its ZapfDingbats code, glyph box (the AFM metrics, which also size and place a path mark),
    /// size and colour. <c>Drawn</c> is false when the code has no glyph; <c>Font</c> is null when the mark is a path.
    /// </summary>
    private Mark MarkOf(PdfDocumentReader reader, FieldNode node, WidgetInfo widget, bool radio)
    {
        var standard = ZapfDingbatsMetrics;
        var mk = DictionaryOf(reader, widget.Dict.Get(FieldKeys.MK));
        var code = radio ? DefaultRadioCode : DefaultCheckCode;
        if (pass.Form.TextOf(mk?.Get(CA)) is { Length: > 0 } caption && caption[0] < 256 && standard.TryGetGlyphBBox((byte)caption[0], out _))
        {
            // /MK /CA is a ZapfDingbats code (Table 192), not Unicode text: '4' is the check, not the digit.
            code = (byte)caption[0];
        }

        var da = DaParser.Parse(node.DA ?? DefaultMarkDa);
        if (!standard.TryGetGlyphBBox(code, out var box))
        {
            return new Mark(null, Drawn: false, code, default, 0, ColorSpec.Black, Round: false);
        }

        // Under PDF/A no standard font is used, so the mark is a path (ZapfDingbats is not even asked for).
        var font = pass.ForceEmbedded ? null : fonts.ZapfDingbats;
        return new Mark(font, Drawn: true, code, box, da.Size, da.Color ?? ColorSpec.Black, Round: radio && code == DefaultRadioCode);
    }

    /// <summary>The AFM metrics of ZapfDingbats (§9.6.2.2), built into the core.</summary>
    private static Standard14Font ZapfDingbatsMetrics { get; } = Standard14Font.FromBaseFont("ZapfDingbats")!;

    private static CosDictionary? DictionaryOf(PdfDocumentReader reader, CosValue? value) => Resolve(reader, value) as CosDictionary;

    private static CosValue? Resolve(PdfDocumentReader reader, CosValue? value) =>
        value is null ? null : reader.Resolve(value) is { } resolved and not CosNull ? resolved : null;

    /// <summary>The mark a widget draws in its on-state.</summary>
    /// <param name="Font">ZapfDingbats, or null when the mark is drawn as a path (<see cref="VectorMark"/>) or not at all.</param>
    /// <param name="Drawn">False when the code has no glyph, so nothing is drawn.</param>
    /// <param name="Code">The ZapfDingbats code.</param>
    /// <param name="Box">The glyph's AFM bounding box in 1/1000 em.</param>
    /// <param name="Size">The /DA size; 0 for automatic.</param>
    /// <param name="Color">The /DA colour.</param>
    /// <param name="Round">True for a radio button's circle: its border and background are round.</param>
    private sealed record Mark(AppearanceFont? Font, bool Drawn, byte Code, (double Left, double Bottom, double Right, double Top) Box, double Size, ColorSpec Color, bool Round);

    /// <summary>The states of one widget's appearance: builds the streams that are missing.</summary>
    private sealed class States(PdfDocumentReader reader, AppearanceFontProvider fonts, WidgetGeometry geometry, Mark mark, CosName? on)
    {
        /// <summary>
        /// A state dictionary with the states of <paramref name="existing"/> (as they are) and a new stream for the
        /// on-state and /Off where it has none.
        /// </summary>
        internal CosDictionary Complete(CosDictionary? existing, bool pressed)
        {
            var states = new CosDictionary();
            if (existing is not null)
            {
                foreach (var entry in existing.Entries)
                {
                    states[entry.Key] = entry.Value;
                }
            }

            if (on is not null && !states.ContainsKey(on))
            {
                states[on] = reader.Add(Stream(withMark: true, pressed));
            }

            if (!states.ContainsKey(FieldKeys.Off))
            {
                states[FieldKeys.Off] = reader.Add(Stream(withMark: false, pressed));
            }

            return states;
        }

        private CosStream Stream(bool withMark, bool pressed)
        {
            var content = new ContentBuilder();
            geometry.DrawBackgroundAndBorder(content, mark.Round, pressed ? geometry.PressedBackground : null);
            var used = new List<AppearanceFont>();
            if (withMark && mark.Drawn && MarkPlacement() is { } at)
            {
                if (mark.Font is { } font)
                {
                    content.Save().SetFill(mark.Color).BeginText().Font(font.ResourceName, at.Size).MoveText(at.X, at.Y)
                        .ShowBytes([mark.Code]).EndText().Restore();
                    used.Add(font);
                }
                else
                {
                    // The glyph's ink box at that size and origin is where the path goes.
                    var (left, bottom, right, top) = mark.Box;
                    var scale = at.Size / 1000;
                    VectorMark.Draw(content, mark.Code, (at.X + (left * scale), at.Y + (bottom * scale), (right - left) * scale, (top - bottom) * scale), mark.Color);
                }
            }

            return TextAppearance.FormXObject(content, geometry, used, fonts);
        }

        /// <summary>
        /// The size and origin that centre the glyph's ink box in the inside of the border. The /DA size is used as it
        /// is; size 0 (automatic) fits the box into the inside less <see cref="MarkPadding"/> on each side. The centre is
        /// the centre of the AFM box, not of the advance and not from CapHeight (which is the font's top for ZapfDingbats).
        /// </summary>
        private (double Size, double X, double Y)? MarkPlacement()
        {
            var (left, bottom, right, top) = mark.Box;
            double boxWidth = right - left, boxHeight = top - bottom;
            var inner = geometry.Inner;
            if (boxWidth <= 0 || boxHeight <= 0 || inner.Width <= 0 || inner.Height <= 0)
            {
                return null;
            }

            var size = mark.Size;
            if (size <= 0)
            {
                var availableWidth = Math.Max(0, inner.Width - (2 * MarkPadding));
                var availableHeight = Math.Max(0, inner.Height - (2 * MarkPadding));
                size = Math.Min(availableWidth * 1000 / boxWidth, availableHeight * 1000 / boxHeight);
                if (size <= 0)
                {
                    return null;
                }
            }

            var x = inner.X + (inner.Width / 2) - ((left + right) / 2 * size / 1000);
            var y = inner.Y + (inner.Height / 2) - ((bottom + top) / 2 * size / 1000);
            return (size, x, y);
        }
    }
}
