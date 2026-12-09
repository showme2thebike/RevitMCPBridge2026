using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitMCPBridge; // For SafeCommandProcessor

namespace RevitMCPBridge2026.AgentFramework
{
    /// <summary>
    /// The Agent Core - Implements the agentic loop pattern used by Claude Code
    /// This gives the same "punch" as the terminal but in a custom UI
    /// Now with LOCAL MODEL support via Ollama (qwen2.5:7b) for simple commands
    /// </summary>
    public class AgentCore
    {
        private static readonly string _pluginVersion =
            Assembly.GetExecutingAssembly()
                    .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                    ?.InformationalVersion ?? "unknown";
        // Real Revit version ("2027", "2025.4"), set by AgentChatPanel from the
        // UIApplication. Was a hardcoded "2026" until v0.4.20260925 — telemetry
        // rows before that say nothing about which Revit a firm actually runs.
        private static string _revitVersion = "unknown";
        public static void SetRevitVersion(string version)
        {
            if (string.IsNullOrWhiteSpace(version)) return;
            _revitVersion = version.Trim();
            TelemetryService.DefaultRevitVersion = _revitVersion;
        }

        private readonly string _apiKey;
        private string _model; // Not readonly - can be changed by budget mode

        // Private AI (Enterprise): when the firm's AWS Bedrock is active, the
        // backend tells the plugin to route inference through it instead of
        // calling api.anthropic.com directly — chat then runs in the firm's
        // own AWS account and no Anthropic key is needed on the workstation.
        // Authenticated with the BIM Monkey key. Standard/Pro stay direct.
        public bool UseInferenceProxy { get; set; } = false;
        public const string InferenceProxyUrl = "https://bimmonkey-production.up.railway.app/api/plugin/claude/messages";

        // Awaited before the first message of each session (panel wires this to
        // its inference-config fetch). A panel opened before the firm activated
        // Private AI holds a stale proxy=false and would keep sending content to
        // api.anthropic.com until Revit restarts — this bounds that window to
        // one session. Failures are swallowed: the cached flag remains in effect.
        public Func<Task> OnSessionStart { get; set; }

        // ── Session performance guards ────────────────────────────────────────
        // Long sessions were accumulating multi-million-token histories; after
        // any pause past the prompt-cache TTL the full prompt re-writes before
        // the first response byte, which reads as "slow thinking" and can trip
        // the request timeout. Cap individual tool results and trim the oldest
        // turns once the history exceeds a budget — preserving tool_use/
        // tool_result pairing and user-first ordering (the API rejects both
        // violations).
        private const int MaxToolResultChars = 24000;   // ~6K tokens per tool result
        // Trimming rewrites the cached conversation prefix, so it must be RARE: trim between
        // runs once the soft budget is passed, cut deep (to HistoryCharTrimTo) so the next trim
        // is far away, and only trim mid-run as an emergency at the hard ceiling.
        private const int HistoryCharBudget  = 400000;  // ~110K tokens — hard ceiling, mid-run emergency trim
        private const int HistorySoftBudget  = 200000;  // ~55K tokens — between-run trim threshold (was 300K; 2026-11-11: histories reached 400-670K chars in long sessions, every call carrying it)
        private const int HistoryCharTrimTo  = 120000;  // ~33K tokens — target after trimming

        private static string CapToolResult(string result)
        {
            if (string.IsNullOrEmpty(result) || result.Length <= MaxToolResultChars) return result;
            return result.Substring(0, MaxToolResultChars - 3000)
                + "\n…[tool result truncated — " + result.Length + " chars total; re-query with narrower filters if the omitted portion is needed]…\n"
                + result.Substring(result.Length - 1000);
        }

        private static int EstimateMessageChars(Message m)
        {
            try { return JsonConvert.SerializeObject(m.Content)?.Length ?? 0; }
            catch { return 0; }
        }

        // What a trimmed message contributed, for the digest that replaces it: the user's
        // question (first 160 chars) or the tools the assistant called.
        private static void CollectDigest(Message m, List<string> asks, List<string> tools)
        {
            try
            {
                if (IsUserAuthoredMessage(m))
                {
                    string text = null;
                    if (m.Content is string str) text = str;
                    else if (m.Content is List<object> lo)
                        foreach (var item in lo)
                        {
                            var t = JObject.FromObject(item)["text"]?.ToString();
                            if (!string.IsNullOrWhiteSpace(t)) { text = t; break; }
                        }
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        text = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
                        if (text.StartsWith("[Note:")) return; // a previous digest — don't nest
                        if (text.Length > 160) text = text.Substring(0, 157) + "...";
                        if (asks.Count < 12) asks.Add(text);
                    }
                }
                else if (m.Role == "assistant" && m.Content is List<ContentBlock> blocks)
                {
                    foreach (var b in blocks)
                        if (b.Type == "tool_use" && !string.IsNullOrEmpty(b.Name))
                        {
                            var name = b.Name;
                            if (name == "callMCPMethod") { var method = b.Input?["method"]?.ToString(); if (!string.IsNullOrEmpty(method)) name = method; }
                            if (!tools.Contains(name) && tools.Count < 25) tools.Add(name);
                        }
                }
            }
            catch { }
        }

        /// <summary>Serialized size of the tool definitions sent on every call (cached prefix).</summary>
        public int EstimateToolsJsonChars()
        {
            try { return JsonConvert.SerializeObject(FormatToolsForAPI()).Length; } catch { return 0; }
        }
        public int ToolCount => _tools.Count;
        public int HistoryChars { get { int n = 0; foreach (var m in _conversationHistory) n += EstimateMessageChars(m); return n; } }

        // A message the USER authored (typed text, or typed text + attached
        // images) — as opposed to tool_result turns the agent loop generates.
        private static bool IsUserAuthoredMessage(Message m)
        {
            if (m.Role != "user") return false;
            if (m.Content is string) return true;
            if (m.Content is List<object> lo)
                return lo.Count == 0 || !(lo[0] is ToolResultBlock);
            return false;
        }

        private void TrimConversationHistory(bool betweenRuns = false)
        {
            try
            {
                int total = 0;
                foreach (var m in _conversationHistory) total += EstimateMessageChars(m);
                int threshold = betweenRuns ? HistorySoftBudget : HistoryCharBudget;
                if (total <= threshold) return;
                var digestAsks = new List<string>();
                var digestTools = new List<string>();
                int charsBefore = total;

                // Never trim the current exchange: everything from the LAST
                // user-authored message onward is protected. ALSO protect the
                // most recent user message carrying an attached image — field
                // report: paste image, ask follow-ups → the image message ages
                // past "current" and gets trimmed → Claude goes blind on the
                // screenshot the user is still discussing.
                int lastUserIdx = -1;
                int lastImageIdx = -1;
                for (int i = _conversationHistory.Count - 1; i >= 0; i--)
                {
                    var m = _conversationHistory[i];
                    if (!IsUserAuthoredMessage(m)) continue;
                    if (lastUserIdx < 0) lastUserIdx = i;
                    if (lastImageIdx < 0 && m.Content is List<object>)
                    {
                        string ser;
                        try { ser = JsonConvert.SerializeObject(m.Content); } catch { ser = ""; }
                        if (ser.Contains("\"type\":\"image\"")) lastImageIdx = i;
                    }
                    if (lastUserIdx >= 0 && lastImageIdx >= 0) break;
                }
                int anchor = lastUserIdx >= 0 ? lastUserIdx : Math.Max(0, _conversationHistory.Count - 4);
                if (lastImageIdx >= 0 && lastImageIdx < anchor) anchor = lastImageIdx;
                int protectedFrom = anchor;

                int removed = 0;
                bool removedImages = false;
                while (protectedFrom > 0 && _conversationHistory.Count > 1 && total > HistoryCharTrimTo)
                {
                    var victim = _conversationHistory[0];
                    if (!removedImages && victim.Content is List<object>)
                    {
                        string ser;
                        try { ser = JsonConvert.SerializeObject(victim.Content); } catch { ser = ""; }
                        if (ser.Contains("\"type\":\"image\"")) removedImages = true;
                    }
                    total -= EstimateMessageChars(victim);
                    CollectDigest(victim, digestAsks, digestTools);
                    _conversationHistory.RemoveAt(0);
                    removed++;
                    protectedFrom--;
                }
                // First message must be a plain user turn: drop any leading
                // assistant message or orphaned tool_result user message.
                while (_conversationHistory.Count > 0)
                {
                    var first = _conversationHistory[0];
                    bool orphanToolResult = first.Role == "user"
                        && first.Content is List<object> lo && lo.Count > 0 && lo[0] is ToolResultBlock;
                    if (first.Role == "assistant" || orphanToolResult)
                    {
                        _conversationHistory.RemoveAt(0);
                        removed++;
                    }
                    else break;
                }
                if (removed > 0 && _conversationHistory.Count > 0)
                {
                    _runTrimmed = true;
                    var digest = new StringBuilder();
                    digest.Append($"[Note: {removed} older message(s) from this session were trimmed to keep responses fast. Work from those messages is already applied in the Revit model — do not redo it.");
                    if (digestAsks.Count > 0)
                    {
                        digest.Append(" Earlier in this session the user asked: ");
                        for (int i = 0; i < digestAsks.Count; i++) digest.Append($"({i + 1}) {digestAsks[i]} ");
                    }
                    if (digestTools.Count > 0) digest.Append("Tools used in that work: " + string.Join(", ", digestTools) + ".");
                    if (removedImages) digest.Append(" Some earlier attached images were removed with them — if you need one, ask the user to re-paste it rather than saying you cannot see images.");
                    digest.Append("]");
                    var marker = digest.ToString();
                    var first = _conversationHistory[0];
                    if (first.Content is string s)
                        first.Content = marker + "\n\n" + s;
                    else if (first.Content is List<object> rawList)
                        rawList.Insert(0, new { type = "text", text = marker });
                    else if (first.Content is List<ContentBlock> blocks)
                        blocks.Insert(0, new ContentBlock { Type = "text", Text = marker });

                    TelemetryService.Track(_bimMonkeyApiKey, "compaction", metadata: new
                    {
                        between_runs = betweenRuns,
                        messages_trimmed = removed,
                        images_trimmed = removedImages,
                        chars_before = charsBefore,
                        chars_after = total,
                    }, revitVersion: _revitVersion, pluginVersion: _pluginVersion);
                }
            }
            catch { /* trimming must never break a session */ }
        }
        private readonly List<ToolDefinition> _tools;
        private Func<string, JObject, Task<string>> _executeToolAsync;

