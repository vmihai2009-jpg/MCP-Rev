// 1.48.0: filled_region. Mark up a plan for a report or an assessor (BREEAM areas, fire zones, NIA checks): a filled region per room, or
// per loop of points, drawn in one view with a chosen boundary line style (made if missing: a Lines subcategory with colour, pattern,
// weight) and a region type with no fill (made if missing), so only the outline shows. View-specific, so nothing else in the model changes.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace BarrGazetas.RevitMcp
{
    internal static partial class SurveyTools
    {
        public static IEnumerable<RevitTool> ViewMarkup()
        {
            yield return new RevitTool
            {
                Name = "filled_region",
                Write = true,
                Description = "Draw filled regions in one view (default the active plan) to mark areas: one per room (room_ids, outlined on the room's finish boundary, holes kept) and/or one per loop of points (loops, model mm). " +
                              "The boundary uses line_style (a Lines subcategory; made if missing with color, line_pattern and line_weight), the fill uses region_type (made if missing with no fill pattern, so only the outline shows; transparent: true forces no fill on an existing one). " +
                              "label goes in Comments; replace: true first deletes this view's filled regions with that label. dry_run (default true) does it, reports, undoes. One undo step. Does not save.",
                InputSchema = Schema(
                    ("view_id", S("integer", "View to draw in (default the active view)"), false),
                    ("room_ids", Arr("integer", "Rooms to outline, one region each"), false),
                    ("loops", new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "number" } }, ["description"] = "Or loops of points, each [x1, y1, x2, y2, ...] model mm, closed automatically; one region each" }, false),
                    ("offset_mm", S("number", "Push room outlines inward by this much (negative = outward), so a dashed line does not sit on the wall line (default 0)"), false),
                    ("region_type", S("string", "Filled region type (default \"BG Outline Only\")"), false),
                    ("transparent", S("boolean", "Make region_type show no fill, even if it exists (default true)"), false),
                    ("line_style", S("string", "Boundary line style (default \"BG Red Dashed\")"), false),
                    ("color", Arr("integer", "Line colour [r, g, b] when the style is made (default [255, 0, 0])"), false),
                    ("line_pattern", S("string", "Line pattern name when the style is made (default \"Dash\")"), false),
                    ("line_weight", S("integer", "Projection line weight 1-16 when the style is made (default 5)"), false),
                    ("label", S("string", "Text for each region's Comments, e.g. \"BREEAM Hea 01\""), false),
                    ("replace", S("boolean", "Delete this view's filled regions whose Comments equal label first (default false)"), false),
                    ("dry_run", S("boolean", "Do it, report, undo (default true)"), false)),
                Run = (app, a) =>
                {
                    var doc = Writable(app);
                    var cmp = StringComparison.OrdinalIgnoreCase;
                    bool dry = Args.Bool(a, "dry_run") ?? true;
                    var view = Args.Long(a, "view_id") is long vid ? doc.GetElement(new ElementId(vid)) as View : app.ActiveUIDocument.ActiveView;
                    if (view == null) throw new ArgumentException("No such view.");
                    if (view is ViewSheet || view is View3D || view.ViewType == ViewType.Schedule) throw new ArgumentException($"\"{view.Name}\" cannot hold filled regions: give a plan, section, elevation or drafting view.");
                    var roomIds = Args.Numbers(a, "room_ids").Select(d => (long)d).ToList();
                    var loopArgs = (a?["loops"] as JsonArray)?.OfType<JsonArray>().Select(l => l.OfType<JsonValue>().Select(v => (double)v).ToList()).ToList() ?? new List<List<double>>();
                    if (roomIds.Count == 0 && loopArgs.Count == 0) throw new ArgumentException("Give room_ids or loops.");
                    double offset = (Args.Dbl(a, "offset_mm") ?? 0) / Mm;
                    string typeName = Args.Str(a, "region_type") ?? "BG Outline Only";
                    string styleName = Args.Str(a, "line_style") ?? "BG Red Dashed";
                    string patName = Args.Str(a, "line_pattern") ?? "Dash";
                    var rgb = Args.Numbers(a, "color"); if (rgb.Count != 3) rgb = new List<double> { 255, 0, 0 };
                    int weight = Math.Max(1, Math.Min(16, Args.Int(a, "line_weight", 5)));
                    string label = Args.Str(a, "label");
                    bool replace = Args.Bool(a, "replace") ?? false, transparent = Args.Bool(a, "transparent") ?? true;

                    // curves must lie in a plane parallel to the view: flatten onto the view's own plane
                    var n = view.ViewDirection; var o = view.Origin;
                    XYZ Flat(XYZ p) => p - n.Multiply((p - o).DotProduct(n));

                    var made = new JsonArray(); var skipped = new List<string>(); var notesOut = new List<string>();
                    string patternUsed = null; bool typeMade = false, styleMade = false; int removed = 0;
                    List<string> revit = null;
                    try
                    {
                        revit = BuildTools.Tx.Run(doc, "MCP: filled regions", () =>
                        {
                            if (replace && label != null)
                            {
                                var old = new FilteredElementCollector(doc, view.Id).OfClass(typeof(FilledRegion))
                                    .Where(e => string.Equals(e.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString(), label, cmp)).Select(e => e.Id).ToList();
                                if (old.Count > 0) { doc.Delete(old); removed = old.Count; }
                            }

                            // region type: no fill so only the boundary shows
                            var types = new FilteredElementCollector(doc).OfClass(typeof(FilledRegionType)).Cast<FilledRegionType>().ToList();
                            var frt = types.FirstOrDefault(t => t.Name.Equals(typeName, cmp));
                            if (frt == null)
                            {
                                if (types.Count == 0) throw new InvalidOperationException("The project has no filled region type to copy.");
                                frt = (FilledRegionType)types[0].Duplicate(typeName); typeMade = true;
                            }
                            if (typeMade || transparent)
                            {
                                frt.ForegroundPatternId = ElementId.InvalidElementId;
                                frt.BackgroundPatternId = ElementId.InvalidElementId;
                                frt.IsMasking = false;
                            }

                            // boundary line style: a Lines subcategory
                            var lines = doc.Settings.Categories.get_Item(BuiltInCategory.OST_Lines);
                            Category sub = lines.SubCategories.Cast<Category>().FirstOrDefault(c => c.Name.Equals(styleName, cmp));
                            if (sub == null)
                            {
                                sub = doc.Settings.Categories.NewSubcategory(lines, styleName); styleMade = true;
                                sub.LineColor = new Color((byte)rgb[0], (byte)rgb[1], (byte)rgb[2]);
                                sub.SetLineWeight(weight, GraphicsStyleType.Projection);
                                var pats = new FilteredElementCollector(doc).OfClass(typeof(LinePatternElement)).Cast<LinePatternElement>().ToList();
                                var pat = pats.FirstOrDefault(p => p.Name.Equals(patName, cmp))
                                          ?? pats.Where(p => p.Name.IndexOf(patName, cmp) >= 0 && p.Name.IndexOf("dot", cmp) < 0).OrderBy(p => p.Name.Length).FirstOrDefault();
                                if (pat != null) { sub.SetLinePatternId(pat.Id, GraphicsStyleType.Projection); patternUsed = pat.Name; }
                                else notesOut.Add($"No line pattern like \"{patName}\": the style is solid. Set its pattern in Object Styles > Lines.");
                            }
                            else notesOut.Add($"Line style \"{styleName}\" exists: used as it is (colour, pattern, weight unchanged).");
                            doc.Regenerate();
                            var gs = sub.GetGraphicsStyle(GraphicsStyleType.Projection);

                            void Make(IList<CurveLoop> loops, string what, double areaM2)
                            {
                                var fr = FilledRegion.Create(doc, frt.Id, view.Id, loops);
                                if (FilledRegion.IsValidLineStyleIdForFilledRegion(doc, gs.Id)) fr.SetLineStyleId(gs.Id);
                                if (label != null) fr.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(label);
                                // a region with no fill pattern still hides a room colour scheme drawn in the background: a 100% transparency override lets it show
                                if (transparent) try { view.SetElementOverrides(fr.Id, new OverrideGraphicSettings().SetSurfaceTransparency(100)); } catch (Exception ex) { notesOut.Add($"transparency override: {ex.Message}"); }
                                doc.Regenerate();
                                if (fr.get_Parameter(BuiltInParameter.HOST_AREA_COMPUTED)?.AsDouble() is double ft2 && ft2 > 0) areaM2 = ft2 * 0.09290304; // the region's own area (after any offset)
                                made.Add(new JsonObject { ["id"] = fr.Id.Value, ["what"] = what, ["loops"] = loops.Count, ["area_m2"] = Math.Round(areaM2, 2) });
                            }

                            var opts = new SpatialElementBoundaryOptions { SpatialElementBoundaryLocation = SpatialElementBoundaryLocation.Finish };
                            foreach (var rid in roomIds)
                            {
                                if (!(doc.GetElement(new ElementId(rid)) is Room room)) { skipped.Add($"{rid}: not a room"); continue; }
                                string what = $"room {room.Number} {room.Name}";
                                var segs = room.GetBoundarySegments(opts);
                                if (segs == null || segs.Count == 0) { skipped.Add($"{what}: not placed or not enclosed"); continue; }
                                try
                                {
                                    var loops = new List<CurveLoop>();
                                    foreach (var ring in segs)
                                    {
                                        var cl = new CurveLoop();
                                        foreach (var s in ring)
                                        {
                                            var c = s.GetCurve();
                                            var c2 = c is Line ? (Curve)Line.CreateBound(Flat(c.GetEndPoint(0)), Flat(c.GetEndPoint(1)))
                                                : c.CreateTransformed(Transform.CreateTranslation(Flat(c.GetEndPoint(0)) - c.GetEndPoint(0)));
                                            if (c2.Length > doc.Application.ShortCurveTolerance) cl.Append(c2);
                                        }
                                        loops.Add(cl);
                                    }
                                    if (Math.Abs(offset) > 1e-9)
                                    {
                                        // outer ring inward, holes outward. CreateViaOffset fails on rings with short jogs (Revit: "internal error"),
                                        // and the region itself can then fail too: try it in a sub-transaction, fall back to the room's own line.
                                        IList<CurveLoop> off = null;
                                        using (var st = new SubTransaction(doc))
                                        {
                                            st.Start();
                                            try
                                            {
                                                off = loops.Select(l => CurveLoop.CreateViaOffset(l, l.IsCounterclockwise(n) ? -offset : offset, n)).ToList();
                                                FilledRegion.Create(doc, frt.Id, view.Id, off);
                                            }
                                            catch { off = null; }
                                            st.RollBack();
                                        }
                                        if (off != null) loops = off.ToList();
                                        else notesOut.Add($"{what}: offset_mm could not be applied to its outline (short jogs); drawn on the room boundary.");
                                    }
                                    Make(loops, what, room.Area * 0.09290304);
                                }
                                catch (Exception ex) { skipped.Add($"{what}: {ex.Message}"); }
                            }
                            int k = 0;
                            foreach (var pts in loopArgs)
                            {
                                k++;
                                if (pts.Count < 6 || pts.Count % 2 != 0) { skipped.Add($"loop {k}: needs at least 3 points as x, y pairs"); continue; }
                                try
                                {
                                    var p = Enumerable.Range(0, pts.Count / 2).Select(i => Flat(new XYZ(pts[2 * i] / Mm, pts[2 * i + 1] / Mm, o.Z))).ToList();
                                    var cl = new CurveLoop();
                                    for (int i = 0; i < p.Count; i++) cl.Append(Line.CreateBound(p[i], p[(i + 1) % p.Count]));
                                    double area = 0; for (int i = 0; i < p.Count; i++) { var q = p[(i + 1) % p.Count]; area += p[i].X * q.Y - q.X * p[i].Y; }
                                    Make(new List<CurveLoop> { cl }, $"loop {k}", Math.Abs(area) / 2 * 0.09290304);
                                }
                                catch (Exception ex) { skipped.Add($"loop {k}: {ex.Message}"); }
                            }
                            if (dry) throw new DryRunDone();
                        });
                    }
                    catch (DryRunDone) { }

                    return new
                    {
                        dry_run = dry, view = view.Name, view_id = view.Id.Value,
                        regions = made, count = made.Count,
                        total_area_m2 = Math.Round(made.Sum(m => (double)m["area_m2"]), 2),
                        region_type = new { name = typeName, made = typeMade },
                        line_style = new { name = styleName, made = styleMade, pattern = patternUsed },
                        removed_old = removed,
                        skipped = skipped.Take(30).ToList(), notes = notesOut, revit,
                        undo = dry ? "Nothing changed (dry run)." : "One undo step in Revit. Not saved.",
                    };
                }
            };
        }
    }
}
