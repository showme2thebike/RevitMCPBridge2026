using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.IO;
using System.Reflection;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using Autodesk.Revit.Attributes;
using Serilog;
using RevitMCPBridge.Commands;

namespace RevitMCPBridge
{
    public class RevitMCPBridgeApp : IExternalApplication
    {
        private static MCPServer _mcpServer;
        private static UIApplication _uiApplication;
#if BM_CONNECT
        private static string _tabName = RevitMCPBridge2026.Connect.ConnectRibbon.TabName;
#else
        private static string _tabName = "BIM Monkey";
#endif
        private static MCPRequestHandler _requestHandler;
        private static ExternalEvent _externalEvent;
        private static BackgroundJobHandler _backgroundJobHandler;
        private static ExternalEvent _backgroundJobEvent;

        // Dialog handling - disabled by default to allow normal user interaction
        private static bool _autoHandleDialogs = false;
        private static int _defaultDialogResult = 1; // 1 = OK/Yes, 2 = No, 0 = Cancel
        private static List<DialogRecord> _dialogHistory = new List<DialogRecord>();
        private static object _dialogLock = new object();

        // Dialog history record
        public class DialogRecord
        {
            public DateTime Timestamp { get; set; }
            public string DialogId { get; set; }
            public string Message { get; set; }
            public string[] Buttons { get; set; }
            public int ResultClicked { get; set; }
            public string ResultName { get; set; }
        }

        // Public accessors for dialog settings
        public static bool AutoHandleDialogs
        {
            get => _autoHandleDialogs;
            set => _autoHandleDialogs = value;
        }

        public static int DefaultDialogResult
        {
            get => _defaultDialogResult;
            set => _defaultDialogResult = value;
        }

        public static List<DialogRecord> GetDialogHistory()
        {
            lock (_dialogLock)
            {
                return new List<DialogRecord>(_dialogHistory);
            }
        }

        public static void ClearDialogHistory()
        {
            lock (_dialogLock)
            {
                _dialogHistory.Clear();
            }
        }
        
        public Result OnStartup(UIControlledApplication application)
        {
            var startupSw = System.Diagnostics.Stopwatch.StartNew();
            long revitUptimeMs = 0;
            try { revitUptimeMs = (long)(DateTime.Now - System.Diagnostics.Process.GetCurrentProcess().StartTime).TotalMilliseconds; } catch { }
            try
            {
#if !BM_CONNECT
                // Register Banana Chat as a dockable pane — must happen before ribbon/tab creation
                try
                {
                    var paneProvider = new RevitMCPBridge2026.AgentFramework.BananaChatDockablePane();
                    application.RegisterDockablePane(
                        RevitMCPBridge2026.AgentFramework.BananaChatDockablePane.PaneId,
                        "BIM Monkey",
                        paneProvider);
                    Log.Information("Banana Chat dockable pane registered");
                }
                catch (Exception dpEx)
                {
                    Log.Warning(dpEx, "Failed to register Banana Chat dockable pane (non-fatal)");
                }
#endif

                // Follow Revit's Light/Dark UI theme in Banana Chat (Revit 2024+ API)
                try
                {
                    RevitMCPBridge2026.AgentFramework.ChatTheme.SyncWithRevit();
                    application.ThemeChanged += (sender, args) =>
                    {
                        // Fires for UI-theme and canvas-theme changes alike; re-reading the UI theme is cheap.
                        try { RevitMCPBridge2026.AgentFramework.ChatTheme.SyncWithRevit(); }
                        catch (Exception tex) { Log.Debug(tex, "ThemeChanged handler failed"); }
                    };
                    Log.Information("Banana Chat theme sync enabled (current: {Theme})",
                        RevitMCPBridge2026.AgentFramework.ChatTheme.IsDark ? "Dark" : "Light");
                }
                catch (Exception themeEx)
                {
                    Log.Warning(themeEx, "Theme sync unavailable — Banana Chat stays dark (non-fatal)");
                }

                // 2026-11-17: launch the staged installer as soon as Revit says it is closing, before the observer
                // flushes and the pipe stop in OnShutdown; if Revit dies between here and OnShutdown the install still
                // happens (the installer waits for Revit.exe to exit). Idempotent: OnShutdown then reports "launched".
                try
                {
                    application.ApplicationClosing += (sender, args) =>
                    {
                        try
                        {
                            var r = RevitMCPBridge.Update.UpdateService.Instance.TryLaunchPendingOnShutdown();
                            Log.Information("[Update] ApplicationClosing hook: {Result}", r);
                        }
                        catch (Exception ex) { Log.Warning(ex, "[Update] ApplicationClosing hook failed (non-fatal)"); }
                    };
                }
                catch (Exception acEx) { Log.Warning(acEx, "ApplicationClosing hook unavailable (non-fatal)"); }
                // Store UI application reference and initialize ChangeTracker
                application.ControlledApplication.ApplicationInitialized += (sender, args) =>
                {
                    _uiApplication = new UIApplication(sender as Autodesk.Revit.ApplicationServices.Application);

                    // Wire UIApplication into the dockable pane panel now that Revit is fully initialized
                    try
                    {
#if !BM_CONNECT
                        RevitMCPBridge2026.AgentFramework.BananaChatDockablePane.Instance?.InitializeUiApp(_uiApplication);
#endif
                    }
                    catch (Exception ex)
                    {
                        Log.Warning(ex, "Could not wire UIApplication into Banana Chat pane (non-fatal)");
                    }

                    // Initialize the ChangeTracker for real-time change detection
                    try
                    {
                        ChangeTracker.Instance.Initialize(_uiApplication);
                        Log.Information("ChangeTracker initialized for real-time change detection");
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex, "Failed to initialize ChangeTracker");
                    }

#if !BM_CONNECT
                    // Initialize passive workflow observer (view navigation + model changes)
                    // Not in Connect: the notes it writes to Documents are only ever uploaded by the full plugin's
                    // generation runs. Connect has no such run, so it would leave files nobody reads on the user's disk.
                    try
                    {
                        WorkflowObserver.Instance.Initialize(_uiApplication);
                        Log.Information("WorkflowObserver initialized");
                    }
                    catch (Exception ex)
                    {
                        Log.Warning(ex, "WorkflowObserver failed to initialize (non-fatal)");
                    }
#endif

                    // Fix: auto-restart pipe server when a new document is opened.
                    // Revit's named pipe context becomes stale after switching files —
                    // a fresh Stop+Start clears any dead connections and re-initialises
                    // the server against the newly active document.
                    _uiApplication.Application.DocumentOpened += (s, e) =>
                    {
#if BM_CONNECT
                        // Connect has no chat panel, so the model snapshot (what Agent Access and model history read)
                        // is pushed here, on Revit's thread, when a project opens.
                        try { RevitMCPBridge2026.Connect.ModelSnapshot.PushFromRevitThread(_uiApplication, RevitMCPBridge.AgentFramework.SessionTokenManager.ReadBimMonkeyApiKey()); }
                        catch (Exception snapEx) { Log.Warning(snapEx, "[Connect] snapshot push failed (non-fatal)"); }
#endif
                        try
                        {
                            if (_mcpServer != null)
                            {
                                _mcpServer.Stop();
                                _mcpServer.Start();
                                Log.Information($"MCP Server restarted after document open: {e.Document.Title}");
                            }
                        }
                        catch (Exception restartEx)
                        {
                            Log.Error(restartEx, "Failed to restart MCP Server after document open");
                        }
                    };

                    // Stop the server before a document closes so no in-flight MCP call
                    // can dereference a null or disposed ActiveUIDocument.
                    _uiApplication.Application.DocumentClosing += (s, e) =>
                    {
                        try
                        {
                            _mcpServer?.Stop();
                            Log.Information($"MCP Server stopped — document closing: {e.Document.Title}");
                        }
                        catch (Exception ex)
                        {
                            Log.Error(ex, "Failed to stop MCP Server on DocumentClosing");
                        }
                    };

                    // Restart once the document is gone — but only if Revit still has
                    // other documents open (ActiveUIDocument would be null otherwise).
                    _uiApplication.Application.DocumentClosed += (s, e) =>
                    {
                        try
                        {
                            if (_uiApplication.Application.Documents.Size > 0)
                            {
                                _mcpServer?.Start();
                                Log.Information("MCP Server restarted — other documents still open");
                            }
                            else
                            {
                                Log.Information("MCP Server remains stopped — no documents open");
                            }
                        }
                        catch (Exception ex)
                        {
                            Log.Error(ex, "Failed to restart MCP Server on DocumentClosed");
                        }
                    };
                };
                
                // Initialize logger — log under the assembly's own Revit-year folder
                // (RevitMCPBridge2027.dll → Addins\2027\Logs), not a hardcoded year.
                var revitYear = System.Text.RegularExpressions.Regex.Match(
                    typeof(RevitMCPBridgeApp).Assembly.GetName().Name ?? "", @"\d{4}$").Value;
                if (string.IsNullOrEmpty(revitYear)) revitYear = "2026";
                var logPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "Autodesk", "Revit", "Addins", revitYear, "Logs",
                    $"mcp_{DateTime.Now:yyyyMMdd}.log");
                
                Directory.CreateDirectory(Path.GetDirectoryName(logPath));
                
                Log.Logger = new LoggerConfiguration()
                    .MinimumLevel.Debug()
                    .WriteTo.File(logPath, 
                        rollingInterval: RollingInterval.Day,
                        outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {Message:lj}{NewLine}{Exception}")
                    .CreateLogger();
                
                Log.Information("Starting MCP Bridge for Revit 2026");

                // Initialize MCP request handler and external event
                _requestHandler = new MCPRequestHandler();
                _externalEvent = ExternalEvent.Create(_requestHandler);
                _requestHandler.DrainQueue = () => _externalEvent.Raise();
                Log.Information("MCP Request Handler and ExternalEvent initialized");

                // Initialize background job handler for async executePlan
                _backgroundJobHandler = new BackgroundJobHandler();
                _backgroundJobEvent = ExternalEvent.Create(_backgroundJobHandler);
                Log.Information("Background Job Handler and ExternalEvent initialized");

                // Subscribe to dialog events for automatic handling
                application.DialogBoxShowing += OnDialogBoxShowing;
                Log.Information("Dialog handler subscribed");

                // Create ribbon tab - MCP Bridge gets its own tab!
                try
                {
                    application.CreateRibbonTab(_tabName);
                    Log.Information($"Created ribbon tab: {_tabName}");
                }
                catch (Exception ex)
                {
                    Log.Warning($"Ribbon tab already exists: {ex.Message}");
                }
                
                // Create panels
                CreateServerPanel(application);

                // Reposition tab before Add-Ins (after Manage)
                try
                {
                    var ribbon = Autodesk.Windows.ComponentManager.Ribbon;
                    Autodesk.Windows.RibbonTab bimTab = null;
                    foreach (var tab in ribbon.Tabs)
                        if (tab.Title == _tabName) { bimTab = tab; break; }

                    if (bimTab != null)
                    {
#if BM_CONNECT
                        bimTab.KeyTip = "BC";   // Alt → BC → BIM Monkey Connect (BM stays with the full plugin)
#else
                        bimTab.KeyTip = "BM";   // Alt → BM → activates BIM Monkey tab
#endif
                        ribbon.Tabs.Remove(bimTab);
                        int addInsIdx = -1;
                        for (int i = 0; i < ribbon.Tabs.Count; i++)
                            if (ribbon.Tabs[i].Title == "Add-Ins") { addInsIdx = i; break; }
                        if (addInsIdx >= 0)
                            ribbon.Tabs.Insert(addInsIdx, bimTab);
                    }
                }
                catch (Exception ex)
                {
                    Log.Warning($"Could not reposition ribbon tab: {ex.Message}");
                }

                // Set KeyTips on ribbon buttons via WPF layer — must run AFTER tab reposition,
                // because Remove+Insert above resets the WPF button objects.
                try { ApplyButtonKeyTips(); }
                catch (Exception ex) { Log.Warning($"Could not set button KeyTips: {ex.Message}"); }

                // Start session token manager — gates all MCP calls behind subscription check
                try
                {
                    var bmKey = RevitMCPBridge.AgentFramework.SessionTokenManager.ReadBimMonkeyApiKey();
                    RevitMCPBridge.AgentFramework.SessionTokenManager.Start(bmKey);
                    Log.Information("SessionTokenManager started");
                }
                catch (Exception tokenEx)
                {
                    Log.Warning(tokenEx, "SessionTokenManager failed to start (non-fatal)");
                }

                // --- auto-update (docs/plugin-auto-update.md §3.4): reconcile a staged install, then check off-thread ---
                try
                {
                    RevitMCPBridge.Update.UpdateService.Instance.ReconcileOnStartup();
                    _ = System.Threading.Tasks.Task.Run(() => RevitMCPBridge.Update.UpdateService.Instance.CheckAsync("startup"));
                    RevitMCPBridge.Update.UpdateService.Instance.StartPeriodicChecks();
                }
                catch (Exception updEx)
                {
                    Log.Warning(updEx, "[Update] startup wiring failed (non-fatal)");
                }
                // --- end auto-update ---

                // Auto-start server on Revit startup (respects Settings → Auto-start toggle, default: on)
                // Connect never auto-starts: it shares the pipe name with the full plugin so the desktop connector works
                // unchanged, and the two must not both listen. The user presses Connect Assistant.
                try
                {
                    var settings = MCPSettings.Load();
#if BM_CONNECT
                    settings.AutoStartServer = false;
#endif
                    if (settings.AutoStartServer)
                    {
                        var server = new MCPServer();
                        SetServer(server);
                        server.Start();
                        Log.Information("MCP Server auto-started on Revit startup");
                    }
                }
                catch (Exception autoEx)
                {
                    Log.Warning(autoEx, "MCP Server auto-start failed (non-fatal — use Start Server button)");
                }

                RevitMCPBridge2026.AgentFramework.TelemetryService.AddinStartupMs = startupSw.ElapsedMilliseconds;
                RevitMCPBridge2026.AgentFramework.TelemetryService.RevitUptimeAtAddinMs = revitUptimeMs;
                Log.Information("[Startup] add-in OnStartup {Ms} ms; Revit up {Up} ms when it reached us", startupSw.ElapsedMilliseconds, revitUptimeMs);
                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Failed to initialize MCP Bridge");
                Autodesk.Revit.UI.TaskDialog.Show("MCP Bridge Error", $"Failed to initialize: {ex.Message}");
                return Result.Failed;
            }
        }
        
