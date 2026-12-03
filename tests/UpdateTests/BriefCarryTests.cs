using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using RevitMCPBridge2026.AgentFramework;
using Xunit;

namespace UpdateTests
{
    public class BriefCarryTests
    {
        [Fact]
        public void Also_affects_keeps_only_other_parts_in_range()
        {
            var part = JObject.Parse("{\"alsoAffects\":[4,2,2,1,9,0,\"3\",null]}");
            Assert.Equal(new List<int> { 2, 4 }, BriefCarry.ParseAlsoAffects(part, 1, 4));
        }

        [Fact]
        public void An_older_server_without_the_field_means_nothing_else_changes()
        {
            Assert.Empty(BriefCarry.ParseAlsoAffects(JObject.Parse("{\"markdown\":\"x\"}"), 1, 4));
            Assert.Empty(BriefCarry.ParseAlsoAffects(JObject.Parse("{\"alsoAffects\":\"2\"}"), 1, 4));
            Assert.Empty(BriefCarry.ParseAlsoAffects(null, 1, 4));
            Assert.Null(BriefCarry.AfterReworkText(1, new List<int>()));
            Assert.Null(BriefCarry.OnLoadText(2, 4, "  "));
        }

        [Fact]
        public void A_note_on_part_1_that_reaches_later_parts_is_offered_when_they_load()
        {
            var text = BriefCarry.AfterReworkText(1, new List<int> { 2, 4 });
            Assert.StartsWith("This note also changes Parts 2 and 4, which were not rewritten.", text);
            Assert.Contains("When Parts 2 and 4 are each loaded, click **Rework part…** before you press Send", text);
            Assert.DoesNotContain("behind this one", text);
        }

        [Fact]
        public void A_note_that_reaches_an_earlier_part_names_its_file()
        {
            var text = BriefCarry.AfterReworkText(3, new List<int> { 1, 4 });
            Assert.Contains("This note also changes Parts 1 and 4", text);
            Assert.Contains("When Part 4 is loaded", text);
            Assert.Contains("Part 1 is behind this one: edit its file in the Briefs folder", text);
            Assert.StartsWith("This note also changes Part 2, which was not rewritten.", BriefCarry.AfterReworkText(1, new List<int> { 2 }));
        }

        [Fact]
        public void Waiting_notes_merge_without_repeats()
        {
            Assert.Equal("Make the overhang 18 inches.", BriefCarry.Merge(null, " Make the overhang 18 inches. "));
            Assert.Equal("a\nb", BriefCarry.Merge("a", "b"));
            Assert.Equal("a\nb", BriefCarry.Merge("a\nb", "B"));
            Assert.Equal("a", BriefCarry.Merge("a", "  "));
        }

        [Fact]
        public void Part_lists_read_naturally()
        {
            Assert.Equal("Part 2", BriefCarry.PartList(new List<int> { 2 }));
            Assert.Equal("Parts 2 and 4", BriefCarry.PartList(new List<int> { 2, 4 }));
            Assert.Equal("Parts 2, 3 and 4", BriefCarry.PartList(new List<int> { 2, 3, 4 }));
        }

        [Fact]
        public void Loading_a_part_with_a_waiting_note_says_so()
        {
            var text = BriefCarry.OnLoadText(2, 4, "Make the overhang 18 inches.");
            Assert.Contains("also changes Part 2 of 4", text);
            Assert.Contains("\"Make the overhang 18 inches.\"", text);
        }
    }
}
