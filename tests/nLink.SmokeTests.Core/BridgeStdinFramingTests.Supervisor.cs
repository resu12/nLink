using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using NLink.Core.Configuration;
using NLink.Infra.Nkn;

namespace NLink.SmokeTests;

public sealed partial class BridgeStdinFramingTests
{
    [GoBridgeExecutableFact]
    public Task GoExecutable_StopBeforeConnect_Disconnect() => StopBeforeConnectAsync(dispose: false);

    [GoBridgeExecutableFact]
    public Task GoExecutable_StopBeforeConnect_Dispose() => StopBeforeConnectAsync(dispose: true);

    private static async Task StopBeforeConnectAsync(bool dispose)
    {
        var image = GoSdkTestRelay.Pinned("nkn-bridge.exe", "NLINK_TEST_GO_BRIDGE_SHA256");
        using var test = new GoBridgeTestBundle(image, Environment.GetEnvironmentVariable("NLINK_TEST_GO_BRIDGE_SHA256"));
        using var adapter = new RealNknClientAdapter(new NknIdentity("startup", ""), NknTransportOptions.Load(), test.Bundle);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await adapter.StartBridgeAsync(deadline.Token);
        using var child = Process.GetProcessById(adapter.GetDebugStateForTests().TrackedPid);
        _ = child.Handle;
        if (dispose)
            adapter.Dispose();
        else
            await adapter.DisconnectAsync().WaitAsync(deadline.Token);

        Assert.True(child.HasExited);
        Assert.Equal(0, child.ExitCode);
        Assert.Equal(default, adapter.GetDebugStateForTests());
    }

    [Fact]
    public async Task Disconnect_RetiresReadyFastPathAndRejectsLateReady()
    {
        var attempts = new ConnectAttemptCoordinator();
        var ready = new BridgeReadyInfo("first", "first-media", "first-bulk", 2, ["control", "media", "bulk"], null);
        var first = attempts.RegisterPendingReady("A");
        Assert.Equal(ConnectReadyAcceptKind.Accepted, attempts.AcceptReady(ready, true, "A").Kind);
        Assert.Same(ready, await first.Task);
        await attempts.GetOrCreateConnectTask(true, _ => throw new InvalidOperationException("Duplicate connect"));

        attempts.FailPendingReady("Disconnected");
        Assert.False(attempts.WasConnected());
        Assert.Equal(ConnectReadyAcceptKind.NoPending, attempts.AcceptReady(ready, true, "A").Kind);
        var next = attempts.GetOrCreateConnectTask(true, _ => attempts.RegisterPendingReady("B").Task);
        Assert.Equal(ConnectReadyAcceptKind.StaleMismatch, attempts.AcceptReady(ready, true, "A").Kind);
        Assert.False(next.IsCompleted);
        Assert.Equal(ConnectReadyAcceptKind.Accepted, attempts.AcceptReady(ready, true, "B").Kind);
        await next.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.True(attempts.WasConnected());
    }

