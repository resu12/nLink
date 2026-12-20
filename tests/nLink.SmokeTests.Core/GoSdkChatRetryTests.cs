using System.Collections.Concurrent;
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

    private static Task RunChatAsync(string loss) =>
        GoSdkTestRelay.RunAsync("chat", "TestSDKDotNetChatRetry", loss,
            (relay, peers, ct) => CheckChatAsync(relay, peers, loss, ct));

    private static async Task CheckChatAsync(GoSdkTestRelay relay, GoSdkTestRelay.Peers peers, string loss, CancellationToken ct)
    {
        using var hostClient = new FakeNknClient(peers.Destination);
        using var helperClient = new FakeNknClient(peers.Source);
        var chatIds = new ConcurrentDictionary<string, byte>();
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

            await relay.SendAsync(item.Source, item.Destination, item.Lane, item.Bytes,
                chat ? hostAdapter : helperAdapter, drop);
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
        Assert.Equal(loseAllAcks ? 10 : loseAck ? 6 : 5, relay.SendCount);
        Assert.False(outbound.Reader.TryPeek(out _), "Unexpected extra chat or ACK.");
        Assert.Equal(0, Volatile.Read(ref disconnects));
        Assert.Equal(connects, (hostClient.ConnectCount, helperClient.ConnectCount));
        Assert.Equal(session, host.CurrentSessionSecurityState.SessionId?.Value);
        Assert.Equal(session, helper.CurrentSessionSecurityState.SessionId?.Value);
    }
}
