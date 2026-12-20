using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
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
    [InlineData("ack-multiclient")]
    [InlineData("ack-drain")]
    public Task Control_Saturation_RealRetryDeliversOnce_ThenFreshChat(string loss) => RunChatAsync(loss);

    [GoSdkChatTheory]
    [InlineData("multiclient")]
    [InlineData("drain")]
    public Task Control_AllChatAcksLost_TimesOutAfterFourAttempts_ThenFreshChat(string queue) =>
        RunChatAsync($"ack-all-{queue}");

    private static async Task RunChatAsync(string loss)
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
            await CheckChatAsync(child, loss, ct);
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

    private static async Task CheckChatAsync(Process child, string loss, CancellationToken ct)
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
        var chatIds = new ConcurrentDictionary<string, byte>();
        var sdkIds = new HashSet<string>();
        var messages = new ConcurrentQueue<byte[]>();
        var arrivals = new ConcurrentQueue<string>();
        var acks = new ConcurrentQueue<(string Id, string ReplyTo)>();
        hostClient.MessageReceived += (_, message) =>
        {
            if (message.Channel == NknBridgeChannel.Control && message.Source == peers.Source &&
                EnvelopeCodec.TryDeserialize(message.Payload, out var chat) && chat.Type == MsgType.Chat)
                arrivals.Enqueue(chat.MessageId);
        };
        // Observe the actual return ACK before the sender can complete its pending wait.
        helperClient.MessageReceived += (_, message) =>
        {
            if (message.Channel == NknBridgeChannel.Control && message.Source == peers.Destination &&
                EnvelopeCodec.TryDeserialize(message.Payload, out var ack) && ack.Type == MsgType.Ack &&
                ack.ReplyTo is { } id && chatIds.ContainsKey(id))
                acks.Enqueue((ack.MessageId, id));
        };
        var options = NknTransportOptions.Load();
        var receiver = new NknIdentity("receiver", peers.Destination);
        using var host = new NknSignalingTransport(hostClient, options, receiver);
        var sender = new NknIdentity("peer", peers.Source);
        using var helper = new NknSignalingTransport(helperClient, options, sender);
        var session = await ApproveNknSessionAsync(host, helper, ct);
        var connects = (hostClient.ConnectCount, helperClient.ConnectCount);
        var disconnects = 0;
        host.Disconnected += (_, _) => Interlocked.Increment(ref disconnects);
        helper.Disconnected += (_, _) => Interlocked.Increment(ref disconnects);
        host.ChatMessageReceived += (_, e) => messages.Enqueue(e.Payload);

        // Intercept only chat and its matching ACKs after approval. Queue local
        // writes without waiting for delivery: the real .NET ACK timer owns retry.
        var outbound = Channel.CreateUnbounded<(string Source, string Destination, NknBridgeChannel Lane, byte[] Bytes)>();
        void Route(FakeNknClient client, Func<Envelope, bool> matches)
        {
            bool Routed(byte[] bytes) => EnvelopeCodec.TryDeserialize(bytes, out var env) && matches(env);
            client.BeforeSendCoreAsync = (destination, bytes, lane, _) =>
            {
                if (Routed(bytes))
                    outbound.Writer.TryWrite((client.Address, destination, lane, bytes.ToArray()));
                return Task.CompletedTask;
            };
            client.ShouldDeliverSendAsync = (_, bytes, _) => Task.FromResult(!Routed(bytes));
        }
        Route(helperClient, env => env.Type == MsgType.Chat);
        Route(hostClient, env => env.Type == MsgType.Ack && env.ReplyTo is { } id && chatIds.ContainsKey(id));

        // Neither adapter starts its supervisor. Only real Go receive frames
        // reach the two transports, including the replacement ACK.
        using var hostAdapter = new RealNknClientAdapter(receiver, options);
        using var helperAdapter = new RealNknClientAdapter(sender, options);
        hostAdapter.MessageReceived += (_, message) => hostClient.Receive(message);
        helperAdapter.MessageReceived += (_, message) => helperClient.Receive(message);

        async Task<(Envelope Envelope, byte[] Bytes)> RelayAsync(MsgType type, bool drop = false)
        {
            var item = await outbound.Reader.ReadAsync(ct);
            var chat = type == MsgType.Chat;
            Assert.Equal(chat ? peers.Source : peers.Destination, item.Source);
            Assert.Equal(chat ? peers.Destination : peers.Source, item.Destination);
            Assert.Equal(NknBridgeChannel.Control, item.Lane);
            Assert.True(EnvelopeCodec.TryDeserialize(item.Bytes, out var env));
            Assert.Equal(type, env.Type);
            if (chat) chatIds.TryAdd(env.MessageId, 0);

            var wire = BridgeBinaryProtocol.BuildSendFrame(item.Destination, item.Bytes, item.Lane);
            await child.StandardInput.BaseStream.WriteAsync(wire, ct);
            await child.StandardInput.BaseStream.FlushAsync(ct);
            var result = await ReadAsync<Result>();
            Assert.Equal(8, result.SDKID.Length);
            Assert.True(sdkIds.Add(Convert.ToHexString(result.SDKID)), "SDK reused a message ID.");
            if (drop)
            {
                Assert.Null(result.Frame);
                return (env, item.Bytes);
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
            Assert.Equal(item.Source, received.PrimaryText);
            Assert.Equal(item.Bytes, received.Payload);
            (chat ? hostAdapter : helperAdapter).HandleBinaryBridgeFrameForTests(received);
            return (env, item.Bytes);
        }

        var original = "first"u8.ToArray();
        var loseAck = loss.StartsWith("ack-", StringComparison.Ordinal);
        var loseAllAcks = loss.StartsWith("ack-all-", StringComparison.Ordinal);
        var attempts = loseAllAcks ? 4 : 2;
        var expectedAcks = new List<(string Id, string ReplyTo)>();
        var send = helper.SendChatMessageAsync(original, ct);
        var first = await RelayAsync(MsgType.Chat, drop: !loseAck);
        var firstId = first.Envelope.MessageId;
        string? droppedAckId = null;
        if (loseAck)
        {
            Assert.Equal(firstId, Assert.Single(arrivals));
            Assert.Equal(original, Assert.Single(messages));
            var lost = await RelayAsync(MsgType.Ack, drop: true);
            Assert.Equal(firstId, lost.Envelope.ReplyTo);
            droppedAckId = lost.Envelope.MessageId;
        }
        else
        {
            Assert.Empty(arrivals);
            Assert.Empty(messages);
        }

        for (var attempt = 2; attempt <= attempts; attempt++)
        {
            var retry = await RelayAsync(MsgType.Chat);
            Assert.Equal(firstId, retry.Envelope.MessageId);
            Assert.Equal(first.Bytes, retry.Bytes);
            Assert.Equal(Enumerable.Repeat(firstId, loseAck ? attempt : 1), arrivals);
            Assert.Equal(original, Assert.Single(messages));
            Assert.False(send.IsCompleted);
            Assert.Empty(acks);
            var ack = await RelayAsync(MsgType.Ack, drop: loseAllAcks);
            Assert.Equal(firstId, ack.Envelope.ReplyTo);
            Assert.NotEqual(droppedAckId, ack.Envelope.MessageId);
            if (!loseAllAcks)
                expectedAcks.Add((ack.Envelope.MessageId, firstId));
        }

        if (loseAllAcks)
        {
            // WaitAsync uses cancellation only: the timeout must come from the sender.
            var error = await Assert.ThrowsAsync<TimeoutException>(() => send.WaitAsync(ct));
            Assert.Equal("Ack was not received.", error.Message);
            Assert.False(outbound.Reader.TryPeek(out _), "Unexpected send after ACK exhaustion.");
        }
        else
        {
            await send.WaitAsync(ct);
        }
        Assert.Equal(expectedAcks, acks);

        var fresh = "next"u8.ToArray();
        var next = helper.SendChatMessageAsync(fresh, ct);
        var nextId = (await RelayAsync(MsgType.Chat)).Envelope.MessageId;
        Assert.NotEqual(firstId, nextId);
        var freshAck = (await RelayAsync(MsgType.Ack)).Envelope;
        Assert.Equal(nextId, freshAck.ReplyTo);
        await next.WaitAsync(ct);
        expectedAcks.Add((freshAck.MessageId, nextId));
        Assert.Equal(expectedAcks, acks);
        Assert.Equal(Enumerable.Repeat(firstId, loseAck ? attempts : 1).Append(nextId), arrivals);
        Assert.Collection(messages, a => Assert.Equal(original, a), b => Assert.Equal(fresh, b));
        Assert.Equal(loseAllAcks ? 10 : loseAck ? 6 : 5, sdkIds.Count);
        Assert.False(outbound.Reader.TryPeek(out _), "Unexpected extra chat or ACK.");
        Assert.Equal(0, Volatile.Read(ref disconnects));
        Assert.Equal(connects, (hostClient.ConnectCount, helperClient.ConnectCount));
        Assert.Equal(session, host.CurrentSessionSecurityState.SessionId?.Value);
        Assert.Equal(session, helper.CurrentSessionSecurityState.SessionId?.Value);
    }
}
