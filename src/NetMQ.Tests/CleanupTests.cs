using System;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using NetMQ.Sockets;
using Xunit;

namespace NetMQ.Tests
{
    public class CleanupTests : IClassFixture<CleanupAfterFixture>
    {
        public CleanupTests() => NetMQConfig.Cleanup();

        [Fact(Skip = "Failing occasionally")]
        public void Block()
        {
            const int count = 1000;

            NetMQConfig.Linger = TimeSpan.FromSeconds(0.5);

            using (var client = new DealerSocket(">tcp://localhost:5557"))
            {
                // Sending a lot of messages
                client.Options.SendHighWatermark = count;

                for (int i = 0; i < count; i++)
                    client.SendFrame("Hello");
            }

            var stopwatch = Stopwatch.StartNew();

            NetMQConfig.Cleanup(block: true);

            Assert.True(stopwatch.ElapsedMilliseconds > 500);
        }

        [Fact]
        public void NoBlock()
        {
            const int count = 1000;

            NetMQConfig.Linger = TimeSpan.FromSeconds(0.5);

            using (var client = new DealerSocket(">tcp://localhost:5557"))
            {
                // Sending a lot of messages
                client.Options.SendHighWatermark = count;

                for (int i = 0; i < count; i++)
                    client.SendFrame("Hello");
            }

            var stopwatch = Stopwatch.StartNew();

            NetMQConfig.Cleanup(block: false);

            Assert.True(stopwatch.ElapsedMilliseconds < 500);
        }

        [Fact]
        public void NoBlockNoDispose()
        {
            new DealerSocket(">tcp://localhost:5557");

            NetMQConfig.Cleanup(block: false);
        }

        [Fact]
        public void NoBlockCompletesInBoundedTime()
        {
            // Regression test for https://github.com/zeromq/netmq/issues/1040
            // Cleanup(block: false) must return quickly even when a socket has not been
            // disposed and the internal poller is actively calling Socket.Select.
            // On macOS, Socket.Select can block indefinitely when passed both a read list
            // and an error list, causing Cleanup to hang forever without this guard.
            _ = new DealerSocket(">tcp://localhost:5557"); // intentionally not disposed

            // Run cleanup on a background (daemon) thread so the process can still exit
            // if the thread gets stuck. IsBackground = true prevents it from blocking
            // process shutdown if a regression causes Cleanup to hang.
            var thread = new Thread(() => NetMQConfig.Cleanup(block: false)) { IsBackground = true };
            thread.Start();
            Assert.True(thread.Join(TimeSpan.FromSeconds(10)),
                "Cleanup(block: false) did not complete within 10 seconds");
        }

        [Fact]
        public void AbandonContextStartsNewSocketsOnAFreshContext()
        {
            // Stands in for a socket that can no longer be closed, such as one whose
            // signalling socket the operating system closed while the app was suspended.
            var stranded = new ResponseSocket();
            var strandedPort = stranded.BindRandomPort("tcp://127.0.0.1");
            var abandoned = NetMQConfig.Context;

            NetMQConfig.AbandonContext();

            try
            {
                Assert.NotSame(abandoned, NetMQConfig.Context);

                using (var rep = new ResponseSocket())
                using (var req = new RequestSocket())
                {
                    var port = rep.BindRandomPort("tcp://127.0.0.1");
                    req.Connect($"tcp://127.0.0.1:{port}");

                    req.SendFrame("fresh");
                    Assert.True(rep.TryReceiveFrameString(TimeSpan.FromSeconds(5), out var received));
                    Assert.Equal("fresh", received);
                }

                // The abandoned context was not terminated, so what still runs on it keeps
                // working instead of failing with a TerminatingException.
                using (var req = new RequestSocket())
                {
                    req.Connect($"tcp://127.0.0.1:{strandedPort}");

                    req.SendFrame("stranded");
                    Assert.True(stranded.TryReceiveFrameString(TimeSpan.FromSeconds(5), out var received));
                    Assert.Equal("stranded", received);
                }
            }
            finally
            {
                // The abandoned context cannot be terminated any more: its reaper, which
                // would have to answer, has been stopped.
                stranded.Dispose();
            }
        }

        [Fact]
        public void AbandonContextStopsTheReaperThread()
        {
            // Opening a socket is what starts a context's threads.
            using (new DealerSocket())
            {
            }

            var abandoned = NetMQConfig.Context;
            var reaper = typeof(NetMQ.Core.Ctx)
                .GetField("m_reaper", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(abandoned)!;
            var poller = reaper.GetType()
                .GetField("m_poller", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(reaper)!;
            var stopped = poller.GetType().GetField("m_stopped", BindingFlags.NonPublic | BindingFlags.Instance)!;
            Assert.False((bool)stopped.GetValue(poller)!);

            NetMQConfig.AbandonContext();

            // Left running, the thread would spin once its signalling socket has been closed
            // under it, for as long as the process lives.
            Assert.True(
                SpinWait.SpinUntil(() => (bool)stopped.GetValue(poller)!, TimeSpan.FromSeconds(5)),
                "The reaper thread of an abandoned context did not stop");
        }
    }
}
