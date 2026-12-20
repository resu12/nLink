using System.Collections.Concurrent;
using System.Security.Cryptography;
using NLink.Core.FileTransfer;
using NLink.Core.ScreenShare;
using NLink.Core.SessionConnect;
using NLink.Infra.Nkn;

namespace NLink.SmokeTests;

[Collection(FakeNknNetworkCollection.Name)]
[Trait("Area", "Core")]
public sealed class NknBridgeDuplicateDeliveryTests : ScreenCaptureAbstractionTestBase, IDisposable
{
    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15));
    private readonly FakeNknClient hostClient = new("host.duplicate.address");
    private readonly FakeNknClient helperClient = new("helper.duplicate.address");
    private readonly NknSignalingTransport host;
    private readonly NknSignalingTransport helper;

    public NknBridgeDuplicateDeliveryTests()
    {
        FakeNknClient.ResetNetwork();
        var options = NknTransportOptions.Load();
        host = new NknSignalingTransport(hostClient, options, new NknIdentity("duplicate-host", hostClient.Address));
        helper = new NknSignalingTransport(helperClient, options, new NknIdentity("duplicate-helper", helperClient.Address));
    }

    public void Dispose()
    {
        helper.Dispose();
        host.Dispose();
        timeout.Dispose();
        FakeNknClient.ResetNetwork();
    }

    [Fact]
    public async Task Control_ReplayedChatDeliversOnce_ThenFreshMessageArrives()
    {
        await CoreSmokeTestsBase.ApproveNknSessionAsync(host, helper, timeout.Token);
        var messages = new ConcurrentQueue<byte[]>();
        host.ChatMessageReceived += (_, e) => messages.Enqueue(e.Payload);
        byte[][] payloads = ["first"u8.ToArray(), "next"u8.ToArray()];

        await CheckReplayAsync(NknBridgeChannel.Control, MsgType.Chat,
            i => helper.SendChatMessageAsync(payloads[i], timeout.Token),
            () => messages.Count);

        Assert.Collection(messages,
            first => Assert.Equal(payloads[0], first),
            next => Assert.Equal(payloads[1], next));
    }

    [Fact]
    public async Task Control_LostFirstChatEnvelope_RetriesIdenticalBytesOnce_ThenFreshMessageArrives()
    {
        var ct = timeout.Token;
        var sessionId = await CoreSmokeTestsBase.ApproveNknSessionAsync(host, helper, ct);
        var attempts = new ConcurrentQueue<(string Id, byte[] Bytes)>();
        var arrivals = new ConcurrentQueue<string>();
        var messages = new ConcurrentQueue<byte[]>();
        var acks = new ConcurrentQueue<string>();
        var retryWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRetry = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnects = 0;
        host.Disconnected += (_, _) => Interlocked.Increment(ref disconnects);
        helper.Disconnected += (_, _) => Interlocked.Increment(ref disconnects);
        host.ChatMessageReceived += (_, e) => messages.Enqueue(e.Payload);
        hostClient.MessageReceived += (_, message) =>
        {
            if (message.Channel == NknBridgeChannel.Control && message.Source == helperClient.Address &&
                EnvelopeCodec.TryDeserialize(message.Payload, out var chat) && chat.Type == MsgType.Chat)
            {
                arrivals.Enqueue(chat.MessageId);
            }
        };
        hostClient.BeforeSendCoreAsync = (destination, bytes, lane, _) =>
        {
            if (lane == NknBridgeChannel.Control && destination == helperClient.Address &&
                EnvelopeCodec.TryDeserialize(bytes, out var ack) && ack.Type == MsgType.Ack &&
                ack.ReplyTo is { } id && attempts.Any(attempt => attempt.Id == id))
            {
                acks.Enqueue(id);
            }
            return Task.CompletedTask;
        };

        // Lose the first envelope after local acceptance. Hold the transport's own
        // retry before ingress so it cannot produce an ACK during the loss checks.
        helperClient.ShouldDeliverSendAsync = (destination, bytes, _) =>
        {
            if (destination != hostClient.Address || !EnvelopeCodec.TryDeserialize(bytes, out var chat) ||
                chat.Type != MsgType.Chat)
            {
                return Task.FromResult(true);
            }

            attempts.Enqueue((chat.MessageId, bytes.ToArray()));
            if (attempts.Count == 1)
            {
                return Task.FromResult(false);
            }
            if (attempts.Count == 2)
            {
                retryWaiting.TrySetResult();
                return releaseRetry.Task;
            }
            return Task.FromResult(true);
        };

        var original = "first"u8.ToArray();
        var send = helper.SendChatMessageAsync(original, ct);
        try
        {
            await retryWaiting.Task.WaitAsync(ct);
            Assert.False(send.IsCompleted);
            Assert.Empty(arrivals);
            Assert.Empty(messages);
            Assert.Empty(acks);
            var sent = attempts.ToArray();
            Assert.Equal(2, sent.Length);
            Assert.Equal(sent[0].Bytes, sent[1].Bytes);
        }
        finally
        {
            releaseRetry.TrySetResult(true);
        }
        await send;
        var originalId = attempts.First().Id;
        Assert.Equal(originalId, Assert.Single(arrivals));
        Assert.Equal(original, Assert.Single(messages));
        Assert.Equal(originalId, Assert.Single(acks));

        var fresh = "next"u8.ToArray();
        await helper.SendChatMessageAsync(fresh, ct);
        var all = attempts.ToArray();
        Assert.Equal(3, all.Length);
        Assert.NotEqual(originalId, all[2].Id);
        Assert.Equal(new[] { originalId, all[2].Id }, arrivals);
        Assert.Equal(new[] { originalId, all[2].Id }, acks);
        Assert.Collection(messages, first => Assert.Equal(original, first), next => Assert.Equal(fresh, next));
        Assert.Equal(0, Volatile.Read(ref disconnects));
        Assert.Equal(sessionId, host.CurrentSessionSecurityState.SessionId?.Value);
        Assert.Equal(sessionId, helper.CurrentSessionSecurityState.SessionId?.Value);
    }

    [Fact]
    public async Task Control_LostFirstChatAck_RetriesIdenticalEnvelopeOnce_ThenFreshMessageArrives()
    {
        var ct = timeout.Token;
        var sessionId = await CoreSmokeTestsBase.ApproveNknSessionAsync(host, helper, ct);
        var messages = new ConcurrentQueue<byte[]>();
        var attempts = new ConcurrentQueue<(string Id, byte[] Bytes)>();
        var ackAttempts = new ConcurrentQueue<int>();
        var reAck = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReAck = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receivedAck = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnects = 0;
        host.Disconnected += (_, _) => Interlocked.Increment(ref disconnects);
        helper.Disconnected += (_, _) => Interlocked.Increment(ref disconnects);
        host.ChatMessageReceived += (_, e) => messages.Enqueue(e.Payload);

        // Capture the ID before ingress: the receiver can schedule its ACK immediately.
        helperClient.BeforeSendCoreAsync = (destination, bytes, lane, _) =>
        {
            if (lane == NknBridgeChannel.Control && destination == hostClient.Address &&
                EnvelopeCodec.TryDeserialize(bytes, out var chat) && chat.Type == MsgType.Chat)
            {
                attempts.Enqueue((chat.MessageId, bytes.ToArray()));
            }
            return Task.CompletedTask;
        };
        hostClient.ShouldDeliverSendAsync = (destination, bytes, _) =>
        {
            if (destination != helperClient.Address || !attempts.TryPeek(out var first) ||
                !EnvelopeCodec.TryDeserialize(bytes, out var ack) || ack.Type != MsgType.Ack || ack.ReplyTo != first.Id)
            {
                return Task.FromResult(true);
            }

            ackAttempts.Enqueue(attempts.Count);
            if (ackAttempts.Count == 1)
            {
                return Task.FromResult(false);
            }
            reAck.TrySetResult(ack.MessageId);
            return releaseReAck.Task;
        };
        helperClient.MessageReceived += (_, message) =>
        {
            if (message.Channel == NknBridgeChannel.Control && message.Source == hostClient.Address &&
                attempts.TryPeek(out var first) && EnvelopeCodec.TryDeserialize(message.Payload, out var ack) &&
                ack.Type == MsgType.Ack && ack.ReplyTo == first.Id)
            {
                receivedAck.TrySetResult(ack.MessageId);
            }
        };

        var original = "first"u8.ToArray();
        var send = helper.SendChatMessageAsync(original, ct);
        try
        {
            await reAck.Task.WaitAsync(ct);
            Assert.False(send.IsCompleted);
            Assert.False(receivedAck.Task.IsCompleted);
            var sent = attempts.ToArray();
            Assert.Equal(2, sent.Length);
            Assert.Equal(sent[0].Bytes, sent[1].Bytes);
            Assert.Equal(original, Assert.Single(messages));
        }
        finally
        {
            releaseReAck.TrySetResult(true);
        }
        await send;
        Assert.Equal(await reAck.Task, await receivedAck.Task.WaitAsync(ct));

        var fresh = "next"u8.ToArray();
        await helper.SendChatMessageAsync(fresh, ct);
        Assert.Equal(new[] { 1, 2 }, ackAttempts);
        var all = attempts.ToArray();
        Assert.Equal(3, all.Length);
        Assert.NotEqual(all[0].Id, all[2].Id);
        Assert.Collection(messages, first => Assert.Equal(original, first), next => Assert.Equal(fresh, next));
        Assert.Equal(0, Volatile.Read(ref disconnects));
        Assert.Equal(sessionId, host.CurrentSessionSecurityState.SessionId?.Value);
        Assert.Equal(sessionId, helper.CurrentSessionSecurityState.SessionId?.Value);
    }

    [Fact]
    public async Task Media_ReplayedFragmentCompletesOneFrame_ThenFreshFrameArrives()
    {
        var sessionId = await CoreSmokeTestsBase.ApproveNknSessionAsync(host, helper, timeout.Token,
            InviteCapabilities.Chat | InviteCapabilities.ScreenShare);
        var configured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var frames = new ConcurrentQueue<ScreenShareFrameCompletedEventArgs>();
        host.ScreenShareVideoStreamConfigReceived += (_, _) => configured.TrySetResult();
        host.ScreenShareFrameCompleted += (_, e) => frames.Enqueue(e);
        await helper.SendScreenShareVideoStreamConfigAsync(CreateVideoStreamConfig(sessionId, 1), timeout.Token);
        await configured.Task.WaitAsync(timeout.Token);
        byte[][] payloads = [[1, 2, 3], [4, 5, 6]];

        await CheckReplayAsync(NknBridgeChannel.Media, MsgType.ScreenShareFrame,
            i => helper.SendScreenSharePayloadAsync(
                CreateVideoFragmentPayload(sessionId, i, 640, 360, payloads[i], streamEpoch: 1), timeout.Token),
            () => frames.Count);

        Assert.Equal(new long[] { 0, 1 }, frames.Select(frame => frame.FrameId));
        Assert.Collection(frames,
            first => Assert.Equal(payloads[0], first.EncodedFrameBytes),
            next => Assert.Equal(payloads[1], next.EncodedFrameBytes));
    }

    [Fact]
    public async Task Bulk_ReplayedChunkAdvancesProgressOnce_ThenFreshChunkArrives()
    {
        const string transferId = "transfer_duplicate_bulk";
        const string route = "regular_nkn_v4_fast";
        byte[][] chunks = [[1, 2, 3, 4], [5, 6, 7]];
        byte[] file = [.. chunks[0], .. chunks[1]];
        var ct = timeout.Token;
        using var destination = new MemoryStream();
        using var receiver = new SessionFileTransferService();
        receiver.AttachTransport(host);
        var sessionId = await CoreSmokeTestsBase.ApproveNknSessionAsync(host, helper, ct,
            InviteCapabilities.Chat | InviteCapabilities.FileTransfer, suppressAutomaticAccelerationNegotiation: true);
        var offer = new FileTransferOfferV2
        {
            SessionId = sessionId, TransferId = transferId, FileName = "replay.bin", FileSizeBytes = file.Length,
            PreferredDataProtocolVersion = FileTransferProtocol.ProtocolVersionV4, FileTransferRoute = route,
        };
        await helper.SendFileTransferOfferAsync(offer, ct);
        await CoreSmokeTestsBase.WaitUntilAsync(
            () => receiver.Snapshot.Inbound?.State == FileTransferTransferState.PendingDecision, TimeSpan.FromSeconds(3));
        Assert.NotNull(await receiver.AcceptIncomingTransferAsync(transferId, (_, _) => Task.FromResult<Stream>(destination), ct));

        // Drive two distinct one-chunk envelopes, without sender-side batching or repair.
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.NewChannelRegisteredForTests = _ => opened.TrySetResult();
        using var session = await helper.OpenFileTransferDataSessionAsync(sessionId, transferId, ct);
        await helper.SendFileTransferSessionOpenAsync(new FileTransferSessionOpenV2
        {
            SessionId = sessionId, TransferId = transferId, SessionRole = FileTransferProtocol.SessionRoleSender,
            ProtocolVersion = FileTransferProtocol.ProtocolVersionV4, FileTransferRoute = route,
            ChunkSizeBytes = chunks[0].Length, InitialPipelineDepth = 2,
        }, ct);
        await opened.Task.WaitAsync(ct);
        await session.SendAsync(new FileTransferManifestFrameV4
        {
            SessionId = sessionId, TransferId = transferId, FileName = offer.FileName, FileSizeBytes = file.Length,
            ChunkSizeBytes = chunks[0].Length, ChunkCount = chunks.Length,
            Sha256Base64 = Convert.ToBase64String(SHA256.HashData(file)),
        }, ct);
        var credit = Assert.IsType<FileTransferStateFrameV4>(await session.ReceiveAsync(ct));
        Assert.Equal(chunks.Length, credit.CreditUntilChunkIndexExclusive);

        await CheckReplayAsync(NknBridgeChannel.Bulk, MsgType.FileTransferDataFrame,
            i => session.SendAsync(new FileTransferChunkBatchFrameV4
            {
                SessionId = sessionId, TransferId = transferId, StartChunkIndex = i,
                ChunkCount = 1, DataSegments = [chunks[i]],
            }, ct),
            () => receiver.Snapshot.Inbound!.ChunksTransferred,
            () => Assert.Equal(chunks[0].Length, receiver.Snapshot.Inbound!.BytesTransferred));

        Assert.Equal(file.Length, receiver.Snapshot.Inbound!.BytesTransferred);
        Assert.Equal(file, destination.ToArray());
    }

    private async Task CheckReplayAsync(NknBridgeChannel lane, MsgType type, Func<int, Task> send,
        Func<int> delivered, Action? checkFirstProgress = null)
    {
        var arrivals = new ConcurrentQueue<(NknIncomingMessage Message, string Id)>();
        hostClient.MessageReceived += (_, message) =>
        {
            if (!message.IsTopic && message.Channel == lane &&
                EnvelopeCodec.TryDeserialize(message.Payload, out var envelope) && envelope.Type == type)
            {
                arrivals.Enqueue((message, envelope.MessageId));
            }
        };

        await send(0);
        await CoreSmokeTestsBase.WaitUntilAsync(() => delivered() >= 1 && !arrivals.IsEmpty, TimeSpan.FromSeconds(3));
        var first = Assert.Single(arrivals);
        Assert.Equal(1, delivered());
        checkFirstProgress?.Invoke();

        // A fresh SDK ID is invisible here: replay the same authenticated nLink bytes
        // through the original peer and lane. FakeNknClient runs ingress synchronously.
        var logStart = CoreSmokeTestsBase.GetOperationalLogLength();
        var bytes = first.Message.Payload;
        await (lane switch
        {
            NknBridgeChannel.Control => helperClient.SendAsync(hostClient.Address, bytes, timeout.Token),
            NknBridgeChannel.Media => helperClient.SendMediaAsync(hostClient.MediaAddress, bytes, timeout.Token),
            NknBridgeChannel.Bulk => helperClient.SendBulkAsync(hostClient.BulkAddress, bytes, timeout.Token),
            _ => throw new ArgumentOutOfRangeException(nameof(lane)),
        });
        // The chat re-ACK can overwrite the process-wide last drop reason.
        // Check the receiving lane's drop during this replay instead.
        var drop = $"event=nkn_inbound_envelope_drop; channel={lane.ToString().ToLowerInvariant()}; reason=duplicate;";
        Assert.Single(CoreSmokeTestsBase.ReadOperationalLogTail(logStart).Split('\n'),
            line => line.Contains(drop, StringComparison.Ordinal) &&
                    line.Contains($"; payload_len={bytes.Length};", StringComparison.Ordinal));
        Assert.Equal(2, arrivals.Count);
        Assert.Equal(1, delivered());
        checkFirstProgress?.Invoke();

        await send(1);
        await CoreSmokeTestsBase.WaitUntilAsync(() => delivered() >= 2 && arrivals.Count >= 3, TimeSpan.FromSeconds(3));
        Assert.Equal(2, delivered());
        var received = arrivals.ToArray();
        Assert.Equal(3, received.Length);
        Assert.All(received, item => Assert.Equal(first.Message.Source, item.Message.Source));
        Assert.Equal(bytes, received[1].Message.Payload);
        Assert.NotEqual(first.Id, received[2].Id);
    }
}
