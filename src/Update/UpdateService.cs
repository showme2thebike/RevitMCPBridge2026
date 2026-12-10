#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Serilog;

namespace RevitMCPBridge.Update
{
    /// <summary>Raised when a verified, newer release is available (or is already staged on disk).</summary>
    public sealed class UpdateOfferedEventArgs : EventArgs
    {
        public ReleaseManifest Manifest { get; }
        /// <summary>True when the running version is below the manifest's minSupportedVersion.</summary>
        public bool Required { get; }
        /// <summary>Presigned URL from the server; null when the installer is already staged.</summary>
        public string? DownloadUrl { get; }
        /// <summary>True when a verified installer for this version already sits in the updates folder.</summary>
        public bool AlreadyStaged { get; internal set; }
        /// <summary>True when the automatic background download ran and failed verification; the UI offers a manual retry.</summary>
        public bool AutoDownloadFailed { get; internal set; }
        /// <summary>With AutoDownloadFailed: the failure was the kind that clears by itself (the file was in use by another
        /// add-in fetching the same update, or the network dropped). The UI says so instead of "could not be verified".</summary>
        public bool AutoDownloadBusy { get; internal set; }
        /// <summary>True when the last Revit close skipped the install because another Revit.exe was still running (2026-11-13).</summary>
        public bool DeferredAtLastClose { get; internal set; }

        public UpdateOfferedEventArgs(ReleaseManifest manifest, bool required, string? downloadUrl, bool alreadyStaged)
        {
            Manifest = manifest; Required = required; DownloadUrl = downloadUrl; AlreadyStaged = alreadyStaged;
        }
    }

    /// <summary>Dependencies of <see cref="UpdateService"/>; the production defaults are set by <see cref="UpdateService.CreateProductionOptions"/>.</summary>
    public sealed class UpdateServiceOptions
    {
        public string ApiBase { get; set; } = "https://bimmonkey-production.up.railway.app";
        public Func<string?> ApiKeyProvider { get; set; } = () => null;
        public PluginVersion? Installed { get; set; }
        public string RevitYear { get; set; } = "2026";
        public string StateDirectory { get; set; } = UpdateState.DefaultDirectory;
        public string ReleasePublicKeyPem { get; set; } = UpdateService.RELEASE_PUBKEY;
        public Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;
        public HttpMessageHandler? HttpHandler { get; set; }
        /// <summary>(eventType, metadata) sink; production posts through TelemetryService.</summary>
        public Action<string, object?>? Telemetry { get; set; }
        // One hour (was six): a release should reach every open Revit the same working day. The check is
        // one small GET; the startup check is separate and always runs once.
        public TimeSpan PanelCheckInterval { get; set; } = TimeSpan.FromHours(1);
        /// <summary>
        /// Download and verify an offered release in the background as soon as it is offered, so the only
        /// user action left is closing Revit. Eric 2026-11-04: "why does the user even have to click download".
        /// The banner keeps a "Skip this version" control; required updates were never skippable.
        /// </summary>
        public bool AutoDownload { get; set; } = true;
        public TimeSpan CheckTimeout { get; set; } = TimeSpan.FromSeconds(10);
        /// <summary>Quiet retries of the background download after a failure that clears by itself (2026-12-09: two
        /// add-ins sharing one update folder reached for the same file in the same second; the retry 68 s later
        /// worked, but a banner had already told the user the update "could not be verified").</summary>
        public TimeSpan[] AutoDownloadRetryDelays { get; set; } = { TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(60) };
        /// <summary>
        /// 2026-11-11: a background check on a timer, independent of the chat pane. The pane-open check only fires
        /// when the Banana Chat button is clicked, so a pane left open all day never re-checked and the close
        /// installed a build that had been superseded hours earlier (Barrett, 1109 instead of 1110b).
        /// </summary>
        public TimeSpan PeriodicCheckInterval { get; set; } = TimeSpan.FromMinutes(61);
        /// <summary>
        /// Last-chance check at Revit shutdown: ask the server once more and, if something newer than the staged
        /// installer exists, download it within this budget so the close installs the newest build available.
        /// Zero disables it. Past the budget the staged build installs as before.
        /// </summary>
        public TimeSpan ShutdownCheckBudget { get; set; } = TimeSpan.FromSeconds(10);
        /// <summary>Starts the installer process (path, args). Tests capture it; the default is Process.Start.</summary>
        public Action<string, string>? LaunchInstaller { get; set; }
        /// <summary>Number of OTHER Revit.exe processes that block the install. Tests override it; takes precedence over <see cref="OtherRevitProcesses"/>.</summary>
        public Func<int>? OtherRevitCount { get; set; }
        /// <summary>
        /// The OTHER Revit.exe processes with enough detail to decide which ones block (2026-11-19). Tests override it;
        /// the default enumerates processes. Only processes with a main window count (<see cref="RevitProcessInfo.IsBlocking"/>).
        /// </summary>
        public Func<IReadOnlyList<RevitProcessInfo>>? OtherRevitProcesses { get; set; }
#if UPDATE_TESTS
        /// <summary>Test-only: lets DownloadAsync accept http://127.0.0.1 (HttpListener has no TLS).</summary>
        public bool AllowLoopbackHttp { get; set; }
#endif
    }

