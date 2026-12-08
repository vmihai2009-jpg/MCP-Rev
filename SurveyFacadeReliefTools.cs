// 1.14.2: facade_relief, the facade's stonework from its survey elevation (Survey/FacadeRelief.cs does the faces and
// depths). Mihai: "I want the facade to look like the DWG, columns and all the details."
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using BarrGazetas.RevitMcp.Survey;

namespace BarrGazetas.RevitMcp
{
    internal static partial class SurveyTools
    {
        private static readonly string[] ReliefSkip = { "Zz_*", "*Text*", "*Level*", "*Window*", "*Door*", "*Roof*", "*Chimney*", "*Skylight*", "*Sect*",
                                                        "Defpoints", "*Light*", "*Security*", "*Service*", "*StreetFurn*", "*Sign*", "*HVAC*", "*Access*", "*Frame*", "*Border*" };

        // 1.71.0: plan_family one_family: a level's items as one family of extrusions, placed at their joint centre.
        private static object PlanGroup(Autodesk.Revit.UI.UIApplication app, Document doc, JsonObject a, string name, string folder)
        {
            var problems = new List<string>();
            var byLevel = new Dictionary<string, List<(List<Pt> ring, double z0, double z1)>>();
            foreach (var it in (a["items"] as JsonArray)?.OfType<JsonObject>() ?? Enumerable.Empty<JsonObject>())
            {
                var ring = (it["outline"] as JsonArray)?.OfType<JsonArray>().Select(p => new Pt((double)p[0], (double)p[1])).ToList();
                if (ring == null || ring.Count < 3) { problems.Add("an item has no outline"); continue; }
                string lv = (string)it["level"] ?? "";
                double z0 = it["base_mm"] is JsonNode b ? (double)b : 0, z1 = it["top_mm"] is JsonNode tp ? (double)tp : 3000;
                if (!byLevel.TryGetValue(lv, out var list)) byLevel[lv] = list = new List<(List<Pt>, double, double)>();
                list.Add((ring, z0, z1));
            }
            var ids = new List<long>(); int parts = 0;
            var places = new List<(string fam, string path, XYZ at, Level level)>();
            foreach (var kv in byLevel)
            {
                var level = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().FirstOrDefault(l => l.Name == kv.Key);
                if (level == null) { problems.Add($"no level '{kv.Key}'"); continue; }
                var all = kv.Value.SelectMany(p => p.ring).ToList();
                double cx = Math.Round((all.Min(q => q.X) + all.Max(q => q.X)) / 2), cy = Math.Round((all.Min(q => q.Y) + all.Max(q => q.Y)) / 2);
                string fam = byLevel.Count > 1 ? $"{name} {kv.Key}" : name;
                string path = Path.Combine(folder, fam + ".rfa");
                try
                {
                    parts += DetailFamilyBuilder.BuildPlanGroup(app, kv.Value.Select(p => ((IList<Pt>)p.ring.Select(q => new Pt(q.X - cx, q.Y - cy)).ToList(), p.z0, p.z1)).ToList(), path, problems);
                    places.Add((fam, path, new XYZ(cx / 304.8, cy / 304.8, 0), level));
                }
                catch (Exception ex) { problems.Add($"{fam}: {McpServer.Unwrap(ex).Message}"); }
            }
            string comments = Args.Str(a, "comments");
            var revit = BuildTools.Tx.Run(doc, "MCP: plan family group", () =>
            {
                foreach (var p in places)
                {
                    if (!doc.LoadFamily(p.path, new Overwrite(), out Family f)) f = new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>().First(x => x.Name == p.fam);
                    var sym = f.GetFamilySymbolIds().Select(id => doc.GetElement(id)).OfType<FamilySymbol>().First();
                    if (!sym.IsActive) sym.Activate();
                    var fi = doc.Create.NewFamilyInstance(p.at, sym, p.level, Autodesk.Revit.DB.Structure.StructuralType.NonStructural);
                    fi.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(comments ?? $"MCP|plan_family|{p.fam}");
                    ids.Add(fi.Id.Value);
                }
            });
            return new { placed = ids.Count, families = places.Count, extrusions = parts, ids, problems = problems.Count > 0 ? problems : null, revit, undo = "One undo step in Revit." };
        }

        public static IEnumerable<RevitTool> FacadeReliefTools()
        {
            // 1.65.4: 1 James St 6F piers. Mihai: "check the details on the facade to match, model those details". The plan draws
            // each pier's nib and tapered fin; walls cannot taper and DirectShapes are not editable, so each outline becomes a
            // Generic Model family (the outline extruded, Shaft Base / Shaft Height parameters), identical outlines sharing one.
            yield return new RevitTool
            {
                Name = "plan_family",
                Write = true,
                Description = "Editable vertical pieces from plan outlines (piers, nibs, fins, pilasters, column casings the survey plan draws): each outline (model mm) becomes " +
                              "a Generic Model family, its outline extruded from base_mm to top_mm above the level (Shaft Base / Shaft Height parameters, Material), " +
                              "placed at the outline's centre; identical outlines share one family. name prefixes the family names. " +
                              "one_family: true puts all the items of a level in ONE family named name (one extrusion each, own heights, arcs kept) - " +
                              "use it for a group of many pieces (terrace plant, plinths, ducts). One undo step.",
                InputSchema = Schema(
                    ("items", S("array", "[{outline: [[x,y],...] model mm, level, base_mm?, top_mm (above the level), comments?}]"), true),
                    ("name", S("string", "Family name prefix (default 'BG Plan Piece'); with one_family the family's name"), false),
                    ("one_family", S("boolean", "All items (per level) as extrusions of one family (default false)"), false),
                    ("comments", S("string", "With one_family: the instance's Comments"), false)),
                Run = (app, a) =>
                {
                    var doc = Writable(app);
                    string prefix = Args.Str(a, "name") ?? "BG Plan Piece";
                    string folder = Path.Combine(ReportsFolder(doc), "detail-families");
                    if (Args.Bool(a, "one_family") == true) return PlanGroup(app, doc, a, prefix, folder);
                    var built = new Dictionary<string, string>();
                    var toPlace = new List<(string fam, string path, XYZ at, Level level, string comments)>();
                    var problems = new List<string>();
                    foreach (var it in (a["items"] as JsonArray)?.OfType<JsonObject>() ?? Enumerable.Empty<JsonObject>())
                    {
                        var ring = (it["outline"] as JsonArray)?.OfType<JsonArray>().Select(p => new Pt((double)p[0], (double)p[1])).ToList();
                        if (ring == null || ring.Count < 3) { problems.Add("an item has no outline"); continue; }
                        var level = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().FirstOrDefault(l => l.Name == (string)it["level"]);
                        if (level == null) { problems.Add($"no level '{it["level"]}'"); continue; }
                        double z0 = it["base_mm"] is JsonNode b ? (double)b : 0, z1 = it["top_mm"] is JsonNode tp ? (double)tp : 3000;
                        double cx = ring.Average(q => q.X), cy = ring.Average(q => q.Y);
                        var local = ring.Select(q => new Pt(Math.Round(q.X - cx), Math.Round(q.Y - cy))).ToList();
                        string key = string.Join(";", local.Select(q => $"{q.X:0},{q.Y:0}")) + $"@{z0:0}-{z1:0}";
                        if (!built.TryGetValue(key, out var fam))
                        {
                            fam = $"{prefix} {built.Count + 1:00} {Math.Round(local.Max(q => q.X) - local.Min(q => q.X))}x{Math.Round(local.Max(q => q.Y) - local.Min(q => q.Y))}";
                            try { DetailFamilyBuilder.BuildVertical(app, local, z0, z1, 1, Path.Combine(folder, fam + ".rfa")); built[key] = fam; }
                            catch (Exception ex) { problems.Add($"{fam}: {McpServer.Unwrap(ex).Message}"); continue; }
                        }
                        toPlace.Add((fam, Path.Combine(folder, fam + ".rfa"), new XYZ(cx / 304.8, cy / 304.8, 0), level, (string)it["comments"] ?? $"MCP|plan_family|{fam}"));
                    }
                    var ids = new List<long>();
                    var revit = BuildTools.Tx.Run(doc, "MCP: plan families", () =>
                    {
                        foreach (var p in toPlace)
                        {
                            try
                            {
                                if (!doc.LoadFamily(p.path, new Overwrite(), out Family f)) f = new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>().First(x => x.Name == p.fam);
                                var sym = f.GetFamilySymbolIds().Select(id => doc.GetElement(id)).OfType<FamilySymbol>().First();
                                if (!sym.IsActive) sym.Activate();
                                var fi = doc.Create.NewFamilyInstance(p.at, sym, p.level, Autodesk.Revit.DB.Structure.StructuralType.NonStructural);
                                fi.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(p.comments);
                                ids.Add(fi.Id.Value);
                            }
                            catch (Exception ex) { problems.Add($"{p.fam}: {McpServer.Unwrap(ex).Message}"); }
                        }
                    });
                    return new { placed = ids.Count, families = built.Count, ids, problems = problems.Count > 0 ? problems : null, revit, undo = "One undo step in Revit." };
                }
            };

            yield return new RevitTool
            {
                Name = "facade_columns",
                Write = true,
                Description = "Round columns on a facade, as a hand model builds them (tapered fluted shaft, revolved base and capital), from the " +
                              "survey: each column's axis and radius from the storey plans (an arc in front of the facade line), its silhouette " +
                              "from the facade's elevation (a round thing's outline is its profile): base and capital revolved from it, the shaft " +
                              "a blend between fluted sections (flutes 24 by default). What the plan draws in front of the facade (pilasters with their flutes, piers) " +
                              "becomes an editable Generic Model family each (the plan outline extruded, Shaft Base / Shaft Height parameters); round columns are " +
                              "listed but not built until their family builder exists (no DirectShapes). facade_relief leaves out the " +
                              "faces these replace. Replaces this facade's earlier columns. dry_run (default true) lists them. One undo step.",
                InputSchema = Schema(
                    ("facade", S("string", "Facade id (F29...)"), true),
                    ("flutes", S("integer", "Flutes round the shaft (default 24; 0 = plain)"), false),
                    ("capitals", S("boolean", "Also build each pilaster's base and capital from the elevation's short horizontals below and above the shaft (default true)"), false),
                    ("dry_run", S("boolean", "Only list (default true)"), false)),
                Run = (app, a) =>
                {
                    bool dry = Args.Bool(a, "dry_run") != false;
                    var doc = dry ? Doc(app) : Writable(app);
                    string fid = Args.Str(a, "facade") ?? throw new ArgumentException("facade is needed.");
                    int flutes = Math.Max(0, Args.Int(a, "flutes", 24));
                    var spec = ElevationSpecs(doc, null).FirstOrDefault(s => string.Equals(Args.Str(s, "facade"), fid, StringComparison.OrdinalIgnoreCase))
                        ?? throw new ArgumentException($"No elevation for {fid} in elevation-index.json.");
                    Func<IEnumerable<string>, Dictionary<string, string>> roles = null; try { roles = ReadingFor(app, doc, a)?.Roles; } catch { }
                    var fr = ElevationFrame(doc, spec, roles);
                    var (nx, ny, wallTop) = FacadeSide(doc, fr);
                    var segs = fr.Lines.Where(l => !DwgFile.LayerMatches(l.Layer, ReliefSkip))
                        .Select(l => new Seg(new Pt(fr.U(l.A.X), fr.Z(l.A.Y)), new Pt(fr.U(l.B.X), fr.Z(l.B.Y)), 0)).ToList();
                    var cols = ColumnsFor(doc, fr, nx, ny, segs, wallTop);
                    PieceLog = new List<string>(); var pieces = PiecesFor(doc, fr, nx, ny, segs); var pieceLog = PieceLog; PieceLog = null;
                    var list = cols.Select(c => { var (zb, zt) = ColumnEnds(c); return new { alongMm = Math.Round(c.U), outMm = Math.Round(c.V), radiusMm = Math.Round(c.Radius), baseMm = Math.Round(zb), shaft = new[] { Math.Round(c.ShaftZ0), Math.Round(c.ShaftZ1) }, shaftRadius = new[] { Math.Round(c.ShaftR0), Math.Round(c.ShaftR1) }, topMm = Math.Round(zt), plans = c.Level }; }).ToList();

                    var ids = new List<long>(); List<string> revit = null; int made = 0, failed = 0; var problems = new List<string>();
                    var capitalLog = new List<object>();
                    var caps = CapitalsFor(segs, pieces);
                    if (dry && Args.Bool(a, "capitals") != false)
                        for (int i = 0; i < pieces.Count; i++)
                        {
                            var (ring, u0, u1, z0, z1, lv) = pieces[i]; var (bse, cap, from) = caps[i];
                            capitalLog.Add(new { shaft = new[] { Math.Round(u0), Math.Round(u1) }, z = new[] { Math.Round(z0), Math.Round(z1) }, @base = bse is (double b0, double b1, double bw) ? new[] { Math.Round(b0), Math.Round(b1), Math.Round(bw) } : null, capital = cap is (double c0, double c1, double cw) ? new[] { Math.Round(c0), Math.Round(c1), Math.Round(cw) } : null, from });
                        }
                    if (!dry && (cols.Count > 0 || pieces.Count > 0))
                    {
                        string tag = $"MCP|facade_columns|{fid}";
                        // editable: each plan piece becomes a Generic Model family (its plan outline extruded, Shaft Base and
                        // Shaft Height parameters), placed on the level below it and turned to the facade
                        int outSign = Math.Abs(nx + fr.Uy) + Math.Abs(ny - fr.Ux) < 1e-6 ? 1 : -1;
                        var levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.Elevation).ToList();
                        string folder = Path.Combine(ReportsFolder(doc), "detail-families");
                        var toPlace = new List<(string name, string path, double u, Level level)>();
                        foreach (var (ring, u0, u1, z0, z1, lv) in pieces)
                        {
                            var level = levels.LastOrDefault(l => l.Elevation * Mm <= z0 + 50) ?? levels.First();
                            double lz = level.Elevation * Mm, uo = (u0 + u1) / 2;
                            string name = $"BG Pilaster {fid} {uo:0} {z0:0}";
                            try { toPlace.Add((name, DetailFamilyBuilder.BuildVertical(app, ring.Select(q => new Pt(q.X - uo, q.Y)).ToList(), z0 - lz, z1 - lz, outSign, Path.Combine(folder, name + ".rfa")), uo, level)); }
                            catch (Exception ex) { failed++; problems.Add($"{name}: {McpServer.Unwrap(ex).Message}"); }
                            // 1.43.0: base and capital from the elevation: the short horizontals just below and above the shaft, wider than it;
                            // the overhang taken equal all round (as a classical base/capital is cut), so the depth is shaft depth + overhang
                            if (Args.Bool(a, "capitals") != false)
                            {
                                int pi = pieces.FindIndex(p => p.u0 == u0 && p.z0 == z0);
                                var (bse, cap, _) = pi >= 0 ? caps[pi] : (CapitalAndBase(segs, u0, u1, z0, z1).bse, CapitalAndBase(segs, u0, u1, z0, z1).cap, "");
                                double shaftW = u1 - u0, depth = ring.Max(p => p.Y);
                                foreach (var (part, got) in new[] { ("base", bse), ("capital", cap) })
                                {
                                    if (got is not (double pz0, double pz1, double pw)) { problems.Add($"{name}: no {part} drawn on the elevation (no short horizontals wider than the shaft {(part == "base" ? "below" : "above")} it)"); continue; }
                                    double ov = Math.Max(0, (pw - shaftW) / 2);
                                    var rect = new List<Pt> { new Pt(-shaftW / 2 - ov, 0), new Pt(shaftW / 2 + ov, 0), new Pt(shaftW / 2 + ov, depth + ov), new Pt(-shaftW / 2 - ov, depth + ov) };
                                    var plevel = levels.LastOrDefault(l => l.Elevation * Mm <= pz0 + 50) ?? levels.First(); double plz = plevel.Elevation * Mm;
                                    string pname = $"BG Pilaster {part} {fid} {uo:0} {pz0:0}";
                                    try { toPlace.Add((pname, DetailFamilyBuilder.BuildVertical(app, rect, pz0 - plz, pz1 - plz, outSign, Path.Combine(folder, pname + ".rfa")), uo, plevel)); capitalLog.Add(new { piece = pname, z = new[] { Math.Round(pz0), Math.Round(pz1) }, widthMm = Math.Round(pw), overhangMm = Math.Round(ov), depthMm = Math.Round(depth + ov), depthFrom = "plan shaft + elevation overhang" }); }
                                    catch (Exception ex) { failed++; problems.Add($"{pname}: {McpServer.Unwrap(ex).Message}"); }
                                }
                            }
                        }
                        // round columns (revolved base/capital, fluted shaft) need a family builder of their own: not built rather than frozen
                        if (cols.Count > 0) problems.Add($"{cols.Count} round column(s) found but not built: the round column family builder is still to do (DirectShapes are not editable).");
                        revit = BuildTools.Tx.Run(doc, $"MCP: facade columns {fid}", () =>
                        {
                            var old = new FilteredElementCollector(doc).WhereElementIsNotElementType()
                                .Where(e => (e is DirectShape || e is FamilyInstance) && (e.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString() ?? "").StartsWith(tag)).Select(e => e.Id).ToList();
                            if (old.Count > 0) EditGuard.Delete(doc, old);
                            double ang = Math.Atan2(fr.Uy, fr.Ux);
                            foreach (var p in toPlace)
                            {
                                try
                                {
                                    if (!doc.LoadFamily(p.path, new Overwrite(), out Family fam)) fam = new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>().First(x => x.Name == p.name);
                                    var sym = fam.GetFamilySymbolIds().Select(id => doc.GetElement(id)).OfType<FamilySymbol>().First();
                                    if (!sym.IsActive) sym.Activate();
                                    var at = new XYZ((fr.A.X + fr.Ux * p.u) / Mm, (fr.A.Y + fr.Uy * p.u) / Mm, 0);
                                    var fi = doc.Create.NewFamilyInstance(at, sym, p.level, Autodesk.Revit.DB.Structure.StructuralType.NonStructural);
                                    if (Math.Abs(ang) > 1e-9) ElementTransformUtils.RotateElement(doc, fi.Id, Line.CreateBound(at, at + XYZ.BasisZ), ang);
                                    fi.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set($"{tag}|{p.name}");
                                    ids.Add(fi.Id.Value); made++;
                                }
                                catch (Exception ex) { failed++; problems.Add($"{p.name}: {McpServer.Unwrap(ex).Message}"); }
                            }
                        });
                    }
                    return new { facade = fid, columns = list, planPieces = pieces.Count, candidates = pieceLog, capitalsAndBases = capitalLog, pieceList = pieces.Take(40).Select(x => new { along = new[] { Math.Round(x.u0), Math.Round(x.u1) }, outMm = Math.Round(x.ring.Max(p => p.Y)), z = new[] { Math.Round(x.z0), Math.Round(x.z1) }, points = x.ring.Count, x.level }).ToList(), made, failed, problems = problems.Count > 0 ? problems : null, shapes = ids, revit,
                                 next = dry ? "dry_run: false to build them; then facade_relief again (it leaves out what they replace)." : "facade_relief dry_run:false (to drop the faces the columns replace), then check_view + view_image." };
                }
            };

