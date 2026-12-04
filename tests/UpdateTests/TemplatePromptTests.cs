using System.IO;
using RevitMCPBridge2026.AgentFramework;
using Xunit;

namespace UpdateTests
{
    /// <summary>
    /// The Project Template button hands Banana Chat a request that can delete and purge. These tests hold the
    /// guard rails in the text itself, so a later edit to the wording cannot drop them unnoticed.
    /// </summary>
    public class TemplatePromptTests
    {
        [Fact]
        public void Building_a_template_starts_on_a_copy_and_changes_nothing_in_the_first_phase()
        {
            var p = TemplatePrompt.Build;
            Assert.Contains("detached copy with a new file name", p);
            Assert.Contains("original or a live central model, stop", p);
            Assert.Contains("Phase 1: Take inventory (change nothing)", p);
            Assert.EndsWith("Start with Phase 1.", p);
        }

        [Theory]
        [InlineData(TemplatePrompt.BuildMode)]
        [InlineData(TemplatePrompt.ImproveMode)]
        public void Nothing_is_deleted_purged_or_renamed_before_the_user_has_seen_the_list(string mode)
        {
            var p = TemplatePrompt.For(mode);
            Assert.Contains("Never delete, purge or rename anything until you've shown me the list and I say yes.", p);
            Assert.Contains("one phase at a time", p);
            Assert.Contains("NEEDS MY CALL", p);
            // Phase 2 sorts only what Phase 1 found, so a category that could not be read has to be named.
            Assert.Contains("If you could not read a category, or only read part of it, say so by name.", p);
        }

        [Fact]
        public void The_purge_keeps_what_the_user_chose_to_keep()
        {
            Assert.Contains("Do not purge families, types, view templates or details on my KEEP list", TemplatePrompt.Build);
            Assert.Contains("Show me the lists and wait.", TemplatePrompt.Build);
        }

        [Fact]
        public void Both_runs_end_with_three_improvements_and_the_second_run_asks_for_new_ones()
        {
            Assert.Contains("3 improvements that would make the biggest difference", TemplatePrompt.Build);
            Assert.Contains("3 improvements that would make the biggest difference", TemplatePrompt.Improve);
            Assert.Contains("They must be new, not ones already in the file.", TemplatePrompt.Improve);
            Assert.Contains("Wait for my answer.", TemplatePrompt.Improve);
        }

        [Fact]
        public void An_unknown_mode_gets_the_safer_first_run_text()
        {
            Assert.Equal(TemplatePrompt.Build, TemplatePrompt.For(null));
            Assert.Equal(TemplatePrompt.Build, TemplatePrompt.For("something else"));
            Assert.Equal(TemplatePrompt.Improve, TemplatePrompt.For(TemplatePrompt.ImproveMode));
        }

        [Fact]
        public void The_button_fills_the_box_and_never_sends_for_the_user()
        {
            var src = ProjectFile("src", "Commands", "ProjectTemplateCommand.cs");
            Assert.Contains("panel.PrefillPrompt(TemplatePrompt.For(mode), TemplatePrompt.Note);", src);
            Assert.DoesNotContain("SendMessage", src);
            Assert.Contains("press Send", TemplatePrompt.Note);

            var panel = ProjectFile("src", "AgentFramework", "AgentChatPanel.cs");
            var start = panel.IndexOf("public void PrefillPrompt(string prompt, string note)");
            Assert.True(start > 0, "PrefillPrompt not found in the chat panel");
            var body = panel.Substring(start, panel.IndexOf("public async Task StartMagicWandAsync(", start) - start);
            Assert.DoesNotContain("SendMessage", body);
        }

        [Fact]
        public void A_saved_chat_from_before_firm_scoping_is_never_handed_to_a_firm()
        {
            var panel = ProjectFile("src", "AgentFramework", "AgentChatPanel.cs");
            Assert.DoesNotContain("new KeyValuePair<string, string>(LegacySessionPath, SessionPath)", panel);
            Assert.Contains("new KeyValuePair<string, string>(LegacyMemoryFile, MemoryFile)", panel);
            Assert.Contains("new KeyValuePair<string, string>(LegacyPreferencesPath, PreferencesPath)", panel);
        }

        private static string ProjectFile(params string[] parts)
        {
            var dir = new DirectoryInfo(Directory.GetCurrentDirectory());
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "RevitMCPBridge2026.csproj"))) dir = dir.Parent;
            Assert.True(dir != null, "repo root not found from the test directory");
            return File.ReadAllText(Path.Combine(dir.FullName, Path.Combine(parts)));
        }
    }
}
