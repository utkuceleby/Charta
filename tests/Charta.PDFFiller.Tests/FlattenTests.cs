using System.Text;
using System.Text.RegularExpressions;
using Charta.Cos;
using Charta.PDFFiller.Model;
using Charta.Reading;
using Xunit;

namespace Charta.PDFFiller.Tests;

/// <summary>
/// Flattening: the scope and its names, the forced full rewrite, the appearance pass
/// before drawing, hidden widgets, per-page resources, subset fonts, signature fields and tagged documents. The
/// geometry of the drawing is pinned by <see cref="FlattenGeometryTests"/>.
/// </summary>
public class FlattenTests
{
    private static readonly double[] Box = [50, 700, 250, 720];
    private static readonly double[] Box2 = [50, 660, 250, 680];
    private static readonly double[] Box3 = [50, 620, 250, 640];
    private static readonly double[] SigBox = [300, 100, 400, 130];
    private static readonly CosName AcroForm = CosName.Get("AcroForm");
    private static readonly CosName Annots = CosName.Get("Annots");
    private static readonly CosName XObject = CosName.Get("XObject");
    private static readonly CosName StructTreeRoot = CosName.Get("StructTreeRoot");
    private static readonly CosName ParentTree = CosName.Get("ParentTree");
    private static readonly CosName Nums = CosName.Get("Nums");
    private static readonly CosName Kids = CosName.Get("Kids");
    private static readonly CosName K = CosName.Get("K");
    private static readonly CosName Obj = CosName.Get("Obj");
    private static readonly CosName DR = CosName.Get("DR");

    // ---- Scope ------------------------------------------------------------------------------------------------------

    [PythonFact]
    public void FlattenAll_NoFieldsRemain_ContentDrawn()
    {
        double[] check = [50, 650, 70, 670];
        double[] combo = [50, 600, 250, 620];
        var b = new TestFormBuilder();
        b.AddTextField("name", Box, da: "/Helv 12 Tf 0 g");
        b.AddCheckBox("agree", check);
        b.AddChoice("city", combo, ["Ankara", "Izmir"], combo: true, da: "/Helv 12 Tf 0 g");

        var (output, result) = Save(b.Build(), f =>
        {
            f.Text("name").SetValue("Ada Lovelace");
            f.CheckBox("agree").Check();
            f.Choice("city").Select("Izmir");
        }, new PdfFormSaveOptions { Flatten = FlattenScope.All });

        Assert.Equal(SaveMode.FullRewrite, result.UsedMode);
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == FormDiagnosticSeverity.Error);
        using (var saved = PdfForm.Open(output))
        {
            Assert.Empty(saved.Fields);
            Assert.Null(saved.Reader.Catalog.Get(AcroForm));
            Assert.Null(saved.Reader.Pages[0].Dictionary.Get(Annots));
            Assert.Equal(3, DoCount(PageContent(saved, 0)));
        }

