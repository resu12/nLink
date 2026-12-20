using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using NLink.Infra.Nkn;

namespace NLink.SmokeTests;

internal sealed class GoSdkChatTheoryAttribute : TheoryAttribute
{
    public GoSdkChatTheoryAttribute()
    {
        if (Environment.GetEnvironmentVariable("NLINK_TEST_GO_SDK_CHAT") != "1")
            Skip = "Build the offline Go SDK test executable and set NLINK_TEST_GO_SDK_CHAT=1.";
    }
}

[Collection(FakeNknNetworkCollection.Name)]
[Trait("Area", "Core")]
public sealed class GoSdkChatRetryTests : CoreSmokeTestsBase
{
    private sealed record Peers(string Source, string Destination);
    private sealed record Result(byte[] SDKID, byte[]? Frame);

    [GoSdkChatTheory]
    [InlineData("multiclient")]
    [InlineData("drain")]
    public async Task Control_Saturation_RealRetryDeliversOnce_ThenFreshChat(string loss)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var start = new ProcessStartInfo(ResolvePathFromRepoRoot("artifacts/bridge-go/sdk-chat.test.exe"))
        {
            WorkingDirectory = ResolvePathFromRepoRoot("tools/nkn-bridge-go/testdata/identity"),
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.ArgumentList.Add("-test.run=^TestSDKDotNetChatRetry$");
        start.ArgumentList.Add("-test.timeout=20s");
        start.Environment["NLINK_FIXTURE_CHAT_LOSS"] = loss;
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Go SDK fixture did not start.");
        var stderr = child.StandardError.ReadToEndAsync();
        FakeNknClient.ResetNetwork();
        try
        {
            await CheckChatAsync(child, ct);
            child.StandardInput.Close();
            var tail = await child.StandardOutput.ReadToEndAsync(ct);
            await child.WaitForExitAsync(ct);
            Assert.Equal(0, child.ExitCode);
            Assert.Equal("PASS", tail.Trim());
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
            await stderr;
            FakeNknClient.ResetNetwork();
        }
    }

