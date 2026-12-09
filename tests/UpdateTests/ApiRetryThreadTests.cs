using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using RevitMCPBridge.AgentFramework;
using Xunit;

namespace RevitMCPBridge.UpdateTests
{
    // Connect's ribbon commands (Collaborators, Publish Set) call ApiRetry and block on the result from Revit's
    // main thread. If ApiRetry resumed on the caller's thread, that thread would wait on itself and Revit would
    // hang for good (seen 2026-12-09: Collaborators after the Sign In dialog). These tests stand in for that
    // thread with a context that queues work and never runs it.
    public class ApiRetryThreadTests
    {
        private sealed class NeverPumpedContext : SynchronizationContext
        {
            public int Posted;
            public override void Post(SendOrPostCallback d, object state) { Interlocked.Increment(ref Posted); /* never run */ }
        }

        private sealed class SlowHandler : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                await Task.Delay(40, ct).ConfigureAwait(false);   // really asynchronous, like a network call
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true}") };
            }
        }

        private static (bool finished, int posted, Exception error) RunBlockedOnACapturedContext(Func<HttpClient, Task> call)
        {
            var ctx = new NeverPumpedContext();
            bool finished = false; Exception error = null;
            var thread = new Thread(() =>
            {
                SynchronizationContext.SetSynchronizationContext(ctx);
                try
                {
                    using (var client = new HttpClient(new SlowHandler()))
                        finished = call(client).Wait(TimeSpan.FromSeconds(5));
                }
                catch (Exception ex) { error = ex; }
            }) { IsBackground = true };
            thread.Start();
            thread.Join(TimeSpan.FromSeconds(8));
            return (finished, ctx.Posted, error);
        }

        [Fact]
        public void A_blocking_GET_from_a_UI_thread_completes()
        {
            var (finished, posted, error) = RunBlockedOnACapturedContext(c => ApiRetry.GetAsync(c, "https://unit.test/collaborators"));
            Assert.Null(error);
            Assert.True(finished, "ApiRetry.GetAsync resumed on the calling thread and would hang Revit");
            Assert.Equal(0, posted);
        }

        [Fact]
        public void A_blocking_POST_and_GetString_from_a_UI_thread_complete()
        {
            var post = RunBlockedOnACapturedContext(c => ApiRetry.PostAsync(c, "https://unit.test/publish-set", new StringContent("{}")));
            Assert.True(post.finished && post.error == null && post.posted == 0, "ApiRetry.PostAsync would hang Revit");
            var str = RunBlockedOnACapturedContext(c => ApiRetry.GetStringAsync(c, "https://unit.test/manifest"));
            Assert.True(str.finished && str.error == null && str.posted == 0, "ApiRetry.GetStringAsync would hang Revit");
        }
    }
}