        var path = CheckForms.Keep("flatten-all.pdf", output);
        Assert.Equal(0, CheckForms.Count(path));
        Assert.False(CheckForms.HasAcroForm(path));
        foreach (var rect in new[] { Box, check, combo })
        {
            Assert.True(CheckForms.Ink(path, 0, Inset(rect, 1)) > 0, $"no ink in {string.Join(',', rect)}");
        }
    }

    [Fact]
    public void FlattenFields_OnlyThatFieldRemoved_OthersFillable()
    {
        // One field flattened on a page it shares with fields that stay.
        var b = new TestFormBuilder();
        b.AddTextField("a", Box, da: "/Helv 12 Tf 0 g");
        b.AddTextField("b", Box2, da: "/Helv 12 Tf 0 g");
        b.AddCheckBox("c", [50, 620, 70, 640]);

        var (output, result) = Save(b.Build(), f => f.Text("b").SetValue("Bravo"), new PdfFormSaveOptions { Flatten = FlattenScope.Fields("b") });

        Assert.Equal(SaveMode.FullRewrite, result.UsedMode);
        byte[] refilled;
        using (var saved = PdfForm.Open(output))
        {
            Assert.Equal(["a", "c"], saved.Fields.Select(f => f.FullName));
            var annots = AnnotDicts(saved, 0);
            Assert.Equal(2, annots.Count);
            Assert.All(annots, a => Assert.NotEqual("b", saved.TextOf(a.Get(FieldKeys.T))));

            // The page draws the flattened field's appearance exactly once, onto its rectangle's size.
            var content = PageContent(saved, 0);
            Assert.Equal(1, DoCount(content));
            var drawn = DrawnXObject(saved, 0, content);
            Assert.Equal([0, 0, 200, 20], Numbers(saved, drawn.Dictionary.Get(CosName.Get("BBox"))));
            Assert.Contains("Tj", Encoding.Latin1.GetString(saved.Reader.DecodeStream(drawn)), StringComparison.Ordinal);

            saved.Text("a").SetValue("Alpha");
            saved.CheckBox("c").Check();
            using var again = new MemoryStream();
            saved.Save(again);
            refilled = again.ToArray();
        }

        using var reopened = PdfForm.Open(refilled);
        Assert.Equal("Alpha", reopened.Text("a").Value);
        Assert.True(reopened.CheckBox("c").IsChecked);
    }

    [Fact]
    public void FlattenFields_DottedName_ResolvedByFullName()
    {
        // "x.y" is one partial name with a dot; "x" is a parent whose kid "z" must stay.
        var b = new TestFormBuilder();
        b.AddTextField("x.y", Box, da: "/Helv 12 Tf 0 g");
        b.AddNode("x");
        b.AddTextField("z", Box2, parent: "x", da: "/Helv 12 Tf 0 g");

        var (output, _) = Save(b.Build(), f =>
        {
            f.Text("x.y").SetValue("Dot");
            f.Text("x.z").SetValue("Zed");
        }, new PdfFormSaveOptions { Flatten = FlattenScope.Fields("x.y") });

        using var saved = PdfForm.Open(output);
        Assert.Equal(["x.z"], saved.Fields.Select(f => f.FullName));
        Assert.Equal("Zed", saved.Text("x.z").Value);
        Assert.Equal(1, DoCount(PageContent(saved, 0)));
    }

    [Fact]
    public void FlattenFields_ParentName_FlattensItsDescendants()
    {
        var b = new TestFormBuilder();
        b.AddNode("group");
        b.AddTextField("one", Box, parent: "group", value: "1");
        b.AddTextField("two", Box2, parent: "group", value: "2");
        b.AddTextField("other", Box3, value: "3");

        var (output, _) = Save(b.Build(), _ => { }, new PdfFormSaveOptions { Flatten = FlattenScope.Fields("group") });

        using var saved = PdfForm.Open(output);
        Assert.Equal(["other"], saved.Fields.Select(f => f.FullName));

        // The emptied parent is pruned from /Fields; the remaining field is the only root.
        var fields = Assert.IsType<CosArray>(saved.Reader.Resolve(saved.Tree.AcroForm!.Get(FieldKeys.Fields)!));
        Assert.Single(fields.Items);
        Assert.Equal(2, DoCount(PageContent(saved, 0)));
    }

    [Fact]
    public void Flatten_UnknownName_Throws()
    {
        var b = new TestFormBuilder();
        b.AddTextField("name", Box);
        b.AddNode("x");
        b.AddTextField("y", Box2, parent: "x");
        using var form = PdfForm.Open(b.Build());
        using var output = new MemoryStream();

        Assert.Equal("options", Assert.Throws<ArgumentException>(() => form.Save(output, new PdfFormSaveOptions { Flatten = FlattenScope.Fields("nope") })).ParamName);
        Assert.Equal("options", Assert.Throws<ArgumentException>(() => form.Save(output, new PdfFormSaveOptions { Flatten = FlattenScope.Fields() })).ParamName);
        Assert.Equal("options", Assert.Throws<ArgumentException>(() => form.Save(output, new PdfFormSaveOptions { Flatten = FlattenScope.Fields("name", null!) })).ParamName);

        // A partial name alone is not a full name: "y" is "x.y".
        Assert.Throws<ArgumentException>(() => form.Save(output, new PdfFormSaveOptions { Flatten = FlattenScope.Fields("y") }));
        Assert.Throws<ArgumentException>(() => form.Save(output, new PdfFormSaveOptions { Flatten = null! }));
        Assert.Equal(0, output.Length);
    }

    [Fact]
    public void Flatten_WithIncremental_Throws()
    {
        var b = new TestFormBuilder();
        b.AddTextField("name", Box);
        using var form = PdfForm.Open(b.Build());
        using var output = new MemoryStream();

        Assert.Throws<ArgumentException>(() => form.Save(output, new PdfFormSaveOptions { Mode = SaveMode.Incremental, Flatten = FlattenScope.All }));
        Assert.Throws<ArgumentException>(() => form.Save(output, new PdfFormSaveOptions { Mode = SaveMode.Incremental, Flatten = FlattenScope.Fields("name") }));
        Assert.Equal(0, output.Length);

        // FlattenScope.None is no flattening: an incremental save stays possible.
        var result = form.Save(output, new PdfFormSaveOptions { Mode = SaveMode.Incremental, Flatten = FlattenScope.None });
        Assert.Equal(SaveMode.Incremental, result.UsedMode);
    }

    [Fact]
    public void FlattenScope_Values()
    {
        Assert.True(FlattenScope.None.IsNone);
        Assert.False(FlattenScope.None.IsAll);
        Assert.True(FlattenScope.All.IsAll);
        Assert.False(FlattenScope.All.IsNone);
        var names = new[] { "a", "b.c" };
        var scope = FlattenScope.Fields(names);
        names[0] = "changed";
        Assert.Equal(["a", "b.c"], scope.FieldNames);
        Assert.False(scope.IsNone || scope.IsAll);
        Assert.Throws<ArgumentNullException>(() => FlattenScope.Fields(null!));
        Assert.Same(FlattenScope.None, new PdfFormSaveOptions().Flatten);
    }

    // ---- Per widget -------------------------------------------------------------------------------------------------

    [Fact]
    public void Flatten_HiddenWidget_RemovedNotDrawn()
    {
        // /F 6 = Hidden + Print, /F 36 = NoView + Print: removed, not drawn. /F 0 (no Print) was visible: drawn.
        var b = new TestFormBuilder();
        b.AddTextField("hidden", Box, value: "H", rawExtra: "/F 6");
        b.AddTextField("noview", Box2, value: "N", rawExtra: "/F 36");
        b.AddTextField("noprint", Box3, value: "P", rawExtra: "/F 0");

        var (output, _) = Save(b.Build(), _ => { }, new PdfFormSaveOptions { Flatten = FlattenScope.All });

        using var saved = PdfForm.Open(output);
        Assert.Empty(saved.Fields);
        Assert.Null(saved.Reader.Pages[0].Dictionary.Get(Annots));
        var content = PageContent(saved, 0);
        Assert.Equal(1, DoCount(content));
        Assert.Equal([0, 0, 200, 20], Numbers(saved, DrawnXObject(saved, 0, content).Dictionary.Get(CosName.Get("BBox"))));
        Assert.Contains("(P) Tj", Encoding.Latin1.GetString(saved.Reader.DecodeStream(DrawnXObject(saved, 0, content))), StringComparison.Ordinal);
    }

    [Fact]
    public void Flatten_SharedInheritedResources_CopiedPerPage()
    {
        // Both pages inherit one /Resources from the page tree node, which already names /CFlat1.
        var b = new TestFormBuilder();
        b.AddPage();
        b.AddTextField("a", Box, value: "Alpha", page: 0);
        b.AddTextField("b", Box, value: "Bravo", page: 1);
        var input = Edit(b.Build(), reader =>
        {
            var mark = new CosStream(Encoding.ASCII.GetBytes("0 g 0 0 1 1 re f"));
            mark.Dictionary[CosNames.Type] = XObject;
            mark.Dictionary[CosNames.Subtype] = CosName.Get("Form");
            mark.Dictionary[CosName.Get("BBox")] = CosArray.OfReals(0, 0, 1, 1);
            var shared = new CosDictionary { [XObject] = new CosDictionary { [CosName.Get("CFlat1")] = reader.Add(mark) } };
            var pagesRef = (CosReference)reader.Catalog.Get(CosNames.Pages)!;
            ((CosDictionary)reader.Resolve(pagesRef))[CosNames.Resources] = shared;
            reader.MarkChanged(pagesRef);
            foreach (var page in reader.Pages.ToList())
            {
                page.Dictionary.Remove(CosNames.Resources);
                reader.MarkChanged(page.Reference);
            }
        });

        var (output, _) = Save(input, _ => { }, new PdfFormSaveOptions { Flatten = FlattenScope.Fields("a") });

        using var saved = PdfForm.Open(output);
        var page0 = saved.Reader.Pages[0];
        var page1 = saved.Reader.Pages[1];

        // Page 0 has its own copy with the new name past the existing one; the shared dictionary is unchanged.
        Assert.NotNull(page0.Dictionary.Get(CosNames.Resources));
        var own = XObjectNames(saved, page0.Resources);
        Assert.Equal(["CFlat1", "CFlat2"], own);
        Assert.Contains("/CFlat2 Do", PageContent(saved, 0), StringComparison.Ordinal);
        Assert.Null(page1.Dictionary.Get(CosNames.Resources));
        Assert.Equal(["CFlat1"], XObjectNames(saved, page1.Resources));
        Assert.Equal(["b"], saved.Fields.Select(f => f.FullName));
    }

    [Fact]
    public void Flatten_FontUsedOnlyByFlattened_IsSubset()
    {
        var family = "Charta Flatten Subset";
        FontManager.RegisterFont(Charta.Smoke.SyntheticFont.Build('ğ', familyName: family));
        var b = new TestFormBuilder();
        b.AddTextField("a", Box, da: "/Helv 12 Tf 0 g");
        b.AddTextField("b", Box2, da: "/Helv 12 Tf 0 g");
        var input = b.Build();
        var options = new PdfFormSaveOptions { Flatten = FlattenScope.Fields("a"), FallbackFonts = [family] };

        // Only the flattened field needs the fallback: a subset, not added to /DR, and the session is left as it was.
        using (var form = PdfForm.Open(input))
        {
            form.Text("a").SetValue("ğ");
            form.Text("b").SetValue("plain");
            var output = SaveBytes(form, options, out var result);
            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == FormDiagnosticSeverity.Error);

            using var saved = PdfForm.Open(output);
            var font = DrawnFont(saved);
            Assert.Matches("^[A-Z]{6}\\+", Assert.IsType<CosName>(font.Get(CosNames.BaseFont)).Value);
            Assert.Null(DrFonts(saved)?.Entries.FirstOrDefault(e => e.Key.Value.StartsWith("ChartaF", StringComparison.Ordinal)).Key);
            Assert.Equal("/Helv 12 Tf 0 g", saved.Text("b").Node.DA);

            // Session: the flattened field got no /AP, no /DA switch, and /DR has no fallback font.
            var node = form.Text("a").Node;
            Assert.Null(node.Dict.Get(FieldKeys.AP));
            Assert.Equal("/Helv 12 Tf 0 g", node.DA);
            Assert.Null(DrFonts(form)?.Entries.FirstOrDefault(e => e.Key.Value.StartsWith("ChartaF", StringComparison.Ordinal)).Key);
        }

        // An unflattened field needs the same font: it stays complete, in /DR, and the flattened drawing shares it.
        using (var form = PdfForm.Open(input))
        {
            form.Text("a").SetValue("ğ");
            form.Text("b").SetValue("ğ");
            var output = SaveBytes(form, options, out _);

            using var saved = PdfForm.Open(output);
            var font = DrawnFont(saved);
            Assert.DoesNotContain("+", Assert.IsType<CosName>(font.Get(CosNames.BaseFont)).Value, StringComparison.Ordinal);
            var inDr = saved.Reader.Resolve(DrFonts(saved)!.Get(CosName.Get("ChartaF1"))!);
            Assert.Same(font, inDr);
            Assert.StartsWith("/ChartaF1 ", saved.Text("b").Node.DA, StringComparison.Ordinal);
        }
    }

    // ---- Signature fields and protection ------------------------------------------------------------------------------

    [Fact]
    public void Flatten_SignedSignatureField_OnlyByNameOrAll_Diagnosed()
    {
        var b = new TestFormBuilder { SigFlags = 3 };
        b.AddNode("g");
        b.AddTextField("t", Box, parent: "g", value: "T");
        b.AddSignatureField("sig", SigBox, signed: true, parent: "g");
        var input = b.Build();

        // By its parent's name: the text field goes, the signature field stays (and the rewrite still breaks it).
        var (byParent, parentResult) = Save(input, _ => { }, new PdfFormSaveOptions { Flatten = FlattenScope.Fields("g") });
        Assert.Equal(SaveMode.FullRewrite, parentResult.UsedMode);
        var kept = Assert.Single(parentResult.Diagnostics, d => d.Code == FormDiagnosticCode.SignatureInvalidated);
        Assert.Equal("g.sig", kept.FieldName);
        Assert.DoesNotContain("flattened", kept.Message, StringComparison.Ordinal);
        using (var saved = PdfForm.Open(byParent))
        {
            Assert.Equal(["g.sig"], saved.Fields.Select(f => f.FullName));
        }

        // By its own name, and by All: flattened, with the diagnostic naming it.
        foreach (var scope in new[] { FlattenScope.Fields("g.sig"), FlattenScope.All })
        {
            var (output, result) = Save(input, _ => { }, new PdfFormSaveOptions { Flatten = scope });
            Assert.Equal(SaveMode.FullRewrite, result.UsedMode);
            // One diagnostic per signature (deduplicated by its signature dictionary), saying it was flattened.
            var invalidated = Assert.Single(result.Diagnostics, d => d.Code == FormDiagnosticCode.SignatureInvalidated);
            Assert.Equal("g.sig", invalidated.FieldName);
            Assert.Contains("flattened", invalidated.Message, StringComparison.Ordinal);
            using var saved = PdfForm.Open(output);
            Assert.DoesNotContain(saved.Fields, f => f.FullName == "g.sig");
        }

        // Strict mode stops a flattening that breaks a signature before anything is written.
        using var form = PdfForm.Open(input);
        using var strictOutput = new MemoryStream();
        Assert.Throws<PdfFormException>(() => form.Save(strictOutput, new PdfFormSaveOptions { Strict = true, Flatten = FlattenScope.Fields("g.t") }));
        Assert.Equal(0, strictOutput.Length);
    }

    [Fact]
    public void Flatten_AppendOnlyAndUsageRights_ForcesFullRewrite_Reported()
    {
        var b = new TestFormBuilder { SigFlags = 2 }.WithCatalogEntry("/Perms << /UR3 << /Type /Sig /Reference [<< /Type /SigRef /TransformMethod /UR3 >>] >> >>");
        b.AddTextField("name", Box, value: "V");

        var (output, result) = Save(b.Build(), _ => { }, new PdfFormSaveOptions { Flatten = FlattenScope.All });

        Assert.Equal(SaveMode.FullRewrite, result.UsedMode);
        Assert.Contains(result.Diagnostics, d => d.Code == FormDiagnosticCode.UsageRightsRemoved);
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == FormDiagnosticCode.IncrementalNotPossible);
        using var saved = PdfForm.Open(output);
        Assert.Empty(saved.Fields);
    }

    // ---- Tagged documents ---------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Flatten_Tagged_ObjrAndParentTreeEntriesRemoved(bool parentTreeWithKids)
    {
        var b = new TestFormBuilder();
        b.AddTextField("a", Box, value: "A");
        b.AddTextField("b", Box2, value: "B");
        var input = Edit(b.Build(), reader =>
        {
            var page = reader.Pages[0];
            var widgets = ((CosArray)reader.Resolve(page.Dictionary.Get(Annots)!)).Items.Cast<CosReference>().ToList();
            CosDictionary Objr(CosReference widget) => new() { [CosNames.Type] = CosName.Get("OBJR"), [Obj] = widget, [CosName.Get("Pg")] = page.Reference };

            // Field a's element holds its OBJR directly as /K; field b's in a /K array.
            var formA = reader.Add(new CosDictionary { [CosNames.Type] = CosName.Get("StructElem"), [CosName.Get("S")] = CosName.Get("Form"), [K] = Objr(widgets[0]) });
            var formB = reader.Add(new CosDictionary { [CosNames.Type] = CosName.Get("StructElem"), [CosName.Get("S")] = CosName.Get("Form"), [K] = new CosArray(Objr(widgets[1])) });
            var document = reader.Add(new CosDictionary { [CosNames.Type] = CosName.Get("StructElem"), [CosName.Get("S")] = CosName.Get("Document"), [K] = new CosArray(formA, formB) });
            var nums = new CosArray(new CosInteger(0), formA, new CosInteger(1), formB);
            var parentTree = parentTreeWithKids
                ? new CosDictionary { [Kids] = new CosArray(reader.Add(new CosDictionary { [CosName.Get("Limits")] = CosArray.OfIntegers(0, 1), [Nums] = nums })) }
                : new CosDictionary { [Nums] = nums };
            var root = reader.Add(new CosDictionary { [CosNames.Type] = StructTreeRoot, [K] = document, [ParentTree] = parentTree, [CosName.Get("ParentTreeNextKey")] = new CosInteger(2) });
            reader.Catalog[StructTreeRoot] = root;
            reader.MarkChanged(reader.CatalogReference!);
            for (var i = 0; i < 2; i++)
            {
                ((CosDictionary)reader.Resolve(widgets[i]))[CosName.Get("StructParent")] = new CosInteger(i);
                reader.MarkChanged(widgets[i]);
            }
        });

        var (output, _) = Save(input, _ => { }, new PdfFormSaveOptions { Flatten = FlattenScope.Fields("a") });

        using var saved = PdfForm.Open(output);
        Assert.Equal(["b"], saved.Fields.Select(f => f.FullName));
        var rootDict = (CosDictionary)saved.Reader.Resolve(saved.Reader.Catalog.Get(StructTreeRoot)!);

        // The one object reference left in the structure tree is field b's widget.
        var targets = ObjrTargets(saved, rootDict.Get(K)!);
        var target = Assert.Single(targets);
        Assert.Equal("b", saved.TextOf(target.Get(FieldKeys.T)));

        // The parent tree keeps only field b's key.
        Assert.Equal([1], ParentTreeKeys(saved, rootDict.Get(ParentTree)!));
    }

    // ---- Appearance pass before drawing -------------------------------------------------------------------------------

    [Fact]
    public void Flatten_NeedAppearancesForm_GeneratesBeforeDrawing()
    {
        // The widget has an empty appearance and /V "Value"; /NeedAppearances true says the appearance is not to be
        // trusted, so flattening generates one from /V before drawing it.
        var b = new TestFormBuilder { NeedAppearances = true };
        b.AddTextField("a", Box, value: "Value", da: "/Helv 12 Tf 0 g");
        var input = Edit(b.Build(), reader =>
        {
            var widgetRef = (CosReference)((CosArray)reader.Resolve(reader.Pages[0].Dictionary.Get(Annots)!)).Items[0];
            var empty = new CosStream([]);
            empty.Dictionary[CosNames.Type] = XObject;
            empty.Dictionary[CosNames.Subtype] = CosName.Get("Form");
            empty.Dictionary[CosName.Get("BBox")] = CosArray.OfReals(0, 0, 200, 20);
            ((CosDictionary)reader.Resolve(widgetRef))[FieldKeys.AP] = new CosDictionary { [FieldKeys.N] = reader.Add(empty) };
            reader.MarkChanged(widgetRef);
        });

        using var form = PdfForm.Open(input);
        var output = SaveBytes(form, new PdfFormSaveOptions { Flatten = FlattenScope.All }, out _);

        using var saved = PdfForm.Open(output);
        var content = PageContent(saved, 0);
        Assert.Equal(1, DoCount(content));
        Assert.Contains("(Value) Tj", Encoding.Latin1.GetString(saved.Reader.DecodeStream(DrawnXObject(saved, 0, content))), StringComparison.Ordinal);

        // The session's widget still has its own (empty) appearance.
        var widget = form.Text("a").Node.Widgets[0];
        var ap = (CosDictionary)form.Reader.Resolve(widget.Dict.Get(FieldKeys.AP)!);
        Assert.Empty(((CosStream)form.Reader.Resolve(ap.Get(FieldKeys.N)!)).Data);
    }

    // ---- Save-scoped edits and object layouts -------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Flatten_IsSaveScoped_LaterSaveKeepsTheForm(bool directRoot)
    {
        var b = new TestFormBuilder { DirectRoot = directRoot };
        b.AddTextField("a", Box, da: "/Helv 12 Tf 0 g");
        b.AddCheckBox("c", [50, 620, 70, 640]);
        using var form = PdfForm.Open(b.Build());
        form.Text("a").SetValue("Ada");

        var flat = SaveBytes(form, new PdfFormSaveOptions { Flatten = FlattenScope.All }, out _);
        var changedAfterFlatten = form.Reader.ChangedObjects.ToList();
        var plain = SaveBytes(form, new PdfFormSaveOptions(), out _);

        // Flattening changed no object of the session: only objects were added (nothing that existed is marked).
        Assert.All(changedAfterFlatten, r => Assert.True(form.Reader.IsAddedObject(r.ObjectNumber) || r.ObjectNumber == form.Text("a").Node.Ref!.ObjectNumber, $"object {r.ObjectNumber} was changed"));
        using (var saved = PdfForm.Open(flat))
        {
            Assert.Empty(saved.Fields);
        }

        using var again = PdfForm.Open(plain);
        Assert.Equal(["a", "c"], again.Fields.Select(f => f.FullName));
        Assert.Equal("Ada", again.Text("a").Value);
        Assert.Equal(2, AnnotDicts(again, 0).Count);
        Assert.Equal(0, DoCount(PageContent(again, 0)));
    }

    [Fact]
    public void Flatten_IndirectFieldsAndKidsArrays_OverriddenAndCalculationOrderFiltered()
    {
        var b = new TestFormBuilder();
        b.AddNode("group");
        b.AddTextField("one", Box, parent: "group", value: "1");
        b.AddTextField("two", Box2, parent: "group", value: "2");
        b.AddTextField("other", Box3, value: "3");
        var input = Edit(b.Build(), reader =>
        {
            var acroFormRef = (CosReference)reader.Catalog.Get(AcroForm)!;
            var acroForm = (CosDictionary)reader.Resolve(acroFormRef);
            var fields = (CosArray)acroForm.Get(FieldKeys.Fields)!;
            var groupRef = (CosReference)fields.Items[0];
            var group = (CosDictionary)reader.Resolve(groupRef);
            var kids = (CosArray)group.Get(FieldKeys.Kids)!;
            acroForm[CosName.Get("CO")] = new CosArray(kids.Items[0], fields.Items[1]);
            acroForm[FieldKeys.Fields] = reader.Add(fields);
            group[FieldKeys.Kids] = reader.Add(kids);
            reader.MarkChanged(acroFormRef);
            reader.MarkChanged(groupRef);
        });

        var (one, _) = Save(input, _ => { }, new PdfFormSaveOptions { Flatten = FlattenScope.Fields("group.one") });
        using (var saved = PdfForm.Open(one))
        {
            Assert.Equal(["group.two", "other"], saved.Fields.Select(f => f.FullName));
            var order = (CosArray)saved.Reader.Resolve(saved.Tree.AcroForm!.Get(CosName.Get("CO"))!);
            Assert.Equal("other", saved.TextOf(((CosDictionary)saved.Reader.Resolve(Assert.Single(order.Items))).Get(FieldKeys.T)));
        }

        var (group, _) = Save(input, _ => { }, new PdfFormSaveOptions { Flatten = FlattenScope.Fields("group") });
        using (var saved = PdfForm.Open(group))
        {
            Assert.Equal(["other"], saved.Fields.Select(f => f.FullName));
            Assert.Single(((CosArray)saved.Reader.Resolve(saved.Tree.AcroForm!.Get(FieldKeys.Fields)!)).Items);
        }
    }

    [Fact]
    public void Flatten_AnnotsSharedByTwoPages_DrawnOnceFilteredOnBoth()
    {
        var b = new TestFormBuilder();
        b.AddPage();
        b.AddTextField("a", Box, value: "A");
        b.AddTextField("keep", Box2, value: "K");
        var input = Edit(b.Build(), reader =>
        {
            var pages = reader.Pages.ToList();
            var annots = reader.Add(pages[0].Dictionary.Get(Annots)!);
            foreach (var page in pages)
            {
                page.Dictionary[Annots] = annots;
                reader.MarkChanged(page.Reference);
            }
        });

        var (output, _) = Save(input, _ => { }, new PdfFormSaveOptions { Flatten = FlattenScope.Fields("a") });

        using var saved = PdfForm.Open(output);
        Assert.Equal(1, DoCount(PageContent(saved, 0)));
        Assert.Equal(0, DoCount(PageContent(saved, 1)));
        foreach (var page in new[] { 0, 1 })
        {
            Assert.Equal("keep", saved.TextOf(Assert.Single(AnnotDicts(saved, page)).Get(FieldKeys.T)));
        }
    }

    [Fact]
    public void Flatten_AppearanceWithoutFormSubtype_DrawnThroughAFormXObject()
    {
        // Viewers draw a widget appearance without /Subtype /Form, but Do paints only form XObjects (§8.10).
        var b = new TestFormBuilder();
        b.AddTextField("a", Box);
        var input = Edit(b.Build(), reader =>
        {
            var widgetRef = (CosReference)((CosArray)reader.Resolve(reader.Pages[0].Dictionary.Get(Annots)!)).Items[0];
            var appearance = new CosStream(Encoding.ASCII.GetBytes("0 g 0 0 200 20 re f"));
            appearance.Dictionary[CosName.Get("BBox")] = CosArray.OfReals(0, 0, 200, 20);
            ((CosDictionary)reader.Resolve(widgetRef))[FieldKeys.AP] = new CosDictionary { [FieldKeys.N] = reader.Add(appearance) };
            reader.MarkChanged(widgetRef);
        });

        var (output, _) = Save(input, _ => { }, new PdfFormSaveOptions { Flatten = FlattenScope.All });

        using var saved = PdfForm.Open(output);
        var content = PageContent(saved, 0);
        var drawn = DrawnXObject(saved, 0, content);
        Assert.Equal(CosName.Get("Form"), drawn.Dictionary.Get(CosNames.Subtype));
        Assert.Equal("0 g 0 0 200 20 re f", Encoding.Latin1.GetString(saved.Reader.DecodeStream(drawn)));
    }

    [Fact]
    public void Flatten_EncryptedInput_StaysEncrypted_ContentReadable()
    {
        var aes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Data", "Reading", "enc-aes-128.pdf"));
        var b = new TestFormBuilder().WithEncryptionFrom(aes, "user");
        b.AddTextField("name", Box, da: "/Helv 12 Tf 0 g");
        using var form = PdfForm.Open(b.Build(), new PdfFormOpenOptions { Password = "user" });
        form.Text("name").SetValue("Ada");

        var output = SaveBytes(form, new PdfFormSaveOptions { Flatten = FlattenScope.All }, out _);

        Assert.Throws<PdfFormPasswordException>(() => PdfForm.Open(output));
        using var saved = PdfForm.Open(output, new PdfFormOpenOptions { Password = "user" });
        Assert.True(saved.IsEncrypted);
        Assert.Empty(saved.Fields);
        var content = PageContent(saved, 0);
        Assert.StartsWith("q", content, StringComparison.Ordinal);
        Assert.Contains("(Ada) Tj", Encoding.Latin1.GetString(saved.Reader.DecodeStream(DrawnXObject(saved, 0, content))), StringComparison.Ordinal);
    }

    [Fact]
    public void Flatten_NameSelectingOnlySignatureFields_Throws()
    {
        // "g" exists, but its only descendant is a signature field, which a parent's name never flattens.
        var b = new TestFormBuilder();
        b.AddNode("g");
        b.AddSignatureField("sig", SigBox, parent: "g");
        b.AddTextField("other", Box);
        using var form = PdfForm.Open(b.Build());
        using var output = new MemoryStream();

        var e = Assert.Throws<ArgumentException>(() => form.Save(output, new PdfFormSaveOptions { Flatten = FlattenScope.Fields("g") }));
        Assert.Equal("options", e.ParamName);
        Assert.Contains("signature", e.Message, StringComparison.Ordinal);
        Assert.Equal(0, output.Length);

        // Named itself, the signature field is flattened.
        var result = form.Save(output, new PdfFormSaveOptions { Flatten = FlattenScope.Fields("g.sig") });
        Assert.Equal(SaveMode.FullRewrite, result.UsedMode);
    }

    [Fact]
    public void Flatten_KeepXfa_AcroFormRemoved_ReportsXfaRemoved()
    {
        var b = new TestFormBuilder().WithAcroFormEntry("/XFA [(template) <3C74656D706C6174652F3E>]");
        b.AddTextField("a", Box, value: "A");
        b.AddTextField("b", Box2, value: "B");
        var input = b.Build();

        // Every field flattened: /AcroForm goes, and /XFA with it, whatever KeepXfa says.
        var (all, allResult) = Save(input, _ => { }, new PdfFormSaveOptions { KeepXfa = true, Flatten = FlattenScope.All });
        Assert.Contains(allResult.Diagnostics, d => d.Code == FormDiagnosticCode.XfaRemoved);
        Assert.DoesNotContain(allResult.Diagnostics, d => d.Code == FormDiagnosticCode.XfaStale);
        using (var saved = PdfForm.Open(all))
        {
            Assert.Null(saved.Reader.Catalog.Get(AcroForm));
        }

        // One field flattened: /AcroForm stays, so the kept XFA is stale.
        var (one, oneResult) = Save(input, _ => { }, new PdfFormSaveOptions { KeepXfa = true, Flatten = FlattenScope.Fields("a") });
        Assert.Contains(oneResult.Diagnostics, d => d.Code == FormDiagnosticCode.XfaStale);
        Assert.DoesNotContain(oneResult.Diagnostics, d => d.Code == FormDiagnosticCode.XfaRemoved);
        using (var saved = PdfForm.Open(one))
        {
            Assert.True(saved.IsXfaForm);
        }
    }

    [Fact]
    public void Flatten_ManyPagesSharingOneAnnotsArray_FilteredOnce()
    {
        // Hostile: 2,000 pages share one indirect /Annots array of 2,000 entries. Filtering it per page would cost (and
        // write) pages times entries; it is filtered once and every page keeps referring to it.
        const int Pages = 2_000;
        const int Entries = 2_000;
        var b = new TestFormBuilder();
        b.AddTextField("a", Box, value: "A");
        b.AddTextField("keep", Box2, value: "K");
        var input = Edit(b.Build(), reader =>
        {
            var pagesRef = (CosReference)reader.Catalog.Get(CosNames.Pages)!;
            var pagesDict = (CosDictionary)reader.Resolve(pagesRef);
            var kids = (CosArray)reader.Resolve(pagesDict.Get(Kids)!);
            var first = reader.Pages[0];
            var annots = new CosArray([.. ((CosArray)reader.Resolve(first.Dictionary.Get(Annots)!)).Items]);
            var square = reader.Add(new CosDictionary { [CosNames.Type] = CosNames.Annot, [CosNames.Subtype] = CosName.Get("Square"), [CosNames.Rect] = CosArray.OfReals(0, 0, 1, 1) });
            for (var i = 0; i < Entries; i++)
            {
                annots.Add(square);
            }

            var annotsRef = reader.Add(annots);
            first.Dictionary[Annots] = annotsRef;
            reader.MarkChanged(first.Reference);
            for (var i = 1; i < Pages; i++)
            {
                kids.Add(reader.Add(new CosDictionary { [CosNames.Type] = CosNames.Page, [CosNames.Parent] = pagesRef, [CosNames.MediaBox] = CosArray.OfReals(0, 0, 612, 792), [Annots] = annotsRef }));
            }

            pagesDict[CosNames.Count] = new CosInteger(Pages);
            reader.MarkChanged(pagesRef);
        });

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var (output, _) = Save(input, _ => { }, new PdfFormSaveOptions { Flatten = FlattenScope.Fields("a") });
        watch.Stop();

        Assert.True(output.Length < 2 * input.Length, $"the output grew from {input.Length} to {output.Length} bytes");
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"flattening took {watch.Elapsed}");
        using var saved = PdfForm.Open(output);
        Assert.Equal(1, DoCount(PageContent(saved, 0)));
        Assert.Equal(0, DoCount(PageContent(saved, Pages - 1)));
        Assert.Equal(Entries + 1, AnnotDicts(saved, Pages - 1).Count);
        Assert.Equal(["keep"], saved.Fields.Select(f => f.FullName));
    }

    [Fact]
    public void Flatten_Tagged_SharedParentTreeKidsWithCycle_WalkedOnce()
    {
        // Hostile: 1,500 parent-tree nodes each list the same indirect /Kids array, which lists them all (a cycle).
        // Walking that array once per node would be 2.25 million steps, past the walk's limit; it is walked once.
        const int Nodes = 1_500;
        var b = new TestFormBuilder();
        b.AddTextField("a", Box, value: "A");
        b.AddTextField("b", Box2, value: "B");
        var input = Edit(b.Build(), reader =>
        {
            var widgets = ((CosArray)reader.Resolve(reader.Pages[0].Dictionary.Get(Annots)!)).Items.Cast<CosReference>().ToList();
            var element = reader.Add(new CosDictionary { [CosNames.Type] = CosName.Get("StructElem"), [CosNames.S] = CosName.Get("Form") });
            var shared = new CosArray();
            var sharedRef = reader.Add(shared);
            for (var i = 0; i < Nodes; i++)
            {
                var nums = i < 2 ? new CosArray(new CosInteger(i), element) : new CosArray();
                shared.Add(reader.Add(new CosDictionary { [Kids] = sharedRef, [Nums] = nums }));
            }

            var root = reader.Add(new CosDictionary { [CosNames.Type] = StructTreeRoot, [K] = element, [ParentTree] = new CosDictionary { [Kids] = sharedRef } });
            reader.Catalog[StructTreeRoot] = root;
            reader.MarkChanged(reader.CatalogReference!);
            for (var i = 0; i < 2; i++)
            {
                ((CosDictionary)reader.Resolve(widgets[i]))[CosName.Get("StructParent")] = new CosInteger(i);
                reader.MarkChanged(widgets[i]);
            }
        });

        var (output, result) = Save(input, _ => { }, new PdfFormSaveOptions { Flatten = FlattenScope.Fields("a") });

        Assert.DoesNotContain(result.Diagnostics, d => d.Code == FormDiagnosticCode.ObjectSkipped);
        using var saved = PdfForm.Open(output);
        var rootDict = (CosDictionary)saved.Reader.Resolve(saved.Reader.Catalog.Get(StructTreeRoot)!);
        var sharedKids = (CosArray)saved.Reader.Resolve(((CosDictionary)saved.Reader.Resolve(rootDict.Get(ParentTree)!)).Get(Kids)!);
        var keys = sharedKids.Items.SelectMany(kid =>
            ((CosArray)saved.Reader.Resolve(((CosDictionary)saved.Reader.Resolve(kid)).Get(Nums)!)).Items.Where((_, i) => i % 2 == 0)
                .Select(k => ((CosInteger)saved.Reader.Resolve(k)).Value)).ToList();
        Assert.Equal([1L], keys);
    }

    [Fact]
    public void Flatten_Tagged_TooDeepStructureTree_ReportsObjectSkipped()
    {
        var b = new TestFormBuilder();
        b.AddTextField("a", Box, value: "A");
        var input = Edit(b.Build(), reader =>
        {
            var page = reader.Pages[0];
            var widget = (CosReference)((CosArray)reader.Resolve(page.Dictionary.Get(Annots)!)).Items[0];
            CosValue k = new CosDictionary { [CosNames.Type] = CosName.Get("OBJR"), [Obj] = widget };
            for (var i = 0; i < StructureTreeCleanerDepth + 10; i++)
            {
                k = reader.Add(new CosDictionary { [CosNames.S] = CosName.Get("Div"), [K] = k });
            }

            reader.Catalog[StructTreeRoot] = reader.Add(new CosDictionary { [CosNames.Type] = StructTreeRoot, [K] = k });
            reader.MarkChanged(reader.CatalogReference!);
        });

        var (output, result) = Save(input, _ => { }, new PdfFormSaveOptions { Flatten = FlattenScope.All });

        Assert.Contains(result.Diagnostics, d => d.Code == FormDiagnosticCode.ObjectSkipped && d.Message.Contains("structure tree", StringComparison.Ordinal));
        using var saved = PdfForm.Open(output);
        Assert.Empty(saved.Fields);
    }

    [Fact]
    public void Flatten_ThirdPartyAppearanceWithoutFontResources_GetsTheFormsFonts()
    {
        // The appearance names /Helv but has no /Resources: a viewer drawing the widget falls back on /AcroForm /DR,
        // which page content cannot. Once /AcroForm is gone the drawing must carry the font itself.
        var b = new TestFormBuilder();
        b.AddTextField("a", Box);
        var input = Edit(b.Build(), reader =>
        {
            var widgetRef = (CosReference)((CosArray)reader.Resolve(reader.Pages[0].Dictionary.Get(Annots)!)).Items[0];
            var appearance = new CosStream(Encoding.ASCII.GetBytes("BT /Helv 12 Tf 2 5 Td (Hi) Tj ET"));
            appearance.Dictionary[CosNames.Subtype] = CosName.Get("Form");
            appearance.Dictionary[CosName.Get("BBox")] = CosArray.OfReals(0, 0, 200, 20);
            ((CosDictionary)reader.Resolve(widgetRef))[FieldKeys.AP] = new CosDictionary { [FieldKeys.N] = reader.Add(appearance) };
            reader.MarkChanged(widgetRef);
        });

        var (output, _) = Save(input, _ => { }, new PdfFormSaveOptions { Flatten = FlattenScope.All });

        using var saved = PdfForm.Open(output);
        Assert.Null(saved.Reader.Catalog.Get(AcroForm));
        var drawn = DrawnXObject(saved, 0, PageContent(saved, 0));
        Assert.Equal("BT /Helv 12 Tf 2 5 Td (Hi) Tj ET", Encoding.Latin1.GetString(saved.Reader.DecodeStream(drawn)));
        var resources = (CosDictionary)saved.Reader.Resolve(drawn.Dictionary.Get(CosNames.Resources)!);
        var fonts = (CosDictionary)saved.Reader.Resolve(resources.Get(CosNames.Font)!);
        var helv = (CosDictionary)saved.Reader.Resolve(fonts.Get(CosName.Get("Helv"))!);
        Assert.Equal(CosName.Get("Helvetica"), helv.Get(CosNames.BaseFont));
    }

    [Fact]
    public void Flatten_ThirdPartyAppearanceWithEscapedFontName_GetsTheFormsFont()
    {
        // "/He#6Cv" is the name Helv written with a #XX escape (§7.3.5): the scan for the fonts the content selects
        // decodes it, so the drawing gets /Helv from /DR.
        var b = new TestFormBuilder();
        b.AddTextField("a", Box);
        var input = Edit(b.Build(), reader =>
        {
            var widgetRef = (CosReference)((CosArray)reader.Resolve(reader.Pages[0].Dictionary.Get(Annots)!)).Items[0];
            var appearance = new CosStream(Encoding.ASCII.GetBytes("BT /He#6Cv 12 Tf 2 5 Td (Hi) Tj ET"));
            appearance.Dictionary[CosNames.Subtype] = CosName.Get("Form");
            appearance.Dictionary[CosName.Get("BBox")] = CosArray.OfReals(0, 0, 200, 20);
            ((CosDictionary)reader.Resolve(widgetRef))[FieldKeys.AP] = new CosDictionary { [FieldKeys.N] = reader.Add(appearance) };
            reader.MarkChanged(widgetRef);
        });

        var (output, _) = Save(input, _ => { }, new PdfFormSaveOptions { Flatten = FlattenScope.All });

        using var saved = PdfForm.Open(output);
        var drawn = DrawnXObject(saved, 0, PageContent(saved, 0));
        var resources = (CosDictionary)saved.Reader.Resolve(drawn.Dictionary.Get(CosNames.Resources)!);
        var fonts = (CosDictionary)saved.Reader.Resolve(resources.Get(CosNames.Font)!);
        var helv = (CosDictionary)saved.Reader.Resolve(fonts.Get(CosName.Get("Helv"))!);
        Assert.Equal(CosName.Get("Helvetica"), helv.Get(CosNames.BaseFont));
    }

    [Fact]
    public void Flatten_FallbackFontThatForbidsSubsetting_EmbeddedInFull()
    {
        // OS/2 fsType 0x0100 (no subsetting): the font may be embedded, but only in full, also when only a flattened
        // field draws it.
        var family = RegisterWithFsType("Charta Flatten No Subsetting", 'ğ', 0x0100);
        var b = new TestFormBuilder();
        b.AddTextField("a", Box, da: "/Helv 12 Tf 0 g");
        var options = new PdfFormSaveOptions { Flatten = FlattenScope.Fields("a"), FallbackFonts = [family] };

        var (output, result) = Save(b.Build(), f => f.Text("a").SetValue("ğ"), options);

        Assert.DoesNotContain(result.Diagnostics, d => d.Code == FormDiagnosticCode.FontEmbeddingRestricted);
        using var saved = PdfForm.Open(output);
        var font = DrawnFont(saved);
        Assert.DoesNotContain("+", Assert.IsType<CosName>(font.Get(CosNames.BaseFont)).Value, StringComparison.Ordinal);
    }

    [Fact]
    public void Flatten_WidgetWithOptionalContent_DrawnInsideItsGroup()
    {
        // A widget with /OC (§8.11.3.3) is visible only while its group is on: its drawing is marked content
        // "/OC /name BDC … EMC" whose name the page's /Properties maps to the same group.
        var b = new TestFormBuilder();
        b.AddTextField("a", Box, value: "A");
        b.AddTextField("b", Box2, value: "B");
        CosReference? group = null;
        var input = Edit(b.Build(), reader =>
        {
            group = reader.Add(new CosDictionary { [CosNames.Type] = CosName.Get("OCG"), [CosName.Get("Name")] = new CosString(Encoding.ASCII.GetBytes("Layer")) });
            reader.Catalog[CosName.Get("OCProperties")] = new CosDictionary
            {
                [CosName.Get("OCGs")] = new CosArray(group),
                [CosName.Get("D")] = new CosDictionary { [CosName.Get("ON")] = new CosArray(group) },
            };
            reader.MarkChanged(reader.CatalogReference!);
            var widgetRef = (CosReference)((CosArray)reader.Resolve(reader.Pages[0].Dictionary.Get(Annots)!)).Items[0];
            ((CosDictionary)reader.Resolve(widgetRef))[CosName.Get("OC")] = group;
            reader.MarkChanged(widgetRef);
        });

        var (output, _) = Save(input, _ => { }, new PdfFormSaveOptions { Flatten = FlattenScope.All });

        using var saved = PdfForm.Open(output);
        var content = PageContent(saved, 0);
        Assert.Equal(2, DoCount(content));
        var marked = Regex.Match(content, @"/OC /([^\s/]+) BDC\nq [^\n]* cm /[^\s/]+ Do Q\nEMC\n");
        Assert.True(marked.Success, content);
        Assert.Equal(1, Regex.Count(content, "BDC"));
        var properties = (CosDictionary)saved.Reader.Resolve(saved.Reader.Pages[0].Resources.Get(CosName.Get("Properties"))!);
        var drawnGroup = (CosDictionary)saved.Reader.Resolve(properties.Get(CosName.Get(marked.Groups[1].Value))!);
        Assert.Equal(CosName.Get("OCG"), drawnGroup.Get(CosNames.Type));
        Assert.Equal("Layer", saved.TextOf(drawnGroup.Get(CosName.Get("Name"))));
    }

    [Fact]
    public void Flatten_WidgetWithoutArea_ReportsThatItsValueIsNotInTheOutput()
    {
        var b = new TestFormBuilder();
        b.AddTextField("flat", [100, 100, 100, 120], da: "/Helv 12 Tf 0 g");

        var (_, result) = Save(b.Build(), f => f.Text("flat").SetValue("Lost"), new PdfFormSaveOptions { Flatten = FlattenScope.All });

        var skipped = Assert.Single(result.Diagnostics, d => d.Code == FormDiagnosticCode.AppearanceSkipped);
        Assert.Equal(FormDiagnosticSeverity.Info, skipped.Severity);
        Assert.Equal("flat", skipped.FieldName);
        Assert.Contains("value is not present in the flattened output", skipped.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Flatten_AppearanceThatCannotBeDrawn_ReportsThatItsValueIsNotInTheOutput()
    {
        var b = new TestFormBuilder();
        b.AddTextField("a", Box, value: "Kept?");
        var input = Edit(b.Build(), reader =>
        {
            var widgetRef = (CosReference)((CosArray)reader.Resolve(reader.Pages[0].Dictionary.Get(Annots)!)).Items[0];
            var appearance = new CosStream(Encoding.ASCII.GetBytes("BT /Helv 12 Tf (Kept?) Tj ET"));
            appearance.Dictionary[CosNames.Subtype] = CosName.Get("Form");
            appearance.Dictionary[CosName.Get("BBox")] = CosArray.OfReals(0, 0, 0, 0);
            ((CosDictionary)reader.Resolve(widgetRef))[FieldKeys.AP] = new CosDictionary { [FieldKeys.N] = reader.Add(appearance) };
            reader.MarkChanged(widgetRef);
        });

        var (_, result) = Save(input, _ => { }, new PdfFormSaveOptions { Flatten = FlattenScope.All });

        var skipped = Assert.Single(result.Diagnostics, d => d.Code == FormDiagnosticCode.AppearanceSkipped);
        Assert.Equal(FormDiagnosticSeverity.Info, skipped.Severity);
        Assert.Contains("value is not present in the flattened output", skipped.Message, StringComparison.Ordinal);
    }

    // ---- Helpers ------------------------------------------------------------------------------------------------------

    /// <summary>Registers a synthetic TrueType font (three glyphs from <paramref name="firstChar"/>) whose OS/2 fsType is <paramref name="fsType"/>; returns the family.</summary>
    private static string RegisterWithFsType(string family, char firstChar, ushort fsType)
    {
        var bytes = Charta.Smoke.SyntheticFont.Build(firstChar, weightClass: 400, familyName: family);

        // OS/2 fsType is at offset 8 of the table; the parser does not check the table checksum.
        var numTables = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(4));
        for (var i = 0; i < numTables; i++)
        {
            var record = 12 + (16 * i);
            if (Encoding.ASCII.GetString(bytes, record, 4) == "OS/2")
            {
                var offset = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(record + 8));
                System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(offset + 8), fsType);
            }
        }

        FontManager.RegisterFont(bytes);
        return family;
    }

    private const int StructureTreeCleanerDepth = Saving.StructureTreeCleaner.MaxDepth;

    internal static (byte[] Output, FormSaveResult Result) Save(byte[] pdf, Action<PdfForm> fill, PdfFormSaveOptions options)
    {
        using var form = PdfForm.Open(pdf);
        fill(form);
        var output = SaveBytes(form, options, out var result);
        return (output, result);
    }

    internal static byte[] SaveBytes(PdfForm form, PdfFormSaveOptions options, out FormSaveResult result)
    {
        using var output = new MemoryStream();
        result = form.Save(output, options);
        return output.ToArray();
    }

    /// <summary>The file after <paramref name="edit"/> changed its object graph (through the reader's mutation API), rewritten.</summary>
    internal static byte[] Edit(byte[] pdf, Action<PdfDocumentReader> edit)
    {
        using var input = new MemoryStream(pdf);
        using var reader = PdfDocumentReader.Open(input);
        edit(reader);
        using var output = new MemoryStream();
        FullRewriteWriter.Write(reader, output, PdfWriterOptions.Default);
        return output.ToArray();
    }

    /// <summary>The decoded /Contents of a page, its streams joined by newlines.</summary>
    internal static string PageContent(PdfForm form, int page)
    {
        var reader = form.Reader;
        var contents = reader.Pages[page].Dictionary.Get(CosNames.Contents);
        if (contents is null)
        {
            return string.Empty;
        }

        var streams = reader.Resolve(contents) is CosArray array ? array.Items.Select(reader.Resolve) : [reader.Resolve(contents)];
        return string.Join('\n', streams.OfType<CosStream>().Select(s => Encoding.Latin1.GetString(reader.DecodeStream(s))));
    }

    internal static int DoCount(string content) => Regex.Count(content, @"/[^\s/\[\]()<>]+\s+Do\b");

    /// <summary>The form XObject the page's one <c>Do</c> paints.</summary>
    internal static CosStream DrawnXObject(PdfForm form, int page, string content)
    {
        var name = Regex.Match(content, @"/([^\s/\[\]()<>]+)\s+Do\b").Groups[1].Value;
        var xobjects = (CosDictionary)form.Reader.Resolve(form.Reader.Pages[page].Resources.Get(XObject)!);
        return Assert.IsType<CosStream>(form.Reader.Resolve(xobjects.Get(CosName.Get(name))!));
    }

    private static double[] Inset(double[] rect, double by) => [rect[0] + by, rect[1] + by, rect[2] - by, rect[3] - by];

    private static double[] Numbers(PdfForm form, CosValue? value) =>
        [.. Assert.IsType<CosArray>(form.Reader.Resolve(value!)).Items.Select(v => CosValues.AsNumber(form.Reader.Resolve(v))!.Value)];

    private static List<CosDictionary> AnnotDicts(PdfForm form, int page) =>
        form.Reader.Resolve(form.Reader.Pages[page].Dictionary.Get(Annots) ?? CosNull.Instance) is CosArray annots
            ? [.. annots.Items.Select(form.Reader.Resolve).OfType<CosDictionary>()]
            : [];

    private static List<string> XObjectNames(PdfForm form, CosDictionary resources) =>
        form.Reader.Resolve(resources.Get(XObject) ?? CosNull.Instance) is CosDictionary xobjects
            ? [.. xobjects.Entries.Select(e => e.Key.Value).Order(StringComparer.Ordinal)]
            : [];

    private static CosDictionary? DrFonts(PdfForm form) =>
        form.Reader.Resolve(form.Tree.AcroForm?.Get(DR) ?? CosNull.Instance) is CosDictionary dr
            ? form.Reader.Resolve(dr.Get(CosNames.Font) ?? CosNull.Instance) as CosDictionary
            : null;

    /// <summary>The one embedded (Type0) font of the appearance the page's one <c>Do</c> paints.</summary>
    private static CosDictionary DrawnFont(PdfForm form)
    {
        var drawn = DrawnXObject(form, 0, PageContent(form, 0));
        var resources = (CosDictionary)form.Reader.Resolve(drawn.Dictionary.Get(CosNames.Resources)!);
        var fonts = (CosDictionary)form.Reader.Resolve(resources.Get(CosNames.Font)!);
        return Assert.Single(fonts.Entries.Select(e => (CosDictionary)form.Reader.Resolve(e.Value)), f => f.Get(CosNames.Subtype) is CosName { Value: "Type0" });
    }

    /// <summary>The objects every /OBJR under <paramref name="k"/> points at.</summary>
    private static List<CosDictionary> ObjrTargets(PdfForm form, CosValue k)
    {
        var found = new List<CosDictionary>();
        var stack = new Stack<CosValue>([k]);
        while (stack.Count > 0)
        {
            switch (form.Reader.Resolve(stack.Pop()))
            {
                case CosArray array:
                    foreach (var item in array.Items)
                    {
                        stack.Push(item);
                    }

                    break;
                case CosDictionary dict when dict.Get(Obj) is { } target:
                    found.Add((CosDictionary)form.Reader.Resolve(target));
                    break;
                case CosDictionary dict when dict.Get(K) is { } kids:
                    stack.Push(kids);
                    break;
            }
        }

        return found;
    }

    /// <summary>The keys of a number tree (§7.9.7), in order.</summary>
    private static List<long> ParentTreeKeys(PdfForm form, CosValue node)
    {
        var dict = (CosDictionary)form.Reader.Resolve(node);
        var keys = new List<long>();
        if (form.Reader.Resolve(dict.Get(Nums) ?? CosNull.Instance) is CosArray nums)
        {
            for (var i = 0; i + 1 < nums.Count; i += 2)
            {
                keys.Add(((CosInteger)form.Reader.Resolve(nums.Items[i])).Value);
            }
        }

        if (form.Reader.Resolve(dict.Get(Kids) ?? CosNull.Instance) is CosArray kids)
        {
            foreach (var kid in kids.Items)
            {
                keys.AddRange(ParentTreeKeys(form, kid));
            }
        }

        return keys;
    }
}
