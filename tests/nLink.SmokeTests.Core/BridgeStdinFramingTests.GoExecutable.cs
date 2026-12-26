using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NLink.Infra.Nkn;

namespace NLink.SmokeTests;

internal sealed class GoBridgeExecutableFactAttribute : FactAttribute
{
    public GoBridgeExecutableFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("NLINK_TEST_GO_NODE_SHA256") is null)
            Skip = "Build and pin the Go bridge and its local SDK node.";
    }
}

public sealed partial class BridgeStdinFramingTests
{
    [GoBridgeExecutableFact]
    public async Task GoExecutable_TwoChildrenExchangeEncryptedFramesOnAllLanes()
    {
        static string Pinned(string name, string variable)
        {
            var path = ResolvePathFromRepoRoot(Path.Combine("artifacts", "bridge-go", name));
            using var image = File.OpenRead(path);
            Assert.Equal(Environment.GetEnvironmentVariable(variable), Convert.ToHexString(SHA256.HashData(image)), ignoreCase: true);
            return path;
        }

        var bridge = Pinned("nkn-bridge.exe", "NLINK_TEST_GO_BRIDGE_SHA256");
        var start = new ProcessStartInfo(Pinned("sdk-node.test.exe", "NLINK_TEST_GO_NODE_SHA256"))
        {
            WorkingDirectory = ResolvePathFromRepoRoot("tools/nkn-bridge-go/testdata/identity"),
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.ArgumentList.Add("-test.run=^TestDotNetLocalNode$");
        start.ArgumentList.Add("-test.timeout=20s");
        start.Environment["NLINK_TEST_LOCAL_NODE"] = "1";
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

            await using var a = await FramingChild.StartAsync(new ProcessStartInfo(bridge), connect: false);
            await using var b = await FramingChild.StartAsync(new ProcessStartInfo(bridge), connect: false);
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
            foreach (var child in new[] { a, b })
            {
                await child.ShutdownAsync();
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
            var tail = await relay.StandardOutput.ReadToEndAsync(ct);
            await relay.WaitForExitAsync(ct);
            Assert.Equal(0, relay.ExitCode);
            Assert.Equal("PASS", tail.Trim());
            Assert.Empty(await stderr);
        }
        finally
        {
            if (!relay.HasExited) relay.Kill(entireProcessTree: true);
            await relay.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
            await stderr;
        }
    }
}
