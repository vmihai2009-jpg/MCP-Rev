// 1.14.3: a measured survey is the existing building, so everything the tools make belongs in the survey's phase
// ("Existing"). Revit gives an element made through the API the project's latest phase ("New Construction"), which
// put the facade relief, the floor steps and anything else the tools made in the proposed scheme. Every write tool
// call now runs inside PhaseKeeper.Track: the elements Revit reports as added are put in the survey's phase after it.
using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;

namespace BarrGazetas.RevitMcp
{
    internal static class PhaseKeeper
    {
        /// <summary>The survey's phase: one called "Existing", else the one most walls were created in, else the first.</summary>
        internal static Phase SurveyPhase(Document doc)
        {
            var phases = doc.Phases.Cast<Phase>().ToList();
            if (phases.Count == 0) return null;
            var named = phases.FirstOrDefault(p => p.Name.Equals("Existing", StringComparison.OrdinalIgnoreCase));
            if (named != null) return named;
            var byWalls = new FilteredElementCollector(doc).OfClass(typeof(Wall))
                .Select(w => w.get_Parameter(BuiltInParameter.PHASE_CREATED)?.AsElementId())
                .Where(id => id != null && id != ElementId.InvalidElementId)
                .GroupBy(id => id.Value).OrderByDescending(g => g.Count()).Select(g => doc.GetElement(new ElementId(g.Key)) as Phase).FirstOrDefault();
            return byWalls ?? phases[0];
        }

        /// <summary>The building's own categories (not sketches, materials, cameras, links or annotation).</summary>
        internal static readonly HashSet<long> Building = new HashSet<long>(new[]
        {
            BuiltInCategory.OST_Walls, BuiltInCategory.OST_Floors, BuiltInCategory.OST_Roofs, BuiltInCategory.OST_Ceilings, BuiltInCategory.OST_Windows,
            BuiltInCategory.OST_Doors, BuiltInCategory.OST_GenericModel, BuiltInCategory.OST_Stairs, BuiltInCategory.OST_StairsRailing,
            BuiltInCategory.OST_Columns, BuiltInCategory.OST_StructuralColumns, BuiltInCategory.OST_StructuralFraming, BuiltInCategory.OST_CurtainWallPanels,
            BuiltInCategory.OST_CurtainWallMullions, BuiltInCategory.OST_Toposolid, BuiltInCategory.OST_Ramps, BuiltInCategory.OST_Casework,
            BuiltInCategory.OST_SpecialityEquipment, BuiltInCategory.OST_Parts, BuiltInCategory.OST_Site,
        }.Select(c => (long)c));

        internal static bool IsBuilding(Element e) => e?.Category != null && Building.Contains(e.Category.Id.Value);

        /// <summary>Puts these elements in the survey's phase (those that have a phase and aren't in it). Returns how many moved.</summary>
        internal static int Apply(Document doc, IEnumerable<ElementId> ids, List<string> notes = null)
        {
            var target = SurveyPhase(doc);
            if (target == null) return 0;
            var todo = ids.Select(id => doc.GetElement(id)).Where(e => e != null && !(e is ElementType) && IsBuilding(e))
                .Select(e => (e, p: e.get_Parameter(BuiltInParameter.PHASE_CREATED)))
                .Where(x => x.p != null && !x.p.IsReadOnly && x.p.AsElementId() != target.Id).ToList();
            if (todo.Count == 0) return 0;
            int moved = 0;
            var n = BuildTools.Tx.Run(doc, $"MCP: into the {target.Name} phase", () =>
            {
                foreach (var (e, p) in todo)
                    try { p.Set(target.Id); moved++; } catch { }
            });
            notes?.AddRange(n);
            return moved;
        }

        /// <summary>Watches a tool call: what it adds goes into the survey's phase when the call ends (unless movePhase is false),
        /// and (1.69.0) is fingerprinted so a later run of a builder can tell a piece edited since from one left as built (EditGuard).</summary>
        internal static Scope Track(UIApplication app, bool movePhase = true) => new Scope(app, movePhase);

        internal sealed class Scope : IDisposable
        {
            private readonly UIApplication _app;
            private readonly bool _movePhase;
            private readonly Dictionary<Document, HashSet<ElementId>> _added = new Dictionary<Document, HashSet<ElementId>>();
            /// <summary>Elements added, changed or deleted during the call (any document but families).</summary>
            public int Changes { get; private set; }
            /// <summary>Rebuilt pieces left out because an edited piece was kept in their place.</summary>
            public int TwinsRemoved { get; private set; }

            public Scope(UIApplication app, bool movePhase)
            {
                _app = app;
                _movePhase = movePhase;
                _app.Application.DocumentChanged += Changed;
            }

            private void Changed(object sender, DocumentChangedEventArgs e)
            {
                var doc = e.GetDocument();
                if (doc == null || doc.IsFamilyDocument) return;
                if (!_added.TryGetValue(doc, out var set)) _added[doc] = set = new HashSet<ElementId>();
                var added = e.GetAddedElementIds();
                foreach (var id in added) set.Add(id);
                Changes += added.Count + e.GetModifiedElementIds().Count + e.GetDeletedElementIds().Count;
            }

            public void Dispose()
            {
                _app.Application.DocumentChanged -= Changed;
                foreach (var kv in _added)
                    try
                    {
                        var doc = kv.Key;
                        if (kv.Value.Count == 0 || !doc.IsValidObject || doc.IsReadOnly) continue;
                        var live = kv.Value.Where(id => doc.GetElement(id) != null).ToList();
                        if (live.Count == 0) continue;
                        var target = _movePhase ? SurveyPhase(doc) : null;
                        BuildTools.Tx.Run(doc, "MCP: file what was built", () =>
                        {
                            var twins = EditGuard.Twins(doc, live);
                            if (twins.Count > 0) { try { doc.Delete(twins); TwinsRemoved += twins.Count; } catch { } live = live.Where(id => doc.GetElement(id) != null).ToList(); }
                            if (target != null)
                                foreach (var e in live.Select(id => doc.GetElement(id)).Where(e => e != null && !(e is ElementType) && IsBuilding(e)))
                                    try { var p = e.get_Parameter(BuiltInParameter.PHASE_CREATED); if (p != null && !p.IsReadOnly && p.AsElementId() != target.Id) p.Set(target.Id); } catch { }
                            EditGuard.Stamp(doc, live);
                        });
                    }
                    catch { /* never fail the tool call for this */ }
            }
        }
    }
}
