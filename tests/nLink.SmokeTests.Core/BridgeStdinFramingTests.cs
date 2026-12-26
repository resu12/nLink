using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using NLink.Infra.Nkn;

namespace NLink.SmokeTests;

[Trait("FileTransferInfraSuite", "BridgeStdinFraming")]
[Trait("Area", "Core")]
public sealed partial class BridgeStdinFramingTests : CoreSmokeTestsBase
{
    public static IEnumerable<object[]> TranscriptChildren()
    {
        yield return new object[] { "node" };
        // Opt-in until the Go fixture is part of the development toolchain.
        // Never let a missing Go executable silently run the Node case instead.
        switch (Environment.GetEnvironmentVariable("NLINK_TEST_GO_STDIO"))
        {
            case null or "" or "0": yield break;
            case "1": yield return new object[] { "go-fixture" }; break;
            default: throw new InvalidOperationException("NLINK_TEST_GO_STDIO must be 0 or 1.");
        }
    }

    private static ProcessStartInfo TranscriptStart(string implementation, bool receiveFixture = false) =>
        implementation switch
        {
            "node" => NodeReference(receiveFixture: receiveFixture),
            "go-fixture" => new ProcessStartInfo(ResolvePathFromRepoRoot(Path.Combine("artifacts", "bridge-go", "stdio-fixture.exe"))),
            _ => throw new ArgumentOutOfRangeException(nameof(implementation)),
        };