        private void CreateServerPanel(UIControlledApplication application)
        {
#if BM_CONNECT
            RevitMCPBridge2026.Connect.ConnectRibbon.Create(application, CreateButtonIcon);
            if (application != null) return;
#endif
            var asm = Assembly.GetExecutingAssembly().Location;

            // ── AI Enablement ─────────────────────────────────────────────
            var aiPanel = application.CreateRibbonPanel(_tabName, "AI Enablement");

            var platformButtonData = new PushButtonData("BimMonkeyPlatform", "Web\nApp", asm,
                "RevitMCPBridge.Commands.OpenPlatformCommand")
                { ToolTip = "Open BIM Monkey dashboard" };
            var platformButton = aiPanel.AddItem(platformButtonData) as PushButton;
            platformButton.LargeImage = CreateButtonIcon("monkey", 32);
            platformButton.Image      = CreateButtonIcon("monkey", 16);

            var bananaButtonData = new PushButtonData("AIAssistant", "Banana\nChat", asm,
                "RevitMCPBridge2026.AgentFramework.LaunchAgentCommand")
            {
                ToolTip = "Chat with Banana Chat about your model — ask questions, trigger generation, or let it operate Revit directly.",
                LongDescription = "Opens the Banana Chat panel. It can read your model, create sheets, place views, run generation, and query your detail library."
            };
            var bananaButton = aiPanel.AddItem(bananaButtonData) as PushButton;
            bananaButton.LargeImage = CreateButtonIcon("banana", 32);
            bananaButton.Image      = CreateButtonIcon("banana", 16);

            // Skills — right after Banana Chat in AI Enablement
            try
            {
                string bmpDir  = System.IO.Path.GetDirectoryName(asm);
                string bmpPath = System.IO.Path.Combine(bmpDir, "BimMonkeyPlugin.dll");
                if (System.IO.File.Exists(bmpPath))
                {
                    var skillsButtonData = new PushButtonData("SkillsButton", "Skills", bmpPath,
                        "BimMonkeyPlugin.Commands.SkillsCommand")
                    {
                        ToolTip = "Create and manage reusable Banana Chat workflow skills",
                        LongDescription =
                            "Skills are saved workflow procedures you invoke with /skill-name in Banana Chat.\n\n" +
                            "• Write instructions in plain English\n" +
                            "• Activate a skill to share it with your whole firm\n" +
                            "• Invoke with /skill-name in any Banana Chat session\n\n" +
                            "After saving or activating a skill, restart the BIM Monkey server\n" +
                            "(Server Control panel → Stop → Start) to sync changes to Banana Chat.",
                    };
                    var skillsButton = aiPanel.AddItem(skillsButtonData) as PushButton;
                    skillsButton.LargeImage = CreateButtonIcon("skills", 32);
                    skillsButton.Image      = CreateButtonIcon("skills", 16);
                }
            }
            catch { /* BimMonkeyPlugin not present — skip Skills button */ }

            // ── Saved Scripts ─────────────────────────────────────────────
            var scriptsPanel = application.CreateRibbonPanel(_tabName, "Automation");
            var runScriptButtonData = new PushButtonData("RunSavedScript", "Scripts", asm,
                "RevitMCPBridge.Commands.RunSavedScriptCommand")
            {
                ToolTip = "Run a saved script — zero tokens, instant execution",
                LongDescription = "Pick a C# script from your firm's automation library and run it directly in Revit.\n\n" +
                    "Scripts are generated by Banana Chat and saved to your library. " +
                    "Running them here uses the Roslyn compiler locally — no Claude call, no token cost.",
            };
            var runScriptButton = scriptsPanel.AddItem(runScriptButtonData) as PushButton;
            runScriptButton.LargeImage = CreateButtonIcon("scripts", 32);
            runScriptButton.Image      = CreateButtonIcon("scripts", 16);

            // Magic Wand — client document → phased build brief → Banana Chat
            var magicWandButtonData = new PushButtonData("MagicWand", "Magic\nWand", asm,
                "RevitMCPBridge.Commands.MagicWandCommand")
            {
                ToolTip = "Turn a sketch, PDF or notes into a step-by-step build brief that Banana Chat runs one part at a time",
                LongDescription = "Pick a client document (PDF, image, Markdown or text). BIM Monkey writes a phased build brief "
                    + "from it, saves the parts next to your project, and loads Part 1 into Banana Chat ready to run.\n\n"
                    + "Banana Chat shows which part you are on and the running cost, and offers the next part when one finishes.",
            };
            var magicWandButton = scriptsPanel.AddItem(magicWandButtonData) as PushButton;
            magicWandButton.LargeImage = CreateButtonIcon("wand", 32);
            magicWandButton.Image      = CreateButtonIcon("wand", 16);

            // Project Template — a ready-made, phased request that turns a copy of a finished project into the office template
            var projectTemplateButtonData = new PushButtonData("ProjectTemplate", "Project\nTemplate", asm,
                "RevitMCPBridge.Commands.ProjectTemplateCommand")
            {
                ToolTip = "Turn a copy of your best finished project into your office template, or improve the template you already have",
                LongDescription = "Puts a ready-made request into Banana Chat. It takes inventory, sorts what to keep, cleans out the "
                    + "project and saves a template, one phase at a time. Nothing runs until you press Send, and it shows you a list "
                    + "before it removes anything.\n\nRun it again after you upload more drawings to get the next 3 improvements.",
            };
            var projectTemplateButton = scriptsPanel.AddItem(projectTemplateButtonData) as PushButton;
            projectTemplateButton.LargeImage = CreateButtonIcon("template", 32);
            projectTemplateButton.Image      = CreateButtonIcon("template", 16);

            // ── Server Control ────────────────────────────────────────────
            var serverPanel = application.CreateRibbonPanel(_tabName, "Server Control");

            var startButtonData = new PushButtonData("StartMCPServer", "Start\nServer", asm,
                "RevitMCPBridge.Commands.StartServerCommand")
                { ToolTip = "Start the Banana Chat MCP server — required before Banana Chat can read or modify your model",
                  AvailabilityClassName = "RevitMCPBridge.Commands.ServerStoppedAvailability" };
            var startButton = serverPanel.AddItem(startButtonData) as PushButton;
            startButton.LargeImage = CreateButtonIcon("start", 32);
            startButton.Image      = CreateButtonIcon("start", 16);

            var stopButtonData = new PushButtonData("StopMCPServer", "Stop\nServer", asm,
                "RevitMCPBridge.Commands.StopServerCommand")
                { ToolTip = "Stop the Banana Chat MCP server — use to reset a stale connection",
                  AvailabilityClassName = "RevitMCPBridge.Commands.ServerRunningAvailability" };
            var stopButton = serverPanel.AddItem(stopButtonData) as PushButton;
            stopButton.LargeImage = CreateButtonIcon("stop", 32);
            stopButton.Image      = CreateButtonIcon("stop", 16);

            var statusButtonData = new PushButtonData("MCPServerStatus", "Server\nStatus", asm,
                "RevitMCPBridge.Commands.ServerStatusCommand")
                { ToolTip = "Check whether the Banana Chat MCP server is running and accepting connections" };
            var statusButton = serverPanel.AddItem(statusButtonData) as PushButton;
            statusButton.LargeImage = CreateButtonIcon("status", 32);
            statusButton.Image      = CreateButtonIcon("status", 16);


            // ── Documentation Control ──────────────────────────────────────
            var easyPanel = application.CreateRibbonPanel(_tabName, "Documentation");

            var modelCheckButtonData = new PushButtonData("ModelCheck", "Check\nModel", asm,
                "RevitMCPBridge.Commands.ModelCheckCommand")
                { ToolTip = "Check your model's readiness before generating — shows health score, issues, and estimated sheet count" };
            var modelCheckButton = easyPanel.AddItem(modelCheckButtonData) as PushButton;
            modelCheckButton.LargeImage = CreateButtonIcon("modelcheck", 32);
            modelCheckButton.Image      = CreateButtonIcon("modelcheck", 16);

            var standardsButtonData = new PushButtonData("Standards", "Standards", asm,
                "RevitMCPBridge.Commands.StandardsCommand")
                { ToolTip = "View your BIM Monkey training library statistics" };
            var standardsButton = easyPanel.AddItem(standardsButtonData) as PushButton;
            standardsButton.LargeImage = CreateButtonIcon("standards", 32);
            standardsButton.Image      = CreateButtonIcon("standards", 16);

            var overlapButtonData = new PushButtonData("AnnotationCleanup", "Fix\nOverlaps", asm,
                "RevitMCPBridge.Commands.AnnotationCleanupCommand")
                {
                    ToolTip = "Detect and auto-fix overlapping text notes and tags in the active view",
                    LongDescription =
                        "Scans all text notes and tags visible in the current view for overlaps.\n\n" +
                        "• Auto-nudges every overlapping pair in one transaction\n" +
                        "• Ctrl+Z undoes all moves at once\n" +
                        "• Shows a report of what moved and what could not be fixed\n\n" +
                        "Open a floor plan, section, or elevation view before clicking."
                };
            var overlapButton = easyPanel.AddItem(overlapButtonData) as PushButton;
            overlapButton.LargeImage = CreateButtonIcon("overlapfix", 32);
            overlapButton.Image      = CreateButtonIcon("overlapfix", 16);

            // ── Site Data ─────────────────────────────────────────────────
            // AddSlideOut() puts ▼ on the "Site Data" panel title (like Revit's "Manage Models ▼").
            // Vicinity Map is always visible; lookup tools expand from the panel title.
            var siteDataPanel = application.CreateRibbonPanel(_tabName, "Site Data");

            var vicinityMapButtonData = new PushButtonData("VicinityMap", "Vicinity\nMap", asm,
                "RevitMCPBridge2026.AgentFramework.LaunchVicinityMapCommand")
                { ToolTip = "Generate a vicinity map from live OpenStreetMap data — creates editable street lines and labels in a drafting view, ready to place on your VM sheet",
                  LargeImage = CreateButtonIcon("vicinitymap", 32), Image = CreateButtonIcon("vicinitymap", 16) };
            siteDataPanel.AddItem(vicinityMapButtonData);

#if BETA
            var digitizeButtonData = new PushButtonData("Digitize", "Digitize\nFootprint", asm,
                "RevitMCPBridge.Commands.DigitizeCommand")
                { ToolTip = "Look up a building footprint from OpenStreetMap and place exterior walls in Revit — enter an address, get the polygon, walls are created automatically",
                  LargeImage = CreateButtonIcon("digitize", 32), Image = CreateButtonIcon("digitize", 16) };
            siteDataPanel.AddItem(digitizeButtonData);
#endif

            siteDataPanel.AddSlideOut();  // ▼ on "Site Data" panel title; everything below is hidden until clicked

            // AddStackedItems = compact bar format: small icon left, text right, stacked vertically in the popup
            var zoningButtonData = new PushButtonData("Zoning", "Zoning", asm,
                "RevitMCPBridge.Commands.ZoningCommand")
                { ToolTip = "Look up parcel data for a project address — lot area, zoning, setbacks, FAR, and permit history from county assessor APIs",
                  LargeImage = CreateButtonIcon("zoning", 16), Image = CreateButtonIcon("zoning", 16) };
            var parcelButtonData = new PushButtonData("Parcel", "Parcel Data", asm,
                "RevitMCPBridge.Commands.ParcelCommand")
                { ToolTip = "Look up parcel ID and lot area for a project address via Regrid",
                  LargeImage = CreateButtonIcon("parcel", 16), Image = CreateButtonIcon("parcel", 16) };
            var permitsButtonData = new PushButtonData("Permits", "Permit History", asm,
                "RevitMCPBridge.Commands.PermitsCommand")
                { ToolTip = "Pull recent building permit history for a project address — 13 cities supported",
                  LargeImage = CreateButtonIcon("permits", 16), Image = CreateButtonIcon("permits", 16) };
            var siteClimateButtonData = new PushButtonData("SiteClimate", "Site Climate", asm,
                "RevitMCPBridge.Commands.SiteClimateCommand")
                { ToolTip = "Pull ASHRAE climate zone and design conditions for any project address",
                  LargeImage = CreateButtonIcon("siteclimate", 16), Image = CreateButtonIcon("siteclimate", 16) };
            siteDataPanel.AddStackedItems(zoningButtonData, parcelButtonData);
            siteDataPanel.AddStackedItems(permitsButtonData, siteClimateButtonData);

            // ── Compliance ───────────────────────────────────────────────
            // AddSlideOut() puts ▼ on the "Compliance" panel title.
            // Code Check is always visible; Occupancy & Egress expands from the panel title.
            var compliancePanel = application.CreateRibbonPanel(_tabName, "Compliance");

            var codeCheckButtonData = new PushButtonData("CodeCheck", "Code\nCheck", asm,
                "RevitMCPBridge2026.AgentFramework.LaunchComplianceCommand")
                { ToolTip = "Run an IBC code compliance check — opens Banana Chat pre-loaded with a compliance prompt covering egress, occupancy loads, fire ratings, and more",
                  LargeImage = CreateButtonIcon("compliance", 32), Image = CreateButtonIcon("compliance", 16) };
            compliancePanel.AddItem(codeCheckButtonData);

            compliancePanel.AddSlideOut();  // ▼ on "Compliance" panel title

            var occupancyButtonData = new PushButtonData("Occupancy", "Occupancy & Egress", asm,
                "RevitMCPBridge.Commands.OccupancyCommand")
                { ToolTip = "Open Banana Chat pre-loaded with an IBC occupancy load and egress analysis — calculates occupant loads, required exits, and egress widths per IBC 2021",
                  LargeImage = CreateButtonIcon("occupancy", 16), Image = CreateButtonIcon("occupancy", 16) };
            compliancePanel.AddItem(occupancyButtonData);

            // ── Additions ─────────────────────────────────────────────────
            // AddSlideOut() puts ▼ on the "Additions" panel title.
            // FAQ is always visible; EPDs expand from the panel title.
            var additionsPanel = application.CreateRibbonPanel(_tabName, "Additions");

            var faqButtonData = new PushButtonData("FAQ", "FAQ", asm,
                "RevitMCPBridge.Commands.BimMonkeyFaqCommand")
                { ToolTip = "Frequently asked questions and troubleshooting tips",
                  LargeImage = CreateButtonIcon("faq", 32), Image = CreateButtonIcon("faq", 16) };
            additionsPanel.AddItem(faqButtonData);

            additionsPanel.AddSlideOut();  // ▼ on "Additions" panel title

            var epdButtonData = new PushButtonData("EC3", "EPDs", asm,
                "RevitMCPBridge.Commands.EC3Command")
                { ToolTip = "Search EC3 (Building Transparency) for Environmental Product Declarations — compare embodied carbon (GWP) across products, sorted lowest first",
                  LargeImage = CreateButtonIcon("ec3", 16), Image = CreateButtonIcon("ec3", 16) };
            additionsPanel.AddItem(epdButtonData);

        }

