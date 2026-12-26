using System.Diagnostics;
using System.Text;
using NLink.Core.Configuration;
using NLink.Core.Resources;

namespace NLink.Infra.Nkn;

internal sealed class BridgeSupervisor : IBridgeProcessRunner
{
    private const int ShutdownWaitMilliseconds = 2000;

    private readonly object gate = new();
    private readonly BridgeSupervisorCallbacks callbacks;
    private readonly Func<string> resolveNodePath;
    private readonly Func<string, CancellationToken, Task> onStdoutJsonLineAsync;
    private readonly Func<BridgeBinaryFrame, CancellationToken, Task> onStdoutBinaryFrameAsync;
    private readonly Func<string, string, bool, CancellationToken, Task> onStderrLineAsync;
    private readonly Func<string> getCleanupReasonPrefix;
    private readonly Func<bool> isDisposed;
    private readonly Func<bool> isShuttingDown;
    private readonly Func<string> getReliabilityModeHint;
    private readonly Func<double?> getCurrentUptimeMs;

    private Process? process;
    private Task? stdoutReaderTask;
    private Task? stderrReaderTask;
    private CancellationTokenSource? readerLoopCts;
    private BridgeStdioWriter? stdinWriter;
    private WindowsKillOnCloseProcessJob? processLifetimeGuard;
    private bool forcedKillRequested;
    private long currentBridgeSpawnTicks;
    private long currentProcessEpoch;
    private int trackedBridgePid;
    private long trackedBridgeStartTimeUtcFileTime;

    public BridgeSupervisor(
        BridgeSupervisorCallbacks callbacks,
        Func<string> resolveNodePath,
        Func<string, CancellationToken, Task> onStdoutJsonLineAsync,
        Func<BridgeBinaryFrame, CancellationToken, Task> onStdoutBinaryFrameAsync,
        Func<string, string, bool, CancellationToken, Task> onStderrLineAsync,
        Func<string> getCleanupReasonPrefix,
        Func<bool> isDisposed,
        Func<bool> isShuttingDown,
        Func<string> getReliabilityModeHint,
        Func<double?> getCurrentUptimeMs)
    {
        this.callbacks = callbacks;
        this.resolveNodePath = resolveNodePath;
        this.onStdoutJsonLineAsync = onStdoutJsonLineAsync;
        this.onStdoutBinaryFrameAsync = onStdoutBinaryFrameAsync;
        this.onStderrLineAsync = onStderrLineAsync;
        this.getCleanupReasonPrefix = getCleanupReasonPrefix;
        this.isDisposed = isDisposed;
        this.isShuttingDown = isShuttingDown;
        this.getReliabilityModeHint = getReliabilityModeHint;
        this.getCurrentUptimeMs = getCurrentUptimeMs;
    }

    public bool WasForcedKillRequested
    {
        get
        {
            lock (gate)
            {
                return forcedKillRequested;
            }
        }
    }

    public bool IsProcessRunning
    {
        get
        {
            lock (gate)
            {
                return process is not null && !process.HasExited;
            }
        }
    }

    public int? CurrentPid
    {
        get
        {
            lock (gate)
            {
                try
                {
                    return process is not null && !process.HasExited ? process.Id : null;
                }
                catch
                {
                    return null;
                }
            }
        }
    }

    public long CurrentSpawnTicks
    {
        get
        {
            lock (gate)
            {
                return currentBridgeSpawnTicks;
            }
        }
    }

    public BridgeProcessDebugState GetDebugStateForTests()
    {
        lock (gate)
        {
            return new BridgeProcessDebugState(
                HasProcessReference: process is not null,
                HasStdinReference: stdinWriter is not null,
                HasStdoutReaderTaskReference: stdoutReaderTask is not null,
                HasStderrReaderTaskReference: stderrReaderTask is not null,
                TrackedPid: trackedBridgePid);
        }
    }

    public (BridgeStdioWriter Writer, Process Process) GetActiveIoOrThrow()
    {
        lock (gate)
        {
            var w = stdinWriter ?? throw new InvalidOperationException("NKN bridge is not running.");
            var p = process ?? throw new InvalidOperationException("NKN bridge is not running.");
            if (p.HasExited)
            {
                throw new InvalidOperationException("NKN bridge process is not available.");
            }

            return (w, p);
        }
    }