    [Theory]
    [MemberData(nameof(TranscriptChildren))]
    public async Task BinaryControl_HeldFirstSendKeepsPingResponsiveAndSecondSendInOrder(string implementation)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true));
        byte[] first = [0, 13, 255], second = [10, 128];
        var frames = child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>();
        await child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame("hold-control.fixture", first, NknBridgeChannel.Control));
        await child.WaitAsync(() => frames.Any(f => f.PrimaryText == "entered-control.fixture"));
        byte[] queuedAndPing = [
            .. BridgeBinaryProtocol.BuildSendFrame("loopback.fixture", second, NknBridgeChannel.Control),
            .. Ping("control-held") ];
        await child.WriteAsync(queuedAndPing);
        await child.WaitAsync(() => child.HasPong("control-held"));
        Assert.Equal("entered-control.fixture", Assert.Single(frames).PrimaryText);

        // Release from the independent media lane; a third binary control send would be queued too.
        await child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame("release-control.fixture", [1], NknBridgeChannel.Media));
        await child.WaitAsync(() => frames.Any(f => f.PrimaryText == "loopback.fixture"));
        await child.ShutdownAsync();
        Assert.All(frames, f => Assert.Equal(NknBridgeChannel.Control, f.Channel));
        Assert.Equal(new[] { "entered-control.fixture", "hold-control.fixture", "loopback.fixture" }, frames.Select(f => f.PrimaryText));
        Assert.Equal(first, frames.ElementAt(0).Payload);
        Assert.Equal(first, frames.ElementAt(1).Payload);
        Assert.Equal(second, frames.ElementAt(2).Payload);
        Assert.Empty(child.Errors);
        Assert.Equal(0, child.CountEvent("error"));
    }

    [Fact]
    public async Task NodeTransportHealth_CountsSuccessfulBinarySendsAcrossLanesOnce()
    {
        var info = NodeReference(receiveFixture: true);
        info.Environment["NLINK_FIXTURE_RETRY_CLOCK"] = "summary";
        await using var child = await FramingChild.StartAsync(info);
        var frames = child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>();
        var lanes = new[] { NknBridgeChannel.Control, NknBridgeChannel.Media, NknBridgeChannel.Bulk };
        foreach (var lane in lanes)
        {
            await child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame("loopback.fixture", [(byte)lane], lane));
            await child.WaitAsync(() => frames.Any(f => f.Channel == lane && f.PrimaryText == "loopback.fixture"));
        }
        await child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame("json-send-reject.fixture", [99], NknBridgeChannel.Media));
        await child.WaitAsync(() => child.Errors.Any(e => e.Contains("ScreenShare queue send failed:", StringComparison.Ordinal)));

        var summaries = WithTextField(child.Output, "event", "bridge_transport_health_summary");
        Assert.Empty(summaries);
        foreach (var (window, expected) in new[] { (1, 3), (2, 0) })
        {
            var w = await child.TickTransportHealthAsync(window);
            Assert.Equal((2000, expected), (w.GetProperty("sample_window_ms").GetInt32(), w.GetProperty("frames_sent_since_last").GetInt32()));
        }
        await child.ShutdownAsync();
        Assert.Equal(lanes, frames.Take(3).Select(f => f.Channel));
        Assert.Equal(lanes.Select(l => (byte)l), frames.Take(3).Select(f => Assert.Single(f.Payload)));
        Assert.Equal(new[] { "loopback.fixture", "loopback.fixture", "loopback.fixture", "json-send-enter.fixture", "json-send-rejected.fixture" },
            frames.Select(f => f.PrimaryText));
        Assert.Equal((NknBridgeChannel.Media, (byte)99), (frames.Last().Channel, Assert.Single(frames.Last().Payload)));
        Assert.Contains("ScreenShare queue send failed:", Assert.Single(child.Errors));
    }

    [Fact]
    public async Task NodeTransportHealth_CountsInjectedReceivesWithoutSending()
    {
        var info = NodeReference(receiveFixture: true);
        info.Environment["NLINK_FIXTURE_RETRY_CLOCK"] = "summary";
        info.Environment["NLINK_FIXTURE_INJECT_HEALTH_RECEIVES"] = "1";
        await using var child = await FramingChild.StartAsync(info);
        var frames = child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>();
        await child.WaitAsync(() => frames.Count() >= 6);
        Assert.Empty(WithTextField(child.Output, "event", "bridge_transport_health_summary"));
        for (int window = 1; window <= 2; window++)
        {
            var w = await child.TickTransportHealthAsync(window);
            Assert.Equal((2000, 0), (w.GetProperty("sample_window_ms").GetInt32(), w.GetProperty("frames_sent_since_last").GetInt32()));
            foreach (var (lane, messages, bytes) in new[] { ("control", 1, 2), ("media", 2, 3), ("bulk", 3, 5), ("total", 6, 10) })
                Assert.Equal(window == 1 ? (messages, bytes) : (0, 0),
                    (w.GetProperty($"{lane}_messages_received_since_last").GetInt32(), w.GetProperty($"{lane}_bytes_received_since_last").GetInt32()));
        }
        await child.ShutdownAsync();
        Assert.Equal(6, frames.Count());
        Assert.All(frames, f => Assert.Equal("health-receive.fixture", f.PrimaryText));
        foreach (var (lane, payloads) in new[] { (NknBridgeChannel.Control, new[] { "00FF" }),
            (NknBridgeChannel.Media, new[] { "01", "0203" }), (NknBridgeChannel.Bulk, new[] { "04", "05", "060708" }) })
            Assert.Equal(payloads, frames.Where(f => f.Channel == lane).Select(f => Convert.ToHexString(f.Payload)));
        Assert.Empty(child.Errors);
    }

    [Fact]
    public async Task NodeTransportHealth_ReceiveAgesPersistAcrossIdleWindows()
    {
        var info = NodeReference(receiveFixture: true);
        info.Environment["NLINK_FIXTURE_RETRY_CLOCK"] = "summary";
        info.Environment["NLINK_FIXTURE_INJECT_HEALTH_RECEIVES"] = "ages";
        await using var child = await FramingChild.StartAsync(info);
        foreach (var (window, control, media, bulk, counts) in new[] {
            (1, 1500, 500, -1, new[] { 1, 1, 0, 2 }), (2, 1000, 2500, 1500, new[] { 1, 0, 1, 2 }),
            (3, 3000, 4500, 3500, new[] { 0, 0, 0, 0 }) })
        {
            var w = await child.TickTransportHealthAsync(window);
            Assert.Equal((control, media, bulk), (w.GetProperty("control_last_received_age_ms").GetInt32(),
                w.GetProperty("media_last_received_age_ms").GetInt32(), w.GetProperty("bulk_last_received_age_ms").GetInt32()));
            Assert.Equal((2000, 0), (w.GetProperty("sample_window_ms").GetInt32(), w.GetProperty("frames_sent_since_last").GetInt32()));
            foreach (var (lane, count) in new[] { "control", "media", "bulk", "total" }.Zip(counts))
                Assert.Equal((count, count), (w.GetProperty($"{lane}_messages_received_since_last").GetInt32(),
                    w.GetProperty($"{lane}_bytes_received_since_last").GetInt32()));
        }
        await child.ShutdownAsync();
        var frames = child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>();
        Assert.Equal(new[] { NknBridgeChannel.Control, NknBridgeChannel.Media, NknBridgeChannel.Bulk, NknBridgeChannel.Control }, frames.Select(f => f.Channel));
        Assert.All(frames, f => Assert.Equal("health-age.fixture", f.PrimaryText));
        Assert.Empty(child.Errors);
    }

    [Fact]
    public async Task NodeTransportHealth_ReadinessAgeStartsWithLastLaneWithoutTraffic()
    {
        var info = NodeReference(receiveFixture: true);
        info.Environment["NLINK_FIXTURE_RETRY_CLOCK"] = "summary";
        info.Environment["NLINK_FIXTURE_DELAY_BULK_READY"] = "1";
        await using var child = await FramingChild.StartAsync(info, connect: false);
        await child.WriteAsync("{\"cmd\":\"connect\",\"id\":\"partial\",\"identifier\":\"readiness-fixture\"}\n"u8.ToArray());
        await child.WaitAsync(() => WithTextField(WithTextField(child.Output, "event", "ok"), "id", "partial").Any());
        foreach (var (window, bulk, age) in new[] { (1, 0, -1), (2, 1, 1500), (3, 1, 3500) })
        {
            var w = await child.TickTransportHealthAsync(window);
            Assert.Equal((1, 1, bulk, bulk, age), (w.GetProperty("control_ready").GetInt32(), w.GetProperty("media_ready").GetInt32(),
                w.GetProperty("bulk_ready").GetInt32(), w.GetProperty("ready_emitted").GetInt32(), w.GetProperty("client_ready_age_ms").GetInt32()));
            Assert.Equal(bulk, child.CountEvent("ready"));
            Assert.Equal((2000, 0, 0, 0), (w.GetProperty("sample_window_ms").GetInt32(), w.GetProperty("frames_sent_since_last").GetInt32(),
                w.GetProperty("total_messages_received_since_last").GetInt32(), w.GetProperty("total_bytes_received_since_last").GetInt32()));
        }
        await child.ShutdownAsync();
        Assert.Equal(1, child.CountEvent("ready"));
        Assert.DoesNotContain(child.Transcript, entry => entry.Frame is not null);
        Assert.Equal(0, child.CountEvent("error"));
        Assert.Empty(child.Errors);
    }

    [Fact]
    public async Task NodeTransportHealth_OnlyControlLossCountsAndReasonSurvivesIdle()
    {
        var info = NodeReference(receiveFixture: true);
        info.Environment["NLINK_FIXTURE_RETRY_CLOCK"] = "summary";
        info.Environment["NLINK_FIXTURE_HEALTH_DISCONNECTS"] = "1";
        await using var child = await FramingChild.StartAsync(info);
        foreach (var (window, count, reason) in new[] { (1, 0, "(none)"), (2, 1, "Closed"), (3, 0, "Closed") })
        {
            var w = await child.TickTransportHealthAsync(window);
            Assert.Equal(count, w.GetProperty("disconnect_count_since_last").GetInt32());
            Assert.Equal(reason, w.GetProperty("latest_disconnect_reason").GetString());
            Assert.Equal((window == 1 ? 1 : 0, 0, 1), (w.GetProperty("control_ready").GetInt32(),
                w.GetProperty("media_ready").GetInt32(), w.GetProperty("bulk_ready").GetInt32()));
            Assert.Equal((2000, 0, 0, 0), (w.GetProperty("sample_window_ms").GetInt32(), w.GetProperty("frames_sent_since_last").GetInt32(),
                w.GetProperty("total_messages_received_since_last").GetInt32(), w.GetProperty("total_bytes_received_since_last").GetInt32()));
            Assert.Equal(window == 1 ? 0 : 1, child.CountEvent("disconnected"));
        }
        Assert.Equal("Closed", Assert.Single(WithTextField(child.Output, "event", "disconnected")).GetProperty("reason").GetString());
        await child.ShutdownAsync();
        Assert.Equal(new[] { "Closed", "shutdown" },
            WithTextField(child.Output, "event", "disconnected").Select(r => r.GetProperty("reason").GetString()));
        Assert.DoesNotContain(child.Transcript, entry => entry.Frame is not null);
        Assert.EndsWith("Ignoring media disconnect while control channel remains authoritative (Disconnected)", Assert.Single(child.LaneLossDiagnostics));
        Assert.Equal(0, child.CountEvent("error"));
        Assert.Empty(child.Errors);
    }

    [Fact]
    public async Task NodeTransportHealth_NonfatalSdkErrorsCountWithoutTrafficOrDisconnect()
    {
        var info = NodeReference(receiveFixture: true);
        info.Environment["NLINK_FIXTURE_RETRY_CLOCK"] = "summary";
        info.Environment["NLINK_FIXTURE_HEALTH_SDK_ERRORS"] = "1";
        await using var child = await FramingChild.StartAsync(info);
        foreach (var (window, connectFailed, wsErrors) in new[] { (1, 1, 2), (2, 0, 0) })
        {
            var w = await child.TickTransportHealthAsync(window);
            Assert.Equal((2000, connectFailed, wsErrors), (w.GetProperty("sample_window_ms").GetInt32(),
                w.GetProperty("connect_failed_count_since_last").GetInt32(), w.GetProperty("ws_error_count_since_last").GetInt32()));
            Assert.Equal((1, 1, 1, 1), (w.GetProperty("control_ready").GetInt32(), w.GetProperty("media_ready").GetInt32(),
                w.GetProperty("bulk_ready").GetInt32(), w.GetProperty("ready_emitted").GetInt32()));
            Assert.Equal(0, w.GetProperty("disconnect_count_since_last").GetInt32());
            Assert.Equal("(none)", w.GetProperty("latest_disconnect_reason").GetString());
            Assert.Equal((0, 0, 0), (w.GetProperty("frames_sent_since_last").GetInt32(),
                w.GetProperty("total_messages_received_since_last").GetInt32(), w.GetProperty("total_bytes_received_since_last").GetInt32()));
            Assert.Equal(1, child.CountEvent("ready"));
            Assert.Equal(0, child.CountEvent("disconnected"));
        }
        await child.ShutdownAsync();
        Assert.Equal("shutdown", Assert.Single(WithTextField(child.Output, "event", "disconnected")).GetProperty("reason").GetString());
        Assert.DoesNotContain(child.Transcript, entry => entry.Frame is not null);
        Assert.Equal(0, child.CountEvent("error"));
        Assert.EndsWith("Connect failed (SDK reported onConnectFailed)", Assert.Single(child.Errors));
    }

    [Fact]
    public Task NodeTransportHealth_OneTlsFallbackWithoutTraffic() => CheckRpcFallbackAsync(multiple: false);

    [Fact]
    public Task NodeTransportHealth_PreflightTimeoutClampsToOneSecond() => CheckRpcFallbackAsync(multiple: false, omitDelay: true);

    [Fact]
    public Task NodeTransportHealth_MultiRpcFallbackWithoutTraffic() => CheckRpcFallbackAsync(multiple: true);

    [Fact]
    public Task NodeTransportHealth_MultiRpcFallbackWithoutProgress() => CheckRpcFallbackAsync(multiple: true, preflight: false);

    private static async Task CheckRpcFallbackAsync(bool multiple, bool preflight = true, bool omitDelay = false)
    {
        const string a = "https://rpc-a.test", b = "https://rpc-b.test";
        var info = NodeReference(receiveFixture: true);
        info.Environment["NLINK_FIXTURE_RETRY_CLOCK"] = "summary";
        info.Environment[multiple ? "NLINK_FIXTURE_UNREADY_RPC" : "NLINK_FIXTURE_TLS_ONLY_RPC"] = a;
        await using var child = await FramingChild.StartAsync(info, connect: false);
        var connect = JsonSerializer.SerializeToNode(new { cmd = "connect", id = "bootstrap", identifier = "peer", connectId = "attempt-A",
            seedRpc = multiple ? $"{a};{b}" : a, preflightRpcEnabled = preflight,
            preflightTimeoutMs = 700, preflightConcurrency = 8, preflightCacheTtlMs = 600000 })!.AsObject();
        if (!omitDelay) connect["fallbackDelayMs"] = 2500;
        await child.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(connect) + "\n"));
        await child.WaitAsync(() => WithTextField(WithTextField(child.Output, "event", "ok"), "id", "bootstrap").Any());
        var windows = omitDelay ? new[] { (a, "tls_fallback", 1, 1), (a, "tls_fallback", 0, 1) } : multiple
            ? new[] { (a, "initial", 0, 0), (a, "tls_fallback", 1, 0), (b, "fallback", 1, 1), (b, "fallback", 0, 1) }
            : new[] { (a, "initial", 0, 0), (a, "tls_fallback", 1, 1), (a, "tls_fallback", 0, 1) };
        int window = 0;
        foreach (var (rpc, stage, attempts, ready) in windows)
        {
            var w = await child.TickTransportHealthAsync(++window);
            Assert.Equal(attempts, w.GetProperty("rpc_fallback_attempt_count_since_last").GetInt32());
            Assert.Equal(rpc, w.GetProperty("selected_rpc").GetString());
            Assert.Equal(rpc == a ? "abaaf283" : "6a213cc8", w.GetProperty("selected_rpc_key").GetString());
            Assert.Equal(stage, w.GetProperty("selected_rpc_stage").GetString());
            Assert.Equal((ready, ready, ready, ready), (w.GetProperty("control_ready").GetInt32(), w.GetProperty("media_ready").GetInt32(),
                w.GetProperty("bulk_ready").GetInt32(), w.GetProperty("ready_emitted").GetInt32()));
            Assert.Equal(ready, child.CountEvent("ready"));
            Assert.Equal((2000, 0, 0, 0), (w.GetProperty("sample_window_ms").GetInt32(), w.GetProperty("frames_sent_since_last").GetInt32(),
                w.GetProperty("total_messages_received_since_last").GetInt32(), w.GetProperty("total_bytes_received_since_last").GetInt32()));
        }
        Assert.Equal(0, child.CountEvent("disconnected"));
        await child.ShutdownAsync();
        // Keep the connect ACK and ready as ordering anchors; ignore clock-subscription ACKs.
        var records = child.Output.Where(r => r.TryGetProperty("event", out var name) &&
            (name.GetString()!.StartsWith("rpc_", StringComparison.Ordinal) || name.ValueEquals("ready") ||
             (name.ValueEquals("ok") && r.GetProperty("id").ValueEquals("bootstrap")))).ToArray();
        var expected = !preflight ? new[] { "ok", "ready" } : multiple
            ? new[] { "rpc_preflight", "rpc_selected", "ok", "rpc_fallback_attempt", "rpc_selected", "rpc_fallback_attempt", "rpc_selected", "ready" }
            : new[] { "rpc_preflight", "rpc_selected", "ok", "rpc_fallback_attempt", "rpc_selected", "ready" };
        Assert.Equal(expected, records.Select(r => r.GetProperty("event").GetString()));
        if (preflight)
        {
            var first = records[0];
            long start = first.GetProperty("ts").GetInt64();
            Assert.True(start > 0);
            Assert.Equal(6, first.EnumerateObject().Count());
            Assert.Equal("attempt-A", first.GetProperty("connectId").GetString());
            Assert.Equal((700, 8, 600000), (first.GetProperty("timeoutMs").GetInt32(),
                first.GetProperty("concurrency").GetInt32(), first.GetProperty("cacheTtlMs").GetInt32()));
            int delay = omitDelay ? 1000 : 2500;
            CheckSelection(records[1], a, "initial", 0, 0);
            CheckSelection(records[3], a, "tls_fallback", 1, delay);
            CheckSelection(records[4], a, "tls_fallback", 1, delay);
            if (multiple)
            {
                CheckSelection(records[5], b, "fallback", 0, 2 * delay);
                CheckSelection(records[6], b, "fallback", 0, 2 * delay);
            }

            void CheckSelection(JsonElement r, string rpc, string stage, int tls, long elapsed)
            {
                bool retry = r.GetProperty("event").ValueEquals("rpc_fallback_attempt");
                Assert.Equal(retry ? 7 : 6, r.EnumerateObject().Count());
                Assert.Equal("attempt-A", r.GetProperty("connectId").GetString());
                Assert.Equal((rpc, stage, tls, elapsed), (r.GetProperty("rpc").GetString(), r.GetProperty("stage").GetString(),
                    r.GetProperty("tls").GetInt32(), r.GetProperty("ts").GetInt64() - start));
                if (retry) Assert.Equal(delay, r.GetProperty("fallbackDelayMs").GetInt32());
            }
        }
        Assert.Single(WithTextField(WithTextField(child.Output, "event", "ok"), "id", "bootstrap"));
        Assert.Equal("attempt-A", Assert.Single(WithTextField(child.Output, "event", "ready")).GetProperty("connectId").GetString());
        Assert.DoesNotContain(child.Transcript, entry => entry.Frame is not null);
        Assert.Equal(0, child.CountEvent("error"));
        Assert.Empty(child.Errors);
    }

    [Fact]
    public async Task NodeTransportHealth_ReconnectCancelsPendingRpcFallback()
    {
        const string rpc = "https://rpc-a.test";
        var info = NodeReference(receiveFixture: true);
        info.Environment["NLINK_FIXTURE_RETRY_CLOCK"] = "summary";
        info.Environment["NLINK_FIXTURE_RECONNECT_RPC"] = rpc;
        await using var child = await FramingChild.StartAsync(info, connect: false);

        async Task Connect(string peer)
        {
            var connect = new { cmd = "connect", id = peer, identifier = peer, connectId = peer,
                seedRpc = rpc, preflightRpcEnabled = true, fallbackDelayMs = 2500 };
            await child.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(connect) + "\n"));
            await child.WaitAsync(() => WithTextField(WithTextField(child.Output, "event", "ok"), "id", peer).Any());
        }

        await Connect("original");
        for (int tick = 1; tick <= 4; tick++)
        {
            if (tick == 2) await Connect("replacement"); // At 2 s, 500 ms before the old deadline.
            var w = await child.TickTransportHealthAsync(tick);
            int ready = tick >= 3 ? 1 : 0;
            Assert.Equal(tick == 1 ? "original" : "replacement", w.GetProperty("connect_id").GetString());
            Assert.Equal(tick == 3 ? 1 : 0, w.GetProperty("rpc_fallback_attempt_count_since_last").GetInt32());
            Assert.Equal(ready == 0 ? "initial" : "tls_fallback", w.GetProperty("selected_rpc_stage").GetString());
            Assert.Equal(ready, w.GetProperty("ready_emitted").GetInt32());
            Assert.Equal(ready, child.CountEvent("ready"));
            Assert.Equal(ready, child.CountEvent("rpc_fallback_attempt"));
            Assert.Equal((0, 0, 0), (w.GetProperty("frames_sent_since_last").GetInt32(),
                w.GetProperty("total_messages_received_since_last").GetInt32(), w.GetProperty("total_bytes_received_since_last").GetInt32()));
        }
        Assert.Equal(0, child.CountEvent("disconnected"));
        await child.ShutdownAsync();
        var progress = child.Output.Where(r => r.TryGetProperty("event", out var e) &&
            e.GetString()!.StartsWith("rpc_", StringComparison.Ordinal)).ToArray();
        long start = progress[0].GetProperty("ts").GetInt64();
        Assert.Equal(new[]
        {
            ("rpc_preflight", "original", 0L), ("rpc_selected", "original", 0L),
            ("rpc_preflight", "replacement", 2000L), ("rpc_selected", "replacement", 2000L),
            ("rpc_fallback_attempt", "replacement", 4500L), ("rpc_selected", "replacement", 4500L)
        }, progress.Select(r => (r.GetProperty("event").GetString(), r.GetProperty("connectId").GetString(),
            r.GetProperty("ts").GetInt64() - start)));
        var retry = progress[4];
        Assert.Equal((rpc, "tls_fallback", 1, 2500), (retry.GetProperty("rpc").GetString(), retry.GetProperty("stage").GetString(),
            retry.GetProperty("tls").GetInt32(), retry.GetProperty("fallbackDelayMs").GetInt32()));
        var winner = Assert.Single(WithTextField(child.Output, "event", "ready"));
        Assert.Equal("replacement", winner.GetProperty("connectId").GetString());
        Assert.Equal("replacement.fixture", winner.GetProperty("controlAddress").GetString());
        Assert.DoesNotContain(child.Transcript, entry => entry.Frame is not null);
        Assert.Equal(0, child.CountEvent("error"));
        Assert.Empty(child.Errors);
    }

    [Fact]
    public async Task NodeTransportHealth_InitialRpcRotatesAcrossReconnectWithoutTraffic()
    {
        var info = NodeReference(receiveFixture: true);
        info.Environment["NLINK_FIXTURE_RETRY_CLOCK"] = "summary";
        await using var child = await FramingChild.StartAsync(info, connect: false);
        const string a = "https://rpc-a.test", b = "https://rpc-b.test";
        var connect = new { cmd = "connect", identifier = "peer", id = "request", seedRpc = $" {a} ; {b} " };
        foreach (var (window, rpc, key) in new[] { (1, a, "abaaf283"), (2, b, "6a213cc8"), (3, a, "abaaf283") })
        {
            await child.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(connect) + "\n"));
            await child.WaitAsync(() => child.CountEvent("ready") == window);
            var w = await child.TickTransportHealthAsync(window);
            Assert.Equal(rpc, w.GetProperty("selected_rpc").GetString());
            Assert.Equal(key, w.GetProperty("selected_rpc_key").GetString());
            Assert.Equal("initial", w.GetProperty("selected_rpc_stage").GetString());
            Assert.Equal((2000, 0, 0, 0), (w.GetProperty("sample_window_ms").GetInt32(), w.GetProperty("frames_sent_since_last").GetInt32(),
                w.GetProperty("total_messages_received_since_last").GetInt32(), w.GetProperty("total_bytes_received_since_last").GetInt32()));
            Assert.Equal(0, child.CountEvent("disconnected"));
        }
        await child.ShutdownAsync();
        Assert.DoesNotContain(child.Transcript, entry => entry.Frame is not null);
        Assert.Equal(0, child.CountEvent("error"));
        Assert.Empty(child.Errors);
    }

    [Fact]
    public async Task NodeTransportHealth_SubclientCountsFollowConnectOverridesWithoutTraffic()
    {
        var info = NodeReference(receiveFixture: true);
        info.Environment["NLINK_FIXTURE_RETRY_CLOCK"] = "summary";
        await using var child = await FramingChild.StartAsync(info, connect: false);
        foreach (var (window, members, expected) in new[] {
            (1, "", (4, 8, 4)),
            (2, ",\"numSubClients\":2,\"bulkNumSubClients\":3", (2, 2, 3)),
            (3, "", (4, 8, 4)) })
        {
            await child.WriteAsync(Encoding.UTF8.GetBytes("{\"cmd\":\"connect\",\"identifier\":\"peer\",\"id\":\"request\"" + members + "}\n"));
            await child.WaitAsync(() => child.CountEvent("ready") == window);
            var w = await child.TickTransportHealthAsync(window);
            Assert.Equal(expected, (w.GetProperty("control_subclients").GetInt32(),
                w.GetProperty("media_subclients").GetInt32(), w.GetProperty("bulk_subclients").GetInt32()));
            Assert.Equal(4, w.GetProperty("bulk_send_concurrency").GetInt32());
            Assert.Equal((2000, 0, 0, 0), (w.GetProperty("sample_window_ms").GetInt32(), w.GetProperty("frames_sent_since_last").GetInt32(),
                w.GetProperty("total_messages_received_since_last").GetInt32(), w.GetProperty("total_bytes_received_since_last").GetInt32()));
            Assert.Equal(0, child.CountEvent("disconnected"));
        }
        await child.ShutdownAsync();
        Assert.DoesNotContain(child.Transcript, entry => entry.Frame is not null);
        Assert.Equal(0, child.CountEvent("error"));
        Assert.Empty(child.Errors);
    }

    [Fact]
    public async Task NodeTransportHealth_BulkPolicyFollowsSwitchAndPlainReconnectWithoutTraffic()
    {
        var info = NodeReference(receiveFixture: true);
        info.Environment.Remove("NLINK_NKN_BULK_SEND_MODE");
        info.Environment["NLINK_FIXTURE_RETRY_CLOCK"] = "summary";
        await using var child = await FramingChild.StartAsync(info);
        async Task CheckWindow(int window, string mode, int slots)
        {
            var w = await child.TickTransportHealthAsync(window);
            Assert.Equal(mode, w.GetProperty("bulk_send_mode").GetString());
            Assert.Equal(slots, w.GetProperty("bulk_send_concurrency").GetInt32());
            Assert.Equal((2000, 0, 0, 0), (w.GetProperty("sample_window_ms").GetInt32(), w.GetProperty("frames_sent_since_last").GetInt32(),
                w.GetProperty("total_messages_received_since_last").GetInt32(), w.GetProperty("total_bytes_received_since_last").GetInt32()));
        }
        await CheckWindow(1, "fanout", 4);
        await SetBulkModeAsync(child, "round_robin", 6);
        await CheckWindow(2, "round_robin", 6);
        await child.WriteAsync(Encoding.UTF8.GetBytes("{\"cmd\":\"connect\",\"id\":\"reconnect\",\"identifier\":\"framing-regression\"}\n"));
        await child.WaitAsync(() => child.CountEvent("ready") == 2);
        await CheckWindow(3, "fanout", 4);
        await child.ShutdownAsync();
        Assert.DoesNotContain(child.Transcript, entry => entry.Frame is not null);
        Assert.Equal(0, child.CountEvent("error"));
        Assert.Empty(child.Errors);
    }

    [Fact]
    public async Task NodeTransportHealth_RejectedReconnectReportsAttemptedIdentity()
    {
        var info = NodeReference(receiveFixture: true);
        info.Environment["NLINK_FIXTURE_RETRY_CLOCK"] = "summary";
        await using var child = await FramingChild.StartAsync(info, connect: false);
        await child.WriteAsync(Encoding.UTF8.GetBytes("{\"cmd\":\"connect\",\"identifier\":\"tick-after-close\",\"id\":\"a\",\"connectId\":\"attempt-A\"}\n"));
        await child.WaitAsync(() => child.CountEvent("ready") == 1);
        var first = await child.TickTransportHealthAsync(1);
        Assert.Equal("attempt-A", first.GetProperty("connect_id").GetString());
        Assert.Equal("fc3a54c3", first.GetProperty("connect_key").GetString());

        await child.WriteAsync(Encoding.UTF8.GetBytes("{\"cmd\":\"connect\",\"id\":\"b\",\"connectId\":\"attempt-B\",\"bulkSendConcurrency\":{\"toString\":null}}\n"));
        await child.WaitAsync(() => child.CountEvent("error") == 1 && child.CountEvent("bridge_transport_health_summary") == 2);
        await child.ShutdownAsync();
        Assert.Equal("b", Assert.Single(WithTextField(child.Output, "event", "error")).GetProperty("id").GetString());
        Assert.Contains("Command failed (connect)", Assert.Single(child.Errors));
        Assert.Equal(1, child.CountEvent("ready"));
        var rejected = Assert.Single(WithTextField(child.Output, "event", "bridge_transport_health_summary").Skip(1));
        Assert.Equal("attempt-B", rejected.GetProperty("connect_id").GetString());
        Assert.Equal("7c4d25c3", rejected.GetProperty("connect_key").GetString());
        Assert.Equal(0, rejected.GetProperty("ready_emitted").GetInt32());
        Assert.DoesNotContain(child.Transcript, entry => entry.Frame is not null);
    }

    [Fact]
    public async Task NodeTransportHealth_ConnectIdentityFollowsReconnectWithoutTraffic()
    {
        var info = NodeReference(receiveFixture: true);
        info.Environment["NLINK_FIXTURE_RETRY_CLOCK"] = "summary";
        await using var child = await FramingChild.StartAsync(info, connect: false);
        // Literal members keep the later lookalike on the wire after the exact key.
        foreach (var (window, members, expectedId, key) in new[] {
            (1, ",\"connectId\":\" attempt-A \"", " attempt-A ", "fc3a54c3"),
            (2, ",\"connectId\":\"attempt-B\"", "attempt-B", "7c4d25c3"),
            (3, "", "(none)", "3c6b183d"),
            (4, ",\"connectId\":\"attempt-A\",\"ConnectID\":\"attempt-B\"", "attempt-A", "fc3a54c3"),
            (5, ",\"ConnectID\":\"attempt-B\"", "(none)", "3c6b183d") })
        {
            await child.WriteAsync(Encoding.UTF8.GetBytes("{\"cmd\":\"connect\",\"identifier\":\"peer\",\"id\":\"request\"" + members + "}\n"));
            await child.WaitAsync(() => child.CountEvent("ready") == window);
            var w = await child.TickTransportHealthAsync(window);
            Assert.Equal(expectedId, w.GetProperty("connect_id").GetString());
            Assert.Equal(key, w.GetProperty("connect_key").GetString());
            Assert.Equal((2000, 0, 0, 0), (w.GetProperty("sample_window_ms").GetInt32(), w.GetProperty("frames_sent_since_last").GetInt32(),
                w.GetProperty("total_messages_received_since_last").GetInt32(), w.GetProperty("total_bytes_received_since_last").GetInt32()));
            Assert.Equal(0, child.CountEvent("disconnected"));
        }
        await child.ShutdownAsync();
        Assert.DoesNotContain(child.Transcript, entry => entry.Frame is not null);
        Assert.Equal(0, child.CountEvent("error"));
        Assert.Empty(child.Errors);
    }

    private static void AssertMediaSendDuration(JsonElement w, int avgMedian, int p95Max) =>
        Assert.Equal((avgMedian, avgMedian, p95Max, p95Max),
            (w.GetProperty("media_send_started_to_media_send_resolved_avg_ms").GetInt32(), w.GetProperty("media_send_started_to_media_send_resolved_median_ms").GetInt32(),
             w.GetProperty("media_send_started_to_media_send_resolved_p95_ms").GetInt32(), w.GetProperty("media_send_started_to_media_send_resolved_max_ms").GetInt32()));

    private static void AssertMediaSendStartDelay(JsonElement w, int expected)
    {
        foreach (var stat in new[] { "avg", "median", "p95", "max" })
            Assert.Equal(expected, w.GetProperty($"queue_dequeue_to_media_send_started_{stat}_ms").GetInt32());
    }

    [Fact]
    public async Task NodeMediaSummary_ImmediateSendHasZeroStartDelay()
    {
        var info = NodeReference(receiveFixture: true);
        info.Environment["NLINK_FIXTURE_RETRY_CLOCK"] = "summary";
        await using var child = await FramingChild.StartAsync(info);
        var media = child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>().Where(f => f.Channel == NknBridgeChannel.Media);
        var summaries = WithTextField(child.Output, "event", "bridge_media_send_summary");
        byte[] payload = [7, 11];
        await child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame("loopback.fixture", payload, NknBridgeChannel.Media));
        await child.WaitAsync(() => media.Any(f => f.PrimaryText == "loopback.fixture"));
        foreach (var (window, timing, sent) in new[] { (1, 0, 1), (2, -1, 0) })
        {
            await child.AdvanceSummaryClockAsync(2000); // Clock ticks travel over control.
            await child.WaitAsync(() => summaries.Count() >= window);
            var w = Assert.Single(summaries.Skip(window - 1));
            AssertFrameToEnqueue(w, timing);
            AssertMediaSendStartDelay(w, timing);
            AssertMediaSendDuration(w, timing, timing);
            foreach (var stat in new[] { "avg", "median", "p95", "max" })
                Assert.Equal(timing, w.GetProperty($"queue_enqueue_to_queue_dequeue_{stat}_ms").GetInt32());
            Assert.Equal((sent, 0, 0, 2000), (w.GetProperty("frames_sent").GetInt32(), w.GetProperty("send_failures").GetInt32(),
                w.GetProperty("queue_drops").GetInt32(), w.GetProperty("sample_window_ms").GetInt32()));
        }
        await child.ShutdownAsync();
        Assert.Equal(payload, Assert.Single(media).Payload);
        Assert.Empty(child.Errors);
    }

    [Fact]
    public async Task NodeMediaSummary_CountsSettledSendsOncePerWindow()
    {
        var info = NodeReference(receiveFixture: true);
        info.Environment["NLINK_FIXTURE_RETRY_CLOCK"] = "summary";
        await using var child = await FramingChild.StartAsync(info);
        var media = child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>().Where(f => f.Channel == NknBridgeChannel.Media);
        var summaries = WithTextField(child.Output, "event", "bridge_media_send_summary");
        async Task CheckWindow(int number, int sent, int failures, int durationAvgMedian, int durationP95Max)
        {
            // Tick through control so the clock neither waits behind nor counts as a media send.
            await child.AdvanceSummaryClockAsync(2000);
            await child.WaitAsync(() => summaries.Count() >= number);
            var windows = summaries.ToArray();
            Assert.Equal(number, windows.Length);
            var w = windows[^1];
            AssertMediaSendDuration(w, durationAvgMedian, durationP95Max);
            Assert.Equal((2000, sent, failures), (w.GetProperty("sample_window_ms").GetInt32(),
                w.GetProperty("frames_sent").GetInt32(), w.GetProperty("send_failures").GetInt32()));
        }

        byte[] held = [7], rejected = [11];
        await child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame("hold-media.fixture", held, NknBridgeChannel.Media));
        await child.WaitAsync(() => media.Any(f => f.PrimaryText == "entered-media.fixture"));
        await CheckWindow(1, 0, 0, -1, -1);
        Assert.Equal("entered-media.fixture", Assert.Single(media).PrimaryText);
        await child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame("release-media.fixture", [1], NknBridgeChannel.Control));
        await child.WaitAsync(() => media.Any(f => f.PrimaryText == "hold-media.fixture"));
        await child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame("json-send-reject.fixture", rejected, NknBridgeChannel.Media));
        await child.WaitAsync(() => child.Errors.Any(e => e.Contains("ScreenShare queue send failed:", StringComparison.Ordinal)));
        await CheckWindow(2, 1, 1, 1000, 2000); // One 2000 ms success and one immediate rejection.
        await CheckWindow(3, 0, 0, -1, -1);
        await child.ShutdownAsync();
        Assert.Equal(new[] { "entered-media.fixture", "hold-media.fixture", "json-send-enter.fixture", "json-send-rejected.fixture" },
            media.Select(f => f.PrimaryText));
        Assert.Equal(held, media.ElementAt(1).Payload);
        Assert.Equal(rejected, media.Last().Payload);
        Assert.Contains("ScreenShare queue send failed:", Assert.Single(child.Errors));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NodeMediaSummary_WaitingFramesAreNotRecountedOnFlushOrHandoff(bool flush)
    {
        var info = NodeReference(receiveFixture: true);
        info.Environment["NLINK_FIXTURE_RETRY_CLOCK"] = "summary";
        await using var child = await FramingChild.StartAsync(info);
        var media = child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>().Where(f => f.Channel == NknBridgeChannel.Media);
        var summaries = WithTextField(child.Output, "event", "bridge_media_send_summary");
        Task Send(string dst, byte value, NknBridgeChannel lane = NknBridgeChannel.Media) =>
            child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame(dst, [value], lane));
        async Task SetPolicy(string id, bool flush)
        {
            var cmd = new { cmd = "setScreenSharePolicy", id, mode = "catch_up_only", generation = 0, flushQueued = flush };
            await child.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(cmd) + "\n"));
            await child.WaitAsync(() => WithTextField(WithTextField(child.Output, "event", "ok"), "id", id).Any());
        }
        async Task Check(int advanceMs, int window, string mode, int depth, int age, int drops, int sent)
        {
            await child.AdvanceSummaryClockAsync(advanceMs); // Independent control lane.
            await child.WaitAsync(() => summaries.Count() >= window);
            var records = summaries.ToArray();
            Assert.Equal(window, records.Length);
            var r = records[^1];
            AssertFrameToEnqueue(r, window <= 2 ? 0 : -1); // Head in window 1, both followers in window 2.
            Assert.Equal((mode, depth, age, drops, sent, 0, 2000),
                (r.GetProperty("queue_mode").GetString(), r.GetProperty("queue_depth").GetInt32(),
                 r.GetProperty("oldest_queued_age_ms").GetInt32(), r.GetProperty("queue_drops").GetInt32(),
                 r.GetProperty("frames_sent").GetInt32(), r.GetProperty("send_failures").GetInt32(), r.GetProperty("sample_window_ms").GetInt32()));
        }

        await Send("hold-media.fixture", 7);
        await child.WaitAsync(() => media.Any(f => f.PrimaryText == "entered-media.fixture"));
        await Check(2000, 1, "normal", 0, 0, 0, 0);
        await child.AdvanceSummaryClockAsync(500);
        await Send("loopback.fixture", 11); // 2.5 s
        await child.WriteAsync(Ping("first-waiting"));
        await child.WaitAsync(() => child.HasPong("first-waiting"));
        await child.AdvanceSummaryClockAsync(1000);
        await Send("topic-loopback.fixture", 13); // 3.5 s
        await SetPolicy("keep", false);
        await Check(500, 2, "catch_up_only", 2, 1500, 0, 0);
        if (flush) await SetPolicy("flush", true);
        await Send("release-media.fixture", 1, NknBridgeChannel.Control);
        await child.WaitAsync(() => media.Any(f => f.PrimaryText == (flush ? "hold-media.fixture" : "topic-loopback.fixture")));
        await Check(2000, 3, "catch_up_only", 0, 0, flush ? 2 : 0, flush ? 1 : 3);
        await Check(2000, 4, "catch_up_only", 0, 0, 0, 0);
        await child.ShutdownAsync();
        Assert.Equal(flush ? new[] { "entered-media.fixture", "hold-media.fixture" } :
            new[] { "entered-media.fixture", "hold-media.fixture", "loopback.fixture", "topic-loopback.fixture" }, media.Select(f => f.PrimaryText));
        Assert.Equal(flush ? new byte[] { 7, 7 } : new byte[] { 7, 7, 11, 13 }, media.Select(f => Assert.Single(f.Payload)));
        Assert.Empty(child.Errors);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NodeMediaSummary_QueueWaitAndSendDuration(bool holdAcrossTick)
    {
        var info = NodeReference(receiveFixture: true);
        info.Environment["NLINK_FIXTURE_RETRY_CLOCK"] = "summary";
        await using var child = await FramingChild.StartAsync(info);
        const string hold = "hold-media.fixture", entered = "entered-media.fixture";
        var media = child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>().Where(f => f.Channel == NknBridgeChannel.Media);
        var summaries = WithTextField(child.Output, "event", "bridge_media_send_summary");
        Task Send(string dst, byte value, NknBridgeChannel channel = NknBridgeChannel.Media) =>
            child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame(dst, [value], channel));
        async Task Policy(string id, bool flush)
        {
            var cmd = new { cmd = "setScreenSharePolicy", id, mode = "catch_up_only", generation = 0, flushQueued = flush };
            await child.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(cmd) + "\n"));
            await child.WaitAsync(() => WithTextField(WithTextField(child.Output, "event", "ok"), "id", id).Any());
        }
        async Task Check(int ms, int window, int avgMedian, int p95Max, int durationAvgMedian, int durationP95Max, int sent, int drops)
        {
            await child.AdvanceSummaryClockAsync(ms); // Tick over control, not the held media lane.
            await child.WaitAsync(() => summaries.Count() >= window);
            var records = summaries.ToArray();
            Assert.Equal(window, records.Length);
            var w = records[^1];
            AssertMediaSendStartDelay(w, window == 1 ? 0 : -1); // Only the first window dispatches head and follower.
            Assert.Equal((avgMedian, avgMedian, p95Max, p95Max),
                (w.GetProperty("queue_enqueue_to_queue_dequeue_avg_ms").GetInt32(), w.GetProperty("queue_enqueue_to_queue_dequeue_median_ms").GetInt32(),
                 w.GetProperty("queue_enqueue_to_queue_dequeue_p95_ms").GetInt32(), w.GetProperty("queue_enqueue_to_queue_dequeue_max_ms").GetInt32()));
            AssertMediaSendDuration(w, durationAvgMedian, durationP95Max);
            Assert.Equal((2000, sent, 0, drops), (w.GetProperty("sample_window_ms").GetInt32(), w.GetProperty("frames_sent").GetInt32(),
                w.GetProperty("send_failures").GetInt32(), w.GetProperty("queue_drops").GetInt32()));
        }

        await Send(hold, 7);
        await child.WaitAsync(() => media.Any(f => f.PrimaryText == entered));
        await Send(hold, 11);
        await child.WriteAsync(Ping("follower-queued"));
        await child.WaitAsync(() => child.HasPong("follower-queued"));
        await child.AdvanceSummaryClockAsync(100);
        Assert.Equal(entered, Assert.Single(media).PrimaryText);
        await Send("release-media.fixture", 1, NknBridgeChannel.Control);
        await child.WaitAsync(() => media.Any(f => f.PrimaryText == entered && f.Payload.SequenceEqual(new byte[] { 11 })));
        if (holdAcrossTick)
            await Check(1900, 1, 50, 100, 100, 100, 1, 0); // Follower still in the SDK.
        else
            await child.AdvanceSummaryClockAsync(250);

        await Policy("limit", false);
        for (byte i = 0; i < 5; i++) await Send("loopback.fixture", i);
        await Policy("clear", true); // One overflow eviction, four flushed, no dispatch.
        await Send("release-media.fixture", 1, NknBridgeChannel.Control);
        await child.WaitAsync(() => media.Any(f => f.PrimaryText == hold && f.Payload.SequenceEqual(new byte[] { 11 })));
        if (!holdAcrossTick)
            await Check(1650, 1, 50, 100, 175, 250, 2, 5);
        await Check(2000, 2, -1, -1, holdAcrossTick ? 1900 : -1, holdAcrossTick ? 1900 : -1, holdAcrossTick ? 1 : 0, holdAcrossTick ? 5 : 0);
        await child.ShutdownAsync();
        Assert.Equal(new[] { entered, hold, entered, hold }, media.Select(f => f.PrimaryText));
        Assert.Equal(new byte[] { 7, 7, 11, 11 }, media.Select(f => Assert.Single(f.Payload)));
        Assert.Empty(child.Errors);
    }

    [Fact]
    public async Task NodeControlTimeout_AdvancesFifoOnceAndIgnoresLateSettlement()
    {
        var info = NodeReference(receiveFixture: true);
        info.Environment["NLINK_FIXTURE_RETRY_CLOCK"] = "summary";
        info.Environment["NLINK_NKN_CONTROL_SEND_TIMEOUT_MS"] = "1000";
        await using var child = await FramingChild.StartAsync(info);
        var frames = child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>();
        var control = frames.Where(f => f.Channel == NknBridgeChannel.Control);
        var summaries = WithTextField(child.Output, "event", "bridge_control_send_summary");
        Task Send(string dst, byte[] data, NknBridgeChannel lane) =>
            child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame(dst, data, lane));

        byte[] first = [0, 13, 255], follower = [10, 128];
        await Send("hold-control.fixture", first, NknBridgeChannel.Control);
        await child.WaitAsync(() => control.Any(f => f.PrimaryText == "entered-control.fixture"));
        await Send("loopback.fixture", follower, NknBridgeChannel.Control);
        await child.WriteAsync(Ping("queued"));
        await child.WaitAsync(() => child.HasPong("queued"));
        await child.TickControlClockAsync(999);
        Assert.Equal("entered-control.fixture", Assert.Single(control).PrimaryText);
        Assert.Empty(child.Errors);
        await child.TickControlClockAsync(1);
        await child.WaitAsync(() => control.Any(f => f.PrimaryText == "loopback.fixture") && !child.Errors.IsEmpty);
        Assert.Equal(new[] { "entered-control.fixture", "loopback.fixture" }, control.Select(f => f.PrimaryText));
        Assert.Contains("Control queue send failed: send_timeout_after_1000ms", Assert.Single(child.Errors));

        await child.TickControlClockAsync(1000);
        await child.WaitAsync(() => summaries.Any());
        await Send("release-control.fixture", [1], NknBridgeChannel.Media);
        await child.WaitAsync(() => control.Any(f => f.PrimaryText == "hold-control.fixture"));
        await child.TickControlClockAsync(2000);
        await child.WaitAsync(() => summaries.Count() >= 2);
        await child.ShutdownAsync();
        Assert.Equal(new[] { "entered-control.fixture", "loopback.fixture", "hold-control.fixture" }, control.Select(f => f.PrimaryText));
        Assert.Equal(first, control.ElementAt(0).Payload);
        Assert.Equal(follower, control.ElementAt(1).Payload);
        Assert.Equal(first, control.ElementAt(2).Payload);
        Assert.Equal(new[] { (1, follower.Length, 1, 2000), (0, 0, 0, 2000) }, summaries.Select(s =>
            (s.GetProperty("frames_sent").GetInt32(), s.GetProperty("payload_bytes_sent").GetInt32(),
             s.GetProperty("send_failures").GetInt32(), s.GetProperty("sample_window_ms").GetInt32())));
        AssertControlSendDuration(summaries.First(), 500, 1000); // One timeout and one immediate follower.
        AssertControlSendDuration(summaries.Last(), -1, -1); // Late SDK settlement is not a second bridge outcome.
        Assert.Single(child.Errors);
        Assert.Equal(1, child.CountEvent("ready"));
    }

    [Fact]
    public async Task NodeControlSummary_SeparatesWaitingBytesFromInFlightSend()
    {
        var info = NodeReference(receiveFixture: true);
        info.Environment["NLINK_FIXTURE_RETRY_CLOCK"] = "summary";
        info.Environment["NLINK_NKN_CONTROL_SEND_TIMEOUT_MS"] = "5000";
        info.Environment["NLINK_FIXTURE_TRACE_CONTROL_SENDS"] = "1";
        await using var child = await FramingChild.StartAsync(info);
        var frames = child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>();
        var control = frames.Where(f => f.Channel == NknBridgeChannel.Control);
        var summaries = WithTextField(child.Output, "event", "bridge_control_send_summary");
        Task Send(string dst, byte[] data, NknBridgeChannel lane = NknBridgeChannel.Control) =>
            child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame(dst, data, lane));
        async Task CheckTick(int window, int depth, int queuedBytes, int inFlight, int sent)
        {
            await child.TickControlClockAsync(2000);
            await child.WaitAsync(() => summaries.Count() >= window);
            var records = summaries.ToArray();
            Assert.Equal(window, records.Length);
            var r = records[^1];
            Assert.Equal((depth, queuedBytes, inFlight, sent, 0, 0, 2000),
                (r.GetProperty("queue_depth").GetInt32(), r.GetProperty("queued_bytes").GetInt32(),
                 r.GetProperty("in_flight").GetInt32(), r.GetProperty("frames_sent").GetInt32(),
                 r.GetProperty("send_failures").GetInt32(), r.GetProperty("queue_clears").GetInt32(),
                 r.GetProperty("sample_window_ms").GetInt32()));
        }

        byte[] head = [1, 2, 3, 4], first = [5, 6], second = [7, 8, 9];
        await Send("hold-control.fixture", head);
        await child.WaitAsync(() => control.Any(f => f.PrimaryText == "entered-control.fixture"));
        await CheckTick(1, 0, 0, 1, 0);
        await Send("loopback.fixture", first);
        await Send("topic-loopback.fixture", second);
        await child.WriteAsync(Ping("queued"));
        await child.WaitAsync(() => child.HasPong("queued"));
        await CheckTick(2, 2, 5, 1, 0);
        Assert.Equal("entered-control.fixture", Assert.Single(control).PrimaryText);
        await Send("release-control.fixture", [1], NknBridgeChannel.Media);
        await child.WaitAsync(() => control.Any(f => f.PrimaryText == "topic-loopback.fixture"));
        await CheckTick(3, 0, 0, 0, 3);
        await Send("read-control-entries.fixture", [1], NknBridgeChannel.Media);
        await child.WaitAsync(() => frames.Any(f => f.PrimaryText == "read-control-entries.fixture"));
        await child.ShutdownAsync();
        string[] destinations = ["hold-control.fixture", "loopback.fixture", "topic-loopback.fixture"];
        var trace = Assert.Single(frames, f => f.PrimaryText == "read-control-entries.fixture");
        Assert.Equal(destinations, JsonSerializer.Deserialize<string[]>(trace.Payload));
        Assert.Equal(destinations, control.Skip(1).Select(f => f.PrimaryText));
        Assert.Equal(head, control.ElementAt(1).Payload);
        Assert.Equal(first, control.ElementAt(2).Payload);
        Assert.Equal(second, control.ElementAt(3).Payload);
        Assert.Empty(child.Errors);
    }

    [Fact]
    public async Task NodeControlSummary_OldestAgeFollowsOriginalEnqueueAtHandoff()
    {
        var info = NodeReference(receiveFixture: true);
        info.Environment["NLINK_FIXTURE_RETRY_CLOCK"] = "summary";
        info.Environment["NLINK_NKN_CONTROL_SEND_TIMEOUT_MS"] = "5000";
        info.Environment["NLINK_FIXTURE_TRACE_CONTROL_SENDS"] = "1";
        await using var child = await FramingChild.StartAsync(info);
        var frames = child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>();
        var control = frames.Where(f => f.Channel == NknBridgeChannel.Control);
        var summaries = WithTextField(child.Output, "event", "bridge_control_send_summary");
        Task Send(string destination, byte[] data, NknBridgeChannel lane = NknBridgeChannel.Control) =>
            child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame(destination, data, lane));
        async Task CheckWindow(ushort delta, int number, int age, int depth, int sent)
        {
            await child.TickControlClockAsync(delta);
            await child.WaitAsync(() => summaries.Count() >= number);
            var records = summaries.ToArray();
            Assert.Equal(number, records.Length);
            var r = records[^1];
            AssertFrameToEnqueue(r, number <= 2 ? 0 : -1); // Head, then followers enqueue; neither later handoff is a new frame.
            Assert.Equal((age, depth, sent, 0, 2000),
                (r.GetProperty("oldest_queued_age_ms").GetInt32(), r.GetProperty("queue_depth").GetInt32(),
                 r.GetProperty("frames_sent").GetInt32(), r.GetProperty("send_failures").GetInt32(),
                 r.GetProperty("sample_window_ms").GetInt32()));
        }

        const string hold = "hold-control.fixture", entered = "entered-control.fixture", loopback = "loopback.fixture";
        byte[] head = [1], first = [2, 3], second = [4, 5, 6];
        await Send(hold, head);
        await child.WaitAsync(() => control.Any(f => f.PrimaryText == entered && f.Payload.SequenceEqual(head)));
        await CheckWindow(2000, 1, 0, 0, 0);
        await child.TickControlClockAsync(500);
        await Send(hold, first); // Enqueued at 2.5 s, becomes the held send at 4 s.
        await child.WriteAsync(Ping("first-queued"));
        await child.WaitAsync(() => child.HasPong("first-queued"));
        await child.TickControlClockAsync(1000);
        await Send(loopback, second); // Enqueued at 3.5 s, not at the 4 s handoff.
        await child.WriteAsync(Ping("second-queued"));
        await child.WaitAsync(() => child.HasPong("second-queued"));
        await CheckWindow(500, 2, 1500, 2, 0);
        await Send("release-control.fixture", [1], NknBridgeChannel.Media);
        await child.WaitAsync(() => control.Any(f => f.PrimaryText == entered && f.Payload.SequenceEqual(first)));
        await CheckWindow(2000, 3, 2500, 1, 1);
        await Send("release-control.fixture", [1], NknBridgeChannel.Media);
        await child.WaitAsync(() => control.Any(f => f.PrimaryText == loopback));
        await CheckWindow(2000, 4, 0, 0, 2);
        await Send("read-control-entries.fixture", [1], NknBridgeChannel.Media);
        await child.WaitAsync(() => frames.Any(f => f.PrimaryText == "read-control-entries.fixture"));
        await child.ShutdownAsync();
        var trace = Assert.Single(frames, f => f.PrimaryText == "read-control-entries.fixture");
        Assert.Equal(new[] { hold, hold, loopback }, JsonSerializer.Deserialize<string[]>(trace.Payload));
        Assert.Equal(new[] { entered, hold, entered, hold, loopback }, control.Select(f => f.PrimaryText));
        Assert.Equal(head, control.ElementAt(1).Payload);
        Assert.Equal(first, control.ElementAt(3).Payload);
        Assert.Equal(second, control.ElementAt(4).Payload);
        Assert.Empty(child.Errors);
    }

    private static void AssertControlSendDuration(JsonElement w, int avgMedian, int p95Max)
    {
        Assert.Equal((avgMedian, avgMedian, p95Max, p95Max, p95Max, p95Max),
            (w.GetProperty("control_send_started_to_control_send_resolved_avg_ms").GetInt32(),
             w.GetProperty("control_send_started_to_control_send_resolved_median_ms").GetInt32(),
             w.GetProperty("control_send_started_to_control_send_resolved_p95_ms").GetInt32(),
             w.GetProperty("control_send_started_to_control_send_resolved_max_ms").GetInt32(),
             w.GetProperty("send_p95_ms").GetInt32(), w.GetProperty("send_max_ms").GetInt32()));
    }

    private static void AssertControlSendStartDelay(JsonElement w, int expected)
    {
        foreach (var stat in new[] { "avg", "median", "p95", "max" })
            Assert.Equal(expected, w.GetProperty($"queue_dequeue_to_control_send_started_{stat}_ms").GetInt32());
    }

    private static void AssertFrameToEnqueue(JsonElement w, int expected)
    {
        foreach (var stat in new[] { "avg", "median", "p95", "max" })
            Assert.Equal(expected, w.GetProperty($"binary_send_frame_observed_to_queue_enqueue_{stat}_ms").GetInt32());
    }

    [Theory]
    [InlineData(null, 5000)]
    [InlineData("1000", 1000)]
    public async Task NodeControlSummary_ImmediateSendHasZeroStartDelay(string? timeoutOverride, int expectedTimeoutMs)
    {
        var info = NodeReference(receiveFixture: true);
        if (timeoutOverride is null)
            info.Environment.Remove("NLINK_NKN_CONTROL_SEND_TIMEOUT_MS");
        else
            info.Environment["NLINK_NKN_CONTROL_SEND_TIMEOUT_MS"] = timeoutOverride;
        info.Environment["NLINK_FIXTURE_RETRY_CLOCK"] = "summary";
        info.Environment["NLINK_FIXTURE_TRACE_CONTROL_SENDS"] = "1";
        await using var child = await FramingChild.StartAsync(info);
        var frames = child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>();
        var control = frames.Where(f => f.Channel == NknBridgeChannel.Control);
        var summaries = WithTextField(child.Output, "event", "bridge_control_send_summary");
        byte[] payload = [7, 11, 13, 17, 19];
        await child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame("loopback.fixture", payload, NknBridgeChannel.Control));
        await child.WaitAsync(() => control.Any(f => f.PrimaryText == "loopback.fixture"));
        foreach (var (window, timing, sent) in new[] { (1, 0, 1), (2, -1, 0) })
        {
            await child.TickControlClockAsync(2000);
            await child.WaitAsync(() => summaries.Count() >= window);
            var w = Assert.Single(summaries.Skip(window - 1));
            AssertFrameToEnqueue(w, timing);
            AssertControlSendStartDelay(w, timing);
            AssertControlSendDuration(w, timing, timing);
            Assert.Equal(sent == 1 ? 3 : 0, w.GetProperty("payload_bytes_per_second").GetInt32());
            Assert.Equal(expectedTimeoutMs, w.GetProperty("send_timeout_ms").GetInt32());
            Assert.DoesNotContain(w.EnumerateObject(), p => p.Name.StartsWith("transient_not_ready_", StringComparison.Ordinal));
            foreach (var stat in new[] { "avg", "median", "p95", "max" })
                Assert.Equal(timing, w.GetProperty($"queue_enqueue_to_queue_dequeue_{stat}_ms").GetInt32());
            Assert.Equal((sent, sent * payload.Length, 0),
                (w.GetProperty("frames_sent").GetInt32(), w.GetProperty("payload_bytes_sent").GetInt32(), w.GetProperty("send_failures").GetInt32()));
        }
        await child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame("read-control-entries.fixture", [1], NknBridgeChannel.Media));
        await child.WaitAsync(() => frames.Any(f => f.PrimaryText == "read-control-entries.fixture"));
        await child.ShutdownAsync();
        var trace = Assert.Single(frames, f => f.PrimaryText == "read-control-entries.fixture");
        Assert.Equal(new[] { "loopback.fixture" }, JsonSerializer.Deserialize<string[]>(trace.Payload));
        Assert.Equal(payload, Assert.Single(control).Payload);
        Assert.Empty(child.Errors);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NodeControlSummary_QueueWaitIsSampledAtDequeue(bool holdAcrossTick)
    {
        var info = NodeReference(receiveFixture: true);
        info.Environment["NLINK_FIXTURE_RETRY_CLOCK"] = "summary";
        info.Environment["NLINK_NKN_CONTROL_SEND_TIMEOUT_MS"] = "5000";
        info.Environment["NLINK_FIXTURE_TRACE_CONTROL_SENDS"] = "1";
        await using var child = await FramingChild.StartAsync(info);
        var frames = child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>();
        var control = frames.Where(f => f.Channel == NknBridgeChannel.Control);
        var summaries = WithTextField(child.Output, "event", "bridge_control_send_summary");
        const string hold = "hold-control.fixture", entered = "entered-control.fixture";
        byte[] head = [1], follower = [2, 3];
        Task Send(string destination, byte[] data, NknBridgeChannel lane = NknBridgeChannel.Control) =>
            child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame(destination, data, lane));
        static void Check(JsonElement w, int avgMedian, int p95Max, int sendAvgMedian, int sendP95Max, int inFlight, int sent, int sentBytes)
        {
            Assert.Equal((avgMedian, avgMedian, p95Max, p95Max),
                (w.GetProperty("queue_enqueue_to_queue_dequeue_avg_ms").GetInt32(), w.GetProperty("queue_enqueue_to_queue_dequeue_median_ms").GetInt32(),
                 w.GetProperty("queue_enqueue_to_queue_dequeue_p95_ms").GetInt32(), w.GetProperty("queue_enqueue_to_queue_dequeue_max_ms").GetInt32()));
            AssertControlSendDuration(w, sendAvgMedian, sendP95Max);
            Assert.Equal((2000, 0, inFlight, sent, sentBytes, 0),
                (w.GetProperty("sample_window_ms").GetInt32(), w.GetProperty("queue_depth").GetInt32(), w.GetProperty("in_flight").GetInt32(),
                 w.GetProperty("frames_sent").GetInt32(), w.GetProperty("payload_bytes_sent").GetInt32(), w.GetProperty("send_failures").GetInt32()));
        }

        await Send(hold, head);
        await child.WaitAsync(() => control.Any(f => f.PrimaryText == entered && f.Payload.SequenceEqual(head)));
        await Send(hold, follower);
        await child.WriteAsync(Ping("follower-queued"));
        await child.WaitAsync(() => child.HasPong("follower-queued"));
        await child.TickControlClockAsync(100);
        Assert.Equal(entered, Assert.Single(control).PrimaryText);
        await Send("release-control.fixture", [1], NknBridgeChannel.Media);
        await child.WaitAsync(() => control.Any(f => f.PrimaryText == entered && f.Payload.SequenceEqual(follower)));
        if (holdAcrossTick)
        {
            await child.TickControlClockAsync(1900);
            await child.WaitAsync(() => summaries.Any());
            Check(Assert.Single(summaries), 50, 100, 100, 100, 1, 1, head.Length);
        }
        else
            await child.TickControlClockAsync(250);
        await Send("release-control.fixture", [1], NknBridgeChannel.Media);
        await child.WaitAsync(() => control.Any(f => f.PrimaryText == hold && f.Payload.SequenceEqual(follower)));
        if (!holdAcrossTick)
        {
            await child.TickControlClockAsync(1650); // Both SDK waits settled before the first 2 s tick.
            await child.WaitAsync(() => summaries.Any());
            Check(Assert.Single(summaries), 50, 100, 175, 250, 0, 2, head.Length + follower.Length);
        }
        await child.TickControlClockAsync(2000);
        await child.WaitAsync(() => summaries.Count() >= 2);
        var next = Assert.Single(summaries.Skip(1));
        AssertControlSendStartDelay(summaries.First(), 0); // Both sends entered the SDK in the first window.
        AssertControlSendStartDelay(next, -1);
        if (holdAcrossTick)
            Check(next, -1, -1, 1900, 1900, 0, 1, follower.Length);
        else
            Check(next, -1, -1, -1, -1, 0, 0, 0);
        await Send("read-control-entries.fixture", [1], NknBridgeChannel.Media);
        await child.WaitAsync(() => frames.Any(f => f.PrimaryText == "read-control-entries.fixture"));
        await child.ShutdownAsync();
        var trace = Assert.Single(frames, f => f.PrimaryText == "read-control-entries.fixture");
        Assert.Equal(new[] { hold, hold }, JsonSerializer.Deserialize<string[]>(trace.Payload));
        Assert.Equal(new[] { entered, hold, entered, hold }, control.Select(f => f.PrimaryText));
        Assert.Equal(head, control.ElementAt(1).Payload);
        Assert.Equal(follower, control.ElementAt(3).Payload);
        Assert.Empty(child.Errors);
    }

    [Fact]
    public async Task NodeControlReconnect_CountsOnlyWaitingFramesOnNextSummary()
    {
        var info = NodeReference(receiveFixture: true);
        info.Environment["NLINK_FIXTURE_RETRY_CLOCK"] = "summary";
        info.Environment["NLINK_NKN_CONTROL_SEND_TIMEOUT_MS"] = "1000";
        info.Environment["NLINK_FIXTURE_TRACE_CONTROL_SENDS"] = "1";
        await using var child = await FramingChild.StartAsync(info);
        var frames = child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>();
        var summaries = WithTextField(child.Output, "event", "bridge_control_send_summary");
        Task Send(string dst, byte[] data) => child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame(dst, data, NknBridgeChannel.Control));
        await Send("hold-control.fixture", [1]);
        await child.WaitAsync(() => frames.Any(f => f.PrimaryText == "entered-control.fixture"));
        await Send("loopback.fixture", [2]);
        await Send("loopback.fixture", [3]);
        await child.WriteAsync(Ping("queued"));
        await child.WaitAsync(() => child.HasPong("queued"));
        await child.TickControlClockAsync(999);
        await child.WriteAsync(Encoding.UTF8.GetBytes("{\"cmd\":\"connect\",\"id\":\"replacement\",\"identifier\":\"replacement-fixture\"}\n"));
        var acks = WithTextField(WithTextField(WithTextField(child.Output, "event", "ok"), "cmd", "connect"), "id", "replacement");
        await child.WaitAsync(() => acks.Any() && child.CountEvent("ready") == 2);
        Assert.Empty(summaries);
        await child.TickControlClockAsync(1000);
        Assert.Empty(summaries); // 1,999 ms from process start, not from reconnect.
        await child.TickControlClockAsync(1);
        await child.WaitAsync(() => summaries.Any());
        Assert.Equal(2, Assert.Single(summaries).GetProperty("queue_clears").GetInt32());
        await child.TickControlClockAsync(2000);
        await child.WaitAsync(() => summaries.Count() >= 2);
        await child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame("read-control-entries.fixture", [1], NknBridgeChannel.Media));
        await child.WaitAsync(() => frames.Any(f => f.PrimaryText == "read-control-entries.fixture"));
        await child.ShutdownAsync();
        Assert.Single(acks);
        var trace = Assert.Single(frames, f => f.PrimaryText == "read-control-entries.fixture");
        Assert.Equal(new[] { "hold-control.fixture" }, JsonSerializer.Deserialize<string[]>(trace.Payload));
        Assert.Equal(new[] { 2, 0 }, summaries.Select(s => s.GetProperty("queue_clears").GetInt32()));
        Assert.DoesNotContain(child.Errors, line => line.Contains("send_timeout_after_", StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(TranscriptChildren))]
    public async Task ReferenceTranscript_ReportsHandshakeErrorsAndDeliversSdkBytesBetweenCommands(string implementation)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true));
        await child.WriteAsync(Encoding.UTF8.GetBytes(
            "{\"cmd\":\"hello\",\"id\":\"bad-version\",\"protocol\":1}\n" +
            "{\"cmd\":\"subscribe\",\"id\":\"subscription\",\"topic\":\"fixture-topic\"}\n")
            .Concat(Ping("after-receive")).ToArray());
        await child.WaitAsync(() => child.HasPong("after-receive"));
        await child.ShutdownAsync();

        var replies = new List<string>();
        foreach (var (json, frame) in child.Transcript)
        {
            if (frame is not null)
            {
                Assert.Equal(BridgeBinaryFrameKind.Message, frame.Kind);
                Assert.Equal(NknBridgeChannel.Control, frame.Channel);
                Assert.Equal(BridgeBinaryProtocol.IsTopicFlag, frame.Flags);
                Assert.Equal("sender.fixture", frame.PrimaryText);
                Assert.Equal("fixture-topic", frame.SecondaryText);
                Assert.Equal(new byte[] { 0, 10, 13, 128, 255 }, frame.Payload);
                replies.Add("binary-message");
                continue;
            }

            var record = json!.Value;
            string? Field(string key) => record.TryGetProperty(key, out var value) ? value.GetString() : null;
            var kind = Field("event") ?? Field("type");
            switch (kind)
            {
                case "hello_ok":
                case "ready":
                    Assert.Equal(2, record.GetProperty("protocol").GetInt32());
                    Assert.Equal(new[] { "control", "media", "bulk" },
                        record.GetProperty("channels").EnumerateArray().Select(c => c.GetString()));
                    if (kind == "ready")
                    {
                        Assert.Equal("framing-regression.fixture", Field("address"));
                        Assert.Equal(Field("address"), Field("controlAddress"));
                        Assert.Equal("framing-regression-media.fixture", Field("mediaAddress"));
                        Assert.Equal("framing-regression-bulk.fixture", Field("bulkAddress"));
                    }
                    replies.Add($"{kind}:{Field("id") ?? Field("connectId")}");
                    break;
                case "pong":
                    Assert.True(record.GetProperty("ts").GetInt64() > 0);
                    replies.Add($"pong:{Field("id")}");
                    break;
                case "ok":
                case "error":
                    replies.Add($"{kind}:{Field("cmd")}:{Field("id")}:{Field("reason")}");
                    break;
                case "disconnected":
                    replies.Add($"disconnected:{Field("reason")}");
                    break;
            }
        }

        Assert.Equal(new[]
        {
            "hello_ok:hello", "pong:baseline", "ok:connect:connect:", "ready:attempt-1",
            "error:hello:bad-version:Unsupported protocol: 1", "binary-message",
            "ok:subscribe:subscription:", "pong:after-receive", "disconnected:shutdown",
        }, replies);
    }

    [Theory]
    [MemberData(nameof(TranscriptChildren))]
    public async Task Dispatch_ExactPingCannotBecomePublish(string implementation)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true));
        await child.WriteAsync(Encoding.UTF8.GetBytes(
            """{"cmd":"ping","CMD":"publish","id":"request","ID":"wrong","topic":"alpha","payloadBase64":"AQ=="}""" + "\n")
            .Concat(Ping("after-selection")).ToArray());
        await child.WaitAsync(() => child.HasPong("after-selection"));
        await child.ShutdownAsync();
        Assert.DoesNotContain(child.Transcript, entry => entry.Frame is not null);
        Assert.Equal(new[] { "baseline", "request", "after-selection" }, child.PongIds());
        Assert.Single(WithTextField(child.Output, "id", "request"));
        Assert.Empty(WithTextField(child.Output, "id", "wrong"));
    }

    [Theory]
    [MemberData(nameof(TranscriptChildren))]
    public async Task Dispatch_SelectsExactKeysInNodeOrderAndPreservesReplyLabel(string implementation)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true));
        var offset = child.Transcript.Count;
        var commands = """
            {"type":"publish","command":"publish","cmd":"ping","id":"first"}
            {"type":"publish","command":"\uFEFFping ","cmd":"","id":"second"}
            {"cmd":false,"command":0,"type":"ping","id":"third"}
            {"CMD":{},"type":"ping","id":"ignored-alias"}
            {"cmd":" ","command":"publish","id":"blank"}
            {"CMD":"publish","id":"absent","topic":"not-offered","payloadBase64":"AQ=="}
            {"cmd":["ping"],"command":"publish","id":"array"}
            {"cmd":{},"command":"ping","id":"unsupported"}
            {"cmd":"","command":" publish ","type":"ping","id":"command-label","topic":"first-topic","payloadBase64":"AQ=="}
            {"type":"publish","id":"type-label","topic":"second-topic","payloadBase64":"Ag=="}
            {"type":"publish","id":"type-error","topic":"","payloadBase64":"AQ=="}
            """;
        await child.WriteAsync(Encoding.UTF8.GetBytes(commands + "\n").Concat(Ping("after-selectors")).ToArray());
        await child.WaitAsync(() => child.HasPong("after-selectors"));
        await child.ShutdownAsync();
        var transcript = child.Transcript.Skip(offset).ToArray();
        var replies = transcript.Where(e => e.Json.HasValue).Select(e => e.Json!.Value)
            .Where(r => r.TryGetProperty("id", out _)).Select(r => (
                Id: r.GetProperty("id").GetString(),
                Event: (r.TryGetProperty("type", out var type) ? type : r.GetProperty("event")).GetString(),
                Label: r.TryGetProperty("cmd", out var cmd) ? cmd.GetRawText() : null,
                Reason: r.TryGetProperty("reason", out var reason) ? reason.GetString() : null));
        Assert.Equal(new (string?, string?, string?, string?)[] {
            ("first", "pong", null, null), ("second", "pong", null, null), ("third", "pong", null, null),
            ("ignored-alias", "pong", null, null), ("blank", "error", "\" \"", "Missing cmd."),
            ("absent", "error", "null", "Missing cmd."), ("array", "pong", null, null),
            ("unsupported", "error", "{}", "Unsupported cmd: [object Object]"),
            ("command-label", "ok", "\" publish \"", null), ("type-label", "ok", "null", null),
            ("type-error", "error", "null", "topic is required."), ("after-selectors", "pong", null, null) }, replies);
        var frames = transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>().ToArray();
        Assert.Equal(new[] { "publish-enter.fixture", "publish-return.fixture", "publish-enter.fixture", "publish-return.fixture" },
            frames.Select(f => f.PrimaryText));
        using var first = JsonDocument.Parse(frames[0].Payload);
        using var second = JsonDocument.Parse(frames[2].Payload);
        Assert.Equal("first-topic", first.RootElement[0].GetString());
        Assert.Equal("second-topic", second.RootElement[0].GetString());
        Assert.Equal(new byte[] { 1 }, frames[1].Payload);
        Assert.Equal(new byte[] { 2 }, frames[3].Payload);
    }

    [Theory]
    [MemberData(nameof(TranscriptChildren))]
    public async Task Dispatch_NumericReplyLabelsUseParsedNumbers(string implementation)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true));
        var commands = """
            {"cmd":1e400,"id":"overflow"}
            {"cmd":"","command":9007199254740993,"id":"rounded"}
            {"cmd":[ -0, -1e400, 9007199254740993 ],"id":"array"}
            {"cmd":{"n":9007199254740993,"p":1e400,"s":"1e400"},"id":"object"}
            """;
        await child.WriteAsync(Encoding.UTF8.GetBytes(commands + "\n").Concat(Ping("after-numbers")).ToArray());
        await child.WaitAsync(() => child.HasPong("after-numbers"));
        await child.ShutdownAsync();
        var errors = WithTextField(child.Output, "event", "error").ToArray();
        Assert.Equal(4, errors.Length);
        JsonElement Label(string id, string selector)
        {
            var reply = Assert.Single(WithTextField(errors, "id", id));
            Assert.Equal("Unsupported cmd: " + selector, reply.GetProperty("reason").GetString());
            return reply.GetProperty("cmd");
        }
        Assert.Equal(JsonValueKind.Null, Label("overflow", "Infinity").ValueKind);
        Assert.Equal("9007199254740992", Label("rounded", "9007199254740992").GetRawText());
        Assert.Equal(new[] { "0", "null", "9007199254740992" },
            Label("array", "0,-Infinity,9007199254740992").EnumerateArray().Select(v => v.GetRawText()));
        var obj = Label("object", "[object Object]");
        Assert.Equal("9007199254740992", obj.GetProperty("n").GetRawText());
        Assert.Equal(JsonValueKind.Null, obj.GetProperty("p").ValueKind);
        Assert.Equal("1e400", obj.GetProperty("s").GetString());
    }

    [Theory]
    [MemberData(nameof(TranscriptChildren))]
    public async Task Dispatch_DuplicateReplyLabelMembersKeepOnlyTheLastValue(string implementation)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true));
        var commands = """
            {"cmd":{"n":1e400,"n":2},"id":"duplicate"}
            {"command":[{"key":"old","keep":true,"\u006bey":{"v":false,"v":"new"}},{"key":"independent"}],"id":"nested"}
            {"cmd":{"later":0,"10":"old","2":"two","10":"ten","01":"leading","4294967295":"max"},"id":"indexes"}
            {"cmd":{"\ud841":0,"\ud842":2,"�":3,"\uD841":4,"x\ud841":5,"\u0078\uD841":6,"🦊":7,"\ud83e\udd8a":8},"id":"unicode"}
            """;
        await child.WriteAsync(Encoding.UTF8.GetBytes(commands + "\n").Concat(Ping("after-duplicates")).ToArray());
        await child.WaitAsync(() => child.HasPong("after-duplicates"));
        await child.ShutdownAsync();

        var errors = WithTextField(child.Output, "event", "error").ToArray();
        Assert.Equal(4, errors.Length);
        JsonElement Label(string id) => Assert.Single(WithTextField(errors, "id", id)).GetProperty("cmd");
        var n = Assert.Single(Label("duplicate").EnumerateObject());
        Assert.Equal("n", n.Name);
        Assert.Equal(2, n.Value.GetInt32());
        var nested = Label("nested");
        Assert.Equal(2, nested.GetArrayLength());
        Assert.Equal(new[] { "key", "keep" }, nested[0].EnumerateObject().Select(p => p.Name));
        var v = Assert.Single(nested[0].GetProperty("key").EnumerateObject());
        Assert.Equal("v", v.Name);
        Assert.Equal("new", v.Value.GetString());
        Assert.True(nested[0].GetProperty("keep").GetBoolean());
        Assert.Equal("independent", nested[1].GetProperty("key").GetString());
        var indexed = Label("indexes");
        Assert.Equal(new[] { "2", "10", "later", "01", "4294967295" }, indexed.EnumerateObject().Select(p => p.Name));
        Assert.Equal("ten", indexed.GetProperty("10").GetString());
        Assert.Equal(new[] { 4, 2, 3, 6, 8 }, Label("unicode").EnumerateObject().Select(p => p.Value.GetInt32()));
    }

    [Theory]
    [MemberData(nameof(TranscriptChildren))]
    public async Task Dispatch_UnconvertibleSelectorNeverPublishes(string implementation)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true));
        const string reason = "Cannot convert object to primitive value";
        await child.WriteAsync(Encoding.UTF8.GetBytes(
            """{"cmd":{"toString":null},"command":"publish","id":"unconvertible","topic":"must-not-send","payloadBase64":"AQ=="}""" + "\n"));
        await child.WaitAsync(() => child.CountEvent("disconnected") > 0 || child.CountEvent("error") > 0);
        await child.WriteAsync(Ping("after-unconvertible"));
        await child.WaitAsync(() => child.HasPong("after-unconvertible"));
        await child.ShutdownAsync();

        Assert.DoesNotContain(child.Transcript, entry => entry.Frame is not null);
        var replies = WithTextField(child.Output, "id", "unconvertible").ToArray();
        var disconnects = WithTextField(child.Output, "event", "disconnected")
            .Select(r => r.GetProperty("reason").GetString()).Where(r => r != "shutdown");
        if (implementation == "node")
        {
            Assert.Empty(replies);
            Assert.Equal("stdin_processing_failed: " + reason, Assert.Single(disconnects));
        }
        else
        {
            var reply = Assert.Single(replies);
            Assert.Equal("error", reply.GetProperty("event").GetString());
            Assert.Equal(reason, reply.GetProperty("reason").GetString());
            Assert.Equal(JsonValueKind.Null, reply.GetProperty("cmd").GetProperty("toString").ValueKind);
            Assert.Empty(disconnects);
        }
    }

    private static byte[] JsonSendCommand(string destination, string payloadBase64, string id, object? channel = null)
    {
        var fields = new Dictionary<string, object> {
            ["cmd"] = "send", ["id"] = id, ["destination"] = destination, ["payloadBase64"] = payloadBase64
        };
        if (channel is not null) fields.Add("channel", channel);
        return Encoding.UTF8.GetBytes(JsonSerializer.Serialize(fields) + "\n");
    }

    [Theory]
    [MemberData(nameof(TranscriptChildren))]
    public async Task BulkRoundRobin_SelectsOneSortedReadySubclientPerFrameAndWraps(string implementation)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true), connect: false);
        await ConfigureBulkRoundRobinAsync(child);

        const string dst = "round-robin-peer.fixture";
        string[] expectedIds = ["", "sub-10", "sub-2", ""];
        byte[][] payloads = [[0, 255], [1, 10], [2, 13], [3, 128]];
        await child.WriteAsync(payloads.SelectMany(p => BridgeBinaryProtocol.BuildSendFrame(dst, p, NknBridgeChannel.Bulk)).ToArray());
        await WaitForRoundRobinSendsAsync(child, payloads.Length);
        AssertBulkQueueDrained(child);
        await child.ShutdownAsync();
        AssertRoundRobinTranscript(child, dst, expectedIds, payloads, 4);
    }

    [Theory]
    [MemberData(nameof(TranscriptChildren))]
    public async Task BulkRoundRobin_EnvironmentRotatesAtSixSlotsAndRestartsOnReconnect(string implementation)
    {
        var info = TranscriptStart(implementation, receiveFixture: true);
        info.Environment["NLINK_NKN_BULK_SEND_MODE"] = "round_robin";
        await using var child = await FramingChild.StartAsync(info, connect: false);
        async Task Connect(string id)
        {
            await child.WriteAsync(Encoding.UTF8.GetBytes(
                $$"""{"cmd":"connect","connectId":"{{id}}","identifier":"round-robin-fixture","bulkSendConcurrency":6}""" + "\n"));
            await child.WaitAsync(() => WithTextField(WithTextField(child.Output, "event", "ready"), "connectId", id).Any());
        }
        const string dst = "loopback.fixture";
        string[] ids = ["", "sub-10", "sub-2", ""];
        byte[][] payloads = [[0, 255], [1, 10], [2, 13], [3, 128]];
        await Connect("first");
        await child.WriteAsync(payloads.SelectMany(p => BridgeBinaryProtocol.BuildSendFrame(dst, p, NknBridgeChannel.Bulk)).ToArray());
        await WaitForRoundRobinSendsAsync(child, 4);
        AssertBulkQueueDrained(child);
        AssertRoundRobinTranscript(child, dst, ids, payloads, 6);

        await Connect("replacement");
        var idleOffset = child.Transcript.Count;
        if (implementation == "node")
        {
            // Node samples process-wide, even while the replacement has sent nothing.
            await child.WaitAsync(() => child.Transcript.Skip(idleOffset).Any(e =>
                e.Json is { } r && r.TryGetProperty("event", out var ev) && ev.ValueEquals("bridge_bulk_send_summary")));
        }
        await child.WriteAsync(Ping("replacement-idle"));
        await child.WaitAsync(() => child.HasPong("replacement-idle"));
        AssertRoundRobinTranscript(child, dst, ids, payloads, 6);
        byte[] firstAfterReconnect = [4, 0, 255];
        await child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame(dst, firstAfterReconnect, NknBridgeChannel.Bulk));
        await WaitForRoundRobinSendsAsync(child, 5);
        AssertBulkQueueDrained(child);
        await child.ShutdownAsync();
        // Without a reset the fifth choice would be sub-10, not the original client.
        AssertRoundRobinTranscript(child, dst, [.. ids, ""], [.. payloads, firstAfterReconnect], 6);
        Assert.Empty(WithTextField(child.Output, "cmd", "setBulkSendPolicy"));
    }

    private static Task WaitForRoundRobinSendsAsync(FramingChild child, int count) =>
        child.WaitAsync(() => WithTextField(child.Output, "event", "bridge_bulk_send_summary")
            .Sum(s => s.GetProperty("frames_sent").GetInt32()) >= count);

    private static void AssertRoundRobinTranscript(FramingChild child, string dst, string[] expectedIds, byte[][] payloads, int slots)
    {
        var summaries = WithTextField(child.Output, "event", "bridge_bulk_send_summary").ToArray();
        int Total(string field) => summaries.Sum(s => s.GetProperty(field).GetInt32());
        var calls = child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>().ToArray();
        Assert.Equal(payloads.Length, calls.Length);
        for (int i = 0; i < calls.Length; i++)
            AssertBulkSdkCall(calls[i], expectedIds[i], dst, payloads[i]);
        Assert.All(summaries.Where(s => s.GetProperty("frames_sent").GetInt32() > 0), s =>
        {
            Assert.Equal("round_robin", s.GetProperty("send_mode").GetString());
            Assert.Equal(slots, s.GetProperty("configured_concurrency").GetInt32());
        });
        foreach (var field in new[] { "frames_enqueued", "frames_sent", "send_mode_round_robin_frames" })
            Assert.Equal(payloads.Length, Total(field));
        foreach (var field in new[] { "payload_bytes_enqueued", "payload_bytes_sent" })
            Assert.Equal(payloads.Sum(p => p.Length), Total(field));
        foreach (var field in new[] { "send_mode_fallback_frames", "send_mode_fanout_frames", "send_failures" })
            Assert.Equal(0, Total(field));
    }

    private static async Task SetBulkModeAsync(FramingChild child, string mode, int concurrency, string id = "policy")
    {
        await child.WriteAsync(Encoding.UTF8.GetBytes(
            $$"""{"cmd":"setBulkSendPolicy","id":"{{id}}","mode":"{{mode}}","concurrency":{{concurrency}}}""" + "\n")
            .Concat(Ping("after-" + id)).ToArray());
        await child.WaitAsync(() => child.HasPong("after-" + id));
        var reply = Assert.Single(WithTextField(child.Output, "id", id));
        Assert.Equal("ok", reply.GetProperty("event").GetString());
        Assert.Equal("setBulkSendPolicy", reply.GetProperty("cmd").GetString());
    }

    [Theory]
    [MemberData(nameof(TranscriptChildren))]
    public async Task BulkSingle_FirstSortedClientEveryFrameAndDirectFanoutOnRejection(string implementation)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true), connect: false);
        await ConnectRoundRobinFixtureAsync(child);
        await SetBulkModeAsync(child, "single", 4);
        await ExerciseSingleBulkSendsAsync(child, 4);
    }

    [Theory]
    [MemberData(nameof(TranscriptChildren))]
    public async Task BulkSingle_EnvironmentSelectsFirstSortedClientWithoutPolicyCommand(string implementation)
    {
        var info = TranscriptStart(implementation, receiveFixture: true);
        info.Environment["NLINK_NKN_BULK_SEND_MODE"] = "single";
        await using var child = await FramingChild.StartAsync(info, connect: false);
        await child.WriteAsync(Encoding.UTF8.GetBytes("""{"cmd":"connect","id":"connect","identifier":"round-robin-fixture","bulkSendConcurrency":2}""" + "\n"));
        await child.WaitAsync(() => child.CountEvent("ready") == 1);
        await ExerciseSingleBulkSendsAsync(child, 2);
        Assert.Empty(WithTextField(child.Output, "cmd", "setBulkSendPolicy"));
    }

    private static async Task ExerciseSingleBulkSendsAsync(FramingChild child, int slots)
    {
        const string healthy = "loopback.fixture", rejectFirst = "rr-reject-original.fixture";
        byte[][] payloads = [[0, 255], [1, 10], [2, 13, 128]];
        await child.WriteAsync(payloads.SelectMany((p, i) =>
            BridgeBinaryProtocol.BuildSendFrame(i == 2 ? rejectFirst : healthy, p, NknBridgeChannel.Bulk)).ToArray());
        var summaries = WithTextField(child.Output, "event", "bridge_bulk_send_summary");
        int Total(string field) => summaries.Sum(s => s.GetProperty(field).GetInt32());
        await child.WaitAsync(() => Total("frames_sent") >= 3 || Total("send_failures") > 0);
        AssertBulkQueueDrained(child);
        var drained = WithTextField(child.Output, "event", "bulk_queue_state").Last();
        Assert.Equal(slots, drained.GetProperty("effectiveConcurrency").GetInt32());
        await child.ShutdownAsync();
        Assert.Collection(child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>(),
            f => AssertBulkSdkCall(f, "", healthy, payloads[0]),
            f => AssertBulkSdkCall(f, "", healthy, payloads[1]),
            f => AssertBulkSdkCall(f, "", rejectFirst, payloads[2]),
            f => AssertBulkSdkCall(f, null, rejectFirst, payloads[2]));
        Assert.All(summaries.Where(s => s.GetProperty("frames_sent").GetInt32() > 0), s =>
        {
            Assert.Equal("single", s.GetProperty("send_mode").GetString());
            Assert.Equal(slots, s.GetProperty("configured_concurrency").GetInt32());
        });
        Assert.Equal(3, Total("frames_enqueued"));
        Assert.Equal(3, Total("frames_sent"));
        Assert.Equal(7, Total("payload_bytes_enqueued"));
        Assert.Equal(7, Total("payload_bytes_sent"));
        Assert.Equal(2, Total("send_mode_single_frames"));
        Assert.Equal(1, Total("send_mode_fallback_frames"));
        Assert.Equal(1, Total("send_mode_fanout_frames"));
        Assert.Equal(0, Total("send_mode_round_robin_frames"));
        Assert.Equal(0, Total("send_failures"));
        Assert.Equal(0, child.CountEvent("bulk_transient_not_ready"));
    }

    [Theory]
    [MemberData(nameof(TranscriptChildren))]
    public async Task BulkSingle_NoSubclientApiUsesOrdinaryBulkSend(string implementation)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true));
        await SetBulkModeAsync(child, "single", 8);
        byte[] payload = [0, 10, 255];
        await child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame("loopback.fixture", payload, NknBridgeChannel.Bulk));
        var summaries = WithTextField(child.Output, "event", "bridge_bulk_send_summary");
        int Total(string field) => summaries.Sum(s => s.GetProperty(field).GetInt32());
        await child.WaitAsync(() => Total("frames_sent") >= 1 || Total("send_failures") > 0);
        AssertBulkQueueDrained(child);
        await child.ShutdownAsync();
        var echo = Assert.Single(child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>());
        Assert.Equal(NknBridgeChannel.Bulk, echo.Channel);
        Assert.Equal("loopback.fixture", echo.PrimaryText);
        Assert.Equal(payload, echo.Payload);
        Assert.Equal(1, Total("frames_enqueued"));
        Assert.Equal(1, Total("frames_sent"));
        Assert.Equal(1, Total("send_mode_fallback_frames"));
        Assert.Equal(1, Total("send_mode_fanout_frames"));
        Assert.Equal(0, Total("send_mode_single_frames"));
        Assert.Equal(0, Total("send_failures"));
    }

    [Theory]
    [MemberData(nameof(TranscriptChildren))]
    public Task BulkRedundant2_RotatesPairsSharesMessageIdAndCountsEachFrameOnce(string implementation) =>
        ExerciseRedundantPairsAsync(implementation, fromEnvironment: false);

    [Theory]
    [MemberData(nameof(TranscriptChildren))]
    public Task BulkRedundant2_EnvironmentRotatesPairsAndResetsBeforeWrap(string implementation) =>
        ExerciseRedundantPairsAsync(implementation, fromEnvironment: true);

    private static async Task ExerciseRedundantPairsAsync(string implementation, bool fromEnvironment)
    {
        var info = TranscriptStart(implementation, receiveFixture: true);
        if (fromEnvironment) info.Environment["NLINK_NKN_BULK_SEND_MODE"] = "redundant2";
        else info.Environment.Remove("NLINK_NKN_BULK_SEND_MODE");
        await using var child = await FramingChild.StartAsync(info, connect: false);
        async Task Connect(string id)
        {
            await child.WriteAsync(Encoding.UTF8.GetBytes(
                $$"""{"cmd":"connect","connectId":"{{id}}","identifier":"round-robin-fixture","bulkSendConcurrency":1}""" + "\n"));
            await child.WaitAsync(() => WithTextField(WithTextField(child.Output, "event", "ready"), "connectId", id).Any());
        }
        if (fromEnvironment) await Connect("first");
        else
        {
            await ConnectRoundRobinFixtureAsync(child);
            await SetBulkModeAsync(child, "redundant2", 1);
        }

        (string Dst, string First, string Second, bool Fanout)[] cases = [
            ("rr-reject-original.fixture", "", "sub-10", false), // First rejects, second succeeds.
            ("loopback.fixture", "sub-10", "sub-2", false), // A stray fanout here would emit an extra echo.
            ("rr-reject-all.fixture", fromEnvironment ? "" : "sub-2", fromEnvironment ? "sub-10" : "", true),
        ];
        var summaries = WithTextField(child.Output, "event", "bridge_bulk_send_summary");
        int Total(string field) => summaries.Sum(s => s.GetProperty(field).GetInt32());
        void AssertCounts(int frames, int fanouts)
        {
            Assert.Equal(frames, Total("frames_enqueued"));
            Assert.Equal(frames, Total("frames_sent"));
            Assert.Equal(frames * 3, Total("payload_bytes_enqueued"));
            Assert.Equal(frames * 3, Total("payload_bytes_sent"));
            Assert.Equal(frames - fanouts, Total("send_mode_redundant2_frames"));
            Assert.Equal(fanouts, Total("send_mode_fallback_frames"));
            Assert.Equal(fanouts, Total("send_mode_fanout_frames"));
            Assert.Equal(0, Total("send_mode_single_frames"));
            Assert.Equal(0, Total("send_mode_round_robin_frames"));
            Assert.Equal(0, Total("send_failures"));
        }
        var seen = new HashSet<string>();
        for (int i = 0; i < cases.Length; i++)
        {
            if (fromEnvironment && i == 2)
            {
                // The retired cursor points at (sub-2, original), not the opening pair.
                await Connect("replacement");
                var idleRecords = child.Output.SkipWhile(r => !r.TryGetProperty("event", out var ev) || !ev.ValueEquals("ready") ||
                    !r.TryGetProperty("connectId", out var id) || !id.ValueEquals("replacement")).Skip(1);
                var idleSummaries = WithTextField(idleRecords, "event", "bridge_bulk_send_summary");
                if (implementation == "node") await child.WaitAsync(() => idleSummaries.Any()); // Node's process-wide clock still ticks.
                await child.WriteAsync(Ping("idle"));
                await child.WaitAsync(() => child.HasPong("idle"));
                if (implementation == "go-fixture")
                {
                    Assert.Empty(idleSummaries); // A Go virtual-clock test also covers two full idle windows.
                    Assert.Empty(WithTextField(idleRecords, "event", "bulk_queue_state"));
                }
                AssertCounts(2, 0);
                Assert.Equal(4, child.Transcript.Count(e => e.Frame is not null));
            }
            var (dst, first, second, fanout) = cases[i];
            byte[] payload = [(byte)i, 0, 255];
            int offset = child.Transcript.Count;
            await child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame(dst, payload, NknBridgeChannel.Bulk));
            await child.WaitAsync(() => Total("frames_sent") >= i + 1 || Total("send_failures") > 0);
            var calls = child.Transcript.Skip(offset).Select(e => e.Frame).OfType<BridgeBinaryFrame>().ToArray();
            Assert.Equal(fanout ? 3 : 2, calls.Length);
            var id = AssertBulkSdkCall(calls[0], first, dst, payload, withMessageId: true);
            Assert.Equal(id, AssertBulkSdkCall(calls[1], second, dst, payload, withMessageId: true));
            Assert.True(seen.Add(Convert.ToHexString(id)), "A new frame reused a previous pair's message ID.");
            if (fanout) AssertBulkSdkCall(calls[2], null, dst, payload);
            AssertCounts(i + 1, fanout ? 1 : 0);
            AssertBulkQueueDrained(child);
            Assert.Equal(1, WithTextField(child.Output, "event", "bulk_queue_state").Last().GetProperty("effectiveConcurrency").GetInt32());
        }
        await child.ShutdownAsync();
        AssertCounts(3, 1);
        Assert.Equal(7, child.Transcript.Count(e => e.Frame is not null)); // Six selected calls, one ordinary fanout.
        Assert.All(summaries.Where(s => s.GetProperty("frames_sent").GetInt32() > 0), s =>
        {
            Assert.Equal("redundant2", s.GetProperty("send_mode").GetString());
            Assert.Equal(1, s.GetProperty("configured_concurrency").GetInt32());
        });
        if (fromEnvironment) Assert.Empty(WithTextField(child.Output, "cmd", "setBulkSendPolicy"));
    }

    public static IEnumerable<object[]> BulkRejectionCases() =>
        from child in TranscriptChildren()
        from variant in new[] { false, true }
        select new object[] { child[0], variant };

    [Theory]
    [MemberData(nameof(BulkRejectionCases))]
    public async Task BulkRoundRobin_SubclientRejectionTriesNextAndFallsBackOnlyAfterExhaustion(string implementation, bool rejectAll)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true), connect: false);
        await ConfigureBulkRoundRobinAsync(child);
        string dst = rejectAll ? "rr-reject-all.fixture" : "rr-reject-original.fixture";
        byte[] payload = [0, 255, 10, 13, 128];
        await child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame(dst, payload, NknBridgeChannel.Bulk));
        var summaries = WithTextField(child.Output, "event", "bridge_bulk_send_summary");
        int Total(string field) => summaries.Sum(s => s.GetProperty(field).GetInt32());
        await child.WaitAsync(() => Total("frames_sent") >= 1 || Total("send_failures") > 0);
        AssertBulkQueueDrained(child);
        await child.ShutdownAsync();

        // Null denotes the ordinary bulk send; "" is the original subclient, not fanout.
        string?[] expected = rejectAll ? ["", "sub-10", "sub-2", null] : ["", "sub-10"];
        var calls = child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>().ToArray();
        Assert.Equal(expected.Length, calls.Length);
        for (int i = 0; i < calls.Length; i++)
            AssertBulkSdkCall(calls[i], expected[i], dst, payload);
        Assert.Equal(1, Total("frames_enqueued"));
        Assert.Equal(1, Total("frames_sent"));
        Assert.Equal(rejectAll ? 0 : 1, Total("send_mode_round_robin_frames"));
        Assert.Equal(rejectAll ? 1 : 0, Total("send_mode_fallback_frames"));
        Assert.Equal(rejectAll ? 1 : 0, Total("send_mode_fanout_frames"));
        Assert.Equal(0, Total("send_failures"));
        Assert.Equal(0, child.CountEvent("bulk_transient_not_ready"));
    }

    [Theory]
    [MemberData(nameof(BulkRejectionCases))]
    public async Task BulkRoundRobin_FanoutRejectionIsTerminalOrRetriesTheWholeFrame(string implementation, bool notReadyOnce)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true), connect: false);
        await ConfigureBulkRoundRobinAsync(child);
        string dst = notReadyOnce ? "rr-fanout-not-ready-once.fixture" : "rr-fanout-refused.fixture";
        byte[] payload = [0, 255, 10, 13, 128];
        await child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame(dst, payload, NknBridgeChannel.Bulk));
        var summaries = WithTextField(child.Output, "event", "bridge_bulk_send_summary");
        int Total(string field) => summaries.Sum(s => s.GetProperty(field).GetInt32());
        // Observe a fresh sample from the bridge while the SDK promise is still pending.
        await child.WaitAsync(() => child.Transcript.Any(e => e.Frame?.PrimaryText == "bulk-fanout-call.fixture") &&
            Total("send_mode_fallback_frames") > 0);
        var queueStates = WithTextField(child.Output, "event", "bulk_queue_state");
        var held = queueStates.Last();
        Assert.Equal(1, held.GetProperty("inFlight").GetInt32());
        Assert.Equal(payload.Length, held.GetProperty("inFlightBytes").GetInt32());
        Assert.Equal(0, held.GetProperty("queueDepth").GetInt32());
        Assert.Equal(0, held.GetProperty("queuedBytes").GetInt32());
        var pending = summaries.First(s => s.GetProperty("send_mode_fallback_frames").GetInt32() > 0);
        AssertBulkSummaryQueue(pending, 0, 0, 1, payload.Length);
        Assert.Equal(1, Total("send_mode_fallback_frames"));
        Assert.Equal(0, Total("frames_sent"));
        Assert.Equal(payload.Length, Total("payload_bytes_enqueued"));
        Assert.Equal(0, Total("payload_bytes_sent"));
        Assert.Equal(0, Total("send_mode_fanout_frames"));
        Assert.Equal(0, Total("send_failures"));
        Assert.Equal(0, child.CountEvent("bulk_transient_not_ready"));

        int beforeRelease = queueStates.Count();
        await child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame("release-bulk-fanout.fixture", [1], NknBridgeChannel.Control));
        await child.WaitAsync(() => Total("frames_sent") + Total("send_failures") > 0 &&
            queueStates.Skip(beforeRelease).LastOrDefault() is { ValueKind: JsonValueKind.Object } q &&
            q.GetProperty("queueDepth").GetInt32() == 0 && q.GetProperty("queuedBytes").GetInt32() == 0 &&
            q.GetProperty("inFlight").GetInt32() == 0 && q.GetProperty("inFlightBytes").GetInt32() == 0);
        AssertBulkQueueDrained(child);
        await child.ShutdownAsync();

        string?[] expected = notReadyOnce
            ? ["", "sub-10", "sub-2", null, "sub-10", "sub-2", "", null]
            : ["", "sub-10", "sub-2", null];
        var calls = child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>().ToArray();
        Assert.Equal(expected.Length, calls.Length);
        for (int i = 0; i < calls.Length; i++)
            AssertBulkSdkCall(calls[i], expected[i], dst, payload);
        Assert.Equal(1, Total("frames_enqueued"));
        Assert.Equal(notReadyOnce ? 2 : 1, Total("send_mode_fallback_frames")); // Attempts, not successes.
        Assert.Equal(0, Total("send_mode_round_robin_frames"));
        Assert.Equal(notReadyOnce ? 1 : 0, Total("send_mode_fanout_frames"));
        Assert.Equal(notReadyOnce ? 1 : 0, Total("frames_sent"));
        Assert.Equal(notReadyOnce ? 0 : 1, Total("send_failures"));
        Assert.Equal(payload.Length, Total("payload_bytes_enqueued"));
        Assert.Equal(notReadyOnce ? payload.Length : 0, Total("payload_bytes_sent"));
        Assert.All(summaries, s =>
        {
            Assert.Equal(2000, s.GetProperty("sample_window_ms").GetInt32());
            // Node rounds half up: five bytes in one nominal two-second window reports 3 B/s.
            Assert.Equal((s.GetProperty("payload_bytes_sent").GetInt64() + 1) / 2,
                s.GetProperty("payload_bytes_per_second").GetInt64());
            Assert.Equal((s.GetProperty("payload_bytes_enqueued").GetInt64() + 1) / 2,
                s.GetProperty("payload_bytes_enqueued_per_second").GetInt64());
        });

        var terminal = child.Errors.Where(line => line.Contains("Bulk queue send failed:", StringComparison.Ordinal));
        Assert.Equal(notReadyOnce ? 1 : 0, child.CountEvent("bulk_transient_not_ready"));
        if (notReadyOnce)
        {
            Assert.Empty(terminal);
            var betweenAttempts = child.Transcript.SkipWhile(e => e.Frame != calls[3]).TakeWhile(e => e.Frame != calls[4])
                .Where(e => e.Json.HasValue).Select(e => e.Json!.Value);
            var retry = Assert.Single(WithTextField(betweenAttempts, "event", "bulk_transient_not_ready"));
            Assert.Equal(1, retry.GetProperty("attempt").GetInt32());
            Assert.Equal(100, retry.GetProperty("backoff_ms").GetInt32());
            Assert.Contains(WithTextField(betweenAttempts, "event", "bulk_queue_state"), q =>
                q.GetProperty("queueDepth").GetInt32() == 1 && q.GetProperty("queuedBytes").GetInt32() == payload.Length &&
                q.GetProperty("inFlight").GetInt32() == 0 && q.GetProperty("inFlightBytes").GetInt32() == 0);
        }
        else
            Assert.EndsWith(implementation == "node" ? "Bulk queue send failed: Fixture fanout refused." :
                "Bulk queue send failed: send rejected.", Assert.Single(terminal));
        Assert.Equal(0, child.CountEvent("error"));
    }

    public static IEnumerable<object[]> RoundRobinPolicySwitchCases() =>
        from child in TranscriptChildren()
        from slots in new[] { 5, 6, 7, 8 }
        select new object[] { child[0], slots };

    [Theory]
    [MemberData(nameof(RoundRobinPolicySwitchCases))]
    public async Task BulkPolicy_SingleToRoundRobinAndBackWithoutReconnect(string implementation, int promotedSlots)
    {
        var info = TranscriptStart(implementation, receiveFixture: true);
        info.Environment["NLINK_NKN_BULK_SEND_MODE"] = "single";
        await using var child = await FramingChild.StartAsync(info, connect: false);
        await child.WriteAsync(Encoding.UTF8.GetBytes("""{"cmd":"connect","id":"connect","identifier":"round-robin-fixture","bulkSendConcurrency":2}""" + "\n"));
        await child.WaitAsync(() => child.CountEvent("ready") == 1);

        const string dst = "loopback.fixture";
        byte[][] payloads = Enumerable.Range(0, 11).Select(i => new byte[] { (byte)i, 0, 255 }).ToArray();
        var summaries = WithTextField(child.Output, "event", "bridge_bulk_send_summary");
        int Total(string key) => summaries.Sum(s => s.GetProperty(key).GetInt32());
        async Task SendPhase(int start, int count, string mode, int slots)
        {
            await child.WriteAsync(payloads.Skip(start).Take(count).SelectMany(p =>
                BridgeBinaryProtocol.BuildSendFrame(dst, p, NknBridgeChannel.Bulk)).ToArray());
            await child.WaitAsync(() => Total("frames_sent") >= start + count || Total("send_failures") > 0);
            Assert.Equal(start + count, Total("frames_sent"));
            var completion = summaries.Last(s => s.GetProperty("frames_sent").GetInt32() > 0);
            Assert.Equal(mode, completion.GetProperty("send_mode").GetString());
            Assert.Equal(slots, completion.GetProperty("configured_concurrency").GetInt32());
            AssertBulkQueueDrained(child);
            Assert.Equal(slots, WithTextField(child.Output, "event", "bulk_queue_state").Last().GetProperty("effectiveConcurrency").GetInt32());
        }

        await SendPhase(0, 2, "single", 2);
        await SetBulkModeAsync(child, "round_robin", promotedSlots, "promote");
        await SendPhase(2, 7, "round_robin", promotedSlots);
        await SetBulkModeAsync(child, "single", 2, "restore");
        await SendPhase(9, 2, "single", 2);
        await child.ShutdownAsync();

        string[] ids = ["", "", "", "sub-10", "sub-2", "", "sub-10", "sub-2", "", "", ""];
        var calls = child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>().ToArray();
        Assert.Equal(ids.Length, calls.Length);
        for (int i = 0; i < ids.Length; i++)
            AssertBulkSdkCall(calls[i], ids[i], dst, payloads[i]);
        Assert.Equal(new[] { "promote", "restore" }, WithTextField(child.Output, "cmd", "setBulkSendPolicy").Select(r => r.GetProperty("id").GetString()));
        Assert.Equal(1, child.CountEvent("ready"));
        Assert.Equal(0, child.CountEvent("error"));
        Assert.Equal(4, Total("send_mode_single_frames"));
        Assert.Equal(7, Total("send_mode_round_robin_frames"));
        foreach (var field in new[] { "frames_enqueued", "frames_sent" }) Assert.Equal(payloads.Length, Total(field));
        foreach (var field in new[] { "payload_bytes_enqueued", "payload_bytes_sent" }) Assert.Equal(33, Total(field));
        foreach (var field in new[] { "send_mode_fallback_frames", "send_mode_fanout_frames", "send_failures" }) Assert.Equal(0, Total(field));
    }

    [Theory]
    [MemberData(nameof(TranscriptChildren))]
    public async Task BulkPolicy_FirstRoundRobinSwitchCountsHeldFanoutFrame(string implementation)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true), connect: false);
        await ConnectRoundRobinFixtureAsync(child);
        byte[] payload = [0, 255];
        byte[] input = [
            .. Encoding.UTF8.GetBytes("""{"cmd":"setBulkSendPolicy","id":"fan","mode":"fanout","concurrency":2}""" + "\n"),
            .. BridgeBinaryProtocol.BuildSendFrame("hold-bulk-1.fixture", payload, NknBridgeChannel.Bulk),
            .. Encoding.UTF8.GetBytes("""{"cmd":"setBulkSendPolicy","id":"rr","mode":"round_robin","concurrency":4}""" + "\n"),
            .. BridgeBinaryProtocol.BuildSendFrame("release-bulk-1.fixture", [1], NknBridgeChannel.Control)
        ];
        await child.WriteAsync(input);
        var summaries = WithTextField(child.Output, "event", "bridge_bulk_send_summary");
        int Total(string key) => summaries.Sum(s => s.GetProperty(key).GetInt32());
        await child.WaitAsync(() => Total("frames_sent") >= 1);
        AssertBulkQueueDrained(child);
        await child.ShutdownAsync();

        Assert.Equal(new[] { "fan", "rr" }, WithTextField(WithTextField(child.Output, "event", "ok"), "cmd", "setBulkSendPolicy")
            .Select(r => r.GetProperty("id").GetString()));
        var frames = child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>().ToArray();
        Assert.Equal(new[] { "entered-bulk-1.fixture", "hold-bulk-1.fixture" }, frames.Select(f => f.PrimaryText));
        Assert.All(frames, f => { Assert.Equal(NknBridgeChannel.Bulk, f.Channel); Assert.Equal(payload, f.Payload); });
        var completion = Assert.Single(summaries.Where(s => s.GetProperty("frames_sent").GetInt32() > 0));
        Assert.Equal("round_robin", completion.GetProperty("send_mode").GetString());
        Assert.Equal(4, completion.GetProperty("configured_concurrency").GetInt32());
        Assert.Equal(1, Total("frames_enqueued"));
        Assert.Equal(1, Total("frames_sent"));
        Assert.Equal(1, Total("send_mode_fanout_frames"));
        Assert.Equal(0, Total("send_mode_round_robin_frames"));
        Assert.Equal(0, Total("send_mode_fallback_frames"));
        Assert.Equal(0, Total("send_failures"));
    }

    [Theory]
    [MemberData(nameof(TranscriptChildren))]
    public async Task BulkPolicy_ExactLowercaseKeysSelectModeAndConcurrency(string implementation)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true), connect: false);
        await ConnectRoundRobinFixtureAsync(child);
        await child.WriteAsync(Encoding.UTF8.GetBytes("""{"cmd":"setBulkSendPolicy","id":"mixed","mode":"fanout","concurrency":2,"Mode":"round_robin","Concurrency":4}""" + "\n"));
        await child.WaitAsync(() => WithTextField(WithTextField(child.Output, "event", "ok"), "id", "mixed").Any());
        var state = WithTextField(child.Output, "event", "bulk_queue_state").Last();
        Assert.Equal(2, state.GetProperty("configuredConcurrency").GetInt32());
        Assert.Equal(2, state.GetProperty("effectiveConcurrency").GetInt32());
        byte[] payload = [0, 13, 255];
        await child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame("loopback.fixture", payload, NknBridgeChannel.Bulk));
        await child.WaitAsync(() => child.Transcript.Any(e => e.Frame is not null));
        await child.ShutdownAsync();
        var call = Assert.Single(child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>());
        Assert.Equal("loopback.fixture", call.PrimaryText); // Ordinary fanout, not sendWithClient.
        Assert.Equal(NknBridgeChannel.Bulk, call.Channel);
        Assert.Equal(payload, call.Payload);
    }

    [Theory]
    [MemberData(nameof(TranscriptChildren))]
    public async Task BulkReconnect_PreservesCompletedCountsAcrossSessions(string implementation)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true));
        await child.WriteAsync(Encoding.UTF8.GetBytes("""{"cmd":"setBulkSendPolicy","id":"old","mode":"fanout","concurrency":1}""" + "\n"));
        await child.WaitAsync(() => WithTextField(WithTextField(child.Output, "event", "ok"), "id", "old").Any());
        byte[] first = [1, 255];
        await child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame("loopback.fixture", first, NknBridgeChannel.Bulk));
        await child.WaitAsync(() => child.Transcript.Any(e => e.Frame?.PrimaryText == "loopback.fixture") &&
            WithTextField(child.Output, "event", "bulk_queue_state").Last().GetProperty("inFlight").GetInt32() == 0);

        await child.WriteAsync(Encoding.UTF8.GetBytes("""{"cmd":"connect","id":"replacement","identifier":"round-robin-fixture"}""" + "\n"));
        await child.WaitAsync(() => child.CountEvent("ready") == 2);
        await child.WriteAsync(Encoding.UTF8.GetBytes("""{"cmd":"setBulkSendPolicy","id":"new","mode":"round_robin","concurrency":4}""" + "\n"));
        await child.WaitAsync(() => WithTextField(WithTextField(child.Output, "event", "ok"), "id", "new").Any());
        byte[] second = [2, 128];
        const string dst = "round-robin-peer.fixture";
        await child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame(dst, second, NknBridgeChannel.Bulk));
        var summaries = WithTextField(child.Output, "event", "bridge_bulk_send_summary");
        int Total(string key) => summaries.Sum(s => s.GetProperty(key).GetInt32());
        await child.WaitAsync(() => Total("send_mode_round_robin_frames") >= 1);
        AssertBulkQueueDrained(child);
        await child.ShutdownAsync();

        Assert.Collection(child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>(),
            f => { Assert.Equal(NknBridgeChannel.Bulk, f.Channel); Assert.Equal("loopback.fixture", f.PrimaryText); Assert.Equal(first, f.Payload); },
            f => AssertBulkSdkCall(f, "", dst, second));
        Assert.Equal(2, Total("frames_enqueued"));
        Assert.Equal(2, Total("frames_sent"));
        Assert.Equal(1, Total("send_mode_fanout_frames"));
        Assert.Equal(1, Total("send_mode_round_robin_frames"));
        Assert.Equal(0, Total("send_mode_fallback_frames"));
        Assert.Equal(0, Total("send_failures"));
    }

    [Theory]
    [MemberData(nameof(TranscriptChildren))]
    public async Task BulkSummary_QuietTickPreservesHeldSendAndCountsReleaseOnce(string implementation)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true));
        await child.WriteAsync(Encoding.UTF8.GetBytes("""{"cmd":"setBulkSendPolicy","id":"held","mode":"fanout","concurrency":1}""" + "\n"));
        await child.WaitAsync(() => WithTextField(WithTextField(child.Output, "event", "ok"), "id", "held").Any());
        byte[] payload = [7, 0, 255];
        await child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame("hold-bulk.fixture", payload, NknBridgeChannel.Bulk));
        var summaries = WithTextField(child.Output, "event", "bridge_bulk_send_summary");
        var fromEnqueue = summaries.SkipWhile(s => s.GetProperty("frames_enqueued").GetInt32() != 1);
        await child.WaitAsync(() => fromEnqueue.Skip(1).Any(), TimeSpan.FromSeconds(8));
        var held = fromEnqueue.Take(2).ToArray();
        Assert.All(held, s =>
        {
            Assert.Equal(2000, s.GetProperty("sample_window_ms").GetInt32());
            Assert.Equal(0, s.GetProperty("frames_sent").GetInt32());
            Assert.Equal(0, s.GetProperty("payload_bytes_sent").GetInt32());
            AssertBulkSummaryQueue(s, 0, 0, 1, payload.Length);
            Assert.Equal(0, s.GetProperty("oldest_queued_age_ms").GetInt64()); // A held send is not waiting.
            Assert.Equal(1, s.GetProperty("effective_concurrency").GetInt32());
        });
        Assert.Equal(payload.Length, held[0].GetProperty("payload_bytes_enqueued").GetInt32());
        Assert.Equal(0, held[1].GetProperty("frames_enqueued").GetInt32());
        Assert.Equal(0, held[1].GetProperty("payload_bytes_enqueued").GetInt32());

        byte[] follower = [9, 10];
        await child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame("loopback.fixture", follower, NknBridgeChannel.Bulk));
        var fromWaiting = summaries.SkipWhile(s => s.GetProperty("queue_depth").GetInt32() != 1);
        await child.WaitAsync(() => fromWaiting.Skip(1).Any(), TimeSpan.FromSeconds(8));
        var waiting = fromWaiting.Take(2).ToArray();
        Assert.All(waiting, s =>
        {
            AssertBulkSummaryQueue(s, 1, follower.Length, 1, payload.Length);
            Assert.Equal(1, s.GetProperty("effective_concurrency").GetInt32());
            Assert.Equal(0, s.GetProperty("frames_sent").GetInt32());
        });
        long firstAge = waiting[0].GetProperty("oldest_queued_age_ms").GetInt64();
        long nextAge = waiting[1].GetProperty("oldest_queued_age_ms").GetInt64();
        Assert.True(firstAge >= 0 && nextAge > firstAge, $"Waiting frame age did not advance: {firstAge} -> {nextAge} ms.");

        await child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame("release-bulk.fixture", [1], NknBridgeChannel.Control));
        var fromDrain = fromWaiting.SkipWhile(s => s.GetProperty("queue_depth").GetInt32() != 0 || s.GetProperty("in_flight").GetInt32() != 0);
        await child.WaitAsync(() => fromDrain.Skip(1).Any(), TimeSpan.FromSeconds(8));
        var drained = fromDrain.Take(2).ToArray();
        Assert.All(drained, s =>
        {
            AssertBulkSummaryQueue(s, 0, 0, 0, 0);
            Assert.Equal(0, s.GetProperty("oldest_queued_age_ms").GetInt64());
            Assert.Equal(1, s.GetProperty("effective_concurrency").GetInt32());
        });
        Assert.Equal(0, drained[1].GetProperty("frames_sent").GetInt32());
        await child.ShutdownAsync();
        foreach (var field in new[] { "frames_enqueued", "frames_sent" })
            Assert.Equal(2, summaries.Sum(s => s.GetProperty(field).GetInt32()));
        foreach (var field in new[] { "payload_bytes_enqueued", "payload_bytes_sent" })
            Assert.Equal(payload.Length + follower.Length, summaries.Sum(s => s.GetProperty(field).GetInt32()));
        var frames = child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>().ToArray();
        Assert.Equal(new[] { "entered-bulk.fixture", "hold-bulk.fixture", "loopback.fixture" }, frames.Select(f => f.PrimaryText));
        Assert.Equal(payload, frames[1].Payload);
        Assert.Equal(follower, frames[2].Payload);
    }

    [Fact]
    public async Task NodeBulkSummary_InterEnqueueGapsAreLocalToEachWindow()
    {
        var info = NodeReference(receiveFixture: true);
        info.Environment["NLINK_FIXTURE_RETRY_CLOCK"] = "summary";
        await using var child = await FramingChild.StartAsync(info);
        var summaries = WithTextField(child.Output, "event", "bridge_bulk_send_summary");
        async Task SendAsync(byte value)
        {
            await child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame("loopback.fixture", [value], NknBridgeChannel.Bulk));
            await child.WaitAsync(() => child.Transcript.Any(e => e.Frame is { PrimaryText: "loopback.fixture" } f &&
                f.Payload.Length == 1 && f.Payload[0] == value));
        }
        static void Check(JsonElement w, int frames, int p95, int max)
        {
            Assert.Equal(frames, w.GetProperty("frames_enqueued").GetInt32());
            Assert.Equal(frames, w.GetProperty("frames_sent").GetInt32());
            Assert.Equal(p95, w.GetProperty("inter_enqueue_gap_p95_ms").GetInt32());
            Assert.Equal(max, w.GetProperty("inter_enqueue_gap_max_ms").GetInt32());
        }
        await SendAsync(0);
        for (byte i = 1; i <= 20; i++)
        {
            await child.AdvanceSummaryClockAsync(i == 1 ? 100 : 10);
            await SendAsync(i);
        }
        await child.AdvanceSummaryClockAsync(2000 - 290);
        Check(Assert.Single(summaries), 21, 10, 100);
        await child.AdvanceSummaryClockAsync(10);
        await SendAsync(21);
        await child.AdvanceSummaryClockAsync(2000 - 10);
        Check(Assert.Single(summaries.Skip(1)), 1, -1, -1);
        await child.ShutdownAsync();
    }

    [Fact]
    public async Task NodeBulkSummary_ImmediateFrameHasZeroIngressAndSendTimings()
    {
        var info = NodeReference(receiveFixture: true);
        info.Environment["NLINK_FIXTURE_RETRY_CLOCK"] = "summary";
        await using var child = await FramingChild.StartAsync(info);
        await SetBulkModeAsync(child, "fanout", 1);
        var summaries = WithTextField(child.Output, "event", "bridge_bulk_send_summary");
        await child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame("loopback.fixture", [7], NknBridgeChannel.Bulk));
        await child.WaitAsync(() => child.Transcript.Any(e => e.Frame?.PrimaryText == "loopback.fixture") &&
            WithTextField(child.Output, "event", "bulk_queue_state").Last().GetProperty("inFlight").GetInt32() == 0);

        static void Check(JsonElement w, int frames, int ms)
        {
            Assert.Equal(frames, w.GetProperty("frames_enqueued").GetInt32());
            Assert.Equal(frames, w.GetProperty("frames_sent").GetInt32());
            foreach (var suffix in new[] { "avg_ms", "median_ms", "p95_ms", "max_ms" })
            {
                Assert.Equal(ms, w.GetProperty("binary_send_frame_observed_to_queue_enqueue_" + suffix).GetInt32());
                Assert.Equal(ms, w.GetProperty("queue_enqueue_to_queue_dequeue_" + suffix).GetInt32());
                Assert.Equal(ms, w.GetProperty("queue_dequeue_to_bulk_send_started_" + suffix).GetInt32());
                Assert.Equal(ms, w.GetProperty("bulk_send_started_to_bulk_send_resolved_" + suffix).GetInt32());
            }
        }
        await child.AdvanceSummaryClockAsync(2000);
        Check(Assert.Single(summaries), 1, 0);
        await child.AdvanceSummaryClockAsync(2000);
        Check(Assert.Single(summaries.Skip(1)), 0, -1);
        await child.ShutdownAsync();
        var echo = Assert.Single(child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>(), f => f.Channel == NknBridgeChannel.Bulk);
        Assert.Equal("loopback.fixture", echo.PrimaryText);
        Assert.Equal(new byte[] { 7 }, echo.Payload);
    }

    [Fact]
    public async Task NodeBulkSummary_QueueWaitAndSendDurationAreSeparate()
    {
        var info = NodeReference(receiveFixture: true);
        info.Environment["NLINK_FIXTURE_RETRY_CLOCK"] = "summary";
        await using var child = await FramingChild.StartAsync(info);
        await SetBulkModeAsync(child, "fanout", 1);
        var summaries = WithTextField(child.Output, "event", "bridge_bulk_send_summary");
        var states = WithTextField(child.Output, "event", "bulk_queue_state");
        IEnumerable<BridgeBinaryFrame> Frames() => child.Transcript.Select(e => e.Frame)
            .OfType<BridgeBinaryFrame>().Where(f => f.Channel == NknBridgeChannel.Bulk);
        byte[] sends = [
            .. BridgeBinaryProtocol.BuildSendFrame("hold-bulk-1.fixture", [1], NknBridgeChannel.Bulk),
            .. BridgeBinaryProtocol.BuildSendFrame("hold-bulk-2.fixture", [2], NknBridgeChannel.Bulk)
        ];
        await child.WriteAsync(sends);
        await child.WaitAsync(() => Frames().Any(f => f.PrimaryText == "entered-bulk-1.fixture") &&
            states.Any(s => s.GetProperty("queueDepth").GetInt32() == 1 && s.GetProperty("inFlight").GetInt32() == 1));
        await child.AdvanceSummaryClockAsync(100);
        await child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame("release-bulk-1.fixture", [1], NknBridgeChannel.Control));
        await child.WaitAsync(() => Frames().Any(f => f.PrimaryText == "entered-bulk-2.fixture"));
        await child.AdvanceSummaryClockAsync(250); // SDK time after the second dequeue is not queue wait.
        await child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame("release-bulk-2.fixture", [1], NknBridgeChannel.Control));
        await child.WaitAsync(() => Frames().Any(f => f.PrimaryText == "hold-bulk-2.fixture") &&
            states.Last().GetProperty("inFlight").GetInt32() == 0);

        static void Check(JsonElement w, int frames, int avg, int median, int p95, int max, int sendAvgMedian, int sendP95Max)
        {
            Assert.Equal(frames, w.GetProperty("frames_enqueued").GetInt32());
            Assert.Equal(frames, w.GetProperty("frames_sent").GetInt32());
            Assert.Equal(avg, w.GetProperty("queue_enqueue_to_queue_dequeue_avg_ms").GetInt32());
            Assert.Equal(median, w.GetProperty("queue_enqueue_to_queue_dequeue_median_ms").GetInt32());
            Assert.Equal(p95, w.GetProperty("queue_enqueue_to_queue_dequeue_p95_ms").GetInt32());
            Assert.Equal(max, w.GetProperty("queue_enqueue_to_queue_dequeue_max_ms").GetInt32());
            Assert.Equal(sendAvgMedian, w.GetProperty("bulk_send_started_to_bulk_send_resolved_avg_ms").GetInt32());
            Assert.Equal(sendAvgMedian, w.GetProperty("bulk_send_started_to_bulk_send_resolved_median_ms").GetInt32());
            Assert.Equal(sendP95Max, w.GetProperty("bulk_send_started_to_bulk_send_resolved_p95_ms").GetInt32());
            Assert.Equal(sendP95Max, w.GetProperty("bulk_send_started_to_bulk_send_resolved_max_ms").GetInt32());
            Assert.Equal(sendP95Max, w.GetProperty("send_p95_ms").GetInt32());
            Assert.Equal(sendP95Max, w.GetProperty("send_max_ms").GetInt32());
        }
        await child.AdvanceSummaryClockAsync(2000 - 350);
        Check(Assert.Single(summaries), 2, 50, 50, 100, 100, 175, 250);
        await child.AdvanceSummaryClockAsync(2000);
        Check(Assert.Single(summaries.Skip(1)), 0, -1, -1, -1, -1, -1, -1);
        await child.ShutdownAsync();
        Assert.Equal(new[] { "entered-bulk-1.fixture", "hold-bulk-1.fixture", "entered-bulk-2.fixture", "hold-bulk-2.fixture" },
            Frames().Select(f => f.PrimaryText));
    }

    [Theory]
    [MemberData(nameof(TranscriptChildren))]
    public async Task BulkSummary_OneSlotCountsDrainChecksEvenWhenNoSendStarts(string implementation)
    {
        var info = TranscriptStart(implementation, receiveFixture: true);
        info.Environment.Remove("NLINK_NKN_BULK_SEND_MODE");
        await using var child = await FramingChild.StartAsync(info, connect: false);
        await child.WriteAsync(Encoding.UTF8.GetBytes("""{"cmd":"connect","id":"connect","identifier":"receive-fixture","bulkSendConcurrency":1}""" + "\n"));
        await child.WaitAsync(() => child.CountEvent("ready") == 1);
        var summaries = WithTextField(child.Output, "event", "bridge_bulk_send_summary");
        // Node's sampler is process-wide; Go starts its window with the first valid enqueue.
        if (implementation == "node")
            await child.WaitAsync(() => summaries.Any(s => s.GetProperty("effective_concurrency").GetInt32() == 1));

        byte[] first = [7, 0, 255], second = [9, 10];
        byte[] sends = [
            .. BridgeBinaryProtocol.BuildSendFrame("hold-bulk.fixture", first, NknBridgeChannel.Bulk),
            .. BridgeBinaryProtocol.BuildSendFrame("loopback.fixture", second, NknBridgeChannel.Bulk)
        ];
        await child.WriteAsync(sends);
        var states = WithTextField(child.Output, "event", "bulk_queue_state");
        IEnumerable<BridgeBinaryFrame> Frames() => child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>();
        await child.WaitAsync(() => Frames().Any(f => f.PrimaryText == "entered-bulk.fixture") &&
            states.Any(s => s.GetProperty("queueDepth").GetInt32() == 1 && s.GetProperty("inFlight").GetInt32() == 1));
        Assert.DoesNotContain(Frames(), f => f.PrimaryText == "loopback.fixture");
        await child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame("release-bulk.fixture", [1], NknBridgeChannel.Control));

        var fromEnqueue = summaries.SkipWhile(s => s.GetProperty("frames_enqueued").GetInt32() == 0);
        await child.WaitAsync(() => fromEnqueue.Skip(1).Any(), TimeSpan.FromSeconds(8));
        var windows = fromEnqueue.Take(2).ToArray();
        for (int i = 0; i < windows.Length; i++)
        {
            var s = windows[i];
            Assert.Equal(1, s.GetProperty("effective_concurrency").GetInt32());
            Assert.Equal(i == 0 ? 4 : 0, s.GetProperty("drain_wake_count").GetInt32());
            Assert.Equal(i == 0 ? 2 : 0, s.GetProperty("frames_enqueued").GetInt32());
            Assert.Equal(i == 0 ? 2 : 0, s.GetProperty("frames_sent").GetInt32());
            AssertBulkSummaryQueue(s, 0, 0, 0, 0);
        }
        await child.ShutdownAsync();
        Assert.Collection(Frames(),
            f => { Assert.Equal("entered-bulk.fixture", f.PrimaryText); Assert.Equal(first, f.Payload); },
            f => { Assert.Equal("hold-bulk.fixture", f.PrimaryText); Assert.Equal(first, f.Payload); },
            f => { Assert.Equal("loopback.fixture", f.PrimaryText); Assert.Equal(second, f.Payload); });
    }

    [Theory]
    [MemberData(nameof(TranscriptChildren))]
    public async Task BulkSummary_DrainedOverlapReportsWindowPeaksThenIdleZeros(string implementation)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true));
        await SetBulkModeAsync(child, "fanout", 2);
        var summaries = WithTextField(child.Output, "event", "bridge_bulk_send_summary");
        // Start just after a real sampling tick, not an estimated process start time.
        await child.WaitAsync(() => summaries.Any(s => s.GetProperty("configured_concurrency").GetInt32() == 2));

        byte[] first = [0, 10, 255], second = [1, 2, 3, 4, 5];
        byte[] holds = [
            .. BridgeBinaryProtocol.BuildSendFrame("hold-bulk-1.fixture", first, NknBridgeChannel.Bulk),
            .. BridgeBinaryProtocol.BuildSendFrame("hold-bulk-2.fixture", second, NknBridgeChannel.Bulk)
        ];
        await child.WriteAsync(holds);
        IEnumerable<BridgeBinaryFrame> Frames() => child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>();
        await child.WaitAsync(() => Frames().Any(f => f.PrimaryText == "entered-bulk-2.fixture") &&
            WithTextField(child.Output, "event", "bulk_queue_state").Last().GetProperty("inFlight").GetInt32() == 2);
        var held = WithTextField(child.Output, "event", "bulk_queue_state").Last();
        Assert.Equal(8, held.GetProperty("inFlightBytes").GetInt32());
        byte[] releases = [
            .. BridgeBinaryProtocol.BuildSendFrame("release-bulk-1.fixture", [1], NknBridgeChannel.Control),
            .. BridgeBinaryProtocol.BuildSendFrame("release-bulk-2.fixture", [1], NknBridgeChannel.Control)
        ];
        await child.WriteAsync(releases);

        var fromEnqueue = summaries.SkipWhile(s => s.GetProperty("frames_enqueued").GetInt32() == 0);
        await child.WaitAsync(() => fromEnqueue.Skip(1).Any(), TimeSpan.FromSeconds(8));
        var windows = fromEnqueue.Take(2).ToArray();
        for (int i = 0; i < windows.Length; i++)
        {
            var s = windows[i];
            int frames = i == 0 ? 2 : 0, bytes = i == 0 ? 8 : 0;
            AssertBulkSummaryQueue(s, 0, 0, 0, 0);
            Assert.Equal(frames, s.GetProperty("frames_enqueued").GetInt32());
            Assert.Equal(frames, s.GetProperty("frames_sent").GetInt32());
            Assert.Equal(bytes, s.GetProperty("payload_bytes_sent").GetInt32());
            Assert.Equal(frames, s.GetProperty("in_flight_max").GetInt32());
            Assert.Equal(bytes, s.GetProperty("in_flight_bytes_max").GetInt32());
            // Active window: entry 1, entry 2, completion 1, completion 0, tick 0. Idle window: tick 0.
            Assert.Equal(i == 0 ? 40 : 0, s.GetProperty("worker_utilization_percent").GetInt32());
            Assert.Equal(i == 0 ? 6 : 2, s.GetProperty("worker_idle_slot_samples").GetInt32());
            Assert.Equal(i == 0 ? 20 : 0, s.GetProperty("worker_saturation_percent").GetInt32());
        }
        await child.ShutdownAsync();
        Assert.Equal(4, Frames().Count()); // Two SDK entries and two completions.
        Assert.Equal(first, Assert.Single(Frames(), f => f.PrimaryText == "entered-bulk-1.fixture").Payload);
        Assert.Equal(second, Assert.Single(Frames(), f => f.PrimaryText == "entered-bulk-2.fixture").Payload);
        Assert.Equal(first, Assert.Single(Frames(), f => f.PrimaryText == "hold-bulk-1.fixture").Payload);
        Assert.Equal(second, Assert.Single(Frames(), f => f.PrimaryText == "hold-bulk-2.fixture").Payload);
    }

    private static async Task ConnectRoundRobinFixtureAsync(FramingChild child)
    {
        await child.WriteAsync(Encoding.UTF8.GetBytes("""{"cmd":"connect","id":"connect","identifier":"round-robin-fixture"}""" + "\n"));
        await child.WaitAsync(() => child.CountEvent("ready") == 1);
    }

    private static async Task ConfigureBulkRoundRobinAsync(FramingChild child)
    {
        await ConnectRoundRobinFixtureAsync(child);
        await child.WriteAsync(Encoding.UTF8.GetBytes("""{"cmd":"setBulkSendPolicy","id":"rr","mode":"round_robin","concurrency":4}""" + "\n"));
        await child.WaitAsync(() => WithTextField(WithTextField(child.Output, "event", "ok"), "id", "rr").Any());
    }

    private static void AssertBulkQueueDrained(FramingChild child)
    {
        var queue = WithTextField(child.Output, "event", "bulk_queue_state").Last();
        foreach (var field in new[] { "queueDepth", "queuedBytes", "inFlight", "inFlightBytes" })
            Assert.Equal(0, queue.GetProperty(field).GetInt32());
    }

    private static void AssertBulkSummaryQueue(JsonElement summary, int depth, int bytes, int active, int activeBytes)
    {
        Assert.Equal(depth, summary.GetProperty("queue_depth").GetInt32());
        Assert.Equal(bytes, summary.GetProperty("queued_bytes").GetInt32());
        Assert.Equal(active, summary.GetProperty("in_flight").GetInt32());
        Assert.Equal(activeBytes, summary.GetProperty("in_flight_bytes").GetInt32());
    }

    private static byte[] AssertBulkSdkCall(BridgeBinaryFrame frame, string? subclient, string dst, byte[] payload, bool withMessageId = false)
    {
        Assert.Equal(NknBridgeChannel.Bulk, frame.Channel);
        Assert.Equal(subclient is null ? "bulk-fanout-call.fixture" : "bulk-subclient-call.fixture", frame.PrimaryText);
        using var doc = JsonDocument.Parse(frame.Payload);
        var args = doc.RootElement;
        int i = subclient is null ? 0 : 1;
        Assert.Equal(i + 4, args.GetArrayLength());
        if (subclient is not null) Assert.Equal(subclient, args[0].GetString());
        Assert.Equal(dst, args[i].GetString());
        Assert.True(args[i + 1].GetBoolean());
        Assert.Equal(payload, args[i + 2].GetBytesFromBase64());
        var options = args[i + 3];
        Assert.Equal(withMessageId ? 2 : 1, options.EnumerateObject().Count());
        Assert.True(options.GetProperty("noReply").GetBoolean());
        if (!withMessageId) return [];
        var id = options.GetProperty("messageId").GetBytesFromBase64();
        Assert.Equal(16, id.Length);
        return id;
    }

    public static IEnumerable<object?[]> JsonSendOutcomes() =>
        from child in TranscriptChildren()
        from row in new (object? Channel, string Lane, bool Reject)[] {
            (null, "Control", false), (" \uFEFFMeDiA ", "Media", false), (" BuLk ", "Bulk", false),
            ("unknown", "Control", false), (7, "Control", false), ("bulk", "Bulk", true),
            ("MED\u0130A", "Control", false) }
        select new object?[] { child[0], row.Channel, row.Lane, row.Reject };

    [Theory]
    [MemberData(nameof(JsonSendOutcomes))]
    public async Task JsonSend_UsesSelectedSdkLaneAndWaitsForOutcome(string implementation, object? channel, string expectedLane, bool reject)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true));
        var destination = reject ? "json-send-reject.fixture" : "json-send.fixture";
        byte[] pattern = [0, 10, 13, 127, 128, 255];
        var payload = expectedLane == "Bulk" && !reject
            ? Enumerable.Range(0, 64 * 1024).Select(i => pattern[i % pattern.Length]).ToArray()
            : pattern;
        var offset = child.Transcript.Count;
        await child.WriteAsync(JsonSendCommand($" \uFEFF{destination} ", Convert.ToBase64String(payload), "send-ref", channel)
            .Concat(Ping("after-json-send")).ToArray());
        await child.WaitAsync(() => child.HasPong("after-json-send"));
        await child.ShutdownAsync();

        var records = child.Transcript.Skip(offset).Where(e => e.Frame is not null ||
            e.Json is { } r && (r.TryGetProperty("type", out var t) && t.ValueEquals("pong") ||
                r.TryGetProperty("event", out var ev) && (ev.ValueEquals("ok") || ev.ValueEquals("error")))).ToArray();
        Assert.Collection(records,
            entry => {
                var frame = Assert.IsType<BridgeBinaryFrame>(entry.Frame);
                Assert.Equal(expectedLane, frame.Channel.ToString());
                Assert.Equal("json-send-enter.fixture", frame.PrimaryText);
                using var metadata = JsonDocument.Parse(frame.Payload);
                var args = metadata.RootElement;
                Assert.Equal(3, args.GetArrayLength());
                Assert.Equal(destination, args[0].GetString());
                Assert.True(args[1].GetBoolean());
                var option = Assert.Single(args[2].EnumerateObject());
                Assert.Equal("noReply", option.Name);
                Assert.True(option.Value.GetBoolean());
            },
            entry => {
                var frame = Assert.IsType<BridgeBinaryFrame>(entry.Frame);
                Assert.Equal(expectedLane, frame.Channel.ToString());
                Assert.Equal(reject ? "json-send-rejected.fixture" : "json-send-return.fixture", frame.PrimaryText);
                Assert.Equal(payload, frame.Payload);
            },
            entry => {
                var reply = entry.Json!.Value;
                Assert.Equal("send", reply.GetProperty("cmd").GetString());
                Assert.Equal("send-ref", reply.GetProperty("id").GetString());
                Assert.Equal(reject ? "error" : "ok", reply.GetProperty("event").GetString());
                if (reject) Assert.Equal(implementation == "node" ? "Fixture send refused." : "send failed.",
                    reply.GetProperty("reason").GetString());
            },
            entry => {
                Assert.Equal("pong", entry.Json!.Value.GetProperty("type").GetString());
                Assert.Equal("after-json-send", entry.Json.Value.GetProperty("id").GetString());
            });
    }

    [Theory]
    [MemberData(nameof(TranscriptChildren))]
    public async Task JsonSend_RejectsDisconnectedBlankEmptyAndOversized(string implementation)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true), connect: false);
        const string dst = "json-send.fixture";
        await child.WriteAsync(JsonSendCommand(dst, "AA==", "offline")
            .Concat(Encoding.UTF8.GetBytes("""{"cmd":"connect","id":"connect","connectId":"attempt-1","identifier":"framing-regression"}""" + "\n")).ToArray());
        await child.WaitAsync(() => child.CountEvent("ready") == 1);
        await child.WriteAsync(JsonSendCommand(" \uFEFF", "AA==", "blank")
            .Concat(JsonSendCommand(dst, "", "empty"))
            .Concat(JsonSendCommand(dst, Convert.ToBase64String(new byte[64 * 1024 + 1]), "oversized", "media"))
            .Concat(Ping("after-send-guards")).ToArray());
        await child.WaitAsync(() => child.HasPong("after-send-guards"));
        await child.ShutdownAsync();
        var replies = WithTextField(child.Output, "cmd", "send").ToArray();
        Assert.All(replies, r => Assert.Equal("error", r.GetProperty("event").GetString()));
        Assert.Equal(new[] { ("offline", "Not connected."), ("blank", "destination is required."),
            ("empty", "payloadBase64 is required."), ("oversized", "payload too large") },
            replies.Select(r => (r.GetProperty("id").GetString(), r.GetProperty("reason").GetString())));
        Assert.DoesNotContain(child.Transcript, entry => entry.Frame is not null);
    }

    public static IEnumerable<object[]> JsonSendEofCases() =>
        from child in TranscriptChildren()
        from waitForEntry in new[] { false, true }
        select new object[] { child[0], waitForEntry };

    [Theory]
    [MemberData(nameof(JsonSendEofCases))]
    public async Task JsonSend_StdinEofRetiresPendingMediaSend(string implementation, bool waitForEntry)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true));
        await child.WriteAsync(JsonSendCommand("hold-media.fixture", "AQ==", "held", "media"));
        if (waitForEntry)
            await child.WaitAsync(() => child.Transcript.Any(e => e.Frame is { PrimaryText: "entered-media.fixture", Channel: NknBridgeChannel.Media }));
        child.CloseInput(); // No shutdown command or SDK release; keep stdout readable.
        await child.WaitForExitAsync();
        Assert.Single(child.Transcript.Where(e => e.Frame is { PrimaryText: "entered-media.fixture", Channel: NknBridgeChannel.Media }));
        Assert.Equal("shutdown", Assert.Single(WithTextField(child.Output, "event", "disconnected")).GetProperty("reason").GetString());
        Assert.Empty(WithTextField(WithTextField(child.Output, "event", "ok"), "id", "held"));
        Assert.DoesNotContain(child.Transcript, entry => entry.Frame?.PrimaryText == "hold-media.fixture");
    }

    [Theory]
    [MemberData(nameof(TranscriptChildren))]
    public async Task JsonSend_BypassesOccupiedBinaryBulkSlot(string implementation)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true));
        await child.WriteAsync(Encoding.UTF8.GetBytes("""{"cmd":"setBulkSendPolicy","id":"policy","mode":"fanout","concurrency":1}""" + "\n"));
        await child.WaitAsync(() => WithTextField(WithTextField(child.Output, "event", "ok"), "id", "policy").Any());
        byte[] held = [1, 2], waiting = [3], direct = [4, 5, 6];
        bool QueueMatches(int active, int activeBytes, int depth, int bytes) =>
            WithTextField(child.Output, "event", "bulk_queue_state").LastOrDefault() is { ValueKind: JsonValueKind.Object } s &&
            s.GetProperty("inFlight").GetInt32() == active && s.GetProperty("inFlightBytes").GetInt32() == activeBytes &&
            s.GetProperty("queueDepth").GetInt32() == depth && s.GetProperty("queuedBytes").GetInt32() == bytes;
        BridgeBinaryFrame[] Frames() => child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>().ToArray();
        await child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame("hold-bulk.fixture", held, NknBridgeChannel.Bulk)
            .Concat(BridgeBinaryProtocol.BuildSendFrame("loopback.fixture", waiting, NknBridgeChannel.Bulk)).ToArray());
        await child.WaitAsync(() => Frames().Any(f => f.PrimaryText == "entered-bulk.fixture") && QueueMatches(1, 2, 1, 1));

        await child.WriteAsync(JsonSendCommand("json-send.fixture", Convert.ToBase64String(direct), "direct", "bulk")
            .Concat(Ping("still-held")).ToArray());
        await child.WaitAsync(() => child.HasPong("still-held"));
        var ack = Assert.Single(WithTextField(child.Output, "id", "direct"));
        Assert.Equal("ok", ack.GetProperty("event").GetString());
        Assert.Equal("send", ack.GetProperty("cmd").GetString());
        var beforeRelease = Frames();
        Assert.Equal(new[] { "entered-bulk.fixture", "json-send-enter.fixture", "json-send-return.fixture" },
            beforeRelease.Select(f => f.PrimaryText));
        Assert.Equal(direct, beforeRelease[2].Payload);
        Assert.True(QueueMatches(1, 2, 1, 1));
        await child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame("release-bulk.fixture", [0], NknBridgeChannel.Control));
        await child.WaitAsync(() => Frames().Any(f => f.PrimaryText == "loopback.fixture") && QueueMatches(0, 0, 0, 0));
        await child.ShutdownAsync();
        var frames = Frames();
        Assert.All(frames, f => Assert.Equal(NknBridgeChannel.Bulk, f.Channel));
        Assert.Equal(new[] { "hold-bulk.fixture", "loopback.fixture" }, frames.Skip(3).Select(f => f.PrimaryText));
        Assert.Equal(held, frames[3].Payload);
        Assert.Equal(waiting, frames[4].Payload);
    }

    private static byte[] PublishCommand(string topic, string payloadBase64, string id) =>
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { cmd = "publish", id, topic, payloadBase64 }) + "\n");

    public static IEnumerable<object[]> PublishOutcomes() =>
        from child in TranscriptChildren()
        from outcome in new[] { (Size: 6, Reject: false), (Size: 6, Reject: true), (Size: 64 * 1024, Reject: false) }
        select new object[] { child[0], outcome.Size, outcome.Reject };

    [Theory]
    [MemberData(nameof(PublishOutcomes))]
    public async Task Publish_WaitsForControlSdkOutcomeWithExactBytesAndTxPool(string implementation, int size, bool reject)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true));
        var topic = reject ? "publish-reject.fixture" : "publish-topic.fixture";
        byte[] pattern = [0, 10, 13, 127, 128, 255];
        var payload = Enumerable.Range(0, size).Select(i => pattern[i % pattern.Length]).ToArray();
        var offset = child.Transcript.Count;
        await child.WriteAsync(PublishCommand($"\uFEFF {topic} \uFEFF", Convert.ToBase64String(payload), "pub-ref")
            .Concat(Ping("after-publish")).ToArray());
        await child.WaitAsync(() => child.HasPong("after-publish"));
        await child.ShutdownAsync();

        var observed = new List<string>();
        foreach (var (json, frame) in child.Transcript.Skip(offset))
        {
            if (frame is not null)
            {
                Assert.Equal(NknBridgeChannel.Control, frame.Channel);
                if (frame.PrimaryText == "publish-enter.fixture")
                {
                    using var metadata = JsonDocument.Parse(frame.Payload);
                    var args = metadata.RootElement;
                    Assert.Equal(3, args.GetArrayLength());
                    Assert.Equal(topic, args[0].GetString());
                    Assert.True(args[1].GetBoolean()); // The lane received decoded bytes, not a Base64 string.
                    var option = Assert.Single(args[2].EnumerateObject());
                    Assert.Equal("txPool", option.Name);
                    Assert.True(option.Value.GetBoolean());
                }
                else
                {
                    Assert.Equal(payload, frame.Payload);
                }
                observed.Add(frame.PrimaryText);
            }
            else if (json is { } r && r.TryGetProperty("event", out var e) && (e.ValueEquals("ok") || e.ValueEquals("error")))
            {
                Assert.Equal("publish", r.GetProperty("cmd").GetString());
                Assert.Equal("pub-ref", r.GetProperty("id").GetString());
                if (reject) Assert.Equal(implementation == "node" ? "Fixture publish refused." : "publish failed.",
                    r.GetProperty("reason").GetString());
                observed.Add(e.GetString()!);
            }
            else if (json is { } p && p.TryGetProperty("type", out var type) && type.ValueEquals("pong"))
            {
                Assert.Equal("after-publish", p.GetProperty("id").GetString());
                observed.Add("pong");
            }
        }
        Assert.Equal(new[] { "publish-enter.fixture", reject ? "publish-reject.fixture" : "publish-return.fixture",
            reject ? "error" : "ok", "pong" }, observed);
    }

    [Theory]
    [MemberData(nameof(TranscriptChildren))]
    public async Task Publish_RejectsDisconnectedBlankEmptyAndOversizedWithoutCallingSdk(string implementation)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true), connect: false);
        await child.WriteAsync(PublishCommand("topic", "AA==", "no-client")
            .Concat(Encoding.UTF8.GetBytes("{\"cmd\":\"connect\",\"id\":\"connect\",\"connectId\":\"attempt-1\",\"identifier\":\"framing-regression\"}\n"))
            .ToArray());
        await child.WaitAsync(() => child.CountEvent("ready") == 1);
        await child.WriteAsync(PublishCommand(" \uFEFF", "AA==", "blank")
            .Concat(PublishCommand("topic", "", "empty"))
            .Concat(PublishCommand("topic", Convert.ToBase64String(new byte[64 * 1024 + 1]), "oversized"))
            .Concat(Ping("after-publish-guards")).ToArray());
        await child.WaitAsync(() => child.HasPong("after-publish-guards"));
        await child.ShutdownAsync();
        var replies = WithTextField(child.Output, "cmd", "publish").ToArray();
        Assert.All(replies, r => Assert.Equal("error", r.GetProperty("event").GetString()));
        Assert.Equal(new[] { ("no-client", "Not connected."), ("blank", "topic is required."),
            ("empty", "payloadBase64 is required."), ("oversized", "payload too large") },
            replies.Select(r => (r.GetProperty("id").GetString(), r.GetProperty("reason").GetString())));
        Assert.DoesNotContain(child.Transcript, entry => entry.Frame is not null);
    }

    public static IEnumerable<object?[]> RawPublishInputs() =>
        from child in TranscriptChildren()
        from row in new (string Wire, string? Hex)[] {
            ("AQ", "01"), ("AQI", "0102"), ("-_8=", "FBFF"), ("Q \tQ==", "41"), ("Q\r\nQ==", "41"),
            ("Q!Q==", "41"), ("QQ==QUJD", "41"), ("QUJDA", "414243"), ("QR==", "41"), ("Q", ""),
            ("!?*", ""), ("=QQ==", ""), ("\u0141Q==", "01"), ("", null) }
        select new object?[] { child[0], row.Wire, row.Hex };

    [Theory]
    [MemberData(nameof(RawPublishInputs))]
    public Task Publish_RawBase64DecodesExactSdkBytes(string implementation, string wire, string? expectedHex) =>
        AssertRawPublishAsync(implementation, wire, expectedHex is null ? null : Convert.FromHexString(expectedHex),
            expectedHex is null ? "payloadBase64 is required." : null);

    public static IEnumerable<object[]> RawPublishSizes() =>
        from child in TranscriptChildren()
        from size in new[] { 65536, 65537 }
        select new object[] { child[0], size };

    [Theory]
    [MemberData(nameof(RawPublishSizes))]
    public Task Publish_RawBase64EnforcesLimitAfterDecoding(string implementation, int size)
    {
        var payload = Enumerable.Repeat((byte)0xFF, size).ToArray();
        var wire = Convert.ToBase64String(payload).TrimEnd('=');
        return size == 65536 ? AssertRawPublishAsync(implementation, wire, payload, null)
            : AssertRawPublishAsync(implementation, wire, null, "payload too large");
    }

    [Theory]
    [MemberData(nameof(TranscriptChildren))]
    public Task Publish_ExactPayloadKeyIsNotOverwrittenByLaterAlias(string implementation) =>
        AssertPublishCommandAsync(implementation, Encoding.UTF8.GetBytes(
            """{"cmd":"publish","id":"raw-pub","topic":"raw-topic","payloadBase64":"AQ==","PayloadBase64":"Ag=="}""" + "\n"),
            [0x01], null);

    [Theory]
    [MemberData(nameof(TranscriptChildren))]
    public Task Publish_RejectsWrongCasePayloadKeyBeforeSdkEntry(string implementation) =>
        AssertPublishCommandAsync(implementation, Encoding.UTF8.GetBytes(
            """{"cmd":"publish","id":"raw-pub","topic":"raw-topic","PayloadBase64":"Ag=="}""" + "\n"),
            null, "payloadBase64 is required.");

    public static IEnumerable<object?[]> PublishTopicAliases() =>
        from child in TranscriptChildren()
        from row in new (string Json, string? ExpectedTopic)[] {
            ("""{"cmd":"publish","id":"raw-pub","topic":" alpha ","Topic":"beta","payloadBase64":"AQ=="}""", "alpha"),
            ("""{"cmd":"publish","id":"raw-pub","Topic":"beta","payloadBase64":"AQ=="}""", null),
            ("""{"Topic":{"ignored":true},"topic":"alpha","id":"raw-pub","cmd":"publish","payloadBase64":"AQ=="}""", "alpha") }
        select new object?[] { child[0], row.Json, row.ExpectedTopic };

    [Theory]
    [MemberData(nameof(PublishTopicAliases))]
    public Task Publish_SelectsOnlyExactTopicAtSdkEntry(string implementation, string json, string? expectedTopic) =>
        AssertPublishCommandAsync(implementation, Encoding.UTF8.GetBytes(json + "\n"),
            expectedTopic is null ? null : [0x01], expectedTopic is null ? "topic is required." : null, expectedTopic);

    private static Task AssertRawPublishAsync(string implementation, string wire, byte[]? expected, string? reason) =>
        AssertPublishCommandAsync(implementation, PublishCommand("raw-topic", wire, "raw-pub"), expected, reason);

    private static async Task AssertPublishCommandAsync(string implementation, byte[] command, byte[]? expected, string? reason,
        string? expectedTopic = "raw-topic")
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true));
        await child.WriteAsync(command.Concat(Ping("after-raw")).ToArray());
        await child.WaitAsync(() => child.HasPong("after-raw"));
        await child.ShutdownAsync();
        var reply = Assert.Single(WithTextField(child.Output, "cmd", "publish"));
        Assert.Equal("raw-pub", reply.GetProperty("id").GetString());
        var frames = child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>().ToArray();
        if (expected is null)
        {
            Assert.Equal("error", reply.GetProperty("event").GetString());
            Assert.Equal(reason, reply.GetProperty("reason").GetString());
            Assert.Empty(frames);
            return;
        }

        Assert.Equal("ok", reply.GetProperty("event").GetString());
        Assert.Equal(new[] { "publish-enter.fixture", "publish-return.fixture" }, frames.Select(f => f.PrimaryText));
        Assert.All(frames, f => Assert.Equal(NknBridgeChannel.Control, f.Channel));
        using var metadata = JsonDocument.Parse(frames[0].Payload);
        Assert.Equal(expectedTopic, metadata.RootElement[0].GetString());
        Assert.Equal(expected, frames[1].Payload);
    }

    private static byte[] UnsubscribeCommand(string topic, string id) =>
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { cmd = "unsubscribe", id, topic }) + "\n");

    private const string DottedIUnsubscribeError = "NO SUBSCR\u0130PTION";

    public static IEnumerable<object?[]> UnsubscribeOutcomes() =>
        from child in TranscriptChildren()
        from outcome in new (string? Error, string? ExpectedReason)[] { (null, null), ("Duplicate subscription exist in block", null),
            ("Subscription does not exist", null), ("Subscription for this topic doesn't exist", null),
            ("No subscription for this topic", null), ("NO SUBSCRIPTION for \u0130", null),
            ("Duplicate subscription", "Duplicate subscription"), ("SDK refused the operation", "SDK refused the operation"),
            (DottedIUnsubscribeError, child[0] is "go-fixture" ? "unsubscribe failed." : DottedIUnsubscribeError) }
        select new object?[] { child[0], outcome.Error, outcome.ExpectedReason };

    [Theory]
    [MemberData(nameof(UnsubscribeOutcomes))]
    public async Task Unsubscribe_WaitsForControlSdkOutcomeAndCorrelatesReply(string implementation, string? sdkError, string? expectedReason)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true));
        var topic = sdkError is null ? "fixture-topic" : $"reject:{sdkError}";
        int offset = child.Transcript.Count;
        // No prior subscribe: Node asks the SDK even if the local set does not contain the topic.
        await child.WriteAsync(UnsubscribeCommand($"  {topic}  ", "unsub-ref").Concat(Ping("after-unsub")).ToArray());
        await child.WaitAsync(() => child.HasPong("after-unsub"));
        await child.ShutdownAsync();

        var observed = new List<string>();
        foreach (var (json, frame) in child.Transcript.Skip(offset))
        {
            if (frame is not null)
            {
                Assert.Equal(NknBridgeChannel.Control, frame.Channel);
                Assert.Equal(new[] { topic, "framing-regression" }, JsonSerializer.Deserialize<string[]>(frame.Payload));
                observed.Add(frame.PrimaryText);
            }
            else if (json is { } r && r.TryGetProperty("event", out var e) &&
                     (e.ValueEquals("ok") || e.ValueEquals("error")))
            {
                Assert.Equal("unsubscribe", r.GetProperty("cmd").GetString());
                Assert.Equal("unsub-ref", r.GetProperty("id").GetString());
                Assert.Equal(expectedReason is null ? "ok" : "error", e.GetString());
                if (expectedReason is not null) Assert.Equal(expectedReason, r.GetProperty("reason").GetString());
                observed.Add(e.GetString()!);
            }
            else if (json is { } p && p.TryGetProperty("type", out var type) && type.ValueEquals("pong"))
            {
                Assert.Equal("after-unsub", p.GetProperty("id").GetString());
                observed.Add("pong");
            }
        }
        Assert.Equal(new[] { "unsubscribe-enter.fixture", sdkError is null ? "unsubscribe-return.fixture" : "unsubscribe-reject.fixture",
            expectedReason is null ? "ok" : "error", "pong" }, observed);
    }

    [Theory]
    [MemberData(nameof(TranscriptChildren))]
    public async Task Unsubscribe_UsesJavaScriptWhitespaceForTopicAndControlIdentifier(string implementation)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true), connect: false);
        var connect = new { cmd = "connect", id = "connect", connectId = "attempt-1", identifier = "\uFEFFcontrol\u0085" };
        await child.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(connect) + "\n"));
        await child.WaitAsync(() => child.CountEvent("ready") == 1);
        await child.WriteAsync(UnsubscribeCommand("\uFEFF", "bom-only")
            .Concat(UnsubscribeCommand("\uFEFF topic \uFEFF", "trim-bom"))
            .Concat(UnsubscribeCommand("\u0085topic\u0085", "keep-nel"))
            .Concat(Ping("after-whitespace")).ToArray());
        await child.WaitAsync(() => child.HasPong("after-whitespace"));
        await child.ShutdownAsync();

        var replies = WithTextField(child.Output, "cmd", "unsubscribe").ToArray();
        Assert.Equal(new[] { ("bom-only", "error"), ("trim-bom", "ok"), ("keep-nel", "ok") },
            replies.Select(r => (r.GetProperty("id").GetString(), r.GetProperty("event").GetString())));
        Assert.Equal("topic is required.", replies[0].GetProperty("reason").GetString());
        var frames = child.Transcript.Where(e => e.Frame is not null).Select(e => e.Frame!).ToArray();
        Assert.Equal(new[] { "unsubscribe-enter.fixture", "unsubscribe-return.fixture",
            "unsubscribe-enter.fixture", "unsubscribe-return.fixture" }, frames.Select(f => f.PrimaryText));
        for (var i = 0; i < frames.Length; i++)
        {
            Assert.Equal(NknBridgeChannel.Control, frames[i].Channel);
            Assert.Equal(new[] { i < 2 ? "topic" : "\u0085topic\u0085", "control\u0085" },
                JsonSerializer.Deserialize<string[]>(frames[i].Payload));
        }
    }

    [Theory]
    [MemberData(nameof(TranscriptChildren))]
    public async Task Unsubscribe_RejectsBlankDisconnectedAndUnsupportedWithoutCallingSdk(string implementation)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true), connect: false);
        await child.WriteAsync(UnsubscribeCommand("   ", "blank")
            .Concat(UnsubscribeCommand("fixture-topic", "no-client"))
            .Concat(Encoding.UTF8.GetBytes("{\"cmd\":\"connect\",\"id\":\"connect\",\"connectId\":\"attempt-1\",\"identifier\":\"no-unsubscribe-fixture\"}\n"))
            .ToArray());
        await child.WaitAsync(() => child.CountEvent("ready") == 1);
        await child.WriteAsync(UnsubscribeCommand("fixture-topic", "no-method").Concat(Ping("after-guards")).ToArray());
        await child.WaitAsync(() => child.HasPong("after-guards"));
        await child.ShutdownAsync();
        var replies = WithTextField(child.Output, "cmd", "unsubscribe").ToArray();
        Assert.All(replies, r => Assert.Equal("error", r.GetProperty("event").GetString()));
        Assert.Equal(new[] { ("blank", "topic is required."), ("no-client", "Not connected."),
            ("no-method", "unsubscribe is not supported by this SDK client type.") },
            replies.Select(r => (r.GetProperty("id").GetString(), r.GetProperty("reason").GetString())));
        Assert.DoesNotContain(child.Transcript, e => e.Frame is not null);
    }

    [Theory]
    [InlineData("json", 1)]
    [InlineData("json", -1)]
    [InlineData("binary", 1)]
    [InlineData("binary", 7)]
    [InlineData("binary", 15)]
    [InlineData("binary", 16)]
    [InlineData("binary", 20)]
    [InlineData("binary", -1)]
    public async Task PartialFrame_WaitsForInputWithoutStarvingTimers(string kind, int split)
    {
        await using var child = await FramingChild.StartAsync();
        var frame = kind == "json" ? Ping("fragmented") : BinarySend();
        if (split < 0) split = frame.Length + split;

        // Include complete frames and whitespace ahead of the incomplete tail.
        await child.WriteAsync(Ping("first").Concat(Ping("second"))
            .Concat(Encoding.UTF8.GetBytes(" \r\n\t"))
            .Concat(frame.Take(split)).ToArray());
        await child.WaitAsync(() => child.HasPong("second"));
        var timers = child.CountEvent("bridge_event_loop_summary");
        await child.WaitAsync(() => child.CountEvent("bridge_event_loop_summary") > timers);
        Assert.False(child.HasPong("fragmented"));

        await child.WriteAsync(frame.AsMemory(split));
        await child.WriteAsync(Ping("after"));
        await child.WaitAsync(() => child.HasPong("after"));
        Assert.Equal(kind == "json"
                ? new[] { "first", "second", "fragmented", "after" }
                : new[] { "first", "second", "after" },
            child.PongIds().Where(id => id != "baseline"));
        if (kind == "binary")
        {
            await child.WaitAsync(() => child.BulkEnqueuedCount() == 1);
            Assert.Equal(1, child.BulkEnqueuedCount());
        }
        Assert.Empty(child.Errors);
        await child.ShutdownAsync();
    }

    public static IEnumerable<object[]> ValidFrameCuts() =>
        from child in TranscriptChildren()
        from cut in new (string Kind, int Offset)[]
        {
            ("json", Encoding.UTF8.GetByteCount("{\"cmd\":\"ping\",\"id\":\"part-") + 1), // Inside the fish's UTF-8 bytes.
            ("json", -1), // Valid JSON, but no LF yet.
            ("binary", 1), ("binary", 7), ("binary", 15), ("binary", 16), ("binary", 20), ("binary", -1),
        }
        from eof in new[] { false, true }
        select new object[] { child[0], cut.Kind, cut.Offset, eof };

    public static IEnumerable<object[]> MediaCallbacks() =>
        from child in TranscriptChildren()
        from topic in new[] { false, true }
        select new object[] { child[0], topic };

    public static IEnumerable<object[]> LaneLossCases() =>
        from child in TranscriptChildren()
        from lane in new[] { "control", "media", "bulk" }
        from signal in new[] { "disconnect", "close" }
        select new object[] { child[0], lane, signal };

    [Theory]
    [MemberData(nameof(TranscriptChildren))]
    public async Task BulkQueue_WithBlockedSend_ReportsPressureWithoutEvictionAndKeepsControlResponsive(string implementation)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true));
        const int queued = 193; // One beyond both severe thresholds at 64 KiB per waiting frame.
        const int size = 64 * 1024;
        byte[] Payload(int id) => Enumerable.Repeat((byte)id, size).ToArray();
        Task Send(string dst, NknBridgeChannel lane, byte[] bytes) =>
            child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame(dst, bytes, lane));
        IEnumerable<JsonElement> States() => WithTextField(child.Output, "event", "bulk_queue_state");
        BridgeBinaryFrame[] Frames() => child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>().ToArray();

        await child.WriteAsync(Encoding.UTF8.GetBytes("{\"cmd\":\"setBulkSendPolicy\",\"id\":\"one-slot\",\"mode\":\"fanout\",\"concurrency\":1}\n"));
        await child.WaitAsync(() => WithTextField(WithTextField(child.Output, "event", "ok"), "id", "one-slot").Any());
        await Send("hold-bulk.fixture", NknBridgeChannel.Bulk, Payload(0));
        await child.WaitAsync(() => Frames().Any(f => f.PrimaryText == "entered-bulk.fixture"));
        for (int i = 1; i <= queued; i++)
            await Send("loopback.fixture", NknBridgeChannel.Bulk, Payload(i));

        byte[] control = [0xff, 0, 10];
        await Send("loopback.fixture", NknBridgeChannel.Control, control);
        await child.WriteAsync(Ping("bulk-held"));
        await child.WaitAsync(() => child.HasPong("bulk-held") && Frames().Any(f => f.Channel == NknBridgeChannel.Control));
        var held = States().Last();
        Assert.Equal(1, held.GetProperty("effectiveConcurrency").GetInt32());
        Assert.Equal(1, held.GetProperty("inFlight").GetInt32());
        Assert.Equal(size, held.GetProperty("inFlightBytes").GetInt32());
        Assert.Equal(queued, held.GetProperty("queueDepth").GetInt32());
        Assert.Equal(queued * size, held.GetProperty("queuedBytes").GetInt32());
        Assert.True(held.GetProperty("congested").GetBoolean());
        Assert.True(held.GetProperty("severe").GetBoolean());
        foreach (var boundary in new[] { 64, 192 })
            Assert.Contains(States(), s => s.GetProperty("queueDepth").GetInt32() == boundary &&
                s.GetProperty("queuedBytes").GetInt32() == boundary * size);
        var entered = Assert.Single(Frames(), f => f.Channel == NknBridgeChannel.Bulk);
        Assert.Equal("entered-bulk.fixture", entered.PrimaryText);
        Assert.True(entered.Payload.AsSpan().SequenceEqual(Payload(0)));
        var echo = Assert.Single(Frames(), f => f.Channel == NknBridgeChannel.Control);
        Assert.Equal("loopback.fixture", echo.PrimaryText);
        Assert.Equal(control, echo.Payload);

        await Send("release-bulk.fixture", NknBridgeChannel.Control, [1]);
        await child.WaitAsync(() =>
        {
            var state = States().Last();
            return state.GetProperty("queueDepth").GetInt32() == 0 && state.GetProperty("inFlight").GetInt32() == 0;
        });
        var drained = States().Last();
        Assert.Equal(0, drained.GetProperty("queuedBytes").GetInt32());
        Assert.Equal(0, drained.GetProperty("inFlightBytes").GetInt32());
        Assert.False(drained.GetProperty("congested").GetBoolean());
        Assert.False(drained.GetProperty("severe").GetBoolean());
        await child.ShutdownAsync();
        var frames = Frames();
        Assert.Equal(queued + 3, frames.Length); // SDK entry, control echo, held send and all waiting sends.
        Assert.Same(entered, frames[0]);
        Assert.Same(echo, frames[1]);
        for (int i = 0; i <= queued; i++)
        {
            var frame = frames[i + 2];
            Assert.Equal(BridgeBinaryFrameKind.Message, frame.Kind);
            Assert.Equal(NknBridgeChannel.Bulk, frame.Channel);
            Assert.Equal(i == 0 ? "hold-bulk.fixture" : "loopback.fixture", frame.PrimaryText);
            Assert.True(frame.Payload.AsSpan().SequenceEqual(Payload(i)), $"Bulk payload mismatch at position {i}.");
        }
        Assert.All(States(), s =>
        {
            var depth = s.GetProperty("queueDepth").GetInt32();
            var bytes = s.GetProperty("queuedBytes").GetInt32();
            var ageMs = s.GetProperty("oldestQueuedAgeMs").GetInt64();
            Assert.Equal(depth >= 64 || bytes >= 4 * 1024 * 1024 || ageMs >= 250, s.GetProperty("congested").GetBoolean());
            Assert.Equal(depth >= 192 || bytes >= 12 * 1024 * 1024 || ageMs >= 1000, s.GetProperty("severe").GetBoolean());
            Assert.Equal(0, s.GetProperty("clearedSinceLast").GetInt32());
        });
        Assert.Empty(child.Errors);
        Assert.Equal(0, child.CountEvent("error"));
    }

    [Theory]
    [MemberData(nameof(TranscriptChildren))]
    public async Task BulkTransient_FirstRetryPreservesPayloadAndPrecedesWaitingSend(string implementation)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true));
        byte[] held = [7], retry = [0, 13, 255], follower = [10, 128];
        Task Send(string dst, byte[] bytes, NknBridgeChannel lane = NknBridgeChannel.Bulk) =>
            child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame(dst, bytes, lane));
        JsonElement Latest() => WithTextField(child.Output, "event", "bulk_queue_state").Last();
        static bool Queue(JsonElement s, int depth, int bytes, int active, int activeBytes) =>
            s.GetProperty("queueDepth").GetInt32() == depth && s.GetProperty("queuedBytes").GetInt32() == bytes &&
            s.GetProperty("inFlight").GetInt32() == active && s.GetProperty("inFlightBytes").GetInt32() == activeBytes;

        await child.WriteAsync(Encoding.UTF8.GetBytes("{\"cmd\":\"setBulkSendPolicy\",\"id\":\"one-slot\",\"mode\":\"fanout\",\"concurrency\":1}\n"));
        await child.WaitAsync(() => WithTextField(WithTextField(child.Output, "event", "ok"), "id", "one-slot").Any());
        await Send("hold-bulk.fixture", held);
        await Send("transient-once.fixture", retry);
        await Send("loopback.fixture", follower);
        await child.WaitAsync(() => Queue(Latest(), 2, retry.Length + follower.Length, 1, held.Length));
        await Send("release-bulk.fixture", [1], NknBridgeChannel.Control);
        // No further enqueue or command wakes the retry.
        await child.WaitAsync(() => child.Transcript.Any(e => e.Frame?.PrimaryText == "loopback.fixture") &&
            Queue(Latest(), 0, 0, 0, 0));
        await child.ShutdownAsync();

        var frames = child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>().ToArray();
        Assert.Equal(new[] { "entered-bulk.fixture", "hold-bulk.fixture", "attempted-transient.fixture", "transient-once.fixture", "loopback.fixture" },
            frames.Select(f => f.PrimaryText));
        Assert.All(frames, f => Assert.Equal(NknBridgeChannel.Bulk, f.Channel));
        Assert.Equal(retry, frames[2].Payload);
        Assert.Equal(retry, frames[3].Payload);
        Assert.Equal(follower, frames[4].Payload);

        var records = child.Transcript.SkipWhile(e => e.Frame != frames[2]).TakeWhile(e => e.Frame != frames[3])
            .Where(e => e.Json.HasValue).Select(e => e.Json!.Value).ToArray();
        var backoff = Assert.Single(WithTextField(child.Output, "event", "bulk_transient_not_ready"));
        Assert.Contains(backoff, records);
        Assert.Equal(1, backoff.GetProperty("attempt").GetInt32());
        Assert.Equal(2, backoff.GetProperty("queue_depth").GetInt32());
        Assert.Equal(1, backoff.GetProperty("in_flight").GetInt32());
        Assert.Equal(100, backoff.GetProperty("backoff_ms").GetInt32());
        var states = WithTextField(records, "event", "bulk_queue_state").ToArray();
        Assert.Contains(states, s => Queue(s, 2, retry.Length + follower.Length, 0, 0));
        Assert.Contains(states, s => Queue(s, 1, follower.Length, 1, retry.Length) &&
            !s.GetProperty("transientNotReady").GetBoolean() && s.GetProperty("transientNotReadyRemainingMs").GetInt32() == 0);
        Assert.Empty(child.Errors);
        Assert.Equal(0, child.CountEvent("error"));
    }

    [Theory]
    [MemberData(nameof(TranscriptChildren))]
    public async Task BulkTransient_SuccessiveRetriesBackOffThenResetForQueuedFollower(string implementation)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true));
        const string destination = "transient-sequence.fixture";
        byte[] held = [7], first = [0, 13, 255], follower = [10, 128];
        Task Send(string dst, byte[] bytes, NknBridgeChannel lane = NknBridgeChannel.Bulk) =>
            child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame(dst, bytes, lane));
        bool LatestQueue(int depth, int queuedBytes, int active, int activeBytes)
        {
            var s = WithTextField(child.Output, "event", "bulk_queue_state").Last();
            return s.GetProperty("queueDepth").GetInt32() == depth && s.GetProperty("queuedBytes").GetInt32() == queuedBytes &&
                s.GetProperty("inFlight").GetInt32() == active && s.GetProperty("inFlightBytes").GetInt32() == activeBytes;
        }

        await child.WriteAsync(Encoding.UTF8.GetBytes("{\"cmd\":\"setBulkSendPolicy\",\"id\":\"one-slot\",\"mode\":\"fanout\",\"concurrency\":1}\n"));
        await child.WaitAsync(() => WithTextField(WithTextField(child.Output, "event", "ok"), "id", "one-slot").Any());
        await Send("hold-bulk.fixture", held);
        await Send(destination, first);
        await Send(destination, follower);
        await child.WaitAsync(() => LatestQueue(2, first.Length + follower.Length, 1, held.Length));
        await Send("release-bulk.fixture", [1], NknBridgeChannel.Control);
        await child.WaitAsync(() => child.Transcript.Any(e => e.Frame is { } f &&
            f.PrimaryText == destination && f.Payload.AsSpan().SequenceEqual(follower)) && LatestQueue(0, 0, 0, 0));
        await child.ShutdownAsync();

        static void Frame(BridgeBinaryFrame? frame, string source, byte[] expected)
        {
            Assert.NotNull(frame);
            Assert.Equal(NknBridgeChannel.Bulk, frame.Channel);
            Assert.Equal(source, frame.PrimaryText);
            Assert.Equal(expected, frame.Payload);
        }
        static void Backoff(JsonElement? json, int attempt, int delay, int depth)
        {
            Assert.True(json.HasValue);
            Assert.Equal(attempt, json.Value.GetProperty("attempt").GetInt32());
            Assert.Equal(delay, json.Value.GetProperty("backoff_ms").GetInt32());
            Assert.Equal(depth, json.Value.GetProperty("queue_depth").GetInt32());
            Assert.Equal(1, json.Value.GetProperty("in_flight").GetInt32());
        }
        var evidence = child.Transcript.Where(e => e.Frame is not null ||
            (e.Json is { } j && j.TryGetProperty("event", out var name) && name.ValueEquals("bulk_transient_not_ready")));
        Assert.Collection(evidence,
            e => Frame(e.Frame, "entered-bulk.fixture", held),
            e => Frame(e.Frame, "hold-bulk.fixture", held),
            e => Frame(e.Frame, "attempted-transient.fixture", first),
            e => Backoff(e.Json, 1, 100, 2),
            e => Frame(e.Frame, "attempted-transient.fixture", first),
            e => Backoff(e.Json, 2, 200, 2),
            e => Frame(e.Frame, destination, first),
            e => Frame(e.Frame, "attempted-transient.fixture", follower),
            e => Backoff(e.Json, 1, 100, 1),
            e => Frame(e.Frame, destination, follower));
        Assert.Empty(child.Errors);
        Assert.Equal(0, child.CountEvent("error"));
    }

    [Theory]
    [MemberData(nameof(TranscriptChildren))]
    public async Task BulkTransient_CappedRetriesExhaustOneItemAndPreserveFollower(string implementation)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true));
        byte[] held = [7], exhausted = [0, 13, 255], follower = [10, 128];
        Task Send(string dst, byte[] bytes, NknBridgeChannel lane = NknBridgeChannel.Bulk) =>
            child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame(dst, bytes, lane));
        bool LatestQueue(int depth, int bytes, int active, int activeBytes)
        {
            var s = WithTextField(child.Output, "event", "bulk_queue_state").Last();
            return s.GetProperty("queueDepth").GetInt32() == depth && s.GetProperty("queuedBytes").GetInt32() == bytes &&
                s.GetProperty("inFlight").GetInt32() == active && s.GetProperty("inFlightBytes").GetInt32() == activeBytes;
        }
        var summaries = WithTextField(child.Output, "event", "bridge_bulk_send_summary");
        int SummaryTotal(string field) => summaries.Sum(s => s.GetProperty(field).GetInt32());

        await child.WriteAsync(Encoding.UTF8.GetBytes("{\"cmd\":\"setBulkSendPolicy\",\"id\":\"one-slot\",\"mode\":\"fanout\",\"concurrency\":1}\n"));
        await child.WaitAsync(() => WithTextField(WithTextField(child.Output, "event", "ok"), "id", "one-slot").Any());
        await Send("hold-bulk.fixture", held);
        await Send("transient-always.fixture", exhausted);
        await Send("transient-once.fixture", follower);
        await child.WaitAsync(() => LatestQueue(2, exhausted.Length + follower.Length, 1, held.Length));
        await child.WaitAsync(() => SummaryTotal("frames_enqueued") == 3);
        AssertBulkSummaryQueue(summaries.Last(), 2, exhausted.Length + follower.Length, 1, held.Length);
        await Send("release-bulk.fixture", [1], NknBridgeChannel.Control);
        // Real child timers: the scheduled delays for these two items total 23.2 s.
        await child.WaitAsync(() => child.Transcript.Any(e => e.Frame?.PrimaryText == "transient-once.fixture") &&
            LatestQueue(0, 0, 0, 0), TimeSpan.FromSeconds(45));
        await child.WaitAsync(() => SummaryTotal("frames_sent") >= 2);
        AssertBulkSummaryQueue(summaries.Last(), 0, 0, 0, 0);
        await child.ShutdownAsync();

        using var evidence = child.Transcript.Where(e => e.Frame is not null ||
            (e.Json is { } j && j.TryGetProperty("event", out var name) && name.ValueEquals("bulk_transient_not_ready"))).GetEnumerator();
        void Frame(string source, byte[] bytes)
        {
            Assert.True(evidence.MoveNext());
            var f = Assert.IsType<BridgeBinaryFrame>(evidence.Current.Frame);
            Assert.Equal(NknBridgeChannel.Bulk, f.Channel);
            Assert.Equal(source, f.PrimaryText);
            Assert.Equal(bytes, f.Payload);
        }
        void Backoff(int attempt, int delay, int depth)
        {
            Assert.True(evidence.MoveNext());
            var s = Assert.IsType<JsonElement>(evidence.Current.Json);
            Assert.Equal(attempt, s.GetProperty("attempt").GetInt32());
            Assert.Equal(delay, s.GetProperty("backoff_ms").GetInt32());
            Assert.Equal(depth, s.GetProperty("queue_depth").GetInt32());
            Assert.Equal(1, s.GetProperty("in_flight").GetInt32());
        }
        Frame("entered-bulk.fixture", held);
        Frame("hold-bulk.fixture", held);
        for (int attempt = 1; attempt <= 32; attempt++)
        {
            Frame("attempted-exhaustion.fixture", exhausted);
            Backoff(attempt, attempt switch { 1 => 100, 2 => 200, 3 => 400, _ => 750 }, 2);
        }
        Frame("attempted-exhaustion.fixture", exhausted); // 33rd SDK entry; no 33rd retry.
        Frame("attempted-transient.fixture", follower);
        Backoff(1, 750, 1); // A new item's attempt count resets; exhaustion is not a successful send.
        Frame("transient-once.fixture", follower);
        Assert.False(evidence.MoveNext());
        Assert.EndsWith(implementation == "node"
            ? "Bulk queue send failed: Client not ready."
            : "Bulk queue send failed: send rejected.", Assert.Single(child.Errors));
        Assert.Equal(0, child.CountEvent("error"));
        Assert.Equal(3, SummaryTotal("frames_enqueued"));
        Assert.Equal(2, SummaryTotal("frames_sent"));
        Assert.Equal(1, SummaryTotal("send_failures"));
        Assert.Equal(held.Length + exhausted.Length + follower.Length, SummaryTotal("payload_bytes_enqueued"));
        Assert.Equal(held.Length + follower.Length, SummaryTotal("payload_bytes_sent"));
    }

    [Fact]
    public async Task NodeBulkTransient_OverlappingSuccessAdmitsRetryBeforeFollowerAndOldTimerDoesNotResend()
    {
        await using var child = await FramingChild.StartAsync(NodeReference(receiveFixture: true, retryClock: true));
        byte[] retry = [0, 13, 255], success = [7], follower = [10, 128];
        Task Send(string dst, byte[] data, NknBridgeChannel lane = NknBridgeChannel.Bulk) =>
            child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame(dst, data, lane));
        Task Control(string dst) => Send(dst, [1], NknBridgeChannel.Control);
        JsonElement[] States() => WithTextField(child.Output, "event", "bulk_queue_state").ToArray();
        bool Queue(int depth, int bytes, int active, int activeBytes, int remaining)
        {
            var s = States().Last();
            return s.GetProperty("queueDepth").GetInt32() == depth && s.GetProperty("queuedBytes").GetInt32() == bytes &&
                s.GetProperty("inFlight").GetInt32() == active && s.GetProperty("inFlightBytes").GetInt32() == activeBytes &&
                s.GetProperty("transientNotReady").GetBoolean() == (remaining > 0) &&
                s.GetProperty("transientNotReadyRemainingMs").GetInt32() == remaining;
        }

        await child.WriteAsync(Encoding.UTF8.GetBytes("{\"cmd\":\"setBulkSendPolicy\",\"id\":\"two-slots\",\"mode\":\"fanout\",\"concurrency\":2}\n"));
        await child.WaitAsync(() => WithTextField(WithTextField(child.Output, "event", "ok"), "id", "two-slots").Any());
        await Send("hold-bulk-1.fixture", retry);
        await Send("hold-bulk-2.fixture", success);
        await Send("hold-bulk-3.fixture", follower);
        await child.WaitAsync(() => Queue(1, follower.Length, 2, retry.Length + success.Length, 0));
        await Control("not-ready-bulk-1.fixture");
        await child.WaitAsync(() => Queue(2, retry.Length + follower.Length, 1, success.Length, 100));
        var backoff = Assert.Single(WithTextField(child.Output, "event", "bulk_transient_not_ready"));
        Assert.Equal(1, backoff.GetProperty("attempt").GetInt32());
        Assert.Equal(100, backoff.GetProperty("backoff_ms").GetInt32());
        Assert.Equal(2, backoff.GetProperty("queue_depth").GetInt32());
        Assert.Equal(2, backoff.GetProperty("in_flight").GetInt32());

        await Control("release-bulk-2.fixture");
        await child.WaitAsync(() => child.Transcript.Any(e => e.Frame?.PrimaryText == "entered-bulk-3.fixture") &&
            Queue(0, 0, 2, retry.Length + follower.Length, 0));
        var beforeTimer = States().Length;
        await child.TickRetryClockAsync(99);
        Assert.Equal(beforeTimer, States().Length);
        await child.TickRetryClockAsync(1);
        Assert.Equal(beforeTimer + 1, States().Length); // The still-pending timer published its snapshot.
        Assert.True(Queue(0, 0, 2, retry.Length + follower.Length, 0));
        await Control("release-bulk-1.fixture");
        await child.WaitAsync(() => Queue(0, 0, 1, follower.Length, 0));
        await Control("release-bulk-3.fixture");
        await child.WaitAsync(() => Queue(0, 0, 0, 0, 0));
        await child.ShutdownAsync();

        var frames = child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>()
            .Where(f => f.Channel == NknBridgeChannel.Bulk).ToArray();
        Assert.Equal(new[] { "entered-bulk-1.fixture", "entered-bulk-2.fixture", "hold-bulk-2.fixture",
            "entered-bulk-1.fixture", "entered-bulk-3.fixture", "hold-bulk-1.fixture", "hold-bulk-3.fixture" },
            frames.Select(f => f.PrimaryText));
        byte[][] expected = [retry, success, success, retry, follower, retry, follower];
        for (int i = 0; i < frames.Length; i++) Assert.Equal(expected[i], frames[i].Payload);
        Assert.Single(WithTextField(child.Output, "event", "bulk_transient_not_ready"));
        Assert.Empty(child.Errors);
        Assert.Equal(0, child.CountEvent("error"));
    }

    [Fact]
    public async Task NodeBulkTransient_TwoRejectionsExtendBackoffAndRetryLastRejectedFirst()
    {
        await using var child = await FramingChild.StartAsync(NodeReference(receiveFixture: true, retryClock: true));
        Task Send(string dst, byte value, NknBridgeChannel lane) =>
            child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame(dst, [value], lane));
        Task Control(string dst) => Send(dst, 1, NknBridgeChannel.Control);
        JsonElement[] States() => WithTextField(child.Output, "event", "bulk_queue_state").ToArray();
        BridgeBinaryFrame[] BulkFrames() => child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>()
            .Where(f => f.Channel == NknBridgeChannel.Bulk).ToArray();
        // Each of the two SDK payloads is one byte.
        static (int, int, int, int, bool, int) State(JsonElement s) =>
            (s.GetProperty("queueDepth").GetInt32(), s.GetProperty("queuedBytes").GetInt32(),
             s.GetProperty("inFlight").GetInt32(), s.GetProperty("inFlightBytes").GetInt32(),
             s.GetProperty("transientNotReady").GetBoolean(), s.GetProperty("transientNotReadyRemainingMs").GetInt32());

        await child.WriteAsync(Encoding.UTF8.GetBytes("{\"cmd\":\"setBulkSendPolicy\",\"id\":\"two-slots\",\"mode\":\"fanout\",\"concurrency\":2}\n"));
        await child.WaitAsync(() => WithTextField(WithTextField(child.Output, "event", "ok"), "id", "two-slots").Any());
        await Send("hold-bulk-1.fixture", 1, NknBridgeChannel.Bulk);
        await Send("hold-bulk-2.fixture", 2, NknBridgeChannel.Bulk);
        await child.WaitAsync(() => BulkFrames().Length == 2);
        await Control("not-ready-bulk-1.fixture");
        await child.WaitAsync(() => State(States().Last()) == (1, 1, 1, 1, true, 100));
        await child.TickRetryClockAsync(50);
        await Control("not-ready-bulk-2.fixture");
        await child.WaitAsync(() => State(States().Last()) == (2, 2, 0, 0, true, 200));
        await child.TickRetryClockAsync(49); // t=99: fence the records from both rejections.
        var beforeWake = States().Length;
        await child.TickRetryClockAsync(1); // t=100: original timer fires, extended hold still has 150 ms.
        Assert.Equal(new[] { (2, 2, 0, 0, true, 150), (2, 2, 0, 0, true, 150) },
            States().Skip(beforeWake).Select(State));
        await child.TickRetryClockAsync(149); // t=249: neither payload has retried.
        Assert.Equal(beforeWake + 2, States().Length);
        Assert.Equal(new[] { "entered-bulk-1.fixture", "entered-bulk-2.fixture" }, BulkFrames().Select(f => f.PrimaryText));
        await child.TickRetryClockAsync(1); // t=250: the most recently rejected payload was requeued at the front.
        Assert.Equal(new[] { (2, 2, 0, 0, false, 0), (1, 1, 1, 1, false, 0), (0, 0, 2, 2, false, 0) },
            States().Skip(beforeWake + 2).Select(State));
        Assert.Equal(new[] { "entered-bulk-2.fixture", "entered-bulk-1.fixture" }, BulkFrames().Skip(2).Select(f => f.PrimaryText));
        await Control("release-bulk-2.fixture");
        await child.WaitAsync(() => State(States().Last()) == (0, 0, 1, 1, false, 0));
        await Control("release-bulk-1.fixture");
        await child.WaitAsync(() => State(States().Last()) == (0, 0, 0, 0, false, 0));
        await child.ShutdownAsync();

        Assert.Equal(new[] { (1, 100, 1, 2), (1, 200, 2, 1) }, WithTextField(child.Output, "event", "bulk_transient_not_ready")
            .Select(r => (r.GetProperty("attempt").GetInt32(), r.GetProperty("backoff_ms").GetInt32(),
                r.GetProperty("queue_depth").GetInt32(), r.GetProperty("in_flight").GetInt32())));
        var frames = BulkFrames();
        Assert.Equal(new[] { "entered-bulk-1.fixture", "entered-bulk-2.fixture", "entered-bulk-2.fixture",
            "entered-bulk-1.fixture", "hold-bulk-2.fixture", "hold-bulk-1.fixture" }, frames.Select(f => f.PrimaryText));
        Assert.Equal(new byte[] { 1, 2, 2, 1, 2, 1 }, frames.Select(f => Assert.Single(f.Payload)));
        Assert.Empty(child.Errors);
        Assert.Equal(0, child.CountEvent("error"));
    }

    [Theory]
    [MemberData(nameof(TranscriptChildren))]
    public async Task BulkDefault_FourHeldBeforePongThenFifthRefillsOneFreedSlot(string implementation)
    {
        var info = TranscriptStart(implementation, receiveFixture: true);
        info.Environment.Remove("NLINK_NKN_BULK_SEND_MODE");
        await using var child = await FramingChild.StartAsync(info); // Plain connect; no policy command.
        await ExerciseHeldBulkFanoutAsync(child, 4);
        await child.ShutdownAsync();
        AssertBulkFanoutTotals(child.Output, 5, 15);
        Assert.Equal(2 * 5, child.Transcript.Count(e => e.Frame is not null)); // One SDK entry and one echo per frame, including shutdown.
        Assert.Empty(WithTextField(child.Output, "cmd", "setBulkSendPolicy"));
    }

    [Theory]
    [MemberData(nameof(TranscriptChildren))]
    public async Task BulkConnectConcurrency_TwoSlotsThenPlainReconnectUsesFour(string implementation)
    {
        var info = TranscriptStart(implementation, receiveFixture: true);
        info.Environment.Remove("NLINK_NKN_BULK_SEND_MODE");
        await using var child = await FramingChild.StartAsync(info, connect: false);
        await child.WriteAsync(Encoding.UTF8.GetBytes("""{"cmd":"connect","connectId":"limited","identifier":"framing-regression","bulkSendConcurrency":2}""" + "\n"));
        await child.WaitAsync(() => WithTextField(WithTextField(child.Output, "event", "ready"), "connectId", "limited").Any());
        await ExerciseHeldBulkFanoutAsync(child, 2);

        await child.WriteAsync(Encoding.UTF8.GetBytes("""{"cmd":"connect","connectId":"plain","identifier":"framing-regression"}""" + "\n"));
        await child.WaitAsync(() => WithTextField(WithTextField(child.Output, "event", "ready"), "connectId", "plain").Any());
        await ExerciseHeldBulkFanoutAsync(child, 4);
        await child.ShutdownAsync();
        AssertBulkFanoutTotals(child.Output, 8, 21);
        Assert.Equal(2 * 8, child.Transcript.Count(e => e.Frame is not null));
        Assert.Empty(WithTextField(child.Output, "cmd", "setBulkSendPolicy"));
    }

    private static async Task ExerciseHeldBulkFanoutAsync(FramingChild child, int slots)
    {
        int offset = child.Transcript.Count;
        string[] keys = Enumerable.Range(1, slots).Select(i => $"bulk-{i}").Append("bulk").ToArray();
        byte[][] allPayloads = [[1], [2, 0], [3, 10, 255], [4, 128, 0, 13], [5, 0, 255, 10, 13]];
        var payloads = allPayloads[..keys.Length];
        int heldBytes = payloads[..slots].Sum(p => p.Length);
        IEnumerable<JsonElement> Records() => child.Transcript.Skip(offset).Where(e => e.Json.HasValue).Select(e => e.Json!.Value);
        Task Release(int i) => child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame($"release-{keys[i]}.fixture", [1], NknBridgeChannel.Control));
        IEnumerable<JsonElement> States() => WithTextField(Records(), "event", "bulk_queue_state");
        IEnumerable<BridgeBinaryFrame> Frames() => child.Transcript.Skip(offset).Select(e => e.Frame).OfType<BridgeBinaryFrame>();
        bool QueueIs(int active, int bytes, int depth, int queuedBytes)
        {
            var state = States().LastOrDefault();
            return state.ValueKind == JsonValueKind.Object && state.GetProperty("inFlight").GetInt32() == active &&
                state.GetProperty("inFlightBytes").GetInt32() == bytes && state.GetProperty("queueDepth").GetInt32() == depth &&
                state.GetProperty("queuedBytes").GetInt32() == queuedBytes;
        }
        void CheckCalls(int entered, params int[] released)
        {
            var frames = Frames().ToArray();
            Assert.Equal(entered + released.Length, frames.Length);
            Assert.All(frames, f => Assert.Equal(NknBridgeChannel.Bulk, f.Channel));
            Assert.Equal(keys.Take(entered).Select(k => $"entered-{k}.fixture"),
                frames.Where(f => f.PrimaryText.StartsWith("entered-", StringComparison.Ordinal)).Select(f => f.PrimaryText));
            for (int i = 0; i < entered; i++)
                Assert.Equal(payloads[i], Assert.Single(frames, f => f.PrimaryText == $"entered-{keys[i]}.fixture").Payload);
            foreach (int i in released)
                Assert.Equal(payloads[i], Assert.Single(frames, f => f.PrimaryText == $"hold-{keys[i]}.fixture").Payload);
        }

        await child.WriteAsync(keys.SelectMany((k, i) =>
            BridgeBinaryProtocol.BuildSendFrame($"hold-{k}.fixture", payloads[i], NknBridgeChannel.Bulk)).ToArray());
        await child.WaitAsync(() => QueueIs(slots, heldBytes, 1, payloads[^1].Length) && Frames().Count() >= slots);
        string pingId = $"held-{slots}";
        await child.WriteAsync(Ping(pingId));
        await child.WaitAsync(() => child.HasPong(pingId));
        CheckCalls(slots);
        await Release(1);
        await child.WaitAsync(() => QueueIs(slots, heldBytes - payloads[1].Length + payloads[^1].Length, 0, 0) && Frames().Count() >= keys.Length + 1);
        CheckCalls(keys.Length, 1); // Only the second original frame was released.

        var indices = Enumerable.Range(0, keys.Length).ToArray();
        foreach (int i in indices.Where(i => i != 1)) await Release(i);
        var summaries = WithTextField(Records(), "event", "bridge_bulk_send_summary");
        await child.WaitAsync(() => QueueIs(0, 0, 0, 0) && summaries.Sum(s => s.GetProperty("frames_sent").GetInt32()) >= keys.Length);
        CheckCalls(keys.Length, indices);
        Assert.All(States(), s => {
            Assert.Equal(slots, s.GetProperty("configuredConcurrency").GetInt32());
            Assert.Equal(slots, s.GetProperty("effectiveConcurrency").GetInt32());
            Assert.InRange(s.GetProperty("inFlight").GetInt32(), 0, slots);
        });
        Assert.All(summaries.Where(s => s.GetProperty("frames_sent").GetInt32() > 0), s => {
            Assert.Equal("fanout", s.GetProperty("send_mode").GetString());
            Assert.Equal(slots, s.GetProperty("configured_concurrency").GetInt32());
        });
        AssertBulkFanoutTotals(Records(), keys.Length, heldBytes + payloads[^1].Length);
    }

    private static void AssertBulkFanoutTotals(IEnumerable<JsonElement> records, int frames, int bytes)
    {
        var summaries = WithTextField(records, "event", "bridge_bulk_send_summary");
        int Total(string field) => summaries.Sum(s => s.GetProperty(field).GetInt32());
        foreach (var field in new[] { "frames_enqueued", "frames_sent", "send_mode_fanout_frames" }) Assert.Equal(frames, Total(field));
        foreach (var field in new[] { "payload_bytes_enqueued", "payload_bytes_sent" }) Assert.Equal(bytes, Total(field));
        foreach (var field in new[] { "send_mode_fallback_frames", "send_failures" }) Assert.Equal(0, Total(field));
    }

    public static IEnumerable<object[]> BulkTwoCases() =>
        from child in TranscriptChildren()
        from value in new[] { 1, 2 }
        select new object[] { child[0], value };

    [Theory]
    [MemberData(nameof(BulkTwoCases))]
    public async Task BulkFanout_TwoHeldSlots_RefillsOldestWaitingSendAndKeepsControlResponsive(string implementation, int releaseFirst)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true));
        byte[][] payloads = [[0], [0xff, 10], [3, 0, 13], [4, 128, 0, 10]];
        Task Send(string dst, NknBridgeChannel lane, byte[] bytes) =>
            child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame(dst, bytes, lane));
        Task Hold(int id) => Send($"hold-bulk-{id}.fixture", NknBridgeChannel.Bulk, payloads[id - 1]);
        Task Release(int id) => Send($"release-bulk-{id}.fixture", NknBridgeChannel.Control, [1]);
        IEnumerable<JsonElement> States() => WithTextField(child.Output, "event", "bulk_queue_state");
        IEnumerable<BridgeBinaryFrame> Frames() => child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>();

        async Task Check(int[] started, int[] finished, int[] waiting)
        {
            var active = started.Except(finished).ToArray();
            int Size(int[] ids) => ids.Sum(id => payloads[id - 1].Length);
            var expected = started.Select(id => (src: $"entered-bulk-{id}.fixture", id))
                .Concat(finished.Select(id => (src: $"hold-bulk-{id}.fixture", id)))
                .OrderBy(x => x.src, StringComparer.Ordinal).ToArray();
            await child.WaitAsync(() =>
            {
                var state = States().Last();
                return state.GetProperty("inFlight").GetInt32() == active.Length &&
                       state.GetProperty("inFlightBytes").GetInt32() == Size(active) &&
                       state.GetProperty("queueDepth").GetInt32() == waiting.Length &&
                       state.GetProperty("queuedBytes").GetInt32() == Size(waiting) &&
                       Frames().Count(f => f.Channel == NknBridgeChannel.Bulk) >= expected.Length;
            });
            var bulk = Frames().Where(f => f.Channel == NknBridgeChannel.Bulk).ToArray();
            Assert.Equal(started.Select(id => $"entered-bulk-{id}.fixture"),
                bulk.Where(f => f.PrimaryText.StartsWith("entered-", StringComparison.Ordinal)).Select(f => f.PrimaryText));
            var actual = bulk.OrderBy(f => f.PrimaryText, StringComparer.Ordinal).ToArray();
            Assert.Equal(expected.Select(x => x.src), actual.Select(f => f.PrimaryText));
            for (int i = 0; i < expected.Length; i++)
                Assert.Equal(payloads[expected[i].id - 1], actual[i].Payload);
        }

        await child.WriteAsync(Encoding.UTF8.GetBytes("{\"cmd\":\"setBulkSendPolicy\",\"id\":\"two-slots\",\"mode\":\"fanout\",\"concurrency\":2}\n"));
        await child.WaitAsync(() => WithTextField(WithTextField(child.Output, "event", "ok"), "id", "two-slots").Any());
        Assert.Equal(2, States().Last().GetProperty("configuredConcurrency").GetInt32());
        Assert.Equal(2, States().Last().GetProperty("effectiveConcurrency").GetInt32());
        foreach (int id in new[] { 1, 2, 3, 4 }) await Hold(id);
        await Check([1, 2], [], [3, 4]);

        byte[] control = [0, 10, 0xff];
        await Send("loopback.fixture", NknBridgeChannel.Control, control);
        await child.WriteAsync(Ping("two-held"));
        await child.WaitAsync(() => child.HasPong("two-held") && Frames().Any(f => f.Channel == NknBridgeChannel.Control));
        var echo = Assert.Single(Frames(), f => f.Channel == NknBridgeChannel.Control);
        Assert.Equal("loopback.fixture", echo.PrimaryText);
        Assert.Equal(control, echo.Payload);

        // Keep the other original send held through both refills. Completion order is controlled by releases.
        int last = 3 - releaseFirst;
        await Release(releaseFirst);
        await Check([1, 2, 3], [releaseFirst], [4]);
        await Release(3);
        await Check([1, 2, 3, 4], [releaseFirst, 3], []);
        await Release(4);
        await Check([1, 2, 3, 4], [releaseFirst, 3, 4], []);
        await Release(last);
        await Check([1, 2, 3, 4], [releaseFirst, 3, 4, last], []);
        await child.ShutdownAsync();
        Assert.Equal(9, Frames().Count()); // Four SDK entries, four completions and one control echo.
        Assert.All(Frames(), f => Assert.Equal(BridgeBinaryFrameKind.Message, f.Kind));
        Assert.All(States(), s =>
        {
            Assert.InRange(s.GetProperty("inFlight").GetInt32(), 0, 2);
            Assert.Equal(0, s.GetProperty("clearedSinceLast").GetInt32());
        });
        Assert.Equal(0, child.CountEvent("error"));
        Assert.Empty(child.Errors);
    }

    [Theory]
    [MemberData(nameof(TranscriptChildren))]
    public async Task BulkFanout_SameHeldDestination_FirstPayloadWins(string implementation)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true));
        await child.WriteAsync(Encoding.UTF8.GetBytes("{\"cmd\":\"setBulkSendPolicy\",\"id\":\"fifo\",\"mode\":\"fanout\",\"concurrency\":2}\n"));
        await child.WaitAsync(() => WithTextField(WithTextField(child.Output, "event", "ok"), "id", "fifo").Any());
        byte[] first = [0xff, 13], second = [0, 10, 128];
        byte[] Hold(byte[] payload) => BridgeBinaryProtocol.BuildSendFrame("hold-bulk-1.fixture", payload, NknBridgeChannel.Bulk);
        byte[] pair = [.. Hold(first), .. Hold(second)];
        await child.WriteAsync(pair);
        await child.WaitAsync(() => !child.Errors.IsEmpty && child.Transcript.Any(e => e.Frame?.PrimaryText == "entered-bulk-1.fixture"));
        var entry = Assert.Single(child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>());
        Assert.Equal(first, entry.Payload);
        await child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame("release-bulk-1.fixture", [1], NknBridgeChannel.Control));
        await child.WaitAsync(() => child.Transcript.Any(e => e.Frame?.PrimaryText == "hold-bulk-1.fixture") &&
            WithTextField(child.Output, "event", "bulk_queue_state").Last().GetProperty("inFlight").GetInt32() == 0);
        await child.ShutdownAsync();
        var frames = child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>().ToArray();
        Assert.Equal(new[] { "entered-bulk-1.fixture", "hold-bulk-1.fixture" }, frames.Select(f => f.PrimaryText));
        Assert.All(frames, f => { Assert.Equal(NknBridgeChannel.Bulk, f.Channel); Assert.Equal(first, f.Payload); });
        Assert.Contains("Bulk queue send failed:", Assert.Single(child.Errors));
        Assert.Equal(0, child.CountEvent("error"));
    }

    [Theory]
    [MemberData(nameof(TranscriptChildren))]
    public async Task BulkEntry_CoalescedReleaseDoesNotOvertakeHold(string implementation)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true));
        byte[] payload = [0, 10, 0xff];
        byte[] commands = [
            .. Encoding.UTF8.GetBytes("{\"cmd\":\"setBulkSendPolicy\",\"id\":\"policy\",\"mode\":\"fanout\",\"concurrency\":2}\n"),
            .. BridgeBinaryProtocol.BuildSendFrame("hold-bulk-1.fixture", payload, NknBridgeChannel.Bulk),
            .. BridgeBinaryProtocol.BuildSendFrame("release-bulk-1.fixture", [1], NknBridgeChannel.Control),
            .. Ping("released")];
        await child.WriteAsync(commands);
        await child.WaitAsync(() => child.HasPong("released") && (!child.Errors.IsEmpty ||
            child.Transcript.Any(e => e.Frame?.PrimaryText == "hold-bulk-1.fixture")));
        await child.ShutdownAsync();
        Assert.Empty(child.Errors);
        var frames = child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>().ToArray();
        Assert.Equal(new[] { "entered-bulk-1.fixture", "hold-bulk-1.fixture" }, frames.Select(f => f.PrimaryText));
        Assert.All(frames, f => { Assert.Equal(NknBridgeChannel.Bulk, f.Channel); Assert.Equal(payload, f.Payload); });
        Assert.Equal(0, child.CountEvent("error"));
    }

    public static IEnumerable<object[]> BulkReleaseBeforeReconnectCases() =>
        from child in TranscriptChildren()
        from releaseFirst in new[] { false, true }
        select new object[] { child[0], releaseFirst };

    [Theory]
    [MemberData(nameof(BulkReleaseBeforeReconnectCases))]
    public async Task BulkEntry_CoalescedReconnectRetiresAnEnteredHold(string implementation, bool releaseFirst)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true));
        byte[] first = [13, 128], unrelated = [10, 0xff], survivor = [42];
        byte[] releaseWithOtherHold = releaseFirst ? [
            .. BridgeBinaryProtocol.BuildSendFrame("hold-bulk-2.fixture", unrelated, NknBridgeChannel.Bulk),
            .. BridgeBinaryProtocol.BuildSendFrame("release-bulk-1.fixture", [1], NknBridgeChannel.Control)] : [];
        byte[] commands = [
            .. Encoding.UTF8.GetBytes("{\"cmd\":\"setBulkSendPolicy\",\"id\":\"policy\",\"mode\":\"fanout\",\"concurrency\":2}\n"),
            .. BridgeBinaryProtocol.BuildSendFrame("hold-bulk-1.fixture", first, NknBridgeChannel.Bulk),
            .. releaseWithOtherHold,
            .. Encoding.UTF8.GetBytes("{\"cmd\":\"connect\",\"id\":\"replacement\",\"connectId\":\"attempt-1\",\"identifier\":\"framing-regression\"}\n")];
        await child.WriteAsync(commands);
        await child.WaitAsync(() => child.CountEvent("ready") == 2);
        var transcript = child.Transcript.ToArray();
        int entered = Array.FindIndex(transcript, e => e.Frame?.PrimaryText == "entered-bulk-1.fixture");
        int ack = Array.FindIndex(transcript, e => e.Json is { } json &&
            json.TryGetProperty("event", out var ev) && ev.ValueEquals("ok") &&
            json.TryGetProperty("id", out var id) && id.ValueEquals("replacement"));
        Assert.True(entered >= 0 && ack > entered, "The retired send must enter before the replacement ACK.");
        if (releaseFirst)
        {
            int echo = Array.FindIndex(transcript, e => e.Frame?.PrimaryText == "hold-bulk-1.fixture");
            Assert.True(entered < echo && echo < ack, "The released echo must be published before the replacement ACK.");
        }
        // No successor payload yet: these totals belong only to the retired queue.
        int Total(string field) => WithTextField(child.Output, "event", "bridge_bulk_send_summary")
            .Sum(s => s.GetProperty(field).GetInt32());
        int enqueued = releaseFirst ? 2 : 1, sent = releaseFirst ? 1 : 0;
        await child.WaitAsync(() => Total("frames_enqueued") >= enqueued && Total("frames_sent") >= sent &&
            (implementation != "node" || Total("send_failures") >= 1));
        Assert.Equal(enqueued, Total("frames_enqueued"));
        Assert.Equal(sent, Total("frames_sent"));
        Assert.Equal(sent, Total("send_mode_fanout_frames"));
        Assert.Equal(0, Total("send_mode_round_robin_frames"));
        Assert.Equal(0, Total("send_mode_fallback_frames"));
        await child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame("loopback.fixture", survivor, NknBridgeChannel.Bulk));
        await child.WaitAsync(() => child.Transcript.Any(e => e.Frame?.PrimaryText == "loopback.fixture"));
        await child.ShutdownAsync();
        var frames = child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>().ToArray();
        Assert.Equal(releaseFirst
            ? new[] { "entered-bulk-1.fixture", "entered-bulk-2.fixture", "hold-bulk-1.fixture", "loopback.fixture" }
            : new[] { "entered-bulk-1.fixture", "loopback.fixture" }, frames.Select(f => f.PrimaryText));
        Assert.Equal(first, frames[0].Payload);
        if (releaseFirst)
        {
            Assert.Equal(unrelated, frames[1].Payload);
            Assert.Equal(first, frames[2].Payload);
        }
        Assert.Equal(survivor, frames[^1].Payload);
        Assert.All(frames, f => Assert.Equal(NknBridgeChannel.Bulk, f.Channel));
        if (implementation == "node")
            Assert.EndsWith("Bulk queue send failed: fixture bulk lane closed", Assert.Single(child.Errors));
        else
            Assert.Empty(child.Errors);
        Assert.Equal(0, child.CountEvent("error"));
    }

    [Theory]
    [MemberData(nameof(TranscriptChildren))]
    public async Task BulkPolicy_ChangingSlotsPreservesHeldAndWaitingSends(string implementation)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true));
        Task Send(string action, int id, NknBridgeChannel lane) => child.WriteAsync(
            BridgeBinaryProtocol.BuildSendFrame($"{action}-bulk-{id}.fixture", [(byte)id], lane));
        async Task Policy(int slots, string id)
        {
            await child.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { cmd = "setBulkSendPolicy", mode = "fanout", concurrency = slots, id }) + "\n"));
            await child.WaitAsync(() => WithTextField(WithTextField(child.Output, "event", "ok"), "id", id).Any());
        }
        async Task Check(int slots, int active, int queued, params string[] observed)
        {
            await child.WaitAsync(() =>
            {
                var state = WithTextField(child.Output, "event", "bulk_queue_state").Last();
                return state.GetProperty("effectiveConcurrency").GetInt32() == slots &&
                    state.GetProperty("inFlight").GetInt32() == active && state.GetProperty("queueDepth").GetInt32() == queued &&
                    child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>().Count() >= observed.Length;
            });
            Assert.Equal(observed.Select(s => s + ".fixture"),
                child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>().Select(f => f.PrimaryText));
        }
        await Policy(1, "one");
        await Send("hold", 1, NknBridgeChannel.Bulk);
        await Send("hold", 2, NknBridgeChannel.Bulk);
        await Check(1, 1, 1, "entered-bulk-1");
        await Policy(2, "increase");
        await Check(2, 1, 1, "entered-bulk-1"); // The policy ACK is not a drain wake.
        await Send("hold", 3, NknBridgeChannel.Bulk);
        await Check(2, 2, 1, "entered-bulk-1", "entered-bulk-2");
        await Policy(1, "reduce");
        await Send("release", 1, NknBridgeChannel.Control);
        await Check(1, 1, 1, "entered-bulk-1", "entered-bulk-2", "hold-bulk-1");
        await Send("release", 2, NknBridgeChannel.Control);
        await Check(1, 1, 0, "entered-bulk-1", "entered-bulk-2", "hold-bulk-1", "hold-bulk-2", "entered-bulk-3");
        await Send("release", 3, NknBridgeChannel.Control);
        await Check(1, 0, 0, "entered-bulk-1", "entered-bulk-2", "hold-bulk-1", "hold-bulk-2", "entered-bulk-3", "hold-bulk-3");
        await child.ShutdownAsync();
        Assert.Empty(child.Errors);
        Assert.Equal(0, child.CountEvent("error"));
    }

    [Theory]
    [MemberData(nameof(BulkTwoCases))]
    public async Task BulkReconnect_ReportsHeldBytesAtClearThenIdleWithoutRecounting(string implementation, int slots)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true));
        Task Send(string dst, NknBridgeChannel lane, byte[] payload) =>
            child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame(dst, payload, lane));
        IEnumerable<BridgeBinaryFrame> Frames() => child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>();
        async Task EnableQueue(string id)
        {
            await child.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { cmd = "setBulkSendPolicy", id, mode = "fanout", concurrency = slots }) + "\n"));
            await child.WaitAsync(() => WithTextField(WithTextField(child.Output, "event", "ok"), "id", id).Any());
        }

        await EnableQueue("old-policy");
        byte[] held = [0xff, 10, 0];
        await Send("hold-bulk.fixture", NknBridgeChannel.Bulk, held);
        await child.WaitAsync(() => Frames().Any(f => f.PrimaryText == "entered-bulk.fixture"));
        byte[] second = [13, 128];
        if (slots == 2)
        {
            await Send("hold-bulk-2.fixture", NknBridgeChannel.Bulk, second);
            await child.WaitAsync(() => Frames().Any(f => f.PrimaryText == "entered-bulk-2.fixture"));
        }
        int heldBytes = held.Length + (slots == 2 ? second.Length : 0);
        await Send("loopback.fixture", NknBridgeChannel.Bulk, [9]);
        await Send("loopback.fixture", NknBridgeChannel.Bulk, [10, 11]);
        await child.WriteAsync(Ping("old-queued"));
        await child.WaitAsync(() => child.HasPong("old-queued"));
        var old = WithTextField(child.Output, "event", "bulk_queue_state").Last();
        Assert.Equal(2, old.GetProperty("queueDepth").GetInt32());
        Assert.Equal(3, old.GetProperty("queuedBytes").GetInt32());
        Assert.Equal(slots, old.GetProperty("inFlight").GetInt32());
        Assert.Equal(heldBytes, old.GetProperty("inFlightBytes").GetInt32());

        int start = child.Output.Count();
        await child.WriteAsync(Encoding.UTF8.GetBytes("{\"cmd\":\"connect\",\"id\":\"replacement\",\"connectId\":\"attempt-1\",\"identifier\":\"framing-regression\"}\n"));
        await child.WaitAsync(() => child.CountEvent("ready") == 2);
        await child.WriteAsync(Ping("replacement-ready"));
        await child.WaitAsync(() => child.HasPong("replacement-ready"));
        var records = child.Output.Skip(start).ToArray();
        int ack = Array.FindIndex(records, r => r.TryGetProperty("event", out var e) && e.ValueEquals("ok") &&
            r.TryGetProperty("id", out var id) && id.ValueEquals("replacement"));
        Assert.True(ack > 0);
        var clear = Assert.Single(WithTextField(records[..ack], "event", "bulk_queue_state"),
            r => r.GetProperty("clearedSinceLast").GetInt32() != 0);
        Assert.Equal(2, clear.GetProperty("clearedSinceLast").GetInt32());
        Assert.Equal(0, clear.GetProperty("queueDepth").GetInt32());
        Assert.Equal(0, clear.GetProperty("queuedBytes").GetInt32());
        Assert.Equal(slots, clear.GetProperty("inFlight").GetInt32());
        Assert.Equal(heldBytes, clear.GetProperty("inFlightBytes").GetInt32());
        var idle = WithTextField(records.Skip(Array.IndexOf(records, clear) + 1), "event", "bulk_queue_state").Last();
        Assert.Equal(0, idle.GetProperty("inFlight").GetInt32());
        Assert.Equal(0, idle.GetProperty("inFlightBytes").GetInt32());
        Assert.Equal(0, idle.GetProperty("queueDepth").GetInt32());
        Assert.Equal(0, idle.GetProperty("queuedBytes").GetInt32());
        Assert.Equal(0, idle.GetProperty("clearedSinceLast").GetInt32());
        foreach (var state in new[] { clear, idle })
        {
            Assert.False(state.GetProperty("congested").GetBoolean());
            Assert.False(state.GetProperty("severe").GetBoolean());
            Assert.Equal(4, state.GetProperty("configuredConcurrency").GetInt32()); // Node's teardown default.
            Assert.Equal(4, state.GetProperty("effectiveConcurrency").GetInt32());
        }

        var summaries = WithTextField(child.Output, "event", "bridge_bulk_send_summary");
        var fromClear = summaries.SkipWhile(s => s.GetProperty("queue_clears").GetInt32() == 0);
        await child.WaitAsync(() => fromClear.Any()); // Node may report the clear on its next process-wide tick.
        Assert.Equal(2, fromClear.First().GetProperty("queue_clears").GetInt32());

        await EnableQueue("new-policy");
        await Send("hold-bulk.fixture", NknBridgeChannel.Bulk, [42]);
        await child.WaitAsync(() => Frames().Any(f => f.PrimaryText == "entered-bulk.fixture" && f.Payload.SequenceEqual(new byte[] { 42 })));
        await Send("release-bulk.fixture", NknBridgeChannel.Control, [1]);
        await child.WaitAsync(() => Frames().Any(f => f.PrimaryText == "hold-bulk.fixture"));
        await child.WaitAsync(() => fromClear.Skip(1).Any(s => s.GetProperty("frames_sent").GetInt32() > 0));
        await child.ShutdownAsync();
        var frames = Frames().ToArray();
        Assert.All(frames, f => Assert.Equal(NknBridgeChannel.Bulk, f.Channel));
        Assert.Equal(slots == 1
            ? new[] { "entered-bulk.fixture", "entered-bulk.fixture", "hold-bulk.fixture" }
            : new[] { "entered-bulk.fixture", "entered-bulk-2.fixture", "entered-bulk.fixture", "hold-bulk.fixture" },
            frames.Select(f => f.PrimaryText));
        Assert.Equal(held, frames[0].Payload);
        if (slots == 2) Assert.Equal(second, frames[1].Payload);
        Assert.Equal(new byte[] { 42 }, frames[^2].Payload);
        Assert.Equal(new byte[] { 42 }, frames[^1].Payload);
        Assert.Equal(new[] { 2 }, WithTextField(child.Output, "event", "bulk_queue_state")
            .Select(r => r.GetProperty("clearedSinceLast").GetInt32()).Where(n => n != 0));
        Assert.Equal(2, summaries.Sum(s => s.GetProperty("queue_clears").GetInt32()));
        Assert.All(fromClear.Skip(1), s => Assert.Equal(0, s.GetProperty("queue_clears").GetInt32()));
        Assert.Equal(1, summaries.Sum(s => s.GetProperty("frames_sent").GetInt32())); // Only the replacement payload.
        Assert.Equal(0, child.CountEvent("error"));
        if (implementation == "node")
        {
            Assert.Equal(slots, child.Errors.Count());
            Assert.All(child.Errors, line => Assert.EndsWith("Bulk queue send failed: fixture bulk lane closed", line));
        }
        else
            Assert.Empty(child.Errors);
    }

    public static IEnumerable<object[]> MediaPolicyCases()
    {
        foreach (var child in TranscriptChildren())
        {
            yield return [child[0], 0, false, 6, 4, false, new[] { 0, 1, 2, 3, 4, 5, 6 }]; // Mode alone does not trim.
            yield return [child[0], 0, false, 6, 4, true, new[] { 0, 4, 5, 6, 7 }];        // Next enqueue: newest four.
            yield return [child[0], 0, false, 3, 32 * 1024, true, new[] { 0, 2, 3, 4 }];  // Exactly 96 KiB fits.
            yield return [child[0], 1, false, 6, 4, true, new[] { 0, 7 }];                // New generation.
            yield return [child[0], 0, true, 6, 4, true, new[] { 0, 7 }];                 // Explicit flush.
        }
    }

    [Theory]
    [MemberData(nameof(MediaPolicyCases))]
    public async Task MediaPolicy_WithBlockedSend_PreservesControlAndExpectedFrames(
        string implementation, int generation, bool flush, int queued, int size, bool enqueueAfterPolicy, int[] expected)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true));
        byte[] Payload(int id) => Enumerable.Repeat((byte)id, size).ToArray();
        Task Send(string destination, NknBridgeChannel channel, byte[] payload) =>
            child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame(destination, payload, channel));
        BridgeBinaryFrame[] Frames() => child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>().ToArray();
        IEnumerable<JsonElement> States() => WithTextField(child.Output, "event", "screen_share_queue_state");
        void AssertWaiting(string mode, int count)
        {
            var state = States().Last();
            Assert.Equal(mode, state.GetProperty("mode").GetString());
            Assert.True(state.GetProperty("inFlight").GetBoolean());
            Assert.Equal(count, state.GetProperty("queueDepth").GetInt32());
            Assert.Equal(count * size, state.GetProperty("queuedBytes").GetInt32());
        }

        await Send("hold-media.fixture", NknBridgeChannel.Media, Payload(0));
        await child.WaitAsync(() => Frames().Any(f => f.PrimaryText == "entered-media.fixture"));
        var entered = Assert.Single(Frames());
        Assert.Equal(NknBridgeChannel.Media, entered.Channel);
        Assert.Equal(Payload(0), entered.Payload);
        for (int i = 1; i <= queued; i++)
            await Send("loopback.fixture", NknBridgeChannel.Media, Payload(i));
        await child.WriteAsync(Ping("queued"));
        await child.WaitAsync(() => child.HasPong("queued"));
        AssertWaiting("normal", queued);

        var command = new { cmd = "setScreenSharePolicy", id = "policy", mode = "catch_up_only", generation, flushQueued = flush };
        await child.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(command) + "\n"));
        await child.WaitAsync(() => WithTextField(WithTextField(child.Output, "event", "ok"), "id", "policy").Any());
        AssertWaiting("catch_up_only", flush || generation != 0 ? 0 : queued);

        if (enqueueAfterPolicy)
            await Send("loopback.fixture", NknBridgeChannel.Media, Payload(queued + 1));
        byte[] control = [0xff, 0, 10];
        await Send("loopback.fixture", NknBridgeChannel.Control, control);
        await child.WriteAsync(Ping("while-held"));
        await child.WaitAsync(() => child.HasPong("while-held") && Frames().Any(f => f.Channel == NknBridgeChannel.Control));
        var controlFrame = Assert.Single(Frames(), f => f.Channel == NknBridgeChannel.Control);
        Assert.Equal("loopback.fixture", controlFrame.PrimaryText);
        Assert.Equal(control, controlFrame.Payload);
        Assert.Equal("entered-media.fixture", Assert.Single(Frames(), f => f.Channel == NknBridgeChannel.Media).PrimaryText);
        AssertWaiting("catch_up_only", expected.Length - 1);
        Assert.Equal(1 + queued + (enqueueAfterPolicy ? 1 : 0) - expected.Length,
            States().Sum(s => s.GetProperty("droppedSinceLast").GetInt32()));

        await Send("release-media.fixture", NknBridgeChannel.Control, [1]);
        await child.WaitAsync(() =>
        {
            var last = States().Last();
            return !last.GetProperty("inFlight").GetBoolean() && last.GetProperty("queueDepth").GetInt32() == 0;
        });
        await child.ShutdownAsync();
        var frames = Frames();
        Assert.All(frames, f => Assert.Equal(BridgeBinaryFrameKind.Message, f.Kind));
        Assert.Equal(expected.Length + 2, frames.Length); // SDK entry, control echo, then only the surviving media.
        Assert.Same(entered, frames[0]);
        Assert.Same(controlFrame, frames[1]);
        for (int i = 0; i < expected.Length; i++)
        {
            var frame = frames[i + 2];
            Assert.Equal(NknBridgeChannel.Media, frame.Channel);
            Assert.Equal(i == 0 ? "hold-media.fixture" : "loopback.fixture", frame.PrimaryText);
            Assert.Equal(Payload(expected[i]), frame.Payload);
        }
        Assert.Empty(child.Errors);
        Assert.Equal(0, child.CountEvent("error"));
    }

    [Theory]
    [MemberData(nameof(TranscriptChildren))]
    public async Task MediaReconnect_ResetsSevereQueueAndRetiresHeldSend(string implementation)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true));
        Task Send(string dst, NknBridgeChannel channel, byte value) =>
            child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame(dst, new[] { value }, channel));
        BridgeBinaryFrame[] Frames() => child.Transcript.Select(e => e.Frame).OfType<BridgeBinaryFrame>().ToArray();

        await Send("hold-media.fixture", NknBridgeChannel.Media, 1);
        await child.WaitAsync(() => Frames().Length == 1);
        for (byte i = 2; i < 18; i++)
            await Send("loopback.fixture", NknBridgeChannel.Media, i);
        await child.WriteAsync(Ping("old-queued"));
        await child.WaitAsync(() => child.HasPong("old-queued"));
        var oldState = WithTextField(child.Output, "event", "screen_share_queue_state").Last();
        var identity = new NknIdentity("media-reconnect", "media-reconnect.fixture");
        var options = LoadNknOptionsWithOverrides(Path.Combine(Path.GetTempPath(), $"nlink-{Guid.NewGuid():N}", "id.json"), identity.Identifier);
        using var adapter = new RealNknClientAdapter(identity, options); // Feed wire observations only.
        adapter.HandleStdoutJsonLineForTests(oldState.GetRawText());
        var blocked = adapter.GetScreenShareQueueStateForTests();
        Assert.True(blocked.IsSevere && blocked.InFlight);
        Assert.Equal(16, blocked.QueueDepth);

        // Reuse the original IDs. No new media or policy command may be needed to clear backpressure.
        var beforeReconnect = child.Output.Count();
        await child.WriteAsync(Encoding.UTF8.GetBytes("{\"cmd\":\"connect\",\"id\":\"replacement\",\"connectId\":\"attempt-1\",\"identifier\":\"framing-regression\"}\n"));
        await child.WaitAsync(() => child.CountEvent("ready") == 2);
        await child.WriteAsync(Ping("replacement-ready"));
        await child.WaitAsync(() => child.HasPong("replacement-ready"));
        var records = child.Output.ToArray();
        var ready = Array.FindLastIndex(records, r => r.TryGetProperty("event", out var e) && e.ValueEquals("ready"));
        var ack = Array.FindIndex(records, beforeReconnect, r => r.TryGetProperty("event", out var e) && e.ValueEquals("ok") &&
            r.TryGetProperty("id", out var id) && id.ValueEquals("replacement"));
        Assert.InRange(ack, beforeReconnect, ready - 1);
        var retired = Assert.Single(WithTextField(records[beforeReconnect..ack], "event", "screen_share_queue_state"),
            r => r.GetProperty("droppedSinceLast").GetInt32() > 0);
        adapter.HandleStdoutJsonLineForTests(retired.GetRawText());
        Assert.Equal(new BridgeScreenShareQueueState(0, 0, 0, true, 16, false, false, BridgeScreenShareQueueMode.Normal),
            adapter.GetScreenShareQueueStateForTests());
        var reset = records[ready + 1];
        Assert.True(reset.TryGetProperty("event", out var name) && name.ValueEquals("screen_share_queue_state"),
            "The replacement did not publish queue state immediately after ready.");
        adapter.HandleStdoutJsonLineForTests(reset.GetRawText());
        Assert.Equal(new BridgeScreenShareQueueState(0, 0, 0, false, 0, false, false, BridgeScreenShareQueueMode.Normal),
            adapter.GetScreenShareQueueStateForTests());

        await Send("hold-media.fixture", NknBridgeChannel.Media, 42);
        await child.WaitAsync(() => Frames().Any(f => f.PrimaryText == "entered-media.fixture" && f.Payload.SequenceEqual(new byte[] { 42 })));
        await Send("release-media.fixture", NknBridgeChannel.Control, 0);
        await child.WaitAsync(() => Frames().Any(f => f.PrimaryText == "hold-media.fixture"));
        await child.ShutdownAsync();
        var frames = Frames();
        Assert.Equal(new[] { "entered-media.fixture", "entered-media.fixture", "hold-media.fixture" }, frames.Select(f => f.PrimaryText));
        Assert.Equal(new byte[] { 1, 42, 42 }, frames.Select(f => Assert.Single(f.Payload)));
        Assert.All(frames, f => Assert.Equal(NknBridgeChannel.Media, f.Channel));
        Assert.Equal(new[] { 16 }, WithTextField(child.Output, "event", "screen_share_queue_state")
            .Select(s => s.GetProperty("droppedSinceLast").GetInt32()).Where(count => count != 0));
        Assert.Equal(0, child.CountEvent("error"));
        if (implementation == "node")
            Assert.EndsWith("ScreenShare queue send failed: fixture media lane closed", Assert.Single(child.Errors));
        else
            Assert.Empty(child.Errors);
    }

    [Theory]
    [MemberData(nameof(LaneLossCases))]
    public async Task LaneLoss_OnlyControlSignalsAdapterDisconnect(string implementation, string lane, string signal)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true));
        var channel = Enum.Parse<NknBridgeChannel>(lane, ignoreCase: true);
        var controlLost = channel == NknBridgeChannel.Control;
        var reason = signal == "close" ? "Closed" : "Disconnected";
        await child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame(signal + ".fixture", new byte[] { 1 }, channel));
        await child.WaitAsync(() => !child.Errors.IsEmpty || child.CountEvent("disconnected") > 0 || !child.LaneLossDiagnostics.IsEmpty);
        Assert.Empty(child.Errors);
        Assert.Equal(controlLost ? 1 : 0, child.CountEvent("disconnected"));
        if (controlLost) Assert.Empty(child.LaneLossDiagnostics);
        else Assert.EndsWith($"Ignoring {lane} disconnect while control channel remains authoritative ({reason})",
            Assert.Single(child.LaneLossDiagnostics));

        byte[] payload = [0, 0xff, 10];
        if (!controlLost)
        {
            await child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame("loopback.fixture", payload, NknBridgeChannel.Control));
            await child.WaitAsync(() => child.Transcript.Any(entry => entry.Frame is not null));
        }
        await child.WriteAsync(Ping("after-loss"));
        await child.WaitAsync(() => child.HasPong("after-loss"));
        await child.ShutdownAsync();
        Assert.Empty(child.Errors);
        Assert.Equal(0, child.CountEvent("error"));
        Assert.Equal(1, child.CountEvent("ready"));
        Assert.Equal(controlLost ? new[] { reason, "shutdown" } : new[] { "shutdown" },
            WithTextField(child.Output, "event", "disconnected").Select(r => r.GetProperty("reason").GetString()));

        var identity = new NknIdentity("lane-loss", "lane-loss.fixture");
        var options = LoadNknOptionsWithOverrides(Path.Combine(Path.GetTempPath(), $"nlink-{Guid.NewGuid():N}", "id.json"), identity.Identifier);
        using var adapter = new RealNknClientAdapter(identity, options);
        var lost = 0;
        var messages = new List<NknIncomingMessage>();
        adapter.Disconnected += (_, _) => lost++;
        adapter.MessageReceived += (_, msg) => messages.Add(msg);
        foreach (var (json, frame) in child.Transcript)
        {
            if (frame is not null) adapter.HandleBinaryBridgeFrameForTests(frame);
            else
            {
                var record = json!.Value;
                if (record.TryGetProperty("event", out var e) && e.ValueEquals("disconnected") &&
                    record.GetProperty("reason").ValueEquals("shutdown")) break;
                adapter.HandleStdoutJsonLineForTests(record.GetRawText());
            }
        }
        Assert.Equal(controlLost ? 1 : 0, lost);
        if (controlLost) Assert.Empty(messages);
        else
        {
            var message = Assert.Single(messages);
            Assert.Equal(NknBridgeChannel.Control, message.Channel);
            Assert.Equal("loopback.fixture", message.Source);
            Assert.Equal(payload, message.Payload);
        }
    }

    [Theory]
    [MemberData(nameof(MediaCallbacks))]
    public async Task MediaCallback_PreservesBytesAndSeparatesObservationFromTopic(string implementation, bool isTopic)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true));
        var source = isTopic ? "topic-loopback.fixture" : "loopback.fixture";
        byte[] payload = [0, 10, 13, 0x80, 0xff];
        await child.WriteAsync(Ping("before-media"));
        await child.WaitAsync(() => child.HasPong("before-media"));
        var beforeSend = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame(source, payload, NknBridgeChannel.Media));
        await child.WaitAsync(() => child.Transcript.Any(entry => entry.Frame is not null));
        await child.WriteAsync(Ping("after-media"));
        await child.WaitAsync(() => child.HasPong("after-media"));
        await child.ShutdownAsync();
        Assert.Empty(child.Errors);
        Assert.Equal(0, child.CountEvent("error"));
        var frame = Assert.Single(child.Transcript.Select(entry => entry.Frame).OfType<BridgeBinaryFrame>());
        Assert.Equal(BridgeBinaryFrameKind.Message, frame.Kind);
        Assert.Equal(isTopic ? BridgeBinaryProtocol.IsTopicFlag : (byte)0, frame.Flags);

        var identity = new NknIdentity("media-framing", "media-framing.fixture");
        var options = LoadNknOptionsWithOverrides(Path.Combine(Path.GetTempPath(), $"nlink-{Guid.NewGuid():N}", "id.json"), identity.Identifier);
        using var adapter = new RealNknClientAdapter(identity, options); // Receive only: do not start its supervisor.
        var messages = new List<NknIncomingMessage>();
        adapter.MessageReceived += (_, message) => messages.Add(message);
        adapter.HandleBinaryBridgeFrameForTests(frame);
        var message = Assert.Single(messages);
        Assert.Equal(NknBridgeChannel.Media, message.Channel);
        Assert.Equal(source, message.Source);
        Assert.Equal(payload, message.Payload);
        Assert.Equal(isTopic, message.IsTopic);
        Assert.Equal(frame.BinaryFrameDecodedUtcMs, message.BinaryFrameDecodedUtcMs);
        Assert.InRange(message.BinaryFrameDecodedUtcMs, beforeSend, message.BridgeIngressObservedUtcMs);
        if (isTopic)
        {
            Assert.Equal("ver=4;b=123", frame.SecondaryText);
            Assert.Equal(frame.SecondaryText, message.Topic);
            Assert.Equal(0, message.BridgeMessageObservedUtcMs);
        }
        else
        {
            Assert.Null(message.Topic);
            // Bound b with the child's own clock, not the .NET reader's clock.
            long PongTime(string id) => Assert.Single(WithTextField(WithTextField(child.Output, "type", "pong"), "id", id))
                .GetProperty("ts").GetInt64();
            Assert.InRange(message.BridgeMessageObservedUtcMs, PongTime("before-media"), PongTime("after-media"));
            Assert.Equal(FormattableString.Invariant($"ver=4;b={message.BridgeMessageObservedUtcMs}"), frame.SecondaryText);
        }
        Assert.All(new[] { message.SocketDataEventEmittedUtcMs, message.WsReceiverWriteEnteredUtcMs,
            message.WsMessageEmittedUtcMs, message.SdkHandleMsgEnteredUtcMs, message.ClientMessageDispatchUtcMs,
            message.MultiClientMessageDispatchUtcMs }, stamp => Assert.Equal(0, stamp));
    }

    [Theory]
    [MemberData(nameof(ValidFrameCuts))]
    public async Task ValidFrames_CompleteOnceOrDiscardAtEof(string implementation, string kind, int cut, bool eof)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true));
        const string peer = "loopback.fixture";
        const string id = "part-🐟";
        byte[] bulk = [0x42, 0, 10, 13, 0x80, 0xff];
        byte[] first = [0, 10, 0xff], second = [0x80, 13, 0];
        var frame = kind == "json" ? Ping(id) : BridgeBinaryProtocol.BuildSendFrame(peer, bulk, NknBridgeChannel.Bulk);
        if (cut < 0) cut += frame.Length;
        Assert.InRange(cut, 1, frame.Length - 1);

        // Wait for a preceding command before the next write; a pipe write isn't a guaranteed OS read boundary.
        await child.WriteAsync(Ping("before").Concat(frame.Take(cut)).ToArray());
        await child.WaitAsync(() => child.HasPong("before"));
        Assert.False(child.HasPong(id));
        Assert.DoesNotContain(child.Transcript, entry => entry.Frame is not null);
        if (eof)
        {
            child.CloseInput(); // Do not send shutdown or finish the partial record.
            await child.WaitForExitAsync();
        }
        else
        {
            await child.WriteAsync(frame.Skip(cut)
                .Concat(BridgeBinaryProtocol.BuildSendFrame(peer, first, NknBridgeChannel.Control))
                .Concat(BridgeBinaryProtocol.BuildSendFrame(peer, second, NknBridgeChannel.Control))
                .Concat(Ping("after")).ToArray());
            var expectedFrames = kind == "binary" ? 3 : 2;
            await child.WaitAsync(() => child.HasPong("after") && child.Transcript.Count(entry => entry.Frame is not null) >= expectedFrames);
            await child.ShutdownAsync();
        }

        Assert.Equal(eof ? new[] { "baseline", "before" } : kind == "json"
            ? new[] { "baseline", "before", id, "after" } : new[] { "baseline", "before", "after" }, child.PongIds());
        Assert.Equal(1, child.CountEvent("ok")); // Connect only; binary sends have no command ACK.
        Assert.Equal(0, child.CountEvent("error"));
        Assert.Empty(child.Errors);
        var disconnect = Assert.Single(WithTextField(child.Output, "event", "disconnected"));
        Assert.Equal("shutdown", disconnect.GetProperty("reason").GetString());

        var messages = child.Transcript.Select(entry => entry.Frame).OfType<BridgeBinaryFrame>().ToArray();
        if (eof) { Assert.Empty(messages); return; }
        Assert.Equal(kind == "binary" ? 3 : 2, messages.Length);
        Assert.All(messages, message =>
        {
            Assert.Equal(BridgeBinaryFrameKind.Message, message.Kind);
            Assert.Equal(peer, message.PrimaryText);
            Assert.Equal((byte)0, message.Flags);
            Assert.Null(message.SecondaryText);
        });
        // Compare FIFO within control, not an artificial ordering between control and bulk.
        Assert.Collection(messages.Where(m => m.Channel == NknBridgeChannel.Control),
            m => Assert.Equal(first, m.Payload), m => Assert.Equal(second, m.Payload));
        if (kind == "binary") Assert.Equal(bulk, Assert.Single(messages.Where(m => m.Channel == NknBridgeChannel.Bulk)).Payload);
    }

    [Fact]
    public void TranscriptFields_MatchSpacedJsonButNotNestedFields()
    {
        var output = new[]
        {
            """{"id": "before", "type": "pong"}""",
            """{"event": "bridge_bulk_send_summary", "frames_enqueued": 3}""",
            """{"detail":{"type":"pong","id":"delayed","event":"bridge_bulk_send_summary"}}""",
        }.Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
        Assert.Equal("before", Assert.Single(WithTextField(output, "type", "pong")).GetProperty("id").GetString());
        Assert.Equal(3, Assert.Single(WithTextField(output, "event", "bridge_bulk_send_summary")).GetProperty("frames_enqueued").GetInt32());
        Assert.Single(WithTextField(output, "id", "before"));
        Assert.Empty(WithTextField(output, "id", "delayed"));
    }

    [Theory]
    [MemberData(nameof(TranscriptChildren))]
    public async Task BinarySend_TrimsPaddedDestinationAndRejectsBlankWithoutLosingNextCommand(string implementation)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation, receiveFixture: true));
        byte[] payload = [0, 10, 0xff];
        await child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame(" \tloopback.fixture\uFEFF", payload, NknBridgeChannel.Control)
            .Concat(BridgeBinaryProtocol.BuildSendFrame("\uFEFF\t", new byte[] { 9 }, NknBridgeChannel.Control))
            .Concat(Ping("after-destinations")).ToArray());
        await child.WaitAsync(() => child.HasPong("after-destinations") &&
            child.Transcript.Any(entry => entry.Frame is not null) && !child.Errors.IsEmpty);
        await child.ShutdownAsync();

        var message = Assert.Single(child.Transcript.Select(entry => entry.Frame).OfType<BridgeBinaryFrame>());
        Assert.Equal(BridgeBinaryFrameKind.Message, message.Kind);
        Assert.Equal(NknBridgeChannel.Control, message.Channel);
        Assert.Equal("loopback.fixture", message.PrimaryText);
        Assert.Equal(payload, message.Payload);
        Assert.Contains("binary send destination is required", Assert.Single(child.Errors), StringComparison.Ordinal);
        Assert.Equal(0, child.CountEvent("error"));
    }

    [Theory]
    [MemberData(nameof(TranscriptChildren))]
    public async Task BinarySend_BlankDestinationBeforeConnectReportsMissingDestination(string implementation)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation), connect: false);
        await child.WriteAsync(BridgeBinaryProtocol.BuildSendFrame("\uFEFF\t", new byte[] { 9 }, NknBridgeChannel.Control)
            .Concat(Ping("after-blank")).ToArray());
        await child.WaitAsync(() => child.HasPong("after-blank") && !child.Errors.IsEmpty);
        await child.ShutdownAsync();

        Assert.EndsWith("Binary frame failed (1): binary send destination is required.", Assert.Single(child.Errors));
        Assert.Equal(new[] { "baseline", "after-blank" }, child.PongIds());
        Assert.DoesNotContain(child.Transcript, entry => entry.Frame is not null);
        Assert.Equal(0, child.CountEvent("error"));
    }

    [Fact]
    public async Task InputDuringAwaitedCommand_IsDrainedOnceInOrder()
    {
        await using var child = await FramingChild.StartAsync(controlDelayMs: 300);
        await child.WriteAsync(Encoding.UTF8.GetBytes(
            "{\"cmd\":\"send\",\"id\":\"delayed\",\"destination\":\"peer.fake\",\"payloadBase64\":\"AQ==\"}\n"));
        await Task.Delay(50);
        await child.WriteAsync(Ping("during-await").Concat(Ping("partial").Take(1)).ToArray());
        await child.WaitAsync(() => child.HasPong("during-await"));
        await child.WriteAsync(Ping("partial").AsMemory(1));
        await child.WriteAsync(Ping("last"));
        await child.WaitAsync(() => child.HasPong("last"));
        await child.ShutdownAsync();
        Assert.Equal(new[] { "baseline", "during-await", "partial", "last" }, child.PongIds());
        var replies = child.Output.Where(r => r.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String &&
            (id.ValueEquals("delayed") || id.ValueEquals("during-await")));
        Assert.Collection(replies,
            ack =>
            {
                Assert.Equal("delayed", ack.GetProperty("id").GetString());
                Assert.Equal("ok", ack.GetProperty("event").GetString());
                Assert.Equal("send", ack.GetProperty("cmd").GetString());
            },
            pong =>
            {
                Assert.Equal("during-await", pong.GetProperty("id").GetString());
                Assert.Equal("pong", pong.GetProperty("type").GetString());
            });
        Assert.Empty(child.Errors);
    }

    public static IEnumerable<object[]> InvalidInputs() =>
        from child in TranscriptChildren()
        from kind in new[] { "header", "json", "oversized", "oversized-id", "oversized-binary" }
        select new object[] { child[0], kind };

    [Theory]
    [MemberData(nameof(InvalidInputs))]
    public async Task InvalidInput_PreservesErrorAndNextInputHandling(string implementation, string kind)
    {
        await using var child = await FramingChild.StartAsync(TranscriptStart(implementation));
        byte[] invalid;
        if (kind == "header")
        {
            invalid = BinarySend();
            invalid[1] = 99;
        }
        else if (kind == "oversized-binary")
        {
            invalid = BinarySend();
            Array.Resize(ref invalid, invalid.Length - 32 + 65537);
            BinaryPrimitives.WriteUInt32LittleEndian(invalid.AsSpan(10), 65537);
        }
        else if (kind == "json") invalid = "{invalid}\n"u8.ToArray();
        else
        {
            var prefix = kind == "oversized-id" ? "{\"command\":\"ping\",\"id\":-42,\"padding\":\"" : "";
            invalid = Encoding.UTF8.GetBytes(prefix.PadRight(256 * 1024 + 1, 'x')); // Deliberately no LF.
        }
        await child.WriteAsync(invalid);
        await child.WaitAsync(() => child.Errors.Count > 0 || child.CountEvent("error") > 0);
        // A separate write after rejection, with no extra delimiter to rescue the parser.
        await child.WriteAsync(Ping("after-error"));
        await child.WaitAsync(() => child.HasPong("after-error"));
        await child.ShutdownAsync();
        Assert.Equal(new[] { "baseline", "after-error" }, child.PongIds());
        var errors = WithTextField(child.Output, "event", "error").ToArray();
        if (kind is "header" or "oversized-binary")
        {
            Assert.Empty(errors);
            Assert.Contains(kind == "header" ? "Unsupported binary frame protocol: 99" : "binary send payload too large",
                Assert.Single(child.Errors), StringComparison.Ordinal);
        }
        else
        {
            Assert.Empty(child.Errors);
            var error = Assert.Single(errors);
            Assert.Equal(kind switch { "json" => null, "oversized-id" => "-42", _ => "" }, error.GetProperty("id").GetString());
            Assert.Equal(kind switch { "json" => null, "oversized-id" => "ping", _ => "<unknown>" }, error.GetProperty("cmd").GetString());
            if (kind == "json") Assert.StartsWith("Invalid JSON", error.GetProperty("reason").GetString());
            else Assert.Equal("line too large", error.GetProperty("reason").GetString());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EofWithPartialInput_ExitsWithoutBusyLoop(bool binary)
    {
        await using var child = await FramingChild.StartAsync();
        await child.WriteAsync((binary ? BinarySend() : Ping("partial")).AsMemory(0, 1));
        var timers = child.CountEvent("bridge_event_loop_summary");
        await child.WaitAsync(() => child.CountEvent("bridge_event_loop_summary") > timers);
        child.CloseInput();
        await child.WaitForExitAsync();
    }

    private static byte[] Ping(string id) => Encoding.UTF8.GetBytes($"{{\"cmd\":\"ping\",\"id\":\"{id}\"}}\n");

    private static byte[] BinarySend()
    {
        var destination = Encoding.UTF8.GetBytes("peer.fake");
        var frame = new byte[16 + destination.Length + 32];
        frame[1] = 2;
        frame[2] = 1;
        frame[3] = 2; // bulk
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(6), (ushort)destination.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(10), 32);
        destination.CopyTo(frame, 16);
        return frame;
    }

    private static ProcessStartInfo NodeReference(int controlDelayMs = 0, bool receiveFixture = false, bool retryClock = false)
    {
        var bundle = ResolveBridgeRuntimeDirectoryForHealthCheck(out _, out _);
        Assert.NotNull(bundle);
        var source = FindFileUpwards(Path.Combine("tools", "nkn-bridge", "index.js"));
        Assert.NotNull(source);
        var info = new ProcessStartInfo(Path.Combine(bundle, "node.exe"));
        info.Environment.Remove("NODE_OPTIONS");
        info.Environment.Remove("NODE_PATH");
        info.Environment["NLINK_FIXTURE_RETRY_CLOCK"] = retryClock ? "1" : "0";
        info.Environment["NLINK_BRIDGE_FAKE_NKN_RUNTIME"] = receiveFixture ? "0" : "1";
        info.Environment["NLINK_BRIDGE_FAKE_CONTROL_SEND_DELAY_MS"] = controlDelayMs.ToString();
        if (receiveFixture)
        {
            var stub = FindFileUpwards(Path.Combine("tests", "nLink.SmokeTests.Core", "Fixtures", "bridge-receive-sdk.cjs"));
            Assert.NotNull(stub);
            info.ArgumentList.Add("--require");
            info.ArgumentList.Add(stub);
        }
        info.ArgumentList.Add(source);
        return info;
    }

    private static IEnumerable<JsonElement> WithTextField(IEnumerable<JsonElement> records, string field, string value) =>
        records.Where(record => record.TryGetProperty(field, out var property) &&
            property.ValueKind == JsonValueKind.String && property.ValueEquals(value));

    private sealed class FramingChild : IAsyncDisposable
    {
        private readonly Process process;
        private Task readStdout = Task.CompletedTask;
        public ConcurrentQueue<(JsonElement? Json, BridgeBinaryFrame? Frame)> Transcript { get; } = new();
        public IEnumerable<JsonElement> Output => Transcript.Where(entry => entry.Json.HasValue).Select(entry => entry.Json!.Value);
        public ConcurrentQueue<string> Errors { get; } = new();
        public ConcurrentQueue<string> LaneLossDiagnostics { get; } = new();

        private FramingChild(Process process)
        {
            this.process = process;
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is { } loss && loss.Contains(" disconnect while control channel remains authoritative (", StringComparison.Ordinal))
                    LaneLossDiagnostics.Enqueue(loss);
                if (e.Data is { } line && (line.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("Invalid", StringComparison.OrdinalIgnoreCase))) Errors.Enqueue(line);
            };
        }

        public static Task<FramingChild> StartAsync(int controlDelayMs = 0) => StartAsync(NodeReference(controlDelayMs));

        public static async Task<FramingChild> StartAsync(ProcessStartInfo info, bool connect = true)
        {
            info.UseShellExecute = false;
            info.CreateNoWindow = true;
            info.RedirectStandardInput = info.RedirectStandardOutput = info.RedirectStandardError = true;
            var process = Process.Start(info) ?? throw new InvalidOperationException("Bridge child did not start.");
            var child = new FramingChild(process);
            try
            {
                child.readStdout = new BridgeMixedStreamReader().ReadAsync(process.StandardOutput.BaseStream,
                    (line, _) => { child.Transcript.Enqueue((JsonSerializer.Deserialize<JsonElement>(line), null)); return Task.CompletedTask; },
                    (frame, _) => { child.Transcript.Enqueue((null, frame)); return Task.CompletedTask; },
                    CancellationToken.None);
                process.BeginErrorReadLine();
                await child.WriteAsync(Encoding.UTF8.GetBytes("{\"cmd\":\"hello\",\"id\":\"hello\",\"protocol\":2}\n"));
                await child.WaitAsync(() => child.CountEvent("hello_ok") == 1);
                await child.WriteAsync(Ping("baseline"));
                await child.WaitAsync(() => child.HasPong("baseline"));
                if (!connect) return child;
                await child.WriteAsync(Encoding.UTF8.GetBytes("{\"cmd\":\"connect\",\"id\":\"connect\",\"connectId\":\"attempt-1\",\"identifier\":\"framing-regression\"}\n"));
                await child.WaitAsync(() => child.CountEvent("ready") > 0);
                return child;
            }
            catch { await child.DisposeAsync(); throw; }
        }

        public async Task WriteAsync(ReadOnlyMemory<byte> bytes)
        {
            await process.StandardInput.BaseStream.WriteAsync(bytes).AsTask().WaitAsync(TimeSpan.FromSeconds(3));
            await process.StandardInput.BaseStream.FlushAsync().WaitAsync(TimeSpan.FromSeconds(3));
        }

        public async Task TickControlClockAsync(ushort ms)
        {
            byte[] data = new byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(data, ms);
            int offset = Transcript.Count;
            await WriteAsync(BridgeBinaryProtocol.BuildSendFrame("tick-control-clock.fixture", data, NknBridgeChannel.Media));
            await WaitAsync(() => Transcript.Skip(offset).Any(e => e.Frame is { Channel: NknBridgeChannel.Media,
                PrimaryText: "tick-control-clock.fixture" } f && f.Payload.SequenceEqual(data)));
        }

        public async Task<JsonElement> TickTransportHealthAsync(int window)
        {
            string id = $"health-tick-{window}";
            var cmd = new { cmd = "subscribe", id, topic = "tick-health-window.fixture" };
            await WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(cmd) + "\n"));
            await WaitAsync(() => WithTextField(WithTextField(Output, "event", "ok"), "id", id).Any());
            return Assert.Single(WithTextField(Output, "event", "bridge_transport_health_summary").Skip(window - 1));
        }

        public async Task AdvanceSummaryClockAsync(int ms)
        {
            while (ms > 0)
            {
                var step = (byte)Math.Min(ms, byte.MaxValue);
                await TickRetryClockAsync(step);
                ms -= step;
            }
        }

        public async Task TickRetryClockAsync(byte ms)
        {
            const string dst = "tick-retry-clock.fixture";
            int offset = Transcript.Count; // A previous tick with the same delta is not this tick's acknowledgment.
            await WriteAsync(BridgeBinaryProtocol.BuildSendFrame(dst, [ms], NknBridgeChannel.Control));
            await WaitAsync(() => Transcript.Skip(offset).Any(e => e.Frame is { Channel: NknBridgeChannel.Control } f &&
                f.PrimaryText == dst && f.Payload.Length == 1 && f.Payload[0] == ms));
        }

        public int CountEvent(string name) => WithTextField(Output, "event", name).Count();
        public bool HasPong(string id) => PongIds().Contains(id);
        public string[] PongIds() => WithTextField(Output, "type", "pong")
            .Select(record => record.GetProperty("id").GetString()!).ToArray();
        public long BulkEnqueuedCount() => WithTextField(Output, "event", "bridge_bulk_send_summary")
            .Sum(record => record.GetProperty("frames_enqueued").GetInt64());

        public async Task WaitAsync(Func<bool> condition, TimeSpan? timeout = null)
        {
            var limit = timeout ?? TimeSpan.FromSeconds(5);
            var watch = Stopwatch.StartNew();
            while (!condition())
            {
                if (readStdout.IsFaulted) await readStdout;
                if (watch.Elapsed >= limit)
                    Assert.Fail(string.Join(Environment.NewLine, Output.Select(record => record.GetRawText()).Concat(Errors)));
                await Task.Delay(20);
            }
        }

        public void CloseInput() => process.StandardInput.Close();
        public async Task ShutdownAsync()
        {
            await WriteAsync(Encoding.UTF8.GetBytes("{\"cmd\":\"shutdown\",\"id\":\"shutdown\"}\n"));
            await WaitForExitAsync();
        }
        public async Task WaitForExitAsync()
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
            await readStdout.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(0, process.ExitCode);
        }
        public async ValueTask DisposeAsync()
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
            try { await readStdout.WaitAsync(TimeSpan.FromSeconds(3)); }
            finally { process.Dispose(); }
        }
    }
}
