using System.Text.RegularExpressions;

namespace NLink.SmokeTests;

[Trait("Area", "Core")]
[Trait("Category", "Smoke")]
[Trait("OpsSuite", "ScriptSurface")]
public sealed class CiAnalyzerWorkflowTests : FileTransferOpsScriptsTestBase
{
    [Fact]
    public void AnalyzerMatrix_PreservesEveryExistingSublaneAndSerialTestExecution()
    {
        var root = FindRepoRoot();
        var lanes = File.ReadAllText(Path.Combine(root, "tools", "Test-Lanes.ps1"));
        var aggregate = Regex.Match(lanes, "(?s)\"FileTransferAnalyzer\" \\{.*?foreach.*?@\\((.*?)\\)").Groups[1].Value;
        var expected = Regex.Matches(aggregate, "\"(FileTransferAnalyzer\\w+)\"")
            .Select(match => match.Groups[1].Value).ToArray();
        var analyzer = Job("analyzer");
        var actual = Regex.Matches(analyzer, @"(?m)^          - (FileTransferAnalyzer\w+)\r?$")
            .Select(match => match.Groups[1].Value).ToArray();

        Assert.Equal(5, expected.Length);
        Assert.Equal(expected, actual);
        Assert.Contains("needs: runtime_contracts", analyzer);
        Assert.Contains("fail-fast: false", analyzer);
        Assert.DoesNotContain("continue-on-error:", analyzer);
        Assert.DoesNotContain("timeout-minutes:", Workflow());
        Assert.Contains("-Lane $env:NLINK_ANALYZER_LANE -Configuration Release -NoBuild", analyzer);
        Assert.Contains("CollectionBehavior(DisableTestParallelization = true)",
            File.ReadAllText(Path.Combine(root, "tests", "nLink.SmokeTests.Core", "Properties", "AssemblyInfo.cs")));
        Assert.Contains("\"parallelizeTestCollections\": false",
            File.ReadAllText(Path.Combine(root, "tests", "nLink.SmokeTests.Core", "xunit.runner.json")));
    }

    [Fact]
    public void ReleaseJobs_RequireAllAnalyzerResultsAndPreserveRemainingGatesAndEvidence()
    {
        var runtime = Job("runtime_contracts");
        var analyzer = Job("analyzer");
        var smoke = Job("smoke");
        Assert.Contains("-Lane CoreContract ", runtime);
        Assert.Contains("-Lane FileTransferContract ", runtime);
        Assert.Contains("Build bridge bundle", runtime);
        Assert.Contains("Verify bridge bundle layout", runtime);
        Assert.Contains("name: ci-bridge-bundle", runtime);
        Assert.Contains("**/core-contract-results*.trx", runtime);
        Assert.Contains("**/filetransfer-contract-results*.trx", runtime);
        Assert.Contains("needs: [runtime_contracts, analyzer, file_transfer_acceptance]", smoke);
        Assert.Contains("if: ${{ always() }}", smoke);
        Assert.Contains("${{ needs.runtime_contracts.result }}", smoke);
        Assert.Contains("${{ needs.analyzer.result }}", smoke);
        Assert.Contains("${{ needs.file_transfer_acceptance.result }}", smoke);
        Assert.True(smoke.IndexOf("Require runtime, analyzer and file-transfer acceptance", StringComparison.Ordinal) <
            smoke.IndexOf("- name: Checkout", StringComparison.Ordinal));
        foreach (var gate in new[] { "-Lane Smoke ", "--reliability-gate", "-Lane GuiSmoke " })
            Assert.Contains(gate, smoke);
        Assert.DoesNotContain("name: release-assets", smoke);
        Assert.Contains("needs: smoke", Job("go_release"));
        Assert.Contains("needs: go_release", Job("installer_smoke"));
        Assert.DoesNotContain("-Lane FileTransferAnalyzer ", Workflow());
        Assert.Contains("console;verbosity=detailed", analyzer);
        Assert.Contains("trx;LogFilePrefix=filetransfer-analyzer-results", analyzer);
        Assert.Contains("| Out-Host", analyzer);
        Assert.Matches(@"(?s)Upload analyzer results and per-test progress.*?if: always\(\).*?name: filetransfer-analyzer-\$\{\{ matrix.lane \}\}", analyzer);
        Assert.Contains("**/filetransfer-analyzer-results*.trx", analyzer);
        Assert.Contains("artifacts/ci-analyzer/progress.log", analyzer);
        Assert.Contains("name: ci-bridge-bundle", analyzer);
        Assert.Contains("name: ci-bridge-bundle", smoke);
    }

