// 1.70.0 (FACADE-1TO1-PLAN P2): a band's profile traced from the section's own lines AND arcs, not re-sampled every 10 mm.
// The outline is the outermost drawn geometry at each height between the band's bottom and top: a straight line stays one
// line, a moulding drawn as an arc stays one arc (Mihai's rule: curves stay curves). Heights of the band's top and bottom
// snap to the elevation's lines (heights from the elevation, projections from the section). Revit-free, tested offline.
using System;
using System.Collections.Generic;
using System.Linq;

namespace BarrGazetas.RevitMcp.Survey
{
    /// <summary>One piece of a profile loop: a line A-B, or an arc A-B through Mid.</summary>
    public sealed class PSeg
    {
        public Pt A, B;
        public Pt? Mid;
        public bool IsArc => Mid.HasValue;
        public override string ToString() => IsArc ? $"arc {A}->{B} via {Mid}" : $"line {A}->{B}";
    }

    public static class OutlineProfile
    {
        /// <summary>A piece of the outline as a function of height: x(z) on [Z0, Z1].</summary>
        private sealed class Piece
        {
            public double Z0, Z1;
            public Func<double, double> X;
            public bool Arc; public Pt C; public double R; public int Side; // arc: x = C.X + Side * sqrt(R^2 - (z - C.Y)^2)
            public int Id;
        }

        /// <summary>The circle through three points, or null when they are (nearly) in line.</summary>
        public static (Pt c, double r)? Circle(Pt p, Pt q, Pt s)
        {
            double ax = p.X, ay = p.Y, bx = q.X, by = q.Y, cx = s.X, cy = s.Y;
            double d = 2 * (ax * (by - cy) + bx * (cy - ay) + cx * (ay - by));
            if (Math.Abs(d) < 1e-6) return null;
            double a2 = ax * ax + ay * ay, b2 = bx * bx + by * by, c2 = cx * cx + cy * cy;
            double ux = (a2 * (by - cy) + b2 * (cy - ay) + c2 * (ay - by)) / d, uy = (a2 * (cx - bx) + b2 * (ax - cx) + c2 * (bx - ax)) / d;
            var c = new Pt(ux, uy);
            return (c, c.Dist2D(p));
        }

