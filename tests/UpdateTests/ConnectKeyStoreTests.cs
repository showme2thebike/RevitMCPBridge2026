using System;
using System.IO;
using RevitMCPBridge2026.Connect;
using Xunit;

namespace RevitMCPBridge.UpdateTests
{
    // The key a user signs in with from the Connect ribbon. The store-installed add-in has no installer
    // wizard, so this file is the only place that key lives.
    [Collection("ConnectKeyStore")]
    public class ConnectKeyStoreTests : IDisposable
    {
        private readonly string _original = ConnectKeyStore.StorePath;
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "bm-cks-" + Guid.NewGuid().ToString("N"));
        private const string Key = "bm_test_0123456789abcdefghijklmnop";

        public ConnectKeyStoreTests() { ConnectKeyStore.StorePath = Path.Combine(_dir, "account.bin"); }
        public void Dispose()
        {
            ConnectKeyStore.StorePath = _original;
            try { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); } catch { }
        }

        [Theory]
        [InlineData("bm_test_0123456789abcdefghijklmnop", true)]
        [InlineData("  bm_test_0123456789abcdefghijklmnop  ", true)]
        [InlineData("bm_short", false)]
        [InlineData("sk-ant-0123456789abcdefghijklmnop", false)]
        [InlineData("bm_has a space_0123456789abcdef", false)]
        [InlineData("bm_semi;colon_0123456789abcdefgh", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void Only_a_BIM_Monkey_key_is_accepted(string value, bool expected)
        {
            Assert.Equal(expected, ConnectKeyStore.LooksLikeKey(value));
        }

        [Fact]
        public void Nothing_stored_reads_as_not_signed_in()
        {
            Assert.Null(ConnectKeyStore.Read());
        }

        [Fact]
        public void A_saved_key_round_trips_and_is_not_on_disk_in_plaintext()
        {
            Assert.True(ConnectKeyStore.Save("  " + Key + " "));
            Assert.Equal(Key, ConnectKeyStore.Read());
            var onDisk = File.ReadAllText(ConnectKeyStore.StorePath);
            Assert.DoesNotContain(Key, onDisk);
            Assert.StartsWith("dpapi:", onDisk);
        }

        [Fact]
        public void A_value_that_is_not_a_key_is_never_stored()
        {
            Assert.False(ConnectKeyStore.Save("not a key"));
            Assert.False(File.Exists(ConnectKeyStore.StorePath));
        }

        [Fact]
        public void A_plaintext_or_damaged_file_reads_as_not_signed_in()
        {
            Directory.CreateDirectory(_dir);
            File.WriteAllText(ConnectKeyStore.StorePath, Key);                     // plaintext is never trusted here
            Assert.Null(ConnectKeyStore.Read());
            File.WriteAllText(ConnectKeyStore.StorePath, "dpapi:not-base64!!");    // damaged
            Assert.Null(ConnectKeyStore.Read());
        }

        [Fact]
        public void Sign_out_removes_the_key()
        {
            Assert.True(ConnectKeyStore.Save(Key));
            ConnectKeyStore.Clear();
            Assert.Null(ConnectKeyStore.Read());
            ConnectKeyStore.Clear();   // a second sign-out is harmless
        }
    }
}
