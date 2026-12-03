// 1.58.0-1.58.11: bay_study. A typical facade bay studied at detail scales on one new sketch sheet: for one window, an elevation callout
// (from a parent elevation) and a plan callout cut through the window (from a parent plan) at each scale asked (e.g. 1:20 and 1:25),
// placed in columns on a new sheet with a scale bar under each column, dimensioned (window opening in elevation; the wall build-up
// at the pier and the opening in plan), and a table of what was measured (wall depths, frame sizes, glass left, area per mm of depth).
// Only new views, a new sheet and their annotation are made: parent views, templates and the model are not changed.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using DbRef = Autodesk.Revit.DB.Reference;

namespace BarrGazetas.RevitMcp
{
    internal static partial class SurveyTools
    {
        private static View FindViewArg(Document doc, JsonObject a, string idKey, string nameKey, params ViewType[] kinds)
        {
            if (Args.Long(a, idKey) is long id && doc.GetElement(new ElementId(id)) is View v0) return v0;
            string name = Args.Str(a, nameKey);
            if (name == null) return null;
            return new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>()
                .FirstOrDefault(v => !v.IsTemplate && (kinds.Length == 0 || kinds.Contains(v.ViewType)) && v.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        }

        // A new view's scale and view range may be held by a template its view type assigns. The view is ours, so the template is
        // taken off it (the template itself is never edited) and that is reported.
        private static void FreeOfTemplate(Document doc, View v, List<string> notes)
        {
            if (v.ViewTemplateId == ElementId.InvalidElementId) return;
            notes.Add($"\"{v.Name}\": template \"{doc.GetElement(v.ViewTemplateId)?.Name}\" taken off this new view so its scale/cut can be set (template unchanged).");
            v.ViewTemplateId = ElementId.InvalidElementId;
        }

        private static XYZ OnPlane(XYZ p, XYZ origin, XYZ n) => p - n * (p - origin).DotProduct(n);

        public static IEnumerable<RevitTool> BayStudy()
        {
            yield return new RevitTool
            {
                Name = "bay_study",
                Write = true,
                Description = "Study one facade bay on a new sheet: for window_id, at each of scales (default [20, 25]) an elevation callout of parent_elevation and a plan callout of parent_plan cut through the window " +
                              "(cut at mid-height of the window unless cut_mm above the level is given), cropped to the bay (margin_mm beside the opening, floor to floor in elevation, depth_mm in plan). " +
                              "A new sheet (sheet_number, sheet_name, sheet_parameters e.g. {\"View Type\": \"xx Sketch\"}, title block of like_sheet) gets one column per scale (elevation above plan) and a scale bar under each (scale_bar_family, its 'scale' parameter set). " +
                              "Dimensions: window opening in elevation; in plan the wall build-up through the pier beside the window and the opening. A text table lists wall depths, window frame sizes, glass area and % of the opening, and floor area per 10 mm of wall depth along the facade wall. " +
                              "Parent views and templates are not edited (a template a new view picks up from its type is taken off that new view). dry_run (default true) does it, reports, undoes. One undo step. Does not save.",
                InputSchema = Schema(
                    ("window_id", S("integer", "The typical bay's window"), true),
                    ("parent_elevation", S("string", "Elevation view name to call out from (or parent_elevation_id)"), false),
                    ("parent_elevation_id", S("integer", "Elevation view id"), false),
                    ("parent_plan", S("string", "Floor plan view name to call out from (or parent_plan_id)"), false),
                    ("parent_plan_id", S("integer", "Floor plan view id"), false),
                    ("scales", Arr("integer", "Scales, e.g. [20, 25] (default)"), false),
                    ("sheet_number", S("string", "New sheet number"), true),
                    ("sheet_name", S("string", "New sheet name (default \"Typical Bay Study\")"), false),
                    ("sheet_parameters", Obj("Parameters to set on the sheet, name: value"), false),
                    ("like_sheet", S("string", "Sheet number whose title block to use (default the parent elevation's sheet)"), false),
                    ("view_name", S("string", "Name start for the new views (default \"Typical Bay\")"), false),
                    ("margin_mm", S("number", "Crop this far beyond the opening on each side (default 900)"), false),
                    ("depth_mm", S("number", "Plan crop: this far in front of and behind the facade wall (default 1200)"), false),
                    ("cut_mm", S("number", "Plan cut height above the level (default: mid-height of the window)"), false),
                    ("elevation_below_mm", S("number", "Elevation crop below the window's level (default 300)"), false),
                    ("elevation_above_mm", S("number", "Elevation crop above the next level up (default 300)"), false),
                    ("viewport_type", S("string", "Viewport type name (default \"Title w Line\" if it exists)"), false),
                    ("scale_bar_family", S("string", "Annotation family placed on the sheet as scale bar, with a 'scale' parameter (default \"BG_Anno_Scale Bar\")"), false),
                    ("dry_run", S("boolean", "Do it, report, undo (default true)"), false)),
                Run = (app, a) =>
                {
                    var doc = Writable(app);
                    var cmp = StringComparison.OrdinalIgnoreCase;
                    bool dry = Args.Bool(a, "dry_run") ?? true;
                    var notes = new List<string>();
                    if (!(Args.Long(a, "window_id") is long wid) || !(doc.GetElement(new ElementId(wid)) is FamilyInstance win))
                        throw new ArgumentException("window_id must be a window (family instance).");
                    var host = win.Host as Wall ?? throw new ArgumentException("The window has no host wall.");
                    var elev = FindViewArg(doc, a, "parent_elevation_id", "parent_elevation", ViewType.Elevation, ViewType.Section)
                               ?? throw new ArgumentException("Give parent_elevation (or _id): an elevation view.");
                    var plan = FindViewArg(doc, a, "parent_plan_id", "parent_plan", ViewType.FloorPlan) as ViewPlan
                               ?? throw new ArgumentException("Give parent_plan (or _id): a floor plan view.");
                    var scales = (a?["scales"] as JsonArray)?.Select(n => (int)(double)n).Where(s => s > 0).ToList() ?? new List<int>();
                    if (scales.Count == 0) scales = new List<int> { 20, 25 };
                    string number = Args.Str(a, "sheet_number") ?? throw new ArgumentException("Give sheet_number.");
                    string sname = Args.Str(a, "sheet_name") ?? "Typical Bay Study";
                    string vbase = Args.Str(a, "view_name") ?? "Typical Bay";
                    double margin = (Args.Dbl(a, "margin_mm") ?? 900) / Mm, depth = (Args.Dbl(a, "depth_mm") ?? 1200) / Mm;
                    var sets = (a?["sheet_parameters"] as JsonObject)?.Select(kv => (name: kv.Key, value: kv.Value?.ToString() ?? "")).ToList() ?? new List<(string, string)>();
                    var allSheets = new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>().Where(s => !s.IsPlaceholder).ToList();
                    if (allSheets.Any(s => s.SheetNumber.Equals(number, cmp))) throw new ArgumentException($"Sheet {number} already exists.");

                    // window geometry
                    var level = doc.GetElement(win.LevelId) as Level ?? doc.GetElement(host.LevelId) as Level;
                    var wtype = doc.GetElement(win.GetTypeId()) as ElementType;
                    double TP(string n) => win.LookupParameter(n)?.AsDouble() is double d1 && d1 > 0 ? d1 : (wtype?.LookupParameter(n)?.AsDouble() ?? 0);
                    double width = TP("Rough Width") > 0 ? TP("Rough Width") : TP("Width");
                    double height = TP("Rough Height") > 0 ? TP("Rough Height") : TP("Height");
                    double sill = win.get_Parameter(BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM)?.AsDouble() ?? 0;
                    var wl = (host.Location as LocationCurve).Curve;
                    var along = (wl.GetEndPoint(1) - wl.GetEndPoint(0)).Normalize();
                    var centre = (win.Location as LocationPoint).Point;
                    var outward = win.FacingOrientation; // windows face out (FacingFlipped already applied)
                    if (outward.DotProduct(host.Orientation) < 0 && !win.FacingFlipped) outward = host.Orientation;
                    double lvl = level.ProjectElevation; // internal coordinates (Elevation is from the elevation base, e.g. survey point)
                    var levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.ProjectElevation).ToList();
                    double next = levels.FirstOrDefault(l => l.ProjectElevation > lvl + 1)?.ProjectElevation ?? lvl + 3500 / Mm;
                    double cut = Args.Dbl(a, "cut_mm") is double cmm ? cmm / Mm : sill + height / 2;
                    var basePt = new XYZ(centre.X, centre.Y, 0);

                    // walls of the bay: the host and any wall parallel to it within the plan crop and the bay's width on this level
                    double halfW = width / 2 + margin;
                    var bayWalls = new FilteredElementCollector(doc).OfClass(typeof(Wall)).Cast<Wall>()
                        .Where(w => w.Location is LocationCurve lc && lc.Curve is Line ln && Math.Abs(ln.Direction.DotProduct(along)) > 0.99
                                    // any wall crossing the cut height (a brick skin often runs up from a lower level)
                                    && w.get_BoundingBox(null) is BoundingBoxXYZ wb && wb.Min.Z < lvl + cut && wb.Max.Z > lvl + cut
                                    && Math.Abs((ln.Evaluate(0.5, true) - basePt).DotProduct(outward)) < depth
                                    // in plan: basePt is at z 0 and the walls sit at their level's height
                                    && Math.Abs((new XYZ(ln.Origin.X, ln.Origin.Y, 0) - basePt).DotProduct(outward)) < depth)
                        .Where(w => { var ln = (Line)((LocationCurve)w.Location).Curve; double s0 = (ln.GetEndPoint(0) - basePt).DotProduct(along), s1 = (ln.GetEndPoint(1) - basePt).DotProduct(along); return Math.Max(s0, s1) > -halfW && Math.Min(s0, s1) < halfW; })
                        .ToList();

                    if (!bayWalls.Any(w => w.Id == host.Id))
                    {
                        var hl0 = (Line)((LocationCurve)host.Location).Curve;
                        var hb = host.get_BoundingBox(null);
                        notes.Add($"diag host: dir.along {hl0.Direction.DotProduct(along):0.000}, mid.out {(hl0.Evaluate(0.5, true) - basePt).DotProduct(outward) * Mm:0}, " +
                                  $"bbZ {hb?.Min.Z * Mm:0}..{hb?.Max.Z * Mm:0}, cutZ {(lvl + cut) * Mm:0}, lvl {lvl * Mm:0}, outward {outward}, along {along}, width {width * Mm:0}");
                    }

                    // faces parallel to the facade, as (offset outward from the window centre, reference, wall), at a station along the facade
                    List<(double off, DbRef r, Wall w)> FacesAt(double station, View v)
                    {
                        var res = new List<(double, DbRef, Wall)>();
                        
                        foreach (var w in bayWalls)
                        {
                            var ln = (Line)((LocationCurve)w.Location).Curve;
                            double s0 = (ln.GetEndPoint(0) - basePt).DotProduct(along), s1 = (ln.GetEndPoint(1) - basePt).DotProduct(along);
                            if (station < Math.Min(s0, s1) - 1e-6 || station > Math.Max(s0, s1) + 1e-6) continue;
                            foreach (var side in new[] { ShellLayerType.Exterior, ShellLayerType.Interior })
                                foreach (var r in HostObjectUtils.GetSideFaces(w, side))
                                    if (w.GetGeometryObjectFromReference(r) is PlanarFace pf && Math.Abs(pf.FaceNormal.DotProduct(outward)) > 0.99)
                                        res.Add(((pf.Origin - basePt).DotProduct(outward), r, w));
                        }
                        return res.OrderByDescending(x => x.Item1).ToList();
                    }

                    // the pier station: the first point beside the opening where a wall in front of the host (brick) exists
                    double hostOut = (((LocationCurve)host.Location).Curve.Evaluate(0.5, true) - basePt).DotProduct(outward) + host.Width / 2;
                    double pierStation = 0; bool pierFound = false;
                    foreach (double s in Enumerable.Range(1, 30).Select(i => width / 2 + i * 50 / Mm).Concat(Enumerable.Range(1, 30).Select(i => -(width / 2 + i * 50 / Mm))))
                    {
                        if (FacesAt(s, null).Any(f => f.off > hostOut + 10 / Mm)) { pierStation = s; pierFound = true; break; }
                    }
                    if (!pierFound) { pierStation = width / 2 + 150 / Mm; notes.Add("No wall in front of the host found beside the opening: the build-up dimension runs through the host only."); }
                    var buildUp = FacesAt(pierStation, null);
                    var distinct = new List<(double off, DbRef r, Wall w)>();
                    foreach (var f in buildUp) if (!distinct.Any(d => Math.Abs(d.off - f.off) < 1 / Mm)) distinct.Add(f);
                    double outer = distinct.Count > 0 ? distinct.Max(d => d.off) : hostOut, inner = distinct.Count > 0 ? distinct.Min(d => d.off) : hostOut - host.Width;

                    // glass left: area of the glass panes seen face-on
                    double glass = 0;
                    foreach (var go in win.get_Geometry(new Options()) ?? Enumerable.Empty<GeometryObject>())
                        foreach (var sol in (go is GeometryInstance gi ? gi.GetInstanceGeometry().OfType<Solid>() : go is Solid s0 ? new[] { s0 } : Enumerable.Empty<Solid>()).Where(s => s.Volume > 1e-9))
                        {
                            var mat = sol.Faces.Size > 0 ? doc.GetElement(sol.Faces.get_Item(0).MaterialElementId) as Material : null;
                            if (mat == null || (mat.Name.IndexOf("glass", cmp) < 0 && mat.Name.IndexOf("glaz", cmp) < 0)) continue;
                            glass += sol.Faces.OfType<PlanarFace>().Where(pf => pf.FaceNormal.DotProduct(outward) > 0.99).Sum(pf => pf.Area);
                        }

                    var made = new JsonArray(); string sheetId = null;
                    List<string> revit = null;
                    try
                    {
                        revit = BuildTools.Tx.Run(doc, "MCP: bay study", () =>
                        {
                            var likeNo = Args.Str(a, "like_sheet");
                            var like = likeNo != null ? allSheets.FirstOrDefault(s => s.SheetNumber.Equals(likeNo, cmp))
                                                      : allSheets.FirstOrDefault(s => s.GetAllPlacedViews().Contains(elev.Id)) ?? allSheets.FirstOrDefault(s => s.GetAllPlacedViews().Contains(plan.Id));
                            var tbType = like == null ? null : new FilteredElementCollector(doc, like.Id).OfCategory(BuiltInCategory.OST_TitleBlocks).FirstElement()?.GetTypeId();
                            tbType = tbType ?? new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_TitleBlocks).WhereElementIsElementType().FirstElementId();
                            var sheet = ViewSheet.Create(doc, tbType);
                            sheet.SheetNumber = number; sheet.Name = sname; sheetId = sheet.Id.Value.ToString();
                            foreach (var (name, value) in sets)
                            {
                                var p = sheet.LookupParameter(name);
                                if (p == null || p.IsReadOnly) { notes.Add($"sheet parameter \"{name}\" missing or read-only"); continue; }
                                if (!(p.StorageType == StorageType.String ? p.Set(value) : p.SetValueString(value))) notes.Add($"sheet parameter \"{name}\" refused \"{value}\"");
                            }
                            doc.Regenerate();
                            var tb = new FilteredElementCollector(doc, sheet.Id).OfCategory(BuiltInCategory.OST_TitleBlocks).FirstElement();
                            var tbb = tb?.get_BoundingBox(sheet);
                            XYZ smin = tbb?.Min ?? XYZ.Zero, smax = tbb?.Max ?? new XYZ(841 / Mm, 594 / Mm, 0);

                            var vpTypeName = Args.Str(a, "viewport_type") ?? "Title w Line";
                            var vpType = new FilteredElementCollector(doc).OfClass(typeof(ElementType)).Cast<ElementType>()
                                .FirstOrDefault(t => t.FamilyName == "Viewport" && t.Name.Equals(vpTypeName, cmp));

                            // callout rectangles
                            double below = (Args.Dbl(a, "elevation_below_mm") ?? 300) / Mm, above = (Args.Dbl(a, "elevation_above_mm") ?? 300) / Mm;
                            var eA = centre - along * halfW; eA = new XYZ(eA.X, eA.Y, lvl - below);
                            var eB = centre + along * halfW; eB = new XYZ(eB.X, eB.Y, next + above);
                            var pA = basePt - along * halfW - outward * depth; pA = new XYZ(pA.X, pA.Y, lvl);
                            var pB = basePt + along * halfW + outward * depth; pB = new XYZ(pB.X, pB.Y, lvl);
                            eA = OnPlane(eA, elev.Origin, elev.ViewDirection); eB = OnPlane(eB, elev.Origin, elev.ViewDirection);

                            int col = 0; double colW = (smax.X - smin.X - 200 / Mm) / scales.Count;
                            var sbSymbol = new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>()
                                .FirstOrDefault(s => s.FamilyName.Equals(Args.Str(a, "scale_bar_family") ?? "BG_Anno_Scale Bar", cmp));
                            if (sbSymbol == null) notes.Add("No scale bar family found: no scale bars placed.");
                            else if (!sbSymbol.IsActive) sbSymbol.Activate();

                            foreach (int sc in scales)
                            {
                                var ev = ViewSection.CreateCallout(doc, elev.Id, elev.GetTypeId(), eA, eB);
                                var pv = ViewSection.CreateCallout(doc, plan.Id, plan.GetTypeId(), pA, pB) as ViewPlan;
                                foreach (var (v, kind) in new[] { (ev, "Elevation"), ((View)pv, "Plan") })
                                {
                                    FreeOfTemplate(doc, v, notes);
                                    v.Scale = sc;
                                    try { v.Name = $"{vbase} - {kind} 1-{sc}"; } catch (Exception ex) { notes.Add($"view name: {ex.Message}"); }
                                    // grids and level heads run far past the crop unless annotation crop is on (the viewport then grows on the sheet)
                                    v.CropBoxActive = true; v.CropBoxVisible = false;
                                    var ac = v.get_Parameter(BuiltInParameter.VIEWER_ANNOTATION_CROP_ACTIVE);
                                    if (ac != null && !ac.IsReadOnly) ac.Set(1);
                                    // a callout copies its parent's visibility, and presentation elevations often hide dimensions: show them in our view
                                    var dimCat = new ElementId(BuiltInCategory.OST_Dimensions);
                                    if (v.CanCategoryBeHidden(dimCat) && v.GetCategoryHidden(dimCat)) { v.SetCategoryHidden(dimCat, false); notes.Add($"\"{v.Name}\": dimensions were hidden (copied from the parent); shown in this new view only."); }
                                }
                                // plan: turn the crop so the facade runs across the sheet with the outside at the bottom, under its elevation
                                try
                                {
                                    double ox = outward.DotProduct(pv.RightDirection), oy = outward.DotProduct(pv.UpDirection);
                                    double turn = Math.Atan2(-1, 0) - Math.Atan2(oy, ox); // how far the drawing has to turn (anticlockwise)
                                    while (turn > Math.PI) turn -= 2 * Math.PI; while (turn < -Math.PI) turn += 2 * Math.PI;
                                    if (Math.Abs(turn) > 0.01)
                                    {
                                        doc.Regenerate();
                                        // the crop region element: the viewer element the view shows only while its crop is visible
                                        // (GetDependentElements returns the callout marker, which turns nothing)
                                        pv.CropBoxVisible = false; doc.Regenerate();
                                        var hidden = new FilteredElementCollector(doc, pv.Id).OfCategory(BuiltInCategory.OST_Viewers).ToElementIds();
                                        pv.CropBoxVisible = true; doc.Regenerate();
                                        var crop = new FilteredElementCollector(doc, pv.Id).OfCategory(BuiltInCategory.OST_Viewers).Excluding(hidden.Count > 0 ? hidden : new List<ElementId> { ElementId.InvalidElementId }).FirstElement();
                                        if (crop == null) notes.Add($"plan 1:{sc}: crop region not found, plan left as the parent is turned");
                                        else
                                        {
                                            var c0 = new XYZ(basePt.X, basePt.Y, lvl);
                                            // turning the crop one way turns the drawing the other way
                                            ElementTransformUtils.RotateElement(doc, crop.Id, Line.CreateBound(c0, c0 + XYZ.BasisZ), -turn);
                                            pv.CropBoxVisible = false;
                                            doc.Regenerate();
                                            // the rectangle turned with the drawing: set it back to bay width across and wall depth up, in the view's own axes
                                            var cb = pv.CropBox; var inv = cb.Transform.Inverse; var cl = inv.OfPoint(c0);
                                            cb.Min = new XYZ(cl.X - halfW, cl.Y - depth, cb.Min.Z); cb.Max = new XYZ(cl.X + halfW, cl.Y + depth, cb.Max.Z);
                                            pv.CropBox = cb;
                                            doc.Regenerate();
                                        }
                                    }
                                }
                                catch (Exception ex) { notes.Add($"plan 1:{sc}: crop not turned: {ex.Message}"); }
                                var vr = pv.GetViewRange();
                                vr.SetLevelId(PlanViewPlane.CutPlane, level.Id); vr.SetOffset(PlanViewPlane.CutPlane, cut);
                                if (vr.GetOffset(PlanViewPlane.TopClipPlane) < cut && vr.GetLevelId(PlanViewPlane.TopClipPlane) == level.Id) vr.SetOffset(PlanViewPlane.TopClipPlane, cut + 100 / Mm);
                                try { pv.SetViewRange(vr); } catch (Exception ex) { notes.Add($"plan 1:{sc} cut not set: {ex.Message}"); }
                                doc.Regenerate();

                                // dimensions: elevation (opening width above, height beside), plan (build-up at the pier, opening)
                                var dims = new List<string>();
                                try
                                {
                                    var ra = new ReferenceArray();
                                    foreach (var r in win.GetReferences(FamilyInstanceReferenceType.Left).Concat(win.GetReferences(FamilyInstanceReferenceType.Right))) ra.Append(r);
                                    var y = new XYZ(0, 0, lvl + sill + height + 250 / Mm);
                                    var p1 = OnPlane(new XYZ(centre.X, centre.Y, y.Z) - along * width, ev.Origin, ev.ViewDirection);
                                    var p2 = OnPlane(new XYZ(centre.X, centre.Y, y.Z) + along * width, ev.Origin, ev.ViewDirection);
                                    Dimension dW = null, dL = null;
                                    if (ra.Size >= 2) dW = doc.Create.NewDimension(ev, Line.CreateBound(p1, p2), ra);
                                    // floor to floor, beside the opening (level references always hold in an elevation)
                                    var nextLevel = levels.FirstOrDefault(l => l.ProjectElevation > lvl + 1);
                                    if (nextLevel != null)
                                    {
                                        var rl = new ReferenceArray(); rl.Append(level.GetPlaneReference()); rl.Append(nextLevel.GetPlaneReference());
                                        var sl = centre - along * (width / 2 + margin * 0.6);
                                        dL = doc.Create.NewDimension(ev, Line.CreateBound(OnPlane(new XYZ(sl.X, sl.Y, lvl), ev.Origin, ev.ViewDirection), OnPlane(new XYZ(sl.X, sl.Y, lvl + 1), ev.Origin, ev.ViewDirection)), rl);
                                    }
                                    doc.Regenerate();
                                    if (dW != null && dW.IsValidObject && doc.GetElement(dW.Id) != null) dims.Add("elevation opening width");
                                    else notes.Add($"elevation 1:{sc}: Revit dropped the opening-width dimension (the window's Left/Right references don't hold in this elevation); the width is on the plan");
                                    if (dL != null && dL.IsValidObject && doc.GetElement(dL.Id) != null) dims.Add("elevation floor to floor");
                                    var rb = new ReferenceArray();
                                    foreach (var r in win.GetReferences(FamilyInstanceReferenceType.Top).Concat(win.GetReferences(FamilyInstanceReferenceType.Bottom))) rb.Append(r);
                                    var side = centre + along * (width / 2 + 250 / Mm);
                                    var q1 = OnPlane(new XYZ(side.X, side.Y, lvl), ev.Origin, ev.ViewDirection);
                                    var q2 = OnPlane(new XYZ(side.X, side.Y, lvl + 1), ev.Origin, ev.ViewDirection);
                                    if (rb.Size >= 2) { doc.Create.NewDimension(ev, Line.CreateBound(q1, q2), rb); dims.Add("elevation opening height"); }
                                    else notes.Add($"elevation 1:{sc}: the window family has no Top/Bottom references, so no height dimension (height is in the table)");
                                }
                                catch (Exception ex) { notes.Add($"elevation 1:{sc} dimension: {ex.Message}"); }
                                try
                                {
                                    // build-up chain inside the pier (not on its edge): brick, host faces, and the window frame's front/back if the family has them
                                    var ra = new ReferenceArray();
                                    foreach (var f in distinct) ra.Append(f.r);
                                    var st = basePt + along * (pierStation + Math.Sign(pierStation) * 250 / Mm); st = new XYZ(st.X, st.Y, lvl + cut);
                                    if (ra.Size >= 2) { doc.Create.NewDimension(pv, Line.CreateBound(st, st + outward), ra); dims.Add($"plan build-up ({ra.Size - 1} parts)"); }
                                    // frame set back from the outer face, in the opening
                                    var fb = new ReferenceArray();
                                    if (distinct.Count > 0) fb.Append(distinct[0].r);
                                    foreach (var r in win.GetReferences(FamilyInstanceReferenceType.Front).Concat(win.GetReferences(FamilyInstanceReferenceType.Back))) fb.Append(r);
                                    if (distinct.Count > 1) fb.Append(distinct[distinct.Count - 1].r);
                                    var sf = basePt + along * (width / 4); sf = new XYZ(sf.X, sf.Y, lvl + cut);
                                    if (fb.Size >= 3) { try { doc.Create.NewDimension(pv, Line.CreateBound(sf, sf + outward), fb); dims.Add("plan frame set-back"); } catch (Exception ex) { notes.Add($"plan 1:{sc} frame set-back: {ex.Message}"); } }
                                    else notes.Add($"plan 1:{sc}: the window family has no Front/Back references, so no frame set-back dimension");
                                    // overall wall depth, further out on the pier
                                    if (distinct.Count > 2)
                                    {
                                        var tot = new ReferenceArray(); tot.Append(distinct[0].r); tot.Append(distinct[distinct.Count - 1].r);
                                        var s2 = st + along * Math.Sign(pierStation) * 250 / Mm;
                                        doc.Create.NewDimension(pv, Line.CreateBound(s2, s2 + outward), tot); dims.Add("plan total wall depth");
                                    }
                                    var rw = new ReferenceArray();
                                    foreach (var r in win.GetReferences(FamilyInstanceReferenceType.Left).Concat(win.GetReferences(FamilyInstanceReferenceType.Right))) rw.Append(r);
                                    var o = basePt + outward * (outer + 300 / Mm); o = new XYZ(o.X, o.Y, lvl + cut);
                                    if (rw.Size >= 2) { doc.Create.NewDimension(pv, Line.CreateBound(o, o + along), rw); dims.Add("plan opening width"); }
                                }
                                catch (Exception ex) { notes.Add($"plan 1:{sc} dimension: {ex.Message}"); }

                                // place: this scale's column, elevation above plan
                                double cx = smin.X + 40 / Mm + colW * (col + 0.5);
                                var vpE = Viewport.Create(doc, sheet.Id, ev.Id, new XYZ(cx, (smin.Y + smax.Y) / 2, 0));
                                var vpP = Viewport.Create(doc, sheet.Id, pv.Id, new XYZ(cx, (smin.Y + smax.Y) / 2, 0));
                                if (vpType != null) { vpE.ChangeTypeId(vpType.Id); vpP.ChangeTypeId(vpType.Id); }
                                doc.Regenerate();
                                var oE = vpE.GetBoxOutline(); var oP = vpP.GetBoxOutline();
                                double hE = oE.MaximumPoint.Y - oE.MinimumPoint.Y, hP = oP.MaximumPoint.Y - oP.MinimumPoint.Y;
                                double top = smax.Y - 25 / Mm, gap = 20 / Mm;
                                vpE.SetBoxCenter(new XYZ(cx, top - hE / 2, 0));
                                vpP.SetBoxCenter(new XYZ(cx, top - hE - gap - hP / 2, 0));
                                double bottom = top - hE - gap - hP;
                                if (bottom < smin.Y + 15 / Mm) notes.Add($"1:{sc}: elevation + plan are {Math.Round((hE + gap + hP) * Mm)} mm tall and run off the sheet: use fewer scales per sheet, a smaller crop (margin_mm, depth_mm, elevation_*_mm) or a bigger sheet.");
                                if (sbSymbol != null)
                                {
                                    // beside the plan's title, to its right (no extra height needed)
                                    var sb = doc.Create.NewFamilyInstance(new XYZ(cx + (oP.MaximumPoint.X - oP.MinimumPoint.X) / 2 - 110 / Mm, bottom + 8 / Mm, 0), sbSymbol, sheet);
                                    var p = sb.LookupParameter("scale");
                                    if (p != null && !p.IsReadOnly) p.Set((double)sc); else notes.Add("scale bar has no settable 'scale' parameter");
                                }
                                made.Add(new JsonObject { ["scale"] = $"1:{sc}", ["elevation_view"] = ev.Id.Value, ["plan_view"] = pv.Id.Value, ["dimensions"] = new JsonArray(dims.Select(d => (JsonNode)d).ToArray()) });
                                col++;
                            }

                            // measured table on the sheet
                            double wallDepth = (outer - inner) * Mm;
                            double facadeLen = host.Location is LocationCurve hl ? hl.Curve.Length : 0;
                            var t = new StringBuilder();
                            t.AppendLine("TYPICAL BAY - MEASURED FROM THE MODEL");
                            t.AppendLine($"Wall build-up at pier: {string.Join(" / ", distinct.Zip(distinct.Skip(1), (x, y) => Math.Round((x.off - y.off) * Mm).ToString()))} mm (outside to inside)");
                            t.AppendLine($"Total wall depth at pier: {Math.Round(wallDepth)} mm");
                            t.AppendLine($"Window opening: {Math.Round(width * Mm)} x {Math.Round(height * Mm)} mm, sill {Math.Round(sill * Mm)} mm");
                            foreach (var n in new[] { "Frame Thickness", "Frame Depth", "Reveal Depth", "Mullion Frame Setout" })
                                if (wtype?.LookupParameter(n) is Parameter fp && fp.StorageType == StorageType.Double) t.AppendLine($"{n}: {Math.Round(fp.AsDouble() * Mm)} mm");
                            if (glass > 0) t.AppendLine($"Glass seen face-on: {glass * 0.09290304:0.00} m2 = {glass / (width * height) * 100:0}% of the opening");
                            if (facadeLen > 0) t.AppendLine($"Floor area per 10 mm of wall depth along this facade wall ({facadeLen * Mm / 1000:0.0} m): {facadeLen * Mm / 1000 * 0.01:0.00} m2 per floor");
                            t.Append("Brick slip assumption (call 02.12): 50 mm brick slip on GRC backing; insulation still needed behind.");
                            var tnType = new FilteredElementCollector(doc).OfClass(typeof(TextNoteType)).Cast<TextNoteType>().OrderBy(x => x.Name.IndexOf("2.5", cmp) >= 0 ? 0 : 1).First();
                            TextNote.Create(doc, sheet.Id, new XYZ(smin.X + 40 / Mm, smin.Y + 90 / Mm, 0), 180 / Mm, t.ToString(), tnType.Id);
                            if (dry) throw new DryRunDone();
                        });
                    }
                    catch (DryRunDone) { }

                    return new
                    {
                        dry_run = dry, sheet = new { number, name = sname, id = dry ? null : sheetId }, views = made,
                        build_up_mm = distinct.Zip(distinct.Skip(1), (x, y) => Math.Round((x.off - y.off) * Mm, 1)).ToList(),
                        wall_depth_mm = Math.Round((outer - inner) * Mm, 1), pier_station_mm = Math.Round(pierStation * Mm),
                        walls_in_bay = bayWalls.Select(w => $"{w.Id.Value} {w.Name} {Math.Round(w.Width * Mm, 1)}").ToList(),
                        glass_m2 = Math.Round(glass * 0.09290304, 2), opening_m2 = Math.Round(width * height * 0.09290304, 2),
                        cut_mm = Math.Round(cut * Mm), notes, revit,
                        undo = dry ? "Nothing changed (dry run)." : "One undo step in Revit. Not saved.",
                    };
                }
            };
        }
    }
}
