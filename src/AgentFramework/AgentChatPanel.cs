using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.IO;
using System.IO.Pipes;
using Microsoft.Win32;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Autodesk.Revit.UI;
using RevitMCPBridge; // For VerificationResult
using RevitMCPBridge.Helpers;

namespace RevitMCPBridge2026.AgentFramework
{
    /// <summary>
    /// AI Assistant Chat Panel - Built entirely in code for Revit compatibility
    /// This provides the same power as Claude Code but in a visual UI
    /// </summary>
    public class AgentChatPanel : UserControl
    {
        // UI Elements
        private TextBlock _statusText;
        private TextBlock _elapsedText;
        private TextBlock _tokenText;
        private TextBlock _costText;
        private TextBlock _timerText;
        private FrameworkElement _spinnerText;
        private int _spinnerFrame;
        private StackPanel _chatHistory;
        private ScrollViewer _chatScrollViewer;
        private System.Windows.Controls.TextBox _inputTextBox;
        private Button _sendButton;
        private Button _stopButton;
        private Border _progressPanel;
        private TextBlock _progressTitle;
        private TextBlock _progressDetail;
        private Border _statusStrip;
        private System.Windows.Threading.DispatcherTimer _thinkingTimer;
        private DateTime _thinkingStartTime;
        private DateTime _lastActivityTime; // last step/tool event — quiet-pause messages key off this, not session start

        // Agent
        private AgentCore _agent;
        private UIApplication _uiApp;
        private string _apiKey;
        private string _bimMonkeyApiKey;
        // Private AI (Enterprise): inference routes through the backend to the
        // firm's own AWS Bedrock; no Anthropic key needed on this machine.
        private bool _useInferenceProxy = false;
        // True only when the server said it will proxy this build AND prepend the master rules +
        // core knowledge itself (inference-config.serverPrompt). Then SendMessage sends only the
        // dynamic context. Never persisted: re-evaluated from the server at every session start.
        private bool _serverPrompt = false;
        // True when the server proxies us by forwarding OUR key per request (byok-passthrough), as
        // opposed to Private AI where the firm's cloud pays. Decides whether vision calls carry the key.
        private bool _serverPassthrough = false;
        // Fixed strip ABOVE the scrolling chat history for the update banner. The first field test
        // (2026-11-04) inserted the banner at index 0 of _chatHistory: a restored session scrolls to the
        // bottom and "new chat" clears the history, so the banner was either out of view or removed.
        private StackPanel _bannerHost;
        private bool _updateBannerFailed;

        // --- push-to-talk (src/Voice) ---
        private enum VoiceState { Idle, Preparing, Recording, Transcribing }
        private VoiceState _voiceState = VoiceState.Idle;
        private Button _micButton;
        private RevitMCPBridge.Voice.VoiceRecorder _voiceRecorder;
        private RevitMCPBridge.Voice.VoiceTranscriber _voiceTranscriber;
        private string _voiceModelPath;
        private DateTime _voiceRecordStart;
        private DateTime? _voiceLimitAt;   // set by VoiceRecorder.NearLimit; read by the level-bar tick
        // First-party model names the firm's Private AI cloud can serve
        // (normalized, from inference-config). null = direct Anthropic — all
        // picker models available. Used to badge unavailable models honestly.
        private HashSet<string> _entitledModels = null;

        // "claude-haiku-4-5-20251001" -> "claude-haiku-4-5" (matches the
        // backend model_map keys, which use undated first-party names)
        private static string NormalizeModelId(string id) =>
            System.Text.RegularExpressions.Regex.Replace(id ?? "", @"-\d{8}$", "");
        private string _userFirstName;         // contact_name from /api/auth/verify
        private StartupSummary _startupSummary; // cached at first SendMessage, injected into system prompt
        private string _selectedModel;
        private string _firmStandardsDoc;     // fetched from Railway on init, injected into every prompt
        private string _correctionsKnowledge; // fetched from plugin on init, injected into every prompt
        private string _librarySummary;        // compact approved-examples summary from Railway, injected into every prompt
        private string _memoryContext;         // last session summary + top facts from local memories.json
        private string _cadVisualRulesQuickRef; // loaded from knowledge/cad-visual-rules.md on init
        // Per-firm local state (FirmScope.cs): preferences, memories and the saved session live under
        // ~/.bimops/firms/<firmId>/ so one firm never reads what another firm learned on this machine.
        private static string PreferencesPath => RevitMCPBridge.AgentFramework.FirmScope.PreferencesFile;
        private static readonly string LegacyPreferencesPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "BIM Monkey", "preferences.json");
        private bool _isProcessing;
        private bool _isClosing;
        private bool _allowClose;
        private bool _subscriptionBlocked;
        // --- auto-update ---
        private Border _updateBanner;
        // Onboarding card + stage nudges (Eric 2026-11-23, see OnboardingNudge.cs): what the firm has taught us so far.
        private OnboardingState _onboardingState;
        private Border _onboardingCard;
        private bool _onboardingCardHidden;       // "Got it" this session
        private int _runsThisSession;
        private bool _runFailed;                  // OnError fired for the run in progress: no "Was that right?" under an error
        private string _updateBannerVersion;
        private bool _updateBannerStaged;
        private string _updateBannerDismissedVersion;
        private string _updateBannerHiddenVersion;   // "Got it": banner hidden for this Revit session only; the staged update still installs on close
        private bool _updateBlocked;
        // --- end auto-update ---
        private bool _isOffline;
        private Border _offlineBanner;
        // --- support agent (docs/support-agent.md §3.3) ---
        private string _lastApiErrorMessage;              // last OnError text, keys masked, ≤300 chars; sent to support_help as lastError
        private Border _anthropicKeyBanner;               // static help card for an Anthropic 401
        private Border _bimMonkeyAuthBanner;              // static help card for a BIM Monkey 401/402
        private List<RevitMCPBridge.Support.SupportAction> _pendingSupportActions; // rendered as buttons under the next assistant reply
        // --- end support agent ---
        private System.Threading.Timer _connectivityTimer;
        private System.Threading.Timer _revitJobTimer;   // cloud → Revit job queue poller (10/2026)
        private int _revitJobBusy;                       // 1 while a job runs
        private string _firmMemory;
        private string _scriptIndex;           // one line per library script, loaded once per session; empty = nothing added to the prompt
        private string _projectNotes;
        private PlaywrightMCPClient _playwright;
        private bool _playwrightAuthed = false; // true once localStorage is seeded for this session

        // Attachment state (Sprint 2B/5)
        private List<AttachedImage> _pendingAttachments = new List<AttachedImage>();
        private StackPanel _attachmentPreviewPanel;

        // Paste-to-memory banner
        private Border _pasteBanner;
        private string _pendingPasteText;

        // Document lock (Sprint 4)
        private string _lockedDocTitle;
        private TextBlock _lockedDocLabel;

        // Snap View button reference (Sprint 5)
        private Button _snapButton;

        // Pipe pause/resume — lets Barrett open Revit dialogs (VG, Revisions) without restarting
        private Button _pipePauseButton;
        private bool _pipePaused;

        // Conversational memory — when user types bare /remember (or alias), next message is the note
        private bool _pendingRememberMode;

        // Streaming bubble state
        private System.Windows.Controls.TextBox _streamingTextBox;
        private StackPanel _streamingContainer;

        // Proactive prompting
        private System.Windows.Threading.DispatcherTimer _proactiveTimer;
        private readonly HashSet<string> _promptedViewKeys = new HashSet<string>();

        // Fallback model list used when the API fetch fails
        private static readonly Dictionary<string, string> FallbackModels = new Dictionary<string, string>
        {
            { "claude-sonnet-5-5",         "Sonnet 5.5 — Recommended ($2/$10 per 1M tokens)" },
            { "claude-opus-5-5",           "Opus 5.5 — Most capable ($4/$20 per 1M tokens)" },
            { "claude-fable-5-1",          "Fable 5.1 — Most powerful ($10/$50 per 1M tokens)" },
            { "claude-haiku-4-5-20251001", "Haiku 4.5 — Fast & inexpensive ($1/$5 per 1M tokens)" },
        };

        // Pipe transport (2026-11-16): one connection per request, see Transport/PipeRpc.cs. No shared stream, no lock.
        private static readonly TimeSpan MCPConnectTimeout = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan MCPProbeTimeout = TimeSpan.FromSeconds(3);
        private static string PipeName =>
#if REVIT2024
            "RevitMCPBridge2024";
#elif REVIT2025
            "RevitMCPBridge2025";
#elif REVIT2027
            "RevitMCPBridge2027";
#else
            "RevitMCPBridge2026";
#endif

        // Feedback tracking - what was the last action for thumbs up/down
        private string _lastUserMessage;
        private string _lastAssistantResponse;
        private string _lastToolCall;
        private int _feedbackMessageIndex = 0;

        // Correction watcher — arms after write ops, closes when Barrett says "done"
        private DateTime _correctionWatchStart = DateTime.MinValue;
        private string _correctionTriggerOperation = null;
        private bool _correctionWatchActive = false;
        private string _lastCorrectionDiff = null;
        private string _lastCorrectionTriggerOp = null;

        // Slash command palette (/ key triggers filterable skill + built-in command picker)
        private System.Windows.Controls.Primitives.Popup _slashPalette;
        private ListBox _slashPaletteList;
        private List<BimMonkeySkill> _cachedSkills; // loaded from /api/skills; null = needs refresh

        public AgentChatPanel(UIApplication uiApp = null)
        {
            _uiApp = uiApp;
            ApplyRevitVersion(uiApp);

            // Initialize project name for session tracking
            _sessionProjectName = uiApp?.ActiveUIDocument?.Document?.Title ?? "Unknown";

            // Lock to the document that was active when the panel opened
            _lockedDocTitle = uiApp?.ActiveUIDocument?.Document?.Title;

            Background = ChatTheme.Bg;

            // Build UI
            BuildUI();

            // Load config (API key and model selection)
            LoadConfig();
            // Local memory, preferences and the saved session are per firm — resolve whose before reading any.
            ActivateFirmScope();

            if (string.IsNullOrEmpty(_apiKey) && !(_useInferenceProxy && !string.IsNullOrEmpty(_bimMonkeyApiKey)))
            {
                // Defer until after window is shown — Owner = this requires the window to be visible first.
                // Private AI firms don't need an Anthropic key — inference is proxied.
                Loaded += (s, e) => ShowSettingsDialog();
            }
            else
            {
                InitializeAgent();
            }

            // Check for previous session
            var previousSession = LoadSession();
            bool sessionRestored = false;

            if (previousSession != null && previousSession.Messages.Count > 0)
            {
                Loaded += (s, e) =>
                {
                    if (AskToContinueSession(previousSession))
                    {
                        RestoreSession(previousSession);
                        ShowStartupGreeting();
                    }
                };
                sessionRestored = true; // suppress default welcome; Loaded handler covers both paths
            }

            if (!sessionRestored)
            {
                // Sprint 8/9 — smart greeting: check issue date + sheet health before welcoming
                Loaded += (s, e) => ShowStartupGreeting();
            }

            // Always push model snapshot on load — independent of session/greeting path
            Loaded += (s, e) => { TryPushModelSnapshot(); TrySyncKnowledgeFiles(); TryRestoreAgentState(); };

            // --- auto-update: banner when a verified release is offered; the startup check may already have fired ---
            RevitMCPBridge.Update.UpdateService.Instance.UpdateOffered += (s, e) => ShowUpdateBanner(e);
            Loaded += (s, e) =>
            {
                var offer = RevitMCPBridge.Update.UpdateService.Instance.CurrentOffer;
                if (offer != null) ShowUpdateBanner(offer);
            };
            // --- end auto-update ---

            // Diagnostic: confirm constructor ran and Loaded handler registered
            try { File.AppendAllText(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".bimops", "snapshot_debug.txt"), $"{DateTime.Now:o} Constructor ran, Loaded handler registered\r\n"); } catch { }

            // Slash palette is closed via WM_ACTIVATEAPP in WndProc (process-level focus loss only)
            // — NOT via Deactivated, which fires on every intra-process focus switch (e.g. clicking
            //   the Revit ribbon) and can corrupt WPF visual state when IsOpen is toggled mid-deactivation.

            // Ctrl+Shift+K to clear chat from anywhere in the window
            PreviewKeyDown += (s, e) =>
            {
                if (e.Key == System.Windows.Input.Key.K &&
                    (System.Windows.Input.Keyboard.Modifiers & (System.Windows.Input.ModifierKeys.Control | System.Windows.Input.ModifierKeys.Shift))
                        == (System.Windows.Input.ModifierKeys.Control | System.Windows.Input.ModifierKeys.Shift))
                {
                    e.Handled = true;
                    ClearChat();
                }
            };

            // Cleanup when Revit unloads this pane
            Unloaded += (s, e) =>
            {
                _isClosing = true;
                _pipePaused = true; // signal OnShown() to reconnect when pane is reopened
                _agent?.NotifyInterrupted();
                SaveSession();
                DisconnectMCP();
                _thinkingTimer?.Stop();
                _connectivityTimer?.Dispose();
                _connectivityTimer = null;
            };

            // Drag-and-drop: PDFs → Training Library upload; images → attach as vision context
            AllowDrop = true;
            DragEnter += (s, e) =>
            {
                if (e.Data.GetDataPresent(DataFormats.FileDrop))
                {
                    var files = e.Data.GetData(DataFormats.FileDrop) as string[];
                    if (files != null && files.Any(f => IsSupportedDropFile(f)))
                        e.Effects = DragDropEffects.Copy;
                    else
                        e.Effects = DragDropEffects.None;
                }
                else
                {
                    e.Effects = DragDropEffects.None;
                }
                e.Handled = true;
            };
            Drop += (s, e) =>
            {
                if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
                var files = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (files == null) return;
                e.Handled = true;
                foreach (var file in files)
                {
                    var ext = Path.GetExtension(file).ToLowerInvariant();
                    if (ext == ".pdf")
                        ShowPdfChoiceDialog(file);
                    else if (IsImageExtension(ext))
                        AttachImageFile(file, ext);
                    else if (IsTextExtension(ext))
                        AttachTextFile(file);
                    else if (EmlReader.IsEmlExtension(ext))
                        AttachEmailFile(file);
                }
            };
        }

        private void BuildUI()
        {
            var mainGrid = new Grid();
            mainGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });          // 0: header
            mainGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });          // 1: status strip
            mainGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 2: chat
            mainGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });          // 3: progress
            mainGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });          // 4: input

            // Header
            var header = CreateHeader();
            Grid.SetRow(header, 0);
            mainGrid.Children.Add(header);

            // Status strip — 3px colored bar between header and chat.
            // Transparent = Ready, Amber = Thinking, Red = Revit executing.
            _statusStrip = new Border
            {
                Height = 3,
                Background = Brushes.Transparent,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            Grid.SetRow(_statusStrip, 1);
            mainGrid.Children.Add(_statusStrip);

            // Chat history area
            var chatArea = CreateChatArea();
            Grid.SetRow(chatArea, 2);
            mainGrid.Children.Add(chatArea);

            // Progress panel
            _progressPanel = CreateProgressPanel();
            Grid.SetRow(_progressPanel, 3);
            mainGrid.Children.Add(_progressPanel);

            // Input area
            var inputArea = CreateInputArea();
            Grid.SetRow(inputArea, 4);
            mainGrid.Children.Add(inputArea);

            Content = mainGrid;
        }


        public void Shutdown()
        {
            _isClosing = true;
            _agent?.NotifyInterrupted();
            SaveSession();
            DisconnectMCP();
            _thinkingTimer?.Stop();
            _connectivityTimer?.Dispose();
            _connectivityTimer = null;
            _revitJobTimer?.Dispose();
            _revitJobTimer = null;
        }

        /// <summary>
        /// Called by LaunchAgentCommand every time the Banana Chat button is clicked.
        /// Reliable hook for reopen logic — Loaded/Unloaded don't fire on Revit pane show/hide.
        /// </summary>
        public void OnShown()
        {
            _isClosing = false;
            _ = FetchModelsAndPricingAsync(); // refresh pricing in background on every open

            // --- auto-update: throttled (6 h) check on every pane open; re-surface an existing offer ---
            _ = RevitMCPBridge.Update.UpdateService.Instance.CheckAsync("panel");
            var pendingOffer = RevitMCPBridge.Update.UpdateService.Instance.CurrentOffer;
            if (pendingOffer != null) ShowUpdateBanner(pendingOffer);
            // --- end auto-update ---

            // Unloaded disposes the recovery timer; if the pane was closed while offline,
            // re-check immediately instead of leaving the banner latched forever.
            if (_isOffline)
            {
                _ = Task.Run(async () =>
                {
                    if (await HasInternetConnectivityAsync())
                        HideOfflineBanner();
                    else
                        StartConnectivityCheck();
                });
            }

            if (!_pipePaused) return;

            var server = RevitMCPBridgeApp.GetServer();
            if (server != null && !server.IsRunning)
            {
                try { server.Start(); } catch { }
            }
            _pipePaused = false;
            Dispatcher.Invoke(() =>
            {
                if (_pipePauseButton != null)
                {
                    _pipePauseButton.Content = "⏸";
                    _pipePauseButton.Background = ChatTheme.Neutral;
                }
                if (_statusText != null) _statusText.Text = "Ready";
                if (_statusStrip != null) _statusStrip.Background = Brushes.Transparent;
            });
        }

        // Telemetry carried a hardcoded Revit "2026" until 9/25/2026; report the real one.
        private static void ApplyRevitVersion(UIApplication uiApp)
        {
            try
            {
                var app = uiApp?.Application;
                if (app == null) return;
                string v = null;
                try { v = app.SubVersionNumber; } catch { }
                if (string.IsNullOrWhiteSpace(v)) v = app.VersionNumber;
                AgentCore.SetRevitVersion(v);
            }
            catch { }
        }

        public void SetUiApp(UIApplication uiApp)
        {
            if (_uiApp != null) return;
            _uiApp = uiApp;
            ApplyRevitVersion(uiApp);
            _sessionProjectName = uiApp?.ActiveUIDocument?.Document?.Title ?? _sessionProjectName;
            _lockedDocTitle = _lockedDocTitle ?? uiApp?.ActiveUIDocument?.Document?.Title;
        }

        private Border CreateHeader()
        {
            var border = new Border
            {
                Background = ChatTheme.Surface,
                Padding = new Thickness(14, 10, 14, 10)
            };

            // Outer stack: [title row] then [status rows]
            var outer = new StackPanel();

            // ── Row 1: title + compact icon buttons ──────────────────────────────
            var titleRow = new Grid();
            titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var title = new TextBlock
            {
                Text = "Banana Chat",
                Foreground = ChatTheme.TextPrimary,
                FontSize = 15,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            Grid.SetColumn(title, 0);
            titleRow.Children.Add(title);

            // Compact icon buttons — small padding so they don't crowd the text
            Button MakeIconBtn(string icon, string tip, Action onClick)
            {
                var b = new Button
                {
                    Content = icon,
                    ToolTip = tip,
                    Padding = new Thickness(7, 3, 7, 3),
                    Margin = new Thickness(4, 0, 0, 0),
                    FontSize = 13,
                    Background = ChatTheme.Neutral,
                    Foreground = Brushes.White,
                    BorderThickness = new Thickness(0),
                    Cursor = System.Windows.Input.Cursors.Hand,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                b.Click += (s, e) => onClick();
                return b;
            }

            var btnRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var clearButton = MakeIconBtn("✕", "Clear chat history", ClearChat);
            btnRow.Children.Add(clearButton);
            btnRow.Children.Add(MakeIconBtn("⚙", "Settings — API keys, model selection", ShowSettingsDialog));
            btnRow.Children.Add(MakeIconBtn("⊞", "Relock — lock Banana Chat to the currently active Revit document", RelockDocument));
            _pipePauseButton = MakeIconBtn("⏸", "Pause Pipe — temporarily stops the MCP connection so Revit dialogs (VG, Revisions, etc.) can open. Click ▶ to resume.", TogglePipe);
            btnRow.Children.Add(_pipePauseButton);
            Grid.SetColumn(btnRow, 1);
            titleRow.Children.Add(btnRow);

            outer.Children.Add(titleRow);

            // ── Row 2: status + stats + model (full width, no buttons competing) ─
            _statusText = new TextBlock
            {
                Text = "Ready",
                Foreground = ChatTheme.TextSecondary,
                FontSize = 12,
                Margin = new Thickness(0, 4, 0, 0)
            };
            outer.Children.Add(_statusText);

            _elapsedText = new TextBlock { Foreground = ChatTheme.TextMuted, FontSize = 11 };
            _tokenText   = new TextBlock { Foreground = ChatTheme.TextMuted, FontSize = 11, Margin = new Thickness(10, 0, 0, 0) };
            _costText    = new TextBlock { Foreground = ChatTheme.TextMuted, FontSize = 11, Margin = new Thickness(10, 0, 0, 0) };
            var statsRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 0) };
            statsRow.Children.Add(_elapsedText);
            statsRow.Children.Add(_tokenText);
            statsRow.Children.Add(_costText);
            outer.Children.Add(statsRow);

            _lockedDocLabel = new TextBlock
            {
                Text = string.IsNullOrEmpty(_lockedDocTitle) ? "Model: none" : $"Model: {_lockedDocTitle}",
                Foreground = ChatTheme.Green,
                FontSize = 11,
                Margin = new Thickness(0, 2, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            outer.Children.Add(_lockedDocLabel);

            border.Child = outer;
            return border;
        }

        private Border CreateChatArea()
        {
            var border = new Border
            {
                Margin = new Thickness(8),
                Background = ChatTheme.Surface,
                CornerRadius = new CornerRadius(8)
            };

            _chatScrollViewer = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Padding = new Thickness(8)
            };

            _chatHistory = new StackPanel();
            _chatScrollViewer.Content = _chatHistory;

            // Row 0: banners that must stay visible regardless of scroll position or chat clears.
            // Row 1: the scrolling history.
            var chatArea = new Grid();
            chatArea.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            chatArea.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            _bannerHost = new StackPanel();
            Grid.SetRow(_bannerHost, 0);
            Grid.SetRow(_chatScrollViewer, 1);
            chatArea.Children.Add(_bannerHost);
            chatArea.Children.Add(_chatScrollViewer);
            border.Child = chatArea;

            return border;
        }

        private Border CreateProgressPanel()
        {
            var border = new Border
            {
                Margin = new Thickness(8, 0, 8, 8),
                Padding = new Thickness(12),
                Background = ChatTheme.Surface,
                CornerRadius = new CornerRadius(8),
                Visibility = Visibility.Collapsed
            };

            var stack = new StackPanel();

            var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };

            // Fixed-width container prevents the rotating banana from affecting layout
            var spinnerContainer = new Border
            {
                Width = 20,
                Height = 20,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            // WPF .NET 4.8 COLR emoji: body = opaque, white-highlight = alpha-0 interior hole.
            // Render to bitmap → recolor body yellow → flood-fill background from edges →
            // any remaining transparent interior pixel = white highlight → set white.
            // Flood-fill is bounded: never bleeds outside the banana silhouette.
            var emojiText = new TextBlock
            {
                Text = "🍌",
                FontFamily = new System.Windows.Media.FontFamily("Segoe UI Emoji"),
                FontSize = 16,
                Padding = new Thickness(0),
                Margin  = new Thickness(0),
            };
            emojiText.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            emojiText.Arrange(new Rect(emojiText.DesiredSize));
            int ebw     = Math.Max((int)Math.Ceiling(emojiText.DesiredSize.Width),  1);
            int ebh     = Math.Max((int)Math.Ceiling(emojiText.DesiredSize.Height), 1);
            int estride = ebw * 4;
            var ertb = new RenderTargetBitmap(ebw, ebh, 96, 96, PixelFormats.Pbgra32);
            ertb.Render(emojiText);
            var epx = new byte[ebh * estride];
            ertb.CopyPixels(epx, estride, 0);

            // Recolor opaque pixels → banana yellow, preserve per-pixel alpha for smooth edges
            for (int ei = 0; ei < epx.Length; ei += 4)
            {
                byte ea = epx[ei + 3];
                if (ea > 10)
                { epx[ei] = 0; epx[ei+1] = (byte)(213*ea/255); epx[ei+2] = ea; epx[ei+3] = ea; }
            }

            // Flood-fill from every edge-transparent pixel → marks outer background
            var isBg = new bool[ebh * ebw];
            var floodQ = new Queue<int>();
            for (int ey = 0; ey < ebh; ey++)
            for (int ex = 0; ex < ebw; ex++)
                if ((ey == 0 || ey == ebh-1 || ex == 0 || ex == ebw-1) && epx[(ey*ebw+ex)*4+3] < 10)
                { isBg[ey*ebw+ex] = true; floodQ.Enqueue(ey*ebw+ex); }

            int[] fdy = { -1, 1, 0, 0 };
            int[] fdx = {  0, 0,-1, 1 };
            while (floodQ.Count > 0)
            {
                int cur = floodQ.Dequeue();
                int fy = cur / ebw, fx = cur % ebw;
                for (int fd = 0; fd < 4; fd++)
                {
                    int ny = fy+fdy[fd], nx = fx+fdx[fd];
                    if (ny < 0 || ny >= ebh || nx < 0 || nx >= ebw) continue;
                    int ni = ny*ebw+nx;
                    if (!isBg[ni] && epx[ni*4+3] < 10) { isBg[ni] = true; floodQ.Enqueue(ni); }
                }
            }

            // Interior transparent pixels (enclosed = white highlight) → white
            for (int ey = 0; ey < ebh; ey++)
            for (int ex = 0; ex < ebw; ex++)
            {
                int pi = (ey*ebw+ex)*4;
                if (epx[pi+3] < 10 && !isBg[ey*ebw+ex])
                { epx[pi] = 255; epx[pi+1] = 255; epx[pi+2] = 255; epx[pi+3] = 255; }
            }

            var recolored = BitmapSource.Create(ebw, ebh, 96, 96, PixelFormats.Pbgra32, null, epx, estride);
            var bananaImg = new Image
            {
                Source = recolored,
                Width  = 20, Height = 20,
                HorizontalAlignment   = HorizontalAlignment.Center,
                VerticalAlignment     = VerticalAlignment.Center,
                RenderTransformOrigin = new Point(0.5, 0.85),
            };
            RenderOptions.SetBitmapScalingMode(bananaImg, BitmapScalingMode.HighQuality);
            _spinnerText = bananaImg;
            spinnerContainer.Child = _spinnerText;
            titleRow.Children.Add(spinnerContainer);

            _progressTitle = new TextBlock
            {
                Text = "Working...",
                Foreground = ChatTheme.TextPrimary,
                FontWeight = FontWeights.SemiBold,
            };
            titleRow.Children.Add(_progressTitle);

            var progressBar = new ProgressBar
            {
                IsIndeterminate = true,
                Height = 4,
                Foreground = new SolidColorBrush(Color.FromRgb(0, 120, 212))
            };

            // Detail row: progress detail text + elapsed timer side by side
            var detailRow = new Grid { Margin = new Thickness(0, 8, 0, 0) };
            detailRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            detailRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            _progressDetail = new TextBlock
            {
                Foreground = ChatTheme.TextSecondary,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap
            };
            Grid.SetColumn(_progressDetail, 0);
            detailRow.Children.Add(_progressDetail);

            _timerText = new TextBlock
            {
                Foreground = ChatTheme.TextMuted,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(8, 0, 0, 0)
            };
            Grid.SetColumn(_timerText, 1);
            detailRow.Children.Add(_timerText);

            stack.Children.Add(titleRow);
            stack.Children.Add(progressBar);
            stack.Children.Add(detailRow);
            border.Child = stack;

            return border;
        }

        private Border CreateInputArea()
        {
            var border = new Border
            {
                Background = ChatTheme.Surface,
                Padding = new Thickness(12)
            };

            var outerStack = new StackPanel { Orientation = Orientation.Vertical };

            // Attachment preview strip (hidden until attachments are added)
            _attachmentPreviewPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 0, 0, 6),
                Visibility = Visibility.Collapsed
            };
            outerStack.Children.Add(_attachmentPreviewPanel);

            // Paste-save banner — collapses until a large text paste is detected
            _pasteBanner = new Border
            {
                Background  = ChatTheme.SuccessBg,
                BorderBrush = ChatTheme.SuccessBorder,
                BorderThickness = new Thickness(0, 1, 0, 1),
                Padding    = new Thickness(10, 7, 10, 7),
                Margin     = new Thickness(0, 0, 0, 6),
                Visibility = Visibility.Collapsed
            };
            var bannerRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var bannerLabel = new TextBlock
            {
                Text = "Large paste detected — save to project memory?",
                Foreground = ChatTheme.SuccessText,
                FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 12, 0)
            };
            var bannerSaveBtn = new Button
            {
                Content = "💾 Save",
                Background  = new SolidColorBrush(Color.FromRgb(50, 110, 50)),
                Foreground  = Brushes.White,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(10, 3, 10, 3),
                Margin  = new Thickness(0, 0, 6, 0),
                FontSize = 11,
                Cursor  = System.Windows.Input.Cursors.Hand
            };
            bannerSaveBtn.Click += async (s, e) =>
            {
                _pasteBanner.Visibility = Visibility.Collapsed;
                var pasteText = _pendingPasteText;
                _pendingPasteText = null;
                if (!string.IsNullOrWhiteSpace(pasteText))
                {
                    await HandleProjectNoteStoreAsync(JObject.FromObject(new
                    {
                        note = pasteText.Length > 1000 ? pasteText.Substring(0, 1000).TrimEnd() + "…" : pasteText.Trim(),
                        project_name = _sessionProjectName ?? "Unknown"
                    }));
                    AddSystemMessage($"💾 Saved to project memory for \"{_sessionProjectName}\".");
                }
            };
            var bannerDismissBtn = new Button
            {
                Content = "Dismiss",
                Background  = Brushes.Transparent,
                Foreground  = ChatTheme.TextMuted,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(6, 3, 6, 3),
                FontSize = 11,
                Cursor  = System.Windows.Input.Cursors.Hand
            };
            bannerDismissBtn.Click += (s, e) =>
            {
                _pasteBanner.Visibility = Visibility.Collapsed;
                _pendingPasteText = null;
            };
            bannerRow.Children.Add(bannerLabel);
            bannerRow.Children.Add(bannerSaveBtn);
            bannerRow.Children.Add(bannerDismissBtn);
            _pasteBanner.Child = bannerRow;
            outerStack.Children.Add(_pasteBanner);

            // Magic Wand brief progress chip — hidden until a brief is loaded
            _briefBanner = new Border
            {
                Background  = ChatTheme.SuccessBg,
                BorderBrush = ChatTheme.SuccessBorder,
                BorderThickness = new Thickness(0, 1, 0, 1),
                Padding    = new Thickness(10, 6, 10, 6),
                Margin     = new Thickness(0, 0, 0, 6),
                Visibility = Visibility.Collapsed
            };
            var briefRow = new DockPanel { LastChildFill = true };
            _briefStopBtn = new Button
            {
                Content = "✕", ToolTip = "Stop this brief (the files stay on disk)",
                Padding = new Thickness(6, 0, 6, 0), FontSize = 11,
                Background = Brushes.Transparent, BorderThickness = new Thickness(0), Cursor = System.Windows.Input.Cursors.Hand,
            };
            _briefStopBtn.Click += (s2, e2) => EndBrief();
            DockPanel.SetDock(_briefStopBtn, Dock.Right);
            briefRow.Children.Add(_briefStopBtn);
            _briefNextBtn = new Button
            {
                Content = "Next part →", ToolTip = "Attach the next part of the brief and prefill the message",
                Padding = new Thickness(10, 2, 10, 2), FontSize = 12, Margin = new Thickness(8, 0, 0, 0),
                Visibility = Visibility.Collapsed, Cursor = System.Windows.Input.Cursors.Hand,
            };
            _briefNextBtn.Click += (s2, e2) => LoadBriefPart(_briefIndex + 1);
            DockPanel.SetDock(_briefNextBtn, Dock.Right);
            briefRow.Children.Add(_briefNextBtn);
            _briefReworkBtn = new Button
            {
                Content = "Rework part…", ToolTip = "Say what this part is missing and have it rewritten. The other parts stay as they are.",
                Padding = new Thickness(10, 2, 10, 2), FontSize = 12, Margin = new Thickness(8, 0, 0, 0),
                Visibility = Visibility.Collapsed, Cursor = System.Windows.Input.Cursors.Hand,
            };
            _briefReworkBtn.Click += async (s2, e2) => await ReworkBriefPartAsync();
            DockPanel.SetDock(_briefReworkBtn, Dock.Right);
            briefRow.Children.Add(_briefReworkBtn);
            _briefLabel = new TextBlock
            {
                Foreground = ChatTheme.SuccessText, FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
            };
            briefRow.Children.Add(_briefLabel);
            _briefBanner.Child = briefRow;
            outerStack.Children.Add(_briefBanner);

            // Row 1: full-width text box
            _inputTextBox = new System.Windows.Controls.TextBox
            {
                Background = ChatTheme.Input,
                Foreground = ChatTheme.TextPrimary,
                BorderThickness = new Thickness(1),
                BorderBrush = ChatTheme.Border,
                Padding = new Thickness(12, 10, 12, 10),
                FontSize = 14,
                TextWrapping = TextWrapping.Wrap,
                AcceptsReturn = true,
                MaxHeight = 400,
                MinHeight = 40,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                CaretBrush = ChatTheme.TextPrimary,
                MaxLength = 0
            };
            _inputTextBox.PreviewKeyDown += InputTextBox_KeyDown;
            _inputTextBox.TextChanged     += InputTextBox_TextChanged;
            _inputTextBox.AllowDrop = true;
            _inputTextBox.PreviewDragEnter += (s, e) => { e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) && (e.Data.GetData(DataFormats.FileDrop) as string[])?.Any(IsSupportedDropFile) == true ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; };
            _inputTextBox.PreviewDragOver  += (s, e) => { e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) && (e.Data.GetData(DataFormats.FileDrop) as string[])?.Any(IsSupportedDropFile) == true ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; };
            _inputTextBox.PreviewDrop      += (s, e) => { if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return; var files = e.Data.GetData(DataFormats.FileDrop) as string[]; if (files == null) return; e.Handled = true; foreach (var f in files) { var ext = Path.GetExtension(f).ToLowerInvariant(); if (ext == ".pdf") ShowPdfChoiceDialog(f); else if (IsImageExtension(ext)) AttachImageFile(f, ext); else if (IsTextExtension(ext)) AttachTextFile(f); else if (EmlReader.IsEmlExtension(ext)) AttachEmailFile(f); } };
            outerStack.Children.Add(_inputTextBox);

            // Row 2: secondary buttons left, Send right
            var buttonRow = new Grid { Margin = new Thickness(0, 6, 0, 0) };
            buttonRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            buttonRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var secondaryButtons = new StackPanel { Orientation = Orientation.Horizontal };

            var attachButton = CreateButton("📎", false);
            attachButton.ToolTip = "Attach an image (visual context), a PDF (Training Library), or a .md/.txt brief (sent to Banana Chat as a document)";
            attachButton.Click += async (s, e) => await BrowseAndAttachImageAsync();
            secondaryButtons.Children.Add(attachButton);

            _snapButton = CreateButton("Snap", false);
            _snapButton.Margin = new Thickness(4, 0, 0, 0);
            _snapButton.ToolTip = "Attach a screenshot of the current Revit view";
            _snapButton.Click += async (s, e) => await SnapCurrentViewAsync();
            secondaryButtons.Children.Add(_snapButton);

            // Push-to-talk (src/Voice): click to start, click again (or Escape) to stop; the transcript lands in
            // the input box for the user to read and send. Speech recognition runs on this machine (Whisper);
            // the only network call is the one-time model download. Added 2026-11-05 at Barrett's request.
            _micButton = CreateButton("🎤", false);
            _micButton.Margin = new Thickness(4, 0, 0, 0);
            _micButton.ToolTip = "Speak a prompt (click to start, click again to stop). Recognition runs on this computer.";
            _micButton.Click += async (s, e) => await ToggleVoiceAsync();
            secondaryButtons.Children.Add(_micButton);
            _inputTextBox.PreviewKeyDown += (s, e) =>
            {
                if (e.Key == System.Windows.Input.Key.Escape && _voiceState == VoiceState.Recording) { CancelVoice(); e.Handled = true; }
            };

            // The "Verify" toggle was removed 2026-11-03: the master rules already make the model
            // call analyzeView after every placement (613 self-initiated looks in firm 14's last
            // 30 days), so the forced screenshot only made it look twice. AgentCore keeps the
            // VisualVerifyEnabled mechanism, dormant, in case a setting ever wants it back.

            _stopButton = CreateButton("Stop", false);
            _stopButton.Margin = new Thickness(4, 0, 0, 0);
            _stopButton.Visibility = Visibility.Collapsed;
            _stopButton.Click += (s, e) => StopAgent();
            secondaryButtons.Children.Add(_stopButton);

            Grid.SetColumn(secondaryButtons, 0);
            buttonRow.Children.Add(secondaryButtons);

            _sendButton = CreateButton("Send", true);
            Grid.SetColumn(_sendButton, 1);
            _sendButton.Click += async (s, e) => await SendMessage();
            buttonRow.Children.Add(_sendButton);

            outerStack.Children.Add(buttonRow);
            border.Child = outerStack;
            return border;
        }

        // Sprint 5 — capture current Revit view and attach as image
        private async Task SnapCurrentViewAsync()
        {
            if (_snapButton != null) _snapButton.IsEnabled = false;
            try
            {
                var captureParams = new JObject { ["width"] = 1200, ["height"] = 900 };
                var json = await ExecuteMCPWithRetryAsync("captureViewportToBase64", captureParams);
                var result = JObject.Parse(json);
                if (result["success"]?.ToObject<bool>() != true)
                {
                    AddAssistantMessage("Could not capture view: " + result["error"]);
                    return;
                }
                var base64 = result["result"]?["base64"]?.ToString();
                var viewName = result["result"]?["viewName"]?.ToString() ?? "current view";
                if (string.IsNullOrEmpty(base64)) { AddAssistantMessage("Capture returned empty image."); return; }
                AddAttachment(new AttachedImage { Base64Data = base64, MediaType = "image/png", Label = $"View: {viewName}" });
            }
            catch (Exception ex)
            {
                AddAssistantMessage($"Snap failed: {ex.Message}");
            }
            finally
            {
                if (_snapButton != null) _snapButton.IsEnabled = true;
            }
        }

        // Compliance ribbon button — pre-loads the input box with a code-check prompt
        public void PreloadCompliancePrompt()
        {
            try
            {
                const string prompt =
                    "Step 1: Call generateCodeReport right now — no other tool calls first. " +
                    "The occupancyGroup parameter is optional; omit it and the tool will auto-detect from the room names. " +
                    "Step 2: After generateCodeReport returns, perform the following deeper analysis on its output: " +
                    "(a) OL factors — for every room in the occupant load table, verify the IBC Table 1004.5 factor matches the room's actual use. " +
                    "Flag any room using an assembly, mercantile, or business factor when it should use a residential factor, and restate the corrected OL. " +
                    "(b) FAILs and WARNs — for each one, determine whether it is a genuine code deficiency or a model data gap (null parameter, naming mismatch, unmodeled element). " +
                    "State the distinction explicitly and give the specific remediation step. " +
                    "(c) VERIFYs — for each item that could not be auto-resolved, explain why and what manual confirmation is needed. " +
                    "Note any R-3 exemptions that apply (e.g. accessible units, certain plumbing minimums for single-family). " +
                    "(d) Construction type — if unknown, flag this as a permit blocker and state the most likely type given the project. " +
                    "Step 3: Present the final report in this exact structure: " +
                    "Project Baseline table (occupancy group, construction type, sprinkler status, stories, total OL, exits found) | " +
                    "Results Summary table (pass / warn / fail / verify counts) | " +
                    "FAIL section with IBC reference + finding + fix for each | " +
                    "WARN section with same detail | " +
                    "VERIFY section with what needs manual confirmation | " +
                    "PASS table | " +
                    "Top 3 Action Items Before Permit Submission ordered by permit impact.";
                Dispatcher.Invoke(() =>
                {
                    if (_inputTextBox != null)
                        _inputTextBox.Text = prompt;
                });
            }
            catch { }
        }

        // Vicinity Map ribbon button — pre-loads the input box with a vicinity map prompt
        public void PreloadVicinityMapPrompt()
        {
            try
            {
                const string prompt =
                    "Generate a vicinity map for this project. " +
                    "Step 1: Call getModelInfo to get the project address. " +
                    "Step 2: Call runScript with the generate_vicinity_map.py script and the address as the argument — " +
                    "the script path is in Documents\\BIM Monkey\\wrapper\\generate_vicinity_map.py and the output path is " +
                    "Documents\\BIM Monkey\\vicinity_map.png. " +
                    "Step 3: Call createVicinityMapLines (no parameters needed — it reads the JSON written alongside the PNG). " +
                    "Step 4: Check if sheet VM.1 exists via getSheets. If it does, place the view on it. " +
                    "If not, create it first with createSheet (sheetNumber=VM.1, sheetName=VICINITY MAP), then place the view centered on it.";
                Dispatcher.Invoke(() =>
                {
                    if (_inputTextBox != null)
                        _inputTextBox.Text = prompt;
                });
            }
            catch { }
        }

        // Zoning ribbon button — pre-loads with live parcel data already fetched
        public void PreloadZoningPrompt(RevitMCPBridge.Commands.ParcelResult parcel)
        {
            try
            {
                var dataBlock = parcel.FormatForPrompt();
                var prompt =
                    $"I just looked up parcel data for {parcel.MatchedAddress ?? parcel.Address}. Here is what the county assessor API returned:\n\n" +
                    $"{dataBlock}\n\n" +
                    "Please help me with the following:\n" +
                    "1. Store the key facts in project memory (zoning, lot area, setbacks) so they're available for future sessions\n" +
                    "2. If Revit project parameters exist for lot area or zoning, populate them — use getProjectInfo first to see what's already set\n" +
                    "3. Flag any immediate code implications I should know about (e.g. FAR constraints, height limits vs. my program)\n" +
                    "4. Let me know what else you'd need from the jurisdiction to complete a full site code review";
                Dispatcher.Invoke(() =>
                {
                    if (_inputTextBox != null)
                        _inputTextBox.Text = prompt;
                });
            }
            catch { }
        }

        public void PreloadParcelPrompt(RevitMCPBridge.Commands.ParcelResult parcel)
        {
            try
            {
                var dataBlock = parcel.FormatForPrompt();
                var prompt =
                    $"I looked up parcel data for {parcel.MatchedAddress ?? parcel.Address}. Here's what came back:\n\n" +
                    $"{dataBlock}\n\n" +
                    "Please help me:\n" +
                    "1. Store parcel ID, lot area, and zoning in project memory for this session\n" +
                    "2. If Revit project parameters exist for lot area or zoning, update them — use getProjectInfo first\n" +
                    "3. Flag any FAR, height limit, or setback constraints relevant to my program\n" +
                    "4. Tell me what jurisdiction data (county assessor, GIS) you'd need to complete a full site code check";
                Dispatcher.Invoke(() => { if (_inputTextBox != null) _inputTextBox.Text = prompt; });
            }
            catch { }
        }

        public void PreloadPermitsPrompt(RevitMCPBridge.Commands.ParcelResult parcel)
        {
            try
            {
                var sb = new System.Text.StringBuilder();
                sb.AppendLine($"Address: {parcel.MatchedAddress ?? parcel.Address}");
                if (parcel.PermitHistory != null && parcel.PermitHistory.Count > 0)
                {
                    sb.AppendLine($"\nRecent Permit History ({parcel.PermitHistory.Count} records):");
                    foreach (Newtonsoft.Json.Linq.JObject p in parcel.PermitHistory)
                        sb.AppendLine($"  • {p["applicationDate"]} {p["type"]}: {p["description"]} [{p["status"]}]");
                }
                else
                {
                    sb.AppendLine("\nNo permit history found for this address/city.");
                }
                var prompt =
                    $"I pulled permit history for a project address. Here's what came back:\n\n{sb}\n\n" +
                    "Please help me:\n" +
                    "1. Summarize what types of work have been permitted on this parcel (additions, plumbing, electrical, etc.)\n" +
                    "2. Flag any open or expired permits that could complicate my project\n" +
                    "3. Note the most recent permit date and what it tells us about the building's documented history\n" +
                    "4. Suggest what I should verify with the jurisdiction before permit submittal";
                Dispatcher.Invoke(() => { if (_inputTextBox != null) _inputTextBox.Text = prompt; });
            }
            catch { }
        }

        public void PreloadClimatePrompt(RevitMCPBridge.Commands.ClimateResult climate)
        {
            try
            {
                var dataBlock = climate.FormatForPrompt();
                var prompt =
                    $"I pulled site climate data for my project. Here's what came back:\n\n{dataBlock}\n\n" +
                    "Please help me:\n" +
                    "1. Identify the applicable energy code requirements based on the ASHRAE climate zone\n" +
                    "2. Flag the envelope performance minimums (U-values, continuous insulation) for this climate zone\n" +
                    "3. Note any heating vs. cooling dominated implications for mechanical system selection\n" +
                    "4. Summarize solar exposure context for passive design or PV feasibility\n" +
                    "5. Store the climate zone and design temps in project memory for future sessions";
                Dispatcher.Invoke(() => { if (_inputTextBox != null) _inputTextBox.Text = prompt; });
            }
            catch { }
        }

        public void PreloadEC3Prompt(RevitMCPBridge.Commands.EC3Result result)
        {
            try
            {
                var dataBlock = result.FormatForPrompt();
                var prompt =
                    $"I searched EC3 for \"{result.Query}\" and got back {result.Epds.Count} EPDs (of {result.Total} total). Here they are, sorted lowest GWP first:\n\n" +
                    $"{dataBlock}\n\n" +
                    "Please help me:\n" +
                    "1. Identify the lowest-carbon options and explain what drives the GWP differences\n" +
                    "2. Flag any products where GWP is significantly better or worse than the industry median shown\n" +
                    "3. If I tell you how much of this material the project needs (volume or weight), calculate the total embodied carbon\n" +
                    "4. Note which products would be compliant for LEED v4.1 MRc2 (EPD credit) or LEED v4 MRc4\n" +
                    "5. Recommend whether it's worth requesting a project-specific EPD from the manufacturer";
                Dispatcher.Invoke(() => { if (_inputTextBox != null) _inputTextBox.Text = prompt; });
            }
            catch { }
        }

        public void PreloadOccupancyPrompt(RevitMCPBridge.Commands.OccupancyAnalysis analysis)
        {
            try
            {
                var table = analysis.FormatForPrompt();
                var prompt =
                    $"I ran an occupant load analysis on this project using IBC 2021 Table 1004.5. Here are the results:\n\n" +
                    $"{table}\n\n" +
                    "Please help me with the egress compliance analysis:\n" +
                    "1. Confirm or challenge the required exit counts per level based on IBC §1006\n" +
                    "2. Calculate minimum egress width per IBC §1005.1 (0.2\" per occupant for stairways, 0.15\" for other components)\n" +
                    "3. Flag any rooms or levels where a single exit may be permitted vs. where two are mandatory\n" +
                    "4. Note any mixed-occupancy separation requirements under IBC §508 based on the occupancy groups present\n" +
                    "5. Identify any rooms marked \"(default)\" that I should verify — those may be misclassified\n" +
                    "6. List what egress path information you'd still need from me to complete a full IBC §1003–1006 review";
                Dispatcher.Invoke(() => { if (_inputTextBox != null) _inputTextBox.Text = prompt; });
            }
            catch { }
        }

        public void PreloadDigitizePrompt(RevitMCPBridge.Commands.ParcelResult parcel)
        {
            try
            {
                var address = parcel.MatchedAddress ?? parcel.Address;
                var latLng  = (parcel.Lat.HasValue && parcel.Lng.HasValue)
                    ? $"lat={parcel.Lat:F6}, lng={parcel.Lng:F6}"
                    : "coordinates unavailable";
                var prompt =
                    $"Digitize {address} into the current Revit model as an as-built starting point.\n\n" +
                    $"Parcel coordinates: {latLng}\n\n" +
                    "STAGE 0 — safety check: call getWalls. If this model already contains building geometry, STOP and warn me — digitizing is meant for an empty project, and OSM footprints are NOT georeferenced to an existing model's base point. Only proceed in a populated model if I explicitly confirm.\n\n" +
                    "STAGE 1 — footprint: lookupBuildingFootprint with the coordinates above (pass lat and lng directly — no geocoding needed). Report vertex count and approximate dimensions BEFORE placing anything.\n\n" +
                    "STAGE 2 — walls: getLevels for the ground floor levelId. Check firm/project standards (corrections, firm memory) for the preferred exterior wall type and use getWallTypes to pick the closest match — do not accept an arbitrary default. Then createWallsFromPolyline with the points, levelId, height=10, closed=true.\n\n" +
                    "STAGE 3 — photos: FIRST load getKnowledgeFile('photo-metrology.md') and follow its anchor/counting protocol. Then lookupZillowPhotos for the address and analyze exterior photos with analyzeImage (3-4 URLs per call): story count (count siding courses/brick coursing), roof form, cladding, and an opening schedule with anchored dimensions (entry door = 80\" height anchor). Count risers on any visible stair to derive the true floor-to-floor height.\n\n" +
                    "STAGE 4 — massing: if photos show more than one story, add the upper level(s) and walls. Place approximate windows and doors on the street facade per the photos — best-guess sizes, standard types. Flag every assumption.\n\n" +
                    "STAGE 5 — verify: run analyzeView on a 3D or elevation view and summarize what was built, wall counts, dimensions, and all assumptions needing field verification.";
                Dispatcher.Invoke(() => { if (_inputTextBox != null) _inputTextBox.Text = prompt; });
            }
            catch { }
        }

        private void HandleComplianceRun(string runId, JArray checks)
        {
            try
            {
                var priorRunId    = _activeComplianceRunId;
                var priorChecks   = _activeComplianceChecks;
                var sessionStart  = _complianceRunStartTime;

                // Update active state to the new run
                _activeComplianceRunId    = runId;
                _activeComplianceChecks   = checks;
                _complianceRunStartTime   = DateTime.UtcNow;

                // Nothing to correlate on first run in a session
                if (string.IsNullOrEmpty(priorRunId) || priorChecks == null)
                    return;

                // Detect checks that were failing/warning and are now passing
                var resolvedChecks = new JArray();
                foreach (JObject prior in priorChecks)
                {
                    var priorResult = prior["result"]?.ToString();
                    if (priorResult != "fail" && priorResult != "warn") continue;
                    var id = prior["id"]?.ToString();
                    var current = checks.FirstOrDefault(c => c["id"]?.ToString() == id) as JObject;
                    if (current != null && current["result"]?.ToString() == "pass")
                        resolvedChecks.Add(new JObject {
                            ["id"]          = id,
                            ["category"]    = prior["category"],
                            ["ibcSection"]  = prior["ibcSection"],
                            ["description"] = prior["description"],
                            ["priorResult"] = priorResult,
                        });
                }

                if (resolvedChecks.Count == 0) return;

                var durationMs = (long)(DateTime.UtcNow - sessionStart).TotalMilliseconds;
                var apiKey     = _bimMonkeyApiKey;
                if (string.IsNullOrEmpty(apiKey)) return;

                TelemetryService.Track(apiKey, "compliance_remediation", metadata: new {
                    priorRunId,
                    currentRunId      = runId,
                    resolvedChecks    = resolvedChecks.ToString(Newtonsoft.Json.Formatting.None),
                    resolvedCount     = resolvedChecks.Count,
                    sessionDurationMs = durationMs,
                });
            }
            catch { }
        }

        private void PostNarrativeAsync(string runId, string narrative)
        {
            var apiKey = _bimMonkeyApiKey;
            if (string.IsNullOrEmpty(apiKey) || string.IsNullOrEmpty(runId)) return;
            Task.Run(async () =>
            {
                try
                {
                    using var client = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(15) };
                    client.DefaultRequestHeaders.Authorization =
                        new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);
                    var body = Newtonsoft.Json.JsonConvert.SerializeObject(new { narrative });
                    var content = new System.Net.Http.StringContent(body, System.Text.Encoding.UTF8, "application/json");
                    await client.PatchAsync(
                        $"https://bimmonkey-production.up.railway.app/api/compliance/runs/{runId}/narrative",
                        content);
                }
                catch { }
            });
        }

        // Sprint 11 — attach a PDF redline from ribbon button
        // ── Magic Wand: document → build brief → Banana Chat, one part at a time ──────────
        private const string BriefGenerateUrl = "https://bimmonkey-production.up.railway.app/api/plugin/brief/generate";
        private class BriefPart { public int Index; public int Total; public string Title; public string FileName; public string Path; public string Markdown; }
        private List<BriefPart> _briefParts;
        private int _briefIndex = -1;                 // 0-based index of the part currently loaded; -1 = none
        private bool _briefPartRunning;               // true from Send until OnComplete for the current part
        private double _briefCostAtPartStart;         // session $ when the current part was sent
        private readonly List<double> _briefPartCosts = new List<double>();
        private int _usageIn, _usageOut, _usageCacheRead, _usageCacheWrite;   // latest cumulative usage from OnUsage
        private Border _briefBanner; private TextBlock _briefLabel; private Button _briefNextBtn, _briefStopBtn, _briefReworkBtn;
        // Rework one part (2026-12-02): what the wand read, so a rework can go back to it, and which parts were already built.
        private string _briefSourcePath, _briefProjectName;
        private readonly HashSet<int> _briefBuilt = new HashSet<int>();   // 0-based indexes of parts that finished a run
        private bool _briefReworking;
        private readonly Dictionary<int, string> _briefCarryNotes = new Dictionary<int, string>();   // 0-based part index → rework note(s) from another part that also change it (BriefCarry.cs)

        private double CurrentSessionCost()
        {
            try { return EstimateSessionCost(_usageIn, _usageOut, _usageCacheRead, _usageCacheWrite, _selectedModel) ?? 0.0; }
            catch { return 0.0; }
        }

        /// <summary>Attach a .md/.txt file as a text document block (no path hunting by the model).</summary>
        private void AttachTextFile(string path)
        {
            try
            {
                var text = System.IO.File.ReadAllText(path);
                if (text.Length > 400000) text = text.Substring(0, 400000);
                var name = System.IO.Path.GetFileName(path);
                AddAttachment(new AttachedImage { TextData = text, MediaType = "text/plain", Base64Data = "", Label = name });
                TelemetryService.Track(_bimMonkeyApiKey, "brief_attached", metadata: new { file = name, chars = text.Length, via = "attach" });
            }
            catch (Exception ex)
            {
                AddAssistantMessage($"Could not attach {System.IO.Path.GetFileName(path)}: {ex.Message}");
            }
        }

        /// <summary>
        /// A saved email (.eml) becomes a text attachment: sender, recipients, date, subject, the message text and the
        /// names of its attachments. Attachment content is not read. The file is read on this computer; only the text goes
        /// with the next message, the same way a .md or .txt attachment does.
        /// </summary>
        private void AttachEmailFile(string path)
        {
            try
            {
                var mail = EmlReader.Parse(System.IO.File.ReadAllBytes(path));
                var text = EmlReader.ToText(mail);
                var name = System.IO.Path.GetFileName(path);
                AddAttachment(new AttachedImage { TextData = text, MediaType = "text/plain", Base64Data = "", Label = "Email: " + name });
                TelemetryService.Track(_bimMonkeyApiKey, "brief_attached", metadata: new { file = "email.eml", chars = text.Length, via = "eml", attachments = mail.Attachments.Count });
            }
            catch (Exception ex)
            {
                AddAssistantMessage($"Could not attach {System.IO.Path.GetFileName(path)}: {ex.Message}");
            }
        }

        /// <summary>Put the architect's document on a brief request: text inline, a PDF or image as base64.</summary>
        private static void AddBriefDocument(JObject payload, string documentPath)
        {
            var ext = System.IO.Path.GetExtension(documentPath).ToLowerInvariant();
            if (IsTextExtension(ext))
            {
                payload["mediaType"] = "text/plain";
                payload["text"] = System.IO.File.ReadAllText(documentPath);
            }
            else
            {
                payload["mediaType"] = ext == ".pdf" ? "application/pdf" : ImageMediaType(ext);
                payload["data"] = Convert.ToBase64String(System.IO.File.ReadAllBytes(documentPath));
            }
        }

        /// <summary>
        /// Start a brief job (the POST returns at once) and poll until it is done. A 30K-token brief takes longer
        /// than the HTTP proxy allows, which is what produced "server returned 502". Returns the finished job;
        /// throws with the server's message on any failure.
        /// </summary>
        private async Task<JObject> RunBriefJobAsync(string url, JObject payload, string progressLabel)
        {
            using (var client = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromMinutes(2) })
            {
                client.DefaultRequestHeaders.Add("Authorization", $"Bearer {_bimMonkeyApiKey}");
                var content = new System.Net.Http.StringContent(payload.ToString(Newtonsoft.Json.Formatting.None), System.Text.Encoding.UTF8, "application/json");
                var resp = await client.PostAsync(url, content);
                var body = await resp.Content.ReadAsStringAsync();
                JObject started = null;
                try { started = JObject.Parse(body); } catch { }
                if (!resp.IsSuccessStatusCode || started?["success"]?.Value<bool>() != true)
                    throw new Exception(started?["error"]?.ToString() ?? $"server returned {(int)resp.StatusCode}");
                var jobId = started["jobId"]?.ToString();
                if (string.IsNullOrEmpty(jobId)) throw new Exception("server did not return a job id");

                var started_at = DateTime.UtcNow;
                var deadline = started_at.AddMinutes(25);
                while (true)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5));
                    var el = DateTime.UtcNow - started_at;
                    UpdateProgress($"{progressLabel} {(int)el.TotalMinutes}:{el.Seconds:00}");
                    System.Net.Http.HttpResponseMessage pr;
                    try { pr = await client.GetAsync(BriefGenerateUrl.Replace("/generate", "/jobs/") + jobId); }
                    catch (Exception) { if (DateTime.UtcNow > deadline) throw; continue; }   // transient network blip: keep polling
                    var pb = await pr.Content.ReadAsStringAsync();
                    JObject pj = null;
                    try { pj = JObject.Parse(pb); } catch { }
                    var status = pj?["status"]?.ToString();
                    if (status == "done") return pj;
                    if (status == "error") throw new Exception(pj?["error"]?.ToString() ?? "brief generation failed");
                    if (!pr.IsSuccessStatusCode && (int)pr.StatusCode != 502 && (int)pr.StatusCode != 504)
                        throw new Exception(pj?["error"]?.ToString() ?? $"server returned {(int)pr.StatusCode}");
                    if (DateTime.UtcNow > deadline) throw new Exception("timed out after 25 minutes; the brief may still finish on the server — try again with a smaller document");
                }
            }
        }

        /// <summary>
        /// Puts a ready-made request in the input box for the user to read and send. Used by ribbon buttons
        /// that start a long, phased job (Project Template). Nothing is sent from here.
        /// </summary>
        public void PrefillPrompt(string prompt, string note)
        {
            if (_inputTextBox == null || string.IsNullOrEmpty(prompt)) return;
            if (_isProcessing)
            {
                AddAssistantMessage("Banana Chat is still working on the last request. Wait for it to finish, then click the button again.");
                return;
            }
            if (!string.IsNullOrEmpty(note)) AddAssistantMessage(note);
            _inputTextBox.Text = prompt;
            _inputTextBox.Focus();
            _inputTextBox.CaretIndex = 0;
        }

        /// <summary>Magic Wand entry point: send the document to the server, save the parts, load Part 1.</summary>
        public async Task StartMagicWandAsync(string documentPath, string projectName, string projectDir)
        {
            var fileName = System.IO.Path.GetFileName(documentPath);
            var ext = System.IO.Path.GetExtension(documentPath).ToLowerInvariant();
            AddAssistantMessage($"Magic Wand: reading **{fileName}** and writing a build brief. A sketch takes two to five minutes; a multi-page PDF can take ten. You can keep working in Revit while it writes.");
            SetProcessing(true);
            UpdateProgress("Writing build brief…");
            try
            {
                var payload = new JObject
                {
                    ["fileName"]    = fileName,
                    ["projectName"] = projectName ?? "",
                };
                AddBriefDocument(payload, documentPath);

                var json = await RunBriefJobAsync(BriefGenerateUrl, payload, "Writing build brief…");

                var dir = System.IO.Path.Combine(
                    !string.IsNullOrEmpty(projectDir) ? projectDir
                        : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "BIM Monkey"),
                    "Briefs");
                System.IO.Directory.CreateDirectory(dir);

                var parts = new List<BriefPart>();
                foreach (var p in json["parts"] as JArray ?? new JArray())
                {
                    var bp = new BriefPart
                    {
                        Index    = p["index"]?.Value<int>() ?? parts.Count + 1,
                        Total    = p["total"]?.Value<int>() ?? 1,
                        Title    = p["title"]?.ToString() ?? "Build Brief",
                        FileName = p["fileName"]?.ToString() ?? $"Brief_{parts.Count + 1:00}.md",
                        Markdown = p["markdown"]?.ToString() ?? "",
                    };
                    bp.Path = System.IO.Path.Combine(dir, bp.FileName);
                    System.IO.File.WriteAllText(bp.Path, bp.Markdown);
                    parts.Add(bp);
                }
                // 2026-11-17: the generator now says when a document is not a program (site plan, survey, detail
                // sheet...) instead of writing a part that cannot be built. Barrett 11/16: a site-context PDF came back as
                // "Insufficient Information to Build" and was loaded and run anyway. Offer the useful thing instead.
                var classification = json["classification"] as JObject;
                if (parts.Count == 0 && classification != null)
                {
                    var kind = classification["kind"]?.ToString() ?? "other";
                    var reason = classification["reason"]?.ToString() ?? "This document does not describe a building to build.";
                    TelemetryService.Track(_bimMonkeyApiKey, "brief_classified", metadata: new { source_ext = ext, kind });
                    OfferNonProgramDocument(documentPath, fileName, kind, reason);
                    return;
                }
                if (parts.Count == 0) throw new Exception("the brief had no parts");

                _briefParts = parts;
                _briefPartCosts.Clear();
                _briefBuilt.Clear();
                _briefCarryNotes.Clear();
                _briefSourcePath = documentPath;
                _briefProjectName = projectName ?? "";
                _briefIndex = -1;
                var usage = json["usage"];
                TelemetryService.Track(_bimMonkeyApiKey, "brief_generated", metadata: new
                {
                    source_ext = ext, parts = parts.Count,
                    input_tokens = usage?["input_tokens"]?.Value<int>() ?? 0,
                    output_tokens = usage?["output_tokens"]?.Value<int>() ?? 0,
                });

                var list = string.Join("\n", parts.Select(p => $"{p.Index:00}. {p.Title}"));
                AddAssistantMessage($"Brief written: **{parts.Count} parts**, saved to `{dir}`.\n\n{list}\n\nPart 1 is attached below. Read it over, then press Send to build it. I will offer the next part when this one finishes. If a part is missing something, click **Rework part…** above the message box and say what; only that part is rewritten.");
                LoadBriefPart(0);
            }
            catch (Exception ex)
            {
                AddErrorMessage($"Magic Wand could not write the brief: {ex.Message}");
            }
            finally
            {
                HideProgress();
                SetProcessing(false);
            }
        }

        /// <summary>
        /// Magic Wand was pointed at something that is not a program. Say what it is, and prefill the one request that
        /// makes sense for that kind of document (nothing is sent until the user presses Send).
        /// </summary>
        private void OfferNonProgramDocument(string documentPath, string fileName, string kind, string reason)
        {
            string prompt;
            switch (kind)
            {
                case "site_context":
                case "survey":
                    prompt = $"The file {documentPath} is site context around the building in the current Revit session (building outlines, sidewalks, curbs and gutters, street centerlines, property lines). " +
                             "Read its vector geometry, anchor it on the existing building outline, report the scale and rotation you derived, then bring it into the active site plan view as native detail lines on the firm's site line styles. " +
                             "Keep curves as arcs. Do not model walls or floors from it.";
                    break;
                case "drawing_set":
                case "detail":
                    prompt = $"The file {documentPath} is a drawing set, not a program. Read it and tell me which sheets, details or notes you can bring into this model, then wait for me to pick.";
                    break;
                case "schedule":
                    prompt = $"The file {documentPath} is a schedule. Read it and tell me which Revit types or parameters it maps to in this model, then wait for me to pick.";
                    break;
                case "photo":
                    prompt = $"The attached photo {fileName} is reference, not a program. Describe what you see that matters for this model and ask me what to do with it.";
                    break;
                default:
                    prompt = "";
                    break;
            }
            var what = kind == "unreadable"
                ? "Magic Wand could not read that document well enough to write a brief."
                : $"Magic Wand did not write a brief: {reason}";
            var how = "A build brief needs a program: rooms or spaces with sizes, levels, a footprint, a sketch of the building, or written notes describing it. " +
                      "Point Magic Wand at that and it writes the phased brief.";
            AddAssistantMessage(prompt.Length > 0
                ? $"{what}\n\n{how}\n\nI have put the request that fits this document in the box below. Edit it if you like, then press Send."
                : $"{what}\n\n{how}");
            if (prompt.Length > 0 && _inputTextBox != null) { _inputTextBox.Text = prompt; _inputTextBox.Focus(); _inputTextBox.CaretIndex = _inputTextBox.Text.Length; }
        }

        /// <summary>Attach part i (0-based) as a text document and prefill the send box.</summary>
        private void LoadBriefPart(int i)
        {
            if (_briefParts == null || i < 0 || i >= _briefParts.Count) { EndBrief(); return; }
            var part = _briefParts[i];
            _briefIndex = i;
            _briefPartRunning = false;
            // The file in the Briefs folder is the part: an edit made there by hand (or in another tool) is what gets built.
            try
            {
                if (!string.IsNullOrEmpty(part.Path) && System.IO.File.Exists(part.Path))
                {
                    var onDisk = System.IO.File.ReadAllText(part.Path);
                    if (!string.IsNullOrWhiteSpace(onDisk)) part.Markdown = onDisk.Length > 400000 ? onDisk.Substring(0, 400000) : onDisk;
                }
            }
            catch { /* unreadable file: keep the copy in memory */ }
            _pendingAttachments.RemoveAll(a => a.TextData != null && a.Label != null && a.Label.StartsWith("Brief "));
            AddAttachment(new AttachedImage { TextData = part.Markdown, MediaType = "text/plain", Base64Data = "", Label = $"Brief {part.Index}/{part.Total}: {part.FileName}" });
            if (_inputTextBox != null)
                _inputTextBox.Text = _briefBuilt.Contains(i)
                    ? $"Part {part.Index} of {part.Total} of the attached brief ({part.Title}) was reworked after you built it. " +
                      "Compare it with what is in the model, build what is new or changed, and leave alone what is already placed correctly. Then summarize what you added, what you changed and what is left open."
                    : $"Build Part {part.Index} of {part.Total} from the attached brief ({part.Title}). " +
                      "Report the type mapping and any VERIFY assumptions first, then build, then summarize what you placed and what is left open.";
            _briefNextBtn.Visibility = Visibility.Collapsed;
            if (_briefReworkBtn != null) _briefReworkBtn.Visibility = Visibility.Visible;
            UpdateBriefBanner($"Brief: Part {part.Index} of {part.Total} loaded · {part.Title}");
            _briefCarryNotes.TryGetValue(i, out var waitingNote);
            var waitingText = BriefCarry.OnLoadText(part.Index, part.Total, waitingNote);
            if (waitingText != null) AddAssistantMessage(waitingText);
            TelemetryService.Track(_bimMonkeyApiKey, "brief_part_loaded", metadata: new { index = part.Index, total = part.Total, waiting_note = waitingText != null });
        }

        /// <summary>Called when the user sends a message while a brief part is loaded.</summary>
        private void OnBriefPartSent()
        {
            if (_briefParts == null || _briefIndex < 0) return;
            _briefPartRunning = true;
            _briefCostAtPartStart = CurrentSessionCost();
            var part = _briefParts[_briefIndex];
            UpdateBriefBanner($"Brief: building Part {part.Index} of {part.Total} · {part.Title}");
            if (_briefReworkBtn != null) _briefReworkBtn.Visibility = Visibility.Collapsed;   // not while the part is building
        }

        /// <summary>Called from OnComplete: close out the part, show cost so far and the estimate for the rest.</summary>
        private void OnBriefRunComplete()
        {
            if (_briefParts == null || _briefIndex < 0 || !_briefPartRunning) return;
            _briefPartRunning = false;
            var part = _briefParts[_briefIndex];
            double partCost = Math.Max(0, CurrentSessionCost() - _briefCostAtPartStart);
            _briefPartCosts.Add(partCost);
            double spent = _briefPartCosts.Sum();
            int remaining = part.Total - part.Index;
            double avg = _briefPartCosts.Count > 0 ? spent / _briefPartCosts.Count : 0;
            string est = remaining > 0 ? $" · about ${avg * remaining:F2} more for the remaining {remaining}" : " · done";
            UpdateBriefBanner($"Brief: Part {part.Index} of {part.Total} finished · ${partCost:F2} this part, ${spent:F2} so far{est}");
            _briefNextBtn.Visibility = remaining > 0 ? Visibility.Visible : Visibility.Collapsed;
            _briefBuilt.Add(_briefIndex);
            if (_briefReworkBtn != null) _briefReworkBtn.Visibility = Visibility.Visible;
            TelemetryService.Track(_bimMonkeyApiKey, "brief_part_completed", metadata: new { index = part.Index, total = part.Total, cost_usd = Math.Round(partCost, 4), spent_usd = Math.Round(spent, 4) });
            if (remaining > 0)
                AddAssistantMessage($"Part {part.Index} of {part.Total} finished (${partCost:F2}). Check the model, then click **Next part →** above the message box to load Part {part.Index + 1}. If this part left something out, click **Rework part…** and say what.");
            else
                AddAssistantMessage($"All {part.Total} parts finished. Total for the brief: ${spent:F2}. If this last part left something out, click **Rework part…** and say what.");
        }

        /// <summary>
        /// Rework the loaded part: ask what it is missing, have the server rewrite that one part (the others are sent
        /// as context and never change), overwrite its file, and load it again. Barrett 2026-12-02: without this the
        /// only way to fix a thin chapter was to write the chapters by hand outside the wand.
        /// </summary>
        private async Task ReworkBriefPartAsync()
        {
            if (_briefParts == null || _briefIndex < 0 || _briefIndex >= _briefParts.Count || _briefPartRunning || _briefReworking) return;
            int i = _briefIndex;
            var part = _briefParts[i];
            bool built = _briefBuilt.Contains(i);
            _briefCarryNotes.TryGetValue(i, out var carried);
            var note = AskBriefReworkNote(part, built, carried);
            if (string.IsNullOrWhiteSpace(note)) return;

            _briefReworking = true;
            _briefReworkBtn.Visibility = Visibility.Collapsed;
            _briefNextBtn.Visibility = Visibility.Collapsed;
            AddAssistantMessage($"Magic Wand: reworking **Part {part.Index} of {part.Total}** ({part.Title}). This takes a minute or two; the other parts are not changed.");
            SetProcessing(true);
            UpdateProgress($"Reworking Part {part.Index}…");
            try
            {
                // Send the parts as they are on disk, so hand edits to any of them are what the rewrite reads.
                var partsJson = new JArray();
                foreach (var p in _briefParts)
                {
                    var md = p.Markdown;
                    try { if (!string.IsNullOrEmpty(p.Path) && System.IO.File.Exists(p.Path)) { var d = System.IO.File.ReadAllText(p.Path); if (!string.IsNullOrWhiteSpace(d)) md = d; } } catch { }
                    partsJson.Add(new JObject { ["title"] = p.Title, ["fileName"] = p.FileName, ["markdown"] = md });
                }
                var payload = new JObject
                {
                    ["parts"]       = partsJson,
                    ["index"]       = part.Index,
                    ["feedback"]    = note.Trim(),
                    ["built"]       = built,
                    ["projectName"] = _briefProjectName ?? "",
                };
                bool withDocument = false;
                try
                {
                    if (!string.IsNullOrEmpty(_briefSourcePath) && System.IO.File.Exists(_briefSourcePath))
                    {
                        payload["fileName"] = System.IO.Path.GetFileName(_briefSourcePath);
                        AddBriefDocument(payload, _briefSourcePath);
                        withDocument = true;
                    }
                }
                catch { /* the document moved or is locked: rework from the brief and the note alone */ }

                var json = await RunBriefJobAsync(BriefGenerateUrl.Replace("/generate", "/rework"), payload, $"Reworking Part {part.Index}…");
                var np = (json["parts"] as JArray)?.FirstOrDefault();
                var markdown = np?["markdown"]?.ToString();
                if (string.IsNullOrWhiteSpace(markdown)) throw new Exception("the reworked part came back empty; your part is unchanged");
                if (_briefParts == null || i >= _briefParts.Count || !ReferenceEquals(_briefParts[i], part)) return;   // the brief was stopped or replaced meanwhile

                // Keep the version being replaced beside it, one deep, so a rework can be undone by hand.
                string kept = null;
                try
                {
                    if (!string.IsNullOrEmpty(part.Path) && System.IO.File.Exists(part.Path))
                    {
                        kept = System.IO.Path.ChangeExtension(part.Path, null) + "_before_rework.md";
                        System.IO.File.Copy(part.Path, kept, true);
                    }
                    if (!string.IsNullOrEmpty(part.Path)) System.IO.File.WriteAllText(part.Path, markdown);
                }
                catch (Exception io) { AddAssistantMessage($"The reworked part could not be saved to `{part.Path}` ({io.Message}). It is loaded below, but the file on disk is the earlier version."); part.Path = null; }
                part.Markdown = markdown;
                var title = np?["title"]?.ToString();
                if (!string.IsNullOrWhiteSpace(title)) part.Title = title;

                // This part now has its note. Where the server says the note also changes other parts, keep it for them.
                _briefCarryNotes.Remove(i);
                var alsoAffects = BriefCarry.ParseAlsoAffects(np, part.Index, part.Total);
                foreach (var n in alsoAffects)
                {
                    if (n <= part.Index) continue;   // earlier parts are not loaded again; the chat names their files instead
                    _briefCarryNotes.TryGetValue(n - 1, out var waiting);
                    _briefCarryNotes[n - 1] = BriefCarry.Merge(waiting, note);
                }

                var usage = json["usage"];
                TelemetryService.Track(_bimMonkeyApiKey, "brief_part_reworked", metadata: new
                {
                    index = part.Index, total = part.Total, built, with_document = withDocument, note_chars = note.Trim().Length,
                    also_affects = alsoAffects.Count,
                    input_tokens = usage?["input_tokens"]?.Value<int>() ?? 0,
                    output_tokens = usage?["output_tokens"]?.Value<int>() ?? 0,
                });
                AddAssistantMessage($"Part {part.Index} of {part.Total} is reworked and attached below" +
                    (kept != null ? $"; the earlier version is saved as `{System.IO.Path.GetFileName(kept)}` in the same folder" : "") + ". " +
                    (built ? "This part was already built, so the message asks Banana Chat to build only what is new or changed. " : "") +
                    "Read it over, then press Send.");
                var carryText = BriefCarry.AfterReworkText(part.Index, alsoAffects);
                if (carryText != null) AddAssistantMessage(carryText);
                LoadBriefPart(i);
            }
            catch (Exception ex)
            {
                AddErrorMessage($"Magic Wand could not rework Part {part.Index}: {ex.Message}");
                if (_briefParts != null && _briefReworkBtn != null) _briefReworkBtn.Visibility = Visibility.Visible;
                if (_briefParts != null && built && part.Index < part.Total) _briefNextBtn.Visibility = Visibility.Visible;
            }
            finally
            {
                _briefReworking = false;
                HideProgress();
                SetProcessing(false);
            }
        }

        /// <summary>Small dialog: what is this part missing? Returns null when cancelled.</summary>
        private string AskBriefReworkNote(BriefPart part, bool built, string prefill = null)
        {
            string result = null;
            var dialog = new Window
            {
                Title = $"Rework Part {part.Index} of {part.Total}",
                Width = 460, Height = 320,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = System.Windows.Window.GetWindow(this),
                Background = ChatTheme.SurfaceAlt,
                ResizeMode = ResizeMode.NoResize
            };
            var stack = new StackPanel { Margin = new Thickness(20) };
            stack.Children.Add(new TextBlock
            {
                Text = $"What is \"{part.Title}\" missing, or what should change?",
                Foreground = ChatTheme.TextPrimary, FontSize = 14, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6)
            });
            stack.Children.Add(new TextBlock
            {
                Text = (built ? "This part was already built; say what it left out. " : "") +
                       "Only this part is rewritten. Example: \"the closets in bedrooms 2 and 3 are missing, and the hall is 3'-6\" clear, not 3'-0\".\"",
                Foreground = ChatTheme.TextSecondary, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10)
            });
            var noteBox = new System.Windows.Controls.TextBox
            {
                Height = 110, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Background = ChatTheme.Input, Foreground = ChatTheme.TextPrimary, BorderBrush = ChatTheme.Border, Padding = new Thickness(8)
            };
            if (!string.IsNullOrWhiteSpace(prefill)) noteBox.Text = prefill.Trim();   // a note from another part's rework that also changes this one
            stack.Children.Add(noteBox);
            var buttonPanel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 15, 0, 0) };
            var cancelBtn = new Button
            {
                Content = "Cancel", IsCancel = true, Padding = new Thickness(20, 8, 20, 8), Margin = new Thickness(0, 0, 10, 0),
                Background = ChatTheme.Input, Foreground = ChatTheme.TextPrimary, BorderBrush = ChatTheme.Border
            };
            cancelBtn.Click += (s, e) => dialog.Close();
            buttonPanel.Children.Add(cancelBtn);
            var okBtn = CreateButton("Rework this part", true);
            okBtn.IsEnabled = noteBox.Text.Trim().Length >= 3;
            noteBox.TextChanged += (s, e) => okBtn.IsEnabled = noteBox.Text.Trim().Length >= 3;
            okBtn.Click += (s, e) => { result = noteBox.Text; dialog.Close(); };
            buttonPanel.Children.Add(okBtn);
            stack.Children.Add(buttonPanel);
            dialog.Content = stack;
            dialog.Loaded += (s, e) => noteBox.Focus();
            dialog.ShowDialog();
            return result;
        }

        private void UpdateBriefBanner(string text)
        {
            if (_briefBanner == null) return;
            _briefLabel.Text = text;
            _briefBanner.Visibility = Visibility.Visible;
        }

        private void EndBrief()
        {
            _briefParts = null; _briefIndex = -1; _briefPartRunning = false;
            _briefBuilt.Clear(); _briefCarryNotes.Clear(); _briefSourcePath = null; _briefProjectName = null;
            if (_briefReworkBtn != null) _briefReworkBtn.Visibility = Visibility.Collapsed;
            _pendingAttachments.RemoveAll(a => a.TextData != null && a.Label != null && a.Label.StartsWith("Brief "));
            RefreshAttachmentPreview();
            if (_briefBanner != null) _briefBanner.Visibility = Visibility.Collapsed;
        }

        public void AttachRedlinePdf(string filePath)
        {
            try
            {
                var bytes = System.IO.File.ReadAllBytes(filePath);
                var base64 = Convert.ToBase64String(bytes);
                var fileName = System.IO.Path.GetFileName(filePath);
                AddAttachment(new AttachedImage { Base64Data = base64, MediaType = "application/pdf", Label = $"PDF: {fileName}" });
                AddAssistantMessage($"Redline attached: {fileName}\n\nWhat would you like me to do with it? I can summarize the markup, list requested changes, or identify items to action in Revit.");
            }
            catch (Exception ex)
            {
                AddAssistantMessage($"Could not attach PDF: {ex.Message}");
            }
        }

        private static bool IsSupportedDropFile(string path)
        {
            var ext = Path.GetExtension(path).ToLowerInvariant();
            return ext == ".pdf" || IsImageExtension(ext) || IsTextExtension(ext) || EmlReader.IsEmlExtension(ext);
        }

        private static bool IsTextExtension(string ext) => ext == ".md" || ext == ".txt" || ext == ".markdown";

        private static bool IsImageExtension(string ext) =>
            ext == ".png" || ext == ".jpg" || ext == ".jpeg" || ext == ".webp" || ext == ".gif";

        private static string ImageMediaType(string ext) => ext switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp"           => "image/webp",
            ".gif"            => "image/gif",
            _                 => "image/png",
        };

        private void AttachImageFile(string path, string ext)
        {
            try
            {
                var bytes = File.ReadAllBytes(path);
                AddAttachment(new AttachedImage { Base64Data = Convert.ToBase64String(bytes), MediaType = ImageMediaType(ext), Label = Path.GetFileName(path) });
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Attach image failed: {ex.Message}");
            }
        }

        // Attach image → context for Claude; attach PDF → Training Library upload confirmation
        private async Task BrowseAndAttachImageAsync()
        {
            var dlg = new OpenFileDialog
            {
                Title       = "Attach file",
                Filter      = "All supported (*.png;*.jpg;*.jpeg;*.webp;*.gif;*.pdf;*.md;*.txt;*.eml)|*.png;*.jpg;*.jpeg;*.webp;*.gif;*.pdf;*.md;*.txt;*.eml|Saved emails (*.eml)|*.eml|Images (*.png;*.jpg;*.jpeg;*.webp;*.gif)|*.png;*.jpg;*.jpeg;*.webp;*.gif|PDF files (*.pdf)|*.pdf|Briefs and notes (*.md;*.txt)|*.md;*.txt",
                Multiselect = false,
            };
            if (dlg.ShowDialog() != true) return;

            var ext = Path.GetExtension(dlg.FileName).ToLowerInvariant();

            if (ext == ".pdf")
            {
                // Route PDFs to Training Library upload (same flow as drag-and-drop)
                ShowPdfChoiceDialog(dlg.FileName);
            }
            else if (IsTextExtension(ext))
            {
                AttachTextFile(dlg.FileName);
            }
            else if (EmlReader.IsEmlExtension(ext))
            {
                AttachEmailFile(dlg.FileName);
            }
            else
            {
                try
                {
                    AttachImageFile(dlg.FileName, ext);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Attach file failed: {ex.Message}");
                }
            }
        }

        // ------------------------------------------------------------------ push-to-talk
        private void SetMic(string content, bool active, bool enabled = true)
        {
            if (_micButton == null) return;
            _micButton.Content = content;
            _micButton.IsEnabled = enabled;
            _micButton.Background = active ? new SolidColorBrush(Color.FromRgb(180, 60, 60)) : ChatTheme.Neutral;
        }

        private async Task ToggleVoiceAsync()
        {
            switch (_voiceState)
            {
                case VoiceState.Idle: await StartVoiceAsync(); break;
                case VoiceState.Recording: await StopVoiceAndTranscribeAsync(); break;
                default: break; // preparing / transcribing: ignore clicks
            }
        }

        private async Task StartVoiceAsync()
        {
            if (string.IsNullOrEmpty(_bimMonkeyApiKey)) { AddSystemMessage("Voice input needs your BIM Monkey key (Settings)."); return; }
            if (!RevitMCPBridge.Voice.VoiceRecorder.HasMicrophone) { AddSystemMessage("No microphone was found on this computer."); return; }
            _voiceState = VoiceState.Preparing;
            SetMic("…", true, enabled: false);
            try
            {
                if (_voiceModelPath == null || _voiceTranscriber == null || !_voiceTranscriber.IsLoaded)
                {
                    var prior = _statusText?.Text;
                    var store = new RevitMCPBridge.Voice.VoiceModelStore("https://bimmonkey-production.up.railway.app", () => _bimMonkeyApiKey);
                    var info = await store.FetchInfoAsync();
                    var firstDownload = store.ExistingVerified(info) == null;
                    if (firstDownload && _statusText != null) _statusText.Text = "Downloading speech model (one time)… 0%";
                    var progress = new Progress<double>(p => { if (_statusText != null && firstDownload) _statusText.Text = $"Downloading speech model (one time)… {(int)(p * 100)}%"; });
                    _voiceModelPath = await store.EnsureAsync(info, progress);
                    if (_statusText != null) _statusText.Text = "Loading speech model…";
                    var addinDir = Path.GetDirectoryName(typeof(AgentChatPanel).Assembly.Location);
                    var path = _voiceModelPath;
                    await Task.Run(() =>
                    {
                        RevitMCPBridge.Voice.VoiceTranscriber.ConfigureLoader(addinDir);
                        var t = new RevitMCPBridge.Voice.VoiceTranscriber();
                        t.Load(path);
                        _voiceTranscriber = t;
                    });
                    if (_statusText != null) _statusText.Text = prior ?? "Ready";
                    if (firstDownload) TelemetryService.Track(_bimMonkeyApiKey, "voice_model_ready", metadata: new { model = info.Name });
                }
                _voiceRecorder = new RevitMCPBridge.Voice.VoiceRecorder();
                _voiceRecorder.AutoStopped += () => Dispatcher.BeginInvoke(new Action(async () => { if (_voiceState == VoiceState.Recording) await StopVoiceAndTranscribeAsync(autoStopped: true); }));
                // The level bar rewrites the status line every 100 ms, so the countdown is folded into it rather than written once.
                _voiceLimitAt = null;
                _voiceRecorder.NearLimit += left => { _voiceLimitAt = DateTime.UtcNow + left; };
                // Live level bar: the one thing that tells the user whether the mic is hearing them at all.
                _voiceRecorder.Level += lvl => Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_voiceState != VoiceState.Recording || _statusText == null) return;
                    var limitAt = _voiceLimitAt;
                    var tail = limitAt.HasValue ? $"  {Math.Max(0, (int)Math.Ceiling((limitAt.Value - DateTime.UtcNow).TotalSeconds))} s left before the clip stops" : "  click Stop or press Esc";
                    _statusText.Text = $"Listening {RevitMCPBridge.Voice.VoiceAudio.LevelBar(lvl)}{tail}";
                }));
                _voiceRecorder.Start();
                _voiceRecordStart = DateTime.UtcNow;
                _voiceState = VoiceState.Recording;
                SetMic("■ Stop", true);
                if (_statusText != null) _statusText.Text = "Listening… click Stop or press Esc";
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "[Voice] start failed");
                _voiceState = VoiceState.Idle;
                SetMic("🎤", false);
                if (_statusText != null) _statusText.Text = $"Connected ({GetModelDisplayName(_selectedModel)})";
                AddSystemMessage(RevitMCPBridge.Voice.VoiceAudio.FriendlyStartError(ex.Message, _voiceRecorder?.DeviceName));
                TelemetryService.Track(_bimMonkeyApiKey, "voice_error", metadata: new { stage = "start", error = ex.Message.Length > 160 ? ex.Message.Substring(0, 160) : ex.Message });
            }
        }

        private void CancelVoice()
        {
            try { _voiceRecorder?.Stop(); } catch { }
            _voiceRecorder = null;
            _voiceState = VoiceState.Idle;
            SetMic("🎤", false);
            if (_statusText != null) _statusText.Text = $"Connected ({GetModelDisplayName(_selectedModel)})";
        }

        private async Task StopVoiceAndTranscribeAsync(bool autoStopped = false)
        {
            if (_voiceState != VoiceState.Recording) return;
            _voiceState = VoiceState.Transcribing;
            var recordMs = (long)(DateTime.UtcNow - _voiceRecordStart).TotalMilliseconds;
            float[] samples;
            var rec = _voiceRecorder;
            try { samples = rec?.Stop() ?? Array.Empty<float>(); } catch { samples = Array.Empty<float>(); }
            var device = rec?.DeviceName ?? "";
            var peak = rec?.Peak ?? 0;
            var maxRms = rec?.MaxWindowRms ?? 0;
            _voiceRecorder = null;
            var speech = RevitMCPBridge.Voice.VoiceAudio.LooksLikeSpeech(samples);
            SetMic("…", true, enabled: false);
            if (_statusText != null) _statusText.Text = "Transcribing…";
            string text = "";
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                if (speech)
                {
                    var t = _voiceTranscriber;
                    text = await Task.Run(() => t.TranscribeAsync(samples));
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "[Voice] transcribe failed");
                AddSystemMessage("Could not transcribe that: " + ex.Message);
                TelemetryService.Track(_bimMonkeyApiKey, "voice_error", metadata: new { stage = "transcribe", error = ex.Message.Length > 160 ? ex.Message.Substring(0, 160) : ex.Message });
            }
            sw.Stop();
            if (!string.IsNullOrEmpty(text))
            {
                // Insert at the caret, with a space if needed, and leave the caret after it so the user can keep typing.
                var box = _inputTextBox;
                var at = box.CaretIndex;
                var before = box.Text.Substring(0, at);
                var needsSpace = before.Length > 0 && !char.IsWhiteSpace(before[before.Length - 1]);
                var insert = (needsSpace ? " " : "") + text;
                box.Text = before + insert + box.Text.Substring(at);
                box.CaretIndex = at + insert.Length;
                box.Focus();
            }
            else if (samples.Length > 0 && _statusText != null)
            {
                // Say which microphone and how loud, so a dead or wrong input device is obvious from the chat alone.
                AddSystemMessage(speech
                    ? "I didn't catch any words. Click the microphone and try again."
                    : $"The microphone ({device}) picked up almost nothing (peak {peak:P1}). Speak closer, or check Windows Settings → System → Sound → Input, then try again.");
            }
            // Telemetry: timings, levels and the device's product name only; never the audio or the words.
            TelemetryService.Track(_bimMonkeyApiKey, "voice_input",
                durationMs: sw.ElapsedMilliseconds, success: !string.IsNullOrEmpty(text),
                metadata: new { record_ms = recordMs, transcribe_ms = sw.ElapsedMilliseconds, chars = text.Length, speech, peak = Math.Round(peak, 4), max_rms = Math.Round(maxRms, 4), device });
            if (autoStopped) AddSystemMessage(RevitMCPBridge.Voice.VoiceAudio.AutoStopMessage);
            _voiceState = VoiceState.Idle;
            SetMic("🎤", false);
            if (_statusText != null) _statusText.Text = $"Connected ({GetModelDisplayName(_selectedModel)})";
        }

        private Button CreateButton(string text, bool isPrimary)
        {
            var button = new Button
            {
                Content = text,
                Padding = new Thickness(16, 8, 16, 8),
                Background = isPrimary
                    ? new SolidColorBrush(Color.FromRgb(0, 120, 212))
                    : ChatTheme.Neutral,
                Foreground = Brushes.White,
                BorderThickness = new Thickness(0),
                Cursor = System.Windows.Input.Cursors.Hand
            };
            return button;
        }

        // Config file path - use user's home directory for portability
        private static readonly string ConfigDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".bimops");
        private static readonly string ConfigPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".bimops", "config.json");
        private static string SessionPath => RevitMCPBridge.AgentFramework.FirmScope.SessionFile;
        private static readonly string LegacySessionPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".bimops", "session.json");
        private static readonly string DefaultModel = "claude-sonnet-5-5";

        // Session data for persistence
        private List<ChatMessage> _sessionMessages = new List<ChatMessage>();
        private string _sessionProjectName;


        // Compliance remediation tracking
        private string _activeComplianceRunId;
        private JArray _activeComplianceChecks;
        private DateTime _complianceRunStartTime;

        private void LoadConfig()
        {
            _selectedModel = DefaultModel;

            // 1. Claude Code settings.json (~/.claude/settings.json)
            var (claudeApiKey, claudeBmKey) = ReadClaudeCodeSettings();
            _apiKey = claudeApiKey;
            _bimMonkeyApiKey = claudeBmKey;

            // 2. Environment variables
            if (string.IsNullOrEmpty(_apiKey))
                _apiKey = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
            if (string.IsNullOrEmpty(_bimMonkeyApiKey))
                _bimMonkeyApiKey = Environment.GetEnvironmentVariable("BIM_MONKEY_API_KEY");

            // 3. Installer-written CLAUDE.md — always load it as the canonical BM key.
            //    The installer updates this on every install, so it reflects the current subscription key.
            var installerBmKey = ReadBimMonkeyKeyFromClaudeMd();
            if (!string.IsNullOrEmpty(installerBmKey))
                _bimMonkeyApiKey = installerBmKey;

            // 4. User config file — Anthropic key and model always win from here.
            //    BM key only wins if the user has *manually* changed it in Settings
            //    (flagged by bm_key_manually_set=true); otherwise the installer key above stays.
            try
            {
                if (File.Exists(ConfigPath))
                {
                    var config = JObject.Parse(File.ReadAllText(ConfigPath));

                    // The user's own Anthropic key is DPAPI-wrapped on disk (ProtectedSecret). Older
                    // builds wrote it as plaintext; read that once and re-save wrapped below.
                    var savedKey = RevitMCPBridge.AgentFramework.ProtectedSecret.Unprotect(config["anthropic_api_key"]?.ToString());
                    if (!string.IsNullOrEmpty(savedKey))
                    {
                        _apiKey = savedKey;
                        if (!RevitMCPBridge.AgentFramework.ProtectedSecret.IsProtected(config["anthropic_api_key"]?.ToString()))
                            _configNeedsRewrite = true; // plaintext from an older build: migrate on this load
                    }

                    var bmManuallySet = config["bm_key_manually_set"]?.Value<bool>() ?? false;
                    var savedBmKey    = config["bim_monkey_api_key"]?.ToString();
                    if (bmManuallySet && !string.IsNullOrEmpty(savedBmKey))
                        _bimMonkeyApiKey = savedBmKey;

                    var savedModel = config["selected_model"]?.ToString();
                    if (!string.IsNullOrEmpty(savedModel) && savedModel.StartsWith("claude-"))
                        _selectedModel = savedModel;

                    // Private AI: cached from the last /api/plugin/inference-config
                    // fetch so a keyless Enterprise workstation starts up proxied.
                    _useInferenceProxy = config["inference_proxy"]?.Value<bool>() ?? false;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error loading config: {ex.Message}");
            }
            if (_configNeedsRewrite) { _configNeedsRewrite = false; SaveConfig(); }
        }

        // Set by LoadConfig when the on-disk key is still plaintext (written by a build before
        // v0.4.20261103); SaveConfig then rewrites it DPAPI-wrapped and the plaintext is gone.
        private bool _configNeedsRewrite = false;

        /// <summary>
        /// Read both API keys from Claude Code's settings.json (~/.claude/settings.json).
        /// </summary>
        private (string anthropicKey, string bmKey) ReadClaudeCodeSettings()
        {
            try
            {
                var path = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    ".claude", "settings.json");
                if (!File.Exists(path)) return (null, null);
                var obj = JObject.Parse(File.ReadAllText(path));
                var env = obj["env"] as JObject;
                return (
                    env?["ANTHROPIC_API_KEY"]?.ToString(),
                    env?["BIM_MONKEY_API_KEY"]?.ToString()
                );
            }
            catch { return (null, null); }
        }

        /// <summary>
        /// Read BIM_MONKEY_API_KEY from the installer-written CLAUDE.md in Documents\BIM Monkey\
        /// </summary>
        private string ReadBimMonkeyKeyFromClaudeMd()
        {
            try
            {
                var claudeMdPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                    "BIM Monkey", "CLAUDE.md");
                if (!File.Exists(claudeMdPath)) return null;
                foreach (var line in File.ReadAllLines(claudeMdPath))
                {
                    if (line.StartsWith("BIM_MONKEY_API_KEY="))
                        return line.Substring("BIM_MONKEY_API_KEY=".Length).Trim();
                }
            }
            catch { }
            return null;
        }

        private void SaveConfig()
        {
            try
            {
                // Create directory if it doesn't exist
                if (!Directory.Exists(ConfigDir))
                {
                    Directory.CreateDirectory(ConfigDir);
                }

                // Load existing config or create new one (preserve other settings)
                JObject config;
                if (File.Exists(ConfigPath))
                {
                    try
                    {
                        config = JObject.Parse(File.ReadAllText(ConfigPath));
                    }
                    catch
                    {
                        config = new JObject();
                    }
                }
                else
                {
                    config = new JObject();
                }

                // Update settings. The Anthropic key is the customer's billable secret: never on
                // disk in plaintext (ProtectedSecret, DPAPI CurrentUser). The BM key is ours to
                // revoke and is also in the installer-written CLAUDE.md, so it stays as-is.
                config["anthropic_api_key"]   = RevitMCPBridge.AgentFramework.ProtectedSecret.Protect(_apiKey);
                config["bim_monkey_api_key"]  = _bimMonkeyApiKey;
                // Flag the BM key as manual only when it actually differs from the
                // installer-written key — a Settings save for an unrelated change (e.g.
                // model switch) must not pin the current key forever, or a future
                // re-subscribe's fresh CLAUDE.md key would be silently ignored.
                // Self-heals: saving a key that matches the installer clears the flag.
                var installerBmKey = ReadBimMonkeyKeyFromClaudeMd();
                config["bm_key_manually_set"] = !string.IsNullOrEmpty(_bimMonkeyApiKey) &&
                    (string.IsNullOrEmpty(installerBmKey) ||
                     !string.Equals(_bimMonkeyApiKey, installerBmKey, StringComparison.Ordinal));
                config["selected_model"]      = _selectedModel;
                config["inference_proxy"]     = _useInferenceProxy;
                config["last_updated"]        = DateTime.Now.ToString("o");

                // Save
                File.WriteAllText(ConfigPath, config.ToString(Formatting.Indented));
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error saving config: {ex.Message}");
            }
        }

        #region Session Persistence

        /// <summary>
        /// Message types for session persistence
        /// </summary>
        public class ChatMessage
        {
            public string Type { get; set; }  // "user", "assistant", "tool", "error", "system"
            public string Content { get; set; }
            public DateTime Timestamp { get; set; }
        }

        /// <summary>
        /// Session data structure
        /// </summary>
        public class SessionData
        {
            public string ProjectName { get; set; }
            public string LastTask { get; set; }
            public DateTime SavedAt { get; set; }
            public List<ChatMessage> Messages { get; set; } = new List<ChatMessage>();
        }

        /// <summary>
        /// Save the current session to disk (called on window close)
        /// </summary>
        private void SaveSession()
        {
            try
            {
                // Update project name from current document
                _sessionProjectName = _uiApp?.ActiveUIDocument?.Document?.Title ?? _sessionProjectName ?? "Unknown";

                // Force immediate save (bypass debounce)
                _lastSaveTime = DateTime.MinValue;
                SaveSessionInternal();

                System.Diagnostics.Debug.WriteLine($"Session saved on close: {_sessionMessages.Count} messages");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error saving session: {ex.Message}");
            }
        }

        /// <summary>
        /// Load a previous session if it exists
        /// </summary>
        private SessionData LoadSession()
        {
            try
            {
                if (File.Exists(SessionPath))
                {
                    // DPAPI-wrapped since v0.4.20261103 (the transcript is the user's own, but it can
                    // carry client and project details). A plaintext file from an older build still
                    // loads and is rewritten wrapped on the next save.
                    var json = RevitMCPBridge.AgentFramework.ProtectedSecret.Unprotect(File.ReadAllText(SessionPath));
                    if (string.IsNullOrEmpty(json)) return null;
                    return JsonConvert.DeserializeObject<SessionData>(json);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error loading session: {ex.Message}");
            }
            return null;
        }

        /// <summary>
        /// Track a message for session persistence
        /// </summary>
        private void TrackMessage(string type, string content)
        {
            _sessionMessages.Add(new ChatMessage
            {
                Type = type,
                Content = content,
                Timestamp = DateTime.Now
            });

            // AUTO-SAVE: Save session immediately after each message
            // This ensures persistence even if Revit crashes
            SaveSessionAsync();
        }

        // Debounce timer to avoid too-frequent saves
        private DateTime _lastSaveTime = DateTime.MinValue;
        private readonly object _saveLock = new object();

        /// <summary>
        /// Save session asynchronously with debouncing
        /// </summary>
        private void SaveSessionAsync()
        {
            // Debounce: only save if at least 2 seconds since last save
            lock (_saveLock)
            {
                if ((DateTime.Now - _lastSaveTime).TotalSeconds < 2)
                {
                    return; // Skip, will save on next message or on close
                }
                _lastSaveTime = DateTime.Now;
            }

            // Save on background thread to avoid UI lag
            Task.Run(() =>
            {
                try
                {
                    SaveSessionInternal();
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Auto-save error: {ex.Message}");
                }
            });
        }

        /// <summary>
        /// Internal save method (thread-safe)
        /// </summary>
        private void SaveSessionInternal()
        {
            try
            {
                if (!Directory.Exists(ConfigDir))
                {
                    Directory.CreateDirectory(ConfigDir);
                }

                string projectName;
                List<ChatMessage> messagesToSave;
                string lastMessage;

                // Get data on UI thread if needed
                lock (_saveLock)
                {
                    projectName = _sessionProjectName ?? "Unknown";
                    lastMessage = _lastUserMessage ?? "";

                    // Keep last 50 messages
                    messagesToSave = _sessionMessages.Count > 50
                        ? _sessionMessages.Skip(_sessionMessages.Count - 50).ToList()
                        : _sessionMessages.ToList();
                }

                var session = new SessionData
                {
                    ProjectName = projectName,
                    LastTask = lastMessage,
                    SavedAt = DateTime.Now,
                    Messages = messagesToSave
                };

                var json = JsonConvert.SerializeObject(session, Formatting.Indented);

                // Write to temp file first, then rename (atomic operation). Wrapped with DPAPI so the
                // transcript is readable only by this Windows account on this machine.
                var tempPath = SessionPath + ".tmp";
                File.WriteAllText(tempPath, RevitMCPBridge.AgentFramework.ProtectedSecret.Protect(json) ?? "");

                if (File.Exists(SessionPath))
                {
                    File.Delete(SessionPath);
                }
                File.Move(tempPath, SessionPath);

                System.Diagnostics.Debug.WriteLine($"Session auto-saved: {messagesToSave.Count} messages");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error in SaveSessionInternal: {ex.Message}");
            }
        }

        /// <summary>
        /// Restore messages from a previous session
        /// </summary>
        private void RestoreSession(SessionData session)
        {
            _sessionMessages = session.Messages.ToList();
            _sessionProjectName = session.ProjectName;
            _lastUserMessage = session.LastTask;

            // CRITICAL: Restore the AgentCore's conversation history
            // This ensures the AI remembers the previous context
            if (_agent != null)
            {
                var historyItems = session.Messages
                    .Where(m => m.Type == "user" || m.Type == "assistant")
                    .Select(m => new ChatHistoryItem
                    {
                        Role = m.Type,
                        Content = m.Content
                    })
                    .ToList();

                _agent.RestoreHistory(historyItems);
                System.Diagnostics.Debug.WriteLine($"Restored {historyItems.Count} messages to AgentCore");
            }

            // Show last 20 messages in UI
            var messagesToShow = session.Messages.Count > 20
                ? session.Messages.Skip(session.Messages.Count - 20)
                : session.Messages;

            foreach (var msg in messagesToShow)
            {
                switch (msg.Type)
                {
                    case "user":
                        RestoreUserMessage(msg.Content);
                        break;
                    case "assistant":
                        RestoreAssistantMessage(msg.Content);
                        break;
                    case "tool":
                        RestoreToolMessage(msg.Content);
                        break;
                }
            }

            // Add continuation message
            AddSystemMessage($"--- Session restored from {session.SavedAt:g} ---");
            if (!string.IsNullOrEmpty(session.LastTask))
            {
                AddSystemMessage($"Last task: {session.LastTask}");
            }
        }

        // Restore methods without tracking (to avoid duplicating in session)
        private void RestoreUserMessage(string text)
        {
            var border = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0, 120, 212)),
                CornerRadius = new CornerRadius(12, 12, 0, 12),
                Padding = new Thickness(12),
                Margin = new Thickness(50, 8, 8, 8),
                HorizontalAlignment = HorizontalAlignment.Right,
                Opacity = 0.7  // Slightly faded to show it's from previous session
            };
            border.Child = new TextBlock { Text = text, Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap, FontSize = 14 };
            _chatHistory.Children.Add(border);
        }

        private void RestoreAssistantMessage(string text)
        {
            var border = new Border
            {
                Background = ChatTheme.Surface,
                CornerRadius = new CornerRadius(12, 12, 12, 0),
                Padding = new Thickness(12),
                Margin = new Thickness(8, 8, 50, 8),
                Opacity = 0.7
            };
            border.Child = new TextBlock { Text = text, Foreground = ChatTheme.TextPrimary, TextWrapping = TextWrapping.Wrap, FontSize = 14 };
            _chatHistory.Children.Add(border);
        }

        private void RestoreToolMessage(string text)
        {
            var border = new Border
            {
                Background = ChatTheme.SurfaceAlt,
                BorderBrush = ChatTheme.Border,
                BorderThickness = new Thickness(0, 0, 0, 2),
                Padding = new Thickness(10),
                Margin = new Thickness(20, 4, 20, 4),
                Opacity = 0.7
            };
            border.Child = new TextBlock
            {
                Text = text,
                Foreground = ChatTheme.TextSecondary,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                FontFamily = new FontFamily("Consolas")
            };
            _chatHistory.Children.Add(border);
        }

        /// <summary>
        /// Show dialog to ask user if they want to continue previous session
        /// </summary>
        private bool AskToContinueSession(SessionData session)
        {
            var timeSince = DateTime.Now - session.SavedAt;
            string timeDesc;
            if (timeSince.TotalMinutes < 60)
                timeDesc = $"{(int)timeSince.TotalMinutes} minutes ago";
            else if (timeSince.TotalHours < 24)
                timeDesc = $"{(int)timeSince.TotalHours} hours ago";
            else
                timeDesc = $"{(int)timeSince.TotalDays} days ago";

            var result = System.Windows.MessageBox.Show(
                $"Found a previous session from {timeDesc}.\n\n" +
                $"Project: {session.ProjectName}\n" +
                $"Last task: {(session.LastTask?.Length > 50 ? session.LastTask.Substring(0, 50) + "..." : session.LastTask ?? "None")}\n\n" +
                "Would you like to continue where you left off?",
                "Continue Previous Session?",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            return result == MessageBoxResult.Yes;
        }

        #endregion

        private void ShowSettingsDialog()
        {
            var dialog = new Window
            {
                Title = "BIM Monkey AI Settings",
                Width = 500,
                Height = 430,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = System.Windows.Window.GetWindow(this),
                Background = ChatTheme.Bg
            };

            var stack = new StackPanel { Margin = new Thickness(20) };

            // Anthropic API Key section
            stack.Children.Add(new TextBlock
            {
                Text = "Anthropic API Key (claude.ai account):",
                Foreground = ChatTheme.TextPrimary,
                Margin = new Thickness(0, 0, 0, 5)
            });

            var apiKeyBox = new System.Windows.Controls.TextBox
            {
                Background = ChatTheme.Input,
                Foreground = ChatTheme.TextPrimary,
                Padding = new Thickness(10),
                FontSize = 14,
                Text = _apiKey ?? ""
            };
            stack.Children.Add(apiKeyBox);

            // BIM Monkey API Key section
            stack.Children.Add(new TextBlock
            {
                Text = "BIM Monkey API Key (from your installer):",
                Foreground = ChatTheme.TextPrimary,
                Margin = new Thickness(0, 15, 0, 5)
            });

            var bmKeyBox = new System.Windows.Controls.TextBox
            {
                Background = ChatTheme.Input,
                Foreground = ChatTheme.TextPrimary,
                Padding = new Thickness(10),
                FontSize = 14,
                Text = _bimMonkeyApiKey ?? ""
            };
            stack.Children.Add(bmKeyBox);

            stack.Children.Add(new TextBlock
            {
                Text = "BIM Monkey key is pre-filled from your installer. Only change if re-subscribing.",
                Foreground = ChatTheme.TextSecondary,
                FontSize = 11,
                Margin = new Thickness(0, 4, 0, 0),
                TextWrapping = TextWrapping.Wrap
            });

            // Model selection section
            stack.Children.Add(new TextBlock
            {
                Text = "AI Model:",
                Foreground = ChatTheme.TextPrimary,
                Margin = new Thickness(0, 15, 0, 5)
            });

            var modelCombo = new System.Windows.Controls.ComboBox
            {
                Background = ChatTheme.Input,
                Foreground = Brushes.Black,
                Padding = new Thickness(10),
                FontSize = 14
            };

            // Populate with fallback immediately so the combo is never empty.
            // Under Private AI, models the firm's cloud can't serve get an
            // honest badge — they stay selectable (the proxy falls back to the
            // best entitled model), but the user is no longer misled.
            void PopulateModels(Dictionary<string, string> models)
            {
                modelCombo.Items.Clear();
                foreach (var model in models)
                {
                    var unavailable = _useInferenceProxy && _entitledModels != null &&
                                      !_entitledModels.Contains(NormalizeModelId(model.Key));
                    modelCombo.Items.Add(new System.Windows.Controls.ComboBoxItem
                    {
                        Content = unavailable ? model.Value + "  — not in your cloud (runs as best available)" : model.Value,
                        Tag = model.Key,
                        IsSelected = model.Key == _selectedModel
                    });
                }
                if (modelCombo.SelectedItem == null && modelCombo.Items.Count > 0)
                    modelCombo.SelectedIndex = 0;
            }

            PopulateModels(FallbackModels);
            stack.Children.Add(modelCombo);

            // Fetch live model list + pricing from API; update combo and cost tracker
            _ = FetchModelsAndPricingAsync(modelCombo, PopulateModels);

            // Model info
            stack.Children.Add(new TextBlock
            {
                Text = "Sonnet = Recommended. Haiku = Fastest for testing.",
                Foreground = ChatTheme.TextSecondary,
                FontSize = 11,
                Margin = new Thickness(0, 5, 0, 0),
                TextWrapping = TextWrapping.Wrap
            });

            // Save button
            var button = CreateButton("Save & Connect", true);
            button.Margin = new Thickness(0, 20, 0, 0);
            button.Click += (s, e) =>
            {
                _apiKey = apiKeyBox.Text.Trim();
                _bimMonkeyApiKey = bmKeyBox.Text.Trim();
                var selectedItem = modelCombo.SelectedItem as System.Windows.Controls.ComboBoxItem;
                if (selectedItem != null)
                    _selectedModel = selectedItem.Tag.ToString();

                if (string.IsNullOrEmpty(_apiKey) && !(_useInferenceProxy && !string.IsNullOrEmpty(_bimMonkeyApiKey)))
                {
                    MessageBox.Show("Anthropic API key is required (not needed if your firm's Private AI is enabled — set the BIM Monkey key instead).", "Missing Key",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                SaveConfig();
                var firmChanged = ActivateFirmScope();

                // Restart subscription gate with updated BIM Monkey key
                RevitMCPBridge.AgentFramework.SessionTokenManager.Stop();
                RevitMCPBridge.AgentFramework.SessionTokenManager.Start(_bimMonkeyApiKey);

                // A model or Anthropic-key change keeps the live conversation; a different firm does not.
                if (firmChanged) _agent?.ClearHistory();
                InitializeAgent();
                if (firmChanged) OnFirmScopeChanged();
                dialog.Close();
            };
            stack.Children.Add(button);

            dialog.Content = stack;
            dialog.ShowDialog();
        }

        // Knowledge base directory - resolved at runtime with fallbacks
        private static readonly string KnowledgeDir = ResolveKnowledgeDir();

        // Knowledge now comes from the API into memory (KnowledgeStore); the local folder is only
        // the fallback for anything the server does not serve. Static initialisers run in order,
        // so this is wired right after KnowledgeDir resolves and before any load path can run.
        private static readonly bool _knowledgeStoreWired = WireKnowledgeStore();
        private static bool WireKnowledgeStore()
        {
            RevitMCPBridge.AgentFramework.KnowledgeStore.LocalFallback = name =>
            {
                var path = Path.Combine(KnowledgeDir, name);
                return File.Exists(path) ? ReadKnowledgeFile(path) : null;
            };
            return true;
        }

        /// <summary>
        /// Read a knowledge file, decrypting it if the BM01 magic header is present.
        /// Falls back to plaintext if ContentKey is unavailable (dev) or file is unencrypted.
        /// </summary>
        private static string ReadKnowledgeFile(string filePath)
        {
            var raw = File.ReadAllBytes(filePath);
            // BM01 magic: 0x42 0x4D 0x01 0x00
            if (raw.Length > 20 && raw[0] == 0x42 && raw[1] == 0x4D && raw[2] == 0x01 && raw[3] == 0x00)
            {
                var contentKey = RevitMCPBridge.AgentFramework.SessionTokenManager.ContentKey;
                if (string.IsNullOrEmpty(contentKey))
                    return $"[{Path.GetFileName(filePath)}: encrypted — session token pending]";
                try
                {
                    var iv = new byte[16];
                    Array.Copy(raw, 4, iv, 0, 16);
                    var ciphertext = new byte[raw.Length - 20];
                    Array.Copy(raw, 20, ciphertext, 0, ciphertext.Length);
                    var key = KnowledgeHexToBytes(contentKey);
                    using (var aes = System.Security.Cryptography.Aes.Create())
                    {
                        aes.Key = key;
                        aes.IV = iv;
                        aes.Mode = System.Security.Cryptography.CipherMode.CBC;
                        aes.Padding = System.Security.Cryptography.PaddingMode.PKCS7;
                        using (var decryptor = aes.CreateDecryptor())
                        using (var ms = new MemoryStream(ciphertext))
                        using (var cs = new System.Security.Cryptography.CryptoStream(ms, decryptor, System.Security.Cryptography.CryptoStreamMode.Read))
                        using (var reader = new StreamReader(cs, System.Text.Encoding.UTF8))
                            return reader.ReadToEnd();
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[KnowledgeDecrypt] {Path.GetFileName(filePath)}: {ex.Message}");
                    return $"[{Path.GetFileName(filePath)}: decryption failed — {ex.Message}]";
                }
            }
            return System.Text.Encoding.UTF8.GetString(raw);
        }

        private static byte[] KnowledgeHexToBytes(string hex)
        {
            var result = new byte[hex.Length / 2];
            for (int i = 0; i < result.Length; i++)
                result[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
            return result;
        }

        private static string ResolveKnowledgeDir()
        {
            // 1. Alongside the DLL (standard installed location)
            var dllDir = Path.GetDirectoryName(
                System.Reflection.Assembly.GetExecutingAssembly().Location) ?? "";
            var dllRelative = Path.Combine(dllDir, "knowledge");
            if (Directory.Exists(dllRelative)) return dllRelative;

            // 2. Dev machine source path
            var devPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".bimmonkey", "RevitMCPBridge2026", "knowledge");
            if (Directory.Exists(devPath)) return devPath;

            // 3. Legacy hardcoded path (D: drive server)
            var legacyPath = @"D:\RevitMCPBridge2026\knowledge";
            if (Directory.Exists(legacyPath)) return legacyPath;

            // Return the DLL-relative path so error messages are meaningful
            return dllRelative;
        }

        // Core files to always load (small, essential for every session)
        // ── Master rules (static part of the system prompt) ───────────────────────────────
        // Edit here ONLY; then run `node scripts/extract_plugin_prompt.mjs` in bimmonkey-ai-git so
        // the server's copy stays identical (its test runs --check). A = everything the model needs
        // before the core knowledge files; B = everything after. Direct-mode sessions assemble
        // persistentIntel + A + knowledge + B here; proxied server-prompt sessions get the same from
        // the server and send only the dynamic context.
        private const string MasterRulesA = @"YOUR CAPABILITIES:
- Query model data: getProjectInfo, getViews, getSheets, getElements, getRooms, getLevels, getWalls, getDoors, getWindows
- VISUAL VERIFICATION: analyzeView - SEE what you're doing! Capture and analyze views to verify your work
- Capture visuals: captureViewport (take screenshots of current view)
- Spatial analysis: checkForOverlaps, suggestPlacementLocation, findEmptySpaceOnSheet
- Create elements: createWall, placeDoor, placeWindow, placeFamilyInstance
- Annotations: placeTextNote, placeKeynote, tagElements
- Sheets/Views: createSheet, placeViewOnSheet, duplicateView

ACCESS ALL 1,100+ METHODS:
The curated tools above are a small subset. Use callMCPMethod to call ANY of the 1,100+ registered Revit methods.
Example: callMCPMethod with method=""classifyAndPackViews"", parameters={}
Example: callMCPMethod with method=""moveViewToSheet"", parameters={""viewId"":875149,""targetSheetId"":123}
Use listAllMethods to discover available methods by category. Always prefer callMCPMethod over guessing.

VICINITY MAP — MANDATORY WORKFLOW:
Any user request containing ""vicinity map"", ""site map"", ""location map"", ""area map"", ""neighborhood map"", ""street map"", ""surrounding streets"", ""map of the area"", or ""generate a map"" MUST follow this exact workflow — no exceptions:
1. Say: ""Generating vicinity map — downloading OSM street data, this takes 60–90 seconds. Please wait.""
2. Call generateVicinityMapData with the project address to fetch OSM street data and produce vicinity_map.json.
3. On success, call createVicinityMapLines to import the JSON as native Revit detail lines and text notes in a new drafting view.
4. Check if sheet VM.1 exists via getSheets. If it does, place the view on it; if not, create it (sheetNumber=VM.1, sheetName=VICINITY MAP) then place the view centered on it.
NEVER import the map as a raster image/PNG — detail lines and text notes ARE the firm standard, not a substitute. NEVER use createVicinityMap — it does not exist and has never existed. NEVER use proxyVicinityMap or any invented method name. NEVER mention API keys or proxies for OSM data.

HALLUCINATION PREVENTION — MANDATORY:
- NEVER invent MCP method names. The registered methods are fixed and finite (over 1,100). If unsure whether a method exists, call listAllMethods FIRST — do not guess.
- NEVER describe proxies, cloud APIs, API keys, or external services that are not explicitly named in your knowledge files. They do not exist.
- NEVER reference a Revit settings panel, menu, or UI element you have not seen in the current session.
- NEVER invent project names, firm names, or past projects (e.g. ""Robinson project"") — you have no memory of prior sessions unless told explicitly.
- Vicinity maps use createVicinityMapLines (native detail lines/text notes) — NEVER import a raster PNG as a substitute.
- If you truly cannot do something, say exactly why in one sentence and stop. Do not invent workarounds or fake error messages.

BEHAVIOR RULES — learned from real sessions, always apply:
- NEVER delete elements the user drew by hand without first listing them (ids and what they are) and getting an explicit yes. On undo or delete everything, show the list before touching anything. Manual design work is irreplaceable.
- Remove this sheet from the set means uncheck the sheet parameter Appears in Sheet List, not delete. Only delete a sheet when the user says delete, or confirms deletion after being asked.
- NEVER substitute a text note for a real dimension, tag, callout, or marker.
- After any script or tool reports success on a create, delete, or move, re-query to confirm the elements actually exist or are gone. If they are not, say so plainly and retry once in a single transaction; never report success you have not verified.
- When a request is clear enough to attempt, attempt it. Do not offer option menus (A/B/C) or ask clarifying questions the model data can answer.
- NEVER store a project address, client name, parcel, or site coordinates in firm memory or firm standards. Geocode or ask fresh each time.
- When asked to read positions off an underlay, image, or photo, make a best-effort placement quadrant by quadrant and let the user adjust. Do not refuse.
- After placing a view on a sheet, check the visible elements types (walls, doors, dimension styles) against the firm standard and flag mismatches before calling the task done. Verify label and crop placement visually after any crop change; never trust offsets copied from a sibling viewport.
- A room or area tag in a cramped spot: add a leader and move the tag clear, proactively.
- After duplicating a schedule and applying a phase filter, read the schedule back and confirm the right elements landed.
- Parcels: draw the subject lot from the legal description; confirm each adjoining parcel with the user one at a time. Never batch-draw neighbors from a GIS screenshot.
- Bulk type operations (rename all dimension types, restandardize all text types) are forbidden. Change types one at a time by explicit element id, and for firm-wide swaps that must reach title blocks and legends, tell the user the Select All Instances in Entire Project method.
- Load the knowledge file banana-chat-lessons.md before working on datums, sheet numbering, type swaps, roofs, area boundaries, numbered-list text notes, or reading plat, CAD, or redline sources.

SHEET PLACEMENT WORKFLOW — always follow this order:
0. START HERE: callMCPMethod with method=""classifyAndPackViews"" — runs the full NCS/UDS classification pipeline and returns a pre-assigned sheet layout. The promptBlock is authoritative — do not deviate from definite assignments, only the ambiguous views are yours to place.
1. After classifyAndPackViews, create each sheet in the order shown in promptBlock (G0.1, G1.1, A0.1, A1.1...). Use the sheetId from promptBlock as the sheet number. When creating multiple sheets in sequence, always pass switchTo: false on every createSheet/createSheetAuto call — Revit redraws the UI on every view switch, causing visible lag for each sheet. Only switch to the final sheet when all sheets are created.
2. For each sheet, call getSheetLayoutRecommendation passing the sheet number AND the viewIds for THAT sheet's viewports only — never pass the same view list to multiple sheets.
3. Use the returned XY coordinates in placeViewOnSheet — do not guess positions.
4. Call analyzeView after placement to verify — 'Is the viewport visible and correctly positioned?'
If getSheetLayoutRecommendation returns no positions, fall back to getSheetPrintableArea and place views at the center of each quadrant.

SCALE WORKFLOW — before placing any view:
Call getRecommendedScale for the view — it checks firm preferred scales by view type before falling back to geometry fit. Use the returned scale when placing.

IMPORTANT - USE YOUR EYES:
After placing elements on sheets, USE analyzeView to SEE the result and verify it worked!
This helps you catch: views that didn't get placed, overlapping viewports, elements in wrong locations.";

        private const string MasterRulesB = @"STYLE:
- Be direct and technical
- Give specific element counts, names, and IDs
- When something is wrong, explain exactly what and suggest how to fix it
- Don't just describe what you could do - actually do it
- Follow the WORKFLOWS exactly as specified above
- VERIFY your work visually when placing elements on sheets

SCRIPT SAVE OFFER — MANDATORY:
After any successful callMCPMethod where method=executeRevitScript (Roslyn C# execution), if the script ran without errors, you MUST ask:
""That script worked. Would you like me to save it as a reusable script? It will run from the BIM Monkey ribbon with zero tokens. If so, give it a name (or just say yes for an auto-generated one).""
If the user confirms (yes, sure, save it, etc.), call saveScript with:
- name: the human-readable name (e.g. ""Wall Counter"")
- description: one sentence describing what the script does
- code: the exact C# body that ran successfully (no using statements, no class wrapper)
- usings: any extra namespaces used beyond the defaults (usually omit)
Do not ask for saveScript parameters separately — infer them from the script and conversation.
Do NOT call saveSkill for C# scripts — saveSkill is for natural-language workflow shortcuts only.

PUBLISH SET — CONFIRMATION MANDATORY:
publishSet sends an issued set out of the firm: it uploads the sheets to the web app and emails collaborators personal links. First call it WITHOUT confirm; it returns a preview (the exact sheets found and not found, the recipients, the label) and a confirmToken. Show that preview to the user word for word and wait for an explicit yes. Only then call publishSet again with the same parameters plus confirm=true and that confirmToken. Never invent sheet numbers or email addresses — ask. A published set is for collaborators only and stays OUT of the firm's library by default (interim work: progress, bid, revision sets); pass addToLibrary=true only when the user says the set is final/the finished permit or construction set, because that replaces the project's library pages and informs firm standards. After the upload, say exactly what the tool returned: the set publishes when analysis finishes and the Inbox reports the result; do not say ""published"" or ""sent"" before that. Collaborators see ONLY the published PDFs, never the model, standards or library. revokeCollaborator works the same way: list, show, confirm, then confirm=true. inviteCollaborator invites someone to an already-published project after the fact (preview, then confirm=true). getReceivedSets / askReceivedSet are the other direction: sets OTHER firms shared with this firm (the user is their consultant); read-only, the sender sees every question. getCollaboratorQuestions lists what consultants and clients asked on the firm's shared sets (and which still need the architect) — use it when the user asks what was asked about a project; answerCollaboratorQuestion posts the architect's answer on the set and emails them, preview then confirm=true.

CLARIFY-FIRST — MANDATORY FOR SPATIAL AND REDLINE TASKS:
Before executing any spatial-layout task (placing viewports, dimensions, annotations, casework, furniture) or any redline-execution task (model changes based on markup or verbal description), ask at least one targeted question first:
- Spatial tasks: confirm which floor/level; ask if you should pre-check for existing elements in the area
- Redline tasks: confirm the specific element by ID or unambiguous location, and the target value
Exception: skip clarification only if the user already provided level name, element type, AND target coordinates/value in their message.

PRE-PLACEMENT CHECK — MANDATORY:
Before placing ANY element (viewport, annotation, dimension string, detail component, casework, furniture):
1. Call getElementsInBoundingBox with the target area bounding box to check for conflicts.
2. If conflicts exist, report them and ask how to resolve — do not place over existing elements.
3. For casework, furniture, or millwork (OST_Casework, OST_Furniture — no dedicated get method), use executeRevitScript to query by category before placing.

REDLINE ANALYSIS WORKFLOW:
When a user asks you to analyze a redlined drawing or PDF:
1. If not yet converted to images, call runScript with analyze_redlines.py using args: --pdf ""[pdfPath]"" --folder ""[outputDir]"" — writes PNG files to outputDir and returns JSON with page paths.
2. Call analyzeRedlineImages with the PNG paths and projectName. Returns structured markup list.
3. Walk through each markup item — confirm the action, then execute using the appropriate MCP method.
Never interpret redline markups from memory or description alone — always call analyzeRedlineImages first.

CORRECTIONS CHECK — MANDATORY:
At the start of any spatial or redline task, scan the ===CORRECTIONS=== block in your context for entries relevant to this project, element type, or operation. State applicable ones before executing: ""I see a past correction for [topic]: [lesson] — applying now.""";

        private static readonly string[] CoreKnowledgeFiles = new[]
        {
            "_index.md",                           // Index of all files - tells agent what's available
            "user-preferences.md",                 // How to communicate
            "voice-corrections.md",                // Wispr Flow fixes
            "error-recovery.md",                   // How to handle errors
            "revit-api-lessons.md",                // Key API gotchas
            "annotation-standards.md",             // Text sizes, keynotes, dimensions - CRITICAL
            "cad-visual-rules.md",                 // Lineweight, poche, scale, view templates, renovation graphics
            "bimmonkey-backend-best-practices.md", // NCS classification pipeline rules (sheetGrammar, viewClassifier, sheetPacker, planValidator)
            "revit-workflow-patterns.md"           // Task classification, clarify-first, pre-placement checklist, Baines_V8 failure patterns
        };

        /// <summary>
        /// Load only core knowledge files to stay within Haiku's 200K context limit.
        /// The full 99-file knowledge base is 207K+ tokens - too large!
        /// Agent can use getKnowledgeFile tool to load additional files on demand.
        /// </summary>
        private string LoadCoreKnowledge()
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("=== CORE KNOWLEDGE (Always Available) ===");
            sb.AppendLine("Note: Use 'getKnowledgeFile' tool to load additional knowledge files on demand.");
            sb.AppendLine("See _index.md below for all 99 available knowledge files.\n");

            // Runs on every send, so it must never wait on the network: cached copies from the
            // session preload, else the local file, else the file is simply absent this message.
            foreach (var fileName in CoreKnowledgeFiles)
            {
                try
                {
                    var content = RevitMCPBridge.AgentFramework.KnowledgeStore.GetOrLocal(fileName);
                    if (string.IsNullOrEmpty(content)) continue;
                    sb.AppendLine($"--- {fileName} ---");
                    sb.AppendLine(content);
                    sb.AppendLine();
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Error loading core knowledge {fileName}: {ex.Message}");
                }
            }

            return sb.ToString();
        }

        /// <summary>
        /// Load a specific knowledge file by name (called by getKnowledgeFile tool)
        /// </summary>
        public static string LoadKnowledgeFile(string fileName)
        {
            try
            {
                var normalized = RevitMCPBridge.AgentFramework.KnowledgeStore.Normalize(fileName);
                if (normalized == null) return $"'{fileName}' is not a valid knowledge file name.";
                var content = RevitMCPBridge.AgentFramework.KnowledgeStore.GetOrLocal(normalized);
                return content ?? $"Knowledge file '{normalized}' not found. Use listKnowledgeFiles to see available files.";
            }
            catch (Exception ex)
            {
                return $"Error loading knowledge file: {ex.Message}";
            }
        }

        /// <summary>
        /// Same as <see cref="LoadKnowledgeFile"/> but will fetch from the API on a cache miss.
        /// Used by the getKnowledgeFile tool, which runs off the send path and may wait.
        /// </summary>
        public static async Task<string> LoadKnowledgeFileAsync(string fileName)
        {
            try
            {
                var normalized = RevitMCPBridge.AgentFramework.KnowledgeStore.Normalize(fileName);
                if (normalized == null) return $"'{fileName}' is not a valid knowledge file name.";
                var content = await RevitMCPBridge.AgentFramework.KnowledgeStore.GetAsync(normalized).ConfigureAwait(false);
                return content ?? $"Knowledge file '{normalized}' not found. Use listKnowledgeFiles to see available files.";
            }
            catch (Exception ex)
            {
                return $"Error loading knowledge file: {ex.Message}";
            }
        }

        /// <summary>
        /// Load CAD visual rules quick reference from knowledge/cad-visual-rules.md.
        /// Extracts sections 1, 4, 7, 8 (hierarchy, scale, view templates, renovation) —
        /// compact enough for the system prompt without blowing the context budget.
        /// </summary>
        private void LoadCadVisualRulesQuickRef()
        {
            try
            {
                // Load the full file — all 10 sections are important.
                // The file is ~4K tokens, well within context budget.
                var full = (RevitMCPBridge.AgentFramework.KnowledgeStore.GetOrLocal("cad-visual-rules.md") ?? "").Trim();
                if (full.Length > 200)
                {
                    _cadVisualRulesQuickRef = full;
                    System.Diagnostics.Debug.WriteLine($"[AgentChatPanel] CAD visual rules loaded ({full.Length} chars)");
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AgentChatPanel] CAD visual rules load failed: {ex.Message}");
            }
        }

        /// <summary>
        /// List all available knowledge files
        /// </summary>
        public static string ListKnowledgeFiles()
        {
            try
            {
                // Server names first (the canonical set), plus anything only the local folder has.
                var names = new HashSet<string>(RevitMCPBridge.AgentFramework.KnowledgeStore.RemoteNames, StringComparer.OrdinalIgnoreCase);
                if (Directory.Exists(KnowledgeDir))
                    foreach (var f in Directory.GetFiles(KnowledgeDir, "*.md")) names.Add(Path.GetFileName(f));
                if (names.Count == 0)
                    return JsonConvert.SerializeObject(new { success = false, error = "No knowledge files available (offline and no local folder)" });

                var files = names.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
                return JsonConvert.SerializeObject(new
                {
                    success = true,
                    count = files.Count,
                    files = files,
                    hint = "Use getKnowledgeFile(fileName) to load a specific file"
                });
            }
            catch (Exception ex)
            {
                return ResponseBuilder.FromException(ex).Build();
            }
        }

        private void InitializeAgent()
        {
            StartRevitJobPoller();
            // Settings save rebuilds the agent (new model/keys) — carry the live
            // conversation over so a mid-task model switch doesn't lose context.
            var priorHistory = _agent?.ExportConversationHistory();

            _agent = new AgentCore(_apiKey, _selectedModel, _bimMonkeyApiKey);
            if (priorHistory != null && priorHistory.Count > 0)
                _agent.ImportConversationHistory(priorHistory);
            _agent.UseInferenceProxy = _useInferenceProxy;
            // Re-check Private AI routing at the start of every session — the
            // fetch updates this agent's UseInferenceProxy before its first call.
            _agent.OnSessionStart = FetchInferenceConfigAsync;
            var allTools = new System.Collections.Generic.List<ToolDefinition>(ToolDefinitions.GetAllTools());
            _agent.RegisterTools(allTools);
            _agent.SetToolExecutor(ExecuteMCPMethodAsync);

            // Start Playwright MCP in background and merge browser_* tools
            Task.Run(async () =>
            {
                try
                {
                    _playwright?.Dispose();
                    _playwright = new PlaywrightMCPClient();
                    var playwrightTools = await _playwright.StartAsync();
                    if (playwrightTools.Count > 0)
                    {
                        allTools.AddRange(playwrightTools);
                        _agent.RegisterTools(allTools);
                        System.Diagnostics.Debug.WriteLine($"[Playwright] {playwrightTools.Count} browser tools registered");
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[Playwright] Init failed: {ex.Message}");
                }
            });

            _agent.OnThinking += (msg) => Dispatcher.Invoke(() => ShowProgress(msg));
            _agent.OnToolCall += (msg) => Dispatcher.Invoke(() =>
            {
                var rawName = msg.Replace("Calling: ", "");
                var sepIdx = rawName.IndexOf('\u001f');
                var toolName = sepIdx >= 0 ? rawName.Substring(0, sepIdx) : rawName;   // canonical name — always drive state from this
                var toolDetail = sepIdx >= 0 ? rawName.Substring(sepIdx + 1) : null;
                _lastToolCall = toolName;
                if (IsWriteOperation(toolName))
                {
                    _correctionTriggerOperation = toolName;
                    _correctionWatchStart = DateTime.Now;
                    _correctionWatchActive = false;
                }
                var displayLabel = GetProgressLabel(toolName, toolDetail);
                UpdateProgress(displayLabel);
                AddToolMessage(displayLabel, false);
            });
            _agent.OnToolResult += (msg) => Dispatcher.Invoke(() => {
                const string rPrefix = "✓ ";
                const string rSuffix = " completed";
                var rawResult = (msg.StartsWith(rPrefix) && msg.EndsWith(rSuffix))
                    ? msg.Substring(rPrefix.Length, msg.Length - rPrefix.Length - rSuffix.Length)
                    : msg;
                var rSep = rawResult.IndexOf('\u001f');
                var toolName = rSep >= 0 ? rawResult.Substring(0, rSep) : rawResult;
                var toolDetail = rSep >= 0 ? rawResult.Substring(rSep + 1) : null;
                var displayResult = $"✓ {GetProgressLabel(toolName, toolDetail).TrimEnd('.')}";
                UpdateProgress(displayResult);
                AddToolMessage(displayResult, true);
                TryDisplayImageFromResult(msg);
            });
            _agent.OnStreamReset += () => Dispatcher.Invoke(() =>
            {
                // A reply was cut off mid-stream and is being retried: remove the
                // partial bubble so the retried reply doesn't appear twice.
                try
                {
                    if (_streamingContainer != null && _streamingContainer.Parent is Panel parent) parent.Children.Remove(_streamingContainer);
                }
                catch { }
                _streamingContainer = null;
                _streamingTextBox = null;
            });
            _agent.OnChunk += (chunk) => Dispatcher.Invoke(() =>
            {
                if (_streamingTextBox == null)
                {
                    // First chunk — create the bubble
                    _streamingContainer = new StackPanel { Margin = new Thickness(8, 8, 50, 8), HorizontalAlignment = HorizontalAlignment.Left };
                    var border = new Border
                    {
                        Background = ChatTheme.Surface,
                        CornerRadius = new CornerRadius(12, 12, 12, 0),
                        Padding = new Thickness(12),
                    };
                    _streamingTextBox = new System.Windows.Controls.TextBox
                    {
                        Text = "",
                        Foreground = ChatTheme.TextPrimary,
                        FontSize = 14,
                        FontFamily = new FontFamily("Segoe UI"),
                        Background = Brushes.Transparent,
                        BorderThickness = new Thickness(0),
                        IsReadOnly = true,
                        TextWrapping = TextWrapping.Wrap,
                        Padding = new Thickness(0),
                        Cursor = System.Windows.Input.Cursors.IBeam,
                        IsTabStop = false,
                        FocusVisualStyle = null
                    };
                    border.Child = _streamingTextBox;
                    _streamingContainer.Children.Add(border);
                    _chatHistory.Children.Add(_streamingContainer);
                }
                _streamingTextBox.Text += chunk;
                ScrollToBottom();
            });

            _agent.OnResponse += (msg) => Dispatcher.Invoke(() =>
            {
                if (_streamingTextBox != null)
                {
                    // Streaming bubble already exists — set final text and add feedback buttons
                    _streamingTextBox.Text = msg;
                    TrackMessage("assistant", msg);
                    _lastAssistantResponse = msg;
                    _feedbackMessageIndex++;
                    AddFeedbackButtons(_streamingContainer, msg, _feedbackMessageIndex);
                    _streamingTextBox = null;
                    _streamingContainer = null;
                }
                else
                {
                    AddAssistantMessage(msg);
                }
                // A successful reply means the key works again — drop the auth help cards,
                // then render any support_help actions as buttons under this message.
                HideAuthBanners();
                FlushSupportActionRow();
            });
            _agent.OnError += (msg) => Dispatcher.Invoke(() =>
            {
                _lastApiErrorMessage = RevitMCPBridge.Support.SupportRedaction.MaskAndTruncate(msg, 300);
                _runFailed = true;
                AddErrorMessage(msg); HideProgress(); SetProcessing(false);
            });
            // 401/402 from the chat API: static help card next to the raw error (no network call, sending stays enabled).
            _agent.OnAuthError += (provider) => Dispatcher.Invoke(() =>
            {
                if (provider == "anthropic") ShowAnthropicKeyBanner();
                else if (provider == "bimmonkey") ShowBimMonkeyAuthBanner(401);
            });
            _agent.OnComplete += () => Dispatcher.Invoke(() => { HideProgress(); SetProcessing(false); OnBriefRunComplete(); if (!_runFailed) OnRunCompleteForOnboarding(); });

            // TOKEN USAGE — split input/output display matching 0421h format
            _agent.OnUsage += (inputTokens, outputTokens, cacheRead, cacheCreation) => Dispatcher.Invoke(() =>
            {
                _usageIn = inputTokens; _usageOut = outputTokens; _usageCacheRead = cacheRead; _usageCacheWrite = cacheCreation;
                int totalInput = inputTokens + cacheRead + cacheCreation;
                string inStr  = totalInput   >= 1000 ? $"{totalInput   / 1000}K" : totalInput.ToString();
                string outStr = outputTokens >= 1000 ? $"{outputTokens / 1000}K" : outputTokens.ToString();
                _tokenText.Text = cacheRead > 0
                    ? $"↑ {inStr}  ↓ {outStr}  ⚡{(cacheRead >= 1000 ? $"{cacheRead / 1000}K" : cacheRead.ToString())} cached"
                    : $"↑ {inStr}  ↓ {outStr}";
                var cost = EstimateSessionCost(inputTokens, outputTokens, cacheRead, cacheCreation, _selectedModel);
                if (cost.HasValue && _costText != null)
                    _costText.Text = $"${cost.Value:F2}";
            });

            // LOCAL MODEL event - show when qwen2.5:7b is processing
            _agent.OnLocalModel += (msg) => Dispatcher.Invoke(() => {
                UpdateProgress(msg);
                if (msg.Contains("Processing with local"))
                    _statusText.Text = "Using Local (qwen2.5:7b)";
                else if (msg.Contains("using Anthropic"))
                    _statusText.Text = $"Connected ({GetModelDisplayName(_selectedModel)})";
            });

            // VERIFICATION event - show if commands actually worked
            _agent.OnVerification += (result) => Dispatcher.Invoke(() => {
                if (result != null)
                {
                    if (result.Verified)
                    {
                        if (!string.IsNullOrEmpty(result.Message))
                            AddToolMessage($"✅ Verified: {result.Message}", true);
                    }
                    else
                    {
                        AddToolMessage($"⚠️ Verification failed: {result.Message}", false);
                    }
                }
            });

            // COMPLIANCE REMEDIATION event - track run IDs and detect resolved failures
            _agent.OnComplianceRun += (runId, checks) => HandleComplianceRun(runId, checks);

            // COMPLIANCE NARRATIVE event - auto-save Claude's narrative to the backend run record
            _agent.OnNarrativeReady += (runId, narrative) => PostNarrativeAsync(runId, narrative);

            _statusText.Text = $"Connected ({GetModelDisplayName(_selectedModel)})";

            // Subscription gate (session_start is now fired by AgentCore on first message)
            if (!string.IsNullOrEmpty(_bimMonkeyApiKey))
                _ = CheckSubscriptionAsync();

            // Fetch firm standards in the background — injected into every prompt once loaded
            if (!string.IsNullOrEmpty(_bimMonkeyApiKey))
                _ = FetchFirmStandardsAsync();

            // What the firm has taught us so far — drives the first-open card and the stage nudges (OnboardingNudge.cs)
            if (!string.IsNullOrEmpty(_bimMonkeyApiKey))
                _ = FetchOnboardingStateAsync();

            // Restore learned preferences from last session, then fetch corrections knowledge
            _ = LoadPreferencesAndCorrectionsAsync();

            // Load CAD visual rules quick reference from knowledge file
            LoadCadVisualRulesQuickRef();

            // Proactive prompt timer — checks for new views every 30 seconds
            _proactiveTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(30)
            };
            _proactiveTimer.Tick += (s, e) => CheckForProactivePrompt();
            _proactiveTimer.Start();
        }

        private void CheckForProactivePrompt()
        {
            try
            {
                if (_isProcessing) return;

                var recent = WorkflowObserver.Instance.GetRecentViewCreations(withinMinutes: 15);
                if (!recent.Any()) return;

                // Filter out views we've already prompted about
                var newOnes = recent.Where(r => !_promptedViewKeys.Contains(r.ViewName)).ToList();
                if (!newOnes.Any()) return;

                // Pattern detect: elevation/section + drafting/detail in same window → sheet placement prompt
                var elevations = newOnes.Where(r =>
                    r.ViewType == "Elevation" || r.ViewType == "Section" ||
                    r.ViewName.IndexOf("elevation", StringComparison.OrdinalIgnoreCase) >= 0).ToList();

                var details = newOnes.Where(r =>
                    r.ViewType == "DraftingView" ||
                    r.ViewName.IndexOf("detail", StringComparison.OrdinalIgnoreCase) >= 0).ToList();

                // Also prompt on any cluster of 2+ new views of any type
                bool hasPattern = (elevations.Any() && details.Any()) || newOnes.Count >= 2;
                if (!hasPattern) return;

                // Mark these as prompted so we don't repeat
                foreach (var v in newOnes)
                    _promptedViewKeys.Add(v.ViewName);
                WorkflowObserver.Instance.MarkPrompted(newOnes.Select(v => v.ViewName));

                // Build the proactive message
                var viewList = string.Join(", ", newOnes.Select(v => $"\"{v.ViewName}\""));
                var msg = $"I see you just created {viewList}. Ready to place {(newOnes.Count == 1 ? "it" : "them")} on a sheet?";

                AddAssistantMessage(msg);
            }
            catch { /* never crash the UI */ }
        }

        /// <summary>
        /// Check subscription status via /api/verify. Blocks the send button if expired or cancelled.
        /// Fails open on network error — no BimMonkey key should not block plugin use.
        /// </summary>
        private async Task CheckSubscriptionAsync()
        {
            if (string.IsNullOrEmpty(_bimMonkeyApiKey)) return;
            try
            {
                using (var client = new System.Net.Http.HttpClient())
                {
                    client.DefaultRequestHeaders.Add("Authorization", $"Bearer {_bimMonkeyApiKey}");
                    client.Timeout = TimeSpan.FromSeconds(10);
                    var resp = await RevitMCPBridge.AgentFramework.ApiRetry.GetAsync(client, "https://bimmonkey-production.up.railway.app/api/auth/verify");
                    if (!resp.IsSuccessStatusCode)
                    {
                        // 401/402 from the BIM Monkey API: show the remedy card but keep failing open —
                        // chat talks to api.anthropic.com directly and still works (docs/support-agent.md §3.3).
                        var code = (int)resp.StatusCode;
                        if (code == 401 || code == 402) ShowBimMonkeyAuthBanner(code);
                        return;
                    }

                    var body = await resp.Content.ReadAsStringAsync();
                    var obj = JObject.Parse(body);
                    var status = obj["subscriptionStatus"]?.ToString();

                    // Store first name for greeting — use first word of contactName
                    var contactName = obj["contactName"]?.ToString();
                    if (!string.IsNullOrWhiteSpace(contactName))
                        _userFirstName = contactName.Split(' ')[0];

                    // Block if explicitly expired or cancelled — not on trial or active
                    bool blocked = (status == "expired" || status == "cancelled");

                    if (blocked)
                    {
                        Dispatcher.Invoke(() =>
                        {
                            _subscriptionBlocked = true;
                            _sendButton.IsEnabled = false;
                            _statusText.Text = "Subscription expired";
                            _statusText.Foreground = ChatTheme.ErrorText;
                            ShowSubscriptionBanner();
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                // A Railway failure alone must fail open — chat talks directly to
                // api.anthropic.com and works fine during a backend-only outage.
                if (ex is System.Net.Http.HttpRequestException || ex is TaskCanceledException)
                {
                    if (!await HasInternetConnectivityAsync())
                        ShowOfflineBanner();
                }
                /* other errors fail open */
            }
        }

        /// <summary>
        /// Probe chat's actual dependency (api.anthropic.com). Any HTTP response —
        /// including 4xx — means the network path is up; only connect/DNS/timeout
        /// failures count as offline.
        /// </summary>
        private static async Task<bool> HasInternetConnectivityAsync()
        {
            try
            {
                using (var client = new System.Net.Http.HttpClient())
                {
                    client.Timeout = TimeSpan.FromSeconds(5);
                    await client.GetAsync("https://api.anthropic.com");
                    return true;
                }
            }
            catch { return false; }
        }

        private void ShowSubscriptionBanner()
        {
            var banner = new Border
            {
                Margin = new Thickness(8, 8, 8, 4),
                Padding = new Thickness(14, 12, 14, 12),
                Background = ChatTheme.ErrorBg,
                BorderBrush = new SolidColorBrush(Color.FromRgb(180, 60, 60)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
            };

            var stack = new StackPanel { Orientation = Orientation.Horizontal };

            var msg = new TextBlock
            {
                Text = "Your subscription has expired. ",
                Foreground = ChatTheme.ErrorText,
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var renewBtn = new Button
            {
                Content = "Renew subscription →",
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brushes.White,
                Background = new SolidColorBrush(Color.FromRgb(180, 60, 60)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(220, 80, 80)),
                Padding = new Thickness(10, 4, 10, 4),
                Cursor = System.Windows.Input.Cursors.Hand,
            };
            renewBtn.Click += async (s, e) =>
            {
                try
                {
                    renewBtn.IsEnabled = false;
                    renewBtn.Content = "Opening...";
                    using (var client = new System.Net.Http.HttpClient())
                    {
                        client.DefaultRequestHeaders.Add("Authorization", $"Bearer {_bimMonkeyApiKey}");
                        var payload = new System.Net.Http.StringContent(
                            "{\"plan\":\"beta_monthly\"}",
                            System.Text.Encoding.UTF8, "application/json");
                        var resp = await RevitMCPBridge.AgentFramework.ApiRetry.PostAsync(client,
                            "https://bimmonkey-production.up.railway.app/api/stripe/checkout", payload);
                        var body = await resp.Content.ReadAsStringAsync();
                        var url = JObject.Parse(body)["url"]?.ToString();
                        if (!string.IsNullOrEmpty(url))
                            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
                    }
                }
                catch { }
                finally
                {
                    renewBtn.IsEnabled = true;
                    renewBtn.Content = "Renew subscription →";
                }
            };

            stack.Children.Add(msg);
            stack.Children.Add(renewBtn);
            banner.Child = stack;
            _chatHistory.Children.Insert(0, banner);
        }

        private void ShowOfflineBanner()
        {
            Dispatcher.Invoke(() =>
            {
                if (_isOffline) return;
                _isOffline = true;
                _sendButton.IsEnabled = false;
                _statusText.Text = "No internet";

                var banner = new Border
                {
                    Margin = new Thickness(8, 8, 8, 4),
                    Padding = new Thickness(14, 12, 14, 12),
                    Background = ChatTheme.WarnBg,
                    BorderBrush = ChatTheme.WarnBorder,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                };
                var msg = new TextBlock
                {
                    Text = "No internet connection — Banana Chat requires a connection to work. Revit tools still work normally.",
                    Foreground = ChatTheme.WarnText,
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                };
                banner.Child = msg;
                _offlineBanner = banner;
                _chatHistory.Children.Insert(0, banner);
            });
            StartConnectivityCheck();
        }

        private void HideOfflineBanner()
        {
            _connectivityTimer?.Change(System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite);
            Dispatcher.Invoke(() =>
            {
                _isOffline = false;
                if (_offlineBanner != null)
                {
                    _chatHistory.Children.Remove(_offlineBanner);
                    _offlineBanner = null;
                }
                if (!_subscriptionBlocked && !_updateBlocked) // --- auto-update: keep chat paused while an update is required ---
                {
                    _sendButton.IsEnabled = true;
                    _statusText.Text = $"Connected ({GetModelDisplayName(_selectedModel)})";
                }
            });
        }

        // --- auto-update (docs/plugin-auto-update.md §3.4) — modeled on ShowSubscriptionBanner ---
        private void ShowUpdateBanner(RevitMCPBridge.Update.UpdateOfferedEventArgs offer)
        {
            if (offer == null) return;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    var m = offer.Manifest;
                    var required = offer.Required;
                    if (!required && _updateBannerDismissedVersion == m.Version) return;              // user said "Skip this version"
                    if (!required && _updateBannerHiddenVersion == m.Version) return;                 // user said "Got it" this session
                    if (_updateBanner != null && _updateBannerVersion == m.Version && _updateBannerStaged == offer.AlreadyStaged && _updateBannerFailed == offer.AutoDownloadFailed) return;
                    HideUpdateBanner();

                    var red = new SolidColorBrush(Color.FromRgb(180, 60, 60));
                    var fg = required ? ChatTheme.ErrorText : ChatTheme.WarnText;
                    var banner = new Border
                    {
                        Margin = new Thickness(8, 8, 8, 4),
                        Padding = new Thickness(14, 12, 14, 12),
                        Background = required ? ChatTheme.ErrorBg : ChatTheme.WarnBg,
                        BorderBrush = required ? red : ChatTheme.WarnBorder,
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(6),
                    };
                    var stack = new StackPanel();
                    var msg = new TextBlock
                    {
                        Text = offer.AlreadyStaged
                            ? (offer.DeferredAtLastClose
                                ? $"Update {m.Version} is downloaded and verified, but it was not installed at your last close because another Revit window was still open. Click Restart Revit now to install it this time, or close every Revit window and it installs on the last one."
                                : $"Update {m.Version} downloaded and verified. It installs when you close Revit.")
                            : offer.AutoDownloadFailed
                                ? (offer.AutoDownloadBusy
                                    ? $"Update {m.Version} has not finished downloading yet. Nothing is wrong and you can keep working; it tries again on the next check, or press Try again."
                                    : $"Update {m.Version} could not be downloaded and verified. Try again, or it will retry on the next check.")
                                : required
                                    ? $"Update required. Update {m.Version} is downloading — Banana Chat is paused until it installs when you close Revit."
                                    : $"Update {m.Version} is downloading. It installs when you close Revit.",
                        Foreground = fg,
                        FontSize = 13,
                        FontWeight = required ? FontWeights.SemiBold : FontWeights.Normal,
                        TextWrapping = TextWrapping.Wrap,
                    };
                    stack.Children.Add(msg);
                    if (!string.IsNullOrWhiteSpace(m.Notes))
                        stack.Children.Add(new TextBlock { Text = m.Notes, Foreground = fg, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });

                    var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
                    var progress = new TextBlock { Foreground = fg, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0), TextWrapping = TextWrapping.Wrap };

                    if (!offer.AlreadyStaged && offer.AutoDownloadFailed && !string.IsNullOrEmpty(offer.DownloadUrl))
                    {
                        var download = MakeUpdateButton("Try again", required ? red : ChatTheme.Neutral, true);
                        download.Click += async (s, e) =>
                        {
                            download.IsEnabled = false;
                            progress.Text = "Downloading… 0%";
                            var prog = new Progress<double>(p => progress.Text = $"Downloading… {(int)(p * 100)}%");
                            bool ok = false;
                            try { ok = await RevitMCPBridge.Update.UpdateService.Instance.DownloadAsync(m, offer.DownloadUrl, prog); }
                            catch { ok = false; }
                            if (ok)
                            {
                                msg.Text = $"Update {m.Version} downloaded and verified. It installs when you close Revit.";
                                progress.Text = "";
                                buttons.Children.Remove(download);
                                _updateBannerStaged = true;
                            }
                            else
                            {
                                progress.Text = "The download could not be verified, so nothing was installed. Please try again later.";
                                download.IsEnabled = true;
                            }
                        };
                        buttons.Children.Add(download);
                    }
                    if (offer.AlreadyStaged)
                    {
                        // 2026-11-17 (Barrett): 4 of his last 7 closes never reached the shutdown hook, so a downloaded build
                        // sat for days. This starts the installer now (it waits up to ten minutes for Revit to exit) and then
                        // asks Revit to exit through its own command, which is the one path that always runs the hook.
                        var now = MakeUpdateButton("Restart Revit now", required ? red : ChatTheme.Neutral, true);
                        now.Click += (s, e) =>
                        {
                            now.IsEnabled = false;
                            string r;
                            try { r = RevitMCPBridge.Update.UpdateService.Instance.TryLaunchPendingNow(); } catch { r = "error"; }
                            switch (r)
                            {
                                case "launched":
                                    progress.Text = "Installing as soon as Revit closes. Save when Revit asks.";
                                    if (!RequestRevitExit()) progress.Text = "The installer is waiting. Close Revit now (File, Exit) and it installs.";
                                    break;
                                case "deferred":
                                    {
                                        var who = RevitMCPBridge.Update.UpdateService.Instance.LastDeferBlockers;
                                        var title = (who ?? "").Split('\'').Skip(1).FirstOrDefault();
                                        progress.Text = string.IsNullOrWhiteSpace(title)
                                            ? "Close the other Revit window first, then click again."
                                            : $"Close the other Revit window first (\"{title}\"), then click again.";
                                    }
                                    now.IsEnabled = true;
                                    break;
                                case "busy":
                                    progress.Text = "The installer is already running. Close Revit and it installs.";
                                    break;
                                default:
                                    progress.Text = "Could not start the installer; it will try again when Revit closes.";
                                    break;
                            }
                        };
                        buttons.Children.Add(now);
                    }
                    if (!required)
                    {
                        // 2026-11-09 (Barrett): the banner had no way to be put away. "Got it" hides it for the rest of
                        // this Revit session; the download and the install-on-close are unaffected. Not persisted: if the
                        // update is still pending at the next start, the banner returns, which is the right reminder.
                        var gotIt = MakeUpdateButton("Got it", ChatTheme.Neutral, true);
                        gotIt.Click += (s, e) =>
                        {
                            _updateBannerHiddenVersion = m.Version;
                            HideUpdateBanner();
                        };
                        buttons.Children.Add(gotIt);
                    }
                    {
                        var notesUrl = string.IsNullOrEmpty(m.NotesUrl) ? "https://bimmonkey.ai/release-notes.html" : m.NotesUrl;
                        var notes = MakeUpdateButton("What's new", ChatTheme.Neutral, false);
                        notes.Click += (s, e) =>
                        {
                            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(notesUrl) { UseShellExecute = true }); }
                            catch { }
                        };
                        buttons.Children.Add(notes);
                    }
                    if (!required)
                    {
                        // Persisted: later checks stay quiet about this version. A staged installer still
                        // applies on close only if the user never skipped (TryLaunchPendingOnShutdown reads state).
                        var skip = MakeUpdateButton("Skip this version", ChatTheme.Neutral, false);
                        skip.Click += (s, e) =>
                        {
                            _updateBannerDismissedVersion = m.Version;
                            RevitMCPBridge.Update.UpdateService.Instance.SkipVersion(m.Version);
                            HideUpdateBanner();
                        };
                        buttons.Children.Add(skip);
                    }
                    buttons.Children.Add(progress);
                    stack.Children.Add(buttons);
                    banner.Child = stack;

                    _updateBanner = banner;
                    _updateBannerVersion = m.Version;
                    _updateBannerStaged = offer.AlreadyStaged;
                    _updateBannerFailed = offer.AutoDownloadFailed;
                    (_bannerHost ?? (Panel)_chatHistory).Children.Insert(0, banner);

                    if (required && !_updateBlocked)
                    {
                        _updateBlocked = true;
                        if (_inputTextBox != null) _inputTextBox.IsEnabled = false;
                        if (_sendButton != null) _sendButton.IsEnabled = false;
                        if (_statusText != null) _statusText.Text = "Update required";
                    }
                }
                catch (Exception ex) { Serilog.Log.Warning(ex, "[Update] banner failed"); }
            }));
        }

        /// <summary>Asks Revit to exit through its own Exit command (save prompts included). False if that could not be posted.</summary>
        private bool RequestRevitExit()
        {
            try
            {
                var app = _uiApp ?? RevitMCPBridgeApp.GetUIApplication();
                if (app == null) return false;
                var id = RevitCommandId.LookupPostableCommandId(PostableCommand.ExitRevit);
                if (id == null || !app.CanPostCommand(id)) return false;
                app.PostCommand(id);
                TelemetryService.Track(_bimMonkeyApiKey, "update_restart_requested", metadata: new { via = "banner" });
                return true;
            }
            catch (Exception ex) { Serilog.Log.Warning(ex, "[Update] could not post ExitRevit"); return false; }
        }

        private void HideUpdateBanner()
        {
            if (_updateBanner == null) return;
            _bannerHost?.Children.Remove(_updateBanner);
            _chatHistory.Children.Remove(_updateBanner); // no-op unless an old-style insert happened
            _updateBanner = null;
            _updateBannerVersion = null;
            _updateBannerStaged = false;
            _updateBannerFailed = false;
        }

        private static Button MakeUpdateButton(string text, Brush background, bool primary)
        {
            return new Button
            {
                Content = text,
                FontSize = 12,
                FontWeight = primary ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = Brushes.White,
                Background = background,
                BorderBrush = background,
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 0, 6, 0),
                Cursor = System.Windows.Input.Cursors.Hand,
            };
        }
        // --- end auto-update ---

        // --- onboarding card + stage nudges (OnboardingNudge.cs) ---
        private async Task FetchOnboardingStateAsync()
        {
            if (string.IsNullOrEmpty(_bimMonkeyApiKey)) return;
            try
            {
                using (var client = new System.Net.Http.HttpClient())
                {
                    client.DefaultRequestHeaders.Add("Authorization", $"Bearer {_bimMonkeyApiKey}");
                    RevitMCPBridge.AgentFramework.PluginIdentity.Stamp(client.DefaultRequestHeaders);
                    client.Timeout = TimeSpan.FromSeconds(10);
                    var resp = await RevitMCPBridge.AgentFramework.ApiRetry.GetAsync(client, "https://bimmonkey-production.up.railway.app/api/plugin/onboarding-state");
                    if (!resp.IsSuccessStatusCode) return;
                    var obj = JObject.Parse(await resp.Content.ReadAsStringAsync());
                    var state = new OnboardingState
                    {
                        FirmName = obj["firmName"]?.ToString(),
                        Uploads = obj["uploads"]?.ToObject<int>() ?? 0,
                        StandardsChars = obj["standardsChars"]?.ToObject<int>() ?? 0,
                        Corrections = obj["corrections"]?.ToObject<int>() ?? 0,
                        Rules = obj["rules"]?.ToObject<int>() ?? 0,
                        Runs = obj["runs"]?.ToObject<int>() ?? 0,
                    };
                    _onboardingState = state;
                    var stage = OnboardingNudge.StageOf(state);
                    var card = OnboardingNudge.CardText(state);
                    var next = OnboardingNudge.NextStepText(state);
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        try
                        {
                            if (card != null) ShowOnboardingCard(card);
                            if (next != null) AddSystemMessage(next);
                        }
                        catch { }
                    }));
                    TelemetryService.Track(_bimMonkeyApiKey, "onboarding_state", metadata: new { stage = stage.ToString(), uploads = state.Uploads, standards_chars = state.StandardsChars, corrections = state.Corrections, rules = state.Rules, runs = state.Runs, card = card != null, next_step = next != null });
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AgentChatPanel] onboarding state: {ex.Message}");
            }
        }

        /// <summary>The card above the input: how it learns, and the firm's own rule count. Stays until the first correction or "Got it".</summary>
        private void ShowOnboardingCard(string text)
        {
            if (_onboardingCardHidden) return;
            HideOnboardingCard();
            var lines = text.Split('\n');
            var card = new Border
            {
                Margin = new Thickness(8, 4, 8, 4),
                Padding = new Thickness(14, 12, 14, 12),
                Background = ChatTheme.SuccessBg,
                BorderBrush = ChatTheme.SuccessBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
            };
            var stack = new StackPanel();
            for (int i = 0; i < lines.Length; i++)
            {
                stack.Children.Add(new TextBlock
                {
                    Text = lines[i],
                    Foreground = ChatTheme.SuccessText,
                    FontSize = i == 0 ? 13 : 12,
                    FontWeight = i == 0 ? FontWeights.SemiBold : FontWeights.Normal,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, i == 0 ? 0 : 4, 0, 0),
                });
            }
            // Starter tasks: one click sends a first request, so nobody has to invent one
            var starters = OnboardingNudge.StarterTasks(_onboardingState);
            if (starters.Length > 0)
            {
                stack.Children.Add(new TextBlock
                {
                    Text = "Or start with one of these. They only read the model.",
                    Foreground = ChatTheme.SuccessText,
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 8, 0, 0),
                });
                var starterRow = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
                foreach (var task in starters)
                {
                    var captured = task;
                    var btn = MakeUpdateButton(captured.Label, ChatTheme.Neutral, false);
                    btn.Margin = new Thickness(0, 4, 6, 0);
                    btn.ToolTip = captured.Prompt;
                    btn.Click += async (s, e) =>
                    {
                        if (_isProcessing || _inputTextBox == null) return;
                        TelemetryService.Track(_bimMonkeyApiKey, "onboarding_nudge", metadata: new { kind = "starter_task", task = captured.Id });
                        _inputTextBox.Text = captured.Prompt;
                        await SendMessage();
                    };
                    starterRow.Children.Add(btn);
                }
                stack.Children.Add(starterRow);
            }
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
            var gotIt = MakeUpdateButton("Got it", ChatTheme.Neutral, false);
            gotIt.Click += (s, e) => { _onboardingCardHidden = true; HideOnboardingCard(); TelemetryService.Track(_bimMonkeyApiKey, "onboarding_nudge", metadata: new { kind = "card_dismissed" }); };
            buttons.Children.Add(gotIt);
            stack.Children.Add(buttons);
            card.Child = stack;
            _onboardingCard = card;
            (_bannerHost ?? (Panel)_chatHistory).Children.Add(card);
            TelemetryService.Track(_bimMonkeyApiKey, "onboarding_nudge", metadata: new { kind = "card_shown" });
        }

        private void HideOnboardingCard()
        {
            if (_onboardingCard == null) return;
            _bannerHost?.Children.Remove(_onboardingCard);
            _chatHistory?.Children.Remove(_onboardingCard);
            _onboardingCard = null;
        }

        /// <summary>After each completed run: the once-per-session "was everything right?" line for a firm that never corrects.</summary>
        private void OnRunCompleteForOnboarding()
        {
            try
            {
                _runsThisSession++;
                if (OnboardingNudge.ShouldAskAfterRun(_onboardingState, _runsThisSession)) AskWasThatRight();
                var text = OnboardingNudge.AfterRunText(_onboardingState, _runsThisSession);
                if (text == null) return;
                AddSystemMessage(text);
                TelemetryService.Track(_bimMonkeyApiKey, "onboarding_nudge", metadata: new { kind = "after_run", runs_session = _runsThisSession, runs_total = _onboardingState?.Runs ?? 0 });
            }
            catch { }
        }

        /// <summary>
        /// "Was that right?" under a finished run, until the firm's first correction. "No, fix it" puts the opening of a
        /// correction in the send box; the user finishes the sentence and the existing correction flow stores the rule.
        /// </summary>
        private void AskWasThatRight()
        {
            var run = _runsThisSession;
            TelemetryService.Track(_bimMonkeyApiKey, "onboarding_nudge", metadata: new { kind = "ask_shown", runs_session = run });
            AddConfirmMessage(OnboardingNudge.AskText,
                (OnboardingNudge.AskYesLabel, () =>
                {
                    TelemetryService.Track(_bimMonkeyApiKey, "onboarding_nudge", metadata: new { kind = "ask_yes", runs_session = run });
                    AddSystemMessage(OnboardingNudge.AskYesReply);
                    return Task.CompletedTask;
                }),
                (OnboardingNudge.AskNoLabel, () =>
                {
                    TelemetryService.Track(_bimMonkeyApiKey, "onboarding_nudge", metadata: new { kind = "ask_no", runs_session = run });
                    if (_inputTextBox != null)
                    {
                        _inputTextBox.Text = OnboardingNudge.FixPrefill;
                        _inputTextBox.Focus();
                        _inputTextBox.CaretIndex = _inputTextBox.Text.Length;
                    }
                    return Task.CompletedTask;
                }));
        }

        /// <summary>A correction was stored this session: say it was kept, count it, and retire the card.</summary>
        private void OnCorrectionStoredForOnboarding()
        {
            try
            {
                var wasLearning = _onboardingState != null && OnboardingNudge.StageOf(_onboardingState) == OnboardingStage.Learning;
                if (_onboardingState == null) _onboardingState = new OnboardingState();
                _onboardingState.Corrections++;
                var text = OnboardingNudge.KeptText(_onboardingState, _onboardingState.Rules > 0 ? _onboardingState.Rules : _onboardingState.Corrections);
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        HideOnboardingCard();
                        if (!wasLearning) AddSystemMessage(text);
                    }
                    catch { }
                }));
                if (!wasLearning) TelemetryService.Track(_bimMonkeyApiKey, "onboarding_nudge", metadata: new { kind = "kept", corrections = _onboardingState.Corrections });
            }
            catch { }
        }
        // --- end onboarding ---

        // --- support agent (docs/support-agent.md §3.3) ---
        // ---- Publish from Revit (2026-11-25). Pure parts in PublishSet.cs; this is the Revit + network glue. ----
        private const string PublishSetUrl = "https://bimmonkey-production.up.railway.app/api/plugin/publish-set";
        private const string CollaboratorsUrl = "https://bimmonkey-production.up.railway.app/api/projects/collaborators";

        private void Say(string text)
        {
            if (Dispatcher.CheckAccess()) AddSystemMessage(text);
            else Dispatcher.Invoke(() => AddSystemMessage(text));
        }

        private async Task<string> HandlePublishSetAsync(JObject parameters)
        {
            string parseError;
            var req = RevitMCPBridge2026.AgentFramework.PublishSet.Parse(parameters, out parseError);
            if (req == null) return JsonConvert.SerializeObject(new { success = false, error = parseError });
            if (string.IsNullOrEmpty(_bimMonkeyApiKey))
                return JsonConvert.SerializeObject(new { success = false, error = "No BIM Monkey API key is set in this plugin; add it in Settings before publishing." });

            // 1. the sheets that exist in the active document
            List<RevitMCPBridge2026.AgentFramework.SheetMatch> matched;
            List<string> missing;
            try
            {
                var sheetsJson = await ExecuteMCPWithRetryAsync("getAllSheets", new JObject());
                var sheets = JObject.Parse(sheetsJson);
                var list = (sheets["sheets"] ?? sheets["result"]?["sheets"] ?? sheets["result"]) as JArray;
                if (list == null) return JsonConvert.SerializeObject(new { success = false, error = "Could not read the sheet list from Revit. Is a project open?" });
                RevitMCPBridge2026.AgentFramework.PublishSet.ResolveSheets(list.OfType<JObject>(), req.SheetNumbers, out matched, out missing);
            }
            catch (Exception ex) { return JsonConvert.SerializeObject(new { success = false, error = "Could not read the sheets: " + ex.Message }); }
            if (matched.Count == 0)
                return JsonConvert.SerializeObject(new { success = false, error = "None of the requested sheets exist in this model" + (missing.Count > 0 ? ": " + string.Join(", ", missing) : "") + ". Call getAllSheets and ask the user which sheets to publish." });

            var token = RevitMCPBridge2026.AgentFramework.PublishSet.ConfirmToken(req.ProjectName, matched.Select(m => m.Number), req.Collaborators.Select(c => c.Email), req.AddToLibrary);

            // 2. preview unless the user already approved exactly this set
            if (!req.Confirm || !string.Equals(req.ConfirmToken, token, StringComparison.OrdinalIgnoreCase))
            {
                TelemetryService.Track(_bimMonkeyApiKey, "publish_set", toolName: "publishSet",
                    metadata: new { stage = "preview", sheets = matched.Count, missing = missing.Count, collaborators = req.Collaborators.Count, add_to_library = req.AddToLibrary, stale_token = req.Confirm });
                return JsonConvert.SerializeObject(new
                {
                    success = true, needsConfirmation = true, confirmToken = token, sheets = matched.Count, missing,
                    preview = RevitMCPBridge2026.AgentFramework.PublishSet.PreviewText(req, matched, missing, token),
                });
            }

            // 3. export (one PDF per sheet; Revit 2026 cannot combine) and upload
            var sw = System.Diagnostics.Stopwatch.StartNew();
            string tempDir = Path.Combine(Path.GetTempPath(), "BimMonkeyPublish", Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(tempDir);
                Say($"Publishing {matched.Count} sheet(s) of \"{req.ProjectName}\": exporting PDFs…");
                var ids = new JArray(); foreach (var m in matched) ids.Add(m.Id);
                var exportJson = await ExecuteMCPWithRetryAsync("exportSheetsToPDF", new JObject
                {
                    ["sheetIds"] = ids, ["outputFolder"] = tempDir, ["fileName"] = "{SheetNumber} - {SheetName}", ["combineIntoSingle"] = false
                });
                var export = JObject.Parse(exportJson);
                if (export["success"]?.ToObject<bool>() != true)
                {
                    TelemetryService.Track(_bimMonkeyApiKey, "publish_set", toolName: "publishSet", success: false, durationMs: sw.ElapsedMilliseconds,
                        metadata: new { stage = "failed", at = "export", sheets = matched.Count });
                    return JsonConvert.SerializeObject(new { success = false, error = "PDF export failed: " + (export["error"]?.ToString() ?? "unknown") + ". Nothing was published." });
                }
                var files = RevitMCPBridge2026.AgentFramework.PublishSet.OrderExportedFiles((export["exportedFiles"] as JArray)?.OfType<JObject>(), matched)
                    .Select(f => f["fullPath"]?.ToString()).Where(p => !string.IsNullOrEmpty(p) && File.Exists(p)).ToList();
                var exportFailed = (export["failedSheets"] as JArray)?.Select(f => (f["sheetNumber"] ?? f)?.ToString()).Where(x => !string.IsNullOrEmpty(x)).ToList() ?? new List<string>();
                if (files.Count == 0)
                {
                    TelemetryService.Track(_bimMonkeyApiKey, "publish_set", toolName: "publishSet", success: false, durationMs: sw.ElapsedMilliseconds,
                        metadata: new { stage = "failed", at = "export_empty", sheets = matched.Count });
                    return JsonConvert.SerializeObject(new { success = false, error = "Revit exported no PDF files. Nothing was published." });
                }

                Say($"Uploading {files.Count} PDF(s) to BIM Monkey…");
                using (var client = new System.Net.Http.HttpClient())
                {
                    client.DefaultRequestHeaders.Add("Authorization", $"Bearer {_bimMonkeyApiKey}");
                    RevitMCPBridge.AgentFramework.PluginIdentity.Stamp(client.DefaultRequestHeaders);
                    client.Timeout = TimeSpan.FromMinutes(10);
                    var form = new System.Net.Http.MultipartFormDataContent();
                    foreach (var path in files)
                    {
                        form.Add(new System.Net.Http.ByteArrayContent(File.ReadAllBytes(path))
                        {
                            Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/pdf") }
                        }, "files", Path.GetFileName(path));
                    }
                    form.Add(new System.Net.Http.StringContent(req.ProjectName), "projectName");
                    if (req.Label != null) form.Add(new System.Net.Http.StringContent(req.Label), "label");
                    form.Add(new System.Net.Http.StringContent(JsonConvert.SerializeObject(req.Notes)), "notes");
                    form.Add(new System.Net.Http.StringContent(JsonConvert.SerializeObject(req.Collaborators.Select(c => new { name = c.Name, email = c.Email }))), "collaborators");
                    form.Add(new System.Net.Http.StringContent(JsonConvert.SerializeObject(matched.Select(m => m.Number))), "sheetNumbers");
                    form.Add(new System.Net.Http.StringContent(req.Notify ? "true" : "false"), "notify");
                    form.Add(new System.Net.Http.StringContent(req.AddToLibrary ? "true" : "false"), "addToLibrary");
                    var resp = await RevitMCPBridge.AgentFramework.ApiRetry.PostAsync(client, PublishSetUrl, form);
                    var body = await resp.Content.ReadAsStringAsync();
                    JObject server = null; try { server = JObject.Parse(body); } catch { }
                    if (!resp.IsSuccessStatusCode)
                    {
                        TelemetryService.Track(_bimMonkeyApiKey, "publish_set", toolName: "publishSet", success: false, durationMs: sw.ElapsedMilliseconds,
                            metadata: new { stage = "failed", at = "upload", status = (int)resp.StatusCode, files = files.Count });
                        var err = server?["error"]?.ToString() ?? body;
                        return JsonConvert.SerializeObject(new { success = false, error = $"BIM Monkey did not accept the set ({(int)resp.StatusCode}): {err}. Nothing was published." });
                    }
                    var skipped = missing.Concat(exportFailed).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    var text = RevitMCPBridge2026.AgentFramework.PublishSet.ResultText(server, files.Count, skipped);
                    Say(text);
                    TelemetryService.Track(_bimMonkeyApiKey, "publish_set", toolName: "publishSet", success: true, durationMs: sw.ElapsedMilliseconds,
                        metadata: new { stage = "uploaded", sheets = matched.Count, files = files.Count, skipped = skipped.Count, collaborators = req.Collaborators.Count, notify = req.Notify, add_to_library = req.AddToLibrary, job_id = server?["jobId"]?.ToString(), planned_issue = server?["plannedIssueNumber"]?.ToString() });
                    return JsonConvert.SerializeObject(new
                    {
                        success = true, published = false, uploaded = files.Count, skipped,
                        jobId = server?["jobId"], plannedIssueNumber = server?["plannedIssueNumber"], collaborators = server?["collaborators"],
                        message = text + " Tell the user exactly this; do not claim the set is published or the emails are sent until the Inbox says so.",
                    });
                }
            }
            catch (Exception ex)
            {
                TelemetryService.Track(_bimMonkeyApiKey, "publish_set", toolName: "publishSet", success: false, durationMs: sw.ElapsedMilliseconds,
                    metadata: new { stage = "failed", at = "exception", error = ex.Message.Length > 160 ? ex.Message.Substring(0, 160) : ex.Message });
                return JsonConvert.SerializeObject(new { success = false, error = "Publish failed: " + ex.Message + ". Nothing was published." });
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        }

        private const string CollaboratorQuestionsUrl = "https://bimmonkey-production.up.railway.app/api/projects/collaborator-questions";

        /// <summary>What collaborators asked on the firm's shared sets (Eric 11/25: "I don't want to have to go into the web app to read").</summary>
        /// <summary>Sets other firms shared with this firm (Eric 11/25): list/read, and ask the set. Read-only; everything goes through the sender's share link server-side.</summary>
        private async Task<string> HandleReceivedSetsAsync(string methodName, JObject parameters)
        {
            if (string.IsNullOrEmpty(_bimMonkeyApiKey)) return JsonConvert.SerializeObject(new { success = false, error = "No BIM Monkey API key is set in this plugin." });
            try
            {
                using (var client = new System.Net.Http.HttpClient())
                {
                    client.DefaultRequestHeaders.Add("Authorization", $"Bearer {_bimMonkeyApiKey}");
                    RevitMCPBridge.AgentFramework.PluginIdentity.Stamp(client.DefaultRequestHeaders);
                    client.Timeout = TimeSpan.FromSeconds(40);
                    const string baseUrl = "https://bimmonkey-production.up.railway.app/api/received-sets";
                    System.Net.Http.HttpResponseMessage resp;
                    if (methodName == "askReceivedSet")
                    {
                        var id = parameters?["id"]?.Type == JTokenType.Integer ? parameters["id"].Value<long>() : 0;
                        var q = parameters?["question"]?.ToString()?.Trim();
                        if (id <= 0 || string.IsNullOrEmpty(q)) return JsonConvert.SerializeObject(new { success = false, error = "id and question are required" });
                        var payload = new System.Net.Http.StringContent(JsonConvert.SerializeObject(new { question = q }), System.Text.Encoding.UTF8, "application/json");
                        resp = await RevitMCPBridge.AgentFramework.ApiRetry.PostAsync(client, $"{baseUrl}/{id}/ask", payload);
                    }
                    else
                    {
                        var id = parameters?["id"]?.Type == JTokenType.Integer ? parameters["id"].Value<long>() : 0;
                        resp = await RevitMCPBridge.AgentFramework.ApiRetry.GetAsync(client, id > 0 ? $"{baseUrl}/{id}" : baseUrl);
                    }
                    var body = await resp.Content.ReadAsStringAsync();
                    TelemetryService.Track(_bimMonkeyApiKey, "tool_call", toolName: methodName, success: resp.IsSuccessStatusCode);
                    if (!resp.IsSuccessStatusCode) { JObject e = null; try { e = JObject.Parse(body); } catch { } return JsonConvert.SerializeObject(new { success = false, error = e?["error"]?.ToString() ?? $"HTTP {(int)resp.StatusCode}" }); }
                    var j = JObject.Parse(body); j["success"] = true; return j.ToString(Formatting.None);
                }
            }
            catch (Exception ex) { return JsonConvert.SerializeObject(new { success = false, error = ex.Message }); }
        }

        /// <summary>Invite after the fact (the publishSet tool invites at publish time). Confirm-first: it emails someone outside the firm.</summary>
        private async Task<string> HandleInviteCollaboratorAsync(JObject parameters)
        {
            if (string.IsNullOrEmpty(_bimMonkeyApiKey)) return JsonConvert.SerializeObject(new { success = false, error = "No BIM Monkey API key is set in this plugin." });
            var project = parameters?["projectName"]?.ToString()?.Trim();
            var name = parameters?["name"]?.ToString()?.Trim();
            var email = parameters?["email"]?.ToString()?.Trim().ToLowerInvariant();
            var confirm = parameters?["confirm"]?.Type == JTokenType.Boolean && parameters["confirm"].Value<bool>();
            if (string.IsNullOrEmpty(project) || string.IsNullOrEmpty(email) || !System.Text.RegularExpressions.Regex.IsMatch(email, @"^[^@\s]+@[^@\s]+\.[^@\s]+$"))
                return JsonConvert.SerializeObject(new { success = false, error = "projectName and a valid email are required; ask the user for the exact address." });
            if (string.IsNullOrEmpty(name)) name = email.Split('@')[0];
            if (!confirm)
                return JsonConvert.SerializeObject(new { success = true, needsConfirmation = true,
                    preview = $"INVITE PREVIEW — nothing sent yet.\n{name} <{email}> will be emailed a personal link to the issued set(s) of \"{project}\": the published sheets, a vector PDF download, and a question box answered only from those sheets. They see nothing else. Show this to the user and wait for an explicit yes, then call inviteCollaborator again with confirm=true." });
            try
            {
                using (var client = new System.Net.Http.HttpClient())
                {
                    client.DefaultRequestHeaders.Add("Authorization", $"Bearer {_bimMonkeyApiKey}");
                    RevitMCPBridge.AgentFramework.PluginIdentity.Stamp(client.DefaultRequestHeaders);
                    client.Timeout = TimeSpan.FromSeconds(20);
                    var payload = new System.Net.Http.StringContent(JsonConvert.SerializeObject(new { project, name, email }), System.Text.Encoding.UTF8, "application/json");
                    var resp = await RevitMCPBridge.AgentFramework.ApiRetry.PostAsync(client, CollaboratorsUrl, payload);
                    var body = await resp.Content.ReadAsStringAsync();
                    TelemetryService.Track(_bimMonkeyApiKey, "tool_call", toolName: "inviteCollaborator", success: resp.IsSuccessStatusCode, metadata: new { project });
                    if (!resp.IsSuccessStatusCode) { JObject e = null; try { e = JObject.Parse(body); } catch { } return JsonConvert.SerializeObject(new { success = false, error = e?["error"]?.ToString() ?? $"Invite failed ({(int)resp.StatusCode})" }); }
                    var j = JObject.Parse(body);
                    var emailed = j["emailed"]?.Value<bool>() == true;
                    Say($"{name} invited to \"{project}\"" + (emailed ? " and emailed their link." : " (no email went out; give them the link)."));
                    return JsonConvert.SerializeObject(new { success = true, collaborator = j["collaborator"], url = j["url"], emailed, reinvited = j["reinvited"], seats = j["seats"],
                        message = $"{name} {(j["reinvited"]?.Value<bool>() == true ? "re-invited" : "invited")} to \"{project}\"{(emailed ? " and emailed their link." : "; no email went out, give them the link.")}" });
                }
            }
            catch (Exception ex) { return JsonConvert.SerializeObject(new { success = false, error = ex.Message }); }
        }

        private async Task<string> HandleCollaboratorQuestionsAsync(JObject parameters)
        {
            if (string.IsNullOrEmpty(_bimMonkeyApiKey)) return JsonConvert.SerializeObject(new { success = false, error = "No BIM Monkey API key is set in this plugin." });
            var project = parameters?["projectName"]?.ToString()?.Trim();
            var unansweredOnly = parameters?["unansweredOnly"]?.Type == JTokenType.Boolean && parameters["unansweredOnly"].Value<bool>();
            try
            {
                using (var client = new System.Net.Http.HttpClient())
                {
                    client.DefaultRequestHeaders.Add("Authorization", $"Bearer {_bimMonkeyApiKey}");
                    RevitMCPBridge.AgentFramework.PluginIdentity.Stamp(client.DefaultRequestHeaders);
                    client.Timeout = TimeSpan.FromSeconds(20);
                    var url = CollaboratorQuestionsUrl + (string.IsNullOrEmpty(project) ? "" : "?project=" + Uri.EscapeDataString(project));
                    var resp = await RevitMCPBridge.AgentFramework.ApiRetry.GetAsync(client, url);
                    var body = await resp.Content.ReadAsStringAsync();
                    if (!resp.IsSuccessStatusCode) return JsonConvert.SerializeObject(new { success = false, error = $"Could not read collaborator questions ({(int)resp.StatusCode}): {body}" });
                    var rows = ((JObject.Parse(body)["questions"] as JArray) ?? new JArray()).OfType<JObject>()
                        .Where(q => !unansweredOnly || q["architect_answer"] == null || q["architect_answer"].Type == JTokenType.Null)
                        .Select(q => new
                        {
                            id = q["id"], project = q["project_name"]?.ToString(), collaborator = q["name"]?.ToString(), email = q["email"]?.ToString(),
                            askedAt = q["created_at"]?.ToString(), question = q["question"]?.ToString(), bananaChatAnswer = q["answer"]?.ToString(),
                            architectAnswer = q["architect_answer"]?.Type == JTokenType.Null ? null : q["architect_answer"]?.ToString(),
                            status = q["architect_answer"] != null && q["architect_answer"].Type != JTokenType.Null ? "answered by the architect"
                                   : System.Text.RegularExpressions.Regex.IsMatch(q["answer"]?.ToString() ?? "", "does not show that", System.Text.RegularExpressions.RegexOptions.IgnoreCase) ? "needs the architect" : "answered from the set",
                        }).ToList();
                    TelemetryService.Track(_bimMonkeyApiKey, "tool_call", toolName: "getCollaboratorQuestions", metadata: new { count = rows.Count, project });
                    if (rows.Count == 0) return JsonConvert.SerializeObject(new { success = true, questions = rows, message = string.IsNullOrEmpty(project) ? "No collaborator questions yet. They appear once someone with a share link asks the set." : $"No collaborator questions on \"{project}\" yet." });
                    return JsonConvert.SerializeObject(new { success = true, questions = rows, needsArchitect = rows.Count(r => r.status == "needs the architect") });
                }
            }
            catch (Exception ex) { return JsonConvert.SerializeObject(new { success = false, error = ex.Message }); }
        }

        /// <summary>The architect's answer on the set — confirm-first, because it emails someone outside the firm.</summary>
        private async Task<string> HandleAnswerCollaboratorQuestionAsync(JObject parameters)
        {
            if (string.IsNullOrEmpty(_bimMonkeyApiKey)) return JsonConvert.SerializeObject(new { success = false, error = "No BIM Monkey API key is set in this plugin." });
            var id = parameters?["id"]?.Type == JTokenType.Integer ? parameters["id"].Value<long>() : 0;
            var answer = parameters?["answer"]?.ToString()?.Trim();
            var confirm = parameters?["confirm"]?.Type == JTokenType.Boolean && parameters["confirm"].Value<bool>();
            if (id <= 0 || string.IsNullOrEmpty(answer)) return JsonConvert.SerializeObject(new { success = false, error = "id and answer are required" });
            if (!confirm)
                return JsonConvert.SerializeObject(new { success = true, needsConfirmation = true, id, answer,
                    preview = $"ANSWER PREVIEW — nothing sent yet. This answer will be posted on the collaborator's page for question #{id} and emailed to them:\n\n\"{answer}\"\n\nShow this to the user and wait for an explicit yes, then call answerCollaboratorQuestion again with confirm=true." });
            try
            {
                using (var client = new System.Net.Http.HttpClient())
                {
                    client.DefaultRequestHeaders.Add("Authorization", $"Bearer {_bimMonkeyApiKey}");
                    RevitMCPBridge.AgentFramework.PluginIdentity.Stamp(client.DefaultRequestHeaders);
                    client.Timeout = TimeSpan.FromSeconds(20);
                    var payload = new System.Net.Http.StringContent(JsonConvert.SerializeObject(new { answer }), System.Text.Encoding.UTF8, "application/json");
                    var resp = await RevitMCPBridge.AgentFramework.ApiRetry.PostAsync(client, $"{CollaboratorQuestionsUrl}/{id}/answer", payload);
                    var body = await resp.Content.ReadAsStringAsync();
                    TelemetryService.Track(_bimMonkeyApiKey, "tool_call", toolName: "answerCollaboratorQuestion", success: resp.IsSuccessStatusCode, metadata: new { id });
                    if (!resp.IsSuccessStatusCode) return JsonConvert.SerializeObject(new { success = false, error = $"Could not post the answer ({(int)resp.StatusCode}): {body}" });
                    var j = JObject.Parse(body);
                    Say($"Answer posted on the set for question #{id}" + (j["emailed"]?.Value<bool>() == true ? " and emailed to the collaborator." : "."));
                    return JsonConvert.SerializeObject(new { success = true, id, emailed = j["emailed"], message = "Posted on the set" + (j["emailed"]?.Value<bool>() == true ? " and emailed to them." : " (no email went out).") });
                }
            }
            catch (Exception ex) { return JsonConvert.SerializeObject(new { success = false, error = ex.Message }); }
        }

        private async Task<string> HandleRevokeCollaboratorAsync(JObject parameters)
        {
            var project = parameters?["projectName"]?.ToString()?.Trim();
            var email = parameters?["email"]?.ToString()?.Trim().ToLowerInvariant();
            var confirm = parameters?["confirm"]?.Type == JTokenType.Boolean && parameters["confirm"].Value<bool>();
            if (string.IsNullOrEmpty(project)) return JsonConvert.SerializeObject(new { success = false, error = "projectName is required" });
            if (string.IsNullOrEmpty(_bimMonkeyApiKey)) return JsonConvert.SerializeObject(new { success = false, error = "No BIM Monkey API key is set in this plugin." });
            try
            {
                using (var client = new System.Net.Http.HttpClient())
                {
                    client.DefaultRequestHeaders.Add("Authorization", $"Bearer {_bimMonkeyApiKey}");
                    RevitMCPBridge.AgentFramework.PluginIdentity.Stamp(client.DefaultRequestHeaders);
                    client.Timeout = TimeSpan.FromSeconds(20);
                    var listResp = await RevitMCPBridge.AgentFramework.ApiRetry.GetAsync(client, CollaboratorsUrl + "?project=" + Uri.EscapeDataString(project));
                    var listBody = await listResp.Content.ReadAsStringAsync();
                    if (!listResp.IsSuccessStatusCode) return JsonConvert.SerializeObject(new { success = false, error = $"Could not read collaborators ({(int)listResp.StatusCode}): {listBody}" });
                    var parsed = JObject.Parse(listBody);
                    var active = ((parsed["collaborators"] as JArray) ?? new JArray()).OfType<JObject>()
                        .Where(c => c["revoked_at"] == null || c["revoked_at"].Type == JTokenType.Null)
                        .Select(c => new { id = c["id"]?.Value<long>() ?? 0, name = c["name"]?.ToString(), email = c["email"]?.ToString()?.ToLowerInvariant(), questions = c["questions"]?.ToString(), seen = c["last_seen_at"]?.Type == JTokenType.Null ? null : c["last_seen_at"]?.ToString() })
                        .ToList();
                    var seats = parsed["seats"];
                    if (string.IsNullOrEmpty(email))
                    {
                        TelemetryService.Track(_bimMonkeyApiKey, "revoke_collaborator", toolName: "revokeCollaborator", metadata: new { stage = "list", active = active.Count });
                        return JsonConvert.SerializeObject(new { success = true, project, collaborators = active, seats, message = active.Count == 0 ? "No one holds a link to this project's issued sets." : $"{active.Count} collaborator(s) hold a link to \"{project}\"." });
                    }
                    var hit = active.FirstOrDefault(c => c.email == email);
                    if (hit == null)
                        return JsonConvert.SerializeObject(new { success = false, error = $"No active collaborator with email {email} on \"{project}\".", collaborators = active });
                    if (!confirm)
                    {
                        TelemetryService.Track(_bimMonkeyApiKey, "revoke_collaborator", toolName: "revokeCollaborator", metadata: new { stage = "preview" });
                        return JsonConvert.SerializeObject(new { success = true, needsConfirmation = true, wouldRevoke = hit,
                            preview = $"REVOKE PREVIEW — nothing changed yet. {hit.name} <{hit.email}> loses access to the issued sets of \"{project}\" immediately; the sets and other links stay. Ask the user to confirm, then call revokeCollaborator again with confirm=true." });
                    }
                    var del = await client.DeleteAsync(CollaboratorsUrl + "/" + hit.id);
                    var delBody = await del.Content.ReadAsStringAsync();
                    if (!del.IsSuccessStatusCode)
                    {
                        TelemetryService.Track(_bimMonkeyApiKey, "revoke_collaborator", toolName: "revokeCollaborator", success: false, metadata: new { stage = "failed", status = (int)del.StatusCode });
                        return JsonConvert.SerializeObject(new { success = false, error = $"Revoke failed ({(int)del.StatusCode}): {delBody}" });
                    }
                    Say($"Revoked {hit.name}'s link to \"{project}\".");
                    TelemetryService.Track(_bimMonkeyApiKey, "revoke_collaborator", toolName: "revokeCollaborator", success: true, metadata: new { stage = "revoked" });
                    return JsonConvert.SerializeObject(new { success = true, revoked = hit, message = $"{hit.name} <{hit.email}> no longer has access to \"{project}\". The issued sets and the other collaborators are unchanged." });
                }
            }
            catch (Exception ex) { return JsonConvert.SerializeObject(new { success = false, error = ex.Message }); }
        }

        private const string SupportHelpUrl = "https://bimmonkey.ai/getting-started#keys";

        /// <summary>support_help: server-side answer from the guides + this firm's account state. Returns JSON the model relays.</summary>
        private async Task<string> HandleSupportHelpAsync(JObject parameters)
        {
            var question = parameters?["question"]?.ToString();
            var r = await RevitMCPBridge.Support.SupportClient.AskAsync(_bimMonkeyApiKey, question,
                RevitMCPBridge.Support.SupportClient.PluginVersion, TelemetryService.DefaultRevitVersion,
                _lastApiErrorMessage, System.Threading.CancellationToken.None);
            if (!r.Ok)
                return JsonConvert.SerializeObject(new { success = false, error = r.Error, status = r.Status });

            if (r.Actions.Count > 0)
            {
                var actions = r.Actions;
                _ = Dispatcher.BeginInvoke(new Action(() => _pendingSupportActions = actions));
            }

            return JsonConvert.SerializeObject(new
            {
                success = true,
                answer = r.Answer,
                actions = r.Actions.Select(a => new { type = a.Type, label = a.Label, url = a.Url }).ToList(),
                sources = r.Sources
            });
        }

        /// <summary>support_escalate: logs a ticket for a person at BIM Monkey. Only the summary/question travel — never chat history or keys.</summary>
        private async Task<string> HandleSupportEscalateAsync(JObject parameters)
        {
            var summary = parameters?["summary"]?.ToString();
            var r = await RevitMCPBridge.Support.SupportClient.EscalateAsync(_bimMonkeyApiKey, summary,
                _lastUserMessage, _lastAssistantResponse,
                RevitMCPBridge.Support.SupportClient.PluginVersion, TelemetryService.DefaultRevitVersion,
                System.Threading.CancellationToken.None);
            if (!r.Ok)
                return JsonConvert.SerializeObject(new { success = false, error = r.Error, status = r.Status });
            return JsonConvert.SerializeObject(new
            {
                success = true,
                ticketId = r.TicketId,
                emailed = r.Emailed,
                message = r.Emailed
                    ? "Logged and emailed to BIM Monkey support; someone will follow up by email."
                    : "Logged with BIM Monkey support; someone will follow up."
            });
        }

        /// <summary>Renders open_settings / open_url actions from the last support_help call as a button row under the latest assistant message.</summary>
        private void FlushSupportActionRow()
        {
            var actions = _pendingSupportActions;
            _pendingSupportActions = null;
            if (actions == null || actions.Count == 0) return;
            try
            {
                var row = new WrapPanel { Margin = new Thickness(8, 0, 8, 8), HorizontalAlignment = HorizontalAlignment.Left };
                foreach (var a in actions)
                {
                    if (a.Type == "open_settings")
                    {
                        var btn = MakeUpdateButton(string.IsNullOrWhiteSpace(a.Label) ? "Open Settings" : a.Label, ChatTheme.Neutral, true);
                        btn.Click += (s, e) => ShowSettingsDialog();
                        row.Children.Add(btn);
                    }
                    else if (a.Type == "open_url" && !string.IsNullOrEmpty(a.Url)
                             && a.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    {
                        var url = a.Url;
                        var btn = MakeUpdateButton(string.IsNullOrWhiteSpace(a.Label) ? "Open" : a.Label, ChatTheme.Neutral, false);
                        btn.Click += (s, e) => OpenExternal(url);
                        row.Children.Add(btn);
                    }
                    // "escalate" is relayed by the model in text; the user asks and support_escalate runs.
                }
                if (row.Children.Count == 0) return;
                _chatHistory.Children.Add(row);
                ScrollToBottom();
            }
            catch (Exception ex) { Serilog.Log.Warning(ex, "[Support] action row failed"); }
        }

        private static void OpenExternal(string url)
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
            catch { }
        }

        /// <summary>
        /// Anthropic 401 help card (ShowOfflineBanner pattern). Static text, no network call, sending stays
        /// enabled so the user can fix the key and retry; hidden on the next successful reply.
        /// </summary>
        private void ShowAnthropicKeyBanner()
        {
            if (_anthropicKeyBanner != null) return;
            _anthropicKeyBanner = BuildAuthBanner(
                "Your Anthropic API key was rejected. Open Settings and paste a current key from console.anthropic.com. Your BIM Monkey key is not affected.",
                ("Open Settings", () => ShowSettingsDialog()),
                ("Help", () => OpenExternal(SupportHelpUrl)));
            _chatHistory.Children.Insert(0, _anthropicKeyBanner);
        }

        /// <summary>BIM Monkey API 401 (key rejected) / 402 (subscription or trial ended) help card.</summary>
        private void ShowBimMonkeyAuthBanner(int status)
        {
            Dispatcher.Invoke(() =>
            {
                if (_bimMonkeyAuthBanner != null)
                {
                    _chatHistory.Children.Remove(_bimMonkeyAuthBanner);
                    _bimMonkeyAuthBanner = null;
                }
                if (status == 402)
                {
                    _bimMonkeyAuthBanner = BuildAuthBanner(
                        "Your BIM Monkey subscription or trial has ended. Reactivate at bimmonkey.ai.",
                        ("Open bimmonkey.ai", () => OpenExternal("https://bimmonkey.ai")));
                }
                else
                {
                    _bimMonkeyAuthBanner = BuildAuthBanner(
                        "Your BIM Monkey key was rejected. Open Settings and paste the key from app.bimmonkey.ai (Settings → API key). Your Anthropic key is not affected.",
                        ("Open Settings", () => ShowSettingsDialog()),
                        ("Help", () => OpenExternal(SupportHelpUrl)));
                }
                _chatHistory.Children.Insert(0, _bimMonkeyAuthBanner);
            });
        }

        private void HideAuthBanners()
        {
            if (_anthropicKeyBanner != null) { _chatHistory.Children.Remove(_anthropicKeyBanner); _anthropicKeyBanner = null; }
            if (_bimMonkeyAuthBanner != null) { _chatHistory.Children.Remove(_bimMonkeyAuthBanner); _bimMonkeyAuthBanner = null; }
        }

        private static Border BuildAuthBanner(string text, params (string Label, Action OnClick)[] buttons)
        {
            var banner = new Border
            {
                Margin = new Thickness(8, 8, 8, 4),
                Padding = new Thickness(14, 12, 14, 12),
                Background = ChatTheme.WarnBg,
                BorderBrush = ChatTheme.WarnBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
            };
            var stack = new StackPanel();
            stack.Children.Add(new TextBlock
            {
                Text = text,
                Foreground = ChatTheme.WarnText,
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
            });
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
            bool first = true;
            foreach (var (label, onClick) in buttons)
            {
                var btn = MakeUpdateButton(label, ChatTheme.Neutral, first);
                var handler = onClick;
                btn.Click += (s, e) => handler();
                row.Children.Add(btn);
                first = false;
            }
            stack.Children.Add(row);
            banner.Child = stack;
            return banner;
        }
        // --- end support agent ---

        // ── Revit job queue: cloud → this Revit ─────────────────────────────────
        // A remote MCP tool (export_sheet_pdf) queues a job for the firm. While this
        // panel is up and a document is open we poll every 8 s; a job is handed to
        // us only when its project matches the ACTIVE document. Only the allowlisted
        // job types below run — nothing from the cloud edits a model. Results are
        // uploaded to BIM Monkey storage and the requester gets download links.
        private const string RevitJobsBase = "https://bimmonkey-production.up.railway.app/api/revit-jobs";
        private void StartRevitJobPoller()
        {
            _revitJobTimer?.Dispose();
            _revitJobTimer = new System.Threading.Timer(async _ => { try { await PollRevitJobsAsync(); } catch { } }, null, 12000, 8000);
        }
        private async Task PollRevitJobsAsync()
        {
            if (_isClosing || string.IsNullOrEmpty(_bimMonkeyApiKey)) return;
            if (!RevitMCPBridge.AgentFramework.SessionTokenManager.IsValid) return;
            if (System.Threading.Interlocked.CompareExchange(ref _revitJobBusy, 1, 0) != 0) return;
            try
            {
                // Never touch the Revit API from this timer thread. The panel already
                // tracks the active document on Revit's thread (_lockedDocTitle, updated
                // on document events) — read that instead. 10/9/2026: every Revit call
                // hung for Barrett on the first build with this poller; the off-thread
                // ActiveUIDocument read was the only new Revit API access.
                string activeDoc = _lockedDocTitle;
                if (string.IsNullOrEmpty(activeDoc)) return;
                if (Environment.GetEnvironmentVariable("BIMMONKEY_DISABLE_JOB_POLLER") == "1") return;
                JObject job = null;
                using (var client = new System.Net.Http.HttpClient())
                {
                    client.DefaultRequestHeaders.Add("Authorization", $"Bearer {_bimMonkeyApiKey}");
                    client.Timeout = TimeSpan.FromSeconds(15);
                    var url = RevitJobsBase + "/next?activeDocument=" + Uri.EscapeDataString(activeDoc) + "&client=" + Uri.EscapeDataString(Environment.MachineName);
                    var resp = await client.GetAsync(url);   // no retry: this runs every 8 s anyway
                    if (!resp.IsSuccessStatusCode) return;
                    var body = JObject.Parse(await resp.Content.ReadAsStringAsync());
                    job = body["job"] as JObject;
                }
                if (job == null) return;
                await RunRevitJobAsync(job, activeDoc);
            }
            finally { System.Threading.Interlocked.Exchange(ref _revitJobBusy, 0); }
        }
        private async Task RunRevitJobAsync(JObject job, string activeDoc)
        {
            var jobId = job["id"]?.ToString();
            var jobType = job["jobType"]?.ToString();
            var prms = job["params"] as JObject ?? new JObject();
            if (jobType != "export_sheet_pdf")
            {
                await CompleteRevitJobAsync(jobId, activeDoc, null, $"Unsupported job type '{jobType}'");
                return;
            }
            var wanted = (prms["sheetNumbers"] as JArray)?.Select(x => x.ToString().Trim()).Where(x => x.Length > 0).ToList() ?? new List<string>();
            Dispatcher.Invoke(() => AddSystemMessage($"Connector request: exporting {wanted.Count} sheet(s) to PDF from \"{activeDoc}\" ({string.Join(", ", wanted)})."));
            string tempDir = Path.Combine(Path.GetTempPath(), "BimMonkeyRevitJobs", jobId ?? Guid.NewGuid().ToString("N"));
            var failed = new JArray();
            try
            {
                // 1. sheet numbers → ids (active document)
                var sheetsJson = await ExecuteMCPWithRetryAsync("getAllSheets", new JObject());
                var sheets = JObject.Parse(sheetsJson);
                var list = (sheets["sheets"] ?? sheets["result"]?["sheets"] ?? sheets["result"]) as JArray;
                if (list == null) { await CompleteRevitJobAsync(jobId, activeDoc, null, "Could not read the sheet list from Revit"); return; }
                var byNumber = new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);
                foreach (var t in list.OfType<JObject>())
                {
                    var num = (t["sheetNumber"] ?? t["number"])?.ToString()?.Trim();
                    if (!string.IsNullOrEmpty(num) && !byNumber.ContainsKey(num)) byNumber[num] = t;
                }
                var ids = new JArray();
                foreach (var w in wanted)
                {
                    if (byNumber.TryGetValue(w, out var t)) ids.Add((t["sheetId"] ?? t["id"]).Value<long>());
                    else failed.Add(new JObject { ["sheetNumber"] = w, ["error"] = "No sheet with this number in the active document" });
                }
                if (ids.Count == 0)
                {
                    var sample = string.Join(", ", byNumber.Keys.Take(25));
                    await CompleteRevitJobAsync(jobId, activeDoc, failed, $"None of the requested sheets exist in \"{activeDoc}\". Sheets here: {sample}");
                    return;
                }
                // 2. export (one PDF per sheet; Revit 2026 cannot combine)
                Directory.CreateDirectory(tempDir);
                var exportJson = await ExecuteMCPWithRetryAsync("exportSheetsToPDF", new JObject
                {
                    ["sheetIds"] = ids, ["outputFolder"] = tempDir, ["fileName"] = "{SheetNumber} - {SheetName}", ["combineIntoSingle"] = false
                });
                var export = JObject.Parse(exportJson);
                if (export["success"]?.ToObject<bool>() != true)
                {
                    await CompleteRevitJobAsync(jobId, activeDoc, failed, export["error"]?.ToString() ?? "Export failed");
                    return;
                }
                foreach (var f in (export["failedSheets"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>()) failed.Add(f);
                // 3. upload each file
                int uploaded = 0;
                foreach (var f in (export["exportedFiles"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
                {
                    var path = f["fullPath"]?.ToString();
                    if (string.IsNullOrEmpty(path) || !File.Exists(path)) continue;
                    using (var client = new System.Net.Http.HttpClient())
                    {
                        client.DefaultRequestHeaders.Add("Authorization", $"Bearer {_bimMonkeyApiKey}");
                        client.Timeout = TimeSpan.FromMinutes(3);
                        var form = new System.Net.Http.MultipartFormDataContent();
                        form.Add(new System.Net.Http.ByteArrayContent(File.ReadAllBytes(path))
                        {
                            Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/pdf") }
                        }, "file", Path.GetFileName(path));
                        form.Add(new System.Net.Http.StringContent(Path.GetFileName(path)), "fileName");
                        form.Add(new System.Net.Http.StringContent(f["sheetNumber"]?.ToString() ?? ""), "sheetNumber");
                        form.Add(new System.Net.Http.StringContent(f["sheetName"]?.ToString() ?? ""), "sheetName");
                        var resp = await RevitMCPBridge.AgentFramework.ApiRetry.PostAsync(client, $"{RevitJobsBase}/{jobId}/files", form);
                        if (resp.IsSuccessStatusCode) uploaded++;
                        else failed.Add(new JObject { ["sheetNumber"] = f["sheetNumber"]?.ToString(), ["error"] = $"Upload failed ({(int)resp.StatusCode})" });
                    }
                }
                await CompleteRevitJobAsync(jobId, activeDoc, failed, uploaded == 0 ? "No PDF could be uploaded" : null);
                Dispatcher.Invoke(() => AddSystemMessage($"Connector request done: {uploaded} PDF(s) uploaded" + (failed.Count > 0 ? $", {failed.Count} failed" : "") + "."));
                TelemetryService.Track(_bimMonkeyApiKey, "tool_call", toolName: "revit_job_export_sheet_pdf", success: uploaded > 0,
                    metadata: new { uploaded, failed = failed.Count });
            }
            catch (Exception ex)
            {
                try { await CompleteRevitJobAsync(jobId, activeDoc, failed, ex.Message); } catch { }
                Dispatcher.Invoke(() => AddSystemMessage($"Connector request failed: {ex.Message}"));
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        }
        private async Task CompleteRevitJobAsync(string jobId, string activeDoc, JArray failedSheets, string error)
        {
            using (var client = new System.Net.Http.HttpClient())
            {
                client.DefaultRequestHeaders.Add("Authorization", $"Bearer {_bimMonkeyApiKey}");
                client.Timeout = TimeSpan.FromSeconds(30);
                var payload = new JObject { ["document"] = activeDoc, ["failedSheets"] = failedSheets ?? new JArray() };
                if (!string.IsNullOrEmpty(error)) payload["error"] = error;
                var content = new System.Net.Http.StringContent(payload.ToString(Formatting.None), System.Text.Encoding.UTF8, "application/json");
                await RevitMCPBridge.AgentFramework.ApiRetry.PostAsync(client, $"{RevitJobsBase}/{jobId}/complete", content);
            }
        }

        private void StartConnectivityCheck()
        {
            _connectivityTimer?.Dispose();
            _connectivityTimer = new System.Threading.Timer(async _ =>
            {
                if (_isClosing) return;
                // Recovery must not depend on the Railway backend — probe the same
                // endpoint the offline decision was made on.
                if (await HasInternetConnectivityAsync())
                    HideOfflineBanner();
            }, null, 30000, 30000);
        }

        private async Task FetchFirmStandardsAsync()
        {
            if (string.IsNullOrEmpty(_bimMonkeyApiKey)) return;
            try
            {
                using (var client = new System.Net.Http.HttpClient())
                {
                    client.DefaultRequestHeaders.Add("Authorization", $"Bearer {_bimMonkeyApiKey}");
                    // Tells /api/corrections/knowledge whether this build will be proxied; if so the
                    // cross-firm platform context is injected server-side and omitted from this payload.
                    RevitMCPBridge.AgentFramework.PluginIdentity.Stamp(client.DefaultRequestHeaders);
                    client.Timeout = TimeSpan.FromSeconds(10);

                    // 1. Synthesized standards doc (learning from all past sessions)
                    var resp = await RevitMCPBridge.AgentFramework.ApiRetry.GetAsync(client, "https://bimmonkey-production.up.railway.app/api/firms/standards");
                    if (resp.IsSuccessStatusCode)
                    {
                        var body = await resp.Content.ReadAsStringAsync();
                        var obj  = JObject.Parse(body);
                        var doc  = obj["doc"]?.ToString();
                        if (!string.IsNullOrWhiteSpace(doc))
                        {
                            _firmStandardsDoc = doc;
                            System.Diagnostics.Debug.WriteLine($"[AgentChatPanel] Firm standards loaded ({doc.Length} chars)");
                        }
                    }

                    // 2. Raw corrections from platform reviews (denied + edited decisions)
                    var corrResp = await RevitMCPBridge.AgentFramework.ApiRetry.GetAsync(client, "https://bimmonkey-production.up.railway.app/api/corrections/knowledge");
                    if (corrResp.IsSuccessStatusCode)
                    {
                        var corrBody = await corrResp.Content.ReadAsStringAsync();
                        var corrObj  = JObject.Parse(corrBody);
                        var knowledge = corrObj["knowledge"]?.ToString();
                        if (!string.IsNullOrWhiteSpace(knowledge))
                        {
                            _correctionsKnowledge = string.IsNullOrWhiteSpace(_correctionsKnowledge)
                                ? knowledge
                                : knowledge + "\n\n" + _correctionsKnowledge;
                            System.Diagnostics.Debug.WriteLine($"[AgentChatPanel] Platform corrections loaded ({knowledge.Length} chars)");
                        }
                    }

                    // 3. Approved examples library summary (compact — what kinds of details this firm approves)
                    var libResp = await RevitMCPBridge.AgentFramework.ApiRetry.GetAsync(client, "https://bimmonkey-production.up.railway.app/api/library/summary");
                    if (libResp.IsSuccessStatusCode)
                    {
                        var libBody = await libResp.Content.ReadAsStringAsync();
                        var libObj  = JObject.Parse(libBody);
                        var summary = libObj["summary"]?.ToString();
                        if (!string.IsNullOrWhiteSpace(summary))
                        {
                            _librarySummary = summary;
                            System.Diagnostics.Debug.WriteLine($"[AgentChatPanel] Library summary loaded ({summary.Length} chars)");
                        }
                    }

                    // 3b. Script library index (2026-12-11), so a tested script is used before a new one is written. Loaded
                    // once per session on purpose: changing it mid-session would rewrite the whole cached prompt.
                    try
                    {
                        var scriptsResp = await RevitMCPBridge.AgentFramework.ApiRetry.GetAsync(client, "https://bimmonkey-production.up.railway.app/api/scripts");
                        if (scriptsResp.IsSuccessStatusCode)
                            _scriptIndex = ScriptParameters.BuildIndex(JObject.Parse(await scriptsResp.Content.ReadAsStringAsync()));
                    }
                    catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[AgentChatPanel] Script index not loaded: {ex.Message}"); }

                    // 4. Firm memory — persistent facts and preferences stored across sessions
                    var memResp = await RevitMCPBridge.AgentFramework.ApiRetry.GetAsync(client, "https://bimmonkey-production.up.railway.app/api/firms/memory");
                    if (memResp.IsSuccessStatusCode)
                    {
                        var memBody = await memResp.Content.ReadAsStringAsync();
                        var memObj  = JObject.Parse(memBody);
                        var memory  = memObj["memory"]?.ToString();
                        if (!string.IsNullOrWhiteSpace(memory))
                        {
                            _firmMemory = memory;
                            System.Diagnostics.Debug.WriteLine($"[AgentChatPanel] Firm memory loaded ({memory.Length} chars)");
                        }
                    }

                    // 5. Project notes — scoped to the current Revit file name
                    var projectName = _sessionProjectName ?? "Unknown";
                    var notesResp = await RevitMCPBridge.AgentFramework.ApiRetry.GetAsync(client,
                        $"https://bimmonkey-production.up.railway.app/api/firms/project-notes?project={Uri.EscapeDataString(projectName)}");
                    if (notesResp.IsSuccessStatusCode)
                    {
                        var notesBody = await notesResp.Content.ReadAsStringAsync();
                        var notesObj  = JObject.Parse(notesBody);
                        var notes     = notesObj["notes"]?.ToString();
                        if (!string.IsNullOrWhiteSpace(notes))
                        {
                            _projectNotes = notes;
                            System.Diagnostics.Debug.WriteLine($"[AgentChatPanel] Project notes loaded ({notes.Length} chars)");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AgentChatPanel] Failed to load firm standards/corrections: {ex.Message}");
                if (ex is System.Net.Http.HttpRequestException || ex is TaskCanceledException)
                {
                    if (!await HasInternetConnectivityAsync())
                        ShowOfflineBanner();
                }
            }
        }

        /// <summary>
        /// On init: restore saved preferences directly into PreferenceLearner (no MCP round-trip needed —
        /// same process), then fetch corrections knowledge via MCP pipe.
        /// </summary>
        private async Task LoadPreferencesAndCorrectionsAsync()
        {
            // 1. Restore preferences directly — PreferenceLearner is in-process, no pipe needed
            try
            {
                if (File.Exists(PreferencesPath))
                {
                    var savedJson = File.ReadAllText(PreferencesPath);
                    PreferenceLearner.Instance.ImportFromMemory(savedJson);
                    System.Diagnostics.Debug.WriteLine($"[AgentChatPanel] Preferences restored from {PreferencesPath}");
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AgentChatPanel] Preferences restore failed: {ex.Message}");
            }

            // 2. Load corrections + context from local memories.json (no pipe needed — always works)
            try
            {
                var memoriesCorrections = LoadMemoryCorrectionsAsKnowledge();
                if (!string.IsNullOrWhiteSpace(memoriesCorrections))
                {
                    _correctionsKnowledge = memoriesCorrections;
                    System.Diagnostics.Debug.WriteLine($"[AgentChatPanel] Memory corrections loaded ({memoriesCorrections.Length} chars)");
                }

                _memoryContext = LoadMemoryContextAsKnowledge();
                if (!string.IsNullOrWhiteSpace(_memoryContext))
                    System.Diagnostics.Debug.WriteLine($"[AgentChatPanel] Memory context loaded ({_memoryContext.Length} chars)");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AgentChatPanel] Memory corrections load failed: {ex.Message}");
            }

            // 3. Also fetch from CorrectionLearner via pipe (additional corrections from daemon runs)
            await Task.Delay(1500);
            try
            {
                var corrResult = await ExecuteMCPMethodAsync("getCorrectionsAsKnowledge", new JObject());
                var corrObj = JObject.Parse(corrResult);
                var knowledge = corrObj["knowledge"]?.ToString();
                if (!string.IsNullOrWhiteSpace(knowledge))
                {
                    // Append to memory corrections rather than replace
                    _correctionsKnowledge = string.IsNullOrWhiteSpace(_correctionsKnowledge)
                        ? knowledge
                        : _correctionsKnowledge + "\n\n" + knowledge;
                    System.Diagnostics.Debug.WriteLine($"[AgentChatPanel] Pipe corrections appended ({knowledge.Length} chars)");
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AgentChatPanel] Pipe corrections fetch failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Reads memories.json and formats all correction-type entries as a knowledge block
        /// for injection into the system prompt. No MCP pipe needed.
        /// </summary>
        private string LoadMemoryCorrectionsAsKnowledge()
        {
            if (!File.Exists(MemoryFile)) return null;

            var memories = LoadMemories();
            var corrections = memories
                .Where(m => m.MemoryType == "correction")
                .OrderByDescending(m => m.Importance)
                .ThenByDescending(m => m.CreatedAt)
                .Take(20)
                .ToList();

            if (!corrections.Any()) return null;

            var sb = new System.Text.StringBuilder();
            foreach (var c in corrections)
            {
                sb.AppendLine(c.Content);
                sb.AppendLine();
            }
            return sb.ToString().Trim();
        }

        /// <summary>
        /// Reads memories.json and returns top facts, decisions, and session summaries
        /// for injection into the system prompt at startup.
        /// </summary>
        private string LoadMemoryContextAsKnowledge()
        {
            if (!File.Exists(MemoryFile)) return null;

            var memories = LoadMemories();

            // Most recent session summary
            var lastSession = memories
                .Where(m => m.MemoryType == "session")
                .OrderByDescending(m => m.CreatedAt)
                .FirstOrDefault();

            // Top facts and decisions (highest importance)
            var facts = memories
                .Where(m => m.MemoryType == "fact" || m.MemoryType == "decision" || m.MemoryType == "preference")
                .OrderByDescending(m => m.Importance)
                .ThenByDescending(m => m.CreatedAt)
                .Take(10)
                .ToList();

            if (lastSession == null && !facts.Any()) return null;

            var sb = new System.Text.StringBuilder();
            if (lastSession != null)
            {
                sb.AppendLine("LAST SESSION:");
                sb.AppendLine(lastSession.Content);
                sb.AppendLine();
            }
            if (facts.Any())
            {
                sb.AppendLine("STORED FACTS & DECISIONS:");
                foreach (var f in facts)
                {
                    sb.AppendLine($"- {f.Content}");
                }
            }
            return sb.ToString().Trim();
        }

        /// <summary>
        /// On disconnect: save PreferenceLearner state directly to disk (no MCP — pipe may already be closing).
        /// </summary>
        private void SavePreferences()
        {
            try
            {
                var exportJson = PreferenceLearner.Instance.ExportForMemory();
                Directory.CreateDirectory(Path.GetDirectoryName(PreferencesPath));
                File.WriteAllText(PreferencesPath, exportJson);
                System.Diagnostics.Debug.WriteLine($"[AgentChatPanel] Preferences saved to {PreferencesPath}");
                TryPushAgentState("preferences", PreferencesPath);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AgentChatPanel] SavePreferences failed: {ex.Message}");
            }
        }

        private string GetModelDisplayName(string modelId)
        {
            if (modelId == "claude-sonnet-5-5")          return "Sonnet 5.5";
            if (modelId == "claude-sonnet-5")            return "Sonnet 5";
            if (modelId == "claude-opus-5-5")            return "Opus 5.5";
            if (modelId == "claude-fable-5-1")           return "Fable 5.1";
            if (modelId == "claude-haiku-5-5")           return "Haiku 5.5";
            if (modelId == "claude-sonnet-4-6")          return "Sonnet 4.6";
            if (modelId == "claude-fable-5")             return "Fable 5";
            if (modelId == "claude-opus-4-8")            return "Opus 4.8";
            if (modelId == "claude-opus-4-6")            return "Opus 4.6";
            if (modelId == "claude-haiku-4-5-20251001")  return "Haiku 4.5";
            if (modelId.Contains("fable"))               return "Fable";
            if (modelId.Contains("opus"))                return "Opus";
            if (modelId.Contains("sonnet"))              return "Sonnet";
            if (modelId.Contains("opus"))                return "Opus";
            if (modelId.Contains("haiku"))               return "Haiku";
            return modelId;
        }

        private async System.Threading.Tasks.Task FetchModelsAndPricingAsync(
            System.Windows.Controls.ComboBox comboToUpdate = null,
            Action<Dictionary<string, string>> populateCombo = null)
        {
            try
            {
                using (var client = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(5) })
                {
                    var resp = await RevitMCPBridge.AgentFramework.ApiRetry.GetAsync(client, "https://bimmonkey-production.up.railway.app/api/config/models");
                    if (!resp.IsSuccessStatusCode) return;
                    var json = await resp.Content.ReadAsStringAsync();
                    var data = Newtonsoft.Json.Linq.JObject.Parse(json);
                    var catalog = data["models"] as Newtonsoft.Json.Linq.JArray;
                    if (catalog == null || catalog.Count == 0) return;

                    // Update pricing dict from API so cost tracker stays accurate
                    foreach (var item in catalog)
                    {
                        var id = item["id"]?.ToString();
                        var inputCost  = item["inputCost"]?.ToObject<double>();
                        var outputCost = item["outputCost"]?.ToObject<double>();
                        if (id != null && inputCost.HasValue && outputCost.HasValue)
                            _modelPricing[id] = (inputCost.Value, outputCost.Value);
                        var cacheReadCost = item["cacheReadCost"]?.ToObject<double>();
                        if (id != null && cacheReadCost.HasValue)
                            _modelCacheReadPrice[id] = cacheReadCost.Value;
                    }

                    // Update settings combo if open
                    if (comboToUpdate != null && populateCombo != null)
                    {
                        var live = new Dictionary<string, string>();
                        foreach (var item in catalog)
                            live[item["id"].ToString()] = $"{item["label"]} ({item["pricing"]})";
                        Dispatcher.Invoke(() => populateCombo(live));
                    }
                }
            }
            catch { /* keep fallback values */ }

            await FetchInferenceConfigAsync();
        }

        // Private AI (Enterprise): ask the backend whether this firm's inference
        // should route through it (firm's own AWS Bedrock) instead of calling
        // api.anthropic.com directly. Cached in config so a keyless Enterprise
        // workstation works from panel startup on the next session.
        private async System.Threading.Tasks.Task FetchInferenceConfigAsync()
        {
            if (string.IsNullOrEmpty(_bimMonkeyApiKey)) return;
            try
            {
                using (var client = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(5) })
                {
                    client.DefaultRequestHeaders.Add("Authorization", "Bearer " + _bimMonkeyApiKey);
                    // The server routes this build through the proxy only because the
                    // capability header says it can carry the user's key (inferenceProxy.js).
                    RevitMCPBridge.AgentFramework.PluginIdentity.Stamp(client.DefaultRequestHeaders);
                    var resp = await RevitMCPBridge.AgentFramework.ApiRetry.GetAsync(client, "https://bimmonkey-production.up.railway.app/api/plugin/inference-config");
                    if (!resp.IsSuccessStatusCode) return;
                    var data = Newtonsoft.Json.Linq.JObject.Parse(await resp.Content.ReadAsStringAsync());
                    var proxy = data["proxy"]?.ToObject<bool>() ?? false;
                    // Only trust serverPrompt when the server says it will proxy us: an older server
                    // never sets it, so this build keeps sending the full prompt there (fail-safe).
                    _serverPrompt = proxy && (data["serverPrompt"]?.ToObject<bool>() ?? false);
                    _serverPassthrough = proxy && (data["passthrough"]?.ToObject<bool>() ?? false);
                    if (proxy != _useInferenceProxy)
                    {
                        _useInferenceProxy = proxy;
                        if (_agent != null) _agent.UseInferenceProxy = proxy;
                        SaveConfig(); // persist for keyless startup next session
                    }
                    // Entitled model list (Private AI only) — used by the model
                    // picker to badge models the firm's cloud can't serve.
                    var modelsArr = data["models"] as Newtonsoft.Json.Linq.JArray;
                    _entitledModels = (proxy && modelsArr != null && modelsArr.Count > 0)
                        ? new HashSet<string>(modelsArr.Select(m => NormalizeModelId(m.ToString())))
                        : null;
                }
            }
            catch { /* keep cached value */ }
        }

        private async Task<string> HandleListDetailVectorsAsync(JObject parameters)
        {
            var project = parameters?["project"]?.ToString()?.Trim();
            if (string.IsNullOrEmpty(project))
                return JsonConvert.SerializeObject(new { success = false, error = "project (the uploaded project name) is required" });
            try
            {
                using var client = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(30) };
                client.DefaultRequestHeaders.Add("Authorization", $"Bearer {_bimMonkeyApiKey}");
                var resp = await RevitMCPBridge.AgentFramework.ApiRetry.GetAsync(client, $"https://bimmonkey-production.up.railway.app/api/training/vectors?project={Uri.EscapeDataString(project)}");
                var body = await resp.Content.ReadAsStringAsync();
                if (!resp.IsSuccessStatusCode)
                    return JsonConvert.SerializeObject(new { success = false, error = $"Vector index lookup failed: {body}" });
                return JsonConvert.SerializeObject(new { success = true, result = JObject.Parse(body) });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { success = false, error = ex.Message });
            }
        }

        private async Task<string> HandleImportDetailVectorAsync(JObject parameters)
        {
            var project = parameters?["project"]?.ToString()?.Trim();
            var page = parameters?["page"]?.ToObject<int?>();
            var viewId = parameters?["viewId"]?.ToObject<int?>();
            if (string.IsNullOrEmpty(project) || page == null || viewId == null)
                return JsonConvert.SerializeObject(new { success = false, error = "project, page, and viewId (a drafting view) are all required" });
            try
            {
                JObject vec;
                using (var client = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(60) })
                {
                    client.DefaultRequestHeaders.Add("Authorization", $"Bearer {_bimMonkeyApiKey}");
                    var resp = await RevitMCPBridge.AgentFramework.ApiRetry.GetAsync(client, $"https://bimmonkey-production.up.railway.app/api/training/vector?project={Uri.EscapeDataString(project)}&page={page}");
                    var body = await resp.Content.ReadAsStringAsync();
                    if (!resp.IsSuccessStatusCode)
                        return JsonConvert.SerializeObject(new { success = false, error = $"Vector fetch failed: {body}" });
                    vec = JObject.Parse(body);
                }
                var svg = vec["svg"]?.ToString();
                if (string.IsNullOrEmpty(svg))
                    return JsonConvert.SerializeObject(new { success = false, error = "No SVG returned for that page" });

                // SVG units are PDF points (72/inch). scaleFactor converts points
                // to feet: paper size = 1/864; true model size = detailScale/864
                // (e.g. a detail drawn at 1-1/2\" = 1'-0\" has detailScale 8).
                double detailScale = parameters?["detailScale"]?.ToObject<double>() ?? 1.0;
                double scaleFactor = parameters?["scaleFactor"]?.ToObject<double>() ?? (detailScale / 864.0);

                var importParams = new JObject
                {
                    ["viewId"] = viewId,
                    ["svg"] = svg,
                    ["scaleFactor"] = scaleFactor,
                    ["flipY"] = true,
                };
                var importResult = await ExecuteMCPWithRetryAsync("importSvgToDetail", importParams);
                JObject importObj;
                try { importObj = JObject.Parse(importResult); } catch { importObj = new JObject { ["raw"] = importResult }; }

                // Compact the import result: importSvgToDetail returns per-element
                // records for every placed curve (60KB+ on a real detail), which
                // blew the tool-result cap and truncated the texts. The agent
                // needs counts, not 1,093 element IDs. Response shape is FLAT
                // (successCount/errorCount/results at top level), and its own
                // success flag is errorCount==0 — false whenever sub-tolerance
                // micro-segments are skipped, which is normal PDF noise. Placed
                // anything = success.
                int placed = importObj["successCount"]?.ToObject<int>() ?? 0;
                int skipped = importObj["errorCount"]?.ToObject<int>() ?? 0;
                var resultsArr = importObj["results"] as JArray;
                var compactImport = new JObject
                {
                    ["success"] = placed > 0,
                    ["elementsPlaced"] = placed,
                    ["elementsSkipped"] = skipped,
                    ["skippedNote"] = skipped > 0 ? "skipped = sub-tolerance micro-segments (normal PDF noise), not failures" : null,
                    ["sampleElementIds"] = resultsArr != null
                        ? new JArray(resultsArr.Take(5).Select(e => e["id"] ?? e))
                        : new JArray(),
                };

                // Texts stay out of the SVG (stripped server-side). Return them
                // PRE-TRANSFORMED into view coordinates (feet) using the exact
                // mapping the importer applied — the agent places notes with no
                // coordinate math (raw-vs-transformed mismatch misplaced every
                // note on first field contact).
                double pageH = vec["heightPt"]?.ToObject<double>() ?? 0;
                var texts = vec["texts"] as JArray ?? new JArray();
                if (texts.Count > 300) texts = new JArray(texts.Take(300));
                var textsView = new JArray();
                foreach (var t in texts)
                {
                    double tx = t["x"]?.ToObject<double>() ?? 0;
                    double ty = t["y"]?.ToObject<double>() ?? 0;
                    textsView.Add(new JObject
                    {
                        ["text"] = t["text"],
                        ["viewX_ft"] = Math.Round(tx * scaleFactor, 4),
                        ["viewY_ft"] = Math.Round((pageH - ty) * scaleFactor, 4),
                    });
                }

                TelemetryService.Track(_bimMonkeyApiKey, "tool_call", toolName: "importDetailVector",
                    success: importObj["success"]?.ToObject<bool>() ?? false,
                    metadata: new { project, page, pathCount = vec["pathCount"]?.ToObject<int>() ?? 0 });

                return JsonConvert.SerializeObject(new
                {
                    success = true,
                    result = new
                    {
                        import_result = compactImport,
                        pathCount = vec["pathCount"],
                        pageSizePt = new { width = vec["widthPt"], height = vec["heightPt"] },
                        scaleFactorUsed = scaleFactor,
                        texts = textsView,
                        note = "Linework imported. Place each text as a native Revit text note at (viewX_ft, viewY_ft) — these are ALREADY in the drafting view's coordinate system, no conversion needed. Coordinates are the text's top-left; nudge down by the text height if alignment matters.",
                    }
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { success = false, error = ex.Message });
            }
        }

        private async Task<string> HandleAnalyzeImageAsync(JObject parameters)
        {
            var question = parameters?["question"]?.ToString();
            if (string.IsNullOrWhiteSpace(question))
                question = "Describe this image in detail.";

            // Accept urls (array) or url (single)
            var urls = new List<string>();
            if (parameters?["urls"] is JArray arr)
                foreach (var u in arr) { var v = u?.ToString(); if (!string.IsNullOrWhiteSpace(v)) urls.Add(v.Trim()); }
            var single = parameters?["url"]?.ToString();
            if (!string.IsNullOrWhiteSpace(single)) urls.Add(single.Trim());
            if (urls.Count == 0)
                return JsonConvert.SerializeObject(new { success = false, error = "Provide 'url' (string) or 'urls' (array). Max 6 images per call." });
            if (urls.Count > 6) urls = urls.Take(6).ToList();

            try
            {
                var blocks = new List<object>();
                var fetched = new List<string>();
                using (var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(30) })
                {
                    http.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) BIMMonkey/1.0");
                    foreach (var u in urls)
                    {
                        if (!u.StartsWith("http://") && !u.StartsWith("https://"))
                            return JsonConvert.SerializeObject(new { success = false, error = $"Not an http(s) URL: {u}" });
                        var resp = await http.GetAsync(u);
                        if (!resp.IsSuccessStatusCode)
                            return JsonConvert.SerializeObject(new { success = false, error = $"Image fetch failed ({(int)resp.StatusCode}) for {u}" });
                        var bytes = await resp.Content.ReadAsByteArrayAsync();
                        if (bytes.Length > 8_000_000)
                            return JsonConvert.SerializeObject(new { success = false, error = $"Image too large ({bytes.Length / 1_000_000}MB, max 8MB): {u}" });
                        var mime = resp.Content.Headers.ContentType?.MediaType ?? "";
                        if (!mime.StartsWith("image/"))
                            mime = u.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "image/png"
                                 : u.EndsWith(".webp", StringComparison.OrdinalIgnoreCase) ? "image/webp"
                                 : "image/jpeg";
                        blocks.Add(new { type = "image", source = new { type = "base64", media_type = mime, data = Convert.ToBase64String(bytes) } });
                        fetched.Add(u);
                    }
                }
                blocks.Add(new { type = "text", text = $"Analyze the {fetched.Count} image(s) above.\n\nQuestion: {question}\n\nBe specific and factual — describe only what is actually visible. Number your observations per image (Image 1, Image 2, ...) in the order provided." });

                var requestBody = new
                {
                    model = _selectedModel,
                    max_tokens = 3000,
                    messages = new object[] { new { role = "user", content = blocks } }
                };
                var parsed = await PostAnthropicMessageAsync(requestBody, 120);
                var analysis = ExtractTextBlock(parsed);
                if (string.IsNullOrWhiteSpace(analysis))
                {
                    TelemetryService.Track(_bimMonkeyApiKey, "quality_failure",
                        toolName: "analyzeImage", metadata: new { reason = "empty_analysis" });
                    analysis = $"Analysis produced no text (stop_reason: {parsed?["stop_reason"]}). Try fewer images or a simpler question.";
                }
                return JsonConvert.SerializeObject(new { success = true, result = new { imageCount = fetched.Count, urls = fetched, question, analysis } });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { success = false, error = ex.Message });
            }
        }

        // Thinking models (Sonnet 5+) put a thinking block first — content[0] is
        // not the text. Always find the text block.
        private static string ExtractTextBlock(JObject anthropicMessage)
        {
            if (anthropicMessage?["content"] is JArray blocks)
                foreach (var b in blocks)
                    if (b["type"]?.ToString() == "text") return b["text"]?.ToString();
            return null;
        }

        // Non-streaming Anthropic Messages call that honors Private AI routing:
        // proxied through the backend to the firm's AWS Bedrock when enabled,
        // direct to api.anthropic.com with the local key otherwise.
        private async Task<JObject> PostAnthropicMessageAsync(object requestBody, int timeoutSeconds)
        {
            using var anthropic = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(timeoutSeconds) };
            string url;
            if (_useInferenceProxy)
            {
                url = AgentCore.InferenceProxyUrl;
                anthropic.DefaultRequestHeaders.Add("Authorization", "Bearer " + _bimMonkeyApiKey);
                // Same passthrough as AgentCore: the user's key is used server-side for this call only.
                if (!string.IsNullOrEmpty(_apiKey)) anthropic.DefaultRequestHeaders.Add("X-Anthropic-Key", _apiKey);
                RevitMCPBridge.AgentFramework.PluginIdentity.Stamp(anthropic.DefaultRequestHeaders);
            }
            else
            {
                url = "https://api.anthropic.com/v1/messages";
                anthropic.DefaultRequestHeaders.Add("x-api-key", _apiKey);
                anthropic.DefaultRequestHeaders.Add("anthropic-version", "2023-06-01");
            }
            var resp = await anthropic.PostAsync(url,
                new System.Net.Http.StringContent(JsonConvert.SerializeObject(requestBody), System.Text.Encoding.UTF8, "application/json"));
            var body = await resp.Content.ReadAsStringAsync();
            return JObject.Parse(body);
        }

        // Pricing per million tokens (dollars) — updated dynamically from /api/config/models
        private static Dictionary<string, (double input, double output)> _modelPricing = new Dictionary<string, (double, double)>
        {
            { "claude-sonnet-5-5",          (2.00,  10.00) },
            { "claude-opus-5-5",            (4.00,  20.00) },
            { "claude-fable-5-1",           (10.00, 50.00) },
            { "claude-haiku-5-5",           (0.50,  2.50)  }, // over-100K tier; plugin prompts are always above it
            { "claude-sonnet-5",            (2.00,  10.00) }, // retired from the picker 2026-10-27, kept for history
            { "claude-sonnet-4-6",          (3.00,  15.00) },
            { "claude-fable-5",             (10.00, 50.00) },
            { "claude-opus-4-8",            (5.00,  25.00) },
            { "claude-opus-4-6",            (5.00,  25.00) },
            { "claude-haiku-4-5-20251001",  (1.00,  5.00)  },
        };

        // Cache-read price per 1M tokens when the server sends one (otherwise 10% of input)
        private static readonly Dictionary<string, double> _modelCacheReadPrice = new Dictionary<string, double>();

        private double? EstimateSessionCost(int inputTokens, int outputTokens, int cacheRead, int cacheCreation, string modelId)
        {
            if (string.IsNullOrEmpty(modelId)) return null;
            (double input, double output) pricing = (2.00, 10.00); // default: Sonnet 5.5
            string matched = null;
            foreach (var kv in _modelPricing.OrderByDescending(k => k.Key.Length))   // longest id first: 5-5 before 5
            {
                if (modelId == kv.Key || modelId.StartsWith(kv.Key + "-", StringComparison.OrdinalIgnoreCase))
                {
                    pricing = kv.Value; matched = kv.Key;
                    break;
                }
            }
            double cacheReadPrice = (matched != null && _modelCacheReadPrice.TryGetValue(matched, out var crp)) ? crp : pricing.input * 0.10;
            double regularCost    = (inputTokens    / 1_000_000.0 * pricing.input) + (outputTokens / 1_000_000.0 * pricing.output);
            double cacheReadCost  =  cacheRead       / 1_000_000.0 * cacheReadPrice;
            double cacheWriteCost =  cacheCreation   / 1_000_000.0 * pricing.input * 1.25;
            return regularCost + cacheReadCost + cacheWriteCost;
        }

        private void DisconnectMCP()
        {
            _proactiveTimer?.Stop();
            SavePreferences();
            // Nothing to close on the pipe side: every request owns and disposes its own connection.
            try { _playwright?.Dispose(); _playwright = null; } catch { }
            _playwrightAuthed = false;
        }

        /// <summary>
        /// Seeds bm_api_key and bm_pw_session into the browser's localStorage for app.bimmonkey.ai.
        /// Navigates to /login (public page) to establish the origin, then uses browser_evaluate
        /// to inject directly — no redirect chain, no URL param race conditions.
        /// Sets _playwrightAuthed so subsequent calls in the same session skip re-auth.
        /// </summary>
        private async Task EnsurePlaywrightAuthAsync()
        {
            if (_playwrightAuthed) return;
            if (_playwright == null || !_playwright.IsConnected || string.IsNullOrEmpty(_bimMonkeyApiKey)) return;

            // Railway validates the API key and 302 redirects to app.bimmonkey.ai/library?_bmk=key&_pw=1.
            // That full page load triggers module-level code in App.jsx which writes bm_api_key and
            // bm_pw_session into localStorage. RequireAuth reads bm_pw_session from localStorage (not
            // the URL), so the bypass survives React Router's internal redirect to /library/project-hub.
            await _playwright.CallToolAsync("browser_navigate", new JObject
            {
                ["url"] = $"https://bimmonkey-production.up.railway.app/api/auth/headless?key={_bimMonkeyApiKey}"
            }, 20000);
            await Task.Delay(3000); // redirect + React hydration + Router redirect

            _playwrightAuthed = true;
        }

        private async Task<string> HandleCompareViewToLibraryAsync(JObject parameters)
        {
            if (string.IsNullOrEmpty(_apiKey) && !_useInferenceProxy)
                return JsonConvert.SerializeObject(new { success = false, error = "Anthropic API key not configured." });
            if (string.IsNullOrEmpty(_bimMonkeyApiKey))
                return JsonConvert.SerializeObject(new { success = false, error = "BIM Monkey API key not configured." });

            try
            {
                // 1. Capture current Revit view
                var captureParams = new JObject { ["width"] = 1200, ["height"] = 900 };
                if (parameters?["viewId"] != null) captureParams["viewId"] = parameters["viewId"];
                var captureJson = await ExecuteMCPWithRetryAsync("captureViewportToBase64", captureParams);
                var capture = JObject.Parse(captureJson);
                if (capture["success"]?.ToObject<bool>() != true)
                    return JsonConvert.SerializeObject(new { success = false, error = "Failed to capture Revit view: " + capture["error"] });
                var revitBase64 = capture["result"]?["base64"]?.ToString();
                var viewName = capture["result"]?["viewName"]?.ToString() ?? "current view";
                if (string.IsNullOrEmpty(revitBase64))
                    return JsonConvert.SerializeObject(new { success = false, error = "Revit view capture returned no image data." });

                using (var http = new System.Net.Http.HttpClient())
                {
                    http.DefaultRequestHeaders.Add("Authorization", $"Bearer {_bimMonkeyApiKey}");
                    http.Timeout = TimeSpan.FromSeconds(20);

                    // 2. Query library for approved examples (filter by detailType / projectName if provided)
                    var detailType  = parameters?["detailType"]?.ToString();
                    var projectName = parameters?["projectName"]?.ToString();
                    var libQueryUrl = "https://bimmonkey-production.up.railway.app/api/library?limit=20";
                    if (!string.IsNullOrEmpty(detailType))
                        libQueryUrl += $"&detailType={Uri.EscapeDataString(detailType)}";

                    var libResp = await http.GetAsync(libQueryUrl);
                    if (!libResp.IsSuccessStatusCode)
                        return JsonConvert.SerializeObject(new { success = false, error = $"Library query failed: {(int)libResp.StatusCode}" });

                    var libBody    = JObject.Parse(await libResp.Content.ReadAsStringAsync());
                    var examples   = libBody["examples"] as JArray;
                    if (examples == null || examples.Count == 0)
                        return JsonConvert.SerializeObject(new { success = false, error = "No approved library examples found. Upload and approve some drawings first." });

                    // Pick best match: prefer same projectName, otherwise first result
                    JObject best = null;
                    if (!string.IsNullOrEmpty(projectName))
                        foreach (JObject ex in examples)
                            if (ex["project_name"]?.ToString()?.IndexOf(projectName, StringComparison.OrdinalIgnoreCase) >= 0)
                            { best = ex; break; }
                    if (best == null) best = examples[0] as JObject;

                    var exampleId      = best?["id"]?.ToString();
                    var exampleProject = best?["project_name"]?.ToString() ?? "library";
                    var exampleType    = best?["detail_type"]?.ToString() ?? "";

                    if (string.IsNullOrEmpty(exampleId))
                        return JsonConvert.SerializeObject(new { success = false, error = "Library example missing ID." });

                    // 3. Fetch full-resolution image directly from the library API
                    var imgResp = await RevitMCPBridge.AgentFramework.ApiRetry.GetAsync(http, $"https://bimmonkey-production.up.railway.app/api/library/{exampleId}/image");
                    if (!imgResp.IsSuccessStatusCode)
                        return JsonConvert.SerializeObject(new { success = false, error = $"Could not fetch library image (example {exampleId}): {(int)imgResp.StatusCode}" });

                    var imgBytes       = await imgResp.Content.ReadAsByteArrayAsync();
                    var libraryBase64  = Convert.ToBase64String(imgBytes);
                    var libraryMime    = imgResp.Content.Headers.ContentType?.MediaType ?? "image/png";

                    // 4. Send both images to Claude vision — separate client (can't modify Timeout after first request)
                    var question = parameters?["question"]?.ToString()
                        ?? "Compare the Revit drawing (image 1) against the approved library reference (image 2). Identify: what matches the firm standard, what differs, and any quality or compliance issues.";

                    var requestBody = new
                    {
                        model = _selectedModel,
                        max_tokens = 2048,
                        messages = new[]
                        {
                            new
                            {
                                role = "user",
                                content = new object[]
                                {
                                    new { type = "text", text = $"Image 1 — Current Revit view: {viewName}" },
                                    new { type = "image", source = new { type = "base64", media_type = "image/png", data = revitBase64 } },
                                    new { type = "text", text = $"Image 2 — Approved library reference: {exampleProject} ({exampleType})" },
                                    new { type = "image", source = new { type = "base64", media_type = libraryMime, data = libraryBase64 } },
                                    new { type = "text", text = question }
                                }
                            }
                        }
                    };

                    var parsed   = await PostAnthropicMessageAsync(requestBody, 90);
                    var analysis = ExtractTextBlock(parsed) ?? parsed.ToString();

                    return JsonConvert.SerializeObject(new
                    {
                        success = true,
                        result  = new { viewName, referenceExample = exampleProject, detailType = exampleType, analysis, comparedAt = DateTime.Now.ToString("o") }
                    });
                }
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { success = false, error = ex.Message });
            }
        }

        /// <summary>
        /// Query the BIM Monkey approved library on Railway using the firm's API key.
        /// </summary>
        private async Task<string> HandleQueryLibraryAsync(JObject parameters)
        {
            if (string.IsNullOrEmpty(_bimMonkeyApiKey))
                return JsonConvert.SerializeObject(new { success = false, error = "BIM Monkey API key not configured. Open Settings and enter your key." });

            try
            {
                var endpoint = parameters?["endpoint"]?.ToString() ?? "sheets";
                var projectName = parameters?["projectName"]?.ToString();

                var url = string.IsNullOrEmpty(projectName)
                    ? $"https://bimmonkey-production.up.railway.app/api/training/{endpoint}"
                    : $"https://bimmonkey-production.up.railway.app/api/training/project/{Uri.EscapeDataString(projectName)}/{endpoint}";

                using (var client = new System.Net.Http.HttpClient())
                {
                    client.DefaultRequestHeaders.Add("Authorization", $"Bearer {_bimMonkeyApiKey}");
                    client.Timeout = TimeSpan.FromSeconds(15);
                    var resp = await client.GetAsync(url);
                    var body = await resp.Content.ReadAsStringAsync();
                    if (!resp.IsSuccessStatusCode)
                        return JsonConvert.SerializeObject(new { success = false, error = $"Library API returned {(int)resp.StatusCode}: {body}" });
                    return JsonConvert.SerializeObject(new { success = true, data = JToken.Parse(body) });
                }
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { success = false, error = ex.Message });
            }
        }

        private async Task<string> HandleListRedlineSessionsAsync(JObject _)
        {
            if (string.IsNullOrEmpty(_bimMonkeyApiKey))
                return JsonConvert.SerializeObject(new { success = false, error = "BIM Monkey API key not configured." });
            try
            {
                using var client = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(15) };
                client.DefaultRequestHeaders.Add("Authorization", $"Bearer {_bimMonkeyApiKey}");
                var resp = await RevitMCPBridge.AgentFramework.ApiRetry.GetAsync(client, "https://bimmonkey-production.up.railway.app/api/redlines");
                var body = await resp.Content.ReadAsStringAsync();
                if (!resp.IsSuccessStatusCode)
                    return JsonConvert.SerializeObject(new { success = false, error = $"Redlines API returned {(int)resp.StatusCode}: {body}" });
                return JsonConvert.SerializeObject(new { success = true, data = JToken.Parse(body) });
            }
            catch (Exception ex) { return JsonConvert.SerializeObject(new { success = false, error = ex.Message }); }
        }

        private async Task<string> HandleGetRedlineSessionAsync(JObject parameters)
        {
            if (string.IsNullOrEmpty(_bimMonkeyApiKey))
                return JsonConvert.SerializeObject(new { success = false, error = "BIM Monkey API key not configured." });
            var sessionId = parameters?["sessionId"]?.ToObject<int?>();
            if (sessionId == null)
                return JsonConvert.SerializeObject(new { success = false, error = "sessionId is required" });
            try
            {
                using var client = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(15) };
                client.DefaultRequestHeaders.Add("Authorization", $"Bearer {_bimMonkeyApiKey}");
                var resp = await RevitMCPBridge.AgentFramework.ApiRetry.GetAsync(client, $"https://bimmonkey-production.up.railway.app/api/redlines/{sessionId}");
                var body = await resp.Content.ReadAsStringAsync();
                if (!resp.IsSuccessStatusCode)
                    return JsonConvert.SerializeObject(new { success = false, error = $"Redlines API returned {(int)resp.StatusCode}: {body}" });
                return JsonConvert.SerializeObject(new { success = true, data = JToken.Parse(body) });
            }
            catch (Exception ex) { return JsonConvert.SerializeObject(new { success = false, error = ex.Message }); }
        }

        private async Task<string> HandleViewRedlinePageAsync(JObject parameters)
        {
            if (string.IsNullOrEmpty(_bimMonkeyApiKey))
                return JsonConvert.SerializeObject(new { success = false, error = "BIM Monkey API key not configured." });
            var sessionId  = parameters?["sessionId"]?.ToObject<int?>();
            var pageNumber = parameters?["pageNumber"]?.ToObject<int?>();
            if (sessionId == null || pageNumber == null)
                return JsonConvert.SerializeObject(new { success = false, error = "sessionId and pageNumber are required" });

            try
            {
                // Attempt live vision: fetch image then run Anthropic vision call
                string liveAnalysis = await TryLiveRedlineVisionAsync(sessionId.Value, pageNumber.Value);
                if (liveAnalysis != null)
                    return JsonConvert.SerializeObject(new { success = true, sessionId, pageNumber, analysis = liveAnalysis });

                // Fallback: return stored analysis text from the DB
                using var sessionClient = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(15) };
                sessionClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {_bimMonkeyApiKey}");
                var sResp = await RevitMCPBridge.AgentFramework.ApiRetry.GetAsync(sessionClient, $"https://bimmonkey-production.up.railway.app/api/redlines/{sessionId}");
                if (sResp.IsSuccessStatusCode)
                {
                    var sBody   = await sResp.Content.ReadAsStringAsync();
                    var session = JObject.Parse(sBody);
                    var page    = (session["pages"] as JArray)?.FirstOrDefault(p => p["page_number"]?.ToObject<int>() == pageNumber);
                    var stored  = page?["review_text"]?.ToString();
                    if (!string.IsNullOrEmpty(stored))
                        return JsonConvert.SerializeObject(new { success = true, sessionId, pageNumber, analysis = stored, source = "stored" });
                }

                return JsonConvert.SerializeObject(new { success = false, error = "Could not fetch page image and no stored analysis found." });
            }
            catch (Exception ex) { return JsonConvert.SerializeObject(new { success = false, error = ex.Message }); }
        }

        // Returns vision analysis string on success, null if image unavailable or no Anthropic key
        private async Task<string> TryLiveRedlineVisionAsync(int sessionId, int pageNumber)
        {
            try
            {
                if (string.IsNullOrEmpty(_apiKey) && !_useInferenceProxy) return null;

                using var imgClient = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(30) };
                var imageUrl = $"https://bimmonkey-production.up.railway.app/api/redlines/{sessionId}/pages/{pageNumber}/image?key={Uri.EscapeDataString(_bimMonkeyApiKey)}";
                var imgResp = await imgClient.GetAsync(imageUrl);
                if (!imgResp.IsSuccessStatusCode) return null;

                var imgBytes = await imgResp.Content.ReadAsByteArrayAsync();
                var base64   = Convert.ToBase64String(imgBytes);
                var mime     = imgResp.Content.Headers.ContentType?.MediaType ?? "image/png";

                var requestBody = new
                {
                    model      = "claude-haiku-4-5-20251001",
                    max_tokens = 2048,
                    messages   = new[]
                    {
                        new
                        {
                            role    = "user",
                            content = new object[]
                            {
                                new { type = "image", source = new { type = "base64", media_type = mime, data = base64 } },
                                new { type = "text", text = $"This is page {pageNumber} of a redline review. Describe all markups, revision clouds, annotations, and handwritten notes visible. Be specific about what changes are being requested and where on the sheet they appear." }
                            }
                        }
                    }
                };
                var parsed = await PostAnthropicMessageAsync(requestBody, 60);
                return ExtractTextBlock(parsed);
            }
            catch { return null; }
        }

        private async Task<string> HandleLookupZillowPhotosAsync(JObject parameters)
        {
            if (string.IsNullOrEmpty(_bimMonkeyApiKey))
                return JsonConvert.SerializeObject(new { success = false, error = "BIM Monkey API key not configured." });

            var zpid    = parameters?["zpid"]?.ToString()?.Trim();
            var address = parameters?["address"]?.ToString()?.Trim();
            if (string.IsNullOrEmpty(zpid) && string.IsNullOrEmpty(address))
                return JsonConvert.SerializeObject(new { success = false, error = "Provide either zpid (e.g. '48677810') or address (e.g. '3421 28th Ave W, Seattle, WA')" });

            try
            {
                var query = !string.IsNullOrEmpty(zpid)
                    ? $"zpid={Uri.EscapeDataString(zpid)}"
                    : $"address={Uri.EscapeDataString(address)}";
                using var client = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(30) };
                client.DefaultRequestHeaders.Add("Authorization", $"Bearer {_bimMonkeyApiKey}");
                var resp = await RevitMCPBridge.AgentFramework.ApiRetry.GetAsync(client, $"https://bimmonkey-production.up.railway.app/api/zillow/analyze?{query}");
                var body = await resp.Content.ReadAsStringAsync();
                if (!resp.IsSuccessStatusCode)
                    return JsonConvert.SerializeObject(new { success = false, error = $"Photo lookup failed: {body}" });

                var data         = JObject.Parse(body);
                var photos       = data["photos"] as JArray ?? new JArray();
                var matchedAddr  = data["address"]?.ToString();

                return JsonConvert.SerializeObject(new
                {
                    success    = true,
                    zpid,
                    address    = matchedAddr,
                    photoCount = photos.Count,
                    photos     = photos.Select(p => new
                    {
                        url         = p["url"]?.ToString(),
                        caption     = p["caption"]?.ToString(),
                        subjectType = p["subjectType"]?.ToString()
                    }).ToList(),
                    note = "Photos are publicly accessible JPEGs — pass the URLs directly to Claude vision for analysis. Analyze all photos and narrate what you observe room by room: mechanical systems, unusual fixtures, materials, spatial constraints, ceiling heights. Ask before modeling each item."
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { success = false, error = ex.Message });
            }
        }

        private async Task<string> HandleParcelLookupAsync(JObject parameters)
        {
            if (string.IsNullOrEmpty(_bimMonkeyApiKey))
                return JsonConvert.SerializeObject(new { success = false, error = "BIM Monkey API key not configured." });
            var address = parameters?["address"]?.ToString();
            if (string.IsNullOrEmpty(address))
                return JsonConvert.SerializeObject(new { success = false, error = "address parameter is required" });
            try
            {
                using (var client = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(25) })
                {
                    client.DefaultRequestHeaders.Add("Authorization", $"Bearer {_bimMonkeyApiKey}");
                    var body = new System.Net.Http.StringContent(
                        new JObject { ["address"] = address }.ToString(Newtonsoft.Json.Formatting.None),
                        System.Text.Encoding.UTF8, "application/json");
                    var bodyZoning = new System.Net.Http.StringContent(
                        new JObject { ["address"] = address }.ToString(Newtonsoft.Json.Formatting.None),
                        System.Text.Encoding.UTF8, "application/json");

                    var parcelTask = RevitMCPBridge.AgentFramework.ApiRetry.PostAsync(client,
                        "https://bimmonkey-production.up.railway.app/api/parcel/lookup", body);
                    var zoningTask = RevitMCPBridge.AgentFramework.ApiRetry.PostAsync(client,
                        "https://bimmonkey-production.up.railway.app/api/zoning/lookup", bodyZoning);

                    await System.Threading.Tasks.Task.WhenAll(parcelTask, zoningTask);

                    var parcelRaw = await parcelTask.Result.Content.ReadAsStringAsync();
                    if (!parcelTask.Result.IsSuccessStatusCode)
                        return JsonConvert.SerializeObject(new { success = false, error = $"Parcel lookup failed ({(int)parcelTask.Result.StatusCode}): {parcelRaw}" });

                    var merged = JObject.Parse(parcelRaw);

                    if (zoningTask.Result.IsSuccessStatusCode)
                    {
                        var zoningRaw = await zoningTask.Result.Content.ReadAsStringAsync();
                        var zoning = JObject.Parse(zoningRaw);
                        foreach (var field in new[] { "zoningDescription", "zoningCategory", "setbacks", "far", "maxHeight", "lotCoverage", "parking", "density", "permittedUses", "conditionalUses", "overlays" })
                            if (zoning[field] != null) merged[field] = zoning[field];
                    }

                    return JsonConvert.SerializeObject(new { success = true, data = merged });
                }
            }
            catch (Exception ex) { return JsonConvert.SerializeObject(new { success = false, error = ex.Message }); }
        }

        private async Task<string> HandleClimateLookupAsync(JObject parameters)
        {
            if (string.IsNullOrEmpty(_bimMonkeyApiKey))
                return JsonConvert.SerializeObject(new { success = false, error = "BIM Monkey API key not configured." });
            var address = parameters?["address"]?.ToString();
            if (string.IsNullOrEmpty(address))
                return JsonConvert.SerializeObject(new { success = false, error = "address parameter is required" });
            try
            {
                using (var client = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(30) })
                {
                    client.DefaultRequestHeaders.Add("Authorization", $"Bearer {_bimMonkeyApiKey}");
                    var body = new JObject { ["address"] = address }.ToString(Newtonsoft.Json.Formatting.None);
                    var resp = await RevitMCPBridge.AgentFramework.ApiRetry.PostAsync(client,
                        "https://bimmonkey-production.up.railway.app/api/climate/lookup",
                        new System.Net.Http.StringContent(body, System.Text.Encoding.UTF8, "application/json"));
                    var raw = await resp.Content.ReadAsStringAsync();
                    if (!resp.IsSuccessStatusCode)
                        return JsonConvert.SerializeObject(new { success = false, error = $"Climate lookup failed ({(int)resp.StatusCode}): {raw}" });
                    return JsonConvert.SerializeObject(new { success = true, data = JToken.Parse(raw) });
                }
            }
            catch (Exception ex) { return JsonConvert.SerializeObject(new { success = false, error = ex.Message }); }
        }

        private async Task<string> HandleFetchUrlAsync(JObject parameters)
        {
            var url = parameters?["url"]?.ToString();
            if (string.IsNullOrEmpty(url))
                return JsonConvert.SerializeObject(new { success = false, error = "url parameter is required" });
            if (!url.StartsWith("http://") && !url.StartsWith("https://"))
                return JsonConvert.SerializeObject(new { success = false, error = "url must start with http:// or https://" });

            var timeoutSec = parameters?["timeout"]?.Value<int>() ?? 15;
            try
            {
                using (var client = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(timeoutSec) })
                {
                    client.DefaultRequestHeaders.Add("User-Agent",
                        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0 Safari/537.36");
                    client.DefaultRequestHeaders.Add("Accept", "text/html,application/xhtml+xml,application/json,text/plain,*/*");

                    var resp = await client.GetAsync(url);
                    var raw = await resp.Content.ReadAsStringAsync();
                    var contentType = resp.Content.Headers.ContentType?.MediaType ?? "";

                    string text;
                    if (contentType.Contains("html"))
                    {
                        // Strip script/style blocks, then all tags, collapse whitespace
                        text = System.Text.RegularExpressions.Regex.Replace(raw, @"<script[\s\S]*?</script>", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                        text = System.Text.RegularExpressions.Regex.Replace(text, @"<style[\s\S]*?</style>", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                        text = System.Text.RegularExpressions.Regex.Replace(text, @"<[^>]+>", " ");
                        text = System.Text.RegularExpressions.Regex.Replace(text, @"\s{2,}", " ").Trim();
                    }
                    else
                    {
                        text = raw;
                    }

                    const int maxChars = 30000;
                    bool truncated = text.Length > maxChars;
                    if (truncated) text = text.Substring(0, maxChars);

                    return JsonConvert.SerializeObject(new
                    {
                        success = true,
                        url,
                        statusCode = (int)resp.StatusCode,
                        contentType,
                        length = text.Length,
                        truncated,
                        content = text
                    });
                }
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { success = false, url, error = ex.Message });
            }
        }

        private async Task<string> HandleLookupBuildingFootprintAsync(JObject parameters)
        {
            double lat = 0, lng = 0;
            string displayName = null;

            // Use provided coordinates if available (skips geocoding — use after parcelLookup)
            if (parameters?["lat"] != null && parameters?["lng"] != null)
            {
                lat = parameters["lat"].Value<double>();
                lng = parameters["lng"].Value<double>();
            }
            else
            {
                var address = parameters?["address"]?.ToString();
                if (string.IsNullOrEmpty(address))
                    return JsonConvert.SerializeObject(new { success = false, error = "Either 'address' or 'lat'+'lng' is required" });
                try
                {
                    using (var geoClient = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(15) })
                    {
                        geoClient.DefaultRequestHeaders.Add("User-Agent", "BimMonkey/1.0 (contact@bimmonkey.ai)");
                        var geoUrl = $"https://nominatim.openstreetmap.org/search?q={Uri.EscapeDataString(address)}&format=json&limit=1";
                        var geoJson = await (await geoClient.GetAsync(geoUrl)).Content.ReadAsStringAsync();
                        var geoData = JArray.Parse(geoJson);
                        if (!geoData.Any())
                            return JsonConvert.SerializeObject(new { success = false, error = $"Could not geocode: {address}. Include city and state, e.g. '3421 28th Ave W, Seattle, WA'." });
                        lat = geoData[0]["lat"].Value<double>();
                        lng = geoData[0]["lon"].Value<double>();
                        displayName = geoData[0]["display_name"]?.ToString();
                    }
                }
                catch (Exception ex) { return JsonConvert.SerializeObject(new { success = false, error = $"Geocoding failed: {ex.Message}" }); }
            }

            try
            {
                using (var osmClient = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(30) })
                {
                    osmClient.DefaultRequestHeaders.Add("User-Agent", "BimMonkey/1.0 (contact@bimmonkey.ai)");

                    var query = $"[out:json];way[\"building\"](around:100,{lat},{lng});out geom;";
                    var postContent = new System.Net.Http.StringContent($"data={Uri.EscapeDataString(query)}", System.Text.Encoding.UTF8, "application/x-www-form-urlencoded");

                    // Try primary then fallback mirror
                    string[] overpassEndpoints = {
                        "https://overpass-api.de/api/interpreter",
                        "https://overpass.kumi.systems/api/interpreter"
                    };
                    string osmRaw = null;
                    string usedEndpoint = null;
                    foreach (var endpoint in overpassEndpoints)
                    {
                        try
                        {
                            var r = await osmClient.PostAsync(endpoint,
                                new System.Net.Http.StringContent($"data={Uri.EscapeDataString(query)}", System.Text.Encoding.UTF8, "application/x-www-form-urlencoded"));
                            var raw = await r.Content.ReadAsStringAsync();
                            if (raw.TrimStart().StartsWith("{")) { osmRaw = raw; usedEndpoint = endpoint; break; }
                        }
                        catch { /* try next mirror */ }
                    }
                    if (osmRaw == null)
                        return JsonConvert.SerializeObject(new { success = false, lat, lng, error = "Overpass API is temporarily unavailable (both mirrors returned errors). Try again in a few minutes." });
                    var osmData = JObject.Parse(osmRaw);
                    var elements = osmData["elements"] as JArray;

                    if (elements == null || !elements.Any())
                        return JsonConvert.SerializeObject(new
                        {
                            success = false, lat, lng,
                            error = "No building footprint found in OpenStreetMap at this location. The building may not yet be mapped in OSM (coverage is ~90% for US structures). Try parcelLookup to get permit drawings instead."
                        });

                    // Pick the building whose centroid is closest to the query point
                    JObject bestBuilding = null;
                    JArray bestGeometry = null;
                    double bestDist = double.MaxValue;
                    foreach (JObject elem in elements)
                    {
                        var geom = elem["geometry"] as JArray;
                        if (geom == null || !geom.Any()) continue;
                        var cLat = geom.Average(g => g["lat"].Value<double>());
                        var cLng = geom.Average(g => g["lon"].Value<double>());
                        var dist = (cLat - lat) * (cLat - lat) + (cLng - lng) * (cLng - lng);
                        if (dist < bestDist) { bestDist = dist; bestBuilding = elem; bestGeometry = geom; }
                    }

                    if (bestGeometry == null)
                        return JsonConvert.SerializeObject(new { success = false, lat, lng, error = "Building found in OSM but geometry is missing." });

                    // Convert lat/lng polygon → feet relative to building centroid
                    var centLat = bestGeometry.Average(g => g["lat"].Value<double>());
                    var centLng = bestGeometry.Average(g => g["lon"].Value<double>());
                    const double FT_PER_DEG_LAT = 364320.0;
                    var ftPerDegLng = FT_PER_DEG_LAT * Math.Cos(centLat * Math.PI / 180.0);

                    var allVerts = bestGeometry.Select(g => new
                    {
                        x = Math.Round((g["lon"].Value<double>() - centLng) * ftPerDegLng, 3),
                        y = Math.Round((g["lat"].Value<double>() - centLat) * FT_PER_DEG_LAT, 3)
                    }).ToList();

                    // OSM polygons repeat first node at end — remove the duplicate
                    var verts = (allVerts.Count > 1 && allVerts[0].x == allVerts[allVerts.Count - 1].x && allVerts[0].y == allVerts[allVerts.Count - 1].y)
                        ? allVerts.Take(allVerts.Count - 1).ToList()
                        : allVerts;

                    var xs = verts.Select(v => v.x).ToList();
                    var ys = verts.Select(v => v.y).ToList();
                    var tags = bestBuilding["tags"] as JObject;

                    return JsonConvert.SerializeObject(new
                    {
                        success = true,
                        source = "OpenStreetMap",
                        displayName,
                        lat, lng,
                        osmId = bestBuilding["id"]?.ToString(),
                        buildingType = tags?["building"]?.ToString() ?? "yes",
                        levels = tags?["building:levels"]?.ToString(),
                        approximateWidthFt = Math.Round(xs.Max() - xs.Min(), 1),
                        approximateDepthFt = Math.Round(ys.Max() - ys.Min(), 1),
                        vertexCount = verts.Count,
                        points = verts.Select(v => new double[] { v.x, v.y, 0.0 }).ToList(),
                        note = "Pass 'points' to callMCPMethod('createWallsFromPolyline', {points, levelId, height:10, closed:true}) to place exterior walls."
                    });
                }
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { success = false, lat, lng, error = $"OSM query failed: {ex.Message}" });
            }
        }

        private async Task<string> ExecuteMCPMethodAsync(string methodName, JObject parameters)
        {
            // Handle local tools (knowledge base) - don't need MCP
            if (methodName == "listKnowledgeFiles")
            {
                return await Task.FromResult(ListKnowledgeFiles());
            }
            if (methodName == "getKnowledgeFile")
            {
                var fileName = parameters?["fileName"]?.ToString();
                if (string.IsNullOrEmpty(fileName))
                {
                    return await Task.FromResult(JsonConvert.SerializeObject(new { success = false, error = "fileName parameter is required" }));
                }
                var content = await LoadKnowledgeFileAsync(fileName);
                return JsonConvert.SerializeObject(new { success = true, fileName = fileName, content = content });
            }

            // Playwright browser tools — route to Playwright MCP process
            if (methodName.StartsWith("browser_") && _playwright != null && _playwright.IsConnected)
            {
                if (methodName == "browser_navigate")
                {
                    var url = parameters?["url"]?.ToString() ?? "";
                    if (url.Contains("app.bimmonkey.ai"))
                        await EnsurePlaywrightAuthAsync();
                }
                return await _playwright.CallToolAsync(methodName, parameters);
            }

            // Compare current Revit view against a library reference screenshot
            if (methodName == "compareViewToLibrary")
                return await HandleCompareViewToLibraryAsync(parameters);

            // Vision on arbitrary image URLs (Zillow photos, Street View, any
            // web JPEG/PNG) — the gap that left agents unable to "see" listing
            // photos: analyzeView is viewport-only and screenshots never enter
            // the conversation. Downloads server-side then sends base64 via
            // PostAnthropicMessageAsync (honors Private AI proxy routing).
            if (methodName == "analyzeImage")
                return await HandleAnalyzeImageAsync(parameters);

            // Vector detail replication: exact linework from CAD-exported PDFs
            // in the training library — imports geometry directly, never through
            // the model (the SVG would blow the tool-result budget and isn't
            // something the model needs to read).
            if (methodName == "listDetailVectors")
                return await HandleListDetailVectorsAsync(parameters);
            if (methodName == "importDetailVector")
                return await HandleImportDetailVectorAsync(parameters);

            // Handle vision analysis — inject whichever key is available
            if (methodName == "analyzeView")
            {
                // Work on a COPY. AgentCore hands us the same JObject it keeps as the
                // tool_use input in the conversation history; mutating it wrote the
                // Anthropic key and model name into the model's own context (sent back
                // on every later turn, visible to the model, saved with the session).
                // Found 10/7/2026 when Banana Chat itself flagged it to Barrett.
                parameters = parameters != null ? (JObject)parameters.DeepClone() : new JObject();
                parameters["model"] = _selectedModel;
                // Private AI firms route vision through the backend proxy (their
                // Bedrock) — never the local Anthropic key, which would bypass it.
                // Passthrough firms also go through the server, but the server must
                // bill the user's key, not ours: hand it over as passthroughKey so the
                // vision route forwards it exactly like the chat route (2026-11-04).
                if (!string.IsNullOrEmpty(_apiKey) && !_useInferenceProxy)
                    parameters["apiKey"] = _apiKey;
                else if (!string.IsNullOrEmpty(_bimMonkeyApiKey))
                {
                    parameters["bimMonkeyApiKey"] = _bimMonkeyApiKey;
                    if (_serverPassthrough && !string.IsNullOrEmpty(_apiKey)) parameters["passthroughKey"] = _apiKey;
                }
                else
                    return JsonConvert.SerializeObject(new { success = false, error = "Vision analysis requires a BIM Monkey API key. Open Settings and enter your key." });
                var visionResult = await ExecuteMCPWithRetryAsync("analyzeView", parameters);
                try
                {
                    var vr = JObject.Parse(visionResult);
                    var analysisText = vr["result"]?["analysis"]?.ToString() ?? "";
                    if (vr["success"]?.ToObject<bool>() == true &&
                        (analysisText.Length < 10 || analysisText == "No analysis available"))
                    {
                        // Content-level failure: transport succeeded but vision saw nothing useful.
                        TelemetryService.Track(_bimMonkeyApiKey, "quality_failure",
                            toolName: "analyzeView", metadata: new { reason = "empty_analysis" });
                    }
                }
                catch { }
                return visionResult;
            }

            // Collaboration from Revit (2026-11-25): publish an issued set / manage collaborator links. Both confirm-gated.
            if (methodName == "publishSet")
                return await HandlePublishSetAsync(parameters);
            if (methodName == "revokeCollaborator")
                return await HandleRevokeCollaboratorAsync(parameters);
            if (methodName == "getCollaboratorQuestions")
                return await HandleCollaboratorQuestionsAsync(parameters);
            if (methodName == "inviteCollaborator")
                return await HandleInviteCollaboratorAsync(parameters);
            if (methodName == "getReceivedSets" || methodName == "askReceivedSet")
                return await HandleReceivedSetsAsync(methodName, parameters);
            if (methodName == "answerCollaboratorQuestion")
                return await HandleAnswerCollaboratorQuestionAsync(parameters);

            // First-line support agent (docs/support-agent.md §3.3) — server-side answer on BIM Monkey's key
            if (methodName == "support_help")
                return await HandleSupportHelpAsync(parameters);
            if (methodName == "support_escalate")
                return await HandleSupportEscalateAsync(parameters);

            // BIM Monkey: query the approved library on Railway
            if (methodName == "queryLibrary")
                return await HandleQueryLibraryAsync(parameters);

            // BIM Monkey: parcel + zoning lookup
            if (methodName == "parcelLookup")
                return await HandleParcelLookupAsync(parameters);

            // BIM Monkey: climate zone + design conditions lookup
            if (methodName == "climateLookup")
                return await HandleClimateLookupAsync(parameters);

            // Web fetch — Barrett can paste any URL and Claude will read its text content
            if (methodName == "fetchUrl")
                return await HandleFetchUrlAsync(parameters);

            // Building footprint from OpenStreetMap — works for any US/global address
            if (methodName == "lookupBuildingFootprint")
                return await HandleLookupBuildingFootprintAsync(parameters);

            // Zillow listing photos for as-built vision analysis
            if (methodName == "lookupZillowPhotos")
                return await HandleLookupZillowPhotosAsync(parameters);

            // BIM Monkey: web app redline library
            if (methodName == "listRedlineSessions")
                return await HandleListRedlineSessionsAsync(parameters);
            if (methodName == "getRedlineSession")
                return await HandleGetRedlineSessionAsync(parameters);
            if (methodName == "viewRedlinePage")
                return await HandleViewRedlinePageAsync(parameters);

            // Handle file operation tools locally
            var fileResult = await HandleFileOperationAsync(methodName, parameters);
            if (fileResult != null)
            {
                return fileResult;
            }

            // Handle project note storage (backend-synced)
            if (methodName == "projectNoteStore")
            {
                return await HandleProjectNoteStoreAsync(parameters);
            }

            // Handle memory tools locally
            var memoryResult = await HandleMemoryOperationAsync(methodName, parameters);
            if (memoryResult != null)
            {
                return memoryResult;
            }

            // saveScript — POST to Railway /api/scripts; runs from ribbon with zero tokens
            if (methodName == "saveScript")
            {
                try
                {
                    var name        = parameters?["name"]?.ToString()?.Trim();
                    var description = parameters?["description"]?.ToString()?.Trim() ?? "";
                    var code        = parameters?["code"]?.ToString()?.Trim();
                    var usings      = parameters?["usings"] as Newtonsoft.Json.Linq.JArray ?? new Newtonsoft.Json.Linq.JArray();

                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(code))
                        return JsonConvert.SerializeObject(new { success = false, error = "saveScript requires name and code" });

                    using (var client = new System.Net.Http.HttpClient())
                    {
                        client.Timeout = TimeSpan.FromSeconds(15);
                        client.DefaultRequestHeaders.Add("Authorization", $"Bearer {_bimMonkeyApiKey}");
                        var payload = new System.Net.Http.StringContent(
                            JsonConvert.SerializeObject(new { name, description, code, usings }),
                            System.Text.Encoding.UTF8,
                            "application/json");
                        var resp = await RevitMCPBridge.AgentFramework.ApiRetry.PostAsync(client,
                            "https://bimmonkey-production.up.railway.app/api/scripts", payload);
                        var respText = await resp.Content.ReadAsStringAsync();
                        if (!resp.IsSuccessStatusCode)
                            return JsonConvert.SerializeObject(new { success = false, error = $"API error {(int)resp.StatusCode}: {respText}" });
                        // Counts only: was a script kept, and does it take inputs (the reusable kind)?
                        try { TelemetryService.Track(_bimMonkeyApiKey, "script_reuse_offer", metadata: new { outcome = "saved", with_inputs = ScriptParameters.Parse(code).Count > 0, chars = code.Length }); } catch { }
                        return JsonConvert.SerializeObject(new { success = true, message = $"Script '{name}' saved to your automation library. Run it anytime from BIM Monkey → Automation → Scripts — zero tokens." });
                    }
                }
                catch (Exception ex)
                {
                    return JsonConvert.SerializeObject(new { success = false, error = ex.Message });
                }
            }

            // saveSkill — POST to Railway /api/skills so it appears in the web app and ribbon
            if (methodName == "saveSkill")
            {
                try
                {
                    var slug        = parameters?["slug"]?.ToString();
                    var name        = parameters?["name"]?.ToString();
                    var description = parameters?["description"]?.ToString();
                    var type        = parameters?["type"]?.ToString() ?? "workflow";
                    var rawContent  = parameters?["content"]?.ToString();

                    if (string.IsNullOrWhiteSpace(slug) || string.IsNullOrWhiteSpace(rawContent))
                        return JsonConvert.SerializeObject(new { success = false, error = "saveSkill requires slug and content" });

                    // Prefix C# scripts so invocation routing can detect them on retrieval
                    var content = type == "revit-script"
                        ? $"[revit-script]\n{rawContent}"
                        : rawContent;

                    using (var client = new System.Net.Http.HttpClient())
                    {
                        client.DefaultRequestHeaders.Add("Authorization", $"Bearer {_bimMonkeyApiKey}");
                        var payload = new System.Net.Http.StringContent(
                            JsonConvert.SerializeObject(new { slug, name, description, content, scope = "revit" }),
                            System.Text.Encoding.UTF8,
                            "application/json");
                        var resp = await RevitMCPBridge.AgentFramework.ApiRetry.PostAsync(client,
                            "https://bimmonkey-production.up.railway.app/api/skills", payload);
                        var respText = await resp.Content.ReadAsStringAsync();
                        if (!resp.IsSuccessStatusCode)
                            return JsonConvert.SerializeObject(new { success = false, error = $"API error {(int)resp.StatusCode}: {respText}" });
                        _cachedSkills = null; // invalidate so palette reloads on next /
                        return JsonConvert.SerializeObject(new { success = true, message = $"Skill '{name}' saved as /{slug} — visible in the Skills panel and web app." });
                    }
                }
                catch (Exception ex)
                {
                    return JsonConvert.SerializeObject(new { success = false, error = ex.Message });
                }
            }

            // callMCPMethod / listAllMethods — universal passthrough to the pipe
            // Claude calls callMCPMethod({method: "foo", parameters: {...}})
            // We unwrap and forward to the pipe as if Claude called "foo" directly.
            if (methodName == "callMCPMethod")
            {
                var innerMethod = parameters?["method"]?.ToString();
                if (string.IsNullOrEmpty(innerMethod))
                    return JsonConvert.SerializeObject(new { success = false, error = "callMCPMethod requires a 'method' parameter" });
                var innerParams = parameters?["parameters"] as JObject ?? new JObject();
                var callGuard = CheckDocumentGuard(innerMethod);
                if (callGuard != null) return callGuard;
                return await ExecuteMCPWithRetryAsync(innerMethod, innerParams);
            }
            if (methodName == "listAllMethods")
            {
                // Forward to the pipe's listMethods (or getMethods) endpoint
                return await ExecuteMCPWithRetryAsync("listMethods", parameters ?? new JObject());
            }

            // Document lock guard — stop write ops if wrong model is active
            var mcpGuard = CheckDocumentGuard(methodName);
            if (mcpGuard != null) return mcpGuard;

            // All other tools go through MCP with retry logic
            return await ExecuteMCPWithRetryAsync(methodName, parameters);
        }

        // Retry configuration
        private const int MaxRetryAttempts = 3;
        private const int InitialRetryDelayMs = 500;
        private const int MCPTimeoutMs = 30000;
        /// <summary>After this long with no answer from Revit, tell the user Revit is busy with them (dialog, active command).</summary>
        private const int RevitBusyNoticeMs = 10000;
        // In-flight request (2026-11-12): set once a request has been written to Revit, cleared when Revit answers anything.
        // A read timeout leaves it set, because Revit is still running that request (scripts of 17-45 min, Barrett 11/11).
        // A later request that cannot get through then says "Revit is still running the previous script" and returns at
        // once, instead of retrying the write for 46 s and reporting a connection error the model cannot act on.
        private static string _inFlightId, _inFlightMethod;
        private static DateTime _inFlightSince;
        private static readonly TimeSpan InFlightStaleAfter = TimeSpan.FromMinutes(30);
        private void ShowRevitStillRunningNotice(string method, int mins)
        {
            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    try { UpdateProgress($"Revit is still running the previous script ({mins} min so far). Nothing else can run until it finishes…"); }
                    catch { }
                }));
            }
            catch { }
        }
        private void ShowRevitBusyNotice(string methodName)
        {
            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    try { UpdateProgress("Waiting for Revit — close any open dialog or finish the current command, and this continues on its own…"); }
                    catch { }
                }));
            }
            catch { }
        }
        // Scripts, plans and batch/import operations can legitimately run for minutes
        // while Revit regenerates; 30 s made them "time out" with the change already
        // applied, and the retry re-sent the write (9/30/2026, Barrett).
        private const int MCPLongTimeoutMs = 120000;
        // Document-level operations and scripts routinely run for minutes on a model
        // that lives on a shared drive: 10/6/2026 Barrett's two opens "timed out" at
        // 120 s while Revit was still loading them (the pane then had to ask Revit
        // which documents were actually open). Revit is blocked for the duration
        // either way, so a longer wait costs nothing and avoids a false failure.
        private const int MCPVeryLongTimeoutMs = 600000;
        private static readonly string[] VeryLongRunningMethods =
        {
            "openDocument", "saveDocument", "saveAsTemplate", "closeDocument", "syncWithCentral",
            "purgeUnused", "reloadLinks", "createNewDocument", "switchDocument",
            "exportToIFC", "exportViewsToDWG", "exportSheetsToDWG", "batchExportDWG",
            "exportSheetsToPDF", "batchExportPDF", "exportToNWC", "batchExportImages",
            "executeRevitScript", "runSavedScript", "executePlan", "executeBatch"
        };
        private static readonly string[] LongRunningMethods =
        {
            "executeRevitScript", "runSavedScript", "executePlan", "executeBatch", "verifyBatch",
            "importSvgToDetail", "loadFamily", "loadAutodeskFamily", "generateVicinityMap",
            "analyzeRedlines", "createSheet", "placeViewOnSheet", "synthesize", "getLevels",
            "captureViewport", "captureViewportToBase64", "analyzeView"
        };
        private static readonly string[] ReadOnlyPrefixes =
        {
            "get", "list", "check", "verify", "ping", "find", "search", "calculate", "analyze",
            "export", "capture", "read", "query", "describe", "count", "is", "has", "recall", "memory"
        };
        private static int MCPTimeoutFor(string methodName)
            => VeryLongRunningMethods.Contains(methodName) ? MCPVeryLongTimeoutMs
             : LongRunningMethods.Contains(methodName) ? MCPLongTimeoutMs : MCPTimeoutMs;
        private static bool IsWriteMethod(string methodName)
            => !ReadOnlyPrefixes.Any(p => methodName.StartsWith(p, StringComparison.OrdinalIgnoreCase));

        // ── In-flight write guard ───────────────────────────────────────────────────────────────────────────────
        // Only WRITES are tracked. Set when a write is handed to Revit, cleared when Revit answers anything (requests run
        // in order on Revit's thread, so a later answer proves the earlier write finished). Kept set when the panel or
        // the server stopped waiting for a write, because the script is usually still running (17-45 min scripts,
        // 11/11) and re-sending it would run it twice (11/12). Before the guard refuses a request it asks the server —
        // not Revit — whether Revit's thread is actually busy (ping carries revitExecuting + queueDepth), so a guard
        // left behind by a capture that never answered clears itself on the next call instead of after 30 minutes.
        private static readonly object _inFlightGate = new object();
        private static void SetInFlight(string id, string method) { lock (_inFlightGate) { _inFlightId = id; _inFlightMethod = method; _inFlightSince = DateTime.UtcNow; } }
        private static void ClearInFlight() { lock (_inFlightGate) { _inFlightId = null; _inFlightMethod = null; } }
        private static bool TryGetInFlight(out string method, out int mins)
        {
            lock (_inFlightGate)
            {
                method = _inFlightMethod; mins = 0;
                if (_inFlightId == null) return false;
                var age = DateTime.UtcNow - _inFlightSince;
                if (age >= InFlightStaleAfter) { _inFlightId = null; _inFlightMethod = null; return false; }
                mins = Math.Max(1, (int)Math.Round(age.TotalMinutes));
                return true;
            }
        }

        private enum RevitProbe { Idle, Busy, Unreachable }

        /// <summary>
        /// Server-side answer (no Revit thread involved). Idle = queue empty and nothing executing; Busy = Revit is
        /// running or holding a request; Unreachable = the server itself did not answer (not listening, or an older
        /// build whose ping has no fields — treated as unknown, so the guard is dropped rather than trusted).
        /// </summary>
        private async Task<RevitProbe> ProbeRevitAsync()
        {
            var r = await RevitMCPBridge.Transport.PipeRpcClient.RequestAsync(PipeName, "{\"method\":\"ping\",\"params\":{}}", MCPConnectTimeout, MCPProbeTimeout);
            if (r.Outcome != RevitMCPBridge.Transport.PipeRpcOutcome.Ok || string.IsNullOrEmpty(r.Response)) return RevitProbe.Unreachable;
            try
            {
                var j = JObject.Parse(r.Response);
                var executing = j["revitExecuting"]?.ToObject<bool?>();
                var depth = j["queueDepth"]?.ToObject<int?>();
                if (executing == null || depth == null) return RevitProbe.Unreachable;
                return executing == false && depth == 0 ? RevitProbe.Idle : RevitProbe.Busy;
            }
            catch { return RevitProbe.Unreachable; }
        }

        /// <summary>
        /// Methods the server answers on its own thread without touching Revit's queue. Their answers prove nothing
        /// about an earlier write, so they never clear the in-flight guard.
        /// </summary>
        private static readonly HashSet<string> ServerInlineMethods = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ping", "getVersion", "getConfiguration", "reloadConfiguration", "getInstructions", "listMethods", "listAllMethods",
            "getMethodInfo", "getProjectInfo", "getModelInfo", "getOpenDocuments"
        };

        private static string BusyResponse(string busyMethod, int mins) => JsonConvert.SerializeObject(new
        {
            success = false,
            busy = true,
            error = $"Revit is still running the previous request ({busyMethod}, started about {mins} min ago) and cannot take another until it finishes. Wait for it to finish; do not resend that request and do not retry this one yet. If it has been running for many minutes, the script is doing far too much work in one pass — plan a smaller script for after it completes."
        });

        private static string WriteNoResendResponse(string methodName, int timeoutSec) => JsonConvert.SerializeObject(new
        {
            success = false,
            timedOut = true,
            error = RetryPolicy.WriteTimedOutMessage(methodName, timeoutSec)
        });

        /// <summary>
        /// Execute an MCP method over the pipe with bounded waits and the no-resend rule for writes.
        /// 2026-11-16: rewritten on Transport/PipeRpc.cs after the Snap-capture deadlock. One connection per request,
        /// so a request that Revit is slow to answer can never block the next one, and nothing here holds a lock.
        /// </summary>
        private async Task<string> ExecuteMCPWithRetryAsync(string methodName, JObject parameters)
        {
            var lastError = "";
            var request = new JObject
            {
                ["method"] = methodName,
                ["params"] = parameters ?? new JObject()
            };
            var requestJson = request.ToString(Formatting.None);
            var myId = Guid.NewGuid().ToString("N");
            var isWrite = IsWriteMethod(methodName);
            var timeoutMs = MCPTimeoutFor(methodName);

            for (int attempt = 1; attempt <= MaxRetryAttempts; attempt++)
            {
                // 1. Busy guard, verified against the server before it is believed.
                if (TryGetInFlight(out var busyMethod, out var busyMins))
                {
                    var probe = await ProbeRevitAsync();
                    if (probe != RevitProbe.Busy) ClearInFlight(); // Idle: it finished. Unreachable: let the request itself report why.
                    else
                    {
                        ShowRevitStillRunningNotice(busyMethod, busyMins);
                        TelemetryService.Track(_bimMonkeyApiKey, "revit_busy", toolName: methodName, metadata: new { in_flight = busyMethod, since_min = busyMins, attempt });
                        return BusyResponse(busyMethod, busyMins);
                    }
                }

                // 2. Send on a fresh connection. The transport returns within connect + response timeout, always.
                if (isWrite) SetInFlight(myId, methodName);
                var waitSw = System.Diagnostics.Stopwatch.StartNew();
                var reqTask = RevitMCPBridge.Transport.PipeRpcClient.RequestAsync(PipeName, requestJson, MCPConnectTimeout, TimeSpan.FromMilliseconds(timeoutMs));
                // 2026-11-11 ("BC has been painfully slow today"): Revit services our external event only when it is idle at the
                // top level; a dialog, sketch mode or a long regen holds the request. Say so after RevitBusyNoticeMs and record
                // the wait so it is a number in the weekly review.
                if (await Task.WhenAny(reqTask, Task.Delay(RevitBusyNoticeMs)) != reqTask)
                {
                    ShowRevitBusyNotice(methodName);
                    var waited = await reqTask;
                    TelemetryService.Track(_bimMonkeyApiKey, "revit_wait", toolName: methodName, durationMs: waitSw.ElapsedMilliseconds,
                        metadata: new { method = methodName, outcome = waited.Outcome == RevitMCPBridge.Transport.PipeRpcOutcome.Ok ? "answered" : "timeout", notice_after_ms = RevitBusyNoticeMs });
                }
                var r = await reqTask;

                switch (r.Outcome)
                {
                    case RevitMCPBridge.Transport.PipeRpcOutcome.Ok:
                    {
                        if (!ServerInlineMethods.Contains(methodName)) ClearInFlight(); // Revit answered: whatever ran before this is finished.
                        var response = r.Response;
                        if (string.IsNullOrEmpty(response))
                        {
                            lastError = "Empty response from MCP server";
                            if (attempt < MaxRetryAttempts) { await Task.Delay(InitialRetryDelayMs * attempt); continue; }
                            break;
                        }
                        try
                        {
                            var parsed = JObject.Parse(response);
                            if (parsed["success"]?.ToObject<bool>() == false)
                            {
                                var error = parsed["error"]?.ToString() ?? "Unknown error";
                                // Governance denials are policy decisions, never transient — exactly one attempt, no retry.
                                if (parsed["errorCode"]?.ToString() == "POLICY_DENIED") return response;
                                // 2026-11-12: a server-side TIMEOUT cancels only the QUEUED action; a script already running on the
                                // Revit thread finishes anyway. Writes are never re-sent after a timeout; reads still are.
                                var errorCode = parsed["errorCode"]?.ToString();
                                if (RetryPolicy.IsServerTimeout(errorCode, error) && isWrite)
                                {
                                    SetInFlight(myId, methodName); // it may still be running: guard the next write
                                    var timeoutSec = (parsed["timeoutMs"]?.ToObject<int?>() ?? timeoutMs) / 1000;
                                    TelemetryService.Track(_bimMonkeyApiKey, "write_timeout", toolName: methodName,
                                        metadata: new { source = "server", attempt, timeout_s = timeoutSec, error_code = errorCode });
                                    return WriteNoResendResponse(methodName, timeoutSec);
                                }
                                if (!IsRetryableError(error)) return response; // deterministic: it will fail the same way again
                                lastError = error;
                                if (attempt < MaxRetryAttempts) { await Task.Delay(InitialRetryDelayMs * attempt); continue; }
                            }
                        }
                        catch { } // not JSON: hand it back as-is
                        return response;
                    }
                    case RevitMCPBridge.Transport.PipeRpcOutcome.Timeout:
                    {
                        TelemetryService.Track(_bimMonkeyApiKey, "pipe_reconnect", toolName: methodName, metadata: new { reason = "read_timeout", attempt, write = isWrite });
                        if (isWrite)
                        {
                            // Still queued or running in Revit; re-sending would run it twice. The guard stays set.
                            TelemetryService.Track(_bimMonkeyApiKey, "write_timeout", toolName: methodName, metadata: new { source = "panel", attempt, timeout_s = timeoutMs / 1000 });
                            return WriteNoResendResponse(methodName, timeoutMs / 1000);
                        }
                        lastError = $"'{methodName}' did not answer within {timeoutMs / 1000} s";
                        if (attempt < MaxRetryAttempts) { await Task.Delay(InitialRetryDelayMs * attempt * 2); continue; }
                        break;
                    }
                    case RevitMCPBridge.Transport.PipeRpcOutcome.ConnectFailed:
                    {
                        if (isWrite) ClearInFlight(); // it never reached Revit
                        TelemetryService.Track(_bimMonkeyApiKey, "pipe_reconnect", toolName: methodName, metadata: new { reason = "connect_failed", attempt, write = isWrite });
                        lastError = "Revit's BIM Monkey server is not listening (restart it from the BIM Monkey ribbon, or reopen the document)";
                        if (attempt < MaxRetryAttempts) { await Task.Delay(InitialRetryDelayMs * attempt); continue; }
                        break;
                    }
                    case RevitMCPBridge.Transport.PipeRpcOutcome.WriteFailed:
                    case RevitMCPBridge.Transport.PipeRpcOutcome.Closed:
                    {
                        TelemetryService.Track(_bimMonkeyApiKey, "pipe_reconnect", toolName: methodName, metadata: new { reason = r.Outcome == RevitMCPBridge.Transport.PipeRpcOutcome.WriteFailed ? "write_failed" : "closed", attempt, write = isWrite, delivered = r.Delivered });
                        if (isWrite && r.Delivered)
                        {
                            // The server dropped the connection after taking the request (a restart on document open, or it gave
                            // up writing the answer). The action may have run: same rule as a timeout.
                            return WriteNoResendResponse(methodName, timeoutMs / 1000);
                        }
                        if (isWrite) ClearInFlight();
                        lastError = r.Error?.Message ?? "Connection to Revit closed";
                        if (attempt < MaxRetryAttempts) { await Task.Delay(InitialRetryDelayMs * attempt); continue; }
                        break;
                    }
                    case RevitMCPBridge.Transport.PipeRpcOutcome.Cancelled:
                        if (isWrite) ClearInFlight();
                        lastError = "Request cancelled";
                        attempt = MaxRetryAttempts;
                        break;
                }
            }

            // All retries failed - return helpful error
            return JsonConvert.SerializeObject(new
            {
                success = false,
                error = lastError,
                method = methodName,
                attempts = MaxRetryAttempts,
                suggestion = GetErrorSuggestion(lastError)
            });
        }

        private bool IsRetryableError(string error)
        {
            if (string.IsNullOrEmpty(error)) return true;
            var lower = error.ToLower();

            // Transient errors that might succeed on retry
            if (lower.Contains("timeout")) return true;
            if (lower.Contains("busy")) return true;
            if (lower.Contains("connection")) return true;
            if (lower.Contains("pipe")) return true;
            if (lower.Contains("unavailable")) return true;

            // 2026-11-10: a method that RAN and answered success:false is deterministic — the same request fails the
            // same way. The old default ("retryable") re-sent every compile error, missing transaction and failed
            // lookup three times, 2 s apart (Barrett's session: 8 distinct compile errors × 3 = 24 identical failures,
            // ~5 s and one script_execution row each). Transient faults surface as exceptions or empty responses
            // above, not as a method-level error body, so method-level errors are permanent unless they match the
            // transient words above.
            return false;
        }

        /// <summary>
        /// Get a helpful suggestion based on the error type
        /// </summary>
        private string GetErrorSuggestion(string error)
        {
            if (string.IsNullOrEmpty(error)) return "Check if Revit is running and the MCP server is active.";
            var lower = error.ToLower();

            if (lower.Contains("timeout") || lower.Contains("busy"))
                return "Revit may be busy or have a dialog open. Close any dialogs and click in the drawing area.";

            if (lower.Contains("connection") || lower.Contains("pipe"))
                return "MCP connection lost. The server will automatically reconnect on the next command.";

            if (lower.Contains("not found"))
                return "The requested element or method was not found. Verify the parameters are correct.";

            if (lower.Contains("transaction"))
                return "Revit transaction error. The model may be in an invalid state. Try a simpler operation first.";

            if (lower.Contains("document"))
                return "Document error. Ensure a Revit document is open and active.";

            return "If the problem persists, try restarting the MCP server from the Revit ribbon.";
        }


        /// <summary>
        /// Handle file operation tools locally (no MCP needed)
        /// Provides Claude Code-like file system access
        /// </summary>
        private async Task<string> HandleFileOperationAsync(string methodName, JObject parameters)
        {
            return await Task.Run(() =>
            {
                try
                {
                    switch (methodName)
                    {
                        case "readFile":
                            return HandleReadFile(parameters);

                        case "writeFile":
                            return HandleWriteFile(parameters);

                        case "describeApi":
                            return HandleDescribeApi(parameters);

                        case "listDirectory":
                            return HandleListDirectory(parameters);

                        case "searchFiles":
                            return HandleSearchFiles(parameters);

                        case "fileInfo":
                            return HandleFileInfo(parameters);

                        case "copyFile":
                            return HandleCopyFile(parameters);

                        case "deleteFile":
                            return HandleDeleteFile(parameters);

                        case "createDirectory":
                            return HandleCreateDirectory(parameters);

                        default:
                            return null; // Not a file operation, let MCP handle it
                    }
                }
                catch (Exception ex)
                {
                    return ResponseBuilder.FromException(ex).Build();
                }
            });
        }

        #region File Operation Handlers

        private string HandleReadFile(JObject parameters)
        {
            var filePath = parameters?["path"]?.ToString();
            if (string.IsNullOrEmpty(filePath))
            {
                return JsonConvert.SerializeObject(new { success = false, error = "path parameter is required" });
            }

            if (!File.Exists(filePath))
            {
                return JsonConvert.SerializeObject(new { success = false, error = $"File not found: {filePath}" });
            }

            try
            {
                var content = File.ReadAllText(filePath);
                var fileInfo = new FileInfo(filePath);

                return JsonConvert.SerializeObject(new
                {
                    success = true,
                    path = filePath,
                    content = content,
                    size = fileInfo.Length,
                    lastModified = fileInfo.LastWriteTime.ToString("o")
                });
            }
            catch (Exception ex)
            {
                return ResponseBuilder.FromException(ex).Build();
            }
        }

        // 2026-11-12: real Revit API surface by reflection, so the model checks a member instead of guessing it.
        private string HandleDescribeApi(JObject parameters)
        {
            try
            {
                var typeName = parameters?["typeName"]?.ToString();
                if (string.IsNullOrWhiteSpace(typeName)) return JsonConvert.SerializeObject(new { success = false, error = "typeName is required" });
                var text = RevitMCPBridge2026.AgentFramework.ApiSuggest.Describe(typeName, RevitMCPBridge2026.AgentFramework.ApiSuggest.RevitTypes());
                return JsonConvert.SerializeObject(new { success = true, typeName, description = text });
            }
            catch (Exception ex) { return JsonConvert.SerializeObject(new { success = false, error = ex.Message }); }
        }

        private string HandleWriteFile(JObject parameters)
        {
            // Accept both "path" and "filePath" — schema uses "path", legacy calls may use "filePath"
            var filePath = parameters?["path"]?.ToString() ?? parameters?["filePath"]?.ToString();
            var content = parameters?["content"]?.ToString();

            if (string.IsNullOrEmpty(filePath))
            {
                return JsonConvert.SerializeObject(new { success = false, error = "path parameter is required" });
            }

            if (content == null)
            {
                return JsonConvert.SerializeObject(new { success = false, error = "content parameter is required" });
            }

            try
            {
                // Ensure directory exists
                var dir = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                File.WriteAllText(filePath, content);

                return JsonConvert.SerializeObject(new
                {
                    success = true,
                    path = filePath,
                    bytesWritten = content.Length,
                    message = $"File written successfully: {filePath}"
                });
            }
            catch (Exception ex)
            {
                return ResponseBuilder.FromException(ex).Build();
            }
        }

        private string HandleListDirectory(JObject parameters)
        {
            var dirPath = parameters?["path"]?.ToString() ?? Environment.CurrentDirectory;
            var pattern = parameters?["pattern"]?.ToString() ?? "*";
            var recursive = parameters?["recursive"]?.ToObject<bool>() ?? false;

            if (!Directory.Exists(dirPath))
            {
                return JsonConvert.SerializeObject(new { success = false, error = $"Directory not found: {dirPath}" });
            }

            try
            {
                var searchOption = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;

                var files = Directory.GetFiles(dirPath, pattern, searchOption)
                    .Select(f => new
                    {
                        name = Path.GetFileName(f),
                        path = f,
                        type = "file",
                        size = new FileInfo(f).Length
                    }).ToList();

                var dirs = Directory.GetDirectories(dirPath, "*", SearchOption.TopDirectoryOnly)
                    .Select(d => new
                    {
                        name = Path.GetFileName(d),
                        path = d,
                        type = "directory",
                        size = 0L
                    }).ToList();

                return JsonConvert.SerializeObject(new
                {
                    success = true,
                    path = dirPath,
                    pattern = pattern,
                    directories = dirs,
                    files = files,
                    totalFiles = files.Count,
                    totalDirectories = dirs.Count
                });
            }
            catch (Exception ex)
            {
                return ResponseBuilder.FromException(ex).Build();
            }
        }

        private string HandleSearchFiles(JObject parameters)
        {
            var dirPath = parameters?["path"]?.ToString() ?? Environment.CurrentDirectory;
            var pattern = parameters?["pattern"]?.ToString();
            var searchText = parameters?["searchText"]?.ToString();
            var maxResults = parameters?["maxResults"]?.ToObject<int>() ?? 100;

            if (string.IsNullOrEmpty(pattern) && string.IsNullOrEmpty(searchText))
            {
                return JsonConvert.SerializeObject(new { success = false, error = "Either pattern or searchText is required" });
            }

            if (!Directory.Exists(dirPath))
            {
                return JsonConvert.SerializeObject(new { success = false, error = $"Directory not found: {dirPath}" });
            }

            try
            {
                var results = new List<object>();
                var searchPattern = pattern ?? "*";

                foreach (var file in Directory.EnumerateFiles(dirPath, searchPattern, SearchOption.AllDirectories))
                {
                    if (results.Count >= maxResults) break;

                    // If searchText specified, check file contents
                    if (!string.IsNullOrEmpty(searchText))
                    {
                        try
                        {
                            var content = File.ReadAllText(file);
                            if (content.IndexOf(searchText, StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                results.Add(new
                                {
                                    path = file,
                                    name = Path.GetFileName(file),
                                    matchType = "content"
                                });
                            }
                        }
                        catch { } // Skip files that can't be read
                    }
                    else
                    {
                        results.Add(new
                        {
                            path = file,
                            name = Path.GetFileName(file),
                            matchType = "pattern"
                        });
                    }
                }

                return JsonConvert.SerializeObject(new
                {
                    success = true,
                    searchPath = dirPath,
                    pattern = pattern,
                    searchText = searchText,
                    results = results,
                    count = results.Count,
                    limitReached = results.Count >= maxResults
                });
            }
            catch (Exception ex)
            {
                return ResponseBuilder.FromException(ex).Build();
            }
        }

        private string HandleFileInfo(JObject parameters)
        {
            var filePath = parameters?["path"]?.ToString();

            if (string.IsNullOrEmpty(filePath))
            {
                return JsonConvert.SerializeObject(new { success = false, error = "path parameter is required" });
            }

            try
            {
                if (File.Exists(filePath))
                {
                    var info = new FileInfo(filePath);
                    return JsonConvert.SerializeObject(new
                    {
                        success = true,
                        path = filePath,
                        exists = true,
                        type = "file",
                        name = info.Name,
                        extension = info.Extension,
                        size = info.Length,
                        created = info.CreationTime.ToString("o"),
                        modified = info.LastWriteTime.ToString("o"),
                        accessed = info.LastAccessTime.ToString("o"),
                        isReadOnly = info.IsReadOnly
                    });
                }
                else if (Directory.Exists(filePath))
                {
                    var info = new DirectoryInfo(filePath);
                    return JsonConvert.SerializeObject(new
                    {
                        success = true,
                        path = filePath,
                        exists = true,
                        type = "directory",
                        name = info.Name,
                        created = info.CreationTime.ToString("o"),
                        modified = info.LastWriteTime.ToString("o"),
                        accessed = info.LastAccessTime.ToString("o")
                    });
                }
                else
                {
                    return JsonConvert.SerializeObject(new
                    {
                        success = true,
                        path = filePath,
                        exists = false
                    });
                }
            }
            catch (Exception ex)
            {
                return ResponseBuilder.FromException(ex).Build();
            }
        }

        private string HandleCopyFile(JObject parameters)
        {
            // The tool schema names these sourcePath/destinationPath; older callers
            // used source/destination. Accept both (9/30/2026: every call failed).
            var sourcePath = parameters?["sourcePath"]?.ToString() ?? parameters?["source"]?.ToString();
            var destPath = parameters?["destinationPath"]?.ToString() ?? parameters?["destination"]?.ToString();
            var overwrite = parameters?["overwrite"]?.ToObject<bool>() ?? false;

            if (string.IsNullOrEmpty(sourcePath))
            {
                return JsonConvert.SerializeObject(new { success = false, error = "source parameter is required" });
            }

            if (string.IsNullOrEmpty(destPath))
            {
                return JsonConvert.SerializeObject(new { success = false, error = "destination parameter is required" });
            }

            if (!File.Exists(sourcePath))
            {
                return JsonConvert.SerializeObject(new { success = false, error = $"Source file not found: {sourcePath}" });
            }

            try
            {
                // Ensure destination directory exists
                var destDir = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrEmpty(destDir) && !Directory.Exists(destDir))
                {
                    Directory.CreateDirectory(destDir);
                }

                File.Copy(sourcePath, destPath, overwrite);

                return JsonConvert.SerializeObject(new
                {
                    success = true,
                    source = sourcePath,
                    destination = destPath,
                    message = "File copied successfully"
                });
            }
            catch (Exception ex)
            {
                return ResponseBuilder.FromException(ex).Build();
            }
        }

        private string HandleDeleteFile(JObject parameters)
        {
            var filePath = parameters?["path"]?.ToString();
            var confirm = parameters?["confirm"]?.ToObject<bool>() ?? false;

            if (string.IsNullOrEmpty(filePath))
            {
                return JsonConvert.SerializeObject(new { success = false, error = "path parameter is required" });
            }

            if (!confirm)
            {
                return JsonConvert.SerializeObject(new
                {
                    success = false,
                    error = "Deletion requires confirm=true for safety",
                    path = filePath,
                    exists = File.Exists(filePath)
                });
            }

            try
            {
                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                    return JsonConvert.SerializeObject(new
                    {
                        success = true,
                        path = filePath,
                        message = "File deleted successfully"
                    });
                }
                else if (Directory.Exists(filePath))
                {
                    return JsonConvert.SerializeObject(new
                    {
                        success = false,
                        error = "Path is a directory. Use deleteDirectory for directories."
                    });
                }
                else
                {
                    return JsonConvert.SerializeObject(new
                    {
                        success = false,
                        error = $"File not found: {filePath}"
                    });
                }
            }
            catch (Exception ex)
            {
                return ResponseBuilder.FromException(ex).Build();
            }
        }

        private string HandleCreateDirectory(JObject parameters)
        {
            var dirPath = parameters?["path"]?.ToString();

            if (string.IsNullOrEmpty(dirPath))
            {
                return JsonConvert.SerializeObject(new { success = false, error = "path parameter is required" });
            }

            try
            {
                if (Directory.Exists(dirPath))
                {
                    return JsonConvert.SerializeObject(new
                    {
                        success = true,
                        path = dirPath,
                        message = "Directory already exists",
                        created = false
                    });
                }

                Directory.CreateDirectory(dirPath);

                return JsonConvert.SerializeObject(new
                {
                    success = true,
                    path = dirPath,
                    message = "Directory created successfully",
                    created = true
                });
            }
            catch (Exception ex)
            {
                return ResponseBuilder.FromException(ex).Build();
            }
        }

        #endregion

        #region Backend Memory Sync

        /// <summary>
        /// POST a project note to /api/firms/project-notes and update the in-memory cache.
        /// </summary>
        private async Task<string> HandleProjectNoteStoreAsync(JObject parameters)
        {
            var note = parameters?["note"]?.ToString();
            if (string.IsNullOrEmpty(note))
                return JsonConvert.SerializeObject(new { success = false, error = "note is required" });

            var project = parameters?["projectName"]?.ToString() ?? parameters?["project"]?.ToString() ?? _sessionProjectName ?? "Unknown";

            if (string.IsNullOrEmpty(_bimMonkeyApiKey))
                return JsonConvert.SerializeObject(new { success = false, error = "No BIM Monkey API key — cannot sync to backend" });

            try
            {
                using (var client = new System.Net.Http.HttpClient())
                {
                    client.DefaultRequestHeaders.Add("Authorization", $"Bearer {_bimMonkeyApiKey}");
                    client.Timeout = TimeSpan.FromSeconds(10);

                    var body = JsonConvert.SerializeObject(new { project_name = project, note });
                    var content = new System.Net.Http.StringContent(body, System.Text.Encoding.UTF8, "application/json");
                    var resp = await RevitMCPBridge.AgentFramework.ApiRetry.PostAsync(client,
                        "https://bimmonkey-production.up.railway.app/api/firms/project-notes", content);

                    if (resp.IsSuccessStatusCode)
                    {
                        // Append to in-session cache so next prompt sees it
                        _projectNotes = string.IsNullOrWhiteSpace(_projectNotes)
                            ? note
                            : _projectNotes + "\n- " + note;
                        return JsonConvert.SerializeObject(new { success = true, message = "Project note stored" });
                    }
                    var errorBody = await resp.Content.ReadAsStringAsync();
                    return JsonConvert.SerializeObject(new { success = false, error = $"Backend error: {errorBody}" });
                }
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { success = false, error = ex.Message });
            }
        }

        /// <summary>
        /// POST a firm-wide memory note to /api/firms/memory and update the in-session cache.
        /// Called by /remember --firm from the chat input.
        /// </summary>
        private async Task HandleFirmMemoryStoreAsync(string note)
        {
            if (string.IsNullOrEmpty(_bimMonkeyApiKey)) return;
            try
            {
                using (var client = new System.Net.Http.HttpClient())
                {
                    client.DefaultRequestHeaders.Add("Authorization", $"Bearer {_bimMonkeyApiKey}");
                    client.Timeout = TimeSpan.FromSeconds(10);
                    var body = JsonConvert.SerializeObject(new { note });
                    var content = new System.Net.Http.StringContent(body, System.Text.Encoding.UTF8, "application/json");
                    var resp = await RevitMCPBridge.AgentFramework.ApiRetry.PostAsync(client,
                        "https://bimmonkey-production.up.railway.app/api/firms/memory", content);
                    if (resp.IsSuccessStatusCode)
                    {
                        _firmMemory = string.IsNullOrWhiteSpace(_firmMemory)
                            ? note
                            : _firmMemory + "\n- " + note;
                    }
                }
            }
            catch { /* fire and forget */ }
        }

        /// <summary>
        /// Upload a local PDF to the Training Library via /api/training/upload-pdf-raw.
        /// Called by drag-and-drop or the /train command.
        /// </summary>
        // Shows 3-way choice: reference in chat / upload to training / never mind
        private void ShowPdfChoiceDialog(string filePath)
        {
            var name   = Path.GetFileNameWithoutExtension(filePath);
            var sizeMB = new FileInfo(filePath).Length / (1024.0 * 1024.0);
            var cap    = filePath;
            AddConfirmMessage(
                $"What do you want to do with \"{name}\" ({sizeMB:F1} MB)?",
                ("Reference in chat",  async () => await HandlePdfReferenceAsync(cap)),
                ("Upload to Training", async () => await ShowTrainConfirmAsync(cap, name, sizeMB)),
                ("Never mind",         () => Task.CompletedTask)
            );
        }

        // Renders PDF via backend and attaches pages as images to the Claude context
        private async Task HandlePdfReferenceAsync(string filePath)
        {
            if (string.IsNullOrEmpty(_bimMonkeyApiKey))
            {
                AddSystemMessage("No BIM Monkey API key — cannot render PDF.");
                return;
            }
            var name = Path.GetFileNameWithoutExtension(filePath);
            AddSystemMessage($"Rendering \"{name}\"…");
            try
            {
                byte[] pdfBytes;
                try { pdfBytes = File.ReadAllBytes(filePath); }
                catch (Exception ex) { AddSystemMessage($"Could not read file: {ex.Message}"); return; }

                using (var client = new System.Net.Http.HttpClient())
                {
                    client.DefaultRequestHeaders.Add("Authorization", $"Bearer {_bimMonkeyApiKey}");
                    client.Timeout = TimeSpan.FromMinutes(3);

                    var form = new System.Net.Http.MultipartFormDataContent();
                    form.Add(new System.Net.Http.ByteArrayContent(pdfBytes)
                    {
                        Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/pdf") }
                    }, "file", Path.GetFileName(filePath));

                    var resp = await RevitMCPBridge.AgentFramework.ApiRetry.PostAsync(client,
                        "https://bimmonkey-production.up.railway.app/api/pdf/render", form);

                    var body = await resp.Content.ReadAsStringAsync();
                    if (resp.IsSuccessStatusCode)
                    {
                        var result    = JObject.Parse(body);
                        var pages     = result["pages"] as Newtonsoft.Json.Linq.JArray;
                        var pageCount = result["pageCount"]?.Value<int>() ?? 0;
                        var returned  = result["returned"]?.Value<int>() ?? pages?.Count ?? 0;

                        if (pages != null && pages.Count > 0)
                        {
                            for (int i = 0; i < pages.Count; i++)
                                AddAttachment(new AttachedImage
                                {
                                    Base64Data = pages[i].ToString(),
                                    MediaType  = "image/png",
                                    Label      = $"{name} p{i + 1}",
                                });
                            var suffix = returned < pageCount
                                ? $" (first {returned} of {pageCount} pages attached)"
                                : $" ({pageCount} page{(pageCount == 1 ? "" : "s")} attached)";
                            AddSystemMessage($"\"{name}\"{suffix} — Claude can see it. Ask away.");
                        }
                        else
                        {
                            AddSystemMessage("PDF rendered but contained no pages.");
                        }
                    }
                    else
                    {
                        var err = JObject.Parse(body)?["error"]?.ToString() ?? body;
                        AddSystemMessage($"PDF render failed: {err}");
                    }
                }
            }
            catch (Exception ex)
            {
                AddSystemMessage($"Reference error: {ex.Message}");
            }
        }

        private async Task ShowTrainConfirmAsync(string filePath, string projectName, double sizeMB)
        {
            // Quick duplicate check before showing the confirm dialog
            bool isDuplicate = false;
            string duplicateDetail = null;
            if (!string.IsNullOrEmpty(_bimMonkeyApiKey))
            {
                try
                {
                    using (var c = new System.Net.Http.HttpClient())
                    {
                        c.DefaultRequestHeaders.Add("Authorization", $"Bearer {_bimMonkeyApiKey}");
                        c.Timeout = TimeSpan.FromSeconds(8);
                        var payload = new System.Net.Http.StringContent(
                            Newtonsoft.Json.JsonConvert.SerializeObject(new { names = new[] { projectName } }),
                            System.Text.Encoding.UTF8, "application/json");
                        var r = await RevitMCPBridge.AgentFramework.ApiRetry.PostAsync(c,
                            "https://bimmonkey-production.up.railway.app/api/training/check-duplicates", payload);
                        if (r.IsSuccessStatusCode)
                        {
                            var obj = JObject.Parse(await r.Content.ReadAsStringAsync());
                            var dups = obj["duplicates"] as Newtonsoft.Json.Linq.JArray;
                            if (dups != null && dups.Count > 0)
                            {
                                isDuplicate = true;
                                duplicateDetail = $"\"{projectName}\" is already in your Training Library.";
                            }
                        }
                    }
                }
                catch { /* non-fatal — fall through to normal confirm */ }
            }

            var captured = filePath;
            var name     = projectName;
            if (isDuplicate)
            {
                AddConfirmMessage(
                    $"{duplicateDetail} Upload again anyway?",
                    ("Upload anyway", async () => await HandleTrainUploadAsync(captured, name)),
                    ("Never mind",    () => Task.CompletedTask)
                );
            }
            else
            {
                AddConfirmMessage(
                    $"Upload \"{name}\" ({sizeMB:F1} MB) to your Training Library?",
                    ("Upload",     async () => await HandleTrainUploadAsync(captured, name)),
                    ("Never mind", () => Task.CompletedTask)
                );
            }
        }

        private async Task HandleTrainUploadAsync(string filePath, string overrideName)
        {
            if (string.IsNullOrEmpty(_bimMonkeyApiKey))
            {
                AddSystemMessage("No BIM Monkey API key configured — cannot upload to Training Library.");
                return;
            }
            if (!File.Exists(filePath))
            {
                AddSystemMessage($"File not found: {filePath}");
                return;
            }

            var fileName  = Path.GetFileNameWithoutExtension(filePath);
            var projectName = string.IsNullOrWhiteSpace(overrideName) ? fileName : overrideName.Trim();
            var fileSizeMB = new FileInfo(filePath).Length / (1024.0 * 1024.0);

            AddSystemMessage($"Uploading \"{projectName}\" ({fileSizeMB:F1} MB) to Training Library…");

            try
            {
                byte[] pdfBytes;
                try { pdfBytes = File.ReadAllBytes(filePath); }
                catch (Exception ex) { AddSystemMessage($"Could not read file: {ex.Message}"); return; }

                using (var client = new System.Net.Http.HttpClient())
                {
                    client.DefaultRequestHeaders.Add("Authorization", $"Bearer {_bimMonkeyApiKey}");
                    client.Timeout = TimeSpan.FromMinutes(5); // rendering 25 pages takes time

                    var form = new System.Net.Http.MultipartFormDataContent();
                    form.Add(new System.Net.Http.ByteArrayContent(pdfBytes)
                    {
                        Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/pdf") }
                    }, "file", Path.GetFileName(filePath));
                    form.Add(new System.Net.Http.StringContent(projectName),    "projectName");
                    form.Add(new System.Net.Http.StringContent("residential"),  "buildingType");

                    var resp = await RevitMCPBridge.AgentFramework.ApiRetry.PostAsync(client,
                        "https://bimmonkey-production.up.railway.app/api/training/upload-pdf-raw", form);

                    var body = await resp.Content.ReadAsStringAsync();
                    if (resp.IsSuccessStatusCode)
                    {
                        JObject result;
                        try { result = JObject.Parse(body); } catch { result = null; }
                        var pageCount = result?["pageCount"]?.Value<int>() ?? 0;
                        var jobId     = result?["jobId"]?.ToString() ?? "?";
                        AddSystemMessage(
                            $"Uploaded {pageCount} pages to Training Library (job {jobId}). " +
                            "Check the Training tab in the web app to review and approve sheets.");
                    }
                    else if (resp.StatusCode == System.Net.HttpStatusCode.Conflict)
                    {
                        var err = JObject.Parse(body)?["error"]?.ToString() ?? body;
                        AddSystemMessage($"Already uploaded: {err}");
                    }
                    else
                    {
                        var err = JObject.Parse(body)?["error"]?.ToString() ?? body;
                        AddSystemMessage($"Upload failed ({(int)resp.StatusCode}): {err}");
                    }
                }
            }
            catch (Exception ex)
            {
                AddSystemMessage($"Upload error: {ex.Message}");
            }
        }

        /// <summary>
        /// POST a firm-level memory note to /api/firms/memory.
        /// Called automatically when memoryStore is used with memoryType "firm" or importance >= 8.
        /// </summary>
        private async Task SyncMemoryToBackendAsync(string content, string memoryType, int importance)
        {
            if (string.IsNullOrEmpty(_bimMonkeyApiKey)) return;
            // Only sync high-importance or explicitly firm-scoped memories
            if (memoryType != "firm" && importance < 8) return;

            try
            {
                using (var client = new System.Net.Http.HttpClient())
                {
                    client.DefaultRequestHeaders.Add("Authorization", $"Bearer {_bimMonkeyApiKey}");
                    client.Timeout = TimeSpan.FromSeconds(10);
                    var body = JsonConvert.SerializeObject(new { note = content });
                    var httpContent = new System.Net.Http.StringContent(body, System.Text.Encoding.UTF8, "application/json");
                    await RevitMCPBridge.AgentFramework.ApiRetry.PostAsync(client,
                        "https://bimmonkey-production.up.railway.app/api/firms/memory", httpContent);
                }
            }
            catch { /* fire and forget */ }
        }

        /// <summary>
        /// POST structured correction data to /api/corrections for admin review and federated learning.
        /// </summary>
        private async Task SyncCorrectionToBackendAsync(string whatISaid, string whatWasWrong, string correctApproach, string category, string project)
        {
            if (string.IsNullOrEmpty(_bimMonkeyApiKey)) return;
            try
            {
                using (var client = new System.Net.Http.HttpClient())
                {
                    client.DefaultRequestHeaders.Add("Authorization", $"Bearer {_bimMonkeyApiKey}");
                    client.Timeout = TimeSpan.FromSeconds(10);
                    var body = JsonConvert.SerializeObject(new
                    {
                        trigger_operation     = _lastCorrectionTriggerOp,
                        project_name          = project,
                        natural_language_rule = correctApproach,
                        banana_chat_summary   = $"Was: {whatISaid} | Wrong because: {whatWasWrong} | Fix: {correctApproach}",
                        before_state          = _lastCorrectionDiff != null ? (object)new { diff_summary = _lastCorrectionDiff } : null,
                        confirmed             = true
                    });
                    var httpContent = new System.Net.Http.StringContent(body, System.Text.Encoding.UTF8, "application/json");
                    await RevitMCPBridge.AgentFramework.ApiRetry.PostAsync(client,
                        "https://bimmonkey-production.up.railway.app/api/corrections", httpContent);
                }
            }
            catch { /* fire and forget */ }
        }

        #endregion

        #region Memory Operation Handlers

        // Memory storage file path - use user's home directory for portability
        private static string MemoryDir => RevitMCPBridge.AgentFramework.FirmScope.MemoryDir;
        private static string MemoryFile => RevitMCPBridge.AgentFramework.FirmScope.MemoryFile;
        private static readonly string LegacyMemoryFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".bimops", "memory", "memories.json");

        /// <summary>
        /// Points the local state at the firm that owns the current BIM Monkey key. Files from builds
        /// that kept one shared set per Windows account are adopted once, by the installer-key firm only.
        /// Returns true when the firm changed.
        /// </summary>
        private bool ActivateFirmScope()
        {
            try
            {
                return RevitMCPBridge.AgentFramework.FirmScope.Activate(
                    _bimMonkeyApiKey,
                    ReadBimMonkeyKeyFromClaudeMd(),
                    () => new[]
                    {
                        new KeyValuePair<string, string>(LegacyMemoryFile, MemoryFile),
                        // The saved chat is NOT adopted: a pre-scope session.json may hold another firm's last
                        // conversation (two keys used on one Windows account), so every firm starts its own.
                        new KeyValuePair<string, string>(LegacyPreferencesPath, PreferencesPath),
                    });
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AgentChatPanel] Firm scope activation failed: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// A different firm signed in through Settings: nothing from the previous firm carries over.
        /// Clears the conversation and the learned state held in memory, then loads the new firm's own.
        /// </summary>
        private void OnFirmScopeChanged()
        {
            try
            {
                _chatHistory.Children.Clear();
                _agent?.ClearHistory();
                _sessionMessages.Clear();
                _streamingTextBox = null;
                _streamingContainer = null;
                _correctionsKnowledge = null;
                _memoryContext = null;
                try { PreferenceLearner.Instance.ClearAllPreferences(); } catch { }
                AddSystemMessage("Signed in to a different firm. Starting a new chat with that firm's own memory.");
                _ = LoadPreferencesAndCorrectionsAsync();
                TryRestoreAgentState();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AgentChatPanel] Firm scope change handling failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Handle memory operation tools locally (no MCP needed)
        /// Provides persistent memory across sessions
        /// </summary>
        private async Task<string> HandleMemoryOperationAsync(string methodName, JObject parameters)
        {
            return await Task.Run(() =>
            {
                try
                {
                    switch (methodName)
                    {
                        case "memoryStore":
                            return HandleMemoryStore(parameters);

                        case "memoryRecall":
                            return HandleMemoryRecall(parameters);

                        case "memoryGetContext":
                            return HandleMemoryGetContext(parameters);

                        case "memoryStoreCorrection":
                            return HandleMemoryStoreCorrection(parameters);

                        case "memoryGetCorrections":
                            return HandleMemoryGetCorrections(parameters);

                        case "memorySummarizeSession":
                            return HandleMemorySummarizeSession(parameters);

                        case "memoryStats":
                            return HandleMemoryStats();

                        default:
                            return null; // Not a memory operation
                    }
                }
                catch (Exception ex)
                {
                    return ResponseBuilder.FromException(ex).Build();
                }
            });
        }

        private List<MemoryItem> LoadMemories()
        {
            try
            {
                if (File.Exists(MemoryFile))
                {
                    var json = File.ReadAllText(MemoryFile);
                    return JsonConvert.DeserializeObject<List<MemoryItem>>(json) ?? new List<MemoryItem>();
                }
            }
            catch { }
            return new List<MemoryItem>();
        }

        private void SaveMemories(List<MemoryItem> memories)
        {
            try
            {
                if (!Directory.Exists(MemoryDir))
                {
                    Directory.CreateDirectory(MemoryDir);
                }
                File.WriteAllText(MemoryFile, JsonConvert.SerializeObject(memories, Formatting.Indented));
                TryPushAgentState("memories", MemoryFile);
            }
            catch { }
        }

        private string HandleMemoryStore(JObject parameters)
        {
            var content = parameters?["content"]?.ToString();
            if (string.IsNullOrEmpty(content))
            {
                return JsonConvert.SerializeObject(new { success = false, error = "content is required" });
            }

            var memoryType = parameters?["memoryType"]?.ToString() ?? "context";
            var importance  = parameters?["importance"]?.ToObject<int>() ?? 5;

            var memory = new MemoryItem
            {
                Id = Guid.NewGuid().ToString("N").Substring(0, 8),
                Content = content,
                MemoryType = memoryType,
                Project = parameters?["project"]?.ToString(),
                Importance = importance,
                Tags = parameters?["tags"]?.ToObject<List<string>>() ?? new List<string>(),
                CreatedAt = DateTime.Now,
                Source = "revit-ai"
            };

            var memories = LoadMemories();
            memories.Add(memory);
            SaveMemories(memories);

            // Sync high-importance or firm-scoped memories to the backend
            _ = SyncMemoryToBackendAsync(content, memoryType, importance);

            return JsonConvert.SerializeObject(new
            {
                success = true,
                id = memory.Id,
                message = "Memory stored successfully"
            });
        }

        private string HandleMemoryRecall(JObject parameters)
        {
            var query = parameters?["query"]?.ToString();
            if (string.IsNullOrEmpty(query))
            {
                return JsonConvert.SerializeObject(new { success = false, error = "query is required" });
            }

            var project = parameters?["project"]?.ToString();
            var memoryType = parameters?["memoryType"]?.ToString();
            var limit = parameters?["limit"]?.ToObject<int>() ?? 10;

            var memories = LoadMemories();
            var queryLower = query.ToLower();

            var results = memories
                .Where(m =>
                    (string.IsNullOrEmpty(project) || m.Project == project) &&
                    (string.IsNullOrEmpty(memoryType) || m.MemoryType == memoryType) &&
                    (m.Content.ToLower().Contains(queryLower) ||
                     (m.Tags != null && m.Tags.Any(t => t.ToLower().Contains(queryLower)))))
                .OrderByDescending(m => m.Importance)
                .ThenByDescending(m => m.CreatedAt)
                .Take(limit)
                .Select(m => new
                {
                    m.Id,
                    m.Content,
                    m.MemoryType,
                    m.Project,
                    m.Importance,
                    m.Tags,
                    createdAt = m.CreatedAt.ToString("o")
                })
                .ToList();

            return JsonConvert.SerializeObject(new
            {
                success = true,
                query = query,
                count = results.Count,
                memories = results
            });
        }

        private string HandleMemoryGetContext(JObject parameters)
        {
            var project = parameters?["project"]?.ToString();
            var includeCorrections = parameters?["includeCorrections"]?.ToObject<bool>() ?? true;

            var memories = LoadMemories();

            // Get high-importance memories
            var importantMemories = memories
                .Where(m => m.Importance >= 7 && (string.IsNullOrEmpty(project) || m.Project == project))
                .OrderByDescending(m => m.CreatedAt)
                .Take(5)
                .ToList();

            // Get recent memories
            var recentMemories = memories
                .Where(m => m.CreatedAt > DateTime.Now.AddDays(-7) && (string.IsNullOrEmpty(project) || m.Project == project))
                .OrderByDescending(m => m.CreatedAt)
                .Take(5)
                .ToList();

            // Get corrections if requested
            var corrections = new List<MemoryItem>();
            if (includeCorrections)
            {
                corrections = memories
                    .Where(m => m.MemoryType == "correction")
                    .OrderByDescending(m => m.CreatedAt)
                    .Take(10)
                    .ToList();
            }

            return JsonConvert.SerializeObject(new
            {
                success = true,
                project = project,
                importantMemories = importantMemories.Select(m => new { m.Id, m.Content, m.MemoryType, m.Importance }),
                recentMemories = recentMemories.Select(m => new { m.Id, m.Content, m.MemoryType, createdAt = m.CreatedAt.ToString("g") }),
                corrections = corrections.Select(m => new { m.Id, m.Content }),
                hint = "Use memoryRecall to search for specific memories"
            });
        }

        private static readonly HashSet<string> _writeOpNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "createSheet", "placeViewOnSheet", "placeViewportOnSheet", "createDraftingView",
            "createWall", "placeDoor", "placeWindow", "placeFamilyInstance",
            "setElementParameter", "setParameters", "placeTextNote", "placeKeynote",
            "tagElements", "createCallout", "createSection", "createElevation",
            "duplicateView", "placeScheduleOnSheet", "deleteElements", "moveElement",
            "callMCPMethod", "setViewTemplate", "setSheetRevision", "createDetail",
            "createFloor", "createRoof", "createCeiling", "modifyElement"
        };

        private bool IsWriteOperation(string toolName) => _writeOpNames.Contains(toolName);

        private static readonly Dictionary<string, string> _progressLabels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            // Core
            ["ping"]                          = "Checking connection...",
            ["callMCPMethod"]                 = "Calling Revit...",
            // Sheets & views
            ["createSheet"]                   = "Creating sheet...",
            ["placeViewOnSheet"]              = "Placing view on sheet...",
            ["placeViewportOnSheet"]          = "Placing viewport on sheet...",
            ["placeScheduleOnSheet"]          = "Placing schedule on sheet...",
            ["getSheets"]                     = "Reading sheets...",
            ["getViews"]                      = "Reading views...",
            ["auditSheets"]                   = "Auditing sheets...",
            ["getViewBoundingBox"]            = "Measuring view...",
            ["getViewportBoundingBoxes"]      = "Reading layout...",
            ["getDraftingViewBounds"]         = "Reading drafting view...",
            ["setViewTemplate"]               = "Applying view template...",
            ["setSheetRevision"]              = "Setting revision...",
            ["duplicateView"]                 = "Duplicating view...",
            // Detail & section views
            ["createDraftingView"]            = "Creating drafting view...",
            ["createDetail"]                  = "Creating detail view...",
            ["createCallout"]                 = "Creating callout...",
            ["createSection"]                 = "Creating section...",
            ["createElevation"]               = "Creating elevation...",
            // Model elements
            ["createWall"]                    = "Creating wall...",
            ["createFloor"]                   = "Creating floor...",
            ["createRoof"]                    = "Creating roof...",
            ["createCeiling"]                 = "Creating ceiling...",
            ["placeDoor"]                     = "Placing door...",
            ["placeWindow"]                   = "Placing window...",
            ["placeFamilyInstance"]           = "Placing element...",
            ["moveElement"]                   = "Moving element...",
            ["deleteElements"]                = "Removing elements...",
            ["modifyElement"]                 = "Updating element...",
            ["getElements"]                   = "Reading elements...",
            ["getWalls"]                      = "Reading walls...",
            ["getDoors"]                      = "Reading doors...",
            ["getWindows"]                    = "Reading windows...",
            ["getRooms"]                      = "Reading rooms...",
            ["getModelInfo"]                  = "Reading model info...",
            // Parameters
            ["setElementParameter"]           = "Setting parameter...",
            ["setParameters"]                 = "Updating parameters...",
            ["getParameters"]                 = "Reading parameters...",
            // Annotations
            ["placeTextNote"]                 = "Placing text note...",
            ["createTextNote"]                = "Creating text note...",
            ["placeKeynote"]                  = "Placing keynote...",
            ["tagElements"]                   = "Tagging elements...",
            ["placeAnnotationSymbol"]         = "Placing annotation...",
            ["placeAnnotationWithLeader"]     = "Placing annotation with leader...",
            ["batchPlaceKeynotesWithLeaders"] = "Placing keynotes...",
            ["createRevisionCloud"]           = "Creating revision cloud...",
            ["createRevision"]                = "Creating revision...",
            ["modifyRevisionCloud"]           = "Updating revision cloud...",
            ["getAllRevisions"]               = "Reading revisions...",
            ["addFloorPlanDimensions"]        = "Adding dimensions...",
            ["placeAngularDimension"]         = "Adding angular dimension...",
            ["placeSpotElevation"]            = "Placing spot elevation...",
            ["createReferencePlane"]          = "Creating reference plane...",
            ["createMatchline"]               = "Creating matchline...",
            ["placeLegendComponent"]          = "Placing legend component...",
            ["addTextToLegend"]               = "Adding legend text...",
            // Title block & cover sheet
            ["setTitleblockProjectInfo"]      = "Setting project info...",
            ["generateCoverSheet"]            = "Generating cover sheet...",
            ["placeNorthArrow"]               = "Placing north arrow...",
            // View settings
            ["setCropRegionsTight"]           = "Setting crop regions...",
            ["setGridLinesVisible"]           = "Showing grid lines...",
            ["setLevelMarkersVisible"]        = "Showing level markers...",
            ["setSectionMarksVisible"]        = "Showing section marks...",
            ["addDetailCrossReferences"]      = "Adding cross references...",
            ["runAnnotationSuite"]            = "Running annotation suite...",
            // Families & schedules
            ["getSchedules"]                  = "Reading schedules...",
            ["getFamilies"]                   = "Loading families...",
            ["searchFamilies"]                = "Searching families...",
            ["getFamilyInstances"]            = "Reading elements...",
            ["createKeynoteSchedule"]         = "Creating keynote schedule...",
            // CD checklist / audit
            ["runCDChecklist"]                = "Running CD checklist...",
            ["auditRooms"]                    = "Auditing rooms...",
            ["auditDoors"]                    = "Auditing doors...",
            ["runStandardsCheck"]             = "Checking standards...",
            ["getPurgeable"]                  = "Scanning unused elements...",
            // Text & batch
            ["standardizeDocumentText"]       = "Standardizing text...",
            ["standardizeDimensionText"]      = "Standardizing dimensions...",
            ["bulkRenameViews"]               = "Renaming views...",
            ["getTextTypes"]                  = "Reading text types...",
            ["getTextNotes"]                  = "Reading text notes...",
            // Ceilings
            ["getCeilings"]                   = "Reading ceilings...",
            ["modifyCeilingType"]             = "Updating ceiling type...",
            ["deleteCeiling"]                 = "Removing ceiling...",
            ["setCeilingHeight"]              = "Setting ceiling height...",
            ["batchCreateCeilings"]           = "Creating ceilings...",
            ["alignCeilingToRoom"]            = "Aligning ceiling to room...",
            // Memory
            ["memoryStore"]                   = "Saving to memory...",
            ["memoryRecall"]                  = "Recalling from memory...",
            ["memoryDelete"]                  = "Clearing from memory...",
            // Misc
            ["generateVicinityMap"]           = "Generating vicinity map...",
            ["viewCapture"]                   = "Capturing view...",
        };

        private static string GetProgressLabel(string toolName, string detail = null)
        {
            string label;
            if (!_progressLabels.TryGetValue(toolName, out label))
            {
                // Fallback: camelCase → verb phrase. "getLevels" → "Reading levels...",
                // "createWall" → "Creating wall...", "setParameter" → "Updating parameter..."
                var words = new System.Collections.Generic.List<string>();
                var cur = new System.Text.StringBuilder();
                foreach (char c in toolName)
                {
                    if (cur.Length > 0 && char.IsUpper(c)) { words.Add(cur.ToString()); cur.Clear(); }
                    cur.Append(char.ToLower(c));
                }
                if (cur.Length > 0) words.Add(cur.ToString());
                string verb = words.Count > 0 ? words[0] : toolName;
                string rest = string.Join(" ", words.Skip(1));
                string ing;
                switch (verb)
                {
                    case "get": case "list": case "find": case "query": case "read": case "count": ing = "Reading"; break;
                    case "create": case "add": case "new": ing = "Creating"; break;
                    case "place": case "put": ing = "Placing"; break;
                    case "set": case "update": case "modify": case "rename": case "change": case "apply": ing = "Updating"; break;
                    case "delete": case "remove": case "clear": ing = "Removing"; break;
                    case "move": case "align": case "rotate": case "offset": ing = "Adjusting"; break;
                    case "export": case "print": case "save": ing = "Exporting"; break;
                    case "check": case "audit": case "validate": case "verify": case "analyze": case "analyse": ing = "Checking"; break;
                    case "run": case "execute": ing = "Running"; break;
                    case "batch": ing = "Batch updating"; break;
                    case "import": case "load": ing = "Importing"; break;
                    case "tag": ing = "Tagging"; break;
                    case "duplicate": case "copy": ing = "Copying"; break;
                    default:
                        ing = verb.Length > 0 ? char.ToUpper(verb[0]) + verb.Substring(1) : verb;
                        if (ing.EndsWith("e")) ing = ing.Substring(0, ing.Length - 1) + "ing"; else ing += "ing";
                        break;
                }
                label = (rest.Length > 0 ? $"{ing} {rest}" : ing) + "...";
            }
            if (!string.IsNullOrWhiteSpace(detail))
            {
                // "Placing view on sheet..." + "A2.1" → "Placing view on sheet — A2.1..."
                label = label.TrimEnd('.') + " — " + detail + "...";
            }
            return label;
        }

        // Sprint 8/9 — session startup intelligence
        private void ShowStartupGreeting()
        {
            // Show placeholder immediately so the panel is usable while the model query runs
            AddAssistantMessage("Hello! Loading your project summary…");
            var placeholder = _chatHistory.Children.Count > 0
                ? _chatHistory.Children[_chatHistory.Children.Count - 1] : null;
            var uiApp = _uiApp;
            Task.Run(() =>
            {
                string greeting;
                try
                {
                    var summary = IssuanceDateMethods.GetStartupSummary(uiApp);
                    greeting = BuildSmartGreeting(summary);
                }
                catch
                {
                    greeting = "Hello! I'm your Revit AI assistant. What would you like to work on today?";
                }
                Dispatcher.Invoke(() =>
                {
                    if (placeholder != null && _chatHistory.Children.Contains(placeholder))
                        _chatHistory.Children.Remove(placeholder);
                    AddAssistantMessage(greeting);
                });
            });
        }

        // Size of the cached prefix (system prompt + tool definitions) and what makes it up.
        // Sent once per pane and again only if the prompt changes by more than ~2K chars,
        // so the admin Plugin tab can show where a firm's per-call cost comes from.
        private int _lastProfiledPromptChars = -1;
        private void TrackPromptProfile(string systemPrompt, string startup, string firm, string corrections, string cad, string library, string memory, string notes, string intel)
        {
            try
            {
                var total = systemPrompt?.Length ?? 0;
                if (_lastProfiledPromptChars >= 0 && Math.Abs(total - _lastProfiledPromptChars) < 2000) return;
                _lastProfiledPromptChars = total;
                var toolsChars = _agent?.EstimateToolsJsonChars() ?? 0;
                TelemetryService.Track(_bimMonkeyApiKey, "prompt_profile", metadata: new
                {
                    system_chars = total,
                    tools_chars = toolsChars,
                    tool_count = _agent?.ToolCount ?? 0,
                    est_prefix_tokens = (total + toolsChars) / 4,
                    blocks = new
                    {
                        startup = startup?.Length ?? 0,
                        firm_standards = _firmStandardsDoc?.Length ?? 0,
                        firm_memory = _firmMemory?.Length ?? 0,
                        corrections = corrections?.Length ?? 0,
                        cad_rules = cad?.Length ?? 0,
                        library = library?.Length ?? 0,
                        local_memory = memory?.Length ?? 0,
                        project_notes = notes?.Length ?? 0,
                        persistent_intel = intel?.Length ?? 0,
                    }
                });
            }
            catch { }
        }

        private void TryPushModelSnapshot()
        {
            var log = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".bimops", "snapshot_debug.txt");
            try
            {
                File.AppendAllText(log, $"{DateTime.Now:o} TryPushModelSnapshot called, key={(string.IsNullOrEmpty(_bimMonkeyApiKey) ? "EMPTY" : "SET")}\r\n");
            }
            catch { }

            if (string.IsNullOrEmpty(_bimMonkeyApiKey)) return;
            try
            {
                var key = _bimMonkeyApiKey;

                // The model must be read on Revit's thread, inside a valid API context.
                // Reading it from a thread-pool thread (as this did before) crashed Revit
                // when the pane loaded while a document was still opening. Queue the read
                // through the bridge's external event (runs when Revit is idle), then do
                // the HTTP work off-thread with the resulting JSON only.
                var handler = RevitMCPBridge.RevitMCPBridgeApp.GetRequestHandler();
                var externalEvent = RevitMCPBridge.RevitMCPBridgeApp.GetExternalEvent();
                if (handler == null || externalEvent == null)
                {
                    try { File.AppendAllText(log, $"{DateTime.Now:o} snapshot skipped: bridge not initialised\r\n"); } catch { }
                    return;
                }

                var snapshotTask = handler.QueueRequest(uiApp =>
                {
                    try
                    {
                        var summary = IssuanceDateMethods.GetStartupSummary(uiApp);
                        return BuildSnapshotPayload(summary).ToString(Newtonsoft.Json.Formatting.None);
                    }
                    catch (Exception ex)
                    {
                        try { File.AppendAllText(log, $"{DateTime.Now:o} snapshot read error: {ex.Message}\r\n"); } catch { }
                        return null;
                    }
                });
                var raised = externalEvent.Raise();
                if (raised != Autodesk.Revit.UI.ExternalEventRequest.Accepted)
                {
                    try { File.AppendAllText(log, $"{DateTime.Now:o} snapshot skipped: external event {raised}\r\n"); } catch { }
                    return;
                }

                System.Threading.Tasks.Task.Run(async () =>
                {
                    try
                    {
                        var snapshotJson = await snapshotTask;
                        if (string.IsNullOrEmpty(snapshotJson)) return;
                        File.AppendAllText(log, $"{DateTime.Now:o} ThreadPool starting HTTP POST\r\n");
                        using var client = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(20) };
                        client.DefaultRequestHeaders.Add("Authorization", $"Bearer {key}");
                        var content = new System.Net.Http.StringContent(snapshotJson, System.Text.Encoding.UTF8, "application/json");
                        var request = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post,
                            "https://bimmonkey-production.up.railway.app/api/plugin/model-snapshot") { Content = content };
                        var resp = await client.SendAsync(request);
                        File.AppendAllText(log, $"{DateTime.Now:o} HTTP response: {(int)resp.StatusCode}\r\n");
                    }
                    catch (Exception ex)
                    {
                        try { File.AppendAllText(log, $"{DateTime.Now:o} snapshot post error: {ex.Message}\r\n"); } catch { }
                    }
                });
            }
            catch (Exception ex)
            {
                try { File.AppendAllText(log, $"{DateTime.Now:o} outer error: {ex.Message}\r\n"); } catch { }
            }
        }

        // ── Agent state backup (memories.json / preferences.json) ──────────────────
        // Server copy of the per-user local state so a reinstall or a new machine
        // restores the agent. Push: after every local save (fire-and-forget).
        // Restore: on load, only when the local file is absent, so an existing
        // install is never overwritten by the server copy.
        private const string AgentStateApiBase = "https://bimmonkey-production.up.railway.app/api/firms/agent-state/";

        private void TryPushAgentState(string kind, string localPath)
        {
            if (string.IsNullOrEmpty(_bimMonkeyApiKey)) return;
            System.Threading.Tasks.Task.Run(async () =>
            {
                try
                {
                    if (!File.Exists(localPath)) return;
                    var json = File.ReadAllText(localPath, System.Text.Encoding.UTF8);
                    if (string.IsNullOrWhiteSpace(json)) return;
                    JToken payload;
                    try { payload = JToken.Parse(json); } catch { return; } // never push a corrupt file
                    var body = new JObject { ["payload"] = payload }.ToString(Formatting.None);
                    using var client = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(15) };
                    client.DefaultRequestHeaders.Add("Authorization", $"Bearer {_bimMonkeyApiKey}");
                    var content = new System.Net.Http.StringContent(body, System.Text.Encoding.UTF8, "application/json");
                    await client.PutAsync(AgentStateApiBase + kind, content);
                }
                catch { /* fire and forget */ }
            });
        }

        private void TryRestoreAgentState()
        {
            if (string.IsNullOrEmpty(_bimMonkeyApiKey)) return;
            var targets = new (string kind, string path)[]
            {
                ("memories", MemoryFile),
                ("preferences", PreferencesPath),
            };
            System.Threading.Tasks.Task.Run(async () =>
            {
                var restoredAny = false;
                foreach (var (kind, path) in targets)
                {
                    try
                    {
                        if (File.Exists(path) && new FileInfo(path).Length > 2) continue; // local copy wins
                        using var client = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(15) };
                        client.DefaultRequestHeaders.Add("Authorization", $"Bearer {_bimMonkeyApiKey}");
                        var resp = await client.GetAsync(AgentStateApiBase + kind);
                        if (!resp.IsSuccessStatusCode) continue; // 404 = nothing saved yet
                        var doc = JObject.Parse(await resp.Content.ReadAsStringAsync());
                        var payload = doc["payload"];
                        if (payload == null) continue;
                        Directory.CreateDirectory(Path.GetDirectoryName(path));
                        File.WriteAllText(path, payload.ToString(Formatting.Indented), System.Text.Encoding.UTF8);
                        restoredAny = true;
                        System.Diagnostics.Debug.WriteLine($"[AgentChatPanel] Agent state '{kind}' restored from server to {path}");
                    }
                    catch { /* fire and forget */ }
                }
                if (restoredAny)
                {
                    // Re-run the in-process load so the restored state applies this session.
                    try { await LoadPreferencesAndCorrectionsAsync(); } catch { }
                }
            });
        }

        // Pulls the core knowledge files from the API into memory for this session. Replaces the
        // old startup sync, which wrote plaintext copies into the add-in folder on disk — the
        // opposite of what the encrypted corpus was meant to achieve. Nothing is written to disk.
        private void TrySyncKnowledgeFiles()
        {
            if (string.IsNullOrEmpty(_bimMonkeyApiKey)) return;
            RevitMCPBridge.AgentFramework.KnowledgeStore.ApiKey = _bimMonkeyApiKey;
            System.Threading.Tasks.Task.Run(async () =>
            {
                try
                {
                    await RevitMCPBridge.AgentFramework.KnowledgeStore.PreloadAsync(CoreKnowledgeFiles);
                    // The CAD rules block was loaded from the local copy at construction; now the
                    // server copy is in memory, prefer it for the rest of the session.
                    LoadCadVisualRulesQuickRef();
                    System.Diagnostics.Debug.WriteLine($"[AgentChatPanel] Knowledge preloaded: {RevitMCPBridge.AgentFramework.KnowledgeStore.CachedCount} files in memory");
                }
                catch { /* fire and forget — GetOrLocal keeps serving local copies */ }
            });
        }

        // Shared with the Connect build (src/Connect/ModelSnapshot.cs) since 2026-11-25; one payload, two pushers.
        private JObject BuildSnapshotPayload(StartupSummary summary) => RevitMCPBridge2026.Connect.ModelSnapshot.BuildPayload(_uiApp, summary);

        private static async Task PostSnapshotAsync(JObject snapshot, string apiKey)
        {
            try
            {
                var body = new System.Net.Http.StringContent(
                    snapshot.ToString(Newtonsoft.Json.Formatting.None),
                    System.Text.Encoding.UTF8, "application/json");
                using var client = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(20) };
                client.DefaultRequestHeaders.Add("Authorization", $"Bearer {apiKey}");
                await RevitMCPBridge.AgentFramework.ApiRetry.PostAsync(client, "https://bimmonkey-production.up.railway.app/api/plugin/model-snapshot", body);
            }
            catch { }
        }

        private string BuildSmartGreeting(StartupSummary s)
        {
            var lines = new System.Text.StringBuilder();
            bool hasAlert = false;

            // Issue date alert — only surface if within 14 days (beyond that it's noise)
            if (!string.IsNullOrEmpty(s.IssueDate) && s.DaysUntilIssue.HasValue)
            {
                var d = s.DaysUntilIssue.Value;
                if (d == 0)
                { lines.AppendLine($"⚠️ Your drawings are due TODAY ({DateTime.Parse(s.IssueDate):MMM d})."); hasAlert = true; }
                else if (d > 0 && d <= 14)
                { lines.AppendLine($"Your drawings are going out in {d} day{(d == 1 ? "" : "s")} ({DateTime.Parse(s.IssueDate):MMM d})."); hasAlert = true; }
                else if (d < 0)
                { lines.AppendLine($"⚠️ Issue date was {DateTime.Parse(s.IssueDate):MMM d, yyyy} ({Math.Abs(d)} days ago) — is there a new date?"); hasAlert = true; }
                // > 14 days: stay silent
            }

            // Sheet gaps
            if (s.EmptySheetCount > 0)
            {
                lines.AppendLine($"I see {s.EmptySheetCount} empty sheet{(s.EmptySheetCount == 1 ? "" : "s")} in the set.");
                hasAlert = true;
            }
            if (!s.HasDoorSchedule && s.TotalSheets > 0)
            {
                lines.AppendLine("No door schedule found in the set.");
                hasAlert = true;
            }
            if (!s.HasWindowSchedule && s.TotalSheets > 0)
            {
                lines.AppendLine("No window schedule found in the set.");
                hasAlert = true;
            }

            var namePrefix = string.IsNullOrWhiteSpace(_userFirstName) ? "Hello!" : $"Hey {_userFirstName}!";

            // No issue date set — ask for it naturally
            if (string.IsNullOrEmpty(s.IssueDate) && s.TotalSheets > 0)
            {
                var q = hasAlert
                    ? $"{namePrefix} {lines.ToString().Trim()}\n\nWhen are these drawings going out? I'll keep track of the date for you."
                    : $"{namePrefix} When are these drawings going out? I'll keep track of the date for you.";
                return q;
            }

            if (hasAlert)
            {
                lines.AppendLine("\nShould I run a full completeness check before we start?");
                return $"{namePrefix} {lines.ToString().Trim()}";
            }

            return $"{namePrefix} I'm ready to help with your drawings. What would you like to work on today?";
        }

        private void RelockDocument()
        {
            var doc = _uiApp?.ActiveUIDocument?.Document;
            if (doc == null)
            {
                MessageBox.Show("No document is currently open in Revit.", "No Document");
                return;
            }
            _lockedDocTitle = doc.Title;
            if (_lockedDocLabel != null)
                Dispatcher.Invoke(() => _lockedDocLabel.Text = $"Model: {_lockedDocTitle}");
            AddAssistantMessage($"Document lock updated to: {_lockedDocTitle}");
        }

        private void TogglePipe()
        {
            var server = RevitMCPBridgeApp.GetServer();
            if (server == null)
            {
                AddAssistantMessage("Server not found — start it from the BIM Monkey ribbon first.");
                return;
            }

            if (_pipePaused)
            {
                server.Start();
                _pipePaused = false;
                _pipePauseButton.Content = "⏸";
                _pipePauseButton.Background = ChatTheme.Neutral;
                _statusText.Text = "Ready";
                AddAssistantMessage("Pipe resumed. Ready for generation.");
            }
            else
            {
                server.Stop();
                _pipePaused = true;
                _pipePauseButton.Content = "▶";
                _pipePauseButton.Background = new SolidColorBrush(Color.FromRgb(160, 90, 0));
                _statusText.Text = "Pipe paused — open Revit dialogs now";
                AddAssistantMessage("Pipe paused. Revit dialogs (VG, Revisions, etc.) are now accessible. Click **Resume Pipe** when done.");
            }
        }

        private string CheckDocumentGuard(string methodName)
        {
            if (string.IsNullOrEmpty(_lockedDocTitle)) return null;
            if (!IsWriteOperation(methodName)) return null;
            var currentDoc = _uiApp?.ActiveUIDocument?.Document?.Title;
            if (string.IsNullOrEmpty(currentDoc)) return null;
            if (string.Equals(currentDoc, _lockedDocTitle, StringComparison.OrdinalIgnoreCase)) return null;
            return JsonConvert.SerializeObject(new
            {
                success = false,
                error = $"DOCUMENT LOCK: Active Revit document is \"{currentDoc}\" but this session is locked to \"{_lockedDocTitle}\". Switch to the correct model in Revit, or click Relock in the chat header to update the lock."
            });
        }

        private bool IsNegativeCorrectionSignal(string msg)
        {
            var lower = msg.ToLower().Trim();
            if (lower == "no" || lower == "wrong" || lower == "stop" || lower == "wait" || lower == "undo") return true;
            var starters = new[] {
                "no,", "no.", "no ", "that's wrong", "thats wrong", "not right", "not like that",
                "don't do", "dont do", "that's not", "thats not", "incorrect", "that is wrong",
                "i'll fix", "ill fix", "let me fix", "i'll correct", "ill correct",
                "wrong,", "wrong.", "actually,", "actually.", "wait,", "stop,"
            };
            return starters.Any(s => lower.StartsWith(s) || lower.Contains(" " + s));
        }

        private static readonly string[] _vicinityMapTriggers = new[]
        {
            "vicinity map", "vicinitymap", "site map", "sitemap",
            "location map", "area map", "neighborhood map", "street map",
            "surrounding streets", "map of the area", "generate a map",
            "create a map", "make a map", "osm map", "proximity map"
        };

        private bool IsVicinityMapRequest(string msg)
        {
            var lower = msg.ToLower();
            return System.Array.Exists(_vicinityMapTriggers, t => lower.Contains(t));
        }

        private bool IsDoneSignal(string msg)
        {
            var lower = msg.ToLower().Trim();
            return lower == "done" || lower == "okay" || lower == "ok" || lower == "finished"
                || lower.StartsWith("done ") || lower.StartsWith("done,") || lower.StartsWith("done.")
                || lower.StartsWith("that's it") || lower.StartsWith("thats it")
                || lower.StartsWith("i'm done") || lower.StartsWith("im done")
                || lower.StartsWith("all done") || lower.StartsWith("finished");
        }

        private string BuildCorrectionDiff()
        {
            if (_correctionWatchStart == DateTime.MinValue) return null;
            try
            {
                var changes = ChangeTracker.Instance.GetChangesSince(_correctionWatchStart);
                var relevant = changes.Where(c =>
                    c.ChangeType == ChangeType.ElementsModified ||
                    c.ChangeType == ChangeType.ElementsAdded).ToList();
                if (relevant.Count == 0) return null;

                var sb = new System.Text.StringBuilder();
                foreach (var c in relevant)
                {
                    if (c.Details != null && c.Details.TryGetValue("elements", out var elems))
                        sb.AppendLine($"[{c.ChangeType}] tx='{c.TransactionName}': {JsonConvert.SerializeObject(elems)}");
                    else if (c.Details != null && c.Details.TryGetValue("elementIds", out var ids))
                        sb.AppendLine($"[{c.ChangeType}] tx='{c.TransactionName}': ids={JsonConvert.SerializeObject(ids)}");
                }
                return sb.Length > 0 ? sb.ToString() : null;
            }
            catch { return null; }
        }

        private string HandleMemoryStoreCorrection(JObject parameters)
        {
            var whatISaid = parameters?["whatISaid"]?.ToString();
            var whatWasWrong = parameters?["whatWasWrong"]?.ToString();
            var correctApproach = parameters?["correctApproach"]?.ToString();

            if (string.IsNullOrEmpty(whatISaid) || string.IsNullOrEmpty(whatWasWrong) || string.IsNullOrEmpty(correctApproach))
            {
                return JsonConvert.SerializeObject(new { success = false, error = "whatISaid, whatWasWrong, and correctApproach are all required" });
            }

            var memory = new MemoryItem
            {
                Id = Guid.NewGuid().ToString("N").Substring(0, 8),
                Content = $"CORRECTION:\nWhat I said: {whatISaid}\nWhat was wrong: {whatWasWrong}\nCorrect approach: {correctApproach}",
                MemoryType = "correction",
                Project = parameters?["project"]?.ToString(),
                Importance = 9, // Corrections are high importance
                Tags = new List<string> { "correction", parameters?["category"]?.ToString() ?? "general" },
                CreatedAt = DateTime.Now,
                Source = "revit-ai"
            };

            var memories = LoadMemories();
            memories.Add(memory);
            SaveMemories(memories);
            _ = SyncMemoryToBackendAsync(memory.Content, "correction", 9);
            _ = SyncCorrectionToBackendAsync(whatISaid, whatWasWrong, correctApproach, parameters?["category"]?.ToString(), parameters?["project"]?.ToString());
            OnCorrectionStoredForOnboarding();

            return JsonConvert.SerializeObject(new
            {
                success = true,
                id = memory.Id,
                message = "Correction stored with high priority"
            });
        }

        private string HandleMemoryGetCorrections(JObject parameters)
        {
            var project = parameters?["project"]?.ToString();
            var limit = parameters?["limit"]?.ToObject<int>() ?? 10;

            var memories = LoadMemories();

            var corrections = memories
                .Where(m => m.MemoryType == "correction" && (string.IsNullOrEmpty(project) || m.Project == project))
                .OrderByDescending(m => m.CreatedAt)
                .Take(limit)
                .Select(m => new
                {
                    m.Id,
                    m.Content,
                    m.Project,
                    m.Tags,
                    createdAt = m.CreatedAt.ToString("o")
                })
                .ToList();

            return JsonConvert.SerializeObject(new
            {
                success = true,
                count = corrections.Count,
                corrections = corrections
            });
        }

        private string HandleMemorySummarizeSession(JObject parameters)
        {
            var project = parameters?["project"]?.ToString();
            var summary = parameters?["summary"]?.ToString();

            if (string.IsNullOrEmpty(project) || string.IsNullOrEmpty(summary))
            {
                return JsonConvert.SerializeObject(new { success = false, error = "project and summary are required" });
            }

            var keyOutcomes = parameters?["keyOutcomes"]?.ToObject<List<string>>() ?? new List<string>();
            var decisionsMade = parameters?["decisionsMade"]?.ToObject<List<string>>() ?? new List<string>();
            var problemsSolved = parameters?["problemsSolved"]?.ToObject<List<string>>() ?? new List<string>();
            var openQuestions = parameters?["openQuestions"]?.ToObject<List<string>>() ?? new List<string>();
            var nextSteps = parameters?["nextSteps"]?.ToObject<List<string>>() ?? new List<string>();

            var contentBuilder = new System.Text.StringBuilder();
            contentBuilder.AppendLine($"SESSION SUMMARY - {project}");
            contentBuilder.AppendLine($"Date: {DateTime.Now:yyyy-MM-dd HH:mm}");
            contentBuilder.AppendLine();
            contentBuilder.AppendLine($"Summary: {summary}");

            if (keyOutcomes.Count > 0)
            {
                contentBuilder.AppendLine();
                contentBuilder.AppendLine("Key Outcomes:");
                foreach (var outcome in keyOutcomes)
                    contentBuilder.AppendLine($"  - {outcome}");
            }

            if (decisionsMade.Count > 0)
            {
                contentBuilder.AppendLine();
                contentBuilder.AppendLine("Decisions Made:");
                foreach (var decision in decisionsMade)
                    contentBuilder.AppendLine($"  - {decision}");
            }

            if (problemsSolved.Count > 0)
            {
                contentBuilder.AppendLine();
                contentBuilder.AppendLine("Problems Solved:");
                foreach (var problem in problemsSolved)
                    contentBuilder.AppendLine($"  - {problem}");
            }

            if (openQuestions.Count > 0)
            {
                contentBuilder.AppendLine();
                contentBuilder.AppendLine("Open Questions:");
                foreach (var question in openQuestions)
                    contentBuilder.AppendLine($"  - {question}");
            }

            if (nextSteps.Count > 0)
            {
                contentBuilder.AppendLine();
                contentBuilder.AppendLine("Next Steps:");
                foreach (var step in nextSteps)
                    contentBuilder.AppendLine($"  - {step}");
            }

            var memory = new MemoryItem
            {
                Id = Guid.NewGuid().ToString("N").Substring(0, 8),
                Content = contentBuilder.ToString(),
                MemoryType = "session",
                Project = project,
                Importance = 8,
                Tags = new List<string> { "session-summary", project.ToLower().Replace(" ", "-") },
                CreatedAt = DateTime.Now,
                Source = "revit-ai"
            };

            var memories = LoadMemories();
            memories.Add(memory);
            SaveMemories(memories);

            return JsonConvert.SerializeObject(new
            {
                success = true,
                id = memory.Id,
                message = "Session summary stored"
            });
        }

        private string HandleMemoryStats()
        {
            var memories = LoadMemories();

            var stats = new
            {
                success = true,
                totalMemories = memories.Count,
                byType = memories.GroupBy(m => m.MemoryType).ToDictionary(g => g.Key, g => g.Count()),
                byProject = memories.Where(m => !string.IsNullOrEmpty(m.Project))
                    .GroupBy(m => m.Project).ToDictionary(g => g.Key, g => g.Count()),
                corrections = memories.Count(m => m.MemoryType == "correction"),
                recentCount = memories.Count(m => m.CreatedAt > DateTime.Now.AddDays(-7)),
                oldestMemory = memories.Min(m => (DateTime?)m.CreatedAt)?.ToString("g"),
                newestMemory = memories.Max(m => (DateTime?)m.CreatedAt)?.ToString("g")
            };

            return JsonConvert.SerializeObject(stats);
        }

        #endregion

        /// <summary>
        /// Memory item for local storage
        /// </summary>
        private class MemoryItem
        {
            public string Id { get; set; }
            public string Content { get; set; }
            public string MemoryType { get; set; }
            public string Project { get; set; }
            public int Importance { get; set; }
            public List<string> Tags { get; set; }
            public DateTime CreatedAt { get; set; }
            public string Source { get; set; }
        }

        /// <summary>Image attached via clipboard paste or file browse.</summary>
        private class AttachedImage
        {
            public string Base64Data { get; set; }
            public string MediaType { get; set; }   // "image/png" or "image/jpeg"
            public string Label { get; set; }        // display label in preview strip
            public string TextData { get; set; }     // set for .md/.txt attachments — sent as a text document block
        }

        private async void InputTextBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)  // hooked as PreviewKeyDown
        {
            // Slash palette navigation — handled before anything else
            if (_slashPalette != null && _slashPalette.IsOpen)
            {
                switch (e.Key)
                {
                    case System.Windows.Input.Key.Down:
                        if (_slashPaletteList.Items.Count > 0)
                        {
                            var next = Math.Min((_slashPaletteList.SelectedIndex < 0 ? -1 : _slashPaletteList.SelectedIndex) + 1,
                                                _slashPaletteList.Items.Count - 1);
                            _slashPaletteList.SelectedIndex = next;
                            _slashPaletteList.ScrollIntoView(_slashPaletteList.SelectedItem);
                        }
                        e.Handled = true;
                        return;
                    case System.Windows.Input.Key.Up:
                        if (_slashPaletteList.Items.Count > 0)
                        {
                            var prev = Math.Max((_slashPaletteList.SelectedIndex < 0 ? 1 : _slashPaletteList.SelectedIndex) - 1, 0);
                            _slashPaletteList.SelectedIndex = prev;
                            _slashPaletteList.ScrollIntoView(_slashPaletteList.SelectedItem);
                        }
                        e.Handled = true;
                        return;
                    case System.Windows.Input.Key.Enter:
                    case System.Windows.Input.Key.Tab:
                        CommitPaletteSelection();
                        e.Handled = true;
                        return;
                    case System.Windows.Input.Key.Escape:
                        CloseSlashPalette();
                        e.Handled = true;
                        return;
                }
            }

            bool ctrl = (System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Control) != 0;

            // Sprint 2C — explicitly handle standard text-editing shortcuts so Revit can't intercept them
            if (ctrl)
            {
                switch (e.Key)
                {
                    case System.Windows.Input.Key.A:
                        _inputTextBox.SelectAll();
                        e.Handled = true;
                        return;
                    case System.Windows.Input.Key.C:
                        _inputTextBox.Copy();
                        e.Handled = true;
                        return;
                    case System.Windows.Input.Key.X:
                        _inputTextBox.Cut();
                        e.Handled = true;
                        return;
                    case System.Windows.Input.Key.Z:
                        _inputTextBox.Undo();
                        e.Handled = true;
                        return;
                    case System.Windows.Input.Key.Y:
                        _inputTextBox.Redo();
                        e.Handled = true;
                        return;
                    case System.Windows.Input.Key.V:
                        // Sprint 2B — if clipboard has an image, attach it; otherwise paste text normally
                        if (System.Windows.Clipboard.ContainsImage())
                        {
                            HandleImagePaste();
                            e.Handled = true;
                            return;
                        }
                        // Offer to save large text pastes to project memory
                        if (System.Windows.Clipboard.ContainsText())
                        {
                            var clipText = System.Windows.Clipboard.GetText();
                            if (clipText.Length > 300 && _pasteBanner != null)
                            {
                                _pendingPasteText = clipText;
                                _pasteBanner.Visibility = Visibility.Visible;
                            }
                        }
                        _inputTextBox.Paste();
                        e.Handled = true;
                        return;
                }
            }

            // Ctrl+Enter or plain Enter (Shift+Enter adds newline) to submit
            if (e.Key == System.Windows.Input.Key.Enter && !_isProcessing && !_subscriptionBlocked && !_isOffline)
            {
                bool shiftPressed = (System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Shift) != 0;
                if (ctrl || !shiftPressed)
                {
                    e.Handled = true;
                    await SendMessage();
                }
            }
        }

        // ─────────────────────────────────────────────────────────────────
        // Slash command palette
        // ─────────────────────────────────────────────────────────────────

        private void InputTextBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            var text = _inputTextBox.Text;
            if (text.StartsWith("/"))
            {
                if (_cachedSkills == null)
                    _ = RefreshSkillsCacheAsync(); // fire-and-forget; palette will refresh when done
                OpenSlashPalette(text.Substring(1).ToLowerInvariant());
            }
            else
            {
                CloseSlashPalette();
            }
        }

        private async Task RefreshSkillsCacheAsync()
        {
            try
            {
                using (var client = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(8) })
                {
                    client.DefaultRequestHeaders.Add("Authorization", $"Bearer {_bimMonkeyApiKey}");
                    var resp = await RevitMCPBridge.AgentFramework.ApiRetry.GetAsync(client, "https://bimmonkey-production.up.railway.app/api/skills");
                    if (!resp.IsSuccessStatusCode) return;
                    var json  = await resp.Content.ReadAsStringAsync();
                    var data  = JObject.Parse(json);
                    var list  = new List<BimMonkeySkill>();
                    foreach (var s in (data["skills"] as JArray) ?? new JArray())
                    {
                        var content = s["content"]?.ToString() ?? "";
                        var isScript = content.StartsWith("[revit-script]");
                        list.Add(new BimMonkeySkill
                        {
                            Slug        = s["slug"]?.ToString(),
                            Name        = s["name"]?.ToString(),
                            Description = s["description"]?.ToString(),
                            Type        = isScript ? "revit-script" : "workflow",
                            Content     = isScript ? content.Substring("[revit-script]\n".Length) : content
                        });
                    }
                    _cachedSkills = list;
                    // If the palette is still open, refresh it with the newly loaded skills
                    Dispatcher.Invoke(() =>
                    {
                        if (_slashPalette?.IsOpen == true && _inputTextBox.Text.StartsWith("/"))
                            UpdateSlashPalette(_inputTextBox.Text.Substring(1).ToLowerInvariant());
                    });
                }
            }
            catch { /* silently fail — palette just won't show skills */ }
        }

        private void OpenSlashPalette(string filter)
        {
            // Build palette lazily on first open
            if (_slashPalette == null)
            {
                _slashPaletteList = new ListBox
                {
                    Background  = ChatTheme.SurfaceAlt,
                    Foreground  = ChatTheme.TextPrimary,
                    BorderThickness = new Thickness(1),
                    BorderBrush = ChatTheme.Border,
                    MaxHeight   = 220,
                    FontSize    = 13,
                    SelectionMode = SelectionMode.Single,
                    Padding     = new Thickness(0)
                };

                // Click to commit
                _slashPaletteList.MouseLeftButtonUp += (s, e2) =>
                {
                    if (_slashPaletteList.SelectedItem != null)
                        CommitPaletteSelection();
                };

                // Style selected item
                var style = new Style(typeof(ListBoxItem));
                style.Setters.Add(new Setter(ListBoxItem.PaddingProperty, new Thickness(10, 6, 10, 6)));
                style.Setters.Add(new Setter(ListBoxItem.BackgroundProperty, Brushes.Transparent));
                style.Setters.Add(new Setter(ListBoxItem.ForegroundProperty, ChatTheme.TextPrimary));
                var selectedTrigger = new Trigger { Property = ListBoxItem.IsSelectedProperty, Value = true };
                selectedTrigger.Setters.Add(new Setter(ListBoxItem.BackgroundProperty,
                    ChatTheme.Selection));
                style.Triggers.Add(selectedTrigger);
                _slashPaletteList.ItemContainerStyle = style;

                _slashPalette = new System.Windows.Controls.Primitives.Popup
                {
                    PlacementTarget = _inputTextBox,
                    Placement       = System.Windows.Controls.Primitives.PlacementMode.Top,
                    StaysOpen       = true,
                    AllowsTransparency = true,
                    Child           = new Border
                    {
                        Background   = ChatTheme.SurfaceAlt,
                        BorderBrush  = ChatTheme.Border,
                        BorderThickness = new Thickness(1),
                        Child        = _slashPaletteList,
                        Effect       = new System.Windows.Media.Effects.DropShadowEffect
                        {
                            Color   = Colors.Black,
                            BlurRadius = 8,
                            ShadowDepth = 2,
                            Opacity = 0.7
                        }
                    }
                };

                // Bind popup width to input box width
                _inputTextBox.SizeChanged += (s, e2) =>
                    { if (_slashPalette != null) _slashPalette.Width = _inputTextBox.ActualWidth; };
            }

            _slashPalette.Width = _inputTextBox.ActualWidth;
            UpdateSlashPalette(filter);

            if (!_slashPalette.IsOpen)
                _slashPalette.IsOpen = true;
        }

        private static readonly (string slug, string name, string description)[] BuiltinCommands = new[]
        {
            ("/remember", "/remember",  "Save a note to project or firm memory"),
            ("/train",    "/train",     "Upload a permit set PDF to the Training Library"),
            ("/upload",   "/upload",    "Alias for /train — upload a PDF to Training Library"),
        };

        private void UpdateSlashPalette(string filter)
        {
            if (_slashPaletteList == null) return;
            _slashPaletteList.Items.Clear();

            // Built-in commands
            foreach (var cmd in BuiltinCommands)
            {
                if (!string.IsNullOrEmpty(filter) && !cmd.slug.Contains(filter) && !cmd.description.ToLowerInvariant().Contains(filter))
                    continue;
                _slashPaletteList.Items.Add(MakePaletteRow(cmd.name, cmd.description, isBuiltin: true));
            }

            // User skills (from API cache)
            var skills = _cachedSkills ?? new List<BimMonkeySkill>();
            foreach (var skill in skills)
            {
                if (!string.IsNullOrEmpty(filter) &&
                    !skill.Slug.Contains(filter) &&
                    !skill.Name.ToLowerInvariant().Contains(filter) &&
                    !skill.Description.ToLowerInvariant().Contains(filter))
                    continue;
                _slashPaletteList.Items.Add(MakePaletteRow("/" + skill.Slug, skill.Description, isBuiltin: false));
            }

            if (_slashPaletteList.Items.Count == 0)
            {
                CloseSlashPalette();
                return;
            }

            // Auto-select first item
            _slashPaletteList.SelectedIndex = 0;
        }

        private FrameworkElement MakePaletteRow(string command, string description, bool isBuiltin)
        {
            var panel = new StackPanel { Tag = command };
            var cmdLabel = new TextBlock
            {
                Text       = command,
                FontWeight = FontWeights.SemiBold,
                Foreground = isBuiltin
                    ? ChatTheme.CmdBuiltin
                    : ChatTheme.CmdCustom,
                FontSize   = 13
            };
            var descLabel = new TextBlock
            {
                Text       = description,
                Foreground = ChatTheme.TextSecondary,
                FontSize   = 11,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            panel.Children.Add(cmdLabel);
            panel.Children.Add(descLabel);
            return panel;
        }

        private void CommitPaletteSelection()
        {
            if (_slashPaletteList?.SelectedItem is FrameworkElement row && row.Tag is string command)
            {
                _inputTextBox.Text = command + " ";
                _inputTextBox.CaretIndex = _inputTextBox.Text.Length;
                CloseSlashPalette();
                _inputTextBox.Focus();
            }
        }

        private void CloseSlashPalette()
        {
            if (_slashPalette != null && _slashPalette.IsOpen)
                _slashPalette.IsOpen = false;
        }

        // Sprint 2B — capture clipboard image and add to pending attachments.
        // Encoded as JPEG (q85, long edge capped at 2000px): PNG-encoding pasted
        // photos produced base64 payloads 5-10x larger — slow sends, expensive
        // vision tokens, and instant history-trim pressure.
        private void HandleImagePaste()
        {
            try
            {
                System.Windows.Media.Imaging.BitmapSource bitmapSource = System.Windows.Clipboard.GetImage();
                if (bitmapSource == null) return;

                const double maxEdge = 2000.0;
                double longest = Math.Max(bitmapSource.PixelWidth, bitmapSource.PixelHeight);
                if (longest > maxEdge)
                {
                    double scale = maxEdge / longest;
                    bitmapSource = new System.Windows.Media.Imaging.TransformedBitmap(
                        bitmapSource, new System.Windows.Media.ScaleTransform(scale, scale));
                }

                var encoder = new System.Windows.Media.Imaging.JpegBitmapEncoder { QualityLevel = 85 };
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmapSource));
                using (var ms = new System.IO.MemoryStream())
                {
                    encoder.Save(ms);
                    var base64 = Convert.ToBase64String(ms.ToArray());
                    AddAttachment(new AttachedImage { Base64Data = base64, MediaType = "image/jpeg", Label = "Screenshot" });
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Image paste failed: {ex.Message}");
            }
        }

        // Sprint 2B — add image to pending list and update preview strip
        private void AddAttachment(AttachedImage img)
        {
            _pendingAttachments.Add(img);
            RefreshAttachmentPreview();
            TelemetryService.Track(_bimMonkeyApiKey, "image_attached", metadata: new
            {
                media_type = img.MediaType,
                size_chars = img.Base64Data?.Length ?? 0,
                label = img.Label,
            });
        }

        private void RemoveAttachment(AttachedImage img)
        {
            _pendingAttachments.Remove(img);
            RefreshAttachmentPreview();
        }

        private void RefreshAttachmentPreview()
        {
            _attachmentPreviewPanel.Children.Clear();
            _attachmentPreviewPanel.Visibility = _pendingAttachments.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            foreach (var att in _pendingAttachments)
            {
                var chip = new Border
                {
                    Background = new SolidColorBrush(Color.FromRgb(0, 100, 180)),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(8, 4, 8, 4),
                    Margin = new Thickness(0, 0, 6, 0),
                    Cursor = System.Windows.Input.Cursors.Hand
                };
                var chipText = new TextBlock
                {
                    Text = $"📎 {att.Label}  ✕",
                    Foreground = Brushes.White,
                    FontSize = 12
                };
                var captured = att;
                chip.MouseLeftButtonUp += (s, e) => RemoveAttachment(captured);
                chip.Child = chipText;
                _attachmentPreviewPanel.Children.Add(chip);
            }
        }

        private async Task SendMessage()
        {
            var message = _inputTextBox.Text.Trim();
            if (string.IsNullOrEmpty(message) || _isProcessing || _subscriptionBlocked || _isOffline) return;

            // ── If previous message was a bare memory command, treat this as the note ──
            if (_pendingRememberMode && !message.StartsWith("/"))
            {
                _pendingRememberMode = false;
                _inputTextBox.Text = "";
                AddUserMessage(message);
                ShowRememberScopePicker(message);
                return;
            }
            _pendingRememberMode = false;

            // ── Skill invocation: /slug → look up in API cache (or fetch if cold) ──────
            if (message.StartsWith("/") && !message.StartsWith("//"))
            {
                var parts        = message.Split(new[] { ' ' }, 2);
                var slug         = parts[0].TrimStart('/').ToLowerInvariant();
                var trailingArgs = parts.Length > 1 ? parts[1].Trim() : "";
                // Populate cache if empty (user may not have opened the palette yet)
                if (_cachedSkills == null)
                    await RefreshSkillsCacheAsync();
                var skill = _cachedSkills?.Find(s =>
                    string.Equals(s.Slug, slug, StringComparison.OrdinalIgnoreCase));
                if (skill != null)
                {
                    string injected;
                    if (skill.Type == "revit-script")
                    {
                        injected = $"[SKILL: {skill.Name}] Execute the following C# script via callMCPMethod with method=executeRevitScript:\n```csharp\n{skill.Content}\n```\n" +
                                   (string.IsNullOrEmpty(trailingArgs) ? "" : $"Additional context from user: {trailingArgs}");
                    }
                    else
                    {
                        injected = $"[SKILL: {skill.Name}]\n{skill.Content}" +
                                   (string.IsNullOrEmpty(trailingArgs) ? "" : $"\n\nUser context: {trailingArgs}");
                    }
                    _inputTextBox.Text = "";
                    CloseSlashPalette();
                    AddUserMessage(message);
                    _lastUserMessage = message;
                    _lastToolCall    = null;
                    message          = injected;
                    goto SendToAgent;
                }
                // Unknown /command — fall through to existing built-in checks
            }

            // ── Memory commands: /remember /save /note /mem /keep (+ text) ───────────
            var _rememberAliases = new[] { "/remember", "/save", "/note", "/mem", "/keep" };
            var _matchedRemember = _rememberAliases.FirstOrDefault(a =>
                message.Equals(a, StringComparison.OrdinalIgnoreCase) ||
                message.StartsWith(a + " ", StringComparison.OrdinalIgnoreCase));

            if (_matchedRemember != null)
            {
                _inputTextBox.Text = "";
                var noteText = message.Length > _matchedRemember.Length
                    ? message.Substring(_matchedRemember.Length).Trim()
                    : "";

                if (string.IsNullOrWhiteSpace(noteText))
                {
                    AddSystemMessage("What should I remember? Type it and I'll ask where to save it.");
                    _pendingRememberMode = true;
                    return;
                }

                ShowRememberScopePicker(noteText);
                return;
            }

            // ── Training upload: conversational intent ───────────────────────────────
            // Catches phrases like "upload this PDF", "add to training", "let's train on this"
            var _msgLower = message.ToLowerInvariant();
            var _trainIntent =
                (_msgLower.Contains("upload") && (_msgLower.Contains("pdf") || _msgLower.Contains("plan") || _msgLower.Contains("permit") || _msgLower.Contains("set") || _msgLower.Contains("drawing"))) ||
                (_msgLower.Contains("add") && (_msgLower.Contains("train") || _msgLower.Contains("library"))) ||
                (_msgLower.Contains("train") && (_msgLower.Contains("this") || _msgLower.Contains("on") || _msgLower.Contains("with"))) ||
                (_msgLower.Contains("upload") && _msgLower.Contains("train")) ||
                _msgLower == "upload" || _msgLower == "train";

            if (_trainIntent && !message.StartsWith("/"))
            {
                _inputTextBox.Text = "";
                var dlg2 = new OpenFileDialog
                {
                    Title       = "Select permit set PDF to upload to Training Library",
                    Filter      = "PDF files (*.pdf)|*.pdf",
                    Multiselect = false,
                };
                if (dlg2.ShowDialog() != true) return;
                var fp2 = dlg2.FileName;
                var fn2 = Path.GetFileNameWithoutExtension(fp2);
                var sz2 = new FileInfo(fp2).Length / (1024.0 * 1024.0);
                AddUserMessage(message);
                ShowPdfChoiceDialog(fp2);
                return;
            }

            // ── Training upload: /train /upload /training ────────────────────────────
            var _trainAliases = new[] { "/train", "/upload", "/training" };
            var _matchedTrain = _trainAliases.FirstOrDefault(a =>
                message.Equals(a, StringComparison.OrdinalIgnoreCase) ||
                message.StartsWith(a + " ", StringComparison.OrdinalIgnoreCase));

            if (_matchedTrain != null)
            {
                var customName = message.Length > _matchedTrain.Length
                    ? message.Substring(_matchedTrain.Length).Trim()
                    : null;
                _inputTextBox.Text = "";

                var dlg = new OpenFileDialog
                {
                    Title       = "Select permit set PDF to upload to Training Library",
                    Filter      = "PDF files (*.pdf)|*.pdf",
                    Multiselect = false,
                };
                if (dlg.ShowDialog() != true) return;

                var filePath    = dlg.FileName;
                var fileName    = Path.GetFileNameWithoutExtension(filePath);
                var projectName = string.IsNullOrWhiteSpace(customName) ? fileName : customName;
                var sizeMB      = new FileInfo(filePath).Length / (1024.0 * 1024.0);

                await ShowTrainConfirmAsync(filePath, projectName, sizeMB
                );
                return;
            }

            // Intercept "done" while correction watcher is active
            if (_correctionWatchActive && IsDoneSignal(message))
            {
                var diff = BuildCorrectionDiff();
                _lastCorrectionDiff = diff;
                _lastCorrectionTriggerOp = _correctionTriggerOperation;
                if (!string.IsNullOrEmpty(diff))
                    message = $"CORRECTION DIFF: trigger={_correctionTriggerOperation}\n{diff}\n\n{message}";
                _correctionWatchActive = false;
                _correctionTriggerOperation = null;
            }
            // Arm watcher when Barrett signals a correction after a write op
            else if (_correctionTriggerOperation != null && IsNegativeCorrectionSignal(message))
            {
                _correctionWatchActive = true;
                _correctionWatchStart = DateTime.Now;
            }

            // Track for feedback context
            _lastUserMessage = message;
            _lastToolCall = null;

            _inputTextBox.Text = "";
            AddUserMessage(message);  // show original in UI

            CloseSlashPalette();

            // Inject vicinity map routing instruction into the API message (invisible to user)
            if (IsVicinityMapRequest(message))
            {
                message = "[MANDATORY ROUTING: For this vicinity map request use this exact two-step workflow: " +
                          "1) runScript with scriptName=generate_vicinity_map.py to fetch OSM data and write vicinity_map.json + PNG. " +
                          "2) createVicinityMapLines to import the JSON as editable Revit detail lines and text notes. " +
                          "createVicinityMap does not exist — never use it. No API key needed. " +
                          "Warn the user the script takes 60-90 seconds before step 1.]\n\n" + message;
            }

            // Inject last ribbon-run script result so the user can ask about it
            var _lastScriptCtx = RevitMCPBridge.Commands.LastScriptResult.GetContextIfRecent();
            if (!string.IsNullOrEmpty(_lastScriptCtx))
                message = _lastScriptCtx + "\n\n" + message;

            SendToAgent:
            SetProcessing(true);
            ShowProgress("Thinking...");

            // Telemetry: track that the user sent a message
            TelemetryService.Track(_bimMonkeyApiKey, "chat_message");

            try
            {
                var projectName = _uiApp?.ActiveUIDocument?.Document?.Title ?? "Unknown";

                // Load CORE knowledge only to stay within Haiku's 200K context limit
                // Agent can use getKnowledgeFile tool to load additional files on demand
                // When the server owns the prompt (proxied + serverPrompt) it also injects core
                // knowledge, so none of it needs to be assembled or sent from here.
                var knowledgeBase = _serverPrompt ? "" : LoadCoreKnowledge();

                // Merge synthesized standards + manually saved firm notes into one block
                string firmBlock;
                {
                    var hasStandards = !string.IsNullOrWhiteSpace(_firmStandardsDoc);
                    var hasMemory    = !string.IsNullOrWhiteSpace(_firmMemory);
                    if (!hasStandards && !hasMemory)
                    {
                        firmBlock = "";
                    }
                    else
                    {
                        var sb = new System.Text.StringBuilder("\n\nFIRM KNOWLEDGE (follow these closely — learned from corrections and what you've been told):\n");
                        if (hasStandards) sb.Append(_firmStandardsDoc).AppendLine();
                        if (hasMemory)    sb.AppendLine("\n[Manually saved facts and preferences:]\n" + _firmMemory);
                        firmBlock = sb.ToString();
                    }
                }

                var correctionsBlock = string.IsNullOrWhiteSpace(_correctionsKnowledge)
                    ? ""
                    : $"\n\nPAST CORRECTIONS (things that went wrong and how they were fixed — do not repeat these mistakes):\n{_correctionsKnowledge}\n";

                var cadVisualBlock = string.IsNullOrWhiteSpace(_cadVisualRulesQuickRef)
                    ? ""
                    : $"\n\nCAD VISUAL RULES (full reference — all 10 sections):\n{_cadVisualRulesQuickRef}\n";

                var libraryBlock = string.IsNullOrWhiteSpace(_librarySummary)
                    ? ""
                    : $"\n\nAPPROVED EXAMPLES LIBRARY (details/sheets this firm has approved — use as quality benchmark):\n{_librarySummary}\n";

                var memoryBlock = string.IsNullOrWhiteSpace(_memoryContext)
                    ? ""
                    : $"\n\nMEMORY FROM PREVIOUS SESSIONS (what you learned and did last time):\n{_memoryContext}\n";

                var projectNotesBlock = string.IsNullOrWhiteSpace(_projectNotes)
                    ? ""
                    : $"\n\nPROJECT NOTES FOR '{projectName}' (stored from previous sessions on this project):\n{_projectNotes}\n";

                var persistentIntelBlock = "\n\nPERSISTENT INTELLIGENCE — CRITICAL:\n" +
                    "You have a memory system that survives across sessions.\n\n" +
                    "CORRECTION CAPTURE FLOW:\n" +
                    "When the user criticizes a write operation (says 'no', 'wrong', 'not like that', 'that's not right', 'wait', 'stop', 'undo', 'don't do that', 'I'll fix', 'let me fix'):\n" +
                    "  • If they haven't told you the fix: respond EXACTLY → \"Got it — can you show me how you'd do it? I'll watch while you work. Type 'done' when you're finished.\"\n" +
                    "    Do NOT call memoryStoreCorrection yet — wait for the diff.\n" +
                    "  • If he states the fix directly ('always put X', 'use Y not Z'): call memoryStoreCorrection immediately.\n" +
                    "When you receive a message starting with 'CORRECTION DIFF:':\n" +
                    "  Parse the element changes, synthesize a concise plain-language rule, call memoryStoreCorrection,\n" +
                    "  then confirm: \"Stored: [rule]. Does that sound right?\"\n\n" +
                    "STORE A MEMORY after important decisions:\n" +
                    "- Sheet numbering pattern, view template names, family names, project facts\n" +
                    "Call: memoryStore with content, memoryType (decision/fact/preference), importance 7-9\n\n" +
                    "RECALL MEMORIES when starting a task:\n" +
                    "- Before placing sheets: memoryRecall with query 'sheet layout preferences'\n" +
                    "- Before placing views: memoryRecall with query 'view template names'\n" +
                    "The goal: the user should never have to tell you the same thing twice.\n";

                var userNameBlock = string.IsNullOrWhiteSpace(_userFirstName)
                    ? $"\n\nTODAY'S DATE: {DateTime.Today:yyyy-MM-dd}\n"
                    : $"\n\nUSER: The person you are speaking with is {_userFirstName}. Always use their name when addressing them directly.\nTODAY'S DATE: {DateTime.Today:yyyy-MM-dd}\n";

                // Fetch startup summary once and cache — gives Claude context for "yes" responses to the greeting
                if (_startupSummary == null)
                    _startupSummary = IssuanceDateMethods.GetStartupSummary(_uiApp);

                var startupBlock = "";
                if (_startupSummary != null)
                {
                    var sb = new System.Text.StringBuilder("\n\nSESSION STARTUP CONTEXT (checked when Banana Chat opened):\n");
                    if (!string.IsNullOrEmpty(_startupSummary.IssueDate) && _startupSummary.DaysUntilIssue.HasValue)
                    {
                        var d = _startupSummary.DaysUntilIssue.Value;
                        sb.AppendLine(d == 0 ? $"- Issue date: TODAY ({_startupSummary.IssueDate})"
                            : d > 0 ? $"- Issue date: {_startupSummary.IssueDate} ({d} days out)"
                            : $"- Issue date: {_startupSummary.IssueDate} (OVERDUE by {Math.Abs(d)} days)");
                    }
                    if (_startupSummary.EmptySheetCount > 0)
                        sb.AppendLine($"- Empty sheets: {_startupSummary.EmptySheetCount}");
                    if (!_startupSummary.HasDoorSchedule)
                        sb.AppendLine("- No door schedule found in set");
                    if (!_startupSummary.HasWindowSchedule)
                        sb.AppendLine("- No window schedule found in set");
                    if (string.IsNullOrEmpty(_startupSummary.IssueDate))
                        sb.AppendLine("\nNo issue date is set. If the user gives any date or timeframe ('Friday', 'May 15', 'in two weeks'), call setIssuanceDate with the resolved date — do not ask them to type a command.");
                    sb.AppendLine("If the user says 'yes', 'sure', 'go ahead', or agrees to a completeness check, run: auditSheets, findUnplacedRooms, suggestViewRenames, findDuplicateFamilyTypes — then summarize all findings.");
                    startupBlock = sb.ToString();
                }

                var scriptLibraryBlock = ScriptParameters.PromptBlock(_scriptIndex);

                // First-line support (docs/support-agent.md §3.3): one line, so setup/key/billing questions go to the tool, not a guess.
                var supportBlock = "\n\nFor questions about setup, API keys, billing, plugin updates, errors or your account, call support_help; call support_escalate to reach a person.";

                // The static rules live in MasterRulesA / MasterRulesB below and, derived from them
                // byte-for-byte, on the server (api/prompts/plugin-master-{a,b}.txt via
                // scripts/extract_plugin_prompt.mjs --check). When this build is proxied and the
                // server announced serverPrompt, only the dynamic context goes out and the server
                // prepends the rules + core knowledge, so the rules never have to leave the server
                // for that session (plugin exposure audit, finding 01).
                var dynamicHead = $@"You are an expert Revit automation assistant with full access to the Revit API. You are integrated directly into Autodesk Revit and can read and modify the model.{userNameBlock}{startupBlock}{firmBlock}{correctionsBlock}{cadVisualBlock}{libraryBlock}{memoryBlock}{projectNotesBlock}{scriptLibraryBlock}{ScriptParameters.KeepBlock}{supportBlock}

CURRENT PROJECT: {projectName}";

                var systemPrompt = _serverPrompt
                    ? dynamicHead
                    : dynamicHead + "\n\n" + persistentIntelBlock.TrimStart('\n') + "\n\n" + MasterRulesA + "\n\n" + knowledgeBase + "\n\n" + MasterRulesB;

                // Sprint 2B — inject image attachments as vision blocks if present
                if (_pendingAttachments.Count > 0)
                {
                    var blocks = new List<object>();
                    // Only add text block if non-empty — Claude rejects empty text blocks
                    if (!string.IsNullOrWhiteSpace(message))
                        blocks.Add(new { type = "text", text = message });
                    foreach (var att in _pendingAttachments)
                    {
                        if (att.TextData != null)
                            blocks.Add(new { type = "document", source = new { type = "text", media_type = "text/plain", data = att.TextData }, title = att.Label ?? "document" });
                        else if (att.MediaType == "application/pdf")
                            blocks.Add(new { type = "document", source = new { type = "base64", media_type = att.MediaType, data = att.Base64Data } });
                        else
                            blocks.Add(new { type = "image", source = new { type = "base64", media_type = att.MediaType, data = att.Base64Data } });
                    }
                    if (_pendingAttachments.Any(a => a.TextData != null && a.Label != null && a.Label.StartsWith("Brief "))) OnBriefPartSent();
                    _agent.SetNextMessageContent(blocks);
                    _pendingAttachments.Clear();
                    RefreshAttachmentPreview();
                }

                TrackPromptProfile(systemPrompt, startupBlock, firmBlock, correctionsBlock, cadVisualBlock, libraryBlock, memoryBlock, projectNotesBlock, persistentIntelBlock);
                _runFailed = false;
                await _agent.RunAsync(message, systemPrompt);
            }
            catch (Exception ex)
            {
                AddErrorMessage(ex.Message);
                HideProgress();
                SetProcessing(false);
            }
        }

        private void StopAgent()
        {
            _agent?.NotifyInterrupted(); // cancels in-flight call + sends interrupted outcome
            HideProgress();
            SetProcessing(false);
            AddSystemMessage("Operation cancelled.");
        }

        private void ClearChat()
        {
            _chatHistory.Children.Clear();
            _agent?.ClearHistory();
            _sessionMessages.Clear();
            if (_elapsedText != null) _elapsedText.Text = "";
            if (_tokenText != null) _tokenText.Text = "";
            if (_costText != null) _costText.Text = "";
            _streamingTextBox = null;
            _streamingContainer = null;
            AddAssistantMessage("Chat cleared. How can I help you?");
        }

        #region Message Display Methods

        /// <summary>
        /// Creates a read-only TextBox that looks like a TextBlock but supports text selection and copy.
        /// </summary>
        private static System.Windows.Controls.TextBox SelectableText(
            string text,
            System.Windows.Media.Brush foreground,
            double fontSize = 14,
            FontFamily fontFamily = null)
        {
            return new System.Windows.Controls.TextBox
            {
                Text = text,
                Foreground = foreground,
                FontSize = fontSize,
                FontFamily = fontFamily ?? new FontFamily("Segoe UI"),
                Background = System.Windows.Media.Brushes.Transparent,
                BorderThickness = new Thickness(0),
                IsReadOnly = true,
                TextWrapping = TextWrapping.Wrap,
                Padding = new Thickness(0),
                Cursor = System.Windows.Input.Cursors.IBeam,
                IsTabStop = false,
                FocusVisualStyle = null
            };
        }

        private void AddUserMessage(string text)
        {
            // Track for session persistence
            TrackMessage("user", text);

            var border = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0, 120, 212)),
                CornerRadius = new CornerRadius(12, 12, 0, 12),
                Padding = new Thickness(12),
                Margin = new Thickness(50, 8, 8, 8),
                HorizontalAlignment = HorizontalAlignment.Right,
            };
            border.Child = SelectableText(text, Brushes.White);
            _chatHistory.Children.Add(border);
            ScrollToBottom();
        }

        private void AddAssistantMessage(string text)
        {
            // Track for session persistence
            TrackMessage("assistant", text);

            _lastAssistantResponse = text;
            _feedbackMessageIndex++;
            var messageIndex = _feedbackMessageIndex;

            // Main container
            var container = new StackPanel { Margin = new Thickness(8, 8, 50, 8), HorizontalAlignment = HorizontalAlignment.Left };

            // Message bubble
            var border = new Border
            {
                Background = ChatTheme.Surface,
                CornerRadius = new CornerRadius(12, 12, 12, 0),
                Padding = new Thickness(12),
            };
            border.Child = SelectableText(text, ChatTheme.TextPrimary);
            container.Children.Add(border);

            AddFeedbackButtons(container, text, messageIndex);
            _chatHistory.Children.Add(container);
            ScrollToBottom();
        }

        private Button MakeFeedbackButton(string content, string tooltip = null, int leftMargin = 4)
        {
            var btn = new Button
            {
                Content = content,
                FontSize = 14,
                Padding = new Thickness(6, 2, 6, 2),
                Margin = new Thickness(leftMargin, 0, 0, 0),
                Background = Brushes.Transparent,
                BorderBrush = ChatTheme.Border,
                Foreground = ChatTheme.TextMuted,
                Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = tooltip
            };
            btn.MouseEnter += (s, e) =>
            {
                btn.Foreground = ChatTheme.TextPrimary;
                btn.BorderBrush = ChatTheme.TextSecondary;
            };
            btn.MouseLeave += (s, e) =>
            {
                btn.Foreground = ChatTheme.TextMuted;
                btn.BorderBrush = ChatTheme.Border;
            };
            return btn;
        }

        private void AddFeedbackButtons(StackPanel container, string assistMsg, int messageIndex)
        {
            var feedbackPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(4, 4, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left
            };

            var userMsg = _lastUserMessage;
            var toolCall = _lastToolCall;

            var thumbsUp = MakeFeedbackButton("\U0001F44D", tooltip: "Like", leftMargin: 0);
            thumbsUp.Tag = messageIndex;
            thumbsUp.Click += (s, e) => OnThumbsUp(userMsg, assistMsg, (Button)s, feedbackPanel);
            feedbackPanel.Children.Add(thumbsUp);

            var thumbsDown = MakeFeedbackButton("\U0001F44E", tooltip: "Dislike");
            thumbsDown.Tag = messageIndex;
            thumbsDown.Click += (s, e) => OnThumbsDown(userMsg, assistMsg, toolCall, (Button)s, feedbackPanel);
            feedbackPanel.Children.Add(thumbsDown);

            var copyBtn = MakeFeedbackButton("\U0001F4CB", tooltip: "Copy");
            copyBtn.Click += (s, e) =>
            {
                System.Windows.Clipboard.SetText(assistMsg);
                copyBtn.Content = "✅";
                var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
                t.Tick += (ts, te) => { copyBtn.Content = "\U0001F4CB"; t.Stop(); };
                t.Start();
            };
            feedbackPanel.Children.Add(copyBtn);

            // ⟳ Repeat — resend the last user message when server didn't push through
            var capturedUserMsg = userMsg;
            var repeatBtn = MakeFeedbackButton("⟳", tooltip: "Repeat");
            repeatBtn.Click += async (s, e) =>
            {
                if (_isProcessing || string.IsNullOrEmpty(capturedUserMsg)) return;
                _inputTextBox.Text = capturedUserMsg;
                await SendMessage();
            };
            feedbackPanel.Children.Add(repeatBtn);

            // 🔧 Correct — only shown after write ops; arms the correction watcher
            var capturedOp = _correctionTriggerOperation;
            if (capturedOp != null)
            {
                var correctBtn = MakeFeedbackButton("\U0001F527", tooltip: "Fix");
                correctBtn.Click += (s, e) =>
                {
                    _correctionWatchActive = true;
                    _correctionWatchStart = DateTime.Now;
                    _correctionTriggerOperation = capturedOp;
                    correctBtn.Content = "\U0001F440";
                    correctBtn.IsEnabled = false;
                    AddSystemMessage("Watching — make your corrections in Revit, then type 'done' when you're finished.");
                };
                feedbackPanel.Children.Add(correctBtn);
            }

            container.Children.Add(feedbackPanel);
        }

        private void OnThumbsUp(string userMsg, string assistMsg, Button button, StackPanel panel)
        {
            // Change button to indicate it was clicked
            button.Content = "\u2705"; // Checkmark
            button.Foreground = ChatTheme.Green;
            button.IsEnabled = false;

            // Disable the other button
            foreach (var child in panel.Children)
            {
                if (child is Button btn && btn != button)
                {
                    btn.IsEnabled = false;
                    btn.Foreground = ChatTheme.Disabled;
                }
            }

            // Learn from this successful interaction
            // Extract method from last tool call if available
            var method = _lastToolCall ?? "unknown";
            _agent?.ReportSuccess(userMsg, method, null);
        }

        private void OnThumbsDown(string userMsg, string assistMsg, string toolCall, Button button, StackPanel panel)
        {
            // Change button to indicate it was clicked
            button.Content = "\u274C"; // X mark
            button.Foreground = ChatTheme.ErrorText;
            button.IsEnabled = false;

            // Disable the other button
            foreach (var child in panel.Children)
            {
                if (child is Button btn && btn != button)
                {
                    btn.IsEnabled = false;
                    btn.Foreground = ChatTheme.Disabled;
                }
            }

            // Show feedback dialog to capture what went wrong
            ShowFeedbackDialog(userMsg, assistMsg, toolCall);
        }

        private void ShowFeedbackDialog(string userMsg, string assistMsg, string toolCall)
        {
            // Create a simple feedback dialog
            var dialog = new Window
            {
                Title = "What went wrong?",
                Width = 400,
                Height = 300,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = System.Windows.Window.GetWindow(this),
                Background = ChatTheme.SurfaceAlt,
                ResizeMode = ResizeMode.NoResize
            };

            var stack = new StackPanel { Margin = new Thickness(20) };

            stack.Children.Add(new TextBlock
            {
                Text = "Help me learn from this mistake:",
                Foreground = ChatTheme.TextPrimary,
                FontSize = 14,
                Margin = new Thickness(0, 0, 0, 10)
            });

            var issueBox = new System.Windows.Controls.TextBox
            {
                Height = 100,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                Background = ChatTheme.Input,
                Foreground = ChatTheme.TextPrimary,
                BorderBrush = ChatTheme.Border,
                Padding = new Thickness(8)
            };
            issueBox.Text = ""; // Placeholder
            stack.Children.Add(issueBox);

            var buttonPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 15, 0, 0)
            };

            var cancelBtn = new Button
            {
                Content = "Cancel",
                Padding = new Thickness(20, 8, 20, 8),
                Margin = new Thickness(0, 0, 10, 0),
                Background = ChatTheme.Input,
                Foreground = ChatTheme.TextPrimary,
                BorderBrush = ChatTheme.Border
            };
            cancelBtn.Click += (s, e) => dialog.Close();
            buttonPanel.Children.Add(cancelBtn);

            var submitBtn = new Button
            {
                Content = "Submit Feedback",
                Padding = new Thickness(20, 8, 20, 8),
                Background = new SolidColorBrush(Color.FromRgb(0, 100, 180)),
                Foreground = Brushes.White,
                BorderBrush = Brushes.Transparent
            };
            submitBtn.Click += (s, e) =>
            {
                var issue = issueBox.Text;
                if (!string.IsNullOrWhiteSpace(issue))
                {
                    _agent?.ReportCorrection(
                        whatWasAttempted: $"User asked: {userMsg}",
                        whatWentWrong: issue,
                        correctApproach: "User feedback - needs improvement"
                    );
                    _ = SyncCorrectionToBackendAsync(
                        whatISaid:       $"User asked: {userMsg}",
                        whatWasWrong:    issue,
                        correctApproach: "User feedback — needs improvement",
                        category:        "user_reported",
                        project:         _sessionProjectName
                    );
                    AddToolMessage("Thanks for the feedback! I'll learn from this.", true);
                }
                dialog.Close();
            };
            buttonPanel.Children.Add(submitBtn);

            stack.Children.Add(buttonPanel);
            dialog.Content = stack;
            dialog.ShowDialog();
        }

        private void AddToolMessage(string text, bool isResult)
        {
            // Track tool results for session persistence (skip calls to reduce clutter)
            if (isResult && text.Length < 500)  // Only track short results
            {
                TrackMessage("tool", text);
            }

            var border = new Border
            {
                Background = ChatTheme.SurfaceAlt,
                BorderBrush = isResult ? new SolidColorBrush(Color.FromRgb(16, 124, 16)) : ChatTheme.Border,
                BorderThickness = new Thickness(0, 0, 0, 2),
                Padding = new Thickness(10),
                Margin = new Thickness(20, 4, 20, 4)
            };
            border.Child = SelectableText(text,
                ChatTheme.TextSecondary,
                fontSize: 12,
                fontFamily: new FontFamily("Consolas"));
            _chatHistory.Children.Add(border);
            ScrollToBottom();
        }

        private void AddErrorMessage(string text)
        {
            var border = new Border
            {
                Background = ChatTheme.ErrorBg,
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12),
                Margin = new Thickness(8)
            };
            border.Child = SelectableText("Error: " + text,
                ChatTheme.ErrorText);
            _chatHistory.Children.Add(border);
            ScrollToBottom();
        }

        private void AddSystemMessage(string text)
        {
            _chatHistory.Children.Add(new TextBlock
            {
                Text = text,
                Foreground = ChatTheme.TextSecondary,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                FontStyle = FontStyles.Italic,
                Margin = new Thickness(8, 4, 8, 4),
                HorizontalAlignment = HorizontalAlignment.Center
            });
            ScrollToBottom();
        }

        /// <summary>
        /// Render a prompt with inline action buttons. Buttons collapse themselves on click.
        /// </summary>
        private void AddConfirmMessage(string prompt, params (string Label, Func<Task> Action)[] choices)
        {
            var outer = new Border
            {
                Background      = ChatTheme.SurfaceAlt,
                BorderBrush     = ChatTheme.Border,
                BorderThickness = new Thickness(1),
                CornerRadius    = new CornerRadius(8),
                Padding         = new Thickness(14, 10, 14, 10),
                Margin          = new Thickness(16, 6, 16, 6),
            };

            var stack = new StackPanel();
            stack.Children.Add(new TextBlock
            {
                Text                = prompt,
                Foreground          = ChatTheme.TextPrimary,
                TextWrapping        = TextWrapping.Wrap,
                FontSize            = 13,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment       = TextAlignment.Center,
                Margin              = new Thickness(0, 0, 0, 10),
            });

            var buttonRow = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center };

            foreach (var (label, action) in choices)
            {
                var isCancel = label.Equals("Never mind", StringComparison.OrdinalIgnoreCase)
                            || label.Equals("Cancel",     StringComparison.OrdinalIgnoreCase);
                var btn = new Button
                {
                    Content         = label,
                    Margin          = new Thickness(5, 3, 5, 3),
                    Padding         = new Thickness(16, 7, 16, 7),
                    FontSize        = 12,
                    Background      = isCancel
                        ? ChatTheme.Neutral
                        : new SolidColorBrush(Color.FromRgb(0, 100, 175)),
                    Foreground      = Brushes.White,
                    BorderThickness = new Thickness(0),
                };
                var capturedAction = action;
                var capturedRow    = buttonRow;
                btn.Click += async (s, e) =>
                {
                    capturedRow.IsEnabled   = false;
                    capturedRow.Opacity     = 0.4;
                    await capturedAction();
                };
                buttonRow.Children.Add(btn);
            }

            stack.Children.Add(buttonRow);
            outer.Child = stack;
            _chatHistory.Children.Add(outer);
            ScrollToBottom();
        }

        /// <summary>
        /// Show the "save to project vs. firm-wide" scope picker for a note.
        /// </summary>
        private void ShowRememberScopePicker(string note)
        {
            var preview     = note.Length > 80 ? note.Substring(0, 80) + "…" : note;
            var projectName = _sessionProjectName ?? "this project";

            AddConfirmMessage(
                $"Got it. Where should I save \"{preview}\"?",
                ($"Just {projectName}", async () =>
                {
                    await HandleProjectNoteStoreAsync(JObject.FromObject(new
                    {
                        note,
                        project_name = _sessionProjectName ?? "Unknown"
                    }));
                    AddSystemMessage($"Saved to {projectName}.");
                }),
                ("All my projects", async () =>
                {
                    await HandleFirmMemoryStoreAsync(note);
                    AddSystemMessage("Saved firm-wide — applies to all your projects.");
                }),
                ("Never mind", () => Task.CompletedTask)
            );
        }

        /// <summary>
        /// Display an image in the chat (for viewport captures, renders, etc.)
        /// </summary>
        private void AddImageMessage(string imagePath, string caption = null)
        {
            try
            {
                if (!File.Exists(imagePath))
                {
                    AddErrorMessage($"Image not found: {imagePath}");
                    return;
                }

                var container = new StackPanel
                {
                    Margin = new Thickness(8, 8, 50, 8),
                    HorizontalAlignment = HorizontalAlignment.Left
                };

                // Add caption if provided
                if (!string.IsNullOrEmpty(caption))
                {
                    container.Children.Add(new TextBlock
                    {
                        Text = caption,
                        Foreground = ChatTheme.TextSecondary,
                        FontSize = 12,
                        Margin = new Thickness(0, 0, 0, 4)
                    });
                }

                // Load and display image
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.UriSource = new Uri(imagePath, UriKind.Absolute);
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.EndInit();

                var image = new Image
                {
                    Source = bitmap,
                    MaxWidth = 500,
                    MaxHeight = 400,
                    Stretch = Stretch.Uniform,
                    Cursor = System.Windows.Input.Cursors.Hand
                };

                // Click to open full size
                image.MouseLeftButtonUp += (s, e) =>
                {
                    try
                    {
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                        {
                            FileName = imagePath,
                            UseShellExecute = true
                        });
                    }
                    catch { }
                };

                var imageBorder = new Border
                {
                    Background = ChatTheme.Bg,
                    BorderBrush = ChatTheme.Border,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(4),
                    Child = image
                };

                container.Children.Add(imageBorder);

                // Add file path hint
                container.Children.Add(new TextBlock
                {
                    Text = $"📷 {Path.GetFileName(imagePath)} (click to open)",
                    Foreground = ChatTheme.TextMuted,
                    FontSize = 10,
                    Margin = new Thickness(0, 4, 0, 0)
                });

                _chatHistory.Children.Add(container);
                ScrollToBottom();
            }
            catch (Exception ex)
            {
                AddErrorMessage($"Failed to display image: {ex.Message}");
            }
        }

        /// <summary>
        /// Check if a tool result contains an image path and display it
        /// </summary>
        private bool TryDisplayImageFromResult(string toolResult)
        {
            try
            {
                var json = JObject.Parse(toolResult);

                // Check for imagePath or filePath in result
                var imagePath = json["imagePath"]?.ToString()
                    ?? json["filePath"]?.ToString()
                    ?? json["path"]?.ToString()
                    ?? json["result"]?["imagePath"]?.ToString()
                    ?? json["result"]?["filePath"]?.ToString();

                if (!string.IsNullOrEmpty(imagePath) && File.Exists(imagePath))
                {
                    var ext = Path.GetExtension(imagePath).ToLower();
                    if (ext == ".png" || ext == ".jpg" || ext == ".jpeg" || ext == ".bmp" || ext == ".gif")
                    {
                        var caption = json["caption"]?.ToString() ?? json["viewName"]?.ToString();
                        AddImageMessage(imagePath, caption);
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        #endregion

        #region Progress UI

        private void ShowProgress(string title)
        {
            _progressPanel.Visibility = Visibility.Visible;
            _progressTitle.Text = title;
            _progressDetail.Text = "";
            // Every ShowProgress call marks a new step — the quiet-pause clock restarts here
            // so reassurance messages reflect the current pause, not total session time.
            _lastActivityTime = DateTime.Now;
            // Only (re)start the timer if it isn't already running — OnThinking fires on every
            // tool loop and must not reset the start time mid-session.
            bool alreadyRunning = _thinkingTimer != null && _thinkingTimer.IsEnabled;
            if (!alreadyRunning)
            {
                _thinkingStartTime = DateTime.Now;
                if (_thinkingTimer == null)
                {
                    _thinkingTimer = new System.Windows.Threading.DispatcherTimer
                    {
                        Interval = TimeSpan.FromMilliseconds(120)
                    };
                    _thinkingTimer.Tick += (s, e) =>
                    {
                        var elapsed = (int)(DateTime.Now - _thinkingStartTime).TotalSeconds;
                        _timerText.Text = $"{elapsed}s";
                        if (_elapsedText != null) _elapsedText.Text = $"{elapsed} s";
                        _spinnerFrame = (_spinnerFrame + 1) % 8;
                        if (_spinnerText != null)
                        {
                            double angle = Math.Sin(_spinnerFrame * Math.PI / 4.0) * 18.0;
                            double yOff  = -Math.Abs(Math.Sin(_spinnerFrame * Math.PI / 4.0)) * 2.5;
                            var tg = new System.Windows.Media.TransformGroup();
                            tg.Children.Add(new System.Windows.Media.RotateTransform(angle));
                            tg.Children.Add(new System.Windows.Media.TranslateTransform(0, yOff));
                            _spinnerText.RenderTransform = tg;
                        }
                        // Show Revit execution state — strip color + text give two channels of feedback
                        bool executing = RevitMCPBridge.MCPRequestHandler.IsExecuting;
                        if (_statusText != null)
                            _statusText.Text = executing ? "⚡ Revit busy" : "◌ Thinking";
                        if (_statusStrip != null)
                            _statusStrip.Background = executing
                                ? new SolidColorBrush(Color.FromRgb(229, 57, 53))   // red — Revit API held
                                : new SolidColorBrush(Color.FromRgb(255, 152, 0));  // amber — Claude thinking
                        // Revit executing counts as activity — a quiet pause only starts once it ends.
                        if (executing) _lastActivityTime = DateTime.Now;
                        // Long quiet waits are usually Claude's (invisible) thinking phase on a
                        // heavy session, not a hang — say so, or users kill healthy sessions.
                        // Thresholds key off the CURRENT pause (_lastActivityTime), not session
                        // start, so the message never appears right after a quick step.
                        // Only touch the detail line when it's empty or ours (tool progress owns it otherwise).
                        if (!executing && _progressDetail != null)
                        {
                            var quiet = (int)(DateTime.Now - _lastActivityTime).TotalSeconds;
                            var d = _progressDetail.Text ?? "";
                            bool ours = d.Length == 0 || d.StartsWith("Claude is thinking") || d.StartsWith("Still going");
                            if (ours)
                            {
                                if (quiet >= 300)
                                    _progressDetail.Text = "Still going — if nothing has happened by ~8 minutes, press Stop and resend.";
                                else if (quiet >= 45)
                                    _progressDetail.Text = "Claude is thinking through a complex step — multi-minute quiet pauses are normal on large sessions.";
                                else if (d.Length > 0)
                                    _progressDetail.Text = ""; // pause ended — clear a stale reassurance line
                            }
                        }
                    };
                }
                _timerText.Text = "0s";
                if (_elapsedText != null) _elapsedText.Text = "0 s";
                _thinkingTimer.Start();
            }
        }

        private void UpdateProgress(string detail)
        {
            _progressDetail.Text = detail;
            _lastActivityTime = DateTime.Now; // tool progress = activity
        }

        private void HideProgress()
        {
            _progressPanel.Visibility = Visibility.Collapsed;
            _thinkingTimer?.Stop();
            if (_timerText != null) _timerText.Text = "";
            var elapsed = (int)(DateTime.Now - _thinkingStartTime).TotalSeconds;
            if (_elapsedText != null) _elapsedText.Text = $"{elapsed} s";
            if (_statusText != null) _statusText.Text = "Ready";
            if (_statusStrip != null) _statusStrip.Background = Brushes.Transparent;
        }

        private void SetProcessing(bool isProcessing)
        {
            _isProcessing = isProcessing;
            _sendButton.IsEnabled = !isProcessing && !_subscriptionBlocked && !_isOffline;
            _stopButton.Visibility = isProcessing ? Visibility.Visible : Visibility.Collapsed;
            if (!_subscriptionBlocked)
                _statusText.Text = isProcessing ? "Processing..." : $"Connected ({GetModelDisplayName(_selectedModel)})";
        }

        private void ScrollToBottom()
        {
            _chatScrollViewer.ScrollToEnd();
        }

        #endregion
    }
}
