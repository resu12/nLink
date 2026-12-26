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
            await GoSdkTestRelay.RunAsync("bulk", "TestSDKDotNetBulkRecovery", queue, CheckRecoveryAsync);
        }
        finally
        {
            Environment.SetEnvironmentVariable(limit, previous);
        }
    }

    private static async Task CheckRecoveryAsync(GoSdkTestRelay relay, GoSdkTestRelay.Peers peers, CancellationToken ct)
    {
        const int chunkSize = 4096;
        var payload = Enumerable.Range(0, 4 * chunkSize + 137).Select(i => (byte)(i % 251)).ToArray();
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

        Assert.NotNull(await sender.TryStartSendAsync(new("bulk.bin", payload.Length, transfer, chunkSize),
            _ => Task.FromResult<Stream>(new MemoryStream(payload, writable: false)), ct));
        await WaitUntilAsync(() => receiver.Snapshot.InboundState == FileTransferTransferState.PendingDecision, TimeSpan.FromSeconds(3));
        Assert.NotNull(await receiver.AcceptIncomingTransferAsync(transfer, (_, _) => Task.FromResult<Stream>(destination), ct));

        async Task DeliverAsync(int index, bool drop = false)
        {
            var item = await outbound.Reader.ReadAsync(ct);
            Assert.Equal((session, transfer, index, 1), (item.Info.SessionId, item.Info.TransferId, item.Info.StartChunkIndex, item.Info.ChunkCount));
            Assert.Equal((rx.BulkAddress, NknBridgeChannel.Bulk), (item.Destination, item.Lane));
            Assert.Equal(item.Info.EnvelopeLength, item.Bytes.Length);
            await relay.SendAsync(tx.BulkAddress, item.Destination, item.Lane, item.Bytes, rxAdapter, drop);
        }

        for (var index = 0; index < 5; index++)
            await DeliverAsync(index, drop: index == 2);

        // The tail was written, but only the prefix may be committed until repair.
        await WaitUntilAsync(() => receiver.Snapshot.Inbound!.ProgressBytes >= payload.Length - chunkSize, TimeSpan.FromSeconds(3));
        var gap = receiver.Snapshot.Inbound!;
        Assert.Equal(payload.Length - chunkSize, gap.ProgressBytes);
        Assert.Equal(2, gap.ChunksTransferred);
        Assert.Equal(2 * chunkSize, gap.BytesTransferred);
        Assert.DoesNotContain(2L * chunkSize, destination.Offsets);
        await DeliverAsync(2);
        await WaitUntilAsync(() => sender.Snapshot.Outbound!.IsTerminal && receiver.Snapshot.Inbound!.IsTerminal, TimeSpan.FromSeconds(5));

        var hash = SHA256.HashData(payload);
        var received = destination.ToArray();
        Assert.Equal(hash, SHA256.HashData(received));
        Assert.Equal(payload, received);
        Assert.Equal(Enumerable.Range(0, 5).Select(i => (long)i * chunkSize), destination.Offsets.Order());
        foreach (var result in new[] { sender.Snapshot.Outbound!, receiver.Snapshot.Inbound! })
        {
            Assert.Equal(FileTransferTransferState.Completed, result.State);
            Assert.Equal((session, transfer, "regular_nkn_v4_fast", 4), (result.SessionId, result.TransferId, result.RouteToken, result.ProtocolVersion));
            Assert.Equal(Convert.ToBase64String(hash), result.Sha256Base64);
            Assert.Equal(5, result.ChunksTransferred);
            Assert.Equal(payload.Length, result.BytesTransferred);
        }
        Assert.Equal(6, relay.SendCount);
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