    [Fact]
    public void GoRelease_QualifiesOneCompactPayloadBeforeRetainingAssetsAndInstalling()
    {
        var job = Job("go_release");
        Assert.DoesNotContain("run_go_bridge_candidate", Workflow());
        Assert.DoesNotContain("workflow_dispatch", job);
        Assert.DoesNotContain("continue-on-error:", job);
        Assert.DoesNotContain("-LocalOnly", job);
        Assert.Single(Regex.Matches(Workflow(), @"Build-Installer\.ps1").Cast<Match>());
        Assert.Contains("-BridgeEngine Node", Job("runtime_contracts"));
        Assert.Contains("name: go-bridge-results", job);
        var previous = -1;
        foreach (var required in new[]
        {
            "Build-CompactFfmpeg.ps1", "Build-Installer.ps1 -CopyHelperAlias -CompactFfmpegDir",
            "GO_SETUP_SHA256=", "GO_ZIP_SHA256=", "GO_BRIDGE_SHA256=",
            "Verify staged package manifests", "artifacts/portable/helper/win-x64", "-RequireCompactFfmpeg",
            "test-go-bridge-bundle.ps1", "test-go-bridge-upgrade.ps1", "test-go-bridge-executable.ps1",
            "test-compact-ffmpeg.ps1 -CompactDir artifacts/portable/nLink/win-x64/ffmpeg",
            "validate-upgrade-uninstall.ps1", "verify-release-assets.ps1", "Retained files do not match",
            "Expected exactly one packaged Go bridge", "$bridgeHash -ne $env:GO_BRIDGE_SHA256", "BRIDGE-SHA256.txt",
            "name: release-assets", "path: artifacts/releases/",
        })
        {
            var index = job.IndexOf(required, StringComparison.Ordinal);
            Assert.True(index > previous, $"Missing or out-of-order Go qualification step: {required}");
            previous = index;
        }
        var install = Job("installer_smoke");
        foreach (var hash in new[] { "setup", "zip", "bridge" })
        {
            Assert.Contains($"{hash}_sha256: ${{{{ steps.pins.outputs.{hash} }}}}", job);
            Assert.Contains($"needs.go_release.outputs.{hash}_sha256", install);
        }
        Assert.Contains("verify-release-assets.ps1 -Version $env:NLINK_VERSION", install);
        Assert.Contains("(Get-FileHash $installerExe).Hash -ne $env:GO_SETUP_SHA256", install);
        Assert.Contains("(Get-FileHash $zip).Hash -ne $env:GO_ZIP_SHA256", install);
        Assert.Contains("Downloaded release files differ", install);
        Assert.Contains("Assert-GoInstalledLayout $dir $stage $env:GO_BRIDGE_SHA256", install);
        Assert.Contains("--self-test", install);
        Assert.Contains("Silent uninstall failed", install);
        Assert.Contains("Go bridge remains after uninstall", install);
        Assert.DoesNotContain("node.exe", install);
    }

    [Fact]
    public void AcceptanceMatrix_RunsBothSublanesAwayFromPackaging()
    {
        var acceptance = Job("file_transfer_acceptance");
        var lanes = File.ReadAllText(Path.Combine(FindRepoRoot(), "tools", "Test-Lanes.ps1"));
        var aggregate = Regex.Match(lanes, "(?s)\"FileTransferAcceptanceFake\" \\{(.*?)\\}").Groups[1].Value;
        var expected = Regex.Matches(aggregate, "-Name \"(FileTransfer\\w+)\"")
            .Select(match => match.Groups[1].Value).ToArray();
        var actual = Regex.Matches(acceptance, @"(?m)^          - (FileTransfer\w+)\r?$")
            .Select(match => match.Groups[1].Value).ToArray();

        Assert.Equal(new[] { "FileTransferAcceptanceScenarios", "FileTransferEvidenceIntegrity" }, expected);
        Assert.Equal(expected, actual);
        Assert.Contains("needs: runtime_contracts", acceptance);
        Assert.Contains("fail-fast: false", acceptance);
        Assert.Contains("name: ci-bridge-bundle", acceptance);
        Assert.Contains("-Lane $env:NLINK_ACCEPTANCE_LANE -Configuration Release -NoBuild", acceptance);
        Assert.DoesNotContain("continue-on-error:", acceptance);
        Assert.Matches(@"(?s)Upload file-transfer acceptance results.*?if: always\(\).*?name: filetransfer-acceptance-\$\{\{ matrix.lane \}\}", acceptance);
        Assert.Contains("**/filetransfer-acceptance-results*.trx", acceptance);
        Assert.DoesNotContain("filetransfer-acceptance-results", Job("smoke"));
    }

