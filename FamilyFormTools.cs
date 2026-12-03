// 1.59.6: family_forms. List the solids/voids of a loaded family (with the family-document ids), and delete chosen ones
// and load the family back over the project's copy. Mihai: "get rid of the panels in the window family" - the side
// panels of BGA_MR_Window_Openable_Side Panels were one 2-loop extrusion; every instance of the family changes.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace BarrGazetas.RevitMcp
{
    internal static partial class SurveyTools
    {
        private class KeepValues : IFamilyLoadOptions
        {
            public bool OnFamilyFound(bool familyInUse, out bool overwriteParameterValues) { overwriteParameterValues = false; return true; }
            public bool OnSharedFamilyFound(Family sharedFamily, bool familyInUse, out FamilySource source, out bool overwriteParameterValues)
            { source = FamilySource.Family; overwriteParameterValues = false; return true; }
        }

        public static IEnumerable<RevitTool> FamilyForms()
        {
            yield return new RevitTool
            {
                Name = "family_forms",
                Write = true,
                Description = "A loaded family's solids and voids (id in the family, kind, subcategory, solid/void, sketch loops, size and centre for the first type, mm). " +
                              "delete: [ids] removes those forms in the family and loads it back over the project's copy (the project's type values kept): EVERY instance of the family changes. " +
                              "Without confirm: true it only lists (and says what would go). The family file on disk is not touched. One undo step.",
                InputSchema = Schema(
                    ("family", S("string", "Family name (exact)"), true),
                    ("delete", Arr("integer", "Form ids (from the list) to remove"), false),
                    ("confirm", S("boolean", "true to delete and reload"), false)),
                Run = (app, a) =>
                {
                    var doc = Writable(app);
                    string name = Args.Str(a, "family") ?? throw new ArgumentException("Give family.");
                    var fam = new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>().FirstOrDefault(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                              ?? throw new ArgumentException($"No family \"{name}\".");
                    var del = ((a?["delete"] as JsonArray) ?? new JsonArray()).Select(n => (long)(double)n).ToHashSet();
                    bool confirm = Args.Bool(a, "confirm") == true; string famName = fam.Name;
                    int instances = new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>().Count(i => i.Symbol?.Family?.Id == fam.Id);
                    Document fdoc = doc.EditFamily(fam);
                    try
                    {
                        object Describe(GenericForm g)
                        {
                            var bb = g.get_BoundingBox(null);
                            int? loops = g is Extrusion ex ? ex.Sketch?.Profile?.Size : null;
                            return new
                            {
                                id = g.Id.Value, kind = g.GetType().Name, sub = g.Subcategory?.Name, solid = g.IsSolid, visible = g.IsSolid ? (bool?)g.Visible : null, loops,
                                size = bb == null ? null : new[] { Math.Round((bb.Max.X - bb.Min.X) * Mm), Math.Round((bb.Max.Y - bb.Min.Y) * Mm), Math.Round((bb.Max.Z - bb.Min.Z) * Mm) },
                                at = bb == null ? null : new[] { Math.Round((bb.Max.X + bb.Min.X) / 2 * Mm), Math.Round((bb.Max.Y + bb.Min.Y) / 2 * Mm), Math.Round((bb.Max.Z + bb.Min.Z) / 2 * Mm) },
                                delete = del.Contains(g.Id.Value),
                            };
                        }
                        var forms = new FilteredElementCollector(fdoc).OfClass(typeof(GenericForm)).Cast<GenericForm>().ToList();
                        var list = forms.Select(Describe).ToList();
                        var unknown = del.Where(id => forms.All(f => f.Id.Value != id)).ToList();
                        if (!confirm || del.Count == 0)
                            return new { family = fam.Name, instances, forms = list, unknownIds = unknown, next = del.Count == 0 ? "Give delete: [ids] and confirm: true to remove forms." : $"confirm: true deletes {del.Count - unknown.Count} form(s) and reloads: {instances} instance(s) change." };
                        if (unknown.Count > 0) throw new ArgumentException("Not forms of this family: " + string.Join(", ", unknown));
                        int keptCount = forms.Count - del.Count;
                        using (var t = new Transaction(fdoc, "MCP: delete family forms"))
                        {
                            t.Start();
                            fdoc.Delete(del.Select(id => new ElementId(id)).ToList());
                            t.Commit();
                        }
                        var loaded = fdoc.LoadFamily(doc, new KeepValues());
                        return new { family = famName, deleted = del.Count, reloaded = loaded != null, instances, kept = keptCount, undo = "One undo step in Revit (the reload)." };
                    }
                    finally { fdoc.Close(false); }
                }
            };

            yield return new RevitTool
            {
                Name = "family_dims",
                Write = true,
                Description = "A loaded family's dimensions and reference planes, evaluated in one of its types: each dimension's id, value (or segment values), label (family parameter) and formula, " +
                              "the reference planes / geometry it measures between (plane names and positions, mm, family coordinates), locked or EQ. Parameters with formulas are listed too. " +
                              "set: [{id, mm}] changes UNLABELLED single dimensions in every type (a labelled one: change its parameter instead, in the project) and loads the family back (project type values kept): EVERY instance changes. " +
                              "Without confirm: true it only lists. One undo step.",
                InputSchema = Schema(
                    ("family", S("string", "Family name (exact)"), true),
                    ("type", S("string", "Type to evaluate in (default the first)"), false),
                    ("set", Arr("object", "[{id, mm}] unlabelled dimensions to change, or [{id, param, formula}] to label one with a type parameter driven by a formula (kept, so it stays a constraint)"), false),
                    ("align", Arr("object", "[{line, plane, view (default Exterior), delete_dims: [ids]}]: put a sketch line on a reference plane and lock it (after dropping the dimensions that held it)"), false),
                    ("confirm", S("boolean", "true to change and reload"), false)),
                Run = (app, a) =>
                {
                    var doc = Writable(app);
                    string name = Args.Str(a, "family") ?? throw new ArgumentException("Give family.");
                    var fam = new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>().FirstOrDefault(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                              ?? throw new ArgumentException($"No family \"{name}\".");
                    string famName = fam.Name;
                    var sets = ((a?["set"] as JsonArray) ?? new JsonArray()).OfType<JsonObject>().Select(o => (id: Args.Long(o, "id") ?? 0, mm: Args.Dbl(o, "mm") ?? 0, formula: Args.Str(o, "formula"), param: Args.Str(o, "param"))).ToList();
                    bool confirm = Args.Bool(a, "confirm") == true;
                    Document fdoc = doc.EditFamily(fam);
                    try
                    {
                        var fm = fdoc.FamilyManager;
                        string typeName = Args.Str(a, "type");
                        if (typeName != null)
                        {
                            var ft = fm.Types.Cast<FamilyType>().FirstOrDefault(t => t.Name.Equals(typeName, StringComparison.OrdinalIgnoreCase)) ?? throw new ArgumentException($"No type \"{typeName}\".");
                            using (var t = new Transaction(fdoc, "type")) { t.Start(); fm.CurrentType = ft; t.Commit(); }
                        }
                        string Where(Autodesk.Revit.DB.Reference r)
                        {
                            var e = fdoc.GetElement(r.ElementId);
                            if (e is ReferencePlane rp)
                            {
                                var mid = (rp.BubbleEnd + rp.FreeEnd) / 2; var n = rp.Normal;
                                string axis = Math.Abs(n.X) > 0.9 ? $"x={Math.Round(mid.X * Mm)}" : Math.Abs(n.Y) > 0.9 ? $"y={Math.Round(mid.Y * Mm)}" : Math.Abs(n.Z) > 0.9 ? $"z={Math.Round(mid.Z * Mm)}" : "slanted";
                                return $"plane \"{rp.Name}\" {axis} (id {rp.Id.Value})";
                            }
                            if (e is Level lv) return $"level {lv.Name}";
                            return $"{e?.GetType().Name} {e?.Id.Value} ({(e as GenericForm)?.Subcategory?.Name ?? e?.Category?.Name})";
                        }
                        var dims = new FilteredElementCollector(fdoc).OfClass(typeof(Dimension)).Cast<Dimension>().Where(d => !(d is SpotDimension)).ToList();
                        var list = dims.Select(d =>
                        {
                            FamilyParameter lab = null; try { lab = d.FamilyLabel; } catch { }
                            var refs = new List<string>(); foreach (Autodesk.Revit.DB.Reference r in d.References) refs.Add(Where(r));
                            return new
                            {
                                id = d.Id.Value, view = (fdoc.GetElement(d.OwnerViewId) as View)?.Name,
                                mm = d.Value is double v ? Math.Round(v * Mm, 1) : (double?)null,
                                segments = d.NumberOfSegments > 1 ? d.Segments.Cast<DimensionSegment>().Select(s => s.Value is double sv ? Math.Round(sv * Mm, 1) : 0).ToList() : null,
                                label = lab?.Definition?.Name, formula = lab?.Formula, locked = d.NumberOfSegments <= 1 ? d.IsLocked : (bool?)null,
                                eq = d.NumberOfSegments > 1 ? d.AreSegmentsEqual.ToString() : null, refs,
                            };
                        }).ToList();
                        var formulas = fm.Parameters.Cast<FamilyParameter>().Where(p => !string.IsNullOrEmpty(p.Formula)).Select(p => new { p.Definition.Name, p.Formula }).ToList();
                        var aligns = ((a?["align"] as JsonArray) ?? new JsonArray()).OfType<JsonObject>()
                            .Select(o => (line: Args.Long(o, "line") ?? 0, plane: Args.Long(o, "plane") ?? 0, view: Args.Str(o, "view"),
                                          drop: ((o["delete_dims"] as JsonArray) ?? new JsonArray()).Select(n => (long)(double)n).ToList())).ToList();
                        if (!confirm || (sets.Count == 0 && aligns.Count == 0))
                            return new { family = famName, type = fm.CurrentType?.Name, dimensions = list, formulas, next = "set: [{id, mm}] / align: [{line, plane, view, delete_dims}] with confirm: true changes the family in every type and reloads." };
                        var done = new List<object>();
                        using (var t = new Transaction(fdoc, "MCP: family dims"))
                        {
                            t.Start();
                            // 1.59.10: a sketch line held by dimensions that can't be labelled (e.g. inside a sweep path): drop those
                            // dimensions, move the line onto the reference plane and lock it there (alignment), so it follows the plane
                            foreach (var (line, plane, viewName, drop) in aligns)
                            {
                                if (drop.Count > 0) fdoc.Delete(drop.Select(i => new ElementId(i)).ToList());
                                var mc = fdoc.GetElement(new ElementId(line)) as CurveElement ?? throw new ArgumentException($"{line} is not a line of this family.");
                                var rp = fdoc.GetElement(new ElementId(plane)) as ReferencePlane ?? throw new ArgumentException($"{plane} is not a reference plane.");
                                var c = mc.GeometryCurve; var mid = c.Evaluate(0.5, true);
                                var n = rp.Normal; double off = (rp.BubbleEnd - mid).DotProduct(n);
                                if (Math.Abs(off) > 1e-9) ElementTransformUtils.MoveElement(fdoc, mc.Id, n.Multiply(off));
                                fdoc.Regenerate();
                                double after = (rp.BubbleEnd - mc.GeometryCurve.Evaluate(0.5, true)).DotProduct(n);
                                if (Math.Abs(after) > 0.5 / Mm)
                                    throw new InvalidOperationException($"line {line} did not stay on the plane: {Math.Round(off * Mm, 1)} mm off before the move, {Math.Round(after * Mm, 1)} mm after (something else holds it: its other dimensions or the sketch's joins)");
                                var view = new FilteredElementCollector(fdoc).OfClass(typeof(View)).Cast<View>().FirstOrDefault(v => !v.IsTemplate && v.Name == (viewName ?? "Exterior"))
                                           ?? throw new ArgumentException($"No view \"{viewName ?? "Exterior"}\" in the family.");
                                fdoc.FamilyCreate.NewAlignment(view, rp.GetReference(), mc.GeometryCurve.Reference);
                                done.Add(new { line, plane, movedMm = Math.Round(off * Mm, 1), aligned = true, droppedDims = drop });
                            }
                            foreach (var (id, mm, formula, param) in sets)
                            {
                                var d = fdoc.GetElement(new ElementId(id)) as Dimension ?? throw new ArgumentException($"{id} is not a dimension of this family.");
                                if (d.NumberOfSegments > 1) throw new ArgumentException($"{id} has several segments: give a single dimension.");
                                FamilyParameter lab = null; try { lab = d.FamilyLabel; } catch { }
                                if (lab != null) throw new ArgumentException($"{id} is labelled \"{lab.Definition.Name}\": change that parameter in the project instead.");
                                if (d.IsLocked) d.IsLocked = false;
                                if (formula != null)
                                {
                                    // keep the constraint: label it with a (new or existing) type parameter driven by the formula
                                    string pn = param ?? throw new ArgumentException($"{id}: give param (the parameter's name) with formula.");
                                    var p = fm.get_Parameter(pn) ?? fm.AddParameter(pn, GroupTypeId.Constraints, SpecTypeId.Length, false);
                                    d.FamilyLabel = p;
                                    fm.SetFormula(p, formula);
                                    fdoc.Regenerate();
                                    done.Add(new { id, param = pn, formula });
                                    continue;
                                }
                                var tmp = fm.AddParameter("MCP tmp " + id, GroupTypeId.Constraints, SpecTypeId.Length, false);
                                d.FamilyLabel = tmp;
                                foreach (FamilyType ft in fm.Types) { fm.CurrentType = ft; fm.Set(tmp, mm / Mm); }
                                fdoc.Regenerate();
                                d.FamilyLabel = null;
                                fm.RemoveParameter(tmp);
                                done.Add(new { id, mm });
                            }
                            t.Commit();
                        }
                        var loaded = fdoc.LoadFamily(doc, new KeepValues());
                        return new { family = famName, changed = done, reloaded = loaded != null, undo = "One undo step in Revit (the reload)." };
                    }
                    finally { fdoc.Close(false); }
                }
            };
        }
    }
}
