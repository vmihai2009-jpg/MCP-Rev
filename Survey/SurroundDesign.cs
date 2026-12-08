// 1.70.0 (FACADE-1TO1-PLAN P4): a window surround as ONE design: the architrave's steps, the sill with its horns, the hood,
// the pediment and the keystone that the facade map found round one window, measured from the opening (u from its centre,
// z from its bottom). Windows whose surrounds match to 10 mm share a design, so one family is placed at each of them.
// Depths: given (architrave_mm per step, sill_mm, hood_mm, pediment_mm, keystone_mm, e.g. from a section or a
// facade_decision), else defaults that are listed as GUESSED. Revit-free, tested offline.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace BarrGazetas.RevitMcp.Survey
{
    public class SurroundDepths
    {
        /// <summary>Projection of each architrave step from the wall face, inner step first (mm). Missing steps continue the last step's rise.</summary>
        public List<double> Architrave;
        public double? Sill, Hood, Pediment, Keystone;
    }

    public class SurroundPiece
    {
        public string Part;
        /// <summary>Outline, mm: X along the facade from the opening's centre, Y up from the opening's bottom.</summary>
        public List<Pt> Ring;
        public double Depth;
        public bool Guessed;
    }

    public class SurroundDesign
    {
        public string Key;
        public double W, H;
        public List<double> Steps = new List<double>();
        public (double u0, double u1, double z0, double z1)? Sill, Hood, Keystone;
        public (bool curved, double u0, double u1, double z0, double z1)? Pediment;
        /// <summary>The windows (map indices) with this design, and each one's opening box on the facade.</summary>
        public List<(int window, double u0, double u1, double z0, double z1)> Windows = new List<(int, double, double, double, double)>();
        public bool HasAnything => Steps.Count > 0 || Sill != null || Hood != null || Pediment != null || Keystone != null;

        /// <summary>Everything the design covers, relative to the opening (for the box facade_relief leaves out).</summary>
        public (double u0, double u1, double z0, double z1) Extent(double? stepOut = null)
        {
            double arch = Steps.Count > 0 ? Steps.Max() : 0;
            var boxes = new List<(double, double, double, double)> { (-W / 2 - arch, W / 2 + arch, 0, H + arch) };
            foreach (var b in new[] { Sill, Hood, Keystone }) if (b != null) boxes.Add(b.Value);
            if (Pediment != null) boxes.Add((Pediment.Value.u0, Pediment.Value.u1, Pediment.Value.z0, Pediment.Value.z1));
            return (boxes.Min(b => b.Item1), boxes.Max(b => b.Item2), boxes.Min(b => b.Item3), boxes.Max(b => b.Item4));
        }

        /// <summary>The design's pieces with their depths (inner architrave step lowest, each step out a little more).</summary>
        public List<SurroundPiece> Pieces(SurroundDepths d = null)
        {
            d = d ?? new SurroundDepths();
            var res = new List<SurroundPiece>();
            double hw = W / 2;
            // architrave: one U-shaped frame per step (jambs and head), from the opening's edge to that step's line
            for (int i = 0; i < Steps.Count; i++)
            {
                double o = Steps[i], pi = i == 0 ? 0 : Steps[i - 1];
                bool guessed = d.Architrave == null || d.Architrave.Count == 0;
                double depth;
                if (!guessed && i < d.Architrave.Count) depth = d.Architrave[i];
                else if (!guessed) { var g = d.Architrave; double rise = g.Count > 1 ? g[^1] - g[^2] : 15; depth = g[^1] + rise * (i - g.Count + 1); }
                else depth = 20 + 15 * i;
                res.Add(new SurroundPiece
                {
                    Part = $"architrave step {i + 1}", Depth = depth, Guessed = guessed,
                    // from the step inside it (the opening's edge for the first) to this step's line: steps don't overlap
                    Ring = new List<Pt> { new Pt(-hw - o, 0), new Pt(-hw - o, H + o), new Pt(hw + o, H + o), new Pt(hw + o, 0), new Pt(hw + pi, 0), new Pt(hw + pi, H + pi), new Pt(-hw - pi, H + pi), new Pt(-hw - pi, 0) },
                });
            }
            double archOut = res.Count > 0 ? res.Max(p => p.Depth) : 0;
            List<Pt> Box((double u0, double u1, double z0, double z1) b) => new List<Pt> { new Pt(b.u0, b.z0), new Pt(b.u1, b.z0), new Pt(b.u1, b.z1), new Pt(b.u0, b.z1) };
            if (Sill != null) res.Add(new SurroundPiece { Part = "sill", Ring = Box(Sill.Value), Depth = d.Sill ?? 60, Guessed = d.Sill == null });
            if (Hood != null) res.Add(new SurroundPiece { Part = "hood", Ring = Box(Hood.Value), Depth = d.Hood ?? Math.Max(120, archOut + 40), Guessed = d.Hood == null });
            if (Pediment != null)
            {
                var p = Pediment.Value; double cu = (p.u0 + p.u1) / 2;
                List<Pt> ring;
                if (!p.curved) ring = new List<Pt> { new Pt(p.u0, p.z0), new Pt(p.u1, p.z0), new Pt(cu, p.z1) };
                else
                {
                    // a segmental pediment: the arc through both ends and the crown, in steps the family builder turns back into one arc
                    ring = new List<Pt> { new Pt(p.u0, p.z0), new Pt(p.u1, p.z0) };
                    var circ = OutlineProfile.Circle(new Pt(p.u1, p.z0), new Pt(cu, p.z1), new Pt(p.u0, p.z0));
                    if (circ == null) ring.Add(new Pt(cu, p.z1));
                    else
                    {
                        var (c, r) = circ.Value;
                        double a0 = Math.Atan2(p.z0 - c.Y, p.u1 - c.X), a1 = Math.Atan2(p.z0 - c.Y, p.u0 - c.X);
                        if (a1 < a0) a1 += 2 * Math.PI;
                        int n = Math.Max(8, (int)(r * (a1 - a0) / 20));
                        for (int k = 1; k < n; k++) { double t = a0 + (a1 - a0) * k / n; ring.Add(new Pt(c.X + r * Math.Cos(t), c.Y + r * Math.Sin(t))); }
                    }
                }
                res.Add(new SurroundPiece { Part = p.curved ? "pediment (segmental)" : "pediment (triangular)", Ring = ring, Depth = d.Pediment ?? Math.Max(100, archOut + 30), Guessed = d.Pediment == null });
            }
            if (Keystone != null) res.Add(new SurroundPiece { Part = "keystone", Ring = Box(Keystone.Value), Depth = d.Keystone ?? archOut + 30, Guessed = d.Keystone == null });
            return res;
        }
    }

    public static class Surrounds
    {
        /// <summary>One design per window that has surround items, windows with the same design (to 10 mm) together.</summary>
        public static List<SurroundDesign> FromMap(FacadeMapResult map)
        {
            string N(double v) => Math.Round(v / 10).ToString(CultureInfo.InvariantCulture);
            var byKey = new Dictionary<string, SurroundDesign>();
            foreach (var w in map.Windows)
            {
                var mine = map.Items.Where(i => i.Window == w.Index).ToList();
                double cu = w.Cu, z0 = w.Z0;
                (double, double, double, double) Rel(FacadeItem i) => (i.U0 - cu, i.U1 - cu, i.Z0 - z0, i.Z1 - z0);
                var d = new SurroundDesign { W = w.W, H = w.H };
                var arch = mine.FirstOrDefault(i => i.Kind.StartsWith("architrave"));
                if (arch != null) d.Steps = arch.Offsets?.Where(x => x > 10).ToList() ?? (arch.Size.TryGetValue("width", out var aw) && aw > 10 ? new List<double> { aw } : new List<double>());
                var sill = mine.FirstOrDefault(i => i.Kind == "sill"); if (sill != null) d.Sill = Rel(sill);
                var hood = mine.FirstOrDefault(i => i.Kind.StartsWith("hood")); if (hood != null) d.Hood = Rel(hood);
                var key = mine.FirstOrDefault(i => i.Kind == "keystone"); if (key != null) d.Keystone = Rel(key);
                var ped = mine.FirstOrDefault(i => i.Kind.StartsWith("pediment"));
                if (ped != null) { var r = Rel(ped); d.Pediment = (!ped.Kind.Contains("triangular"), r.Item1, r.Item2, r.Item3, r.Item4); }
                if (!d.HasAnything) continue;
                string Box((double a, double b, double c, double e)? x) => x == null ? "-" : $"{N(x.Value.a)},{N(x.Value.b)},{N(x.Value.c)},{N(x.Value.e)}";
                d.Key = $"{N(d.W)}x{N(d.H)}|{string.Join(",", d.Steps.Select(N))}|{Box(d.Sill)}|{Box(d.Hood)}|{Box(d.Keystone)}|" +
                        (d.Pediment == null ? "-" : $"{(d.Pediment.Value.curved ? "c" : "t")}{N(d.Pediment.Value.u0)},{N(d.Pediment.Value.u1)},{N(d.Pediment.Value.z0)},{N(d.Pediment.Value.z1)}");
                if (!byKey.TryGetValue(d.Key, out var same)) byKey[d.Key] = same = d;
                same.Windows.Add((w.Index, w.U0, w.U1, w.Z0, w.Z1));
            }
            return byKey.Values.OrderByDescending(x => x.Windows.Count).ToList();
        }
    }
}
