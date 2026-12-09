using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace RevitMCPBridge2026.AgentFramework
{
    /// <summary>
    /// What Revit itself said while a script's changes were being committed. A script can finish and report success
    /// while Revit rejects the change at commit ("Slab Shape Edit failed. The Floor or Roof or Toposolid is too thin
    /// for its given type"): the transaction rolls back, the script never sees it, and until 2026-12-09 neither did
    /// the assistant or our telemetry (found when the architect had to paste the error into the chat himself).
    /// ScriptMethods fills this from Application.FailuresProcessing during a run; this class is pure so it can be tested.
    /// </summary>
    internal sealed class RevitFailureLog
    {
        internal const int MaxItems = 5;
        private readonly List<(string Severity, string Text, string Transaction)> _items = new List<(string, string, string)>();

        /// <summary>severity: "error" (Revit will not commit as is) or "warning". Duplicates are ignored: Revit raises the same failure on every processing pass.</summary>
        internal void Add(string severity, string text, string transaction)
        {
            var t = Clean(text);
            if (t == null) return;
            var sev = string.Equals(severity, "warning", StringComparison.OrdinalIgnoreCase) ? "warning" : "error";
            if (_items.Any(i => i.Severity == sev && i.Text == t)) return;
            _items.Add((sev, t, Clean(transaction)));
        }

        internal bool HasErrors => _items.Any(i => i.Severity == "error");
        internal IReadOnlyList<string> Errors => _items.Where(i => i.Severity == "error").Select(i => i.Text).ToList();
        internal IReadOnlyList<string> Warnings => _items.Where(i => i.Severity == "warning").Select(i => i.Text).ToList();

        /// <summary>One line for telemetry (script_execution.error), or null when Revit raised no error.</summary>
        internal string Summary()
        {
            if (!HasErrors) return null;
            var s = "revit_failure: " + Errors[0];
            return s.Length <= 160 ? s : s.Substring(0, 160);
        }

        /// <summary>
        /// The result the assistant sees. No Revit messages: unchanged. Warnings only: the result plus revitWarnings.
        /// An error: success becomes false, with Revit's own words and a plain statement that the change was most
        /// likely rolled back, so the assistant checks the model instead of building on something that is not there.
        /// </summary>
        internal string Apply(string resultJson)
        {
            if (_items.Count == 0) return resultJson;
            JObject o;
            try { o = JObject.Parse(resultJson ?? ""); }
            catch { o = new JObject { ["scriptResult"] = resultJson }; }
            if (Warnings.Count > 0) o["revitWarnings"] = new JArray(Warnings.Take(MaxItems).Cast<object>().ToArray());
            if (!HasErrors) return o.ToString(Formatting.None);

            var first = _items.First(i => i.Severity == "error");
            var scriptSaidOk = o["success"]?.Type == JTokenType.Boolean && o["success"].Value<bool>();
            var where = string.IsNullOrEmpty(first.Transaction) ? "" : $" in \"{first.Transaction}\"";
            o["revitErrors"] = new JArray(Errors.Take(MaxItems).Cast<object>().ToArray());
            o["success"] = false;
            o["errorCode"] = "REVIT_FAILURE";
            if (scriptSaidOk || o["error"] == null)
            {
                o["error"] = $"Revit rejected the change{where}: {first.Text} "
                    + "Revit raised this when the transaction was committed, so the transaction was most likely rolled back and "
                    + "anything the script reported creating or changing in it may not be in the model. "
                    + "Check what the model actually holds before trying again, and change the approach rather than re-running the same script.";
            }
            return o.ToString(Formatting.None);
        }

        private static string Clean(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            var t = System.Text.RegularExpressions.Regex.Replace(s, @"\s+", " ").Trim();
            return t.Length <= 300 ? t : t.Substring(0, 300);
        }
    }
}
