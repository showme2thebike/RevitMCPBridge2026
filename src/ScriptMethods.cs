using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Autodesk.Revit.UI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitMCPBridge;
using RevitMCPBridge.Helpers;

namespace RevitMCPBridge2026
{
    public static class ScriptMethods
    {
        [MCPMethod("executeRevitScript", Category = "Script",
            Description = "Compile and run an ad-hoc C# snippet against the live Revit document. " +
                          "The snippet is the body of Execute(UIApplication uiApp, Document doc). " +
                          "Return any value — it will be JSON-serialized in the result field. " +
                          "Wrap all document mutations in a Transaction block. " +
                          "REVIT 2026 API — CRITICAL RULES: " +
                          "(1) Use GroupTypeId.IdentityData NOT BuiltInParameterGroup (removed in 2026). " +
                          "(2) Use element.LookupParameter(\"name\") NOT get_Parameter(new ElementId(id)) — ElementId overload is invalid for user-defined params. " +
                          "(3) Always check param.StorageType before calling Set(): StorageType.String→p.Set(string), StorageType.Integer→p.Set(int), StorageType.Double→p.Set(double). " +
                          "(4) For sort-order string params, zero-pad: \"01\",\"02\",...\"30\" — alpha sort is only correct with consistent width. " +
                          "(5) ElementId always: new ElementId(int) — no implicit int conversion. " +
                          "(6) doc.Export() for PDF is synchronous and may take 60-300s for large sheet sets — MCP may time out but Revit will finish. " +
                          "(7) PDF export individual sheets: Revit may ignore PDFExportOptions.FileName on Desktop/profile paths — export to C:\\Temp then copy. " +
                          "(8) ScheduleSheetInstance.Create() for schedules on sheets — NOT Viewport.Create(). " +
                          "(9) Shared param binding: doc.ParameterBindings.Insert(definition, binding, GroupTypeId.IdentityData). " +
                          "(10) LinePattern: always call SetSegments() to persist a new dash pattern — GetSegments().Add() alone has no effect. " +
                          "(11) LinePattern segment lengths are paper-space INCHES, NOT model-space feet — for a 1/8\" dash, pass 0.125 regardless of view scale. " +
                          "(12) TextNote.Create signature: (doc, viewId, XYZ, text, TextNoteOptions) — set opts.TypeId to specify the text type; the type is NOT a separate argument. " +
                          "(13) No local functions inside Execute() — nested method definitions cause null-reference exceptions at runtime; use inline loops or lambdas instead.")]
        public static string ExecuteRevitScript(UIApplication uiApp, JObject parameters)
        {
            // MCP entry point — always source "adhoc". SavedScriptsMethods calls
            // ExecuteScriptCore directly with source "firm"; the source can NOT be
            // influenced through MCP parameters (governance test 1.1: callMCPMethod
            // indirection lands here and is gated identically).
            var adhocCode = parameters?["code"]?.ToString();
            if (string.IsNullOrWhiteSpace(adhocCode))
                return ResponseBuilder.Error("code parameter is required").Build();
            // preview: true runs the script, reports, and undoes every change (2026-12-11). Used to prove a reusable
            // script before it is saved, without touching the work already in the model.
            bool adhocPreview = parameters?["preview"]?.Type == JTokenType.Boolean && parameters["preview"].Value<bool>();
            return ExecuteScriptCore(uiApp, adhocCode, parameters["usings"] as JArray, "adhoc", null, null, adhocPreview);
        }

