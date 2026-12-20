using System.Collections.Concurrent;
using NLink.Core.ScreenShare;
using NLink.Core.SessionConnect;
using NLink.Infra.Nkn;

namespace NLink.SmokeTests;

internal sealed class GoSdkMediaTheoryAttribute : TheoryAttribute
{
    public GoSdkMediaTheoryAttribute()
    {
        if (Environment.GetEnvironmentVariable("NLINK_TEST_GO_SDK_MEDIA") != "1")
            Skip = "Build the offline Go SDK media test executable and set NLINK_TEST_GO_SDK_MEDIA=1.";
    }
}

[Collection(FakeNknNetworkCollection.Name)]
[Trait("Area", "Core")]
public sealed class GoSdkMediaRecoveryTests : ScreenCaptureAbstractionTestBase
{
    [GoSdkMediaTheory]
    [InlineData("multiclient", true)]
    [InlineData("drain", true)]
    [InlineData("multiclient", false)]
    [InlineData("drain", false)]
    public Task Media_LostFragment_RecoversAtKeyframe_ThenFreshFrame(string queue, bool partial) =>
        GoSdkTestRelay.RunAsync("media", "TestSDKDotNetMediaRecovery", partial ? $"partial-{queue}" : queue,
            (relay, peers, ct) => CheckRecoveryAsync(relay, peers, partial, ct));

