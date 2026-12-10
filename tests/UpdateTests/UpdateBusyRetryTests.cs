using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using RevitMCPBridge.Update;
using Xunit;

namespace RevitMCPBridge.UpdateTests
{
    // 2026-12-09: two add-ins sharing one update folder reached for the same file in the same second. The loser got
    // "file in use", showed "could not be downloaded and verified", and succeeded by itself 68 s later. A failure of
    // that kind is now retried quietly, and if it persists the banner says "not finished yet", not "not verified".
    public class UpdateBusyRetryTests
    {
        private static string Sha(byte[] b) { using var s = SHA256.Create(); return Convert.ToHexString(s.ComputeHash(b)).ToLowerInvariant(); }
        private static void Write(HttpListenerResponse r, byte[] body)
        {
            r.ContentLength64 = body.Length;
            r.OutputStream.Write(body, 0, body.Length);
            r.OutputStream.Close();
        }
        private static string PartialPath(UpdateService svc, string version)
        {
            var dir = Path.Combine(svc.UpdatesDirectory, version);
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, UpdateService.InstallerFileName + ".partial");
        }

        [Fact]
        public async Task A_download_blocked_by_a_file_in_use_is_retried_quietly_and_ends_staged()
        {
            using var h = new Harness(installed: "v0.4.20261009a");
            h.Options.AutoDownload = true;
            h.Options.AutoDownloadRetryDelays = new[] { TimeSpan.FromMilliseconds(400), TimeSpan.FromMilliseconds(400) };
            var bytes = File.ReadAllBytes(ReleaseSigner.RealInstaller);
            using var server = new LocalServer(r => Write(r, bytes));
            var manifest = ReleaseSigner.DefaultManifest(h.Now, "v0.4.20261103", 7, bytes.Length, Sha(bytes));
            h.Http.Body = _ => h.ServerResponse(manifest, downloadUrl: server.Url);
            var svc = h.NewService();
            var offers = new List<UpdateOfferedEventArgs>();
            svc.UpdateOffered += (s, e) => { lock (offers) offers.Add(e); };

            // The other add-in is mid-download: its partial file is open for writing.
            var partial = PartialPath(svc, "v0.4.20261103");
            var other = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None);
            try
            {
                await svc.CheckAsync("startup");
                for (var i = 0; i < 100 && !h.Telemetry.Any(t => t.Event == "update_verify_failed"); i++) await Task.Delay(20);
            }
            finally { other.Dispose(); File.Delete(partial); }   // the other add-in finishes
            await svc.AutoDownloadTask!;

            Assert.StartsWith("download_exception:", h.Reason("update_verify_failed"));
            Assert.Equal(2, offers.Count);                  // the first offer, then staged; no failure shown in between
            Assert.True(offers[1].AlreadyStaged);
            Assert.False(offers[1].AutoDownloadFailed);
            Assert.False(offers[1].AutoDownloadBusy);
            Assert.Equal("v0.4.20261103", h.State().Pending?.Version);
        }

        [Fact]
        public async Task A_file_still_in_use_after_the_retries_is_reported_as_busy_not_as_unverified()
        {
            using var h = new Harness(installed: "v0.4.20261009a");
            h.Options.AutoDownload = true;
            h.Options.AutoDownloadRetryDelays = new[] { TimeSpan.FromMilliseconds(30), TimeSpan.FromMilliseconds(30) };
            var bytes = File.ReadAllBytes(ReleaseSigner.RealInstaller);
            using var server = new LocalServer(r => Write(r, bytes));
            var manifest = ReleaseSigner.DefaultManifest(h.Now, "v0.4.20261103", 7, bytes.Length, Sha(bytes));
            h.Http.Body = _ => h.ServerResponse(manifest, downloadUrl: server.Url);
            var svc = h.NewService();
            var offers = new List<UpdateOfferedEventArgs>();
            svc.UpdateOffered += (s, e) => { lock (offers) offers.Add(e); };

            var partial = PartialPath(svc, "v0.4.20261103");
            using (new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await svc.CheckAsync("startup");
                await svc.AutoDownloadTask!;
            }

            Assert.Equal(2, offers.Count);
            Assert.True(offers[1].AutoDownloadFailed);
            Assert.True(offers[1].AutoDownloadBusy);
            Assert.False(offers[1].AlreadyStaged);
            Assert.Null(h.State().Pending);
            Assert.Equal(3, h.Telemetry.Count(x => x.Event == "update_verify_failed"));   // first try + two retries
        }

        [Fact]
        public async Task A_file_that_fails_its_hash_is_never_retried_and_never_called_busy()
        {
            using var h = new Harness(installed: "v0.4.20261009a");
            h.Options.AutoDownload = true;
            h.Options.AutoDownloadRetryDelays = new[] { TimeSpan.FromMilliseconds(30), TimeSpan.FromMilliseconds(30) };
            var hits = 0;
            using var server = new LocalServer(r => { Interlocked.Increment(ref hits); Write(r, new byte[] { 1, 2, 3 }); });
            var manifest = ReleaseSigner.DefaultManifest(h.Now, "v0.4.20261103", 7, 3, Sha(new byte[] { 9, 9, 9 }));
            h.Http.Body = _ => h.ServerResponse(manifest, downloadUrl: server.Url);
            var svc = h.NewService();
            var offers = new List<UpdateOfferedEventArgs>();
            svc.UpdateOffered += (s, e) => { lock (offers) offers.Add(e); };

            await svc.CheckAsync("startup");
            await svc.AutoDownloadTask!;

            Assert.Equal(1, hits);
            Assert.Equal("sha256_mismatch", h.Reason("update_verify_failed"));
            Assert.True(offers[1].AutoDownloadFailed);
            Assert.False(offers[1].AutoDownloadBusy);
        }

        [Theory]
        [InlineData("download_exception:IOException", true)]
        [InlineData("download_exception:HttpRequestException", true)]
        [InlineData("download_exception:TaskCanceledException", true)]
        [InlineData("sha256_mismatch", false)]
        [InlineData("size_mismatch", false)]
        [InlineData("download_too_large", false)]
        [InlineData("authenticode_untrusted", false)]
        [InlineData("manifest_replay", false)]
        [InlineData("download_exception:InvalidOperationException", false)]
        [InlineData(null, false)]
        public void Only_write_and_network_failures_count_as_clearing_by_themselves(string reason, bool transient)
            => Assert.Equal(transient, UpdateService.IsTransientDownloadFailure(reason));
    }
}
