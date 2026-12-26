using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NLink.Infra.Nkn;

internal sealed record GoBridgeBundle(string DirectoryPath, string Sha256)
{
    public const string ExecutableName = "nkn-bridge.exe";

    public static GoBridgeBundle? Packaged { get; } = FromBuild();

    private static GoBridgeBundle? FromBuild()
    {
        var pin = typeof(GoBridgeBundle).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .SingleOrDefault(a => a.Key == "NLinkGoBridgeSha256");
        return pin is null ? null : new GoBridgeBundle(
            Path.Combine(AppContext.BaseDirectory, "bridge", "win-x64"), pin.Value ?? "");
    }
}

internal sealed class BridgeBundleManifest
{
    [JsonPropertyName("manifestVersion")]
    public int ManifestVersion { get; init; }

    [JsonPropertyName("appVersion")]
    public string? AppVersion { get; init; }

    [JsonPropertyName("buildTimestampUtc")]
    public string? BuildTimestampUtc { get; init; }

    [JsonPropertyName("bridgeScriptSha256")]
    public string? BridgeScriptSha256 { get; init; }

    [JsonPropertyName("runtime")]
    public string? Runtime { get; init; }

    [JsonPropertyName("engine")]
    public string? Engine { get; init; }

    [JsonPropertyName("bridgeExecutableSha256")]
    public string? BridgeExecutableSha256 { get; init; }

    [JsonPropertyName("goVersion")]
    public string? GoVersion { get; init; }

    [JsonPropertyName("nodeVersion")]
    public string? NodeVersion { get; init; }

    [JsonPropertyName("capabilities")]
    public BridgeBundleManifestCapabilities? Capabilities { get; init; }
}

internal sealed class BridgeBundleManifestCapabilities
{
    [JsonPropertyName("ownerPidWatchdog")]
    public bool OwnerPidWatchdog { get; init; }

    [JsonPropertyName("killOnCloseJob")]
    public bool KillOnCloseJob { get; init; }
}

internal sealed class BridgeBundleIdentity
{
    private BridgeBundleIdentity(
        string bridgeScriptPath,
        string manifestPath,
        string actualScriptSha256,
        string manifestStatus,
        string manifestReason,
        int? manifestVersion,
        string? appVersion,
        string? buildTimestampUtc,
        string? manifestScriptSha256,
        string? nodeVersion,
        bool ownerPidWatchdog,
        bool killOnCloseJob,
        bool isGo)
    {
        IsGo = isGo;
        BridgeScriptPath = bridgeScriptPath;
        ManifestPath = manifestPath;
        ActualScriptSha256 = actualScriptSha256;
        ManifestStatus = manifestStatus;
        ManifestReason = manifestReason;
        ManifestVersion = manifestVersion;
        AppVersion = appVersion;
        BuildTimestampUtc = buildTimestampUtc;
        ManifestScriptSha256 = manifestScriptSha256;
        NodeVersion = nodeVersion;
        OwnerPidWatchdog = ownerPidWatchdog;
        KillOnCloseJob = killOnCloseJob;
    }

    public string BridgeScriptPath { get; }
    public bool IsGo { get; }

    public string ManifestPath { get; }

    public string ActualScriptSha256 { get; }

    public string ManifestStatus { get; }

    public string ManifestReason { get; }

    public int? ManifestVersion { get; }

    public string? AppVersion { get; }

    public string? BuildTimestampUtc { get; }

    public string? ManifestScriptSha256 { get; }

    public string? NodeVersion { get; }

    public bool OwnerPidWatchdog { get; }

    public bool KillOnCloseJob { get; }

    public bool HasMismatch => !string.Equals(ManifestStatus, "ok", StringComparison.Ordinal);

    public static BridgeBundleIdentity Load(string bridgeScriptPath) => Load(bridgeScriptPath, null);

    public static BridgeBundleIdentity Load(GoBridgeBundle bundle)
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("The Go bridge requires Windows x64.");
        if (!Path.IsPathFullyQualified(bundle.DirectoryPath))
            throw new InvalidOperationException("The Go bridge requires an absolute package directory.");