        /// <summary>
        /// The closed profile loop of one band, in section coordinates (x out from the wall face, z height, mm): up the face's
        /// outside from (0, zb) along the outermost drawn geometry to zt, back to the face, down the face. lines: the section's
        /// lines; arcs: each as (start, a point on it, end). snapZ: the elevation's horizontal lines' heights; zb and zt move to
        /// the nearest within snapTol (else to the nearest drawn break within 10 mm). Null when nothing is drawn proud there.
        /// </summary>
        public static List<PSeg> Trace(IList<(Pt a, Pt b)> lines, IList<(Pt a, Pt m, Pt b)> arcs, double zb, double zt,
                                       IList<double> snapZ = null, double snapTol = 25, List<string> notes = null)
        {
            var pieces = new List<Piece>();
            var breaks = new List<double>();
            int id = 0;
            foreach (var (a, b) in lines ?? new List<(Pt, Pt)>())
            {
                breaks.Add(a.Y); breaks.Add(b.Y);
                if (Math.Abs(a.Y - b.Y) < 0.5) continue; // horizontal: a step between pieces, drawn by the loop itself
                var (lo, hi) = a.Y < b.Y ? (a, b) : (b, a);
                double k = (hi.X - lo.X) / (hi.Y - lo.Y);
                pieces.Add(new Piece { Z0 = lo.Y, Z1 = hi.Y, X = z => lo.X + k * (z - lo.Y), Id = id++ });
            }
            foreach (var (a, m, b) in arcs ?? new List<(Pt, Pt, Pt)>())
            {
                breaks.Add(a.Y); breaks.Add(b.Y);
                var circ = Circle(a, m, b);
                if (circ == null) { foreach (var (p, q) in new[] { (a, m), (m, b) }) if (Math.Abs(p.Y - q.Y) >= 0.5) { var (lo, hi) = p.Y < q.Y ? (p, q) : (q, p); double k = (hi.X - lo.X) / (hi.Y - lo.Y); pieces.Add(new Piece { Z0 = lo.Y, Z1 = hi.Y, X = z => lo.X + k * (z - lo.Y), Id = id++ }); } continue; }
                var (c, r) = circ.Value;
                // walk the arc a -> m -> b in angle, split where it turns in height (top and bottom of the circle)
                double A(Pt p) => Math.Atan2(p.Y - c.Y, p.X - c.X);
                double a0 = A(a), am = A(m), a1 = A(b);
                double Norm(double x) { while (x < 0) x += 2 * Math.PI; while (x >= 2 * Math.PI) x -= 2 * Math.PI; return x; }
                double sweepCcw = Norm(a1 - a0), midCcw = Norm(am - a0);
                int dir = midCcw <= sweepCcw ? 1 : -1;
                double sweep = dir == 1 ? sweepCcw : 2 * Math.PI - sweepCcw;
                var cuts = new List<double> { 0, sweep };
                foreach (var turn in new[] { Math.PI / 2, 3 * Math.PI / 2 })
                {
                    double t = Norm(dir * (turn - a0));
                    if (t > 1e-6 && t < sweep - 1e-6) cuts.Add(t);
                }
                cuts.Sort();
                for (int i = 0; i + 1 < cuts.Count; i++)
                {
                    double t0 = a0 + dir * cuts[i], t1 = a0 + dir * cuts[i + 1], tm = (t0 + t1) / 2;
                    double z0 = c.Y + r * Math.Sin(t0), z1 = c.Y + r * Math.Sin(t1);
                    if (Math.Abs(z1 - z0) < 0.5) continue;
                    int side = Math.Cos(tm) >= 0 ? 1 : -1;
                    var cc = c; double rr = r;
                    pieces.Add(new Piece
                    {
                        Z0 = Math.Min(z0, z1), Z1 = Math.Max(z0, z1), Arc = true, C = cc, R = rr, Side = side, Id = id++,
                        X = z => cc.X + side * Math.Sqrt(Math.Max(0, rr * rr - (z - cc.Y) * (z - cc.Y))),
                    });
                }
            }

            // heights of the band's bottom and top: the elevation's line, else the section's own break
            double Snap(double z)
            {
                var e = (snapZ ?? new List<double>()).Where(s => Math.Abs(s - z) <= snapTol).OrderBy(s => Math.Abs(s - z)).ToList();
                if (e.Count > 0) { if (Math.Abs(e[0] - z) > 0.5) notes?.Add($"{z:0} -> {e[0]:0} (elevation line)"); return e[0]; }
                var d = breaks.Where(s => Math.Abs(s - z) <= 10).OrderBy(s => Math.Abs(s - z)).ToList();
                return d.Count > 0 ? d[0] : z;
            }
            zb = Snap(zb); zt = Snap(zt);
            if (zt - zb < 5) return null;

            // the outermost piece over each stretch of height
            var zs = breaks.Concat(pieces.SelectMany(p => new[] { p.Z0, p.Z1 })).Where(z => z > zb + 0.5 && z < zt - 0.5).Append(zb).Append(zt).Distinct().OrderBy(z => z).ToList();
            var runs = new List<(Piece p, double z0, double z1)>(); // p null: nothing drawn there
            Piece Best(double z) => pieces.Where(p => p.Z0 <= z + 1e-6 && p.Z1 >= z - 1e-6).OrderByDescending(p => p.X(z)).FirstOrDefault();
            void Add(Piece p, double z0, double z1)
            {
                if (z1 - z0 < 1e-6) return;
                if (runs.Count > 0 && runs[^1].p == p) runs[^1] = (p, runs[^1].z0, z1); else runs.Add((p, z0, z1));
            }
            void Fill(double z0, double z1, int depth)
            {
                double eps = Math.Min(0.25, (z1 - z0) / 4);
                var lo = Best(z0 + eps); var hi = Best(z1 - eps);
                if (lo == hi || depth > 40 || z1 - z0 < 0.2) { Add(Best((z0 + z1) / 2) ?? lo, z0, z1); return; }
                // two pieces cross in here: find where (to 0.1 mm)
                double a = z0 + eps, b = z1 - eps;
                while (b - a > 0.1) { double m = (a + b) / 2; if (Best(m) == lo) a = m; else b = m; }
                Fill(z0, (a + b) / 2, depth + 1); Fill((a + b) / 2, z1, depth + 1);
            }
            for (int i = 0; i + 1 < zs.Count; i++) Fill(zs[i], zs[i + 1], 0);
            runs = runs.Where(r => r.p == null || r.p.X((r.z0 + r.z1) / 2) > 0.5).ToList();
            if (runs.Count == 0 || runs.All(r => r.p == null)) return null;

            // the loop: up the outline (steps between pieces as horizontals, gaps bridged straight), back to the face, down it
            var loop = new List<PSeg>();
            Pt? last = null;
            void Go(Pt to) { if (last.HasValue && last.Value.Dist2D(to) >= 0.5) loop.Add(new PSeg { A = last.Value, B = to }); last = to; }
            var start = new Pt(0, zb);
            last = start;
            for (int i = 0; i < runs.Count; i++)
            {
                var (p, z0, z1) = runs[i];
                if (p == null) continue; // a gap: the next piece's start joins the last end straight
                var a = new Pt(Math.Max(0, p.X(z0)), z0); var b = new Pt(Math.Max(0, p.X(z1)), z1);
                if (loop.Count == 0) Go(new Pt(a.X, last.Value.Y)); // first piece: out along the bottom
                Go(a);
                if (p.Arc && p.X(z0) >= 0 && p.X(z1) >= 0) { double zm = (z0 + z1) / 2; loop.Add(new PSeg { A = a, B = b, Mid = new Pt(p.X(zm), zm) }); last = b; }
                else Go(b);
            }
            if (last.Value.Y < zt - 0.5) Go(new Pt(last.Value.X, zt)); // nothing drawn at the very top: straight up to it
            Go(new Pt(0, zt));
            Go(start);
            return loop.Count >= 3 ? loop : null;
        }