    /// <summary>
    /// One other Revit.exe seen at the install decision (2026-11-19). Barrett's closes on 11/17–11/18 all came back
    /// 'deferred' although he had no second project open; a Revit.exe that is still unloading, or one left behind by a
    /// crash, has no main window and must not hold the update hostage.
    /// </summary>
    public sealed class RevitProcessInfo
    {
        public int Pid { get; set; }
        /// <summary>Main window title ("Project.rvt - Floor Plan: Level 1 - Autodesk Revit 2026"), empty when there is none.</summary>
        public string Title { get; set; } = "";
        public bool HasMainWindow { get; set; }
        public bool Responding { get; set; } = true;
        public DateTimeOffset? StartedUtc { get; set; }

        /// <summary>A Revit the user can see blocks the install; a window-less process (shutting down, crashed, zombie) does not.</summary>
        public bool IsBlocking => HasMainWindow;

        public string Describe()
        {
            var title = Title.Length > 80 ? Title.Substring(0, 80) + "…" : Title;
            var started = StartedUtc.HasValue ? StartedUtc.Value.ToString("yyyy-MM-ddTHH:mm:ssZ") : "?";
            return $"pid={Pid} window='{title}' started={started} responding={(Responding ? "yes" : "no")}";
        }

        public static string DescribeAll(IEnumerable<RevitProcessInfo> procs) => string.Join(" | ", procs.Select(p => p.Describe()));
    }

    /// <summary>
    /// Plugin self-update (docs/plugin-auto-update.md §3.4). Check → verify signed manifest → download with
    /// hash/size cap → Authenticode pin → stage → launch on the last Revit's clean shutdown. Every public
    /// entry point swallows its own exceptions: the updater must never take Banana Chat or Revit down.
    /// </summary>
    public sealed class UpdateService
    {
        // Release public key "bimmonkey-release-2026" (ECDSA P-256, SPKI). Generated 2026-10-30 by
        // bimmonkey-ai-git/scripts/release/keygen.mjs; identical bytes live at scripts/release/release-public-key.pem
        // and api/release-public-key.pem in that repo. The private key is offline and never on a server.
        // Rotation path: a manifest signed by this key may carry nextReleasePubKey (docs/plugin-auto-update.md §3.1).
        public const string RELEASE_PUBKEY =
            "-----BEGIN PUBLIC KEY-----\n" +
            "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE8cfk+k+F273ORvnY7PuCLdAopFjb\n" +
            "e1cW17mBmLJ5zyHviNXmWZYxU/l20QUyS1PNcddQSzEOZsWm+WqKAr9zNQ==\n" +
            "-----END PUBLIC KEY-----\n";
        public const string ReleaseKeyId = ManifestVerifier.ExpectedKeyId;
        public const string InstallerFileName = "BIM Monkey Setup.exe";
        private const string LaunchMutexName = @"Global\BimMonkeyUpdateLaunch";

        private static readonly Lazy<UpdateService> _instance = new Lazy<UpdateService>(() => new UpdateService(CreateProductionOptions()));
        public static UpdateService Instance => _instance.Value;

        private readonly UpdateServiceOptions _o;
        private readonly SemaphoreSlim _checkGate = new SemaphoreSlim(1, 1);
        private readonly object _stateLock = new object();
        private readonly HashSet<string> _offerTelemetrySent = new HashSet<string>(StringComparer.Ordinal);
        private bool _startupCheckDone;
        private bool _disabledLogged;
        private DateTimeOffset? _lastCheckAttemptUtc;
        private int _downloading;
        private Timer? _periodicTimer;
        private string? _lastShutdownCheck; // outcome of the last-chance check, persisted with the shutdown record
        /// <summary>The background download started by the last offer (null if none); tests await it.</summary>
        public Task? AutoDownloadTask { get; private set; }
        private static Mutex? _launchMutex; // held until process exit on purpose
        /// <summary>
        /// Version launched from THIS process (by the banner's "Restart Revit now" or an earlier hook). Once set, the
        /// shutdown hooks report "launched" without launching again and without overwriting the shutdown record.
        /// 2026-11-17: Barrett's evening closes never reach OnShutdown (4 of 7 closes: crash at exit, Task Manager or
        /// OS shutdown), so a staged build can sit for days; the banner can now launch the installer first (it waits
        /// for Revit to exit) and then ask Revit to exit through its own command, which is the one path that always
        /// runs OnShutdown.
        /// </summary>
        private static string? _launchedThisProcess;
        public bool LaunchedThisProcess => _launchedThisProcess != null;
        /// <summary>Tests only: each test is its own "process".</summary>
        internal static void ResetProcessLaunchMarkerForTests() { _launchedThisProcess = null; try { _launchMutex?.Dispose(); } catch { } _launchMutex = null; }

        public event EventHandler<UpdateOfferedEventArgs>? UpdateOffered;

        /// <summary>The most recent offer, for UI that is constructed after the startup check fired.</summary>
        public UpdateOfferedEventArgs? CurrentOffer { get; private set; }

        public bool Enabled =>
            !string.IsNullOrWhiteSpace(_o.ReleasePublicKeyPem) &&
            !_o.ReleasePublicKeyPem.StartsWith("PLACEHOLDER", StringComparison.Ordinal);

        public string StatePath => Path.Combine(_o.StateDirectory, UpdateState.FileName);
        public string UpdatesDirectory => Path.Combine(_o.StateDirectory, "updates");

        public UpdateService(UpdateServiceOptions options)
        {
            _o = options ?? throw new ArgumentNullException(nameof(options));
        }

