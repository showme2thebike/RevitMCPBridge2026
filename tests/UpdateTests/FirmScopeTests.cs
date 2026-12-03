using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using RevitMCPBridge.AgentFramework;
using Xunit;

namespace RevitMCPBridge.UpdateTests
{
    // 2026-12-03: a workstation signed in as one firm kept feeding that firm's local memories ("Wood Studio firm
    // standards… Seattle") to the chat after a different firm's key was entered. Local state is per firm now.
    [Collection("FirmScope")]
    public class FirmScopeTests : IDisposable
    {
        private readonly string _root;
        private readonly string _oldRoot;
        private readonly Func<string, int?> _oldResolver;
        private int _resolverCalls;

        public FirmScopeTests()
        {
            _oldRoot = FirmScope.Root;
            _oldResolver = FirmScope.Resolver;
            _root = Path.Combine(Path.GetTempPath(), "firmscope-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
            FirmScope.Root = _root;
            FirmScope.ResetForTests();
            Serve(new Dictionary<string, int?> { ["key-eleven"] = 11, ["key-thirtythree"] = 33 });
        }

        public void Dispose()
        {
            FirmScope.Root = _oldRoot;
            FirmScope.Resolver = _oldResolver;
            FirmScope.ResetForTests();
            try { Directory.Delete(_root, true); } catch { }
        }

        private void Serve(Dictionary<string, int?> firms)
            => FirmScope.Resolver = k => { _resolverCalls++; return firms.TryGetValue(k, out var id) ? id : null; };

        private static void Write(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, text);
        }

        [Fact]
        public void Each_firm_gets_its_own_folder_and_never_sees_the_other_firms_memory()
        {
            Assert.True(FirmScope.Activate("key-eleven"));
            Assert.Equal("11", FirmScope.Current);
            Assert.Equal(11, FirmScope.FirmId);
            Write(FirmScope.MemoryFile, "[\"Wood Studio firm standards\"]");
            var elevenFile = FirmScope.MemoryFile;

            Assert.True(FirmScope.Activate("key-thirtythree"));
            Assert.Equal("33", FirmScope.Current);
            Assert.NotEqual(elevenFile, FirmScope.MemoryFile);
            Assert.False(File.Exists(FirmScope.MemoryFile));
            Assert.False(File.Exists(FirmScope.SessionFile));
            Assert.False(File.Exists(FirmScope.PreferencesFile));

            Assert.True(FirmScope.Activate("key-eleven"));
            Assert.Equal("[\"Wood Studio firm standards\"]", File.ReadAllText(FirmScope.MemoryFile));
        }

        [Fact]
        public void Same_key_again_reports_no_change_and_does_not_ask_the_server_twice()
        {
            Assert.True(FirmScope.Activate("key-eleven"));
            Assert.False(FirmScope.Activate("key-eleven"));
            FirmScope.ResetForTests();
            FirmScope.Activate(" key-eleven \r\n");
            Assert.Equal("11", FirmScope.Current);
            Assert.Equal(1, _resolverCalls);
        }

        [Fact]
        public void The_key_itself_is_never_written_to_the_scope_map()
        {
            FirmScope.Activate("key-eleven");
            var map = File.ReadAllText(Path.Combine(_root, "firm-scope.json"));
            Assert.DoesNotContain("key-eleven", map);
            Assert.Contains(FirmScope.KeyHash("key-eleven"), map);
        }

        [Fact]
        public void No_key_is_its_own_empty_scope()
        {
            FirmScope.Activate("key-eleven");
            Write(FirmScope.MemoryFile, "[]");
            Assert.True(FirmScope.Activate(null));
            Assert.Equal("_nokey", FirmScope.Current);
            Assert.Null(FirmScope.FirmId);
            Assert.False(File.Exists(FirmScope.MemoryFile));
        }