    public async Task EnsureStartedAsync(BridgeBundleIdentity bundle, CancellationToken ct)
    {
        BridgeBundleStartupGuard.EnsureTrustedForStartup(bundle, callbacks.Log, callbacks.RecordBridgeFailure);
        ct.ThrowIfCancellationRequested();
        Process? existing;
        lock (gate)
        {
            existing = process;
            if (existing is not null && !existing.HasExited && stdinWriter is not null)
            {
                callbacks.Log($"double_spawn_prevented (reuse_existing_bridge pid={existing.Id})");
                callbacks.EmitBridgeLifecycle(new BridgeLifecycleEvent(
                    BridgeLifecycleEventKind.Spawned,
                    BridgeStartMode.Warm,
                    existing.Id,
                    ReadyTimeMs: null,
                    PingRttMs: null,
                    UptimeMs: getCurrentUptimeMs(),
                    ExitCode: null,
                    ExitReasonKind: null,
                    ExitReasonText: string.Empty));
                return;
            }
        }

        var startInfo = CreateStartInfo(bundle, resolveNodePath);

        // Retire old readers before launching. Never leave a new, untracked
        // process alive while awaiting cleanup of a previous generation.
        await CleanupStateAsync(waitForReaders: true, "start_replace").ConfigureAwait(false);
        var newProcess = new Process
        {
            StartInfo = startInfo,
            EnableRaisingEvents = true,
        };
        newProcess.Exited += OnBridgeProcessExited;

        BridgeStdioWriter? newStdinWriter = null;
        WindowsKillOnCloseProcessJob? newProcessLifetimeGuard = null;
        var launched = false;
        try
        {
            using (bundle.LockGoImageForLaunch())
            {
                ct.ThrowIfCancellationRequested();
                launched = newProcess.Start();
                if (!launched)
                    throw new InvalidOperationException("Failed to start NKN bridge process.");
            }
            newStdinWriter = new BridgeStdioWriter(newProcess.StandardInput.BaseStream, leaveOpen: true);
            newProcessLifetimeGuard = WindowsKillOnCloseProcessJob.TryAttach(newProcess, callbacks.Log);
            ct.ThrowIfCancellationRequested();
        }
        catch
        {
            newProcess.Exited -= OnBridgeProcessExited;
            newProcessLifetimeGuard?.Dispose();
            if (launched)
                await TryKillDetachedBridgeProcessIfStillRunningAsync(newProcess, "start_failed").ConfigureAwait(false);
            newStdinWriter?.Dispose();
            newProcess.Dispose();
            throw;
        }

        var newReaderLoopCts = new CancellationTokenSource();
        var readerToken = newReaderLoopCts.Token;

        lock (gate)
        {
            process = newProcess;
            stdinWriter = newStdinWriter;
            processLifetimeGuard = newProcessLifetimeGuard;
            forcedKillRequested = false;
            currentBridgeSpawnTicks = Stopwatch.GetTimestamp();
            currentProcessEpoch = NextProcessEpoch(currentProcessEpoch);
            trackedBridgePid = newProcess.Id;
            trackedBridgeStartTimeUtcFileTime = SafeGetStartTimeUtcFileTime(newProcess);
            readerLoopCts = newReaderLoopCts;
            ActiveRuntimeCounters.IncBridgeIoReaders();
            stdoutReaderTask = Task.Run(() => ReadStdoutLoopAsync(newProcess, readerToken), CancellationToken.None);
            ActiveRuntimeCounters.IncBridgeIoReaders();
            stderrReaderTask = Task.Run(() => ReadStderrLoopAsync(newProcess, readerToken), CancellationToken.None);
        }

        NknRuntimeDiagnostics.SetBridgeProcessInfo(newProcess.Id, nodeVersion: null);
        callbacks.EmitBridgeLifecycle(new BridgeLifecycleEvent(
            BridgeLifecycleEventKind.Spawned,
            BridgeStartMode.Cold,
            newProcess.Id,
            ReadyTimeMs: null,
            PingRttMs: null,
            UptimeMs: null,
            ExitCode: null,
            ExitReasonKind: null,
            ExitReasonText: string.Empty));

        callbacks.Log(bundle.IsGo
            ? $"Bridge process started (pid={newProcess.Id}, runtime=go)"
            : $"Bridge process started (pid={newProcess.Id}, node={Path.GetFileName(startInfo.FileName)}, script={bundle.BridgeScriptPath})");
    }

    internal static ProcessStartInfo CreateStartInfo(BridgeBundleIdentity bundle, Func<string> resolveNodePath)
    {
        var path = bundle.BridgeScriptPath;
        var start = new ProcessStartInfo
        {
            FileName = bundle.IsGo ? path : resolveNodePath(),
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(path)!,
        };
        if (!bundle.IsGo)
            start.ArgumentList.Add(path);
        ScrubUnsafeBridgeEnvironment(start.Environment);
        start.Environment["NLINK_BRIDGE_OWNER_PID"] = Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return start;
    }