        public static UpdateServiceOptions CreateProductionOptions()
        {
            var year = Regex.Match(typeof(UpdateService).Assembly.GetName().Name ?? "", @"\d{4}$").Value;
            if (string.IsNullOrEmpty(year)) year = "2026";
            Func<string?> keyProvider =
#if UPDATE_TESTS
                () => Environment.GetEnvironmentVariable("BIM_MONKEY_API_KEY");
#else
                () => RevitMCPBridge.AgentFramework.SessionTokenManager.ReadBimMonkeyApiKey();
#endif
            var opts = new UpdateServiceOptions
            {
                ApiKeyProvider = keyProvider,
                Installed = PluginVersion.Installed,
                RevitYear = year,
#if BM_CONNECT
                StateDirectory = UpdateState.DirectoryFor(connect: true),
#endif
            };
            opts.Telemetry = (evt, meta) =>
            {
                try { RevitMCPBridge2026.AgentFramework.TelemetryService.Track(keyProvider(), evt, meta, revitVersion: year); }
                catch { }
            };
            return opts;
        }

        // ------------------------------------------------------------------ state helpers

        private UpdateState LoadState() { lock (_stateLock) return UpdateState.Load(StatePath); }

        private void SaveState(UpdateState s)
        {
            lock (_stateLock)
            {
                try { s.Save(StatePath); }
                catch (Exception ex) { Log.Warning(ex, "[Update] could not write {Path}", StatePath); }
            }
        }

        private void Telemetry(string eventType, object? metadata = null)
        {
            try { _o.Telemetry?.Invoke(eventType, metadata); } catch { }
        }

        private volatile string? _lastVerifyFailReason;

        /// <summary>A download failure that says nothing about the file itself: it could not be written or fetched this time.
        /// Hash, size and signature failures are never transient.</summary>
        internal static bool IsTransientDownloadFailure(string? reason)
            => reason != null && (reason.StartsWith("download_exception:IOException", StringComparison.Ordinal)
                || reason.StartsWith("download_exception:HttpRequestException", StringComparison.Ordinal)
                || reason.StartsWith("download_exception:TaskCanceledException", StringComparison.Ordinal)
                || reason.StartsWith("download_exception:UnauthorizedAccessException", StringComparison.Ordinal));

        private void VerifyFailed(string reason, string? version = null)
        {
            _lastVerifyFailReason = reason;
            Log.Warning("[Update] verification failed: {Reason} (version {Version})", reason, version ?? "?");
            Telemetry("update_verify_failed", new { reason, version });
        }

        // ------------------------------------------------------------------ check

        /// <summary>Checks the server for a newer release. Throttled; never throws.</summary>
        public async Task CheckAsync(string reason)
        {
            try
            {
                if (!Enabled)
                {
                    if (!_disabledLogged)
                    {
                        _disabledLogged = true;
                        Log.Information("[Update] release public key not configured — self-update disabled");
                    }
                    return;
                }
                if (_o.Installed == null)
                {
                    Log.Warning("[Update] installed version unreadable — skipping check");
                    return;
                }
                if (!await _checkGate.WaitAsync(0).ConfigureAwait(false)) return; // one check at a time
                try
                {
                    var now = _o.Now();
                    if (reason == "startup")
                    {
                        if (_startupCheckDone) return;
                        _startupCheckDone = true;
                    }
                    else if (reason != "shutdown") // the last-chance check always runs; the throttle is for pane opens and the timer
                    {
                        var state0 = LoadState();
                        var last = Max(_lastCheckAttemptUtc, state0.LastCheckUtc);
                        if (last.HasValue && now - last.Value < _o.PanelCheckInterval) return;
                    }
                    _lastCheckAttemptUtc = now;
                    await CheckCoreAsync(reason, now).ConfigureAwait(false);
                }
                finally { _checkGate.Release(); }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[Update] check failed ({Reason})", reason);
            }
        }

        private static DateTimeOffset? Max(DateTimeOffset? a, DateTimeOffset? b)
        {
            if (!a.HasValue) return b;
            if (!b.HasValue) return a;
            return a.Value > b.Value ? a : b;
        }

        private async Task CheckCoreAsync(string reason, DateTimeOffset now)
        {
            var key = _o.ApiKeyProvider();
            if (string.IsNullOrEmpty(key))
            {
                Log.Debug("[Update] no BIM Monkey API key — skipping check");
                return;
            }
            var installed = _o.Installed!;
            var url = $"{_o.ApiBase}/api/plugin/update?current={Uri.EscapeDataString(installed.ToString())}&revit={Uri.EscapeDataString(_o.RevitYear)}";

            string body;
            using (var client = CreateClient(_o.CheckTimeout))
            {
                client.DefaultRequestHeaders.Add("Authorization", $"Bearer {key}");
                // Tell the server which edition is asking. It serves a Connect build only Connect releases;
                // without this header it cannot tell the editions apart and falls back to the firm's channel.
                RevitMCPBridge.AgentFramework.PluginIdentity.Stamp(client.DefaultRequestHeaders);
                using var resp = await RevitMCPBridge.AgentFramework.ApiRetry.GetAsync(client, url).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    Log.Information("[Update] check returned HTTP {Status}", (int)resp.StatusCode);
                    return;
                }
                body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            }

            var state = LoadState();
            state.LastCheckUtc = now;

            JObject json;
            try { json = JObject.Parse(body); }
            catch { Log.Warning("[Update] check response was not JSON"); SaveState(state); return; }

            var available = json["updateAvailable"]?.Type == JTokenType.Boolean && (bool)json["updateAvailable"]!;
            var serverSaysRequired = json["updateRequired"]?.Type == JTokenType.Boolean && (bool)json["updateRequired"]!;
            var envelopeTok = json["envelope"];
            var downloadUrl = json["downloadUrl"]?.Type == JTokenType.String ? (string?)json["downloadUrl"] : null;