        /// <summary>
        /// Engine-entry policy gate + audited execution
        /// (docs/script-governance-architecture.md §4). EVERY path to the Roslyn
        /// engine funnels through here — do not add another compile/execute path.
        /// </summary>
        internal static string ExecuteScriptCore(UIApplication uiApp, string code, JArray usingsArr, string source, string scriptName, string storedCode = null, bool preview = false)
        {
            var policyField = source == "adhoc" ? "adhoc_execution" : "firm_scripts";
            var policy = RevitMCPBridge.AgentFramework.SessionTokenManager.ScriptPolicy;
            var value = RevitMCPBridge.AgentFramework.SessionTokenManager.ScriptPolicyValue(policyField);
            // A library script run with inputs (ScriptParameters) differs from its stored text only in literal values.
            // Acceptance, telemetry and repeat counts follow the stored text, so the hash is taken from that.
            var hash = ComputeScriptHash(storedCode ?? code);

            string denial = null;
            if (policy == null)
            {
                // Fail closed (test 1.2): a session healthy enough to run scripts
                // has fetched its policy; absence means we cannot verify it.
                denial = "Script execution is blocked because your firm's AI governance policy could not be verified (no connection to BIM Monkey). This is a policy check, not a script error — restart Revit once the connection is back.";
            }
            else if (source == "platform"
                     && RevitMCPBridge.AgentFramework.SessionTokenManager.AcceptedScriptHashes != null
                     && !RevitMCPBridge.AgentFramework.SessionTokenManager.AcceptedScriptHashes.Contains(hash))
            {
                // Belt-and-braces under the server's acceptance gate: platform
                // content must match a hash this firm accepted. Null list (older
                // server) skips the check — the server gate still enforces.
                denial = "This platform script doesn't match a version your firm has accepted. Re-accept it in the Platform Library (app.bimmonkey.ai/scripts), then restart the server.";
            }
            else if (value == "disabled")
            {
                // Wording is deliberately policy-conditional: this is a current
                // SETTING, not a permanent fact — the agent must not learn a
                // durable "scripts always fail here" rule from it (§11 polish).
                denial = source == "adhoc"
                    ? "AI-written script execution is currently disabled by your firm's AI governance policy. This is a changeable setting, not an error — do not retry now and do not conclude scripts never work here. A firm admin can enable it at app.bimmonkey.ai/settings/ai-governance; after the policy changes and the session restarts, script execution works again. Use the fixed MCP tools for now."
                    : "Saved scripts are currently disabled by your firm's AI governance policy. This is a changeable setting, not an error — do not retry now and do not conclude saved scripts never work here. A firm admin can enable them at app.bimmonkey.ai/settings/ai-governance; after the policy changes and the session restarts, saved scripts run again.";
            }

            if (denial != null)
            {
                TrackScriptExecution(source, scriptName, hash, success: null, denied: true, durationMs: 0, usedAssemblies: null);
                return ResponseBuilder.Error(denial, "POLICY_DENIED").Build();
            }

            // Pre-compile guard (2026-11-11): threading constructs never work in this host and the runtime's own
            // message ("Could not load file or assembly") does not say what to change. Fail before compiling with a
            // message the model can act on; counted as a failed execution of kind "threading".
            var threading = RevitMCPBridge2026.AgentFramework.ScriptGuards.ThreadingUse(code);
            if (threading != null)
            {
                TrackScriptExecution(source, scriptName, hash, success: false, denied: false, durationMs: 0, usedAssemblies: null, error: "threading: " + threading);
                return ResponseBuilder.Error(RevitMCPBridge2026.AgentFramework.ScriptGuards.ThreadingMessage(threading), "SCRIPT_THREADING").Build();
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            // 2026-12-09: listen to what Revit itself says while the script's changes are committed. A script can
            // return success while Revit rejects the change ("Slab Shape Edit failed... too thin for its given type");
            // the transaction rolls back and nothing on our side knew. The listener only records; it changes nothing
            // about how Revit handles the failure.
            var revitFailures = new RevitMCPBridge2026.AgentFramework.RevitFailureLog();
            EventHandler<Autodesk.Revit.DB.Events.FailuresProcessingEventArgs> onFailures = (s, e) =>
            {
                try
                {
                    var fa = e.GetFailuresAccessor();
                    var tx = fa.GetTransactionName();
                    foreach (var m in fa.GetFailureMessages())
                        revitFailures.Add(m.GetSeverity() == Autodesk.Revit.DB.FailureSeverity.Warning ? "warning" : "error", m.GetDescriptionText(), tx);
                }
                catch { /* recording must never affect the run */ }
            };
            string result; System.Collections.Generic.List<string> usedAssemblies;
            try { uiApp.Application.FailuresProcessing += onFailures; } catch { }
            // Preview (2026-12-11, candidate scripts): the script runs for real inside a transaction group that is always
            // rolled back, so its report says what it WOULD do and the model is left exactly as it was. If the group
            // cannot be opened the script is not run at all; a preview must never be able to change the model.
            Autodesk.Revit.DB.TransactionGroup previewGroup = null;
            if (preview)
            {
                try
                {
                    var pdoc = uiApp.ActiveUIDocument?.Document;
                    if (pdoc == null || pdoc.IsModifiable || pdoc.IsReadOnly) throw new InvalidOperationException("no document that can be previewed right now");
                    previewGroup = new Autodesk.Revit.DB.TransactionGroup(pdoc, "BIM Monkey preview");
                    if (previewGroup.Start() != Autodesk.Revit.DB.TransactionStatus.Started) throw new InvalidOperationException("the preview could not be started");
                }
                catch (Exception ex)
                {
                    try { previewGroup?.Dispose(); } catch { }
                    try { uiApp.Application.FailuresProcessing -= onFailures; } catch { }
                    return ResponseBuilder.Error("Preview is not available right now (" + ex.Message + "). Nothing ran and nothing changed.", "PREVIEW_UNAVAILABLE").Build();
                }
            }
            bool rolledBack = !preview;
            try { result = ExecuteOnEngine(uiApp, code, usingsArr, out usedAssemblies); }
            finally
            {
                if (previewGroup != null)
                {
                    try { if (previewGroup.HasStarted() && !previewGroup.HasEnded()) rolledBack = previewGroup.RollBack() == Autodesk.Revit.DB.TransactionStatus.RolledBack; } catch { }
                    try { previewGroup.Dispose(); } catch { }
                }
                try { uiApp.Application.FailuresProcessing -= onFailures; } catch { }
            }
            if (preview) result = RevitMCPBridge2026.AgentFramework.ScriptParameters.MarkPreview(result, rolledBack,
                source == "adhoc" ? RevitMCPBridge2026.AgentFramework.ScriptParameters.AdhocPreviewHint : null);
            sw.Stop();
            result = revitFailures.Apply(result);
            bool ok;
            try { ok = JObject.Parse(result)?["success"]?.Value<bool>() == true; }
            catch { ok = false; }
            // 2026-11-07: a third of ad hoc scripts failed at runtime (the strict probe passed them), and the
            // telemetry carried only the hash, so nothing said why. Summary is one line, paths stripped, 160 chars.
            var errorSummary = ok ? null : (revitFailures.Summary() ?? RevitMCPBridge2026.AgentFramework.TelemetryService.ScriptErrorSummary(result));
            TrackScriptExecution(source, scriptName, hash, success: ok, denied: false, durationMs: sw.ElapsedMilliseconds, usedAssemblies: null, error: errorSummary);
            // 2026-12-09: for a firm the server has switched code capture on for (one firm, by agreement), send the code
            // of a script that worked, so recurring tasks can be found. No flag in the session policy = nothing is sent.
            RevitMCPBridge2026.AgentFramework.ScriptCapture.Offer(policy, RevitMCPBridge.AgentFramework.SessionTokenManager.ApiKey,
                ok && !preview, denied: false, source, scriptName, code, usingsArr?.Values<string>(), sw.ElapsedMilliseconds);
            // Phase 3 corpus soak (§5.1/§11 test 3.3): shadow-compile against the
            // strict allowlist off-thread and report whether this script would
            // survive the strict profile. Fire-and-forget — zero latency impact.
            if (ok) System.Threading.Tasks.Task.Run(() => StrictProbe(code, usingsArr, hash, source));
            return result;
        }

        /// <summary>
        /// Compiles (never runs) the script against the §5.1 strict reference
        /// allowlist and reports strict_ok + missing-symbol diagnostics. This is
        /// the direct answer to "would strict mode break this script" — usage
        /// inference via GetUsedAssemblyReferences over-reports in the Revit
        /// process (returns ~200 assemblies for a one-liner), so we test instead.
        /// </summary>
        private static void StrictProbe(string code, JArray usingsArr, string hash, string source)
        {
            try
            {
                bool Allowed(string name)
                {
                    if (name.StartsWith("Revit", StringComparison.OrdinalIgnoreCase)) return true;
                    if (name.Equals("mscorlib", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("netstandard", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("System.Private.CoreLib", StringComparison.OrdinalIgnoreCase)) return true;
                    if (name.Equals("Newtonsoft.Json", StringComparison.OrdinalIgnoreCase)) return true;
                    if (!name.StartsWith("System", StringComparison.OrdinalIgnoreCase)) return false;
                    // §5.2 exclusions stay out even inside System.*
                    if (name.StartsWith("System.Net", StringComparison.OrdinalIgnoreCase)) return false;
                    if (name.Equals("System.Diagnostics.Process", StringComparison.OrdinalIgnoreCase)) return false;
                    if (name.StartsWith("System.Reflection.Emit", StringComparison.OrdinalIgnoreCase)) return false;
                    return true;
                }

                var refs = AppDomain.CurrentDomain.GetAssemblies()
                    .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
                    .GroupBy(a => a.GetName().Name)
                    .Select(g => g.First())
                    .Where(a => Allowed(a.GetName().Name))
                    .Select(a => { try { return MetadataReference.CreateFromFile(a.Location) as MetadataReference; } catch { return null; } })
                    .Where(r => r != null)
                    .ToList();

                var extraUsings = usingsArr != null
                    ? usingsArr.Values<string>().Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => $"using {s.Trim().TrimEnd(';')};")
                    : Enumerable.Empty<string>();
                var defaultUsings = new[]
                {
                    "using System;", "using System.Collections.Generic;", "using System.Linq;",
                    "using Autodesk.Revit.DB;", "using Autodesk.Revit.UI;",
                    "using Newtonsoft.Json;", "using Newtonsoft.Json.Linq;",
                };
                var src = $@"{string.Join("\n", defaultUsings.Concat(extraUsings).Distinct())}
namespace __StrictProbe__ {{ public static class __S__ {{ public static object Execute(Autodesk.Revit.UI.UIApplication uiApp, Autodesk.Revit.DB.Document doc) {{ {code} }} }} }}";
                var comp = CSharpCompilation.Create("__strict_probe", new[] { CSharpSyntaxTree.ParseText(src) }, refs,
                    new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
                var diags = comp.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).Take(3)
                    .Select(d => d.Id + ": " + d.GetMessage()).ToList();

                RevitMCPBridge2026.AgentFramework.TelemetryService.Track(
                    RevitMCPBridge.AgentFramework.SessionTokenManager.ApiKey,
                    "script_strict_probe",
                    metadata: new
                    {
                        script_hash = hash?.Substring(0, Math.Min(16, hash.Length)),
                        source,
                        strict_ok = diags.Count == 0,
                        diagnostics = diags.Count > 0 ? diags : null,
                    },
                    toolName: "executeRevitScript");
            }
            catch { /* soak telemetry only — never affects anything */ }
        }

        /// <summary>Full sha256 hex — matches the server's content_hash convention.</summary>
        private static string ComputeScriptHash(string code)
        {
            try
            {
                using (var sha = System.Security.Cryptography.SHA256.Create())
                {
                    var bytes = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(code ?? ""));
                    return BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
                }
            }
            catch { return null; }
        }

        private static void TrackScriptExecution(string source, string scriptName, string hash, bool? success, bool denied, long durationMs, System.Collections.Generic.List<string> usedAssemblies, string error = null)
        {
            try
            {
                RevitMCPBridge2026.AgentFramework.TelemetryService.Track(
                    RevitMCPBridge.AgentFramework.SessionTokenManager.ApiKey,
                    "script_execution",
                    // Telemetry hash stays truncated (16) for log/CSV readability;
                    // used_assemblies feeds the Phase 3 strict-allowlist corpus soak.
                    metadata: new { source, script_name = scriptName, script_hash = hash?.Substring(0, Math.Min(16, hash.Length)), denied = denied ? (bool?)true : null, used_assemblies = usedAssemblies,
                                    error, error_kind = error == null ? null : RevitMCPBridge2026.AgentFramework.TelemetryService.ScriptErrorKind(error) },
                    toolName: "executeRevitScript",
                    durationMs: durationMs,
                    success: success);
            }
            catch { /* telemetry must never affect execution */ }
        }

        private static string ExecuteOnEngine(UIApplication uiApp, string code, JArray usingsArr, out System.Collections.Generic.List<string> usedAssemblies)
        {
            usedAssemblies = null;
            try
            {
                var extraUsings = usingsArr != null
                    ? usingsArr.Values<string>()
                         .Where(s => !string.IsNullOrWhiteSpace(s))
                         .Select(s => $"using {s.Trim().TrimEnd(';')};")
                    : Enumerable.Empty<string>();

                var doc = uiApp.ActiveUIDocument?.Document;

                var defaultUsings = new[]
                {
                    "using System;",
                    "using System.Collections.Generic;",
                    "using System.Linq;",
                    "using Autodesk.Revit.DB;",
                    "using Autodesk.Revit.UI;",
                    "using Newtonsoft.Json;",
                    "using Newtonsoft.Json.Linq;",
                };

                var allUsings = string.Join("\n", defaultUsings.Concat(extraUsings).Distinct());

                var source = $@"{allUsings}

namespace __RevitScriptHost__
{{
    public static class __Script__
    {{
        public static object Execute(Autodesk.Revit.UI.UIApplication uiApp, Autodesk.Revit.DB.Document doc)
        {{
            {code}
        }}
    }}
}}";

                var refs = AppDomain.CurrentDomain.GetAssemblies()
                    .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
                    .GroupBy(a => a.GetName().Name)
                    .Select(g => g.First())
                    .Select(a =>
                    {
                        try { return MetadataReference.CreateFromFile(a.Location) as MetadataReference; }
                        catch { return null; }
                    })
                    .Where(r => r != null)
                    .ToList();

                // Compile; on a near-exact member miss (wrong case, or one real member within two edits and nothing else
                // close) correct the code and compile ONCE more without a model round trip (2026-11-12, item 7b). Anything
                // looser is reported with 'Did you mean' (item 7a) and the type's member list when nothing is close (7c).
                byte[] assemblyBytes = null; string correctedNote = null; var attemptCode = code;
                for (int pass = 0; pass < 2 && assemblyBytes == null; pass++)
                {
                    var attemptSource = pass == 0 ? source : source.Replace(code, attemptCode);
                    var tree = CSharpSyntaxTree.ParseText(attemptSource);
                    var compilation = CSharpCompilation.Create(
                        "__script_" + Guid.NewGuid().ToString("N"),
                        new[] { tree },
                        refs,
                        new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                            optimizationLevel: OptimizationLevel.Release)
                    );

                    using var ms = new MemoryStream();
                    var emit = compilation.Emit(ms);

                    // NOTE: GetUsedAssemblyReferences over-reports in the Revit
                    // process (~200 assemblies for a one-liner) — corpus data comes
                    // from StrictProbe shadow compilation instead (§5.1).

                    if (emit.Success) { assemblyBytes = ms.ToArray(); break; }

                    var errors = emit.Diagnostics
                        .Where(d => d.Severity == DiagnosticSeverity.Error)
                        .Select(d => d.ToString())
                        .ToList();
                    var universe = RevitMCPBridge2026.AgentFramework.ApiSuggest.RevitTypes();
                    if (pass == 0)
                    {
                        List<RevitMCPBridge2026.AgentFramework.ApiSuggest.Correction> fixes = null;
                        try { fixes = RevitMCPBridge2026.AgentFramework.ApiSuggest.AutoCorrections(errors, universe); } catch { }
                        if (fixes != null && fixes.Count > 0)
                        {
                            var fixedCode = RevitMCPBridge2026.AgentFramework.ApiSuggest.ApplyCorrections(attemptCode, fixes);
                            if (fixedCode != attemptCode)
                            {
                                attemptCode = fixedCode;
                                correctedNote = string.Join(", ", fixes.Select(f => f.ToString()));
                                continue;
                            }
                        }
                    }
                    try { errors = RevitMCPBridge2026.AgentFramework.ApiSuggest.Enrich(errors, universe); } catch { }
                    var err = ResponseBuilder.Error("Compilation failed")
                        .With("diagnostics", errors)
                        .With("hint", "Fix the named member or type and resend; do not retry the same code. Where a diagnostic ends with 'Did you mean' or 'Members of', those are real members of that type. Call describeApi(typeName) when unsure.");
                    if (correctedNote != null) err = err.With("corrected_attempted", correctedNote);
                    return err.Build();
                }

                var asm = Assembly.Load(assemblyBytes);
                var type = asm.GetType("__RevitScriptHost__.__Script__");
                var method = type.GetMethod("Execute", BindingFlags.Public | BindingFlags.Static);
                var result = method.Invoke(null, new object[] { uiApp, doc });

                string resultJson;
                if (result == null)
                    resultJson = null;
                else if (result is string s)
                    resultJson = s;
                else
                    resultJson = JsonConvert.SerializeObject(result, Formatting.Indented);

                var ok = ResponseBuilder.Success().With("result", resultJson);
                if (correctedNote != null) ok = ok.With("corrected", correctedNote + " — the script ran with this member name corrected; use the corrected name from now on.");
                return ok.Build();
            }
            catch (TargetInvocationException tie)
            {
                return ResponseBuilder.FromException(tie.InnerException ?? tie).Build();
            }
            catch (Exception ex)
            {
                return ResponseBuilder.FromException(ex).Build();
            }
        }
    }
}
