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
        // A room ring as one closed loop on the view plane. Room boundaries carry segments shorter than Revit's short-curve tolerance;
        // dropping them leaves gaps, so each kept curve starts where the last one ended (lines rebuilt, arcs bridged), and the loop is closed on its first point.
        private static CurveLoop RingLoop(List<Curve> ring, Func<XYZ, XYZ> flat, double tol)
        {
            var outCurves = new List<Curve>();
            XYZ first = null, last = null;
            foreach (var c in ring)
            {
                XYZ a = flat(c.GetEndPoint(0)), b = flat(c.GetEndPoint(1));
                if (first == null) first = a;
                var from = last ?? a;
                if (c is Line)
                {
                    if (from.DistanceTo(b) <= tol) continue;
                    outCurves.Add(Line.CreateBound(from, b)); last = b;
                }
                else
                {
                    var arc = c.CreateTransformed(Transform.CreateTranslation(a - c.GetEndPoint(0)));
                    if (arc.Length <= tol) continue;
                    if (from.DistanceTo(a) > tol) outCurves.Add(Line.CreateBound(from, a));
                    else if (from.DistanceTo(a) > 1e-9 && outCurves.Count > 0 && outCurves[outCurves.Count - 1] is Line pl)
                        outCurves[outCurves.Count - 1] = Line.CreateBound(pl.GetEndPoint(0), a);
                    outCurves.Add(arc); last = arc.GetEndPoint(1);
                }
            }
            if (outCurves.Count < 2 || first == null) return null;
            // close: the last curve must end on the first curve's start
            var start = outCurves[0].GetEndPoint(0);
            var end = outCurves[outCurves.Count - 1].GetEndPoint(1);
            if (end.DistanceTo(start) > 1e-9)
            {
                if (end.DistanceTo(start) > tol) outCurves.Add(Line.CreateBound(end, start));
                else if (outCurves[outCurves.Count - 1] is Line ll) outCurves[outCurves.Count - 1] = Line.CreateBound(ll.GetEndPoint(0), start);
                else if (outCurves[0] is Line fl) outCurves[0] = Line.CreateBound(end, fl.GetEndPoint(1));
            }
            try { return CurveLoop.Create(outCurves); } catch { return null; }
        }

        // Last resort for a ring Revit refuses (tiny or doubled-back pieces): a clean polygon. Curves tessellated, points within
        // merge_ft of the last kept one dropped, spikes (a point where the outline turns straight back) and straight-through points removed.
        private static CurveLoop PolyLoop(IEnumerable<Curve> ring, Func<XYZ, XYZ> flat, double mergeFt)
        {
            var pts = new List<XYZ>();
            foreach (var c in ring)
                foreach (var p in c.Tessellate())
                {
                    var q = flat(p);
                    if (pts.Count == 0 || pts[pts.Count - 1].DistanceTo(q) > mergeFt) pts.Add(q);
                }
            if (pts.Count > 1 && pts[0].DistanceTo(pts[pts.Count - 1]) <= mergeFt) pts.RemoveAt(pts.Count - 1);
            bool changed = true;
            while (changed && pts.Count > 3)
            {
                changed = false;
                for (int i = 0; i < pts.Count && pts.Count > 3; i++)
                {
                    XYZ a = pts[(i - 1 + pts.Count) % pts.Count], b = pts[i], c = pts[(i + 1) % pts.Count];
                    var u = b - a; var v = c - b;
                    if (u.GetLength() <= mergeFt || v.GetLength() <= mergeFt) { pts.RemoveAt(i); changed = true; break; }
                    double cross = u.Normalize().CrossProduct(v.Normalize()).GetLength();
                    if (cross < 1e-4) { pts.RemoveAt(i); changed = true; break; } // straight on, or straight back (a spike)
                }
            }
            if (pts.Count < 3) return null;
            try { return CurveLoop.Create(Enumerable.Range(0, pts.Count).Select(i => (Curve)Line.CreateBound(pts[i], pts[(i + 1) % pts.Count])).ToList()); }
            catch { return null; }
        }

        // A room's outline as loops a filled region accepts, on the view's plane (null: not placed / not enclosed). Tries, in order:
        // the finish boundary (straight rings polygon-cleaned, others gap-closed), every ring polygon-cleaned, and a mid-height cut of the
        // room volume; holes Revit refuses are dropped and reported. Throws when nothing works.
        internal static List<CurveLoop> RoomOutline(Document doc, Room room, ElementId typeId, View view, Func<XYZ, XYZ> Flat, List<string> notesOut, string what)
        {
            var segs = room.GetBoundarySegments(new SpatialElementBoundaryOptions { SpatialElementBoundaryLocation = SpatialElementBoundaryLocation.Finish });
            if (segs == null || segs.Count == 0) return null;
            var loops = new List<CurveLoop>();
            foreach (var ring in segs)
            {
                // straight-sided rings go through the polygon cleaner: room separation lines leave zero-width spikes that draw as stray dashes
                var curves = ring.Select(s => s.GetCurve()).ToList();
                var cl = curves.All(c => c is Line) ? PolyLoop(curves, Flat, 5 / Mm) : RingLoop(curves, Flat, doc.Application.ShortCurveTolerance);
                if (cl != null) loops.Add(cl);
            }
            // a hole touching the outer ring (or another hole) makes Revit refuse the whole set: keep the outer ring and only the holes it accepts
            loops = AcceptedLoops(doc, typeId, view.Id, loops, out int dropped);
            if (loops.Count == 0)
            {
                // tiny or doubled-back segments: the same rings as clean polygons (points within 5 mm merged, spikes removed)
                var polys = segs.Select(r => PolyLoop(r.Select(s => s.GetCurve()), Flat, 5 / Mm)).Where(l => l != null).ToList();
                loops = AcceptedLoops(doc, typeId, view.Id, polys, out dropped);
                if (loops.Count > 0) notesOut?.Add($"{what}: outline cleaned to a polygon (its boundary has tiny or doubled-back segments).");
            }
            if (loops.Count == 0)
            {
                // boundary segments that double back on themselves never make a valid loop, and the bottom face of the volume can be stepped:
                // cut the room volume at mid-height and take the cut face, as element_geometry does
                var fromSolid = new List<CurveLoop>();
                foreach (var sol in (room.get_Geometry(new Options()) ?? Enumerable.Empty<GeometryObject>()).OfType<Solid>().Where(s => s.Volume > 1e-6))
                {
                    var bb = sol.GetBoundingBox();
                    var mid = bb.Transform.OfPoint((bb.Min + bb.Max) / 2);
                    Solid part;
                    try { part = BooleanOperationsUtils.CutWithHalfSpace(sol, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, mid)); } catch { continue; }
                    if (part == null) continue;
                    foreach (var pf in part.Faces.OfType<PlanarFace>().Where(f => f.FaceNormal.DotProduct(XYZ.BasisZ) < -0.999 && Math.Abs(f.Origin.Z - mid.Z) < 1e-4))
                        foreach (var l in pf.GetEdgesAsCurveLoops())
                            if (((l.Any(c => !(c is Line)) ? RingLoop(l.ToList(), Flat, doc.Application.ShortCurveTolerance) : null) ?? PolyLoop(l, Flat, 5 / Mm)) is CurveLoop pl) fromSolid.Add(pl);
                }
                loops = AcceptedLoops(doc, typeId, view.Id, fromSolid, out dropped);
                if (loops.Count > 0) notesOut?.Add($"{what}: outline taken from a cut through the room's volume (its boundary segments double back).");
            }
            if (loops.Count == 0) throw new InvalidOperationException("its boundary does not form a closed loop Revit accepts (" + _lastLoopError + ")");
            if (dropped > 0) notesOut?.Add($"{what}: {dropped} inner loop(s) (columns, shafts) touched the outline and were left out.");
            return loops;
        }

        // A straight-sided loop with its rectangular jogs removed: a run a->b, b->c, c->d where a->b and c->d are equal, opposite and
        // short (<= depth) and b->c is short (<= width) becomes a->d. Repeats until none is left. Null if the loop has arcs or ends up degenerate.
        internal static CurveLoop Unjog(CurveLoop loop, double depth, double width, out int count) => Unjog(loop, depth, width, 350 / Mm, out count);
        internal static CurveLoop Unjog(CurveLoop loop, double depth, double width, double slotWidth, out int count)
        {
            count = 0;
            if (loop.Any(c => !(c is Line))) return null;
            var p = loop.Select(c => c.GetEndPoint(0)).ToList();
            // b is "straight through" when it sits within 5 mm of the line a-c and between them: room boundaries carry 1-3 mm kinks
            // (Mount Row 2F C/3 column face 13664 -> 13665) that an angle test misses, and a kinked side hides the step round a column
            bool Through(XYZ a, XYZ b, XYZ c)
            {
                var ac = c - a; double l = ac.GetLength();
                if ((b - a).GetLength() < 1e-6 || (c - b).GetLength() < 1e-6) return true;
                if (l < 1e-6) return false;
                double t = (b - a).DotProduct(ac) / (l * l);
                return t > 0 && t < 1 && ac.CrossProduct(b - a).GetLength() / l < 5 / Mm;
            }
            bool changed = true;
            while (changed && p.Count > 4)
            {
                changed = false;
                // first drop points that are straight through (an extra point midway along an edge hid the jog's shape)
                for (int i = p.Count - 1; i >= 0 && p.Count > 3; i--)
                {
                    if (Through(p[(i - 1 + p.Count) % p.Count], p[i], p[(i + 1) % p.Count])) p.RemoveAt(i);
                }
                for (int i = 0; i < p.Count && p.Count > 4; i++)
                {
                    XYZ a = p[i], b = p[(i + 1) % p.Count], c = p[(i + 2) % p.Count], d = p[(i + 3) % p.Count];
                    XYZ ab = b - a, bc = c - b, cd = d - c;
                    double lab = ab.GetLength(), lbc = bc.GetLength(), lcd = cd.GetLength();
                    if (lab < 1e-6 || lbc < 1e-6 || lcd < 1e-6) continue;
                    {
                        // a column in a room corner: a -> b, a short step b -> c, a short step c -> d, then on along d -> e, with a->b and
                        // c->d the same way and b->c and d->e the same way (a staircase of one step) -> the corner itself, b + cd
                        XYZ e = p[(i + 4) % p.Count], de = e - d;
                        if (p.Count > 5 && lbc <= depth && lcd <= depth && de.GetLength() > 1e-6
                            && ab.Normalize().DotProduct(cd.Normalize()) > 0.99 && bc.Normalize().DotProduct(de.Normalize()) > 0.99
                            && Math.Abs(ab.Normalize().DotProduct(bc.Normalize())) < 0.02)
                        {
                            int jb = (i + 1) % p.Count, jc = (i + 2) % p.Count, jd = (i + 3) % p.Count;
                            p[jb] = b + cd;
                            foreach (var k in new[] { jc, jd }.OrderByDescending(k => k)) p.RemoveAt(k);
                            count++; changed = true; break;
                        }
                    }
                    // a narrow slot round a wall stub poking into the room (Mount Row 5F, ~250 mm wide, up to 2 m deep) goes whatever its depth
                    // (also when one side of it carries on as the room's edge: then it is a corner step with a deep short side)
                    bool slot = lbc <= slotWidth && Math.Min(lab, lcd) <= 4000 / Mm;
                    if (!slot && (Math.Min(lab, lcd) > depth || lbc > width)) continue;
                    if (ab.Normalize().DotProduct(cd.Normalize()) > -0.99) continue;            // back the other way
                    if (Math.Abs(ab.Normalize().DotProduct(bc.Normalize())) > 0.02) continue;   // square
                    int ib = (i + 1) % p.Count, ic = (i + 2) % p.Count;
                    if (Math.Abs(lab - lcd) <= 25 / Mm)
                    {
                        if (lab > depth && !slot) continue;
                        // a jog (in, across, straight back out): a -> d directly
                        foreach (var k in new[] { ib, ic }.OrderByDescending(k => k)) p.RemoveAt(k);
                    }
                    else if (lab < lcd)
                    {
                        // a column on a corner: a short step up, across, then down a longer side -> across at a's line, then down
                        p[ib] = a + bc; p.RemoveAt(ic > ib ? ic : ic);
                    }
                    else
                    {
                        // the mirror: a longer side, across, a short step back -> down to d's line, then across
                        p[ic] = d - bc; p.RemoveAt(ib);
                    }
                    count++; changed = true; break;
                }
                // drop points that are now straight through
                for (int i = p.Count - 1; i >= 0 && p.Count > 3; i--)
                {
                    if (Through(p[(i - 1 + p.Count) % p.Count], p[i], p[(i + 1) % p.Count])) p.RemoveAt(i);
                }
            }
            if (count == 0 || p.Count < 3) { count = 0; return null; }
            try { return CurveLoop.Create(Enumerable.Range(0, p.Count).Select(i => (Curve)Line.CreateBound(p[i], p[(i + 1) % p.Count])).ToList()); }
            catch { count = 0; return null; }
        }

        // Keep the first (outer) loop and every other loop Revit still accepts beside it, trying in a rolled-back sub-transaction.
        [ThreadStatic] private static string _lastLoopError;
        private static List<CurveLoop> AcceptedLoops(Document doc, ElementId typeId, ElementId viewId, List<CurveLoop> loops, out int dropped)
        {
            dropped = 0;
            bool Ok(List<CurveLoop> set)
            {
                using (var st = new SubTransaction(doc))
                {
                    st.Start();
                    try { FilledRegion.Create(doc, typeId, viewId, set); return true; }
                    catch (Exception ex) { _lastLoopError = ex.GetType().Name + ": " + ex.Message; return false; }
                    finally { st.RollBack(); }
                }
            }
            if (loops.Count == 0 || Ok(loops)) return loops;
            // the outer ring is the longest
            var ordered = loops.OrderByDescending(l => l.GetExactLength()).ToList();
            var keep = new List<CurveLoop> { ordered[0] };
            if (!Ok(keep)) { dropped = loops.Count; return new List<CurveLoop>(); }
            foreach (var l in ordered.Skip(1))
            {
                var trial = keep.Concat(new[] { l }).ToList();
                if (Ok(trial)) keep = trial; else dropped++;
            }
            return keep;
        }

        public static IEnumerable<RevitTool> ViewMarkup()
        {
            // 1.58.15: tag_openings. Mihai on the Hea01 plans: "you didn't tag these" (the rear GEALAN sliding doors that make the rear
            // facade pass had no tag while the Mount Row windows did). Tags every window / door / curtain panel in a view that has no tag
            // yet, with the tag type the view already uses most for that category (so it reads like the rest of the drawing), placed
            // outside the opening on its facing side. glazed_only skips solid doors. Only view annotation is added.
            yield return new RevitTool
            {
                Name = "tag_openings",
                Write = true,
                Description = "Tag the windows / doors / curtain panels in plan views that have no tag yet. Tag type per category = the one the view already uses most (or tag_types {category: \"Family: Type\"}). " +
                              "Placed offset_mm (default 600) outside the opening along its facing, horizontal, no leader. glazed_only (default true) skips doors without glass. element_ids limits it. Reports each tag with the element's Location/Mark. dry_run (default true). One undo step. Does not save.",
                InputSchema = Schema(
                    ("view_ids", Arr("integer", "Plan views to tag"), true),
                    ("categories", Arr("string", "Windows, Doors, Curtain Panels (default Windows, Doors)"), false),
                    ("element_ids", Arr("integer", "Only these elements"), false),
                    ("tag_types", Obj("{ category: \"Family: Type\" } to force a tag type"), false),
                    ("offset_mm", S("number", "Distance outside the opening (default 600)"), false),
                    ("load_families", Arr("string", "Tag family files (.rfa) to load first, e.g. the BG curtain panel tag"), false),
                    ("glazed_only", S("boolean", "Skip doors with no glass (default true)"), false),
                    ("dry_run", S("boolean", "Do it, report, undo (default true)"), false)),
                Run = (app, a) =>
                {
                    var doc = Writable(app);
                    bool dry = Args.Bool(a, "dry_run") ?? true, glazedOnly = Args.Bool(a, "glazed_only") ?? true;
                    double off = (Args.Dbl(a, "offset_mm") ?? 600) / Mm;
                    var only = new HashSet<long>(Args.Numbers(a, "element_ids").Select(d => (long)d));
                    var catNames = (a?["categories"] as JsonArray)?.Select(x => x?.ToString()).Where(x => x != null).ToList() ?? new List<string> { "Windows", "Doors" };
                    var cats = catNames.Select(n => n.Replace(" ", "").ToLowerInvariant() switch
                    {
                        "windows" => BuiltInCategory.OST_Windows, "doors" => BuiltInCategory.OST_Doors, "curtainpanels" => BuiltInCategory.OST_CurtainWallPanels,
                        _ => throw new ArgumentException($"Unknown category \"{n}\": Windows, Doors or Curtain Panels.")
                    }).ToList();
                    var tagCat = new Dictionary<BuiltInCategory, BuiltInCategory> { [BuiltInCategory.OST_Windows] = BuiltInCategory.OST_WindowTags, [BuiltInCategory.OST_Doors] = BuiltInCategory.OST_DoorTags, [BuiltInCategory.OST_CurtainWallPanels] = BuiltInCategory.OST_CurtainWallPanelTags };
                    var forced = (a?["tag_types"] as JsonObject)?.ToDictionary(kv => kv.Key.Replace(" ", "").ToLowerInvariant(), kv => kv.Value?.ToString()) ?? new Dictionary<string, string>();
                    var rows = new JsonArray(); var fails = new List<string>(); int made = 0;
                    List<string> revit = null;
                    try
                    {
                        revit = BuildTools.Tx.Run(doc, "MCP: tag openings", () =>
                        {
                            // a tag family the model lacks (Mount Row had no curtain panel tag): load it from a file first
                            foreach (var path in Args.Strings(a, "load_families"))
                            {
                                if (!System.IO.File.Exists(path)) { fails.Add($"{path}: no such file"); continue; }
                                if (!doc.LoadFamily(path, new Overwrite(), out Family fam)) fails.Add($"{System.IO.Path.GetFileName(path)}: already loaded or refused (kept the model's copy)");
                                else rows.Add(new JsonObject { ["loaded_family"] = fam.Name, ["types"] = new JsonArray(fam.GetFamilySymbolIds().Select(i => (JsonNode)doc.GetElement(i).Name).ToArray()) });
                            }
                            foreach (var vid in Args.Numbers(a, "view_ids").Select(d => new ElementId((long)d)))
                            {
                                if (!(doc.GetElement(vid) is ViewPlan view)) { fails.Add($"{vid.Value}: not a plan view"); continue; }
                                var tags = new FilteredElementCollector(doc, view.Id).OfClass(typeof(IndependentTag)).Cast<IndependentTag>().ToList();
                                var tagged = new HashSet<long>(tags.SelectMany(t => t.GetTaggedLocalElementIds()).Select(i => i.Value));
                                foreach (var cat in cats)
                                {
                                    // the tag type: forced, else the one this view uses most for the category
                                    ElementId typeId = null;
                                    string key = cat == BuiltInCategory.OST_Windows ? "windows" : cat == BuiltInCategory.OST_Doors ? "doors" : "curtainpanels";
                                    var typesOfCat = new FilteredElementCollector(doc).OfCategory(tagCat[cat]).WhereElementIsElementType().Cast<FamilySymbol>().ToList();
                                    if (forced.TryGetValue(key, out var fname) && fname != null)
                                        typeId = typesOfCat.FirstOrDefault(t => $"{t.FamilyName}: {t.Name}".Equals(fname, StringComparison.OrdinalIgnoreCase) || t.Name.Equals(fname, StringComparison.OrdinalIgnoreCase))?.Id;
                                    typeId ??= tags.Where(t => t.Category?.Id.Value == (long)tagCat[cat]).GroupBy(t => t.GetTypeId()).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key;
                                    typeId ??= typesOfCat.FirstOrDefault()?.Id;
                                    if (typeId == null) { fails.Add($"{view.Name}: no {tagCat[cat]} type loaded"); continue; }
                                    var tsym = doc.GetElement(typeId) as FamilySymbol;
                                    foreach (var e in new FilteredElementCollector(doc, view.Id).OfCategory(cat).WhereElementIsNotElementType().OfType<FamilyInstance>().ToList())
                                    {
                                        if (only.Count > 0 && !only.Contains(e.Id.Value)) continue;
                                        if (tagged.Contains(e.Id.Value)) continue;
                                        string all = $"{e.Symbol?.FamilyName} {e.Name}";
                                        if (Rooflight.IsMatch(all)) continue; // rooflights give no view out and are not on the facade
                                        if (glazedOnly && cat == BuiltInCategory.OST_Doors && !System.Text.RegularExpressions.Regex.IsMatch(all, "glass|glaz|vision|slid", System.Text.RegularExpressions.RegexOptions.IgnoreCase) && GlassBoxes(doc, e).Count == 0) continue;
                                        XYZ at = (e.Location as LocationPoint)?.Point;
                                        if (at == null && e.get_BoundingBox(view) is BoundingBoxXYZ bb) at = (bb.Min + bb.Max) / 2;
                                        if (at == null) continue;
                                        var face = e.FacingOrientation; if (face == null || face.IsZeroLength()) face = XYZ.BasisY;
                                        // put the tag outside: of the two sides, the one with no room (or the facing side)
                                        var p1 = at + new XYZ(face.X, face.Y, 0).Normalize() * off; var p2 = at - new XYZ(face.X, face.Y, 0).Normalize() * off;
                                        var probe = new XYZ(0, 0, view.GenLevel?.Elevation + 1000 / Mm ?? at.Z);
                                        bool r1 = doc.GetRoomAtPoint(new XYZ(p1.X, p1.Y, probe.Z)) != null, r2 = doc.GetRoomAtPoint(new XYZ(p2.X, p2.Y, probe.Z)) != null;
                                        var pt = (!r1 || r2) ? p1 : p2; if (r1 && !r2) pt = p2;
                                        try
                                        {
                                            var tag = IndependentTag.Create(doc, typeId, view.Id, new Autodesk.Revit.DB.Reference(e), false, TagOrientation.Horizontal, new XYZ(pt.X, pt.Y, at.Z));
                                            made++; tagged.Add(e.Id.Value);
                                            rows.Add(new JsonObject
                                            {
                                                ["view"] = view.Name, ["element_id"] = e.Id.Value, ["what"] = all.Trim(), ["tag_id"] = tag.Id.Value, ["tag_type"] = $"{tsym?.FamilyName}: {tsym?.Name}",
                                                ["location"] = e.LookupParameter("Location")?.AsString() ?? "", ["mark"] = e.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.AsString() ?? "",
                                                ["tag_text"] = tag.TagText,
                                            });
                                        }
                                        catch (Exception ex) { fails.Add($"{view.Name} {e.Id.Value}: {ex.Message}"); }
                                    }
                                }
                            }
                            if (dry) throw new DryRunDone();
                        });
                    }
                    catch (DryRunDone) { }
                    return new { dry_run = dry, tagged = made, tags = rows, failed = fails.Take(30).ToList(), revit, undo = dry ? "Nothing changed (dry run)." : "One undo step in Revit. Not saved." };
                }
            };

            // 1.49.0: sheet_duplicate. A working set of sheets from an issued series (e.g. the proposed GAs into a sketch series for an
            // assessor's mark-up): each sheet duplicated with its views AND detailing, the views always independent (never dependent),
            // then renamed and given the sketch series' parameters, so the issued series is never touched.
            yield return new RevitTool
            {
                Name = "sheet_duplicate",
                Write = true,
                Description = "Duplicate sheets with their views and detailing (views are always independent copies, never dependent; legends and schedules are placed again, not copied), then rename each: " +
                              "sheets = [{ from: \"02199\", number?: \"...\", name?: \"...\", view_name?: \"...\" }] (view_name names the duplicated view, \" (2)\"... for further views on the sheet). sheet_parameters are set on every new sheet (e.g. {\"View Type\": \"xx Sketch\"}). " +
                              "dry_run (default true) does it, reports, undoes. One undo step. Does not save.",
                InputSchema = Schema(
                    ("sheets", new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "object" }, ["description"] = "[{ from: sheet number, number?, name?, view_name? }]" }, true),
                    ("sheet_parameters", Obj("Parameters to set on every new sheet, name: value"), false),
                    ("dry_run", S("boolean", "Do it, report, undo (default true)"), false)),
                Run = (app, a) =>
                {
                    var doc = Writable(app);
                    var cmp = StringComparison.OrdinalIgnoreCase;
                    bool dry = Args.Bool(a, "dry_run") ?? true;
                    var asks = (a?["sheets"] as JsonArray)?.OfType<JsonObject>().ToList() ?? new List<JsonObject>();
                    if (asks.Count == 0) throw new ArgumentException("Give sheets: [{ from: \"<sheet number>\", ... }].");
                    var sets = (a?["sheet_parameters"] as JsonObject)?.Select(kv => (name: kv.Key, value: kv.Value?.ToString() ?? "")).ToList() ?? new List<(string, string)>();
                    var all = new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>().Where(s => !s.IsPlaceholder).ToList();
                    var rows = new JsonArray(); var fails = new List<string>();
                    List<string> revit = null;
                    try
                    {
                        revit = BuildTools.Tx.Run(doc, "MCP: duplicate sheets", () =>
                        {
                            foreach (var ask in asks)
                            {
                                string from = Args.Str(ask, "from");
                                var src = all.FirstOrDefault(s => s.SheetNumber.Equals(from ?? "", cmp));
                                if (src == null) { fails.Add($"{from}: no such sheet"); continue; }
                                // empty: true = the title block and sheet only (a key or summary sheet)
                                var option = Args.Bool(ask, "empty") == true ? SheetDuplicateOption.DuplicateEmptySheet : SheetDuplicateOption.DuplicateSheetWithViewsAndDetailing;
                                if (!src.CanBeDuplicated(option)) { fails.Add($"{from}: Revit cannot duplicate it that way ({option})"); continue; }
                                var srcViews = new HashSet<ElementId>(src.GetAllPlacedViews());
                                var sheet = (ViewSheet)doc.GetElement(src.Duplicate(option));
                                if (Args.Str(ask, "number") is string num) sheet.SheetNumber = num;
                                if (Args.Str(ask, "name") is string nm) sheet.Name = nm;
                                foreach (var (name, value) in sets)
                                {
                                    var p = sheet.LookupParameter(name);
                                    if (p == null || p.IsReadOnly) { fails.Add($"{sheet.SheetNumber}: parameter \"{name}\" missing or read-only"); continue; }
                                    if (!(p.StorageType == StorageType.String ? p.Set(value) : p.SetValueString(value))) fails.Add($"{sheet.SheetNumber}: \"{name}\" refused \"{value}\"");
                                }
                                var views = new JsonArray(); int k = 0;
                                string vname = Args.Str(ask, "view_name");
                                foreach (var vid in sheet.GetAllPlacedViews().OrderBy(i => i.Value))
                                {
                                    var v = (View)doc.GetElement(vid);
                                    bool copied = !srcViews.Contains(vid);
                                    bool dependent = v.GetPrimaryViewId() != ElementId.InvalidElementId;
                                    if (dependent) fails.Add($"{sheet.SheetNumber}: view \"{v.Name}\" is dependent");
                                    if (copied && vname != null && v.ViewType != ViewType.Legend && v.ViewType != ViewType.Schedule)
                                    {
                                        string want = k++ == 0 ? vname : $"{vname} ({k})";
                                        try { v.Name = want; } catch (Exception ex) { fails.Add($"{sheet.SheetNumber}: view name \"{want}\": {ex.Message}"); }
                                    }
                                    views.Add(new JsonObject { ["id"] = vid.Value, ["name"] = v.Name, ["type"] = v.ViewType.ToString(), ["copied"] = copied, ["dependent"] = dependent });
                                }
                                rows.Add(new JsonObject { ["from"] = src.SheetNumber, ["sheet_id"] = sheet.Id.Value, ["number"] = sheet.SheetNumber, ["name"] = sheet.Name, ["views"] = views });
                            }
                            if (dry) throw new DryRunDone();
                        });
                    }
                    catch (DryRunDone) { }
                    return new { dry_run = dry, sheets = rows, count = rows.Count, failed = fails.Take(30).ToList(), revit, undo = dry ? "Nothing changed (dry run)." : "One undo step in Revit. Not saved." };
                }
            };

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
                    ("loops", new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "number" } }, ["description"] = "Or loops of points, each [x1, y1, x2, y2, ...] model mm, closed automatically; one region each (with xyz: [x1, y1, z1, ...], for elevations and sections)" }, false),
                    ("see_through_pct", S("integer", "1.71.5: keep the fill but show it this % see-through (per-element view override, the region type is not changed), e.g. 50 so the drawing reads under a coloured mark-up"), false),
                    ("xyz", S("boolean", "1.71.3: loops are model x, y, z triples, projected onto the view along its direction: use it to draw on an elevation or section (e.g. window openings from element_geometry); default false (x, y pairs on a plan)"), false),
                    ("offset_mm", S("number", "Push room outlines inward by this much (negative = outward), so a dashed line does not sit on the wall line (default 0)"), false),
                    ("region_type", S("string", "Filled region type (default \"BG Outline Only\")"), false),
                    ("transparent", S("boolean", "Make region_type show no fill, even if it exists (default true)"), false),
                    ("material", S("string", "Copy this material's cut patterns and colours into region_type (made or updated), masking on, transparent off: a detail patch that reads as that material (e.g. \"Brick Orange\", \"BGA_Rigid_Insulation\")"), false),
                    ("line_style", S("string", "Boundary line style (default \"BG Red Dashed\")"), false),
                    ("color", Arr("integer", "Line colour [r, g, b] when the style is made (default [255, 0, 0])"), false),
                    ("line_pattern", S("string", "Line pattern name when the style is made (default \"Dash\")"), false),
                    ("line_weight", S("integer", "Projection line weight 1-16 when the style is made (default 5)"), false),
                    ("label", S("string", "Text for each region's Comments, e.g. \"BREEAM Hea 01\""), false),
                    ("min_hole_m2", S("number", "Holes in a room smaller than this (columns, boxings) are not traced (default 1.5; 0 keeps all)"), false),
                    ("jog_depth_mm", S("number", "Straighten rectangular jogs (in and straight back out) up to this deep... (default 600; 0 keeps them)"), false),
                    ("jog_width_mm", S("number", "...and this wide, e.g. round columns along a core wall (default 1200)"), false),
                    ("show_points", S("boolean", "Report each region's outer outline corners in mm, to check its shape (default false)"), false),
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
                    string matName = Args.Str(a, "material");
                    bool replace = Args.Bool(a, "replace") ?? false, transparent = matName == null && (Args.Bool(a, "transparent") ?? true);
                    double minHole = Args.Dbl(a, "min_hole_m2") ?? 1.5;
                    double jogDepth = (Args.Dbl(a, "jog_depth_mm") ?? 600) / Mm, jogWidth = (Args.Dbl(a, "jog_width_mm") ?? 1200) / Mm;
                    bool showPoints = Args.Bool(a, "show_points") ?? false;
                    bool xyz = Args.Bool(a, "xyz") ?? false;
                    int? seeThrough = Args.Long(a, "see_through_pct") is long stp ? (int?)Math.Max(0, Math.Min(100, (int)stp)) : null;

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
                            if (matName != null)
                            {
                                // a detail patch that reads as the material it stands for: the material's own cut patterns and colours
                                var mat = new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>().FirstOrDefault(m => m.Name.Equals(matName, cmp))
                                          ?? throw new ArgumentException($"No material \"{matName}\".");
                                frt.ForegroundPatternId = mat.CutForegroundPatternId; frt.ForegroundPatternColor = mat.CutForegroundPatternColor;
                                frt.BackgroundPatternId = mat.CutBackgroundPatternId; frt.BackgroundPatternColor = mat.CutBackgroundPatternColor;
                                frt.IsMasking = true;
                                notesOut.Add($"\"{frt.Name}\" set from material \"{mat.Name}\" cut patterns, masking.");
                            }
                            else if (typeMade || transparent)
                            {
                                frt.ForegroundPatternId = ElementId.InvalidElementId;
                                frt.BackgroundPatternId = ElementId.InvalidElementId;
                                frt.IsMasking = false;
                            }

                            // boundary line style: a Lines subcategory
                            var lines = doc.Settings.Categories.get_Item(BuiltInCategory.OST_Lines);
                            Category sub = lines.SubCategories.Cast<Category>().FirstOrDefault(c => c.Name.Equals(styleName, cmp));
                            // built-in styles such as <Invisible lines> are not Lines subcategories by name: look among the styles a filled region accepts
                            GraphicsStyle builtIn = sub != null ? null : FilledRegion.GetValidLineStyleIdsForFilledRegion(doc)
                                .Select(id => doc.GetElement(id) as GraphicsStyle).FirstOrDefault(g => g != null && g.Name.Equals(styleName, cmp));
                            if (builtIn != null) sub = builtIn.GraphicsStyleCategory;
                            else if (sub == null && styleName.IndexOfAny("\\:{}[]|;<>?`~".ToCharArray()) >= 0)
                                throw new ArgumentException($"No line style \"{styleName}\", and a new one cannot have that name. Valid: " +
                                    string.Join(", ", FilledRegion.GetValidLineStyleIdsForFilledRegion(doc).Select(id => doc.GetElement(id)?.Name).Where(x => x != null).Take(40)));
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
                            var gs = builtIn ?? sub.GetGraphicsStyle(GraphicsStyleType.Projection);

                            void Make(IList<CurveLoop> loops, string what, double areaM2)
                            {
                                var fr = FilledRegion.Create(doc, frt.Id, view.Id, loops);
                                if (FilledRegion.IsValidLineStyleIdForFilledRegion(doc, gs.Id)) fr.SetLineStyleId(gs.Id);
                                if (label != null) fr.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(label);
                                // a region with no fill pattern still hides a room colour scheme drawn in the background: a 100% transparency override lets it show
                                if (transparent || seeThrough != null) try { view.SetElementOverrides(fr.Id, new OverrideGraphicSettings().SetSurfaceTransparency(seeThrough ?? 100)); } catch (Exception ex) { notesOut.Add($"transparency override: {ex.Message}"); }
                                doc.Regenerate();
                                if (fr.get_Parameter(BuiltInParameter.HOST_AREA_COMPUTED)?.AsDouble() is double ft2 && ft2 > 0) areaM2 = ft2 * 0.09290304; // the region's own area (after any offset)
                                var row = new JsonObject { ["id"] = fr.Id.Value, ["what"] = what, ["loops"] = loops.Count, ["area_m2"] = Math.Round(areaM2, 2) };
                                if (showPoints)
                                {
                                    var pa = new JsonArray();
                                    foreach (var c in loops[0]) { var q = c.GetEndPoint(0); pa.Add(view is ViewPlan ? new JsonArray(Math.Round(q.X * Mm), Math.Round(q.Y * Mm)) : new JsonArray(Math.Round(q.X * Mm), Math.Round(q.Y * Mm), Math.Round(q.Z * Mm))); }
                                    row["outer_points_mm"] = pa;
                                }
                                made.Add(row);
                            }

                            var opts = new SpatialElementBoundaryOptions { SpatialElementBoundaryLocation = SpatialElementBoundaryLocation.Finish };
                            foreach (var rid in roomIds)
                            {
                                if (!(doc.GetElement(new ElementId(rid)) is Room room)) { skipped.Add($"{rid}: not a room"); continue; }
                                string what = $"room {room.Number} {room.Name}";
                                try
                                {
                                    var loops = RoomOutline(doc, room, frt.Id, view, Flat, notesOut, what);
                                    if (loops == null) { skipped.Add($"{what}: not placed or not enclosed"); continue; }
                                    // small holes (columns and their boxings) are not traced: a heavy dashed line round a 0.4 m2 L-shaped column
                                    // hole breaks into stubs (Mount Row 2F). The outline is a drawing aid; areas come from the room itself.
                                    if (minHole > 0 && loops.Count > 1)
                                    {
                                        var ord = loops.OrderByDescending(l => Math.Abs(LoopArea(l))).ToList();
                                        int before = ord.Count;
                                        loops = new List<CurveLoop> { ord[0] }.Concat(ord.Skip(1).Where(l => Math.Abs(LoopArea(l)) * 0.09290304 >= minHole)).ToList();
                                        if (loops.Count < before) notesOut.Add($"{what}: {before - loops.Count} small hole(s) < {minHole} m² (columns) not traced.");
                                    }
                                    // jogs round columns and boxings along a wall (in and back out, shallow and narrow) are straightened: the dashed
                                    // line should run along the core face, not step round every column (Mount Row 2F grid C)
                                    if (jogDepth > 0)
                                    {
                                        int straightened = 0;
                                        loops = loops.Select(l => { var s = Unjog(l, jogDepth, jogWidth, out int n); straightened += n; return s ?? l; }).ToList();
                                        if (straightened > 0) notesOut.Add($"{what}: {straightened} jog(s) round columns straightened.");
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
                                int dim = xyz ? 3 : 2;
                                if (pts.Count < 3 * dim || pts.Count % dim != 0) { skipped.Add($"loop {k}: needs at least 3 points as {(xyz ? "x, y, z triples" : "x, y pairs")}"); continue; }
                                try
                                {
                                    // plans: x, y at the view's height; elevations/sections (xyz): model points pushed onto the view plane along its direction
                                    var p = Enumerable.Range(0, pts.Count / dim).Select(i => Flat(new XYZ(pts[dim * i] / Mm, pts[dim * i + 1] / Mm, xyz ? pts[dim * i + 2] / Mm : o.Z))).ToList();
                                    var cl = new CurveLoop();
                                    for (int i = 0; i < p.Count; i++) cl.Append(Line.CreateBound(p[i], p[(i + 1) % p.Count]));
                                    // area in the view's own 2D frame (right, up), so it is right on elevations too
                                    var rd = view.RightDirection; var ud = view.UpDirection;
                                    double area = 0; for (int i = 0; i < p.Count; i++) { var q = p[(i + 1) % p.Count]; area += p[i].DotProduct(rd) * q.DotProduct(ud) - q.DotProduct(rd) * p[i].DotProduct(ud); }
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