        /// <summary>Points along the loop (arcs in steps of about stepMm), for checks and for the fallback ring.</summary>
        public static List<Pt> Ring(IList<PSeg> loop, double stepMm = 10)
        {
            var pts = new List<Pt>();
            foreach (var s in loop)
            {
                pts.Add(s.A);
                if (!s.IsArc) continue;
                var circ = Circle(s.A, s.Mid.Value, s.B);
                if (circ == null) { pts.Add(s.Mid.Value); continue; }
                var (c, r) = circ.Value;
                double a0 = Math.Atan2(s.A.Y - c.Y, s.A.X - c.X), am = Math.Atan2(s.Mid.Value.Y - c.Y, s.Mid.Value.X - c.X), a1 = Math.Atan2(s.B.Y - c.Y, s.B.X - c.X);
                double N(double x) { while (x < 0) x += 2 * Math.PI; while (x >= 2 * Math.PI) x -= 2 * Math.PI; return x; }
                double sw = N(a1 - a0); int dir = N(am - a0) <= sw ? 1 : -1; if (dir < 0) sw = 2 * Math.PI - sw;
                int n = Math.Max(2, (int)Math.Ceiling(r * sw / stepMm));
                for (int i = 1; i < n; i++) { double t = a0 + dir * sw * i / n; pts.Add(new Pt(c.X + r * Math.Cos(t), c.Y + r * Math.Sin(t))); }
            }
            return pts;
        }
    }
}
