// 1.59.0: wall_type_layers, type_duplicate, join_geometry. Small general tools for modelling a detail as editable
// elements: a basic wall type built from a list of layers (outside to inside), a copy of any type with some of its
// parameters changed (so only chosen instances change), and "this element cuts that one" (Join Geometry, order set).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace BarrGazetas.RevitMcp
{
    internal static partial class SurveyTools
    {
        private static MaterialFunctionAssignment LayerFunction(string f)
        {
            switch ((f ?? "structure").Trim().ToLowerInvariant())
            {
                case "finish1": case "finish 1": case "finish": return MaterialFunctionAssignment.Finish1;
                case "finish2": case "finish 2": return MaterialFunctionAssignment.Finish2;
                case "substrate": return MaterialFunctionAssignment.Substrate;
                case "insulation": case "thermal": case "air": return MaterialFunctionAssignment.Insulation;
                case "membrane": return MaterialFunctionAssignment.Membrane;
                default: return MaterialFunctionAssignment.Structure;
            }
        }

        private static ElementId MaterialNamed(Document doc, string name, List<string> made)
        {
            if (string.IsNullOrWhiteSpace(name)) return ElementId.InvalidElementId;
            var mats = new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>().ToList();
            var m = mats.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (m != null) return m.Id;
            var id = Material.Create(doc, name);
            made.Add(name);
            return id;
        }

        public static IEnumerable<RevitTool> TypeJoin()
        {
            yield return new RevitTool
            {
                Name = "wall_type_layers",
                Write = true,
                Description = "Make (or update) a basic wall type from layers listed OUTSIDE to INSIDE: [{function: Finish1|Finish2|Structure|Substrate|Insulation|Membrane, material (name; made if missing), mm}]. " +
                              "Made by duplicating base_type (default the first basic wall type). If a type of that name exists it is updated only with update: true (every wall of it changes). Returns the type id and total thickness. One undo step.",
                InputSchema = Schema(
                    ("name", S("string", "New type name"), true),
                    ("layers", Arr("object", "Layers outside to inside: {function, material, mm}"), true),
                    ("base_type", S("string", "Basic wall type to duplicate (default the first)"), false),
                    ("update", S("boolean", "Change an existing type of that name (default false)"), false)),
                Run = (app, a) =>
                {
                    var doc = Writable(app);
                    string name = Args.Str(a, "name") ?? throw new ArgumentException("Give name.");
                    var items = (a?["layers"] as JsonArray)?.OfType<JsonObject>().ToList() ?? throw new ArgumentException("Give layers.");
                    var made = new List<string>(); var notes = new List<string>();
                    var basics = new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>().Where(t => t.Kind == WallKind.Basic).ToList();
                    var existing = basics.FirstOrDefault(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                    if (existing != null && Args.Bool(a, "update") != true) throw new ArgumentException($"Wall type \"{name}\" exists; pass update: true to change it (every wall of that type changes).");
                    WallType wt = null; double total = 0;
                    var revit = BuildTools.Tx.Run(doc, "MCP: wall type layers", () =>
                    {
                        wt = existing ?? ((Args.Str(a, "base_type") is string bn ? basics.FirstOrDefault(t => t.Name.Equals(bn, StringComparison.OrdinalIgnoreCase)) : null) ?? basics.First()).Duplicate(name) as WallType;
                        var layers = new List<CompoundStructureLayer>();
                        foreach (var it in items)
                        {
                            double mm = Args.Dbl(it, "mm") ?? 0;
                            var fn = LayerFunction(Args.Str(it, "function"));
                            if (fn == MaterialFunctionAssignment.Membrane) mm = 0;
                            layers.Add(new CompoundStructureLayer(mm / Mm, fn, MaterialNamed(doc, Args.Str(it, "material"), made)));
                            total += mm;
                        }
                        var cs = CompoundStructure.CreateSimpleCompoundStructure(layers);
                        int structural = layers.FindIndex(l => l.Function == MaterialFunctionAssignment.Structure);
                        if (structural >= 0) cs.StructuralMaterialIndex = structural;
                        if (!cs.IsValid(doc, out var errs, out _)) notes.Add("Revit reports the layer list as not valid: " + string.Join(", ", errs.Select(e => e.ToString())));
                        wt.SetCompoundStructure(cs);
                    });
                    return new { type_id = wt.Id.Value, name = wt.Name, total_mm = Math.Round(total, 1), layers = items.Count, materials_made = made, updated = existing != null, notes, revit };
                }
            };

            yield return new RevitTool
            {
                Name = "type_duplicate",
                Write = true,
                Description = "Copy a type (any category: window, door, family symbol, wall...) under new_name and set some of its type parameters on the copy (parameters {name: value}, values as text in project units), " +
                              "then optionally give the copy to instances (element_ids) so only they change. If new_name exists it is reused and its parameters set. One undo step.",
                InputSchema = Schema(
                    ("type_id", S("integer", "The type to copy"), false),
                    ("from_element", S("integer", "Or an instance whose type to copy"), false),
                    ("new_name", S("string", "Name of the copy"), true),
                    ("parameters", Obj("Type parameters to set on the copy, name: value"), false),
                    ("element_ids", Arr("integer", "Instances to switch to the copy"), false)),
                Run = (app, a) =>
                {
                    var doc = Writable(app);
                    ElementType src = Args.Long(a, "type_id") is long tid ? doc.GetElement(new ElementId(tid)) as ElementType
                        : Args.Long(a, "from_element") is long eid ? doc.GetElement(doc.GetElement(new ElementId(eid))?.GetTypeId() ?? ElementId.InvalidElementId) as ElementType : null;
                    if (src == null) throw new ArgumentException("Give type_id or from_element.");
                    string nn = Args.Str(a, "new_name") ?? throw new ArgumentException("Give new_name.");
                    var notes = new List<string>(); ElementType copy = null; var switched = new List<long>();
                    var revit = BuildTools.Tx.Run(doc, "MCP: duplicate type", () =>
                    {
                        copy = new FilteredElementCollector(doc).OfClass(src.GetType()).Cast<ElementType>()
                                   .FirstOrDefault(t => t.Name.Equals(nn, StringComparison.OrdinalIgnoreCase) && t.Category?.Id == src.Category?.Id
                                                        && (!(t is FamilySymbol fs) || !(src is FamilySymbol ss) || fs.Family.Id == ss.Family.Id))
                               ?? src.Duplicate(nn);
                        foreach (var kv in (a?["parameters"] as JsonObject) ?? new JsonObject())
                        {
                            var p = copy.LookupParameter(kv.Key);
                            string v = kv.Value?.ToString() ?? "";
                            if (p == null || p.IsReadOnly) { notes.Add($"\"{kv.Key}\" missing or read-only"); continue; }
                            bool ok = p.StorageType == StorageType.String ? p.Set(v)
                                    : p.StorageType == StorageType.Integer && (v.Equals("true", StringComparison.OrdinalIgnoreCase) || v.Equals("false", StringComparison.OrdinalIgnoreCase)) ? p.Set(v.Equals("true", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                                    : p.SetValueString(v);
                            if (!ok) notes.Add($"\"{kv.Key}\" refused \"{v}\"");
                        }
                        foreach (var n in (a?["element_ids"] as JsonArray) ?? new JsonArray())
                        {
                            var e = doc.GetElement(new ElementId((long)(double)n));
                            if (e == null) { notes.Add($"{n}: not found"); continue; }
                            e.ChangeTypeId(copy.Id); switched.Add(e.Id.Value);
                        }
                    });
                    return new { type_id = copy.Id.Value, name = copy.Name, from = src.Name, switched, notes, revit };
                }
            };

            // 1.59.21: make a wall type's facing layer wrap round free ends / inserts (Revit's "Wrapping at Ends/Inserts" plus
            // each layer's Wraps tick). Only layers OUTSIDE the core wrap, so exterior_shell can move the core boundary
            // (and give those layers a finish function) when the brick was modelled as a core Structure layer.
            yield return new RevitTool
            {
                Name = "wall_type_wrap",
                Write = true,
                Description = "Make layers of a basic wall type wrap round the wall's free ends and/or inserts. at_ends: none|exterior|interior; at_inserts: none|exterior|interior|both; " +
                              "wraps: [layer indexes, 0 = outermost] that wrap (the others are unticked; default: every layer outside the core); exterior_shell: n puts the outer n layers outside the core " +
                              "(a Structure layer among them becomes Finish1: only layers outside the core can wrap). Wrapping shows only at free ends (not joined) and at inserts. Every wall of the type changes. " +
                              "Without confirm: true it only lists the type's layers and settings. One undo step.",
                InputSchema = Schema(
                    ("type", S("string", "Wall type name or id"), true),
                    ("at_ends", S("string", "none | exterior | interior"), false),
                    ("at_inserts", S("string", "none | exterior | interior | both"), false),
                    ("wraps", Arr("integer", "Layer indexes (0 = outermost) that wrap"), false),
                    ("exterior_shell", S("integer", "Number of outer layers to put outside the core"), false),
                    ("interior_shell", S("integer", "Number of inner layers to put outside the core (a wrap returns to the far side of the core)"), false),
                    ("confirm", S("boolean", "true to change"), false)),
                Run = (app, a) =>
                {
                    var doc = Writable(app);
                    string tn = Args.Str(a, "type") ?? throw new ArgumentException("Give type.");
                    var wt = (long.TryParse(tn, out long tid) ? doc.GetElement(new ElementId(tid)) as WallType
                              : new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>().FirstOrDefault(t => t.Name.Equals(tn, StringComparison.OrdinalIgnoreCase)))
                             ?? throw new ArgumentException($"No wall type \"{tn}\".");
                    if (wt.Kind != WallKind.Basic) throw new ArgumentException($"\"{wt.Name}\" is not a basic wall type.");
                    object Describe()
                    {
                        var c = wt.GetCompoundStructure();
                        return new
                        {
                            type = wt.Name, id = wt.Id.Value,
                            atEnds = wt.get_Parameter(BuiltInParameter.WRAPPING_AT_ENDS_PARAM)?.AsValueString(),
                            atInserts = wt.get_Parameter(BuiltInParameter.WRAPPING_AT_INSERTS_PARAM)?.AsValueString(),
                            exteriorShell = c.GetNumberOfShellLayers(ShellLayerType.Exterior), interiorShell = c.GetNumberOfShellLayers(ShellLayerType.Interior),
                            layers = c.GetLayers().Select((l, i) => new { index = i, function = l.Function.ToString(), material = (doc.GetElement(l.MaterialId) as Material)?.Name, mm = Math.Round(l.Width * Mm, 1), wraps = c.ParticipatesInWrapping(i) }).ToList(),
                        };
                    }
                    if (Args.Bool(a, "confirm") != true) return new { now = Describe(), next = "Give at_ends / at_inserts / wraps / exterior_shell with confirm: true." };
                    int Code(string v, bool inserts)
                    {
                        switch ((v ?? "").Trim().ToLowerInvariant())
                        {
                            case "none": case "do not wrap": return 0;
                            case "exterior": return 1;
                            case "interior": return 2;
                            case "both": if (inserts) return 3; break;
                        }
                        throw new ArgumentException($"\"{v}\": use none, exterior, interior{(inserts ? " or both" : "")}.");
                    }
                    var notes = new List<string>();
                    var revit = BuildTools.Tx.Run(doc, "MCP: wall type wrapping", () =>
                    {
                        var cs = wt.GetCompoundStructure();
                        int n = cs.LayerCount;
                        if (Args.Long(a, "exterior_shell") is long sh)
                        {
                            for (int i = 0; i < sh && i < n; i++)
                                if (cs.GetLayerFunction(i) == MaterialFunctionAssignment.Structure) { cs.SetLayerFunction(i, MaterialFunctionAssignment.Finish1); notes.Add($"layer {i}: Structure -> Finish1"); }
                            cs.SetNumberOfShellLayers(ShellLayerType.Exterior, (int)sh);
                            if (cs.StructuralMaterialIndex < sh) { int s = Enumerable.Range((int)sh, n - (int)sh).FirstOrDefault(i => cs.GetLayerFunction(i) == MaterialFunctionAssignment.Structure); cs.StructuralMaterialIndex = s; }
                        }
                        // 1.59.22: the inner n layers outside the core. A wrap runs round the end to the far side of the core,
                        // so this sets how deep an exterior wrap returns (e.g. brick returning only to the back of the insulation).
                        if (Args.Long(a, "interior_shell") is long ish)
                        {
                            int ext = cs.GetNumberOfShellLayers(ShellLayerType.Exterior);
                            if (ext + ish >= n) throw new ArgumentException($"interior_shell {ish} leaves no core ({n} layers, {ext} in the exterior shell).");
                            cs.SetNumberOfShellLayers(ShellLayerType.Interior, (int)ish);
                            int lastCore = n - (int)ish - 1;
                            if (cs.StructuralMaterialIndex > lastCore || cs.StructuralMaterialIndex < ext) cs.StructuralMaterialIndex = ext;
                        }
                        if (a?["wraps"] is JsonArray wr)
                        {
                            var set = wr.Select(x => (int)(double)x).ToHashSet();
                            for (int i = 0; i < n; i++) if (cs.IsLayerValid(i, cs.GetLayers()[i])) { try { cs.SetParticipatesInWrapping(i, set.Contains(i)); } catch (Exception ex) { if (set.Contains(i)) notes.Add($"layer {i} can't wrap: {ex.Message}"); } }
                        }
                        if (!cs.IsValid(doc, out var errs, out _)) throw new InvalidOperationException("Revit refuses the layers: " + string.Join(", ", errs.Select(e => e.ToString())));
                        wt.SetCompoundStructure(cs);
                        if (Args.Str(a, "at_ends") is string e1) wt.get_Parameter(BuiltInParameter.WRAPPING_AT_ENDS_PARAM).Set(Code(e1, false));
                        if (Args.Str(a, "at_inserts") is string e2) wt.get_Parameter(BuiltInParameter.WRAPPING_AT_INSERTS_PARAM).Set(Code(e2, true));
                    });
                    return new { now = Describe(), notes, revit, undo = "One undo step in Revit." };
                }
            };

            yield return new RevitTool
            {
                Name = "join_geometry",
                Write = true,
                Description = "Join geometry so that the first element of each pair CUTS the second ([[cutter, cut], ...]): e.g. a brick return cutting the wall it overlaps. Joins them if not joined, switches the order if needed; unjoin: true takes the join off instead. One undo step.",
                InputSchema = Schema(
                    ("pairs", Arr("array", "[[cutter_id, cut_id], ...]"), true),
                    ("unjoin", S("boolean", "Remove the joins instead (default false)"), false)),
                Run = (app, a) =>
                {
                    var doc = Writable(app);
                    var pairs = (a?["pairs"] as JsonArray)?.OfType<JsonArray>().Select(p => (c: (long)(double)p[0], k: (long)(double)p[1])).ToList() ?? throw new ArgumentException("Give pairs.");
                    bool unjoin = Args.Bool(a, "unjoin") == true;
                    var done = new List<object>(); var failed = new List<object>();
                    var revit = BuildTools.Tx.Run(doc, unjoin ? "MCP: unjoin geometry" : "MCP: join geometry", () =>
                    {
                        foreach (var (c, k) in pairs)
                        {
                            var ec = doc.GetElement(new ElementId(c)); var ek = doc.GetElement(new ElementId(k));
                            if (ec == null || ek == null) { failed.Add(new { cutter = c, cut = k, why = "not found" }); continue; }
                            try
                            {
                                bool joined = JoinGeometryUtils.AreElementsJoined(doc, ec, ek);
                                if (unjoin) { if (joined) JoinGeometryUtils.UnjoinGeometry(doc, ec, ek); done.Add(new { cutter = c, cut = k, unjoined = joined }); continue; }
                                if (!joined) JoinGeometryUtils.JoinGeometry(doc, ec, ek);
                                if (!JoinGeometryUtils.IsCuttingElementInJoin(doc, ec, ek)) JoinGeometryUtils.SwitchJoinOrder(doc, ec, ek);
                                done.Add(new { cutter = c, cut = k, newly_joined = !joined });
                            }
                            catch (Exception ex) { failed.Add(new { cutter = c, cut = k, why = ex.Message }); }
                        }
                    });
                    return new { done, failed, revit };
                }
            };

            // 1.59.14: void_cuts. A person's in-place void that trims a wall (Mount Row L03 corner) copied to the floors below:
            // CopyElement makes the copy, but the cut is a relationship (InstanceVoidCutUtils) that has to be made again.
            yield return new RevitTool
            {
                Name = "void_cuts",
                Write = true,
                Description = "Voids that cut other elements (in-place or loaded families with unattached voids). Without copies: lists what element_id cuts and what cuts it. " +
                              "With copies [{dx, dy, dz, cut: [ids]}] (mm): copies element_id by each offset and makes each copy cut the elements listed in its cut. One undo step. " +
                              "Use it to repeat a void someone modelled on one floor onto others: list it first, then copy with dz = level difference and cut = that floor's matching elements.",
                InputSchema = Schema(
                    ("element_id", S("integer", "The void (family instance)"), true),
                    ("copies", Arr("object", "[{dx, dy, dz, cut: [element ids]}]"), false),
                    ("cut", Arr("integer", "Make element_id itself cut these elements (no copying)"), false)),
                Run = (app, a) =>
                {
                    var doc = Writable(app);
                    var src = doc.GetElement(new ElementId(Args.Long(a, "element_id") ?? 0)) ?? throw new ArgumentException("element_id not found.");
                    object Describe(Element e) => new
                    {
                        id = e.Id.Value, name = e.Name, inPlace = (e as FamilyInstance)?.Symbol?.Family?.IsInPlace,
                        cuts = InstanceVoidCutUtils.GetElementsBeingCut(e).Select(i => new { id = i.Value, name = doc.GetElement(i)?.Name, category = doc.GetElement(i)?.Category?.Name }).ToList(),
                        cutBy = InstanceVoidCutUtils.GetCuttingVoidInstances(e).Select(i => i.Value).ToList(),
                        box = Box(e),
                    };
                    object Box(Element e) { var bb = e.get_BoundingBox(null); return bb == null ? null : new { min = new[] { R1(bb.Min.X), R1(bb.Min.Y), R1(bb.Min.Z) }, max = new[] { R1(bb.Max.X), R1(bb.Max.Y), R1(bb.Max.Z) } }; }
                    double R1(double ft) => Math.Round(ft * Mm, 1);
                    var copies = (a?["copies"] as JsonArray)?.OfType<JsonObject>().ToList();
                    var fam = (src as FamilyInstance)?.Symbol?.Family;
                    var cutFlag = fam?.get_Parameter(BuiltInParameter.FAMILY_ALLOW_CUT_WITH_VOIDS)?.AsInteger();
                    var direct = (a?["cut"] as JsonArray)?.Select(v => (long)(double)v).ToList();
                    if (direct != null && direct.Count > 0)
                    {
                        var ok = new List<long>(); var bad = new List<object>();
                        var rv = BuildTools.Tx.Run(doc, "MCP: void cuts", () =>
                        {
                            foreach (var t in direct)
                            {
                                var target = doc.GetElement(new ElementId(t));
                                try
                                {
                                    if (target == null) throw new ArgumentException("not found");
                                    if (!InstanceVoidCutUtils.CanBeCutWithVoid(target)) throw new ArgumentException("can't be cut by a void");
                                    if (!InstanceVoidCutUtils.IsVoidInstanceCuttingElement(src)) throw new ArgumentException("the family has no void that can cut (Cut with Voids When Loaded off?)");
                                    if (!InstanceVoidCutUtils.InstanceVoidCutExists(target, src)) InstanceVoidCutUtils.AddInstanceVoidCut(doc, target, src);
                                    ok.Add(t);
                                }
                                catch (Exception ex) { bad.Add(new { id = t, why = ex.Message }); }
                            }
                        });
                        return new { source = Describe(src), cutWithVoidsWhenLoaded = cutFlag, cut = ok, failed = bad, revit = rv };
                    }
                    if (copies == null || copies.Count == 0) return new { source = Describe(src), cutWithVoidsWhenLoaded = cutFlag, canCut = InstanceVoidCutUtils.IsVoidInstanceCuttingElement(src) };
                    var made = new List<object>();
                    var revit = BuildTools.Tx.Run(doc, "MCP: copy void with its cuts", () =>
                    {
                        foreach (var c in copies)
                        {
                            var off = new XYZ(((double?)c["dx"] ?? 0) / Mm, ((double?)c["dy"] ?? 0) / Mm, ((double?)c["dz"] ?? 0) / Mm);
                            var newId = ElementTransformUtils.CopyElement(doc, src.Id, off).First();
                            doc.Regenerate();
                            var copy = doc.GetElement(newId);
                            var cutDone = new List<long>(); var cutFailed = new List<object>();
                            foreach (var t in (c["cut"] as JsonArray)?.Select(v => (long)(double)v) ?? Enumerable.Empty<long>())
                            {
                                var target = doc.GetElement(new ElementId(t));
                                try
                                {
                                    if (target == null) throw new ArgumentException("not found");
                                    if (!InstanceVoidCutUtils.CanBeCutWithVoid(target)) throw new ArgumentException("can't be cut by a void");
                                    if (!InstanceVoidCutUtils.InstanceVoidCutExists(target, copy)) InstanceVoidCutUtils.AddInstanceVoidCut(doc, target, copy);
                                    cutDone.Add(t);
                                }
                                catch (Exception ex) { cutFailed.Add(new { id = t, why = ex.Message }); }
                            }
                            made.Add(new { copy = newId.Value, name = copy?.Name, box = copy == null ? null : Box(copy), cuts = cutDone, failed = cutFailed });
                        }
                    });
                    return new { source = Describe(src), made, revit, undo = "One undo step in Revit." };
                }
            };

            // 1.59.14: void_prism. Hosted in-place voids can't be copied through the API ("Copying of hosted in-place
            // families is not supported"), so the same cut is made as a small loadable family: one unattached void
            // extrusion from a plan outline in MODEL coordinates (family origin = model origin), "Cut with Voids When
            // Loaded" on, placed at each level and told to cut the elements given.
            yield return new RevitTool
            {
                Name = "void_prism",
                Write = true,
                Description = "Cut elements with a vertical void prism: points [[x, y], ...] a plan outline in model mm, height_mm, and placements [{level, base_offset_mm, cut: [ids]}]. " +
                              "Makes (or reuses, by family name) a Generic Model family holding just that void, places one per placement and makes it cut the listed elements. Editable after: it is an ordinary family. " +
                              "Use it to repeat on other floors a void someone modelled in place (read its shape from the cut element's plan with element_geometry). One undo step for the placing.",
                InputSchema = Schema(
                    ("name", S("string", "Family name (default MCP_Void)"), false),
                    ("points", Arr("array", "Plan outline [[x, y], ...] model mm (3 or more)"), true),
                    ("height_mm", S("number", "Height of the prism"), true),
                    ("placements", Arr("object", "[{level, base_offset_mm, cut: [ids]}]"), true)),
                Run = (app, a) =>
                {
                    var doc = Writable(app);
                    string name = Args.Str(a, "name") ?? "MCP_Void";
                    var pts = (a?["points"] as JsonArray)?.OfType<JsonArray>().Select(p => new XYZ((double)p[0] / Mm, (double)p[1] / Mm, 0)).ToList();
                    if (pts == null || pts.Count < 3) throw new ArgumentException("Give 3 or more points.");
                    double h = (Args.Dbl(a, "height_mm") ?? 0) / Mm;
                    if (h <= 0) throw new ArgumentException("Give height_mm.");
                    var places = (a?["placements"] as JsonArray)?.OfType<JsonObject>().ToList() ?? throw new ArgumentException("Give placements.");

                    var fam = new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>().FirstOrDefault(f => f.Name == name);
                    bool built = false;
                    if (fam == null)
                    {
                        var fdoc = app.Application.NewFamilyDocument(ProfileFamilyBuilder.Template(app, "Metric Generic Model.rft"));
                        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "BGMCP", name + ".rfa");
                        try
                        {
                            using (var t = new Transaction(fdoc, "void"))
                            {
                                t.Start();
                                if (fdoc.FamilyManager.CurrentType == null) fdoc.FamilyManager.NewType("Default");
                                var sp = SketchPlane.Create(fdoc, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, XYZ.Zero));
                                var loop = new CurveArray();
                                for (int i = 0; i < pts.Count; i++) loop.Append(Line.CreateBound(pts[i], pts[(i + 1) % pts.Count]));
                                var prof = new CurveArrArray(); prof.Append(loop);
                                fdoc.FamilyCreate.NewExtrusion(false, prof, sp, h);
                                fdoc.OwnerFamily.get_Parameter(BuiltInParameter.FAMILY_ALLOW_CUT_WITH_VOIDS)?.Set(1);
                                if (t.Commit() != TransactionStatus.Committed) throw new InvalidOperationException("Revit would not keep the void family");
                            }
                            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
                            fdoc.SaveAs(path, new SaveAsOptions { OverwriteExistingFile = true });
                        }
                        finally { fdoc.Close(false); }
                        using (var t = new Transaction(doc, "MCP: load void family"))
                        {
                            t.Start();
                            if (!doc.LoadFamily(path, out fam)) throw new InvalidOperationException("Revit would not load " + path);
                            t.Commit();
                        }
                        built = true;
                    }
                    var sym = (FamilySymbol)doc.GetElement(fam.GetFamilySymbolIds().First());
                    var made = new List<object>();
                    var revit = BuildTools.Tx.Run(doc, "MCP: place void prisms", () =>
                    {
                        if (!sym.IsActive) sym.Activate();
                        foreach (var p in places)
                        {
                            string lvName = (string)p["level"];
                            var lvl = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().FirstOrDefault(l => l.Name == lvName) ?? throw new ArgumentException("No level " + lvName);
                            double off = ((double?)p["base_offset_mm"] ?? 0) / Mm;
                            var inst = doc.Create.NewFamilyInstance(new XYZ(0, 0, lvl.Elevation + off), sym, lvl, Autodesk.Revit.DB.Structure.StructuralType.NonStructural);
                            inst.get_Parameter(BuiltInParameter.INSTANCE_FREE_HOST_OFFSET_PARAM)?.Set(off);
                            doc.Regenerate();
                            var cutDone = new List<long>(); var cutFailed = new List<object>();
                            foreach (var t in (p["cut"] as JsonArray)?.Select(v => (long)(double)v) ?? Enumerable.Empty<long>())
                            {
                                var target = doc.GetElement(new ElementId(t));
                                try
                                {
                                    if (target == null) throw new ArgumentException("not found");
                                    if (!InstanceVoidCutUtils.CanBeCutWithVoid(target)) throw new ArgumentException("can't be cut by a void");
                                    InstanceVoidCutUtils.AddInstanceVoidCut(doc, target, inst);
                                    cutDone.Add(t);
                                }
                                catch (Exception ex) { cutFailed.Add(new { id = t, why = ex.Message }); }
                            }
                            var bb = inst.get_BoundingBox(null);
                            made.Add(new { id = inst.Id.Value, level = lvName, cuts = cutDone, failed = cutFailed,
                                box = bb == null ? null : new { min = new[] { Math.Round(bb.Min.X * Mm, 1), Math.Round(bb.Min.Y * Mm, 1), Math.Round(bb.Min.Z * Mm, 1) }, max = new[] { Math.Round(bb.Max.X * Mm, 1), Math.Round(bb.Max.Y * Mm, 1), Math.Round(bb.Max.Z * Mm, 1) } } });
                        }
                    });
                    return new { family = fam.Name, built, made, revit, undo = "Placing is one undo step; the family load is another." };
                }
            };
        }
    }
}