            if (!available || envelopeTok == null || envelopeTok.Type == JTokenType.Null)
            {
                Log.Information("[Update] no update available ({Reason}); server updateRequired={Req}", reason, serverSaysRequired);
                SaveState(state);
                return;
            }
            var envelopeJson = envelopeTok.Type == JTokenType.String ? (string)envelopeTok! : envelopeTok.ToString(Newtonsoft.Json.Formatting.None);

            // --- signature + schema (R1: server/DB/CDN compromise cannot forge this) ---
            var verified = ManifestVerifier.Verify(envelopeJson, _o.ReleasePublicKeyPem, now);
            if (!verified.Ok)
            {
                SaveState(state);
                VerifyFailed(verified.Reason);
                return;
            }
            var manifest = verified.Manifest!;

            // --- R3: anti-rollback / anti-replay ---
            if (manifest.ManifestVersion < state.LastAcceptedManifestVersion)
            {
                SaveState(state);
                VerifyFailed("manifest_replay", manifest.Version);
                return;
            }
            if (manifest.ManifestVersion == state.LastAcceptedManifestVersion)
            {
                // The state file is shared per Windows user. Another Revit session already applied this
                // manifest while this one keeps running the older build in memory. Not a replay: nothing to do.
                Log.Information("[Update] {Version} (manifest {MV}) is already applied on this machine; nothing to do",
                    manifest.Version, manifest.ManifestVersion);
                SaveState(state);
                return;
            }
            if (!manifest.RevitYears.Contains(_o.RevitYear, StringComparer.Ordinal))
            {
                Log.Information("[Update] {Version} does not list Revit {Year}; ignoring", manifest.Version, _o.RevitYear);
                SaveState(state);
                return;
            }
            var offeredVersion = manifest.ParsedVersion;
            if (!(offeredVersion > installed) && !manifest.AllowDowngrade)
            {
                Log.Information("[Update] {Version} is not newer than installed {Installed}; ignoring", manifest.Version, installed);
                SaveState(state);
                return;
            }
            if (string.IsNullOrEmpty(downloadUrl) && state.Pending?.Version != manifest.Version)
            {
                Log.Information("[Update] server offered {Version} without a download URL (subscription inactive?)", manifest.Version);
                SaveState(state);
                return;
            }

            // "Required" comes from the SIGNED manifest only; the server flag is a hint (R8).
            var minSupported = manifest.ParsedMinSupportedVersion;
            var required = minSupported != null && installed < minSupported;
            if (serverSaysRequired != required)
                Log.Information("[Update] server updateRequired={Server} vs manifest-derived {Derived}", serverSaysRequired, required);

            var staged = state.Pending != null
                         && state.Pending.Version == manifest.Version
                         && string.Equals(state.Pending.Sha256, manifest.Sha256, StringComparison.OrdinalIgnoreCase)
                         && File.Exists(state.Pending.Path);

            // "Skip this version" is persisted; a required update (below minSupportedVersion) overrides it.
            if (!required && string.Equals(state.SkippedVersion, manifest.Version, StringComparison.Ordinal))
            {
                Log.Information("[Update] {Version} was skipped by the user; not offering", manifest.Version);
                state.LastOfferedVersion = manifest.Version;
                SaveState(state);
                return;
            }

            state.LastOfferedVersion = manifest.Version;
            SaveState(state);

            if (_offerTelemetrySent.Add(manifest.Version))
                Telemetry("update_offered", new { version = manifest.Version, manifestVersion = manifest.ManifestVersion, required, reason, staged });

            Log.Information("[Update] offering {Version} (manifest {MV}, required={Required}, staged={Staged})",
                manifest.Version, manifest.ManifestVersion, required, staged);
            var quiet = reason == "shutdown"; // Revit is closing: no banner, just stage the newer build
            if (!quiet) RaiseOffer(new UpdateOfferedEventArgs(manifest, required, downloadUrl, staged));

            if (_o.AutoDownload && !staged && !string.IsNullOrEmpty(downloadUrl))
                AutoDownloadTask = AutoDownloadAsync(manifest, required, downloadUrl!, quiet);
        }

        // Background download after an offer. Success re-raises the offer as staged so the banner turns into
        // "installs when you close Revit"; failure re-raises with AutoDownloadFailed so the banner shows a retry.
        private async Task AutoDownloadAsync(ReleaseManifest manifest, bool required, string downloadUrl, bool quiet = false)
        {
            try
            {
                _lastVerifyFailReason = null;
                var ok = await DownloadAsync(manifest, downloadUrl).ConfigureAwait(false);
                // A failure that clears by itself is retried quietly before the user is told anything.
                foreach (var delay in _o.AutoDownloadRetryDelays ?? Array.Empty<TimeSpan>())
                {
                    if (ok || !IsTransientDownloadFailure(_lastVerifyFailReason)) break;
                    await Task.Delay(delay).ConfigureAwait(false);
                    _lastVerifyFailReason = null;
                    ok = await DownloadAsync(manifest, downloadUrl).ConfigureAwait(false);
                }
                if (quiet) return;
                var again = new UpdateOfferedEventArgs(manifest, required, downloadUrl, ok)
                    { AutoDownloadFailed = !ok, AutoDownloadBusy = !ok && IsTransientDownloadFailure(_lastVerifyFailReason) };
                RaiseOffer(again);
            }
            catch (Exception ex) { Log.Warning(ex, "[Update] auto-download failed"); }
        }