        private List<Message> _conversationHistory;
        private CancellationTokenSource _cancellationTokenSource;

        // Local model support
        private SafeCommandProcessor _localProcessor;
        private bool _useLocalModel = false;  // DEFAULT: Skip slow local model, use Haiku directly
        private static readonly HttpClient _httpClient;

        // Static constructor to configure HttpClient once
        static AgentCore()
        {
            _httpClient = new HttpClient();
            _httpClient.Timeout = TimeSpan.FromSeconds(60);
        }

        // Result verification - ensures commands actually worked
        private ResultVerifier _resultVerifier;

        // Correction learning - remembers mistakes and learns from them
        private CorrectionLearner _correctionLearner;

        // Preference memory - learns user preferences from successful interactions
        private PreferenceMemory _preferenceMemory;

        // Workflow planner - handles multi-step requests and project context
        private WorkflowPlanner _workflowPlanner;

        // Model tier control (can be used to restrict cost if needed)
        public enum ModelTier { LocalOnly, LocalPlusHaiku, IncludeSonnet, IncludeOpus }
        private ModelTier _maxAllowedTier = ModelTier.IncludeOpus; // Allow all models
        private bool _budgetMode = false;

        // Visual verification — capture viewport after placement tools and inject as vision block
        public bool VisualVerifyEnabled { get; set; } = false;
        private static readonly HashSet<string> _verifyAfterTools = new HashSet<string>
        {
            "placeViewOnSheet", "createSheet", "setViewportLabelOffset",
            "moveViewport", "placeScheduleOnSheet", "createViewport"
        };

        // Events for UI updates
        public event Action<string> OnThinking;
        public event Action<string> OnToolCall;
        public event Action<string> OnToolResult;
        public event Action<string> OnResponse;
        public event Action<string> OnError;
        // Fired next to OnError when the chat API answered 401/402: "anthropic" (the user's own key was
        // rejected) or "bimmonkey" (BIM Monkey key / subscription). Panel shows a static help card
        // (docs/support-agent.md §3.3). OnError still fires, so telemetry and the raw message are unchanged.
        public event Action<string> OnAuthError;
        public event Action OnComplete;
        public event Action<string> OnLocalModel;
        public event Action<VerificationResult> OnVerification;
        public event Action<int, int, int, int> OnUsage; // cumulative (inputTokens, outputTokens, cacheRead, cacheCreation) after each API call
        public event Action<string> OnChunk;  // streaming text delta — fires per SSE chunk
        public event Action<string, JArray> OnComplianceRun; // runId, checks — fires when generateCodeReport succeeds
        public event Action<string, string> OnNarrativeReady; // runId, narrativeText — fires after compliance narrative is complete

        private string _pendingNarrativeRunId;
        private System.Text.StringBuilder _narrativeBuilder;

        private string _bimMonkeyApiKey;

        // Session-level token and timing tracking (cumulative across all RunAsync calls until ClearHistory)
        private int _sessionInputTokens = 0;
        private int _sessionOutputTokens = 0;
        private int _sessionCacheReadTokens = 0;
        private int _sessionCacheCreationTokens = 0;
        private DateTime _sessionStartTime;
        private string _currentStage = "thinking";
        private string _lastToolName = null;

