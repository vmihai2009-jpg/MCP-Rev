// Revit-free. What a window looks like on a survey elevation: the glass panes the window layer draws inside its
// opening (two for a sliding sash, four for a pair of them, an arched top pane for a round-headed window), and the
// opening's outline round them, so a family can be built that looks like the drawing.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace BarrGazetas.RevitMcp.Survey
{
    public class WindowPattern
    {
        /// <summary>The opening's size (mm): the outline's extents.</summary>
        public double Width, Height;
        /// <summary>The opening's outline, mm from its bottom-left corner as seen from outside (x right, y up).</summary>
        public List<Pt> Outline = new List<Pt>();
        /// <summary>The glass panes, same frame as the outline.</summary>
        public List<List<Pt>> Panes = new List<List<Pt>>();
        public bool Arched;
        /// <summary>False when the drawing gave no panes: the window is then one pane inside a frame of default width.</summary>
        public bool FromDrawing;

        /// <summary>Same look, to 5 mm (the model is to be 1:1, and the score checks to 10 mm): windows with the same key share a family.</summary>
        public string Key
        {
            get
            {
                var sb = new StringBuilder();
                string N(double v) => Math.Round(v / 5).ToString(CultureInfo.InvariantCulture);
                sb.Append(N(Width)).Append('x').Append(N(Height));
                // each ring as its set of points, so where it starts and which way round it goes do not matter
                string Ring(IEnumerable<Pt> r) => string.Join(";", r.Select(q => N(q.X) + "," + N(q.Y)).Distinct().OrderBy(s => s, StringComparer.Ordinal));
                foreach (var p in Panes.Select(Ring).OrderBy(s => s, StringComparer.Ordinal)) sb.Append('|').Append(p);
                if (Arched) sb.Append("|o").Append(Ring(Outline));
                return sb.ToString();
            }
        }

        /// <summary>A short readable name for the look: "2x1 sash", "2x2", "arched 2x2"...</summary>
        public string Describe()
        {
            if (!FromDrawing) return "plain";
            var cols = Cluster(Panes.Select(p => (p.Min(q => q.X) + p.Max(q => q.X)) / 2), 60).Count;
            var rows = Cluster(Panes.Select(p => (p.Min(q => q.Y) + p.Max(q => q.Y)) / 2), 60).Count;
            return (Arched ? "arched " : "") + $"{cols} wide x {rows} high";
        }

        /// <summary>
        /// The parametric family's type values for this window (mm; counts; Meeting Rail 0/1): panes across = the pane
        /// columns; rows of panes split at the widest gap between them (the meeting rail, 2 rows or more), panes high
        /// counted below and above it; frame from the margins, bottom rail from the panes' bottom, glazing bar from the
        /// gaps between panes. Counts are capped at the family's 6 across / 3 high per sash (Simplified says so).
        /// </summary>
        public Dictionary<string, double> TypeValues(out bool simplified)
        {
            simplified = false;
            var v = new Dictionary<string, double> { ["Width"] = Math.Round(Width), ["Height"] = Math.Round(Height) };
            if (!FromDrawing || Panes.Count == 0)
            {
                v["Panes Across"] = 1; v["Meeting Rail"] = 0; v["Panes High Bottom"] = 1; v["Panes High Top"] = 1;
                return v;
            }
            var boxes = Panes.Select(p => (x0: p.Min(q => q.X), x1: p.Max(q => q.X), y0: p.Min(q => q.Y), y1: p.Max(q => q.Y))).ToList();
            // columns and rows by the panes' centres
            var cols = Groups(boxes.Select(b => ((b.x0 + b.x1) / 2, b.x0, b.x1)), 60);
            var rows = Groups(boxes.Select(b => ((b.y0 + b.y1) / 2, b.y0, b.y1)), 60);
            int across = cols.Count;
            double minX = boxes.Min(b => b.x0), maxX = boxes.Max(b => b.x1), minY = boxes.Min(b => b.y0), maxY = boxes.Max(b => b.y1);
            double frame = Math.Max(20, Math.Round(((minX) + (Width - maxX) + (Height - maxY)) / 3));
            v["Frame Width"] = frame;
            v["Bottom Rail"] = Math.Max(20, Math.Round(minY));
            var colGaps = Enumerable.Range(0, cols.Count - 1).Select(i => cols[i + 1].lo - cols[i].hi).Where(g => g > 0).ToList();
            var rowGaps = Enumerable.Range(0, rows.Count - 1).Select(i => (i, gap: rows[i + 1].lo - rows[i].hi)).Where(g => g.gap > 0).ToList();
            if (rows.Count >= 2 && rowGaps.Count > 0)
            {
                // the meeting rail: the widest gap; among gaps within 15 mm of it, the one nearest mid-height
                double widest = rowGaps.Max(g => g.gap);
                var rail = rowGaps.Where(g => g.gap >= widest - 15).OrderBy(g => Math.Abs((rows[g.i].hi + rows[g.i + 1].lo) / 2 - Height / 2)).First();
                v["Meeting Rail"] = 1;
                v["Meeting Rail Height"] = Math.Round(rows[rail.i].hi);
                v["Meeting Rail Width"] = Math.Max(15, Math.Round(rail.gap));
                v["Panes High Bottom"] = rail.i + 1;
                v["Panes High Top"] = rows.Count - rail.i - 1;
                var bars = rowGaps.Where(g => g.i != rail.i).Select(g => g.gap).Concat(colGaps).ToList();
                if (bars.Count > 0) v["Glazing Bar Width"] = Math.Max(10, Math.Round(Median(bars)));
            }
            else
            {
                v["Meeting Rail"] = 0; v["Panes High Bottom"] = Math.Max(1, rows.Count); v["Panes High Top"] = 1;
                if (colGaps.Count > 0) v["Glazing Bar Width"] = Math.Max(10, Math.Round(Median(colGaps)));
            }
            v["Panes Across"] = across;
            if (across > 6) { v["Panes Across"] = 6; simplified = true; }
            foreach (var k in new[] { "Panes High Bottom", "Panes High Top" }) if (v[k] > 3) { v[k] = 3; simplified = true; }
            return v;
        }

        /// <summary>A short type name for the values: "1230x1736 2 across, sash 1/1".</summary>
        public static string TypeName(Dictionary<string, double> v)
        {
            string n = $"{v["Width"]:0}x{v["Height"]:0} {v["Panes Across"]:0} across";
            n += v["Meeting Rail"] > 0 ? $", sash {v["Panes High Bottom"]:0}/{v["Panes High Top"]:0}" : (v["Panes High Bottom"] > 1 ? $", {v["Panes High Bottom"]:0} high" : "");
            // frame sizes too, so two windows of one size and pattern but different frames don't share a type
            n += $" f{v.GetValueOrDefault("Frame Width", 60):0}";
            if (v.TryGetValue("Meeting Rail Height", out var rh) && v["Meeting Rail"] > 0) n += $" r{rh:0}";
            return n;
        }

        private static List<(double c, double lo, double hi)> Groups(IEnumerable<(double c, double lo, double hi)> items, double tol)
        {
            var g = new List<(double c, double lo, double hi)>();
            foreach (var it in items.OrderBy(i => i.c))
                if (g.Count > 0 && it.c - g[g.Count - 1].c <= tol) { var l = g[g.Count - 1]; g[g.Count - 1] = (l.c, Math.Min(l.lo, it.lo), Math.Max(l.hi, it.hi)); }
                else g.Add(it);
            return g;
        }

        private static double Median(List<double> v) { var s = v.OrderBy(x => x).ToList(); return s[s.Count / 2]; }

        /// <summary>
        /// The same panes in an opening of another width (the plan's, which cuts through the opening; the elevation's
        /// edges may be the glass or a surround): panes centred, frame = what is left each side. Null when the panes
        /// don't fit with at least minFrame each side, or the window is arched.
        /// </summary>
        public WindowPattern FitWidth(double width, double minFrame = 15)
        {
            if (Arched || Panes.Count == 0) return null;
            double x0 = Panes.SelectMany(p => p).Min(q => q.X), x1 = Panes.SelectMany(p => p).Max(q => q.X);
            if (x1 - x0 + 2 * minFrame > width) return null;
            double shift = (width - (x1 - x0)) / 2 - x0;
            return new WindowPattern
            {
                Width = width, Height = Height, FromDrawing = FromDrawing,
                Outline = Rect(0, 0, width, Height),
                Panes = Panes.Select(p => p.Select(q => new Pt(q.X + shift, q.Y)).ToList()).ToList(),
            };
        }

        /// <summary>The same window seen from the other side (a mirrored instance).</summary>
        public WindowPattern Mirrored()
        {
            Pt M(Pt p) => new Pt(Width - p.X, p.Y);
            return new WindowPattern
            {
                Width = Width, Height = Height, Arched = Arched, FromDrawing = FromDrawing,
                Outline = Enumerable.Reverse(Outline).Select(M).ToList(),
                Panes = Panes.Select(p => Enumerable.Reverse(p).Select(M).ToList()).ToList(),
            };
        }

        /// <summary>
        /// The pattern of one opening on an elevation sheet: window-layer loops inside the opening's box are the panes
        /// (the innermost ones, when a frame is drawn round them on the same layer); the outline is the opening box,
        /// with an arched top where the top panes are arched. scale: model mm per sheet unit (mm).
        /// </summary>
        public static WindowPattern Read(IEnumerable<DwgLine> windowLines, ElevOpening op, double scale = 1, double defaultFrameMm = 60, bool faces = false)
        {
            // the same box the model's opening is sized to (MatchFacade: reveal width where drawn, sill and head as drawn)
            double L = op.OpeningLeft, R = op.OpeningRight, B = op.Bottom, T = op.Top;
            double pad = 15;
            var segs = windowLines.Where(l => Math.Min(l.A.X, l.B.X) >= L - pad && Math.Max(l.A.X, l.B.X) <= R + pad
                                              && Math.Min(l.A.Y, l.B.Y) >= B - pad && Math.Max(l.A.Y, l.B.Y) <= T + pad)
                                  .Select(l => new Seg(l.A, l.B, 0)).ToList();
            // faces (1.66.0): every closed region of the line work, T and X junctions included (a mullion drawn as one
            // line across the glass); LoopBuilder only joins simple rings and drops a ring with a T on it
            var loops = (faces ? Faces(segs, 3) : LoopBuilder.Build(segs, 3).Loops)
                .Where(lp => Math.Abs(GeoMath.SignedArea(lp)) >= 0.01e6 / (scale * scale)).ToList();
            // innermost: no other loop inside it
            var panes = loops.Where(lp => !loops.Any(o => !ReferenceEquals(o, lp) && Inside(o, lp))).ToList();
            var w = new WindowPattern { Width = (R - L) * scale, Height = (T - B) * scale };
            Pt Rel(Pt p) => new Pt((p.X - L) * scale, (p.Y - B) * scale);
            if (panes.Count == 0)
            {
                double f = defaultFrameMm;
                w.Panes.Add(Rect(f, f, w.Width - f, w.Height - f));
                w.Outline = Rect(0, 0, w.Width, w.Height);
                return w;
            }
            w.FromDrawing = true;
            // a pane drawn to the opening's edge (no reveal drawn) keeps a frame of at least minFrame inside it
            const double minFrame = 25;
            Pt Keep(Pt q) => new Pt(Math.Clamp(q.X, minFrame, w.Width - minFrame), Math.Max(q.Y, minFrame));
            w.Panes = panes.Select(p => Ccw(Simplify(p.Select(Rel).Select(Keep).ToList()))).ToList();

            // arched: the top of the panes rises above where their sides stop
            var all = w.Panes.SelectMany(p => p).ToList();
            double minX = all.Min(p => p.X), maxX = all.Max(p => p.X), maxY = all.Max(p => p.Y);
            double spring = all.Where(p => p.X <= minX + 5 || p.X >= maxX - 5).Max(p => p.Y);
            if (maxY - spring < 50)
            {
                w.Outline = Rect(0, 0, w.Width, w.Height);
                w.Panes = w.Panes.Select(p => Simplify(p.Select(q => new Pt(q.X, Math.Min(q.Y, w.Height - minFrame))).ToList())).ToList();
                return w;
            }
            w.Arched = true;
            // the arch of the outline: the panes' upper hull, widened to the opening and lifted to its top
            var hull = UpperHull(all.Where(p => p.Y >= spring - 1).ToList());
            double cx = (minX + maxX) / 2, sx = maxX > minX ? w.Width / (maxX - minX) : 1;
            // the opening found up to the panes' own crown leaves no frame there: keep at least minFrame above it
            if (w.Height < maxY + minFrame) w.Height = maxY + minFrame;
            double sy = maxY > spring ? (w.Height - spring) / (maxY - spring) : 1;
            var arch = hull.Select(p => new Pt(Math.Clamp(w.Width / 2 + (p.X - cx) * sx, 0, w.Width), spring + (p.Y - spring) * sy)).ToList();
            w.Outline = new List<Pt> { new Pt(0, 0), new Pt(w.Width, 0), new Pt(w.Width, spring) };
            w.Outline.AddRange(Enumerable.Reverse(arch).Where(p => p.X < w.Width - 1 && p.X > 1));
            w.Outline.Add(new Pt(0, spring));
            return w;
        }

        /// <summary>
        /// 1.66.0: the bounded faces of a line drawing (a planar graph: segments must meet at their ends, see SplitAtTees):
        /// ends within tol merged, dangling lines dropped, then each face walked keeping it on the left (at every node the
        /// sharpest left turn). Returns the anticlockwise rings, the unbounded outside of each piece left out.
        /// </summary>
        public static List<List<Pt>> Faces(IList<Seg> segs, double tol)
        {
            var nodes = new List<Pt>();
            int Node(Pt p) { for (int i = 0; i < nodes.Count; i++) if (nodes[i].Dist2D(p) <= tol) return i; nodes.Add(p); return nodes.Count - 1; }
            var adj = new Dictionary<int, HashSet<int>>();
            void Link(int a, int b) { if (!adj.TryGetValue(a, out var s)) adj[a] = s = new HashSet<int>(); s.Add(b); }
            foreach (var s in segs) { int a = Node(s.A), b = Node(s.B); if (a == b) continue; Link(a, b); Link(b, a); }
            // dangling lines out, repeatedly
            var q = new Queue<int>(adj.Where(kv => kv.Value.Count == 1).Select(kv => kv.Key));
            while (q.Count > 0)
            {
                int n = q.Dequeue();
                if (!adj.TryGetValue(n, out var nb) || nb.Count != 1) continue;
                int o = nb.First(); nb.Clear(); adj[o].Remove(n);
                if (adj[o].Count == 1) q.Enqueue(o);
            }
            var used = new HashSet<(int, int)>();
            var result = new List<List<Pt>>();
            foreach (var u in adj.Keys.ToList())
                foreach (var v in adj[u].ToList())
                {
                    if (used.Contains((u, v))) continue;
                    var ring = new List<Pt>(); int a = u, b = v, guard = 4 * segs.Count + 8;
                    while (guard-- > 0 && used.Add((a, b)))
                    {
                        ring.Add(nodes[a]);
                        double back = Math.Atan2(nodes[a].Y - nodes[b].Y, nodes[a].X - nodes[b].X);
                        int c = adj[b].OrderBy(n =>
                        {
                            double ang = Math.Atan2(nodes[n].Y - nodes[b].Y, nodes[n].X - nodes[b].X), d = back - ang;
                            while (d <= 1e-9) d += 2 * Math.PI;
                            while (d > 2 * Math.PI) d -= 2 * Math.PI;
                            return d;
                        }).First();
                        a = b; b = c;
                    }
                    if (ring.Count >= 3 && GeoMath.SignedArea(ring) > 0) result.Add(ring);
                }
            return result;
        }

        /// <summary>
        /// 1.66.0: lines split where another line's end lands on them (a T: a mullion drawn as one line from the glass's
        /// bottom edge to its top). Loops are only found between line ends, so without this a ring with a mullion across it
        /// is one pane, not two (a PDF turned DXF draws them so).
        /// </summary>
        public static List<DwgLine> SplitAtTees(IEnumerable<DwgLine> lines, double tol = 2)
        {
            var src = lines.ToList();
            var ends = src.SelectMany(l => new[] { l.A, l.B }).ToList();
            var outList = new List<DwgLine>();
            foreach (var l in src)
            {
                double dx = l.B.X - l.A.X, dy = l.B.Y - l.A.Y, len = Math.Sqrt(dx * dx + dy * dy);
                if (len < 2 * tol) { outList.Add(l); continue; }
                var cuts = new List<double>();
                foreach (var p in ends)
                {
                    double t = ((p.X - l.A.X) * dx + (p.Y - l.A.Y) * dy) / (len * len);
                    if (t * len <= tol || (1 - t) * len <= tol) continue;
                    double off = Math.Abs((p.X - l.A.X) * dy - (p.Y - l.A.Y) * dx) / len;
                    if (off <= tol) cuts.Add(t);
                }
                if (cuts.Count == 0) { outList.Add(l); continue; }
                var ts = new List<double> { 0 }; ts.AddRange(cuts.Distinct().OrderBy(t => t)); ts.Add(1);
                for (int i = 0; i + 1 < ts.Count; i++)
                {
                    if ((ts[i + 1] - ts[i]) * len < tol) continue;
                    outList.Add(new DwgLine { A = new Pt(l.A.X + dx * ts[i], l.A.Y + dy * ts[i]), B = new Pt(l.A.X + dx * ts[i + 1], l.A.Y + dy * ts[i + 1]), Layer = l.Layer });
                }
            }
            return outList;
        }

        /// <summary>
        /// 1.66.0: the cill (stone sill) an elevation draws under a window: horizontal lines from the opening's bottom down to
        /// maxDrop below it that run past both sides by minOverhang..maxOverhang (a string course runs on further and is not
        /// one). Height: top line to bottom line; Extension: how far it runs past each side (mean); Gap: opening bottom to
        /// the cill's top. Null when fewer than two such lines at different heights (a single line gives no height).
        /// </summary>
        public static (double Height, double Extension, double Gap)? ReadCill(IEnumerable<DwgLine> lines, ElevOpening op, double maxDrop = 200, double minOverhang = 10, double maxOverhang = 300)
        {
            double L = op.OpeningLeft, R = op.OpeningRight, B = op.Bottom;
            var under = lines.Where(l => Math.Abs(l.A.Y - l.B.Y) < 2)
                .Select(l => (y: (l.A.Y + l.B.Y) / 2, x0: Math.Min(l.A.X, l.B.X), x1: Math.Max(l.A.X, l.B.X)))
                .Where(s => s.y <= B + 5 && s.y >= B - maxDrop && s.x0 <= L - minOverhang && s.x1 >= R + minOverhang
                            && L - s.x0 <= maxOverhang && s.x1 - R <= maxOverhang).ToList();
            if (under.Count < 2) return null;
            double top = under.Max(s => s.y), bot = under.Min(s => s.y);
            if (top - bot < 15) return null;
            double ext = under.Average(s => ((L - s.x0) + (s.x1 - R)) / 2);
            return (Math.Round(top - bot), Math.Round(ext), Math.Round(B - top));
        }

        public static List<Pt> Rect(double x0, double y0, double x1, double y1) =>
            new List<Pt> { new Pt(x0, y0), new Pt(x1, y0), new Pt(x1, y1), new Pt(x0, y1) };

        private static bool Inside(List<Pt> inner, List<Pt> outer)
        {
            if (Math.Abs(GeoMath.SignedArea(inner)) >= Math.Abs(GeoMath.SignedArea(outer))) return false;
            return inner.All(p => PointIn(p, outer, 1));
        }

        private static bool PointIn(Pt p, List<Pt> poly, double tol)
        {
            GeoMath.BoundingBox(poly, out var mn, out var mx);
            if (p.X < mn.X - tol || p.X > mx.X + tol || p.Y < mn.Y - tol || p.Y > mx.Y + tol) return false;
            bool inside = false;
            for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
            {
                var a = poly[i]; var b = poly[j];
                if ((a.Y > p.Y) != (b.Y > p.Y) && p.X < (b.X - a.X) * (p.Y - a.Y) / (b.Y - a.Y) + a.X) inside = !inside;
            }
            // on the edge counts as inside
            return inside || poly.Select((a, i) => (a, b: poly[(i + 1) % poly.Count])).Any(e => SurveyDetail.PtSeg(p, new Seg(e.a, e.b, 0)) <= tol);
        }

        /// <summary>Drops points on a straight run (within 1 mm).</summary>
        private static List<Pt> Simplify(List<Pt> ring)
        {
            var r = new List<Pt>(ring);
            bool changed = true;
            while (changed && r.Count > 3)
            {
                changed = false;
                for (int i = 0; i < r.Count && r.Count > 3; i++)
                {
                    var a = r[(i + r.Count - 1) % r.Count]; var b = r[i]; var c = r[(i + 1) % r.Count];
                    if (b.Dist2D(a) < 1 || SurveyDetail.PtSeg(b, new Seg(a, c, 0)) < 1) { r.RemoveAt(i); changed = true; i--; }
                }
            }
            return r;
        }

        private static List<Pt> Ccw(List<Pt> ring) => GeoMath.SignedArea(ring) < 0 ? Enumerable.Reverse(ring).ToList() : ring;

        /// <summary>Upper convex hull, left to right.</summary>
        private static List<Pt> UpperHull(List<Pt> pts)
        {
            var s = pts.OrderBy(p => p.X).ThenBy(p => p.Y).ToList();
            var h = new List<Pt>();
            foreach (var p in s)
            {
                while (h.Count >= 2 && Cross(h[h.Count - 2], h[h.Count - 1], p) >= 0) h.RemoveAt(h.Count - 1);
                h.Add(p);
            }
            return h;
        }

        private static double Cross(Pt o, Pt a, Pt b) => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);

        private static List<double> Cluster(IEnumerable<double> vs, double tol)
        {
            var c = new List<double>();
            foreach (var v in vs.OrderBy(v => v)) if (c.Count == 0 || v - c[c.Count - 1] > tol) c.Add(v);
            return c;
        }
    }
}
