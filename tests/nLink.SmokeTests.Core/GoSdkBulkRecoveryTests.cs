using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Threading.Channels;
using NLink.Core.FileTransfer;
using NLink.Core.SessionConnect;
using NLink.Infra.Nkn;

namespace NLink.SmokeTests;

internal sealed class GoSdkBulkTheoryAttribute : TheoryAttribute
{
    public GoSdkBulkTheoryAttribute()
    {
        if (Environment.GetEnvironmentVariable("NLINK_TEST_GO_SDK_BULK") != "1")
            Skip = "Build the offline Go SDK bulk test executable and set NLINK_TEST_GO_SDK_BULK=1.";
    }
}

[Collection(FakeNknNetworkCollection.Name)]
[Trait("Area", "Core")]
public sealed class GoSdkBulkRecoveryTests : CoreSmokeTestsBase
{
    [GoSdkBulkTheory]
    [InlineData("multiclient")]
    [InlineData("drain")]
    public async Task Bulk_LostMiddleChunk_IsRepairedAndCommittedOnce(string queue)
    {
        // One chunk per envelope so saturation removes exactly one chunk.
        const string limit = "NLINK_FILETRANSFER_V4_MAX_BATCH_SEGMENTS";
        var previous = Environment.GetEnvironmentVariable(limit);
        using var overrides = EnableUnsafeDeveloperModeForTests();
        try
        {
            Environment.SetEnvironmentVariable(limit, "1");
            await GoSdkTestRelay.RunAsync("bulk", "TestSDKDotNetBulkRecovery", queue,
                (relay, peers, ct) => CheckRecoveryAsync(relay, peers, ct, chunksPerBatch: 1));
        }
        finally
        {
            Environment.SetEnvironmentVariable(limit, previous);
        }
    }

    [GoSdkBulkTheory]
    [InlineData("multiclient")]
    [InlineData("drain")]
    public Task Bulk_LostDefaultBatch_IsRepairedAndCommittedOnce(string queue) =>
        GoSdkTestRelay.RunAsync("bulk", "TestSDKDotNetBulkRecovery", queue,
            (relay, peers, ct) => CheckRecoveryAsync(relay, peers, ct, chunksPerBatch: 3));

