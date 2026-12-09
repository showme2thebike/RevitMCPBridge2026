#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;

namespace RevitMCPBridge.Update
{
    /// <summary>A downloaded-and-verified installer waiting for the last Revit instance to exit.</summary>
    public sealed class PendingUpdate
    {
        [JsonProperty("version")] public string Version { get; set; } = "";
        [JsonProperty("path")] public string Path { get; set; } = "";
        [JsonProperty("sha256")] public string Sha256 { get; set; } = "";
        [JsonProperty("manifestVersion")] public long ManifestVersion { get; set; }
        // Needed for the pre-launch re-verification (R4); copied from the signed manifest at download time.
        [JsonProperty("allowedSignerThumbprints")] public List<string> AllowedSignerThumbprints { get; set; } = new List<string>();
        [JsonProperty("signerSubjectCN")] public string SignerSubjectCN { get; set; } = "";
    }

    /// <summary>
    /// What TryLaunchPendingOnShutdown decided the last time Revit closed. Written at shutdown (no network there),
    /// reported as the `update_shutdown` telemetry event at the next startup, then cleared (2026-11-10).
    /// </summary>
    public sealed class ShutdownRecord
    {
        [JsonProperty("result")] public string Result { get; set; } = "";
        [JsonProperty("version")] public string? Version { get; set; }
        [JsonProperty("atUtc")] public DateTimeOffset AtUtc { get; set; }
        /// <summary>Outcome of the last-chance server check that ran just before the launch decision.</summary>
        [JsonProperty("check")] public string? Check { get; set; }
        /// <summary>
        /// For a 'deferred' result (2026-11-19): the other Revit.exe process(es) that blocked the install, one per
        /// "pid=… window='…' started=… responding=…" entry separated by " | ". Barrett closed Revit three times in a
        /// row and every close deferred; without this nobody can tell a second project from a stray background Revit.
        /// </summary>
        [JsonProperty("blockers")] public string? Blockers { get; set; }
    }

    /// <summary>
    /// %LOCALAPPDATA%\BIM Monkey\update-state.json — the only persisted updater state
    /// (docs/plugin-auto-update.md §3.4). Written atomically (temp file + move).
    /// </summary>
    public sealed class UpdateState
    {
        public const string FileName = "update-state.json";

        [JsonProperty("lastAcceptedManifestVersion")] public long LastAcceptedManifestVersion { get; set; }
        [JsonProperty("lastCheckUtc")] public DateTimeOffset? LastCheckUtc { get; set; }
        [JsonProperty("lastOfferedVersion")] public string? LastOfferedVersion { get; set; }
        [JsonProperty("skippedVersion")] public string? SkippedVersion { get; set; }
        [JsonProperty("pending")] public PendingUpdate? Pending { get; set; }
        [JsonProperty("lastShutdown")] public ShutdownRecord? LastShutdown { get; set; }

        public static string DefaultDirectory => DirectoryFor(connect: false);

        /// <summary>
        /// Each edition keeps its own update state and staged downloads. Both can be installed in one
        /// Revit; with one shared folder each acted on the other's pending installer.
        /// </summary>
        public static string DirectoryFor(bool connect) =>
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                connect ? "BIM Monkey Connect" : "BIM Monkey");

        /// <summary>Loads the state file; a missing or corrupt file yields a fresh state (never throws).</summary>
        public static UpdateState Load(string path)
        {
            try
            {
                if (!File.Exists(path)) return new UpdateState();
                var text = File.ReadAllText(path);
                var state = JsonConvert.DeserializeObject<UpdateState>(text);
                return state ?? new UpdateState();
            }
            catch { return new UpdateState(); }
        }

        public void Save(string path)
        {
            var dir = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(tmp, JsonConvert.SerializeObject(this, Formatting.Indented));
            try { File.Move(tmp, path, overwrite: true); }
            catch { try { File.Delete(tmp); } catch { } throw; }
        }
    }
}