    private static long NextProcessEpoch(long current)
        => current <= 0 ? 1 : checked(current + 1);

    public BridgeProcessEpochIdentity CurrentProcessIdentity
    {
        get
        {
            lock (gate)
            {
                if (process is null ||
                    process.HasExited ||
                    stdinWriter is null ||
                    currentProcessEpoch <= 0)
                {
                    return default;
                }

                return new BridgeProcessEpochIdentity(
                    currentProcessEpoch,
                    process.Id,
                    currentBridgeSpawnTicks);
            }
        }
    }

    public BridgeProcessSubmissionSnapshot GetActiveSubmissionSnapshotOrThrow()
    {
        lock (gate)
        {
            var writer = stdinWriter ??
                         throw new InvalidOperationException("NKN bridge is not running.");
            var currentProcess = process ??
                                 throw new InvalidOperationException("NKN bridge is not running.");
            if (currentProcess.HasExited || currentProcessEpoch <= 0)
            {
                throw new InvalidOperationException("NKN bridge process is not available.");
            }

            return new BridgeProcessSubmissionSnapshot(
                writer,
                new BridgeProcessEpochIdentity(
                    currentProcessEpoch,
                    currentProcess.Id,
                    currentBridgeSpawnTicks));
        }
    }

    private static void ScrubUnsafeBridgeEnvironment(IDictionary<string, string?> environment)
    {
        if (ReleaseOverridePolicy.UnsafeOverridesAllowed)
        {
            return;
        }

        var unsafeKeys = environment.Keys
            .Where(IsUnsafeBridgeEnvironmentKey)
            .ToArray();
        foreach (var key in unsafeKeys)
        {
            if (!string.IsNullOrWhiteSpace(environment[key]) &&
                !ReleaseOverridePolicy.AllowUnsafeOverride(key, source: "bridge_env", category: "bridge_child_environment"))
            {
                environment.Remove(key);
            }
        }
    }

