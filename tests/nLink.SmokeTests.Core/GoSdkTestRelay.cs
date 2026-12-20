using System.Diagnostics;
using System.Text.Json;
using NLink.Infra.Nkn;

namespace NLink.SmokeTests;

// One offline Go SDK process per approved test session. Only the fixture
// routing wrapper is JSON; the frames in both directions are protocol v2.
internal sealed class GoSdkTestRelay(Process child, CancellationToken ct)
{
    internal sealed record Peers(string Source, string Destination);
    private sealed record Result(byte[] SDKID, byte[]? Frame);
    private readonly HashSet<string> sdkIds = new();
    internal int SendCount => sdkIds.Count;

    internal static async Task RunAsync(string fixture, string testName, string loss,
        Func<GoSdkTestRelay, Peers, CancellationToken, Task> check)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var start = new ProcessStartInfo(CoreSmokeTestsBase.ResolvePathFromRepoRoot($"artifacts/bridge-go/sdk-{fixture}.test.exe"))
        {
            WorkingDirectory = CoreSmokeTestsBase.ResolvePathFromRepoRoot("tools/nkn-bridge-go/testdata/identity"),
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.ArgumentList.Add($"-test.run=^{testName}$");
        start.ArgumentList.Add("-test.timeout=20s");
        start.Environment[$"NLINK_FIXTURE_{fixture.ToUpperInvariant()}_LOSS"] = loss;
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Go SDK fixture did not start.");
        var stderr = child.StandardError.ReadToEndAsync();
        FakeNknClient.ResetNetwork();
        try
        {
            var relay = new GoSdkTestRelay(child, ct);
            await check(relay, await relay.ReadAsync<Peers>(), ct);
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

    private async Task<T> ReadAsync<T>() where T : class
    {
        var line = await child.StandardOutput.ReadLineAsync(ct);
        Assert.NotNull(line);
        return Assert.IsType<T>(JsonSerializer.Deserialize<T>(line));
    }

    internal async Task SendAsync(string source, string destination, NknBridgeChannel lane,
        byte[] bytes, RealNknClientAdapter receiver, bool drop)
    {
        var wire = BridgeBinaryProtocol.BuildSendFrame(destination, bytes, lane);
        await child.StandardInput.BaseStream.WriteAsync(wire, ct);
        await child.StandardInput.BaseStream.FlushAsync(ct);
        var result = await ReadAsync<Result>();
        Assert.Equal(8, result.SDKID.Length);
        Assert.True(sdkIds.Add(Convert.ToHexString(result.SDKID)), "SDK reused a message ID.");
        if (drop)
        {
            Assert.Null(result.Frame);
            return;
        }
        Assert.NotNull(result.Frame);
        var frames = new List<BridgeBinaryFrame>();
        using var output = new MemoryStream(result.Frame);
        await new BridgeMixedStreamReader().ReadAsync(output,
            (_, _) => throw new InvalidDataException("Unexpected JSON on the SDK receive path."),
            (frame, _) => { frames.Add(frame); return Task.CompletedTask; }, ct);
        var received = Assert.Single(frames);
        Assert.Equal(BridgeBinaryFrameKind.Message, received.Kind);
        Assert.Equal(lane, received.Channel);
        Assert.False(received.IsTopic);
        Assert.Equal(source, received.PrimaryText);
        Assert.Equal(bytes, received.Payload);
        receiver.HandleBinaryBridgeFrameForTests(received);
    }
}
