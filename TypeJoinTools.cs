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
        }
    }
}
