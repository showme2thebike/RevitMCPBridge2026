using System;
using System.IO;
using RevitMCPBridge.AgentFramework;

namespace RevitMCPBridge2026.Connect
{
    /// <summary>
    /// Where BIM Monkey Connect keeps the key a user signs in with (ribbon: Sign In).
    ///
    /// The App Store package has no installer wizard, so nothing writes the key file the full plugin's
    /// installer creates in Documents. The key is sealed with Windows DPAPI for the current user and kept
    /// beside Connect's update state; it is never written in plaintext. Pure .NET, no Revit types.
    /// </summary>
    public static class ConnectKeyStore
    {
        public static string StorePath { get; set; } = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BIM Monkey Connect", "account.bin");

        /// <summary>A BIM Monkey key: "bm_" followed by letters, digits, '_' or '-', with no spaces.</summary>
        public static bool LooksLikeKey(string value)
        {
            if (string.IsNullOrEmpty(value)) return false;
            var v = value.Trim();
            if (v.Length < 20 || v.Length > 200 || !v.StartsWith("bm_", StringComparison.Ordinal)) return false;
            foreach (var c in v)
                if (!(char.IsLetterOrDigit(c) || c == '_' || c == '-')) return false;
            return true;
        }

        /// <summary>The signed-in key, or null when nobody has signed in or the file cannot be opened by this user.</summary>
        public static string Read()
        {
            try
            {
                if (!File.Exists(StorePath)) return null;
                var sealedText = File.ReadAllText(StorePath).Trim();
                if (!ProtectedSecret.IsProtected(sealedText)) return null;   // never trust a plaintext file here
                var key = ProtectedSecret.Unprotect(sealedText);
                return LooksLikeKey(key) ? key.Trim() : null;
            }
            catch { return null; }
        }

        /// <summary>Seals and stores the key. Returns false, and stores nothing, when the value is not a key.</summary>
        public static bool Save(string key)
        {
            if (!LooksLikeKey(key)) return false;
            try
            {
                var dir = Path.GetDirectoryName(StorePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(StorePath, ProtectedSecret.Protect(key.Trim()));
                return true;
            }
            catch { return false; }
        }

        /// <summary>Sign out: removes the stored key. Never throws.</summary>
        public static void Clear()
        {
            try { if (File.Exists(StorePath)) File.Delete(StorePath); } catch { }
        }
    }
}
