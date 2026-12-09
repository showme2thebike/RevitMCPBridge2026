#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitMCPBridge.Update;
using Xunit;

namespace RevitMCPBridge.UpdateTests
{
    /// <summary>
    /// Answers requests to the fake API host with a fixed JSON body and counts them; anything else
    /// (the loopback download server) goes through a real HttpClientHandler.
    /// </summary>
    internal sealed class StubHandler : DelegatingHandler
    {
        public const string ApiHost = "unit.test";
        public Func<HttpRequestMessage, string> Body { get; set; } = _ => "{}";
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public int Calls;
        public HttpRequestMessage? Last;

        public StubHandler() : base(new HttpClientHandler()) { }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri?.Host != ApiHost) return base.SendAsync(request, ct);
            Interlocked.Increment(ref Calls);
            Last = request;
            return Task.FromResult(new HttpResponseMessage(Status)
            {
                Content = new StringContent(Body(request), System.Text.Encoding.UTF8, "application/json")
            });
        }
    }

    /// <summary>Tiny HttpListener for exercising the streaming download path (no TLS — see AllowLoopbackHttp).</summary>
    internal sealed class LocalServer : IDisposable
    {
        private readonly HttpListener _listener = new HttpListener();
        public string Url { get; }

        public LocalServer(Action<HttpListenerResponse> respond)
        {
            var port = FreePort();
            Url = $"http://127.0.0.1:{port}/installer.exe";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            _ = Task.Run(async () =>
            {
                try
                {
                    while (_listener.IsListening)
                    {
                        var ctx = await _listener.GetContextAsync();
                        try { respond(ctx.Response); } catch { }
                        try { ctx.Response.Close(); } catch { }
                    }
                }
                catch { }
            });
        }

        private static int FreePort()
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            var port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return port;
        }

        public void Dispose() { try { _listener.Stop(); _listener.Close(); } catch { } }
    }

    internal sealed class Harness : IDisposable
    {
        public readonly ReleaseSigner Signer = new ReleaseSigner();
        public readonly StubHandler Http = new StubHandler();
        public readonly List<(string Event, JObject Meta)> Telemetry = new List<(string, JObject)>();
        public readonly string Dir = Path.Combine(Path.GetTempPath(), "bm-update-tests", Guid.NewGuid().ToString("N"));
        public DateTimeOffset Now = new DateTimeOffset(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);
        public readonly UpdateServiceOptions Options;

        public Harness(string installed = "v0.4.20261009a")
        {
            UpdateService.ResetProcessLaunchMarkerForTests(); // the launch marker is per process; each test is its own
            Options = new UpdateServiceOptions
            {
                ApiBase = "https://unit.test",
                ApiKeyProvider = () => "bm_test_key",
                Installed = PluginVersion.Parse(installed),
                RevitYear = "2026",
                StateDirectory = Dir,
                ReleasePublicKeyPem = Signer.Pem,
                Now = () => Now,
                HttpHandler = Http,
                Telemetry = (e, m) => { lock (Telemetry) Telemetry.Add((e, m == null ? new JObject() : JObject.FromObject(m))); },
                AllowLoopbackHttp = true,
                AutoDownload = false, // tests that want it set it explicitly and await svc.AutoDownloadTask
            };
        }

        public UpdateService NewService() => new UpdateService(Options);
        public UpdateState State() => UpdateState.Load(Path.Combine(Dir, UpdateState.FileName));
        public void SaveState(UpdateState s) => s.Save(Path.Combine(Dir, UpdateState.FileName));

        public string ServerResponse(JObject manifest, bool available = true, bool required = false, string? downloadUrl = "https://releases.example.com/x.exe")
        {
            return new JObject
            {
                ["updateAvailable"] = available,
                ["updateRequired"] = required,
                ["envelope"] = JObject.Parse(Signer.Envelope(manifest)),
                ["downloadUrl"] = downloadUrl,
                ["rolloutCohort"] = 42,
            }.ToString(Formatting.None);
        }

        public ReleaseManifest Manifest(long size, string sha256, long manifestVersion = 7, string version = "v0.4.20261103")
        {
            var env = Signer.Envelope(ReleaseSigner.DefaultManifest(Now, version, manifestVersion, size, sha256));
            var r = ManifestVerifier.Verify(env, Signer.Pem, Now);
            Assert.True(r.Ok, r.Reason);
            return r.Manifest!;
        }

        public string? Reason(string eventType) =>
            Telemetry.Where(t => t.Event == eventType).Select(t => (string?)t.Meta["reason"]).LastOrDefault();

        public void Dispose()
        {
            Signer.Dispose();
            try { if (Directory.Exists(Dir)) Directory.Delete(Dir, true); } catch { }
        }
    }

    public class UpdateServiceCheckTests
    {
        [Fact]
        public async Task Placeholder_key_disables_updates_without_network()
        {
            using var h = new Harness();
            h.Options.ReleasePublicKeyPem = "PLACEHOLDER_RELEASE_PUBLIC_KEY";
            var svc = h.NewService();
            Assert.False(svc.Enabled);
            await svc.CheckAsync("startup");
            Assert.Equal(0, h.Http.Calls);
            Assert.Null(svc.CurrentOffer);
        }

        [Fact]
        public void Production_release_key_is_a_valid_p256_spki_and_enables_updates()
        {
            // The real key was embedded 2026-10-30; it must parse as EC P-256 and switch the service on.
            using var ecdsa = System.Security.Cryptography.ECDsa.Create();
            ecdsa.ImportFromPem(UpdateService.RELEASE_PUBKEY);
            Assert.Equal(256, ecdsa.KeySize);
            using var h = new Harness();
            h.Options.ReleasePublicKeyPem = UpdateService.RELEASE_PUBKEY;
            Assert.True(h.NewService().Enabled);
        }

        [Fact]
        public async Task Verified_newer_release_is_offered_and_recorded()
        {
            using var h = new Harness();
            h.Http.Body = _ => h.ServerResponse(ReleaseSigner.DefaultManifest(h.Now));
            var svc = h.NewService();
            UpdateOfferedEventArgs? got = null;
            svc.UpdateOffered += (s, e) => got = e;

            await svc.CheckAsync("startup");

            Assert.NotNull(got);
            Assert.Equal("v0.4.20261103", got!.Manifest.Version);
            Assert.False(got.Required);
            Assert.False(got.AlreadyStaged);
            Assert.Equal("https://releases.example.com/x.exe", got.DownloadUrl);
            Assert.Same(got, svc.CurrentOffer);
            Assert.Equal("v0.4.20261103", h.State().LastOfferedVersion);
            Assert.Equal(h.Now, h.State().LastCheckUtc);
            Assert.Contains(h.Telemetry, t => t.Event == "update_offered");

            var url = h.Http.Last!.RequestUri!.ToString();
            Assert.StartsWith("https://unit.test/api/plugin/update?current=v0.4.20261009a&revit=2026", url);
            Assert.Equal("Bearer bm_test_key", h.Http.Last.Headers.Authorization?.ToString() ?? h.Http.Last.Headers.GetValues("Authorization").First());
        }

        [Fact]
        public async Task Required_comes_from_signed_minSupportedVersion_not_server_flag()
        {
            using var h = new Harness(installed: "v0.4.20261001");
            var m = ReleaseSigner.DefaultManifest(h.Now); // minSupported v0.4.20261009a > installed
            h.Http.Body = _ => h.ServerResponse(m, required: false);
            var svc = h.NewService();
            await svc.CheckAsync("startup");
            Assert.True(svc.CurrentOffer!.Required);

            using var h2 = new Harness(installed: "v0.4.20261010");
            h2.Http.Body = _ => h2.ServerResponse(ReleaseSigner.DefaultManifest(h2.Now), required: true); // server lies
            var svc2 = h2.NewService();
            await svc2.CheckAsync("startup");
            Assert.NotNull(svc2.CurrentOffer);
            Assert.False(svc2.CurrentOffer!.Required);
        }

        [Fact]
        public async Task Replayed_manifest_version_is_rejected_as_rollback()
        {
            // A strictly older manifestVersion is rejected and reported.
            using var h = new Harness();
            h.SaveState(new UpdateState { LastAcceptedManifestVersion = 7 });
            h.Http.Body = _ => h.ServerResponse(ReleaseSigner.DefaultManifest(h.Now, manifestVersion: 6));
            var svc = h.NewService();
            await svc.CheckAsync("startup");
            Assert.Null(svc.CurrentOffer);
            Assert.Equal("manifest_replay", h.Reason("update_verify_failed"));

            // An equal manifestVersion is already applied (a second Revit session sharing the state file):
            // no offer, no failure report, and the check is still recorded.
            using var h1 = new Harness();
            h1.SaveState(new UpdateState { LastAcceptedManifestVersion = 7 });
            h1.Http.Body = _ => h1.ServerResponse(ReleaseSigner.DefaultManifest(h1.Now, manifestVersion: 7));
            var svc1 = h1.NewService();
            await svc1.CheckAsync("startup");
            Assert.Null(svc1.CurrentOffer);
            Assert.DoesNotContain(h1.Telemetry, t => t.Event == "update_verify_failed");
            Assert.DoesNotContain(h1.Telemetry, t => t.Event == "update_offered");
            Assert.Equal(h1.Now, h1.State().LastCheckUtc);
            Assert.Equal(7, h1.State().LastAcceptedManifestVersion);

            // A strictly newer manifestVersion is accepted.
            using var h2 = new Harness();
            h2.SaveState(new UpdateState { LastAcceptedManifestVersion = 7 });
            h2.Http.Body = _ => h2.ServerResponse(ReleaseSigner.DefaultManifest(h2.Now, manifestVersion: 8));
            var svc2 = h2.NewService();
            await svc2.CheckAsync("startup");
            Assert.NotNull(svc2.CurrentOffer);
        }

        [Fact]
        public async Task Update_check_announces_the_build_edition_and_version()
        {
            // The server serves a Connect build only Connect releases, and it knows the edition from this
            // header. A check that sends only the key is treated as the full plugin (seen 2026-12-09: a
            // Connect build was offered, downloaded and launched the full installer).
            using var h = new Harness();
            h.Http.Body = _ => h.ServerResponse(ReleaseSigner.DefaultManifest(h.Now));
            var svc = h.NewService();
            await svc.CheckAsync("startup");
            var sent = h.Http.Last!;
            Assert.True(sent.Headers.TryGetValues(RevitMCPBridge.AgentFramework.PluginIdentity.CapabilitiesHeader, out var caps));
            Assert.Equal(RevitMCPBridge.AgentFramework.PluginIdentity.Capabilities, string.Join(",", caps!));
            Assert.True(sent.Headers.Contains(RevitMCPBridge.AgentFramework.PluginIdentity.VersionHeader));
        }

        [Fact]
        public void Each_edition_keeps_its_own_update_state_folder()
        {
            var full = UpdateState.DirectoryFor(connect: false);
            var connect = UpdateState.DirectoryFor(connect: true);
            Assert.NotEqual(full, connect);
            Assert.Equal(UpdateState.DefaultDirectory, full);          // the full plugin's folder does not move
            Assert.EndsWith("BIM Monkey Connect", connect);
        }

        [Fact]
        public async Task Tampered_envelope_from_server_is_rejected()
        {
            using var h = new Harness();
            h.Http.Body = _ =>
            {
                var j = JObject.Parse(h.ServerResponse(ReleaseSigner.DefaultManifest(h.Now)));
                var env = (JObject)j["envelope"]!;
                var bytes = Convert.FromBase64String((string)env["manifest"]!);
                bytes[10] ^= 0x01;
                env["manifest"] = Convert.ToBase64String(bytes);
                return j.ToString(Formatting.None);
            };
            var svc = h.NewService();
            await svc.CheckAsync("startup");
            Assert.Null(svc.CurrentOffer);
            Assert.Equal("signature_invalid", h.Reason("update_verify_failed"));
        }

        [Fact]
        public async Task Same_or_older_version_is_not_offered_unless_allowDowngrade()
        {
            using var h = new Harness(installed: "v0.4.20261103");
            h.Http.Body = _ => h.ServerResponse(ReleaseSigner.DefaultManifest(h.Now));
            var svc = h.NewService();
            await svc.CheckAsync("startup");
            Assert.Null(svc.CurrentOffer);
            Assert.DoesNotContain(h.Telemetry, t => t.Event == "update_verify_failed");

            using var h2 = new Harness(installed: "v0.4.20261105");
            var m = ReleaseSigner.DefaultManifest(h2.Now); m["allowDowngrade"] = true;
            h2.Http.Body = _ => h2.ServerResponse(m);
            var svc2 = h2.NewService();
            await svc2.CheckAsync("startup");
            Assert.NotNull(svc2.CurrentOffer);
        }

        [Fact]
        public async Task Release_not_listing_this_revit_year_is_ignored()
        {
            using var h = new Harness();
            var m = ReleaseSigner.DefaultManifest(h.Now); m["revitYears"] = new JArray("2027");
            h.Http.Body = _ => h.ServerResponse(m);
            var svc = h.NewService();
            await svc.CheckAsync("startup");
            Assert.Null(svc.CurrentOffer);
        }

        [Fact]
        public async Task Startup_check_runs_once_and_panel_checks_are_throttled_to_one_hour()
        {
            using var h = new Harness();
            h.Http.Body = _ => h.ServerResponse(ReleaseSigner.DefaultManifest(h.Now), available: false);
            var svc = h.NewService();

            await svc.CheckAsync("startup"); Assert.Equal(1, h.Http.Calls);
            await svc.CheckAsync("startup"); Assert.Equal(1, h.Http.Calls);
            await svc.CheckAsync("panel");   Assert.Equal(1, h.Http.Calls);
            h.Now = h.Now.AddMinutes(50);
            await svc.CheckAsync("panel");   Assert.Equal(1, h.Http.Calls);
            h.Now = h.Now.AddMinutes(15);
            await svc.CheckAsync("panel");   Assert.Equal(2, h.Http.Calls);

            // Throttle persists across service instances via lastCheckUtc.
            var svc2 = h.NewService();
            await svc2.CheckAsync("panel");  Assert.Equal(2, h.Http.Calls);
        }

        [Fact]
        public async Task Server_errors_and_garbage_never_throw()
        {
            using var h = new Harness();
            h.Http.Status = HttpStatusCode.InternalServerError;
            var svc = h.NewService();
            await svc.CheckAsync("startup");
            Assert.Null(svc.CurrentOffer);

            using var h2 = new Harness();
            h2.Http.Body = _ => "<html>not json</html>";
            await h2.NewService().CheckAsync("startup");

            using var h3 = new Harness();
            h3.Options.ApiKeyProvider = () => null;
            await h3.NewService().CheckAsync("startup");
            Assert.Equal(0, h3.Http.Calls);
        }
    }

    public class UpdateServiceDownloadTests
    {
        private static byte[] Random(int n) { var b = new byte[n]; RandomNumberGenerator.Fill(b); return b; }
        private static string Sha(byte[] b) { using var s = SHA256.Create(); return Convert.ToHexString(s.ComputeHash(b)).ToLowerInvariant(); }

        private static void Write(HttpListenerResponse r, byte[] body, bool declareLength = true, long? declaredLength = null)
        {
            if (declareLength) r.ContentLength64 = declaredLength ?? body.Length; else r.SendChunked = true;
            r.OutputStream.Write(body, 0, body.Length);
            r.OutputStream.Flush();
        }

        [Fact]
        public async Task Rejects_non_https_url()
        {
            using var h = new Harness();
            h.Options.AllowLoopbackHttp = false;
            var svc = h.NewService();
            var ok = await svc.DownloadAsync(h.Manifest(10, new string('a', 64)), "http://127.0.0.1:9/x.exe");
            Assert.False(ok);
            Assert.Equal("download_not_https", h.Reason("update_verify_failed"));
            Assert.Null(h.State().Pending);
        }

        [Fact]
        public async Task Content_length_above_manifest_size_is_refused_before_reading()
        {
            using var h = new Harness();
            var body = Random(1000);
            using var server = new LocalServer(r => Write(r, body));
            var svc = h.NewService();
            var ok = await svc.DownloadAsync(h.Manifest(999, Sha(body)), server.Url);
            Assert.False(ok);
            Assert.Equal("download_too_large", h.Reason("update_verify_failed"));
            Assert.False(Directory.Exists(svc.UpdatesDirectory) && Directory.EnumerateFiles(svc.UpdatesDirectory, "*", SearchOption.AllDirectories).Any());
        }

        [Fact]
        public async Task Chunked_body_exceeding_size_is_cut_off_at_the_cap()
        {
            using var h = new Harness();
            var body = Random(200_000);
            using var server = new LocalServer(r => Write(r, body, declareLength: false));
            var svc = h.NewService();
            var ok = await svc.DownloadAsync(h.Manifest(150_000, Sha(body)), server.Url);
            Assert.False(ok);
            Assert.Equal("download_too_large", h.Reason("update_verify_failed"));
            Assert.Null(h.State().Pending);
            Assert.Empty(Directory.Exists(svc.UpdatesDirectory) ? Directory.EnumerateFiles(svc.UpdatesDirectory, "*", SearchOption.AllDirectories) : Enumerable.Empty<string>());
        }

        [Fact]
        public async Task Short_body_is_a_size_mismatch()
        {
            using var h = new Harness();
            var body = Random(5000);
            using var server = new LocalServer(r => Write(r, body));
            var svc = h.NewService();
            var ok = await svc.DownloadAsync(h.Manifest(6000, Sha(body)), server.Url);
            Assert.False(ok);
            Assert.Equal("size_mismatch", h.Reason("update_verify_failed"));
            Assert.Null(h.State().Pending);
        }

        [Fact]
        public async Task Wrong_hash_is_rejected_and_nothing_is_kept()
        {
            using var h = new Harness();
            var body = Random(5000);
            using var server = new LocalServer(r => Write(r, body));
            var svc = h.NewService();
            var ok = await svc.DownloadAsync(h.Manifest(5000, new string('b', 64)), server.Url);
            Assert.False(ok);
            Assert.Equal("sha256_mismatch", h.Reason("update_verify_failed"));
            Assert.Empty(Directory.EnumerateFiles(svc.UpdatesDirectory, "*", SearchOption.AllDirectories));
        }

        [Fact]
        public async Task Correct_hash_but_unsigned_payload_fails_authenticode()
        {
            using var h = new Harness();
            var body = Random(5000);
            using var server = new LocalServer(r => Write(r, body));
            var svc = h.NewService();
            var progress = new List<double>();
            var ok = await svc.DownloadAsync(h.Manifest(5000, Sha(body)), server.Url, new Progress<double>(p => { lock (progress) progress.Add(p); }));
            Assert.False(ok);
            Assert.StartsWith("authenticode_wintrust_", h.Reason("update_verify_failed"));
            Assert.Null(h.State().Pending);
            Assert.Empty(Directory.EnumerateFiles(svc.UpdatesDirectory, "*", SearchOption.AllDirectories));
        }

        [Fact]
        public async Task Offer_auto_downloads_the_real_installer_and_reoffers_it_as_staged()
        {
            using var h = new Harness(installed: "v0.4.20261009a");
            h.Options.AutoDownload = true;
            var bytes = File.ReadAllBytes(ReleaseSigner.RealInstaller);
            using var server = new LocalServer(r => Write(r, bytes));
            var manifest = ReleaseSigner.DefaultManifest(h.Now, "v0.4.20261103", 7, bytes.Length, Sha(bytes));
            h.Http.Body = _ => h.ServerResponse(manifest, downloadUrl: server.Url);
            var svc = h.NewService();
            var offers = new List<UpdateOfferedEventArgs>();
            var stagedAtOffer = new List<bool>(); // DownloadAsync flips AlreadyStaged on the live offer object, so snapshot it
            svc.UpdateOffered += (s, e) => { lock (offers) { offers.Add(e); stagedAtOffer.Add(e.AlreadyStaged); } };

            await svc.CheckAsync("startup");
            Assert.NotNull(svc.AutoDownloadTask);
            await svc.AutoDownloadTask!;

            Assert.Equal(2, offers.Count);
            Assert.False(stagedAtOffer[0]);
            Assert.True(offers[1].AlreadyStaged, h.Reason("update_verify_failed") ?? "no reason");
            Assert.False(offers[1].AutoDownloadFailed);
            Assert.Same(offers[1], svc.CurrentOffer);
            Assert.Equal("v0.4.20261103", h.State().Pending?.Version);
            Assert.Contains(h.Telemetry, t => t.Event == "update_downloaded");
        }

        [Fact]
        public async Task Failed_auto_download_reoffers_with_the_retry_flag_and_nothing_staged()
        {
            using var h = new Harness(installed: "v0.4.20261009a");
            h.Options.AutoDownload = true;
            using var server = new LocalServer(r => Write(r, new byte[] { 1, 2, 3 })); // wrong bytes
            var manifest = ReleaseSigner.DefaultManifest(h.Now, "v0.4.20261103", 7, 3, Sha(new byte[] { 9, 9, 9 }));
            h.Http.Body = _ => h.ServerResponse(manifest, downloadUrl: server.Url);
            var svc = h.NewService();
            var offers = new List<UpdateOfferedEventArgs>();
            svc.UpdateOffered += (s, e) => { lock (offers) offers.Add(e); };

            await svc.CheckAsync("startup");
            await svc.AutoDownloadTask!;

            Assert.Equal(2, offers.Count);
            Assert.True(offers[1].AutoDownloadFailed);
            Assert.False(offers[1].AlreadyStaged);
            Assert.Null(h.State().Pending);
            Assert.Equal("sha256_mismatch", h.Reason("update_verify_failed"));
        }

        [Fact]
        public async Task Skipped_version_is_not_offered_again_unless_required()
        {
            using var h = new Harness();
            h.Http.Body = _ => h.ServerResponse(ReleaseSigner.DefaultManifest(h.Now));
            var svc = h.NewService();
            await svc.CheckAsync("startup");
            Assert.NotNull(svc.CurrentOffer);

            svc.SkipVersion("v0.4.20261103");
            Assert.Null(svc.CurrentOffer);
            Assert.Equal("v0.4.20261103", h.State().SkippedVersion);
            Assert.Contains(h.Telemetry, t => t.Event == "update_skipped");

            // a fresh service (new Revit session) stays quiet about the skipped version
            var svc2 = h.NewService();
            h.Now = h.Now.AddHours(2);
            UpdateOfferedEventArgs? got = null;
            svc2.UpdateOffered += (s, e) => got = e;
            await svc2.CheckAsync("startup");
            Assert.Null(got);

            // ...but a required update (installed < minSupportedVersion) ignores the skip
            var m = ReleaseSigner.DefaultManifest(h.Now, "v0.4.20261103", 8);
            m["minSupportedVersion"] = "v0.4.20261101";
            h.Http.Body = _ => h.ServerResponse(m, required: true);
            var svc3 = h.NewService();
            h.Now = h.Now.AddHours(2);
            await svc3.CheckAsync("startup");
            Assert.NotNull(svc3.CurrentOffer);
            Assert.True(svc3.CurrentOffer!.Required);
        }

        [Fact]
        public async Task Staged_installer_is_not_launched_on_shutdown_after_the_user_skips_that_version()
        {
            using var h = new Harness(installed: "v0.4.20261009a");
            var bytes = File.ReadAllBytes(ReleaseSigner.RealInstaller);
            var manifest = h.Manifest(bytes.Length, Sha(bytes));
            using var server = new LocalServer(r => Write(r, bytes));
            var svc = h.NewService();
            Assert.True(await svc.DownloadAsync(manifest, server.Url));
            var staged = h.State().Pending!.Path;
            Assert.True(File.Exists(staged));

            svc.SkipVersion(manifest.Version);

            Assert.Equal("skipped", svc.TryLaunchPendingOnShutdown());
            Assert.Null(h.State().Pending);
            Assert.False(File.Exists(staged));
            Assert.DoesNotContain(h.Telemetry, t => t.Event == "update_launched");
        }

        [Fact]
        public async Task Real_signed_installer_downloads_verifies_stages_and_reconciles()
        {
            using var h = new Harness(installed: "v0.4.20261009a");
            var bytes = File.ReadAllBytes(ReleaseSigner.RealInstaller);
            var manifest = h.Manifest(bytes.Length, Sha(bytes));
            using var server = new LocalServer(r => Write(r, bytes));

            var svc = h.NewService();
            var last = 0.0;
            var ok = await svc.DownloadAsync(manifest, server.Url, new Progress<double>(p => last = p));
            Assert.True(ok, h.Reason("update_verify_failed") ?? "no reason");

            var pending = h.State().Pending;
            Assert.NotNull(pending);
            Assert.Equal("v0.4.20261103", pending!.Version);
            Assert.Equal(7, pending.ManifestVersion);
            Assert.Equal(manifest.Sha256, pending.Sha256);
            Assert.Equal(ReleaseSigner.RealCn, pending.SignerSubjectCN);
            Assert.Contains(ReleaseSigner.RealThumbprint, pending.AllowedSignerThumbprints);
            Assert.True(File.Exists(pending.Path));
            Assert.EndsWith(Path.Combine("updates", "v0.4.20261103", "BIM Monkey Setup.exe"), pending.Path);
            Assert.False(File.Exists(pending.Path + ".partial"));
            Assert.False(File.Exists(pending.Path + ":Zone.Identifier"));
            Assert.Contains(h.Telemetry, t => t.Event == "update_downloaded");

            // The installer is NOT launched from tests; only the no-op/stale branches of the shutdown hook run.
            // Pre-launch verify + "stale" path: a service whose installed version equals pending => cleans up.
            var upgraded = new UpdateServiceOptions
            {
                ApiBase = h.Options.ApiBase, ApiKeyProvider = h.Options.ApiKeyProvider, RevitYear = "2026",
                StateDirectory = h.Dir, ReleasePublicKeyPem = h.Signer.Pem, Now = h.Options.Now, Telemetry = h.Options.Telemetry,
                Installed = PluginVersion.Parse("v0.4.20261103"),
            };
            var after = new UpdateService(upgraded);
            after.ReconcileOnStartup();
            var s = h.State();
            Assert.Null(s.Pending);
            Assert.Equal(7, s.LastAcceptedManifestVersion);
            Assert.False(File.Exists(pending.Path));
            Assert.Contains(h.Telemetry, t => t.Event == "update_applied");
            Assert.Equal("none", after.TryLaunchPendingOnShutdown());
        }

        [Fact]
        public void Reconcile_reoffers_a_staged_but_unapplied_update()
        {
            using var h = new Harness(installed: "v0.4.20261009a");
            var svc = h.NewService();
            var staged = Path.Combine(svc.UpdatesDirectory, "v0.4.20261103", "BIM Monkey Setup.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
            File.WriteAllBytes(staged, new byte[] { 1, 2, 3 });
            h.SaveState(new UpdateState
            {
                Pending = new PendingUpdate
                {
                    Version = "v0.4.20261103", Path = staged, Sha256 = new string('c', 64), ManifestVersion = 7,
                    AllowedSignerThumbprints = new List<string> { ReleaseSigner.RealThumbprint }, SignerSubjectCN = ReleaseSigner.RealCn,
                }
            });

            UpdateOfferedEventArgs? got = null;
            svc.UpdateOffered += (s, e) => got = e;
            svc.ReconcileOnStartup();

            Assert.NotNull(got);
            Assert.True(got!.AlreadyStaged);
            Assert.Equal("v0.4.20261103", got.Manifest.Version);
            Assert.NotNull(h.State().Pending);
        }

        [Fact]
        public void Shutdown_launch_refuses_a_pending_file_whose_hash_changed()
        {
            using var h = new Harness(installed: "v0.4.20261009a");
            var svc = h.NewService();
            var staged = Path.Combine(svc.UpdatesDirectory, "v0.4.20261103", "BIM Monkey Setup.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
            File.WriteAllBytes(staged, new byte[] { 1, 2, 3 }); // does not match the recorded hash (TOCTOU swap)
            h.SaveState(new UpdateState
            {
                Pending = new PendingUpdate
                {
                    Version = "v0.4.20261103", Path = staged, Sha256 = new string('c', 64), ManifestVersion = 7,
                    AllowedSignerThumbprints = new List<string> { ReleaseSigner.RealThumbprint }, SignerSubjectCN = ReleaseSigner.RealCn,
                }
            });

            Assert.Equal("verify_failed", svc.TryLaunchPendingOnShutdown());
            Assert.Equal("prelaunch_sha256_mismatch", h.Reason("update_verify_failed"));
            Assert.Null(h.State().Pending);
            Assert.False(File.Exists(staged));
        }

        [Fact]
        public void Shutdown_result_is_recorded_and_reported_as_update_shutdown_at_next_startup()
        {
            using var h = new Harness(installed: "v0.4.20261009a");
            var svc = h.NewService();
            var staged = Path.Combine(svc.UpdatesDirectory, "v0.4.20261103", "BIM Monkey Setup.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
            File.WriteAllBytes(staged, new byte[] { 1, 2, 3 });
            h.SaveState(new UpdateState
            {
                Pending = new PendingUpdate
                {
                    Version = "v0.4.20261103", Path = staged, Sha256 = new string('c', 64), ManifestVersion = 7,
                    AllowedSignerThumbprints = new List<string> { ReleaseSigner.RealThumbprint }, SignerSubjectCN = ReleaseSigner.RealCn,
                }
            });

            Assert.Equal("verify_failed", svc.TryLaunchPendingOnShutdown());
            Assert.Equal("verify_failed", h.State().LastShutdown!.Result);
            Assert.Equal("v0.4.20261103", h.State().LastShutdown!.Version);

            lock (h.Telemetry) h.Telemetry.Clear();
            h.NewService().ReconcileOnStartup();
            var evt = Assert.Single(h.Telemetry, t => t.Event == "update_shutdown");
            Assert.Equal("verify_failed", evt.Meta["result"]!.ToString());
            Assert.Equal("v0.4.20261103", evt.Meta["version"]!.ToString());
            Assert.Null(h.State().LastShutdown);
        }

        [Fact]
        public void MarkShutdownBegun_leaves_a_hook_started_record_that_the_real_decision_overwrites()
        {
            using var h = new Harness(installed: "v0.4.20261009a");
            var svc = h.NewService();
            svc.MarkShutdownBegun();
            Assert.Null(h.State().LastShutdown); // nothing staged: nothing to report
            var staged = Path.Combine(svc.UpdatesDirectory, "v0.4.20261103", "BIM Monkey Setup.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
            File.WriteAllBytes(staged, new byte[] { 1, 2, 3 });
            h.SaveState(new UpdateState
            {
                Pending = new PendingUpdate
                {
                    Version = "v0.4.20261103", Path = staged, Sha256 = new string('c', 64), ManifestVersion = 7,
                    AllowedSignerThumbprints = new List<string> { ReleaseSigner.RealThumbprint }, SignerSubjectCN = ReleaseSigner.RealCn,
                }
            });
            svc.MarkShutdownBegun();
            Assert.Equal("hook_started", h.State().LastShutdown!.Result);
            Assert.Equal("v0.4.20261103", h.State().LastShutdown!.Version);
            Assert.Equal("verify_failed", svc.TryLaunchPendingOnShutdown());
            Assert.Equal("verify_failed", h.State().LastShutdown!.Result); // the decision replaces the marker
            lock (h.Telemetry) h.Telemetry.Clear();
            h.SaveState(new UpdateState { Pending = h.State().Pending, LastShutdown = new ShutdownRecord { Result = "hook_started", Version = "v0.4.20261103", AtUtc = DateTimeOffset.UtcNow } });
            h.NewService().ReconcileOnStartup();
            var evt = Assert.Single(h.Telemetry, t => t.Event == "update_shutdown");
            Assert.Equal("hook_started", evt.Meta["result"]!.ToString());
        }

        [Fact]
        public async Task Launch_now_starts_the_installer_with_a_long_wait_and_the_shutdown_hook_does_not_launch_again()
        {
            // 2026-11-17 (Barrett): closes that never reach OnShutdown left 1117a staged for days. The banner can now
            // launch the installer first (it waits for Revit to exit) and then ask Revit to exit.
            using var h = new Harness(installed: "v0.4.20261009a");
            var launches = new List<(string Path, string Args)>();
            h.Options.LaunchInstaller = (path, args) => launches.Add((path, args));
            h.Options.OtherRevitCount = () => 0;
            var bytes = File.ReadAllBytes(ReleaseSigner.RealInstaller);
            var manifest = h.Manifest(bytes.Length, Sha(bytes));
            using var server = new LocalServer(r => Write(r, bytes));
            var svc = h.NewService();
            Assert.True(await svc.DownloadAsync(manifest, server.Url));
            var staged = h.State().Pending!.Path;

            Assert.Equal("launched", svc.TryLaunchPendingNow());
            var launch = Assert.Single(launches);
            Assert.Equal(staged, launch.Path);
            Assert.Contains("/UPDATE=1", launch.Args);
            Assert.Contains($"/WAIT={UpdateService.LaunchNowWaitSeconds}", launch.Args);
            Assert.True(svc.LaunchedThisProcess);
            Assert.Equal("launched_now", h.State().LastShutdown!.Result);
            Assert.Equal(manifest.Version, h.State().LastShutdown!.Version);
            var evt = Assert.Single(h.Telemetry, t => t.Event == "update_launched");
            Assert.Equal("now", evt.Meta["reason"]!.ToString());
            Assert.NotNull(h.State().Pending); // stays staged until the next start proves it applied

            // Revit now exits through its own command and OnShutdown runs: the hooks must not launch a second installer
            // or overwrite the record.
            svc.MarkShutdownBegun();
            Assert.Equal("launched_now", h.State().LastShutdown!.Result);
            Assert.Equal("launched", svc.TryLaunchPendingOnShutdown());
            Assert.Single(launches);
            Assert.Equal("launched_now", h.State().LastShutdown!.Result);

            // Next start on the new version: reconcile reports the close and the applied update.
            lock (h.Telemetry) h.Telemetry.Clear();
            UpdateService.ResetProcessLaunchMarkerForTests();
            h.Options.Installed = PluginVersion.Parse(manifest.Version);
            h.NewService().ReconcileOnStartup();
            Assert.Equal("launched_now", Assert.Single(h.Telemetry, t => t.Event == "update_shutdown").Meta["result"]!.ToString());
            Assert.Single(h.Telemetry, t => t.Event == "update_applied");
            Assert.Null(h.State().Pending);
        }

        [Fact]
        public async Task Launch_now_is_deferred_while_another_Revit_is_open_and_launches_nothing()
        {
            using var h = new Harness(installed: "v0.4.20261009a");
            var launches = 0;
            h.Options.LaunchInstaller = (path, args) => launches++;
            h.Options.OtherRevitCount = () => 1;
            var bytes = File.ReadAllBytes(ReleaseSigner.RealInstaller);
            var manifest = h.Manifest(bytes.Length, Sha(bytes));
            using var server = new LocalServer(r => Write(r, bytes));
            var svc = h.NewService();
            Assert.True(await svc.DownloadAsync(manifest, server.Url));
            Assert.Equal("deferred", svc.TryLaunchPendingNow());
            Assert.Equal(0, launches);
            Assert.False(svc.LaunchedThisProcess);
            Assert.Null(h.State().LastShutdown); // not a close: nothing to report at the next start
            Assert.NotNull(h.State().Pending);
        }

        [Fact]
        public async Task A_window_less_Revit_process_does_not_defer_the_install()
        {
            // Barrett 2026-11-19: three closes in a row deferred with no second project open; a Revit.exe that is
            // still unloading or was left behind by a crash has no main window and must not hold the update.
            using var h = new Harness(installed: "v0.4.20261009a");
            var launches = new List<(string Path, string Args)>();
            h.Options.LaunchInstaller = (path, args) => launches.Add((path, args));
            h.Options.OtherRevitProcesses = () => new[] { new RevitProcessInfo { Pid = 4242, HasMainWindow = false, Responding = false, Title = "" } };
            var bytes = File.ReadAllBytes(ReleaseSigner.RealInstaller);
            var manifest = h.Manifest(bytes.Length, Sha(bytes));
            using var server = new LocalServer(r => Write(r, bytes));
            var svc = h.NewService();
            Assert.True(await svc.DownloadAsync(manifest, server.Url));
            Assert.Equal("launched", svc.TryLaunchPendingNow());
            Assert.Single(launches);
            Assert.Null(svc.LastDeferBlockers);
        }

        [Fact]
        public async Task A_deferred_close_records_which_Revit_blocked_it_and_the_next_start_reports_it()
        {
            using var h = new Harness(installed: "v0.4.20261009a");
            var launches = 0;
            h.Options.LaunchInstaller = (path, args) => launches++;
            h.Options.OtherRevitProcesses = () => new[]
            {
                new RevitProcessInfo { Pid = 1001, HasMainWindow = true, Responding = true, Title = "Tower.rvt - Floor Plan: Level 1 - Autodesk Revit 2026", StartedUtc = new DateTimeOffset(2026, 11, 19, 8, 0, 0, TimeSpan.Zero) },
                new RevitProcessInfo { Pid = 1002, HasMainWindow = false, Responding = false, Title = "" },
            };
            var bytes = File.ReadAllBytes(ReleaseSigner.RealInstaller);
            var manifest = h.Manifest(bytes.Length, Sha(bytes));
            using var server = new LocalServer(r => Write(r, bytes));
            var svc = h.NewService();
            Assert.True(await svc.DownloadAsync(manifest, server.Url));

            Assert.Equal("deferred", svc.TryLaunchPendingOnShutdown());
            Assert.Equal(0, launches);
            var rec = h.State().LastShutdown!;
            Assert.Equal("deferred", rec.Result);
            Assert.Contains("pid=1001", rec.Blockers);
            Assert.Contains("Tower.rvt", rec.Blockers);
            Assert.DoesNotContain("pid=1002", rec.Blockers); // the window-less one is not a blocker
            Assert.Equal(rec.Blockers, svc.LastDeferBlockers);

            lock (h.Telemetry) h.Telemetry.Clear();
            h.NewService().ReconcileOnStartup();
            var evt = Assert.Single(h.Telemetry, t => t.Event == "update_shutdown");
            Assert.Equal("deferred", evt.Meta["result"]!.ToString());
            Assert.Contains("Tower.rvt", evt.Meta["blockers"]!.ToString());
        }

        [Fact]
        public void Launch_now_with_nothing_staged_is_none()
        {
            using var h = new Harness();
            h.Options.LaunchInstaller = (p, a) => throw new InvalidOperationException("must not launch");
            Assert.Equal("none", h.NewService().TryLaunchPendingNow());
        }

        [Fact]
        public void A_deferred_close_marks_the_next_staged_offer_so_the_banner_can_explain_it()
        {
            using var h = new Harness(installed: "v0.4.20261009a");
            var svc = h.NewService();
            var staged = Path.Combine(svc.UpdatesDirectory, "v0.4.20261103", "BIM Monkey Setup.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
            File.WriteAllBytes(staged, new byte[] { 1, 2, 3 });
            h.SaveState(new UpdateState
            {
                Pending = new PendingUpdate
                {
                    Version = "v0.4.20261103", Path = staged, Sha256 = new string('c', 64), ManifestVersion = 7,
                    AllowedSignerThumbprints = new List<string> { ReleaseSigner.RealThumbprint }, SignerSubjectCN = ReleaseSigner.RealCn,
                },
                LastShutdown = new ShutdownRecord { Result = "deferred", Version = "v0.4.20261103", AtUtc = DateTimeOffset.UtcNow, Check = "nothing_newer" },
            });
            UpdateOfferedEventArgs? offered = null;
            svc.UpdateOffered += (_, a) => offered = a;
            svc.ReconcileOnStartup();
            Assert.True(svc.LastCloseDeferredInstall);
            var evt = Assert.Single(h.Telemetry, t => t.Event == "update_shutdown");
            Assert.Equal("deferred", evt.Meta["result"]!.ToString());
            Assert.NotNull(offered);
            Assert.True(offered!.AlreadyStaged);
            Assert.True(offered.DeferredAtLastClose);
        }

        [Fact]
        public void Startup_with_a_staged_update_and_no_shutdown_record_reports_hook_not_run()
        {
            using var h = new Harness(installed: "v0.4.20261009a");
            var svc = h.NewService();
            var staged = Path.Combine(svc.UpdatesDirectory, "v0.4.20261103", "BIM Monkey Setup.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
            File.WriteAllBytes(staged, new byte[] { 1, 2, 3 });
            h.SaveState(new UpdateState
            {
                Pending = new PendingUpdate
                {
                    Version = "v0.4.20261103", Path = staged, Sha256 = new string('c', 64), ManifestVersion = 7,
                    AllowedSignerThumbprints = new List<string> { ReleaseSigner.RealThumbprint }, SignerSubjectCN = ReleaseSigner.RealCn,
                }
            });

            svc.ReconcileOnStartup();
            var evt = Assert.Single(h.Telemetry, t => t.Event == "update_shutdown");
            Assert.Equal("hook_not_run", evt.Meta["result"]!.ToString());
            Assert.NotNull(h.State().Pending); // still re-offered, nothing destroyed
        }

        [Fact]
        public void Shutdown_check_replaces_a_stale_staged_build_with_the_newest_release()
        {
            using var h = new Harness(installed: "v0.4.20261009a");
            h.Options.AutoDownload = true;
            h.Options.ShutdownCheckBudget = TimeSpan.FromSeconds(30);
            var svc = h.NewService();
            // An older build was staged earlier in the session (day 1 of the week).
            var stale = Path.Combine(svc.UpdatesDirectory, "v0.4.20261103", "BIM Monkey Setup.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(stale)!);
            File.WriteAllBytes(stale, new byte[] { 1, 2, 3 });
            h.SaveState(new UpdateState
            {
                LastAcceptedManifestVersion = 7,
                Pending = new PendingUpdate
                {
                    Version = "v0.4.20261103", Path = stale, Sha256 = new string('c', 64), ManifestVersion = 7,
                    AllowedSignerThumbprints = new List<string> { ReleaseSigner.RealThumbprint }, SignerSubjectCN = ReleaseSigner.RealCn,
                }
            });
            // The server now has day 7.
            var bytes = File.ReadAllBytes(ReleaseSigner.RealInstaller);
            using var server = new LocalServer(r => Write(r, bytes));
            var newer = ReleaseSigner.DefaultManifest(h.Now, "v0.4.20261109", 9, bytes.Length, Sha(bytes));
            h.Http.Body = _ => h.ServerResponse(newer, downloadUrl: server.Url);
            var offers = 0; svc.UpdateOffered += (s, e) => offers++;

            Assert.Equal("downloaded_newer", svc.RunShutdownCheck());
            Assert.Equal("v0.4.20261109", h.State().Pending?.Version);
            Assert.False(File.Exists(stale), "the superseded installer is deleted");
            Assert.Equal(0, offers); // no banner while Revit is closing
            Assert.Contains(h.Telemetry, t => t.Event == "update_offered" && t.Meta["reason"]!.ToString() == "shutdown");
        }

        [Fact]
        public void Shutdown_check_that_runs_out_of_time_leaves_the_staged_build_in_place()
        {
            using var h = new Harness(installed: "v0.4.20261009a");
            h.Options.AutoDownload = true;
            h.Options.ShutdownCheckBudget = TimeSpan.FromMilliseconds(1);
            h.Http.Body = _ => { Thread.Sleep(300); return h.ServerResponse(ReleaseSigner.DefaultManifest(h.Now, "v0.4.20261109", 9, 3, new string('d', 64))); };
            var svc = h.NewService();
            h.SaveState(new UpdateState { Pending = new PendingUpdate { Version = "v0.4.20261103", Path = Path.Combine(h.Dir, "x.exe"), Sha256 = new string('c', 64), ManifestVersion = 7, AllowedSignerThumbprints = new List<string>(), SignerSubjectCN = "x" } });

            Assert.Equal("check_timeout", svc.RunShutdownCheck());
            Assert.Equal("v0.4.20261103", h.State().Pending?.Version);
        }

        [Fact]
        public void Shutdown_check_with_nothing_newer_reports_so()
        {
            using var h = new Harness(installed: "v0.4.20261009a");
            h.Http.Body = _ => h.ServerResponse(ReleaseSigner.DefaultManifest(h.Now, "v0.4.20261103", 7, 3, new string('c', 64)), available: false);
            Assert.Equal("nothing_newer", h.NewService().RunShutdownCheck());
        }

        [Fact]
        public async Task Periodic_timer_checks_the_server_without_the_pane_being_reopened()
        {
            using var h = new Harness(installed: "v0.4.20261009a");
            h.Options.PeriodicCheckInterval = TimeSpan.FromMilliseconds(60);
            h.Options.PanelCheckInterval = TimeSpan.Zero; // the harness clock is frozen, so any positive throttle would never expire
            h.Http.Body = _ => h.ServerResponse(ReleaseSigner.DefaultManifest(h.Now, "v0.4.20261103", 7, 3, new string('c', 64)), available: false);
            var svc = h.NewService();
            svc.StartPeriodicChecks();
            try
            {
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (h.Http.Calls < 2 && DateTime.UtcNow < deadline) await Task.Delay(20);
                Assert.True(h.Http.Calls >= 2, $"timer checks: {h.Http.Calls}");
            }
            finally { svc.StopPeriodicChecks(); }
        }

        [Fact]
        public void Shutdown_launch_with_nothing_pending_is_a_noop()
        {
            using var h = new Harness();
            Assert.Equal("none", h.NewService().TryLaunchPendingOnShutdown());
        }

        [Fact]
        public void State_file_roundtrips_and_tolerates_corruption()
        {
            using var h = new Harness();
            var path = Path.Combine(h.Dir, UpdateState.FileName);
            new UpdateState { LastAcceptedManifestVersion = 3, LastOfferedVersion = "v0.4.20261103", LastCheckUtc = h.Now }.Save(path);
            var s = UpdateState.Load(path);
            Assert.Equal(3, s.LastAcceptedManifestVersion);
            Assert.Equal("v0.4.20261103", s.LastOfferedVersion);
            Assert.Equal(h.Now, s.LastCheckUtc);
            Assert.Empty(Directory.EnumerateFiles(h.Dir, "*.tmp"));

            File.WriteAllText(path, "{ not json");
            Assert.Equal(0, UpdateState.Load(path).LastAcceptedManifestVersion);
        }
    }
}
