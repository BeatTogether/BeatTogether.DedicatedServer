using BeatTogether.DedicatedServer.Ignorance.IgnoranceCore;
using BeatTogether.DedicatedServer.Ignorance.ENet;
using Xunit;

namespace BeatTogether.DedicatedServer.Tests;

public sealed class OutgoingQueueTests
{
    [Fact]
    public void MP064_ConcurrentPoseLobbyAndGameStateFramesAllReachTheConsumer()
    {
        const int producers = 3, frames = 8192;
        var server = new IgnoranceServer { Outgoing = new(producers * frames) };
        using var ready = new Barrier(producers);
        // No consumer runs until all publishers finish. The queue fits all the
        // frames, so missing entries cannot be attributed to backpressure.
        var threads = Enumerable.Range(0, producers).Select(source => new Thread(() =>
        {
            ready.SignalAndWait();
            for (int i = 1; i <= frames; i++)
                server.Outgoing.Enqueue(new IgnoranceOutgoingPacket
                {
                    NativePeerId = (uint)source,
                    TraceFrame = i + source * frames,
                    Channel = (byte)(source % 2)
                });
        }) { IsBackground = true }).ToArray();
        foreach (var thread in threads) thread.Start();
        foreach (var thread in threads) Assert.True(thread.Join(5000));

        Assert.Equal(producers * frames, server.Outgoing.Count);
        var consumed = new int[producers];
        while (server.Outgoing.TryDequeue(out var item))
        {
            var source = (int)item.NativePeerId;
            Assert.Equal(source % 2, item.Channel);
            Assert.Equal(source * frames + ++consumed[source], item.TraceFrame);
        }
        Assert.All(consumed, count => Assert.Equal(frames, count));
    }

    [Fact]
    public void MP064_AFullQueueRejectsAndReleasesOnlyTheNewPacket()
    {
        if (!OperatingSystem.IsWindows()) return;
        var server = new IgnoranceServer { Outgoing = new(2), Verbosity = 0 };
        var samples = new List<SendSample>();
        server.TestSend = samples.Add;
        int released = 0;
        PacketFreeCallback callback = _ => Interlocked.Increment(ref released);
        IgnoranceOutgoingPacket Frame(long id)
        {
            var packet = new Packet();
            packet.Create(new byte[] { 1 }, PacketFlags.Reliable);
            packet.SetFreeCallback(callback);
            return new() { TraceFrame = id, Payload = packet };
        }
        try
        {
            Assert.True(server.QueueOutgoing(Frame(1)));
            Assert.True(server.QueueOutgoing(Frame(2)));
            Assert.False(server.QueueOutgoing(Frame(3)));
            Assert.Equal(1, released);
            var failure = Assert.Single(samples);
            Assert.Equal("queue_full", failure.QueueFailure);
            Assert.Equal(3, failure.Frame);
            Assert.Null(failure.ReturnCode);
            Assert.True(server.Outgoing.TryDequeue(out var first));
            first.Payload.Dispose();
            Assert.Equal(1, first.TraceFrame);
            Assert.True(server.QueueOutgoing(Frame(4)));
            foreach (long expected in new long[] { 2, 4 })
            {
                Assert.True(server.Outgoing.TryDequeue(out var pending));
                pending.Payload.Dispose();
                Assert.Equal(expected, pending.TraceFrame);
            }
            Assert.Equal(4, released);
        }
        finally
        {
            while (server.Outgoing.TryDequeue(out var pending)) pending.Payload.Dispose();
            GC.KeepAlive(callback);
        }
    }

    [Fact]
    public void MP064_StoppingReleasesQueuedAndLatePacketsExactlyOnce()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var ready = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        int released = 0;
        PacketFreeCallback callback = _ => Interlocked.Increment(ref released);
        IgnoranceOutgoingPacket Frame(long id)
        {
            var packet = new Packet();
            packet.Create(new byte[] { 1 }, PacketFlags.Unsequenced);
            packet.SetFreeCallback(callback);
            return new() { TraceFrame = id, Channel = 1, Payload = packet };
        }

        var server = new IgnoranceServer { BindPort = 0, MaximumPeers = 1, Verbosity = 0 };
        var samples = new System.Collections.Concurrent.ConcurrentQueue<SendSample>();
        server.TestSend = samples.Enqueue;
        server.TestCounters = (_, _, _, _) => { ready.Set(); resume.Wait(4000); };
        try
        {
            server.Start();
            Assert.True(ready.Wait(3000));
            Assert.True(server.QueueOutgoing(Frame(11)));
            server.Stop();
            Assert.False(server.QueueOutgoing(Frame(12)));
            resume.Set();
            Assert.True(SpinWait.SpinUntil(() => !server.IsAlive, 3000));
            Assert.Equal(2, released);
            Assert.Equal(0, server.Outgoing.Count);
            Assert.Equal(new long[] { 11, 12 }, samples.Select(s => s.Frame).OrderBy(n => n));
            Assert.All(samples, s => Assert.Equal("stopping", s.QueueFailure));
        }
        finally
        {
            resume.Set();
            server.Stop();
            SpinWait.SpinUntil(() => !server.IsAlive, 4000);
            GC.KeepAlive(callback);
        }
    }
}