    private static async Task CheckRecoveryAsync(GoSdkTestRelay relay, GoSdkTestRelay.Peers peers,
        bool partial, CancellationToken ct)
    {
        var options = NknTransportOptions.Load();
        using var tx = new FakeNknClient(peers.Source);
        using var rx = new FakeNknClient(peers.Destination);
        var receiver = new NknIdentity("receiver", peers.Destination);
        using var host = new NknSignalingTransport(tx, options, new NknIdentity("peer", peers.Source));
        using var helper = new NknSignalingTransport(rx, options, receiver);
        var session = await CoreSmokeTestsBase.ApproveNknSessionAsync(host, helper, ct,
            InviteCapabilities.Chat | InviteCapabilities.ScreenShare);
        var connects = (tx.ConnectCount, rx.ConnectCount);
        var disconnects = 0;
        host.Disconnected += (_, _) => Interlocked.Increment(ref disconnects);
        helper.Disconnected += (_, _) => Interlocked.Increment(ref disconnects);
        var frames = new ConcurrentQueue<ScreenShareFrameCompletedEventArgs>();
        helper.ScreenShareFrameCompleted += (_, e) => frames.Enqueue(e);
        var configured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        helper.ScreenShareVideoStreamConfigReceived += (_, _) => configured.TrySetResult();
        var request = new TaskCompletionSource<ScreenShareVideoKeyframeRequestV1>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.ScreenShareVideoKeyframeRequestReceived += (_, e) => request.TrySetResult(e.Message);
        await host.SendScreenShareVideoStreamConfigAsync(CreateVideoStreamConfig(session, 1), ct);
        await configured.Task.WaitAsync(ct);

        // Keep config and feedback on fake control. No media or duplicate
        // control copy may bypass the SDK and rescue the missing fragment.
        using var adapter = new RealNknClientAdapter(receiver, options);
        adapter.MessageReceived += (_, message) => rx.Receive(message);
        var sends = new ConcurrentQueue<(string Destination, NknBridgeChannel Lane, byte[] Bytes)>();
        static bool IsFrame(byte[] bytes) =>
            EnvelopeCodec.TryDeserialize(bytes, out var env) && env.Type == MsgType.ScreenShareFrame;
        tx.BeforeSendCoreAsync = (destination, bytes, lane, _) =>
        {
            if (IsFrame(bytes)) sends.Enqueue((destination, lane, bytes.ToArray()));
            return Task.CompletedTask;
        };
        tx.ShouldDeliverSendAsync = (_, bytes, _) => Task.FromResult(!IsFrame(bytes));

        async Task SendFrameAsync(long id, bool key, byte[] bytes)
        {
            var fragments = ScreenShareVideoFragmenter.FragmentAccessUnit(session, 1, id,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 640, 360, "h264", key, bytes,
                maxFragmentRawBytes: id == 1 && partial ? 3 : bytes.Length);
            Assert.Equal(id == 1 && partial ? 2 : 1, fragments.Count);
            foreach (var fragment in fragments)
            {
                await host.SendScreenSharePayloadAsync(ScreenShareVideoPayloadCodec.SerializeFragment(fragment), ct);
                Assert.True(sends.TryDequeue(out var item));
                Assert.Equal(rx.MediaAddress, item.Destination);
                Assert.Equal(NknBridgeChannel.Media, item.Lane);
                var drop = id == 1 && fragment.FragmentIndex == fragments.Count - 1;
                await relay.SendAsync(tx.MediaAddress, item.Destination, item.Lane, item.Bytes, adapter, drop);
                if (id == 1) Assert.Equal(0, Assert.Single(frames).FrameId);
            }
        }

        byte[] initial = [0, 1, 2], recovery = [30, 31, 32], fresh = [40, 41, 42];
        await SendFrameAsync(0, true, initial);
        Assert.Equal(initial, Assert.Single(frames).EncodedFrameBytes);
        await SendFrameAsync(1, false, [10, 11, 12, 13, 14, 15]);
        var afterLoss = ScreenShareFrameLossAttributionRegistry.GetSnapshot(session);
        Assert.Equal(partial ? 2 : 1, afterLoss.FragmentSeenFrames);
        Assert.Equal(1, afterLoss.FramesAssembled);
        await SendFrameAsync(2, false, [20, 21, 22]);
        Assert.Equal(0, Assert.Single(frames).FrameId);
        var gap = ScreenShareFrameLossAttributionRegistry.GetSnapshot(session);

        // Supply a keyframe even if no request arrived, without resetting
        // the stream. This distinguishes a missing request from stalled output.
        await SendFrameAsync(3, true, recovery);
        var afterKeyframe = frames.Select(f => f.FrameId).ToArray();
        await SendFrameAsync(4, false, fresh);
        var end = ScreenShareFrameLossAttributionRegistry.GetSnapshot(session);
        Assert.Equal(partial ? 6 : 5, relay.SendCount);
        Assert.Empty(sends);
        Assert.Equal(0, Volatile.Read(ref disconnects));
        Assert.Equal(connects, (tx.ConnectCount, rx.ConnectCount));
        Assert.Equal(session, host.CurrentSessionSecurityState.SessionId?.Value);
        Assert.Equal(session, helper.CurrentSessionSecurityState.SessionId?.Value);
        Assert.True(gap.GapActive && end.RecoveryKeyframeResyncCount == 1 && !end.GapActive,
            $"Gap after frame 2: {gap.GapActive}; resyncs: {end.RecoveryKeyframeResyncCount}; " +
            $"assembled: {end.FramesAssembled}; emitted: [{string.Join(",", frames.Select(f => f.FrameId))}]");
        Assert.Equal(new long[] { 0, 3 }, afterKeyframe);
        Assert.Equal(new long[] { 0, 3, 4 }, frames.Select(f => f.FrameId));
        Assert.Collection(frames,
            f => Assert.Equal(initial, f.EncodedFrameBytes),
            f => { Assert.True(f.IsKeyFrame); Assert.Equal(ScreenShareRecoveryDeliveryClass.RecoveryOwner, f.RecoveryDeliveryClass); Assert.Equal(recovery, f.EncodedFrameBytes); },
            f => { Assert.False(f.IsKeyFrame); Assert.Equal(fresh, f.EncodedFrameBytes); });
        var feedback = await request.Task.WaitAsync(ct);
        Assert.Equal((session, 1L, "frame_gap_reassembler"), (feedback.SessionId, feedback.StreamEpoch, feedback.Reason));
    }
}