    private static bool IsUnsafeBridgeEnvironmentKey(string key)
        => key.StartsWith("NLINK_NKN_", StringComparison.OrdinalIgnoreCase) ||
           key.StartsWith("NLINK_FILETRANSFER_", StringComparison.OrdinalIgnoreCase) ||
           key.StartsWith("NLINK_SCREENSHARE_UNSAFE_", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(key, "NLINK_BRIDGE_REUSE_MODE", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(key, "NLINK_BRIDGE_KEEPALIVE_IDLE_TIMEOUT_SECONDS", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(key, "NLINK_TRANSPORT", StringComparison.OrdinalIgnoreCase);

    public async Task RequestShutdownAndCleanupAsync(CancellationToken ct, string shutdownReason)
    {
        Process? processToClose;
        BridgeStdioWriter? writerToClose;
        lock (gate)
        {
            processToClose = process;
            writerToClose = stdinWriter;
        }

        if (processToClose is null)
        {
            return;
        }

        var shutdownLogFields = BuildBridgeBundleLogFields();
        var gracefulCompleted = false;
        var gracefulTimedOut = false;
        var forceKillRequestedForShutdown = false;
        callbacks.Log(
            $"event=bridge_shutdown_started; pid={SafeGetPid(processToClose)}; owner_pid={Environment.ProcessId}; reason={shutdownReason}; graceful_timeout_ms={ShutdownWaitMilliseconds}{shutdownLogFields}");

        var grace = TimeSpan.FromMilliseconds(ShutdownWaitMilliseconds);
        var started = Stopwatch.GetTimestamp();
        try
        {
            if (writerToClose is not null && !processToClose.HasExited)
            {
                // Shutdown belongs to this process, not a connected payload epoch.
                // Both bridges exit instead of acknowledging the command.
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                stop.CancelAfter(grace);
                await writerToClose.WriteJsonLineAsync("""{"cmd":"shutdown"}""", stop.Token)
                    .WaitAsync(stop.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            callbacks.Log(ShouldTreatAsExpectedShutdownNoise(ex)
                ? $"Bridge shutdown command ignored during teardown ({ex.GetType().Name})"
                : $"Bridge shutdown command failed ({ex.GetType().Name})");
        }

        try
        {
            if (!processToClose.HasExited)
            {
                var remaining = grace - Stopwatch.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero || !await WaitForProcessExitAsync(processToClose, remaining).ConfigureAwait(false))
                {
                    gracefulTimedOut = true;
                    callbacks.RecordBridgeFailure("bridge_shutdown_forced_kill", "Needed to close the local helper process.");
                    lock (gate)
                    {
                        if (ReferenceEquals(process, processToClose))
                            forcedKillRequested = true;
                    }
                    forceKillRequestedForShutdown = true;
                    callbacks.Log(
                        $"event=bridge_shutdown_force_kill; pid={SafeGetPid(processToClose)}; owner_pid={Environment.ProcessId}; reason={shutdownReason}; graceful_timed_out=true{shutdownLogFields}");
                    processToClose.Kill(entireProcessTree: true);
                    _ = await WaitForProcessExitAsync(processToClose, TimeSpan.FromMilliseconds(ShutdownWaitMilliseconds)).ConfigureAwait(false);
                }
                else
                {
                    gracefulCompleted = true;
                    callbacks.Log(
                        $"event=bridge_shutdown_graceful_completed; pid={SafeGetPid(processToClose)}; owner_pid={Environment.ProcessId}; reason={shutdownReason}{shutdownLogFields}");
                }
            }
            else
            {
                gracefulCompleted = true;
                callbacks.Log(
                    $"event=bridge_shutdown_graceful_completed; pid={SafeGetPid(processToClose)}; owner_pid={Environment.ProcessId}; reason={shutdownReason}; already_exited=true{shutdownLogFields}");
            }
        }
        catch (Exception ex)
        {
            callbacks.Log(ShouldTreatAsExpectedShutdownNoise(ex)
                ? $"Bridge process stop ignored during teardown ({ex.GetType().Name})"
                : $"Bridge process stop failed ({ex.GetType().Name})");
        }
        finally
        {
            try
            {
                var pid = processToClose.Id;
                var exitCodeText = "unknown";
                try
                {
                    if (processToClose.HasExited)
                    {
                        exitCodeText = processToClose.ExitCode.ToString();
                    }
                }
                catch
                {
                    exitCodeText = "unknown";
                }

                callbacks.Log(
                    $"event=bridge_shutdown_completed; pid={pid}; owner_pid={Environment.ProcessId}; reason={shutdownReason}; exit_code={exitCodeText}; graceful_completed={FormatBool(gracefulCompleted)}; graceful_timed_out={FormatBool(gracefulTimedOut)}; force_kill={FormatBool(forceKillRequestedForShutdown)}{shutdownLogFields}");
            }
            catch
            {
                // ignore logging issues
            }

            ProcessStateSnapshot? snapshot;
            lock (gate)
            {
                snapshot = ReferenceEquals(process, processToClose) ? DetachProcessStateSnapshotLocked() : null;
            }
            if (snapshot is not null)
                await CleanupDetachedProcessStateAsync(snapshot, waitForReaders: true, "disconnect").ConfigureAwait(false);
        }
    }

    public void CleanupState()
    {
        var snapshot = DetachProcessStateSnapshot();
        CleanupDetachedProcessState(snapshot, waitForReaders: false, cleanupReason: "sync_cleanup");
    }

    public Task CleanupStateAsync(bool waitForReaders, string cleanupReason)
    {
        var snapshot = DetachProcessStateSnapshot();
        return CleanupDetachedProcessStateAsync(snapshot, waitForReaders, cleanupReason);
    }

    public async Task<BridgeProcessEpochCleanupResult?>
        CleanupProcessEpochAsync(
        BridgeProcessEpochIdentity expectedIdentity,
        bool waitForReaders,
        string cleanupReason)
    {
        if (expectedIdentity.IsDefault)
        {
            return null;
        }

        ProcessStateSnapshot snapshot;
        lock (gate)
        {
            if (!TryGetTrackedProcessIdentityLocked(out var currentIdentity) ||
                currentIdentity != expectedIdentity)
            {
                return null;
            }

            snapshot = DetachProcessStateSnapshotLocked();
        }

        var processTerminated = await CleanupDetachedProcessStateAsync(
                snapshot,
                waitForReaders,
                cleanupReason)
            .ConfigureAwait(false);
        return new BridgeProcessEpochCleanupResult(
            expectedIdentity,
            processTerminated);
    }

    public void MarkForcedKillRequested()
    {
        lock (gate)
        {
            forcedKillRequested = true;
        }
    }

    public void ResetForcedKillFlag()
    {
        lock (gate)
        {
            forcedKillRequested = false;
        }
    }

    public void DetachReadersAndProcessForTestsCleanup()
    {
        CleanupState();
    }

    public void SetTrackedBridgeInfoForTests(int pid, long startTimeUtcFileTime)
    {
        lock (gate)
        {
            trackedBridgePid = pid;
            trackedBridgeStartTimeUtcFileTime = startTimeUtcFileTime;
        }
    }

    public (int pid, long startTimeUtcFileTime) GetTrackedBridgeInfoForTests()
    {
        lock (gate)
        {
            return (trackedBridgePid, trackedBridgeStartTimeUtcFileTime);
        }
    }

    internal static bool TryCleanupTrackedNodeProcessByPidForTests(int pid, long startTimeUtcFileTime)
    {
        return TryCleanupTrackedNodeProcessByPid(pid, startTimeUtcFileTime);
    }

    private async Task ReadStdoutLoopAsync(Process targetProcess, CancellationToken ct)
    {
        try
        {
            var reader = new BridgeMixedStreamReader();
            await reader.ReadAsync(
                targetProcess.StandardOutput.BaseStream,
                onStdoutJsonLineAsync,
                onStdoutBinaryFrameAsync,
                ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ShouldIgnoreReaderLoopException(targetProcess, ex))
        {
            // Normal during shutdown / force-kill / cleanup disposal.
        }
        catch (Exception ex)
        {
            var reason = ex is InvalidDataException
                ? "bridge_stdout_protocol_violation"
                : "bridge_stdout_reader_failed";
            callbacks.Log($"event=bridge_stdout_reader_failed; ex={ex.GetType().Name}; reason={reason}");
            callbacks.RecordBridgeFailure(reason, "The local helper process wrote invalid stdout data.");
            callbacks.OnUnexpectedExitDetected($"{reason}:{ex.GetType().Name}");
        }
        finally
        {
            ActiveRuntimeCounters.DecBridgeIoReaders();
        }
    }

    private async Task ReadStderrLoopAsync(Process targetProcess, CancellationToken ct)
    {
        try
        {
            var reader = new JsonlReader(Encoding.UTF8);
            await reader.ReadLinesAsync(
                targetProcess.StandardError.BaseStream,
                (line, token) => onStderrLineAsync(line, "stderr", true, token),
                ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ShouldIgnoreReaderLoopException(targetProcess, ex))
        {
            // stderr is diagnostic only; shutdown can dispose streams while reading
        }
        catch
        {
            // stderr is diagnostic only
        }
        finally
        {
            ActiveRuntimeCounters.DecBridgeIoReaders();
        }
    }

    private void OnBridgeProcessExited(object? sender, EventArgs e)
    {
        var p = sender as Process;
        Process? currentProcess;
        int? exitCode = null;
        bool forcedKill;
        long spawnTicksSnapshot;
        int? pidSnapshot;
        if (p is not null)
        {
            try
            {
                exitCode = p.ExitCode;
            }
            catch
            {
                exitCode = null;
            }
        }

        lock (gate)
        {
            currentProcess = process;
            if (p is not null && !ReferenceEquals(p, currentProcess))
            {
                callbacks.Log($"stale_bridge_exit_ignored (pid={SafeGetPid(p)})");
                return;
            }

            forcedKill = forcedKillRequested;
            spawnTicksSnapshot = currentBridgeSpawnTicks;
            pidSnapshot = p is not null ? p.Id : (process is { } proc ? proc.Id : null);
        }

        var exitClassification = BridgeExitClassifier.Classify(isShuttingDown(), forcedKill, exitCode);
        var uptimeMs = ElapsedSinceTicksMilliseconds(spawnTicksSnapshot);

        callbacks.Log($"Bridge process exited (pid={(pidSnapshot?.ToString() ?? "unknown")}, exit_code={(exitCode?.ToString() ?? "unknown")})");
        NknRuntimeDiagnostics.SetBridgeLastExit(exitCode, exitClassification.ReasonText);
        NknRuntimeDiagnostics.SetBridgeLastUptimeMs(uptimeMs);
        callbacks.EmitBridgeLifecycle(new BridgeLifecycleEvent(
            BridgeLifecycleEventKind.Exited,
            StartMode: null,
            Pid: pidSnapshot,
            ReadyTimeMs: null,
            PingRttMs: null,
            UptimeMs: uptimeMs,
            ExitCode: exitCode,
            ExitReasonKind: exitClassification.ReasonKind,
            ExitReasonText: exitClassification.ReasonText));
        callbacks.OnUnexpectedExitDetected(p is null || exitCode is null ? "bridge_process_exited" : $"bridge_process_exited:{exitCode.Value}");
    }

    private ProcessStateSnapshot DetachProcessStateSnapshot()
    {
        lock (gate)
        {
            return DetachProcessStateSnapshotLocked();
        }
    }

    private bool TryGetTrackedProcessIdentityLocked(
        out BridgeProcessEpochIdentity identity)
    {
        identity = default;
        if (process is not { } currentProcess ||
            currentProcessEpoch <= 0 ||
            currentBridgeSpawnTicks <= 0)
        {
            return false;
        }

        try
        {
            identity = new BridgeProcessEpochIdentity(
                currentProcessEpoch,
                currentProcess.Id,
                currentBridgeSpawnTicks);
            return !identity.IsDefault;
        }
        catch
        {
            identity = default;
            return false;
        }
    }

    private ProcessStateSnapshot DetachProcessStateSnapshotLocked()
    {
        var snapshot = new ProcessStateSnapshot(
            process,
            stdinWriter,
            processLifetimeGuard,
            stdoutReaderTask,
            stderrReaderTask,
            readerLoopCts,
            trackedBridgePid,
            trackedBridgeStartTimeUtcFileTime);

        process = null;
        stdinWriter = null;
        processLifetimeGuard = null;
        forcedKillRequested = false;
        currentBridgeSpawnTicks = 0;
        stdoutReaderTask = null;
        stderrReaderTask = null;
        readerLoopCts = null;
        trackedBridgePid = 0;
        trackedBridgeStartTimeUtcFileTime = 0;
        return snapshot;
    }

    private void CleanupDetachedProcessState(ProcessStateSnapshot snapshot, bool waitForReaders, string cleanupReason)
    {
        try { snapshot.ReaderLoopCts?.Cancel(); } catch { }
        try { snapshot.ProcessLifetimeGuard?.Dispose(); } catch { }
        if (snapshot.Process is { } p)
        {
            TryKillDetachedBridgeProcessIfStillRunning(p, cleanupReason);
        }
        else
        {
            TryKillTrackedOrphanBridgeProcess(snapshot.TrackedPid, snapshot.TrackedStartTimeUtcFileTime, cleanupReason);
        }

        try { snapshot.Writer?.Dispose(); } catch { }
        try { snapshot.ReaderLoopCts?.Dispose(); } catch { }
        if (waitForReaders)
        {
            // Sync cleanup path is best-effort only.
        }

        if (snapshot.Process is not null)
        {
            try { snapshot.Process.Exited -= OnBridgeProcessExited; } catch { }
            try { snapshot.Process.Dispose(); } catch { }
        }
    }

    private async Task<bool> CleanupDetachedProcessStateAsync(
        ProcessStateSnapshot snapshot,
        bool waitForReaders,
        string cleanupReason)
    {
        try { snapshot.ReaderLoopCts?.Cancel(); } catch { }
        try { snapshot.ProcessLifetimeGuard?.Dispose(); } catch { }
        var processTerminated = false;
        if (snapshot.Process is { } p)
        {
            processTerminated =
                await TryKillDetachedBridgeProcessIfStillRunningAsync(
                        p,
                        cleanupReason)
                    .ConfigureAwait(false);
        }
        else
        {
            await TryKillTrackedOrphanBridgeProcessAsync(snapshot.TrackedPid, snapshot.TrackedStartTimeUtcFileTime, cleanupReason).ConfigureAwait(false);
        }

        try { snapshot.Writer?.Dispose(); } catch { }
        try { snapshot.ReaderLoopCts?.Dispose(); } catch { }
        if (waitForReaders)
        {
            await WaitForReaderLoopsAsync(snapshot.StdoutReaderTask, snapshot.StderrReaderTask, TimeSpan.FromSeconds(2))
                .ConfigureAwait(false);
        }

        if (snapshot.Process is not null)
        {
            try { snapshot.Process.Exited -= OnBridgeProcessExited; } catch { }
            try { snapshot.Process.Dispose(); } catch { }
        }

        return processTerminated;
    }

    private void TryKillDetachedBridgeProcessIfStillRunning(Process processToKill, string cleanupReason)
    {
        try
        {
            if (processToKill.HasExited)
            {
                return;
            }
        }
        catch
        {
            return;
        }

        try
        {
            callbacks.Log(
                $"event=bridge_shutdown_force_kill; pid={SafeGetPid(processToKill)}; owner_pid={Environment.ProcessId}; reason={cleanupReason}; graceful_timed_out=false; cleanup_path=detached_process{BuildBridgeBundleLogFields()}");
            lock (gate)
            {
                forcedKillRequested = true;
            }
            processToKill.Kill(entireProcessTree: true);
            processToKill.WaitForExit(ShutdownWaitMilliseconds);
        }
        catch (Exception ex)
        {
            callbacks.Log($"Bridge cleanup kill failed ({ex.GetType().Name})");
        }
    }

    private void TryKillTrackedOrphanBridgeProcess(int pid, long startTimeUtcFileTime, string cleanupReason)
    {
        if (pid <= 0)
        {
            return;
        }

        try
        {
            if (TryCleanupTrackedNodeProcessByPid(pid, startTimeUtcFileTime))
            {
                callbacks.Log(
                    $"event=bridge_shutdown_force_kill; pid={pid}; owner_pid={Environment.ProcessId}; reason={cleanupReason}; graceful_timed_out=false; cleanup_path=tracked_orphan{BuildBridgeBundleLogFields()}");
                lock (gate)
                {
                    forcedKillRequested = true;
                }
            }
        }
        catch (Exception ex)
        {
            callbacks.Log($"Orphan bridge cleanup failed ({ex.GetType().Name})");
        }
    }

    private static bool TryCleanupTrackedNodeProcessByPid(int pid, long startTimeUtcFileTime)
    {
        if (pid <= 0)
        {
            return false;
        }

        Process? orphan = null;
        try
        {
            orphan = Process.GetProcessById(pid);
            if (orphan.HasExited)
            {
                return false;
            }

            if (startTimeUtcFileTime > 0)
            {
                var actualStart = SafeGetStartTimeUtcFileTime(orphan);
                if (actualStart > 0 && actualStart != startTimeUtcFileTime)
                {
                    return false;
                }
            }

            var processName = SafeGetProcessName(orphan);
            if (!processName.StartsWith("node", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            orphan.Kill(entireProcessTree: true);
            orphan.WaitForExit(ShutdownWaitMilliseconds);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
        finally
        {
            try { orphan?.Dispose(); } catch { }
        }
    }

    private static async Task WaitForReaderLoopsAsync(Task? stdoutTask, Task? stderrTask, TimeSpan timeout)
    {
        var tasks = new System.Collections.Generic.List<Task>(2);
        if (stdoutTask is not null)
        {
            tasks.Add(stdoutTask);
        }

        if (stderrTask is not null)
        {
            tasks.Add(stderrTask);
        }

        if (tasks.Count == 0)
        {
            return;
        }

        try
        {
            await Task.WhenAll(tasks).WaitAsync(timeout).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort cleanup only.
        }
    }

    private bool ShouldIgnoreReaderLoopException(Process targetProcess, Exception ex)
    {
        if (ex is not IOException &&
            ex is not ObjectDisposedException &&
            ex is not InvalidOperationException &&
            ex is not OperationCanceledException)
        {
            return false;
        }

        if (isDisposed())
        {
            return true;
        }

        if (isShuttingDown())
        {
            return true;
        }

        try
        {
            return targetProcess.HasExited;
        }
        catch
        {
            return true;
        }
    }

    private bool ShouldTreatAsExpectedShutdownNoise(Exception ex)
    {
        if (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException or IOException)
        {
            return isDisposed() || isShuttingDown();
        }

        return false;
    }

    private static long SafeGetStartTimeUtcFileTime(Process process)
    {
        try
        {
            return process.StartTime.ToUniversalTime().ToFileTimeUtc();
        }
        catch
        {
            return 0;
        }
    }

    private static string SafeGetProcessName(Process process)
    {
        try
        {
            return process.ProcessName ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static async Task<bool> WaitForProcessExitAsync(Process processToWait, TimeSpan timeout)
    {
        try
        {
            using var cts = new CancellationTokenSource(timeout);
            await processToWait.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch
        {
            return false;
        }
    }

    private async Task<bool> TryKillDetachedBridgeProcessIfStillRunningAsync(
        Process processToKill,
        string cleanupReason)
    {
        try
        {
            if (processToKill.HasExited)
            {
                return true;
            }
        }
        catch
        {
            return false;
        }

        try
        {
            callbacks.Log($"Cleaning bridge process during {cleanupReason} (pid={processToKill.Id})");
            lock (gate)
            {
                forcedKillRequested = true;
            }

            processToKill.Kill(entireProcessTree: true);
            var terminated = await WaitForProcessExitAsync(
                    processToKill,
                    TimeSpan.FromMilliseconds(ShutdownWaitMilliseconds))
                .ConfigureAwait(false);
            if (!terminated)
            {
                callbacks.Log(
                    $"event=bridge_process_epoch_cleanup_termination_unconfirmed; pid={SafeGetPid(processToKill)}; reason={cleanupReason}");
            }

            return terminated;
        }
        catch (Exception ex)
        {
            callbacks.Log($"Bridge cleanup kill failed ({ex.GetType().Name})");
            return false;
        }
    }

    private async Task TryKillTrackedOrphanBridgeProcessAsync(int pid, long startTimeUtcFileTime, string cleanupReason)
    {
        if (pid <= 0)
        {
            return;
        }

        try
        {
            if (await TryCleanupTrackedNodeProcessByPidAsync(pid, startTimeUtcFileTime).ConfigureAwait(false))
            {
                callbacks.Log($"Cleaning orphan bridge process by tracked pid (pid={pid}, reason={cleanupReason})");
                lock (gate)
                {
                    forcedKillRequested = true;
                }
            }
        }
        catch (Exception ex)
        {
            callbacks.Log($"Orphan bridge cleanup failed ({ex.GetType().Name})");
        }
    }

    private static async Task<bool> TryCleanupTrackedNodeProcessByPidAsync(int pid, long startTimeUtcFileTime)
    {
        if (pid <= 0)
        {
            return false;
        }

        Process? orphan = null;
        try
        {
            orphan = Process.GetProcessById(pid);
            if (orphan.HasExited)
            {
                return false;
            }

            if (startTimeUtcFileTime > 0)
            {
                var actualStart = SafeGetStartTimeUtcFileTime(orphan);
                if (actualStart > 0 && actualStart != startTimeUtcFileTime)
                {
                    return false;
                }
            }

            var processName = SafeGetProcessName(orphan);
            if (!processName.StartsWith("node", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            orphan.Kill(entireProcessTree: true);
            _ = await WaitForProcessExitAsync(orphan, TimeSpan.FromMilliseconds(ShutdownWaitMilliseconds)).ConfigureAwait(false);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
        finally
        {
            try { orphan?.Dispose(); } catch { }
        }
    }

    private static double? ElapsedSinceTicksMilliseconds(long startTicks)
    {
        if (startTicks <= 0)
        {
            return null;
        }

        var elapsedTicks = Stopwatch.GetTimestamp() - startTicks;
        if (elapsedTicks < 0)
        {
            elapsedTicks = 0;
        }

        return elapsedTicks * 1000d / Stopwatch.Frequency;
    }

    private string BuildBridgeBundleLogFields()
    {
        var identity = callbacks.GetBridgeBundleIdentity?.Invoke();
        return identity?.BuildStructuredLogFields() ?? "; manifest_status=(unknown)";
    }

    private static int SafeGetPid(Process process)
    {
        try
        {
            return process.Id;
        }
        catch
        {
            return 0;
        }
    }

    private static string FormatBool(bool value)
    {
        return value ? "true" : "false";
    }

    private sealed record ProcessStateSnapshot(
        Process? Process,
        BridgeStdioWriter? Writer,
        WindowsKillOnCloseProcessJob? ProcessLifetimeGuard,
        Task? StdoutReaderTask,
        Task? StderrReaderTask,
        CancellationTokenSource? ReaderLoopCts,
        int TrackedPid,
        long TrackedStartTimeUtcFileTime);
}

internal readonly record struct BridgeProcessEpochIdentity(
    long ProcessEpoch,
    int ProcessId,
    long SpawnTicks)
{
    public bool IsDefault =>
        ProcessEpoch <= 0 ||
        ProcessId <= 0 ||
        SpawnTicks <= 0;
}

internal readonly record struct BridgeProcessEpochCleanupResult(
    BridgeProcessEpochIdentity SourceIdentity,
    bool ProcessTerminated);

internal readonly record struct BridgeProcessSubmissionSnapshot(
    BridgeStdioWriter Writer,
    BridgeProcessEpochIdentity Identity);

internal sealed class BridgeSupervisorCallbacks
{
    public required Action<string> Log { get; init; }
    public required Action<string> SignalDisconnected { get; init; }
    public required Action<string> OnUnexpectedExitDetected { get; init; }
    public required Action<string, string?> RecordBridgeFailure { get; init; }
    public required Action<BridgeLifecycleEvent> EmitBridgeLifecycle { get; init; }
    public Func<BridgeBundleIdentity?>? GetBridgeBundleIdentity { get; init; }
}