        /// <summary>
        /// Sets KeyTip on each BIM Monkey ribbon button via the WPF layer.
        /// Revit's PushButton wrapper does not expose KeyTip — must access Autodesk.Windows.RibbonButton directly.
        /// </summary>
        private static void ApplyButtonKeyTips()
        {
            // Map button name suffix → KeyTip letter (must match PushButtonData first parameter)
            var keyTips = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "AIAssistant",       "B" },  // Banana Chat — Alt→BM→B
                { "SkillsButton",      "S" },  // Skills      — Alt→BM→S
                { "RunSavedScript",    "L" },  // Scripts     — Alt→BM→L
                { "BimMonkeyPlatform", "W" },
                { "StartMCPServer",    "1" },
                { "StopMCPServer",     "2" },
                { "MCPServerStatus",   "3" },
                { "ModelCheck",        "M" },
                { "ProjectTemplate",   "N" },  // Project Template — Alt→BM→N (new letter; existing keys never move)
                { "Standards",         "A" },
                { "VicinityMap",       "V" },
                { "Digitize",          "D" },
                { "Zoning",            "Z" },
                { "Parcel",            "P" },
                { "Permits",           "T" },
                { "SiteClimate",       "K" },  // moved off S (Skills owns S)
                { "AnnotationCleanup", "X" },
                { "CodeCheck",         "C" },  // Code Check  — Alt→BM→C
                { "Occupancy",         "O" },
                { "EC3",               "G" },
                { "ProductData",       "R" },
                { "FAQ",               "F" },
                { "MCPSettings",       "E" },
                { "MCPHelp",           "H" },
            };

            var ribbon = Autodesk.Windows.ComponentManager.Ribbon;
            foreach (var tab in ribbon.Tabs)
            {
                if (tab.Title != "BIM Monkey") continue;
                foreach (var panel in tab.Panels)
                    ApplyKeyTipsToItems(panel.Source.Items, keyTips);
                break;
            }
        }

        private static void ApplyKeyTipsToItems(
            System.Collections.ObjectModel.ObservableCollection<Autodesk.Windows.RibbonItem> items,
            Dictionary<string, string> keyTips)
        {
            foreach (var item in items)
            {
                if (item is Autodesk.Windows.RibbonButton btn && btn.Id != null)
                {
                    var lastPart = btn.Id.Split('%').LastOrDefault() ?? "";
                    if (keyTips.TryGetValue(lastPart, out var tip))
                        btn.KeyTip = tip;
                }
                // Recurse into row panels, split buttons, and other containers
                else if (item is Autodesk.Windows.RibbonRowPanel rowPanel)
                {
                    ApplyKeyTipsToItems(rowPanel.Items, keyTips);
                }
                else if (item is Autodesk.Windows.RibbonSplitButton splitBtn)
                {
                    foreach (var child in splitBtn.Items)
                        if (child is Autodesk.Windows.RibbonButton childBtn && childBtn.Id != null)
                        {
                            var lastPart = childBtn.Id.Split('%').LastOrDefault() ?? "";
                            if (keyTips.TryGetValue(lastPart, out var tip))
                                childBtn.KeyTip = tip;
                        }
                }
            }
        }

        private void CreateToolsPanel(UIControlledApplication application)
        {
            var panel = application.CreateRibbonPanel(_tabName, "MCP Tools");
            
            // Query Revit button
            var queryButtonData = new PushButtonData(
                "QueryRevit",
                "Query\nRevit",
                Assembly.GetExecutingAssembly().Location,
                "RevitMCPBridge.Commands.QueryRevitCommand")
            {
                ToolTip = "Query Revit model data",
                LongDescription = "Execute queries against the current Revit model through MCP"
            };
            
            var queryButton = panel.AddItem(queryButtonData) as PushButton;
            queryButton.LargeImage = CreateButtonIcon("query", 32);
            queryButton.Image = CreateButtonIcon("query", 16);
            
            // Execute Command button
            var executeButtonData = new PushButtonData(
                "ExecuteMCPCommand",
                "Execute\nCommand",
                Assembly.GetExecutingAssembly().Location,
                "RevitMCPBridge.Commands.ExecuteCommandCommand")
            {
                ToolTip = "Execute MCP command",
                LongDescription = "Execute a command in Revit through the MCP Bridge"
            };
            
            var executeButton = panel.AddItem(executeButtonData) as PushButton;
            executeButton.LargeImage = CreateButtonIcon("execute", 32);
            executeButton.Image = CreateButtonIcon("execute", 16);
            
            // View Logs button
            var logsButtonData = new PushButtonData(
                "ViewMCPLogs",
                "View\nLogs",
                Assembly.GetExecutingAssembly().Location,
                "RevitMCPBridge.Commands.ViewLogsCommand")
            {
                ToolTip = "View MCP Bridge logs",
                LongDescription = "Opens the log viewer to see MCP Bridge activity and debug information"
            };
            
            var logsButton = panel.AddItem(logsButtonData) as PushButton;
            logsButton.LargeImage = CreateButtonIcon("logs", 32);
            logsButton.Image = CreateButtonIcon("logs", 16);

            // Add separator
            panel.AddSeparator();

            // SketchPad button - Draw to Revit!
            var sketchPadButtonData = new PushButtonData(
                "SketchPad",
                "Sketch\nPad",
                Assembly.GetExecutingAssembly().Location,
                "RevitMCPBridge.SketchPadCommand")
            {
                ToolTip = "SketchPad - Draw to Revit",
                LongDescription = "Open the SketchPad to draw walls directly into Revit in real-time. You can also load floor plan images to trace over."
            };

            var sketchPadButton = panel.AddItem(sketchPadButtonData) as PushButton;
            sketchPadButton.LargeImage = CreateButtonIcon("sketchpad", 32);
            sketchPadButton.Image = CreateButtonIcon("sketchpad", 16);

            // Floor Plan Tracer button
            var tracerButtonData = new PushButtonData(
                "FloorPlanTracer",
                "Floor Plan\nTracer",
                Assembly.GetExecutingAssembly().Location,
                "RevitMCPBridge.FloorPlanTracerCommand")
            {
                ToolTip = "Floor Plan Tracer",
                LongDescription = "Load a floor plan image and trace walls to create them in Revit. Supports auto-detection of walls."
            };

            var tracerButton = panel.AddItem(tracerButtonData) as PushButton;
            tracerButton.LargeImage = CreateButtonIcon("tracer", 32);
            tracerButton.Image = CreateButtonIcon("tracer", 16);

            // Detail Library button
            var detailLibraryButtonData = new PushButtonData(
                "DetailLibrary",
                "Detail\nLibrary",
                Assembly.GetExecutingAssembly().Location,
                "RevitMCPBridge.Commands.ShowDetailLibraryCommand")
            {
                ToolTip = "Detail Library",
                LongDescription = "Browse, preview, and import detail RVT files from your detail library. Search across categories and import directly into your current document."
            };

            var detailLibraryButton = panel.AddItem(detailLibraryButtonData) as PushButton;
            detailLibraryButton.LargeImage = CreateButtonIcon("library", 32);
            detailLibraryButton.Image = CreateButtonIcon("library", 16);

            // Add separator before AI tools
            panel.AddSeparator();

            // AI Assistant button - Launch the Agent Chat Panel
            // Note: use "AIAssistant2" to avoid duplicate name with the AI Enablement panel button
            var aiAssistantButtonData = new PushButtonData(
                "AIAssistant2",
                "AI\nAssistant",
                Assembly.GetExecutingAssembly().Location,
                "RevitMCPBridge2026.AgentFramework.LaunchAgentCommand")
            {
                ToolTip = "AI Assistant - Chat with Claude",
                LongDescription = "Opens an AI-powered assistant that can help you automate Revit tasks using natural language. " +
                                  "Features intelligent placement, collision detection, and full access to 400+ Revit commands."
            };

            var aiAssistantButton = panel.AddItem(aiAssistantButtonData) as PushButton;
            aiAssistantButton.LargeImage = CreateButtonIcon("ai", 32);
            aiAssistantButton.Image = CreateButtonIcon("ai", 16);

            // Smart Element Panel button - Shows element info and linked views
            var smartPanelButtonData = new PushButtonData(
                "SmartElementPanel",
                "Smart\nPanel",
                Assembly.GetExecutingAssembly().Location,
                "RevitMCPBridge.Commands.ShowSmartPanelCommand")
            {
                ToolTip = "Smart Element Info Panel",
                LongDescription = "Opens a panel that displays comprehensive information about selected elements including specifications, " +
                                  "linked drafting views, schedules, manufacturer data, and fire ratings. Click links to navigate directly to views.",
                AvailabilityClassName = "RevitMCPBridge.Commands.SmartPanelAvailability"
            };

            var smartPanelButton = panel.AddItem(smartPanelButtonData) as PushButton;
            smartPanelButton.LargeImage = CreateButtonIcon("smart", 32);
            smartPanelButton.Image = CreateButtonIcon("smart", 16);
        }

        private void CreateSettingsPanel(UIControlledApplication application)
        {
            var panel = application.CreateRibbonPanel(_tabName, "Settings");
            
            // Settings button
            var settingsButtonData = new PushButtonData(
                "MCPSettings",
                "MCP\nSettings",
                Assembly.GetExecutingAssembly().Location,
                "RevitMCPBridge.Commands.SettingsCommand")
            {
                ToolTip = "Configure MCP Bridge settings",
                LongDescription = "Configure server port, logging, and other MCP Bridge options"
            };
            
            var settingsButton = panel.AddItem(settingsButtonData) as PushButton;
            settingsButton.LargeImage = CreateButtonIcon("settings", 32);
            settingsButton.Image      = CreateButtonIcon("settings", 16);
            
            // Help button
            var helpButtonData = new PushButtonData(
                "MCPHelp",
                "Help",
                Assembly.GetExecutingAssembly().Location,
                "RevitMCPBridge.Commands.HelpCommand")
            {
                ToolTip = "MCP Bridge help",
                LongDescription = "View documentation and examples for using MCP Bridge"
            };
            
            var helpButton = panel.AddItem(helpButtonData) as PushButton;
            helpButton.LargeImage = CreateButtonIcon("help", 32);
            helpButton.Image      = CreateButtonIcon("help", 16);
        }
        
        private BitmapSource CreateButtonIcon(string iconType, int size)
        {
            try
            {
                var visual = new DrawingVisual();
                using (var dc = visual.RenderOpen())
                {
                    switch (iconType)
                    {
                        case "claude":
                            DrawClaudeIcon(dc, size);
                            break;
                        case "start":
                            DrawStartIcon(dc, size);
                            break;
                        case "stop":
                            DrawStopIcon(dc, size);
                            break;
                        case "status":
                            DrawStatusIcon(dc, size);
                            break;
                        case "query":
                            DrawQueryIcon(dc, size);
                            break;
                        case "execute":
                            DrawExecuteIcon(dc, size);
                            break;
                        case "logs":
                            DrawLogsIcon(dc, size);
                            break;
                        case "settings":
                            DrawSettingsIcon(dc, size);
                            break;
                        case "help":
                            DrawHelpIcon(dc, size);
                            break;
                        case "sketchpad":
                            DrawSketchPadIcon(dc, size);
                            break;
                        case "tracer":
                            DrawTracerIcon(dc, size);
                            break;
                        case "ai":
                            DrawAiIcon(dc, size);
                            break;
                        case "banana":
                            DrawBananaIcon(dc, size);
                            break;
                        case "monkey":
                            DrawMonkeyIcon(dc, size);
                            break;
                        case "library":
                            DrawLibraryIcon(dc, size);
                            break;
                        case "smart":
                            DrawSmartIcon(dc, size);
                            break;
                        case "startgen":
                            DrawStartGenIcon(dc, size);
                            break;
                        case "stopgen":
                            DrawStopGenIcon(dc, size);
                            break;
                        case "standards":
                            DrawStandardsIcon(dc, size);
                            break;
                        case "publish":
                            DrawPublishIcon(dc, size);
                            break;
                        case "collaborators":
                            DrawCollaboratorsIcon(dc, size);
                            break;
                        case "webapp":
                            DrawWebAppIcon(dc, size);
                            break;
                        case "privacy":
                            DrawPrivacyIcon(dc, size);
                            break;
                        case "signin":
                            DrawSignInIcon(dc, size);
                            break;
                        case "faq":
                            DrawFaqIcon(dc, size);
                            break;
                        case "audit":
                            DrawAuditIcon(dc, size);
                            break;
                        case "redline-load":
                            DrawRedlineLoadIcon(dc, size);
                            break;
                        case "redline-cancel":
                            DrawRedlineCancelIcon(dc, size);
                            break;
                        case "redline-clear":
                            DrawRedlineClearIcon(dc, size);
                            break;
                        case "modelcheck":
                            DrawModelCheckIcon(dc, size);
                            break;
                        case "vicinitymap":
                            DrawVicinityMapIcon(dc, size);
                            break;
                        case "digitize":
                            DrawDigitizeIcon(dc, size);
                            break;
                        case "compliance":
                            DrawComplianceIcon(dc, size);
                            break;
                        case "quickmode":
                            DrawQuickModeIcon(dc, size);
                            break;
                        case "siteclimate":
                            DrawSiteClimateIcon(dc, size);
                            break;
                        case "zoning":
                            DrawZoningIcon(dc, size);
                            break;
                        case "parcel":
                            DrawParcelIcon(dc, size);
                            break;
                        case "permits":
                            DrawPermitIcon(dc, size);
                            break;
                        case "occupancy":
                            DrawOccupancyIcon(dc, size);
                            break;
                        case "ec3":
                            DrawEC3Icon(dc, size);
                            break;
                        case "productdata":
                            DrawProductDataIcon(dc, size);
                            break;
                        case "skills":
                            DrawSkillsIcon(dc, size);
                            break;
                        case "scripts":
                            DrawScriptsIcon(dc, size);
                            break;
                        case "wand":
                            DrawWandIcon(dc, size);
                            break;
                        case "template":
                            DrawTemplateIcon(dc, size);
                            break;
                        case "overlapfix":
                            DrawOverlapFixIcon(dc, size);
                            break;
                    }
                }

                var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(visual);
                return bitmap;
            }
            catch (Exception ex)
            {
                Log.Error(ex, $"Failed to create icon for {iconType}");
                return null;
            }
        }
        
        // ── BIM Monkey Connect ribbon (2026-11-25): same flat white fill + charcoal outline as every other button ──
        private static Pen IconPen(double s2, double w = 1.5) => new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(1, w * s2)) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };

        /// <summary>Publish Set: a sheet with an arrow leaving it upward — the set goes out to collaborators.</summary>
        private void DrawPublishIcon(DrawingContext dc, int size)
        {
            double s2 = size / 32.0;
            var fill = new SolidColorBrush(Colors.White);
            var pen = IconPen(s2);
            double dm = 4*s2, dw = 20*s2, dh = 24*s2, fold = 5*s2;
            var page = new StreamGeometry();
            using (var ctx = page.Open())
            {
                ctx.BeginFigure(new Point(dm, dm), true, true);
                ctx.LineTo(new Point(dm+dw-fold, dm), true, false);
                ctx.LineTo(new Point(dm+dw, dm+fold), true, false);
                ctx.LineTo(new Point(dm+dw, dm+dh), true, false);
                ctx.LineTo(new Point(dm, dm+dh), true, false);
            }
            dc.DrawGeometry(fill, pen, page);
            var crease = new StreamGeometry();
            using (var ctx = crease.Open())
            {
                ctx.BeginFigure(new Point(dm+dw-fold, dm), false, false);
                ctx.LineTo(new Point(dm+dw-fold, dm+fold), true, false);
                ctx.LineTo(new Point(dm+dw, dm+fold), true, false);
            }
            dc.DrawGeometry(null, pen, crease);
            // Arrow: shaft up the middle of the sheet, head at the top
            double cx = dm + dw/2, top = dm + 9*s2, bottom = dm + dh - 4*s2;
            var arrowPen = IconPen(s2, 2.2);
            dc.DrawLine(arrowPen, new Point(cx, bottom), new Point(cx, top));
            dc.DrawLine(arrowPen, new Point(cx, top), new Point(cx - 4.5*s2, top + 4.5*s2));
            dc.DrawLine(arrowPen, new Point(cx, top), new Point(cx + 4.5*s2, top + 4.5*s2));
        }

        /// <summary>Collaborators: two people, one in front of the other.</summary>
        private void DrawCollaboratorsIcon(DrawingContext dc, int size)
        {
            double s2 = size / 32.0;
            var fill = new SolidColorBrush(Colors.White);
            var pen = IconPen(s2);
            void Person(double cx, double headY, double headR, double shoulderW, double baseY)
            {
                // shoulders: a dome on a flat base
                var body = new StreamGeometry();
                using (var ctx = body.Open())
                {
                    ctx.BeginFigure(new Point(cx - shoulderW/2, baseY), true, true);
                    ctx.ArcTo(new Point(cx + shoulderW/2, baseY), new Size(shoulderW/2, shoulderW/2 * 0.85), 0, false, SweepDirection.Clockwise, true, false);
                }
                dc.DrawGeometry(fill, pen, body);
                dc.DrawEllipse(fill, pen, new Point(cx, headY), headR, headR);
            }
            // 2026-12-09 (Barrett): shoulders moved up to meet the heads, and the pair centred in the square.
            Person(20*s2, 12.5*s2, 4*s2, 13*s2, 24.5*s2);   // back person (right)
            Person(12*s2, 14*s2, 4.6*s2, 15*s2, 27*s2); // front person (left), drawn over
        }

        /// <summary>Web App: a browser window with a title bar.</summary>
        private void DrawWebAppIcon(DrawingContext dc, int size)
        {
            double s2 = size / 32.0;
            var fill = new SolidColorBrush(Colors.White);
            var pen = IconPen(s2);
            var dark = new SolidColorBrush(Color.FromRgb(75, 75, 75));
            var win = new Rect(3*s2, 5*s2, 26*s2, 22*s2);
            dc.DrawRoundedRectangle(fill, pen, win, 2.5*s2, 2.5*s2);
            double barY = 11*s2;
            dc.DrawLine(pen, new Point(win.Left, barY), new Point(win.Right, barY));
            for (int i = 0; i < 3; i++) dc.DrawEllipse(dark, null, new Point(win.Left + (4 + i*3.6)*s2, 8*s2), 1.1*s2, 1.1*s2);
            // a content line and a block, so it reads as a page not an empty frame
            var thin = IconPen(s2, 1.2);
            dc.DrawLine(thin, new Point(7*s2, 16*s2), new Point(25*s2, 16*s2));
            dc.DrawLine(thin, new Point(7*s2, 20*s2), new Point(19*s2, 20*s2));
        }

        /// <summary>Privacy: a shield with a check mark.</summary>
        private void DrawPrivacyIcon(DrawingContext dc, int size)
        {
            double s2 = size / 32.0;
            var fill = new SolidColorBrush(Colors.White);
            var pen = IconPen(s2);
            var shield = new StreamGeometry();
            using (var ctx = shield.Open())
            {
                ctx.BeginFigure(new Point(16*s2, 3.5*s2), true, true);
                ctx.LineTo(new Point(27*s2, 7.5*s2), true, false);
                ctx.LineTo(new Point(27*s2, 15*s2), true, false);
                ctx.ArcTo(new Point(16*s2, 29*s2), new Size(12*s2, 14*s2), 0, false, SweepDirection.Clockwise, true, false);
                ctx.ArcTo(new Point(5*s2, 15*s2), new Size(12*s2, 14*s2), 0, false, SweepDirection.Clockwise, true, false);
                ctx.LineTo(new Point(5*s2, 7.5*s2), true, false);
            }
            dc.DrawGeometry(fill, pen, shield);
            var check = IconPen(s2, 2.4);
            dc.DrawLine(check, new Point(10.5*s2, 16*s2), new Point(14.5*s2, 20*s2));
            dc.DrawLine(check, new Point(14.5*s2, 20*s2), new Point(22*s2, 12*s2));
        }

        // Sign in: a person (head and shoulders), white fill and dark outline like the other Connect icons.
        private void DrawSignInIcon(DrawingContext dc, int size)
        {
            double s2 = size / 32.0;
            var fill = new SolidColorBrush(Colors.White);
            var pen = IconPen(s2);
            dc.DrawEllipse(fill, pen, new Point(16*s2, 11*s2), 5.5*s2, 5.5*s2);
            var shoulders = new StreamGeometry();
            using (var ctx = shoulders.Open())
            {
                ctx.BeginFigure(new Point(5.5*s2, 28*s2), true, true);
                ctx.ArcTo(new Point(26.5*s2, 28*s2), new Size(10.5*s2, 9.5*s2), 0, false, SweepDirection.Clockwise, true, false);
            }
            dc.DrawGeometry(fill, pen, shoulders);
        }

        private void DrawMonkeyIcon(DrawingContext dc, int size)
        {
            // Monkey face: white fill, dark outline — matches bimmonkey-mark.svg
            double s = size / 80.0;
            double cx = 40 * s, cy = 38 * s;
            dc.PushTransform(new ScaleTransform(1.15, 1.15, cx, cy));
            var white = new SolidColorBrush(Colors.White);
            var dark = new SolidColorBrush(Color.FromRgb(17, 17, 17));
            var pen = new Pen(dark, Math.Max(1.0, 1.5 * s));
            var penThin = new Pen(dark, Math.Max(0.8, 1.2 * s));

            // Ears (behind body — draw first)
            dc.DrawEllipse(white, pen, new Point(20 * s, 36 * s), 8 * s, 10 * s);
            dc.DrawEllipse(white, pen, new Point(60 * s, 36 * s), 8 * s, 10 * s);
            // Body
            dc.DrawEllipse(white, pen, new Point(40 * s, 38 * s), 20 * s, 22 * s);
            // Muzzle
            dc.DrawEllipse(white, penThin, new Point(40 * s, 48 * s), 10 * s, 7 * s);
            // Eyes
            dc.DrawEllipse(dark, null, new Point(34 * s, 34 * s), 3.5 * s, 3.5 * s);
            dc.DrawEllipse(dark, null, new Point(46 * s, 34 * s), 3.5 * s, 3.5 * s);
            // Nostrils (higher on muzzle)
            dc.DrawEllipse(dark, null, new Point(37 * s, 46 * s), 1.4 * s, 1.4 * s);
            dc.DrawEllipse(dark, null, new Point(43 * s, 46 * s), 1.4 * s, 1.4 * s);
            // Smile
            var smileFigure = new System.Windows.Media.PathFigure { StartPoint = new Point(33 * s, 51 * s) };
            smileFigure.Segments.Add(new System.Windows.Media.QuadraticBezierSegment(new Point(40 * s, 55 * s), new Point(47 * s, 51 * s), true));
            var smilePath = new System.Windows.Media.PathGeometry();
            smilePath.Figures.Add(smileFigure);
            var smilePen = new Pen(dark, Math.Max(0.8, 1.0 * s)) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            dc.DrawGeometry(null, smilePen, smilePath);
            dc.Pop();
        }

        private void DrawClaudeIcon(DrawingContext dc, int size)
        {
            // Claude Code icon: dark rounded square with coral/orange ">" mark
            var margin = size * 0.08;
            var rect = new Rect(margin, margin, size - 2 * margin, size - 2 * margin);
            var bg = new SolidColorBrush(Color.FromRgb(30, 30, 30));
            dc.DrawRoundedRectangle(bg, null, rect, size * 0.15, size * 0.15);

            // Coral ">" chevron — Claude Code terminal prompt style
            var coral = new SolidColorBrush(Color.FromRgb(214, 103, 76));
            var pen = new Pen(coral, size * 0.115) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
            var cx = size * 0.48;
            var cy = size * 0.5;
            var arm = size * 0.19;
            dc.DrawLine(pen, new Point(cx - arm * 0.5, cy - arm), new Point(cx + arm * 0.5, cy));
            dc.DrawLine(pen, new Point(cx - arm * 0.5, cy + arm), new Point(cx + arm * 0.5, cy));
        }

        private void DrawStartIcon(DrawingContext dc, int size)
        {
            // Flat white play triangle — BIM Monkey logo style
            double m = size * 0.18;
            var fill = new SolidColorBrush(Colors.White);
            var pen  = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(1, size * 0.04));

            var ff = new PathFigure { StartPoint = new Point(m, m) };
            ff.Segments.Add(new LineSegment(new Point(m, size-m), true));
            ff.Segments.Add(new LineSegment(new Point(size-m, size/2.0), true));
            ff.IsClosed = true;
            var fp = new PathGeometry(); fp.Figures.Add(ff);
            dc.DrawGeometry(fill, pen, fp);
        }
        
        private void DrawStopIcon(DrawingContext dc, int size)
        {
            // Flat white stop square — BIM Monkey logo style
            double m = size * 0.22;
            var fill = new SolidColorBrush(Colors.White);
            var pen  = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(1, size * 0.04));
            dc.DrawRectangle(fill, pen, new Rect(m, m, size-2*m, size-2*m));
        }
        
        private void DrawStatusIcon(DrawingContext dc, int size)
        {
            // Three flat white circles with connecting lines — BIM Monkey logo style
            double s2 = size / 32.0;
            var fill    = new SolidColorBrush(Colors.White);
            var outPen  = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(0.8, 1.2*s2));
            var linePen = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(0.7, s2));

            double cy = 16*s2, r = 4.5*s2;
            double[] xs = { 6*s2, 16*s2, 26*s2 };

            dc.DrawLine(linePen, new Point(xs[0]+r, cy), new Point(xs[1]-r, cy));
            dc.DrawLine(linePen, new Point(xs[1]+r, cy), new Point(xs[2]-r, cy));
            foreach (var x in xs)
                dc.DrawEllipse(fill, outPen, new Point(x, cy), r, r);
        }
        
        private void DrawQueryIcon(DrawingContext dc, int size)
        {
            // Database/query icon
            var margin = size * 0.15;
            var width = size - 2 * margin;
            var height = size * 0.7;
            var ellipseHeight = height * 0.15;
            
            // Database cylinder
            var topEllipse = new EllipseGeometry(
                new Point(size / 2, margin + ellipseHeight / 2),
                width / 2, ellipseHeight / 2);
            
            var bodyPath = new PathGeometry();
            var figure = new PathFigure { StartPoint = new Point(margin, margin + ellipseHeight / 2) };
            figure.Segments.Add(new LineSegment(new Point(margin, margin + height - ellipseHeight / 2), true));
            figure.Segments.Add(new ArcSegment(
                new Point(size - margin, margin + height - ellipseHeight / 2),
                new Size(width / 2, ellipseHeight / 2),
                0, false, SweepDirection.Clockwise, true));
            figure.Segments.Add(new LineSegment(new Point(size - margin, margin + ellipseHeight / 2), true));
            bodyPath.Figures.Add(figure);
            
            var gradient = new LinearGradientBrush(
                Color.FromRgb(33, 150, 243),
                Color.FromRgb(25, 118, 210),
                90);
            
            dc.DrawGeometry(gradient, new Pen(new SolidColorBrush(Color.FromRgb(13, 71, 161)), 1), topEllipse);
            dc.DrawGeometry(gradient, new Pen(new SolidColorBrush(Color.FromRgb(13, 71, 161)), 1), bodyPath);
            
            // Query arrow
            var arrowPen = new Pen(new SolidColorBrush(Colors.White), 2);
            dc.DrawLine(arrowPen,
                new Point(size * 0.35, margin + height * 0.4),
                new Point(size * 0.65, margin + height * 0.4));
            dc.DrawLine(arrowPen,
                new Point(size * 0.55, margin + height * 0.3),
                new Point(size * 0.65, margin + height * 0.4));
            dc.DrawLine(arrowPen,
                new Point(size * 0.55, margin + height * 0.5),
                new Point(size * 0.65, margin + height * 0.4));
        }
        
        private void DrawExecuteIcon(DrawingContext dc, int size)
        {
            // Terminal/command icon
            var margin = size * 0.15;
            var rect = new Rect(margin, margin, size - 2 * margin, size - 2 * margin);
            
            // Terminal background
            dc.DrawRoundedRectangle(
                new SolidColorBrush(Color.FromRgb(33, 33, 33)),
                new Pen(new SolidColorBrush(Color.FromRgb(66, 66, 66)), 1),
                rect, 3, 3);
            
            // Terminal prompt
            var promptPen = new Pen(new SolidColorBrush(Colors.LimeGreen), 2);
            var promptY = size * 0.45;
            dc.DrawLine(promptPen,
                new Point(margin + size * 0.1, promptY),
                new Point(margin + size * 0.25, promptY));
            
            // Cursor
            var cursorRect = new Rect(margin + size * 0.3, promptY - size * 0.05, size * 0.02, size * 0.1);
            dc.DrawRectangle(new SolidColorBrush(Colors.White), null, cursorRect);
        }
        
        private void DrawLogsIcon(DrawingContext dc, int size)
        {
            // Document with lines
            var margin = size * 0.15;
            var docWidth = size - 2 * margin;
            var docHeight = size - 2 * margin;
            
            // Document background
            var docRect = new Rect(margin, margin, docWidth, docHeight);
            dc.DrawRoundedRectangle(
                new SolidColorBrush(Colors.White),
                new Pen(new SolidColorBrush(Color.FromRgb(158, 158, 158)), 1),
                docRect, 2, 2);
            
            // Log lines
            var linePen = new Pen(new SolidColorBrush(Color.FromRgb(97, 97, 97)), 1);
            var lineSpacing = docHeight / 6;
            for (int i = 1; i <= 4; i++)
            {
                var y = margin + i * lineSpacing;
                var lineWidth = i % 2 == 0 ? docWidth * 0.7 : docWidth * 0.85;
                dc.DrawLine(linePen,
                    new Point(margin + docWidth * 0.1, y),
                    new Point(margin + docWidth * 0.1 + lineWidth, y));
            }
        }
        
        private void DrawSettingsIcon(DrawingContext dc, int size)
        {
            // Gear icon
            var centerX = size / 2;
            var centerY = size / 2;
            var outerRadius = size * 0.35;
            var innerRadius = size * 0.15;
            var teethCount = 8;
            
            var gearPath = new PathGeometry();
            
            for (int i = 0; i < teethCount; i++)
            {
                var angle = i * 360.0 / teethCount * Math.PI / 180;
                var nextAngle = (i + 1) * 360.0 / teethCount * Math.PI / 180;
                var midAngle = (angle + nextAngle) / 2;
                
                var toothFigure = new PathFigure
                {
                    StartPoint = new Point(
                        centerX + Math.Cos(angle - 0.1) * outerRadius * 0.8,
                        centerY + Math.Sin(angle - 0.1) * outerRadius * 0.8)
                };
                
                toothFigure.Segments.Add(new LineSegment(
                    new Point(
                        centerX + Math.Cos(angle) * outerRadius,
                        centerY + Math.Sin(angle) * outerRadius), true));
                
                toothFigure.Segments.Add(new LineSegment(
                    new Point(
                        centerX + Math.Cos(angle + 0.1) * outerRadius,
                        centerY + Math.Sin(angle + 0.1) * outerRadius), true));
                
                toothFigure.Segments.Add(new ArcSegment(
                    new Point(
                        centerX + Math.Cos(midAngle) * outerRadius * 0.8,
                        centerY + Math.Sin(midAngle) * outerRadius * 0.8),
                    new Size(outerRadius * 0.8, outerRadius * 0.8),
                    0, false, SweepDirection.Clockwise, true));
                
                gearPath.Figures.Add(toothFigure);
            }
            
            var gradient = new RadialGradientBrush(
                Color.FromRgb(117, 117, 117),
                Color.FromRgb(66, 66, 66));
            
            dc.DrawGeometry(gradient, new Pen(new SolidColorBrush(Color.FromRgb(33, 33, 33)), 1), gearPath);
            
            // Center hole
            dc.DrawEllipse(
                new SolidColorBrush(Color.FromRgb(33, 33, 33)),
                null,
                new Point(centerX, centerY),
                innerRadius, innerRadius);
        }
        
        private void DrawHelpIcon(DrawingContext dc, int size)
        {
            // Question mark in circle
            var centerX = size / 2;
            var centerY = size / 2;
            var radius = size * 0.35;
            
            // Circle
            var gradient = new RadialGradientBrush(
                Color.FromRgb(100, 181, 246),
                Color.FromRgb(33, 150, 243));
            
            dc.DrawEllipse(gradient, 
                new Pen(new SolidColorBrush(Color.FromRgb(25, 118, 210)), 1),
                new Point(centerX, centerY), radius, radius);
            
            // Question mark
            var questionMark = new FormattedText(
                "?",
                System.Globalization.CultureInfo.CurrentCulture,
                System.Windows.FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Arial"), 
                    System.Windows.FontStyles.Normal, 
                    System.Windows.FontWeights.Bold, 
                    System.Windows.FontStretches.Normal),
                size * 0.5,
                new SolidColorBrush(Colors.White),
                96);
            
            dc.DrawText(questionMark, 
                new Point(centerX - questionMark.Width / 2, centerY - questionMark.Height / 2));
        }
        
        private void DrawSketchPadIcon(DrawingContext dc, int size)
        {
            // Pencil/sketch icon
            var margin = size * 0.15;

            // Pencil body
            var pencilPath = new PathGeometry();
            var figure = new PathFigure { StartPoint = new Point(size * 0.2, size * 0.8) };
            figure.Segments.Add(new LineSegment(new Point(size * 0.25, size * 0.7), true));
            figure.Segments.Add(new LineSegment(new Point(size * 0.7, size * 0.25), true));
            figure.Segments.Add(new LineSegment(new Point(size * 0.8, size * 0.35), true));
            figure.Segments.Add(new LineSegment(new Point(size * 0.35, size * 0.8), true));
            figure.IsClosed = true;
            pencilPath.Figures.Add(figure);

            var gradient = new LinearGradientBrush(
                Color.FromRgb(255, 193, 7),
                Color.FromRgb(255, 160, 0),
                45);

            dc.DrawGeometry(gradient, new Pen(new SolidColorBrush(Color.FromRgb(245, 127, 23)), 1), pencilPath);

            // Pencil tip
            var tipPath = new PathGeometry();
            var tipFigure = new PathFigure { StartPoint = new Point(size * 0.2, size * 0.8) };
            tipFigure.Segments.Add(new LineSegment(new Point(size * 0.15, size * 0.85), true));
            tipFigure.Segments.Add(new LineSegment(new Point(size * 0.35, size * 0.8), true));
            tipFigure.IsClosed = true;
            tipPath.Figures.Add(tipFigure);

            dc.DrawGeometry(new SolidColorBrush(Color.FromRgb(62, 39, 35)), null, tipPath);

            // Paper/canvas background hint
            var paperRect = new Rect(size * 0.4, size * 0.4, size * 0.5, size * 0.5);
            dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(100, 255, 255, 255)),
                new Pen(new SolidColorBrush(Color.FromRgb(189, 189, 189)), 1), paperRect);
        }

        private void DrawTracerIcon(DrawingContext dc, int size)
        {
            // Floor plan outline icon
            var margin = size * 0.15;

            // Outer rectangle (building outline)
            var outerRect = new Rect(margin, margin, size - 2 * margin, size - 2 * margin);
            dc.DrawRectangle(null, new Pen(new SolidColorBrush(Color.FromRgb(33, 150, 243)), 2), outerRect);

            // Inner room divisions
            var linePen = new Pen(new SolidColorBrush(Color.FromRgb(100, 181, 246)), 1);

            // Horizontal division
            dc.DrawLine(linePen, new Point(margin, size * 0.5), new Point(size - margin, size * 0.5));

            // Vertical division
            dc.DrawLine(linePen, new Point(size * 0.4, margin), new Point(size * 0.4, size - margin));

            // Door gap indicator
            var doorGap = new Rect(size * 0.35, size * 0.47, size * 0.1, size * 0.06);
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(30, 30, 30)), null, doorGap);

            // Tracing cursor
            var cursorPath = new PathGeometry();
            var cursorFigure = new PathFigure { StartPoint = new Point(size * 0.7, size * 0.2) };
            cursorFigure.Segments.Add(new LineSegment(new Point(size * 0.7, size * 0.35), true));
            cursorFigure.Segments.Add(new LineSegment(new Point(size * 0.75, size * 0.3), true));
            cursorFigure.IsClosed = true;
            cursorPath.Figures.Add(cursorFigure);

            dc.DrawGeometry(new SolidColorBrush(Colors.Red), null, cursorPath);
        }

        private void DrawAiIcon(DrawingContext dc, int size)
        {
            // AI/Brain icon - stylized brain/circuit
            var margin = size * 0.15;
            var center = size / 2.0;

            // Background circle
            var bgGradient = new LinearGradientBrush(
                Color.FromRgb(138, 43, 226),  // Purple
                Color.FromRgb(75, 0, 130),    // Indigo
                90);
            dc.DrawEllipse(bgGradient, null, new Point(center, center), center - margin, center - margin);

            // Neural network nodes (small circles)
            var nodeColor = new SolidColorBrush(Colors.White);
            var nodeRadius = size * 0.06;

            // Center node (larger)
            dc.DrawEllipse(nodeColor, null, new Point(center, center), nodeRadius * 1.5, nodeRadius * 1.5);

            // Surrounding nodes
            var positions = new[]
            {
                new Point(center - size * 0.2, center - size * 0.15),
                new Point(center + size * 0.2, center - size * 0.15),
                new Point(center - size * 0.2, center + size * 0.15),
                new Point(center + size * 0.2, center + size * 0.15),
                new Point(center, center - size * 0.25),
                new Point(center, center + size * 0.25)
            };

            // Connection lines
            var linePen = new Pen(new SolidColorBrush(Color.FromArgb(180, 255, 255, 255)), 1);
            foreach (var pos in positions)
            {
                dc.DrawLine(linePen, new Point(center, center), pos);
                dc.DrawEllipse(nodeColor, null, pos, nodeRadius, nodeRadius);
            }

            // Outer glow effect (optional sparkle)
            var glowPen = new Pen(new SolidColorBrush(Color.FromArgb(100, 255, 255, 255)), 0.5);
            dc.DrawEllipse(null, glowPen, new Point(center, center), center - margin + 2, center - margin + 2);
        }

        private void DrawBananaIcon(DrawingContext dc, int size)
        {
            // Flat white banana with dark charcoal outline — BIM Monkey ribbon style
            double s = size / 32.0;
            var fill = new SolidColorBrush(Colors.White);
            var pen  = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(1, 1.8 * s))
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap   = PenLineCap.Round,
                LineJoin     = PenLineJoin.Round
            };

            // Banana body — curved crescent shape
            // Drawn as a closed Bezier path curving from tip to tip
            double cx = size * 0.5;
            double cy = size * 0.5;

            var body = new StreamGeometry();
            using (var ctx = body.Open())
            {
                // Outer curve (back of banana — top arc)
                ctx.BeginFigure(new Point(size * 0.18, size * 0.72), true, true);
                ctx.BezierTo(
                    new Point(size * 0.10, size * 0.30),
                    new Point(size * 0.55, size * 0.05),
                    new Point(size * 0.82, size * 0.22),
                    true, false);
                // Inner curve (belly of banana — bottom arc)
                ctx.BezierTo(
                    new Point(size * 0.72, size * 0.40),
                    new Point(size * 0.38, size * 0.52),
                    new Point(size * 0.30, size * 0.72),
                    true, false);
            }
            dc.DrawGeometry(fill, pen, body);

            // Stem nub at top-left tip
            var stemPen = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(1, 1.5 * s))
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap   = PenLineCap.Round
            };
            dc.DrawLine(stemPen,
                new Point(size * 0.18, size * 0.72),
                new Point(size * 0.14, size * 0.80));
        }

        private void DrawLibraryIcon(DrawingContext dc, int size)
        {
            // Library/folder icon with documents
            var margin = size * 0.15;
            var folderColor = new SolidColorBrush(Color.FromRgb(255, 183, 77));  // Orange/gold
            var docColor = new SolidColorBrush(Color.FromRgb(255, 255, 255));
            var borderPen = new Pen(new SolidColorBrush(Color.FromRgb(200, 140, 50)), 1);

            // Folder back
            var folderBack = new RectangleGeometry(new Rect(margin, margin + size * 0.1, size - 2 * margin, size - 2 * margin - size * 0.1));
            dc.DrawGeometry(new SolidColorBrush(Color.FromRgb(230, 160, 60)), borderPen, folderBack);

            // Folder tab
            var tabPath = new PathGeometry();
            var tabFigure = new PathFigure { StartPoint = new Point(margin, margin + size * 0.1) };
            tabFigure.Segments.Add(new LineSegment(new Point(margin, margin), true));
            tabFigure.Segments.Add(new LineSegment(new Point(margin + size * 0.3, margin), true));
            tabFigure.Segments.Add(new LineSegment(new Point(margin + size * 0.35, margin + size * 0.1), true));
            tabFigure.IsClosed = false;
            tabPath.Figures.Add(tabFigure);
            dc.DrawGeometry(null, borderPen, tabPath);

            // Document pages (stacked)
            var docWidth = size * 0.35;
            var docHeight = size * 0.45;
            var docLeft = size / 2 - docWidth / 2;
            var docTop = margin + size * 0.2;

            // Back page
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(220, 220, 220)),
                new Pen(new SolidColorBrush(Color.FromRgb(150, 150, 150)), 0.5),
                new Rect(docLeft + 3, docTop - 2, docWidth, docHeight));

            // Front page
            dc.DrawRectangle(docColor,
                new Pen(new SolidColorBrush(Color.FromRgb(150, 150, 150)), 0.5),
                new Rect(docLeft, docTop, docWidth, docHeight));

            // Lines on document
            var linePen = new Pen(new SolidColorBrush(Color.FromRgb(180, 180, 180)), 0.5);
            for (int i = 0; i < 3; i++)
            {
                var lineY = docTop + size * 0.1 + i * size * 0.1;
                dc.DrawLine(linePen,
                    new Point(docLeft + size * 0.05, lineY),
                    new Point(docLeft + docWidth - size * 0.05, lineY));
            }
        }

        private void DrawSmartIcon(DrawingContext dc, int size)
        {
            // Smart/Info icon - lightbulb with info badge
            var margin = size * 0.1;
            var center = size / 2.0;

            // Lightbulb background (yellow glow)
            var glowGradient = new RadialGradientBrush(
                Color.FromRgb(255, 235, 59),   // Yellow center
                Color.FromRgb(255, 193, 7));   // Amber edge
            dc.DrawEllipse(glowGradient, null, new Point(center, center - size * 0.05),
                size * 0.35, size * 0.35);

            // Lightbulb body
            var bulbPath = new PathGeometry();
            var bulbFigure = new PathFigure { StartPoint = new Point(center - size * 0.2, center) };

            // Left arc up to top
            bulbFigure.Segments.Add(new ArcSegment(
                new Point(center, center - size * 0.3),
                new Size(size * 0.25, size * 0.25),
                0, false, SweepDirection.Clockwise, true));

            // Right arc down
            bulbFigure.Segments.Add(new ArcSegment(
                new Point(center + size * 0.2, center),
                new Size(size * 0.25, size * 0.25),
                0, false, SweepDirection.Clockwise, true));

            // Base narrowing
            bulbFigure.Segments.Add(new LineSegment(new Point(center + size * 0.12, center + size * 0.15), true));
            bulbFigure.Segments.Add(new LineSegment(new Point(center - size * 0.12, center + size * 0.15), true));
            bulbFigure.IsClosed = true;
            bulbPath.Figures.Add(bulbFigure);

            var bulbGradient = new LinearGradientBrush(
                Color.FromRgb(255, 255, 255),
                Color.FromRgb(255, 241, 118),
                90);
            dc.DrawGeometry(bulbGradient, new Pen(new SolidColorBrush(Color.FromRgb(255, 160, 0)), 1), bulbPath);

            // Lightbulb base (screw part)
            var baseRect = new Rect(center - size * 0.1, center + size * 0.15, size * 0.2, size * 0.12);
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(158, 158, 158)),
                new Pen(new SolidColorBrush(Color.FromRgb(97, 97, 97)), 0.5), baseRect);

            // Screw lines
            var screwPen = new Pen(new SolidColorBrush(Color.FromRgb(97, 97, 97)), 0.5);
            dc.DrawLine(screwPen,
                new Point(center - size * 0.08, center + size * 0.19),
                new Point(center + size * 0.08, center + size * 0.19));
            dc.DrawLine(screwPen,
                new Point(center - size * 0.08, center + size * 0.23),
                new Point(center + size * 0.08, center + size * 0.23));

            // Info badge (small circle with 'i')
            var badgeCenter = new Point(center + size * 0.25, center - size * 0.2);
            var badgeRadius = size * 0.15;

            // Badge background
            dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(33, 150, 243)),
                new Pen(new SolidColorBrush(Colors.White), 1), badgeCenter, badgeRadius, badgeRadius);

            // Info 'i' symbol
            var infoText = new FormattedText(
                "i",
                System.Globalization.CultureInfo.CurrentCulture,
                System.Windows.FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Arial"),
                    System.Windows.FontStyles.Italic,
                    System.Windows.FontWeights.Bold,
                    System.Windows.FontStretches.Normal),
                size * 0.18,
                new SolidColorBrush(Colors.White),
                96);

            dc.DrawText(infoText,
                new Point(badgeCenter.X - infoText.Width / 2, badgeCenter.Y - infoText.Height / 2));

            // Rays emanating from bulb (smart/enlightenment)
            var rayPen = new Pen(new SolidColorBrush(Color.FromRgb(255, 193, 7)), 1);
            var rayLength = size * 0.08;
            var rayDistance = size * 0.38;

            // Top ray
            dc.DrawLine(rayPen,
                new Point(center, center - rayDistance),
                new Point(center, center - rayDistance - rayLength));

            // Top-left ray
            dc.DrawLine(rayPen,
                new Point(center - rayDistance * 0.7, center - rayDistance * 0.5),
                new Point(center - (rayDistance + rayLength) * 0.7, center - (rayDistance + rayLength) * 0.5));

            // Top-right ray
            dc.DrawLine(rayPen,
                new Point(center + rayDistance * 0.7, center - rayDistance * 0.5),
                new Point(center + (rayDistance + rayLength) * 0.7, center - (rayDistance + rayLength) * 0.5));
        }

        private void DrawStandardsIcon(DrawingContext dc, int size)
        {
            // Drafting compass — flat white BIM Monkey logo style
            double s2 = size / 32.0;
            var fill       = new SolidColorBrush(Colors.White);
            var pen        = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(1, 1.5*s2));
            var legOutline = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(5, 7*s2)) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            var legFill    = new Pen(new SolidColorBrush(Colors.White), Math.Max(3, 4.5*s2)) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };

            double px = 16*s2, py = 6*s2;
            double lx =  8*s2, ly = 26*s2;
            double rx = 24*s2, ry = 26*s2;

            // Legs: dark outline then white fill
            dc.DrawLine(legOutline, new Point(px, py), new Point(lx, ly));
            dc.DrawLine(legOutline, new Point(px, py), new Point(rx, ry));
            dc.DrawLine(legFill,    new Point(px, py), new Point(lx, ly));
            dc.DrawLine(legFill,    new Point(px, py), new Point(rx, ry));

            // Pivot circle
            dc.DrawEllipse(fill, pen, new Point(px, py), 3*s2, 3*s2);

            // Needle tip
            var needlePen = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(1, 1.5*s2)) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Flat };
            dc.DrawLine(needlePen, new Point(lx, ly), new Point(lx - 0.5*s2, ly + 4*s2));

            // Pencil nub
            double pw = 4.5*s2, ph = 3*s2;
            dc.DrawRectangle(fill, pen, new Rect(rx - pw/2, ry, pw, ph));

            // Arc
            var arcFig = new PathFigure { StartPoint = new Point(lx + 2.5*s2, ly + 0.5*s2) };
            arcFig.Segments.Add(new ArcSegment(
                new Point(rx - 2.5*s2, ry + 0.5*s2),
                new Size(9*s2, 9*s2), 0, false, SweepDirection.Clockwise, true));
            var arcPath = new PathGeometry(); arcPath.Figures.Add(arcFig);
            dc.DrawGeometry(null, pen, arcPath);
        }

        private void DrawFaqIcon(DrawingContext dc, int size)
        {
            // Flat white page with dark "?" — BIM Monkey logo style
            double s2 = size / 32.0;
            double dm = 3*s2, dw = 22*s2, dh = 26*s2, fold = 6*s2;
            var fill = new SolidColorBrush(Colors.White);
            var pen  = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(1, 1.5*s2));

            // Main page
            var pagePath = new StreamGeometry();
            using (var ctx = pagePath.Open())
            {
                ctx.BeginFigure(new Point(dm, dm), true, true);
                ctx.LineTo(new Point(dm+dw-fold, dm), true, false);
                ctx.LineTo(new Point(dm+dw, dm+fold), true, false);
                ctx.LineTo(new Point(dm+dw, dm+dh), true, false);
                ctx.LineTo(new Point(dm, dm+dh), true, false);
            }
            dc.DrawGeometry(fill, pen, pagePath);

            // Folded corner crease
            var foldPath = new StreamGeometry();
            using (var ctx = foldPath.Open())
            {
                ctx.BeginFigure(new Point(dm+dw-fold, dm), false, false);
                ctx.LineTo(new Point(dm+dw-fold, dm+fold), true, false);
                ctx.LineTo(new Point(dm+dw, dm+fold), true, false);
            }
            dc.DrawGeometry(null, pen, foldPath);

            // "?" centered — dark charcoal
            double m  = dm;
            double w  = dw;
            double h  = dh;
            double cornerFold = fold;
            var qText = new FormattedText(
                "?",
                System.Globalization.CultureInfo.CurrentCulture,
                System.Windows.FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Arial"), System.Windows.FontStyles.Normal,
                    System.Windows.FontWeights.Bold, System.Windows.FontStretches.Normal),
                size * 0.38,
                new SolidColorBrush(Color.FromRgb(55, 55, 55)),
                96);
            double qx = m + (w - qText.Width) / 2 - cornerFold * 0.15;
            double qy = m + cornerFold + (h - cornerFold - qText.Height) / 2;
            dc.DrawText(qText, new Point(qx, qy));
        }

        private void DrawAuditIcon(DrawingContext dc, int size)
        {
            // Flat white magnifying glass with checkmark — BIM Monkey logo style
            double s = size / 32.0;
            var fill     = new SolidColorBrush(Colors.White);
            var pen      = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(1.5, 2.5*s)) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            var checkPen = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(1, 2*s)) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };

            double cx = 13*s, cy = 13*s, r = 8.5*s;
            dc.DrawEllipse(fill, pen, new Point(cx, cy), r, r);
            dc.DrawLine(checkPen, new Point(9*s, 13*s), new Point(12*s, 16*s));
            dc.DrawLine(checkPen, new Point(12*s, 16*s), new Point(17*s, 9*s));
            // Handle — dark outline then white fill
            var handleOutline = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(3, 5*s)) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            var handleFill    = new Pen(new SolidColorBrush(Colors.White), Math.Max(1.5, 2.5*s)) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            dc.DrawLine(handleOutline, new Point(cx+r*0.7, cy+r*0.7), new Point(28*s, 28*s));
            dc.DrawLine(handleFill,    new Point(cx+r*0.7, cy+r*0.7), new Point(28*s, 28*s));
        }

        private void DrawRedlineLoadIcon(DrawingContext dc, int size)
        {
            // Flat white document with up-arrow — BIM Monkey logo style
            double s = size / 32.0;
            var fill   = new SolidColorBrush(Colors.White);
            var pen    = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(1, 1.5*s));
            var penArr = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(1.5, 2.5*s)) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };

            double dm = 4*s, dw = 14*s, dh = 22*s, fold = 5*s;

            // Main doc
            var docPath = new StreamGeometry();
            using (var ctx = docPath.Open())
            {
                ctx.BeginFigure(new Point(dm, dm), true, true);
                ctx.LineTo(new Point(dm+dw-fold, dm), true, false);
                ctx.LineTo(new Point(dm+dw, dm+fold), true, false);
                ctx.LineTo(new Point(dm+dw, dm+dh), true, false);
                ctx.LineTo(new Point(dm, dm+dh), true, false);
            }
            dc.DrawGeometry(fill, pen, docPath);

            // Fold crease
            var foldPath = new StreamGeometry();
            using (var ctx = foldPath.Open())
            {
                ctx.BeginFigure(new Point(dm+dw-fold, dm), false, false);
                ctx.LineTo(new Point(dm+dw-fold, dm+fold), true, false);
                ctx.LineTo(new Point(dm+dw, dm+fold), true, false);
            }
            dc.DrawGeometry(null, pen, foldPath);

            // Up arrow (right side) — dark outline then white fill
            double ax = 24*s, ayb = 29*s, ayt = 14*s, aw = 3.5*s;
            var arrOutline = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(3, 4.5*s)) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            var arrFill    = new Pen(new SolidColorBrush(Colors.White), Math.Max(1.5, 2.5*s)) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            dc.DrawLine(arrOutline, new Point(ax, ayb), new Point(ax, ayt));
            dc.DrawLine(arrOutline, new Point(ax, ayt), new Point(ax-aw, ayt+aw));
            dc.DrawLine(arrOutline, new Point(ax, ayt), new Point(ax+aw, ayt+aw));
            dc.DrawLine(arrFill, new Point(ax, ayb), new Point(ax, ayt));
            dc.DrawLine(arrFill, new Point(ax, ayt), new Point(ax-aw, ayt+aw));
            dc.DrawLine(arrFill, new Point(ax, ayt), new Point(ax+aw, ayt+aw));
        }

        private void DrawRedlineCancelIcon(DrawingContext dc, int size)
        {
            // Flat white circle with dark X — BIM Monkey logo style
            double s  = size / 32.0;
            double cx = 16*s, r = 11*s;
            var fill = new SolidColorBrush(Colors.White);
            var pen  = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(1, 1.5*s));
            var penX = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(1.5, 2.5*s)) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };

            dc.DrawEllipse(fill, pen, new Point(cx, cx), r, r);
            double m = 10*s, edge = 22*s;
            dc.DrawLine(penX, new Point(m, m), new Point(edge, edge));
            dc.DrawLine(penX, new Point(edge, m), new Point(m, edge));
        }

        private void DrawRedlineClearIcon(DrawingContext dc, int size)
        {
            // Flat white trash can — BIM Monkey logo style
            double s = size / 32.0;
            var fill    = new SolidColorBrush(Colors.White);
            var pen     = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(1, 1.5*s));
            var linePen = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(0.8, 1.2*s));

            // Handle — U shape above lid
            dc.DrawLine(pen, new Point(13*s, 8*s), new Point(13*s, 5*s));
            dc.DrawLine(pen, new Point(13*s, 5*s), new Point(19*s, 5*s));
            dc.DrawLine(pen, new Point(19*s, 5*s), new Point(19*s, 8*s));

            // Lid
            dc.DrawRoundedRectangle(fill, pen, new Rect(5*s, 8*s, 22*s, 3*s), 1*s, 1*s);

            // Body — slight taper toward bottom
            var bf = new PathFigure { StartPoint = new Point(8*s, 11*s) };
            bf.Segments.Add(new LineSegment(new Point(24*s, 11*s), true));
            bf.Segments.Add(new LineSegment(new Point(23*s, 29*s), true));
            bf.Segments.Add(new LineSegment(new Point(9*s,  29*s), true));
            bf.IsClosed = true;
            dc.DrawGeometry(fill, pen, new PathGeometry(new[] { bf }));

            // Three vertical lines inside body
            dc.DrawLine(linePen, new Point(13*s, 14*s), new Point(12.5*s, 26*s));
            dc.DrawLine(linePen, new Point(16*s,  14*s), new Point(16*s,   26*s));
            dc.DrawLine(linePen, new Point(19*s,  14*s), new Point(19.5*s, 26*s));
        }

        private void DrawSkillsIcon(DrawingContext dc, int size)
        {
            // Document with horizontal list lines + lightning bolt — flat white BIM Monkey style
            double s    = size / 32.0;
            var fill    = new SolidColorBrush(Colors.White);
            var dark    = new SolidColorBrush(Color.FromRgb(60, 60, 60));
            var pen     = new Pen(dark, Math.Max(1, 1.5 * s));
            var linePen = new Pen(dark, Math.Max(1, 1.2 * s));

            // Doc body
            double x = 5 * s, y = 3 * s, w = 16 * s, h = 24 * s, fold = 5 * s;
            var body = new Rect(x, y + fold, w, h - fold);
            dc.DrawRectangle(fill, pen, body);

            // Folded corner polygon
            var corner = new StreamGeometry();
            using (var ctx = corner.Open())
            {
                ctx.BeginFigure(new Point(x, y + fold), true, true);
                ctx.LineTo(new Point(x + fold, y), true, false);
                ctx.LineTo(new Point(x + w, y), true, false);
                ctx.LineTo(new Point(x + w, y + fold), true, false);
            }
            dc.DrawGeometry(fill, pen, corner);
            dc.DrawLine(pen, new Point(x, y + fold), new Point(x + fold, y));

            // List lines
            double lx1 = x + 2.5 * s, lx2 = x + w - 2 * s, ly1 = y + fold + 4 * s;
            dc.DrawLine(linePen, new Point(lx1, ly1),            new Point(lx2, ly1));
            dc.DrawLine(linePen, new Point(lx1, ly1 + 4 * s),    new Point(lx2, ly1 + 4 * s));
            dc.DrawLine(linePen, new Point(lx1, ly1 + 8 * s),    new Point(lx1 + (lx2 - lx1) * 0.6, ly1 + 8 * s));

            // Lightning bolt (bottom-right overlay)
            double bx = x + w - 1 * s, by = y + h + 1 * s, bs = 10 * s;
            var bolt = new StreamGeometry();
            using (var ctx = bolt.Open())
            {
                ctx.BeginFigure(new Point(bx - bs * 0.55, by - bs),      true, true);
                ctx.LineTo(new Point(bx - bs * 0.10, by - bs * 0.42),    true, false);
                ctx.LineTo(new Point(bx - bs * 0.30, by - bs * 0.42),    true, false);
                ctx.LineTo(new Point(bx,              by),                true, false);
                ctx.LineTo(new Point(bx - bs * 0.45, by - bs * 0.55),    true, false);
                ctx.LineTo(new Point(bx - bs * 0.25, by - bs * 0.55),    true, false);
            }
            dc.DrawGeometry(dark, null, bolt);
        }

        private void DrawTemplateIcon(DrawingContext dc, int size)
        {
            // A sheet with a folded corner, two rule lines and a small star: white fill, mid-grey outline like the wand
            double s       = size / 32.0;
            var fill       = new SolidColorBrush(Colors.White);
            var grey       = new SolidColorBrush(Color.FromRgb(120, 120, 120));
            var outlinePen = new Pen(grey, Math.Max(1, 1.4 * s)) { LineJoin = PenLineJoin.Round };

            var page = new StreamGeometry();
            using (var ctx = page.Open())
            {
                ctx.BeginFigure(new Point(6 * s, 3 * s), true, true);
                ctx.LineTo(new Point(19 * s, 3 * s), true, false);
                ctx.LineTo(new Point(25 * s, 9 * s), true, false);
                ctx.LineTo(new Point(25 * s, 29 * s), true, false);
                ctx.LineTo(new Point(6 * s, 29 * s), true, false);
            }
            dc.DrawGeometry(fill, outlinePen, page);

            var fold = new StreamGeometry();
            using (var ctx = fold.Open())
            {
                ctx.BeginFigure(new Point(19 * s, 3 * s), false, false);
                ctx.LineTo(new Point(19 * s, 9 * s), true, false);
                ctx.LineTo(new Point(25 * s, 9 * s), true, false);
            }
            dc.DrawGeometry(null, outlinePen, fold);

            dc.DrawLine(outlinePen, new Point(10 * s, 14 * s), new Point(21 * s, 14 * s));
            dc.DrawLine(outlinePen, new Point(10 * s, 19 * s), new Point(17 * s, 19 * s));
            DrawFourPointStar(dc, fill, outlinePen, 20.5 * s, 23.5 * s, 5.5 * s, 2.0 * s);
        }

        private void DrawWandIcon(DrawingContext dc, int size)
        {
            // Diagonal magic wand (lower-left to upper-right), white handle and white four-point
            // stars with a mid-grey outline, so it reads on the light ribbon like the other icons
            double s       = size / 32.0;
            var fill       = new SolidColorBrush(Colors.White);
            var grey       = new SolidColorBrush(Color.FromRgb(120, 120, 120));
            var outlinePen = new Pen(grey, Math.Max(1, 1.4 * s)) { LineJoin = PenLineJoin.Round };

            // Handle: a rotated rectangle from (4,28) to (17.5,14.5); offsets are along the
            // normal (1,1)/sqrt2 so the width is across the handle, not along it
            double w  = 2.4 * s;                 // half-width across the handle
            double nx = 0.7071 * w, ny = 0.7071 * w;
            var shaft = new StreamGeometry();
            using (var ctx = shaft.Open())
            {
                ctx.BeginFigure(new Point(4 * s + nx, 28 * s + ny), true, true);
                ctx.LineTo(new Point(17.5 * s + nx, 14.5 * s + ny), true, false);
                ctx.LineTo(new Point(17.5 * s - nx, 14.5 * s - ny), true, false);
                ctx.LineTo(new Point(4 * s - nx, 28 * s - ny), true, false);
            }
            dc.DrawGeometry(fill, outlinePen, shaft);

            // Stars: big one at the tip, two small sparkles
            DrawFourPointStar(dc, fill, outlinePen, 22.5 * s, 9.5 * s, 8.5 * s, 3.0 * s);
            DrawFourPointStar(dc, fill, outlinePen, 8.5 * s, 8.5 * s, 4.2 * s, 1.5 * s);
            DrawFourPointStar(dc, fill, outlinePen, 26.5 * s, 23 * s, 3.6 * s, 1.3 * s);
        }

        private static void DrawFourPointStar(DrawingContext dc, Brush fill, Pen pen, double cx, double cy, double outer, double inner)
        {
            var star = new StreamGeometry();
            using (var ctx = star.Open())
            {
                ctx.BeginFigure(new Point(cx, cy - outer), true, true);
                ctx.LineTo(new Point(cx + inner, cy - inner), true, false);
                ctx.LineTo(new Point(cx + outer, cy), true, false);
                ctx.LineTo(new Point(cx + inner, cy + inner), true, false);
                ctx.LineTo(new Point(cx, cy + outer), true, false);
                ctx.LineTo(new Point(cx - inner, cy + inner), true, false);
                ctx.LineTo(new Point(cx - outer, cy), true, false);
                ctx.LineTo(new Point(cx - inner, cy - inner), true, false);
            }
            dc.DrawGeometry(fill, pen, star);
        }

        private void DrawScriptsIcon(DrawingContext dc, int size)
        {
            // Three code lines (left) + right-pointing play triangle (right) — "run a script"
            double s       = size / 32.0;
            var fill       = new SolidColorBrush(Colors.White);
            var dark       = new SolidColorBrush(Color.FromRgb(60, 60, 60));
            var outlinePen = new Pen(dark, Math.Max(1, 1.5 * s));
            var linePen    = new Pen(dark, Math.Max(1, 1.8 * s))
                { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };

            // Play triangle — right-pointing, right half of canvas
            double tx = 17 * s, ty = 6 * s, tw = 11 * s, th = 20 * s;
            var tri = new StreamGeometry();
            using (var ctx = tri.Open())
            {
                ctx.BeginFigure(new Point(tx, ty),             true, true);
                ctx.LineTo(new Point(tx + tw, ty + th * 0.5), true, false);
                ctx.LineTo(new Point(tx, ty + th),             true, false);
            }
            dc.DrawGeometry(fill, outlinePen, tri);

            // Three code lines — left half of canvas
            double lx1 = 4 * s, lx2 = 13 * s;
            dc.DrawLine(linePen, new Point(lx1, 9 * s),  new Point(lx2, 9 * s));
            dc.DrawLine(linePen, new Point(lx1, 16 * s), new Point(lx2, 16 * s));
            dc.DrawLine(linePen, new Point(lx1, 23 * s), new Point(lx1 + (lx2 - lx1) * 0.65, 23 * s));
        }

        private void DrawModelCheckIcon(DrawingContext dc, int size)
        {
            // Flat white clipboard with checkmark — BIM Monkey logo style
            double s    = size / 32.0;
            var fill    = new SolidColorBrush(Colors.White);
            var pen     = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(1, 1.5*s));
            var linePen = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(0.7, 1.1*s));
            var checkPen = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(1, 2*s))
                { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };

            // Clipboard body
            dc.DrawRoundedRectangle(fill, pen, new Rect(5*s, 6*s, 22*s, 24*s), 1.5*s, 1.5*s);

            // Clip tab (centered at top)
            dc.DrawRoundedRectangle(fill, pen, new Rect(11*s, 3*s, 10*s, 5*s), 1*s, 1*s);

            // Three text lines across the body
            dc.DrawLine(linePen, new Point(9*s,  13*s), new Point(20*s, 13*s));
            dc.DrawLine(linePen, new Point(9*s,  17*s), new Point(20*s, 17*s));
            dc.DrawLine(linePen, new Point(9*s,  21*s), new Point(16*s, 21*s));

            // Checkmark (bottom-right)
            dc.DrawLine(checkPen, new Point(17*s, 24*s), new Point(20*s, 27*s));
            dc.DrawLine(checkPen, new Point(20*s, 27*s), new Point(26*s, 19*s));
        }

        private void DrawVicinityMapIcon(DrawingContext dc, int size)
        {
            // Street grid with site crosshair — flat white fill + dark outline, BIM Monkey style
            double s    = size / 32.0;
            var fill    = new SolidColorBrush(Colors.White);
            var pen     = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(1, 1.5 * s));
            var gridPen = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(0.7, 1.0 * s));
            var sitePen = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(1, 2.0 * s))
                { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };

            // Map bounding box
            dc.DrawRectangle(fill, pen, new Rect(2 * s, 2 * s, 28 * s, 28 * s));

            // Horizontal streets
            dc.DrawLine(gridPen, new Point(2 * s,  9 * s), new Point(30 * s,  9 * s));
            dc.DrawLine(gridPen, new Point(2 * s, 16 * s), new Point(30 * s, 16 * s));
            dc.DrawLine(gridPen, new Point(2 * s, 23 * s), new Point(30 * s, 23 * s));

            // Vertical streets
            dc.DrawLine(gridPen, new Point( 9 * s, 2 * s), new Point( 9 * s, 30 * s));
            dc.DrawLine(gridPen, new Point(16 * s, 2 * s), new Point(16 * s, 30 * s));
            dc.DrawLine(gridPen, new Point(23 * s, 2 * s), new Point(23 * s, 30 * s));

            // Site crosshair at grid center (16,16)
            double arm = 3.5 * s, gap = 0.8 * s;
            dc.DrawLine(sitePen, new Point((16 - arm) * s, 16 * s), new Point((16 - gap) * s, 16 * s));
            dc.DrawLine(sitePen, new Point((16 + gap) * s, 16 * s), new Point((16 + arm) * s, 16 * s));
            dc.DrawLine(sitePen, new Point(16 * s, (16 - arm) * s), new Point(16 * s, (16 - gap) * s));
            dc.DrawLine(sitePen, new Point(16 * s, (16 + gap) * s), new Point(16 * s, (16 + arm) * s));
        }

        private void DrawComplianceIcon(DrawingContext dc, int size)
        {
            // Flat white checklist page with a bold check badge — BIM Monkey logo style
            double s = size / 32.0;
            var fill    = new SolidColorBrush(Colors.White);
            var pen     = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(1, 1.5*s));
            var linePen = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(0.7, 1.1*s));

            // Page body (left 2/3 of icon — leaves room for badge)
            double dm = 3*s, dw = 17*s, dh = 26*s, fold = 5*s;
            var pagePath = new StreamGeometry();
            using (var ctx = pagePath.Open())
            {
                ctx.BeginFigure(new Point(dm, dm), true, true);
                ctx.LineTo(new Point(dm+dw-fold, dm), true, false);
                ctx.LineTo(new Point(dm+dw, dm+fold), true, false);
                ctx.LineTo(new Point(dm+dw, dm+dh), true, false);
                ctx.LineTo(new Point(dm, dm+dh), true, false);
            }
            dc.DrawGeometry(fill, pen, pagePath);

            // Fold crease
            var foldPath = new StreamGeometry();
            using (var ctx = foldPath.Open())
            {
                ctx.BeginFigure(new Point(dm+dw-fold, dm), false, false);
                ctx.LineTo(new Point(dm+dw-fold, dm+fold), true, false);
                ctx.LineTo(new Point(dm+dw, dm+fold), true, false);
            }
            dc.DrawGeometry(null, pen, foldPath);

            // Three short text lines
            dc.DrawLine(linePen, new Point(6*s, 10*s), new Point(15*s, 10*s));
            dc.DrawLine(linePen, new Point(6*s, 14*s), new Point(15*s, 14*s));
            dc.DrawLine(linePen, new Point(6*s, 18*s), new Point(12*s, 18*s));

            // Bold check badge — circle with checkmark, bottom-right of icon
            double bx = 23*s, by = 23*s, br = 7*s;
            dc.DrawEllipse(fill, pen, new Point(bx, by), br, br);
            var checkPen = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(1.5, 2.5*s))
                { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
            dc.DrawLine(checkPen, new Point(19*s, 23*s), new Point(22*s, 26*s));
            dc.DrawLine(checkPen, new Point(22*s, 26*s), new Point(27*s, 19.5*s));
        }

        private void DrawQuickModeIcon(DrawingContext dc, int size)
        {
            // Lightning bolt — flat white fill + dark outline, matches BIM Monkey icon style
            double s = size / 32.0;
            var fill = new SolidColorBrush(Colors.White);
            var pen  = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(1, size * 0.04))
                { LineJoin = PenLineJoin.Round };

            var figure = new PathFigure { StartPoint = new Point(18 * s, 3 * s) };
            figure.Segments.Add(new LineSegment(new Point(8  * s, 18 * s), true));
            figure.Segments.Add(new LineSegment(new Point(15 * s, 18 * s), true));
            figure.Segments.Add(new LineSegment(new Point(14 * s, 29 * s), true));
            figure.Segments.Add(new LineSegment(new Point(24 * s, 14 * s), true));
            figure.Segments.Add(new LineSegment(new Point(17 * s, 14 * s), true));
            figure.IsClosed = true;

            var geometry = new PathGeometry();
            geometry.Figures.Add(figure);
            dc.DrawGeometry(fill, pen, geometry);
        }

        private void DrawStartGenIcon(DrawingContext dc, int size)
        {
            // Classic 🚀-style rocket — 45° diagonal, nose upper-right, flame lower-left
            // White 3D body (Architecture-tab style) with orange flame
            double s = size / 32.0;
            var fill = new SolidColorBrush(Colors.White);
            var pen  = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(1, 1.5*s));

            // Scale 15% larger then rotate 45° clockwise — nose upper-right, flame lower-left
            double cx = 16*s, cy = 16*s;
            var tg = new TransformGroup();
            tg.Children.Add(new ScaleTransform(1.15, 1.15, cx, cy));
            tg.Children.Add(new RotateTransform(45, cx, cy));
            dc.PushTransform(tg);

            // ── Nose cone ──
            var nf = new PathFigure { StartPoint = new Point(11*s, 14*s) };
            nf.Segments.Add(new LineSegment(new Point(16*s,  7*s), true));
            nf.Segments.Add(new LineSegment(new Point(21*s, 14*s), true));
            nf.IsClosed = true;
            dc.DrawGeometry(fill, pen, new PathGeometry(new[] { nf }));

            // ── Left fin ──
            var lf = new PathFigure { StartPoint = new Point(11*s, 18*s) };
            lf.Segments.Add(new LineSegment(new Point(5*s, 27*s), true));
            lf.Segments.Add(new LineSegment(new Point(11*s, 24*s), true));
            lf.IsClosed = true;
            dc.DrawGeometry(fill, pen, new PathGeometry(new[] { lf }));

            // ── Right fin ──
            var rf = new PathFigure { StartPoint = new Point(21*s, 18*s) };
            rf.Segments.Add(new LineSegment(new Point(27*s, 27*s), true));
            rf.Segments.Add(new LineSegment(new Point(21*s, 24*s), true));
            rf.IsClosed = true;
            dc.DrawGeometry(fill, pen, new PathGeometry(new[] { rf }));

            // ── Body (drawn over fin tops and nose base) ──
            dc.DrawRoundedRectangle(fill, pen, new Rect(11*s, 12*s, 10*s, 12*s), 2*s, 2*s);

            // ── Window (porthole) ──
            dc.DrawEllipse(fill, pen, new Point(16*s, 17*s), 2*s, 2*s);

            // ── Flame — teardrop, white 3D consistent ──
            var ff = new PathFigure { StartPoint = new Point(12*s, 24*s) };
            ff.Segments.Add(new QuadraticBezierSegment(new Point(11*s, 27*s), new Point(16*s, 30*s), true));
            ff.Segments.Add(new QuadraticBezierSegment(new Point(21*s, 27*s), new Point(20*s, 24*s), true));
            ff.IsClosed = true;
            // flame shadow already drawn above in fs block
            dc.DrawGeometry(fill, pen, new PathGeometry(new[] { ff }));

            dc.Pop();
        }

        private void DrawStopGenIcon(DrawingContext dc, int size)
        {
            // Flat white rounded stop square — BIM Monkey logo style
            double m = size * 0.18, r = size * 0.08;
            var fill = new SolidColorBrush(Colors.White);
            var pen  = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(1, size * 0.04));
            dc.DrawRoundedRectangle(fill, pen, new Rect(m, m, size-2*m, size-2*m), r, r);
        }

        private void DrawSiteClimateIcon(DrawingContext dc, int size)
        {
            // Sun peeking above a cloud — flat white fill + dark outline
            double s   = size / 32.0;
            var fill   = new SolidColorBrush(Colors.White);
            var pen    = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(1, 1.5 * s));
            var rayPen = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(0.8, 1.1 * s))
                { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };

            double cx = 16 * s, cy = 11 * s;

            // Sun disk
            dc.DrawEllipse(fill, pen, new Point(cx, cy), 4.5 * s, 4.5 * s);

            // Sun rays — top + diagonals + sides
            dc.DrawLine(rayPen, new Point(cx,          cy - 6.5*s), new Point(cx,          cy - 9*s));
            dc.DrawLine(rayPen, new Point(cx + 4.6*s,  cy - 4.6*s), new Point(cx + 6.4*s,  cy - 6.4*s));
            dc.DrawLine(rayPen, new Point(cx - 4.6*s,  cy - 4.6*s), new Point(cx - 6.4*s,  cy - 6.4*s));
            dc.DrawLine(rayPen, new Point(cx - 6.5*s,  cy),          new Point(cx - 9*s,    cy));
            dc.DrawLine(rayPen, new Point(cx + 6.5*s,  cy),          new Point(cx + 9*s,    cy));

            // Cloud body — bumpy top, flat bottom, drawn over lower half of sun
            var cloud = new StreamGeometry();
            using (var ctx = cloud.Open())
            {
                ctx.BeginFigure(new Point(4*s, 26*s), true, true);
                ctx.LineTo(new Point(28*s, 26*s), true, false);
                ctx.ArcTo(new Point(25*s, 19*s), new Size(3.5*s, 3.5*s), 0, false, SweepDirection.Counterclockwise, true, false);
                ctx.ArcTo(new Point(19*s, 17*s), new Size(4*s, 4*s),     0, false, SweepDirection.Counterclockwise, true, false);
                ctx.ArcTo(new Point(13*s, 18*s), new Size(3.5*s, 3.5*s), 0, false, SweepDirection.Counterclockwise, true, false);
                ctx.ArcTo(new Point(7*s,  21*s), new Size(4*s, 4*s),     0, false, SweepDirection.Counterclockwise, true, false);
                ctx.ArcTo(new Point(4*s,  26*s), new Size(3*s, 3*s),     0, false, SweepDirection.Counterclockwise, true, false);
            }
            dc.DrawGeometry(fill, pen, cloud);
        }

        private void DrawZoningIcon(DrawingContext dc, int size)
        {
            // Lot boundary rectangle with inset setback rectangle and corner pin
            double s    = size / 32.0;
            var fill    = new SolidColorBrush(Colors.White);
            var pen     = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(1, 1.5 * s));
            var dashPen = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(0.7, 1.0 * s))
                { DashStyle = new DashStyle(new double[] { 3, 2 }, 0) };

            // Outer lot boundary
            dc.DrawRectangle(fill, pen, new Rect(2*s, 2*s, 28*s, 28*s));

            // Inner setback dashed rectangle
            dc.DrawRectangle(null, dashPen, new Rect(7*s, 7*s, 18*s, 18*s));

            // Building footprint (solid small rect, centered)
            dc.DrawRectangle(fill, pen, new Rect(11*s, 11*s, 10*s, 10*s));

            // Corner marker — two short tick lines at top-left corner of setback rect
            dc.DrawLine(pen, new Point(7*s, 4*s), new Point(7*s, 7*s));
            dc.DrawLine(pen, new Point(4*s, 7*s), new Point(7*s, 7*s));
        }

        private void DrawDigitizeIcon(DrawingContext dc, int size)
        {
            // Building polygon with vertex dots — flat white fill + dark outline
            double s   = size / 32.0;
            var fill   = new SolidColorBrush(Colors.White);
            var pen    = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(1, 1.5 * s));
            var dotPen = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(0.7, 1.0 * s));

            // L-shaped footprint polygon (6 points)
            var pts = new Point[]
            {
                new Point( 4*s, 28*s),
                new Point( 4*s,  6*s),
                new Point(20*s,  6*s),
                new Point(20*s, 16*s),
                new Point(28*s, 16*s),
                new Point(28*s, 28*s),
            };
            var fig = new PathFigure { StartPoint = pts[0], IsClosed = true };
            for (int i = 1; i < pts.Length; i++) fig.Segments.Add(new LineSegment(pts[i], true));
            var geo = new PathGeometry(new[] { fig });
            dc.DrawGeometry(fill, pen, geo);

            // Vertex dots
            double r = 2.0 * s;
            foreach (var p in pts) dc.DrawEllipse(fill, dotPen, p, r, r);
        }

        private void DrawParcelIcon(DrawingContext dc, int size)
        {
            // Land parcel: rectangle with diagonal hatch lines — flat white + dark outline
            double s    = size / 32.0;
            var fill    = new SolidColorBrush(Colors.White);
            var pen     = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(1, 1.5 * s));
            var hatchPen = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(0.6, 0.9 * s));

            // Parcel boundary
            dc.DrawRectangle(fill, pen, new Rect(3*s, 5*s, 26*s, 22*s));

            // Diagonal hatch lines inside the parcel
            for (double offset = 0; offset <= 32; offset += 6)
            {
                var x1 = 3*s + offset*s; var y1 = 5*s;
                var x2 = 3*s;            var y2 = 5*s + offset*s;
                // Clip to rect bounds
                if (x1 > 29*s) { var d = x1 - 29*s; x1 = 29*s; y1 += d; }
                if (y2 > 27*s) { var d = y2 - 27*s; y2 = 27*s; x2 += d; }
                if (y1 > 27*s || x2 > 29*s) continue;
                dc.DrawLine(hatchPen, new Point(x1, y1), new Point(x2, y2));
            }

            // Pin / location marker at top-center
            double px = 16*s, pyr = 7*s, pbr = 3.5*s;
            dc.DrawEllipse(fill, pen, new Point(px, pyr), pbr, pbr);
            var pinFig = new PathFigure { StartPoint = new Point(px - pbr, pyr) };
            pinFig.Segments.Add(new ArcSegment(new Point(px + pbr, pyr), new Size(pbr, pbr), 0, false, SweepDirection.Clockwise, true));
            pinFig.Segments.Add(new LineSegment(new Point(px, pyr + 5*s), true));
            pinFig.IsClosed = true;
            dc.DrawGeometry(fill, pen, new PathGeometry(new[] { pinFig }));

            // Area label line at bottom
            dc.DrawLine(pen, new Point(7*s, 23*s), new Point(25*s, 23*s));
        }

        private void DrawPermitIcon(DrawingContext dc, int size)
        {
            // Document with stamp circle — flat white + dark outline
            double s    = size / 32.0;
            var fill    = new SolidColorBrush(Colors.White);
            var pen     = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(1, 1.5 * s));
            var linePen = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(0.7, 1.1 * s));

            double dm = 3*s, dw = 17*s, dh = 26*s, fold = 5*s;
            var pagePath = new StreamGeometry();
            using (var ctx = pagePath.Open())
            {
                ctx.BeginFigure(new Point(dm, dm), true, true);
                ctx.LineTo(new Point(dm+dw-fold, dm), true, false);
                ctx.LineTo(new Point(dm+dw, dm+fold), true, false);
                ctx.LineTo(new Point(dm+dw, dm+dh), true, false);
                ctx.LineTo(new Point(dm, dm+dh), true, false);
            }
            dc.DrawGeometry(fill, pen, pagePath);

            var foldPath = new StreamGeometry();
            using (var ctx = foldPath.Open())
            {
                ctx.BeginFigure(new Point(dm+dw-fold, dm), false, false);
                ctx.LineTo(new Point(dm+dw-fold, dm+fold), true, false);
                ctx.LineTo(new Point(dm+dw, dm+fold), true, false);
            }
            dc.DrawGeometry(null, pen, foldPath);

            // Text lines
            dc.DrawLine(linePen, new Point(6*s, 10*s), new Point(15*s, 10*s));
            dc.DrawLine(linePen, new Point(6*s, 14*s), new Point(14*s, 14*s));

            // Approved stamp circle (bottom-right)
            double bx = 23*s, by = 22*s, br = 7*s;
            dc.DrawEllipse(fill, pen, new Point(bx, by), br, br);
            // Inner dashed ring
            var dashPen = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(0.5, 0.8*s))
                { DashStyle = new DashStyle(new double[] { 2, 1.5 }, 0) };
            dc.DrawEllipse(null, dashPen, new Point(bx, by), br - 1.5*s, br - 1.5*s);
            // Checkmark inside stamp
            var checkPen = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(1, 2*s))
                { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
            dc.DrawLine(checkPen, new Point(19.5*s, 22*s), new Point(22.5*s, 25*s));
            dc.DrawLine(checkPen, new Point(22.5*s, 25*s), new Point(26.5*s, 18.5*s));
        }

        private void DrawOccupancyIcon(DrawingContext dc, int size)
        {
            // Exit sign style: person striding through open doorway — white fill, grey outline
            double s    = size / 32.0;
            var white   = new SolidColorBrush(Colors.White);
            var outline = new Pen(new SolidColorBrush(Color.FromRgb(90, 90, 90)), Math.Max(0.8, 1.2 * s));
            var limb    = new Pen(new SolidColorBrush(Colors.White), Math.Max(1.0, 1.8 * s))
                { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };

            // Door frame: left jamb + header
            dc.DrawRectangle(white, outline, new Rect(2 * s, 3 * s, 4 * s, 27 * s));
            dc.DrawRectangle(white, outline, new Rect(2 * s, 3 * s, 20 * s, 3.5 * s));

            // Open door panel: trapezoid hinged at right, swung open
            var door = new PathFigure { IsClosed = true, StartPoint = new Point(21 * s, 3.5 * s) };
            door.Segments.Add(new LineSegment(new Point(30 * s, 5 * s),   true));
            door.Segments.Add(new LineSegment(new Point(29 * s, 30 * s),  true));
            door.Segments.Add(new LineSegment(new Point(21 * s, 30 * s),  true));
            dc.DrawGeometry(white, outline, new PathGeometry(new[] { door }));

            // Figure striding through opening
            dc.DrawEllipse(white, outline, new Point(12 * s, 10.5 * s), 2.8 * s, 2.8 * s);
            dc.DrawLine(limb, new Point(12 * s, 13.5 * s), new Point(13 * s, 21 * s));
            dc.DrawLine(limb, new Point(13 * s, 21 * s),   new Point(17 * s, 30 * s));
            dc.DrawLine(limb, new Point(13 * s, 21 * s),   new Point(8  * s, 30 * s));
            dc.DrawLine(limb, new Point(12 * s, 15.5 * s), new Point(21 * s, 19 * s));
            dc.DrawLine(limb, new Point(12 * s, 15.5 * s), new Point(7  * s, 17.5 * s));
        }

        private void DrawEC3Icon(DrawingContext dc, int size)
        {
            // Leaf inside a circle — flat white + dark outline (environmental/green theme)
            double s    = size / 32.0;
            var fill    = new SolidColorBrush(Colors.White);
            var pen     = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(1, 1.5 * s));
            var leafPen = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(0.8, 1.2 * s))
                { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };

            // Circle border
            dc.DrawEllipse(fill, pen, new Point(16*s, 16*s), 13*s, 13*s);

            // Leaf shape
            var leaf = new StreamGeometry();
            using (var ctx = leaf.Open())
            {
                ctx.BeginFigure(new Point(16*s, 25*s), true, true);
                ctx.BezierTo(new Point(8*s, 22*s), new Point(8*s, 10*s), new Point(16*s, 8*s), true, false);
                ctx.BezierTo(new Point(24*s, 10*s), new Point(24*s, 22*s), new Point(16*s, 25*s), true, false);
            }
            dc.DrawGeometry(fill, pen, leaf);

            // Center vein
            dc.DrawLine(leafPen, new Point(16*s, 25*s), new Point(16*s, 8*s));
            // Side veins
            dc.DrawLine(leafPen, new Point(16*s, 14*s), new Point(20*s, 12*s));
            dc.DrawLine(leafPen, new Point(16*s, 18*s), new Point(20*s, 16*s));
            dc.DrawLine(leafPen, new Point(16*s, 14*s), new Point(12*s, 12*s));
            dc.DrawLine(leafPen, new Point(16*s, 18*s), new Point(12*s, 16*s));
        }

        private void DrawProductDataIcon(DrawingContext dc, int size)
        {
            // Isometric box with spec label lines on front face — flat white fill + dark outline
            double s    = size / 32.0;
            var fill    = new SolidColorBrush(Colors.White);
            var pen     = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(1, 1.5 * s));
            var linePen = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(0.7, 1.1 * s));

            // Front face
            dc.DrawRectangle(fill, pen, new Rect(3*s, 10*s, 19*s, 19*s));

            // Top face
            var topFace = new PathFigure { StartPoint = new Point(3*s, 10*s) };
            topFace.Segments.Add(new LineSegment(new Point(11*s, 4*s),  true));
            topFace.Segments.Add(new LineSegment(new Point(29*s, 4*s),  true));
            topFace.Segments.Add(new LineSegment(new Point(22*s, 10*s), true));
            topFace.IsClosed = true;
            dc.DrawGeometry(fill, pen, new PathGeometry(new[] { topFace }));

            // Right side face
            var sideFace = new PathFigure { StartPoint = new Point(22*s, 10*s) };
            sideFace.Segments.Add(new LineSegment(new Point(29*s,  4*s), true));
            sideFace.Segments.Add(new LineSegment(new Point(29*s, 23*s), true));
            sideFace.Segments.Add(new LineSegment(new Point(22*s, 29*s), true));
            sideFace.IsClosed = true;
            dc.DrawGeometry(fill, pen, new PathGeometry(new[] { sideFace }));

            // Spec label lines on front face
            dc.DrawLine(linePen, new Point(6*s, 16*s), new Point(19*s, 16*s));
            dc.DrawLine(linePen, new Point(6*s, 20*s), new Point(17*s, 20*s));
            dc.DrawLine(linePen, new Point(6*s, 24*s), new Point(13*s, 24*s));
        }

        // Dialog handling event
        private void OnDialogBoxShowing(object sender, DialogBoxShowingEventArgs e)
        {
            try
            {
                var record = new DialogRecord
                {
                    Timestamp = DateTime.Now,
                    DialogId = e.DialogId
                };

                // Handle TaskDialog
                if (e is TaskDialogShowingEventArgs taskArgs)
                {
                    record.Message = taskArgs.Message;

                    // Log the dialog
                    Log.Information($"TaskDialog shown: {taskArgs.DialogId} - {taskArgs.Message}");

                    if (_autoHandleDialogs)
                    {
                        // Override with default result
                        taskArgs.OverrideResult(_defaultDialogResult);
                        record.ResultClicked = _defaultDialogResult;
                        record.ResultName = _defaultDialogResult == 1 ? "OK/Yes" :
                                           (_defaultDialogResult == 2 ? "No" : "Cancel");

                        Log.Information($"Auto-handled TaskDialog with result: {record.ResultName}");
                    }
                }
                // Handle standard MessageBox dialogs
                else if (e is MessageBoxShowingEventArgs msgArgs)
                {
                    record.Message = msgArgs.Message;

                    Log.Information($"MessageBox shown: {msgArgs.DialogId} - {msgArgs.Message}");

                    if (_autoHandleDialogs)
                    {
                        // Override with default result
                        msgArgs.OverrideResult(_defaultDialogResult);
                        record.ResultClicked = _defaultDialogResult;
                        record.ResultName = _defaultDialogResult == 1 ? "OK/Yes" :
                                           (_defaultDialogResult == 2 ? "No" : "Cancel");

                        Log.Information($"Auto-handled MessageBox with result: {record.ResultName}");
                    }
                }
                else
                {
                    // Generic dialog
                    record.Message = "Unknown dialog type";
                    Log.Information($"Generic dialog shown: {e.DialogId}");

                    // DocWarnDialog appears during transaction commits with overlap/join warnings.
                    // Only override when a transaction is active — the same dialog ID fires during
                    // model loads/upgrades where result 1 means Cancel, not OK, causing "Load Cancelled".
                    if (e.DialogId == "Dialog_Revit_DocWarnDialog")
                    {
                        var activeDoc = _uiApplication?.ActiveUIDocument?.Document;
                        bool inTransaction = activeDoc != null && activeDoc.IsModifiable;
                        if (inTransaction)
                        {
                            e.OverrideResult(1);
                            record.ResultClicked = 1;
                            record.ResultName = "OK (auto)";
                            Log.Information("Auto-dismissed Dialog_Revit_DocWarnDialog with OK to allow commit");
                        }
                        else
                        {
                            Log.Information("Dialog_Revit_DocWarnDialog shown outside transaction — skipping auto-dismiss");
                        }
                    }
                    else if (_autoHandleDialogs)
                    {
                        e.OverrideResult(_defaultDialogResult);
                        record.ResultClicked = _defaultDialogResult;
                        record.ResultName = "Auto-handled";
                    }
                }

                // Store in history
                lock (_dialogLock)
                {
                    _dialogHistory.Add(record);
                    // Keep only last 100 dialogs
                    if (_dialogHistory.Count > 100)
                    {
                        _dialogHistory.RemoveAt(0);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error handling dialog");
            }
        }

        public Result OnShutdown(UIControlledApplication application)
        {
            try
            {
                // Unsubscribe from events
                application.DialogBoxShowing -= OnDialogBoxShowing;

                // 2026-11-13: say the hook began before anything that can hang (observer flushes, pipe stop), so a
                // missing shutdown record at the next startup means Revit never reached OnShutdown at all.
                try { RevitMCPBridge.Update.UpdateService.Instance.MarkShutdownBegun(); } catch { }

                // Shutdown ChangeTracker
                try
                {
                    ChangeTracker.Instance.Shutdown();
                    Log.Information("ChangeTracker shutdown");
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Error shutting down ChangeTracker");
                }

                // Flush and shutdown WorkflowObserver
                try
                {
                    WorkflowObserver.Instance.Shutdown();
                    Log.Information("WorkflowObserver shutdown — observations flushed");
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "WorkflowObserver shutdown error (non-fatal)");
                }

                if (_mcpServer != null)
                {
                    _mcpServer.Stop();
                    Log.Information("MCP Server stopped");
                }

                // --- auto-update: the last Revit out launches the re-verified, staged installer (§3.4, R4/R6) ---
                try
                {
                    RevitMCPBridge.Update.UpdateService.Instance.StopPeriodicChecks();
                    var updateLaunch = RevitMCPBridge.Update.UpdateService.Instance.TryLaunchPendingOnShutdown();
                    Log.Information("[Update] shutdown hook: {Result}", updateLaunch);
                }
                catch (Exception updEx)
                {
                    Log.Warning(updEx, "[Update] shutdown hook failed (non-fatal)");
                }
                // --- end auto-update ---

                Log.Information("MCP Bridge shutdown complete");
                Log.CloseAndFlush();
                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                Autodesk.Revit.UI.TaskDialog.Show("MCP Bridge Error", $"Error during shutdown: {ex.Message}");
                return Result.Failed;
            }
        }
        
        internal static MCPServer GetServer()
        {
            return _mcpServer;
        }
        
        internal static void SetServer(MCPServer server)
        {
            _mcpServer = server;
        }
        
        internal static UIApplication GetUIApplication()
        {
            return _uiApplication;
        }

        internal static MCPRequestHandler GetRequestHandler()
        {
            return _requestHandler;
        }

        internal static ExternalEvent GetExternalEvent()
        {
            return _externalEvent;
        }

        internal static BackgroundJobHandler GetBackgroundJobHandler()
        {
            return _backgroundJobHandler;
        }

        internal static ExternalEvent GetBackgroundJobEvent()
        {
            return _backgroundJobEvent;
        }

        private void DrawOverlapFixIcon(DrawingContext dc, int size)
        {
            // Two offset rectangles (annotations) + green checkmark — flat white/dark style
            double s   = size / 32.0;
            var fill   = new SolidColorBrush(Colors.White);
            var pen    = new Pen(new SolidColorBrush(Color.FromRgb(75, 75, 75)), Math.Max(0.8, 1.3 * s));
            var green  = new SolidColorBrush(Color.FromRgb(72, 199, 89));
            var chkPen = new Pen(green, Math.Max(1.0, 1.8 * s))
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap   = PenLineCap.Round,
                LineJoin     = PenLineJoin.Round
            };

            // Left annotation rectangle
            dc.DrawRectangle(fill, pen, new Rect(2 * s, 10 * s, 13 * s, 9 * s));
            // Right annotation rectangle — slightly offset (would overlap at center)
            dc.DrawRectangle(fill, pen, new Rect(16 * s, 13 * s, 13 * s, 9 * s));

            // Green checkmark in upper-right quadrant
            dc.DrawLine(chkPen, new Point(19 * s, 6 * s), new Point(22 * s, 9 * s));
            dc.DrawLine(chkPen, new Point(22 * s, 9 * s), new Point(28 * s, 2 * s));
        }
    }
}
