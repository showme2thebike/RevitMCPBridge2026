using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace RevitMCPBridge.AgentFramework
{
    /// <summary>
    /// The agent's local state (memories, learned preferences, the saved chat session) belongs to the
    /// signed-in firm, not to the Windows account. Everything lives under
    /// <c>~/.bimops/firms/&lt;firmId&gt;/</c>, so a different BIM Monkey key on the same machine starts
    /// with that firm's own state and never reads another firm's.
    ///
    /// The firm id comes from the server (the session token names it). A key seen before resolves from
    /// a local map without a network call. When the server cannot be reached the first time a key is
    /// used, the state goes to an isolated <c>pending-&lt;keyHash&gt;</c> folder and is moved to the firm
    /// folder once the id is known. Files written by builds that predate this (one shared set per
    /// Windows account) are adopted once, by the firm the installer set up on this machine.
    /// </summary>
    internal static class FirmScope
    {
        private const string SessionUrl = "https://bimmonkey-production.up.railway.app/api/auth/session";
        private const string NoKeyScope = "_nokey";
        private const string PendingPrefix = "pending-";
        private static readonly object Gate = new object();

        /// <summary>Base folder; tests point this at a temp directory.</summary>
        internal static string Root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".bimops");

        /// <summary>Asks the server which firm a key belongs to; null when it cannot say. Tests replace it.</summary>
        internal static Func<string, int?> Resolver = ResolveFromServer;

        /// <summary>"11", "pending-ab12…", or "_nokey". Never null, so a path is always firm-scoped.</summary>
        public static string Current { get; private set; } = NoKeyScope;

        /// <summary>The firm id when the server has confirmed it, else null.</summary>
        public static int? FirmId { get; private set; }

        public static string Dir => Path.Combine(Root, "firms", Current);
        public static string MemoryDir => Path.Combine(Dir, "memory");
        public static string MemoryFile => Path.Combine(MemoryDir, "memories.json");
        public static string SessionFile => Path.Combine(Dir, "session.json");
        public static string PreferencesFile => Path.Combine(Dir, "preferences.json");

        private static string MapFile => Path.Combine(Root, "firm-scope.json");

        /// <summary>
        /// Points the scope at the firm that owns <paramref name="apiKey"/>. Returns true when the scope
        /// changed, so the caller reloads whatever it read from the old one.
        /// </summary>
        /// <param name="installerKey">The key the installer wrote for this machine; only that firm adopts pre-scope files.</param>
        /// <param name="legacyFiles">Pre-scope file paths mapped to their scoped destinations (evaluated after the scope is set).</param>
        public static bool Activate(string apiKey, string installerKey = null,
            Func<IEnumerable<KeyValuePair<string, string>>> legacyFiles = null)
        {
            lock (Gate)
            {
                var before = Current;
                apiKey = apiKey?.Trim();
                if (string.IsNullOrEmpty(apiKey))
                {
                    Current = NoKeyScope;
                    FirmId = null;
                    return before != Current;
                }

                var hash = KeyHash(apiKey);
                var pending = PendingPrefix + hash;
                var id = ReadMap(hash);
                if (id == null)
                {
                    try { id = Resolver?.Invoke(apiKey); } catch { id = null; }
                    if (id != null) WriteMap(hash, id.Value);
                }

                FirmId = id;
                Current = id != null ? id.Value.ToString() : pending;

                try
                {
                    // State written while the id was unknown follows the key to its firm folder.
                    var pendingDir = Path.Combine(Root, "firms", pending);
                    if (id != null && Directory.Exists(pendingDir) && !Directory.Exists(Dir))
                    {
                        Directory.CreateDirectory(Path.Combine(Root, "firms"));
                        Directory.Move(pendingDir, Dir);
                    }

                    var isInstallerFirm = !string.IsNullOrEmpty(installerKey) &&
                        string.Equals(apiKey, installerKey.Trim(), StringComparison.Ordinal);
                    if (isInstallerFirm && legacyFiles != null)
                    {
                        foreach (var pair in legacyFiles())
                            AdoptLegacy(pair.Key, pair.Value);
                    }
                }
                catch { /* state stays where it was; the scope itself is already correct */ }

                return before != Current;
            }
        }

        /// <summary>Moves one pre-scope file into the scope unless the scope already has its own.</summary>
        private static void AdoptLegacy(string legacyPath, string scopedPath)
        {
            try
            {
                if (string.IsNullOrEmpty(legacyPath) || !File.Exists(legacyPath)) return;
                if (File.Exists(scopedPath)) return;
                Directory.CreateDirectory(Path.GetDirectoryName(scopedPath));
                File.Move(legacyPath, scopedPath);
            }
            catch { /* best effort: an unreadable legacy file is simply not adopted */ }
        }

        /// <summary>Short, stable, non-reversible name for a key. The key itself is never written here.</summary>
        internal static string KeyHash(string apiKey)
        {
            using (var sha = SHA256.Create())
            {
                var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(apiKey ?? ""));
                var sb = new StringBuilder(16);
                for (var i = 0; i < 8; i++) sb.Append(bytes[i].ToString("x2"));
                return sb.ToString();
            }
        }

        private static int? ReadMap(string hash)
        {
            try
            {
                if (!File.Exists(MapFile)) return null;
                var v = JObject.Parse(File.ReadAllText(MapFile))[hash];
                return v == null ? (int?)null : v.ToObject<int>();
            }
            catch { return null; }
        }

        private static void WriteMap(string hash, int firmId)
        {
            try
            {
                Directory.CreateDirectory(Root);
                JObject map;
                try { map = File.Exists(MapFile) ? JObject.Parse(File.ReadAllText(MapFile)) : new JObject(); }
                catch { map = new JObject(); }
                map[hash] = firmId;
                File.WriteAllText(MapFile, map.ToString());
            }
            catch { /* next start asks the server again */ }
        }

        /// <summary>Reads the firm id out of a session token ("&lt;base64url payload&gt;.&lt;signature&gt;").</summary>
        internal static int? FirmIdFromToken(string token)
        {
            try
            {
                if (string.IsNullOrEmpty(token)) return null;
                var part = token.Split('.')[0].Replace('-', '+').Replace('_', '/');
                switch (part.Length % 4) { case 2: part += "=="; break; case 3: part += "="; break; }
                var payload = JObject.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(part)));
                var id = payload["firmId"];
                return id == null ? (int?)null : id.ToObject<int>();
            }
            catch { return null; }
        }

        /// <summary>One bounded call; runs off the caller's context so a UI thread can wait on it safely.</summary>
        private static int? ResolveFromServer(string apiKey)
        {
            try
            {
                var task = Task.Run(async () =>
                {
                    using (var client = new HttpClient { Timeout = TimeSpan.FromSeconds(4) })
                    {
                        client.DefaultRequestHeaders.Add("Authorization", "Bearer " + apiKey);
                        PluginIdentity.Stamp(client.DefaultRequestHeaders);
                        using (var content = new StringContent("{}", Encoding.UTF8, "application/json"))
                        using (var resp = await client.PostAsync(SessionUrl, content).ConfigureAwait(false))
                        {
                            if (!resp.IsSuccessStatusCode) return (int?)null;
                            var body = JObject.Parse(await resp.Content.ReadAsStringAsync().ConfigureAwait(false));
                            return FirmIdFromToken(body["token"]?.ToString());
                        }
                    }
                });
                return task.Wait(TimeSpan.FromSeconds(5)) ? task.Result : null;
            }
            catch { return null; }
        }

        /// <summary>Tests only: back to the unsigned state.</summary>
        internal static void ResetForTests()
        {
            lock (Gate) { Current = NoKeyScope; FirmId = null; }
        }
    }
}