            yield return new RevitTool
            {
                Name = "facade_profile",
                Write = true,
                Description = "A facade's cornices, bands, balustrade base, parapet and mansard from the survey section that crosses it " +
                              "(section-index.json): the section's outermost line at every 10 mm of height, placed with the section's own " +
                              "fit and level marks, swept along the facade. Below the facade's wall top, what stands proud of the wall face; " +
                              "from the wall top up, the mansard. Editable by default: each continuous band a Profile family + native wall sweeps, the mansard a native " +
                              "extrusion roof (Basic Roof type BG Mansard Roof, the section's outer line as its sketch, a straight slope if Revit refuses it). Replaces this facade's " +
                              "earlier profile. dry_run (default true) returns the profile. One undo step.",
                InputSchema = Schema(
                    ("facade", S("string", "Facade id (F29...)"), true),
                    ("section", S("string", "Section name (default: the one whose cut crosses the facade nearest its middle)"), false),
                    ("roof_mm", S("number", "Mansard/parapet skin thickness (default 250)"), false),
                    ("profile_from", S("string", "Take the profile from the section that crosses THIS other facade (a curved corner or return whose cornice runs on from a neighbouring front no section of its own crosses); bands are still swept only where this facade's elevation draws them"), false),
                    ("bands_only", S("boolean", "Leave the mansard out (default false; always true with profile_from)"), false),
                    ("as", S("string", "sweeps (default: profile families + native wall sweeps, editable) or shapes (DirectShapes)"), false),
                    ("method", S("string", "outline (default, 1.70.0): each band's profile is the section's own lines and arcs, its top and bottom snapped to the elevation's lines; sampled: the outermost line every 10 mm (before 1.70.0)"), false),
                    ("dry_run", S("boolean", "Only report (default true)"), false)),
                Run = (app, a) =>
                {
                    bool dry = Args.Bool(a, "dry_run") != false;
                    var doc = dry ? Doc(app) : Writable(app);
                    string fid = Args.Str(a, "facade") ?? throw new ArgumentException("facade is needed.");
                    var (fa, fb) = SavedFacade(doc, fid);
                    double fl = fa.Dist2D(fb), ux = (fb.X - fa.X) / fl, uy = (fb.Y - fa.Y) / fl;
                    var walls = new FilteredElementCollector(doc).OfClass(typeof(Wall)).Cast<Wall>().Where(w => w.Location is LocationCurve).ToList();
                    double cx = walls.Average(w => ((LocationCurve)w.Location).Curve.Evaluate(0.5, true).X) * Mm, cy = walls.Average(w => ((LocationCurve)w.Location).Curve.Evaluate(0.5, true).Y) * Mm;
                    double nx = -uy, ny = ux;
                    if ((cx - (fa.X + ux * fl / 2)) * nx + (cy - (fa.Y + uy * fl / 2)) * ny > 0) { nx = -nx; ny = -ny; }
                    double wallTop = walls.Where(w => { var c = ((LocationCurve)w.Location).Curve.Evaluate(0.5, true); double v = (c.X * Mm - fa.X) * nx + (c.Y * Mm - fa.Y) * ny, uu = (c.X * Mm - fa.X) * ux + (c.Y * Mm - fa.Y) * uy; return Math.Abs(v) < 1500 && uu > -500 && uu < fl + 500; })
                        .Select(w => w.get_BoundingBox(null)?.Max.Z * Mm ?? double.MinValue).DefaultIfEmpty(0).Max();

                    // 1.43.0: profile_from: a front no section crosses (a curved corner, a short return) whose cornice is the same one that runs
                    // on round from a neighbouring front: the profile is read from the section crossing THAT front (its line, its wall top), and
                    // swept here only where this front's own elevation draws the band. Bands only (the mansard is mansard_roof's).
                    string srcId = Args.Str(a, "profile_from") ?? fid;
                    bool fromOther = !string.Equals(srcId, fid, StringComparison.OrdinalIgnoreCase);
                    var (sfa, sfb) = fromOther ? SavedFacade(doc, srcId) : (fa, fb);
                    double sfl = sfa.Dist2D(sfb), sux = (sfb.X - sfa.X) / sfl, suy = (sfb.Y - sfa.Y) / sfl, snx = -suy, sny = sux;
                    if ((cx - (sfa.X + sux * sfl / 2)) * snx + (cy - (sfa.Y + suy * sfl / 2)) * sny > 0) { snx = -snx; sny = -sny; }
                    double sWallTop = !fromOther ? wallTop : walls.Where(w => { var c = ((LocationCurve)w.Location).Curve.Evaluate(0.5, true); double v = (c.X * Mm - sfa.X) * snx + (c.Y * Mm - sfa.Y) * sny, uu = (c.X * Mm - sfa.X) * sux + (c.Y * Mm - sfa.Y) * suy; return Math.Abs(v) < 1500 && uu > -500 && uu < sfl + 500; })
                        .Select(w => w.get_BoundingBox(null)?.Max.Z * Mm ?? double.MinValue).DefaultIfEmpty(0).Max();

                    // the section crossing the facade (or the facade the profile comes from)
                    string file = Path.Combine(ReportsFolder(doc), "section-index.json");
                    if (!File.Exists(file)) throw new ArgumentException("No section-index.json: section_index first.");
                    var secs = (JsonNode.Parse(File.ReadAllText(file))["sections"] as JsonArray)?.OfType<JsonObject>().ToList() ?? new List<JsonObject>();
                    string want = Args.Str(a, "section");
                    var cands = new List<(JsonObject s, double t, double uAlong, double cos)>();
                    foreach (var s in secs)
                    {
                        if (want != null && !string.Equals(Args.Str(s, "name"), want, StringComparison.OrdinalIgnoreCase)) continue;
                        var c = Args.Numbers(s, "cut"); if (c.Count != 4 || s["offset"] == null) continue;
                        double dx = c[2] - c[0], dy = c[3] - c[1], len = Math.Sqrt(dx * dx + dy * dy);
                        double den = dx * suy - dy * sux; if (Math.Abs(den) < 1e-9) continue;
                        // c0 + t*d = sfa + u*f
                        double t = ((sfa.X - c[0]) * suy - (sfa.Y - c[1]) * sux) / den * len, uAt = ((sfa.X - c[0]) * dy - (sfa.Y - c[1]) * dx) / den;
                        if (t < -500 || t > len + 500 || uAt < 0 || uAt > sfl) continue;
                        double cos = Math.Abs((dx * snx + dy * sny) / len);
                        if (cos < 0.7) continue; // cuts the facade at a slant
                        cands.Add((s, t, uAt, (dx * snx + dy * sny) / len));
                    }
                    if (cands.Count == 0) throw new InvalidOperationException($"No survey section crosses {srcId} square enough (section_index lists them)." + (fromOther ? "" : " If this front's bands run on round from a neighbouring front that a section does cross, give profile_from: that front's id."));
                    var pick = cands.OrderBy(x => Math.Abs(x.uAlong - sfl / 2)).First();
                    var sec = pick.s;
                    int sdir = (int)(Args.Dbl(sec, "dir") ?? 1); double soff = Args.Dbl(sec, "offset") ?? 0;
                    double sheetX0 = sdir * pick.t + soff;
                    double outSign = sdir * Math.Sign(pick.cos); // sheet x per mm out of the building
                    var xr = Args.Numbers(sec, "sheet_x_range"); var yr = Args.Numbers(sec, "sheet_y_range");
                    var dwg = DwgFile.Read(Args.Str(sec, "path"));
                    bool In(Pt p) => (xr.Count != 2 || p.X >= Math.Min(xr[0], xr[1]) && p.X <= Math.Max(xr[0], xr[1])) && (yr.Count != 2 || p.Y >= Math.Min(yr[0], yr[1]) && p.Y <= Math.Max(yr[0], yr[1]));
                    var lines = dwg.Lines.Where(l => In(l.A) && In(l.B)).ToList();
                    var heights = ElevationFit.Heights(dwg.Texts.Where(tx => In(tx.At) && ElevationFit.IsLevelText(tx, DwgFile.LayerMatches(tx.Layer, new[] { "*Level*" }))),
                                                       lines.Where(l => ElevationFit.IsLevelLine(l, DwgFile.LayerMatches(l.Layer, new[] { "*Level*" }), dwg.Texts)), xr.Count == 2 ? Math.Min(xr[0], xr[1]) : double.MinValue, xr.Count == 2 ? Math.Max(xr[0], xr[1]) : double.MaxValue);
                    double datumMm = doc.ActiveProjectLocation.GetProjectPosition(XYZ.Zero).Elevation * Mm;
                    var prof = lines.Where(l => DwgFile.LayerMatches(l.Layer, new[] { "*Profile*", "*Wall*" }))
                        .Select(l => (new Pt(outSign * (l.A.X - sheetX0), heights.Height(l.A.Y) - datumMm), new Pt(outSign * (l.B.X - sheetX0), heights.Height(l.B.Y) - datumMm)))
                        .Where(l => Math.Max(l.Item1.X, l.Item2.X) > -3000 && Math.Min(l.Item1.X, l.Item2.X) < 2500).ToList();
                    if (prof.Count == 0) throw new InvalidOperationException($"{Args.Str(sec, "name")}: no profile lines near {fid}.");
                    // the section's own wall face: its fit along the cut can be out by a reveal or more; the face is where it
                    // draws the most vertical wall over the storeys
                    double face = SectionProfile.WallFace(prof, 0, sWallTop);
                    prof = prof.Select(l => (new Pt(l.Item1.X - face, l.Item1.Y), new Pt(l.Item2.X - face, l.Item2.Y))).ToList();
                    // 1.70.0 (P2): the section's arcs too, each as start / middle / end in the same frame, so a moulding stays one arc
                    Pt SecPt(Pt q) => new Pt(outSign * (q.X - sheetX0) - face, heights.Height(q.Y) - datumMm);
                    var profArcs = dwg.Arcs.Where(c => DwgFile.LayerMatches(c.Layer, new[] { "*Profile*", "*Wall*" }) && In(c.PointAt(0)) && In(c.PointAt(1)))
                        .Select(c => (SecPt(c.PointAt(0)), SecPt(c.PointAt(0.5)), SecPt(c.PointAt(1))))
                        .Where(c => Math.Max(c.Item1.X, c.Item3.X) > -3000 && Math.Min(c.Item1.X, c.Item3.X) < 2500).ToList();
                    bool outline = !string.Equals(Args.Str(a, "method"), "sampled", StringComparison.OrdinalIgnoreCase);
                    double z0 = prof.Min(l => Math.Min(l.Item1.Y, l.Item2.Y)), z1 = prof.Max(l => Math.Max(l.Item1.Y, l.Item2.Y));
                    var env = SectionProfile.Envelope(prof, z0, z1);
                    double roofMm = Args.Dbl(a, "roof_mm") ?? 250;
                    var why = new List<string>(); var regions = SectionProfile.Regions(env, z0, 10, wallTop, roofMm, why: why);
                    // cross-check with the elevation: a section cuts one bay, so a part of its profile is swept only where the
                    // elevation draws it as a band (long horizontal lines at its top or bottom); parts it doesn't (a pediment,
                    // a balcony at the cut) stay out. Below ground (vaults, pavement) is left out; the mansard runs the length.
                    var espec = ElevationSpecs(doc, null).FirstOrDefault(s => string.Equals(Args.Str(s, "facade"), fid, StringComparison.OrdinalIgnoreCase));
                    if (espec == null) throw new InvalidOperationException($"{fid} has no survey elevation in elevation-index.json to cross-check the section against; facade_profile only builds where one draws the bands.");
                    var horiz = new List<(double u0, double u1, double z)>();
                    if (espec != null)
                    {
                        Func<IEnumerable<string>, Dictionary<string, string>> rl = null; try { rl = ReadingFor(app, doc, a)?.Roles; } catch { }
                        var efr = ElevationFrame(doc, espec, rl);
                        foreach (var l in efr.Lines.Where(l => !DwgFile.LayerMatches(l.Layer, ReliefSkip) && Math.Abs(l.A.Y - l.B.Y) < 2))
                        {
                            double ua = efr.U(l.A.X), ub = efr.U(l.B.X);
                            if (Math.Abs(ub - ua) >= 200) horiz.Add((Math.Min(ua, ub), Math.Max(ua, ub), efr.Z(l.A.Y)));
                        }
                    }
                    double baseZ = 0;
                    List<(double a, double b)> RunsAt(double zTop, double zBot)
                    {
                        // long horizontal lines anywhere within its height (a cornice's top and bottom edges are often broken by dentils or consoles)
                        var iv = horiz.Where(h => h.z >= zBot - 80 && h.z <= zTop + 80 && h.u1 - h.u0 >= 500).Select(h => (a: Math.Max(0, h.u0), b: Math.Min(fl, h.u1))).Where(x => x.b > x.a).OrderBy(x => x.a).ToList();
                        var runs = new List<(double a, double b)>();
                        foreach (var x in iv) { if (runs.Count > 0 && x.a <= runs[^1].b + 300) runs[^1] = (runs[^1].a, Math.Max(runs[^1].b, x.b)); else runs.Add(x); }
                        return runs.Where(r => r.b - r.a >= 1000).ToList();
                    }
                    var placed = new List<(List<Pt> r, List<(double a, double b)> runs, bool roof)>();
                    foreach (var r in regions)
                    {
                        double zb = r.Min(p => p.Y), zt = r.Max(p => p.Y);
                        bool roof = zb >= wallTop - 1;
                        if (zt <= baseZ + 200 || zb < baseZ - 100) { why.Add($"{zb:0}-{zt:0}: below ground (vaults, area, pavement)"); continue; }
                        if (!roof && r.Max(p => p.X) > 1300) { why.Add($"{zb:0}-{zt:0} ({r.Max(p => p.X):0} out): more than 1.3 m proud, not a facade band (check the section's fit)"); continue; }
                        var runs = roof ? new List<(double a, double b)> { (0, fl) } : RunsAt(zt, zb);
                        if (runs.Count == 0) { why.Add($"{zb:0}-{zt:0} ({r.Max(p => p.X):0} out): not drawn as a band on the elevation"); continue; }
                        placed.Add((r, runs, roof));
                    }
                    if (fromOther || Args.Bool(a, "bands_only") == true) { foreach (var x in placed.Where(x => x.roof)) why.Add($"{x.r.Min(p => p.Y):0}-{x.r.Max(p => p.Y):0}: mansard left to mansard_roof (bands only)"); placed.RemoveAll(x => x.roof); }
                    // a profile borrowed from another front is carried round only where it is a BAND on that front too (drawn along half of it or
                    // more): a part the section shows at its own bay only (a balcony slab, a pediment) must not become a ledge round the corner
                    // (Swallow Place: 857 mm at 9.8-10.5 m covered 46 % of Regent Street, its balcony bay, but 75-80 % of the corner's bays)
                    if (fromOther)
                    {
                        var sspec = ElevationSpecs(doc, null).FirstOrDefault(s => string.Equals(Args.Str(s, "facade"), srcId, StringComparison.OrdinalIgnoreCase));
                        if (sspec == null) throw new InvalidOperationException($"{srcId} has no elevation to tell its bands from its local pieces: profile_from needs a front with one.");
                        Func<IEnumerable<string>, Dictionary<string, string>> srl = null; try { srl = ReadingFor(app, doc, a)?.Roles; } catch { }
                        var sfr = ElevationFrame(doc, sspec, srl);
                        var sh = sfr.Lines.Where(l => !DwgFile.LayerMatches(l.Layer, ReliefSkip) && Math.Abs(l.A.Y - l.B.Y) < 2)
                            .Select(l => (u0: Math.Min(sfr.U(l.A.X), sfr.U(l.B.X)), u1: Math.Max(sfr.U(l.A.X), sfr.U(l.B.X)), z: sfr.Z(l.A.Y))).Where(h => h.u1 - h.u0 >= 500).ToList();
                        double SrcCover(double zt, double zb)
                        {
                            var iv = sh.Where(h => h.z >= zb - 80 && h.z <= zt + 80).Select(h => (a: Math.Max(0, h.u0), b: Math.Min(sfl, h.u1))).Where(x => x.b > x.a).OrderBy(x => x.a).ToList();
                            var runs = new List<(double a, double b)>();
                            foreach (var x in iv) { if (runs.Count > 0 && x.a <= runs[^1].b + 300) runs[^1] = (runs[^1].a, Math.Max(runs[^1].b, x.b)); else runs.Add(x); }
                            return runs.Where(r => r.b - r.a >= 1000).Sum(r => r.b - r.a) / sfl;
                        }
                        foreach (var x in placed.ToList())
                        {
                            double zb = x.r.Min(p => p.Y), zt = x.r.Max(p => p.Y), cov = SrcCover(zt, zb);
                            if (cov < 0.5) { why.Add($"{zb:0}-{zt:0} ({x.r.Max(p => p.X):0} out): only {cov:P0} of {srcId} draws it, a piece at that section's bay, not a band to carry round"); placed.Remove(x); }
                        }
                    }
                    var summary = placed.Select(x => new { z = new[] { Math.Round(x.r.Min(p => p.Y)), Math.Round(x.r.Max(p => p.Y)) }, outMm = Math.Round(x.r.Max(p => p.X)), points = x.r.Count, x.roof,
                        runs = x.runs.Select(q => new[] { Math.Round(q.a), Math.Round(q.b) }).ToList(), coverPct = Math.Round(100 * x.runs.Sum(q => q.b - q.a) / fl) }).ToList();

                    var ids = new List<long>(); List<string> revit = null; int made = 0, failed = 0;
                    bool asSweeps = !string.Equals(Args.Str(a, "as"), "shapes", StringComparison.OrdinalIgnoreCase);
                    var sweepLog = new List<object>(); List<double[]> mansardLine = null;
                    // kept for mansard_roof (dry run too): each facade's surveyed mansard, eaves and kerb (out from the facade line, height)
                    if (placed.Any(x => x.roof))
                        try
                        {
                            var rr0 = placed.Where(x => x.roof).OrderByDescending(x => x.r.Max(p => p.Y) - x.r.Min(p => p.Y)).First().r;
                            var ml = SectionProfile.OuterLine(env, z0, 10, rr0.Min(p => p.Y), rr0.Max(p => p.Y), 50);
                            string mf = Path.Combine(ReportsFolder(doc), "mansard.json");
                            var root = File.Exists(mf) ? (JsonNode.Parse(File.ReadAllText(mf)) as JsonObject ?? new JsonObject()) : new JsonObject();
                            root[fid] = new JsonObject { ["eaves"] = new JsonArray(Math.Round(ml[0].X), Math.Round(ml[0].Y)), ["kerb"] = new JsonArray(Math.Round(ml[^1].X), Math.Round(ml[^1].Y)),
                                                         ["section"] = Args.Str(sec, "name"), ["line"] = new JsonArray(ml.Select(p => (JsonNode)new JsonArray(Math.Round(p.X), Math.Round(p.Y))).ToArray()) };
                            File.WriteAllText(mf, root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true, TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() }));
                        }
                        catch { }
                    if (!dry && placed.Count > 0)
                    {
                        string tag = $"MCP|facade_profile|{fid}";
                        revit = BuildTools.Tx.Run(doc, $"MCP: facade profile {fid}", () =>
                        {
                            var old = new FilteredElementCollector(doc).OfClass(typeof(DirectShape)).Cast<DirectShape>()
                                .Where(d => (d.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString() ?? "").StartsWith(tag)).Select(d => d.Id).ToList();
                            if (old.Count > 0) EditGuard.Delete(doc, old);
                            var along = new XYZ(ux, uy, 0); var nrm = new XYZ(nx, ny, 0);
                            XYZ P(Pt q) => new XYZ(fa.X / Mm, fa.Y / Mm, 0) + nrm * (q.X / Mm) + XYZ.BasisZ * (q.Y / Mm);
                            var wallSolids = new List<GeometryObject>(); var roofSolids = new List<GeometryObject>();
                            foreach (var (r, runs, roof) in placed.Where(x => !asSweeps))
                                foreach (var (ra, rb) in runs)
                                    try
                                    {
                                        var start = along * (ra / Mm);
                                        var loop = new CurveLoop();
                                        for (int i = 0; i < r.Count; i++) loop.Append(Line.CreateBound(P(r[i]) + start, P(r[(i + 1) % r.Count]) + start));
                                        var solid = GeometryCreationUtilities.CreateExtrusionGeometry(new List<CurveLoop> { loop }, along, (rb - ra) / Mm);
                                        (roof ? roofSolids : wallSolids).Add(solid); made++;
                                    }
                                    catch { failed++; }
                            if (wallSolids.Count > 0) ids.Add(Shape(doc, BuiltInCategory.OST_GenericModel, wallSolids, $"Facade profile {fid}", $"{tag}|cornices"));
                            if (roofSolids.Count > 0) ids.Add(Shape(doc, BuiltInCategory.OST_Roofs, roofSolids, $"Mansard {fid}", $"{tag}|mansard"));
                        });
                        // a wall sweep runs a whole wall: only continuous bands become sweeps (drawn along >= 50% and <= 1 m tall, or >= 90%);
                        // local pieces at the section's bay (pediments, balconies) stay relief until they have their own families
                        bool Continuous((List<Pt> r, List<(double a, double b)> runs, bool roof) x) { double cover = x.runs.Sum(q => q.b - q.a) / fl, h = x.r.Max(p => p.Y) - x.r.Min(p => p.Y); return cover >= 0.9 || cover >= 0.5 && h <= 1000; }
                        if (asSweeps)
                        {
                            var bandsHere = placed.Where(x => !x.roof && Continuous(x)).Select(x => (x.r, x.runs)).ToList();
                            List<List<PSeg>> loops = null;
                            if (outline)
                            {
                                var snapZ = horiz.Where(h => h.u1 - h.u0 >= 500).Select(h => h.z).Distinct().ToList();
                                loops = bandsHere.Select(b =>
                                {
                                    var snapNotes = new List<string>();
                                    var lp = OutlineProfile.Trace(prof, profArcs, b.r.Min(p => p.Y), b.r.Max(p => p.Y), snapZ, 25, snapNotes);
                                    sweepLog.Add(new { band = $"{b.r.Min(p => p.Y):0}-{b.r.Max(p => p.Y):0}", profile = lp == null ? "sampled (no outline traced)" : $"outline: {lp.Count} pieces, {lp.Count(q => q.IsArc)} arcs", snapped = snapNotes });
                                    return lp;
                                }).ToList();
                            }
                            revit.AddRange(BuildSweeps(app, doc, fid, bandsHere, fa, ux, uy, nx, ny, sweepLog, ref made, ref failed, loops));
                        }
                        // the mansard: a native extrusion roof along the facade, its sketch the section's outer line
                        if (asSweeps && placed.Any(x => x.roof))
                        {
                            var rr = placed.Where(x => x.roof).OrderByDescending(x => x.r.Max(p => p.Y) - x.r.Min(p => p.Y)).First().r;
                            var line = SectionProfile.OuterLine(env, z0, 10, rr.Min(p => p.Y), rr.Max(p => p.Y), 50);
                            mansardLine = line.Select(p => new[] { Math.Round(p.X), Math.Round(p.Y) }).ToList();
                            void MakeRoof(List<Pt> line) => revit.AddRange(BuildTools.Tx.Run(doc, $"MCP: mansard {fid}", () =>
                            {
                                var old = new FilteredElementCollector(doc).OfClass(typeof(ExtrusionRoof))
                                    .Where(e => (e.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString() ?? "") == $"{tag}|mansard").Select(e => e.Id).ToList();
                                if (old.Count > 0) EditGuard.Delete(doc, old);
                                // the earlier run's reference plane (its name must be free)
                                var oldPlanes = new FilteredElementCollector(doc).OfClass(typeof(ReferencePlane)).Where(e => e.Name == $"BG mansard {fid}").Select(e => e.Id).ToList();
                                if (oldPlanes.Count > 0) doc.Delete(oldPlanes);
                                var nrm = new XYZ(nx, ny, 0);
                                XYZ P(Pt q) => new XYZ(fa.X / Mm, fa.Y / Mm, 0) + nrm * (q.X / Mm) + XYZ.BasisZ * (q.Y / Mm);
                                var view = new FilteredElementCollector(doc).OfClass(typeof(ViewSection)).Cast<View>().FirstOrDefault(v => !v.IsTemplate)
                                           ?? new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<View>().First(v => !v.IsTemplate);
                                var rp = doc.Create.NewReferencePlane(P(new Pt(0, 0)), P(new Pt(1000, 0)), XYZ.BasisZ, view);
                                rp.Name = $"BG mansard {fid}";
                                var profile = new CurveArray();
                                for (int i = 0; i + 1 < line.Count; i++) profile.Append(Line.CreateBound(P(line[i]), P(line[i + 1])));
                                // a basic roof (with layers), not a sloped-glazing one
                                var baseType = new FilteredElementCollector(doc).OfClass(typeof(RoofType)).Cast<RoofType>().FirstOrDefault(x => x.GetCompoundStructure() != null && x.FamilyName.IndexOf("Glazing", StringComparison.OrdinalIgnoreCase) < 0)
                                    ?? throw new InvalidOperationException("The model has no basic roof type to start from.");
                                string tn = $"BG Mansard Roof {roofMm:0}";
                                var rt = new FilteredElementCollector(doc).OfClass(typeof(RoofType)).Cast<RoofType>().FirstOrDefault(x => x.Name == tn) ?? (RoofType)baseType.Duplicate(tn);
                                try { var cs = rt.GetCompoundStructure(); if (cs != null && cs.LayerCount > 0) { for (int i = 1; i < cs.LayerCount; i++) cs.SetLayerWidth(i, 1 / Mm); cs.SetLayerWidth(0, (roofMm - (cs.LayerCount - 1)) / Mm); rt.SetCompoundStructure(cs); } } catch { }
                                var level = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().Where(l => l.Elevation * Mm <= line[0].Y + 50).OrderByDescending(l => l.Elevation).First();
                                var along = new XYZ(ux, uy, 0);
                                bool fwd = rp.Normal.DotProduct(along) > 0;
                                var roof = doc.Create.NewExtrusionRoof(profile, rp, level, rt, fwd ? 0 : -fl / Mm, fwd ? fl / Mm : 0);
                                roof.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set($"{tag}|mansard");
                                ids.Add(roof.Id.Value); made++;
                            }));
                            // the survey's outline as the roof's sketch; if Revit won't make it, a straight slope from the eaves to the kerb
                            try { MakeRoof(line); }
                            catch (Exception ex) when (line.Count > 2)
                            {
                                revit.Add($"Fallback: mansard sketch from the section refused ({McpServer.Unwrap(ex).Message}); built as a straight slope eaves to kerb instead.");
                                MakeRoof(new List<Pt> { line[0], line[^1] });
                                mansardLine = new List<double[]> { new[] { Math.Round(line[0].X), Math.Round(line[0].Y) }, new[] { Math.Round(line[^1].X), Math.Round(line[^1].Y) } };
                            }
                        }
                    }
                    return new
                    {
                        facade = fid, section = Args.Str(sec, "name"), crossesAtMm = Math.Round(pick.uAlong), wallTopMm = Math.Round(wallTop),
                        heights = heights.Note, lines = prof.Count, wallFaceShiftMm = Math.Round(face), rejected = why.Take(15).ToList(), regions = summary, made, failed, shapes = ids,
                        sweeps = sweepLog.Count > 0 ? sweepLog : null, mansardLine, revit,
                        next = dry ? "Check the regions (heights and how far out), then dry_run false." : "check_view facade + view_image; a section view across it shows the profile.",
                    };
                }
            };

            yield return new RevitTool
            {
                Name = "phase_fix",
                Write = true,
                Description = "A survey model is the existing building: every model element should be in the survey's phase (\"Existing\", else " +
                              "the phase most walls are in). Lists the elements created in another phase, by category; dry_run false moves " +
                              "them (elements with a demolished phase are left). Since 1.14.3 every write tool puts what it makes in that phase " +
                              "itself; this is for models built before. One undo step.",
                InputSchema = Schema(("dry_run", S("boolean", "Only list (default true)"), false)),
                Run = (app, a) =>
                {
                    bool dry = Args.Bool(a, "dry_run") != false;
                    var doc = dry ? Doc(app) : Writable(app);
                    var target = PhaseKeeper.SurveyPhase(doc) ?? throw new InvalidOperationException("The model has no phases.");
                    var wrong = new FilteredElementCollector(doc).WhereElementIsNotElementType()
                        .Where(e => PhaseKeeper.IsBuilding(e))
                        .Where(e =>
                        {
                            var p = e.get_Parameter(BuiltInParameter.PHASE_CREATED);
                            var d = e.get_Parameter(BuiltInParameter.PHASE_DEMOLISHED);
                            return p != null && !p.IsReadOnly && p.AsElementId() != target.Id && (d == null || d.AsElementId() == ElementId.InvalidElementId);
                        }).ToList();
                    var list = wrong.GroupBy(e => e.Category.Name).Select(g => new { category = g.Key, count = g.Count(), ids = g.Take(5).Select(e => e.Id.Value).ToList() }).OrderByDescending(x => x.count).ToList();
                    int moved = 0; var notes = new List<string>();
                    if (!dry && wrong.Count > 0) moved = PhaseKeeper.Apply(doc, wrong.Select(e => e.Id), notes);
                    return new { surveyPhase = target.Name, inAnotherPhase = wrong.Count, list, moved, revit = notes.Count > 0 ? notes : null,
                                 next = dry ? $"dry_run: false to put them in {target.Name}." : "save_model." };
                }
            };

            yield return new RevitTool
            {
                Name = "facade_relief",
                Write = true,
                Description = "A facade that looks like its survey elevation, columns and all: the elevation's stonework lines (wall, decorative " +
                              "detail, panel, railing, profile layers) are split where they cross into faces, placed on the facade with the same " +
                              "fit as the windows (elevation-index.json), and each face pushed out from the wall face by its projection: what the " +
                              "storey's plan draws in front of the facade there (columns, pilasters, piers), else by shape (bands 120, tall strips 80, " +
                              "small pieces 50, panels 30 mm). The plain wall and the glass are left out. Built as Generic Model DirectShapes, one " +
                              "per storey band, replacing this facade's earlier relief. dry_run (default true) reports the faces. One undo step.",
                InputSchema = Schema(
                    ("facade", S("string", "Facade id from facade_list / elevation-index.json (F29...)"), true),
                    ("z_range_mm", Arr("number", "Only this height range (model mm)"), false),
                    ("u_range_mm", Arr("number", "Only this stretch along the facade (mm from its start)"), false),
                    ("layers", Arr("string", "Layers to use (default: all but text, levels, windows, doors, roofs, services...)"), false),
                    ("max_face_m2", S("number", "Faces bigger than this are the plain wall (default 4)"), false),
                    ("band_mm", S("number", "Depth of a band with nothing on the plan (default 120)"), false),
                    ("columns", S("boolean", "Leave out the faces round columns replace (facade_columns; default true)"), false),
                    ("as", S("string", "families (default: editable Generic Model families, a surround family per window design and one per storey) or shapes (DirectShapes, for checking only)"), false),
                    ("strip_mm", S("number", "Depth of a tall strip (default 80)"), false),
                    ("storey_faces", S("boolean", "Also build one family per storey from the faces no window surround claims (default FALSE since 1.41.2: they are guessed depths and read as random bars and panels)"), false),
                    ("dry_run", S("boolean", "Only report (default true)"), false)),
                Run = (app, a) =>
                {
                  string stage = "start";
                  try
                  {
                    bool dry = Args.Bool(a, "dry_run") != false;
                    var doc = dry ? Doc(app) : Writable(app);
                    string fid = Args.Str(a, "facade") ?? throw new ArgumentException("facade is needed.");
                    var spec = ElevationSpecs(doc, null).FirstOrDefault(s => string.Equals(Args.Str(s, "facade"), fid, StringComparison.OrdinalIgnoreCase))
                        ?? throw new ArgumentException($"No elevation for {fid} in elevation-index.json: elevation_index first.");
                    Func<IEnumerable<string>, Dictionary<string, string>> roles = null;
                    try { roles = ReadingFor(app, doc, a)?.Roles; } catch { }
                    stage = "elevation frame"; var fr = ElevationFrame(doc, spec, roles);
                    var o = new ReliefOptions
                    {
                        MaxFaceM2 = Args.Dbl(a, "max_face_m2") ?? 4, BandDepth = Args.Dbl(a, "band_mm") ?? 120, StripDepth = Args.Dbl(a, "strip_mm") ?? 80,
                    };
                    var zr = Args.Numbers(a, "z_range_mm"); var ur = Args.Numbers(a, "u_range_mm");
                    var layers = Args.Strings(a, "layers");

                    stage = "lines";
                    // the elevation's lines on the facade: U along it, Y = model height
                    var segs = fr.Lines.Where(l => layers.Count > 0 ? DwgFile.LayerMatches(l.Layer, layers) : !DwgFile.LayerMatches(l.Layer, ReliefSkip))
                        .Select(l => new Seg(new Pt(fr.U(l.A.X), fr.Z(l.A.Y)), new Pt(fr.U(l.B.X), fr.Z(l.B.Y)), 0))
                        .Where(s => (zr.Count != 2 || Math.Max(s.A.Y, s.B.Y) >= Math.Min(zr[0], zr[1]) && Math.Min(s.A.Y, s.B.Y) <= Math.Max(zr[0], zr[1]))
                                 && (ur.Count != 2 || Math.Max(s.A.X, s.B.X) >= Math.Min(ur[0], ur[1]) && Math.Min(s.A.X, s.B.X) <= Math.Max(ur[0], ur[1]))
                                 && Math.Max(s.A.X, s.B.X) >= -1000 && Math.Min(s.A.X, s.B.X) <= fr.Length + 1000)
                        .ToList();

                    stage = "outward";
                    // outward: away from the building's walls
                    var walls = new FilteredElementCollector(doc).OfClass(typeof(Wall)).Cast<Wall>().Where(w => w.Location is LocationCurve).ToList();
                    double cx = walls.Average(w => ((LocationCurve)w.Location).Curve.Evaluate(0.5, true).X) * Mm, cy = walls.Average(w => ((LocationCurve)w.Location).Curve.Evaluate(0.5, true).Y) * Mm;
                    double nx = -fr.Uy, ny = fr.Ux;
                    var mid = new Pt(fr.A.X + fr.Ux * fr.Length / 2, fr.A.Y + fr.Uy * fr.Length / 2);
                    if ((cx - mid.X) * nx + (cy - mid.Y) * ny > 0) { nx = -nx; ny = -ny; }

                    stage = "plans";
                    // each storey's plan: how far it draws things in front of the facade
                    var profiles = new List<(double z0, double z1, ProjectionProfile p, string level)>();
                    var floors = PlanFloors(doc, new List<string>()).OrderBy(x => x.level.Elevation).ToList();
                    for (int i = 0; i < floors.Count; i++)
                    {
                        try
                        {
                            var plan = CadLink.Segments(CadLink.Read(doc, floors[i].imp, new ReadStats()), new[] { "EF_25*", "*Wall*", "*Column*" });
                            var prof = FacadeRelief.Profile(plan, fr.A, fr.Ux, fr.Uy, nx, ny, fr.Length);
                            double z0 = floors[i].level.Elevation * Mm, z1 = i + 1 < floors.Count ? floors[i + 1].level.Elevation * Mm : z0 + 4000;
                            profiles.Add((z0, z1, prof, floors[i].level.Name));
                        }
                        catch { }
                    }
                    // a plan is cut about 1 m above its floor: its projection belongs to faces that cross that height
                    ProjectionProfile PlanAt(double fz0, double fz1) => profiles.Where(p => fz0 <= p.z0 + 1000 && fz1 >= p.z0 + 1000).Select(p => p.p).FirstOrDefault();

                    stage = "model wall face";
                    // the model's own outer wall face along the facade, per storey: the relief starts there (where a model
                    // wall stands in front of the facade line, the relief would otherwise be buried in it)
                    var faceProfiles = new List<(double z0, double z1, ProjectionProfile p)>();
                    foreach (var pr in profiles)
                    {
                        var faceSegs = new List<Seg>();
                        foreach (var w in walls)
                        {
                            var bb = w.get_BoundingBox(null);
                            if (bb == null || bb.Max.Z * Mm < pr.z0 + 100 || bb.Min.Z * Mm > pr.z1 - 100) continue;
                            if (!(((LocationCurve)w.Location).Curve is Line wl)) continue;
                            var a0 = CadLink.ToMm(wl.GetEndPoint(0)); var b0 = CadLink.ToMm(wl.GetEndPoint(1));
                            double dx = b0.X - a0.X, dy = b0.Y - a0.Y, len = Math.Sqrt(dx * dx + dy * dy);
                            if (len < 1) continue;
                            double px = -dy / len, py = dx / len, half = w.Width * Mm / 2;
                            if (px * nx + py * ny < 0) { px = -px; py = -py; }   // the wall's outward side
                            faceSegs.Add(new Seg(new Pt(a0.X + px * half, a0.Y + py * half), new Pt(b0.X + px * half, b0.Y + py * half), 0));
                        }
                        faceProfiles.Add((pr.z0, pr.z1, FacadeRelief.Profile(faceSegs, fr.A, fr.Ux, fr.Uy, nx, ny, fr.Length, 25, 5, 1500)));
                    }
                    ProjectionProfile FaceAt(double z) => faceProfiles.FirstOrDefault(p => z >= p.z0 && z < p.z1).p;

                    stage = "windows";
                    // the glass: the model's windows on this facade
                    var windows = new List<(double u0, double u1, double z0, double z1)>();
                    foreach (var fi in new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Windows).WhereElementIsNotElementType().OfType<FamilyInstance>())
                    {
                        if (!(fi.Location is LocationPoint lp)) continue;
                        var p = CadLink.ToMm(lp.Point);
                        double u = (p.X - fr.A.X) * fr.Ux + (p.Y - fr.A.Y) * fr.Uy, off = Math.Abs((p.X - fr.A.X) * nx + (p.Y - fr.A.Y) * ny);
                        if (off > 800 || u < -500 || u > fr.Length + 500) continue;
                        double w = WidthOf(fi), lz = (doc.GetElement(fi.LevelId) as Level)?.Elevation * Mm ?? 0;
                        double sill = LenOf(fi, BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM) ?? 0, head = LenOf(fi, BuiltInParameter.INSTANCE_HEAD_HEIGHT_PARAM) ?? sill;
                        windows.Add((u - w / 2, u + w / 2, lz + sill, lz + head));
                    }

                    // 1.18.0: and the openings the elevation draws, so a window the model lacks, or has narrower, still gets no stone over it
                    var drawnOpenings = FacadeMap.Openings(fr.WindowLines.Select(l => new DwgLine { Layer = l.Layer, A = new Pt(fr.U(l.A.X), fr.Z(l.A.Y)), B = new Pt(fr.U(l.B.X), fr.Z(l.B.Y)) }))
                        .Select(b => (b.U0, b.U1, b.Z0, b.Z1)).ToList();
                    var openings = windows.Concat(drawnOpenings).ToList();

                    stage = "faces"; var faces = FacadeRelief.Build(segs, openings, PlanAt, o);
                    // 1.26.0: pieces facade_types placed as one family per type are not built again here
                    var typed = new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance))
                        .Select(e => e.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString() ?? "")
                        .Where(cm => cm.StartsWith($"MCP|facade_types|{fid}|") && cm.Contains("|box:"))
                        .Select(cm => cm.Substring(cm.IndexOf("|box:") + 5).Split(',').Select(x => double.TryParse(x, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : double.NaN).ToArray())
                        .Where(b => b.Length == 4 && b.All(x => !double.IsNaN(x))).ToList();
                    int typedLeftOut = faces.RemoveAll(f => typed.Any(b => (f.U0 + f.U1) / 2 >= b[0] - 20 && (f.U0 + f.U1) / 2 <= b[1] + 20 && (f.Z0 + f.Z1) / 2 >= b[2] - 20 && (f.Z0 + f.Z1) / 2 <= b[3] + 20));
                    // above the facade's walls the roof slopes back (mansard, chimneys): those lines are not on the facade plane;
                    double wallTop = walls.Where(w => { var c = ((LocationCurve)w.Location).Curve.Evaluate(0.5, true); double v = (c.X * Mm - fr.A.X) * nx + (c.Y * Mm - fr.A.Y) * ny, uu = (c.X * Mm - fr.A.X) * fr.Ux + (c.Y * Mm - fr.A.Y) * fr.Uy; return Math.Abs(v) < 1500 && uu > -500 && uu < fr.Length + 500; })
                        .Select(w => w.get_BoundingBox(null)?.Max.Z * Mm ?? double.MinValue).DefaultIfEmpty(double.MaxValue).Max();
                    // dormers rise up to ~1.8 m above the wall top and are kept; chimney pots and roof edges above that are not
                    int aboveRoof = faces.RemoveAll(f => f.Z0 > wallTop + 1800);
                    // 1.20.0: a face above its own stretch of wall (a dormer, an attic storey, a lower block's roof-level detail) is
                    // not on the facade plane: it goes back onto what stands behind it (the roof or the set-back wall), found by a
                    // ray straight in; with nothing behind it, it is left out
                    var wallSpans = walls.Select(w =>
                    {
                        var c = ((LocationCurve)w.Location).Curve;
                        var p0 = c.GetEndPoint(0); var p1 = c.GetEndPoint(1); var pm = c.Evaluate(0.5, true);
                        double U(XYZ q) => (q.X * Mm - fr.A.X) * fr.Ux + (q.Y * Mm - fr.A.Y) * fr.Uy;
                        double v = (pm.X * Mm - fr.A.X) * nx + (pm.Y * Mm - fr.A.Y) * ny;
                        return (u0: Math.Min(U(p0), U(p1)), u1: Math.Max(U(p0), U(p1)), v, top: w.get_BoundingBox(null)?.Max.Z * Mm ?? double.MinValue);
                    }).Where(x => Math.Abs(x.v) < 1500 && x.u1 > -500 && x.u0 < fr.Length + 500).Select(x => (x.u0, x.u1, x.top)).ToList();
                    var tops = FacadeRelief.TopProfile(wallSpans, fr.Length);
                    var setBack = new Dictionary<ReliefFace, double>();
                    int aboveOwnWallLeftOut = 0;
                    var high = faces.Where(f => FacadeRelief.AboveOwnWall(f, tops)).ToList();
                    if (high.Count > 0)
                    {
                        var v3 = Find3DView(doc, null);
                        var behind = v3 == null ? null : new ReferenceIntersector(new ElementMulticategoryFilter(new List<BuiltInCategory> { BuiltInCategory.OST_Roofs, BuiltInCategory.OST_Walls, BuiltInCategory.OST_Floors }), FindReferenceTarget.Element, v3);
                        foreach (var f in high)
                        {
                            double uc = (f.U0 + f.U1) / 2, zc = (f.Z0 + f.Z1) / 2;
                            ReferenceWithContext hit = null;
                            try { hit = behind?.FindNearest(new XYZ((fr.A.X + fr.Ux * uc + nx * 3000) / Mm, (fr.A.Y + fr.Uy * uc + ny * 3000) / Mm, zc / Mm), new XYZ(-nx, -ny, 0)); } catch { }
                            if (hit == null || hit.Proximity * Mm > 6000) { faces.Remove(f); aboveOwnWallLeftOut++; }
                            else setBack[f] = 3000 - hit.Proximity * Mm;
                        }
                    }
                    // the bands facade_profile made as wall sweeps (types "BG F.. z"): their long band faces are left out here
                    // (only those: pediments, dentils and consoles in the same heights stay)
                    int bySweeps = 0;
                    foreach (var sw in new FilteredElementCollector(doc).OfClass(typeof(WallSweep)).Where(e => (doc.GetElement(e.GetTypeId())?.Name ?? "").StartsWith($"BG {fid} ")))
                    {
                        var bb = sw.get_BoundingBox(null); if (bb == null) continue;
                        var us = new[] { bb.Min, bb.Max, new XYZ(bb.Min.X, bb.Max.Y, 0), new XYZ(bb.Max.X, bb.Min.Y, 0) }.Select(p => (p.X * Mm - fr.A.X) * fr.Ux + (p.Y * Mm - fr.A.Y) * fr.Uy).ToList();
                        double su0 = us.Min(), su1 = us.Max(), sz0 = bb.Min.Z * Mm, sz1 = bb.Max.Z * Mm;
                        bySweeps += faces.RemoveAll(f => f.Source == "band" && f.U1 - f.U0 >= 600 && (f.U0 + f.U1) / 2 > su0 && (f.U0 + f.U1) / 2 < su1 && f.Z0 >= sz0 - 30 && f.Z1 <= sz1 + 30);
                    }
                    // round columns (facade_columns builds them): their base and shaft faces are left out here; the capital's stay (volutes)
                    int byColumns = 0;
                    if (Args.Bool(a, "columns") != false)
                        try
                        {
                            foreach (var pc in PiecesFor(doc, fr, nx, ny, segs))
                                byColumns += faces.RemoveAll(f => (f.U0 + f.U1) / 2 > pc.u0 && (f.U0 + f.U1) / 2 < pc.u1 && (f.Z0 + f.Z1) / 2 > pc.z0 && (f.Z0 + f.Z1) / 2 < pc.z1 && f.Source == "plan");
                            foreach (var col in ColumnsFor(doc, fr, nx, ny, segs, wallTop))
                            {
                                var (zb, _) = ColumnEnds(col);
                                byColumns += faces.RemoveAll(f => (f.U0 + f.U1) / 2 > col.U - col.Radius * 1.15 && (f.U0 + f.U1) / 2 < col.U + col.Radius * 1.15
                                                                   && (f.Z0 + f.Z1) / 2 > zb && (f.Z0 + f.Z1) / 2 < col.ShaftZ1);
                            }
                        }
                        catch { }
                    stage = "report";
                    var bySource = faces.GroupBy(f => f.Source).ToDictionary(g => g.Key, g => new { faces = g.Count(), m2 = Math.Round(g.Sum(f => f.AreaM2), 1), depthMm = new[] { Math.Round(g.Min(f => f.Depth)), Math.Round(g.Max(f => f.Depth)) } });

                    int made = 0, failed = 0, onWall = 0; var ids = new List<long>(); List<string> revit = null; int removed = 0;
                    bool asShapes = string.Equals(Args.Str(a, "as"), "shapes", StringComparison.OrdinalIgnoreCase);
                    // each face's depth range out from the facade line: from the model's wall face (outermost over every
                    // storey it spans) to the plan's front, or the face's own depth beyond the wall
                    (double v0, double v1) Range(ReliefFace f)
                    {
                        if (setBack.TryGetValue(f, out var bv)) return (bv, bv + f.Depth);
                        double zc = (f.Z0 + f.Z1) / 2;
                        double wallV = faceProfiles.Where(p => p.z1 > f.Z0 + 50 && p.z0 < f.Z1 - 50).Select(p => p.p.Over(f.U0, f.U1)).DefaultIfEmpty(FaceAt(zc)?.Over(f.U0, f.U1) ?? 0).Max();
                        return (wallV, f.Source == "plan" ? Math.Max(f.Depth, wallV + 20) : wallV + f.Depth);
                    }
                    var familyLog = new List<object>();
                    if (!dry && faces.Count > 0 && !asShapes)
                    {
                        // editable: a family per window's surround (its faces within the surround box) and a family per storey
                        // for the rest, all plain extrusions with a Material parameter, placed and turned to the facade
                        string tag = $"MCP|facade_relief|{fid}";
                        var groups = new List<(string name, double u0, double zLevel, Level level, List<ReliefFace> faces)>();
                        var left = new List<ReliefFace>(faces);
                        var levelsByName = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().GroupBy(l => l.Name).ToDictionary(g => g.Key, g => g.First());
                        Level LevelAt(double z) { var p = profiles.Where(q => z >= q.z0 - 200).OrderByDescending(q => q.z0).FirstOrDefault(); return p.level != null && levelsByName.TryGetValue(p.level, out var lv) ? lv : null; }
                        foreach (var w in windows.OrderBy(w => w.u0))
                        {
                            double bu0 = w.u0 - 700, bu1 = w.u1 + 700, bz0 = w.z0 - 900, bz1 = w.z1 + 1500;
                            var mine = left.Where(f => f.Source != "plan" && (f.U0 + f.U1) / 2 > bu0 && (f.U0 + f.U1) / 2 < bu1 && (f.Z0 + f.Z1) / 2 > bz0 && (f.Z0 + f.Z1) / 2 < bz1).ToList();
                            if (mine.Count == 0) continue;
                            var lv = LevelAt(w.z0); if (lv == null) continue;
                            foreach (var f in mine) left.Remove(f);
                            groups.Add(("surround", (w.u0 + w.u1) / 2, lv.Elevation * Mm, lv, mine));
                        }
                        // 1.41.2: the per-storey family of LEFTOVER faces is off unless storey_faces: true. It extrudes every unclaimed line of the
                        // elevation at a guessed depth (band 120, strip 80, small 50, panel 30 mm): on the Swallow Place demo it made the thin bars,
                        // ledges and floating panels Mihai called "really bad" (35 families, deleted with his yes). Surround families stay.
                        if (Args.Bool(a, "storey_faces") == true)
                            foreach (var g in left.GroupBy(f => LevelAt((f.Z0 + f.Z1) / 2)).Where(g => g.Key != null))
                                groups.Add(($"relief {g.Key.Name}", 0, g.Key.Elevation * Mm, g.Key, g.ToList()));
                        // outward is +Y in the family when the facade's outside is to the left of its direction
                        int outSign = Math.Abs(nx + fr.Uy) + Math.Abs(ny - fr.Ux) < 1e-6 ? 1 : -1;
                        string folder = Path.Combine(ReportsFolder(doc), "detail-families");
                        var built = new Dictionary<string, string>(); // key -> family name
                        var plan = new List<(string family, string path, double u0, Level level)>();
                        foreach (var g in groups)
                        {
                            var pieces = g.faces.Select(f => { var (v0, v1) = Range(f); return new DetailFamilyBuilder.Piece { Ring = f.Ring.Select(q => new Pt(q.X - g.u0, q.Y - g.zLevel)).ToList(), V0 = v0, V1 = v1 }; }).ToList();
                            string key = DetailFamilyBuilder.Key(pieces) + "|" + outSign;
                            if (!built.TryGetValue(key, out var fname))
                            {
                                uint h = 2166136261; foreach (char c in key) { h ^= c; h *= 16777619; }
                                fname = g.name == "surround" ? $"BG Surround {fid} {h % 0xFFFFFF:x6}" : $"BG Facade {fid} {g.level.Name}";
                                try { DetailFamilyBuilder.Build(app, pieces, outSign, Path.Combine(folder, fname + ".rfa")); built[key] = fname; }
                                catch (Exception ex) { failed++; familyLog.Add(new { family = fname, error = McpServer.Unwrap(ex).Message }); continue; }
                            }
                            plan.Add((fname, Path.Combine(folder, fname + ".rfa"), g.u0, g.level));
                        }
                        revit = BuildTools.Tx.Run(doc, $"MCP: facade detail families {fid}", () =>
                        {
                            // the earlier relief of this facade: shapes and placed families
                            var old = new FilteredElementCollector(doc).WhereElementIsNotElementType()
                                .Where(e => (e is DirectShape || e is FamilyInstance) && (e.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString() ?? "").StartsWith(tag)).Select(e => e.Id).ToList();
                            if (old.Count > 0) { removed = EditGuard.Delete(doc, old); }
                            double ang = Math.Atan2(fr.Uy, fr.Ux);
                            foreach (var p in plan)
                            {
                                try
                                {
                                    Family fam = new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>().FirstOrDefault(x => x.Name == p.family);
                                    if (fam == null && !doc.LoadFamily(p.path, new Overwrite(), out fam)) throw new InvalidOperationException("did not load");
                                    var sym = fam.GetFamilySymbolIds().Select(id => doc.GetElement(id)).OfType<FamilySymbol>().First();
                                    if (!sym.IsActive) sym.Activate();
                                    // the point's height is taken as the offset above the level: 0 (the family's geometry is drawn from its level)
                                    var at = new XYZ((fr.A.X + fr.Ux * p.u0) / Mm, (fr.A.Y + fr.Uy * p.u0) / Mm, 0);
                                    var fi = doc.Create.NewFamilyInstance(at, sym, p.level, Autodesk.Revit.DB.Structure.StructuralType.NonStructural);
                                    if (Math.Abs(ang) > 1e-9) ElementTransformUtils.RotateElement(doc, fi.Id, Line.CreateBound(at, at + XYZ.BasisZ), ang);
                                    fi.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set($"{tag}|{p.family}");
                                    ids.Add(fi.Id.Value); made++;
                                }
                                catch (Exception ex) { failed++; familyLog.Add(new { family = p.family, error = McpServer.Unwrap(ex).Message }); }
                            }
                        });
                        familyLog.Insert(0, new { families = built.Count, instances = plan.Count, surroundGroups = groups.Count(g => g.name == "surround") });
                    }
                    if (!dry && faces.Count > 0 && asShapes)
                    {
                        string tag = $"MCP|facade_relief|{fid}";
                        revit = BuildTools.Tx.Run(doc, $"MCP: facade relief {fid}", () =>
                        {
                            var old = new FilteredElementCollector(doc).OfClass(typeof(DirectShape)).Cast<DirectShape>()
                                .Where(d => (d.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString() ?? "").StartsWith(tag)
                                            && (zr.Count != 2 && ur.Count != 2)).Select(d => d.Id).ToList();
                            if (old.Count > 0) { removed = EditGuard.Delete(doc, old); }
                            var nrm = new XYZ(nx, ny, 0);
                            XYZ P(Pt q) => new XYZ((fr.A.X + fr.Ux * q.X) / Mm, (fr.A.Y + fr.Uy * q.X) / Mm, q.Y / Mm);
                            // one shape per storey band, so a storey can be hidden or rebuilt on its own
                            foreach (var grp in faces.GroupBy(f => profiles.FirstOrDefault(p => (f.Z0 + f.Z1) / 2 >= p.z0 && (f.Z0 + f.Z1) / 2 < p.z1).level ?? "other"))
                            {
                                var solids = new List<GeometryObject>();
                                foreach (var f in grp)
                                {
                                    try
                                    {
                                        var pts = new List<Pt>();
                                        foreach (var q in f.Ring) if (pts.Count == 0 || q.Dist2D(pts[^1]) >= 2) pts.Add(q);
                                        while (pts.Count > 3 && pts[^1].Dist2D(pts[0]) < 2) pts.RemoveAt(pts.Count - 1);
                                        if (pts.Count < 3) { failed++; continue; }
                                        // from the model's wall face there, out to the plan's front (or the face's own depth beyond the wall)
                                        double zc = (f.Z0 + f.Z1) / 2;
                                        // the outermost model wall face over every storey the face spans (a column runs through several)
                                        double wallV = faceProfiles.Where(p => p.z1 > f.Z0 + 50 && p.z0 < f.Z1 - 50).Select(p => p.p.Over(f.U0, f.U1)).DefaultIfEmpty(FaceAt(zc)?.Over(f.U0, f.U1) ?? 0).Max();
                                        double front = f.Source == "plan" ? Math.Max(f.Depth, wallV + 20) : wallV + f.Depth;
                                        var off = nrm * (wallV / Mm);
                                        var loop = new CurveLoop();
                                        for (int i = 0; i < pts.Count; i++) loop.Append(Line.CreateBound(P(pts[i]) + off, P(pts[(i + 1) % pts.Count]) + off));
                                        solids.Add(GeometryCreationUtilities.CreateExtrusionGeometry(new List<CurveLoop> { loop }, nrm, (front - wallV) / Mm));
                                        if (wallV > 5) onWall++;
                                        made++;
                                    }
                                    catch { failed++; }
                                }
                                if (solids.Count > 0) ids.Add(Shape(doc, BuiltInCategory.OST_GenericModel, solids, $"Facade relief {fid} {grp.Key}", $"{tag}|{grp.Key}"));
                            }
                        });
                    }
                    return new
                    {
                        facade = fid, elevation = Args.Str(spec, "name"), lines = segs.Count, faces = faces.Count, bySource,
                        storeysWithPlan = profiles.Select(p => new { p.level, projectsMm = Math.Round(p.p.Depth.Max()) }).ToList(),
                        windowsLeftOut = windows.Count, drawnOpeningsLeftOut = drawnOpenings.Count, setBackOntoRoof = setBack.Count, aboveOwnWallLeftOut, typedLeftOut, aboveWallTop = aboveRoof, leftForColumns = byColumns, leftForSweeps = bySweeps, wallTopMm = Math.Round(wallTop), made, failed, facesOnWallsInFront = onWall, removed, shapes = ids, families = familyLog.Count > 0 ? familyLog : null, revit,
                        next = dry ? "dry_run: false to build it (check_view + view_image to compare with the elevation)." : "check_view facade + view_image, side by side with the elevation.",
                    };
                  }
                  catch (Exception ex) when (!(ex is ArgumentException))
                  { throw new InvalidOperationException($"facade_relief at {stage}: {ex.Message} {ex.StackTrace?.Split('\n').FirstOrDefault(l => l.Contains(".cs:"))?.Trim()}", ex); }
                }
            };
        }

        /// <summary>
        /// A facade's round columns: axes and radii from the storey plans (arcs in front of the facade line), silhouettes
        /// from its elevation (segs: the elevation's lines, U along, Y height), shaft found where the radius holds.
        /// </summary>
        internal static List<FacadeColumn> ColumnsFor(Document doc, ElevFrame fr, double nx, double ny, IList<Seg> segs, double wallTop)
        {
            var found = new List<(double u, double v, double r, string level)>();
            foreach (var (level, imp) in PlanFloors(doc, new List<string>()))
            {
                try
                {
                    var plan = CadLink.Segments(CadLink.Read(doc, imp, new ReadStats()), new[] { "EF_25*", "*Wall*", "*Column*" });
                    foreach (var c in FacadeColumns.FromPlan(plan, fr.A, fr.Ux, fr.Uy, nx, ny, fr.Length)) found.Add((c.u, c.v, c.r, level.Name));
                }
                catch { }
            }
            // one column per axis (it is drawn on every storey it passes)
            var cols = new List<FacadeColumn>();
            foreach (var g in found.OrderBy(f => f.u).GroupBy(f => Math.Round(f.u / 300)))
            {
                var list = g.ToList();
                double R = list.Select(x => x.r).OrderBy(x => x).ElementAt(list.Count / 2);
                var c = new FacadeColumn { U = list.Average(x => x.u), V = list.Average(x => x.v), Radius = R, Level = string.Join(",", list.Select(x => x.level).Distinct()), Z0 = 0 };
                c.Profile = FacadeColumns.Silhouette(segs, c.U, R, 0, wallTop + 2000);
                FacadeColumns.Shaft(c);
                if (c.ShaftZ1 - c.ShaftZ0 < 1500) continue; // not a column the elevation draws
                cols.Add(c);
            }
            return cols;
        }

        /// <summary>
        /// What the storey plans draw standing in front of the facade (pilasters with their flutes, piers, engaged
        /// columns, surrounds' nibs), each as its plan outline with the heights its elevation draws its edges between.
        /// One piece per element (the same one cut on several storeys is kept once, from the plan that cuts it lowest).
        /// </summary>
        [ThreadStatic] internal static List<string> PieceLog;
        /// <summary>
        /// A pilaster's base and capital as an elevation draws them: short horizontal lines (0.6x to the shaft's width + 1 m long) over the shaft,
        /// within 900 mm below its foot (the base: from the lowest to the foot) and 1200 mm above its head (the capital: from the head to the
        /// highest); the width is the longest of those lines. Null where fewer than 80 mm (base) / 100 mm (capital) of such lines are drawn.
        /// </summary>
        /// <summary>Bases and capitals for every piece, the same design shared: a shaft the elevation draws without one takes it from an
        /// identical shaft (width within 40 mm, foot and head within 100 mm) that has it, shifted to its own foot/head (model one, repeat many).</summary>
        internal static List<((double z0, double z1, double w)? bse, (double z0, double z1, double w)? cap, string from)> CapitalsFor(IList<Seg> segs, IList<(List<Pt> ring, double u0, double u1, double z0, double z1, string level)> pieces)
        {
            var own = pieces.Select(p => CapitalAndBase(segs, p.u0, p.u1, p.z0, p.z1)).ToList();
            var res = new List<((double, double, double)?, (double, double, double)?, string)>();
            for (int i = 0; i < pieces.Count; i++)
            {
                var (b, c) = own[i]; string from = "drawn";
                bool Twin(int j) => j != i && Math.Abs((pieces[j].u1 - pieces[j].u0) - (pieces[i].u1 - pieces[i].u0)) < 40 && Math.Abs(pieces[j].z0 - pieces[i].z0) < 100 && Math.Abs(pieces[j].z1 - pieces[i].z1) < 100;
                if (b == null) { int j = Enumerable.Range(0, pieces.Count).FirstOrDefault(k => Twin(k) && own[k].bse != null, -1); if (j >= 0) { var x = own[j].bse.Value; b = (pieces[i].z0 - (x.z1 - x.z0), pieces[i].z0, x.w); from = "base from its twin"; } }
                if (c == null) { int j = Enumerable.Range(0, pieces.Count).FirstOrDefault(k => Twin(k) && own[k].cap != null, -1); if (j >= 0) { var x = own[j].cap.Value; c = (pieces[i].z1, pieces[i].z1 + (x.z1 - x.z0), x.w); from = from == "drawn" ? "capital from its twin" : from + ", capital from its twin"; } }
                res.Add((b, c, from));
            }
            return res;
        }

        internal static ((double z0, double z1, double w)? bse, (double z0, double z1, double w)? cap) CapitalAndBase(IList<Seg> segs, double u0, double u1, double z0, double z1)
        {
            double w0 = u1 - u0, uc = (u0 + u1) / 2;
            var hs = segs.Where(s => Math.Abs(s.A.Y - s.B.Y) < 3)
                .Select(s => (a: Math.Min(s.A.X, s.B.X), b: Math.Max(s.A.X, s.B.X), z: (s.A.Y + s.B.Y) / 2))
                .Where(h => h.b > u0 - 300 && h.a < u1 + 300 && Math.Abs((h.a + h.b) / 2 - uc) < w0 && h.b - h.a <= w0 + 1000 && h.b - h.a >= 0.6 * w0).ToList();
            // a base or capital is WIDER than its shaft: a shorter line there is a moulding's detail (a volute's eye), not its width
            var below = hs.Where(h => h.z <= z0 + 30 && h.z >= z0 - 900 && h.b - h.a > w0 + 20).ToList();
            var above = hs.Where(h => h.z >= z1 - 30 && h.z <= z1 + 1200 && h.b - h.a > w0 + 20).ToList();
            (double, double, double)? b = below.Count > 0 && z0 - below.Min(h => h.z) >= 80 ? (below.Min(h => h.z), z0, Math.Min(w0 + 800, below.Max(h => h.b - h.a))) : null;
            (double, double, double)? c = above.Count > 0 && above.Max(h => h.z) - z1 >= 100 ? (z1, above.Max(h => h.z), Math.Min(w0 + 800, above.Max(h => h.b - h.a))) : null;
            // a capital drawn with volutes (arcs as short chords) whose top runs on into the architrave: no short horizontal above the
            // head. Then its top is the first LONG horizontal over the shaft within 1.2 m (the architrave's underside) and its width the
            // spread of everything drawn between the head and that line, within the shaft's width + 800 mm
            if (c == null)
            {
                var roof = segs.Where(s => Math.Abs(s.A.Y - s.B.Y) < 3 && Math.Min(s.A.X, s.B.X) < u0 && Math.Max(s.A.X, s.B.X) > u1)
                    .Select(s => (s.A.Y + s.B.Y) / 2).Where(z => z >= z1 + 100 && z <= z1 + 1200).OrderBy(z => z).ToList();
                if (roof.Count > 0)
                {
                    double top = roof[0], half = w0 / 2 + 400;
                    var xs = segs.Where(s => Math.Min(s.A.Y, s.B.Y) >= z1 - 30 && Math.Max(s.A.Y, s.B.Y) <= top + 30)
                        .SelectMany(s => new[] { s.A.X, s.B.X }).Where(x => Math.Abs(x - uc) <= half).ToList();
                    if (xs.Count >= 4 && xs.Max() - xs.Min() > w0 + 40) c = (z1, top, Math.Min(w0 + 800, xs.Max() - xs.Min()));
                }
            }
            return (b, c);
        }

        internal static List<(List<Pt> ring, double u0, double u1, double z0, double z1, string level)> PiecesFor(Document doc, ElevFrame fr, double nx, double ny, IList<Seg> segs)
        {
            var all = new List<(List<Pt> ring, double u0, double u1, double z0, double z1, string level)>();
            foreach (var (level, imp) in PlanFloors(doc, new List<string>()).OrderBy(x => x.level.Elevation))
            {
                try
                {
                    var plan = CadLink.Segments(CadLink.Read(doc, imp, new ReadStats()), new[] { "EF_25*", "*Wall*", "*Column*" });
                    double cut = level.Elevation * Mm + 1000;
                    foreach (var ring in FacadeColumns.PlanPieces(plan, fr.A, fr.Ux, fr.Uy, nx, ny, fr.Length))
                    {
                        double u0 = ring.Min(p => p.X), u1 = ring.Max(p => p.X);
                        // the shaft's edges are its front face's extent (the outline's ends include the wall nibs either side)
                        double dmax = ring.Max(p => p.Y);
                        var front = ring.Where(p => p.Y >= 0.6 * dmax).ToList();
                        var run = FacadeColumns.EdgeRun(segs, front.Min(p => p.X), front.Max(p => p.X), cut, 40, 400) ?? FacadeColumns.EdgeRun(segs, u0, u1, cut, 40, 400);
                        PieceLog?.Add($"{level.Name}: {u0:0}-{u1:0} out {dmax:0}, {ring.Count} pts, front {front.Min(p => p.X):0}-{front.Max(p => p.X):0}: " + (run == null ? "no edges on the elevation at the cut" : $"{run.Value.z0:0}-{run.Value.z1:0}"));
                        if (run == null) continue;
                        if (all.Any(x => Math.Min(x.u1, u1) - Math.Max(x.u0, u0) > 0.7 * (u1 - u0) && Math.Min(x.z1, run.Value.z1) - Math.Max(x.z0, run.Value.z0) > 300)) continue;
                        all.Add((ring, u0, u1, run.Value.z0, run.Value.z1, level.Name));
                    }
                }
                catch { }
            }
            return all;
        }

        /// <summary>
        /// Editable bands: each surveyed profile becomes a Profile family (reports\profiles), a duplicated wall sweep type
        /// "BG F.. z" and native wall sweeps on the facade's walls (facades.json) whose middle lies on a run the elevation
        /// draws and whose height holds the band, at the band's height above the wall's base. Re-running replaces them.
        /// </summary>
        internal static List<string> BuildSweeps(Autodesk.Revit.UI.UIApplication app, Document doc, string fid, List<(List<Pt> r, List<(double a, double b)> runs)> bands,
                                                 Pt fa, double ux, double uy, double nx, double ny, List<object> log, ref int made, ref int failed, List<List<PSeg>> loops = null)
        {
            var notes = new List<string>();
            var root = JsonNode.Parse(File.ReadAllText(Path.Combine(ReportsFolder(doc), "facades.json")));
            var wallIds = root["facades"].AsArray().OfType<JsonObject>().FirstOrDefault(f => string.Equals(f["id"]?.GetValue<string>(), fid, StringComparison.OrdinalIgnoreCase))?["wallIds"]?.AsArray()
                .Select(v => v.GetValue<long>()).ToList() ?? new List<long>();
            string folder = Path.Combine(ReportsFolder(doc), "profiles");
            var files = new List<(string name, string path, double zb, List<(double a, double b)> runs, double outMm)>();
            for (int bi = 0; bi < bands.Count; bi++)
            {
                var (r, runs) = bands[bi];
                var lp = loops != null && bi < loops.Count ? loops[bi] : null;
                // 1.70.0: the traced outline (lines and true arcs) when there is one; its bottom may have snapped to the elevation's line
                double zb = lp != null ? lp.Min(q => Math.Min(q.A.Y, q.B.Y)) : r.Min(p => p.Y);
                double outMm = lp != null ? OutlineProfile.Ring(lp).Max(p => p.X) : r.Max(p => p.X);
                string name = $"BG profile {fid} {zb:0}";
                string path = Path.Combine(folder, name + ".rfa");
                try
                {
                    if (lp != null)
                        try { files.Add((name, ProfileFamilyBuilder.Build(app, lp.Select(q => new PSeg { A = new Pt(q.A.X, q.A.Y - zb), B = new Pt(q.B.X, q.B.Y - zb), Mid = q.Mid.HasValue ? new Pt(q.Mid.Value.X, q.Mid.Value.Y - zb) : (Pt?)null }).ToList(), path), zb, runs, outMm)); continue; }
                        catch (Exception ex) { notes.Add($"{name}: the traced outline was refused ({McpServer.Unwrap(ex).Message}); the sampled profile is used"); zb = r.Min(p => p.Y); outMm = r.Max(p => p.X); name = $"BG profile {fid} {zb:0}"; path = Path.Combine(folder, name + ".rfa"); }
                    files.Add((name, ProfileFamilyBuilder.Build(app, r.Select(p => new Pt(p.X, p.Y - zb)).ToList(), path), zb, runs, outMm));
                }
                catch (Exception ex) { failed++; notes.Add($"{name}: {McpServer.Unwrap(ex).Message}"); }
            }
            int madeHere = 0, failedHere = 0;
            notes.AddRange(BuildTools.Tx.Run(doc, $"MCP: facade sweeps {fid}", () =>
            {
                string prefix = $"BG {fid} ";
                var old = new FilteredElementCollector(doc).OfClass(typeof(WallSweep)).Where(e => (doc.GetElement(e.GetTypeId())?.Name ?? "").StartsWith(prefix)).Select(e => e.Id).ToList();
                if (old.Count > 0) EditGuard.Delete(doc, old);
                var baseType = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Cornices).WhereElementIsElementType().Cast<ElementType>().FirstOrDefault()
                    ?? throw new InvalidOperationException("The model has no wall sweep type to start from.");
                // 1.21.1: curved walls joined to the facade's walls (a rounded corner, a bow): a band that runs to the joint
                // carries on round the curve as one sweep on the curved wall, never as straight pieces
                var ends = wallIds.Select(id => doc.GetElement(new ElementId(id)) as Wall).Where(w => w?.Location is LocationCurve)
                    .SelectMany(w => new[] { 0, 1 }.Select(k => (id: w.Id.Value, p: ((LocationCurve)w.Location).Curve.GetEndPoint(k)))).ToList();
                var curvedNear = new FilteredElementCollector(doc).OfClass(typeof(Wall)).Cast<Wall>()
                    .Where(w => w.Location is LocationCurve lc && lc.Curve is Arc && !wallIds.Contains(w.Id.Value) && WallSweep.WallAllowsWallSweep(w))
                    .Select(w => (w, touching: ends.Where(e => new[] { 0, 1 }.Any(k => { var q = ((LocationCurve)w.Location).Curve.GetEndPoint(k); return Math.Abs(q.X - e.p.X) * Mm < 100 && Math.Abs(q.Y - e.p.Y) * Mm < 100; })).Select(e => e.id).Distinct().ToList()))
                    .Where(x => x.touching.Count > 0).ToList();
                var nrm = new XYZ(nx, ny, 0);
                bool? flip = null;
                foreach (var f in files)
                {
                    if (!doc.LoadFamily(f.path, new Overwrite(), out Family fam))
                        fam = new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>().FirstOrDefault(x => x.Name == f.name);
                    var prof = fam?.GetFamilySymbolIds().Select(id => doc.GetElement(id)).OfType<FamilySymbol>().FirstOrDefault();
                    if (prof == null) { failedHere++; notes.Add($"{f.name}: did not load"); continue; }
                    if (!prof.IsActive) prof.Activate();
                    string tname = $"{prefix}{f.zb:0}";
                    var stype = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Cornices).WhereElementIsElementType().Cast<ElementType>().FirstOrDefault(x => x.Name == tname)
                                ?? baseType.Duplicate(tname);
                    // the type carries the profile (the one passed with a new sweep is not kept)
                    stype.get_Parameter(BuiltInParameter.WALL_SWEEP_PROFILE_PARAM)?.Set(prof.Id);
                    int onWalls = 0;
                    var placed = new Dictionary<long, (bool flip, double off, WallSide side)>();
                    foreach (var wid in wallIds)
                    {
                        if (!(doc.GetElement(new ElementId(wid)) is Wall w) || !(w.Location is LocationCurve lc) || !WallSweep.WallAllowsWallSweep(w)) continue;
                        var mid = lc.Curve.Evaluate(0.5, true);
                        double um = (mid.X * Mm - fa.X) * ux + (mid.Y * Mm - fa.Y) * uy;
                        if (!f.runs.Any(q => um >= q.a && um <= q.b)) continue;
                        double wb = ((doc.GetElement(w.get_Parameter(BuiltInParameter.WALL_BASE_CONSTRAINT)?.AsElementId() ?? ElementId.InvalidElementId) as Level)?.Elevation ?? 0) * Mm
                                    + (w.get_Parameter(BuiltInParameter.WALL_BASE_OFFSET)?.AsDouble() ?? 0) * Mm;
                        double wt = (w.get_BoundingBox(null)?.Max.Z ?? 0) * Mm;
                        if (f.zb < wb || f.zb >= wt) continue;
                        // the wall's outside face against the facade line: the profile is measured from the line, so the
                        // sweep is offset out (or in) to it; a wall far behind the line is not this facade's
                        double faceV = (mid.X * Mm - fa.X) * nx + (mid.Y * Mm - fa.Y) * ny + w.Width * Mm / 2;
                        if (Math.Abs(faceV) > 1500) continue;
                        try
                        {
                            WallSweep Make(bool flipped, double offset, WallSide side)
                            {
                                var info = new WallSweepInfo(WallSweepType.Sweep, false)
                                {
                                    ProfileId = prof.Id, Distance = (f.zb - wb) / Mm, DistanceMeasuredFrom = DistanceMeasuredFrom.Base,
                                    WallSide = side, WallOffset = offset / Mm, IsProfileFlipped = flipped,
                                };
                                return WallSweep.Create(w, stype.Id, info);
                            }
                            // which side, which way and how far out depends on how the wall was drawn: try them and keep the one
                            // that runs from the facade line out to the profile's projection, as the section draws it
                            double Miss(WallSweep s)
                            {
                                doc.Regenerate();
                                var bb = s.get_BoundingBox(null);
                                if (bb == null) return double.MaxValue;
                                var vs = new[] { bb.Min, bb.Max, new XYZ(bb.Min.X, bb.Max.Y, 0), new XYZ(bb.Max.X, bb.Min.Y, 0) }
                                    .Select(p => (p.X * Mm - fa.X) * nx + (p.Y * Mm - fa.Y) * ny).ToList();
                                return Math.Abs(vs.Min()) + Math.Abs(vs.Max() - f.outMm);
                            }
                            (bool flip, double off, WallSide side)? best = null; double bestMiss = double.MaxValue;
                            foreach (var side in new[] { WallSide.Exterior, WallSide.Interior })
                            {
                                foreach (var off in new[] { -faceV, faceV, 0.0 }.Distinct())
                                {
                                    foreach (var fl in new[] { false, true })
                                    {
                                        try
                                        {
                                            var trial = Make(fl, off, side);
                                            double miss = Miss(trial);
                                            doc.Delete(trial.Id);
                                            if (miss < bestMiss) { bestMiss = miss; best = (fl, off, side); }
                                        }
                                        catch { }
                                        if (bestMiss < 30) break;
                                    }
                                    if (bestMiss < 30) break;
                                }
                                if (bestMiss < 30) break;
                            }
                            if (best == null) throw new InvalidOperationException("no placement of the sweep worked");
                            Make(best.Value.flip, best.Value.off, best.Value.side);
                            placed[wid] = best.Value;
                            if (bestMiss > 150) notes.Add($"wall {wid}, {tname}: best placement still {bestMiss:0} mm off the section's");
                            onWalls++; madeHere++;
                        }
                        catch (Exception ex) { failedHere++; notes.Add($"wall {wid}, {tname}: {McpServer.Unwrap(ex).Message}"); }
                    }
                    int onCurves = 0;
                    foreach (var (cw, touching) in curvedNear)
                    {
                        var from = touching.Where(placed.ContainsKey).Select(id => placed[id]).Cast<(bool flip, double off, WallSide side)?>().FirstOrDefault();
                        if (from == null) continue;
                        double cb = ((doc.GetElement(cw.get_Parameter(BuiltInParameter.WALL_BASE_CONSTRAINT)?.AsElementId() ?? ElementId.InvalidElementId) as Level)?.Elevation ?? 0) * Mm
                                    + (cw.get_Parameter(BuiltInParameter.WALL_BASE_OFFSET)?.AsDouble() ?? 0) * Mm;
                        if (f.zb < cb || f.zb >= (cw.get_BoundingBox(null)?.Max.Z ?? 0) * Mm) continue;
                        if (new FilteredElementCollector(doc).OfClass(typeof(WallSweep)).Cast<WallSweep>().Any(x => x.GetTypeId() == stype.Id && x.GetHostIds().Contains(cw.Id))) continue;
                        try
                        {
                            var info = new WallSweepInfo(WallSweepType.Sweep, false)
                            {
                                ProfileId = prof.Id, Distance = (f.zb - cb) / Mm, DistanceMeasuredFrom = DistanceMeasuredFrom.Base,
                                WallSide = from.Value.side, WallOffset = from.Value.off / Mm, IsProfileFlipped = from.Value.flip,
                            };
                            WallSweep.Create(cw, stype.Id, info);
                            onCurves++; madeHere++;
                        }
                        catch (Exception ex) { failedHere++; notes.Add($"curved wall {cw.Id.Value}, {tname}: {McpServer.Unwrap(ex).Message}"); }
                    }
                    log.Add(new { profile = f.name, type = tname, heightMm = Math.Round(f.zb), outMm = Math.Round(f.outMm), walls = onWalls, curvedWalls = onCurves });
                }
            }));
            made += madeHere; failed += failedHere;
            return notes;
        }

        /// <summary>The facade's outward normal (away from the building's walls) and the top of its walls (mm).</summary>
        internal static (double nx, double ny, double wallTop) FacadeSide(Document doc, ElevFrame fr)
        {
            var walls = new FilteredElementCollector(doc).OfClass(typeof(Wall)).Cast<Wall>().Where(w => w.Location is LocationCurve).ToList();
            double cx = walls.Average(w => ((LocationCurve)w.Location).Curve.Evaluate(0.5, true).X) * Mm, cy = walls.Average(w => ((LocationCurve)w.Location).Curve.Evaluate(0.5, true).Y) * Mm;
            double nx = -fr.Uy, ny = fr.Ux;
            if ((cx - (fr.A.X + fr.Ux * fr.Length / 2)) * nx + (cy - (fr.A.Y + fr.Uy * fr.Length / 2)) * ny > 0) { nx = -nx; ny = -ny; }
            double top = walls.Where(w => { var c = ((LocationCurve)w.Location).Curve.Evaluate(0.5, true); double v = (c.X * Mm - fr.A.X) * nx + (c.Y * Mm - fr.A.Y) * ny, uu = (c.X * Mm - fr.A.X) * fr.Ux + (c.Y * Mm - fr.A.Y) * fr.Uy; return Math.Abs(v) < 1500 && uu > -500 && uu < fr.Length + 500; })
                .Select(w => w.get_BoundingBox(null)?.Max.Z * Mm ?? double.MinValue).DefaultIfEmpty(0).Max();
            return (nx, ny, top);
        }

        /// <summary>The column's silhouette between two heights revolved about its axis (radius capped at maxR).</summary>
        internal static Solid Revolved(FacadeColumn c, XYZ axis, double z0, double z1, double maxR)
        {
            var pts = new List<Pt>();
            double last = c.Radius;
            for (double z = z0; z <= z1 + 1e-6; z += c.Step)
            {
                int i = (int)Math.Round((z - c.Z0) / c.Step);
                double r = i >= 0 && i < c.Profile.Length && !double.IsNaN(c.Profile[i]) ? c.Profile[i] : last;
                r = Math.Clamp(r, 20, maxR); last = r;
                pts.Add(new Pt(r, z));
            }
            var ring = new List<Pt>(pts) { new Pt(0, z1), new Pt(0, z0) };
            ring = SectionProfile.Simplify(ring, 3);
            var loop = new CurveLoop();
            XYZ P(Pt q) => new XYZ(axis.X + q.X / Mm, axis.Y, q.Y / Mm);
            for (int i = 0; i < ring.Count; i++) loop.Append(Line.CreateBound(P(ring[i]), P(ring[(i + 1) % ring.Count])));
            var frame = new Frame(new XYZ(axis.X, axis.Y, z0 / Mm), XYZ.BasisX, XYZ.BasisY, XYZ.BasisZ);
            return GeometryCreationUtilities.CreateRevolvedGeometry(frame, new List<CurveLoop> { loop }, 0, 2 * Math.PI);
        }

        /// <summary>A shaft: a blend between fluted (or round) sections of radius r0 at z0 and r1 at z1.</summary>
        internal static Solid Shaft(XYZ axis, double z0, double z1, double r0, double r1, int flutes)
        {
            CurveLoop Section(double z, double r)
            {
                int n = flutes > 0 ? flutes * 2 : 48;
                var p = new List<XYZ>();
                for (int i = 0; i < n; i++)
                {
                    double a = 2 * Math.PI * i / n, rr = flutes > 0 && i % 2 == 1 ? r * 0.93 : r;
                    p.Add(new XYZ(axis.X + rr * Math.Cos(a) / Mm, axis.Y + rr * Math.Sin(a) / Mm, z / Mm));
                }
                var loop = new CurveLoop();
                for (int i = 0; i < n; i++) loop.Append(Line.CreateBound(p[i], p[(i + 1) % n]));
                return loop;
            }
            return GeometryCreationUtilities.CreateBlendGeometry(Section(z0, r0), Section(z1, r1), null);
        }

        /// <summary>A column's ends: the base below the shaft and the capital above it, as far as the silhouette runs (1.5 m at most).</summary>
        internal static (double zb, double zt) ColumnEnds(FacadeColumn c)
        {
            int i0 = (int)((c.ShaftZ0 - c.Z0) / c.Step), i1 = (int)((c.ShaftZ1 - c.Z0) / c.Step);
            int b = i0; while (b > 0 && !double.IsNaN(c.Profile[b - 1]) && (i0 - b) * c.Step < 1500) b--;
            int t = i1; while (t < c.Profile.Length && !double.IsNaN(c.Profile[t]) && (t - i1) * c.Step < 1500) t++;
            return (c.Z0 + b * c.Step, c.Z0 + t * c.Step);
        }

        /// <summary>An elevation drawing put on its facade: its lines, and sheet -> facade (U along, model height) mappings.</summary>
        internal class ElevFrame
        {
            public List<DwgLine> Lines;
            /// <summary>The elevation's window and door lines (by Survey to Revit's layer roles, else the layer name).</summary>
            public List<DwgLine> WindowLines;
            public Pt A; public double Ux, Uy, Length;
            public Func<double, double> U, Z;
            /// <summary>The height fit used (sheet y -> AOD): for reports, so a wrong vertical placement can be traced.</summary>
            public HeightFit Heights;
        }

        internal static ElevFrame ElevationFrame(Document doc, JsonObject spec, Func<IEnumerable<string>, Dictionary<string, string>> roles)
        {
            string path = Args.Str(spec, "path") ?? throw new ArgumentException("an elevation needs path");
            var xr = Args.Numbers(spec, "sheet_x_range");
            double xMin = Math.Min(xr[0], xr[1]), xMax = Math.Max(xr[0], xr[1]);
            var yr = Args.Numbers(spec, "sheet_y_range");
            double yMin = yr.Count == 2 ? Math.Min(yr[0], yr[1]) : double.MinValue, yMax = yr.Count == 2 ? Math.Max(yr[0], yr[1]) : double.MaxValue;
            bool InSheet(Pt p) => p.X >= xMin && p.X <= xMax && p.Y >= yMin && p.Y <= yMax;
            var (fa, fb) = FacadeLine(doc, spec);
            double fl = fa.Dist2D(fb), ux = (fb.X - fa.X) / fl, uy = (fb.Y - fa.Y) / fl;
            var file = DwgFile.Read(path);
            var lines = file.Lines.Where(l => InSheet(l.A) && InSheet(l.B)).ToList();
            var role = roles?.Invoke(file.Lines.Select(l => l.Layer).Concat(file.Texts.Select(t => t.Layer)));
            bool Is(string layer, string[] names, string[] globs) => role != null && layer != null && role.TryGetValue(layer, out var r) && names.Contains(r) || DwgFile.LayerMatches(layer, globs);
            string[] winRole = { "Window" }, levelRole = { "LevelText", "HeightText" };
            var winLines = lines.Where(l => Is(l.Layer, winRole, new[] { "*Window*" })).ToList();
            var heights = ElevationFit.Heights(file.Texts.Where(t => ElevationFit.IsLevelText(t, Is(t.Layer, levelRole, new[] { "*Level*" })) && t.At.Y >= yMin && t.At.Y <= yMax),
                                               lines.Where(l => ElevationFit.IsLevelLine(l, Is(l.Layer, levelRole, new[] { "*Level*" }), file.Texts)), xMin, xMax);
            // 1.65.14: an entry may fix the height too (a sheet with no level marks drawn on the same datum as a sibling sheet
            // that has them): height above datum = sheet y + height_offset_mm
            if (Args.Dbl(spec, "height_offset_mm") is double fixedH)
                heights = new HeightFit { A = 1, B = fixedH, Marks = 0, Note = "height fixed by the index entry (height_offset_mm)" };
            double datumMm = doc.ActiveProjectLocation.GetProjectPosition(XYZ.Zero).Elevation * Mm;
            var inserts = new List<double>();
            foreach (var cat in new[] { BuiltInCategory.OST_Windows, BuiltInCategory.OST_Doors })
                foreach (var fi in new FilteredElementCollector(doc).OfCategory(cat).WhereElementIsNotElementType().OfType<FamilyInstance>())
                {
                    if (!(fi.Location is LocationPoint lp)) continue;
                    var p = CadLink.ToMm(lp.Point);
                    double u = (p.X - fa.X) * ux + (p.Y - fa.Y) * uy, off = Math.Abs((p.X - fa.X) * -uy + (p.Y - fa.Y) * ux);
                    if (off > 800 || u < -500 || u > fl + 500) continue;
                    double w = WidthOf(fi); if (w <= 0) continue;
                    inserts.Add(u - w / 2); inserts.Add(u + w / 2);
                }
            int? dir = Args.Dbl(spec, "along_direction") is double dg ? (dg < 0 ? -1 : 1) : 1;
            var along = ElevationFit.Along(ElevationFit.Jambs(winLines), inserts, heights.A, 60, dir, lines.Count > 0 ? lines.Min(l => Math.Min(l.A.X, l.B.X)) : (double?)null, lines.Count > 0 ? lines.Max(l => Math.Max(l.A.X, l.B.X)) : (double?)null, fl);
            // 1.42.0: an entry may fix the position along itself (curved_front writes it for a pier between two bays of a curved front,
            // which has no window to fit): along = dir * sheet x + along_offset_mm, no jamb fit
            if (Args.Dbl(spec, "along_offset_mm") is double fixedOff)
                along = new AlongFit { Dir = dir ?? 1, Offset = fixedOff, Matched = 0, Note = "position fixed by the index entry (along_offset_mm)" };
            return new ElevFrame
            {
                Lines = lines, A = fa, Ux = ux, Uy = uy, Length = fl,
                WindowLines = lines.Where(l => Is(l.Layer, new[] { "Window", "Door" }, new[] { "*Window*", "*Door*" })).ToList(),
                U = x => along.Along(x * heights.A), Z = y => heights.Height(y) - datumMm, Heights = heights,
            };
        }
    }
}