    private static async Task CheckRecoveryAsync(GoSdkTestRelay relay, GoSdkTestRelay.Peers peers, CancellationToken ct,
        int chunksPerBatch)
    {
        int? requestedChunkSize = chunksPerBatch == 1 ? 4096 : null;
        var chunkSize = requestedChunkSize ?? 21 * 1024;
        var chunkCount = 5 * chunksPerBatch;
        var batchBytes = chunksPerBatch * chunkSize;
        var payload = Enumerable.Range(0, (chunkCount - 1) * chunkSize + 137).Select(i => (byte)(i % 251)).ToArray();
        var transfer = Guid.NewGuid().ToString("N");
        using var destination = new RecordingDestination();
        using var tx = new FakeNknClient(peers.Source);
        using var rx = new FakeNknClient(peers.Destination);
        var options = NknTransportOptions.Load();
        var source = new NknIdentity("sender", peers.Source);
        var target = new NknIdentity("receiver", peers.Destination);
        using var txAdapter = new RealNknClientAdapter(source, options);
        using var rxAdapter = new RealNknClientAdapter(target, options);
        rxAdapter.MessageReceived += (_, message) => rx.Receive(message);
        using var helper = new NknSignalingTransport(tx, options, source, NknTunaAccelerationOptions.Disabled, null, txAdapter);
        using var host = new NknSignalingTransport(rx, options, target, NknTunaAccelerationOptions.Disabled, null, rxAdapter);
        using var sender = new SessionFileTransferService();
        using var receiver = new SessionFileTransferService();
        sender.AttachTransport(helper);
        receiver.AttachTransport(host);
        var session = await ApproveNknSessionAsync(host, helper, ct, InviteCapabilities.Chat | InviteCapabilities.FileTransfer,
            suppressAutomaticAccelerationNegotiation: true);
        var connects = (tx.ConnectCount, rx.ConnectCount);
        var disconnects = 0;
        helper.Disconnected += (_, _) => Interlocked.Increment(ref disconnects);
        host.Disconnected += (_, _) => Interlocked.Increment(ref disconnects);

        // Route only actual chunk envelopes. Signaling and receiver feedback use
        // the fake network. Never synthesize a request, a repair, or a receipt.
        var metadata = new ConcurrentDictionary<string, OfflineFileFrameMetadata>();
        helper.OfflineFrameObserverForTests = info => metadata[info.EnvelopeSha256] = info;
        var outbound = Channel.CreateUnbounded<(string Destination, NknBridgeChannel Lane, byte[] Bytes, OfflineFileFrameMetadata Info)>();
        tx.BeforeSendCoreAsync = (to, bytes, lane, _) =>
        {
            if (metadata.TryGetValue(Convert.ToHexString(SHA256.HashData(bytes)), out var info))
                outbound.Writer.TryWrite((to, lane, bytes.ToArray(), info));
            return Task.CompletedTask;
        };
        tx.ShouldDeliverSendAsync = (_, bytes, _) =>
            Task.FromResult(!metadata.ContainsKey(Convert.ToHexString(SHA256.HashData(bytes))));

        Assert.NotNull(await sender.TryStartSendAsync(new("bulk.bin", payload.Length, transfer, requestedChunkSize),
            _ => Task.FromResult<Stream>(new MemoryStream(payload, writable: false)), ct));
        await WaitUntilAsync(() => receiver.Snapshot.InboundState == FileTransferTransferState.PendingDecision, TimeSpan.FromSeconds(3));
        Assert.NotNull(await receiver.AcceptIncomingTransferAsync(transfer, (_, _) => Task.FromResult<Stream>(destination), ct));

        async Task<bool> DeliverAsync(int batchIndex, bool drop = false, bool allowControlCopy = false)
        {
            var item = await outbound.Reader.ReadAsync(ct);
            var control = allowControlCopy && item.Lane == NknBridgeChannel.Control;
            Assert.Equal((session, transfer, batchIndex * chunksPerBatch, chunksPerBatch),
                (item.Info.SessionId, item.Info.TransferId, item.Info.StartChunkIndex, item.Info.ChunkCount));
            Assert.Equal(control ? (peers.Destination, NknBridgeChannel.Control) : (rx.BulkAddress, NknBridgeChannel.Bulk),
                (item.Destination, item.Lane));
            Assert.Equal(item.Info.EnvelopeLength, item.Bytes.Length);
            await relay.SendAsync(control ? peers.Source : tx.BulkAddress, item.Destination, item.Lane, item.Bytes, rxAdapter, drop);
            return control;
        }

        for (var index = 0; index < 5; index++)
            await DeliverAsync(index, drop: index == 2);

        // The tail was written, but only the prefix may be committed until repair.
        await WaitUntilAsync(() => receiver.Snapshot.Inbound!.ProgressBytes >= payload.Length - batchBytes, TimeSpan.FromSeconds(3));
        var gap = receiver.Snapshot.Inbound!;
        Assert.Equal(payload.Length - batchBytes, gap.ProgressBytes);
        Assert.Equal(2 * chunksPerBatch, gap.ChunksTransferred);
        Assert.Equal(2 * batchBytes, gap.BytesTransferred);
        Assert.DoesNotContain(destination.Offsets, offset => offset >= 2 * batchBytes && offset < 3 * batchBytes);
        // The sender can escalate a repair to control + bulk. In either
        // mode require the exact missing range on bulk, with no extra copies.
        var controlCopy = await DeliverAsync(2, allowControlCopy: true);
        if (controlCopy)
            await DeliverAsync(2);
        await WaitUntilAsync(() => sender.Snapshot.Outbound!.IsTerminal && receiver.Snapshot.Inbound!.IsTerminal, TimeSpan.FromSeconds(5));

        var hash = SHA256.HashData(payload);
        var received = destination.ToArray();
        Assert.Equal(hash, SHA256.HashData(received));
        Assert.Equal(payload, received);
        Assert.Equal(Enumerable.Range(0, chunkCount).Select(i => (long)i * chunkSize), destination.Offsets.Order());
        foreach (var result in new[] { sender.Snapshot.Outbound!, receiver.Snapshot.Inbound! })
        {
            Assert.Equal(FileTransferTransferState.Completed, result.State);
            Assert.Equal((session, transfer, "regular_nkn_v4_fast", 4), (result.SessionId, result.TransferId, result.RouteToken, result.ProtocolVersion));
            Assert.Equal(Convert.ToBase64String(hash), result.Sha256Base64);
            Assert.Equal(chunkSize, result.ChunkSizeBytes);
            Assert.Equal(chunkCount, result.ChunksTransferred);
            Assert.Equal(payload.Length, result.BytesTransferred);
        }
        Assert.Equal(controlCopy ? 7 : 6, relay.SendCount);
        Assert.False(outbound.Reader.TryPeek(out _), "Unexpected extra chunk copy.");
        Assert.Equal(0, Volatile.Read(ref disconnects));
        Assert.Equal(connects, (tx.ConnectCount, rx.ConnectCount));
        Assert.Equal(session, helper.CurrentSessionSecurityState.SessionId?.Value);
        Assert.Equal(session, host.CurrentSessionSecurityState.SessionId?.Value);
    }

    private sealed class RecordingDestination : MemoryStream
    {
        internal ConcurrentQueue<long> Offsets { get; } = new();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Offsets.Enqueue(Position);
            return base.WriteAsync(buffer, cancellationToken);
        }
    }
}