    [Theory]
    [InlineData("powershell", 0)]
    [InlineData("powershell", 17)]
    [InlineData("pwsh", 0)]
    [InlineData("pwsh", 17)]
    public async Task AnalyzerStep_RetainsNativePerTestProgressAndPropagatesFailure(string host, int exitCode)
    {
        if (!OperatingSystem.IsWindows()) return;

        var fixture = Path.Combine(Path.GetTempPath(), "nlink-ci-analyzer", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(fixture, "tools"));
        try
        {
            File.Copy(Path.Combine(FindRepoRoot(), "tools", "Test-Lanes.ps1"), Path.Combine(fixture, "tools", "Test-Lanes.ps1"));
            File.WriteAllText(Path.Combine(fixture, "nLink.sln"), "");
            File.WriteAllText(Path.Combine(fixture, "VERSION"), "0.7.0");
            var script = """
                param([string]$Fixture, [int]$FixtureExitCode)
                $ErrorActionPreference = 'Stop'
                Set-Location -LiteralPath $Fixture
                $env:NLINK_ANALYZER_LANE = 'FileTransferAnalyzerAuthority'
                function global:dotnet {
                    if ($args -notcontains 'OpsSuite=RetainedAuthorityProof' -or
                        $args -notcontains 'console;verbosity=detailed' -or
                        $args -notcontains 'trx;LogFilePrefix=filetransfer-analyzer-results-authority') {
                        throw 'Analyzer invocation changed'
                    }
                    & $env:ComSpec /d /c 'echo Passed CI_progress_fixture [1 ms]'
                    $global:LASTEXITCODE = $FixtureExitCode
                }
                """ + Environment.NewLine + StepScript("analyzer", "File-transfer analyzer contract tests");
            var result = await RunPowerShellScriptTextAsync(script, [fixture, exitCode.ToString()], host);
            Assert.Equal(exitCode == 0, result.ExitCode == 0);
            var progress = File.ReadAllText(Path.Combine(fixture, "artifacts", "ci-analyzer", "progress.log"));
            Assert.Contains("Passed CI_progress_fixture [1 ms]", progress);
            Assert.Contains("Passed CI_progress_fixture [1 ms]", result.Stdout);
            if (exitCode != 0) Assert.Contains("exit code 17", result.Stdout + result.Stderr);
        }
        finally
        {
            TryDeleteDirectory(fixture);
        }
    }

    [Theory]
    [InlineData("powershell", "success", "success", "success", true)]
    [InlineData("powershell", "failure", "success", "success", false)]
    [InlineData("powershell", "success", "failure", "success", false)]
    [InlineData("powershell", "success", "skipped", "success", false)]
    [InlineData("powershell", "success", "cancelled", "success", false)]
    [InlineData("powershell", "success", "success", "failure", false)]
    [InlineData("powershell", "success", "success", "skipped", false)]
    [InlineData("powershell", "success", "success", "cancelled", false)]
    [InlineData("pwsh", "success", "success", "success", true)]
    [InlineData("pwsh", "failure", "success", "success", false)]
    [InlineData("pwsh", "success", "failure", "success", false)]
    [InlineData("pwsh", "success", "skipped", "success", false)]
    [InlineData("pwsh", "success", "cancelled", "success", false)]
    [InlineData("pwsh", "success", "success", "failure", false)]
    [InlineData("pwsh", "success", "success", "skipped", false)]
    [InlineData("pwsh", "success", "success", "cancelled", false)]
    public async Task ReleaseAdmission_RejectsFailedSkippedOrCancelledDependencies(
        string host, string runtime, string analyzer, string acceptance, bool admitted)
    {
        if (!OperatingSystem.IsWindows()) return;

        var script = """
            param([string]$RuntimeResult, [string]$AnalyzerResult, [string]$AcceptanceResult)
            $ErrorActionPreference = 'Stop'
            $env:RUNTIME_RESULT = $RuntimeResult
            $env:ANALYZER_RESULT = $AnalyzerResult
            $env:ACCEPTANCE_RESULT = $AcceptanceResult
            """ + Environment.NewLine + StepScript("smoke", "Require runtime, analyzer and file-transfer acceptance");
        var result = await RunPowerShellScriptTextAsync(script, [runtime, analyzer, acceptance], host);
        Assert.Equal(admitted, result.ExitCode == 0);
        if (!admitted) Assert.Contains("Required qualification failed", result.Stdout + result.Stderr);
    }

    private static string Workflow() => File.ReadAllText(Path.Combine(FindRepoRoot(), ".github", "workflows", "ci.yml"));

    private static string Job(string id)
    {
        var match = Regex.Match(Workflow(), $@"(?ms)^  {Regex.Escape(id)}:\r?\n(.*?)(?=^  [a-z_]+:\r?$|\z)");
        Assert.True(match.Success, $"Missing CI job: {id}");
        return match.Groups[1].Value;
    }

    private static string StepScript(string job, string name)
    {
        var step = Regex.Match(Job(job), $@"(?ms)^      - name: {Regex.Escape(name)}\r?\n(.*?)(?=^      - name:|\z)");
        Assert.True(step.Success, $"Missing CI step: {name}");
        var script = Regex.Match(step.Groups[1].Value, @"(?ms)^        run: \|\r?\n(.*)");
        Assert.True(script.Success, $"Missing CI step script: {name}");
        return Regex.Replace(script.Groups[1].Value, @"(?m)^          ", "");
    }
}