    private static async Task ExerciseAdaptersAsync(string bridge, JsonElement node, Uri rpc, StreamWriter relay, CancellationToken ct)
    {
        using var test = new GoBridgeTestBundle(bridge, Environment.GetEnvironmentVariable("NLINK_TEST_GO_BRIDGE_SHA256"));
        RealNknClientAdapter Create(string id, int offset)
        {
            var key = Path.Combine(test.Bundle.DirectoryPath, id + ".json");
            using var allowFixture = ReleaseOverridePolicy.OverrideUnsafeDeveloperModeForTests(true);
            using var path = new EnvironmentOverride("NLINK_NKN_KEY_PATH", key);
            using var endpoint = new EnvironmentOverride("NLINK_NKN_SEED_RPC", rpc.AbsoluteUri);
            using var control = new EnvironmentOverride("NLINK_NKN_NUM_SUBCLIENTS", "1");
            using var media = new EnvironmentOverride("NLINK_NKN_MEDIA_NUM_SUBCLIENTS", "1");
            using var bulk = new EnvironmentOverride("NLINK_NKN_BULK_NUM_SUBCLIENTS", "1");
            var options = NknTransportOptions.Load();
            Assert.Equal(key, options.KeyPath);
            Assert.Equal(rpc.AbsoluteUri, options.SeedRpc);
            NknSecretStore.SaveSeed(key, Enumerable.Range(offset, 32).Select(n => (byte)n).ToArray());
            return new RealNknClientAdapter(new NknIdentity(id, ""), options, test.Bundle);
        }

        static string[] Addresses(RealNknClientAdapter peer) => [peer.Address, peer.MediaAddress, peer.BulkAddress];

        async Task<int> ConnectAsync(RealNknClientAdapter peer, string id, string key)
        {
            await peer.ConnectAsync(ct);
            await peer.PingBridgeAsync(ct);
            var pub = node.GetProperty(key).GetString();
            Assert.Equal(new[] { $"{id}.{pub}", $"{id}-media.{pub}", $"{id}-bulk.{pub}" }, Addresses(peer));
            var pid = peer.GetDebugStateForTests().TrackedPid;
            Assert.True(pid > 0);
            using var process = Process.GetProcessById(pid);
            Assert.Equal(test.Image, process.MainModule!.FileName, ignoreCase: true);
            return pid;
        }

        using var a = Create("first", 0);
        using var b = Create("second", 32);
        var atA = Channel.CreateUnbounded<NknIncomingMessage>();
        var atB = Channel.CreateUnbounded<NknIncomingMessage>();
        a.MessageReceived += (_, message) => atA.Writer.TryWrite(message);
        b.MessageReceived += (_, message) => atB.Writer.TryWrite(message);
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        a.Disconnected += (_, _) => lost.TrySetResult();
        var firstPid = await ConnectAsync(a, "first", "a");
        await relay.WriteLineAsync("drop-control");
        await lost.Task.WaitAsync(ct);
        Assert.False(((IAuthoritativeConnectedAddressSource)a).HasAuthoritativeConnectedAddress);
        await relay.WriteLineAsync("reconnect");
        Assert.Equal(firstPid, await ConnectAsync(a, "first", "a"));
        Assert.NotEqual(firstPid, await ConnectAsync(b, "second", "b"));

        foreach (var lane in new[] { NknBridgeChannel.Control, NknBridgeChannel.Media, NknBridgeChannel.Bulk })
        {
            async Task SendAsync(RealNknClientAdapter from, RealNknClientAdapter to, ChannelReader<NknIncomingMessage> reader, byte marker)
            {
                var destination = Addresses(to)[(int)lane];
                byte[] bytes = [0, marker, (byte)lane, 255, 13, 10];
                await (lane switch
                {
                    NknBridgeChannel.Media => from.SendMediaAsync(destination, bytes, ct),
                    NknBridgeChannel.Bulk => from.SendBulkAsync(destination, bytes, ct),
                    _ => from.SendAsync(destination, bytes, ct),
                });
                var received = await reader.ReadAsync(ct);
                Assert.Equal(lane, received.Channel);
                Assert.False(received.IsTopic);
                Assert.Equal(Addresses(from)[(int)lane], received.Source);
                Assert.Equal(bytes, received.Payload);
            }
            await SendAsync(a, b, atB.Reader, 11);
            await SendAsync(b, a, atA.Reader, 22);
        }

        foreach (var peer in new[] { a, b })
        {
            using var child = Process.GetProcessById(peer.GetDebugStateForTests().TrackedPid);
            _ = child.Handle; // Retain the Windows exit status after the supervisor releases its handle.
            await peer.DisconnectAsync().WaitAsync(ct);
            Assert.True(child.HasExited);
            Assert.Equal(0, child.ExitCode);
            Assert.Equal(default, peer.GetDebugStateForTests());
        }
        Assert.False(atA.Reader.TryRead(out _));
        Assert.False(atB.Reader.TryRead(out _));
    }
}