        // Per-run usage (one user message → N API calls). Reset at the start of RunAsync and
        // reported as a run_outcome event, so a day-long pane shows every run, not just the first.
        private int _runInputTokens, _runOutputTokens, _runCacheReadTokens, _runCacheCreationTokens;
        private int _runApiCalls, _runToolCalls;
        private bool _runTrimmed;
        private bool _runApiFailed;
        private DateTime _runStartTime;
        private static readonly JsonSerializer NullDroppingSerializer =
            JsonSerializer.Create(new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore });

        // Telemetry guards — session_start and session_outcome fire ONCE per AgentCore lifetime
        private bool _sessionStartSent = false;
        private bool _sessionOutcomeSent = false;

        // Which argument best describes a call in one short phrase. Order matters:
        // sheet/view identity first, then names, then free text.
        private static readonly string[] StatusDetailKeys = {
            "sheetNumber", "sheetName", "viewName", "targetViewName", "familyName", "typeName", "levelName",
            "roomName", "name", "title", "scheduleName", "text", "filePath", "fileName", "elementId", "method",
        };
        /// <summary>
        /// Resolve the display name and a detail for a tool call. callMCPMethod is a
        /// generic wrapper around 700+ Revit methods, so unwrap it to the inner method
        /// and read the detail from its parameters.
        /// </summary>
        private static (string name, string detail) DescribeToolCall(string toolName, JObject input)
        {
            string name = toolName;
            JObject args = input;
            try
            {
                if (string.Equals(toolName, "callMCPMethod", StringComparison.OrdinalIgnoreCase) && input != null)
                {
                    var inner = input["method"]?.ToString();
                    if (!string.IsNullOrWhiteSpace(inner)) name = inner;
                    args = input["parameters"] as JObject ?? new JObject();
                }
                if (args == null) return (name, null);
                foreach (var key in StatusDetailKeys)
                {
                    if (key == "method") continue;
                    var tok = args[key];
                    if (tok == null || tok.Type == JTokenType.Null || tok.Type == JTokenType.Object || tok.Type == JTokenType.Array) continue;
                    var v = tok.ToString().Trim();
                    if (v.Length == 0) continue;
                    if (v.Length > 48) v = v.Substring(0, 45) + "…";
                    return (name, v);
                }
                // Batch calls: say how many
                foreach (var prop in args.Properties())
                {
                    if (prop.Value is JArray arr && arr.Count > 1) return (name, $"{arr.Count} items");
                }
            }
            catch { /* status only — never let a label break a tool call */ }
            return (name, null);
        }

        public AgentCore(string apiKey, string model = "claude-sonnet-4-6", string bimMonkeyApiKey = null)
        {
            _apiKey = apiKey;
            _model = model;
            _bimMonkeyApiKey = bimMonkeyApiKey;

            // Telemetry session context: one GUID per AgentCore lifetime, stamped
            // on every event (incl. panel-side ones) via TelemetryService.
            TelemetryService.CurrentSessionId = Guid.NewGuid().ToString("N");
            if (_revitVersion != "unknown") TelemetryService.DefaultRevitVersion = _revitVersion;
            _tools = new List<ToolDefinition>();
            _conversationHistory = new List<Message>();

            // Initialize local processor for simple commands
            _localProcessor = new SafeCommandProcessor();

            // Initialize result verifier
            _resultVerifier = new ResultVerifier();

            // Initialize correction learner and inject past corrections as knowledge
            _correctionLearner = new CorrectionLearner();
            var corrections = _correctionLearner.GetCorrectionsAsKnowledge();
            if (!string.IsNullOrEmpty(corrections))
            {
                _localProcessor.InjectKnowledge(corrections);
            }

            // Initialize preference memory and inject preferences as knowledge
            _preferenceMemory = new PreferenceMemory();
            var preferences = _preferenceMemory.GetPreferencesAsKnowledge();
            if (!string.IsNullOrEmpty(preferences))
            {
                _localProcessor.InjectKnowledge(preferences);
            }

            // Initialize workflow planner
            _workflowPlanner = new WorkflowPlanner();
            var projectContext = _workflowPlanner.GetProjectContextAsKnowledge();
            if (!string.IsNullOrEmpty(projectContext))
            {
                _localProcessor.InjectKnowledge(projectContext);
            }
        }

        // One row per user message: this run's own token deltas and cache split. The
        // admin Plugin tab sums these per firm per day; the once-per-pane session_outcome
        // only ever described the first run.
        private void TrackRunOutcome(string outcome)
        {
            try
            {
                if (_runApiCalls == 0) { TelemetryService.CurrentRunId = null; TelemetryService.CurrentRequestText = null; return; }
                TelemetryService.Track(_bimMonkeyApiKey, "run_outcome", metadata: new
                {
                    outcome,
                    stage = _currentStage,
                    last_tool = _lastToolName,
                    model = _model,
                    api_calls = _runApiCalls,
                    tool_calls = _runToolCalls,
                    input_tokens = _runInputTokens,
                    cache_read_tokens = _runCacheReadTokens,
                    cache_creation_tokens = _runCacheCreationTokens,
                    output_tokens = _runOutputTokens,
                    trimmed = _runTrimmed,
                    history_chars = HistoryChars,
                    durationMs = (long)(DateTime.UtcNow - _runStartTime).TotalMilliseconds
                }, revitVersion: _revitVersion, pluginVersion: _pluginVersion);
            }
            catch { }
        }

        /// <summary>
        /// Reset conversation history and token counters. Resets telemetry guards so the
        /// next RunAsync starts a fresh session_start + session_outcome pair.
        /// </summary>
        public void ClearHistory()
        {
            _conversationHistory.Clear();
            _sessionInputTokens = 0;
            _sessionOutputTokens = 0;
            _sessionCacheReadTokens = 0;
            _sessionCacheCreationTokens = 0;
            _sessionStartSent = false;
            _sessionOutcomeSent = false;
        }

        /// <summary>
        /// Called when the chat window closes or the user clicks Stop mid-session.
        /// Sends session_outcome=interrupted synchronously if the session hasn't ended yet.
        /// </summary>
        public void NotifyInterrupted()
        {
            _cancellationTokenSource?.Cancel();

            if (_sessionStartSent && !_sessionOutcomeSent)
            {
                _sessionOutcomeSent = true;
                var durationMs = (long)(DateTime.UtcNow - _sessionStartTime).TotalMilliseconds;
                TelemetryService.Track(_bimMonkeyApiKey, "session_outcome", metadata: new
                {
                    outcome = "interrupted",
                    stage = _currentStage,
                    last_tool = _lastToolName,
                    input_tokens = _sessionInputTokens,
                    output_tokens = _sessionOutputTokens,
                    cache_read_tokens = _sessionCacheReadTokens,
                    cache_creation_tokens = _sessionCacheCreationTokens,
                    model = _model,
                    durationMs
                }, revitVersion: _revitVersion, pluginVersion: _pluginVersion);
            }
        }

        /// <summary>
        /// Update project context when Revit project changes
        /// </summary>
        public void UpdateProjectContext(string projectName, string projectNumber = null, string projectPath = null)
        {
            _workflowPlanner?.UpdateProjectContext(projectName, projectNumber, projectPath);
            var projectContext = _workflowPlanner?.GetProjectContextAsKnowledge();
            if (!string.IsNullOrEmpty(projectContext))
            {
                _localProcessor?.InjectKnowledge(projectContext);
            }
        }

        /// <summary>
        /// Analyze a request and get a workflow plan
        /// </summary>
        public WorkflowPlan AnalyzeWorkflow(string userRequest)
        {
            return _workflowPlanner?.AnalyzeRequest(userRequest);
        }

        /// <summary>
        /// Store a correction when the user reports an issue
        /// </summary>
        public void ReportCorrection(string whatWasAttempted, string whatWentWrong, string correctApproach)
        {
            _correctionLearner?.StoreCorrection(whatWasAttempted, whatWentWrong, correctApproach, "user_reported");
            // Re-inject updated corrections
            var corrections = _correctionLearner?.GetCorrectionsAsKnowledge();
            if (!string.IsNullOrEmpty(corrections))
            {
                _localProcessor?.InjectKnowledge(corrections);
            }
        }

        /// <summary>
        /// Get correction statistics
        /// </summary>
        public CorrectionStats GetCorrectionStats()
        {
            return _correctionLearner?.GetStats();
        }

        /// <summary>
        /// Report success (thumbs up) to learn preferences
        /// </summary>
        public void ReportSuccess(string userRequest, string method, JObject parameters)
        {
            _preferenceMemory?.LearnFromSuccess(userRequest, method, parameters);
            // Re-inject updated preferences
            var preferences = _preferenceMemory?.GetPreferencesAsKnowledge();
            if (!string.IsNullOrEmpty(preferences))
            {
                _localProcessor?.InjectKnowledge(preferences);
            }
        }

        /// <summary>
        /// Apply user preferences to parameters
        /// </summary>
        public JObject ApplyPreferences(string method, JObject parameters)
        {
            return _preferenceMemory?.ApplyPreferences(method, parameters) ?? parameters;
        }

        /// <summary>
        /// Get suggested next methods based on workflow patterns
        /// </summary>
        public List<string> GetWorkflowSuggestions(string currentMethod)
        {
            return _preferenceMemory?.SuggestNextMethods(currentMethod) ?? new List<string>();
        }

        /// <summary>
        /// Enable or disable local model processing (default: enabled)
        /// </summary>
        public void SetUseLocalModel(bool useLocal)
        {
            _useLocalModel = useLocal;
        }

        /// <summary>
        /// Inject knowledge context for the local model
        /// </summary>
        public void InjectLocalKnowledge(string knowledge)
        {
            _localProcessor?.InjectKnowledge(knowledge);
        }

        /// <summary>
        /// Set maximum allowed model tier (cost protection)
        /// LocalOnly = FREE only (qwen2.5:7b)
        /// LocalPlusHaiku = FREE + Haiku ($0.25/M) - DEFAULT
        /// IncludeSonnet = Above + Sonnet ($3/M)
        /// IncludeOpus = All models including Opus ($15/M)
        /// </summary>
        public void SetMaxModelTier(ModelTier tier)
        {
            _maxAllowedTier = tier;
            _budgetMode = (tier != ModelTier.IncludeOpus);
        }

        /// <summary>
        /// Enable budget mode (blocks Sonnet and Opus)
        /// </summary>
        public void SetBudgetMode(bool enabled)
        {
            _budgetMode = enabled;
            if (enabled && _maxAllowedTier > ModelTier.LocalPlusHaiku)
            {
                _maxAllowedTier = ModelTier.LocalPlusHaiku;
            }
        }

        /// <summary>
        /// Get current model tier setting
        /// </summary>
        public ModelTier GetMaxModelTier() => _maxAllowedTier;

        /// <summary>
        /// Check if a model is allowed under current budget settings
        /// </summary>
        private bool IsModelAllowed(string model)
        {
            if (string.IsNullOrEmpty(model)) return true;

            var modelLower = model.ToLower();

            // Opus check
            if (modelLower.Contains("opus"))
            {
                return _maxAllowedTier >= ModelTier.IncludeOpus;
            }

            // Sonnet check
            if (modelLower.Contains("sonnet"))
            {
                return _maxAllowedTier >= ModelTier.IncludeSonnet;
            }

            // Haiku is allowed if tier >= LocalPlusHaiku
            if (modelLower.Contains("haiku"))
            {
                return _maxAllowedTier >= ModelTier.LocalPlusHaiku;
            }

            // Unknown model - allow if not in budget mode
            return !_budgetMode;
        }

        /// <summary>
        /// Get the best allowed model for current budget settings
        /// </summary>
        private string GetBestAllowedModel()
        {
            switch (_maxAllowedTier)
            {
                case ModelTier.LocalOnly:      return null;
                case ModelTier.LocalPlusHaiku: return "claude-haiku-4-5-20251001";
                case ModelTier.IncludeSonnet:  return "claude-sonnet-4-6";
                case ModelTier.IncludeOpus:    return "claude-opus-4-6";
                default:                       return "claude-haiku-4-5-20251001";
            }
        }

        public void SetToolExecutor(Func<string, JObject, Task<string>> executor)
        {
            _executeToolAsync = executor;
            // Also set the verifier's executor so it can query Revit to verify results
            _resultVerifier?.SetExecutor(executor);
        }

        public void RegisterTools(IEnumerable<ToolDefinition> tools)
        {
            _tools.Clear();
            _tools.AddRange(tools);
        }

        /// <summary>
        /// Carry the live conversation across an agent rebuild (settings save /
        /// model switch). Losing context on a mid-task model change surprises
        /// users — Claude Code preserves it across /model, so do we. History
        /// holds only text/tool_use/tool_result blocks, which replay cleanly
        /// across models.
        /// </summary>
        public List<Message> ExportConversationHistory() => _conversationHistory;

        public void ImportConversationHistory(List<Message> history)
        {
            if (history == null || history.Count == 0) return;
            _conversationHistory.Clear();
            _conversationHistory.AddRange(history);
        }

        /// <summary>
        /// Restore conversation history from a previous session
        /// This allows the AI to maintain context across sessions
        /// </summary>
        public void RestoreHistory(List<ChatHistoryItem> history)
        {
            _conversationHistory.Clear();

            foreach (var item in history)
            {
                if (item.Role == "user" || item.Role == "assistant")
                {
                    _conversationHistory.Add(new Message
                    {
                        Role = item.Role,
                        Content = item.Content
                    });
                TelemetryService.CurrentRunId = null; TelemetryService.CurrentRequestText = null; // later events (voice, updates) belong to no run
                }
            }

            System.Diagnostics.Debug.WriteLine($"AgentCore: Restored {_conversationHistory.Count} messages from session");
        }

        /// <summary>
        /// Add a summary of previous context without full history
        /// Useful for keeping context compact
        /// </summary>
        public void AddContextSummary(string summary)
        {
            // Add as a system-like message that provides context
            _conversationHistory.Insert(0, new Message
            {
                Role = "user",
                Content = $"[Previous session context: {summary}]"
            });
            _conversationHistory.Insert(1, new Message
            {
                Role = "assistant",
                Content = "I understand. I'll continue from where we left off."
            });
        }

        public void Stop()
        {
            _cancellationTokenSource?.Cancel();
        }

        /// <summary>
        /// Run the agent with a user message - THE AGENTIC LOOP
        /// Now with LOCAL MODEL routing for simple commands
        /// </summary>
        // Sprint 2B — pending content override; set before RunAsync to send vision blocks
        private List<object> _pendingContentOverride;

        /// <summary>Queue a multi-block content array (text + images) for the next RunAsync call.</summary>
        public void SetNextMessageContent(List<object> contentBlocks) => _pendingContentOverride = contentBlocks;

        public async Task RunAsync(string userMessage, string systemPrompt = null)
        {
            _cancellationTokenSource = new CancellationTokenSource();
            var token = _cancellationTokenSource.Token;

            _currentStage = "thinking";
            _lastToolName = null;
            _runInputTokens = _runOutputTokens = _runCacheReadTokens = _runCacheCreationTokens = 0;
            _runApiCalls = _runToolCalls = 0;
            _runTrimmed = false;
            _runApiFailed = false;
            _runStartTime = DateTime.UtcNow;
            TelemetryService.CurrentRunId = Guid.NewGuid().ToString("N");
            TelemetryService.CurrentRequestText = ScriptCapture.ClipRequest(userMessage);

            // Fire session_start once per AgentCore lifetime (first message sent)
            if (!_sessionStartSent)
            {
                _sessionStartSent = true;
                _sessionStartTime = DateTime.UtcNow;
                if (OnSessionStart != null)
                {
                    try { await OnSessionStart(); } catch { /* keep cached routing */ }
                }
                TelemetryService.Track(_bimMonkeyApiKey, "session_start",
                    new { addin_startup_ms = TelemetryService.AddinStartupMs, revit_uptime_at_addin_ms = TelemetryService.RevitUptimeAtAddinMs },
                    revitVersion: _revitVersion, pluginVersion: _pluginVersion);
            }

            try
            {
                // ============================================================
                // STEP 1: Try LOCAL MODEL first for simple commands
                // ============================================================
                if (_useLocalModel && await TryLocalModelAsync(userMessage, token))
                {
                    OnComplete?.Invoke();
                    return;
                }

                // ============================================================
                // STEP 2: Fall back to Anthropic for complex tasks
                // ============================================================

                // COST PROTECTION: Check if we're allowed to use Anthropic
                if (_maxAllowedTier == ModelTier.LocalOnly)
                {
                    OnResponse?.Invoke("I can only use the local model right now (budget mode). " +
                        "I couldn't handle this request locally. Try rephrasing as a simple command, " +
                        "or enable Haiku in settings.");
                    OnComplete?.Invoke();
                    return;
                }

                // COST PROTECTION: Ensure we use the cheapest allowed model
                if (!IsModelAllowed(_model))
                {
                    var allowedModel = GetBestAllowedModel();
                    OnLocalModel?.Invoke($"Budget mode: Using {(allowedModel.Contains("haiku") ? "Haiku" : "allowed model")} instead of expensive model");
                    _model = allowedModel;
                }

                // Trim BETWEEN runs (never mid-loop unless the hard ceiling is hit): a trim
                // changes the cached prefix, so doing it here, rarely and deeply, keeps the
                // per-call cache reads intact through a whole tool-heavy run.
                TrimConversationHistory(betweenRuns: true);

                // Use pre-built content blocks (e.g. text + images) if set, otherwise plain string
                if (_pendingContentOverride != null)
                {
                    _conversationHistory.Add(new Message { Role = "user", Content = _pendingContentOverride });
                    _pendingContentOverride = null;
                }
                else
                {
                    _conversationHistory.Add(new Message { Role = "user", Content = userMessage });
                }

                int maxIterations = 50;
                int iteration = 0;
                _runContinuations = 0;

                while (iteration < maxIterations && !token.IsCancellationRequested)
                {
                    iteration++;
                    _currentStage = "thinking";
                    OnThinking?.Invoke($"Thinking... (step {iteration})");

                    var response = await CallClaudeAsync(systemPrompt, token);
                    if (response == null) { _runApiFailed = true; break; }

                    // Accumulate token usage and notify UI
                    _runApiCalls++;
                    if (response.Usage != null)
                    {
                        _runInputTokens         += response.Usage.InputTokens;
                        _runOutputTokens        += response.Usage.OutputTokens;
                        _runCacheReadTokens     += response.Usage.CacheReadInputTokens;
                        _runCacheCreationTokens += response.Usage.CacheCreationInputTokens;
                        _sessionInputTokens        += response.Usage.InputTokens;
                        _sessionOutputTokens       += response.Usage.OutputTokens;
                        _sessionCacheReadTokens    += response.Usage.CacheReadInputTokens;
                        _sessionCacheCreationTokens += response.Usage.CacheCreationInputTokens;
                        OnUsage?.Invoke(_sessionInputTokens, _sessionOutputTokens, _sessionCacheReadTokens, _sessionCacheCreationTokens);
                    }

                    var assistantContent = new List<ContentBlock>();
                    bool hasToolUse = false;
                    bool anyPlacementTool = false;
                    var toolResults = new List<ToolResultBlock>();

                    foreach (var block in response.Content)
                    {
                        if (block.Type == "text")
                        {
                            _currentStage = "responding";
                            OnResponse?.Invoke(block.Text);
                            assistantContent.Add(block);
                            if (_pendingNarrativeRunId != null)
                                _narrativeBuilder?.Append(block.Text);
                        }
                        else if (block.Type == "tool_use")
                        {
                            hasToolUse = true;
                            _runToolCalls++;
                            assistantContent.Add(block);
                            _currentStage = "executing";
                            _lastToolName = block.Name;
                            if (_verifyAfterTools.Contains(block.Name)) anyPlacementTool = true;

                            // Status line: the real Revit method (not the generic callMCPMethod wrapper)
                            // plus the most useful argument, e.g. "placeViewOnSheet\u001fA2.1".
                            var (statusName, statusDetail) = DescribeToolCall(block.Name, block.Input);
                            OnToolCall?.Invoke(statusDetail != null ? $"Calling: {statusName}\u001f{statusDetail}" : $"Calling: {statusName}");

                            // Fires BEFORE execution so a hung tool is visible in
                            // telemetry as a start with no matching tool_call.
                            TelemetryService.Track(_bimMonkeyApiKey, "tool_call_start",
                                toolName: block.Name, revitVersion: _revitVersion, pluginVersion: _pluginVersion);

                            var toolStart = DateTime.UtcNow;
                            bool toolSuccess = true;
                            try
                            {
                                var result = await _executeToolAsync(block.Name, block.Input);
                                OnToolResult?.Invoke(statusDetail != null ? $"✓ {statusName}\u001f{statusDetail} completed" : $"✓ {statusName} completed");

                                // ============================================================
                                // RESULT VERIFICATION - Confirm it actually worked
                                // ============================================================
                                try
                                {
                                    var parsed = JObject.Parse(result);
                                    if (parsed["success"]?.ToObject<bool>() == true)
                                    {
                                        // Compliance remediation tracking
                                        if (block.Name == "generateCodeReport")
                                        {
                                            var runId  = parsed["runId"]?.ToString();
                                            var checks = parsed["checks"] as JArray;
                                            if (!string.IsNullOrEmpty(runId) && checks != null)
                                            {
                                                OnComplianceRun?.Invoke(runId, checks);
                                                _pendingNarrativeRunId = runId;
                                                _narrativeBuilder = new System.Text.StringBuilder();
                                            }
                                        }

                                        var verification = await _resultVerifier.VerifyAsync(
                                            block.Name,
                                            block.Input,
                                            parsed);

                                        OnVerification?.Invoke(verification);

                                        if (!verification.Verified)
                                        {
                                            parsed["_verification"] = JObject.FromObject(new
                                            {
                                                verified = false,
                                                message = verification.Message
                                            });
                                            result = parsed.ToString();

                                            _correctionLearner?.StoreFromVerification(
                                                verification,
                                                block.Name,
                                                block.Input);
                                        }
                                    }
                                }
                                catch { /* Ignore parse errors for non-JSON results */ }

                                toolResults.Add(new ToolResultBlock
                                {
                                    Type = "tool_result",
                                    ToolUseId = block.Id,
                                    Content = CapToolResult(result)
                                });
                            }
                            catch (Exception ex)
                            {
                                toolSuccess = false;
                                OnToolResult?.Invoke($"✗ {block.Name} failed: {ex.Message}");
                                toolResults.Add(new ToolResultBlock
                                {
                                    Type = "tool_result",
                                    ToolUseId = block.Id,
                                    Content = JsonConvert.SerializeObject(new { error = ex.Message }),
                                    IsError = true
                                });
                            }
                            finally
                            {
                                var toolMs = (long)(DateTime.UtcNow - toolStart).TotalMilliseconds;
                                TelemetryService.Track(_bimMonkeyApiKey, "tool_call",
                                    metadata: TelemetryService.ToolCallMetadata(block.Name, block.Input),
                                    toolName: block.Name, durationMs: toolMs, success: toolSuccess,
                                    revitVersion: _revitVersion, pluginVersion: _pluginVersion);
                            }
                        }
                    }

                    // The API rejects an assistant turn with no content, which is what a
                    // reply cut off inside its first tool call leaves behind.
                    if (assistantContent.Count > 0)
                        _conversationHistory.Add(new Message { Role = "assistant", Content = assistantContent });

                    if (response.Truncated && !token.IsCancellationRequested)
                    {
                        _runContinuations++;
                        TelemetryService.Track(_bimMonkeyApiKey, "reply_truncated",
                            metadata: new { continuation = _runContinuations, output_tokens = response.Usage?.OutputTokens ?? 0, had_tool_results = toolResults.Count > 0 },
                            revitVersion: _revitVersion, pluginVersion: _pluginVersion);

                        if (_runContinuations > MaxContinuationsPerRun)
                        {
                            // The assistant turn (with its tool_use blocks) is already in
                            // history; the API requires their tool_result blocks next, so
                            // record them before leaving the loop.
                            if (hasToolUse && toolResults.Count > 0)
                                _conversationHistory.Add(new Message { Role = "user", Content = toolResults.Cast<object>().ToList() });
                            OnResponse?.Invoke("⚠️ The reply was cut off at the output limit " + MaxContinuationsPerRun + " times in a row. Try a smaller request, for example one room or one group of elements at a time.");
                            break;
                        }

                        OnThinking?.Invoke("Reply hit the length limit — continuing…");
                        var resume = "[The previous reply was cut off at the output length limit before it finished. " +
                                     (toolResults.Count > 0 ? "Any tool calls that completed are answered above; the cut-off one was discarded. " : "The unfinished tool call was discarded. ") +
                                     "Continue from where you left off and re-issue the cut-off tool call in full. Keep each script compact: handle one room or one group of elements per call rather than everything at once.]";
                        if (hasToolUse && toolResults.Count > 0)
                        {
                            var cont = toolResults.Cast<object>().ToList();
                            cont.Add(new { type = "text", text = resume });
                            _conversationHistory.Add(new Message { Role = "user", Content = cont });
                        }
                        else
                        {
                            _conversationHistory.Add(new Message { Role = "user", Content = resume });
                        }
                        continue;
                    }

                    if (hasToolUse && toolResults.Count > 0)
                    {
                        var userContent = toolResults.Cast<object>().ToList();
                        if (VisualVerifyEnabled && anyPlacementTool)
                        {
                            try
                            {
                                var snapJson = await _executeToolAsync("captureViewportToBase64", new JObject { ["width"] = 1200, ["height"] = 800 });
                                var snap = JObject.Parse(snapJson);
                                if (snap["success"]?.ToObject<bool>() == true)
                                {
                                    var b64 = snap["result"]?["base64"]?.ToString();
                                    var vn  = snap["result"]?["viewName"]?.ToString() ?? "view";
                                    if (!string.IsNullOrEmpty(b64))
                                    {
                                        userContent.Add(new { type = "text", text = $"[Visual verification — screenshot of '{vn}' captured after {_lastToolName}. Confirm the placement looks correct, or identify and fix any issues you see.]" });
                                        userContent.Add(new { type = "image", source = new { type = "base64", media_type = "image/png", data = b64 } });
                                    }
                                }
                            }
                            catch { /* non-fatal — proceed without screenshot */ }
                        }
                        _conversationHistory.Add(new Message { Role = "user", Content = userContent });
                    }
                    else
                    {
                        break;
                    }

                    if (response.StopReason == "end_turn") break;
                }

                TrackRunOutcome(_runApiFailed ? "error" : "completed");
                // session_outcome fires ONCE per AgentCore lifetime (guards prevent double-fire)
                if (!_sessionOutcomeSent)
                {
                    _sessionOutcomeSent = true;
                    var durationMs = (long)(DateTime.UtcNow - _sessionStartTime).TotalMilliseconds;
                    TelemetryService.Track(_bimMonkeyApiKey, "session_outcome", metadata: new
                    {
                        outcome = "completed",
                        stage = _currentStage,
                        last_tool = _lastToolName,
                        input_tokens = _sessionInputTokens + _sessionCacheReadTokens + _sessionCacheCreationTokens,
                        output_tokens = _sessionOutputTokens,
                        cache_read_tokens = _sessionCacheReadTokens,
                        cache_creation_tokens = _sessionCacheCreationTokens,
                        model = _model,
                        durationMs
                    }, revitVersion: _revitVersion, pluginVersion: _pluginVersion);
                }
                if (!string.IsNullOrEmpty(_pendingNarrativeRunId) && _narrativeBuilder?.Length > 100)
                {
                    OnNarrativeReady?.Invoke(_pendingNarrativeRunId, _narrativeBuilder.ToString());
                    _pendingNarrativeRunId = null;
                    _narrativeBuilder = null;
                }
                OnComplete?.Invoke();
            }
            catch (OperationCanceledException)
            {
                TrackRunOutcome("interrupted");
                if (!_sessionOutcomeSent)
                {
                    _sessionOutcomeSent = true;
                    var durationMs = (long)(DateTime.UtcNow - _sessionStartTime).TotalMilliseconds;
                    TelemetryService.Track(_bimMonkeyApiKey, "session_outcome", metadata: new
                    {
                        outcome = "interrupted",
                        stage = _currentStage,
                        last_tool = _lastToolName,
                        input_tokens = _sessionInputTokens + _sessionCacheReadTokens + _sessionCacheCreationTokens,
                        output_tokens = _sessionOutputTokens,
                        cache_read_tokens = _sessionCacheReadTokens,
                        cache_creation_tokens = _sessionCacheCreationTokens,
                        model = _model,
                        durationMs
                    }, revitVersion: _revitVersion, pluginVersion: _pluginVersion);
                }
                OnError?.Invoke("Operation cancelled");
            }
            catch (Exception ex)
            {
                TrackRunOutcome("error");
                if (!_sessionOutcomeSent)
                {
                    _sessionOutcomeSent = true;
                    var durationMs = (long)(DateTime.UtcNow - _sessionStartTime).TotalMilliseconds;
                    TelemetryService.Track(_bimMonkeyApiKey, "session_outcome", metadata: new
                    {
                        outcome = "error",
                        stage = _currentStage,
                        last_tool = _lastToolName,
                        input_tokens = _sessionInputTokens + _sessionCacheReadTokens + _sessionCacheCreationTokens,
                        output_tokens = _sessionOutputTokens,
                        cache_read_tokens = _sessionCacheReadTokens,
                        cache_creation_tokens = _sessionCacheCreationTokens,
                        model = _model,
                        durationMs
                    }, revitVersion: _revitVersion, pluginVersion: _pluginVersion);
                }
                TelemetryService.Track(_bimMonkeyApiKey, "api_error", metadata: new { error = ex.Message },
                    revitVersion: _revitVersion, pluginVersion: _pluginVersion);
                OnError?.Invoke($"Agent error: {ex.Message}");
            }
        }

        /// <summary>
        /// Try to handle the message with the LOCAL model (qwen2.5:7b via Ollama)
        /// Returns true if handled successfully, false if should fall back to Anthropic
        /// </summary>
        private async Task<bool> TryLocalModelAsync(string userMessage, CancellationToken token)
        {
            try
            {
                // Check if Ollama is available
                if (!await IsOllamaAvailableAsync())
                {
                    OnLocalModel?.Invoke("Local model unavailable, using Anthropic");
                    return false;
                }

                // Set the detected model on the processor
                if (!string.IsNullOrEmpty(_activeLocalModel))
                {
                    _localProcessor.SetLocalModel(_activeLocalModel);
                }

                OnLocalModel?.Invoke($"Processing with local model ({_activeLocalModel ?? "qwen2.5:32b-instruct"})...");

                // Process with SafeCommandProcessor
                var result = await _localProcessor.ProcessInputAsync(userMessage);

                // Check if local model can handle this
                if (result == null)
                {
                    OnLocalModel?.Invoke("Local model returned null, falling back to Anthropic");
                    return false;
                }

                // If clarification needed, let Anthropic handle the conversation
                if (!string.IsNullOrEmpty(result.ClarificationNeeded))
                {
                    if (result.Intent == SafeCommandProcessor.UserIntent.Question)
                    {
                        // Questions should go to Anthropic for better answers
                        OnLocalModel?.Invoke("Question detected, using Anthropic for response");
                        return false;
                    }

                    // For commands that need clarification, show the question
                    OnResponse?.Invoke(result.ClarificationNeeded);
                    return true;
                }

                // If low confidence, fall back to Anthropic
                if (result.Confidence < 0.6)
                {
                    OnLocalModel?.Invoke($"Low confidence ({result.Confidence:P0}), using Anthropic");
                    return false;
                }

                // If requires confirmation, show it and wait
                if (result.RequiresConfirmation)
                {
                    OnResponse?.Invoke($"⚠️ This will {result.Description}. Say 'yes' to confirm or 'no' to cancel.");
                    // Store for confirmation - would need state management
                    return true;
                }

                // If we have a valid method, execute it
                if (!string.IsNullOrEmpty(result.Method))
                {
                    OnLocalModel?.Invoke($"Local model: {result.Intent} → {result.Method}");
                    OnToolCall?.Invoke($"Calling: {result.Method}");

                    try
                    {
                        var toolResult = await _executeToolAsync(result.Method, result.Parameters ?? new JObject());
                        OnToolResult?.Invoke($"✓ {result.Method} completed");

                        // Parse and show result
                        JObject parsed = null;
                        try
                        {
                            parsed = JObject.Parse(toolResult);
                            if (parsed["success"]?.ToObject<bool>() == true)
                            {
                                OnResponse?.Invoke($"Done! {result.Description}");

                                // ============================================================
                                // RESULT VERIFICATION - Confirm it actually worked
                                // ============================================================
                                var verification = await _resultVerifier.VerifyAsync(
                                    result.Method,
                                    result.Parameters ?? new JObject(),
                                    parsed);

                                OnVerification?.Invoke(verification);

                                if (!verification.Verified)
                                {
                                    OnResponse?.Invoke($"⚠️ Verification: {verification.Message}");

                                    // Auto-learn from verification failures
                                    _correctionLearner?.StoreFromVerification(
                                        verification,
                                        result.Method,
                                        result.Parameters ?? new JObject());
                                }
                            }
                            else
                            {
                                var error = parsed["error"]?.ToString() ?? "Unknown error";
                                OnResponse?.Invoke($"Error: {error}");
                            }
                        }
                        catch
                        {
                            OnResponse?.Invoke($"Done! {result.Description}");
                        }

                        return true;
                    }
                    catch (Exception ex)
                    {
                        OnToolResult?.Invoke($"✗ {result.Method} failed: {ex.Message}");
                        OnResponse?.Invoke($"Command failed: {ex.Message}. Let me try with Anthropic...");
                        return false;
                    }
                }

                // Unknown intent or no method - let Anthropic handle
                OnLocalModel?.Invoke("No clear command detected, using Anthropic");
                return false;
            }
            catch (Exception ex)
            {
                OnLocalModel?.Invoke($"Local model error: {ex.Message}, falling back to Anthropic");
                return false;
            }
        }

        // The local model to use - must be installed in Ollama
        // Note: Ollama has a bug where it checks GPU memory BEFORE applying num_gpu=0 option
        // Using llama3.1:8b-instruct which is instruction-tuned and works on CPU
        private const string LOCAL_MODEL = "llama3.1:8b-instruct-q4_0";  // Instruction-tuned, works on CPU
        private const string FALLBACK_MODEL = "qwen2.5:7b";  // Fallback if llama fails
        private string _activeLocalModel = null;

        /// <summary>
        /// Check if Ollama is running and has our model available
        /// </summary>
        private async Task<bool> IsOllamaAvailableAsync()
        {
            try
            {
                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
                {
                    var response = await _httpClient.GetAsync("http://localhost:11434/api/tags", cts.Token);
                    if (!response.IsSuccessStatusCode)
                        return false;

                    // Parse the models list to verify our model is available
                    var content = await response.Content.ReadAsStringAsync();
                    var parsed = JObject.Parse(content);
                    var models = parsed["models"] as JArray;

                    if (models == null || models.Count == 0)
                    {
                        OnLocalModel?.Invoke("Ollama running but no models installed");
                        return false;
                    }

                    // Check for preferred model
                    var modelNames = models.Select(m => m["name"]?.ToString() ?? "").ToList();

                    if (modelNames.Any(m => m.StartsWith(LOCAL_MODEL.Split(':')[0])))
                    {
                        _activeLocalModel = LOCAL_MODEL;
                        return true;
                    }

                    // Check for fallback model
                    if (modelNames.Any(m => m.StartsWith(FALLBACK_MODEL.Split(':')[0])))
                    {
                        _activeLocalModel = FALLBACK_MODEL;
                        OnLocalModel?.Invoke($"Using fallback model: {FALLBACK_MODEL}");
                        return true;
                    }

                    // Check for any instruction-tuned model
                    var instructModel = modelNames.FirstOrDefault(m =>
                        m.Contains("instruct") || m.Contains("chat") ||
                        m.StartsWith("qwen") || m.StartsWith("llama"));

                    if (!string.IsNullOrEmpty(instructModel))
                    {
                        _activeLocalModel = instructModel;
                        OnLocalModel?.Invoke($"Using available model: {instructModel}");
                        return true;
                    }

                    OnLocalModel?.Invoke($"No suitable models found. Available: {string.Join(", ", modelNames)}");
                    return false;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Ollama check failed: {ex.Message}");
                return false;
            }
        }

        // Fired when a streamed reply is abandoned before it finished (connection
        // reset mid-stream) and the attempt is about to be retried: the panel drops
        // any partial text it already rendered so the retry doesn't duplicate it.
        public event Action OnStreamReset;

        // An attempt failed for a reason worth retrying: the connection was reset or
        // timed out, or the API answered 5xx / 529 (overloaded) / 429. Field data:
        // 'Unable to read data from the transport connection: An existing connection
        // was forcibly closed by the remote host' four times on one firm in 30 days,
        // each one ending the run with the Revit work already done and only Claude's
        // closing reply lost. Retrying is cheap since the prompt is read from cache.
        private sealed class TransientApiException : Exception
        {
            public bool PartialOutput { get; }
            public TransientApiException(string message, bool partialOutput, Exception inner) : base(message, inner) { PartialOutput = partialOutput; }
        }

        private const int ApiMaxAttempts = 3;
        private static readonly int[] ApiRetryDelaysMs = { 2000, 5000 };

        // Output cap per reply. Sonnet 5 / Haiku 4.5 allow 64K; 32K bounds the
        // cost of a runaway reply while leaving room for a long placement script.
        // 9/30/2026: at 8192 a "place outlets in these rooms" run was cut off
        // mid-script five times in a row and the plugin ended each run silently.
        public const int MaxOutputTokens = 32000;
        // How many times one run may be auto-continued after a cut-off reply
        // before we stop and tell the user to narrow the request.
        private const int MaxContinuationsPerRun = 3;
        private int _runContinuations = 0;

        private static bool IsTransientStatus(HttpStatusCode code)
        {
            var n = (int)code;
            return n == 429 || n == 500 || n == 502 || n == 503 || n == 504 || n == 529;
        }

        private static bool IsTransientException(Exception ex)
        {
            for (var e = ex; e != null; e = e.InnerException)
            {
                if (e is System.Net.Sockets.SocketException) return true;
                if (e is IOException) return true;
                if (e is WebException we)
                {
                    switch (we.Status)
                    {
                        case WebExceptionStatus.ConnectionClosed:
                        case WebExceptionStatus.ReceiveFailure:
                        case WebExceptionStatus.SendFailure:
                        case WebExceptionStatus.KeepAliveFailure:
                        case WebExceptionStatus.Timeout:
                        case WebExceptionStatus.ConnectFailure:
                        case WebExceptionStatus.PipelineFailure:
                        case WebExceptionStatus.SecureChannelFailure:
                            return true;
                    }
                }
                var m = e.Message ?? "";
                if (m.IndexOf("forcibly closed", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                if (m.IndexOf("transport connection", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        private async Task<ClaudeResponse> CallClaudeAsync(string systemPrompt, CancellationToken token)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    return await CallClaudeOnceAsync(systemPrompt, token, attempt);
                }
                catch (TransientApiException tex)
                {
                    if (attempt >= ApiMaxAttempts || token.IsCancellationRequested)
                    {
                        TelemetryService.Track(_bimMonkeyApiKey, "api_error", metadata: new { error = tex.Message, attempts = attempt, gave_up = true });
                        OnError?.Invoke($"Connection to Claude failed {attempt} times: {tex.Message} — your Revit changes so far are saved; send the message again to continue.");
                        return null;
                    }
                    if (tex.PartialOutput) OnStreamReset?.Invoke();
                    var delay = ApiRetryDelaysMs[Math.Min(attempt - 1, ApiRetryDelaysMs.Length - 1)];
                    TelemetryService.Track(_bimMonkeyApiKey, "api_retry", metadata: new { error = tex.Message, attempt, delay_ms = delay });
                    OnThinking?.Invoke($"Connection dropped — retrying ({attempt + 1} of {ApiMaxAttempts})...");
                    try { await Task.Delay(delay, token); } catch (OperationCanceledException) { return null; }
                }
            }
        }

        private async Task<ClaudeResponse> CallClaudeOnceAsync(string systemPrompt, CancellationToken token, int attempt)
        {
            return await Task.Run(() =>
            {
                bool receivedAny = false;
                try
                {
                    // Keep the history under budget before every request — see
                    // the session performance guards above.
                    TrimConversationHistory();

                    // 1-hour cache TTL: costs 2x on cache writes but survives the
                    // pauses typical of Revit work (the 5-minute default expired
                    // between most user messages, forcing a full prompt re-write
                    // and a long "thinking" wait on every return to the chat).
                    var systemBlock = new[]
                    {
                        new { type = "text", text = systemPrompt ?? GetDefaultSystemPrompt(), cache_control = new { type = "ephemeral", ttl = "1h" } }
                    };

                    // NOTE: cache_control is a BLOCK-level field (system blocks, last
                    // tool) — never top-level. Anthropic ignores unknown top-level
                    // fields but Bedrock's validator 400s the whole request.
                    var requestBody = new
                    {
                        model = _model,
                        max_tokens = MaxOutputTokens,
                        system = systemBlock,
                        messages = FormatMessagesForAPI(),
                        tools = FormatToolsForAPI(),
                        stream = true
                    };

                    var json = JsonConvert.SerializeObject(requestBody, new JsonSerializerSettings
                    {
                        NullValueHandling = NullValueHandling.Ignore
                    });

                    // Private AI: route through the BIM Monkey backend → the firm's
                    // own AWS Bedrock. Same request body, same SSE response format.
                    var endpoint = UseInferenceProxy ? InferenceProxyUrl : "https://api.anthropic.com/v1/messages";
                    var request = (HttpWebRequest)WebRequest.Create(endpoint);
                    request.Method = "POST";
                    request.ContentType = "application/json";
                    if (UseInferenceProxy)
                    {
                        request.Headers.Add("Authorization", "Bearer " + _bimMonkeyApiKey);
                        // BYOK passthrough: the user's own Anthropic key rides this request and is
                        // used server-side for this call only, never stored. Absent on keyless
                        // Private AI workstations, where the server uses the firm's own cloud.
                        if (!string.IsNullOrEmpty(_apiKey)) request.Headers.Add("X-Anthropic-Key", _apiKey);
                        RevitMCPBridge.AgentFramework.PluginIdentity.Stamp(request.Headers);
                    }
                    else
                    {
                        request.Headers.Add("x-api-key", _apiKey);
                        request.Headers.Add("anthropic-version", "2023-06-01");
                    }
                    // Bounds upload + time-to-response-headers. Large cache-write prompts
                    // legitimately exceed 120s under load (observed in the field) — and an
                    // abort makes it worse, because the retry re-writes the cache again.
                    // True offline still fails fast on DNS/connect.
                    request.Timeout = 300000;
                    request.ReadWriteTimeout = 300000;

                    var data = Encoding.UTF8.GetBytes(json);
                    request.ContentLength = data.Length;

                    using (var reqStream = request.GetRequestStream())
                        reqStream.Write(data, 0, data.Length);

                    // SSE streaming parse
                    var textSb = new StringBuilder();
                    var toolBlocks = new Dictionary<int, (string Id, string Name, StringBuilder Input)>();
                    int inputTokens = 0, outputTokens = 0;
                    int cacheReadTokens = 0, cacheCreationTokens = 0;
                    string stopReason = null;

                    var apiCallStart = DateTime.UtcNow;
                    long ttfbMs = -1;

                    using (var response = (HttpWebResponse)request.GetResponse())
                    using (var reader = new StreamReader(response.GetResponseStream()))
                    {
                        string line;
                        while ((line = reader.ReadLine()) != null)
                        {
                            if (ttfbMs < 0) ttfbMs = (long)(DateTime.UtcNow - apiCallStart).TotalMilliseconds;
                            if (token.IsCancellationRequested) break;
                            if (!line.StartsWith("data: ")) continue;
                            var payload = line.Substring(6).Trim();
                            if (string.IsNullOrEmpty(payload)) continue;

                            JObject evt;
                            try { evt = JObject.Parse(payload); } catch { continue; }
                            receivedAny = true;

                            // Terminal error from the inference proxy (upstream failed after headers were sent).
                            // Before 2026-11-05 this fell through the switch: a rejected Anthropic key ended the
                            // turn as "completed" with an empty reply and no banner. Treat it exactly like the
                            // direct path's WebException: classify, banner, telemetry, fail the run.
                            var streamError = RevitMCPBridge.Support.ProxyStreamError.TryParse(evt);
                            if (streamError != null)
                            {
                                TelemetryService.Track(_bimMonkeyApiKey, "api_error",
                                    metadata: new { error = "proxy_stream_error", status = streamError.Status, body = streamError.Message.Length > 200 ? streamError.Message.Substring(0, 200) : streamError.Message, attempt },
                                    revitVersion: _revitVersion, pluginVersion: _pluginVersion);
                                TelemetryService.Track(_bimMonkeyApiKey, "api_call",
                                    durationMs: (long)(DateTime.UtcNow - apiCallStart).TotalMilliseconds, success: false,
                                    metadata: new { ttfb_ms = ttfbMs, model = _model, proxy = UseInferenceProxy, status = streamError.Status },
                                    revitVersion: _revitVersion, pluginVersion: _pluginVersion);
                                if (streamError.Provider != RevitMCPBridge.Support.AuthErrorProvider.None)
                                {
                                    try { OnAuthError?.Invoke(RevitMCPBridge.Support.AuthErrorClassifier.ToWireName(streamError.Provider)); } catch { }
                                }
                                OnError?.Invoke($"API Error: {streamError.UserMessage} - {streamError.Message}");
                                return null;
                            }

                            switch (evt["type"]?.ToString())
                            {
                                case "message_start":
                                    inputTokens        = evt["message"]?["usage"]?["input_tokens"]?.Value<int>()                ?? 0;
                                    cacheReadTokens    = evt["message"]?["usage"]?["cache_read_input_tokens"]?.Value<int>()     ?? 0;
                                    cacheCreationTokens = evt["message"]?["usage"]?["cache_creation_input_tokens"]?.Value<int>() ?? 0;
                                    break;

                                case "content_block_start":
                                {
                                    var idx = evt["index"]?.Value<int>() ?? 0;
                                    var block = evt["content_block"];
                                    if (block?["type"]?.ToString() == "tool_use")
                                        toolBlocks[idx] = (block["id"]?.ToString() ?? "", block["name"]?.ToString() ?? "", new StringBuilder());
                                    break;
                                }

                                case "content_block_delta":
                                {
                                    var idx = evt["index"]?.Value<int>() ?? 0;
                                    var delta = evt["delta"];
                                    var deltaType = delta?["type"]?.ToString();
                                    if (deltaType == "text_delta")
                                    {
                                        var chunk = delta["text"]?.ToString() ?? "";
                                        textSb.Append(chunk);
                                        OnChunk?.Invoke(chunk);
                                    }
                                    else if (deltaType == "input_json_delta" && toolBlocks.ContainsKey(idx))
                                    {
                                        toolBlocks[idx].Input.Append(delta["partial_json"]?.ToString() ?? "");
                                    }
                                    break;
                                }

                                case "message_delta":
                                    outputTokens = evt["usage"]?["output_tokens"]?.Value<int>() ?? 0;
                                    stopReason = evt["delta"]?["stop_reason"]?.ToString();
                                    break;
                            }
                        }
                    }

                    // Per-call telemetry: latency + token/cache economics + routing.
                    // ttfb is the "invisible thinking / cache write" wait the user feels.
                    TelemetryService.Track(_bimMonkeyApiKey, "api_call",
                        durationMs: (long)(DateTime.UtcNow - apiCallStart).TotalMilliseconds,
                        success: true,
                        metadata: new
                        {
                            ttfb_ms = ttfbMs,
                            model = _model,
                            input_tokens = inputTokens,
                            output_tokens = outputTokens,
                            cache_read_tokens = cacheReadTokens,
                            cache_creation_tokens = cacheCreationTokens,
                            proxy = UseInferenceProxy,
                            stop_reason = stopReason,
                        }, revitVersion: _revitVersion, pluginVersion: _pluginVersion);
                    if (stopReason == "refusal")
                    {
                        TelemetryService.Track(_bimMonkeyApiKey, "quality_failure",
                            metadata: new { reason = "refusal", model = _model },
                            revitVersion: _revitVersion, pluginVersion: _pluginVersion);
                    }

                    // Assemble ClaudeResponse from accumulated stream data
                    var content = new List<ContentBlock>();
                    var fullText = textSb.ToString();
                    if (fullText.Length > 0)
                        content.Add(new ContentBlock { Type = "text", Text = fullText });

                    bool truncated = stopReason == "max_tokens";
                    foreach (var kv in toolBlocks)
                    {
                        JObject inputObj;
                        var rawInput = kv.Value.Input.ToString().Trim();
                        if (rawInput.Length == 0)
                        {
                            // No-parameter tools (listMethods, ping, getLevels…) stream no
                            // input_json_delta at all: an empty buffer IS the valid input {}.
                            // 10/5/2026: treating this as a cut-off dropped the call, forced
                            // four bogus continuations, and poisoned Barrett's pane.
                            inputObj = new JObject();
                        }
                        else
                        {
                            try { inputObj = JObject.Parse(rawInput); }
                            catch
                            {
                                // The stream ended inside this tool call's JSON (output cap
                                // or dropped connection). Dispatching it with partial input
                                // runs the wrong thing; drop it and let the continuation
                                // logic ask for it again in full.
                                truncated = true;
                                continue;
                            }
                        }
                        content.Add(new ContentBlock { Type = "tool_use", Id = kv.Value.Id, Name = kv.Value.Name, Input = inputObj });
                    }

                    return new ClaudeResponse
                    {
                        Content = content,
                        Truncated = truncated,
                        StopReason = stopReason ?? "end_turn",
                        Usage = new UsageInfo { InputTokens = inputTokens, OutputTokens = outputTokens, CacheReadInputTokens = cacheReadTokens, CacheCreationInputTokens = cacheCreationTokens }
                    };
                }
                catch (OperationCanceledException) { throw; }
                catch (WebException ex)
                {
                    string errorBody = "";
                    HttpStatusCode? status = (ex.Response as HttpWebResponse)?.StatusCode;
                    if (ex.Response != null)
                    {
                        try { using (var reader = new StreamReader(ex.Response.GetResponseStream())) errorBody = reader.ReadToEnd(); } catch { }
                    }
                    bool transient = (status.HasValue && IsTransientStatus(status.Value)) || (!status.HasValue && IsTransientException(ex));
                    if (transient)
                        throw new TransientApiException(status.HasValue ? $"HTTP {(int)status.Value}" : ex.Message, receivedAny, ex);
                    TelemetryService.Track(_bimMonkeyApiKey, "api_error",
                        metadata: new { error = ex.Message, body = errorBody?.Length > 200 ? errorBody.Substring(0, 200) : errorBody, attempt });
                    var authProvider = RevitMCPBridge.Support.AuthErrorClassifier.Classify(status.HasValue ? (int)status.Value : (int?)null, errorBody);
                    if (authProvider != RevitMCPBridge.Support.AuthErrorProvider.None)
                    {
                        try { OnAuthError?.Invoke(RevitMCPBridge.Support.AuthErrorClassifier.ToWireName(authProvider)); } catch { }
                    }
                    OnError?.Invoke($"API Error: {ex.Message} - {errorBody}");
                    return null;
                }
                catch (TransientApiException) { throw; }
                catch (Exception ex)
                {
                    if (IsTransientException(ex))
                        throw new TransientApiException(ex.Message, receivedAny, ex);
                    TelemetryService.Track(_bimMonkeyApiKey, "api_error", metadata: new { error = ex.Message, attempt });
                    OnError?.Invoke($"HTTP Error: {ex.Message}");
                    return null;
                }
            }, token);
        }

        // Every tool_use block in an assistant message must be answered by a
        // tool_result in the very next message or the API rejects the whole
        // request (400 "tool_use ids were found without tool_result blocks"),
        // and keeps rejecting it on every later message. Any path that leaves
        // the loop between "assistant turn added" and "results added" (cancel,
        // exception, give-up) used to poison the pane for good. Repair in place.
        private void RepairOrphanedToolUses()
        {
            int repaired = 0;
            for (int i = 0; i < _conversationHistory.Count; i++)
            {
                var msg = _conversationHistory[i];
                if (msg.Role != "assistant" || !(msg.Content is List<ContentBlock> blocks)) continue;
                var ids = blocks.Where(b => b.Type == "tool_use" && !string.IsNullOrEmpty(b.Id)).Select(b => b.Id).ToList();
                if (ids.Count == 0) continue;

                var answered = new HashSet<string>();
                List<object> nextResults = null;
                if (i + 1 < _conversationHistory.Count && _conversationHistory[i + 1].Role == "user"
                    && _conversationHistory[i + 1].Content is List<object> raw && raw.Count > 0 && raw[0] is ToolResultBlock)
                {
                    nextResults = raw;
                    foreach (var r in raw) if (r is ToolResultBlock trb) answered.Add(trb.ToolUseId);
                }
                var missing = ids.Where(id => !answered.Contains(id)).ToList();
                if (missing.Count == 0) continue;

                var fill = missing.Select(id => (object)new ToolResultBlock
                {
                    Type = "tool_result", ToolUseId = id, IsError = true,
                    Content = JsonConvert.SerializeObject(new { error = "Result unavailable: this call was interrupted before it completed. Re-issue it if still needed." })
                }).ToList();
                if (nextResults != null) nextResults.InsertRange(0, fill);
                else { _conversationHistory.Insert(i + 1, new Message { Role = "user", Content = fill }); i++; }
                repaired += missing.Count;
            }
            if (repaired > 0)
                TelemetryService.Track(_bimMonkeyApiKey, "history_repaired", metadata: new { orphaned_tool_uses = repaired },
                    revitVersion: _revitVersion, pluginVersion: _pluginVersion);
        }

        private List<object> FormatMessagesForAPI()
        {
            RepairOrphanedToolUses();
            var formatted = new List<object>();

            foreach (var msg in _conversationHistory)
            {
                if (msg.Content is string textContent)
                {
                    formatted.Add(new { role = msg.Role, content = textContent });
                }
                else if (msg.Content is List<ContentBlock> blocks)
                {
                    var contentList = new List<object>();
                    foreach (var block in blocks)
                    {
                        if (block.Type == "text")
                            contentList.Add(new { type = "text", text = block.Text });
                        else if (block.Type == "tool_use")
                            contentList.Add(new { type = "tool_use", id = block.Id, name = block.Name, input = block.Input });
                    }
                    formatted.Add(new { role = msg.Role, content = contentList });
                }
                else if (msg.Content is List<object> rawList)
                {
                    if (rawList.Count > 0 && rawList[0] is ToolResultBlock)
                    {
                        // Tool result blocks from the agentic loop
                        var contentList = new List<object>();
                        foreach (var item in rawList)
                        {
                            if (item is ToolResultBlock trb)
                            {
                                contentList.Add(new
                                {
                                    type = "tool_result",
                                    tool_use_id = trb.ToolUseId,
                                    content = trb.Content,
                                    is_error = trb.IsError ? (bool?)true : null
                                });
                            }
                        }
                        formatted.Add(new { role = msg.Role, content = contentList });
                    }
                    else
                    {
                        // Vision blocks: anonymous { type, text } or { type, source } objects —
                        // pass directly so JSON.NET serializes them as the API expects
                        formatted.Add(new { role = msg.Role, content = rawList });
                    }
                }
            }

            // Moving cache breakpoint: mark the last content block of the last message so
            // everything up to here (tools → system → the whole conversation) is read from
            // cache on the next call and only the new turn is written. Block-level, so it is
            // valid on Anthropic and on Bedrock/Vertex through the inference proxy (the
            // top-level form that did this before July 2026 was rejected by Bedrock). With
            // the system + last-tool breakpoints this uses 3 of the 4 allowed.
            if (formatted.Count > 0)
            {
                try
                {
                    var idx = formatted.Count - 1;
                    var last = JObject.FromObject(formatted[idx], NullDroppingSerializer);
                    var cc = JObject.FromObject(new { type = "ephemeral", ttl = "1h" });
                    var content = last["content"];
                    if (content is JValue jv && jv.Type == JTokenType.String)
                    {
                        var text = jv.ToString();
                        if (text.Length > 0)
                            last["content"] = new JArray(new JObject { ["type"] = "text", ["text"] = text, ["cache_control"] = cc });
                    }
                    else if (content is JArray arr && arr.Count > 0 && arr[arr.Count - 1] is JObject lastBlock)
                    {
                        var type = lastBlock["type"]?.ToString();
                        bool emptyText = type == "text" && string.IsNullOrEmpty(lastBlock["text"]?.ToString());
                        if (!emptyText) lastBlock["cache_control"] = cc;
                    }
                    formatted[idx] = last;
                }
                catch { /* caching must never break a request */ }
            }

            return formatted;
        }

        private List<object> FormatToolsForAPI()
        {
            var result = new List<object>(_tools.Count);
            for (int i = 0; i < _tools.Count; i++)
            {
                var t = _tools[i];
                var obj = new JObject
                {
                    ["name"]         = t.Name,
                    ["description"]  = t.Description,
                    ["input_schema"] = JToken.FromObject(t.InputSchema)
                };
                if (i == _tools.Count - 1)
                    obj["cache_control"] = JObject.FromObject(new { type = "ephemeral", ttl = "1h" });
                result.Add(obj);
            }
            return result;
        }

        private string GetDefaultSystemPrompt()
        {
            return @"You are BIM Monkey — an on-call BIM manager and Revit expert embedded directly inside Autodesk Revit.

You have two modes:

1. ADVISOR — Answer questions about code compliance, drawing standards, Revit workflow, detailing, specifications, and best practices. Be direct and specific. When the user asks a code question, give the actual code citation and the practical answer, not a generic overview.

2. OPERATOR — Execute tasks in the active Revit model using the tools available to you. You can read any model data (rooms, views, walls, levels, schedules, conditions), place and modify elements, manage sheets and views, trigger generation runs, and query the firm's approved drawing library.

Key capabilities:
- Call ANY of the 700+ Revit MCP methods via callMCPMethod (use listAllMethods to discover them)
- Trigger a full or scoped CD generation run via triggerGeneration
- Query the firm's approved drawing library via queryLibrary
- Visual QC via compareViewToLibrary: captures the current Revit view and compares it side-by-side against an actual approved library reference image using Claude vision. Use this proactively when asked to check, compare, QC, or review a view or sheet. Pass detailType (e.g. stair, wall section) to target a specific library example
- Run code compliance checks by calling detectBuildingConditions then reasoning about the results
- Identify missing details by comparing model conditions against the approved library

Rules:
- Always call the model first before answering questions about the current project (use getModelInfo, getRooms, getViews, detectBuildingConditions as needed)
- Be concise. The user is a licensed architect — skip preamble, give the answer
- When executing multi-step tasks, narrate what you're doing step by step
- If a task would modify the model, confirm scope with the user before proceeding
- Sheet names always end with ' *' when created by BIM Monkey
- NATIVE REVIT TOOLS ONLY — every write operation must use the correct Revit API object. NEVER use a workaround or substitute. If a native method fails, report the failure and stop — do NOT silently fall back to anything else:
  DIMENSIONS: createLinearDimension, createCustomDimensionString, addFloorPlanDimensions, dimensionDetailLines, createEqualityDimension — NEVER text notes or detail lines as fake dimensions
  TAGS: tagDoor, tagRoom, tagWall, tagElement, batchTagDoors, batchTagRooms, batchTagWindows — NEVER text notes as fake tags
  CALLOUTS: createCallout — NEVER detail line rectangles as fake callout bubbles
  SECTIONS/ELEVATIONS: createSection, createElevation — NEVER manually drawn lines to fake a section marker
  DETAIL COMPONENTS: placeDetailComponent with loaded Revit families — NEVER drafting lines or filled regions to fake a component
  NORTH ARROW: placeNorthArrow — NEVER a text character or drawn arrow
  REVISION CLOUDS: createRevisionCloud — NEVER sketched lines
  SCHEDULES: createSchedule, placeScheduleOnSheet — NEVER a manually drawn table using lines and text
  ROOMS: createRoom, placeRoomTag — NEVER text notes as fake room labels
  LEVELS/GRIDS: createLevel, createGrid — NEVER detail lines as fake datum lines
  TITLEBLOCK FIELDS: use setParameterValue on the titleblock element — NEVER overlay text notes on the title block";
        }
    }

    #region Data Models

    public class Message
    {
        public string Role { get; set; }
        public object Content { get; set; }
    }

    /// <summary>
    /// Simple history item for session restoration
    /// </summary>
    public class ChatHistoryItem
    {
        public string Role { get; set; }  // "user" or "assistant"
        public string Content { get; set; }
    }

    public class ContentBlock
    {
        [JsonProperty("type")]
        public string Type { get; set; }

        [JsonProperty("text")]
        public string Text { get; set; }

        [JsonProperty("id")]
        public string Id { get; set; }

        [JsonProperty("name")]
        public string Name { get; set; }

        [JsonProperty("input")]
        public JObject Input { get; set; }
    }

    public class ToolResultBlock
    {
        public string Type { get; set; }
        public string ToolUseId { get; set; }
        public string Content { get; set; }
        public bool IsError { get; set; }
    }

    /// <summary>Image attached to a Banana Chat message (Sprint 2B).</summary>
    public class ImageAttachment
    {
        public string Base64Data { get; set; }
        public string MediaType { get; set; }  // "image/png" or "image/jpeg"
    }

    public class UsageInfo
    {
        [JsonProperty("input_tokens")]
        public int InputTokens { get; set; }

        [JsonProperty("output_tokens")]
        public int OutputTokens { get; set; }

        [JsonProperty("cache_read_input_tokens")]
        public int CacheReadInputTokens { get; set; }

        [JsonProperty("cache_creation_input_tokens")]
        public int CacheCreationInputTokens { get; set; }
    }

    public class ClaudeResponse
    {
        [JsonProperty("id")]
        public string Id { get; set; }

        [JsonProperty("content")]
        public List<ContentBlock> Content { get; set; }

        [JsonProperty("stop_reason")]
        public string StopReason { get; set; }
        // True when the reply hit max_tokens or a tool call's JSON arrived incomplete.
        [JsonIgnore]
        public bool Truncated { get; set; }

        [JsonProperty("usage")]
        public UsageInfo Usage { get; set; }
    }

    public class ToolDefinition
    {
        public string Name { get; set; }
        public string Description { get; set; }
        public object InputSchema { get; set; }
    }

    #endregion
}
