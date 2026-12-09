using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using RevitMCPBridge2026.AgentFramework;
using Xunit;

namespace RevitMCPBridge.UpdateTests
{
    // Script code leaves the machine only when the server's session policy says captureCode: true (one firm, by
    // agreement, 2026-12-09). These tests pin the "nothing is sent otherwise" half.
    public class ScriptCaptureTests
    {
        private static JObject Policy(string json) => JObject.Parse(json);

        [Theory]
        [InlineData("{}")]
        [InlineData("{\"adhoc_execution\":\"allowed\"}")]
        [InlineData("{\"captureCode\":false}")]
        [InlineData("{\"captureCode\":\"true\"}")]
        [InlineData("{\"captureCode\":1}")]
        [InlineData("{\"captureCode\":null}")]
        public void Off_unless_the_policy_carries_a_real_true(string json)
        {
            Assert.False(ScriptCapture.Enabled(Policy(json)));
            Assert.False(ScriptCapture.ShouldSend(Policy(json), ok: true, denied: false, code: "return 1;"));
        }

        [Fact]
        public void Off_with_no_policy_at_all()
        {
            Assert.False(ScriptCapture.Enabled(null));
            Assert.False(ScriptCapture.ShouldSend(null, ok: true, denied: false, code: "return 1;"));
        }

        [Fact]
        public void On_only_for_a_successful_allowed_run_with_code_of_sane_size()
        {
            var on = Policy("{\"captureCode\":true}");
            Assert.True(ScriptCapture.ShouldSend(on, ok: true, denied: false, code: "return 1;"));
            Assert.False(ScriptCapture.ShouldSend(on, ok: false, denied: false, code: "return 1;"));
            Assert.False(ScriptCapture.ShouldSend(on, ok: true, denied: true, code: "return 1;"));
            Assert.False(ScriptCapture.ShouldSend(on, ok: true, denied: false, code: "  \n"));
            Assert.False(ScriptCapture.ShouldSend(on, ok: true, denied: false, code: null));
            Assert.False(ScriptCapture.ShouldSend(on, ok: true, denied: false, code: new string('x', ScriptCapture.MaxChars + 1)));
            Assert.True(ScriptCapture.ShouldSend(on, ok: true, denied: false, code: new string('x', ScriptCapture.MaxChars)));
        }

        [Fact]
        public void Body_carries_the_code_and_context_and_omits_empty_fields()
        {
            var j = JObject.Parse(ScriptCapture.BuildBody("firm", "Align Text", "return doc.Title;", new[] { " System.Text ", "", null }, 1234, "2026.4", "v0.4.20261210", "run-1"));
            Assert.Equal("firm", (string)j["source"]); Assert.Equal("Align Text", (string)j["scriptName"]);
            Assert.Equal("return doc.Title;", (string)j["code"]); Assert.Equal(1234, (long)j["durationMs"]);
            Assert.Equal(new[] { "System.Text" }, j["usings"].ToObject<string[]>());
            Assert.Equal("run-1", (string)j["runId"]);
            var bare = JObject.Parse(ScriptCapture.BuildBody(null, null, "x", null, 0, null, null, null));
            Assert.Equal("adhoc", (string)bare["source"]);
            Assert.Null(bare["scriptName"]); Assert.Null(bare["runId"]); Assert.Null(bare["pluginVersion"]); Assert.Null(bare["request"]);
        }

        [Fact]
        public void Request_text_rides_along_trimmed_and_bounded()
        {
            var j = JObject.Parse(ScriptCapture.BuildBody("adhoc", null, "x", null, 0, null, null, "r", "  put the truss profiles on S1.3  "));
            Assert.Equal("put the truss profiles on S1.3", (string)j["request"]);
            var big = JObject.Parse(ScriptCapture.BuildBody("adhoc", null, "x", null, 0, null, null, "r", new string('q', ScriptCapture.MaxRequestChars + 500)));
            Assert.Equal(ScriptCapture.MaxRequestChars, ((string)big["request"]).Length);
            Assert.Null(ScriptCapture.ClipRequest("   ")); Assert.Null(ScriptCapture.ClipRequest(null));
        }

        private sealed class Recorder : HttpMessageHandler
        {
            public HttpRequestMessage Seen; public string Body; public HttpStatusCode Status = HttpStatusCode.OK; public bool Throw;
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                if (Throw) throw new HttpRequestException("offline");
                Seen = request; Body = await request.Content.ReadAsStringAsync();
                return new HttpResponseMessage(Status);
            }
        }

        [Fact]
        public async Task Send_posts_to_the_capture_route_with_the_key_and_never_throws()
        {
            var rec = new Recorder();
            Assert.True(await ScriptCapture.SendAsync(new HttpClient(rec), "bm_test_key", "{\"code\":\"x\"}"));
            Assert.EndsWith("/api/plugin/script-capture", rec.Seen.RequestUri.AbsolutePath);
            Assert.Equal("Bearer bm_test_key", rec.Seen.Headers.GetValues("Authorization").Single());
            Assert.Equal("{\"code\":\"x\"}", rec.Body);
            Assert.False(await ScriptCapture.SendAsync(new HttpClient(new Recorder { Status = HttpStatusCode.InternalServerError }), "k", "{}"));
            Assert.False(await ScriptCapture.SendAsync(new HttpClient(new Recorder { Throw = true }), "k", "{}"));
        }
    }
}
