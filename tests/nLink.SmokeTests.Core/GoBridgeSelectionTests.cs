using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using NLink.Infra.Nkn;

namespace NLink.SmokeTests;

internal sealed class GoBridgeTestBundle : IDisposable
{
    private readonly DirectoryInfo dir = Directory.CreateTempSubdirectory("nlink-go-bridge-");
    internal string Image => Path.Combine(dir.FullName, GoBridgeBundle.ExecutableName);
    internal string Manifest => Path.Combine(dir.FullName, "bridge-manifest.json");
    internal GoBridgeBundle Bundle { get; }

    internal GoBridgeTestBundle(string? source = null, string? expectedHash = null)
    {
        if (source is null)
            File.WriteAllText(Image, "test image");
        else
            File.Copy(source, Image);
        Bundle = new GoBridgeBundle(dir.FullName, expectedHash ?? Hash());
        WriteManifest();
    }

    private string Hash()
    {
        using var image = File.OpenRead(Image);
        return Convert.ToHexString(SHA256.HashData(image));
    }

    internal void WriteManifest(string? version = null, string engine = "go", bool watchdog = true, bool job = true) =>
        File.WriteAllText(Manifest, JsonSerializer.Serialize(new
        {
            manifestVersion = 2,
            engine,
            runtime = "win-x64",
            goVersion = "go1.25.14",
            appVersion = version ?? typeof(GoBridgeBundle).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0],
            bridgeExecutableSha256 = Hash(),
            capabilities = new { ownerPidWatchdog = watchdog, killOnCloseJob = job },
        }));

    public void Dispose()
    {
        // Windows can retain the image after exit. Retry the whole private bundle:
        // a partial delete is not success, and persistent failures must still surface.
        if (OperatingSystem.IsWindows() && SpinWait.SpinUntil(() =>
        {
            try { dir.Delete(recursive: true); return true; }
            catch (UnauthorizedAccessException) { return false; }
            catch (IOException) { return false; }
        }, TimeSpan.FromSeconds(5)))
            return;

        dir.Delete(recursive: true);
    }
}

[Trait("Area", "Core")]
[Trait("Category", "Smoke")]
public sealed class GoBridgeTestBundleTests : CoreSmokeTestsBase
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dispose_RetriesPartialCleanupUntilImageIsReleased(bool accessDenied)
    {
        if (!OperatingSystem.IsWindows()) return;
        var test = new GoBridgeTestBundle();
        using var held = accessDenied ? null : File.OpenRead(test.Image);
        if (accessDenied) File.SetAttributes(test.Image, FileAttributes.ReadOnly);
        var cleanup = Task.Run(test.Dispose);
        try
        {
            // The manifest can be removed, but Windows still denies deletion of the image.
            await WaitUntilAsync(() => !File.Exists(test.Manifest), TimeSpan.FromSeconds(3));
            Assert.True(File.Exists(test.Image));
            Assert.False(cleanup.IsCompleted);
        }
        finally
        {
            if (accessDenied) File.SetAttributes(test.Image, FileAttributes.Normal);
            held?.Dispose();
            await cleanup;
        }
        Assert.False(Directory.Exists(test.Bundle.DirectoryPath));
    }

    [Fact]
    public void Dispose_ReportsPersistentAccessDenial()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var test = new GoBridgeTestBundle();
        File.SetAttributes(test.Image, FileAttributes.ReadOnly);
        try
        {
            Assert.Throws<UnauthorizedAccessException>(test.Dispose);
        }
        finally
        {
            File.SetAttributes(test.Image, FileAttributes.Normal);
        }
    }
}

[Trait("Area", "Core")]
public sealed class GoBridgeSelectionTests
{
    [Fact]
    public void Go_UsesOnlyThePinnedImageAndNoArguments()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var test = new GoBridgeTestBundle();
        var bundle = BridgeBundleIdentity.Load(test.Bundle);
        Assert.False(bundle.HasMismatch);
        var start = BridgeSupervisor.CreateStartInfo(bundle, () => throw new InvalidOperationException("Node lookup"));
        Assert.Equal(test.Image, start.FileName);
        Assert.Equal(test.Bundle.DirectoryPath, start.WorkingDirectory);
        Assert.Empty(start.ArgumentList);
        Assert.Empty(start.Arguments);
        Assert.False(start.UseShellExecute);
        Assert.True(start.RedirectStandardInput && start.RedirectStandardOutput && start.RedirectStandardError);
        Assert.Equal(Environment.ProcessId.ToString(), start.Environment["NLINK_BRIDGE_OWNER_PID"]);
        Assert.DoesNotContain(test.Image, bundle.BuildStructuredLogFields());
        Assert.DoesNotContain(test.Bundle.Sha256, bundle.BuildStructuredLogFields(), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("missing", "executable_missing")]
    [InlineData("index.js", "mixed_runtime")]
    [InlineData("node.exe", "mixed_runtime")]
    [InlineData("manifest", "manifest_missing")]
    [InlineData("malformed", "manifest_malformed")]
    [InlineData("version", "go_manifest_invalid")]
    [InlineData("engine", "go_manifest_invalid")]
    [InlineData("watchdog", "capability_mismatch")]
    [InlineData("job", "capability_mismatch")]
    [InlineData("tampered", "executable_hash_mismatch")]
    [InlineData("rewritten", "executable_hash_mismatch")]
    public async Task Go_RejectsDriftBeforeStartingOrFallingBack(string change, string expected)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var test = new GoBridgeTestBundle();
        switch (change)
        {
            case "missing": File.Delete(test.Image); break;
            case "index.js" or "node.exe": File.WriteAllText(Path.Combine(test.Bundle.DirectoryPath, change), "unexpected"); break;
            case "manifest": File.Delete(test.Manifest); break;
            case "malformed": File.WriteAllText(test.Manifest, "{"); break;
            case "version": test.WriteManifest(version: "wrong-version"); break;
            case "engine": test.WriteManifest(engine: "node"); break;
            case "watchdog": test.WriteManifest(watchdog: false); break;
            case "job": test.WriteManifest(job: false); break;
            case "tampered": File.AppendAllText(test.Image, "x"); break;
            case "rewritten":
                File.AppendAllText(test.Image, "x");
                test.WriteManifest(); // A matching adjacent manifest cannot replace the assembly pin.
                break;
        }
        using var adapter = new RealNknClientAdapter(new NknIdentity("blocked", "blocked.fake"),
            NknTransportOptions.Load(), test.Bundle);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => adapter.StartBridgeAsync(CancellationToken.None));
        Assert.Contains($"integrity verification ({expected})", ex.Message);
        Assert.False(adapter.IsBridgeProcessRunning);
    }

    [Fact]
    public void Go_RechecksImageAndHoldsItReadOnlyThroughLaunch()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var test = new GoBridgeTestBundle();
        var bundle = BridgeBundleIdentity.Load(test.Bundle);
        using (bundle.LockGoImageForLaunch())
            Assert.Throws<IOException>(() => File.AppendAllText(test.Image, "blocked"));
        File.AppendAllText(test.Image, "changed");
        Assert.Throws<InvalidOperationException>(() => bundle.LockGoImageForLaunch());
    }
}