        /// <summary>User chose "Skip this version": remember it so later checks stay quiet about it.</summary>
        public void SkipVersion(string version)
        {
            try
            {
                var state = LoadState();
                state.SkippedVersion = version;
                SaveState(state);
                if (CurrentOffer != null && CurrentOffer.Manifest.Version == version && !CurrentOffer.Required) CurrentOffer = null;
                Telemetry("update_skipped", new { version });
            }
            catch (Exception ex) { Log.Warning(ex, "[Update] skip failed"); }
        }

        /// <summary>Set by ReconcileOnStartup when the previous close wrote a 'deferred' record; shown on the staged banner.</summary>
        public bool LastCloseDeferredInstall { get; private set; }

        private void RaiseOffer(UpdateOfferedEventArgs args)
        {
            if (args.AlreadyStaged && LastCloseDeferredInstall) args.DeferredAtLastClose = true;
            CurrentOffer = args;
            try { UpdateOffered?.Invoke(this, args); }
            catch (Exception ex) { Log.Warning(ex, "[Update] UpdateOffered handler threw"); }
        }

        private HttpClient CreateClient(TimeSpan timeout)
        {
            var client = _o.HttpHandler != null ? new HttpClient(_o.HttpHandler, disposeHandler: false) : new HttpClient();
            client.Timeout = timeout;
            return client;
        }

        // ------------------------------------------------------------------ download

