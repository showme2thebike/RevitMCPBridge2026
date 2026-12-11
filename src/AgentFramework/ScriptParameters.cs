using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace RevitMCPBridge2026.AgentFramework
{
    /// <summary>
    /// Inputs for library scripts (2026-12-11). A library script may open with a block of plain declarations under a
    /// comment line "// Parameters":
    ///     string viewName = "Site Plan";
    ///     double[] columns = { 0.0, 1.5 };
    ///     var trees = new[] { new { tag = "T-1", x = 0.0 }, };
    /// runSavedScript can then be given values for those names. Values are written into the script as C# LITERALS by
    /// this class only (strings escaped, numbers formatted here), so a caller can change the data a script works on
    /// and nothing else. The script's logic stays what the firm saved or accepted; the acceptance hash is still taken
    /// from the stored text. A script without the block behaves exactly as before.
    /// Pure text handling: no Revit, no network.
    /// </summary>
    public static class ScriptParameters
    {
        public sealed class Field { public string Name; public string Type; public string Default; }
        public sealed class Spec
        {
            public string Name; public string Type; public string Default; public string Comment;
            public int InitStart; public int InitEnd;                 // the initializer's span; InitEnd is the ';'
            public List<Field> Fields;                                // for Type == "rows"
        }

        private static readonly Regex Header = new Regex(@"^[ \t]*//[ \t]*Parameters[ \t]*\r?$", RegexOptions.Multiline | RegexOptions.IgnoreCase);
        private static readonly Regex Decl = new Regex(@"\G(string\[\]|double\[\]|int\[\]|bool\[\]|string|double|int|bool|var)[ \t]+([A-Za-z_][A-Za-z0-9_]*)[ \t]*=[ \t]*");
        private static readonly Regex RowsOpen = new Regex(@"^new\s*\[\s*\]\s*\{\s*new\s*\{");
        private static readonly Regex StringLit = new Regex(@"^""(?:[^""\\\r\n]|\\.)*""$");
        private static readonly Regex IntLit = new Regex(@"^-?\d+$");
        private static readonly Regex DoubleLit = new Regex(@"^-?(?:\d+\.\d*|\.\d+|\d+)(?:[eE][-+]?\d+)?[dD]?$");

        /// <summary>The declared inputs, in order. Empty when the script has no "// Parameters" block.</summary>
        public static List<Spec> Parse(string code)
        {
            var specs = new List<Spec>();
            if (string.IsNullOrEmpty(code)) return specs;
            var h = Header.Match(code);
            if (!h.Success) return specs;
            int pos = h.Index + h.Length;
            while (true)
            {
                int before = pos;
                pos = SkipTrivia(code, pos);
                var d = Decl.Match(code, pos);
                if (!d.Success) break;                                // first thing that is not a declaration ends the block
                int initStart = d.Index + d.Length;
                bool topComma;
                int end = FindEnd(code, initStart, out topComma);
                if (end < 0) break;
                string type = d.Groups[1].Value, init = code.Substring(initStart, end - initStart).Trim();
                Spec s = null;
                if (type == "var") { var f = RowFields(init); if (f != null) s = new Spec { Type = "rows", Fields = f }; }
                else if (!topComma) s = new Spec { Type = type };
                if (s == null) break;                                 // "var x = something else" or "int a = 1, b = 2": the body has begun
                if (specs.Any(x => x.Name == d.Groups[2].Value)) break;
                s.Name = d.Groups[2].Value; s.Default = init; s.InitStart = initStart; s.InitEnd = end;
                var tail = Regex.Match(code.Substring(end + 1), @"^[ \t]*//[ \t]*([^\r\n]*)");
                s.Comment = tail.Success ? tail.Groups[1].Value.Trim() : null;
                if (string.IsNullOrEmpty(s.Comment))                  // no note on the line: use the comment lines just above it
                {
                    var lead = string.Join(" ", code.Substring(before, pos - before).Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("//")).Select(l => l.TrimStart('/').Trim()));
                    if (lead.Length > 0) s.Comment = lead.Length > 400 ? lead.Substring(0, 400) : lead;
                }
                specs.Add(s);
                pos = end + 1 + (tail.Success ? tail.Length : 0);     // a note on this line belongs to this input, not the next
            }
            return specs;
        }

        /// <summary>The comment lines above the Parameters block: what the script does, in the author's words.</summary>
        public static string About(string code)
        {
            if (string.IsNullOrEmpty(code)) return "";
            var h = Header.Match(code);
            var head = h.Success ? code.Substring(0, h.Index) : "";
            var lines = head.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("//")).Select(l => l.TrimStart('/').Trim()).Where(l => l.Length > 0);
            var s = string.Join(" ", lines);
            return s.Length > 700 ? s.Substring(0, 700) : s;
        }

        /// <summary>What the chat is shown: one entry per input with its type, default and the author's note.</summary>
        public static JArray Describe(string code)
        {
            var arr = new JArray();
            foreach (var s in Parse(code))
            {
                var o = new JObject { ["name"] = s.Name, ["type"] = s.Type };
                if (s.Type == "rows") o["fields"] = new JArray(s.Fields.Select(f => new JObject { ["name"] = f.Name, ["type"] = f.Type }));
                else o["default"] = s.Default.Length > 160 ? s.Default.Substring(0, 160) : s.Default;
                if (!string.IsNullOrEmpty(s.Comment)) o["note"] = s.Comment;
                arr.Add(o);
            }
            return arr;
        }

        /// <summary>
        /// The script with the given values written in. Names not given keep the stored default. Returns null and sets
        /// <paramref name="error"/> (a message the chat can act on) for an unknown name or a value of the wrong kind.
        /// </summary>
        public static string Apply(string code, JObject values, out string error)
        {
            error = null;
            var specs = Parse(code);
            if (values == null || values.Count == 0) return code;
            if (specs.Count == 0) { error = "This script takes no inputs. Call runSavedScript with scriptId only."; return null; }
            var unknown = values.Properties().Select(p => p.Name).Where(n => specs.All(s => s.Name != n)).ToList();
            if (unknown.Count > 0) { error = "Unknown input" + (unknown.Count > 1 ? "s" : "") + " " + string.Join(", ", unknown) + ". This script takes: " + Summary(specs) + "."; return null; }
            var sb = new StringBuilder(code);
            foreach (var s in specs.OrderByDescending(x => x.InitStart))
            {
                var v = values[s.Name];
                if (v == null) continue;
                string lit;
                try { lit = Literal(s, v); }
                catch (FormatException ex) { error = "Input '" + s.Name + "': " + ex.Message; return null; }
                sb.Remove(s.InitStart, s.InitEnd - s.InitStart).Insert(s.InitStart, lit);
            }
            return sb.ToString();
        }

        public static string Summary(List<Spec> specs) => string.Join(", ", specs.Select(s =>
            s.Type == "rows" ? s.Name + " (rows of " + string.Join(", ", s.Fields.Select(f => f.Name + " " + f.Type)) + ")" : s.Name + " (" + s.Type + ")"));

        /// <summary>
        /// One line per runnable script for the chat's instructions, firm scripts first. Empty when there are none,
        /// in which case nothing about scripts is added to the prompt at all.
        /// </summary>
        public static string BuildIndex(JObject listResponse, int maxEntries = 40)
        {
            if (listResponse == null) return "";
            var lines = new List<string>();
            Action<JToken, bool> add = (arr, platform) =>
            {
                if (!(arr is JArray a)) return;
                foreach (var s in a)
                {
                    if (lines.Count >= maxEntries) return;
                    // No status filter: the server list already holds only what this firm may run (its own scripts in any
                    // state, a teammate's once shared, platform scripts it accepted). A script just saved is a draft.
                    string id = s["id"]?.ToString(), name = OneLine(s["name"]?.ToString(), 80);
                    if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name)) continue;
                    var desc = OneLine(s["description"]?.ToString(), 180);
                    string use = OneLine(s["use_when"]?.ToString(), 200), not = OneLine(s["not_when"]?.ToString(), 200);
                    lines.Add("- " + id + " | " + name + (desc.Length > 0 ? ": " + desc : "") +
                              (use.Length > 0 ? " USE WHEN: " + use : "") + (not.Length > 0 ? " NOT WHEN: " + not : ""));
                }
            };
            add(listResponse["scripts"], false);
            add(listResponse["platformScripts"], true);
            return string.Join("\n", lines);
        }

        /// <summary>The instruction block that carries the index. Empty index, empty block.</summary>
        public static string PromptBlock(string index)
        {
            if (string.IsNullOrWhiteSpace(index)) return "";
            return "\n\nSCRIPT LIBRARY (scripts already tested for this firm, listed as id | name: what it does):\n" + index +
                   "\nWhen a task matches one of these, run it with callMCPMethod method=runSavedScript, parameters {\"scriptId\":\"<id>\",\"inputs\":{...}} " +
                   "instead of writing a new script. Call it once with scriptId alone to see the inputs it takes; nothing runs on that call. " +
                   "Some scripts preview first: the first run reports what would change and changes nothing; if that report is right for the task, repeat the same call to apply it. " +
                   "If a preview says FIT: no, or a NOT WHEN applies, do not use that script. " +
                   "If nothing listed fits the task, or a library script returns an error you cannot fix by changing its inputs, write your own script with executeRevitScript as usual.\n";
        }

        /// <summary>
        /// One offer at the end of a task instead of a question after every script (2026-12-11). In five months the
        /// per-script question produced almost nothing reusable: it came dozens of times a session, most scripts only
        /// read the model, and a script saved as written is tied to one project's ids and names. This block rides the
        /// plugin's own part of the prompt so it only reaches builds that can run a script with inputs; the older rule
        /// in the shared master text is superseded by name until that text is retired.
        /// </summary>
        public const string KeepBlock =
            "\n\nSCRIPT KEEPING (this replaces the SCRIPT SAVE OFFER rule further down; that rule no longer applies):\n" +
            "- Never ask to save after an individual script.\n" +
            "- When a task the user asked for is finished and it took three or more scripts, offer ONCE, as the last sentence of your reply: " +
            "\"That took N scripts. Want me to keep a reusable version for next time?\" Do not offer for a one-off fix that only makes sense in this model, " +
            "never more than once for the same task, and if the user does not take it up, drop it.\n" +
            "- If the user says yes, write ONE clean script that does the whole task; do not save the last script as it was. In it: " +
            "(1) the first comment lines say what it does and when to use it; " +
            "(2) every value that belongs to this project (view and sheet names, type names, coordinates, text, lists of items) is declared at the top under a comment line that reads exactly \"// Parameters\", " +
            "one declaration per line, as string, int, double or bool, an array of those, or rows written as var name = new[] { new { field = value, ... }, }; " +
            "(3) no literal element ids: find elements by name, type or category; " +
            "(4) running it twice does not duplicate what it made; (5) it returns a short report of what it did.\n" +
            "- Prove that script before saving it: call executeRevitScript with the code and \"preview\": true, using this project's values. A preview runs the script, reports what it would do, and undoes every change, " +
            "so the work already in the model is not touched or duplicated. Never run it without preview at this step. If the preview fails, fix the script and preview again (three tries at most, then tell the user it could not be kept). " +
            "When the preview succeeds, call saveScript with the same code, a short name and one sentence on what it does. " +
            "It will be available to you by name in later sessions.\n";

        // ── preview ─────────────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>Identifies "this script with these inputs", so an apply can be tied to the preview that came before it.</summary>
        public static string RunKey(string scriptId, JToken inputs)
        {
            var text = (scriptId ?? "") + "|" + Canonical(inputs);
            using (var sha = System.Security.Cryptography.SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text))).Replace("-", "").ToLowerInvariant();
        }

        private static string Canonical(JToken t)
        {
            if (t == null || t.Type == JTokenType.Null) return "null";
            if (t is JObject o) return "{" + string.Join(",", o.Properties().OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => Quote(p.Name) + ":" + Canonical(p.Value))) + "}";
            if (t is JArray a) return "[" + string.Join(",", a.Select(Canonical)) + "]";
            if (t.Type == JTokenType.Integer || t.Type == JTokenType.Float) return ((double)t).ToString("R", CultureInfo.InvariantCulture);
            return t.ToString(Newtonsoft.Json.Formatting.None);
        }

        /// <summary>
        /// What the script itself said about suiting this model: "no" when its report has a line starting "FIT: no",
        /// "yes" for "FIT: yes", null when it did not say. A convention for library scripts, not a requirement.
        /// </summary>
        public static string FitOf(string resultJson)
        {
            string text;
            try { var o = JObject.Parse(resultJson ?? ""); text = (o["result"]?.ToString() ?? "") + "\n" + (o["error"]?.ToString() ?? ""); }
            catch { text = resultJson ?? ""; }
            var m = Regex.Match(text, @"^\s*FIT:\s*(yes|no)\b", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value.ToLowerInvariant() : null;
        }

        /// <summary>What a preview of a script written on the spot is followed by: nothing needs to run again.</summary>
        public const string AdhocPreviewHint = "The script ran cleanly. Do not run it again without preview unless the user asks for these changes to be made.";

        /// <summary>Labels a preview result so it cannot be read as a finished run.</summary>
        public static string MarkPreview(string resultJson, bool rolledBack, string applyHint = null)
        {
            JObject o;
            try { o = JObject.Parse(resultJson ?? ""); } catch { o = new JObject { ["success"] = false, ["error"] = "The preview returned something unreadable." }; }
            o["preview"] = true;
            if (!rolledBack)
            {
                o["success"] = false;
                o["error"] = "The preview could not be undone cleanly. Check the model and use Undo in Revit before continuing. " + (o["error"]?.ToString() ?? "");
                return o.ToString(Newtonsoft.Json.Formatting.None);
            }
            var fit = FitOf(resultJson);
            o["note"] = o["success"]?.Value<bool>() != true
                ? "PREVIEW ONLY. The script failed in preview. Nothing was changed in the model. Do not apply it; fix the inputs or write your own script."
                : fit == "no"
                    ? "PREVIEW ONLY. The script reports this model does not suit it (FIT: no). Nothing was changed. Do not apply it; write your own script for this task."
                    : "PREVIEW ONLY. Nothing was changed in the model; every change above was undone. " +
                      (applyHint ?? "If this is what the task needs, call runSavedScript again with the same scriptId and inputs to apply it.");
            return o.ToString(Newtonsoft.Json.Formatting.None);
        }

        // ── literals ────────────────────────────────────────────────────────────────────────────────────────────────

        private static string Literal(Spec s, JToken v)
        {
            if (s.Type == "rows")
            {
                if (!(v is JArray rows) || rows.Count == 0) throw new FormatException("give a list with at least one row. Each row has: " + string.Join(", ", s.Fields.Select(f => f.Name + " (" + f.Type + ")")) + ".");
                var sb = new StringBuilder("new[] {");
                foreach (var r in rows)
                {
                    if (!(r is JObject row)) throw new FormatException("each row must be an object with the fields " + string.Join(", ", s.Fields.Select(f => f.Name)) + ".");
                    var bad = row.Properties().Select(p => p.Name).FirstOrDefault(n => s.Fields.All(f => f.Name != n));
                    if (bad != null) throw new FormatException("no field named '" + bad + "'. Fields are: " + string.Join(", ", s.Fields.Select(f => f.Name + " (" + f.Type + ")")) + ".");
                    sb.Append("\n    new { ");
                    sb.Append(string.Join(", ", s.Fields.Select(f =>
                    {
                        var fv = row[f.Name];
                        try { return f.Name + " = " + (fv == null || fv.Type == JTokenType.Null ? f.Default : Scalar(f.Type, fv)); }
                        catch (FormatException ex) { throw new FormatException("field '" + f.Name + "': " + ex.Message); }
                    })));
                    sb.Append(" },");
                }
                return sb.Append("\n}").ToString();
            }
            if (s.Type.EndsWith("[]"))
            {
                var el = s.Type.Substring(0, s.Type.Length - 2);
                if (!(v is JArray items)) throw new FormatException("expected a list of " + el + " values.");
                return "new " + el + "[] { " + string.Join(", ", items.Select(i => Scalar(el, i))) + " }";
            }
            return Scalar(s.Type, v);
        }

        private static string Scalar(string type, JToken v)
        {
            switch (type)
            {
                case "string":
                    if (v.Type == JTokenType.String) return Quote((string)v);
                    if (v.Type == JTokenType.Integer || v.Type == JTokenType.Float) return Quote(((JValue)v).ToString(CultureInfo.InvariantCulture));
                    throw new FormatException("expected text.");
                case "bool":
                    if (v.Type == JTokenType.Boolean) return (bool)v ? "true" : "false";
                    throw new FormatException("expected true or false.");
                case "int":
                    if (v.Type == JTokenType.Integer || v.Type == JTokenType.Float)
                    {
                        double d = (double)v;
                        if (d == Math.Floor(d) && d >= int.MinValue && d <= int.MaxValue) return ((int)d).ToString(CultureInfo.InvariantCulture);
                    }
                    throw new FormatException("expected a whole number.");
                case "double":
                    if (v.Type == JTokenType.Integer || v.Type == JTokenType.Float)
                    {
                        double d = (double)v;
                        if (double.IsNaN(d) || double.IsInfinity(d)) throw new FormatException("expected a finite number.");
                        var t = d.ToString("R", CultureInfo.InvariantCulture);
                        return t.IndexOfAny(new[] { '.', 'E', 'e' }) < 0 ? t + ".0" : t;
                    }
                    throw new FormatException("expected a number.");
            }
            throw new FormatException("unsupported type " + type + ".");
        }

        /// <summary>A C# string literal that can hold any text: every character that could end or bend the literal is escaped.</summary>
        public static string Quote(string s)
        {
            var sb = new StringBuilder("\"");
            foreach (var c in s ?? "")
            {
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20 || c > 0x7E) sb.Append("\\u").Append(((int)c).ToString("X4"));
                        else sb.Append(c);
                        break;
                }
            }
            return sb.Append('"').ToString();
        }

        // ── scanning ────────────────────────────────────────────────────────────────────────────────────────────────

        private static string OneLine(string s, int max)
        {
            s = Regex.Replace(s ?? "", @"\s+", " ").Trim();
            return s.Length > max ? s.Substring(0, max) : s;
        }

        private static int SkipTrivia(string c, int i)
        {
            while (i < c.Length)
            {
                if (char.IsWhiteSpace(c[i])) { i++; continue; }
                if (i + 1 < c.Length && c[i] == '/' && c[i + 1] == '/') { while (i < c.Length && c[i] != '\n') i++; continue; }
                if (i + 1 < c.Length && c[i] == '/' && c[i + 1] == '*') { int e = c.IndexOf("*/", i + 2, StringComparison.Ordinal); if (e < 0) return c.Length; i = e + 2; continue; }
                break;
            }
            return i;
        }

        /// <summary>Index just past the string, char or comment starting at i, or i when none starts there.</summary>
        private static int SkipOpaque(string c, int i)
        {
            char ch = c[i];
            if (ch == '@' && i + 1 < c.Length && c[i + 1] == '"')
            {
                i += 2;
                while (i < c.Length) { if (c[i] == '"') { if (i + 1 < c.Length && c[i + 1] == '"') { i += 2; continue; } return i + 1; } i++; }
                return c.Length;
            }
            if (ch == '"' || ch == '\'')
            {
                int j = i + 1;
                while (j < c.Length) { if (c[j] == '\\') { j += 2; continue; } if (c[j] == ch) return j + 1; if (c[j] == '\n') return j; j++; }
                return c.Length;
            }
            if (ch == '/' && i + 1 < c.Length && c[i + 1] == '/') { while (i < c.Length && c[i] != '\n') i++; return i; }
            if (ch == '/' && i + 1 < c.Length && c[i + 1] == '*') { int e = c.IndexOf("*/", i + 2, StringComparison.Ordinal); return e < 0 ? c.Length : e + 2; }
            return i;
        }

        /// <summary>The ';' that ends the statement whose initializer starts at <paramref name="i"/>, or -1.</summary>
        private static int FindEnd(string c, int i, out bool topComma)
        {
            topComma = false; int depth = 0;
            while (i < c.Length)
            {
                int j = SkipOpaque(c, i);
                if (j != i) { i = j; continue; }
                char ch = c[i];
                if (ch == '(' || ch == '[' || ch == '{') depth++;
                else if (ch == ')' || ch == ']' || ch == '}') { depth--; if (depth < 0) return -1; }
                else if (ch == ',' && depth == 0) topComma = true;
                else if (ch == ';' && depth == 0) return i;
                i++;
            }
            return -1;
        }

        /// <summary>Field names and kinds from the first row of "new[] { new { a = 1, b = "x" }, ... }", or null when the text is anything else.</summary>
        private static List<Field> RowFields(string init)
        {
            var m = RowsOpen.Match(init);
            if (!m.Success) return null;
            int start = m.Index + m.Length, i = start, depth = 0, partStart = start;
            var parts = new List<string>();
            while (i < init.Length)
            {
                int j = SkipOpaque(init, i);
                if (j != i) { i = j; continue; }
                char ch = init[i];
                if (ch == '(' || ch == '[' || ch == '{') depth++;
                else if (ch == ')' || ch == ']') depth--;
                else if (ch == '}') { if (depth == 0) { parts.Add(init.Substring(partStart, i - partStart)); break; } depth--; }
                else if (ch == ',' && depth == 0) { parts.Add(init.Substring(partStart, i - partStart)); partStart = i + 1; }
                i++;
            }
            if (i >= init.Length) return null;
            var fields = new List<Field>();
            foreach (var p in parts.Select(x => x.Trim()).Where(x => x.Length > 0))
            {
                var fm = Regex.Match(p, @"^([A-Za-z_][A-Za-z0-9_]*)\s*=\s*(.+)$", RegexOptions.Singleline);
                if (!fm.Success) return null;
                string lit = fm.Groups[2].Value.Trim(), type =
                    StringLit.IsMatch(lit) ? "string" : (lit == "true" || lit == "false") ? "bool" : IntLit.IsMatch(lit) ? "int" : DoubleLit.IsMatch(lit) ? "double" : null;
                if (type == null || fields.Any(f => f.Name == fm.Groups[1].Value)) return null;
                fields.Add(new Field { Name = fm.Groups[1].Value, Type = type, Default = lit });
            }
            return fields.Count > 0 ? fields : null;
        }
    }
}
