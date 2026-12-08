// 1.66.0: wall_face_probe (which wall face a drawn line sits on, by rays from the line into the model) and
// family_params (a loadable family's parameter manager: add, formula, values per type, rename, remove, new types).
// Ideas from the peer Revit MCP servers (bimwright's raycasts, Delures' family_parameters), written for this add-in.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace BarrGazetas.RevitMcp
{
    internal static class ProbeTools
    {
        private const double Mm = 304.8;

        internal static JsonObject P(string type, string description) => new JsonObject { ["type"] = type, ["description"] = description };

        internal static JsonObject Schema(params (string name, JsonObject p, bool required)[] props)
        {
            var o = new JsonObject();
            foreach (var (n, p, _) in props) o[n] = p;
            return new JsonObject
            {
                ["type"] = "object",
                ["properties"] = o,
                ["required"] = new JsonArray(props.Where(x => x.required).Select(x => (JsonNode)x.name).ToArray()),
            };
        }

        public static IEnumerable<RevitTool> All()
        {
            yield return new RevitTool
            {
                Name = "wall_face_probe",
                Description = "Which wall face each drawn line sits on, measured in the model: from points along each line, rays go both ways at right angles to it and report the nearest wall face " +
                              "(exterior / interior / end), how far it is (mm) and the wall's thickness, or that the line is inside a wall (and how far off its centre). " +
                              "Use it on a single-line survey wall to see which side the model put the wall on, and on a facade line to check depth at that point. " +
                              "lines in model mm (e.g. from cad_lines); a height above the level (default 1000) keeps the rays clear of skirtings and slabs. Read-only. Needs a 3D view that shows the walls.",
                InputSchema = Schema(
                    ("lines", P("array", "[{x1, y1, x2, y2}] in mm, model coordinates; id: optional label echoed back"), true),
                    ("level", P("string", "Level name the lines are on (or give z)"), false),
                    ("z", P("number", "Height of the rays in mm (instead of level)"), false),
                    ("height", P("number", "Above the level, mm (default 1000)"), false),
                    ("max_mm", P("number", "How far to look either side (default 1000)"), false),
                    ("tolerance_mm", P("number", "A face within this counts as on the line (default 10)"), false),
                    ("samples", P("integer", "Points along each line (default 3, at most 9)"), false),
                    ("view", P("string", "3D view to cast in (default {3D}, else the first 3D view)"), false)),
                Run = (app, a) => Probe(app, a),
            };

            yield return new RevitTool
            {
                Name = "family_params",
                Write = true,
                Description = "A loadable family's parameters: with no operations, lists them (type, instance/type, group, formula, shared, reporting) and each type's values (mm, degrees). " +
                              "operations, in order, all or nothing: add {name, kind: length|number|angle|integer|yesno|text|material, instance, group: dimensions|constraints|data|materials|identity|graphics|construction|text}, " +
                              "formula {name, formula} (empty formula clears it), value {name, value, types: [names] (default every type)}, rename {name, new_name}, remove {name}, add_type {name, from (type to copy values from)}. " +
                              "Without apply: true it makes the changes in the family, reports and undoes them (a preview). With apply the family is loaded back (EVERY instance updates; project type values kept for parameters the change leaves alone). " +
                              "To tie a parameter to a dimension use family_dims. Makes the families the tools build editable by name (Width, Projection, Moulding depth) rather than by fixed numbers.",
                InputSchema = Schema(
                    ("family", P("string", "Family name (exact, any case)"), true),
                    ("operations", P("array", "[{op: add|formula|value|rename|remove|add_type, ...}] see the description"), false),
                    ("apply", P("boolean", "true to keep the changes and load the family back (default false: preview)"), false)),
                Run = (app, a) => FamilyParams(app, a),
            };
        }

        // ---------------------------------------------------------------- wall_face_probe

        private static object Probe(UIApplication app, JsonObject a)
        {
            var doc = app?.ActiveUIDocument?.Document ?? throw new NoDocumentException("No Revit project is open.");
            var lines = (a?["lines"] as JsonArray)?.OfType<JsonObject>().ToList() ?? throw new ArgumentException("lines is needed: [{x1, y1, x2, y2}] in mm.");
            if (lines.Count == 0) throw new ArgumentException("lines is empty.");
            if (lines.Count > 500) throw new ArgumentException("At most 500 lines per call.");

            double z;
            if (Args.Dbl(a, "z") is double zz) z = zz / Mm;
            else
            {
                string ln = Args.Str(a, "level") ?? throw new ArgumentException("Give level (a level name) or z (mm).");
                var lvl = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().FirstOrDefault(l => l.Name.Equals(ln, StringComparison.OrdinalIgnoreCase))
                          ?? throw new ArgumentException($"No level \"{ln}\".");
                z = lvl.ProjectElevation + (Args.Dbl(a, "height") ?? 1000) / Mm;
            }
            double maxFt = (Args.Dbl(a, "max_mm") ?? 1000) / Mm, tol = Args.Dbl(a, "tolerance_mm") ?? 10;
            int samples = Math.Max(1, Math.Min(9, Args.Int(a, "samples", 3)));

            string vn = Args.Str(a, "view");
            var views = new FilteredElementCollector(doc).OfClass(typeof(View3D)).Cast<View3D>().Where(v => !v.IsTemplate).ToList();
            var view = (vn != null ? views.FirstOrDefault(v => v.Name.Equals(vn, StringComparison.OrdinalIgnoreCase)) : null)
                       ?? views.FirstOrDefault(v => v.Name == "{3D}") ?? views.FirstOrDefault()
                       ?? throw new InvalidOperationException("There is no 3D view to cast rays in. Ask the user to open the default 3D view once (View > 3D View), then try again.");
            var ri = new ReferenceIntersector(new ElementCategoryFilter(BuiltInCategory.OST_Walls), FindReferenceTarget.Face, view) { FindReferencesInRevitLinks = false };

            var results = new List<object>();
            int onFace = 0, inside = 0, none = 0;
            foreach (var l in lines)
            {
                double x1 = Args.Dbl(l, "x1") ?? double.NaN, y1 = Args.Dbl(l, "y1") ?? double.NaN, x2 = Args.Dbl(l, "x2") ?? double.NaN, y2 = Args.Dbl(l, "y2") ?? double.NaN;
                if (new[] { x1, y1, x2, y2 }.Any(double.IsNaN)) { results.Add(new { id = l["id"]?.ToString(), error = "needs x1, y1, x2, y2" }); continue; }
                var p1 = new XYZ(x1 / Mm, y1 / Mm, z); var p2 = new XYZ(x2 / Mm, y2 / Mm, z);
                var along = p2 - p1;
                if (along.GetLength() < 1e-6) { results.Add(new { id = l["id"]?.ToString(), error = "zero length" }); continue; }
                along = along.Normalize();
                var n = new XYZ(-along.Y, along.X, 0); // left of the line, looking from 1 to 2

                var hits = new List<(double t, Hit left, Hit right)>();
                for (int i = 0; i < samples; i++)
                {
                    double t = (i + 1.0) / (samples + 1);
                    var o = p1 + (p2 - p1) * t;
                    hits.Add((t, Cast(doc, ri, o, n, maxFt), Cast(doc, ri, o, -n, maxFt)));
                }

                // inside a wall: the nearest face both ways faces away from the point (the rays leave the wall's solid)
                var insideHits = hits.Where(h => h.left != null && h.right != null && h.left.Leaving && h.right.Leaving && h.left.WallId == h.right.WallId).ToList();
                if (insideHits.Count * 2 > hits.Count)
                {
                    inside++;
                    var off = insideHits.Select(h => (h.left.Mm - h.right.Mm) / 2).OrderBy(x => x).ToList();
                    var h0 = insideHits[0];
                    results.Add(new
                    {
                        id = l["id"]?.ToString(),
                        verdict = Math.Abs(off[off.Count / 2]) <= tol ? "inside_wall_on_centre" : "inside_wall",
                        wall_id = h0.left.WallId,
                        thickness_mm = Math.Round(h0.left.ThicknessMm),
                        off_centre_mm = Math.Round(off[off.Count / 2], 1), // + = the wall's centre is to the line's left (1 to 2)
                        to_left_face_mm = Math.Round(insideHits.Select(h => h.left.Mm).Median(), 1),
                        to_right_face_mm = Math.Round(insideHits.Select(h => h.right.Mm).Median(), 1),
                        left_face = h0.left.Role,
                        right_face = h0.right.Role,
                    });
                    continue;
                }

                // otherwise the nearest face facing the line, per point, either side
                var near = hits.Select(h => new[] { (side: "left", hit: h.left), (side: "right", hit: h.right) }
                    .Where(x => x.hit != null && !x.hit.Leaving).OrderBy(x => x.hit.Mm).FirstOrDefault()).Where(x => x.hit != null).ToList();
                if (near.Count == 0) { none++; results.Add(new { id = l["id"]?.ToString(), verdict = "no_wall_within", max_mm = Math.Round(maxFt * Mm) }); continue; }
                var best = near.GroupBy(x => (x.hit.WallId, x.side, x.hit.Role)).OrderByDescending(g => g.Count()).ThenBy(g => g.Min(x => x.hit.Mm)).First();
                double d = best.Select(x => x.hit.Mm).Median();
                if (d <= tol) onFace++;
                results.Add(new
                {
                    id = l["id"]?.ToString(),
                    verdict = d <= tol ? "on_face" : "off_face",
                    wall_id = best.Key.WallId,
                    face = best.Key.Role,
                    side = best.Key.side, // where the wall is, looking from point 1 to point 2
                    distance_mm = Math.Round(d, 1),
                    thickness_mm = Math.Round(best.First().hit.ThicknessMm),
                    points_agreeing = $"{best.Count()}/{hits.Count}",
                });
            }
            return new
            {
                view = view.Name,
                z_mm = Math.Round(z * Mm),
                summary = new { lines = lines.Count, on_face = onFace, inside_wall = inside, no_wall = none, off_face = lines.Count - onFace - inside - none, tolerance_mm = tol },
                how_to_read = "on_face: the drawn line is a face of that wall (exterior = the wall's outside face). inside_wall: the line runs through the wall (off_centre_mm says how far from its centre). " +
                              "off_face: the nearest wall face is distance_mm away: for a single drawn line this is how far the model put the wall from the line. side is where the wall lies, looking from 1 to 2.",
                lines = results,
            };
        }

        private sealed class Hit
        {
            public long WallId; public double Mm, ThicknessMm; public string Role; public bool Leaving;
        }

        private static Hit Cast(Document doc, ReferenceIntersector ri, XYZ o, XYZ dir, double maxFt)
        {
            IList<ReferenceWithContext> found;
            try { found = ri.Find(o, dir); } catch { return null; }
            foreach (var rc in found.Where(x => x.Proximity <= maxFt).OrderBy(x => x.Proximity))
            {
                var r = rc.GetReference();
                if (!(doc.GetElement(r) is Wall w)) continue;
                XYZ normal = null;
                try
                {
                    if (w.GetGeometryObjectFromReference(r) is Face f)
                    {
                        var uv = f.Project(r.GlobalPoint)?.UVPoint;
                        normal = f is PlanarFace pf ? pf.FaceNormal : uv != null ? f.ComputeNormal(uv) : null;
                    }
                }
                catch { }
                if (normal == null || Math.Abs(normal.Z) > 0.3) continue; // tops, bottoms, sloped cuts: not a wall face
                var flat = new XYZ(normal.X, normal.Y, 0).Normalize();
                XYZ ori = w.Orientation;
                double cos = flat.DotProduct(new XYZ(ori.X, ori.Y, 0).Normalize());
                string role = cos > 0.7 ? "exterior" : cos < -0.7 ? "interior" : "end";
                return new Hit
                {
                    WallId = w.Id.Value,
                    Mm = rc.Proximity * Mm,
                    ThicknessMm = w.Width * Mm,
                    Role = role,
                    Leaving = flat.DotProduct(dir) > 0.3, // the face looks the same way as the ray: the ray left the wall through it
                };
            }
            return null;
        }

        private static double Median(this IEnumerable<double> xs)
        {
            var l = xs.OrderBy(x => x).ToList();
            return l.Count == 0 ? double.NaN : l.Count % 2 == 1 ? l[l.Count / 2] : (l[l.Count / 2 - 1] + l[l.Count / 2]) / 2;
        }

        // ---------------------------------------------------------------- family_params

        private static readonly Dictionary<string, ForgeTypeId> Kinds = new Dictionary<string, ForgeTypeId>(StringComparer.OrdinalIgnoreCase)
        {
            ["length"] = SpecTypeId.Length, ["number"] = SpecTypeId.Number, ["angle"] = SpecTypeId.Angle, ["integer"] = SpecTypeId.Int.Integer,
            ["yesno"] = SpecTypeId.Boolean.YesNo, ["text"] = SpecTypeId.String.Text, ["material"] = SpecTypeId.Reference.Material,
        };

        private static readonly Dictionary<string, ForgeTypeId> Groups = new Dictionary<string, ForgeTypeId>(StringComparer.OrdinalIgnoreCase)
        {
            ["dimensions"] = GroupTypeId.Geometry, ["constraints"] = GroupTypeId.Constraints, ["data"] = GroupTypeId.Data, ["materials"] = GroupTypeId.Materials,
            ["identity"] = GroupTypeId.IdentityData, ["graphics"] = GroupTypeId.Graphics, ["construction"] = GroupTypeId.Construction, ["text"] = GroupTypeId.Text,
        };

        private sealed class KeepLoading : IFamilyLoadOptions
        {
            public bool OnFamilyFound(bool familyInUse, out bool overwriteParameterValues) { overwriteParameterValues = false; return true; }
            public bool OnSharedFamilyFound(Family sharedFamily, bool familyInUse, out FamilySource source, out bool overwriteParameterValues)
            { source = FamilySource.Family; overwriteParameterValues = false; return true; }
        }

        private static object FamilyParams(UIApplication app, JsonObject a)
        {
            var doc = app?.ActiveUIDocument?.Document ?? throw new NoDocumentException("No Revit project is open.");
            string name = Args.Str(a, "family") ?? throw new ArgumentException("Give family.");
            var fam = new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>().FirstOrDefault(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                      ?? throw new ArgumentException($"No loaded family \"{name}\".");
            if (!fam.IsEditable) throw new InvalidOperationException($"\"{fam.Name}\" is a system or in-place family: its parameters can't be edited this way.");
            var ops = (a?["operations"] as JsonArray)?.OfType<JsonObject>().ToList() ?? new List<JsonObject>();
            bool apply = Args.Bool(a, "apply") == true;
            if (ops.Count > 0 && doc.IsModifiable) throw new InvalidOperationException("Another change is still open in Revit. Try again when it is finished.");

            Document fdoc = doc.EditFamily(fam);
            try
            {
                var fm = fdoc.FamilyManager;
                if (ops.Count == 0) return new { family = fam.Name, parameters = List(fdoc), types = Values(fm) };

                var done = new List<string>();
                using (var t = new Transaction(fdoc, "MCP: family parameters"))
                {
                    t.Start();
                    int i = 0;
                    foreach (var o in ops)
                    {
                        try { done.Add(Op(fdoc, fm, o)); }
                        catch (Exception ex)
                        {
                            t.RollBack();
                            throw new InvalidOperationException($"Operation {i} ({o.ToJsonString()}) failed: {ex.Message} Nothing was changed.");
                        }
                        i++;
                    }
                    var after = new { parameters = List(fdoc), types = Values(fm) };
                    if (t.Commit() != TransactionStatus.Committed) throw new InvalidOperationException("Revit refused the change in the family (a formula loop or a bad value?). Nothing was changed.");
                    if (!apply)
                        return new { family = fam.Name, preview = true, done, after, next = "Nothing kept. Call again with apply: true to load it back into the project." };
                    fdoc.LoadFamily(doc, new KeepLoading());
                    return new { family = fam.Name, applied = true, done, after };
                }
            }
            finally { try { fdoc.Close(false); } catch { } }
        }

        private static string Op(Document fdoc, FamilyManager fm, JsonObject o)
        {
            string op = (Args.Str(o, "op") ?? "").ToLowerInvariant(), pn = Args.Str(o, "name");
            FamilyParameter Find() => fm.get_Parameter(pn ?? throw new ArgumentException("name is needed.")) ?? throw new ArgumentException($"No parameter \"{pn}\" in the family.");
            switch (op)
            {
                case "add":
                {
                    if (pn == null) throw new ArgumentException("name is needed.");
                    if (fm.get_Parameter(pn) != null) throw new ArgumentException($"\"{pn}\" exists already.");
                    string kind = Args.Str(o, "kind") ?? "length";
                    if (!Kinds.TryGetValue(kind, out var spec)) throw new ArgumentException($"kind \"{kind}\": use {string.Join(", ", Kinds.Keys)}.");
                    string g = Args.Str(o, "group") ?? (kind == "length" || kind == "angle" ? "dimensions" : kind == "material" ? "materials" : "data");
                    if (!Groups.TryGetValue(g, out var group)) throw new ArgumentException($"group \"{g}\": use {string.Join(", ", Groups.Keys)}.");
                    bool inst = Args.Bool(o, "instance") == true;
                    fm.AddParameter(pn, group, spec, inst);
                    return $"added {(inst ? "instance" : "type")} {kind} \"{pn}\"";
                }
                case "formula":
                {
                    var p = Find();
                    string f = Args.Str(o, "formula");
                    fm.SetFormula(p, string.IsNullOrWhiteSpace(f) ? null : f);
                    return f == null ? $"cleared the formula of \"{pn}\"" : $"\"{pn}\" = {f}";
                }
                case "value":
                {
                    var p = Find();
                    if (!string.IsNullOrEmpty(p.Formula)) throw new ArgumentException($"\"{pn}\" has a formula ({p.Formula}): clear it first.");
                    var node = o["value"] ?? throw new ArgumentException("value is needed.");
                    var only = Args.Strings(o, "types");
                    var types = fm.Types.Cast<FamilyType>().Where(t => only == null || only.Count == 0 || only.Any(x => x.Equals(t.Name, StringComparison.OrdinalIgnoreCase))).ToList();
                    if (types.Count == 0) throw new ArgumentException("None of those types is in the family.");
                    foreach (var t in types) { fm.CurrentType = t; SetValue(fdoc, fm, p, node); }
                    return $"\"{pn}\" = {node.ToJsonString()} in {types.Count} type(s)";
                }
                case "rename":
                {
                    var p = Find();
                    string nn = Args.Str(o, "new_name") ?? throw new ArgumentException("new_name is needed.");
                    fm.RenameParameter(p, nn);
                    return $"renamed \"{pn}\" to \"{nn}\"";
                }
                case "remove":
                    fm.RemoveParameter(Find());
                    return $"removed \"{pn}\"";
                case "add_type":
                {
                    if (pn == null) throw new ArgumentException("name is needed.");
                    string from = Args.Str(o, "from");
                    var src = from == null ? fm.CurrentType : fm.Types.Cast<FamilyType>().FirstOrDefault(t => t.Name.Equals(from, StringComparison.OrdinalIgnoreCase))
                              ?? throw new ArgumentException($"No type \"{from}\".");
                    if (src != null) fm.CurrentType = src; // NewType copies the current type's values
                    fm.NewType(pn);
                    return $"added type \"{pn}\"" + (src != null ? $" from \"{src.Name}\"" : "");
                }
                default:
                    throw new ArgumentException($"op \"{op}\": use add, formula, value, rename, remove or add_type.");
            }
        }

        private static void SetValue(Document fdoc, FamilyManager fm, FamilyParameter p, JsonNode v)
        {
            var spec = p.Definition.GetDataType();
            string s = v is JsonValue jv ? jv.ToString() : v.ToJsonString();
            double Num() => double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double d) ? d : throw new ArgumentException($"\"{s}\" is not a number.");
            if (spec == SpecTypeId.String.Text) fm.Set(p, s);
            else if (spec == SpecTypeId.Boolean.YesNo) fm.Set(p, s.Equals("true", StringComparison.OrdinalIgnoreCase) || s == "1" || s.Equals("yes", StringComparison.OrdinalIgnoreCase) ? 1 : 0);
            else if (spec == SpecTypeId.Int.Integer) fm.Set(p, (int)Math.Round(Num()));
            else if (spec == SpecTypeId.Reference.Material)
            {
                var m = new FilteredElementCollector(fdoc).OfClass(typeof(Material)).Cast<Material>().FirstOrDefault(x => x.Name.Equals(s, StringComparison.OrdinalIgnoreCase))
                        ?? throw new ArgumentException($"No material \"{s}\" in the family.");
                fm.Set(p, m.Id);
            }
            else if (spec == SpecTypeId.Length) fm.Set(p, Num() / Mm);
            else if (spec == SpecTypeId.Angle) fm.Set(p, Num() * Math.PI / 180);
            else fm.Set(p, Num());
        }

        private static List<object> List(Document fdoc) => fdoc.FamilyManager.Parameters.Cast<FamilyParameter>().OrderBy(p => p.Definition.Name).Select(p => (object)new
        {
            name = p.Definition.Name,
            kind = Kinds.FirstOrDefault(k => k.Value == p.Definition.GetDataType()).Key ?? p.Definition.GetDataType()?.TypeId,
            instance = p.IsInstance,
            group = Groups.FirstOrDefault(g => g.Value == p.Definition.GetGroupTypeId()).Key ?? p.Definition.GetGroupTypeId()?.TypeId,
            formula = string.IsNullOrEmpty(p.Formula) ? null : p.Formula,
            shared = p.IsShared ? true : (bool?)null,
            reporting = p.IsReporting ? true : (bool?)null,
            builtin = p.Id.Value < 0 ? true : (bool?)null,
        }).ToList();

        private static List<object> Values(FamilyManager fm)
        {
            var ps = fm.Parameters.Cast<FamilyParameter>().Where(p => p.Id.Value >= 0).ToList();
            return fm.Types.Cast<FamilyType>().Select(t => (object)new
            {
                type = t.Name,
                values = ps.ToDictionary(p => p.Definition.Name, p =>
                {
                    try
                    {
                        if (!t.HasValue(p)) return null;
                        var spec = p.Definition.GetDataType();
                        if (spec == SpecTypeId.Length) return (object)Math.Round((t.AsDouble(p) ?? 0) * Mm, 1);
                        if (spec == SpecTypeId.Angle) return Math.Round((t.AsDouble(p) ?? 0) * 180 / Math.PI, 2);
                        if (spec == SpecTypeId.String.Text) return t.AsString(p);
                        if (spec == SpecTypeId.Boolean.YesNo || spec == SpecTypeId.Int.Integer) return t.AsInteger(p);
                        return t.AsValueString(p);
                    }
                    catch { return null; }
                }),
            }).ToList();
        }
    }
}