        /// <summary>
        /// Streams the installer to the updates folder with a hard byte cap, checks SHA-256 and Authenticode,
        /// then records it as pending. Returns true on success; never throws.
        /// </summary>
        public async Task<bool> DownloadAsync(ReleaseManifest manifest, string? downloadUrl, IProgress<double>? progress = null,
            CancellationToken ct = default)
        {
            if (Interlocked.CompareExchange(ref _downloading, 1, 0) != 0)
            {
                Log.Information("[Update] download already in progress");
                return false;
            }
            var dir = Path.Combine(UpdatesDirectory, SafeName(manifest.Version));
            var partial = Path.Combine(dir, InstallerFileName + ".partial");
            var final = Path.Combine(dir, InstallerFileName);
            try
            {
                if (!Enabled) return false;
                if (string.IsNullOrEmpty(downloadUrl) || !Uri.TryCreate(downloadUrl, UriKind.Absolute, out var uri))
                {
                    VerifyFailed("download_url_invalid", manifest.Version);
                    return false;
                }
                bool https = uri.Scheme == Uri.UriSchemeHttps;
#if UPDATE_TESTS
                if (!https && _o.AllowLoopbackHttp && uri.IsLoopback) https = true;
#endif
                if (!https)
                {
                    VerifyFailed("download_not_https", manifest.Version);
                    return false;
                }

                Directory.CreateDirectory(dir);
                TryDelete(partial);
                TryDelete(final);

                string actualHash;
                long total = 0;
                using (var client = CreateClient(TimeSpan.FromMinutes(15)))
                using (var resp = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    if (!resp.IsSuccessStatusCode)
                    {
                        VerifyFailed("download_http_" + (int)resp.StatusCode, manifest.Version);
                        return false;
                    }
                    var declared = resp.Content.Headers.ContentLength;
                    if (declared.HasValue && declared.Value > manifest.Size)
                    {
                        VerifyFailed("download_too_large", manifest.Version);
                        return false;
                    }
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    using (var net = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    using (var file = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
                    {
                        var buffer = new byte[1 << 16];
                        int read;
                        while ((read = await net.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false)) > 0)
                        {
                            total += read;
                            if (total > manifest.Size)
                            {
                                // Hard cap (§3.1 item 3): stop reading; delete below.
                                VerifyFailed("download_too_large", manifest.Version);
                                return false;
                            }
                            hash.AppendData(buffer, 0, read);
                            await file.WriteAsync(buffer, 0, read, ct).ConfigureAwait(false);
                            progress?.Report((double)total / manifest.Size);
                        }
                    }
                    actualHash = ToHex(hash.GetHashAndReset());
                }

                if (total != manifest.Size)
                {
                    VerifyFailed("size_mismatch", manifest.Version);
                    return false;
                }
                if (!string.Equals(actualHash, manifest.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    VerifyFailed("sha256_mismatch", manifest.Version);
                    return false;
                }

                File.Move(partial, final, overwrite: true);
                // No Zone.Identifier stream is written: the hash + pin above are the gate, not SmartScreen.

                var auth = AuthenticodeVerifier.Verify(final, manifest.AllowedSignerThumbprints, manifest.SignerSubjectCN);
                if (!auth.Ok)
                {
                    VerifyFailed("authenticode_" + auth.Reason, manifest.Version);
                    return false;
                }

                var state = LoadState();
                // A newer build supersedes whatever was staged: the old installer is dead weight (and must never launch).
                if (state.Pending != null && !string.Equals(state.Pending.Path, final, StringComparison.OrdinalIgnoreCase)) TryDelete(state.Pending.Path);
                state.Pending = new PendingUpdate
                {
                    Version = manifest.Version,
                    Path = final,
                    Sha256 = manifest.Sha256,
                    ManifestVersion = manifest.ManifestVersion,
                    AllowedSignerThumbprints = manifest.AllowedSignerThumbprints.ToList(),
                    SignerSubjectCN = manifest.SignerSubjectCN,
                };
                SaveState(state);
                if (CurrentOffer != null && CurrentOffer.Manifest.Version == manifest.Version) CurrentOffer.AlreadyStaged = true;

                Log.Information("[Update] downloaded and verified {Version} ({Bytes} bytes, signer {Thumb})", manifest.Version, total, auth.Thumbprint);
                Telemetry("update_downloaded", new { version = manifest.Version, manifestVersion = manifest.ManifestVersion, size = total, thumbprint = auth.Thumbprint });
                return true;
            }
            catch (OperationCanceledException)
            {
                Log.Information("[Update] download cancelled");
                return false;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[Update] download failed");
                VerifyFailed("download_exception:" + ex.GetType().Name, manifest.Version);
                return false;
            }
            finally
            {
                // Any non-success path leaves nothing behind.
                if (LoadState().Pending?.Path != final)
                {
                    TryDelete(partial);
                    TryDelete(final);
                }
                else TryDelete(partial);
                Interlocked.Exchange(ref _downloading, 0);
            }
        }

        // ------------------------------------------------------------------ shutdown launch

        /// <summary>
        /// Called from OnShutdown before Log.CloseAndFlush(). Re-verifies the staged installer (R4), confirms no
        /// other Revit.exe is alive (R6), takes the launch mutex and starts the silent installer. Returns a short
        /// status word: none | stale | missing | verify_failed | deferred | busy | launched | error. Never throws.
        /// </summary>
        /// <summary>
        /// First thing in OnShutdown (2026-11-13). Writes a 'hook_started' record so the next startup can tell three
        /// cases apart: no record = Revit died before OnShutdown (crash, Task Manager, hibernate); 'hook_started' =
        /// OnShutdown began but never reached the install decision (something before it hung or threw); any other
        /// word = the decision. Barrett 2026-11-12: a 7.5-hour session ended with no record at all.
        /// </summary>
        public void MarkShutdownBegun()
        {
            if (_launchedThisProcess != null) return; // the record already says launched_now; keep it
            try { var v = LoadState().Pending?.Version; if (v != null) RecordShutdown("hook_started", v); }
            catch (Exception ex) { Log.Warning(ex, "[Update] could not mark shutdown begun"); }
        }

        public string TryLaunchPendingOnShutdown()
        {
            if (_launchedThisProcess != null) return "launched"; // already started by the banner or an earlier hook
            // 2026-11-10: the decision is persisted and reported as `update_shutdown` at the next startup, because
            // shutdown is too late for a network call and a missing record is itself the signal (Revit killed or crashed).
            string result; string? version = null;
            try { RunShutdownCheck(); version = LoadState().Pending?.Version; result = TryLaunchPendingOnShutdownCore(ShutdownWaitSeconds, "shutdown"); }
            catch (Exception ex) { Log.Warning(ex, "[Update] shutdown launch failed"); result = "error"; }
            if (result != "none") RecordShutdown(result, version);
            return result;
        }

        private void RecordShutdown(string result, string? version)
        {
            try
            {
                var s = LoadState();
                s.LastShutdown = new ShutdownRecord
                {
                    Result = result, Version = version, AtUtc = _o.Now(), Check = _lastShutdownCheck,
                    Blockers = result == "deferred" ? LastDeferBlockers : null,
                };
                SaveState(s);
            }
            catch (Exception ex) { Log.Warning(ex, "[Update] could not record the shutdown result"); }
        }

        /// <summary>
        /// Hourly background check that does not depend on the chat pane being reopened. Idempotent.
        /// </summary>
        public void StartPeriodicChecks()
        {
            if (_periodicTimer != null || !Enabled) return;
            var period = _o.PeriodicCheckInterval;
            if (period <= TimeSpan.Zero) return;
            _periodicTimer = new Timer(_ => { _ = CheckAsync("timer"); }, null, period, period);
            Log.Information("[Update] periodic check every {Minutes} min", period.TotalMinutes);
        }

        public void StopPeriodicChecks()
        {
            try { _periodicTimer?.Dispose(); } catch { }
            _periodicTimer = null;
        }

        /// <summary>
        /// Last-chance check before the staged installer launches: one more server ask, and a bounded download of
        /// anything newer, so "close Revit" installs the newest build available at that moment rather than whatever
        /// happened to be staged earlier in the session. Returns the outcome (also persisted with the shutdown record):
        /// disabled | nothing_newer | downloaded_newer | check_timeout | download_timeout | error.
        /// </summary>
        public string RunShutdownCheck()
        {
            string outcome;
            var budget = _o.ShutdownCheckBudget;
            if (!Enabled || _o.Installed == null || budget <= TimeSpan.Zero) { outcome = "disabled"; }
            else
            {
                var sw = Stopwatch.StartNew();
                try
                {
                    AutoDownloadTask = null;
                    var before = LoadState().Pending?.Version;
                    var check = Task.Run(() => CheckAsync("shutdown"));
                    if (!check.Wait(budget)) outcome = "check_timeout";
                    else
                    {
                        var dl = AutoDownloadTask;
                        if (dl == null) outcome = "nothing_newer";
                        else
                        {
                            var remaining = budget - sw.Elapsed;
                            if (remaining > TimeSpan.Zero && dl.Wait(remaining) && LoadState().Pending?.Version != before) outcome = "downloaded_newer";
                            else outcome = "download_timeout";
                        }
                    }
                }
                catch (Exception ex) { Log.Warning(ex, "[Update] shutdown check failed"); outcome = "error"; }
                Log.Information("[Update] shutdown check: {Outcome} in {Ms} ms", outcome, sw.ElapsedMilliseconds);
            }
            _lastShutdownCheck = outcome;
            return outcome;
        }

        private const int ShutdownWaitSeconds = 120;
        /// <summary>
        /// How long the installer waits for Revit to exit when launched from the banner. The user still has to answer
        /// Revit's own save prompts; if they cancel the exit the installer gives up quietly after this and the staged
        /// build is offered again at the next start.
        /// </summary>
        public const int LaunchNowWaitSeconds = 600;

        /// <summary>
        /// Launch the staged installer NOW, while Revit is still running: it waits up to LaunchNowWaitSeconds for Revit
        /// to exit, then installs. The caller then asks Revit to exit. Same verification and same status words as the
        /// shutdown path; "deferred" when another Revit window is open (the installer could not proceed anyway).
        /// </summary>
        public string TryLaunchPendingNow()
        {
            if (_launchedThisProcess != null) return "launched";
            string result; string? version = null;
            try { version = LoadState().Pending?.Version; result = TryLaunchPendingOnShutdownCore(LaunchNowWaitSeconds, "now"); }
            catch (Exception ex) { Log.Warning(ex, "[Update] launch-now failed"); result = "error"; }
            if (result == "launched") RecordShutdown("launched_now", version);
            return result;
        }

        private string TryLaunchPendingOnShutdownCore(int waitSeconds, string reason)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                var state = LoadState();
                var pending = state.Pending;
                if (pending == null) return "none";

                var pendingVersion = PluginVersion.Parse(pending.Version);
                if (pendingVersion == null || (_o.Installed != null && _o.Installed >= pendingVersion))
                {
                    ClearPending(state, deleteFiles: true);
                    return "stale";
                }
                // The user skipped this version after it was staged (auto-download runs before they can say no):
                // honour the skip. A later required manifest clears the skip through the normal check path.
                if (string.Equals(state.SkippedVersion, pending.Version, StringComparison.Ordinal))
                {
                    ClearPending(state, deleteFiles: true);
                    Log.Information("[Update] pending {Version} was skipped by the user; not launching", pending.Version);
                    return "skipped";
                }
                if (!File.Exists(pending.Path))
                {
                    ClearPending(state, deleteFiles: true);
                    return "missing";
                }

                // R4: never launch anything not verified end-to-end immediately beforehand.
                var hash = HashFile(pending.Path);
                if (!string.Equals(hash, pending.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    ClearPending(state, deleteFiles: true);
                    VerifyFailed("prelaunch_sha256_mismatch", pending.Version);
                    return "verify_failed";
                }
                var auth = AuthenticodeVerifier.Verify(pending.Path, pending.AllowedSignerThumbprints, pending.SignerSubjectCN);
                if (!auth.Ok)
                {
                    ClearPending(state, deleteFiles: true);
                    VerifyFailed("prelaunch_authenticode_" + auth.Reason, pending.Version);
                    return "verify_failed";
                }

                // R6: the last Revit out launches; others leave pending in place. 2026-11-19: only a Revit with a main
                // window counts, and the blockers are recorded so the next startup can report WHAT deferred the install.
                LastDeferBlockers = null;
                if (_o.OtherRevitCount != null)
                {
                    var others = _o.OtherRevitCount();
                    if (others > 0)
                    {
                        LastDeferBlockers = $"{others} other Revit process(es)";
                        Log.Information("[Update] {Count} other Revit process(es) running — deferring install of {Version}", others, pending.Version);
                        return "deferred";
                    }
                }
                else
                {
                    var procs = _o.OtherRevitProcesses != null ? _o.OtherRevitProcesses() : ListOtherRevitProcesses();
                    var blocking = procs.Where(p => p.IsBlocking).ToList();
                    var ignored = procs.Count - blocking.Count;
                    if (ignored > 0)
                        Log.Information("[Update] ignoring {Count} window-less Revit process(es) at the install decision: {Procs}", ignored, RevitProcessInfo.DescribeAll(procs.Where(p => !p.IsBlocking)));
                    if (blocking.Count > 0)
                    {
                        LastDeferBlockers = RevitProcessInfo.DescribeAll(blocking);
                        Log.Information("[Update] {Count} other Revit window(s) open — deferring install of {Version}: {Procs}", blocking.Count, pending.Version, LastDeferBlockers);
                        return "deferred";
                    }
                }

                if (!TryAcquireLaunchMutex()) return "busy";

                var logPath = Path.Combine(UpdatesDirectory, $"install-{SafeName(pending.Version)}.log");
                var args = $"/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /UPDATE=1 /WAIT={waitSeconds} /LOG=\"{logPath}\"";
                if (_o.LaunchInstaller != null) _o.LaunchInstaller(pending.Path, args);
                else
                {
                    var psi = new ProcessStartInfo(pending.Path, args)
                    {
                        UseShellExecute = false,
                        WorkingDirectory = Path.GetDirectoryName(pending.Path) ?? UpdatesDirectory,
                    };
                    using (Process.Start(psi)) { }
                }
                _launchedThisProcess = pending.Version;
                Log.Information("[Update] launched installer {Version} ({Ms} ms, {Reason}): {Path} {Args}", pending.Version, sw.ElapsedMilliseconds, reason, pending.Path, args);
                Telemetry("update_launched", new { version = pending.Version, manifestVersion = pending.ManifestVersion, reason, wait_s = waitSeconds });
                return "launched";
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[Update] shutdown launch failed");
                return "error";
            }
        }

        /// <summary>What blocked the most recent install decision ('deferred'), for the shutdown record and the banner.</summary>
        public string? LastDeferBlockers { get; private set; }

        private static IReadOnlyList<RevitProcessInfo> ListOtherRevitProcesses()
        {
            int me = Process.GetCurrentProcess().Id;
            var procs = Process.GetProcessesByName("Revit");
            var list = new List<RevitProcessInfo>();
            try
            {
                foreach (var p in procs)
                {
                    if (p.Id == me) continue;
                    var info = new RevitProcessInfo { Pid = p.Id };
                    try { info.HasMainWindow = p.MainWindowHandle != IntPtr.Zero; } catch { }
                    try { info.Title = p.MainWindowTitle ?? ""; } catch { }
                    try { info.Responding = p.Responding; } catch { }
                    try { info.StartedUtc = new DateTimeOffset(p.StartTime.ToUniversalTime()); } catch { } // access denied across sessions
                    list.Add(info);
                }
            }
            finally { foreach (var p in procs) p.Dispose(); }
            return list;
        }

        private static bool TryAcquireLaunchMutex()
        {
            try
            {
                _launchMutex = new Mutex(true, LaunchMutexName, out var createdNew);
                if (createdNew) return true;
                _launchMutex.Dispose(); _launchMutex = null;
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                // No "create global objects" right (RDS session): fall back to the session-local namespace.
                try
                {
                    _launchMutex = new Mutex(true, LaunchMutexName.Replace(@"Global\", @"Local\"), out var createdNew);
                    if (createdNew) return true;
                    _launchMutex.Dispose(); _launchMutex = null;
                    return false;
                }
                catch { return false; }
            }
            catch { return false; }
        }

        // ------------------------------------------------------------------ startup reconcile

        /// <summary>
        /// Called early in OnStartup. If the staged version is now running: clean up, bump the anti-rollback
        /// floor, emit update_applied. If it is still newer than us (crash / aborted install): re-offer it.
        /// </summary>
        public void ReconcileOnStartup()
        {
            try
            {
                var state = LoadState();
                var rec = state.LastShutdown;
                if (rec != null)
                {
                    state.LastShutdown = null;
                    SaveState(state);
                    Telemetry("update_shutdown", new { result = rec.Result, version = rec.Version, atUtc = rec.AtUtc, check = rec.Check, blockers = rec.Blockers });
                    // Barrett 2026-11-12: closed with a second Revit open -> 'deferred' -> the banner kept promising
                    // "installs when you close Revit". Remember it so the banner can say what actually has to happen.
                    LastCloseDeferredInstall = string.Equals(rec.Result, "deferred", StringComparison.Ordinal);
                }
                else if (state.Pending != null)
                {
                    // Staged in an earlier session, and that session never reached the shutdown hook.
                    Telemetry("update_shutdown", new { result = "hook_not_run", version = state.Pending.Version });
                }
                var pending = state.Pending;
                if (pending == null) return;
                var installed = _o.Installed;
                var pendingVersion = PluginVersion.Parse(pending.Version);
                if (installed == null || pendingVersion == null) return;

                if (installed >= pendingVersion)
                {
                    state.LastAcceptedManifestVersion = Math.Max(state.LastAcceptedManifestVersion, pending.ManifestVersion);
                    ClearPending(state, deleteFiles: true);
                    Log.Information("[Update] {Version} applied (manifest {MV})", pending.Version, pending.ManifestVersion);
                    Telemetry("update_applied", new { version = pending.Version, manifestVersion = pending.ManifestVersion });
                    return;
                }

                if (!File.Exists(pending.Path))
                {
                    ClearPending(state, deleteFiles: true);
                    return;
                }

                // Still older than the staged installer: the shutdown launch never ran or the install aborted.
                Log.Information("[Update] staged {Version} still pending; re-offering", pending.Version);
                var manifest = new ReleaseManifest(
                    pending.ManifestVersion, DateTimeOffset.MinValue, DateTimeOffset.MaxValue, "stable", pending.Version, null,
                    new[] { _o.RevitYear }, InstallerFileName, new FileInfo(pending.Path).Length, pending.Sha256,
                    pending.AllowedSignerThumbprints, pending.SignerSubjectCN, null, null, false, null);
                RaiseOffer(new UpdateOfferedEventArgs(manifest, required: false, downloadUrl: null, alreadyStaged: true));
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[Update] startup reconcile failed");
            }
        }

        // ------------------------------------------------------------------ helpers

        private void ClearPending(UpdateState state, bool deleteFiles)
        {
            var p = state.Pending;
            state.Pending = null;
            SaveState(state);
            if (deleteFiles && p != null)
            {
                try
                {
                    var dir = Path.GetDirectoryName(p.Path);
                    if (dir != null && dir.StartsWith(UpdatesDirectory, StringComparison.OrdinalIgnoreCase) && Directory.Exists(dir))
                        Directory.Delete(dir, recursive: true);
                    else TryDelete(p.Path);
                }
                catch (Exception ex) { Log.Debug(ex, "[Update] could not remove staged files"); }
            }
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        private static string SafeName(string version)
        {
            var invalid = Path.GetInvalidFileNameChars();
            return new string(version.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        }

        internal static string HashFile(string path)
        {
            using var sha = SHA256.Create();
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
            return ToHex(sha.ComputeHash(fs));
        }

        private static string ToHex(byte[] bytes)
        {
            var c = new char[bytes.Length * 2];
            const string hex = "0123456789abcdef";
            for (int i = 0; i < bytes.Length; i++) { c[i * 2] = hex[bytes[i] >> 4]; c[i * 2 + 1] = hex[bytes[i] & 0xF]; }
            return new string(c);
        }
    }
}
