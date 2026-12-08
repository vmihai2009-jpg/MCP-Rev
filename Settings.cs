using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace BarrGazetas.RevitMcp
{
    /// <summary>The user's choices, in %AppData%\BarrGazetas\MCP\settings.json. A damaged file falls back to the defaults.</summary>
    internal sealed class McpSettings
    {
        public const int DefaultPort = 48884;

        public int Port { get; set; } = DefaultPort;
        /// <summary>Turn the server on when Revit starts.</summary>
        public bool AutoStart { get; set; }
        /// <summary>Refuse every tool that changes the model.</summary>
        public bool ReadOnly { get; set; }
        /// <summary>Keep a line per call in the log file (tool, time taken, sizes; never the content).</summary>
        public bool LogCalls { get; set; } = true;
        /// <summary>1.66.0: tools/list shows only the core tools; the rest are found with tool_groups and run with tool_run (saves tokens every session).</summary>
        public bool LeanToolList { get; set; }
        /// <summary>The Connect window has been shown once, after the first switch-on.</summary>
        public bool Introduced { get; set; }
        /// <summary>Where the Updater looks for BGMCP-x.y.z.zip; empty means Downloads.</summary>
        public string UpdatesFolder { get; set; }
        /// <summary>Show "Update ready" on the ribbon when a newer zip is waiting there.</summary>
        public bool CheckAtStartup { get; set; } = true;
        /// <summary>survey_fidelity's pass gate (mm and %); edit settings.json to tune it.</summary>
        public Survey.FidelityGate FidelityGate { get; set; } = new Survey.FidelityGate();

        [System.Text.Json.Serialization.JsonIgnore]
        public string Updates => string.IsNullOrWhiteSpace(UpdatesFolder) ? Updater.DefaultUpdates : UpdatesFolder;

        public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BarrGazetas", "MCP");
        public static string FilePath => Path.Combine(Folder, "settings.json");

        private static readonly JsonSerializerOptions Json = Frozen(new JsonSerializerOptions
        {
            WriteIndented = true,
            TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
        });

        private static JsonSerializerOptions Frozen(JsonSerializerOptions o) { o.MakeReadOnly(); return o; }

        public static McpSettings Load()
        {
            McpSettings s = null;
            try { if (File.Exists(FilePath)) s = JsonSerializer.Deserialize<McpSettings>(File.ReadAllText(FilePath), Json); }
            catch { /* fall back to the defaults */ }
            s = s ?? new McpSettings();
            if (s.Port <= 1023 || s.Port > 65535) s.Port = DefaultPort;
            // For IT: a machine-wide port without touching each user's file.
            if (int.TryParse(Environment.GetEnvironmentVariable("BG_REVIT_MCP_PORT"), out int p) && p > 1023 && p < 65536) s.Port = p;
            return s;
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Folder);
                string temp = FilePath + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(this, Json));
                File.Move(temp, FilePath, true);
            }
            catch { /* settings that cannot be saved must never stop the add-in */ }
        }
    }

    /// <summary>
    /// What was called, how long it took and how big the answer was: the last few hundred in memory for the
    /// Connect window, and a line each in mcp-log.jsonl for working out what the assistant costs and saves.
    /// Arguments and answers themselves are not recorded.
    /// </summary>
    internal sealed class CallLog
    {
        private readonly object _gate = new object();
        private readonly LinkedList<CallRecord> _recent = new LinkedList<CallRecord>();
        private const int Keep = 300;
        private const long MaxBytes = 5 * 1024 * 1024;

        public Func<bool> Enabled = () => true;

        public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BarrGazetas", "MCP");
        public static string FilePath => Path.Combine(Folder, "mcp-log.jsonl");

        public void Add(CallRecord r)
        {
            lock (_gate)
            {
                _recent.AddFirst(r);
                while (_recent.Count > Keep) _recent.RemoveLast();
                if (!Enabled()) return;
                try
                {
                    Directory.CreateDirectory(Folder);
                    var file = new FileInfo(FilePath);
                    if (file.Exists && file.Length > MaxBytes) File.Move(FilePath, Path.Combine(Folder, "mcp-log.old.jsonl"), true);
                    File.AppendAllText(FilePath, JsonSerializer.Serialize(new
                    {
                        t = r.When.ToString("yyyy-MM-ddTHH:mm:ss"), tool = r.Tool, provider = r.Provider, ms = r.Ms, ok = r.Ok,
                        argChars = r.ArgChars, resultChars = r.ResultChars, job = r.Job, error = r.Error,
                    }) + Environment.NewLine);
                }
                catch { /* a log that cannot be written is not worth a failed call */ }
            }
            if (r.Write) Replay(r);
        }

        // ---- crash replay log: every write call with its arguments, one file per hour, the last ReplayHours kept ----
        public static string ReplayFolder => Path.Combine(Folder, "replay");
        public const int ReplayHours = 3;
        private const int ReplayResultChars = 6000;
        /// <summary>The active model's title, set on Revit's thread before each write tool runs.</summary>
        public static volatile string ActiveDoc;
        private static readonly object ReplayGate = new object();

        private static void Replay(CallRecord r)
        {
            try
            {
                lock (ReplayGate)
                {
                    Directory.CreateDirectory(ReplayFolder);
                    var now = r.When;
                    string file = Path.Combine(ReplayFolder, $"replay-{now:yyyyMMdd-HH}.jsonl");
                    string res = r.Result == null ? null : (r.Result.Length > ReplayResultChars ? r.Result.Substring(0, ReplayResultChars) + "..." : r.Result);
                    File.AppendAllText(file, JsonSerializer.Serialize(new
                    {
                        t = now.ToString("yyyy-MM-ddTHH:mm:ss"), doc = ActiveDoc, tool = r.Tool, provider = r.Provider, ok = r.Ok, ms = r.Ms, job = r.Job,
                        error = r.Error, args = r.Args, result = res,
                    }) + Environment.NewLine);
                    foreach (var old in Directory.GetFiles(ReplayFolder, "replay-*.jsonl"))
                        if (File.GetLastWriteTime(old) < now.AddHours(-ReplayHours)) File.Delete(old);
                }
            }
            catch { /* never a reason to fail a call */ }
        }

        /// <summary>replay_log: the kept write calls, oldest first, filtered.</summary>
        public static string ReplayQuery(System.Text.Json.Nodes.JsonObject a)
        {
            string since = (a?["since"] as System.Text.Json.Nodes.JsonValue)?.ToString();
            string tool = (a?["tool"] as System.Text.Json.Nodes.JsonValue)?.ToString();
            string doc = (a?["doc"] as System.Text.Json.Nodes.JsonValue)?.ToString();
            bool full = (a?["full"] as System.Text.Json.Nodes.JsonValue)?.TryGetValue(out bool fb) == true && fb;
            int limit = 200, offset = 0;
            if ((a?["limit"] as System.Text.Json.Nodes.JsonValue)?.TryGetValue(out int l) == true) limit = Math.Max(1, l);
            if ((a?["offset"] as System.Text.Json.Nodes.JsonValue)?.TryGetValue(out int o) == true) offset = Math.Max(0, o);
            var rows = new List<System.Text.Json.Nodes.JsonNode>();
            lock (ReplayGate)
            {
                if (Directory.Exists(ReplayFolder))
                    foreach (var f in Directory.GetFiles(ReplayFolder, "replay-*.jsonl").OrderBy(x => x))
                        foreach (var line in File.ReadLines(f))
                        {
                            System.Text.Json.Nodes.JsonObject e;
                            try { e = System.Text.Json.Nodes.JsonNode.Parse(line) as System.Text.Json.Nodes.JsonObject; } catch { continue; }
                            if (e == null) continue;
                            string t = e["t"]?.ToString() ?? "";
                            if (since != null && string.CompareOrdinal(t, since) < 0) continue;
                            if (tool != null && e["tool"]?.ToString() != tool) continue;
                            if (doc != null && (e["doc"]?.ToString() ?? "").IndexOf(doc, StringComparison.OrdinalIgnoreCase) < 0) continue;
                            if (!full)
                                foreach (var k in new[] { "args", "result" })
                                    if (e[k]?.ToString() is string s && s.Length > 300) e[k] = s.Substring(0, 300) + "...";
                            rows.Add(e);
                        }
            }
            var page = new System.Text.Json.Nodes.JsonArray();
            foreach (var e in rows.Skip(offset).Take(limit)) page.Add(e.DeepClone());
            return new System.Text.Json.Nodes.JsonObject
            {
                ["folder"] = ReplayFolder, ["keptHours"] = ReplayHours, ["total"] = rows.Count, ["offset"] = offset, ["entries"] = page,
                ["next"] = rows.Count > offset + limit ? $"offset {offset + limit}" : null,
            }.ToJsonString();
        }

        public List<CallRecord> Recent(int count)
        {
            lock (_gate) return _recent.Take(count).ToList();
        }

        /// <summary>Calls, failures and characters sent back since Revit started.</summary>
        public (int Calls, int Failed, long ResultChars) Totals()
        {
            lock (_gate) return (_recent.Count, _recent.Count(r => !r.Ok), _recent.Sum(r => (long)r.ResultChars));
        }
    }
}