        [Fact]
        public void Offline_first_use_is_isolated_and_follows_the_key_once_the_firm_is_known()
        {
            Serve(new Dictionary<string, int?>());
            FirmScope.Activate("key-new");
            Assert.StartsWith("pending-", FirmScope.Current);
            Assert.Null(FirmScope.FirmId);
            Write(FirmScope.MemoryFile, "[\"learned offline\"]");

            Serve(new Dictionary<string, int?> { ["key-new"] = 77 });
            Assert.True(FirmScope.Activate("key-new"));
            Assert.Equal("77", FirmScope.Current);
            Assert.Equal("[\"learned offline\"]", File.ReadAllText(FirmScope.MemoryFile));
            Assert.False(Directory.Exists(Path.Combine(_root, "firms", "pending-" + FirmScope.KeyHash("key-new"))));
        }

        [Fact]
        public void A_resolver_that_throws_is_treated_as_offline()
        {
            FirmScope.Resolver = _ => throw new InvalidOperationException("network down");
            FirmScope.Activate("key-eleven");
            Assert.StartsWith("pending-", FirmScope.Current);
        }

        [Fact]
        public void Pre_scope_files_are_adopted_once_by_the_installer_firm_only()
        {
            var legacyMemory = Path.Combine(_root, "memory", "memories.json");
            var legacySession = Path.Combine(_root, "session.json");
            Write(legacyMemory, "[\"old shared memory\"]");
            Write(legacySession, "old session");
            Func<IEnumerable<KeyValuePair<string, string>>> legacy = () => new[]
            {
                new KeyValuePair<string, string>(legacyMemory, FirmScope.MemoryFile),
                new KeyValuePair<string, string>(legacySession, FirmScope.SessionFile),
            };

            // A test key pasted into Settings is not the firm this machine was installed for.
            FirmScope.Activate("key-thirtythree", "key-eleven", legacy);
            Assert.False(File.Exists(FirmScope.MemoryFile));
            Assert.True(File.Exists(legacyMemory));

            FirmScope.Activate("key-eleven", "key-eleven", legacy);
            Assert.Equal("[\"old shared memory\"]", File.ReadAllText(FirmScope.MemoryFile));
            Assert.Equal("old session", File.ReadAllText(FirmScope.SessionFile));
            Assert.False(File.Exists(legacyMemory));
            Assert.False(File.Exists(legacySession));
        }

        [Fact]
        public void Adoption_never_overwrites_state_the_firm_already_has()
        {
            var legacyMemory = Path.Combine(_root, "memory", "memories.json");
            FirmScope.Activate("key-eleven");
            Write(FirmScope.MemoryFile, "[\"current\"]");
            Write(legacyMemory, "[\"stale\"]");
            FirmScope.Activate("key-eleven", "key-eleven",
                () => new[] { new KeyValuePair<string, string>(legacyMemory, FirmScope.MemoryFile) });
            Assert.Equal("[\"current\"]", File.ReadAllText(FirmScope.MemoryFile));
            Assert.True(File.Exists(legacyMemory));
        }

        [Fact]
        public void Without_an_installer_key_nothing_is_adopted()
        {
            var legacyMemory = Path.Combine(_root, "memory", "memories.json");
            Write(legacyMemory, "[\"whose?\"]");
            FirmScope.Activate("key-eleven", null,
                () => new[] { new KeyValuePair<string, string>(legacyMemory, FirmScope.MemoryFile) });
            Assert.False(File.Exists(FirmScope.MemoryFile));
        }

        [Fact]
        public void Firm_id_is_read_from_the_session_token_payload()
        {
            string Token(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".sig";
            Assert.Equal(33, FirmScope.FirmIdFromToken(Token("{\"firmId\":33,\"exp\":1796256000}")));
            Assert.Equal(1204, FirmScope.FirmIdFromToken(Token("{\"firmId\":1204,\"exp\":1}")));
            Assert.Null(FirmScope.FirmIdFromToken(Token("{\"exp\":1}")));
            Assert.Null(FirmScope.FirmIdFromToken("not-a-token"));
            Assert.Null(FirmScope.FirmIdFromToken(null));
        }
    }
}
