using Newtonsoft.Json.Linq;
using RevitMCPBridge2026.AgentFramework;
using Xunit;

namespace RevitMCPBridge.UpdateTests
{
    // A script can report success while Revit rejects its change at commit. These tests pin what the assistant is
    // told in that case (Barrett, 2026-12-09: toposolid "too thin for its given type", reported as a success).
    public class RevitFailureLogTests
    {
        private const string Ok = "{\"success\":true,\"result\":{\"created\":4897790}}";
        private const string TooThin = "Slab Shape Edit failed. The Floor or Roof or Toposolid is too thin for its given type.";

        [Fact]
        public void No_messages_leaves_the_result_exactly_as_it_was()
        {
            var log = new RevitFailureLog();
            Assert.Same(Ok, log.Apply(Ok));
            Assert.False(log.HasErrors); Assert.Null(log.Summary());
        }

        [Fact]
        public void An_error_turns_a_reported_success_into_a_failure_with_Revits_own_words()
        {
            var log = new RevitFailureLog();
            log.Add("error", TooThin, "Edit toposolid");
            var j = JObject.Parse(log.Apply(Ok));
            Assert.False((bool)j["success"]);
            Assert.Equal("REVIT_FAILURE", (string)j["errorCode"]);
            Assert.Equal(TooThin, (string)j["revitErrors"][0]);
            var msg = (string)j["error"];
            Assert.Contains(TooThin, msg); Assert.Contains("\"Edit toposolid\"", msg);
            Assert.Contains("rolled back", msg); Assert.Contains("Check what the model actually holds", msg);
            Assert.Equal(4897790, (int)j["result"]["created"]);                 // what the script said is still there to read
            Assert.StartsWith("revit_failure: Slab Shape Edit failed", log.Summary());
            Assert.Equal("revit_failure", TelemetryService.ScriptErrorKind(log.Summary()));
        }

        [Fact]
        public void A_script_that_already_failed_keeps_its_own_error_and_gains_Revits()
        {
            var log = new RevitFailureLog();
            log.Add("error", TooThin, null);
            var j = JObject.Parse(log.Apply("{\"success\":false,\"error\":\"Compilation failed (3,1)\"}"));
            Assert.Equal("Compilation failed (3,1)", (string)j["error"]);
            Assert.Equal(TooThin, (string)j["revitErrors"][0]);
        }

        [Fact]
        public void Warnings_alone_do_not_fail_the_run()
        {
            var log = new RevitFailureLog();
            log.Add("warning", "Highlighted walls overlap.", "Place walls");
            var j = JObject.Parse(log.Apply(Ok));
            Assert.True((bool)j["success"]); Assert.Null(j["revitErrors"]); Assert.Null(j["errorCode"]);
            Assert.Equal("Highlighted walls overlap.", (string)j["revitWarnings"][0]);
            Assert.Null(log.Summary());
        }

        [Fact]
        public void Repeats_are_recorded_once_and_lists_are_capped()
        {
            var log = new RevitFailureLog();
            for (int i = 0; i < 4; i++) log.Add("error", "  " + TooThin + "\r\n", "T");
            Assert.Single(log.Errors);
            for (int i = 0; i < 12; i++) log.Add("error", "Different failure " + i, "T");
            var j = JObject.Parse(log.Apply(Ok));
            Assert.Equal(RevitFailureLog.MaxItems, ((JArray)j["revitErrors"]).Count);
            log.Add("error", "   ", "T"); log.Add("error", null, "T");
            Assert.Equal(13, log.Errors.Count);
        }

        [Fact]
        public void A_result_that_is_not_JSON_is_wrapped_not_lost()
        {
            var log = new RevitFailureLog();
            log.Add("error", TooThin, "T");
            var j = JObject.Parse(log.Apply("done"));
            Assert.Equal("done", (string)j["scriptResult"]); Assert.False((bool)j["success"]);
            Assert.True(log.Summary().Length <= 160);
        }
    }
}
