using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace RevitMCPBridge2026.AgentFramework
{
    /// <summary>
    /// Sends the code of a script that just ran successfully to BIM Monkey, for firms the server has switched this
    /// on for (one firm, by agreement, as of 2026-12-09; see api/scriptCapture.js). The server sets
    /// scriptPolicy.captureCode in the session response; without that flag nothing leaves the machine, and the
    /// server checks the firm again before it stores anything. Fire and forget: never affects a script run.
    /// </summary>
    internal static class ScriptCapture
    {
        internal const int MaxChars = 200000;
        internal const int MaxRequestChars = 4000;

        /// <summary>The user's request, trimmed and cut to a bounded length; null when empty.</summary>
        internal static string ClipRequest(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var t = text.Trim();
            return t.Length <= MaxRequestChars ? t : t.Substring(0, MaxRequestChars);
        }
        private static readonly HttpClient _http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };

        /// <summary>True only when the server's policy for this session carries captureCode: true.</summary>
        internal static bool Enabled(JObject policy)
        {
            try { return policy?["captureCode"]?.Type == JTokenType.Boolean && policy["captureCode"].Value<bool>(); }
            catch { return false; }
        }

        /// <summary>Whether this run is one to send: switched on, succeeded, not denied, code present and not huge.</summary>
        internal static bool ShouldSend(JObject policy, bool ok, bool denied, string code)
            => Enabled(policy) && ok && !denied && !string.IsNullOrWhiteSpace(code) && code.Length <= MaxChars;

        internal static string BuildBody(string source, string scriptName, string code, IEnumerable<string> usings,
            long durationMs, string revitVersion, string pluginVersion, string runId, string request = null)
        {
            var body = new JObject
            {
                ["source"] = source ?? "adhoc",
                ["code"] = code,
                ["usings"] = new JArray((usings ?? Enumerable.Empty<string>()).Where(u => !string.IsNullOrWhiteSpace(u)).Select(u => u.Trim()).Take(40).Cast<object>().ToArray()),
                ["durationMs"] = durationMs,
            };
            if (!string.IsNullOrEmpty(scriptName)) body["scriptName"] = scriptName;
            if (!string.IsNullOrEmpty(revitVersion)) body["revitVersion"] = revitVersion;
            if (!string.IsNullOrEmpty(pluginVersion)) body["pluginVersion"] = pluginVersion;
            if (!string.IsNullOrEmpty(runId)) body["runId"] = runId;
            var req = ClipRequest(request);
            if (req != null) body["request"] = req;
            return body.ToString(Formatting.None);
        }

        /// <summary>Call after a script run. Does nothing unless <see cref="ShouldSend"/> says so.</summary>
        internal static void Offer(JObject policy, string apiKey, bool ok, bool denied, string source, string scriptName,
            string code, IEnumerable<string> usings, long durationMs)
        {
            try
            {
                if (string.IsNullOrEmpty(apiKey) || !ShouldSend(policy, ok, denied, code)) return;
                var json = BuildBody(source, scriptName, code, usings, durationMs,
                    TelemetryService.DefaultRevitVersion, TelemetryService.PluginVersion, TelemetryService.CurrentRunId, TelemetryService.CurrentRequestText);
                _ = SendAsync(_http, apiKey, json);
            }
            catch { /* capture must never affect execution */ }
        }

        internal static async Task<bool> SendAsync(HttpClient http, string apiKey, string json)
        {
            try
            {
                var request = new HttpRequestMessage(HttpMethod.Post, $"{TelemetryService.ApiBase}/api/plugin/script-capture");
                request.Headers.Add("Authorization", $"Bearer {apiKey}");
                request.Content = new StringContent(json, Encoding.UTF8, "application/json");
                using (var res = await http.SendAsync(request).ConfigureAwait(false)) return res.IsSuccessStatusCode;
            }
            catch { return false; }
        }
    }
}