    private static async Task CheckChatAsync(Process child, CancellationToken ct)
    {
        async Task<T> ReadAsync<T>() where T : class
        {
            var line = await child.StandardOutput.ReadLineAsync(ct);
            Assert.NotNull(line);
            return Assert.IsType<T>(JsonSerializer.Deserialize<T>(line));
        }

        var peers = await ReadAsync<Peers>();
        using var hostClient = new FakeNknClient(peers.Destination);
        using var helperClient = new FakeNknClient(peers.Source);
        var attempts = new ConcurrentQueue<(string Id, byte[] Bytes)>();
        var sdkIds = new HashSet<string>();
        var messages = new ConcurrentQueue<byte[]>();
        var acks = new ConcurrentQueue<string>();
        // Observe the actual return ACK before the sender can complete its pending wait.
        helperClient.MessageReceived += (_, message) =>
        {
            if (message.Channel == NknBridgeChannel.Control && message.Source == peers.Destination &&
                EnvelopeCodec.TryDeserialize(message.Payload, out var ack) && ack.Type == MsgType.Ack &&
                ack.ReplyTo is { } id && attempts.Any(x => x.Id == id))
                acks.Enqueue(id);
        };
        var options = NknTransportOptions.Load();
        var receiver = new NknIdentity("receiver", peers.Destination);
        using var host = new NknSignalingTransport(hostClient, options, receiver);
        using var helper = new NknSignalingTransport(helperClient, options, new NknIdentity("peer", peers.Source));
        var session = await ApproveNknSessionAsync(host, helper, ct);
        var connects = (hostClient.ConnectCount, helperClient.ConnectCount);
        var disconnects = 0;
        host.Disconnected += (_, _) => Interlocked.Increment(ref disconnects);
        helper.Disconnected += (_, _) => Interlocked.Increment(ref disconnects);
        host.ChatMessageReceived += (_, e) => messages.Enqueue(e.Payload);

        // Receive-only adapter: its supervisor is never started. Only a decoded
        // Go stdout frame can deliver chat. Setup and the ACK use the fake link.
        using var adapter = new RealNknClientAdapter(receiver, options);
        adapter.MessageReceived += (_, message) => hostClient.Receive(message);
        helperClient.BeforeSendCoreAsync = (destination, bytes, lane, _) =>
        {
            if (EnvelopeCodec.TryDeserialize(bytes, out var chat) && chat.Type == MsgType.Chat)
            {
                Assert.Equal(peers.Destination, destination);
                Assert.Equal(NknBridgeChannel.Control, lane);
                attempts.Enqueue((chat.MessageId, bytes.ToArray()));
            }
            return Task.CompletedTask;
        };
        helperClient.ShouldDeliverSendAsync = async (destination, bytes, _) =>
        {
            if (!EnvelopeCodec.TryDeserialize(bytes, out var chat) || chat.Type != MsgType.Chat)
                return true;

            var wire = BridgeBinaryProtocol.BuildSendFrame(destination, bytes, NknBridgeChannel.Control);
            await child.StandardInput.BaseStream.WriteAsync(wire, ct);
            await child.StandardInput.BaseStream.FlushAsync(ct);
            var result = await ReadAsync<Result>();
            Assert.Equal(8, result.SDKID.Length);
            Assert.True(sdkIds.Add(Convert.ToHexString(result.SDKID)), "SDK reused a message ID.");
            if (attempts.Count == 1)
            {
                Assert.Null(result.Frame);
                return false;
            }
            if (attempts.Count == 2)
            {
                Assert.Empty(messages);
                Assert.Empty(acks);
                Assert.Equal(attempts.First().Id, chat.MessageId);
                Assert.Equal(attempts.First().Bytes, bytes);
            }
            Assert.NotNull(result.Frame);
            var frames = new List<BridgeBinaryFrame>();
            using var output = new MemoryStream(result.Frame);
            await new BridgeMixedStreamReader().ReadAsync(output,
                (_, _) => throw new InvalidDataException("Unexpected JSON on the control receive path."),
                (frame, _) => { frames.Add(frame); return Task.CompletedTask; }, ct);
            var received = Assert.Single(frames);
            Assert.Equal(BridgeBinaryFrameKind.Message, received.Kind);
            Assert.Equal(NknBridgeChannel.Control, received.Channel);
            Assert.False(received.IsTopic);
            Assert.Equal(peers.Source, received.PrimaryText);
            Assert.Equal(bytes, received.Payload);
            adapter.HandleBinaryBridgeFrameForTests(received);
            return false; // Never also deliver the original fake-client buffer.
        };

        var original = "first"u8.ToArray();
        await helper.SendChatMessageAsync(original, ct);
        Assert.Equal(2, attempts.Count);
        Assert.Equal(2, sdkIds.Count);
        Assert.Equal(original, Assert.Single(messages));
        var firstId = attempts.First().Id;
        Assert.Equal(firstId, Assert.Single(acks));

        var fresh = "next"u8.ToArray();
        await helper.SendChatMessageAsync(fresh, ct);
        Assert.Equal(3, attempts.Count);
        Assert.Equal(3, sdkIds.Count);
        Assert.NotEqual(firstId, attempts.Last().Id);
        Assert.Equal(new[] { firstId, attempts.Last().Id }, acks);
        Assert.Collection(messages, a => Assert.Equal(original, a), b => Assert.Equal(fresh, b));
        Assert.Equal(0, Volatile.Read(ref disconnects));
        Assert.Equal(connects, (hostClient.ConnectCount, helperClient.ConnectCount));
        Assert.Equal(session, host.CurrentSessionSecurityState.SessionId?.Value);
        Assert.Equal(session, helper.CurrentSessionSecurityState.SessionId?.Value);
    }
}
