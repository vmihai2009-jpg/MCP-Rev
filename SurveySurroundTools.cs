// 1.70.0: surround_family (FACADE-1TO1-PLAN P4): one editable family per window-surround DESIGN (architrave steps, sill with
// horns, hood, pediment, keystone, as facade_detail_map reads them round each window), placed at every window of that design.
// Replaces facade_relief's flat faces round those windows (relief leaves the surround's box out, as for facade_types).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using BarrGazetas.RevitMcp.Survey;

namespace BarrGazetas.RevitMcp
{
    internal static partial class SurveyTools
    {
        public static IEnumerable<RevitTool> SurroundTools()
        {
            yield return new RevitTool
            {
                Name = "surround_family",
                Write = true,
                Description = "Window surrounds as editable families: facade_detail_map reads round each window its architrave steps (the concentric lines), sill with horns, " +
                              "hood, pediment (triangular or segmental) and keystone; windows whose surrounds match to 10 mm share a DESIGN, and each design becomes ONE " +
                              "Generic Model family placed at every window of it, on the wall face, turned to the wall. Edit the family once and every window of the design follows. " +
                              "Sizes come from the elevation; depths from architrave_mm (per step, inner first), sill_mm, hood_mm, pediment_mm, keystone_mm (from a section that cuts a window, " +
                              "the plan's jamb steps, a photo or a facade_decision), else defaults that the answer and the family's Type Comments list as GUESSED. " +
                              "facade_relief then leaves these surrounds out. apply: false (default) lists the designs. Re-running replaces this facade's surrounds (edited ones are kept).",
                InputSchema = Schema(
                    ("facade", S("string", "Facade id (facade_list / elevation-index.json)"), true),
                    ("designs", Arr("integer", "Only these designs (numbers from the list, 1 = the most repeated); default all"), false),
                    ("architrave_mm", Arr("number", "Projection of each architrave step from the wall face, inner step first (default 20, 35, 50... GUESSED)"), false),
                    ("sill_mm", S("number", "Sill projection (default 60, GUESSED)"), false),
                    ("hood_mm", S("number", "Hood projection (default 120 or 40 past the architrave, GUESSED)"), false),
                    ("pediment_mm", S("number", "Pediment projection (default 100 or 30 past the architrave, GUESSED)"), false),
                    ("keystone_mm", S("number", "Keystone projection (default 30 past the architrave, GUESSED)"), false),
                    ("apply", S("boolean", "Build and place (default false: list the designs)"), false)),
                Run = (app, a) =>
                {
                    bool apply = Args.Bool(a, "apply") == true;
                    var doc = apply ? Writable(app) : Doc(app);
                    var c = Correspond(app, doc, a);
                    if (c.drawn == null) return new { facade = c.fid, note = "The elevation has no lines in its sheet range." };
                    var map = FacadeMap.Read(c.drawn.Select(e => new DwgLine { Layer = e.Layer, A = new Pt(e.U0, e.Z0), B = new Pt(e.U1, e.Z1) }), c.fr.Length);
                    var designs = Surrounds.FromMap(map);
                    var depths = new SurroundDepths
                    {
                        Architrave = Args.Numbers(a, "architrave_mm"), Sill = Args.Dbl(a, "sill_mm"), Hood = Args.Dbl(a, "hood_mm"),
                        Pediment = Args.Dbl(a, "pediment_mm"), Keystone = Args.Dbl(a, "keystone_mm"),
                    };
                    var pick = Args.Numbers(a, "designs").Select(x => (int)x).ToList();
                    var chosen = designs.Select((d, i) => (d, n: i + 1)).Where(x => pick.Count == 0 || pick.Contains(x.n)).ToList();
                    object Describe(SurroundDesign d, int n)
                    {
                        var ps = d.Pieces(depths);
                        return new
                        {
                            design = n, windows = d.Windows.Count, opening = $"{d.W:0} x {d.H:0}", architrave_steps = d.Steps,
                            parts = ps.Select(p => $"{p.Part} {p.Depth:0} mm{(p.Guessed ? " GUESSED" : "")}").ToList(),
                        };
                    }
                    if (!apply)
                        return new
                        {
                            facade = c.fid, applied = false, designs = chosen.Select(x => Describe(x.d, x.n)).ToList(),
                            next = designs.Count == 0 ? "No window surrounds on this elevation (facade_detail_map shows what the map found)."
                                 : "apply: true to build one family per design and place it at its windows. Give the depths you know (a section through a window, the plan's jamb steps, a facade_decision) so fewer are GUESSED.",
                        };

                    int outSign = Math.Abs(c.nx + c.fr.Uy) + Math.Abs(c.ny - c.fr.Ux) < 1e-6 ? 1 : -1;
                    var view = Find3DView(doc, null) ?? throw new InvalidOperationException("No 3D view to find the wall face in: open the default 3D view once, then run again.");
                    var walls = new ReferenceIntersector(new ElementCategoryFilter(BuiltInCategory.OST_Walls), FindReferenceTarget.Face, view);
                    var inward = new XYZ(-c.nx, -c.ny, 0);
                    XYZ At(double u, double v, double z) => new XYZ((c.fr.A.X + c.fr.Ux * u + c.nx * v) / Mm, (c.fr.A.Y + c.fr.Uy * u + c.ny * v) / Mm, z / Mm);
                    var levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.Elevation).ToList();
                    string folder = Path.Combine(ReportsFolder(doc), "detail-families"); Directory.CreateDirectory(folder);
                    var log = new List<object>(); int made = 0, failed = 0;

                    // families first (each its own family document): the name carries the design AND its depths, so one design
                    // with the same depths on several facades is one family
                    var famFor = new Dictionary<int, (string name, string path, string guessed)>();
                    foreach (var (d, n) in chosen)
                    {
                        var ps = d.Pieces(depths);
                        string sig = d.Key + "|" + string.Join(",", ps.Select(p => Math.Round(p.Depth)));
                        uint h = 2166136261; foreach (char ch in sig) h = (h ^ ch) * 16777619;
                        string name = $"BG Surround {d.W:0}x{d.H:0} {h % 0xFFFFFF:x6}";
                        string guessed = string.Join(", ", ps.Where(p => p.Guessed).Select(p => p.Part));
                        try
                        {
                            var pieces = ps.Select(p => new DetailFamilyBuilder.Piece { Ring = p.Ring, V0 = 0, V1 = p.Depth }).ToList();
                            famFor[n] = (name, DetailFamilyBuilder.Build(app, pieces, outSign, Path.Combine(folder, name + ".rfa")), guessed);
                        }
                        catch (Exception ex) { failed++; log.Add(new { design = n, error = McpServer.Unwrap(ex).Message }); }
                    }

                    var notes = BuildTools.Tx.Run(doc, $"MCP: window surrounds {c.fid}", () =>
                    {
                        string tag = $"MCP|facade_types|{c.fid}|SURROUND|";
                        var old = new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance)).Where(e => (e.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString() ?? "").StartsWith(tag)).Select(e => e.Id).ToList();
                        if (old.Count > 0) EditGuard.Delete(doc, old);
                        foreach (var (d, n) in chosen)
                        {
                            if (!famFor.TryGetValue(n, out var ff)) continue;
                            if (!doc.LoadFamily(ff.path, new Overwrite(), out Family fam)) fam = new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>().FirstOrDefault(x => x.Name == ff.name);
                            var sym = fam?.GetFamilySymbolIds().Select(id => doc.GetElement(id)).OfType<FamilySymbol>().FirstOrDefault();
                            if (sym == null) { failed++; log.Add(new { design = n, error = "the family did not load" }); continue; }
                            if (!sym.IsActive) sym.Activate();
                            try { sym.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_COMMENTS)?.Set(ff.guessed.Length > 0 ? $"GUESSED depths: {ff.guessed}. Sizes from the elevation." : "Sizes from the elevation, depths given."); } catch { }
                            var ext = d.Extent();
                            int here = 0; var miss = new List<string>();
                            foreach (var w in d.Windows)
                            {
                                double cu = (w.u0 + w.u1) / 2, zMid = (w.z0 + w.z1) / 2;
                                // aim beside the opening (a ray through the window would find the wall behind it)
                                double uAim = w.u0 - Math.Max(30, (d.Steps.Count > 0 ? d.Steps.Max() : 0) / 2);
                                try
                                {
                                    var hit = walls.FindNearest(At(uAim, 3000, zMid), inward);
                                    if (hit == null) { miss.Add($"window {w.window}: no wall beside it"); continue; }
                                    var p = hit.GetReference().GlobalPoint;
                                    var nrm = new XYZ(c.nx, c.ny, 0);
                                    if (doc.GetElement(hit.GetReference()) is Wall hw && hw.GetGeometryObjectFromReference(hit.GetReference()) is Face face && face.Project(p) is IntersectionResult ir)
                                    { var fn = face.ComputeNormal(ir.UVPoint); if (Math.Abs(fn.Z) < 0.5) nrm = new XYZ(fn.X, fn.Y, 0).Normalize(); }
                                    var tl = new XYZ(nrm.Y, -nrm.X, 0); if (tl.X * c.fr.Ux + tl.Y * c.fr.Uy < 0) tl = tl.Negate();
                                    var onFace = new XYZ(p.X, p.Y, 0) + tl * ((cu - uAim) / Mm);
                                    var lv = levels.LastOrDefault(l => l.Elevation * Mm <= w.z0 + 1) ?? levels.First();
                                    var at = new XYZ(onFace.X, onFace.Y, lv.Elevation);
                                    var fi = doc.Create.NewFamilyInstance(at, sym, lv, Autodesk.Revit.DB.Structure.StructuralType.NonStructural);
                                    double off = (w.z0 - lv.Elevation * Mm) / Mm;
                                    foreach (var bip in new[] { BuiltInParameter.INSTANCE_ELEVATION_PARAM, BuiltInParameter.INSTANCE_FREE_HOST_OFFSET_PARAM })
                                    { var prm = fi.get_Parameter(bip); if (prm != null && !prm.IsReadOnly) { prm.Set(off); break; } }
                                    double ang = Math.Atan2(tl.Y, tl.X);
                                    if (Math.Abs(ang) > 1e-9) ElementTransformUtils.RotateElement(doc, fi.Id, Line.CreateBound(at, at + XYZ.BasisZ), ang);
                                    fi.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set($"{tag}D{n}|box:{Math.Round(cu + ext.u0)},{Math.Round(cu + ext.u1)},{Math.Round(w.z0 + ext.z0)},{Math.Round(w.z0 + ext.z1)}");
                                    here++; made++;
                                }
                                catch (Exception ex) { failed++; miss.Add($"window {w.window}: {McpServer.Unwrap(ex).Message}"); }
                            }
                            log.Add(new { design = n, family = ff.name, placed = here, of = d.Windows.Count, guessed = ff.guessed.Length > 0 ? ff.guessed : null, problems = miss.Count > 0 ? miss.Take(5).ToList() : null });
                        }
                    });
                    return new
                    {
                        facade = c.fid, applied = true, placed = made, failed, designs = log, notes = notes.Count > 0 ? notes.Take(5).ToList() : null,
                        next = "facade_relief on this facade again (it leaves the surrounds out), then facade_correspondence and facade_depth_check. " +
                               "When a depth is known, record it with facade_decision (tool surround_family) and run again.",
                    };
                }
            };
        }
    }
}
