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
        }
    }
}
