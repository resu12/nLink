using System.Diagnostics;
using System.Text;
using System.Text.Json;
using NLink.Infra.Nkn;

namespace NLink.SmokeTests;

internal sealed class GoBridgeExecutableFactAttribute : FactAttribute
{
    public GoBridgeExecutableFactAttribute(bool mixed = false)
    {
        if (Environment.GetEnvironmentVariable("NLINK_TEST_GO_NODE_SHA256") is null)
            Skip = "Build and pin the Go bridge and its local SDK node.";
        else if (mixed && Environment.GetEnvironmentVariable("NLINK_TEST_NODE_SHA256") is null)
            Skip = "Pin the reference Node executable for the offline exchange.";
    }
}

public sealed partial class BridgeStdinFramingTests
{
    [GoBridgeExecutableFact]
    public Task GoExecutable_TwoChildrenExchangeEncryptedFramesOnAllLanes() => ExchangeAsync(mixed: false);

    [GoBridgeExecutableFact(mixed: true)]
    public Task GoExecutable_ExchangesEncryptedFramesWithNodeOnAllLanes() => ExchangeAsync(mixed: true);

    [GoBridgeExecutableFact]
    public Task GoExecutable_RealAdaptersReconnectAndExchangeOnAllLanes() => ExchangeAsync(mixed: false, supervised: true);