        return Load(Path.Combine(bundle.DirectoryPath, GoBridgeBundle.ExecutableName), bundle.Sha256 ?? "");
    }

    private static BridgeBundleIdentity Load(string bridgeScriptPath, string? goPin)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bridgeScriptPath);

        var resolvedScriptPath = Path.GetFullPath(bridgeScriptPath);
        var manifestPath = Path.Combine(Path.GetDirectoryName(resolvedScriptPath) ?? Environment.CurrentDirectory, "bridge-manifest.json");
        var isGo = goPin is not null;
        var actualScriptSha256 = "";
        if (isGo && !File.Exists(resolvedScriptPath))
            return InvalidGo("executable_missing");

        if (!File.Exists(manifestPath))
        {
            return Create(
                manifestStatus: "manifest_missing",
                manifestReason: "missing",
                manifestVersion: null,
                appVersion: null,
                buildTimestampUtc: null,
                manifestScriptSha256: null,
                nodeVersion: null,
                ownerPidWatchdog: false,
                killOnCloseJob: false);
        }

        try
        {
            actualScriptSha256 = ComputeSha256Hex(resolvedScriptPath);
            var manifest = JsonSerializer.Deserialize<BridgeBundleManifest>(
                File.ReadAllText(manifestPath),
                isGo ? JsonSerializerOptions.Default : new JsonSerializerOptions(JsonSerializerDefaults.Web));

            if (manifest is null)
            {
                return Create(
                    manifestStatus: "manifest_invalid",
                    manifestReason: "null_document",
                    manifestVersion: null,
                    appVersion: null,
                    buildTimestampUtc: null,
                    manifestScriptSha256: null,
                    nodeVersion: null,
                    ownerPidWatchdog: false,
                    killOnCloseJob: false);
            }

            var manifestScriptSha256 = NormalizeHash(isGo ? manifest.BridgeExecutableSha256 : manifest.BridgeScriptSha256);
            var ownerPidWatchdog = manifest.Capabilities?.OwnerPidWatchdog ?? false;
            var killOnCloseJob = manifest.Capabilities?.KillOnCloseJob ?? false;

            if (isGo)
            {
                var dir = Path.GetDirectoryName(resolvedScriptPath)!;
                var version = typeof(GoBridgeBundle).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
                if (manifest.ManifestVersion != 2 || manifest.Engine != "go" || manifest.Runtime != "win-x64" ||
                    string.IsNullOrWhiteSpace(manifest.GoVersion) || string.IsNullOrWhiteSpace(version) ||
                    manifest.AppVersion != version.Split('+')[0] || manifest.NodeVersion is not null ||
                    manifest.BridgeScriptSha256 is not null)
                    return InvalidGo("go_manifest_invalid");
                if (File.Exists(Path.Combine(dir, "index.js")) || File.Exists(Path.Combine(dir, "node.exe")))
                    return InvalidGo("mixed_runtime");
                if (!string.Equals(actualScriptSha256, goPin, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(actualScriptSha256, manifestScriptSha256, StringComparison.OrdinalIgnoreCase))
                    return InvalidGo("executable_hash_mismatch");
            }
            else if (manifest.ManifestVersion != 1 || manifest.Engine is not null ||
                manifest.BridgeExecutableSha256 is not null || manifest.GoVersion is not null ||
                string.IsNullOrWhiteSpace(manifestScriptSha256) || string.IsNullOrWhiteSpace(manifest.NodeVersion))
            {
                return Create(
                    manifestStatus: "manifest_invalid",
                    manifestReason: "missing_required_fields",
                    manifestVersion: manifest.ManifestVersion <= 0 ? null : manifest.ManifestVersion,
                    appVersion: NormalizeText(manifest.AppVersion),
                    buildTimestampUtc: NormalizeText(manifest.BuildTimestampUtc),
                    manifestScriptSha256: manifestScriptSha256,
                    nodeVersion: NormalizeText(manifest.NodeVersion),
                    ownerPidWatchdog: ownerPidWatchdog,
                    killOnCloseJob: killOnCloseJob);
            }

            if (!ownerPidWatchdog || !killOnCloseJob)
            {
                return Create(
                    manifestStatus: "capability_mismatch",
                    manifestReason: "required_capability_missing",
                    manifestVersion: manifest.ManifestVersion,
                    appVersion: NormalizeText(manifest.AppVersion),
                    buildTimestampUtc: NormalizeText(manifest.BuildTimestampUtc),
                    manifestScriptSha256: manifestScriptSha256,
                    nodeVersion: NormalizeText(manifest.NodeVersion),
                    ownerPidWatchdog: ownerPidWatchdog,
                    killOnCloseJob: killOnCloseJob);
            }

            if (!string.Equals(actualScriptSha256, manifestScriptSha256, StringComparison.OrdinalIgnoreCase))
            {
                return Create(
                    manifestStatus: "script_hash_mismatch",
                    manifestReason: "bridge_script_sha256_mismatch",
                    manifestVersion: manifest.ManifestVersion,
                    appVersion: NormalizeText(manifest.AppVersion),
                    buildTimestampUtc: NormalizeText(manifest.BuildTimestampUtc),
                    manifestScriptSha256: manifestScriptSha256,
                    nodeVersion: NormalizeText(manifest.NodeVersion),
                    ownerPidWatchdog: ownerPidWatchdog,
                    killOnCloseJob: killOnCloseJob);
            }

            return Create(
                manifestStatus: "ok",
                manifestReason: "ok",
                manifestVersion: manifest.ManifestVersion,
                appVersion: NormalizeText(manifest.AppVersion),
                buildTimestampUtc: NormalizeText(manifest.BuildTimestampUtc),
                manifestScriptSha256: manifestScriptSha256,
                nodeVersion: NormalizeText(manifest.NodeVersion),
                ownerPidWatchdog: ownerPidWatchdog,
                killOnCloseJob: killOnCloseJob);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return Create(
                manifestStatus: "manifest_malformed",
                manifestReason: ex.GetType().Name,
                manifestVersion: null,
                appVersion: null,
                buildTimestampUtc: null,
                manifestScriptSha256: null,
                nodeVersion: null,
                ownerPidWatchdog: false,
                killOnCloseJob: false);
        }

        BridgeBundleIdentity InvalidGo(string reason) =>
            Create(reason, reason, null, null, null, null, null, false, false);

        BridgeBundleIdentity Create(
            string manifestStatus,
            string manifestReason,
            int? manifestVersion,
            string? appVersion,
            string? buildTimestampUtc,
            string? manifestScriptSha256,
            string? nodeVersion,
            bool ownerPidWatchdog,
            bool killOnCloseJob)
        {
            return new BridgeBundleIdentity(
                bridgeScriptPath: resolvedScriptPath,
                manifestPath: manifestPath,
                actualScriptSha256: actualScriptSha256,
                manifestStatus: manifestStatus,
                manifestReason: manifestReason,
                manifestVersion: manifestVersion,
                appVersion: appVersion,
                buildTimestampUtc: buildTimestampUtc,
                manifestScriptSha256: manifestScriptSha256,
                nodeVersion: nodeVersion,
                ownerPidWatchdog: ownerPidWatchdog,
                killOnCloseJob: killOnCloseJob,
                isGo: isGo);
        }
    }

    // Keep Windows write/delete sharing denied from the final hash through Process.Start.
    internal FileStream? LockGoImageForLaunch()
    {
        if (!IsGo)
            return null;
        if (HasMismatch || (File.GetAttributes(BridgeScriptPath) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("Untrusted Go bridge image.");

        var image = File.OpenRead(BridgeScriptPath);
        try
        {
            if (!string.Equals(Convert.ToHexString(SHA256.HashData(image)), ActualScriptSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Go bridge changed after integrity verification.");
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    public string BuildStructuredLogFields()
    {
        if (IsGo)
        {
            return $"; bridge_runtime=go; manifest_status={ManifestStatus}; manifest_reason={ManifestReason}" +
                $"; manifest_version={FormatNullableInt(ManifestVersion)}; app_version={FormatNullable(AppVersion)}" +
                $"; owner_pid_watchdog={FormatBool(OwnerPidWatchdog)}; kill_on_close_job={FormatBool(KillOnCloseJob)}";
        }

        return
            $"; bridge_script_path={BridgeScriptPath}" +
            $"; bridge_manifest_path={ManifestPath}" +
            $"; manifest_status={ManifestStatus}" +
            $"; manifest_reason={ManifestReason}" +
            $"; manifest_version={FormatNullableInt(ManifestVersion)}" +
            $"; app_version={FormatNullable(AppVersion)}" +
            $"; build_timestamp_utc={FormatNullable(BuildTimestampUtc)}" +
            $"; bridge_script_sha256={ActualScriptSha256}" +
            $"; manifest_bridge_script_sha256={FormatNullable(ManifestScriptSha256)}" +
            $"; node_version={FormatNullable(NodeVersion)}" +
            $"; owner_pid_watchdog={FormatBool(OwnerPidWatchdog)}" +
            $"; kill_on_close_job={FormatBool(KillOnCloseJob)}";
    }

    private static string ComputeSha256Hex(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static string? NormalizeHash(string? value)
    {
        var trimmed = NormalizeText(value);
        return trimmed?.ToLowerInvariant();
    }

    private static string? NormalizeText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.Trim();
    }

    private static string FormatNullable(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? "(none)" : value;
    }

    private static string FormatNullableInt(int? value)
    {
        return value?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "(none)";
    }

    private static string FormatBool(bool value)
    {
        return value ? "true" : "false";
    }
}

internal static class BridgeBundleStartupGuard
{
    public const string IntegrityFailureCodePrefix = "bridge_bundle_integrity_failed";

    public static void EnsureTrustedForStartup(
        BridgeBundleIdentity identity,
        Action<string> log,
        Action<string, string?> recordBridgeFailure)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(recordBridgeFailure);

        if (!identity.HasMismatch)
        {
            return;
        }

        var errorCode = $"{IntegrityFailureCodePrefix}:{identity.ManifestStatus}";
        log($"event=bridge_bundle_start_blocked; classification=installed_payload_drift; reason={identity.ManifestStatus}{identity.BuildStructuredLogFields()}");
        NknRuntimeDiagnostics.SetLastError($"NKN_START_FAILED: {errorCode}");
        recordBridgeFailure(errorCode, "The bundled NKN bridge failed integrity verification. Please reinstall nLink.");
        throw new InvalidOperationException($"Bundled NKN bridge failed integrity verification ({identity.ManifestStatus}). Please reinstall nLink.");
    }
}
