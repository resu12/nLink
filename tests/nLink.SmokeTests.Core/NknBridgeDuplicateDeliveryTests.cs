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