    private static async Task ExchangeAsync(bool mixed, bool supervised = false)
    {
        var bridge = GoSdkTestRelay.Pinned("nkn-bridge.exe", "NLINK_TEST_GO_BRIDGE_SHA256");
        var start = new ProcessStartInfo(GoSdkTestRelay.Pinned("sdk-node.test.exe", "NLINK_TEST_GO_NODE_SHA256"))
        {
            WorkingDirectory = ResolvePathFromRepoRoot("tools/nkn-bridge-go/testdata/identity"),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("-test.run=^TestDotNetLocalNode$");
        start.ArgumentList.Add("-test.timeout=20s");
        start.Environment["NLINK_TEST_LOCAL_NODE"] = supervised ? "supervisor" : mixed ? "node-go" : "1";
        using var relay = Process.Start(start) ?? throw new InvalidOperationException("Local SDK node did not start.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var stderr = relay.StandardError.ReadToEndAsync();
        try
        {
            var endpoint = await relay.StandardOutput.ReadLineAsync(ct);
            Assert.NotNull(endpoint);
            var node = JsonSerializer.Deserialize<JsonElement>(endpoint);
            var rpc = new Uri(node.GetProperty("rpc").GetString()!);
            Assert.Equal("http", rpc.Scheme);
            Assert.Contains(rpc.Host, new[] { "127.0.0.1", "[::1]" });
            Assert.Equal($"http://{rpc.Host}:{rpc.Port}/", rpc.AbsoluteUri);

            async Task CheckRelayAsync()
            {
                var tail = await relay.StandardOutput.ReadToEndAsync(ct);
                await relay.WaitForExitAsync(ct);
                Assert.True(tail.Trim() == "PASS", tail.Trim());
                Assert.Equal(0, relay.ExitCode);
                Assert.Empty(await stderr);
            }

            if (supervised)
            {
                await ExerciseAdaptersAsync(bridge, node, rpc, relay.StandardInput, ct);
                await CheckRelayAsync();
                return;
            }

            var firstChild = mixed ? NodeReference() : new ProcessStartInfo(bridge);
            if (mixed)
            {
                GoSdkTestRelay.Pinned(firstChild.FileName, "NLINK_TEST_NODE_SHA256");
                firstChild.Environment["NLINK_BRIDGE_FAKE_NKN_RUNTIME"] = "0";
                firstChild.Environment["NLINK_TEST_LOOPBACK_RPC"] = rpc.AbsoluteUri;
                firstChild.Environment["NO_PROXY"] = "*";
                if (Environment.GetEnvironmentVariable("NLINK_TEST_NODE_MODULES") is { } modules)
                    firstChild.Environment["NODE_PATH"] = modules;
                firstChild.ArgumentList.Insert(0, "--require");
                firstChild.ArgumentList.Insert(1, ResolvePathFromRepoRoot("tests/nLink.SmokeTests.Core/Fixtures/bridge-loopback-only.cjs"));
            }
            await using var a = await FramingChild.StartAsync(firstChild, connect: false);
            await using var b = await FramingChild.StartAsync(new ProcessStartInfo(bridge), connect: false);
            Assert.Equal(mixed ? "nkn-sdk@1.3.6" : "nkn-sdk-go@v1.4.8+nlink",
                Assert.Single(WithTextField(a.Output, "event", "hello_ok")).GetProperty("sdk").GetString());
            Assert.Equal("nkn-sdk-go@v1.4.8+nlink",
                Assert.Single(WithTextField(b.Output, "event", "hello_ok")).GetProperty("sdk").GetString());
            async Task<string[]> ConnectAsync(FramingChild child, string id, string key, int offset)
            {
                var command = new
                {
                    cmd = "connect", id, identifier = id, connectId = id, numSubClients = 1,
                    seedBase64 = Enumerable.Range(offset, 32).Select(n => (byte)n).ToArray(),
                    seedRpc = rpc.AbsoluteUri,
                };
                await child.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(command) + "\n"));
                await child.WaitAsync(() => child.CountEvent("ready") == 1);
                var ready = Assert.Single(WithTextField(child.Output, "event", "ready"));
                Assert.Equal(id, ready.GetProperty("connectId").GetString());
                var addresses = new[] { "controlAddress", "mediaAddress", "bulkAddress" }
                    .Select(k => ready.GetProperty(k).GetString()!).ToArray();
                var pub = node.GetProperty(key).GetString();
                Assert.Equal(new[] { $"{id}.{pub}", $"{id}-media.{pub}", $"{id}-bulk.{pub}" }, addresses);
                return addresses;
            }

            // Both children have completed hello/ping; only now can the first SDK socket open.
            await relay.StandardInput.WriteLineAsync("connect");
            var first = await ConnectAsync(a, "first", "a", 0);
            var second = await ConnectAsync(b, "second", "b", 32);
            foreach (var lane in new[] { NknBridgeChannel.Control, NknBridgeChannel.Media, NknBridgeChannel.Bulk })
            {
                var i = (int)lane;
                async Task SendAsync(FramingChild tx, FramingChild rx, string src, string dst, byte marker)
                {
                    byte[] data = [0, marker, (byte)i, 255, 13, 10];
                    await tx.WriteAsync(BridgeBinaryProtocol.BuildSendFrame(dst, data, lane));
                    var frames = rx.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>();
                    await rx.WaitAsync(() => frames.Count() > i);
                    var frame = frames.ElementAt(i);
                    Assert.Equal(BridgeBinaryFrameKind.Message, frame.Kind);
                    Assert.Equal(lane, frame.Channel);
                    Assert.False(frame.IsTopic);
                    Assert.Equal(src, frame.PrimaryText);
                    Assert.Equal(data, frame.Payload);
                    if (lane == NknBridgeChannel.Media)
                        Assert.StartsWith("ver=4;b=", frame.SecondaryText);
                }
                await SendAsync(a, b, first[i], second[i], 11);
                await SendAsync(b, a, second[i], first[i], 22);
            }
            var children = new[] { a, b };
            foreach (var child in children)
                await child.ShutdownAsync();

            // Report the relay's first failed wire assertion before any
            // consequential disconnect caused by closing the other sockets.
            await CheckRelayAsync();
            foreach (var child in children)
            {
                Assert.Equal(3, child.Transcript.Count(e => e.Frame is not null));
                Assert.Equal(1, child.CountEvent("ready"));
                var ack = Assert.Single(WithTextField(child.Output, "event", "ok"));
                Assert.Equal("connect", ack.GetProperty("cmd").GetString());
                Assert.Equal(Assert.Single(WithTextField(child.Output, "event", "ready")).GetProperty("connectId").GetString(),
                    ack.GetProperty("id").GetString());
                Assert.Equal(0, child.CountEvent("error"));
                Assert.Equal("shutdown", Assert.Single(WithTextField(child.Output, "event", "disconnected")).GetProperty("reason").GetString());
                Assert.Empty(child.Errors);
            }
        }
        finally
        {
            if (!relay.HasExited) relay.Kill(entireProcessTree: true);
            await relay.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
            await stderr;
        }
    }
}
