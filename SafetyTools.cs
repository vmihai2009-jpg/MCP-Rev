// 1.66.0: safety and token savers from the peer Revit MCP servers (bimwright's rollback-on-warning and checkpoints,
// Sutra's code mode and gated C# scripts), written for this add-in:
//   WarningGuard   undo_if_new_warnings on any write tool: the call is one undo step, undone if Revit warns more than that
//   ToolGroups     tool_groups: the lean tool list's catalogue (tools/list shows only the core; the rest run through tool_run)
//   checkpoint     a dated copy of the saved model before a big run, to go back to
//   send_code      a one-off C# script, compiled here and run only after the user says Yes in Revit
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace BarrGazetas.RevitMcp
{
    /// <summary>Wraps one write tool call in a TransactionGroup when it asks for undo_if_new_warnings.</summary>
    internal sealed class WarningGuard
    {
        public const string Arg = "undo_if_new_warnings";
        private Document _doc;
        private TransactionGroup _group;
        private HashSet<string> _before;
        private int _allowed;
        private string _tool;

        public static WarningGuard Start(UIApplication app, string tool, JsonObject args)
        {
            if (!(Args.Dbl(args, Arg) is double max) || BatchTool.NotInBatch.Contains(tool) || tool == "send_code") return null;
            var doc = app?.ActiveUIDocument?.Document;
            if (doc == null || doc.IsReadOnly || doc.IsModifiable) return null;
            var g = new WarningGuard { _doc = doc, _allowed = (int)Math.Max(0, max), _tool = tool, _before = Keys(doc) };
            g._group = new TransactionGroup(doc, "MCP: " + tool);
            g._group.Start();
            return g;
        }

        private static HashSet<string> Keys(Document doc) => new HashSet<string>(doc.GetWarnings().Select(w =>
            w.GetDescriptionText() + " | " + string.Join(",", w.GetFailingElements().Concat(w.GetAdditionalElements()).Select(i => i.Value).OrderBy(i => i))));

        public void Abandon()
        {
            try { if (_group.HasStarted() && !_group.HasEnded()) _group.RollBack(); } catch { }
        }

        public void Finish()
        {
            if (!_group.HasStarted() || _group.HasEnded()) return;
            var added = Keys(_doc).Where(k => !_before.Contains(k)).ToList();
            if (added.Count > _allowed)
            {
                _group.RollBack();
                throw new InvalidOperationException($"Undone: {_tool} left {added.Count} new Revit warning(s), more than {Arg} = {_allowed}. Nothing was kept. The warnings (element ids after |): " +
                                                    string.Join(" ;; ", added.Take(10)) + (added.Count > 10 ? $" ;; and {added.Count - 10} more" : ""));
            }
            _group.Assimilate();
        }
    }

    /// <summary>tool_groups, and which tools a lean tool list still shows.</summary>
    internal static class ToolGroups
    {
        /// <summary>Listed in every mode. Everything else is one tool_groups call away and runs through tool_run.</summary>
        public static readonly HashSet<string> Core = new HashSet<string>(StringComparer.Ordinal)
        {
            "tool_groups", "get_model_info", "get_warnings", "get_selection", "get_elements", "query_elements", "get_element_parameters", "list_levels", "list_views",
            "select_elements", "view_image", "batch", "survey_run", "survey_fidelity", "fidelity_dashboard", "facade_guide", "wall_face_probe", "checkpoint", "save_model",
        };

        private static string GroupOf(string name) { int i = name.IndexOf('_'); return i > 0 ? name.Substring(0, i) : name; }

        public static ToolInfo Make(Func<List<ToolInfo>> own, Func<McpSettings> settings, Action<McpSettings> save) => new ToolInfo
        {
            Name = "tool_groups",
            Description = "The catalogue of this add-in's tools, by group (the word before the first _): with no arguments, the groups and their tool names; group: one group's tools with what they do; " +
                          "tool: one tool's full description and arguments. Run any of them with tool_run {tool, arguments}. lean: true lists only the core tools from the next connection " +
                          "(saves reading ~200 tool descriptions every session), false lists all again.",
            InputSchema = ProbeTools.Schema(
                ("group", ProbeTools.P("string", "A group's name, e.g. facade, survey, dwg"), false),
                ("tool", ProbeTools.P("string", "A tool's name"), false),
                ("lean", ProbeTools.P("boolean", "Switch the lean tool list on (true) or off (false); takes effect when Claude reconnects"), false)),
            Invoke = args =>
            {
                var tools = own().ToList();
                var s = settings();
                object answer;
                if (Args.Bool(args, "lean") is bool lean)
                {
                    s.LeanToolList = lean;
                    save(s);
                    answer = new { lean, note = lean ? $"Only {Core.Count} core tools are listed from the next connection; find the rest here and run them with tool_run." : "Every tool is listed again from the next connection." };
                }
                else if (Args.Str(args, "tool") is string tn)
                {
                    var t = tools.FirstOrDefault(x => x.Name == tn) ?? throw new ArgumentException($"No tool \"{tn}\". Call tool_groups with no arguments for the list.");
                    answer = new { name = t.Name, writes = t.Write, listed = !t.Hidden, description = t.Description, arguments = t.InputSchema, run_with = "tool_run {tool, arguments}" };
                }
                else if (Args.Str(args, "group") is string gn)
                {
                    var g = tools.Where(t => GroupOf(t.Name).Equals(gn, StringComparison.OrdinalIgnoreCase)).ToList();
                    if (g.Count == 0) throw new ArgumentException($"No group \"{gn}\".");
                    answer = new { group = gn, tools = g.Select(t => new { name = t.Name, writes = t.Write, does = t.Description }), next = "tool: <name> for its arguments, then tool_run." };
                }
                else
                    answer = new
                    {
                        lean = s.LeanToolList,
                        groups = tools.GroupBy(t => GroupOf(t.Name)).OrderBy(g => g.Key).Select(g => new { group = g.Key, tools = g.Select(t => t.Name) }),
                        next = "group: <name> for what each does, tool: <name> for its arguments, tool_run to run one.",
                    };
                return Task.FromResult(JsonSerializer.Serialize(answer));
            },
        };
    }

    internal static class SafetyTools
    {
        public static IEnumerable<RevitTool> All()
        {
            yield return new RevitTool
            {
                Name = "checkpoint",
                Write = true,
                Description = "A save point before a big run (survey_run, a facade pass, a rebuild): saves the model, then copies the file to <model folder>\\<model name>_checkpoints\\<date time> <label>.rvt. " +
                              "action list shows them. To go back, the user opens a checkpoint in Revit (a workshared one with Detach). Keeps the newest keep (default 10). " +
                              "Any write tool also takes undo_if_new_warnings: N, which makes the call one undo step and undoes it if it leaves more than N new Revit warnings.",
                InputSchema = ProbeTools.Schema(
                    ("action", ProbeTools.P("string", "save (default) or list"), false),
                    ("label", ProbeTools.P("string", "A word or two for the file name, e.g. before survey_run"), false),
                    ("keep", ProbeTools.P("integer", "How many checkpoints to keep (default 10)"), false)),
                Run = (app, a) => Checkpoint(app, a),
            };

            yield return new RevitTool
            {
                Name = "send_code",
                Write = true,
                Description = "Run a one-off C# script in Revit, for a fix no tool covers. The code is the body of object Run(UIApplication app, Document doc, List<string> log): use doc, add lines to log, return a result " +
                              "(numbers, text, lists, anonymous objects; lengths are Revit feet, 304.8 mm). A transaction is already open (don't start one). usings: System, System.Linq, System.Collections.Generic, Autodesk.Revit.DB, Autodesk.Revit.UI. " +
                              "It compiles first (errors come back with line numbers), then Revit shows the user the script and asks Yes / No: it only runs on Yes. dry_run: run, report, undo. " +
                              "Each script is kept in the add-in's scripts folder. Prefer the tools: a script is for what they can't do, and what the user would want to see first.",
                InputSchema = ProbeTools.Schema(
                    ("code", ProbeTools.P("string", "The method body (C#)"), true),
                    ("title", ProbeTools.P("string", "What it does, in a few words (shown to the user and in the undo list)"), true),
                    ("dry_run", ProbeTools.P("boolean", "Run it, report, undo everything (default false)"), false)),
                Run = (app, a) => SendCode(app, a),
            };
        }

        // ---------------------------------------------------------------- checkpoint

        private static object Checkpoint(UIApplication app, JsonObject a)
        {
            var doc = app?.ActiveUIDocument?.Document ?? throw new NoDocumentException("No Revit project is open.");
            if (string.IsNullOrEmpty(doc.PathName) || !File.Exists(doc.PathName))
                throw new InvalidOperationException("The model has never been saved: ask the user to save it once (File > Save As), then try again.");
            string folder = Path.Combine(Path.GetDirectoryName(doc.PathName), Path.GetFileNameWithoutExtension(doc.PathName) + "_checkpoints");
            int keep = Math.Max(1, Args.Int(a, "keep", 10));
            List<FileInfo> Existing() => Directory.Exists(folder) ? new DirectoryInfo(folder).GetFiles("*.rvt").OrderByDescending(f => f.LastWriteTimeUtc).ToList() : new List<FileInfo>();

            if ((Args.Str(a, "action") ?? "save").Equals("list", StringComparison.OrdinalIgnoreCase))
                return new { folder, checkpoints = Existing().Select(f => new { file = f.Name, saved = f.LastWriteTime.ToString("yyyy-MM-dd HH:mm"), mb = Math.Round(f.Length / 1048576.0, 1) }) };

            if (doc.IsModifiable) throw new InvalidOperationException("Another change is still open in Revit. Try again when it is finished.");
            if (doc.IsReadOnly) throw new InvalidOperationException("The model is read-only, so it can't be saved.");
            doc.Save();
            Directory.CreateDirectory(folder);
            string label = string.Concat((Args.Str(a, "label") ?? "checkpoint").Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '-' : c)).Trim();
            if (label.Length > 40) label = label.Substring(0, 40);
            string target = Path.Combine(folder, $"{DateTime.Now:yyyy-MM-dd HHmm} {label}.rvt");
            File.Copy(doc.PathName, target, true);
            var removed = new List<string>();
            foreach (var old in Existing().Skip(keep)) try { old.Delete(); removed.Add(old.Name); } catch { }
            return new
            {
                saved = target,
                workshared = doc.IsWorkshared,
                removed_old = removed,
                to_go_back = doc.IsWorkshared ? "Open the checkpoint in Revit with Detach from Central, then save it where it should live." : "Close this model and open the checkpoint (or copy it over the model).",
            };
        }

        // ---------------------------------------------------------------- send_code

        private const string Head = "using System;\nusing System.Linq;\nusing System.Collections.Generic;\nusing Autodesk.Revit.DB;\nusing Autodesk.Revit.UI;\n" +
                                    "public static class McpScript\n{\n    public static object Run(UIApplication app, Document doc, List<string> log)\n    {\n";
        private const int HeadLines = 9;

        private static object SendCode(UIApplication app, JsonObject a)
        {
            var doc = app?.ActiveUIDocument?.Document ?? throw new NoDocumentException("No Revit project is open.");
            string code = Args.Str(a, "code") ?? throw new ArgumentException("code is needed.");
            string title = Args.Str(a, "title") ?? "script";
            bool dry = Args.Bool(a, "dry_run") == true;
            if (doc.IsReadOnly) throw new InvalidOperationException("This project is read-only.");
            if (doc.IsModifiable) throw new InvalidOperationException("Another change is still open in Revit. Try again when it is finished.");
            string src = Head + code + (code.Contains("return") ? "" : "\n        return null;") + "\n    }\n}\n";

            // kept for the record whether it runs or not
            string folder = Path.Combine(McpSettings.Folder, "scripts");
            string file = null;
            try { Directory.CreateDirectory(folder); file = Path.Combine(folder, $"{DateTime.Now:yyyy-MM-dd HHmmss}.cs"); File.WriteAllText(file, "// " + title + "\n" + src); } catch { }

            MethodInfo run;
            try { run = Compile(src, out var errors); if (run == null) return new { compiled = false, errors, note = $"Line numbers count from the first line of code (the add-in adds {HeadLines} lines above it)." }; }
            catch (Exception ex) when (ex is FileNotFoundException || ex is FileLoadException || ex is TypeLoadException)
            { throw new InvalidOperationException("The C# compiler that ships with this add-in could not be loaded in this Revit (" + ex.Message + "). Use the tools instead."); }

            string shown = code.Length > 1800 ? code.Substring(0, 1800) + "\n..." : code;
            var answer = System.Windows.MessageBox.Show(
                $"Claude wants to run this script in the open model{(dry ? " (a dry run: undone afterwards)" : "")}:\n\n{title}\n\n{shown}\n\nRun it? It is one undo step (Ctrl+Z).",
                "Barr Gazetas MCP: run a script?", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Warning, System.Windows.MessageBoxResult.No);
            if (answer != System.Windows.MessageBoxResult.Yes)
                return new { ran = false, reason = "The user said No in Revit. Don't ask again for the same script; ask the user what they want instead.", kept_as = file };

            var log = new List<string>();
            object result;
            using (var g = new TransactionGroup(doc, "MCP: " + title))
            {
                g.Start();
                using (var t = new Transaction(doc, "MCP: " + title))
                {
                    t.Start();
                    try { result = run.Invoke(null, new object[] { app, doc, log }); }
                    catch (TargetInvocationException ex)
                    {
                        if (t.HasStarted() && !t.HasEnded()) t.RollBack();
                        g.RollBack();
                        throw new InvalidOperationException("The script failed and was undone: " + (ex.InnerException?.Message ?? ex.Message) + (log.Count > 0 ? " | log: " + string.Join(" / ", log.Take(20)) : ""));
                    }
                    if (dry) t.RollBack();
                    else if (t.Commit() != TransactionStatus.Committed) { g.RollBack(); throw new InvalidOperationException("Revit refused the script's changes and undid them."); }
                }
                if (dry) g.RollBack(); else g.Assimilate();
            }
            JsonNode res;
            try { res = result == null ? null : JsonSerializer.SerializeToNode(result); } catch { res = JsonValue.Create(result.ToString()); }
            return new { ran = true, dry_run = dry, result = res, log, kept_as = file };
        }

        // Roslyn sits in its own method so a Revit that can't load it fails here, not when the tool list is built.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static MethodInfo Compile(string src, out List<string> errors)
        {
            var refs = AppDomain.CurrentDomain.GetAssemblies()
                .Where(x => !x.IsDynamic && !string.IsNullOrEmpty(x.Location) && File.Exists(x.Location))
                .GroupBy(x => x.GetName().Name).Select(g => g.OrderByDescending(x => x.GetName().Version).First())
                .Select(x => (Microsoft.CodeAnalysis.MetadataReference)Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(x.Location)).ToList();
            var comp = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create("McpScript_" + Guid.NewGuid().ToString("N"),
                new[] { Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(src) }, refs,
                new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary));
            using (var ms = new MemoryStream())
            {
                var r = comp.Emit(ms);
                errors = r.Diagnostics.Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).Take(20).Select(d =>
                {
                    var pos = d.Location.GetLineSpan().StartLinePosition;
                    return $"line {pos.Line + 1 - HeadLines}, col {pos.Character + 1}: {d.GetMessage()}";
                }).ToList();
                if (!r.Success) return null;
                return Assembly.Load(ms.ToArray()).GetType("McpScript")?.GetMethod("Run");
            }
        }
    }
}
