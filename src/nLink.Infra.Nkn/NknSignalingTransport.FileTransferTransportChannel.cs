using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using NLink.Core;
using NLink.Core.Configuration;
using NLink.Core.FileTransfer;
using NLink.Core.Logging;
using NLink.Core.RemoteControl;
using NLink.Core.ScreenShare;
using NLink.Core.SessionConnect;
using NLink.Core.SessionSecurity;

namespace NLink.Infra.Nkn;

public sealed partial class NknSignalingTransport : IFileTransferControlPlanePhysicalSendSubmissionTransport
{
    private static readonly TimeSpan FileTransferTerminalTombstoneRetention = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan TunaActivationPauseCancellationRecoveryWindow = TimeSpan.FromSeconds(10);

    public async Task SendFileTransferOfferAsync(FileTransferOfferV2 message, CancellationToken ct)
        => _ = await SendOfferCoreAsync(message, ct, serviceOwnsLifetime: false).ConfigureAwait(false);

    public Task<bool> TrySendFileTransferOfferAsync(FileTransferOfferV2 message, CancellationToken ct)
        => SendOfferCoreAsync(message, ct, serviceOwnsLifetime: true);

    private async Task<bool> SendOfferCoreAsync(FileTransferOfferV2 message, CancellationToken ct, bool serviceOwnsLifetime)
    {
        ArgumentNullException.ThrowIfNull(message);
        ThrowIfDisposed();
        var logicalOffer = message;
        message = EnsureFileTransferSessionId(message);

        ct.ThrowIfCancellationRequested();
        ObserveFileTransferRouteHintEvidence(
            message.TransferId,
            message.FileTransferRoute,
            message.PreferredDataProtocolVersion ?? 0,
            "send_offer");

        var submission = fileOfferSubmissions.GetValue(logicalOffer, _ => new());
        return await SendFileTransferEnvelopeAsync(
                MsgType.FileTransferOffer,
                message.TransferId,
                FileTransferPayloadCodec.Serialize(message with { OfferInstanceId = submission.WireId }),
                ct, submission: submission, serviceOfferId: message.OfferInstanceId, serviceOwnsLifetime: serviceOwnsLifetime)
            .ConfigureAwait(false);
    }

    public async Task SendFileTransferAcceptAsync(FileTransferAcceptV1 message, CancellationToken ct)
        => await SendFileTransferAcceptCoreAsync(message, ct, null).ConfigureAwait(false);

    private async Task<bool> SendFileTransferAcceptCoreAsync(FileTransferAcceptV1 message, CancellationToken ct, Func<bool>? ownsInboundOffer,
        CancellationToken consentLifetime = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        ThrowIfDisposed();
        message = EnsureFileTransferSessionId(message);

        ct.ThrowIfCancellationRequested();
        if (ownsInboundOffer is null) ObserveHint();

        var sent = await SendFileTransferEnvelopeAsync(
                MsgType.FileTransferAccept,
                message.TransferId,
                FileTransferPayloadCodec.Serialize(message),
                ct, ownsInboundOffer, accept: message, consentLifetime: consentLifetime)
            .ConfigureAwait(false);
        if (sent && ownsInboundOffer is not null) ObserveHint();
        return sent;

        void ObserveHint() => ObserveFileTransferRouteHintEvidence(message.TransferId, message.FileTransferRoute,
            message.AcceptedDataProtocolVersion ?? 0, "send_accept");
    }

    public Task SendFileTransferDeclineAsync(FileTransferDeclineV1 message, CancellationToken ct)
        => SendFileTransferDeclineCoreAsync(message, ct, null);

    private async Task SendFileTransferDeclineCoreAsync(FileTransferDeclineV1 message, CancellationToken ct, Func<bool>? ownsInboundOffer)
    {
        ArgumentNullException.ThrowIfNull(message);
        ThrowIfDisposed();
        message = EnsureFileTransferSessionId(message);

        // A bound receipt represents an already-final local decision. Cancellation can stop its
        // first write, but must not erase the decision when the same authenticated offer retries.
        if (ownsInboundOffer is null) ct.ThrowIfCancellationRequested();
        bool recordedDecline = false;
        if (ownsInboundOffer is not null || message.OfferInstanceId.HasValue)
        {
            lock (controlSecureStateGate)
            {
                if (ownsInboundOffer?.Invoke() == false) return;
                if (!TryGetNextFileTransferState(MsgType.FileTransferDecline, message.TransferId, inbound: false, out var declined, out var reason))
                    throw new InvalidOperationException($"File-transfer state rejected decline: {reason}.");
                if (declined.InboundOffer is not { } original || original.OfferInstanceId != message.OfferInstanceId ||
                    original.SessionId != message.SessionId) return;

                CommitFileTransferStateLocked(message.TransferId, declined);
                fileTransferTerminalTombstones[message.TransferId] = fileTransferTerminalTombstones[message.TransferId] with { DeclineMessage = message };
                ownsInboundOffer = BindRecordedDeclineLocked(message);
                recordedDecline = true;
            }
        }
        ct.ThrowIfCancellationRequested();
        await SendFileTransferEnvelopeAsync(
                MsgType.FileTransferDecline,
                message.TransferId,
                FileTransferPayloadCodec.Serialize(message),
                ct, ownsInboundOffer, recordedDecline: recordedDecline)
            .ConfigureAwait(false);
    }

    public async Task SendFileTransferSessionOpenAsync(FileTransferSessionOpenV2 message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        ThrowIfDisposed();
        message = EnsureFileTransferSessionId(message);

        if (ct.IsCancellationRequested)
        {
            await Task.FromCanceled(ct);
            return;
        }

        ObserveFileTransferRouteHintEvidence(
            message.TransferId,
            message.FileTransferRoute,
            message.ProtocolVersion,
            "send_session_open");

        if (!TryValidateAndTrackFileTransferMessage(MsgType.FileTransferSessionOpen, message.TransferId, inbound: false, applyStateChange: false, out var failureReason))
        {
            NknRuntimeDiagnostics.SetLastError($"file_transfer_session_open_{failureReason}");
            Log($"SendFileTransferSessionOpenAsync failed (reason={failureReason}, transfer_id={message.TransferId})");
            throw new InvalidOperationException($"File-transfer state rejected message '{MsgType.FileTransferSessionOpen}': {failureReason}.");
        }

        await SendFileTransferEnvelopeRawAsync(
                MsgType.FileTransferSessionOpen,
                message.TransferId,
                FileTransferPayloadCodec.Serialize(message),
                useBulkLane: false,
                frameType: null,
                ct: ct)
            .ConfigureAwait(false);

        if (!TryValidateAndTrackFileTransferMessage(MsgType.FileTransferSessionOpen, message.TransferId, inbound: false, applyStateChange: true, out _))
        {
            LocalOperationalLog.Warn(
                "SessionSecurity",
                $"event=filetransfer_message_state_race; message_type={MapSecureFileTransferMessageType(MsgType.FileTransferSessionOpen)}; transfer_id={message.TransferId}; source={LocalPeerAddress}");
        }
    }

    public async Task SendFileTransferCancelAsync(FileTransferCancelV1 message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        ThrowIfDisposed();
        message = EnsureFileTransferSessionId(message);

        var isSessionEndCancel = string.Equals(message.Reason, "session_end", StringComparison.OrdinalIgnoreCase);
        if (ct.IsCancellationRequested && !isSessionEndCancel)
        {
            await Task.FromCanceled(ct);
            return;
        }

        if (!CaptureTerminalOwner(message.TransferId, message.OfferInstanceId, true, out var wireId, out var owns)) return;
        await SendFileTransferCancelEnvelopeAsync(
                message.TransferId,
                FileTransferPayloadCodec.Serialize(message with { OfferInstanceId = wireId }),
                message.Reason,
                ct, owns)
            .ConfigureAwait(false);
    }

    public async Task SendFileTransferErrorAsync(FileTransferErrorV1 message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        ThrowIfDisposed();
        message = EnsureFileTransferSessionId(message);

        if (ct.IsCancellationRequested)
        {
            await Task.FromCanceled(ct);
            return;
        }

        if (!CaptureTerminalOwner(message.TransferId, message.OfferInstanceId, false, out var wireId, out var owns)) return;
        await SendFileTransferRedundantLifecycleEnvelopeAsync(
                MsgType.FileTransferError,
                message.TransferId,
                FileTransferPayloadCodec.Serialize(message with { OfferInstanceId = wireId }),
                ct, owns)
            .ConfigureAwait(false);
    }

    public async Task SendFileTransferCompleteAsync(FileTransferCompleteV1 message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        ThrowIfDisposed();
        message = EnsureFileTransferSessionId(message);

        if (ct.IsCancellationRequested)
        {
            await Task.FromCanceled(ct);
            return;
        }

        if (!CaptureTerminalOwner(message.TransferId, message.OfferInstanceId, false, out var wireId, out var owns, requireOwnerOnReuse: true) ||
            !await SendFileTransferRedundantLifecycleEnvelopeAsync(MsgType.FileTransferComplete, message.TransferId,
                FileTransferPayloadCodec.Serialize(message with { OfferInstanceId = wireId }), ct, owns).ConfigureAwait(false))
            throw new InvalidOperationException("File-transfer completion no longer belongs to the current offer.");
    }

    public async Task SendFileTransferPauseControlAsync(FileTransferPauseControlV6 message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        ThrowIfDisposed();
        message = EnsureFileTransferSessionId(message);

        if (ct.IsCancellationRequested)
        {
            await Task.FromCanceled(ct);
            return;
        }

        await SendFileTransferRedundantLifecycleEnvelopeAsync(
                MsgType.FileTransferPauseControl,
                message.TransferId,
                FileTransferPayloadCodec.Serialize(message),
                ct)
            .ConfigureAwait(false);
    }

    public async Task SendFileTransferHeartbeatAsync(FileTransferHeartbeatV6 message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        ThrowIfDisposed();
        message = EnsureFileTransferSessionId(message);

        if (ct.IsCancellationRequested)
        {
            await Task.FromCanceled(ct);
            return;
        }

        await SendFileTransferEnvelopeAsync(
                MsgType.FileTransferHeartbeat,
                message.TransferId,
                FileTransferPayloadCodec.Serialize(message),
                ct)
            .ConfigureAwait(false);
    }

    public async Task SendFileTransferTransportEpochAsync(FileTransferTransportEpochV6 message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        ThrowIfDisposed();
        message = EnsureFileTransferSessionId(message);

        if (ct.IsCancellationRequested)
        {
            await Task.FromCanceled(ct);
            return;
        }

        await SendFileTransferRedundantLifecycleEnvelopeAsync(
                MsgType.FileTransferTransportEpoch,
                message.TransferId,
                FileTransferPayloadCodec.Serialize(message),
                ct)
            .ConfigureAwait(false);
    }

    public async Task SendFileTransferTransportProbeAsync(FileTransferTransportProbeV6 message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        ThrowIfDisposed();
        message = EnsureFileTransferSessionId(message);

        if (ct.IsCancellationRequested)
        {
            await Task.FromCanceled(ct);
            return;
        }

        await SendFileTransferRedundantLifecycleEnvelopeAsync(
                MsgType.FileTransferTransportProbe,
                message.TransferId,
                FileTransferPayloadCodec.Serialize(message),
                ct)
            .ConfigureAwait(false);
    }

    public async Task SendFileTransferRepairProofAsync(FileTransferRepairProofV6 message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        ThrowIfDisposed();
        message = EnsureFileTransferSessionId(message);

        if (ct.IsCancellationRequested)
        {
            await Task.FromCanceled(ct);
            return;
        }

        await SendFileTransferRedundantLifecycleEnvelopeAsync(
                MsgType.FileTransferRepairProof,
                message.TransferId,
                FileTransferPayloadCodec.Serialize(message),
                ct)
            .ConfigureAwait(false);
    }

    public Task<FileTransferControlPlaneDeliveryResult> SendFileTransferControlPlaneFrameAsync(
        FileTransferControlPlaneDeliveryRequest request,
        CancellationToken ct)
        => SendFileTransferControlPlaneFrameCoreAsync(request, ct, null);

    FileTransferControlPlanePhysicalSendSubmission IFileTransferControlPlanePhysicalSendSubmissionTransport.SubmitFileTransferControlPlanePhysicalSend(
        FileTransferControlPlaneDeliveryRequest request, CancellationToken ct)
    {
        var children = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivery = SendFileTransferControlPlaneWithPhysicalTrackingAsync(request, ct, children);
        return new(delivery, WaitForFileTransferControlPlanePhysicalCompletionAsync(delivery, children.Task));
    }

    private async Task<FileTransferControlPlaneDeliveryResult> SendFileTransferControlPlaneWithPhysicalTrackingAsync(
        FileTransferControlPlaneDeliveryRequest request, CancellationToken ct, TaskCompletionSource<Task> children)
    {
        try
        {
            return await SendFileTransferControlPlaneFrameCoreAsync(request, ct,
                task => children.TrySetResult(task)).ConfigureAwait(false);
        }
        finally
        {
            // Pre-send rejection/exception has no admitted children.
            children.TrySetResult(Task.CompletedTask);
        }
    }

    private static async Task WaitForFileTransferControlPlanePhysicalCompletionAsync(Task delivery, Task<Task> children)
    {
        try { await delivery.ConfigureAwait(false); } catch { /* Delivery outcome remains on DeliveryTask. */ }
        try { await (await children.ConfigureAwait(false)).ConfigureAwait(false); }
        catch { /* Failed/canceled copies are settled, not successful delivery. */ }
    }

    private async Task<FileTransferControlPlaneDeliveryResult> SendFileTransferControlPlaneFrameCoreAsync(
        FileTransferControlPlaneDeliveryRequest request, CancellationToken ct, Action<Task>? physicalCompletionObserver)
    {
        ArgumentNullException.ThrowIfNull(request);
        ThrowIfDisposed();

        var frame = request.Frame ?? throw new ArgumentException("Control-plane frame is required.", nameof(request));
        var normalizedTransferId = NormalizeRequiredFileTransferId(frame.TransferId);
        if (!string.Equals(normalizedTransferId, frame.TransferId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Control-plane frame transfer id is not normalized.");
        }

        if (!TryGetCurrentEnvelopeCode(out var envelopeCode))
        {
            NknRuntimeDiagnostics.SetLastError("filetransfer_control_plane_no_session_context");
            Log("SendFileTransferControlPlaneFrameAsync failed (reason=no_session_context)");
            throw new InvalidOperationException("Session context is not set.");
        }

        if (string.IsNullOrWhiteSpace(remoteEndpoint))
        {
            NknRuntimeDiagnostics.SetLastError("filetransfer_control_plane_no_remote_endpoint");
            Log("SendFileTransferControlPlaneFrameAsync failed (reason=no_remote_endpoint)");
            throw new InvalidOperationException("Remote endpoint is not known yet.");
        }

        if (request.PreTransportDeliveryValidator is not null && !request.PreTransportDeliveryValidator())
        {
            var frameCorrelation = FormatControlPlaneFrameCorrelationSuffix(frame);
            LocalOperationalLog.Warn(
                "SessionSecurity",
                $"event=filetransfer_control_plane_delivery_pre_send_validation_failed; transport=nkn; direction={FormatFileTransferDirection(request.Direction)}; kind={FormatFileTransferControlPlaneKind(request.Kind)}; transfer_id={normalizedTransferId}; session_id={SanitizeLogToken(frame.SessionId)}; authority_id={SanitizeLogToken(request.AuthorityId.ToString())}; authority_schema={request.AuthoritySchema}; control_plane_generation={request.ControlPlaneGeneration}; route={SanitizeLogToken(request.RouteToken ?? "(none)")}; protocol_version={request.ProtocolVersion}; live_route_epoch={request.LiveRouteEpoch}; leg_generation={request.TransferLegGeneration}; bridge_recovery_generation={request.BridgeRecoveryGeneration}; transport_epoch={request.TransportEpoch}; checkpoint_request_id={SanitizeLogToken(request.CheckpointRequestId ?? "(none)")}; reason={SanitizeLogToken(request.Reason)}; frame_type={SanitizeLogToken(frame.Type)}{frameCorrelation}");
            return CreateFileTransferControlPlanePreSendValidationFailureResult(request, normalizedTransferId, frame.SessionId);
        }

        var serializedFrame = SerializeFileTransferDataFrameForWire(frame);
        var captureYield = frame is FileTransferFallbackTailYieldFrameV6;
        var controlPayload = CreateSecureFileTransferPayloadWithEvidence(
            MsgType.FileTransferDataFrame,
            normalizedTransferId,
            serializedFrame,
            useBulkIdentity: false,
            out var controlSecurityEvidence,
            captureEvidence: captureYield);
        var controlEnvelope = CreateEnvelope(envelopeCode, MsgType.FileTransferDataFrame, controlPayload, replyTo: null);

        Envelope? bulkEnvelope = null;
        FileTransferSecurityEvidence? bulkSecurityEvidence = null;
        if (!string.IsNullOrWhiteSpace(remoteBulkEndpoint))
        {
            var bulkPayload = CreateSecureFileTransferPayloadWithEvidence(
                MsgType.FileTransferDataFrame,
                normalizedTransferId,
                serializedFrame,
                useBulkIdentity: true,
                out bulkSecurityEvidence,
                captureEvidence: captureYield);
            bulkEnvelope = CreateEnvelope(envelopeCode, MsgType.FileTransferDataFrame, bulkPayload, replyTo: null);
        }

        var yieldEvidence = CaptureYieldSendEvidence(frame, controlEnvelope, controlSecurityEvidence,
            bulkEnvelope, bulkSecurityEvidence);

        var result = await SendLifecycleEnvelopeAsync(
                new LifecycleDeliveryOptions(
                    MessageType: MsgType.FileTransferDataFrame,
                    RequestId: request.CheckpointRequestId ?? normalizedTransferId,
                    ControlDestination: remoteEndpoint,
                    BulkDestination: remoteBulkEndpoint,
                    LogCategory: "SessionSecurity",
                    LogEvent: "filetransfer_control_plane_delivery",
                    AllowBulkDuplicate: true,
                    IgnoreCallerCancellation: request.IgnoreCallerCancellation,
                    AcceptancePolicy: request.PeerVisibleRequired
                        ? LifecycleDeliveryAcceptancePolicy.PeerVisibleRequired
                        : LifecycleDeliveryAcceptancePolicy.AnyAccepted,
                    UseControlAckRetry: false,
                    PeerCopyAttempts: Math.Max(1, request.PeerCopyAttempts),
                    ThrowOnFailure: false,
                    CopyTimeout: request.CopyTimeout,
                    PreSendValidator: request.PreTransportDeliveryValidator,
                    OfflinePublicationDelay: BindOfflinePublicationDelay(request, controlEnvelope, bulkEnvelope),
                    PhysicalCompletionObserver: physicalCompletionObserver),
                new LifecycleEnvelopeSet(controlEnvelope, bulkEnvelope),
                ct)
            .ConfigureAwait(false);

        if (IsLifecyclePreSendValidationFailure(result))
        {
            LogYieldSendCopies(yieldEvidence, result, current: false);
            return new FileTransferControlPlaneDeliveryResult(
                request.Kind,
                normalizedTransferId,
                frame.SessionId,
                result.MessageId,
                result.ControlQueue,
                result.ControlAck,
                result.ControlCopy,
                result.BulkCopy,
                result.PeerVisibleAny,
                result.AcceptedAny,
                result.ControlQueueErrorName,
                result.ControlAckErrorName,
                result.ControlCopyErrorName,
                result.BulkCopyErrorName) { YieldEvidence = yieldEvidence };
        }

        var postSendAuthorityCurrent = request.PreTransportDeliveryValidator?.Invoke() ?? request.AuthorityId.IsDefault;
        LogYieldSendCopies(yieldEvidence, result, postSendAuthorityCurrent);
        if (!postSendAuthorityCurrent)
        {
            LocalOperationalLog.Warn(
                "SessionSecurity",
                $"event=filetransfer_control_plane_delivery_post_send_validation_failed; transport=nkn; direction={FormatFileTransferDirection(request.Direction)}; kind={FormatFileTransferControlPlaneKind(request.Kind)}; transfer_id={normalizedTransferId}; session_id={SanitizeLogToken(frame.SessionId)}; authority_id={SanitizeLogToken(request.AuthorityId.ToString())}; authority_schema={request.AuthoritySchema}; control_plane_generation={request.ControlPlaneGeneration}; route={SanitizeLogToken(request.RouteToken ?? "(none)")}; protocol_version={request.ProtocolVersion}; live_route_epoch={request.LiveRouteEpoch}; leg_generation={request.TransferLegGeneration}; bridge_recovery_generation={request.BridgeRecoveryGeneration}; transport_epoch={request.TransportEpoch}; checkpoint_request_id={SanitizeLogToken(request.CheckpointRequestId ?? "(none)")}; reason={SanitizeLogToken(request.Reason)}; diagnostic_only=1");
        }

        if (result.AcceptedAny && postSendAuthorityCurrent)
        {
            TrackOutboundFileTransferDataFrameLifecycle(frame);
        }

        if (postSendAuthorityCurrent)
        {
        }

        var deliveryFrameCorrelation = FormatControlPlaneFrameCorrelationSuffix(frame);
        LocalOperationalLog.Info(
            "SessionSecurity",
            $"event=filetransfer_control_plane_delivery_result; transport=nkn; direction={FormatFileTransferDirection(request.Direction)}; kind={FormatFileTransferControlPlaneKind(request.Kind)}; transfer_id={normalizedTransferId}; session_id={SanitizeLogToken(frame.SessionId)}; authority_id={SanitizeLogToken(request.AuthorityId.ToString())}; authority_schema={request.AuthoritySchema}; control_plane_generation={request.ControlPlaneGeneration}; route={SanitizeLogToken(request.RouteToken ?? "(none)")}; protocol_version={request.ProtocolVersion}; live_route_epoch={request.LiveRouteEpoch}; leg_generation={request.TransferLegGeneration}; bridge_recovery_generation={request.BridgeRecoveryGeneration}; transport_epoch={request.TransportEpoch}; checkpoint_request_id={SanitizeLogToken(request.CheckpointRequestId ?? "(none)")}; reason={SanitizeLogToken(request.Reason)}; frame_type={SanitizeLogToken(frame.Type)}{deliveryFrameCorrelation}; msg_id={result.MessageId}; control_queue={(result.ControlQueue ? 1 : 0)}; control_copy={(result.ControlCopy ? 1 : 0)}; bulk_copy={(result.BulkCopy ? 1 : 0)}; peer_visible_any={(result.PeerVisibleAny ? 1 : 0)}; accepted_any={(result.AcceptedAny ? 1 : 0)}; local_only_rejected={(result.ControlQueue && !result.PeerVisibleAny && request.PeerVisibleRequired ? 1 : 0)}; control_queue_error={result.ControlQueueErrorName}; control_copy_error={result.ControlCopyErrorName}; bulk_copy_error={result.BulkCopyErrorName}");

        return new FileTransferControlPlaneDeliveryResult(
            request.Kind,
            normalizedTransferId,
            frame.SessionId,
            result.MessageId,
            result.ControlQueue,
            result.ControlAck,
            result.ControlCopy,
            result.BulkCopy,
            result.PeerVisibleAny,
            result.AcceptedAny,
            result.ControlQueueErrorName,
            result.ControlAckErrorName,
            result.ControlCopyErrorName,
            result.BulkCopyErrorName) { YieldEvidence = yieldEvidence };
    }

    private static string FormatControlPlaneFrameCorrelationSuffix(FileTransferDataFrame frame)
    {
        if (frame is not FileTransferFrontierRequestFrameV6 request)
        {
            return string.Empty;
        }

        var rangeCount = request.MissingRanges.Count;
        var firstStartChunkIndex = rangeCount > 0 ? request.MissingRanges[0].StartChunkIndex : -1;
        var firstChunkCount = rangeCount > 0 ? request.MissingRanges[0].ChunkCount : 0;
        return $"; repair_request_id={SanitizeLogToken(request.RepairRequestId ?? "(none)")}; request_correlation_id={SanitizeLogToken(request.RequestCorrelationId ?? "(none)")}; first_start_chunk_index={firstStartChunkIndex}; first_chunk_count={firstChunkCount}; range_count={rangeCount}; recovery_mode={SanitizeLogToken(request.RecoveryMode ?? "(none)")}; priority={SanitizeLogToken(request.Priority ?? "(none)")}";
    }

    private static FileTransferControlPlaneDeliveryResult CreateFileTransferControlPlanePreSendValidationFailureResult(
        FileTransferControlPlaneDeliveryRequest request,
        string transferId,
        string sessionId)
        => new(
            request.Kind,
            transferId,
            sessionId,
            "(none)",
            ControlQueue: false,
            ControlAck: false,
            ControlCopy: false,
            BulkCopy: false,
            PeerVisibleAny: false,
            AcceptedAny: false,
            ControlQueueErrorName: nameof(LifecyclePreSendValidationException),
            ControlAckErrorName: nameof(LifecyclePreSendValidationException),
            ControlCopyErrorName: nameof(LifecyclePreSendValidationException),
            BulkCopyErrorName: nameof(LifecyclePreSendValidationException));

    private static bool IsLifecyclePreSendValidationFailure(LifecycleDeliveryResult result)
        => !result.AcceptedAny &&
           (string.Equals(result.ControlQueueErrorName, nameof(LifecyclePreSendValidationException), StringComparison.Ordinal) ||
            string.Equals(result.ControlAckErrorName, nameof(LifecyclePreSendValidationException), StringComparison.Ordinal) ||
            string.Equals(result.ControlCopyErrorName, nameof(LifecyclePreSendValidationException), StringComparison.Ordinal) ||
            string.Equals(result.BulkCopyErrorName, nameof(LifecyclePreSendValidationException), StringComparison.Ordinal));

    public Task<IFileTransferDataSession> OpenFileTransferDataSessionAsync(string sessionId, string transferId, CancellationToken ct)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();

        var normalizedSessionId = string.IsNullOrWhiteSpace(sessionId)
            ? throw new ArgumentException("Session id is required.", nameof(sessionId))
            : sessionId.Trim();
        var normalizedTransferId = NormalizeRequiredFileTransferId(transferId);

        TransportFileTransferDataSession? session;
        var createdSession = false;
        lock (gate)
        {
            fileTransferDataSessionRemoteOpenSuppressed.Remove(normalizedTransferId);
            fileTransferDataSessions.TryGetValue(normalizedTransferId, out var existingSession);
            session = existingSession;
            if (session is not null &&
                session.IsDisposed)
            {
                fileTransferDataSessions.Remove(normalizedTransferId);
                RemoveFileTransferRouteHintsForTransferUnsafe(normalizedTransferId, normalizedSessionId);
                fileTransferPostTunaFallbackHandoffEvidence.Remove(normalizedTransferId);
                LocalOperationalLog.Warn(
                    "SessionSecurity",
                    $"event=filetransfer_data_session_recreated; {FileTransferDiagnosticScopeEvidence.Format(normalizedSessionId, normalizedTransferId)}transport=nkn; transfer_id={normalizedTransferId}; session_id={normalizedSessionId}; reason=disposed_existing_session_on_open");
                session = null;
            }

            if (session is null)
            {
                session = new TransportFileTransferDataSession(
                    this,
                    normalizedSessionId,
                    normalizedTransferId,
                    ++fileTransferDataSessionNextGeneration);
                fileTransferDataSessions[normalizedTransferId] = session;
                createdSession = true;
            }
            else if (!string.Equals(session.SessionId, normalizedSessionId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("File-transfer data session id mismatch for existing transfer.");
            }
        }

        if (createdSession)
        {
            session!.InitializeActivationPause("local_open");
        }

        return FinishOpenAsync(session!, ct);
    }

    private async Task<IFileTransferDataSession> FinishOpenAsync(TransportFileTransferDataSession session, CancellationToken ct)
    {
        // A concurrent caller may find a locally or remotely registered channel before its owner applies the pause.
        await session.OpenFinished.WaitAsync(ct).ConfigureAwait(false);
        ObjectDisposedException.ThrowIf(session.IsDisposed, session);
        RecheckPendingStartupTransferActivation();
        return session;
    }

    internal Action<IFileTransferDataSession>? NewChannelRegisteredForTests { get; set; }

    private void ApplyActiveTunaActivationPauseToNewFileTransferDataSession(
        TransportFileTransferDataSession session,
        string trigger, bool ordinaryOnly = false)
    {
        long expectedGeneration;
        long receiverPauseGeneration;
        long? expectedAdmissionGeneration;
        lock (accelerationGate)
        {
            if (!TryGetActiveFileTransferTunaActivationPauseForCurrentSession(out var pausedSessionId) ||
                pausedSessionId != session.SessionId)
                return;
            expectedGeneration = fileTransferTunaActivationPauseGeneration;
            if (ordinaryOnly && expectedGeneration != ordinaryNegotiationPauseGeneration) return;
            receiverPauseGeneration = fileTransferTunaActivationPauseSessionId == session.SessionId
                ? expectedGeneration : 0;
            lock (activationPausePublicationGate)
                if (!CanPublishFileActivationPause(session, expectedGeneration, initializingChannel: true)) return;
            expectedAdmissionGeneration = GetFileTransferRouteTransitionPauseAuthorityUnsafe()?.SessionId == session.SessionId ||
                IsInitialReceiverBarrierPauseBoundUnsafe(session.SessionId) ? null : fileActivationPauseNegotiationGeneration;
        }

        NewChannelPauseCapturedForTests?.Invoke();
        LocalOperationalLog.Info(
            "NKN.Tuna",
            $"event=filetransfer_data_session_opened_during_tuna_activation_pause; transfer_id={SanitizeLogToken(session.TransferId)}; session_id={SanitizeLogToken(session.SessionId)}; reason=tuna_activation_negotiating; trigger={SanitizeLogToken(trigger)}");
        session.SetAvailability(
            isAvailable: false,
            reason: "tuna_activation_negotiating",
            requiresResumeRequest: false,
            handoffKind: FileTransferTransportHandoffKind.None,
            targetTransport: FileTransferTransportKind.RegularNkn,
            receiverBarrierPauseGeneration: receiverPauseGeneration,
            expectedPauseGeneration: expectedGeneration, expectedAdmissionGeneration: expectedAdmissionGeneration,
            initializingChannel: true);
    }

    // Read under activationPausePublicationGate, including when retaining a retiring channel's pause.
    private bool IsSessionNegotiationPauseCurrent(string sessionId)
    {
        var shadow = fileTransferRouteTransitionExecutionShadow;
        return shadow.Current?.Command.Authority.SessionId != sessionId &&
               shadow.RetainedPredecessor?.Command.Authority.SessionId != sessionId &&
               shadow.PendingAvailabilityDisposition?.Authority.SessionId != sessionId &&
               fileTransferTunaActivationPauseSessionId == sessionId && fileActivationPauseNegotiationGeneration == fileActivationResetGeneration;
    }

    private bool CanPublishFileActivationPause(TransportFileTransferDataSession session, long generation, bool initializingChannel)
    {
        if (session.IsDisposed) return false;
        var shadow = fileTransferRouteTransitionExecutionShadow;
        var current = shadow.Current?.Command.Authority;
        var predecessor = shadow.RetainedPredecessor?.Command.Authority;
        var receiverOwned = IsInitialReceiverBarrierPauseBoundUnsafe(session.SessionId);
        if (IsSessionNegotiationPauseCurrent(session.SessionId) &&
            (generation != ordinaryNegotiationPauseGeneration || !HasDuplexFileOffers(session.SessionId) ||
             (initializingChannel && session.OfferOwner is { End: FileOfferEnd.Live } offer &&
              offer.RetainedOrdinaryPauseGeneration == generation && fileFallbackOffers.Any(o => ReferenceEquals(o.Owner, offer)))))
            return true; // Still negotiating for the session, not merely retaining an owned pause after reset.

        // A pending disposition can release its own channel. It is not a new pause grant.
        return Matches(current) || Matches(predecessor) ||
            (receiverOwned && session.OwnedReceiverBarrierPauseGeneration == generation);
        bool Matches(FileTransferRouteTransitionAuthority? authority) =>
            authority is { } owner && owner.SessionId == session.SessionId && owner.TransferId == session.TransferId &&
            owner.DataSessionProviderGeneration == session.Generation;
    }

    public int ResolveSafeOutboundChunkSize(FileTransferChunkBudgetRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.NegotiatedDataProtocolVersion is not (FileTransferProtocol.ProtocolVersionV4 or FileTransferProtocol.ProtocolVersionV6))
        {
            throw new InvalidOperationException("Only V4 and V6 file-transfer data frames are supported.");
        }

        if (request.FileSizeBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "File size must be positive.");
        }

        return FileTransferChunkBudget.ComputeLargestFittingRawChunkSize(
            request.RequestedChunkSizeBytes,
            candidate =>
            {
                if (!TryCalculateFileTransferChunkCount(request.FileSizeBytes, candidate, out var chunkCount))
                {
                    throw new InvalidOperationException("Couldn't determine outbound file-transfer chunk count.");
                }

                return DoesFileTransferChunkFitTransportBudget(
                    request.TransferId,
                    chunkCount,
                    candidate,
                    request.NegotiatedDataProtocolVersion);
            },
            "No valid file-transfer chunk size fits within the NKN payload budget.");
    }

    private static ControlOutboundLane ResolveControlOutboundLane(MsgType messageType, bool isLowPriorityMouseMove = false)
        => ControlOutboundQueue.ResolveLane(messageType, isLowPriorityMouseMove);

    private static string FormatFileTransferControlPlaneKind(FileTransferControlPlaneKind kind)
        => kind switch
        {
            FileTransferControlPlaneKind.RouteEpoch => "route_epoch",
            FileTransferControlPlaneKind.FallbackCheckpointRequest => "fallback_checkpoint_request",
            FileTransferControlPlaneKind.FallbackCheckpointProof => "fallback_checkpoint_proof",
            FileTransferControlPlaneKind.ReceiverState => "receiver_state",
            FileTransferControlPlaneKind.FrontierRequest => "frontier_request",
            FileTransferControlPlaneKind.RuntimeUnlockOffer => "runtime_unlock_offer",
            FileTransferControlPlaneKind.RuntimeUnlockAnswer => "runtime_unlock_answer",
            FileTransferControlPlaneKind.RuntimeUnlockAnswerAck => "runtime_unlock_answer_ack",
            FileTransferControlPlaneKind.TransferCancel => "transfer_cancel",
            FileTransferControlPlaneKind.SessionEnd => "session_end",
            FileTransferControlPlaneKind.LivenessProof => "liveness_proof",
            FileTransferControlPlaneKind.FallbackTailYield => "fallback_tail_yield",
            _ => "unknown",
        };

    private static string FormatFileTransferDirection(FileTransferDirection? direction)
        => direction is { } value
            ? value.ToString().ToLowerInvariant()
            : "(none)";

    private async Task<bool> SendFileTransferEnvelopeAsync(
        MsgType messageType,
        string transferId,
        byte[] plaintextPayload,
        CancellationToken ct,
        Func<bool>? ownsInboundOffer = null, FileOfferSubmission? submission = null, Guid? serviceOfferId = null,
        FileTransferAcceptV1? accept = null, bool serviceOwnsLifetime = false,
        CancellationToken consentLifetime = default, bool recordedDecline = false)
    {
        if (ownsInboundOffer?.Invoke() == false) return false;
        var normalizedTransferId = NormalizeRequiredFileTransferId(transferId);

        if (!TryGetCurrentEnvelopeCode(out var envelopeCode))
        {
            NknRuntimeDiagnostics.SetLastError($"{MapSecureFileTransferMessageType(messageType)}_no_session_context");
            Log($"SendFileTransfer{messageType}Async failed (reason=no_session_context)");
            throw new InvalidOperationException("Session context is not set.");
        }

        var destination = messageType == MsgType.FileTransferChunk
            ? remoteBulkEndpoint
            : remoteEndpoint;
        if (string.IsNullOrWhiteSpace(destination))
        {
            NknRuntimeDiagnostics.SetLastError($"{MapSecureFileTransferMessageType(messageType)}_no_remote_endpoint");
            Log($"SendFileTransfer{messageType}Async failed (reason=no_remote_endpoint)");
            throw new InvalidOperationException("Remote endpoint is not known yet.");
        }

        if (!recordedDecline && submission is null && !TryValidateAndTrackFileTransferMessage(messageType, normalizedTransferId, inbound: false, applyStateChange: false, out var failureReason))
        {
            NknRuntimeDiagnostics.SetLastError($"{MapSecureFileTransferMessageType(messageType)}_{failureReason}");
            Log($"SendFileTransfer{messageType}Async failed (reason={failureReason}, transfer_id={normalizedTransferId})");
            throw new InvalidOperationException($"File-transfer state rejected message '{messageType}': {failureReason}.");
        }

        var terminalContentOwner = CaptureTerminalContentOwner(normalizedTransferId);
        var epoch = sessionPreparationLifecycle.Current;
        var attachment = sessionPreparationLifecycle.Attachment;
        var securePayload = CreateSecureFileTransferPayload(messageType, normalizedTransferId, plaintextPayload);
        var envelope = CreateEnvelope(envelopeCode, messageType, securePayload, replyTo: null);
        if (submission is not null)
        {
            var attempt = 0;
            ValueTask? BeginOffer(Func<ValueTask> write)
            {
                lock (controlSecureStateGate)
                {
                    if (!ReferenceEquals(epoch, sessionPreparationLifecycle.Current) ||
                        !ReferenceEquals(attachment, sessionPreparationLifecycle.Attachment)) return null;
                    if (submission.Installed)
                    {
                        if (!fileTransferStates.TryGetValue(normalizedTransferId, out var owner) ||
                            owner.WireOfferId != submission.WireId || owner.Phase != FileTransferTransportPhase.Offered) return null;
                    }
                    else
                    {
                        if (!TryGetNextFileTransferState(MsgType.FileTransferOffer, normalizedTransferId, false, out var offered, out var reason))
                            throw new InvalidOperationException($"File-transfer offer rejected: {reason}.");
                        CommitFileTransferStateLocked(normalizedTransferId, offered with { WireOfferId = submission.WireId,
                            ServiceOfferId = serviceOfferId, RequireOfferId = !issuedFileOfferIds.Add(normalizedTransferId) });
                        submission.Installed = true;
                    }
                    attempt = ++submission.Attempt;
                    return write();
                }
            }
            // The reply can arrive before the bridge completes. Never re-install Offered on completion.
            try
            {
                return await SendEnvelopeAsync(destination, envelope, EnvelopeCodec.Serialize(envelope), ct, admitOfferResponse: BeginOffer).ConfigureAwait(false);
            }
            catch when (attempt != 0)
            {
                lock (controlSecureStateGate)
                {
                    if (!fileTransferStates.TryGetValue(normalizedTransferId, out var owner) ||
                        owner.WireOfferId != submission.WireId || owner.Phase != FileTransferTransportPhase.Offered ||
                        attempt != submission.Attempt)
                        return false; // A reply, replacement, or later write already owns the outcome.
                    // Service-backed reservations retire on the service's terminal decision, not a physical retry failure.
                    if (!serviceOwnsLifetime && attempt == 1 && !ct.IsCancellationRequested)
                        CommitFileTransferStateLocked(normalizedTransferId, owner with { Phase = FileTransferTransportPhase.Failed });
                }
                throw; // An attempt timeout leaves the same offer available to the service retry.
            }
        }
        if (accept is not null)
        {
            FileTransferTransportState original;
            lock (controlSecureStateGate)
                if (!fileTransferStates.TryGetValue(normalizedTransferId, out original)) return false;
            ValueTask? BeginAccept(Func<ValueTask> write)
            {
                lock (controlSecureStateGate)
                {
                    if (!ReferenceEquals(epoch, sessionPreparationLifecycle.Current) || !ReferenceEquals(attachment, sessionPreparationLifecycle.Attachment) ||
                        consentLifetime.IsCancellationRequested || ownsInboundOffer?.Invoke() == false || !fileTransferStates.TryGetValue(normalizedTransferId, out var current) ||
                        current != original || !TryGetNextFileTransferState(MsgType.FileTransferAccept, normalizedTransferId, false, out var accepted, out _))
                        return null;
                    // SessionOpen may arrive before the local write completes. Only reserve consent for this exact offer.
                    SetFileTransferStateLocked(normalizedTransferId, accepted with { RecordedAccept = accept, ConsentLifetime = consentLifetime,
                        AcceptReservation = new() });
                    return write();
                }
            }
            try
            {
                if (!await SendEnvelopeAsync(destination, envelope, EnvelopeCodec.Serialize(envelope), ct, admitOfferResponse: BeginAccept).ConfigureAwait(false))
                    return false;
            }
            catch
            {
                lock (controlSecureStateGate)
                {
                    if (fileTransferStates.TryGetValue(normalizedTransferId, out var current) && ReferenceEquals(current.RecordedAccept, accept))
                    {
                        if (current.Phase != FileTransferTransportPhase.Accepted) return true; // Peer already advanced this offer.
                        current.AcceptReservation!.RolledBack = true;
                        SetFileTransferStateLocked(normalizedTransferId, original);
                    }
                }
                throw;
            }
            lock (controlSecureStateGate)
            {
                if (!fileTransferStates.TryGetValue(normalizedTransferId, out var current) || !ReferenceEquals(current.RecordedAccept, accept)) return false;
                if (current.Phase == FileTransferTransportPhase.Accepted)
                    CommitFileTransferStateLocked(normalizedTransferId, current with { AcceptWriteCompleted = true });
            }
            LogFileTransferEnvelopeEvent("sent", MsgType.FileTransferAccept, normalizedTransferId, LocalPeerAddress);
            return true;
        }
        if (messageType == MsgType.FileTransferChunk)
        {
            await SendBulkEnvelopeAsync(destination, envelope, ct).ConfigureAwait(false);
        }
        else if (ownsInboundOffer is not null)
        {
            if (!await SendEnvelopeAsync(destination, envelope, EnvelopeCodec.Serialize(envelope), ct,
                    admitOfferResponse: OfferWriteAdmission(ownsInboundOffer)).ConfigureAwait(false)) return false;
        }
        else
        {
            await SendEnvelopeAsync(destination, envelope, ct).ConfigureAwait(false);
        }

        bool tracked = recordedDecline;
        if (!recordedDecline)
        {
            lock (controlSecureStateGate)
            {
                if (ownsInboundOffer?.Invoke() == false) return false;
                tracked = TryValidateAndTrackFileTransferMessage(messageType, normalizedTransferId, inbound: false, applyStateChange: true, out _, terminalContentOwner);
            }
        }
        if (!tracked)
        {
            LocalOperationalLog.Warn(
                "SessionSecurity",
                $"event=filetransfer_message_state_race; message_type={MapSecureFileTransferMessageType(messageType)}; transfer_id={normalizedTransferId}; source={LocalPeerAddress}");
        }

        LogFileTransferEnvelopeEvent(
            "sent",
            messageType,
            normalizedTransferId,
            source: messageType == MsgType.FileTransferChunk ? client.BulkAddress : LocalPeerAddress);
        Log($"SendFileTransfer{messageType}Async sent (msg_id={envelope.MessageId}, transfer_id_len={normalizedTransferId.Length})");
        return tracked;
    }

    private OwnedHandshakeWrite OfferWriteAdmission(Func<bool> ownsOffer) => begin =>
    {
        lock (controlSecureStateGate) return ownsOffer() ? begin() : null;
    };

    // A cancel may be repeated for its own tombstone, never for a new owner of the transfer ID.
    private bool CaptureTerminalOwner(string transferId, Guid? requestedOwner, bool cancel,
        out Guid? wireId, out Func<bool>? owns, bool requireOwnerOnReuse = false)
    {
        bool ReadOwner(out FileTransferTransportState state)
        {
            if (fileTransferStates.TryGetValue(transferId, out state)) return true;
            if (cancel && IsRecentTerminalFileTransferLocked(transferId, out var phase) && phase == FileTransferTransportPhase.Canceled)
            {
                state = fileTransferTerminalTombstones[transferId].Owner;
                return true;
            }
            return false;
        }
        lock (controlSecureStateGate)
        {
            wireId = null;
            owns = null;
            if (!ReadOwner(out var captured)) return !requireOwnerOnReuse && requestedOwner is null; // Existing cancel/error unknown-ID validation.
            if (requestedOwner.HasValue && requestedOwner != captured.ServiceOfferId) return false;
            if (requireOwnerOnReuse && captured.RequireOfferId && !requestedOwner.HasValue) return false;
            wireId = captured.WireOfferId;
            var epoch = sessionPreparationLifecycle.Current;
            var attachment = sessionPreparationLifecycle.Attachment;
            owns = () =>
            {
                lock (controlSecureStateGate)
                    return ReferenceEquals(epoch, sessionPreparationLifecycle.Current) && ReferenceEquals(attachment, sessionPreparationLifecycle.Attachment) &&
                        ReadOwner(out var current) && current.WireOfferId == captured.WireOfferId &&
                        ReferenceEquals(current.InboundOffer, captured.InboundOffer);
            };
            return true;
        }
    }

    private async Task<bool> SendFileTransferRedundantLifecycleEnvelopeAsync(
        MsgType messageType,
        string transferId,
        byte[] plaintextPayload,
        CancellationToken ct, Func<bool>? ownsOffer = null)
    {
        if (ownsOffer?.Invoke() == false) return false;
        var admission = ownsOffer is null ? null : OfferWriteAdmission(ownsOffer);
        var normalizedTransferId = NormalizeRequiredFileTransferId(transferId);
        FileTransferCompleteV1? completedMessage = null;
        if (messageType == MsgType.FileTransferComplete &&
            FileTransferPayloadCodec.TryDeserializeComplete(plaintextPayload, out var parsedComplete))
        {
            completedMessage = parsedComplete;
        }

        if (!TryGetCurrentEnvelopeCode(out var envelopeCode))
        {
            NknRuntimeDiagnostics.SetLastError($"{MapSecureFileTransferMessageType(messageType)}_no_session_context");
            Log($"SendFileTransfer{messageType}Async failed (reason=no_session_context)");
            throw new InvalidOperationException("Session context is not set.");
        }

        if (string.IsNullOrWhiteSpace(remoteEndpoint))
        {
            NknRuntimeDiagnostics.SetLastError($"{MapSecureFileTransferMessageType(messageType)}_no_remote_endpoint");
            Log($"SendFileTransfer{messageType}Async failed (reason=no_remote_endpoint)");
            throw new InvalidOperationException("Remote endpoint is not known yet.");
        }

        if (!TryValidateAndTrackFileTransferMessage(messageType, normalizedTransferId, inbound: false, applyStateChange: false, out var failureReason))
        {
            NknRuntimeDiagnostics.SetLastError($"{MapSecureFileTransferMessageType(messageType)}_{failureReason}");
            Log($"SendFileTransfer{messageType}Async failed (reason={failureReason}, transfer_id={normalizedTransferId})");
            throw new InvalidOperationException($"File-transfer state rejected message '{messageType}': {failureReason}.");
        }

        var terminalContentOwner = CaptureTerminalContentOwner(normalizedTransferId);
        var controlPayload = CreateSecureFileTransferPayload(messageType, normalizedTransferId, plaintextPayload);
        var controlEnvelope = CreateEnvelope(envelopeCode, messageType, controlPayload, replyTo: null);
        var controlTask = SendFileTransferLifecycleCopyAsync(
            messageType,
            remoteEndpoint,
            controlEnvelope,
            useBulkLane: false,
            lane: "control",
            ct, admission);

        Task<LifecycleCopySendResult>? bulkTask = null;
        if (!string.IsNullOrWhiteSpace(remoteBulkEndpoint))
        {
            var bulkPayload = CreateSecureFileTransferPayload(
                messageType,
                normalizedTransferId,
                plaintextPayload,
                useBulkIdentity: true);
            var bulkEnvelope = CreateEnvelope(envelopeCode, messageType, bulkPayload, replyTo: null);
            bulkTask = SendFileTransferLifecycleCopyAsync(
                messageType,
                remoteBulkEndpoint,
                bulkEnvelope,
                useBulkLane: true,
                lane: "bulk",
                ct, admission);
        }

        var controlResult = await controlTask.ConfigureAwait(false);
        var bulkResult = bulkTask is null
            ? new LifecycleCopySendResult("bulk", false, null)
            : await bulkTask.ConfigureAwait(false);
        if (!controlResult.Succeeded && !bulkResult.Succeeded)
        {
            if (ownsOffer?.Invoke() == false) return false;
            LocalOperationalLog.Warn(
                "SessionSecurity",
                $"event=filetransfer_lifecycle_redundant_both_failed; transport=nkn; message_type={MapSecureFileTransferMessageType(messageType)}; transfer_id={normalizedTransferId}; control_error={controlResult.Error?.GetType().Name ?? "(none)"}; bulk_error={bulkResult.Error?.GetType().Name ?? "(none)"}");
            throw controlResult.Error ?? bulkResult.Error ?? new InvalidOperationException($"File-transfer lifecycle send failed on both lanes for '{messageType}'.");
        }

        bool tracked;
        lock (controlSecureStateGate)
        {
            if (ownsOffer?.Invoke() == false) return false;
            tracked = TryValidateAndTrackFileTransferMessage(messageType, normalizedTransferId, inbound: false, applyStateChange: true, out _, terminalContentOwner);
            if (tracked && completedMessage is not null)
                RememberFileTransferCompletedTombstoneMessage(normalizedTransferId, completedMessage);
        }
        if (!tracked)
        {
            LocalOperationalLog.Warn(
                "SessionSecurity",
                $"event=filetransfer_message_state_race; message_type={MapSecureFileTransferMessageType(messageType)}; transfer_id={normalizedTransferId}; source={LocalPeerAddress}");
        }

        LogFileTransferEnvelopeEvent("sent", messageType, normalizedTransferId, source: LocalPeerAddress);
        LocalOperationalLog.Info(
            "SessionSecurity",
            $"event=filetransfer_lifecycle_redundant_sent; transport=nkn; message_type={MapSecureFileTransferMessageType(messageType)}; transfer_id={normalizedTransferId}; control_sent={(controlResult.Succeeded ? 1 : 0)}; bulk_sent={(bulkResult.Succeeded ? 1 : 0)}");
        return tracked;
    }

    private async Task<LifecycleCopySendResult> SendFileTransferLifecycleCopyAsync(
        MsgType messageType,
        string destination,
        Envelope envelope,
        bool useBulkLane,
        string lane,
        CancellationToken ct, OwnedHandshakeWrite? admission = null)
    {
        try
        {
            if (admission is not null)
            {
                var bytes = EnvelopeCodec.Serialize(envelope);
                var sent = useBulkLane
                    ? await SendBulkEnvelopeAsync(destination, envelope, bytes, ct, admitOfferResponse: admission).ConfigureAwait(false) != BulkSendResult.Skipped
                    : await SendEnvelopeAsync(destination, envelope, bytes, ct, admitOfferResponse: admission).ConfigureAwait(false);
                return new LifecycleCopySendResult(lane, sent, null);
            }
            if (useBulkLane)
            {
                await SendBulkEnvelopeAsync(destination, envelope, ct).ConfigureAwait(false);
            }
            else
            {
                await SendEnvelopeAsync(destination, envelope, ct).ConfigureAwait(false);
            }

            return new LifecycleCopySendResult(lane, true, null);
        }
        catch (Exception ex)
        {
            LocalOperationalLog.Warn(
                "SessionSecurity",
                $"event=filetransfer_lifecycle_redundant_{lane}_failed; transport=nkn; message_type={MapSecureFileTransferMessageType(messageType)}; error={ex.GetType().Name}");
            return new LifecycleCopySendResult(lane, false, ex);
        }
    }

    private async Task SendFileTransferCancelEnvelopeAsync(
        string transferId,
        byte[] plaintextPayload,
        string? reason,
        CancellationToken ct, Func<bool>? owns)
    {
        var normalizedTransferId = NormalizeRequiredFileTransferId(transferId);

        if (!TryGetCurrentEnvelopeCode(out var envelopeCode))
        {
            NknRuntimeDiagnostics.SetLastError("file_transfer_cancel_no_session_context");
            Log("SendFileTransferCancelAsync failed (reason=no_session_context)");
            throw new InvalidOperationException("Session context is not set.");
        }

        if (string.IsNullOrWhiteSpace(remoteEndpoint))
        {
            NknRuntimeDiagnostics.SetLastError("file_transfer_cancel_no_remote_endpoint");
            Log("SendFileTransferCancelAsync failed (reason=no_remote_endpoint)");
            throw new InvalidOperationException("Remote endpoint is not known yet.");
        }

        if (!TryValidateAndTrackFileTransferMessage(MsgType.FileTransferCancel, normalizedTransferId, inbound: false, applyStateChange: false, out var failureReason))
        {
            NknRuntimeDiagnostics.SetLastError($"file_transfer_cancel_{failureReason}");
            Log($"SendFileTransferCancelAsync failed (reason={failureReason}, transfer_id={normalizedTransferId})");
            throw new InvalidOperationException($"File-transfer state rejected message '{MsgType.FileTransferCancel}': {failureReason}.");
        }

        var terminalContentOwner = CaptureTerminalContentOwner(normalizedTransferId);
        var controlPayload = CreateSecureFileTransferPayload(MsgType.FileTransferCancel, normalizedTransferId, plaintextPayload);
        var controlEnvelope = CreateEnvelope(envelopeCode, MsgType.FileTransferCancel, controlPayload, replyTo: null);
        Envelope? bulkEnvelope = null;
        if (!string.IsNullOrWhiteSpace(remoteBulkEndpoint))
        {
            var bulkPayload = CreateSecureFileTransferPayload(
                MsgType.FileTransferCancel,
                normalizedTransferId,
                plaintextPayload,
                useBulkIdentity: true);
            bulkEnvelope = CreateEnvelope(envelopeCode, MsgType.FileTransferCancel, bulkPayload, replyTo: null);
        }

        var isSessionEndCancel = string.Equals(reason, "session_end", StringComparison.OrdinalIgnoreCase);
        var result = await SendLifecycleEnvelopeAsync(
                new LifecycleDeliveryOptions(
                    MessageType: MsgType.FileTransferCancel,
                    RequestId: normalizedTransferId,
                    ControlDestination: remoteEndpoint,
                    BulkDestination: remoteBulkEndpoint,
                    LogCategory: "SessionSecurity",
                    LogEvent: "filetransfer_cancel_lifecycle_delivery",
                    AllowBulkDuplicate: true,
                    IgnoreCallerCancellation: isSessionEndCancel,
                    AcceptancePolicy: LifecycleDeliveryAcceptancePolicy.PeerVisibleRequired,
                    UseControlAckRetry: false,
                    PeerCopyAttempts: isSessionEndCancel ? 2 : 1,
                    ThrowOnFailure: false) { FileOfferWrite = owns is null ? null : OfferWriteAdmission(owns) },
                new LifecycleEnvelopeSet(controlEnvelope, bulkEnvelope),
                ct)
            .ConfigureAwait(false);

        var controlSent = result.ControlCopy && string.Equals(result.ControlCopyLane, "control_copy", StringComparison.Ordinal);
        var controlRetry = result.ControlCopy && !string.Equals(result.ControlCopyLane, "control_copy", StringComparison.Ordinal);
        var bulkSent = result.BulkCopy && string.Equals(result.BulkCopyLane, "bulk_copy", StringComparison.Ordinal);
        var bulkRetry = result.BulkCopy && !string.Equals(result.BulkCopyLane, "bulk_copy", StringComparison.Ordinal);

        if (owns?.Invoke() == false) return;
        if (!result.AcceptedAny)
        {
            LocalOperationalLog.Warn(
                "SessionSecurity",
                $"event=filetransfer_cancel_redundant_both_failed; transport=nkn; transfer_id={normalizedTransferId}; reason={SanitizeLogToken(reason ?? "(none)")}; control_error={result.ControlCopyErrorName}; control_retry_error={(controlRetry ? "(none)" : result.ControlCopyErrorName)}; bulk_error={result.BulkCopyErrorName}; bulk_retry_error={(bulkRetry ? "(none)" : result.BulkCopyErrorName)}");
            throw new InvalidOperationException("File-transfer cancel send failed on all peer-visible lifecycle lanes.");
        }

        bool tracked;
        lock (controlSecureStateGate)
        {
            if (owns?.Invoke() == false) return;
            tracked = TryValidateAndTrackFileTransferMessage(MsgType.FileTransferCancel, normalizedTransferId, inbound: false, applyStateChange: true, out _, terminalContentOwner);
        }
        if (!tracked)
        {
            LocalOperationalLog.Warn(
                "SessionSecurity",
                $"event=filetransfer_message_state_race; message_type={MapSecureFileTransferMessageType(MsgType.FileTransferCancel)}; transfer_id={normalizedTransferId}; source={LocalPeerAddress}");
        }

        LogFileTransferEnvelopeEvent("sent", MsgType.FileTransferCancel, normalizedTransferId, source: LocalPeerAddress);
        LocalOperationalLog.Info(
            "SessionSecurity",
            $"event=filetransfer_cancel_redundant_sent; transport=nkn; transfer_id={normalizedTransferId}; reason={SanitizeLogToken(reason ?? "(none)")}; control_sent={(controlSent ? 1 : 0)}; control_retry={(controlRetry ? 1 : 0)}; bulk_sent={(bulkSent ? 1 : 0)}; bulk_retry={(bulkRetry ? 1 : 0)}; delivered_any={(result.PeerVisibleAny ? 1 : 0)}");
    }

    private async Task<CancelCopySendResult> SendFileTransferCancelCopyAsync(
        string destination,
        Envelope envelope,
        bool useBulkLane,
        string lane,
        CancellationToken ct)
    {
        try
        {
            if (useBulkLane)
            {
                await SendBulkEnvelopeAsync(destination, envelope, ct).ConfigureAwait(false);
            }
            else
            {
                await SendEnvelopeAsync(destination, envelope, ct).ConfigureAwait(false);
            }

            return new CancelCopySendResult(lane, true, null);
        }
        catch (Exception ex)
        {
            LocalOperationalLog.Warn(
                "SessionSecurity",
                $"event=filetransfer_cancel_redundant_{lane}_failed; transport=nkn; error={ex.GetType().Name}");
            return new CancelCopySendResult(lane, false, ex);
        }
    }

    private readonly record struct CancelCopySendResult(string Lane, bool Succeeded, Exception? Error);

    private readonly record struct LifecycleCopySendResult(string Lane, bool Succeeded, Exception? Error);

    private readonly record struct RuntimeUnlockPreCommitAckSendAuthority(
        string SessionId,
        string TransferId,
        long TransactionGeneration,
        long OfferGeneration,
        long TunaPathLeaseGeneration,
        string ProbeId,
        long ExpiresUtcTicks, Func<Func<Task>, Task?>? StartCommitReplyWrite = null)
    {
        public bool Matches(FileTransferRuntimeUnlockPreCommitProbeAckFrame ack)
            => string.Equals(SessionId, ack.SessionId, StringComparison.Ordinal) &&
               string.Equals(TransferId, ack.TransferId, StringComparison.Ordinal) &&
               TransactionGeneration == ack.TransactionGeneration &&
               OfferGeneration == ack.OfferGeneration &&
               TunaPathLeaseGeneration == ack.TunaPathLeaseGeneration &&
               string.Equals(ProbeId, ack.ProbeId ?? string.Empty, StringComparison.Ordinal);
    }

    private readonly record struct RuntimeUnlockPreCommitProbeSendAuthority(
        string SessionId,
        string TransferId,
        long TransactionGeneration,
        long OfferGeneration,
        long TunaPathLeaseGeneration,
        string ProbeId);

    private static bool RequiresPaidProbeListener(long leaseGeneration, string? listenerRunId)
        => leaseGeneration > 0 && listenerRunId?.StartsWith("peer-offer-dialer-", StringComparison.OrdinalIgnoreCase) != true;

    private async Task SendFileTransferEnvelopeRawAsync(
        MsgType messageType,
        string transferId,
        byte[] plaintextPayload,
        bool useBulkLane,
        string? frameType,
        CancellationToken ct,
        int rawPayloadBytes = 0,
        int batchChunkCount = 0,
        string? batchProfile = null,
        bool forceRegularNknBulk = false,
        bool requireAcceleratedBulk = false,
        bool allowAccelerationDuringRegularNknFallback = false,
        RuntimeUnlockPreCommitProbeSendAuthority? runtimeUnlockPreCommitProbeAuthority = null,
        RuntimeUnlockPreCommitAckSendAuthority? runtimeUnlockPreCommitAckAuthority = null,
        FileTransferDataPathSendAuthority? dataPathSendAuthority = null,
        FileTransferDataFrame? dataFrame = null,
        TransportFileTransferDataSession? originatingDataSession = null)
    {
        var normalizedTransferId = NormalizeRequiredFileTransferId(transferId);

        if (!TryGetCurrentEnvelopeCode(out var envelopeCode))
        {
            throw new InvalidOperationException("Session context is not set.");
        }

        var destination = useBulkLane ? remoteBulkEndpoint : remoteEndpoint;
        if (string.IsNullOrWhiteSpace(destination))
        {
            throw new InvalidOperationException("Remote endpoint is not known yet.");
        }

        var securePayload = CreateSecureFileTransferPayloadWithEvidence(
            messageType, normalizedTransferId, plaintextPayload, useBulkLane, out var securityEvidence);
        var publicationUse = FileTransferPublicationUseEvidence.GetSend(dataPathSendAuthority);
        var contentEvidence = messageType == MsgType.FileTransferDataFrame
            ? CaptureFileTransferContentEvidence(plaintextPayload, originatingDataSession,
                dataPathSendAuthority, publicationUse, securityEvidence) : null;
        var envelope = CreateEnvelope(envelopeCode, messageType, securePayload, replyTo: null);
        var transportPayload = EnvelopeCodec.Serialize(envelope);
        ObserveOfflineFileFrame(dataFrame, transportPayload);
        using var deliveryTraceScope = messageType == MsgType.FileTransferDataFrame
            ? NknTunaDeliveryTrace.BeginSend(transportPayload) : null;
        var lane = useBulkLane ? "bulk" : "control";
        var bridgeCommandBytes = NknBridgePayloadAccounting.MeasureSendFrameBytes(destination, transportPayload);
        LogFileTransferPayloadBudget(
            normalizedTransferId,
            messageType,
            frameType,
            lane,
            plaintextPayload.Length,
            securePayload.Length,
            transportPayload.Length,
            bridgeCommandBytes,
            rawPayloadBytes,
            batchChunkCount,
            batchProfile,
            rejected: false);
        if (transportPayload.Length > FileTransferMaxBridgePayloadBytes)
        {
            NknRuntimeDiagnostics.SetLastError("filetransfer_bridge_send_payload_too_large");
            LogFileTransferPayloadBudget(
                normalizedTransferId,
                messageType,
                frameType,
                lane,
                plaintextPayload.Length,
                securePayload.Length,
                transportPayload.Length,
                bridgeCommandBytes,
                rawPayloadBytes,
                batchChunkCount,
                batchProfile,
                rejected: true);
            throw new InvalidOperationException(
                $"Bridge payload too large for 'send' (max {FileTransferMaxBridgePayloadBytes} bytes).");
        }

        var sentViaAcceleration = false;
        var dataPathAuthoritySuffix = dataPathSendAuthority is null
            ? string.Empty
            : FormatFileTransferDataPathAuthoritySuffix(dataPathSendAuthority);
        var runtimeUnlockPreCommitProbeDeliveryLogged = false;
        void LogRuntimeUnlockPreCommitProbeDeliveryOnce(
            FileTransferTransportKind actualTransport,
            string deliveryResult,
            string rejectionReason)
        {
            if (runtimeUnlockPreCommitProbeAuthority is not { } probeAuthority ||
                runtimeUnlockPreCommitProbeDeliveryLogged)
            {
                return;
            }

            runtimeUnlockPreCommitProbeDeliveryLogged = true;
            LogRuntimeUnlockPreCommitProbeDeliveryResult(
                probeAuthority,
                useBulkLane ? NknBridgeChannel.Bulk : NknBridgeChannel.Control,
                transportPayload.Length,
                actualTransport,
                deliveryResult,
                rejectionReason);
        }

        if (useBulkLane)
        {
            var suppressUncommittedRuntimeUnlockAcceleration =
                ShouldSuppressUncommittedRuntimeUnlockFileAcceleration(
                    normalizedTransferId,
                    frameType,
                    requireAcceleratedBulk,
                    runtimeUnlockPreCommitAckAuthority is not null);
            if (runtimeUnlockPreCommitProbeAuthority is { } probeAuthority)
            {
                sentViaAcceleration = await TrySendRuntimeUnlockPreCommitProbeWithAuthorityAsync(
                        messageType,
                        NknBridgeChannel.Bulk,
                        transportPayload,
                        probeAuthority,
                        ct)
                    .ConfigureAwait(false);

                if (requireAcceleratedBulk && !sentViaAcceleration)
                {
                    LogRuntimeUnlockPreCommitProbeDeliveryOnce(
                        FileTransferTransportKind.Unknown,
                        "rejected",
                        "required_tuna_bulk_unavailable");
                    LocalOperationalLog.Warn(
                        "SessionSecurity",
                        $"event=filetransfer_required_tuna_bulk_send_not_observed; transport=nkn; message_type={MapSecureFileTransferMessageType(messageType)}; frame_type={frameType ?? "(none)"}; transfer_id={normalizedTransferId}; force_regular_nkn_bulk={(forceRegularNknBulk ? 1 : 0)}{dataPathAuthoritySuffix}");
                    throw CreateRequiredTunaBulkUnavailableException(normalizedTransferId);
                }
            }

            if (runtimeUnlockPreCommitAckAuthority is { } ackAuthority)
            {
                sentViaAcceleration = await TrySendRuntimeUnlockPreCommitAckWithAuthorityAsync(
                        messageType,
                        NknBridgeChannel.Bulk,
                        transportPayload,
                        ackAuthority,
                        ct)
                    .ConfigureAwait(false);

                if (requireAcceleratedBulk && !sentViaAcceleration)
                {
                    LogRuntimeUnlockPreCommitProbeDeliveryOnce(
                        FileTransferTransportKind.Unknown,
                        "rejected",
                        "required_tuna_bulk_unavailable");
                    LocalOperationalLog.Warn(
                        "SessionSecurity",
                        $"event=filetransfer_required_tuna_bulk_send_not_observed; transport=nkn; message_type={MapSecureFileTransferMessageType(messageType)}; frame_type={frameType ?? "(none)"}; transfer_id={normalizedTransferId}; force_regular_nkn_bulk={(forceRegularNknBulk ? 1 : 0)}{dataPathAuthoritySuffix}");
                    throw CreateRequiredTunaBulkUnavailableException(normalizedTransferId);
                }
            }

            if (!sentViaAcceleration)
            {
                if (requireAcceleratedBulk)
                {
                    sentViaAcceleration = await TrySendAcceleratedEnvelopeAsync(
                            messageType,
                            NknBridgeChannel.Bulk,
                            transportPayload,
                            ct,
                            allowDuringRegularNknFallback: allowAccelerationDuringRegularNknFallback)
                        .ConfigureAwait(false);
                    if (sentViaAcceleration)
                    {
                        LocalOperationalLog.Info(
                            "NKN.Tuna",
                            $"event=tuna_accelerated_file_frame_sent; channel=bulk; payload_bytes={transportPayload.Length}");
                    }
                }
                else
                {
                    sentViaAcceleration = await SendBulkEnvelopeAsync(
                            destination,
                            envelope,
                            transportPayload,
                            ct,
                            allowAcceleration: !forceRegularNknBulk && !suppressUncommittedRuntimeUnlockAcceleration,
                            allowAccelerationDuringRegularNknFallback: allowAccelerationDuringRegularNknFallback)
                        .ConfigureAwait(false) == BulkSendResult.Accelerated;
                }
            }

            if (requireAcceleratedBulk && !sentViaAcceleration)
            {
                LogRuntimeUnlockPreCommitProbeDeliveryOnce(
                    FileTransferTransportKind.Unknown,
                    "rejected",
                    "required_tuna_bulk_unavailable");
                LocalOperationalLog.Warn(
                    "SessionSecurity",
                    $"event=filetransfer_required_tuna_bulk_send_not_observed; transport=nkn; message_type={MapSecureFileTransferMessageType(messageType)}; frame_type={frameType ?? "(none)"}; transfer_id={normalizedTransferId}; force_regular_nkn_bulk={(forceRegularNknBulk ? 1 : 0)}{dataPathAuthoritySuffix}");
                throw CreateRequiredTunaBulkUnavailableException(normalizedTransferId);
            }
        }
        else
        {
            await SendEnvelopeAsync(destination, envelope, transportPayload, ct).ConfigureAwait(false);
        }

        if (messageType == MsgType.FileTransferDataFrame)
        {
            deliveryTraceScope?.Result(
                $"; actual_transport={(sentViaAcceleration ? "tuna" : "nkn")}" +
                FormatFileTransferDataPathFrameIdentitySuffix(dataFrame) +
                (dataPathSendAuthority is null ? string.Empty : FormatFileTransferDataPathAuthoritySuffix(dataPathSendAuthority)) +
                FormatFileTransferDataPathEnvelopeEvidenceSuffix(CreateFileTransferDataPathEnvelopeEvidence(
                    envelope.MessageId, dataFrame?.SessionId, normalizedTransferId) with { SecurityEvidence = securityEvidence, PublicationUse = publicationUse }));
            LogRuntimeUnlockPreCommitProbeDeliveryOnce(
                sentViaAcceleration ? FileTransferTransportKind.Tuna : FileTransferTransportKind.RegularNkn,
                "sent",
                "(none)");
            LogFileTransferDataPathSendResult(
                normalizedTransferId,
                frameType,
                lane,
                sentViaAcceleration ? FileTransferTransportKind.Tuna : FileTransferTransportKind.RegularNkn,
                sentViaAcceleration,
                forceRegularNknBulk,
                plaintextPayload.Length,
                transportPayload.Length,
                rawPayloadBytes,
                batchChunkCount,
                batchProfile,
                dataPathSendAuthority,
                dataFrame,
                CreateFileTransferDataPathEnvelopeEvidence(
                    envelope.MessageId,
                    dataFrame?.SessionId ?? dataPathSendAuthority?.SessionId,
                    dataFrame?.TransferId ?? normalizedTransferId) with { SecurityEvidence = securityEvidence, PublicationUse = publicationUse },
                contentEvidence);
        }

        if (messageType == MsgType.FileTransferDataFrame && !sentViaAcceleration)
        {
            RecordTunaFallbackFileTransferDataFrameSent(
                plaintextPayload,
                useBulkLane ? NknBridgeChannel.Bulk : NknBridgeChannel.Control,
                transportPayload.Length,
                currentSessionSecurityState.SessionId?.Value);
        }

        LogFileTransferEnvelopeEvent(
            "sent",
            messageType,
            normalizedTransferId,
            source: useBulkLane ? client.BulkAddress : LocalPeerAddress,
            effectiveTransport: sentViaAcceleration ? "tuna" : "nkn");
    }

    private FileTransferRequiredTunaBulkUnavailableException CreateRequiredTunaBulkUnavailableException(string transferId)
    {
        var reason = "required_tuna_bulk_unavailable";
        if (TryGetCurrentFileTransferDataSessionReasonContext(
                transferId,
                out var sessionId,
                out var availabilityReason))
        {
            reason = availabilityReason;
        }

        if (TryGetRequiredTunaBulkUnavailableFallbackReasonForSession(sessionId, out var fallbackReason))
        {
            reason = fallbackReason;
        }

        return new FileTransferRequiredTunaBulkUnavailableException(reason);
    }

    private async Task<bool> TrySendRuntimeUnlockPreCommitProbeWithAuthorityAsync(
        MsgType messageType,
        NknBridgeChannel channel,
        byte[] envelopeBytes,
        RuntimeUnlockPreCommitProbeSendAuthority authority,
        CancellationToken ct)
    {
        if (messageType != MsgType.FileTransferDataFrame ||
            channel != NknBridgeChannel.Bulk)
        {
            LocalOperationalLog.Warn(
                "NKN.Tuna",
                $"event=runtime_unlock_precommit_probe_authority_failed; session_id={SanitizeLogToken(authority.SessionId)}; transfer_id={SanitizeLogToken(authority.TransferId)}; transaction_generation={authority.TransactionGeneration}; offer_generation={authority.OfferGeneration}; tuna_path_lease_generation={authority.TunaPathLeaseGeneration}; probe_id={SanitizeLogToken(authority.ProbeId)}; reason=invalid_message_or_channel; message_type={MapEnvelopeTypeForDiagnostics(messageType)}; channel={MapBridgeChannel(channel)}");
            return false;
        }

        var laneClient = accelerationLane;
        if (laneClient is null || !laneClient.IsAvailable)
        {
            var diagnostics = laneClient?.GetDiagnosticsSnapshot();
            LocalOperationalLog.Warn(
                "NKN.Tuna",
                $"event=runtime_unlock_precommit_probe_authority_failed; session_id={SanitizeLogToken(authority.SessionId)}; transfer_id={SanitizeLogToken(authority.TransferId)}; transaction_generation={authority.TransactionGeneration}; offer_generation={authority.OfferGeneration}; tuna_path_lease_generation={authority.TunaPathLeaseGeneration}; probe_id={SanitizeLogToken(authority.ProbeId)}; reason=lane_unavailable; lane_available={(diagnostics?.IsAvailable == true ? 1 : 0)}; last_unavailable_reason={SanitizeLogToken(diagnostics?.LastUnavailableReason ?? "none")}; terminal_sidecar_reason={SanitizeLogToken(diagnostics?.TerminalSidecarReason ?? "none")}");
            return false;
        }

        try
        {
            Task<bool>? submission = null;
            lock (accelerationGate)
            {
                var current = runtimeUnlockTransactionState;
                if (current.PathProbeState != RuntimeUnlockPathProbeState.Started || current.PathProbeId != authority.ProbeId ||
                    current.PathProbeTransport != FileTransferTransportKind.Tuna ||
                    !MatchesLocalPreCommitProbeOwnerLocked(authority.SessionId, authority.TransferId, authority.TransactionGeneration,
                        authority.OfferGeneration, authority.TunaPathLeaseGeneration, current.TunaPathLeaseListenerRunId))
                {
                    return false;
                }
                if (RequiresPaidProbeListener(authority.TunaPathLeaseGeneration, current.TunaPathLeaseListenerRunId))
                {
                    if (payerProbeListener is not { } bound || bound.Probe != authority ||
                        bound.ListenerRunId != current.TunaPathLeaseListenerRunId ||
                        laneClient is not INknTunaAccelerationSession listener ||
                        !listener.TryPublishForListenerLease(bound.Physical,
                            () => submission = listener.TrySendAsync(channel, envelopeBytes, ct)))
                        return false;
                }
                else
                {
                    submission = laneClient.TrySendAsync(channel, envelopeBytes, ct);
                }
            }
            var sent = submission is not null && await submission.ConfigureAwait(false);
            if (sent)
            {
                LocalOperationalLog.Info(
                    "NKN.Tuna",
                    $"event=runtime_unlock_precommit_probe_authority_sent; transport=tuna; session_id={SanitizeLogToken(authority.SessionId)}; transfer_id={SanitizeLogToken(authority.TransferId)}; transaction_generation={authority.TransactionGeneration}; offer_generation={authority.OfferGeneration}; tuna_path_lease_generation={authority.TunaPathLeaseGeneration}; probe_id={SanitizeLogToken(authority.ProbeId)}; channel={MapBridgeChannel(channel)}; payload_bytes={envelopeBytes.Length}");
                LocalOperationalLog.Info(
                    "NKN.Tuna",
                    $"event=tuna_accelerated_envelope_sent; message_type={MapEnvelopeTypeForDiagnostics(messageType)}; channel={MapBridgeChannel(channel)}; payload_bytes={envelopeBytes.Length}; source=runtime_unlock_precommit_probe_authority");
                return true;
            }

            var diagnostics = laneClient.GetDiagnosticsSnapshot();
            LocalOperationalLog.Warn(
                "NKN.Tuna",
                "event=runtime_unlock_precommit_probe_authority_failed" +
                $"; session_id={SanitizeLogToken(authority.SessionId)}" +
                $"; transfer_id={SanitizeLogToken(authority.TransferId)}" +
                $"; transaction_generation={authority.TransactionGeneration}" +
                $"; offer_generation={authority.OfferGeneration}" +
                $"; tuna_path_lease_generation={authority.TunaPathLeaseGeneration}" +
                $"; probe_id={SanitizeLogToken(authority.ProbeId)}" +
                "; reason=try_send_rejected" +
                $"; lane_available={(diagnostics.IsAvailable ? 1 : 0)}" +
                $"; last_unavailable_reason={SanitizeLogToken(diagnostics.LastUnavailableReason)}" +
                $"; terminal_sidecar_reason={SanitizeLogToken(diagnostics.TerminalSidecarReason)}" +
                $"; send_rejected={diagnostics.SendRejected}");
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LocalOperationalLog.Warn(
                "NKN.Tuna",
                $"event=runtime_unlock_precommit_probe_authority_failed; session_id={SanitizeLogToken(authority.SessionId)}; transfer_id={SanitizeLogToken(authority.TransferId)}; transaction_generation={authority.TransactionGeneration}; offer_generation={authority.OfferGeneration}; tuna_path_lease_generation={authority.TunaPathLeaseGeneration}; probe_id={SanitizeLogToken(authority.ProbeId)}; reason=exception; error={ex.GetType().Name}");
            return false;
        }
    }

    private bool TryGetCurrentFileTransferDataSessionAvailabilityReason(string transferId, out string reason)
    {
        if (TryGetCurrentFileTransferDataSessionReasonContext(transferId, out _, out reason))
        {
            return true;
        }

        reason = string.Empty;
        return false;
    }

    private bool TryGetCurrentFileTransferDataSessionReasonContext(
        string transferId,
        out string sessionId,
        out string reason)
    {
        sessionId = string.Empty;
        reason = string.Empty;
        if (string.IsNullOrWhiteSpace(transferId))
        {
            return false;
        }

        lock (gate)
        {
            if (!fileTransferDataSessions.TryGetValue(transferId.Trim(), out var session) ||
                session.IsDisposed)
            {
                return false;
            }

            sessionId = session.SessionId;
            reason = session.CurrentAvailabilityReason;
            return !string.IsNullOrWhiteSpace(reason);
        }
    }

    private async Task<bool> TrySendRuntimeUnlockPreCommitAckWithAuthorityAsync(
        MsgType messageType,
        NknBridgeChannel channel,
        byte[] envelopeBytes,
        RuntimeUnlockPreCommitAckSendAuthority authority,
        CancellationToken ct)
    {
        if (messageType != MsgType.FileTransferDataFrame ||
            channel != NknBridgeChannel.Bulk)
        {
            LocalOperationalLog.Warn(
                "NKN.Tuna",
                $"event=runtime_unlock_precommit_ack_authority_failed; session_id={SanitizeLogToken(authority.SessionId)}; transfer_id={SanitizeLogToken(authority.TransferId)}; transaction_generation={authority.TransactionGeneration}; offer_generation={authority.OfferGeneration}; tuna_path_lease_generation={authority.TunaPathLeaseGeneration}; probe_id={SanitizeLogToken(authority.ProbeId)}; reason=invalid_message_or_channel; message_type={MapEnvelopeTypeForDiagnostics(messageType)}; channel={MapBridgeChannel(channel)}");
            LogRuntimeUnlockPreCommitAckDeliveryResult(
                authority,
                channel,
                envelopeBytes.Length,
                FileTransferTransportKind.Unknown,
                deliveryResult: "rejected",
                rejectionReason: "invalid_message_or_channel");
            return false;
        }

        var laneClient = accelerationLane;
        if (laneClient is null || !laneClient.IsAvailable)
        {
            var diagnostics = laneClient?.GetDiagnosticsSnapshot();
            LocalOperationalLog.Warn(
                "NKN.Tuna",
                $"event=runtime_unlock_precommit_ack_authority_failed; session_id={SanitizeLogToken(authority.SessionId)}; transfer_id={SanitizeLogToken(authority.TransferId)}; transaction_generation={authority.TransactionGeneration}; offer_generation={authority.OfferGeneration}; tuna_path_lease_generation={authority.TunaPathLeaseGeneration}; probe_id={SanitizeLogToken(authority.ProbeId)}; reason=lane_unavailable; lane_available={(diagnostics?.IsAvailable == true ? 1 : 0)}; last_unavailable_reason={SanitizeLogToken(diagnostics?.LastUnavailableReason ?? "none")}; terminal_sidecar_reason={SanitizeLogToken(diagnostics?.TerminalSidecarReason ?? "none")}");
            LogRuntimeUnlockPreCommitAckDeliveryResult(
                authority,
                channel,
                envelopeBytes.Length,
                FileTransferTransportKind.Unknown,
                deliveryResult: "rejected",
                rejectionReason: "lane_unavailable");
            return false;
        }

        try
        {
            var sent = authority.StartCommitReplyWrite is { } start
                ? await laneClient.TryWritePairedCommitConfirmationAsync(envelopeBytes, authority.ExpiresUtcTicks, start, ct).ConfigureAwait(false)
                : await laneClient.TrySendAsync(channel, envelopeBytes, ct).ConfigureAwait(false);
            if (sent)
            {
                LocalOperationalLog.Info(
                    "NKN.Tuna",
                    $"event=runtime_unlock_precommit_ack_authority_sent; transport=tuna; session_id={SanitizeLogToken(authority.SessionId)}; transfer_id={SanitizeLogToken(authority.TransferId)}; transaction_generation={authority.TransactionGeneration}; offer_generation={authority.OfferGeneration}; tuna_path_lease_generation={authority.TunaPathLeaseGeneration}; probe_id={SanitizeLogToken(authority.ProbeId)}; channel={MapBridgeChannel(channel)}; payload_bytes={envelopeBytes.Length}");
                LogRuntimeUnlockPreCommitAckDeliveryResult(
                    authority,
                    channel,
                    envelopeBytes.Length,
                    FileTransferTransportKind.Tuna,
                    deliveryResult: "sent",
                    rejectionReason: "(none)");
                LocalOperationalLog.Info(
                    "NKN.Tuna",
                    $"event=tuna_accelerated_envelope_sent; message_type={MapEnvelopeTypeForDiagnostics(messageType)}; channel={MapBridgeChannel(channel)}; payload_bytes={envelopeBytes.Length}; source=runtime_unlock_precommit_ack_authority");
                return true;
            }

            var diagnostics = laneClient.GetDiagnosticsSnapshot();
            LocalOperationalLog.Warn(
                "NKN.Tuna",
                "event=runtime_unlock_precommit_ack_authority_failed" +
                $"; session_id={SanitizeLogToken(authority.SessionId)}" +
                $"; transfer_id={SanitizeLogToken(authority.TransferId)}" +
                $"; transaction_generation={authority.TransactionGeneration}" +
                $"; offer_generation={authority.OfferGeneration}" +
                $"; tuna_path_lease_generation={authority.TunaPathLeaseGeneration}" +
                $"; probe_id={SanitizeLogToken(authority.ProbeId)}" +
                "; reason=try_send_rejected" +
                $"; lane_available={(diagnostics.IsAvailable ? 1 : 0)}" +
                $"; last_unavailable_reason={SanitizeLogToken(diagnostics.LastUnavailableReason)}" +
                $"; terminal_sidecar_reason={SanitizeLogToken(diagnostics.TerminalSidecarReason)}" +
                $"; send_rejected={diagnostics.SendRejected}");
            LogRuntimeUnlockPreCommitAckDeliveryResult(
                authority,
                channel,
                envelopeBytes.Length,
                FileTransferTransportKind.Unknown,
                deliveryResult: "rejected",
                rejectionReason: "try_send_rejected");
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LocalOperationalLog.Warn(
                "NKN.Tuna",
                $"event=runtime_unlock_precommit_ack_authority_failed; session_id={SanitizeLogToken(authority.SessionId)}; transfer_id={SanitizeLogToken(authority.TransferId)}; transaction_generation={authority.TransactionGeneration}; offer_generation={authority.OfferGeneration}; tuna_path_lease_generation={authority.TunaPathLeaseGeneration}; probe_id={SanitizeLogToken(authority.ProbeId)}; reason=exception; error={ex.GetType().Name}");
            LogRuntimeUnlockPreCommitAckDeliveryResult(
                authority,
                channel,
                envelopeBytes.Length,
                FileTransferTransportKind.Unknown,
                deliveryResult: "rejected",
                rejectionReason: ex.GetType().Name);
            return false;
        }
    }

    private static void LogRuntimeUnlockPreCommitAckDeliveryResult(
        RuntimeUnlockPreCommitAckSendAuthority authority,
        NknBridgeChannel channel,
        int payloadBytes,
        FileTransferTransportKind actualTransport,
        string deliveryResult,
        string rejectionReason)
    {
        LocalOperationalLog.Info(
            "NKN.Tuna",
            $"event=runtime_unlock_precommit_probe_ack_delivery_result; session_id={SanitizeLogToken(authority.SessionId)}; transfer_id={SanitizeLogToken(authority.TransferId)}; frame_type={FileTransferProtocol.RuntimeUnlockPreCommitProbeAckFrameType}; transaction_generation={authority.TransactionGeneration}; offer_generation={authority.OfferGeneration}; tuna_path_lease_generation={authority.TunaPathLeaseGeneration}; probe_id={SanitizeLogToken(authority.ProbeId)}; ack_authority_source=runtime_unlock_precommit_ack_authority; ack_authority_generation={authority.OfferGeneration}; intended_transport=tuna; actual_transport={FormatFileTransferTransportKindForLog(actualTransport)}; lane={MapBridgeChannel(channel)}; payload_bytes={payloadBytes}; delivery_result={SanitizeLogToken(deliveryResult)}; rejection_reason={SanitizeLogToken(rejectionReason)}");
    }

    private static void LogRuntimeUnlockPreCommitProbeDeliveryResult(
        RuntimeUnlockPreCommitProbeSendAuthority authority,
        NknBridgeChannel channel,
        int payloadBytes,
        FileTransferTransportKind actualTransport,
        string deliveryResult,
        string rejectionReason)
    {
        LocalOperationalLog.Info(
            "NKN.Tuna",
            $"event=runtime_unlock_precommit_probe_delivery_result; session_id={SanitizeLogToken(authority.SessionId)}; transfer_id={SanitizeLogToken(authority.TransferId)}; frame_type={FileTransferProtocol.RuntimeUnlockPreCommitProbeFrameType}; transaction_generation={authority.TransactionGeneration}; offer_generation={authority.OfferGeneration}; tuna_path_lease_generation={authority.TunaPathLeaseGeneration}; probe_id={SanitizeLogToken(authority.ProbeId)}; probe_authority_source=runtime_unlock_precommit_probe_authority; probe_authority_generation={authority.OfferGeneration}; intended_transport=tuna; actual_transport={FormatFileTransferTransportKindForLog(actualTransport)}; lane={MapBridgeChannel(channel)}; payload_bytes={payloadBytes}; delivery_result={SanitizeLogToken(deliveryResult)}; rejection_reason={SanitizeLogToken(rejectionReason)}");
    }

    private bool DoesFileTransferDataFrameFitTransportBudget(
        string transferId,
        MsgType messageType,
        byte[] plaintextPayload,
        bool useBulkLane)
        => TryMeasureFileTransferDataFrameTransportBudget(
            transferId,
            messageType,
            plaintextPayload,
            useBulkLane,
            out var measurement) && measurement.Fits;

    private bool TryMeasureFileTransferDataFrameTransportBudget(
        string transferId,
        MsgType messageType,
        byte[] plaintextPayload,
        bool useBulkLane,
        out FileTransferTransportBudgetMeasurement measurement)
    {
        measurement = default;
        try
        {
            var normalizedTransferId = NormalizeRequiredFileTransferId(transferId);
            if (!TryGetCurrentEnvelopeCode(out var envelopeCode))
            {
                return false;
            }

            var destination = useBulkLane ? remoteBulkEndpoint : remoteEndpoint;
            if (string.IsNullOrWhiteSpace(destination))
            {
                return false;
            }

            var securePayload = CreateSecureFileTransferPayloadForBudgetEstimate(
                messageType,
                normalizedTransferId,
                plaintextPayload,
                useBulkIdentity: useBulkLane);
            var envelope = new Envelope(
                Version: EnvelopeVersion,
                Code: envelopeCode,
                MessageId: Guid.NewGuid().ToString("N"),
                Type: messageType,
                Payload: securePayload,
                UnixTimeMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ReplyTo: null);
            var transportPayload = EnvelopeCodec.Serialize(envelope);
            var bridgeCommandBytes = NknBridgePayloadAccounting.MeasureSendFrameBytes(destination ?? string.Empty, transportPayload);
            measurement = new FileTransferTransportBudgetMeasurement(
                plaintextPayload.Length,
                securePayload.Length,
                transportPayload.Length,
                bridgeCommandBytes,
                transportPayload.Length <= FileTransferMaxBridgePayloadBytes);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or CryptographicException or OverflowException)
        {
            return false;
        }
    }

    private bool DoesFileTransferChunkFitTransportBudget(
        string transferId,
        int chunkCount,
        int rawChunkSize,
        int negotiatedDataProtocolVersion)
    {
        if (currentSessionSecurityState.SessionId is not SessionId sessionId)
        {
            throw new InvalidOperationException("Session security state does not have an active session id.");
        }

        if (!TryGetCurrentEnvelopeCode(out var envelopeCode))
        {
            throw new InvalidOperationException("Session context is not set.");
        }

        var normalizedTransferId = NormalizeRequiredFileTransferId(transferId);
        var chunkIndex = Math.Max(0, chunkCount - 1);
        var estimateFrame = CreateChunkFrameForTransportBudgetEstimate(
            negotiatedDataProtocolVersion,
            sessionId.Value,
            normalizedTransferId,
            chunkIndex,
            chunkCount,
            rawChunkSize);
        var plaintextPayload = SerializeFileTransferDataFrameForWire(estimateFrame);

        var securePayload = CreateSecureFileTransferPayloadForBudgetEstimate(
            MsgType.FileTransferDataFrame,
            normalizedTransferId,
            plaintextPayload);
        var envelope = new Envelope(
            Version: EnvelopeVersion,
            Code: envelopeCode,
            MessageId: Guid.NewGuid().ToString("N"),
            Type: MsgType.FileTransferDataFrame,
            Payload: securePayload,
            UnixTimeMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ReplyTo: null);
        var transportPayload = EnvelopeCodec.Serialize(envelope);
        var bridgeCommandBytes = NknBridgePayloadAccounting.MeasureSendFrameBytes(remoteBulkEndpoint ?? string.Empty, transportPayload);
        LogFileTransferPayloadBudget(
            normalizedTransferId,
            MsgType.FileTransferDataFrame,
            estimateFrame.Type,
            "bulk_estimate",
            plaintextPayload.Length,
            securePayload.Length,
            transportPayload.Length,
            bridgeCommandBytes,
            rawChunkSize,
            1,
            ResolvePayloadEfficiencyProfileNameForDiagnostics(),
            rejected: transportPayload.Length > FileTransferMaxBridgePayloadBytes);
        return transportPayload.Length <= FileTransferMaxBridgePayloadBytes;
    }

    private static FileTransferDataFrame CreateChunkFrameForTransportBudgetEstimate(
        int negotiatedDataProtocolVersion,
        string sessionId,
        string transferId,
        int chunkIndex,
        int chunkCount,
        int rawChunkSize)
    {
        if (negotiatedDataProtocolVersion == FileTransferProtocol.ProtocolVersionV4)
        {
            return new FileTransferChunkBatchFrameV4
            {
                SessionId = sessionId,
                TransferId = transferId,
                StartChunkIndex = chunkIndex,
                ChunkCount = 1,
                DataSegments = new[] { new byte[rawChunkSize] },
                BatchProfile = "v4_default_21k",
            };
        }

        if (negotiatedDataProtocolVersion != FileTransferProtocol.ProtocolVersionV6)
        {
            throw new InvalidOperationException("Only V4 and V6 file-transfer data frames are supported.");
        }

        return new FileTransferChunkBatchFrameV6
        {
            SessionId = sessionId,
            TransferId = transferId,
            StartChunkIndex = chunkIndex,
            ChunkCount = 1,
            DataSegments = new[] { new byte[rawChunkSize] },
            BatchProfile = "v4_default_21k",
        };
    }

    private static bool TryCalculateFileTransferChunkCount(long fileSizeBytes, int chunkSizeBytes, out int chunkCount)
    {
        chunkCount = 0;
        if (fileSizeBytes <= 0 || chunkSizeBytes <= 0)
        {
            return false;
        }

        try
        {
            chunkCount = checked((int)((fileSizeBytes + chunkSizeBytes - 1) / chunkSizeBytes));
            return chunkCount > 0;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    private void SetFileTransferDataSessionsAvailability(
        bool isAvailable,
        string reason,
        bool requiresResumeRequest,
        FileTransferTransportHandoffKind handoffKind = FileTransferTransportHandoffKind.None,
        FileTransferTransportKind targetTransport = FileTransferTransportKind.Unknown,
        PostTunaFallbackHandoffEvidence? postTunaFallbackHandoffEvidence = null,
        PostTunaFallbackAvailabilityProofEvidence? postTunaFallbackProofBoundary = null,
        (string SessionId, long Generation)? pausePublication = null,
        long? releaseOfPauseGeneration = null)
    {
        var effectiveHandoffKind = ResolveFileTransferDataSessionAvailabilityHandoffKind(
            reason,
            handoffKind,
            targetTransport);
        TransportFileTransferDataSession[] sessions;
        int staleSessionCount;
        var proofReplacementRejected = false;
        PostTunaFallbackHandoffEvidence? rejectedReplacementEvidence = null;
        var explicitHandoff = requiresResumeRequest &&
                              effectiveHandoffKind != FileTransferTransportHandoffKind.None;
        lock (gate)
        {
            var staleTransferIds = fileTransferDataSessions
                .Where(static pair => pair.Value.IsDisposed)
                .Select(static pair => pair.Key)
                .ToArray();
            foreach (var staleTransferId in staleTransferIds)
            {
                fileTransferDataSessions.Remove(staleTransferId);
                RemoveFileTransferRouteHintsForTransferUnsafe(staleTransferId);
                fileTransferPostTunaFallbackHandoffEvidence.Remove(staleTransferId);
            }

            if (postTunaFallbackHandoffEvidence is { IsComplete: true } retainedEvidence)
            {
                if (!fileTransferDataSessions.TryGetValue(
                        retainedEvidence.TransferId,
                        out var evidenceSession) ||
                    evidenceSession.IsDisposed ||
                    !string.Equals(
                        evidenceSession.SessionId,
                        retainedEvidence.SessionId,
                        StringComparison.Ordinal))
                {
                    proofReplacementRejected = true;
                    rejectedReplacementEvidence = retainedEvidence;
                    postTunaFallbackHandoffEvidence = null;
                }

                var hasCurrentEvidence =
                    fileTransferPostTunaFallbackHandoffEvidence.TryGetValue(
                        retainedEvidence.TransferId,
                        out var currentEvidence);
                if (!proofReplacementRejected &&
                    hasCurrentEvidence &&
                    currentEvidence != retainedEvidence &&
                    !currentEvidence!.CanBeReplacedBy(retainedEvidence))
                {
                    proofReplacementRejected = true;
                    rejectedReplacementEvidence = retainedEvidence;
                    postTunaFallbackHandoffEvidence = null;
                }
                else if (!proofReplacementRejected &&
                         (!hasCurrentEvidence || currentEvidence != retainedEvidence))
                {
                    fileTransferPostTunaFallbackHandoffEvidence[retainedEvidence.TransferId] =
                        retainedEvidence;
                }
            }

            staleSessionCount = staleTransferIds.Length;
            if (fileTransferDataSessions.Count == 0)
            {
                if (requiresResumeRequest || explicitHandoff)
                {
                    TryRecordPendingFileTransferV6HandoffLocked(
                        currentSessionSecurityState.SessionId?.Value,
                        reason,
                        effectiveHandoffKind,
                        targetTransport,
                        "availability_no_sessions");
                    LocalOperationalLog.Warn(
                        "NKN.Tuna",
                        $"event=filetransfer_data_session_availability_no_sessions; is_available={(isAvailable ? 1 : 0)}; reason={SanitizeLogToken(reason)}; requires_resume_request={(requiresResumeRequest ? 1 : 0)}; handoff_kind={FormatFileTransferTransportHandoffKindForLog(effectiveHandoffKind)}; target_transport={FormatFileTransferTransportKindForLog(targetTransport)}; stale_session_count={staleSessionCount}");
                }

                return;
            }

            sessions = fileTransferDataSessions.Values.ToArray();
            var subscriberCount = sessions.Sum(static session => session.AvailabilitySubscriberCount);
            if (subscriberCount == 0 && (requiresResumeRequest || explicitHandoff))
            {
                TryRecordPendingFileTransferV6HandoffLocked(
                    currentSessionSecurityState.SessionId?.Value,
                    reason,
                    effectiveHandoffKind,
                    targetTransport,
                    "availability_no_subscribers");
            }
        }

        if (requiresResumeRequest || explicitHandoff)
        {
            LocalOperationalLog.Info(
                "NKN.Tuna",
                $"event=filetransfer_data_session_availability_broadcast; session_count={sessions.Length}; stale_session_count={staleSessionCount}; subscriber_count={sessions.Sum(static session => session.AvailabilitySubscriberCount)}; is_available={(isAvailable ? 1 : 0)}; reason={SanitizeLogToken(reason)}; requires_resume_request={(requiresResumeRequest ? 1 : 0)}; handoff_kind={FormatFileTransferTransportHandoffKindForLog(effectiveHandoffKind)}; target_transport={FormatFileTransferTransportKindForLog(targetTransport)}");
        }

        if (proofReplacementRejected)
        {
            LocalOperationalLog.Info(
                "NKN.Tuna",
                $"event=runtime_unlock_uncommitted_tuna_fallback_transport_adoption_stage_invalidated; session_id={SanitizeLogToken(rejectedReplacementEvidence?.SessionId ?? "(none)")}; transfer_id={SanitizeLogToken(rejectedReplacementEvidence?.TransferId ?? "(none)")}; direction={FormatFileTransferDirection(rejectedReplacementEvidence?.Direction ?? FileTransferDirection.Outbound)}; proof_generation={rejectedReplacementEvidence?.ProofGeneration ?? 0}; proof_transport_epoch={rejectedReplacementEvidence?.SourceTransportEpoch ?? 0}; proof_live_route_epoch={rejectedReplacementEvidence?.SourceLiveRouteEpoch ?? 0}; proof_leg_generation={rejectedReplacementEvidence?.SourceLegGeneration ?? 0}; proof_bridge_recovery_generation={rejectedReplacementEvidence?.SourceBridgeRecoveryGeneration ?? 0}; decision_reason=peer_proof_replacement_stale");
        }

        foreach (var session in sessions)
        {
            if (pausePublication is { } publication && publication.SessionId != session.SessionId) continue;
            var proofScopedFallbackBoundary =
                (postTunaFallbackHandoffEvidence is { IsComplete: true } evidence &&
                 string.Equals(evidence.SessionId, session.SessionId, StringComparison.Ordinal) &&
                 string.Equals(evidence.TransferId, session.TransferId, StringComparison.Ordinal)) ||
                (postTunaFallbackProofBoundary is { IsComplete: true } boundary &&
                 string.Equals(boundary.PeerProofEvidence.SessionId, session.SessionId, StringComparison.Ordinal) &&
                 string.Equals(boundary.PeerProofEvidence.TransferId, session.TransferId, StringComparison.Ordinal));
            if (!proofScopedFallbackBoundary &&
                effectiveHandoffKind == FileTransferTransportHandoffKind.TunaToNormalFallback &&
                targetTransport == FileTransferTransportKind.RegularNkn)
            {
                LocalOperationalLog.Info(
                    "NKN.Tuna",
                    $"event=filetransfer_fallback_availability_evidence_held_for_coordinator_transition; session_id={SanitizeLogToken(session.SessionId)}; transfer_id={SanitizeLogToken(session.TransferId)}; is_available={(isAvailable ? 1 : 0)}; reason={SanitizeLogToken(reason)}; decision_reason=peer_fallback_proof_required");
                continue;
            }

            if (isAvailable &&
                IsFileTransferRouteTransitionPauseBound(
                    session.SessionId,
                    session.TransferId) &&
                !proofScopedFallbackBoundary)
            {
                LocalOperationalLog.Info(
                    "NKN.Tuna",
                    $"event=filetransfer_regular_v4_to_tuna_route_transition_pause_release_rejected; session_id={SanitizeLogToken(session.SessionId)}; transfer_id={SanitizeLogToken(session.TransferId)}; reason={SanitizeLogToken(reason)}; decision_reason=coordinator_transition_disposition_required");
                continue;
            }

            if (!proofScopedFallbackBoundary &&
                ShouldSuppressImmediateRegularNknAvailabilityForActiveFileTunaRoute(
                    session,
                    reason,
                    effectiveHandoffKind,
                    targetTransport))
            {
                continue;
            }

            if (!proofScopedFallbackBoundary)
            {
                TrackFileTransferRouteHintForHandoff(
                    session.TransferId,
                    effectiveHandoffKind,
                    targetTransport,
                    "availability_broadcast",
                    reason);
            }

            long receiverBarrierPauseGeneration;
            lock (accelerationGate)
            {
                receiverBarrierPauseGeneration = fileTransferTunaActivationPauseSessionId == session.SessionId
                    ? fileTransferTunaActivationPauseGeneration : 0;
            }
            session.SetAvailability(
                isAvailable,
                reason,
                requiresResumeRequest,
                effectiveHandoffKind,
                targetTransport,
                proofScopedFallbackBoundary ? postTunaFallbackHandoffEvidence : null,
                proofScopedFallbackBoundary ? postTunaFallbackProofBoundary : null,
                receiverBarrierPauseGeneration,
                pausePublication?.Generation,
                releaseOfPauseGeneration: releaseOfPauseGeneration);
        }
    }

    private bool HasActiveFileTransferDataSessionsForRecovery()
    {
        lock (gate)
        {
            if (fileTransferDataSessions.Any(static pair => !pair.Value.IsDisposed))
            {
                return true;
            }

            return fileFallbackOffers.Any(static offer => offer.Admitted);
        }
    }

    private bool TryCaptureFileFallbackParticipants(string sessionId, out FileFallbackParticipant[]? owners)
    {
        lock (gate)
        {
            // One immutable offer snapshot while data-session membership is locked. A
            // channel keeps its incarnation even if its wire ID has since been reused.
            var participants = fileFallbackOffers.Where(o => o.Admitted && o.Owner.SessionId == sessionId)
                .Select(o => new FileFallbackParticipant(o.Owner, o.Reservation)).ToHashSet();
            foreach (var channel in fileTransferDataSessions.Values)
            {
                if (channel.IsDisposed || channel.SessionId != sessionId) continue;
                if (channel.OfferOwner is not { } owner)
                {
                    owners = null; // Unbound channel: preserve fallback, never infer cancellation.
                    return true;
                }
                participants.Add(new(owner, null));
            }
            owners = participants.ToArray();
            return owners.Length != 0;
        }
    }

    private FileTransferTransportHandoffKind ResolveFileTransferDataSessionAvailabilityHandoffKind(
        string reason,
        FileTransferTransportHandoffKind handoffKind,
        FileTransferTransportKind targetTransport)
    {
        if (targetTransport != FileTransferTransportKind.RegularNkn)
        {
            return handoffKind;
        }

        var normalizedReason = SanitizeLogToken(reason);
        if (handoffKind is FileTransferTransportHandoffKind.RegularNknRecovery or FileTransferTransportHandoffKind.TunaToNormalFallback &&
            TryGetUnresolvedFileTransferV6TransportEpochForCurrentSession(out var unresolvedFallbackEpoch) &&
            unresolvedFallbackEpoch.TargetTransport == FileTransferTransportKind.RegularNkn &&
            unresolvedFallbackEpoch.HandoffKind == FileTransferTransportHandoffKind.TunaToNormalFallback &&
            (IsRegularNknRecoveryProbeToken(normalizedReason) ||
             string.Equals(normalizedReason, "receive_stall_recovery", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(normalizedReason, "transport_recovered_unproven", StringComparison.OrdinalIgnoreCase)))
        {
            LocalOperationalLog.Info(
                "NKN.Tuna",
                $"event=filetransfer_v6_availability_handoff_kind_preserved; session_id={SanitizeLogToken(unresolvedFallbackEpoch.SessionId)}; transfer_id={SanitizeLogToken(unresolvedFallbackEpoch.TransferId)}; direction={unresolvedFallbackEpoch.Direction.ToString().ToLowerInvariant()}; transport_epoch={unresolvedFallbackEpoch.TransportEpoch}; reason={normalizedReason}; requested_handoff_kind={FormatFileTransferTransportHandoffKindForLog(handoffKind)}; effective_handoff_kind={FormatFileTransferTransportHandoffKindForLog(FileTransferTransportHandoffKind.TunaToNormalFallback)}");
            return FileTransferTransportHandoffKind.TunaToNormalFallback;
        }

        if (handoffKind != FileTransferTransportHandoffKind.TunaToNormalFallback)
        {
            return handoffKind;
        }

        if (IsRegularNknRecoveryProbeToken(normalizedReason))
        {
            return FileTransferTransportHandoffKind.RegularNknRecovery;
        }

        if (string.Equals(normalizedReason, "transport_recovered_unproven", StringComparison.OrdinalIgnoreCase) &&
            TryGetUnresolvedFileTransferV6TransportEpochForCurrentSession(out var unresolvedEpoch) &&
            unresolvedEpoch.TargetTransport == FileTransferTransportKind.RegularNkn &&
            unresolvedEpoch.HandoffKind == FileTransferTransportHandoffKind.RegularNknRecovery)
        {
            LocalOperationalLog.Info(
                "NKN.Tuna",
                $"event=filetransfer_v6_availability_handoff_kind_preserved; session_id={SanitizeLogToken(unresolvedEpoch.SessionId)}; transfer_id={SanitizeLogToken(unresolvedEpoch.TransferId)}; direction={unresolvedEpoch.Direction.ToString().ToLowerInvariant()}; transport_epoch={unresolvedEpoch.TransportEpoch}; reason={normalizedReason}; requested_handoff_kind={FormatFileTransferTransportHandoffKindForLog(handoffKind)}; effective_handoff_kind={FormatFileTransferTransportHandoffKindForLog(FileTransferTransportHandoffKind.RegularNknRecovery)}");
            return FileTransferTransportHandoffKind.RegularNknRecovery;
        }

        return handoffKind;
    }

    private bool RequestFileTransferDataSessionsHandoff(
        string reason,
        FileTransferTransportHandoffKind handoffKind,
        FileTransferTransportKind targetTransport,
        string? sessionId = null,
        RuntimeUnlockRouteCommitSnapshot? runtimeUnlockPreCommitProbeSnapshot = null,
        long? ordinaryGeneration = null)
    {
        TransportFileTransferDataSession[] sessions;
        int staleSessionCount;
        int subscriberCount;
        var normalizedReason = SanitizeLogToken(reason);
        var normalizedSessionId = string.IsNullOrWhiteSpace(sessionId)
            ? currentSessionSecurityState.SessionId?.Value
            : sessionId.Trim();
        lock (gate)
        {
            if (ordinaryGeneration is long source && (runtimeUnlockPreCommitProbeSnapshot is null
                    ? !IsOrdinaryFileHandoffCurrent(source, normalizedSessionId)
                    : source != Interlocked.Read(ref fileActivationHandoffResetGeneration)))
                return false;
            var staleTransferIds = fileTransferDataSessions
                .Where(static pair => pair.Value.IsDisposed)
                .Select(static pair => pair.Key)
                .ToArray();
            foreach (var staleTransferId in staleTransferIds)
            {
                fileTransferDataSessions.Remove(staleTransferId);
                RemoveFileTransferRouteHintsForTransferUnsafe(staleTransferId);
            }

            staleSessionCount = staleTransferIds.Length;
            sessions = fileTransferDataSessions.Values.Where(session =>
                (normalizedSessionId is null || session.SessionId == normalizedSessionId) &&
                ProbeBelongsToChannel(runtimeUnlockPreCommitProbeSnapshot, session)).ToArray();
            if (sessions.Length == 0)
            {
                var recorded = TryRecordPendingFileTransferV6HandoffLocked(
                    normalizedSessionId,
                    normalizedReason,
                    handoffKind,
                    targetTransport,
                    "no_sessions",
                    runtimeUnlockPreCommitProbeSnapshot, ordinaryGeneration);
                LocalOperationalLog.Warn(
                    "NKN.Tuna",
                    $"event=filetransfer_data_session_handoff_no_sessions; reason={normalizedReason}; handoff_kind={FormatFileTransferTransportHandoffKindForLog(handoffKind)}; target_transport={FormatFileTransferTransportKindForLog(targetTransport)}; stale_session_count={staleSessionCount}");
                return recorded;
            }

            subscriberCount = sessions.Sum(static session => session.AvailabilitySubscriberCount);
            if (subscriberCount == 0)
            {
                TryRecordPendingFileTransferV6HandoffLocked(
                    normalizedSessionId,
                    normalizedReason,
                    handoffKind,
                    targetTransport,
                    "no_subscribers",
                    runtimeUnlockPreCommitProbeSnapshot, ordinaryGeneration);
            }
        }

        LocalOperationalLog.Info(
            "NKN.Tuna",
            $"event=filetransfer_data_session_handoff_broadcast; session_count={sessions.Length}; stale_session_count={staleSessionCount}; subscriber_count={subscriberCount}; reason={normalizedReason}; handoff_kind={FormatFileTransferTransportHandoffKindForLog(handoffKind)}; target_transport={FormatFileTransferTransportKindForLog(targetTransport)}");

        var published = false;
        foreach (var session in sessions)
        {
            TrackFileTransferRouteHintForHandoff(
                session.TransferId,
                handoffKind,
                targetTransport,
                "handoff_broadcast",
                normalizedReason);
            published |= session.TryPublishHandoff(
                normalizedReason,
                handoffKind,
                targetTransport,
                FilterRuntimeUnlockResponderObservationForSession(
                    runtimeUnlockPreCommitProbeSnapshot,
                    session), ordinaryGeneration);
        }
        return published;
    }

    private static bool ProbeBelongsToChannel(RuntimeUnlockRouteCommitSnapshot? snapshot, TransportFileTransferDataSession channel)
        => snapshot is null || (snapshot.SessionId == channel.SessionId && snapshot.TransferId == channel.TransferId);

    private static RuntimeUnlockRouteCommitSnapshot?
        FilterRuntimeUnlockResponderObservationForSession(
            RuntimeUnlockRouteCommitSnapshot? snapshot,
            TransportFileTransferDataSession session)
    {
        if (snapshot?.ResponderPeerProbeRouteTransitionObservation is not
            { } observation)
        {
            return snapshot;
        }

        return string.Equals(
                   observation.SessionId,
                   session.SessionId,
                   StringComparison.Ordinal) &&
               string.Equals(
                   observation.TransferId,
                   session.TransferId,
                   StringComparison.Ordinal)
            ? snapshot
            : snapshot with
            {
                ResponderPeerProbeRouteTransitionObservation = null,
            };
    }

    private static bool ShouldPersistPendingFileTransferV6Handoff(
        FileTransferTransportHandoffKind handoffKind,
        FileTransferTransportKind targetTransport)
        => handoffKind == FileTransferTransportHandoffKind.NormalToTunaActivation &&
           targetTransport == FileTransferTransportKind.Tuna;

    private bool TryRecordPendingFileTransferV6HandoffLocked(
        string? sessionId,
        string reason,
        FileTransferTransportHandoffKind handoffKind,
        FileTransferTransportKind targetTransport,
        string trigger,
        RuntimeUnlockRouteCommitSnapshot? runtimeUnlockPreCommitProbeSnapshot = null,
        long? ordinaryGeneration = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId) ||
            !ShouldPersistPendingFileTransferV6Handoff(handoffKind, targetTransport) ||
            (runtimeUnlockPreCommitProbeSnapshot is null && (ordinaryGeneration is not long source || !IsOrdinaryFileHandoffCurrent(source, sessionId))) ||
            (runtimeUnlockPreCommitProbeSnapshot is { } probe && (probe.SessionId != sessionId || string.IsNullOrEmpty(probe.TransferId))))
        {
            return false;
        }

        var normalizedSessionId = sessionId.Trim();
        var intent = new FileTransferV6PendingHandoffIntent(
            normalizedSessionId,
            SanitizeLogToken(reason),
            handoffKind,
            targetTransport,
            DateTimeOffset.UtcNow,
            ordinaryGeneration,
            runtimeUnlockPreCommitProbeSnapshot);
        pendingFileTransferV6HandoffsBySession[normalizedSessionId] = intent;
        LocalOperationalLog.Info(
            "NKN.Tuna",
            $"event=filetransfer_v6_pending_handoff_recorded; session_id={SanitizeLogToken(normalizedSessionId)}; reason={intent.Reason}; trigger={SanitizeLogToken(trigger)}; handoff_kind={FormatFileTransferTransportHandoffKindForLog(handoffKind)}; target_transport={FormatFileTransferTransportKindForLog(targetTransport)}; runtime_unlock_snapshot={(runtimeUnlockPreCommitProbeSnapshot is null ? 0 : 1)}; transaction_generation={runtimeUnlockPreCommitProbeSnapshot?.TransactionGeneration ?? 0}; offer_generation={runtimeUnlockPreCommitProbeSnapshot?.OfferGeneration ?? 0}; tuna_path_lease_generation={runtimeUnlockPreCommitProbeSnapshot?.TunaPathLeaseGeneration ?? 0}");
        return true;
    }

    private bool TryRecordPendingFileTransferV6Handoff(
        string? sessionId,
        string reason,
        FileTransferTransportHandoffKind handoffKind,
        FileTransferTransportKind targetTransport,
        string trigger,
        RuntimeUnlockRouteCommitSnapshot? runtimeUnlockPreCommitProbeSnapshot = null,
        long? ordinaryGeneration = null)
    {
        lock (gate)
        {
            return TryRecordPendingFileTransferV6HandoffLocked(
                sessionId,
                reason,
                handoffKind,
                targetTransport,
                trigger,
                runtimeUnlockPreCommitProbeSnapshot, ordinaryGeneration);
        }
    }

    private bool TryReplayPendingFileTransferV6Handoff(TransportFileTransferDataSession session, string trigger)
    {
        FileTransferV6PendingHandoffIntent? intent = null;
        lock (gate)
        {
            if (session.IsDisposed ||
                !fileTransferDataSessions.TryGetValue(session.TransferId, out var current) ||
                !ReferenceEquals(current, session) ||
                !pendingFileTransferV6HandoffsBySession.TryGetValue(session.SessionId, out var candidate))
            {
                return false;
            }

            intent = candidate;
        }

        // An ordinary answer is evidence about one negotiation, not a session-wide
        // instruction for future files. Coordinator-issued probe snapshots have their own authority.
        if (!ProbeBelongsToChannel(intent.RuntimeUnlockPreCommitProbeSnapshot, session)) return false;
        if (intent.RuntimeUnlockPreCommitProbeSnapshot is null)
        {
            lock (accelerationGate)
            {
                if (intent.OrdinaryGeneration is not long source || !IsOrdinaryFileHandoffCurrent(source, session.SessionId) ||
                    accelerationSessionId != session.SessionId ||
                    (accelerationNegotiatedLanes & NknAccelerationLaneKind.File) == 0 ||
                    accelerationUserStoppedSessionId == session.SessionId)
                    return false;
            }
        }

        if (!session.TryPublishHandoff(intent.Reason, intent.HandoffKind, intent.TargetTransport,
                FilterRuntimeUnlockResponderObservationForSession(intent.RuntimeUnlockPreCommitProbeSnapshot, session),
                intent.OrdinaryGeneration)) return false;
        LocalOperationalLog.Info(
            "NKN.Tuna",
            $"event=filetransfer_v6_pending_handoff_replayed; session_id={SanitizeLogToken(session.SessionId)}; transfer_id={SanitizeLogToken(session.TransferId)}; reason={intent.Reason}; trigger={SanitizeLogToken(trigger)}; handoff_kind={FormatFileTransferTransportHandoffKindForLog(intent.HandoffKind)}; target_transport={FormatFileTransferTransportKindForLog(intent.TargetTransport)}");

        return true;
    }

    private bool ShouldSuppressImmediateRegularNknAvailabilityForActiveFileTunaRoute(
        TransportFileTransferDataSession session,
        string reason,
        FileTransferTransportHandoffKind handoffKind,
        FileTransferTransportKind targetTransport)
    {
        if (targetTransport != FileTransferTransportKind.RegularNkn ||
            handoffKind is not (FileTransferTransportHandoffKind.TunaToNormalFallback or FileTransferTransportHandoffKind.RegularNknRecovery) ||
            session.IsDisposed)
        {
            return false;
        }

        FileTransferRouteHint routeHint;
        lock (gate)
        {
            if (!fileTransferDataSessions.TryGetValue(session.TransferId, out var current) ||
                !ReferenceEquals(current, session) ||
                !TryGetFileTransferRouteHintUnsafe(session.SessionId, session.TransferId, out routeHint) ||
                routeHint.Route != FileTransferRoute.FileTunaV4)
            {
                return false;
            }
        }

        bool fileTunaHealthy;
        lock (accelerationGate)
        {
            fileTunaHealthy =
                IsAccelerationNegotiatedAndHealthyUnsafe(session.SessionId) &&
                (accelerationNegotiatedLanes & NknAccelerationLaneKind.File) == NknAccelerationLaneKind.File &&
                !string.Equals(accelerationUserStoppedSessionId, session.SessionId, StringComparison.Ordinal);
        }

        if (!fileTunaHealthy)
        {
            return false;
        }

        LocalOperationalLog.Info(
            "NKN.Tuna",
            $"event=filetransfer_v6_availability_suppressed_for_active_tuna_route; session_id={SanitizeLogToken(session.SessionId)}; transfer_id={SanitizeLogToken(session.TransferId)}; reason={SanitizeLogToken(reason)}; handoff_kind={FormatFileTransferTransportHandoffKindForLog(handoffKind)}; target_transport={FormatFileTransferTransportKindForLog(targetTransport)}; suppressed_route={SanitizeLogToken(routeHint.Token)}; suppressed_protocol_version={routeHint.ProtocolVersion}; route_hint_source={SanitizeLogToken(routeHint.Source)}");
        return true;
    }

    private void DeliverWaitingOrdinaryHandoffs(string sessionId, long generation)
    {
        TransportFileTransferDataSession[] sessions;
        lock (gate) sessions = fileTransferDataSessions.Values.Where(s => s.SessionId == sessionId).ToArray();
        foreach (var session in sessions)
            if (session.IsAvailable && session.HasWaitingOrdinarySubscriber(generation))
                TryRequestCurrentTunaActivationHandoffForFileTransferSession(session, "runtime_unlock_committed", generation);
    }

    private bool TryRequestCurrentTunaActivationHandoffForFileTransferSession(TransportFileTransferDataSession session, string trigger,
        long? waitingGeneration = null)
    {
        if (session.IsDisposed)
        {
            return false;
        }

        var currentSessionId = currentSessionSecurityState.SessionId?.Value;
        FileTransferRouteHint? routeHint = null;
        lock (gate)
        {
            if (!fileTransferDataSessions.TryGetValue(session.TransferId, out var current) ||
                !ReferenceEquals(current, session))
            {
                return false;
            }

            if (TryGetFileTransferRouteHintUnsafe(session.SessionId, session.TransferId, out var candidateRouteHint))
            {
                routeHint = candidateRouteHint;
            }
        }

        if (routeHint?.Route == FileTransferRoute.FileTunaV4)
        {
            return false;
        }

        long ordinaryGeneration;
        lock (accelerationGate)
        {
            if (accelerationLane?.IsAvailable != true ||
                (accelerationNegotiatedLanes & NknAccelerationLaneKind.File) != NknAccelerationLaneKind.File ||
                string.IsNullOrWhiteSpace(accelerationSessionId) ||
                string.IsNullOrWhiteSpace(currentSessionId) ||
                !string.Equals(accelerationSessionId, currentSessionId, StringComparison.Ordinal) ||
                !string.Equals(accelerationSessionId, session.SessionId, StringComparison.Ordinal) ||
                string.Equals(accelerationUserStoppedSessionId, currentSessionId, StringComparison.Ordinal))
            {
                return false;
            }
            ordinaryGeneration = fileActivationHandoffResetGeneration;
            if (!IsOrdinaryFileHandoffCurrent(ordinaryGeneration, session.SessionId) ||
                (waitingGeneration.HasValue && waitingGeneration != ordinaryGeneration)) return false;
        }

        const string reason = "active_tuna_session_registered";
        TrackFileTransferRouteHintForHandoff(
            session.TransferId,
            FileTransferTransportHandoffKind.NormalToTunaActivation,
            FileTransferTransportKind.Tuna,
            "active_tuna_session_registered");
        LocalOperationalLog.Info(
            "NKN.Tuna",
            $"event=filetransfer_v6_active_tuna_handoff_synthesized; session_id={SanitizeLogToken(session.SessionId)}; transfer_id={SanitizeLogToken(session.TransferId)}; reason={reason}; trigger={SanitizeLogToken(trigger)}; handoff_kind={FormatFileTransferTransportHandoffKindForLog(FileTransferTransportHandoffKind.NormalToTunaActivation)}; target_transport={FormatFileTransferTransportKindForLog(FileTransferTransportKind.Tuna)}");
        return session.PublishHandoffToSubscribers(
            reason,
            FileTransferTransportHandoffKind.NormalToTunaActivation,
            FileTransferTransportKind.Tuna, null, ordinaryGeneration, waitingOnly: waitingGeneration.HasValue);
    }

    private void TryScheduleRuntimeUnlockPreCommitProbeStartTimeoutForFileTransferSession(
        TransportFileTransferDataSession session,
        string trigger)
    {
        if (session.IsDisposed)
        {
            return;
        }

        lock (gate)
        {
            if (!fileTransferDataSessions.TryGetValue(session.TransferId, out var current) ||
                !ReferenceEquals(current, session))
            {
                return;
            }
        }

        long transactionGeneration;
        long offerGeneration;
        long launchGeneration;
        long tunaPathLeaseGeneration;
        lock (accelerationGate)
        {
            if (runtimeUnlockPreCommitProbeLaunchTimeoutScheduled ||
                runtimeUnlockPreCommitProbeLaunchHeldByCoordinatorDenial ||
                !string.Equals(runtimeUnlockPreCommitProbeLaunchSessionId, session.SessionId, StringComparison.Ordinal) ||
                !string.Equals(runtimeUnlockPreCommitProbeLaunchTransferId, session.TransferId, StringComparison.Ordinal) ||
                runtimeUnlockPreCommitProbeLaunchTransactionGeneration <= 0 ||
                runtimeUnlockPreCommitProbeLaunchOfferGeneration <= 0)
            {
                return;
            }

            var current = runtimeUnlockTransactionState;
            if (current.IsTerminal ||
                current.TransactionGeneration != runtimeUnlockPreCommitProbeLaunchTransactionGeneration ||
                current.OfferGeneration != runtimeUnlockPreCommitProbeLaunchOfferGeneration ||
                !string.Equals(current.SessionId, session.SessionId, StringComparison.Ordinal) ||
                !RuntimeUnlockTransactionTransferMatches(current.TransferId, session.TransferId) ||
                current.PathProbeState != RuntimeUnlockPathProbeState.None ||
                !current.HasPeerVisibleProof ||
                !current.AnswerReceived ||
                IsRuntimeUnlockResponderWaitingForPeerProbe(current))
            {
                return;
            }

            runtimeUnlockPreCommitProbeLaunchTimeoutScheduled = true;
            transactionGeneration = runtimeUnlockPreCommitProbeLaunchTransactionGeneration;
            offerGeneration = runtimeUnlockPreCommitProbeLaunchOfferGeneration;
            launchGeneration = runtimeUnlockPreCommitProbeLaunchGeneration;
            tunaPathLeaseGeneration = current.TunaPathLeaseGeneration;
        }

        LocalOperationalLog.Info(
            "NKN.Tuna",
            $"event=runtime_unlock_precommit_probe_launch_timeout_armed_for_data_session; session_id={SanitizeLogToken(session.SessionId)}; transfer_id={SanitizeLogToken(session.TransferId)}; transaction_generation={transactionGeneration}; offer_generation={offerGeneration}; tuna_path_lease_generation={tunaPathLeaseGeneration}; trigger={SanitizeLogToken(trigger)}");
        ScheduleRuntimeUnlockPreCommitProbeStartTimeout(
            session.SessionId,
            session.TransferId,
            transactionGeneration,
            offerGeneration,
            launchGeneration);
    }

    private static bool IsTunaActivationNegotiationAvailabilityReason(string? reason)
        => string.Equals(reason, "tuna_activation_negotiating", StringComparison.OrdinalIgnoreCase);

    private static bool IsNormalToTunaActivationHandoff(
        FileTransferTransportHandoffKind handoffKind,
        FileTransferTransportKind targetTransport)
        => handoffKind == FileTransferTransportHandoffKind.NormalToTunaActivation &&
           targetTransport == FileTransferTransportKind.Tuna;

    private void ObserveFileTransferRouteHintEvidence(
        string? transferId,
        string? routeToken,
        int protocolVersion,
        string source,
        string? reason = null)
    {
        if (string.IsNullOrWhiteSpace(transferId) ||
            string.IsNullOrWhiteSpace(routeToken))
        {
            return;
        }

        var normalizedRoute = SanitizeLogToken(routeToken);
        var normalizedProtocolVersion = protocolVersion;
        if (FileTransferRouteResolver.TryParseTelemetryToken(routeToken, out var route))
        {
            var selection = FileTransferRouteResolver.Resolve(route);
            normalizedRoute = selection.TelemetryToken;
            normalizedProtocolVersion = protocolVersion > 0
                ? protocolVersion
                : selection.ProtocolVersion;
        }

        LocalOperationalLog.Info(
            "NKN.Tuna",
            $"event=filetransfer_route_hint_observed_without_publication_authority; transfer_id={SanitizeLogToken(transferId)}; route={normalizedRoute}; protocol_version={normalizedProtocolVersion}; source={SanitizeLogToken(source)}; reason={SanitizeLogToken(reason ?? "observation_only")}");
    }

    private void TrackAuthorizedFileTransferRouteHintForTests(
        string? transferId,
        string? routeToken,
        int protocolVersion,
        string source,
        bool runtimeUnlockAdmissionGranted = false,
        string runtimeUnlockAdmissionReason = "unknown",
        string fallbackLegState = "unknown",
        bool fallbackLegCanSendData = false,
        long fallbackLegGeneration = 0,
        string? fallbackCheckpointRequestId = null,
        int liveRouteEpoch = 0)
        => TrackAuthorizedFileTransferRouteHintForTestsCore(
            null,
            transferId,
            routeToken,
            protocolVersion,
            source,
            runtimeUnlockAdmissionGranted,
            runtimeUnlockAdmissionReason,
            fallbackLegState,
            fallbackLegCanSendData,
            fallbackLegGeneration,
            fallbackCheckpointRequestId,
            liveRouteEpoch,
            fallbackTransportEpoch: 0,
            fallbackBridgeRecoveryGeneration: 0,
            FileTransferDirection.Outbound);

    private void TrackAuthorizedFileTransferRouteHintForTests(
        string? sessionId,
        string? transferId,
        string? routeToken,
        int protocolVersion,
        string source,
        FileTransferDirection direction)
        => TrackAuthorizedFileTransferRouteHintForTestsCore(
            sessionId,
            transferId,
            routeToken,
            protocolVersion,
            source,
            runtimeUnlockAdmissionGranted: false,
            runtimeUnlockAdmissionReason: "unknown",
            fallbackLegState: "unknown",
            fallbackLegCanSendData: false,
            fallbackLegGeneration: 0,
            fallbackCheckpointRequestId: null,
            liveRouteEpoch: 0,
            fallbackTransportEpoch: 0,
            fallbackBridgeRecoveryGeneration: 0,
            direction);

    private void TrackAuthorizedFileTransferRouteHintForTestsCore(
        string? sessionId,
        string? transferId,
        string? routeToken,
        int protocolVersion,
        string source,
        bool runtimeUnlockAdmissionGranted,
        string runtimeUnlockAdmissionReason,
        string fallbackLegState,
        bool fallbackLegCanSendData,
        long fallbackLegGeneration,
        string? fallbackCheckpointRequestId,
        int liveRouteEpoch,
        long fallbackTransportEpoch,
        int fallbackBridgeRecoveryGeneration,
        FileTransferDirection direction)
    {
        if (string.IsNullOrWhiteSpace(transferId) ||
            string.IsNullOrWhiteSpace(routeToken) ||
            !FileTransferRouteResolver.TryParseTelemetryToken(routeToken, out var route))
        {
            return;
        }

        var selection = FileTransferRouteResolver.Resolve(route);
        var normalizedProtocolVersion = protocolVersion > 0
            ? protocolVersion
            : selection.ProtocolVersion;
        var authority = CreateSyntheticRoutePublicationAuthorityForTests(
            transferId,
            selection.TelemetryToken,
            normalizedProtocolVersion,
            source,
            liveRouteEpoch,
            sessionId,
            direction);
        TrackAuthorizedFileTransferRouteHint(
            new FileTransferRouteHintNotification(
                authority.SessionId,
                transferId,
                selection.TelemetryToken,
                normalizedProtocolVersion,
                source,
                runtimeUnlockAdmissionGranted,
                runtimeUnlockAdmissionReason,
                fallbackLegState,
                fallbackLegCanSendData,
                fallbackLegGeneration,
                fallbackCheckpointRequestId,
                authority,
                fallbackTransportEpoch,
                fallbackBridgeRecoveryGeneration));
    }

    private FileTransferRoutePublicationAuthority CreateSyntheticRoutePublicationAuthorityForTests(
        string transferId,
        string routeToken,
        int protocolVersion,
        string source,
        int liveRouteEpoch = 0,
        string? sessionId = null,
        FileTransferDirection direction = FileTransferDirection.Outbound)
    {
        var targetTransport = string.Equals(routeToken, FileTransferRouteResolver.FileTunaV4Token, StringComparison.Ordinal)
            ? FileTransferTransportKind.Tuna
            : FileTransferTransportKind.RegularNkn;
        var generation = Interlocked.Increment(ref fileTransferRoutePublicationAuthorityForTestsGeneration);
        var session = string.IsNullOrWhiteSpace(sessionId)
            ? currentSessionSecurityState.SessionId?.Value ?? "test_session"
            : sessionId.Trim();
        return new FileTransferRoutePublicationAuthority(
            session,
            transferId.Trim(),
            direction,
            routeToken,
            protocolVersion,
            liveRouteEpoch,
            generation,
            0,
            generation,
            generation,
            null,
            routeToken,
            protocolVersion,
            targetTransport,
            "RoutePublication",
            SanitizeLogToken(source));
    }

    private bool TryValidateFileTransferRoutePublicationAuthority(
        FileTransferRouteHintNotification notification,
        out string normalizedTransferId,
        out FileTransferRoute route,
        out FileTransferRouteSelection selection,
        out int normalizedProtocolVersion,
        out string rejectionReason)
    {
        normalizedTransferId = string.IsNullOrWhiteSpace(notification.TransferId)
            ? string.Empty
            : notification.TransferId.Trim();
        route = FileTransferRoute.RegularNknV4Fast;
        selection = FileTransferRouteResolver.Resolve(route);
        normalizedProtocolVersion = notification.ProtocolVersion;
        rejectionReason = "unknown";

        if (string.IsNullOrWhiteSpace(normalizedTransferId) ||
            string.IsNullOrWhiteSpace(notification.RouteToken) ||
            !FileTransferRouteResolver.TryParseTelemetryToken(notification.RouteToken, out route))
        {
            rejectionReason = "route_hint_invalid";
            return false;
        }

        selection = FileTransferRouteResolver.Resolve(route);
        normalizedProtocolVersion = notification.ProtocolVersion > 0
            ? notification.ProtocolVersion
            : selection.ProtocolVersion;

        if (notification.PublicationAuthority is not { } authority)
        {
            rejectionReason = "missing_publication_authority";
            return false;
        }

        if (authority.RoutePublicationGeneration <= 0 ||
            string.IsNullOrWhiteSpace(authority.SessionId) ||
            string.IsNullOrWhiteSpace(authority.TransferId) ||
            string.IsNullOrWhiteSpace(authority.RouteToken) ||
            string.IsNullOrWhiteSpace(authority.TargetRouteToken) ||
            string.IsNullOrWhiteSpace(authority.RoutePublicationActionKind))
        {
            rejectionReason = "invalid_publication_authority";
            return false;
        }

        var routePublicationActionKind = authority.RoutePublicationActionKind.Trim();
        if (!string.Equals(routePublicationActionKind, "RoutePublication", StringComparison.Ordinal) &&
            !string.Equals(routePublicationActionKind, "RouteCommitPublication", StringComparison.Ordinal))
        {
            rejectionReason = "invalid_publication_action_kind";
            return false;
        }

        if (string.Equals(routePublicationActionKind, "RouteCommitPublication", StringComparison.Ordinal) &&
            authority.RouteCommitGeneration.GetValueOrDefault() <= 0)
        {
            rejectionReason = "route_commit_generation_missing";
            return false;
        }

        if (!string.Equals(authority.TransferId.Trim(), normalizedTransferId, StringComparison.Ordinal) ||
            !string.Equals(authority.SessionId?.Trim() ?? string.Empty, notification.SessionId?.Trim() ?? string.Empty, StringComparison.Ordinal) ||
            !string.Equals(authority.RouteToken.Trim(), selection.TelemetryToken, StringComparison.Ordinal) ||
            authority.ProtocolVersion != normalizedProtocolVersion)
        {
            rejectionReason = "publication_authority_mismatch";
            return false;
        }

        if (!FileTransferRouteResolver.TryParseTelemetryToken(authority.TargetRouteToken, out var targetRoute))
        {
            rejectionReason = string.Equals(authority.TargetRouteToken, "file_tuna_v6", StringComparison.Ordinal)
                ? "file_tuna_v6_rejected"
                : "invalid_publication_target";
            return false;
        }

        var targetSelection = FileTransferRouteResolver.Resolve(targetRoute);
        if (!IsLegalAuthorizedRoutePublicationTarget(
                targetRoute,
                authority.TargetProtocolVersion,
                authority.TargetTransport) ||
            !string.Equals(targetSelection.TelemetryToken, selection.TelemetryToken, StringComparison.Ordinal) ||
            authority.TargetProtocolVersion != normalizedProtocolVersion)
        {
            rejectionReason = "invalid_publication_target";
            return false;
        }

        rejectionReason = "accepted";
        return true;
    }

    private static bool IsLegalAuthorizedRoutePublicationTarget(
        FileTransferRoute route,
        int protocolVersion,
        FileTransferTransportKind targetTransport)
        => route switch
        {
            FileTransferRoute.RegularNknV4Fast =>
                protocolVersion == FileTransferProtocol.ProtocolVersionV4 &&
                targetTransport == FileTransferTransportKind.RegularNkn,
            FileTransferRoute.FileTunaV4 =>
                protocolVersion == FileTransferProtocol.ProtocolVersionV4 &&
                targetTransport == FileTransferTransportKind.Tuna,
            FileTransferRoute.PostTunaFallbackV6 =>
                protocolVersion == FileTransferProtocol.ProtocolVersionV6 &&
                targetTransport == FileTransferTransportKind.RegularNkn,
            _ => false,
        };

    private static bool IsStaleRoutePublicationAuthority(
        FileTransferRouteHint current,
        FileTransferRoutePublicationAuthority authority,
        string routeToken,
        int protocolVersion)
    {
        if (authority.RoutePublicationGeneration < current.RoutePublicationGeneration ||
            authority.RuntimeGeneration < current.RuntimeGeneration ||
            authority.TerminalGeneration < current.TerminalGeneration ||
            authority.LegGeneration < current.PublicationLegGeneration ||
            authority.LiveRouteEpoch < current.LiveRouteEpoch)
        {
            return true;
        }

        return authority.RoutePublicationGeneration == current.RoutePublicationGeneration &&
               (!string.Equals(current.Token, routeToken, StringComparison.Ordinal) ||
                current.ProtocolVersion != protocolVersion ||
                current.Direction != authority.Direction ||
                current.LiveRouteEpoch != authority.LiveRouteEpoch ||
                !string.Equals(current.TargetRouteToken, authority.TargetRouteToken, StringComparison.Ordinal) ||
                current.TargetProtocolVersion != authority.TargetProtocolVersion ||
                current.TargetTransport != authority.TargetTransport);
    }

    private static string GetRouteHintPublicationAuthorityRejectedEventName(string rejectionReason)
        => rejectionReason switch
        {
            "missing_publication_authority" => "filetransfer_route_hint_ignored_missing_publication_authority",
            "stale_publication_authority" => "filetransfer_route_hint_ignored_stale_publication_authority",
            _ => "filetransfer_route_hint_ignored_invalid_publication_authority",
        };

    private static void LogFileTransferRouteHintPublicationAuthorityRejected(
        FileTransferRouteHintNotification notification,
        string rejectionReason)
    {
        var authority = notification.PublicationAuthority;
        LocalOperationalLog.Warn(
            "NKN.Tuna",
            $"event={GetRouteHintPublicationAuthorityRejectedEventName(rejectionReason)}; session_id={SanitizeLogToken(notification.SessionId)}; transfer_id={SanitizeLogToken(notification.TransferId)}; direction={FormatFileTransferDirection(authority?.Direction)}; route={SanitizeLogToken(notification.RouteToken)}; protocol_version={notification.ProtocolVersion}; live_route_epoch={authority?.LiveRouteEpoch ?? 0}; source={SanitizeLogToken(notification.Source)}; rejection_reason={SanitizeLogToken(rejectionReason)}; route_publication_generation={authority?.RoutePublicationGeneration ?? 0}; runtime_generation={authority?.RuntimeGeneration ?? 0}; terminal_generation={authority?.TerminalGeneration ?? 0}; leg_generation={authority?.LegGeneration ?? 0}; route_commit_generation={authority?.RouteCommitGeneration ?? 0}; target_route={SanitizeLogToken(authority?.TargetRouteToken ?? "(none)")}; target_protocol_version={authority?.TargetProtocolVersion ?? 0}; target_transport={FormatFileTransferTransportKindForLog(authority?.TargetTransport ?? FileTransferTransportKind.Unknown)}; coordinator_decision_reason={SanitizeLogToken(authority?.CoordinatorDecisionReason ?? "(none)")}");
    }

    private static FileTransferRouteHintKey CreateFileTransferRouteHintKey(
        string sessionId,
        string transferId,
        FileTransferDirection direction)
        => new(sessionId.Trim(), transferId.Trim(), direction);

    private bool TryGetFileTransferRouteHintUnsafe(
        string? sessionId,
        string? transferId,
        FileTransferDirection direction,
        out FileTransferRouteHint routeHint)
    {
        routeHint = default;
        if (string.IsNullOrWhiteSpace(sessionId) ||
            string.IsNullOrWhiteSpace(transferId))
        {
            return false;
        }

        var routeHintKey = CreateFileTransferRouteHintKey(sessionId, transferId, direction);
        return fileTransferRouteHints.TryGetValue(routeHintKey, out routeHint);
    }

    private bool TryGetFileTransferRouteHintUnsafe(
        string? sessionId,
        string? transferId,
        out FileTransferRouteHint routeHint)
    {
        routeHint = default;
        if (string.IsNullOrWhiteSpace(transferId))
        {
            return false;
        }

        var normalizedSessionId = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId.Trim();
        var normalizedTransferId = transferId.Trim();
        var found = false;
        foreach (var pair in fileTransferRouteHints)
        {
            if (!string.Equals(pair.Key.TransferId, normalizedTransferId, StringComparison.Ordinal) ||
                (normalizedSessionId is not null &&
                 !string.Equals(pair.Key.SessionId, normalizedSessionId, StringComparison.Ordinal)))
            {
                continue;
            }

            var candidate = pair.Value;
            if (!found ||
                candidate.RecordedUtc > routeHint.RecordedUtc ||
                (candidate.RecordedUtc == routeHint.RecordedUtc &&
                 candidate.RoutePublicationGeneration > routeHint.RoutePublicationGeneration))
            {
                routeHint = candidate;
                found = true;
            }
        }

        return found;
    }

    private void RemoveFileTransferRouteHintsForTransferUnsafe(string? transferId, string? sessionId = null)
    {
        if (string.IsNullOrWhiteSpace(transferId))
        {
            return;
        }

        var normalizedTransferId = transferId.Trim();
        var normalizedSessionId = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId.Trim();
        var staleKeys = fileTransferRouteHints.Keys
            .Where(key =>
                string.Equals(key.TransferId, normalizedTransferId, StringComparison.Ordinal) &&
                (normalizedSessionId is null ||
                 string.Equals(key.SessionId, normalizedSessionId, StringComparison.Ordinal)))
            .ToArray();

        foreach (var key in staleKeys)
        {
            lock (accelerationGate)
                if (fallbackListenerPreparation?.Permit.Publication is { } preparation &&
                    preparation.SessionId == key.SessionId && preparation.TransferId == key.TransferId)
                    RetireFallbackListenerPreparationUnsafe();
            fileTransferRouteHints.Remove(key);
            fileTransferRoutePublicationAuthorities.Remove(key);
            fileTransferPublicationCaptures.Remove(key);
        }
    }

    private void TrackAuthorizedFileTransferRouteHint(FileTransferRouteHintNotification notification)
    {
        if (!TryValidateFileTransferRoutePublicationAuthority(
                notification,
                out var normalizedTransferId,
                out var route,
                out var selection,
                out var normalizedProtocolVersion,
                out var rejectionReason))
        {
            LogFileTransferRouteHintPublicationAuthorityRejected(notification, rejectionReason);
            return;
        }

        var authority = notification.PublicationAuthority!;
        var normalizedSessionId = authority.SessionId.Trim();
        var routeHintKey = CreateFileTransferRouteHintKey(
            normalizedSessionId,
            normalizedTransferId,
            authority.Direction);
        var normalizedSource = string.IsNullOrWhiteSpace(notification.Source)
            ? "service_route_hint"
            : SanitizeLogToken(notification.Source);
        var sanitizedAdmissionReason = SanitizeLogToken(notification.RuntimeUnlockAdmissionReason);
        var sanitizedFallbackLegState = SanitizeLogToken(notification.FallbackLegState);
        var sanitizedCheckpointRequestId = string.IsNullOrWhiteSpace(notification.FallbackCheckpointRequestId)
            ? null
            : SanitizeLogToken(notification.FallbackCheckpointRequestId);
        var stalePublicationRejected = false;
        lock (gate)
        {
            if (fileTransferRouteHints.TryGetValue(routeHintKey, out var current) &&
                IsStaleRoutePublicationAuthority(current, authority, selection.TelemetryToken, normalizedProtocolVersion))
            {
                stalePublicationRejected = true;
            }
            else
            {
                fileTransferRouteHints[routeHintKey] = new FileTransferRouteHint(
                    route,
                    selection.TelemetryToken,
                    normalizedProtocolVersion,
                    normalizedSessionId,
                    authority.Direction,
                    authority.LiveRouteEpoch,
                    normalizedSource,
                    notification.RuntimeUnlockAdmissionGranted,
                    sanitizedAdmissionReason,
                    sanitizedFallbackLegState,
                    notification.FallbackLegCanSendData,
                    notification.FallbackLegGeneration,
                    sanitizedCheckpointRequestId,
                    notification.FallbackCheckpointGeneration,
                    notification.FallbackTransportEpoch,
                    notification.FallbackBridgeRecoveryGeneration,
                    authority.RoutePublicationGeneration,
                    authority.RuntimeGeneration,
                    authority.TerminalGeneration,
                    authority.LegGeneration,
                    authority.RouteCommitGeneration,
                    SanitizeLogToken(authority.TargetRouteToken),
                    authority.TargetProtocolVersion,
                    authority.TargetTransport,
                    SanitizeLogToken(authority.RoutePublicationActionKind),
                    SanitizeLogToken(authority.CoordinatorDecisionReason),
                    DateTimeOffset.UtcNow);
                fileTransferRoutePublicationAuthorities[routeHintKey] = authority;
                lock (accelerationGate)
                    if (fallbackListenerPreparation is { } preparation &&
                        !FileTransferCoordinator.MatchesRoutePublicationAuthority(authority, preparation.Permit.Publication))
                        RetireFallbackListenerPreparationUnsafe();
                if (notification.PublicationEvidence is { } publicationEvidence)
                {
                    fileTransferPublicationCaptures[routeHintKey] = new(
                        authority, fileTransferRouteHints[routeHintKey], publicationEvidence);
                }
                else
                {
                    fileTransferPublicationCaptures.Remove(routeHintKey);
                }
                fileTransferRuntimeUnlockAuthorityRequirements[normalizedSessionId] =
                    new FileTransferRuntimeUnlockAuthorityRequirement(
                        authority.TransferId,
                        authority.Direction,
                        authority.RoutePublicationGeneration);
            }
        }

        if (stalePublicationRejected)
        {
            LogFileTransferRouteHintPublicationAuthorityRejected(notification, "stale_publication_authority");
            return;
        }

        LocalOperationalLog.Info(
            "NKN.Tuna",
            $"event=filetransfer_route_hint_authorized_publication_accepted; session_id={SanitizeLogToken(notification.SessionId)}; transfer_id={SanitizeLogToken(normalizedTransferId)}; direction={FormatFileTransferDirection(authority.Direction)}; route={selection.TelemetryToken}; protocol_version={normalizedProtocolVersion}; live_route_epoch={authority.LiveRouteEpoch}; source={normalizedSource}; fallback_leg_generation={notification.FallbackLegGeneration}; fallback_transport_epoch={notification.FallbackTransportEpoch}; fallback_bridge_recovery_generation={notification.FallbackBridgeRecoveryGeneration}; route_publication_generation={authority.RoutePublicationGeneration}; runtime_generation={authority.RuntimeGeneration}; terminal_generation={authority.TerminalGeneration}; leg_generation={authority.LegGeneration}; route_commit_generation={authority.RouteCommitGeneration ?? 0}; target_route={SanitizeLogToken(authority.TargetRouteToken)}; target_protocol_version={authority.TargetProtocolVersion}; target_transport={FormatFileTransferTransportKindForLog(authority.TargetTransport)}; route_publication_action_kind={SanitizeLogToken(authority.RoutePublicationActionKind)}; coordinator_decision_reason={SanitizeLogToken(authority.CoordinatorDecisionReason)}{notification.PublicationEvidence?.FormatLogSuffix()}");

        if (client is RealNknClientAdapter realClient)
        {
            if (route == FileTransferRoute.PostTunaFallbackV6)
            {
                realClient.MarkActiveFileTransferPostTunaFallbackRuntime(normalizedTransferId, normalizedSource);
            }
            else
            {
                realClient.ClearActiveFileTransferPostTunaFallbackRuntime(normalizedTransferId, normalizedSource);
            }
        }

        if (route == FileTransferRoute.PostTunaFallbackV6 &&
            normalizedProtocolVersion == FileTransferProtocol.ProtocolVersionV6)
        {
            NotifyTransportAccelerationStateChanged("post_tuna_fallback_route_active");
        }

        ContinueSessionPreparationAfterAdmission(authority);
    }

    private bool TryGetFileTransferDataPathRouteAuthority(
        string? sessionId,
        string? transferId,
        out FileTransferRouteHint routeHint)
    {
        routeHint = default;
        if (string.IsNullOrWhiteSpace(transferId))
        {
            return false;
        }

        lock (gate)
        {
            return TryGetFileTransferRouteHintUnsafe(sessionId, transferId.Trim(), out routeHint);
        }
    }

    private bool TryGetFileTransferDataPathRouteAuthority(
        string? sessionId,
        string? transferId,
        FileTransferDirection direction,
        out FileTransferRouteHint routeHint)
    {
        routeHint = default;
        if (string.IsNullOrWhiteSpace(sessionId) ||
            string.IsNullOrWhiteSpace(transferId))
        {
            return false;
        }

        lock (gate)
        {
            return TryGetFileTransferRouteHintUnsafe(sessionId.Trim(), transferId.Trim(), direction, out routeHint);
        }
    }

    private static bool IsFileTransferV4DataPathFrame(string? frameType, string? batchProfile)
    {
        if (string.Equals(frameType, FileTransferProtocol.ChunkBatchFrameTypeV4, StringComparison.Ordinal))
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(batchProfile) &&
               batchProfile.StartsWith("v4_", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsFileTransferV4PayloadDataPathFrame(
        string? frameType,
        string? batchProfile,
        int rawPayloadBytes,
        int batchChunkCount)
        => rawPayloadBytes > 0 &&
           batchChunkCount > 0 &&
           IsFileTransferV4DataPathFrame(frameType, batchProfile);

    private static string ResolveFileTransferDataPathBatchProfile(FileTransferDataFrame? frame)
        => frame is FileTransferChunkBatchFrameV4 batch && !string.IsNullOrWhiteSpace(batch.BatchProfile)
            ? batch.BatchProfile
            : "(none)";

    private readonly record struct FileTransferDataPathEnvelopeEvidence(
        string EnvelopeFingerprint,
        string SessionId,
        string TransferId,
        NknTunaDeliveryTrace.Frame? DeliveryTrace)
    {
        public FileTransferSecurityEvidence? SecurityEvidence { get; init; }
        public FileTransferPublicationUseEvidence? PublicationUse { get; init; }
    }

    private static FileTransferDataPathEnvelopeEvidence CreateFileTransferDataPathEnvelopeEvidence(
        string? messageId,
        string? sessionId,
        string? transferId)
        => new(
            string.IsNullOrWhiteSpace(messageId) || messageId == "(none)"
                ? "(none)"
                : "ftenv1-" + Convert.ToHexString(SHA256.HashData(
                    Encoding.UTF8.GetBytes("nLink/filetransfer/data-path-envelope/v1\0" + messageId)))
                    .ToLowerInvariant(),
            FileTransferDataPathScopeEvidenceToken(sessionId),
            FileTransferDataPathScopeEvidenceToken(transferId),
            NknTunaDeliveryTrace.ReceiveFrame);

    private static string FileTransferDataPathScopeEvidenceToken(string? value)
        => string.IsNullOrWhiteSpace(value) || value == "(none)"
            ? "(none)"
            : "fte1-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))
                .ToLowerInvariant()[..24];

    private static string FormatFileTransferDataPathEnvelopeEvidenceSuffix(
        FileTransferDataPathEnvelopeEvidence evidence)
        => $"; data_path_envelope_fingerprint={evidence.EnvelopeFingerprint}; data_path_session_id={evidence.SessionId}; data_path_transfer_id={evidence.TransferId}" +
           FormatFileTransferSecurityEvidenceSuffix(evidence.SecurityEvidence) +
           FormatFileTransferPublicationUseEvidenceSuffix(evidence);

    private static string FormatFileTransferDataPathFrameIdentitySuffix(FileTransferDataFrame? frame)
    {
        if (frame is null)
        {
            return string.Empty;
        }

        var metadataSuffix = frame is IFileTransferTransportMetadataFrame metadata
            ? $"; transport_epoch={metadata.TransportEpoch}; frame_batch_id={SanitizeLogToken(metadata.BatchId ?? "(none)")}; frame_repair_request_id={SanitizeLogToken(metadata.RepairRequestId ?? "(none)")}; frame_priority={SanitizeLogToken(metadata.Priority ?? "(none)")}; frame_recovery_mode={SanitizeLogToken(metadata.RecoveryMode ?? "(none)")}"
            : string.Empty;

        if (frame is not FileTransferChunkBatchFrameV4 batch)
        {
            return metadataSuffix;
        }

        var chunkCount = batch.DataSegments.Count > 0
            ? batch.DataSegments.Count
            : Math.Max(0, batch.ChunkCount);
        var endExclusive = batch.StartChunkIndex + chunkCount;
        var chunkIndex = chunkCount > 0
            ? $"{batch.StartChunkIndex}-{endExclusive - 1}"
            : "(none)";
        return $"; chunk_index={SanitizeLogToken(chunkIndex)}; start_chunk_index={batch.StartChunkIndex}; last_end_chunk_exclusive={endExclusive}; frame_chunk_count={chunkCount}{metadataSuffix}";
    }

    private static string FormatFileTransferDataPathAuthoritySuffix(
        bool hasAuthority,
        FileTransferRouteHint routeHint)
    {
        if (!hasAuthority)
        {
            return "; direction=(none); route=(none); protocol_version=0; live_route_epoch=0; runtime_generation=0; terminal_generation=0; leg_generation=0; route_publication_generation=0; route_commit_generation=0; target_route=(none); target_protocol_version=0; target_transport=unknown; intended_target_transport=unknown; route_publication_action_kind=(none); coordinator_decision_reason=(none)";
        }

        return $"; direction={FormatFileTransferDirection(routeHint.Direction)}; route={SanitizeLogToken(routeHint.Token)}; protocol_version={routeHint.ProtocolVersion}; live_route_epoch={routeHint.LiveRouteEpoch}; runtime_generation={routeHint.RuntimeGeneration}; terminal_generation={routeHint.TerminalGeneration}; leg_generation={routeHint.PublicationLegGeneration}; route_publication_generation={routeHint.RoutePublicationGeneration}; route_commit_generation={routeHint.RouteCommitGeneration ?? 0}; target_route={SanitizeLogToken(routeHint.TargetRouteToken)}; target_protocol_version={routeHint.TargetProtocolVersion}; target_transport={FormatFileTransferTransportKindForLog(routeHint.TargetTransport)}; intended_target_transport={FormatFileTransferTransportKindForLog(routeHint.TargetTransport)}; route_publication_action_kind={SanitizeLogToken(routeHint.RoutePublicationActionKind)}; coordinator_decision_reason={SanitizeLogToken(routeHint.CoordinatorDecisionReason)}";
    }

    private static string FormatFileTransferDataPathAuthoritySuffix(FileTransferDataPathSendAuthority authority)
        => $"; direction={FormatFileTransferDirection(authority.Direction)}; route={SanitizeLogToken(authority.RouteToken)}; protocol_version={authority.ProtocolVersion}; live_route_epoch={authority.LiveRouteEpoch}; runtime_generation={authority.RuntimeGeneration}; terminal_generation={authority.TerminalGeneration}; leg_generation={authority.LegGeneration}; route_publication_generation={authority.RoutePublicationGeneration}; route_commit_generation={authority.RouteCommitGeneration ?? 0}; target_route={SanitizeLogToken(authority.TargetRouteToken)}; target_protocol_version={authority.TargetProtocolVersion}; target_transport={FormatFileTransferTransportKindForLog(authority.TargetTransport)}; intended_target_transport={FormatFileTransferTransportKindForLog(authority.TargetTransport)}; route_publication_action_kind={SanitizeLogToken(authority.RoutePublicationActionKind)}; coordinator_decision_reason={SanitizeLogToken(authority.CoordinatorDecisionReason)}";

    private static bool IsFileTunaV4TargetTuna(FileTransferDataPathSendAuthority authority)
        => string.Equals(authority.RouteToken, FileTransferRouteResolver.FileTunaV4Token, StringComparison.Ordinal) &&
           authority.ProtocolVersion == FileTransferProtocol.ProtocolVersionV4 &&
           string.Equals(authority.TargetRouteToken, FileTransferRouteResolver.FileTunaV4Token, StringComparison.Ordinal) &&
           authority.TargetProtocolVersion == FileTransferProtocol.ProtocolVersionV4 &&
           authority.TargetTransport == FileTransferTransportKind.Tuna;

    private void LogFileTransferDataPathSendResult(
        string transferId,
        string? frameType,
        string lane,
        FileTransferTransportKind actualTransport,
        bool sentViaAcceleration,
        bool forceRegularNknBulk,
        int plaintextPayloadBytes,
        int transportPayloadBytes,
        int rawPayloadBytes,
        int batchChunkCount,
        string? batchProfile,
        FileTransferDataPathSendAuthority? dataPathSendAuthority,
        FileTransferDataFrame? dataFrame,
        FileTransferDataPathEnvelopeEvidence envelopeEvidence,
        FileTransferContentEvidence? contentEvidence = null)
    {
        var explicitAuthority = dataPathSendAuthority;
        var hasExplicitAuthority = explicitAuthority is not null;
        FileTransferRouteHint routeHint = default;
        var hasAuthority = hasExplicitAuthority || TryGetFileTransferDataPathRouteAuthority(null, transferId, out routeHint);
        var normalizedFrameType = string.IsNullOrWhiteSpace(frameType)
            ? "(none)"
            : frameType.Trim();
        var normalizedBatchProfile = string.IsNullOrWhiteSpace(batchProfile)
            ? "(none)"
            : batchProfile.Trim();
        var payloadBytes = rawPayloadBytes > 0 ? rawPayloadBytes : plaintextPayloadBytes;
        var actualTransportText = FormatFileTransferTransportKindForLog(actualTransport);
        var authoritySuffix = hasExplicitAuthority
            ? FormatFileTransferDataPathAuthoritySuffix(explicitAuthority!)
            : FormatFileTransferDataPathAuthoritySuffix(hasAuthority, routeHint);
        var frameIdentitySuffix = FormatFileTransferDataPathFrameIdentitySuffix(dataFrame);
        var envelopeEvidenceSuffix = FormatFileTransferDataPathEnvelopeEvidenceSuffix(envelopeEvidence);
        var contentEvidenceSuffix = FormatFileTransferContentEvidenceSuffix(contentEvidence,
            transferId, normalizedFrameType, rawPayloadBytes, batchChunkCount, dataFrame, envelopeEvidence);
        var sessionIdForLog = hasExplicitAuthority
            ? explicitAuthority!.SessionId
            : hasAuthority
                ? routeHint.SessionId
                : currentSessionSecurityState.SessionId?.Value ?? "(none)";
        LocalOperationalLog.Info(
            "SessionSecurity",
            $"event=filetransfer_data_path_send_result; transfer_id={SanitizeLogToken(transferId)}; session_id={SanitizeLogToken(sessionIdForLog)}; frame_type={SanitizeLogToken(normalizedFrameType)}; lane={SanitizeLogToken(lane)}; actual_transport={actualTransportText}; delivery_transport={actualTransportText}; sent_via_acceleration={(sentViaAcceleration ? 1 : 0)}; force_regular_nkn_bulk={(forceRegularNknBulk ? 1 : 0)}; payload_bytes={payloadBytes}; raw_payload_bytes={rawPayloadBytes}; plaintext_payload_bytes={plaintextPayloadBytes}; transport_payload_bytes={transportPayloadBytes}; batch_chunk_count={batchChunkCount}; batch_profile={SanitizeLogToken(normalizedBatchProfile)}; delivery_result=sent{frameIdentitySuffix}{authoritySuffix}{envelopeEvidenceSuffix}{contentEvidenceSuffix}");

        var hasFileTunaV4Authority = hasExplicitAuthority
            ? IsFileTunaV4TargetTuna(explicitAuthority!)
            : hasAuthority &&
              routeHint.Route == FileTransferRoute.FileTunaV4 &&
              routeHint.ProtocolVersion == FileTransferProtocol.ProtocolVersionV4 &&
              routeHint.TargetTransport == FileTransferTransportKind.Tuna;
        if (hasFileTunaV4Authority &&
            IsFileTransferV4PayloadDataPathFrame(
                normalizedFrameType,
                normalizedBatchProfile,
                rawPayloadBytes,
                batchChunkCount))
        {
            if (actualTransport == FileTransferTransportKind.Tuna)
            {
                LocalOperationalLog.Info(
                    "SessionSecurity",
                    $"event=filetransfer_tuna_data_path_peer_visible; transfer_id={SanitizeLogToken(transferId)}; session_id={SanitizeLogToken(sessionIdForLog)}; frame_type={SanitizeLogToken(normalizedFrameType)}; lane={SanitizeLogToken(lane)}; actual_transport=tuna; delivery_transport=tuna; payload_bytes={payloadBytes}; raw_payload_bytes={rawPayloadBytes}; transport_payload_bytes={transportPayloadBytes}; batch_chunk_count={batchChunkCount}; batch_profile={SanitizeLogToken(normalizedBatchProfile)}; delivery_result=sent; proof_direction=send{frameIdentitySuffix}{authoritySuffix}{envelopeEvidenceSuffix}");
                return;
            }
            else
            {
                LocalOperationalLog.Error(
                    "SessionSecurity",
                    $"event=filetransfer_tuna_data_path_mismatch; transfer_id={SanitizeLogToken(transferId)}; session_id={SanitizeLogToken(sessionIdForLog)}; frame_type={SanitizeLogToken(normalizedFrameType)}; lane={SanitizeLogToken(lane)}; actual_transport={actualTransportText}; delivery_transport={actualTransportText}; payload_bytes={payloadBytes}; raw_payload_bytes={rawPayloadBytes}; transport_payload_bytes={transportPayloadBytes}; batch_chunk_count={batchChunkCount}; batch_profile={SanitizeLogToken(normalizedBatchProfile)}; proof_direction=send; mismatch_reason=file_tuna_v4_resolved_to_regular_nkn{frameIdentitySuffix}{authoritySuffix}{envelopeEvidenceSuffix}");
            }
        }
    }

    private void LogFileTransferDataPathReceiveResult(
        FileTransferDataFrame frame,
        NknBridgeChannel channel,
        FileTransferTransportKind actualTransport,
        FileTransferDataPathEnvelopeEvidence envelopeEvidence,
        string receiveDisposition,
        bool hasAuthority,
        FileTransferRouteHint routeHint,
        string? ignoredMessage = null)
    {
        var frameType = string.IsNullOrWhiteSpace(frame.Type)
            ? "(none)"
            : frame.Type.Trim();
        var batchProfile = ResolveFileTransferDataPathBatchProfile(frame);
        var actualTransportText = FormatFileTransferTransportKindForLog(actualTransport);
        var lane = MapBridgeChannel(channel);
        var authoritySuffix = FormatFileTransferDataPathAuthoritySuffix(hasAuthority, routeHint);
        var runtimeUnlockPreCommitSuffix = FormatRuntimeUnlockPreCommitProbeTupleSuffix(frame);
        var frameIdentitySuffix = FormatFileTransferDataPathFrameIdentitySuffix(frame);
        var envelopeEvidenceSuffix = FormatFileTransferDataPathEnvelopeEvidenceSuffix(envelopeEvidence);
        var dispositionSuffix = $"; receive_disposition={receiveDisposition}" +
            (receiveDisposition == "rejected_before_dispatch" ? "; authority_effect=none" : string.Empty);
        envelopeEvidence.DeliveryTrace?.Record("app_receive_disposition",
            frameIdentitySuffix + authoritySuffix + envelopeEvidenceSuffix + dispositionSuffix);
        var rawPayloadBytes = GetFrameRawPayloadBytes(frame);
        var batchChunkCount = GetFrameBatchChunkCount(frame);
        var receiveMessage =
            $"event=filetransfer_data_path_receive_result; transfer_id={SanitizeLogToken(frame.TransferId)}; session_id={SanitizeLogToken(frame.SessionId)}; frame_type={SanitizeLogToken(frameType)}; lane={SanitizeLogToken(lane)}; actual_transport={actualTransportText}; delivery_transport={actualTransportText}; payload_bytes={rawPayloadBytes}; raw_payload_bytes={rawPayloadBytes}; transport_payload_bytes=0; batch_chunk_count={batchChunkCount}; batch_profile={SanitizeLogToken(batchProfile)}; delivery_result=received{frameIdentitySuffix}{runtimeUnlockPreCommitSuffix}{authoritySuffix}{envelopeEvidenceSuffix}{dispositionSuffix}";

        var hasTunaPayloadAuthority = hasAuthority &&
            routeHint.Route == FileTransferRoute.FileTunaV4 &&
            routeHint.ProtocolVersion == FileTransferProtocol.ProtocolVersionV4 &&
            routeHint.TargetTransport == FileTransferTransportKind.Tuna &&
            IsFileTransferV4PayloadDataPathFrame(
                frameType,
                batchProfile,
                rawPayloadBytes,
                batchChunkCount);
        if (hasTunaPayloadAuthority && actualTransport != FileTransferTransportKind.Tuna)
        {
            var mismatchMessage =
                $"event=filetransfer_tuna_data_path_mismatch; transfer_id={SanitizeLogToken(frame.TransferId)}; session_id={SanitizeLogToken(frame.SessionId)}; frame_type={SanitizeLogToken(frameType)}; lane={SanitizeLogToken(lane)}; actual_transport={actualTransportText}; delivery_transport={actualTransportText}; payload_bytes={rawPayloadBytes}; raw_payload_bytes={rawPayloadBytes}; transport_payload_bytes=0; batch_chunk_count={batchChunkCount}; batch_profile={SanitizeLogToken(batchProfile)}; proof_direction=receive; mismatch_reason=file_tuna_v4_resolved_to_regular_nkn{frameIdentitySuffix}{authoritySuffix}{envelopeEvidenceSuffix}{dispositionSuffix}";
            if (ignoredMessage is not null)
            {
                LocalOperationalLog.InfoErrorWarn("SessionSecurity", receiveMessage, mismatchMessage, ignoredMessage);
            }
            else
            {
                LocalOperationalLog.Info("SessionSecurity", receiveMessage);
                LocalOperationalLog.Error("SessionSecurity", mismatchMessage);
            }
            return;
        }

        LocalOperationalLog.Info("SessionSecurity", receiveMessage);
        if (ignoredMessage is not null)
        {
            LocalOperationalLog.Info("SessionSecurity", ignoredMessage);
            return;
        }
        if (hasTunaPayloadAuthority)
        {
            LocalOperationalLog.Info(
                "SessionSecurity",
                $"event=filetransfer_tuna_data_path_peer_visible; transfer_id={SanitizeLogToken(frame.TransferId)}; session_id={SanitizeLogToken(frame.SessionId)}; frame_type={SanitizeLogToken(frameType)}; lane={SanitizeLogToken(lane)}; actual_transport=tuna; delivery_transport=tuna; payload_bytes={rawPayloadBytes}; raw_payload_bytes={rawPayloadBytes}; transport_payload_bytes=0; batch_chunk_count={batchChunkCount}; batch_profile={SanitizeLogToken(batchProfile)}; proof_direction=receive{frameIdentitySuffix}{authoritySuffix}{envelopeEvidenceSuffix}{dispositionSuffix}");
        }
    }

    private bool ShouldRejectFileTransferPayloadReceive(
        FileTransferDataFrame frame,
        NknBridgeChannel channel,
        FileTransferTransportKind actualTransport,
        FileTransferDataPathEnvelopeEvidence envelopeEvidence)
    {
        if (actualTransport == FileTransferTransportKind.Tuna ||
            !TryGetFileTransferDataPathRouteAuthorityWithEvidence(frame.SessionId, frame.TransferId, FileTransferDirection.Inbound,
                out var routeHint, out var publication))
        {
            return false;
        }

        return ShouldRejectFileTransferPayloadReceiveWithAuthority(
            frame, channel, actualTransport, envelopeEvidence, routeHint, publication);
    }

    private bool ShouldRejectFileTransferPayloadReceiveWithAuthority(
        FileTransferDataFrame frame,
        NknBridgeChannel channel,
        FileTransferTransportKind actualTransport,
        FileTransferDataPathEnvelopeEvidence envelopeEvidence,
        FileTransferRouteHint routeHint,
        FileTransferRoutePublicationEvidence? publication)
    {
        var requiresTuna = routeHint.Route == FileTransferRoute.FileTunaV4 &&
                           routeHint.ProtocolVersion == FileTransferProtocol.ProtocolVersionV4 &&
                           routeHint.TargetTransport == FileTransferTransportKind.Tuna;
        // A published fallback owns V6 payloads. Delayed Regular-V4 envelopes
        // from the retired leg must not consume its queue or count as fallback proof.
        var retiredV4Payload = routeHint.Route == FileTransferRoute.PostTunaFallbackV6 &&
                               routeHint.ProtocolVersion == FileTransferProtocol.ProtocolVersionV6 &&
                               routeHint.TargetTransport == FileTransferTransportKind.RegularNkn &&
                               actualTransport == FileTransferTransportKind.RegularNkn &&
                               frame is FileTransferChunkBatchFrameV4 and not FileTransferChunkBatchFrameV6;
        if (actualTransport == FileTransferTransportKind.Tuna || (!requiresTuna && !retiredV4Payload))
        {
            return false;
        }

        var frameType = string.IsNullOrWhiteSpace(frame.Type)
            ? "(none)"
            : frame.Type.Trim();
        var batchProfile = ResolveFileTransferDataPathBatchProfile(frame);
        var rawPayloadBytes = GetFrameRawPayloadBytes(frame);
        var batchChunkCount = GetFrameBatchChunkCount(frame);
        if (!IsFileTransferV4PayloadDataPathFrame(
                frameType,
                batchProfile,
                rawPayloadBytes,
                batchChunkCount))
        {
            return false;
        }

        envelopeEvidence = envelopeEvidence with
        {
            PublicationUse = publication is null ? null : new(publication, FileTransferPublicationUseKind.ReceiveGuard),
        };
        var envelopeEvidenceSuffix = FormatFileTransferDataPathEnvelopeEvidenceSuffix(envelopeEvidence);
        var authoritySuffix = FormatFileTransferDataPathAuthoritySuffix(hasAuthority: true, routeHint);
        var rejectionReason = retiredV4Payload
            ? "fallback_v6_requires_v6"
            : "file_tuna_v4_payload_requires_tuna";
        var ignoredMessage =
            $"event=filetransfer_data_frame_ignored; transport=nkn; transfer_id={SanitizeLogToken(frame.TransferId)}; session_id={SanitizeLogToken(frame.SessionId)}; frame_type={SanitizeLogToken(frameType)}; chunk_index={GetFileTransferDataFrameChunkIndex(frame)}; lane={MapBridgeChannel(channel)}; reason={rejectionReason}; actual_transport={FormatFileTransferTransportKindForLog(actualTransport)}{authoritySuffix}{envelopeEvidenceSuffix}; receive_disposition=rejected_before_dispatch; authority_effect=none";
        LogFileTransferDataPathReceiveResult(
            frame, channel, actualTransport, envelopeEvidence,
            "rejected_before_dispatch", hasAuthority: true, routeHint, ignoredMessage);
        NknRuntimeDiagnostics.SetLastEnvelopeDropReason(rejectionReason);
        return true;
    }

    private static string FormatRuntimeUnlockPreCommitProbeTupleSuffix(FileTransferDataFrame frame)
        => frame is FileTransferRuntimeUnlockPreCommitProbeFrameBase probe
            ? $"; transaction_generation={probe.TransactionGeneration}; offer_generation={probe.OfferGeneration}; tuna_path_lease_generation={probe.TunaPathLeaseGeneration}; probe_id={SanitizeLogToken(probe.ProbeId ?? "(none)")}"
            : string.Empty;

    private void LogRuntimeUnlockPreCommitProbeReceiveDispatch(
        FileTransferDataFrame frame,
        NknBridgeChannel channel,
        FileTransferTransportKind actualTransport,
        string dispatchState,
        string decisionReason,
        bool priority,
        int queuedFramesAfter,
        long queuedBytesAfter)
    {
        if (frame is not FileTransferRuntimeUnlockPreCommitProbeFrameBase probe)
        {
            return;
        }

        var normalizedState = string.IsNullOrWhiteSpace(dispatchState)
            ? "rejected"
            : dispatchState.Trim();
        var eventName = frame is FileTransferRuntimeUnlockPreCommitProbeAckFrame
            ? normalizedState switch
            {
                "attempted" => "runtime_unlock_precommit_probe_ack_receive_dispatch_attempted",
                "dispatched" => "runtime_unlock_precommit_probe_ack_receive_dispatched",
                "queued" => "runtime_unlock_precommit_probe_ack_receive_queued",
                _ => "runtime_unlock_precommit_probe_ack_receive_dispatch_rejected",
            }
            : normalizedState switch
            {
                "attempted" => "runtime_unlock_precommit_probe_receive_dispatch_attempted",
                "dispatched" => "runtime_unlock_precommit_probe_receive_dispatched",
                _ => "runtime_unlock_precommit_probe_receive_dispatch_rejected",
            };
        var hasAuthority = TryGetFileTransferDataPathRouteAuthority(frame.SessionId, frame.TransferId, out var routeHint);
        var authoritySuffix = FormatFileTransferDataPathAuthoritySuffix(hasAuthority, routeHint);
        var lane = MapBridgeChannel(channel);
        var actualTransportText = FormatFileTransferTransportKindForLog(actualTransport);
        var message =
            $"event={eventName}; transfer_id={SanitizeLogToken(frame.TransferId)}; session_id={SanitizeLogToken(frame.SessionId)}; frame_type={SanitizeLogToken(frame.Type)}; transaction_generation={probe.TransactionGeneration}; offer_generation={probe.OfferGeneration}; tuna_path_lease_generation={probe.TunaPathLeaseGeneration}; probe_id={SanitizeLogToken(probe.ProbeId ?? "(none)")}; actual_transport={actualTransportText}; delivery_transport={actualTransportText}; lane={SanitizeLogToken(lane)}; priority={(priority ? 1 : 0)}; queued_frames={queuedFramesAfter}; queued_bytes={queuedBytesAfter}; decision_reason={SanitizeLogToken(string.IsNullOrWhiteSpace(decisionReason) ? "(none)" : decisionReason)}{authoritySuffix}";
        if (normalizedState == "rejected")
        {
            LocalOperationalLog.Warn("SessionSecurity", message);
            return;
        }

        LocalOperationalLog.Info("SessionSecurity", message);
    }

    private void LogFallbackFrontierRequestReceiveDispatchRejectedFromTransportQueue(
        FileTransferFrontierRequestFrameV6 request,
        NknBridgeChannel channel,
        FileTransferTransportKind transportKind,
        string queueReason)
    {
        var hasRouteHint = TryResolveFallbackFrontierRequestRouteHintForDispatchProof(
            request,
            out var routeHint,
            out var decisionReason);

        var firstStartChunkIndex = request.MissingRanges.Count > 0 ? request.MissingRanges[0].StartChunkIndex : -1;
        var firstChunkCount = request.MissingRanges.Count > 0 ? request.MissingRanges[0].ChunkCount : 0;
        var resolvedDecisionReason = string.Equals(decisionReason, "current_fallback_frontier_request", StringComparison.Ordinal)
            ? string.IsNullOrWhiteSpace(queueReason) ? "queue_rejected" : SanitizeLogToken(queueReason)
            : decisionReason;
        var routeToken = hasRouteHint ? routeHint.Token : "(none)";
        var protocolVersion = hasRouteHint ? routeHint.ProtocolVersion : 0;
        var liveRouteEpoch = hasRouteHint ? routeHint.LiveRouteEpoch : 0;
        var fallbackLegGeneration = hasRouteHint ? routeHint.FallbackLegGeneration : 0;
        var fallbackTransportEpoch = hasRouteHint ? routeHint.FallbackTransportEpoch : 0;
        var fallbackBridgeRecoveryGeneration = hasRouteHint ? routeHint.FallbackBridgeRecoveryGeneration : 0;
        var fallbackCheckpointRequestId = hasRouteHint ? routeHint.FallbackCheckpointRequestId : null;
        var routePublicationGeneration = hasRouteHint ? routeHint.RoutePublicationGeneration : 0;
        LocalOperationalLog.Warn(
            "SessionSecurity",
            $"event=filetransfer_v6_frontier_request_receive_dispatch_rejected; {FileTransferDiagnosticScopeEvidence.Format(request.SessionId, request.TransferId)}direction=outbound; transfer_id={SanitizeLogToken(request.TransferId)}; session_id={SanitizeLogToken(request.SessionId)}; route={SanitizeLogToken(routeToken)}; protocol_version={protocolVersion}; live_route_epoch={liveRouteEpoch}; leg_generation={fallbackLegGeneration}; transport_epoch={request.TransportEpoch}; current_transport_epoch={fallbackTransportEpoch}; bridge_recovery_generation={fallbackBridgeRecoveryGeneration}; checkpoint_request_id={SanitizeLogToken(fallbackCheckpointRequestId ?? "(none)")}; route_publication_generation={routePublicationGeneration}; repair_request_id={SanitizeLogToken(request.RepairRequestId ?? "(none)")}; request_correlation_id={SanitizeLogToken(request.RequestCorrelationId ?? "(none)")}; first_start_chunk_index={firstStartChunkIndex}; first_chunk_count={firstChunkCount}; range_count={request.MissingRanges.Count}; received_transport={FormatFileTransferTransportKindForLog(transportKind)}; lane={SanitizeLogToken(MapBridgeChannel(channel))}; decision_reason={SanitizeLogToken(resolvedDecisionReason)}");
    }

    private bool TryResolveFallbackFrontierRequestRouteHintForDispatchProof(
        FileTransferFrontierRequestFrameV6 request,
        out FileTransferRouteHint routeHint,
        out string decisionReason)
    {
        routeHint = default;
        decisionReason = "route_hint_missing";
        lock (gate)
        {
            if (!TryGetFileTransferRouteHintUnsafe(request.SessionId, request.TransferId, FileTransferDirection.Outbound, out routeHint))
            {
                return false;
            }
        }

        if (routeHint.Route != FileTransferRoute.PostTunaFallbackV6)
        {
            decisionReason = "fallback_owner_route_mismatch";
            return true;
        }

        if (routeHint.ProtocolVersion != FileTransferProtocol.ProtocolVersionV6)
        {
            decisionReason = "fallback_owner_protocol_mismatch";
            return true;
        }

        if (routeHint.LiveRouteEpoch <= 0)
        {
            decisionReason = "fallback_owner_live_epoch_missing";
            return true;
        }

        if (routeHint.FallbackLegGeneration <= 0)
        {
            decisionReason = "fallback_owner_leg_generation_missing";
            return true;
        }

        if (routeHint.FallbackTransportEpoch <= 0)
        {
            decisionReason = "fallback_owner_transport_epoch_missing";
            return true;
        }

        if (request.TransportEpoch <= 0)
        {
            decisionReason = "frontier_request_transport_epoch_missing";
            return true;
        }

        if (request.TransportEpoch != routeHint.FallbackTransportEpoch)
        {
            decisionReason = "fallback_owner_transport_epoch_mismatch";
            return true;
        }

        if (routeHint.RoutePublicationGeneration <= 0)
        {
            decisionReason = "fallback_owner_route_publication_missing";
            return true;
        }

        decisionReason = "current_fallback_frontier_request";
        return true;
    }

    public void ObserveFileTransferRouteHint(FileTransferRouteHintNotification notification)
    {
        TrackAuthorizedFileTransferRouteHint(notification);
    }

    private void TrackFileTransferRouteHintForHandoff(
        string? transferId,
        FileTransferTransportHandoffKind handoffKind,
        FileTransferTransportKind targetTransport,
        string source,
        string? reason = null)
    {
        if (string.IsNullOrWhiteSpace(transferId))
        {
            return;
        }

        if (targetTransport == FileTransferTransportKind.RegularNkn &&
            handoffKind is FileTransferTransportHandoffKind.TunaToNormalFallback or
                FileTransferTransportHandoffKind.RegularNknRecovery)
        {
            ObserveFileTransferRouteHintEvidence(
                transferId,
                FileTransferRouteResolver.PostTunaFallbackV6Token,
                FileTransferProtocol.ProtocolVersionV6,
                source,
                reason ?? "handoff_observation");
        }
        else if (handoffKind == FileTransferTransportHandoffKind.NormalToTunaActivation &&
                  targetTransport == FileTransferTransportKind.Tuna)
        {
            LocalOperationalLog.Info(
                "NKN.Tuna",
                $"event=filetransfer_normal_to_tuna_handoff_route_hint_deferred; transfer_id={SanitizeLogToken(transferId)}; source={SanitizeLogToken(source)}; reason={SanitizeLogToken(reason ?? "none")}; route=file_tuna_v4; protocol_version={FileTransferProtocol.ProtocolVersionV4}");
        }
    }

    private void ClearPendingFileTransferV6Handoffs(string reason, string? sessionId = null)
    {
        int clearedCount;
        lock (gate)
        {
            if (string.IsNullOrWhiteSpace(sessionId))
            {
                clearedCount = pendingFileTransferV6HandoffsBySession.Count;
                pendingFileTransferV6HandoffsBySession.Clear();
            }
            else
            {
                clearedCount = pendingFileTransferV6HandoffsBySession.Remove(sessionId.Trim()) ? 1 : 0;
            }
        }

        if (clearedCount > 0)
        {
            LocalOperationalLog.Info(
                "NKN.Tuna",
                $"event=filetransfer_v6_pending_handoff_cleared; session_id={SanitizeLogToken(sessionId ?? "(all)")}; reason={SanitizeLogToken(reason)}; cleared_count={clearedCount}");
        }
    }

    private void OnClientMessageReceived(object? sender, NknIncomingMessage e)
    {
        using var deliveryIngress = NknTunaDeliveryTrace.EnterReceive(NknTunaDeliveryTrace.ReceiveFrameFor(e.Payload), e.Payload);
        NknTunaDeliveryTrace.ReceiveFrame?.Record("app_raw_ingress");
        if (disposed)
        {
            return;
        }

        if (IsSelfSource(e.Source))
        {
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason("self_source");
            LogNknInboundEnvelopeDrop(e, "self_source", env: null);
            Log($"Envelope ignored from self (source={e.Source})");
            return;
        }

        if (!string.IsNullOrWhiteSpace(e.Source))
        {
            lastPeerAddress = e.Source;
        }

        if (!EnvelopeCodec.TryDeserialize(e.Payload, out var env))
        {
            NknRuntimeDiagnostics.SetLastError("envelope_parse_failed");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason("parse_failed");
            LogNknInboundEnvelopeDrop(e, "parse_failed", env: null);
            Log($"Envelope parse failed (payload_len={e.Payload.Length})");
            return;
        }

        var envelopeParsedUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        NknRuntimeDiagnostics.SetLastEnvelopeType(env.Type.ToString());
        LogNknInboundEnvelopeReceived(e, env);

        if (env.Type != MsgType.JoinRequest &&
            !string.IsNullOrWhiteSpace(env.Code) &&
            TryGetCurrentEnvelopeCode(out var expectedEnvelopeCode) &&
            !string.Equals(env.Code, expectedEnvelopeCode, StringComparison.Ordinal))
        {
            NknRuntimeDiagnostics.SetLastError("envelope_code_mismatch");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason("code_mismatch");
            LogNknInboundEnvelopeDrop(e, "code_mismatch", env);
            Log($"Envelope ignored (type={env.Type}, payload_len={env.Payload.Length}, msg_id={env.MessageId}, code={env.Code})");
            return;
        }

        var nowUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var dedupTimestamp = env.UnixTimeMs > 0 ? env.UnixTimeMs : nowUnixMs;
        if (!seenMessageIds.TryAdd(env.MessageId, dedupTimestamp))
        {
            if ((env.Type == MsgType.JoinRequest ||
                 env.Type == MsgType.Chat ||
                 env.Type == MsgType.SessionHandshakeStart) &&
                !string.IsNullOrWhiteSpace(e.Source))
            {
                SendAckFireAndForget(e.Source, env.Code, env.MessageId);
            }

            Log($"Envelope duplicate ignored (type={env.Type}, msg_id={env.MessageId})");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason("duplicate");
            LogNknInboundEnvelopeDrop(e, "duplicate", env);
            return;
        }

        NknRuntimeDiagnostics.IncrementMessagesReceived();
        if (FileTransferDiagnosticLogPolicy.TraceEnabled)
        {
            Log($"Envelope received (type={env.Type}, payload_len={env.Payload.Length}, msg_id={env.MessageId}, reply_to={env.ReplyTo ?? "-"})");
        }

        try
        {
            envelopeRouter.RouteInboundMessage(
                new NknInboundEnvelopeContext(
                    e.Source,
                    e.Channel,
                    env,
                    e.BridgeIngressObservedUtcMs,
                    envelopeParsedUtcMs,
                    e.BridgeMessageObservedUtcMs,
                    e.BinaryFrameDecodedUtcMs,
                    e.SocketDataEventEmittedUtcMs,
                    e.WsReceiverWriteEnteredUtcMs,
                    e.WsMessageEmittedUtcMs,
                    e.SdkHandleMsgEnteredUtcMs,
                    e.ClientMessageDispatchUtcMs,
                    e.MultiClientMessageDispatchUtcMs));
        }
        catch (Exception ex)
        {
            NknRuntimeDiagnostics.SetLastError(ex);
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason($"dispatch_{ex.GetType().Name}");
            LogNknInboundEnvelopeDrop(e, $"dispatch_{ex.GetType().Name}", env);
            Log($"Envelope dispatch failed (type={env.Type}, msg_id={env.MessageId}, ex={ex.GetType().Name})");
        }
    }

    private void HandleInboundFileTransferEnvelope(string source, NknBridgeChannel channel, Envelope env)
    {
        if (!TryPrepareInboundFileTransferDispatch(source, channel, env, out var work))
        {
            return;
        }

        if (work.UsesDedicatedChunkDispatch)
        {
            DispatchInboundFileTransferChunk(work);
            return;
        }

        EnqueueInboundFileTransferControlDispatch(work);
    }

    internal void RouteControlEnvelope(string source, Envelope env)
    {
        switch (env.Type)
        {
            case MsgType.ControlRequest:
                HandleControlRequest(source, env);
                break;
            case MsgType.ControlResponse:
                HandleControlResponse(source, env);
                break;
            case MsgType.ControlStart:
                HandleControlStart(source, env);
                break;
            case MsgType.ControlStop:
                HandleControlStop(source, env);
                break;
            case MsgType.ControlInput:
                HandleControlInput(source, env);
                break;
            case MsgType.ControlAck:
                HandleControlAck(source, env);
                break;
            case MsgType.ControlStateSnapshot:
                HandleControlStateSnapshot(source, env);
                break;
            case MsgType.ControlDisplayInfo:
                HandleControlDisplayInfo(source, env);
                break;
            case MsgType.ScreenSharePressureState:
                HandleScreenSharePressureState(source, env);
                break;
            case MsgType.ScreenShareVideoStreamConfig:
                HandleScreenShareVideoStreamConfig(source, env);
                break;
            case MsgType.ScreenShareVideoKeyframeRequest:
                HandleScreenShareVideoKeyframeRequest(source, env);
                break;
            case MsgType.ScreenShareRecoveryReceipt:
                HandleScreenShareRecoveryReceipt(source, env);
                break;
            case MsgType.ScreenShareCursorState:
                HandleScreenShareCursorState(source, env);
                break;
            case MsgType.TransportAccelerationOffer:
                HandleTransportAccelerationOffer(source, env);
                break;
            case MsgType.TransportAccelerationAnswer:
                HandleTransportAccelerationAnswer(source, env);
                break;
            case MsgType.TransportAccelerationAnswerAck:
                HandleTransportAccelerationAnswerAck(source, env);
                break;
            case MsgType.TransportAccelerationDown:
                HandleTransportAccelerationDown(source, env);
                break;
            case MsgType.TransportAccelerationPayerIntent:
                HandleTransportAccelerationPayerIntent(source, env);
                break;
            case MsgType.SessionPreparationOffer:
            case MsgType.SessionPreparationAnswer:
            case MsgType.SessionPreparationAnswerAck:
                HandleSessionPreparationEnvelope(source, env);
                break;
            default:
                throw new InvalidOperationException($"Control channel cannot route {env.Type}.");
        }
    }

    internal void RouteScreenShareEnvelope(NknInboundEnvelopeContext inboundContext)
    {
        switch (inboundContext.Envelope.Type)
        {
            case MsgType.ScreenShareFrame:
                HandleScreenShareFrame(inboundContext);
                break;
            case MsgType.ScreenShareStop:
                HandleScreenShareStop(inboundContext.Source, inboundContext.Envelope);
                break;
            default:
                throw new InvalidOperationException($"Screen share channel cannot route {inboundContext.Envelope.Type}.");
        }
    }

    internal void RouteFileTransferEnvelope(string source, NknBridgeChannel channel, Envelope env)
        => HandleInboundFileTransferEnvelope(source, channel, env);

    internal void HandleUnexpectedEnvelopeType(Envelope env)
    {
        NknRuntimeDiagnostics.SetLastError("unexpected_message_type");
        NknRuntimeDiagnostics.SetLastEnvelopeDropReason("unexpected_type");
        Log($"Unexpected envelope type (type={env.Type}, msg_id={env.MessageId})");
    }

    private void EnqueueInboundFileTransferControlDispatch(InboundFileTransferDispatchWork work)
    {
        var shouldStartDrainer = false;

        lock (inboundFileTransferDispatchGate)
        {
            var dispatchOrder = Interlocked.Increment(ref nextInboundFileTransferControlDispatchOrder);
            work = work with
            {
                Generation = Volatile.Read(ref inboundFileTransferDispatchGeneration),
                Order = dispatchOrder,
            };
            pendingInboundFileTransferControlDispatch[dispatchOrder] = work;
            if (work.BlocksChunkDispatch && work.LifecycleCompletion is not null)
            {
                inboundFileTransferLifecycleDispatchTail = work.LifecycleCompletion.Task;
            }

            if (!inboundFileTransferControlDispatchActive)
            {
                inboundFileTransferControlDispatchActive = true;
                shouldStartDrainer = true;
            }
        }

        if (shouldStartDrainer)
        {
            _ = Task.Run(ProcessInboundFileTransferControlDispatchQueueAsync, CancellationToken.None);
        }
    }

    private void DispatchInboundFileTransferChunk(InboundFileTransferDispatchWork work)
    {
        Task lifecycleBarrier;
        lock (inboundFileTransferDispatchGate)
        {
            work = work with { Generation = Volatile.Read(ref inboundFileTransferDispatchGeneration) };
            lifecycleBarrier = inboundFileTransferLifecycleDispatchTail;
        }

        _ = Task.Run(
            async () =>
            {
                try
                {
                    await lifecycleBarrier.ConfigureAwait(false);
                    if (disposed || work.Generation != Volatile.Read(ref inboundFileTransferDispatchGeneration))
                    {
                        return;
                    }

                    work.Dispatch();
                }
                catch (Exception ex)
                {
                    NknRuntimeDiagnostics.SetLastError(ex);
                    NknRuntimeDiagnostics.SetLastEnvelopeDropReason($"dispatch_{ex.GetType().Name}");
                    Log($"Envelope dispatch failed (type={work.Type}, transfer_id={work.TransferId}, ex={ex.GetType().Name})");
                }
            },
            CancellationToken.None);
    }

    private async Task ProcessInboundFileTransferControlDispatchQueueAsync()
    {
        await Task.Yield();

        while (true)
        {
            InboundFileTransferDispatchWork work;
            lock (inboundFileTransferDispatchGate)
            {
                if (!pendingInboundFileTransferControlDispatch.TryGetValue(nextInboundFileTransferControlDispatchToProcess, out work))
                {
                    inboundFileTransferControlDispatchActive = false;
                    return;
                }

                pendingInboundFileTransferControlDispatch.Remove(nextInboundFileTransferControlDispatchToProcess);
                nextInboundFileTransferControlDispatchToProcess++;
            }

            try
            {
                if (!disposed && work.Generation == Volatile.Read(ref inboundFileTransferDispatchGeneration))
                {
                    work.Dispatch();
                }
            }
            catch (Exception ex)
            {
                NknRuntimeDiagnostics.SetLastError(ex);
                NknRuntimeDiagnostics.SetLastEnvelopeDropReason($"dispatch_{ex.GetType().Name}");
                Log($"Envelope dispatch failed (type={work.Type}, transfer_id={work.TransferId}, ex={ex.GetType().Name})");
            }
            finally
            {
                work.LifecycleCompletion?.TrySetResult(true);
            }
        }
    }

    private void ResetInboundFileTransferDispatchQueue()
    {
        List<TaskCompletionSource<bool>>? pendingLifecycleCompletions = null;
        lock (inboundFileTransferDispatchGate)
        {
            foreach (var work in pendingInboundFileTransferControlDispatch.Values)
            {
                if (work.LifecycleCompletion is not null)
                {
                    pendingLifecycleCompletions ??= [];
                    pendingLifecycleCompletions.Add(work.LifecycleCompletion);
                }
            }

            pendingInboundFileTransferControlDispatch.Clear();
            nextInboundFileTransferControlDispatchToProcess = 1;
            nextInboundFileTransferControlDispatchOrder = 0;
            inboundFileTransferControlDispatchActive = false;
            Interlocked.Increment(ref inboundFileTransferDispatchGeneration);
            inboundFileTransferLifecycleDispatchTail = Task.CompletedTask;
            var previousReset = inboundFileTransferDispatchReset;
            inboundFileTransferDispatchReset = new(TaskCreationOptions.RunContinuationsAsynchronously);
            previousReset.TrySetResult(true);
        }

        if (pendingLifecycleCompletions is null)
        {
            return;
        }

        foreach (var completion in pendingLifecycleCompletions)
        {
            completion.TrySetResult(true);
        }
    }

    private void HandleFileTransferOffer(string source, Envelope env)
    {
        if (!TryDecryptFileTransferPayload(source, env, MsgType.FileTransferOffer, out var securePayload))
        {
            return;
        }

        if (!FileTransferPayloadCodec.TryDeserializeOffer(securePayload.Plaintext, out var message))
        {
            NknRuntimeDiagnostics.SetLastError("filetransfer_offer_payload_invalid");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason("filetransfer_offer_payload_invalid");
            Log($"FileTransferOffer payload invalid (msg_id={env.MessageId}, payload_len={env.Payload.Length})");
            return;
        }

        if (!TryValidateFileTransferSecureMetadata("file_transfer_offer", securePayload.Metadata, message.TransferId, env.MessageId) ||
            !TryValidateFileTransferMessageSession("file_transfer_offer", message.SessionId, message.TransferId, env.MessageId, source) ||
            !TryTrackReceivedFileOffer(message, env.MessageId, source, out var offer, out var replay))
        {
            return;
        }

        if (replay is not null) { replay(); return; }
        LogFileTransferEnvelopeEvent("received", MsgType.FileTransferOffer, message.TransferId, source);
        Log($"FileTransferOffer received (msg_id={env.MessageId}, transfer_id_len={message.TransferId.Length}, file_name_len={message.FileName.Length}, size_bytes={message.FileSizeBytes})");
        ObserveFileTransferRouteHintEvidence(
            message.TransferId,
            message.FileTransferRoute,
            message.PreferredDataProtocolVersion ?? 0,
            "receive_offer");
        FileTransferOfferReceived?.Invoke(this, offer);
    }

    private bool TryTrackReceivedFileOffer(FileTransferOfferV2 message, string messageId, string source,
        out FileTransferOfferReceivedEventArgs offer, out Action? replay)
    {
        replay = null;
        var epoch = sessionPreparationLifecycle.Current;
        var attachment = sessionPreparationLifecycle.Attachment;
        Guid? localId;
        lock (controlSecureStateGate)
        {
            if (message.OfferInstanceId is { } wireId && wireId != Guid.Empty &&
                fileTransferStates.TryGetValue(message.TransferId, out var pending) &&
                pending is { InitiatedLocally: false, Phase: FileTransferTransportPhase.Offered } &&
                pending.InboundOffer == message)
            {
                // The original offer still owns the pending decision. There is no response to replay.
                offer = null!;
                LocalOperationalLog.Info("SessionSecurity",
                    $"event=filetransfer_message_ignored; message_type=file_transfer_offer; reason=duplicate_offer; transfer_id={message.TransferId}; source={source}; msg_id={messageId}");
                return false;
            }
            if (message.OfferInstanceId.HasValue && remoteEndpoint is { Length: > 0 } destination &&
                fileTransferStates.TryGetValue(message.TransferId, out var existing) &&
                existing is { InitiatedLocally: false, Phase: FileTransferTransportPhase.Accepted, AcceptWriteCompleted: true, RecordedAccept: { } accepted } &&
                existing.InboundOffer == message)
            {
                bool StillAwaitingOpen()
                {
                    lock (controlSecureStateGate)
                        return ReferenceEquals(epoch, sessionPreparationLifecycle.Current) && ReferenceEquals(attachment, sessionPreparationLifecycle.Attachment) &&
                            fileTransferStates.TryGetValue(message.TransferId, out var current) && current.Phase == FileTransferTransportPhase.Accepted &&
                            !current.ConsentLifetime.IsCancellationRequested &&
                            ReferenceEquals(current.InboundOffer, existing.InboundOffer) && ReferenceEquals(current.RecordedAccept, accepted);
                }
                offer = null!;
                replay = () => _ = ReplayRecordedOfferResponseAsync(destination, MsgType.FileTransferAccept, accepted.TransferId,
                    FileTransferPayloadCodec.Serialize(accepted), StillAwaitingOpen);
                return true;
            }
            if (message.OfferInstanceId.HasValue && remoteEndpoint is { Length: > 0 } declineDestination &&
                IsRecentTerminalFileTransferLocked(message.TransferId, out var phase) && phase == FileTransferTransportPhase.Declined &&
                fileTransferTerminalTombstones[message.TransferId] is { DeclineSendSuppressed: false, DeclineMessage: { } declined } terminal &&
                terminal.Owner.InboundOffer == message)
            {
                var stillDeclined = BindRecordedDeclineLocked(declined);
                offer = null!;
                replay = () => _ = ReplayRecordedOfferResponseAsync(declineDestination, MsgType.FileTransferDecline, declined.TransferId,
                    FileTransferPayloadCodec.Serialize(declined), stillDeclined);
                return true;
            }
            if (!TryValidateFileTransferDispatchState("file_transfer_offer", MsgType.FileTransferOffer,
                    message.TransferId, messageId, source, message))
            {
                offer = null!;
                return false;
            }
            localId = fileTransferStates[message.TransferId].ServiceOfferId;
        }
        bool IsCurrentOffer(bool requireOffered)
        {
            lock (controlSecureStateGate)
                return ReferenceEquals(epoch, sessionPreparationLifecycle.Current) &&
                    ReferenceEquals(attachment, sessionPreparationLifecycle.Attachment) &&
                    fileTransferStates.TryGetValue(message.TransferId, out var state) && !state.InitiatedLocally &&
                    ReferenceEquals(state.InboundOffer, message) && (!requireOffered || state.Phase == FileTransferTransportPhase.Offered);
        }
        offer = new(message.OfferInstanceId == localId ? message : message with { OfferInstanceId = localId }, source) { IsCurrentOffer = IsCurrentOffer,
            AcceptIfCurrentAsync = (accept, lifetime, ct) => accept.SessionId == message.SessionId && accept.TransferId == message.TransferId
                ? SendFileTransferAcceptCoreAsync(accept with { OfferInstanceId = message.OfferInstanceId }, ct, () => IsCurrentOffer(requireOffered: true), lifetime) : Task.FromResult(false),
            DeclineIfCurrentAsync = (decline, ct) => decline.SessionId == message.SessionId && decline.TransferId == message.TransferId
                ? SendFileTransferDeclineCoreAsync(decline with { OfferInstanceId = message.OfferInstanceId }, ct, () => IsCurrentOffer(requireOffered: true)) : Task.CompletedTask,
            ErrorIfCurrentAsync = (error, ct) => error.SessionId == message.SessionId && error.TransferId == message.TransferId
                ? SendFileTransferRedundantLifecycleEnvelopeAsync(MsgType.FileTransferError, message.TransferId,
                    FileTransferPayloadCodec.Serialize(error with { OfferInstanceId = message.OfferInstanceId }), ct, () => IsCurrentOffer(true))
                : Task.FromResult(false),
            FinalAckReadiness = CaptureFinalAckReadiness(message, () => IsCurrentOffer(requireOffered: true)) };
        return true;
    }

    private Func<bool> BindRecordedDeclineLocked(FileTransferDeclineV1 decision)
    {
        var epoch = sessionPreparationLifecycle.Current;
        var attachment = sessionPreparationLifecycle.Attachment;
        return () =>
        {
            lock (controlSecureStateGate)
                return ReferenceEquals(epoch, sessionPreparationLifecycle.Current) && ReferenceEquals(attachment, sessionPreparationLifecycle.Attachment) &&
                    IsRecentTerminalFileTransferLocked(decision.TransferId, out var phase) && phase == FileTransferTransportPhase.Declined &&
                    fileTransferTerminalTombstones[decision.TransferId] is { DeclineSendSuppressed: false } terminal &&
                    ReferenceEquals(terminal.DeclineMessage, decision);
        };
    }

    private async Task ReplayRecordedOfferResponseAsync(string destination, MsgType type, string transferId, byte[] response, Func<bool> stillCurrent)
    {
        try
        {
            if (!stillCurrent() || !TryGetCurrentEnvelopeCode(out var code)) return;
            var payload = CreateSecureFileTransferPayload(type, transferId, response);
            var envelope = CreateEnvelope(code, type, payload, replyTo: null);
            using var timeout = new CancellationTokenSource(AckWaitTimeout);
            if (await SendEnvelopeAsync(destination, envelope, EnvelopeCodec.Serialize(envelope), timeout.Token,
                    admitOfferResponse: OfferWriteAdmission(stillCurrent)).ConfigureAwait(false))
                LogFileTransferEnvelopeEvent("sent", type, transferId, LocalPeerAddress);
        }
        catch (Exception ex)
        {
            Log($"Recorded file-transfer response replay failed (message={type}, type={ex.GetType().Name}).");
        }
    }

    private void HandleFileTransferAccept(string source, Envelope env)
    {
        if (!TryDecryptFileTransferPayload(source, env, MsgType.FileTransferAccept, out var securePayload))
        {
            return;
        }

        if (!FileTransferPayloadCodec.TryDeserializeAccept(securePayload.Plaintext, out var message))
        {
            NknRuntimeDiagnostics.SetLastError("filetransfer_accept_payload_invalid");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason("filetransfer_accept_payload_invalid");
            Log($"FileTransferAccept payload invalid (msg_id={env.MessageId}, payload_len={env.Payload.Length})");
            return;
        }

        if (!TryValidateFileTransferSecureMetadata("file_transfer_accept", securePayload.Metadata, message.TransferId, env.MessageId) ||
            !TryValidateFileTransferMessageSession("file_transfer_accept", message.SessionId, message.TransferId, env.MessageId, source) ||
            !TryTrackReceivedFileOfferResponse(MsgType.FileTransferAccept, message.TransferId, env.MessageId, source,
                message.OfferInstanceId, out var serviceOfferId, accept: message))
        {
            return;
        }
        message = message with { OfferInstanceId = serviceOfferId };

        LogFileTransferEnvelopeEvent("received", MsgType.FileTransferAccept, message.TransferId, source);
        Log($"FileTransferAccept received (msg_id={env.MessageId}, transfer_id_len={message.TransferId.Length})");
        ObserveFileTransferRouteHintEvidence(
            message.TransferId,
            message.FileTransferRoute,
            message.AcceptedDataProtocolVersion ?? 0,
            "receive_accept");
        FileTransferAcceptReceived?.Invoke(this, new FileTransferAcceptReceivedEventArgs(message, source));
    }

    private void HandleFileTransferDecline(string source, Envelope env)
    {
        if (!TryDecryptFileTransferPayload(source, env, MsgType.FileTransferDecline, out var securePayload))
        {
            return;
        }

        if (!FileTransferPayloadCodec.TryDeserializeDecline(securePayload.Plaintext, out var message))
        {
            NknRuntimeDiagnostics.SetLastError("filetransfer_decline_payload_invalid");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason("filetransfer_decline_payload_invalid");
            Log($"FileTransferDecline payload invalid (msg_id={env.MessageId}, payload_len={env.Payload.Length})");
            return;
        }

        if (!TryValidateFileTransferSecureMetadata("file_transfer_decline", securePayload.Metadata, message.TransferId, env.MessageId) ||
            !TryValidateFileTransferMessageSession("file_transfer_decline", message.SessionId, message.TransferId, env.MessageId, source) ||
            !TryTrackReceivedFileOfferResponse(MsgType.FileTransferDecline, message.TransferId, env.MessageId, source,
                message.OfferInstanceId, out var serviceOfferId))
        {
            return;
        }
        message = message with { OfferInstanceId = serviceOfferId };

        LogFileTransferEnvelopeEvent("received", MsgType.FileTransferDecline, message.TransferId, source);
        Log($"FileTransferDecline received (msg_id={env.MessageId}, transfer_id_len={message.TransferId.Length}, has_reason={message.Reason is not null})");
        FileTransferDeclineReceived?.Invoke(this, new FileTransferDeclineReceivedEventArgs(message, source));
    }

    private void HandleFileTransferCancel(string source, Envelope env)
    {
        if (!TryDecryptFileTransferPayload(source, env, MsgType.FileTransferCancel, out var securePayload))
        {
            return;
        }

        if (!FileTransferPayloadCodec.TryDeserializeCancel(securePayload.Plaintext, out var message))
        {
            NknRuntimeDiagnostics.SetLastError("filetransfer_cancel_payload_invalid");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason("filetransfer_cancel_payload_invalid");
            Log($"FileTransferCancel payload invalid (msg_id={env.MessageId}, payload_len={env.Payload.Length})");
            return;
        }

        if (!TryValidateFileTransferSecureMetadata("file_transfer_cancel", securePayload.Metadata, message.TransferId, env.MessageId) ||
            !TryValidateFileTransferMessageSession("file_transfer_cancel", message.SessionId, message.TransferId, env.MessageId, source) ||
            !TryTrackReceivedFileOfferResponse(MsgType.FileTransferCancel, message.TransferId, env.MessageId, source, message.OfferInstanceId, out var serviceOfferId, message.SessionId))
        {
            return;
        }
        message = message with { OfferInstanceId = serviceOfferId };

        LogFileTransferEnvelopeEvent("received", MsgType.FileTransferCancel, message.TransferId, source);
        RecordTunaFallbackNknControlReceived(MsgType.FileTransferCancel, message.SessionId, env.Payload.Length);
        Log($"FileTransferCancel received (msg_id={env.MessageId}, transfer_id_len={message.TransferId.Length}, has_reason={message.Reason is not null})");
        FileTransferCancelReceived?.Invoke(this, new FileTransferCancelReceivedEventArgs(message, source));
    }

    private void HandleFileTransferError(string source, Envelope env)
    {
        if (!TryDecryptFileTransferPayload(source, env, MsgType.FileTransferError, out var securePayload))
        {
            return;
        }

        if (!FileTransferPayloadCodec.TryDeserializeError(securePayload.Plaintext, out var message))
        {
            NknRuntimeDiagnostics.SetLastError("filetransfer_error_payload_invalid");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason("filetransfer_error_payload_invalid");
            Log($"FileTransferError payload invalid (msg_id={env.MessageId}, payload_len={env.Payload.Length})");
            return;
        }

        if (!TryValidateFileTransferSecureMetadata("file_transfer_error", securePayload.Metadata, message.TransferId, env.MessageId) ||
            !TryValidateFileTransferMessageSession("file_transfer_error", message.SessionId, message.TransferId, env.MessageId, source) ||
            !TryTrackReceivedFileOfferResponse(MsgType.FileTransferError, message.TransferId, env.MessageId, source,
                message.OfferInstanceId, out var serviceOfferId))
        {
            return;
        }
        message = message with { OfferInstanceId = serviceOfferId };

        LogFileTransferEnvelopeEvent("received", MsgType.FileTransferError, message.TransferId, source);
        RecordTunaFallbackNknControlReceived(MsgType.FileTransferError, message.SessionId, env.Payload.Length);
        Log($"FileTransferError received (msg_id={env.MessageId}, transfer_id_len={message.TransferId.Length}, error_code={message.ErrorCode})");
        FileTransferErrorReceived?.Invoke(this, new FileTransferErrorReceivedEventArgs(message, source));
    }

    private void HandleFileTransferComplete(string source, Envelope env)
    {
        if (!TryDecryptFileTransferPayload(source, env, MsgType.FileTransferComplete, out var securePayload))
        {
            return;
        }

        if (!FileTransferPayloadCodec.TryDeserializeComplete(securePayload.Plaintext, out var message))
        {
            NknRuntimeDiagnostics.SetLastError("filetransfer_complete_payload_invalid");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason("filetransfer_complete_payload_invalid");
            Log($"FileTransferComplete payload invalid (msg_id={env.MessageId}, payload_len={env.Payload.Length})");
            return;
        }

        if (!TryValidateFileTransferSecureMetadata("file_transfer_complete", securePayload.Metadata, message.TransferId, env.MessageId) ||
            !TryValidateFileTransferMessageSession("file_transfer_complete", message.SessionId, message.TransferId, env.MessageId, source) ||
            !TryTrackReceivedFileOfferResponse(MsgType.FileTransferComplete, message.TransferId, env.MessageId, source, message.OfferInstanceId, out var serviceOfferId))
        {
            return;
        }

        message = message with { OfferInstanceId = serviceOfferId };
        LogFileTransferEnvelopeEvent("received", MsgType.FileTransferComplete, message.TransferId, source);
        RecordTunaFallbackNknControlReceived(MsgType.FileTransferComplete, message.SessionId, env.Payload.Length);
        Log($"FileTransferComplete received (msg_id={env.MessageId}, transfer_id_len={message.TransferId.Length}, size_bytes={message.FileSizeBytes})");
        FileTransferCompleteReceived?.Invoke(this, new FileTransferCompleteReceivedEventArgs(message, source));
    }

    private bool TryPrepareInboundFileTransferDispatch(string source, NknBridgeChannel channel, Envelope env, out InboundFileTransferDispatchWork work)
    {
        switch (env.Type)
        {
            case MsgType.FileTransferOffer:
                return TryPrepareFileTransferOfferDispatch(source, env, out work);
            case MsgType.FileTransferAccept:
                return TryPrepareFileTransferAcceptDispatch(source, env, out work);
            case MsgType.FileTransferDecline:
                return TryPrepareFileTransferDeclineDispatch(source, env, out work);
            case MsgType.FileTransferStart:
                return TryPrepareFileTransferStartDispatch(source, env, out work);
            case MsgType.FileTransferChunk:
                return TryPrepareFileTransferChunkDispatch(source, channel, env, out work);
            case MsgType.FileTransferWindowUpdate:
                return TryPrepareFileTransferWindowUpdateDispatch(source, env, out work);
            case MsgType.FileTransferMissingRange:
                return TryPrepareFileTransferMissingRangeDispatch(source, env, out work);
            case MsgType.FileTransferPressureState:
                return TryPrepareFileTransferPressureStateDispatch(source, env, out work);
            case MsgType.FileTransferCancel:
                return TryPrepareFileTransferCancelDispatch(source, channel, env, out work);
            case MsgType.FileTransferError:
                return TryPrepareFileTransferErrorDispatch(source, channel, env, out work);
            case MsgType.FileTransferComplete:
                return TryPrepareFileTransferCompleteDispatch(source, channel, env, out work);
            case MsgType.FileTransferSessionOpen:
                return TryPrepareFileTransferSessionOpenDispatch(source, env, out work);
            case MsgType.FileTransferDataFrame:
                return TryPrepareFileTransferDataFrameDispatch(source, channel, env, out work);
            case MsgType.FileTransferPauseControl:
                return TryPrepareFileTransferPauseControlDispatch(source, channel, env, out work);
            case MsgType.FileTransferHeartbeat:
                return TryPrepareFileTransferHeartbeatDispatch(source, env, out work);
            case MsgType.FileTransferTransportEpoch:
                return TryPrepareFileTransferTransportEpochDispatch(source, channel, env, out work);
            case MsgType.FileTransferTransportProbe:
                return TryPrepareFileTransferTransportProbeDispatch(source, channel, env, out work);
            case MsgType.FileTransferRepairProof:
                return TryPrepareFileTransferRepairProofDispatch(source, channel, env, out work);
            default:
                NknRuntimeDiagnostics.SetLastError("unexpected_filetransfer_message_type");
                NknRuntimeDiagnostics.SetLastEnvelopeDropReason("unexpected_filetransfer_type");
                Log($"Unexpected file-transfer envelope type (type={env.Type}, msg_id={env.MessageId})");
                work = default;
                return false;
        }
    }

    private bool TryPrepareFileTransferOfferDispatch(string source, Envelope env, out InboundFileTransferDispatchWork work)
    {
        work = default;
        if (!TryDecryptFileTransferPayload(source, env, MsgType.FileTransferOffer, out var securePayload))
        {
            return false;
        }

        if (!FileTransferPayloadCodec.TryDeserializeOffer(securePayload.Plaintext, out var message))
        {
            NknRuntimeDiagnostics.SetLastError("filetransfer_offer_payload_invalid");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason("filetransfer_offer_payload_invalid");
            Log($"FileTransferOffer payload invalid (msg_id={env.MessageId}, payload_len={env.Payload.Length})");
            return false;
        }

        if (!TryValidateFileTransferSecureMetadata("file_transfer_offer", securePayload.Metadata, message.TransferId, env.MessageId) ||
            !TryValidateFileTransferMessageSession("file_transfer_offer", message.SessionId, message.TransferId, env.MessageId, source) ||
            !TryTrackReceivedFileOffer(message, env.MessageId, source, out var offer, out var replay))
        {
            return false;
        }

        work = CreateInboundFileTransferDispatchWork(
            MsgType.FileTransferOffer,
            message.TransferId,
            replay ?? (() =>
            {
                LogFileTransferEnvelopeEvent("received", MsgType.FileTransferOffer, message.TransferId, source);
                Log($"FileTransferOffer received (msg_id={env.MessageId}, transfer_id_len={message.TransferId.Length}, file_name_len={message.FileName.Length}, size_bytes={message.FileSizeBytes})");
                ObserveFileTransferRouteHintEvidence(
                    message.TransferId,
                    message.FileTransferRoute,
                    message.PreferredDataProtocolVersion ?? 0,
                    "receive_offer");
                FileTransferOfferReceived?.Invoke(this, offer);
            }));
        return true;
    }

    private bool TryPrepareFileTransferAcceptDispatch(string source, Envelope env, out InboundFileTransferDispatchWork work)
    {
        work = default;
        if (!TryDecryptFileTransferPayload(source, env, MsgType.FileTransferAccept, out var securePayload))
        {
            return false;
        }

        if (!FileTransferPayloadCodec.TryDeserializeAccept(securePayload.Plaintext, out var message))
        {
            NknRuntimeDiagnostics.SetLastError("filetransfer_accept_payload_invalid");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason("filetransfer_accept_payload_invalid");
            Log($"FileTransferAccept payload invalid (msg_id={env.MessageId}, payload_len={env.Payload.Length})");
            return false;
        }

        if (!TryValidateFileTransferSecureMetadata("file_transfer_accept", securePayload.Metadata, message.TransferId, env.MessageId) ||
            !TryValidateFileTransferMessageSession("file_transfer_accept", message.SessionId, message.TransferId, env.MessageId, source) ||
            !TryTrackReceivedFileOfferResponse(MsgType.FileTransferAccept, message.TransferId, env.MessageId, source,
                message.OfferInstanceId, out var serviceOfferId, accept: message))
        {
            return false;
        }
        message = message with { OfferInstanceId = serviceOfferId };

        work = CreateInboundFileTransferDispatchWork(
            MsgType.FileTransferAccept,
            message.TransferId,
            () =>
            {
                LogFileTransferEnvelopeEvent("received", MsgType.FileTransferAccept, message.TransferId, source);
                Log($"FileTransferAccept received (msg_id={env.MessageId}, transfer_id_len={message.TransferId.Length})");
                ObserveFileTransferRouteHintEvidence(
                    message.TransferId,
                    message.FileTransferRoute,
                    message.AcceptedDataProtocolVersion ?? 0,
                    "receive_accept");
                FileTransferAcceptReceived?.Invoke(this, new FileTransferAcceptReceivedEventArgs(message, source));
            });
        return true;
    }

    private bool TryPrepareFileTransferDeclineDispatch(string source, Envelope env, out InboundFileTransferDispatchWork work)
    {
        work = default;
        if (!TryDecryptFileTransferPayload(source, env, MsgType.FileTransferDecline, out var securePayload))
        {
            return false;
        }

        if (!FileTransferPayloadCodec.TryDeserializeDecline(securePayload.Plaintext, out var message))
        {
            NknRuntimeDiagnostics.SetLastError("filetransfer_decline_payload_invalid");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason("filetransfer_decline_payload_invalid");
            Log($"FileTransferDecline payload invalid (msg_id={env.MessageId}, payload_len={env.Payload.Length})");
            return false;
        }

        if (!TryValidateFileTransferSecureMetadata("file_transfer_decline", securePayload.Metadata, message.TransferId, env.MessageId) ||
            !TryValidateFileTransferMessageSession("file_transfer_decline", message.SessionId, message.TransferId, env.MessageId, source) ||
            !TryTrackReceivedFileOfferResponse(MsgType.FileTransferDecline, message.TransferId, env.MessageId, source,
                message.OfferInstanceId, out var serviceOfferId))
        {
            return false;
        }
        message = message with { OfferInstanceId = serviceOfferId };

        work = CreateInboundFileTransferDispatchWork(
            MsgType.FileTransferDecline,
            message.TransferId,
            () =>
            {
                LogFileTransferEnvelopeEvent("received", MsgType.FileTransferDecline, message.TransferId, source);
                Log($"FileTransferDecline received (msg_id={env.MessageId}, transfer_id_len={message.TransferId.Length}, has_reason={message.Reason is not null})");
                FileTransferDeclineReceived?.Invoke(this, new FileTransferDeclineReceivedEventArgs(message, source));
            });
        return true;
    }

    private bool TryPrepareFileTransferStartDispatch(string source, Envelope env, out InboundFileTransferDispatchWork work)
    {
        return TryPrepareUnsupportedLegacyFileTransferDispatch(MsgType.FileTransferStart, source, env, out work);
    }

    private bool TryPrepareFileTransferChunkDispatch(string source, NknBridgeChannel channel, Envelope env, out InboundFileTransferDispatchWork work)
    {
        return TryPrepareUnsupportedLegacyFileTransferDispatch(MsgType.FileTransferChunk, source, env, out work, channel);
    }

    private bool TryPrepareFileTransferWindowUpdateDispatch(string source, Envelope env, out InboundFileTransferDispatchWork work)
    {
        return TryPrepareUnsupportedLegacyFileTransferDispatch(MsgType.FileTransferWindowUpdate, source, env, out work);
    }

    private bool TryPrepareFileTransferMissingRangeDispatch(string source, Envelope env, out InboundFileTransferDispatchWork work)
    {
        return TryPrepareUnsupportedLegacyFileTransferDispatch(MsgType.FileTransferMissingRange, source, env, out work);
    }

    private bool TryPrepareFileTransferPressureStateDispatch(string source, Envelope env, out InboundFileTransferDispatchWork work)
    {
        return TryPrepareUnsupportedLegacyFileTransferDispatch(MsgType.FileTransferPressureState, source, env, out work);
    }

    private bool TryPrepareUnsupportedLegacyFileTransferDispatch(
        MsgType messageType,
        string source,
        Envelope env,
        out InboundFileTransferDispatchWork work,
        NknBridgeChannel? channel = null)
    {
        work = default;
        if (!TryDecryptFileTransferPayload(source, env, messageType, out var securePayload, channel))
        {
            return false;
        }

        var messageTypeName = MapSecureFileTransferMessageType(messageType);
        var transferId = string.IsNullOrWhiteSpace(securePayload.Metadata.RequestId)
            ? null
            : securePayload.Metadata.RequestId.Trim();
        if (string.IsNullOrWhiteSpace(transferId))
        {
            NknRuntimeDiagnostics.SetLastError($"{messageTypeName}_secure_transfer_id_missing");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason($"{messageTypeName}_secure_transfer_id_missing");
            LocalOperationalLog.Warn(
                "SessionSecurity",
                $"event=filetransfer_message_rejected; message_type={messageTypeName}; reason=secure_transfer_id_missing; session_id={securePayload.Metadata.SessionId.Value}; source={source}; msg_id={env.MessageId}");
            Log($"FileTransfer secure envelope rejected (type={messageTypeName}, msg_id={env.MessageId}, reason=secure_transfer_id_missing)");
            return false;
        }

        if (!TryValidateFileTransferSecureMetadata(messageTypeName, securePayload.Metadata, transferId, env.MessageId) ||
            !TryValidateFileTransferMessageSession(messageTypeName, securePayload.Metadata.SessionId.Value, transferId, env.MessageId, source, channel))
        {
            return false;
        }

        if (!TryValidateUnsupportedLegacyFileTransferState(messageTypeName, messageType, transferId, env.MessageId, source))
        {
            return false;
        }

        NknRuntimeDiagnostics.SetLastEnvelopeDropReason("filetransfer_legacy_message_ignored");
        LocalOperationalLog.Warn(
            "SessionSecurity",
            $"event=filetransfer_legacy_message_ignored; transport=nkn; message_type={messageTypeName}; transfer_id={transferId}; source={source}; msg_id={env.MessageId}; reason=v4_only");
        return false;
    }

    private bool TryPrepareFileTransferCancelDispatch(string source, NknBridgeChannel channel, Envelope env, out InboundFileTransferDispatchWork work)
    {
        work = default;
        if (!TryDecryptFileTransferPayload(source, env, MsgType.FileTransferCancel, out var securePayload, channel))
        {
            return false;
        }

        if (!FileTransferPayloadCodec.TryDeserializeCancel(securePayload.Plaintext, out var message))
        {
            NknRuntimeDiagnostics.SetLastError("filetransfer_cancel_payload_invalid");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason("filetransfer_cancel_payload_invalid");
            Log($"FileTransferCancel payload invalid (msg_id={env.MessageId}, payload_len={env.Payload.Length})");
            return false;
        }

        if (!TryValidateFileTransferSecureMetadata("file_transfer_cancel", securePayload.Metadata, message.TransferId, env.MessageId) ||
            !TryValidateFileTransferMessageSession("file_transfer_cancel", message.SessionId, message.TransferId, env.MessageId, source, channel) ||
            !TryTrackReceivedFileOfferResponse(MsgType.FileTransferCancel, message.TransferId, env.MessageId, source, message.OfferInstanceId, out var serviceOfferId, message.SessionId))
        {
            return false;
        }
        message = message with { OfferInstanceId = serviceOfferId };

        work = CreateInboundFileTransferDispatchWork(
            MsgType.FileTransferCancel,
            message.TransferId,
            () =>
            {
                LogFileTransferEnvelopeEvent("received", MsgType.FileTransferCancel, message.TransferId, source);
                RecordTunaFallbackNknControlReceived(MsgType.FileTransferCancel, message.SessionId, env.Payload.Length);
                Log($"FileTransferCancel received (msg_id={env.MessageId}, transfer_id_len={message.TransferId.Length}, has_reason={message.Reason is not null})");
                FileTransferCancelReceived?.Invoke(this, new FileTransferCancelReceivedEventArgs(message, source));
            });
        return true;
    }

    private bool TryPrepareFileTransferErrorDispatch(string source, NknBridgeChannel channel, Envelope env, out InboundFileTransferDispatchWork work)
    {
        work = default;
        if (!TryDecryptFileTransferPayload(source, env, MsgType.FileTransferError, out var securePayload, channel))
        {
            return false;
        }

        if (!FileTransferPayloadCodec.TryDeserializeError(securePayload.Plaintext, out var message))
        {
            NknRuntimeDiagnostics.SetLastError("filetransfer_error_payload_invalid");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason("filetransfer_error_payload_invalid");
            Log($"FileTransferError payload invalid (msg_id={env.MessageId}, payload_len={env.Payload.Length})");
            return false;
        }

        if (!TryValidateFileTransferSecureMetadata("file_transfer_error", securePayload.Metadata, message.TransferId, env.MessageId) ||
            !TryValidateFileTransferMessageSession("file_transfer_error", message.SessionId, message.TransferId, env.MessageId, source, channel) ||
            !TryTrackReceivedFileOfferResponse(MsgType.FileTransferError, message.TransferId, env.MessageId, source,
                message.OfferInstanceId, out var serviceOfferId))
        {
            return false;
        }
        message = message with { OfferInstanceId = serviceOfferId };

        work = CreateInboundFileTransferDispatchWork(
            MsgType.FileTransferError,
            message.TransferId,
            () =>
            {
                LogFileTransferEnvelopeEvent("received", MsgType.FileTransferError, message.TransferId, source);
                RecordTunaFallbackNknControlReceived(MsgType.FileTransferError, message.SessionId, env.Payload.Length);
                Log($"FileTransferError received (msg_id={env.MessageId}, transfer_id_len={message.TransferId.Length}, error_code={message.ErrorCode})");
                FileTransferErrorReceived?.Invoke(this, new FileTransferErrorReceivedEventArgs(message, source));
            });
        return true;
    }

    private bool TryPrepareFileTransferCompleteDispatch(string source, NknBridgeChannel channel, Envelope env, out InboundFileTransferDispatchWork work)
    {
        work = default;
        if (!TryDecryptFileTransferPayload(source, env, MsgType.FileTransferComplete, out var securePayload, channel))
        {
            return false;
        }

        if (!FileTransferPayloadCodec.TryDeserializeComplete(securePayload.Plaintext, out var message))
        {
            NknRuntimeDiagnostics.SetLastError("filetransfer_complete_payload_invalid");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason("filetransfer_complete_payload_invalid");
            Log($"FileTransferComplete payload invalid (msg_id={env.MessageId}, payload_len={env.Payload.Length})");
            return false;
        }

        if (!TryValidateFileTransferSecureMetadata("file_transfer_complete", securePayload.Metadata, message.TransferId, env.MessageId) ||
            !TryValidateFileTransferMessageSession("file_transfer_complete", message.SessionId, message.TransferId, env.MessageId, source, channel) ||
            !TryTrackReceivedFileOfferResponse(MsgType.FileTransferComplete, message.TransferId, env.MessageId, source, message.OfferInstanceId, out var serviceOfferId))
        {
            return false;
        }

        message = message with { OfferInstanceId = serviceOfferId };
        work = CreateInboundFileTransferDispatchWork(
            MsgType.FileTransferComplete,
            message.TransferId,
            () =>
            {
                LogFileTransferEnvelopeEvent("received", MsgType.FileTransferComplete, message.TransferId, source);
                RecordTunaFallbackNknControlReceived(MsgType.FileTransferComplete, message.SessionId, env.Payload.Length);
                Log($"FileTransferComplete received (msg_id={env.MessageId}, transfer_id_len={message.TransferId.Length}, size_bytes={message.FileSizeBytes})");
                FileTransferCompleteReceived?.Invoke(this, new FileTransferCompleteReceivedEventArgs(message, source));
            });
        return true;
    }

    private bool TryPrepareFileTransferPauseControlDispatch(string source, NknBridgeChannel channel, Envelope env, out InboundFileTransferDispatchWork work)
    {
        work = default;
        if (!TryDecryptFileTransferPayload(source, env, MsgType.FileTransferPauseControl, out var securePayload, channel))
        {
            return false;
        }

        if (!FileTransferPayloadCodec.TryDeserializePauseControl(securePayload.Plaintext, out var message))
        {
            NknRuntimeDiagnostics.SetLastError("filetransfer_pause_control_payload_invalid");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason("filetransfer_pause_control_payload_invalid");
            Log($"FileTransferPauseControl payload invalid (msg_id={env.MessageId}, payload_len={env.Payload.Length})");
            return false;
        }

        if (!TryValidateFileTransferSecureMetadata("file_transfer_pause_control", securePayload.Metadata, message.TransferId, env.MessageId) ||
            !TryValidateFileTransferMessageSession("file_transfer_pause_control", message.SessionId, message.TransferId, env.MessageId, source, channel) ||
            !TryValidateFileTransferDispatchState("file_transfer_pause_control", MsgType.FileTransferPauseControl, message.TransferId, env.MessageId, source))
        {
            return false;
        }

        work = CreateInboundFileTransferDispatchWork(
            MsgType.FileTransferPauseControl,
            message.TransferId,
            () =>
            {
                LogFileTransferEnvelopeEvent("received", MsgType.FileTransferPauseControl, message.TransferId, source);
                RecordTunaFallbackNknControlReceived(MsgType.FileTransferPauseControl, message.SessionId, env.Payload.Length);
                FileTransferPauseControlReceived?.Invoke(this, new FileTransferPauseControlReceivedEventArgs(message, source));
            });
        return true;
    }

    private bool TryPrepareFileTransferHeartbeatDispatch(string source, Envelope env, out InboundFileTransferDispatchWork work)
    {
        work = default;
        if (!TryDecryptFileTransferPayload(source, env, MsgType.FileTransferHeartbeat, out var securePayload))
        {
            return false;
        }

        if (!FileTransferPayloadCodec.TryDeserializeHeartbeat(securePayload.Plaintext, out var message))
        {
            NknRuntimeDiagnostics.SetLastError("filetransfer_heartbeat_payload_invalid");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason("filetransfer_heartbeat_payload_invalid");
            Log($"FileTransferHeartbeat payload invalid (msg_id={env.MessageId}, payload_len={env.Payload.Length})");
            return false;
        }

        if (!TryValidateFileTransferSecureMetadata("file_transfer_heartbeat", securePayload.Metadata, message.TransferId, env.MessageId) ||
            !TryValidateFileTransferMessageSession("file_transfer_heartbeat", message.SessionId, message.TransferId, env.MessageId, source) ||
            !TryValidateFileTransferDispatchState("file_transfer_heartbeat", MsgType.FileTransferHeartbeat, message.TransferId, env.MessageId, source))
        {
            return false;
        }

        work = CreateInboundFileTransferDispatchWork(
            MsgType.FileTransferHeartbeat,
            message.TransferId,
            () =>
            {
                RecordTunaFallbackNknControlReceived(MsgType.FileTransferHeartbeat, message.SessionId, env.Payload.Length);
                FileTransferHeartbeatReceived?.Invoke(this, new FileTransferHeartbeatReceivedEventArgs(message, source));
            });
        return true;
    }

    private bool TryPrepareFileTransferTransportEpochDispatch(string source, NknBridgeChannel channel, Envelope env, out InboundFileTransferDispatchWork work)
    {
        work = default;
        if (!TryDecryptFileTransferPayload(source, env, MsgType.FileTransferTransportEpoch, out var securePayload, channel))
        {
            return false;
        }

        if (!FileTransferPayloadCodec.TryDeserializeTransportEpoch(securePayload.Plaintext, out var message))
        {
            NknRuntimeDiagnostics.SetLastError("filetransfer_transport_epoch_payload_invalid");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason("filetransfer_transport_epoch_payload_invalid");
            Log($"FileTransferTransportEpoch payload invalid (msg_id={env.MessageId}, payload_len={env.Payload.Length})");
            return false;
        }

        if (!TryValidateFileTransferSecureMetadata("file_transfer_transport_epoch", securePayload.Metadata, message.TransferId, env.MessageId) ||
            !TryValidateFileTransferMessageSession("file_transfer_transport_epoch", message.SessionId, message.TransferId, env.MessageId, source, channel) ||
            !TryValidateFileTransferDispatchState("file_transfer_transport_epoch", MsgType.FileTransferTransportEpoch, message.TransferId, env.MessageId, source))
        {
            return false;
        }

        work = CreateInboundFileTransferDispatchWork(
            MsgType.FileTransferTransportEpoch,
            message.TransferId,
            () =>
            {
                LogFileTransferEnvelopeEvent("received", MsgType.FileTransferTransportEpoch, message.TransferId, source);
                RecordTunaFallbackNknControlReceived(MsgType.FileTransferTransportEpoch, message.SessionId, env.Payload.Length);
                FileTransferTransportEpochReceived?.Invoke(this, new FileTransferTransportEpochReceivedEventArgs(message, source));
            });
        return true;
    }

    private bool TryPrepareFileTransferTransportProbeDispatch(string source, NknBridgeChannel channel, Envelope env, out InboundFileTransferDispatchWork work)
    {
        work = default;
        if (!TryDecryptFileTransferPayload(source, env, MsgType.FileTransferTransportProbe, out var securePayload, channel))
        {
            return false;
        }

        if (!FileTransferPayloadCodec.TryDeserializeTransportProbe(securePayload.Plaintext, out var message))
        {
            NknRuntimeDiagnostics.SetLastError("filetransfer_transport_probe_payload_invalid");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason("filetransfer_transport_probe_payload_invalid");
            Log($"FileTransferTransportProbe payload invalid (msg_id={env.MessageId}, payload_len={env.Payload.Length})");
            return false;
        }

        if (!TryValidateFileTransferSecureMetadata("file_transfer_transport_probe", securePayload.Metadata, message.TransferId, env.MessageId) ||
            !TryValidateFileTransferMessageSession("file_transfer_transport_probe", message.SessionId, message.TransferId, env.MessageId, source, channel) ||
            !TryValidateFileTransferDispatchState("file_transfer_transport_probe", MsgType.FileTransferTransportProbe, message.TransferId, env.MessageId, source))
        {
            return false;
        }

        work = CreateInboundFileTransferDispatchWork(
            MsgType.FileTransferTransportProbe,
            message.TransferId,
            () =>
            {
                LogFileTransferEnvelopeEvent("received", MsgType.FileTransferTransportProbe, message.TransferId, source);
                RecordTunaFallbackNknControlReceived(MsgType.FileTransferTransportProbe, message.SessionId, env.Payload.Length);
                FileTransferTransportProbeReceived?.Invoke(this, new FileTransferTransportProbeReceivedEventArgs(message, source));
            });
        return true;
    }

    private bool TryPrepareFileTransferRepairProofDispatch(string source, NknBridgeChannel channel, Envelope env, out InboundFileTransferDispatchWork work)
    {
        work = default;
        if (!TryDecryptFileTransferPayload(source, env, MsgType.FileTransferRepairProof, out var securePayload, channel))
        {
            return false;
        }

        if (!FileTransferPayloadCodec.TryDeserializeRepairProof(securePayload.Plaintext, out var message))
        {
            NknRuntimeDiagnostics.SetLastError("filetransfer_repair_proof_payload_invalid");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason("filetransfer_repair_proof_payload_invalid");
            Log($"FileTransferRepairProof payload invalid (msg_id={env.MessageId}, payload_len={env.Payload.Length})");
            return false;
        }

        if (!TryValidateFileTransferSecureMetadata("file_transfer_repair_proof", securePayload.Metadata, message.TransferId, env.MessageId) ||
            !TryValidateFileTransferMessageSession("file_transfer_repair_proof", message.SessionId, message.TransferId, env.MessageId, source, channel) ||
            !TryValidateFileTransferDispatchState("file_transfer_repair_proof", MsgType.FileTransferRepairProof, message.TransferId, env.MessageId, source))
        {
            return false;
        }

        work = CreateInboundFileTransferDispatchWork(
            MsgType.FileTransferRepairProof,
            message.TransferId,
            () =>
            {
                LogFileTransferEnvelopeEvent("received", MsgType.FileTransferRepairProof, message.TransferId, source);
                RecordTunaFallbackNknControlReceived(MsgType.FileTransferRepairProof, message.SessionId, env.Payload.Length);
                FileTransferRepairProofReceived?.Invoke(this, new FileTransferRepairProofReceivedEventArgs(message, source));
            });
        return true;
    }

    private bool TryPrepareFileTransferSessionOpenDispatch(string source, Envelope env, out InboundFileTransferDispatchWork work)
    {
        work = default;
        if (!TryDecryptFileTransferPayload(source, env, MsgType.FileTransferSessionOpen, out var securePayload))
        {
            return false;
        }

        if (!FileTransferPayloadCodec.TryDeserializeSessionOpen(securePayload.Plaintext, out var message))
        {
            NknRuntimeDiagnostics.SetLastError("filetransfer_session_open_payload_invalid");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason("filetransfer_session_open_payload_invalid");
            Log($"FileTransferSessionOpen payload invalid (msg_id={env.MessageId}, payload_len={env.Payload.Length})");
            return false;
        }

        if (!TryValidateFileTransferSecureMetadata("file_transfer_session_open", securePayload.Metadata, message.TransferId, env.MessageId) ||
            !TryValidateFileTransferMessageSession("file_transfer_session_open", message.SessionId, message.TransferId, env.MessageId, source))
        {
            return false;
        }

        if (!TryValidateFileTransferDispatchState(
                "file_transfer_session_open",
                MsgType.FileTransferSessionOpen,
                message.TransferId,
                env.MessageId,
                source))
        {
            return false;
        }

        work = CreateInboundFileTransferDispatchWork(
            MsgType.FileTransferSessionOpen,
            message.TransferId,
            () =>
            {
                LogFileTransferEnvelopeEvent("received", MsgType.FileTransferSessionOpen, message.TransferId, source);
                ObserveFileTransferRouteHintEvidence(
                    message.TransferId,
                    message.FileTransferRoute,
                    message.ProtocolVersion,
                    "receive_session_open");
                FileTransferSessionOpenReceived?.Invoke(this, new FileTransferSessionOpenReceivedEventArgs(message, source));
            });
        return true;
    }

    private bool TryPrepareFileTransferDataFrameDispatch(string source, NknBridgeChannel channel, Envelope env, out InboundFileTransferDispatchWork work)
    {
        work = default;
        var dispatchGeneration = Volatile.Read(ref inboundFileTransferDispatchGeneration);
        if (!TryDecryptFileTransferPayloadWithEvidence(source, env, MsgType.FileTransferDataFrame,
                out var securePayload, out var securityEvidence, channel))
        {
            return false;
        }

        if (!TryDeserializeFileTransferDataFrameFromWire(securePayload.Plaintext, out var frame) || frame is null)
        {
            NknRuntimeDiagnostics.SetLastError("filetransfer_data_frame_payload_invalid");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason("filetransfer_data_frame_payload_invalid");
            Log($"FileTransferDataFrame payload invalid (msg_id={env.MessageId}, payload_len={env.Payload.Length})");
            LocalOperationalLog.Warn(
                "SessionSecurity",
                $"event=filetransfer_data_frame_decode_failed; transport=nkn; transfer_id=(unknown); session_id={securePayload.Metadata.SessionId.Value}; message_id={env.MessageId}");
            return false;
        }

        if (!FileTransferProtocol.IsV6DataFrame(frame) &&
            !FileTransferProtocol.IsV4DataFrame(frame))
        {
            NknRuntimeDiagnostics.SetLastError("file_transfer_data_frame_protocol_not_supported");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason("file_transfer_data_frame_protocol_not_supported");
            LocalOperationalLog.Warn(
                "SessionSecurity",
                $"event=filetransfer_message_rejected; message_type=file_transfer_data_frame; reason=protocol_not_supported; session_id={frame.SessionId}; transfer_id={frame.TransferId}; source={source ?? "(none)"}; msg_id={env.MessageId}; frame_type={frame.Type}");
            Log($"FileTransfer message rejected (type=file_transfer_data_frame, msg_id={env.MessageId}, reason=protocol_not_supported, transfer_id={frame.TransferId})");
            return false;
        }

        if (!TryValidateFileTransferSecureMetadata("file_transfer_data_frame", securePayload.Metadata, frame.TransferId, env.MessageId) ||
            !TryValidateFileTransferMessageSession("file_transfer_data_frame", frame.SessionId, frame.TransferId, env.MessageId, source, channel))
        {
            return false;
        }

        var receivedTransportKind = ResolveInboundFileTransferDataFrameTransportKind(channel);
        var envelopeEvidence = CreateFileTransferDataPathEnvelopeEvidence(
            env.MessageId, frame.SessionId, frame.TransferId) with { SecurityEvidence = securityEvidence };
        return TryPrepareAuthenticatedFileTransferDataFrameDispatch(source, channel, env, frame,
            receivedTransportKind, envelopeEvidence, dispatchGeneration, out work);
    }

    private bool TryPrepareAuthenticatedFileTransferDataFrameDispatch(
        string source, NknBridgeChannel channel, Envelope env, FileTransferDataFrame frame,
        FileTransferTransportKind receivedTransportKind, FileTransferDataPathEnvelopeEvidence envelopeEvidence,
        long dispatchGeneration, out InboundFileTransferDispatchWork work)
    {
        work = default;
        TransportFileTransferDataSession? completionChannel = null;
        var yieldEvidence = CaptureYieldEvidence(frame, envelopeEvidence,
            channel == NknBridgeChannel.Bulk ? "bulk" : "control");
        // Bind and use share accelerationGate; publication capture and use share
        // gate. No service callback runs under either transport lock.
        lock (gate)
        lock (accelerationGate)
        {
            if (disposed || dispatchGeneration != Volatile.Read(ref inboundFileTransferDispatchGeneration))
                return false;
            if (GetInboundPayloadCutoverPauseUnsafe(frame) is { } binding)
            {
                work = CreateInboundFileTransferDispatchWork(MsgType.FileTransferDataFrame, frame.TransferId,
                    () => _ = ResumeInboundPayloadAfterCutoverAsync(binding, dispatchGeneration, () =>
                    {
                        // Authentication/replay tracking has already succeeded.
                        // Do not decrypt this envelope a second time.
                        if (TryPrepareAuthenticatedFileTransferDataFrameDispatch(source, channel, env, frame,
                                receivedTransportKind, envelopeEvidence, dispatchGeneration, out var resumed))
                            resumed.Dispatch();
                    }), usesDedicatedChunkDispatch: true);
                return true;
            }
            if (ShouldRejectFileTransferPayloadReceive(frame, channel, receivedTransportKind, envelopeEvidence))
                return false;
            if (frame is FileTransferCompleteFrameV4)
                fileTransferDataSessions.TryGetValue(frame.TransferId, out completionChannel);
        }

        Guid? terminalOfferId = null;
        string failureReason;
        bool tracked;
        if (frame is FileTransferCancelFrameV4 or FileTransferErrorFrameV4)
        {
            lock (controlSecureStateGate)
            {
                if (fileTransferStates.TryGetValue(frame.TransferId, out var owner)) terminalOfferId = owner.ServiceOfferId;
                tracked = TryValidateAndTrackFileTransferDataFrame(frame, inbound: true, applyStateChange: true, out failureReason);
            }
        }
        else if (frame is FileTransferCompleteFrameV4 completion)
            tracked = TryTrackOwnedBinaryCompletion(completion, completionChannel, enqueue: null, out failureReason);
        else
            tracked = TryValidateAndTrackFileTransferDataFrame(frame, inbound: true, applyStateChange: true, out failureReason);
        if (!tracked)
        {
            if (ShouldEchoCancelForLateFileTransferDataFrame(frame, failureReason))
            {
                ScheduleFileTransferCancelEcho(frame, source, channel, failureReason);
            }

            if (ShouldEchoCompleteForLateFileTransferDataFrame(frame, failureReason))
            {
                ScheduleFileTransferCompleteEcho(frame, source, channel, failureReason);
            }

            if (IsBenignLateFileTransferDataFrameRejection(frame, failureReason))
            {
                LocalOperationalLog.Info(
                    "SessionSecurity",
                    $"event=filetransfer_data_frame_ignored; transport=nkn; transfer_id={frame.TransferId}; session_id={frame.SessionId}; frame_type={frame.Type}; chunk_index={GetFileTransferDataFrameChunkIndex(frame)}; reason={failureReason}; source={source ?? "(none)"}; msg_id={env.MessageId}");
                Log($"FileTransfer data frame ignored (frame_type={frame.Type}, msg_id={env.MessageId}, reason={failureReason}, transfer_id={frame.TransferId})");
                return false;
            }

            NknRuntimeDiagnostics.SetLastError($"file_transfer_data_frame_{failureReason}");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason($"file_transfer_data_frame_{failureReason}");
            LocalOperationalLog.Warn(
                "SessionSecurity",
                $"event=filetransfer_message_rejected; message_type=file_transfer_data_frame; reason={failureReason}; session_id={frame.SessionId}; transfer_id={frame.TransferId}; source={source ?? "(none)"}; msg_id={env.MessageId}");
            Log($"FileTransfer message rejected (type=file_transfer_data_frame, msg_id={env.MessageId}, reason={failureReason}, transfer_id={frame.TransferId})");
            return false;
        }

        if (completionChannel is null && !IsBootstrapEvidenceOnlyDataFrame(frame))
        {
            ObserveFileTransferReceiveRecoveryProof(
                frame.SessionId,
                frame.TransferId,
                "file_transfer_data_frame",
                MapBridgeChannel(channel));
        }

        if (frame is FileTransferCancelFrameV4 cancelFrame)
        {
            work = CreateInboundFileTransferDispatchWork(
                MsgType.FileTransferCancel,
                frame.TransferId,
                () =>
                {
                    LocalOperationalLog.Info(
                        "SessionSecurity",
                        $"event=filetransfer_v4_cancel_frame_received; transport=nkn; transfer_id={frame.TransferId}; session_id={frame.SessionId}; source={source}; msg_id={env.MessageId}; lane={MapBridgeChannel(channel)}");
                    LogFileTransferEnvelopeEvent("received", MsgType.FileTransferDataFrame, frame.TransferId, source);
                    FileTransferCancelReceived?.Invoke(
                        this,
                        new FileTransferCancelReceivedEventArgs(
                            new FileTransferCancelV1
                            {
                                SessionId = cancelFrame.SessionId,
                                TransferId = cancelFrame.TransferId,
                                OfferInstanceId = terminalOfferId,
                                Reason = cancelFrame.Reason,
                            },
                            source));
                });
            return true;
        }

        if (frame is FileTransferErrorFrameV4 errorFrame)
        {
            work = CreateInboundFileTransferDispatchWork(
                MsgType.FileTransferError,
                frame.TransferId,
                () =>
                {
                    LocalOperationalLog.Info(
                        "SessionSecurity",
                        $"event=filetransfer_v4_error_frame_received; transport=nkn; transfer_id={frame.TransferId}; session_id={frame.SessionId}; source={source}; msg_id={env.MessageId}; lane={MapBridgeChannel(channel)}; error_code={errorFrame.ErrorCode ?? "(none)"}");
                    LogFileTransferEnvelopeEvent("received", MsgType.FileTransferDataFrame, frame.TransferId, source);
                    FileTransferErrorReceived?.Invoke(
                        this,
                        new FileTransferErrorReceivedEventArgs(
                            new FileTransferErrorV1
                            {
                                SessionId = errorFrame.SessionId,
                                TransferId = errorFrame.TransferId,
                                OfferInstanceId = terminalOfferId,
                                ErrorCode = errorFrame.ErrorCode ?? "remote_error",
                                Message = errorFrame.Message,
                            },
                            source));
                });
            return true;
        }

        var effectiveTransport = FormatFileTransferTransportKindForLog(receivedTransportKind);
        var usesDedicatedChunkDispatch = ShouldUseDedicatedChunkDispatchForFileTransferDataFrame(frame);
        void DispatchFrame()
        {
            bool hasRouteAuthority;
            FileTransferRouteHint routeHint;
            FileTransferRoutePublicationEvidence? publication;
            lock (gate)
            lock (accelerationGate)
            {
                if (disposed || dispatchGeneration != Volatile.Read(ref inboundFileTransferDispatchGeneration))
                    return;
                if (completionChannel is not null &&
                    (!fileTransferDataSessions.TryGetValue(frame.TransferId, out var currentChannel) ||
                     !ReferenceEquals(currentChannel, completionChannel) || completionChannel.IsDisposed))
                    return;
                if (GetInboundPayloadCutoverPauseUnsafe(frame) is { } binding)
                {
                    _ = ResumeInboundPayloadAfterCutoverAsync(binding, dispatchGeneration, DispatchFrame);
                    return;
                }
                // A queued frame may outlive its ingress publication. Use the
                // same dispatch-time capture for the guard and its diagnostics.
                hasRouteAuthority = TryGetFileTransferDataPathRouteAuthorityWithEvidence(
                    frame.SessionId, frame.TransferId, FileTransferDirection.Inbound, out routeHint, out publication);
                if (hasRouteAuthority && ShouldRejectFileTransferPayloadReceiveWithAuthority(
                        frame, channel, receivedTransportKind, envelopeEvidence, routeHint, publication))
                {
                    return;
                }

                var dispatchEvidence = envelopeEvidence with
                {
                    PublicationUse = publication is null ? null : new(publication, FileTransferPublicationUseKind.ReceiveDispatch),
                };
                LogFileTransferDataPathReceiveResult(
                    frame, channel, receivedTransportKind, dispatchEvidence,
                    "dispatch_entered", hasRouteAuthority, routeHint);
            }
            if (frame is FileTransferCompleteFrameV4 completion)
            {
                if (completionChannel is null || !completionChannel.TryDeliverOwnedCompletion(completion, channel, receivedTransportKind)) return;
                ObserveFileTransferReceiveRecoveryProof(frame.SessionId, frame.TransferId, "file_transfer_data_frame", MapBridgeChannel(channel));
            }
            if (receivedTransportKind != FileTransferTransportKind.Tuna && !IsBootstrapEvidenceOnlyDataFrame(frame))
            {
                RecordTunaFallbackFileTransferDataFrameReceived(frame, channel, env.Payload.Length, frame.SessionId);
            }
            yieldEvidence?.WriteCopy("receive_dispatch", yieldEvidence.First);
            if (completionChannel is null)
                DeliverFileTransferDataFrame(frame, channel, receivedTransportKind, source, yieldEvidence);
            LogFileTransferEnvelopeEvent("received", MsgType.FileTransferDataFrame, frame.TransferId, source, effectiveTransport);
        }
        work = CreateInboundFileTransferDispatchWork(MsgType.FileTransferDataFrame, frame.TransferId,
            DispatchFrame, usesDedicatedChunkDispatch);
        return true;
    }

    // Binary completions have no offer nonce. Validate at ingress, but retire the offer
    // only when its own queue accepts the receipt, under the same ownership lock.
    private bool TryTrackOwnedBinaryCompletion(FileTransferCompleteFrameV4 frame,
        TransportFileTransferDataSession? channel, Func<bool>? enqueue, out string reason)
    {
        lock (controlSecureStateGate)
        {
            if (!fileTransferStates.TryGetValue(frame.TransferId, out var state))
            {
                reason = IsRecentTerminalFileTransferLocked(frame.TransferId, out var phase) && phase == FileTransferTransportPhase.Completed
                    ? "transfer_already_terminal" : "completion_channel_not_current";
                return false;
            }
            if (channel?.OfferOwner is not { } owner || channel.IsDisposed || channel.SessionId != frame.SessionId ||
                !ReferenceEquals(state.OfferLifetime, owner))
            {
                reason = "completion_channel_not_current";
                return false;
            }
            if (!TryGetNextFileTransferDataFrameState(frame, frame.TransferId, inbound: true, out var nextState, out reason))
                return false;
            if (enqueue is null) return true;
            if (!enqueue())
            {
                reason = "completion_enqueue_rejected";
                return false;
            }
            CommitFileTransferStateLocked(frame.TransferId, nextState, new FileTransferContentTerminalCapture(channel));
            return true;
        }
    }

    private static FileTransferTransportKind ResolveInboundFileTransferDataFrameTransportKind(NknBridgeChannel channel)
    {
        if (handlingTunaAcceleratedInboundMessage &&
            channel == NknBridgeChannel.Bulk)
        {
            return FileTransferTransportKind.Tuna;
        }

        return channel switch
        {
            NknBridgeChannel.Bulk => FileTransferTransportKind.RegularNkn,
            NknBridgeChannel.Control => FileTransferTransportKind.RegularNkn,
            _ => FileTransferTransportKind.Unknown,
        };
    }

    private static InboundFileTransferDispatchWork CreateInboundFileTransferDispatchWork(
        MsgType messageType,
        string transferId,
        Action dispatch,
        bool? usesDedicatedChunkDispatch = null)
    {
        var blocksChunkDispatch = messageType is MsgType.FileTransferOffer
            or MsgType.FileTransferAccept
            or MsgType.FileTransferDecline
            or MsgType.FileTransferStart
            or MsgType.FileTransferSessionOpen
            or MsgType.FileTransferCancel
            or MsgType.FileTransferError
            or MsgType.FileTransferComplete
            or MsgType.FileTransferPauseControl
            or MsgType.FileTransferTransportEpoch
            or MsgType.FileTransferTransportProbe
            or MsgType.FileTransferRepairProof;
        var defaultUsesDedicatedChunkDispatch = messageType is MsgType.FileTransferChunk or MsgType.FileTransferDataFrame;
        return new InboundFileTransferDispatchWork(
            Generation: 0,
            Order: 0,
            Type: messageType,
            TransferId: transferId,
            UsesDedicatedChunkDispatch: usesDedicatedChunkDispatch ?? defaultUsesDedicatedChunkDispatch,
            BlocksChunkDispatch: blocksChunkDispatch,
            Dispatch: dispatch,
            LifecycleCompletion: blocksChunkDispatch
                ? new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)
                : null);
    }

    private bool TryTrackReceivedFileOfferResponse(MsgType type, string transferId, string messageId, string source,
        Guid? wireOfferId, out Guid? serviceOfferId, string? cancelSessionId = null, FileTransferAcceptV1? accept = null)
    {
        serviceOfferId = null;
        lock (controlSecureStateGate)
        {
            // The receiver already declined. A matching authenticated Cancel only revokes unsent replies.
            if (type == MsgType.FileTransferCancel && fileTransferTerminalTombstones.TryGetValue(transferId, out var declined) &&
                declined is { Phase: FileTransferTransportPhase.Declined, DeclineMessage: { } decision } &&
                decision.SessionId == cancelSessionId && decision.OfferInstanceId == wireOfferId &&
                (wireOfferId.HasValue || !declined.Owner.RequireOfferId) && IsRecentTerminalFileTransferLocked(transferId, out _))
            {
                fileTransferTerminalTombstones[transferId] = declined with { DeclineSendSuppressed = true };
                return false; // Do not dispatch another terminal event or change the original decision.
            }
            if (fileTransferStates.TryGetValue(transferId, out var owner) ||
                type == MsgType.FileTransferCancel && fileTransferTerminalTombstones.TryGetValue(transferId, out var tombstone) &&
                (owner = tombstone.Owner).Phase == FileTransferTransportPhase.Canceled)
            {
                if ((type is MsgType.FileTransferAccept or MsgType.FileTransferDecline && !owner.InitiatedLocally) ||
                    (wireOfferId.HasValue ? owner.WireOfferId != wireOfferId : owner.RequireOfferId))
                    return false;
                // An offer retry can cross the first Accept. Compare the entire decision before translating the wire ID.
                if (type == MsgType.FileTransferAccept && wireOfferId.HasValue && accept is not null &&
                    owner.Phase is FileTransferTransportPhase.Accepted or FileTransferTransportPhase.Started or FileTransferTransportPhase.Transferring &&
                    owner.RecordedAccept == accept)
                {
                    LocalOperationalLog.Info("SessionSecurity",
                        $"event=filetransfer_message_ignored; message_type=file_transfer_accept; reason=duplicate_accept; transfer_id={transferId}; source={source}; msg_id={messageId}");
                    return false;
                }
                serviceOfferId = owner.ServiceOfferId;
            }
            return TryValidateFileTransferDispatchState(MapSecureFileTransferMessageType(type), type, transferId, messageId, source, inboundAccept: accept);
        }
    }

    private bool TryValidateFileTransferDispatchState(
        string messageType,
        MsgType transportMessageType,
        string transferId,
        string messageId,
        string? source,
        FileTransferOfferV2? inboundOffer = null,
        FileTransferAcceptV1? inboundAccept = null)
    {
        if (TryTrackFileTransferMessage(transportMessageType, transferId, inbound: true, applyStateChange: true,
                out var failureReason, terminalContentOwner: null, inboundOffer, inboundAccept))
        {
            return true;
        }

        if (IsBenignLateFileTransferControlRejection(transportMessageType, failureReason))
        {
            LocalOperationalLog.Info(
                "SessionSecurity",
                $"event=filetransfer_message_ignored; message_type={messageType}; reason={failureReason}; transfer_id={transferId}; source={source ?? "(none)"}; msg_id={messageId}");
            Log($"FileTransfer message ignored (type={messageType}, msg_id={messageId}, reason={failureReason}, transfer_id={transferId})");
            return false;
        }

        NknRuntimeDiagnostics.SetLastError($"{messageType}_{failureReason}");
        NknRuntimeDiagnostics.SetLastEnvelopeDropReason($"{messageType}_{failureReason}");
        LocalOperationalLog.Warn(
            "SessionSecurity",
            $"event=filetransfer_message_rejected; message_type={messageType}; reason={failureReason}; transfer_id={transferId}; source={source ?? "(none)"}; msg_id={messageId}");
        Log($"FileTransfer message rejected (type={messageType}, msg_id={messageId}, reason={failureReason}, transfer_id={transferId})");
        return false;
    }

    private bool TryValidateUnsupportedLegacyFileTransferState(
        string messageType,
        MsgType transportMessageType,
        string transferId,
        string messageId,
        string? source)
    {
        if (TryValidateAndTrackFileTransferMessage(transportMessageType, transferId, inbound: true, applyStateChange: false, out var failureReason))
        {
            return true;
        }

        NknRuntimeDiagnostics.SetLastError($"{messageType}_{failureReason}");
        NknRuntimeDiagnostics.SetLastEnvelopeDropReason($"{messageType}_{failureReason}");
        LocalOperationalLog.Warn(
            "SessionSecurity",
            $"event=filetransfer_message_rejected; message_type={messageType}; reason={failureReason}; transfer_id={transferId}; source={source ?? "(none)"}; msg_id={messageId}");
        Log($"FileTransfer legacy message rejected (type={messageType}, msg_id={messageId}, reason={failureReason}, transfer_id={transferId})");
        return false;
    }

    private bool TryValidateKnownInboundFileTransferDataPath(
        string messageType,
        string transferId,
        string messageId,
        string? source)
    {
        var normalizedTransferId = NormalizeRequiredFileTransferId(transferId);

        lock (controlSecureStateGate)
        {
            if (fileTransferStates.TryGetValue(normalizedTransferId, out var currentState) &&
                !currentState.IsTerminal)
            {
                return true;
            }
        }

        LocalOperationalLog.Warn(
            "SessionSecurity",
            $"event=filetransfer_message_rejected; message_type={messageType}; reason=unknown_transfer_id; session_id={CurrentSessionSecurityState.SessionId?.Value ?? "(none)"}; transfer_id={normalizedTransferId}; source={source ?? "(none)"}");
        Log($"FileTransfer message rejected (type={messageType}, msg_id={messageId}, reason=unknown_transfer_id, transfer_id={normalizedTransferId})");
        return false;
    }

    private static bool IsBenignLateFileTransferControlRejection(MsgType transportMessageType, string failureReason)
        => (failureReason is "unknown_transfer_id" or "transfer_already_terminal") &&
           transportMessageType is MsgType.FileTransferWindowUpdate
               or MsgType.FileTransferMissingRange
               or MsgType.FileTransferPressureState
               or MsgType.FileTransferPauseControl
               or MsgType.FileTransferHeartbeat
               or MsgType.FileTransferCancel
               or MsgType.FileTransferError
               or MsgType.FileTransferComplete
               or MsgType.FileTransferTransportEpoch
               or MsgType.FileTransferTransportProbe
               or MsgType.FileTransferRepairProof;

    private static bool IsBenignLateFileTransferDataFrameRejection(FileTransferDataFrame frame, string failureReason)
        => ((failureReason is "unknown_transfer_id" or "transfer_already_terminal") &&
            (IsReceiverFeedbackDataFrame(frame) || IsV6RecoveryControlDataFrame(frame) || IsTerminalDataFrame(frame) || frame is FileTransferPauseControlFrameV4)) ||
           failureReason == "post_terminal_late_frame_canceled" ||
           (failureReason == "post_completion_late_sender_frame" && IsSenderDataFrame(frame)) ||
           (failureReason == "transfer_already_terminal" && IsSenderDataFrame(frame));

    private void HandleControlRequest(string source, Envelope env)
    {
        if (!TryDecryptControlPayload(source, env, MsgType.ControlRequest, out var securePayload))
        {
            return;
        }

        if (!RemoteControlPayloadCodec.TryDeserializeControlRequest(securePayload.Plaintext, out var request))
        {
            NknRuntimeDiagnostics.SetLastError("controlrequest_payload_invalid");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason("controlrequest_payload_invalid");
            Log($"ControlRequest payload invalid (msg_id={env.MessageId}, payload_len={env.Payload.Length})");
            return;
        }

        if (!TryValidateControlSecureMetadata("control_request", securePayload.Metadata, request.RequestId, env.MessageId))
        {
            return;
        }

        if (!TryValidateControlMessageSession(
                "control_request",
                request.SessionId,
                env.MessageId,
                request.RequestId,
                source,
                allowBulkPeerSource: true))
        {
            return;
        }

        var canonicalSource = CanonicalizeRemoteControlLifecycleSource(source);
        transportRemoteControlState = TransportRemoteControlCoordinator.Apply(
            transportRemoteControlState,
            new TransportRemoteControlEvent(
                TransportRemoteControlEventKind.ControlRequestReceived,
                request.RequestId,
                canonicalSource,
                Decision: null));
        Log($"ControlRequest received (msg_id={env.MessageId}, request_id_len={request.RequestId.Length}, has_reason={request.Reason is not null})");
        RemoteControlRequestReceived?.Invoke(this, new RemoteControlRequestReceivedEventArgs(request, canonicalSource));
    }

    private void HandleControlResponse(string source, Envelope env)
    {
        if (!TryDecryptControlPayload(source, env, MsgType.ControlResponse, out var securePayload))
        {
            return;
        }

        if (!RemoteControlPayloadCodec.TryDeserializeControlResponse(securePayload.Plaintext, out var response))
        {
            NknRuntimeDiagnostics.SetLastError("controlresponse_payload_invalid");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason("controlresponse_payload_invalid");
            Log($"ControlResponse payload invalid (msg_id={env.MessageId}, payload_len={env.Payload.Length})");
            return;
        }

        if (!TryValidateControlSecureMetadata("control_response", securePayload.Metadata, response.RequestId, env.MessageId))
        {
            return;
        }

        if (!TryValidateControlMessageSession(
                "control_response",
                response.SessionId,
                env.MessageId,
                response.RequestId,
                source,
                allowBulkPeerSource: true))
        {
            return;
        }

        var canonicalSource = CanonicalizeRemoteControlLifecycleSource(source);
        transportRemoteControlState = TransportRemoteControlCoordinator.Apply(
            transportRemoteControlState,
            new TransportRemoteControlEvent(
                TransportRemoteControlEventKind.ControlResponseReceived,
                response.RequestId,
                canonicalSource,
                response.Decision));
        Log($"ControlResponse received (msg_id={env.MessageId}, request_id_len={response.RequestId.Length}, decision={response.Decision})");
        RemoteControlResponseReceived?.Invoke(this, new RemoteControlResponseReceivedEventArgs(response, canonicalSource));
    }

    private void HandleControlStart(string source, Envelope env)
    {
        if (!TryDecryptControlPayload(source, env, MsgType.ControlStart, out var securePayload))
        {
            return;
        }

        if (!RemoteControlPayloadCodec.TryDeserializeControlStart(securePayload.Plaintext, out var start))
        {
            NknRuntimeDiagnostics.SetLastError("controlstart_payload_invalid");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason("controlstart_payload_invalid");
            Log($"ControlStart payload invalid (msg_id={env.MessageId}, payload_len={env.Payload.Length})");
            return;
        }

        if (!TryValidateControlSecureMetadata("control_start", securePayload.Metadata, start.RequestId, env.MessageId))
        {
            return;
        }

        if (!TryValidateControlMessageSession(
                "control_start",
                start.SessionId,
                env.MessageId,
                start.RequestId,
                source,
                allowBulkPeerSource: true))
        {
            return;
        }

        var canonicalSource = CanonicalizeRemoteControlLifecycleSource(source);
        transportRemoteControlState = TransportRemoteControlCoordinator.Apply(
            transportRemoteControlState,
            new TransportRemoteControlEvent(
                TransportRemoteControlEventKind.ControlStartReceived,
                start.RequestId,
                canonicalSource,
                Decision: null));
        Log($"ControlStart received (msg_id={env.MessageId}, request_id_len={start.RequestId.Length}, has_token={start.ConsentToken is not null})");
        RemoteControlStartReceived?.Invoke(this, new RemoteControlStartReceivedEventArgs(start, canonicalSource));
    }

    private void HandleControlStop(string source, Envelope env)
    {
        if (!TryDecryptControlPayload(source, env, MsgType.ControlStop, out var securePayload))
        {
            return;
        }

        if (!RemoteControlPayloadCodec.TryDeserializeControlStop(securePayload.Plaintext, out var stop))
        {
            NknRuntimeDiagnostics.SetLastError("controlstop_payload_invalid");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason("controlstop_payload_invalid");
            Log($"ControlStop payload invalid (msg_id={env.MessageId}, payload_len={env.Payload.Length})");
            return;
        }

        if (!TryValidateControlSecureMetadata("control_stop", securePayload.Metadata, stop.RequestId, env.MessageId))
        {
            return;
        }

        if (!TryValidateControlMessageSession(
                "control_stop",
                stop.SessionId,
                env.MessageId,
                stop.RequestId,
                source,
                allowBulkPeerSource: true))
        {
            return;
        }

        var canonicalSource = CanonicalizeRemoteControlLifecycleSource(source);
        transportRemoteControlState = TransportRemoteControlCoordinator.Apply(
            transportRemoteControlState,
            new TransportRemoteControlEvent(
                TransportRemoteControlEventKind.ControlStopReceived,
                stop.RequestId,
                canonicalSource,
                Decision: null));
        Log($"ControlStop received (msg_id={env.MessageId}, request_id_len={stop.RequestId.Length}, has_reason={stop.Reason is not null})");
        RemoteControlStopReceived?.Invoke(this, new RemoteControlStopReceivedEventArgs(stop, canonicalSource));
    }

    private void HandleControlInput(string source, Envelope env)
    {
        if (!TryDecryptControlPayload(source, env, MsgType.ControlInput, out var securePayload))
        {
            return;
        }

        if (!RemoteControlPayloadCodec.TryDeserializeControlInput(securePayload.Plaintext, out var input))
        {
            NknRuntimeDiagnostics.SetLastError("controlinput_payload_invalid");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason("controlinput_payload_invalid");
            Log($"ControlInput payload invalid (msg_id={env.MessageId}, payload_len={env.Payload.Length})");
            return;
        }

        if (!TryValidateControlSecureMetadata("control_input", securePayload.Metadata, input.RequestId, env.MessageId))
        {
            return;
        }

        if (!TryValidateControlMessageSession(
                "control_input",
                input.SessionId,
                env.MessageId,
                input.RequestId,
                source))
        {
            return;
        }

        LogControlInputReceived(env, input);
        RemoteControlInputReceived?.Invoke(this, new RemoteControlInputReceivedEventArgs(input, source));
    }

    private void HandleControlAck(string source, Envelope env)
    {
        if (!TryDecryptControlPayload(source, env, MsgType.ControlAck, out var securePayload))
        {
            return;
        }

        if (!RemoteControlPayloadCodec.TryDeserializeControlAck(securePayload.Plaintext, out var ack))
        {
            NknRuntimeDiagnostics.SetLastError("controlack_payload_invalid");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason("controlack_payload_invalid");
            Log($"ControlAck payload invalid (msg_id={env.MessageId}, payload_len={env.Payload.Length})");
            return;
        }

        if (!TryValidateControlSecureMetadata("control_ack", securePayload.Metadata, ack.RequestId, env.MessageId))
        {
            return;
        }

        if (!TryValidateControlMessageSession(
                "control_ack",
                ack.SessionId,
                env.MessageId,
                ack.RequestId,
                source))
        {
            return;
        }

        Log($"ControlAck received (msg_id={env.MessageId}, request_id_len={ack.RequestId.Length}, ack_seq={ack.AckSeq})");
        RemoteControlAckReceived?.Invoke(this, new RemoteControlAckReceivedEventArgs(ack, source));
    }

    private void HandleControlStateSnapshot(string source, Envelope env)
    {
        if (!TryDecryptControlPayload(source, env, MsgType.ControlStateSnapshot, out var securePayload))
        {
            return;
        }

        if (!RemoteControlPayloadCodec.TryDeserializeControlStateSnapshot(securePayload.Plaintext, out var snapshot))
        {
            NknRuntimeDiagnostics.SetLastError("controlstatesnapshot_payload_invalid");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason("controlstatesnapshot_payload_invalid");
            Log($"ControlStateSnapshot payload invalid (msg_id={env.MessageId}, payload_len={env.Payload.Length})");
            return;
        }

        if (!TryValidateControlSecureMetadata("control_state_snapshot", securePayload.Metadata, snapshot.RequestId, env.MessageId))
        {
            return;
        }

        if (!TryValidateControlMessageSession(
                "control_state_snapshot",
                snapshot.SessionId,
                env.MessageId,
                snapshot.RequestId,
                source))
        {
            return;
        }

        Log($"ControlStateSnapshot received (msg_id={env.MessageId}, request_id_len={snapshot.RequestId.Length}, seq={snapshot.Seq}, buttons_mask={snapshot.MouseButtonsMask}, modifiers_mask={snapshot.ModifiersMask})");
        RemoteControlStateSnapshotReceived?.Invoke(this, new RemoteControlStateSnapshotReceivedEventArgs(snapshot, source));
    }

    private void LogControlInputReceived(Envelope env, ControlInputMessageV1 input)
    {
        var nowTicks = Stopwatch.GetTimestamp();
        var shouldLogInput = false;
        var suppressedCountToReport = 0;

        lock (controlInputReceiveLogGate)
        {
            if (controlInputReceiveLogWindowStartTicks == 0)
            {
                controlInputReceiveLogWindowStartTicks = nowTicks;
            }
            else if (Stopwatch.GetElapsedTime(controlInputReceiveLogWindowStartTicks, nowTicks) >= ControlInputReceiveLogWindow)
            {
                suppressedCountToReport = controlInputReceiveLogSuppressed;
                controlInputReceiveLogSuppressed = 0;
                controlInputReceiveLogCount = 0;
                controlInputReceiveLogWindowStartTicks = nowTicks;
            }

            if (controlInputReceiveLogCount < ControlInputReceiveLogBurst)
            {
                controlInputReceiveLogCount++;
                shouldLogInput = true;
            }
            else
            {
                controlInputReceiveLogSuppressed++;
            }
        }

        if (suppressedCountToReport > 0)
        {
            Log($"ControlInput received (suppressed={suppressedCountToReport} in previous {ControlInputReceiveLogWindow.TotalSeconds:0.#}s window)");
        }

        if (shouldLogInput)
        {
            Log($"ControlInput received (msg_id={env.MessageId}, request_id_len={input.RequestId.Length}, kind={input.Kind}, seq={input.Seq})");
        }
    }

    private void HandleControlDisplayInfo(string source, Envelope env)
    {
        if (!TryDecryptControlPayload(source, env, MsgType.ControlDisplayInfo, out var securePayload))
        {
            return;
        }

        if (!RemoteControlPayloadCodec.TryDeserializeControlDisplayInfo(securePayload.Plaintext, out var displayInfo))
        {
            NknRuntimeDiagnostics.SetLastError("controldisplayinfo_payload_invalid");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason("controldisplayinfo_payload_invalid");
            Log($"ControlDisplayInfo payload invalid (msg_id={env.MessageId}, payload_len={env.Payload.Length})");
            return;
        }

        if (!TryValidateControlSecureMetadata("control_display_info", securePayload.Metadata, requestId: null, env.MessageId))
        {
            return;
        }

        if (!TryValidateControlMessageSession(
                "control_display_info",
                displayInfo.SessionId,
                env.MessageId,
                transportRemoteControlState.CurrentControlRequestId,
                source))
        {
            return;
        }

        transportRemoteControlState = TransportRemoteControlCoordinator.Apply(
            transportRemoteControlState,
            new TransportRemoteControlEvent(
                TransportRemoteControlEventKind.DisplayInfoChanged,
                transportRemoteControlState.CurrentControlRequestId,
                source,
                Decision: null));
        Log($"ControlDisplayInfo received (msg_id={env.MessageId}, display_id={displayInfo.DisplayId}, revision={displayInfo.Revision}, frame={displayInfo.FrameWidth}x{displayInfo.FrameHeight})");
        RemoteControlDisplayInfoReceived?.Invoke(this, new RemoteControlDisplayInfoReceivedEventArgs(displayInfo, source));
    }

    private void HandleScreenSharePressureState(string source, Envelope env)
    {
        if (!TryDecryptControlPayload(source, env, MsgType.ScreenSharePressureState, out var securePayload))
        {
            return;
        }

        if (!ScreenSharePressureStateCodec.TryDeserialize(securePayload.Plaintext, out var message))
        {
            NknRuntimeDiagnostics.SetLastError("screenshare_pressure_state_payload_invalid");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason("screenshare_pressure_state_payload_invalid");
            Log($"ScreenSharePressureState payload invalid (msg_id={env.MessageId}, payload_len={env.Payload.Length})");
            return;
        }

        if (!TryValidateControlSecureMetadata("screenshare_pressure_state", securePayload.Metadata, requestId: null, env.MessageId) ||
            !TryValidateScreenShareMessageSession(
                "screenshare_pressure_state",
                message.SessionId,
                env.MessageId,
                requestId: null,
                source) ||
            !TryValidateScreenShareSession("pressure_state", message.SessionId))
        {
            return;
        }

        ScreenSharePressureStateReceived?.Invoke(this, new ScreenSharePressureStateReceivedEventArgs(message, source));
    }

    private void HandleScreenShareVideoStreamConfig(string source, Envelope env)
    {
        if (!TryDecryptControlPayload(source, env, MsgType.ScreenShareVideoStreamConfig, out var securePayload))
        {
            return;
        }

        if (!ScreenShareVideoPayloadCodec.TryDeserializeStreamConfig(securePayload.Plaintext, out var message))
        {
            NknRuntimeDiagnostics.SetLastError("screenshare_video_stream_config_payload_invalid");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason("screenshare_video_stream_config_payload_invalid");
            Log($"ScreenShareVideoStreamConfig payload invalid (msg_id={env.MessageId}, payload_len={env.Payload.Length})");
            return;
        }

        if (!TryValidateControlSecureMetadata("screenshare_video_stream_config", securePayload.Metadata, requestId: null, env.MessageId) ||
            !TryValidateScreenShareMessageSession(
                "screenshare_video_stream_config",
                message.SessionId,
                env.MessageId,
                requestId: null,
                source) ||
            !TryValidateScreenShareSession("stream_config", message.SessionId))
        {
            return;
        }

        secureScreenShareFrameReassembler.OnStreamConfig(message);
        NknRuntimeDiagnostics.SetMediaPlaneGeneration(Math.Max(0, message.StreamEpoch));
        NknRuntimeDiagnostics.SetMediaPlaneAttached(true);
        LocalOperationalLog.Info(
            "ScreenShareTransport",
            $"event=screenshare_video_stream_config_received; session_id={message.SessionId}; stream_epoch={Math.Max(0, message.StreamEpoch)}; source={source}; config_bytes={message.DecoderConfigData?.Length ?? 0}; encoding={message.Encoding}; codec_profile={message.CodecProfile}");
        ScreenShareVideoStreamConfigReceived?.Invoke(this, new ScreenShareVideoStreamConfigReceivedEventArgs(message, source));
    }

    private void HandleScreenShareVideoKeyframeRequest(string source, Envelope env)
    {
        if (!TryDecryptControlPayload(source, env, MsgType.ScreenShareVideoKeyframeRequest, out var securePayload))
        {
            return;
        }

        if (!ScreenShareVideoKeyframeRequestCodec.TryDeserialize(securePayload.Plaintext, out var message))
        {
            NknRuntimeDiagnostics.SetLastError("screenshare_video_keyframe_request_payload_invalid");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason("screenshare_video_keyframe_request_payload_invalid");
            Log($"ScreenShareVideoKeyframeRequest payload invalid (msg_id={env.MessageId}, payload_len={env.Payload.Length})");
            return;
        }

        if (!TryValidateControlSecureMetadata("screenshare_video_keyframe_request", securePayload.Metadata, requestId: null, env.MessageId) ||
            !TryValidateScreenShareMessageSession(
                "screenshare_video_keyframe_request",
                message.SessionId,
                env.MessageId,
                requestId: null,
                source) ||
            !TryValidateScreenShareSession("keyframe_request", message.SessionId))
        {
            return;
        }

        ScreenShareVideoKeyframeRequestReceived?.Invoke(this, new ScreenShareVideoKeyframeRequestReceivedEventArgs(message, source));
    }

    private void HandleScreenShareRecoveryReceipt(string source, Envelope env)
    {
        if (!TryDecryptControlPayload(source, env, MsgType.ScreenShareRecoveryReceipt, out var securePayload))
        {
            return;
        }

        if (!ScreenShareRecoveryReceiptCodec.TryDeserialize(securePayload.Plaintext, out var message))
        {
            NknRuntimeDiagnostics.SetLastError("screenshare_recovery_receipt_payload_invalid");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason("screenshare_recovery_receipt_payload_invalid");
            Log($"ScreenShareRecoveryReceipt payload invalid (msg_id={env.MessageId}, payload_len={env.Payload.Length})");
            return;
        }

        if (!TryValidateControlSecureMetadata("screenshare_recovery_receipt", securePayload.Metadata, requestId: null, env.MessageId) ||
            !TryValidateScreenShareMessageSession(
                "screenshare_recovery_receipt",
                message.SessionId,
                env.MessageId,
                requestId: null,
                source) ||
            !TryValidateScreenShareSession("recovery_receipt", message.SessionId))
        {
            return;
        }

        ScreenShareRecoveryReceiptReceived?.Invoke(this, new ScreenShareRecoveryReceiptReceivedEventArgs(message, source));
    }

    private void HandleScreenShareCursorState(string source, Envelope env)
    {
        if (!SessionSupportsScreenShareCursorOverlay)
        {
            return;
        }

        if (!TryDecryptControlPayload(source, env, MsgType.ScreenShareCursorState, out var securePayload))
        {
            return;
        }

        if (!ScreenShareCursorStateCodec.TryDeserialize(securePayload.Plaintext, out var message))
        {
            NknRuntimeDiagnostics.SetLastError("screenshare_cursor_state_payload_invalid");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason("screenshare_cursor_state_payload_invalid");
            Log($"ScreenShareCursorState payload invalid (msg_id={env.MessageId}, payload_len={env.Payload.Length})");
            return;
        }

        if (!TryValidateControlSecureMetadata("screenshare_cursor_state", securePayload.Metadata, requestId: null, env.MessageId) ||
            !TryValidateScreenShareMessageSession(
                "screenshare_cursor_state",
                message.SessionId,
                env.MessageId,
                requestId: null,
                source) ||
            !TryValidateScreenShareSession("cursor_state", message.SessionId))
        {
            return;
        }

        ScreenShareCursorStateReceived?.Invoke(this, new ScreenShareCursorStateReceivedEventArgs(message, source));
    }

    private bool TryValidateControlMessageSession(
        string messageType,
        string? messageSessionId,
        string messageId,
        string? requestId,
        string? source,
        bool allowBulkPeerSource = false)
    {
        var expectedSessionId = currentSessionSecurityState.SessionId?.Value;
        var expectedSource = ResolveExpectedRemotePeerAddressForCurrentSession();
        var expectedBulkSource = allowBulkPeerSource ? ResolveExpectedRemoteBulkPeerAddressForCurrentSession() : null;
        var normalizedMessageSessionId = string.IsNullOrWhiteSpace(messageSessionId) ? null : messageSessionId.Trim();
        var normalizedSource = string.IsNullOrWhiteSpace(source) ? null : source.Trim();
        string failureReason;

        if (string.IsNullOrWhiteSpace(normalizedMessageSessionId))
        {
            failureReason = "missing_session_id";
        }
        else if (string.IsNullOrWhiteSpace(expectedSessionId))
        {
            failureReason = "session_unavailable";
        }
        else if (!string.Equals(normalizedMessageSessionId, expectedSessionId, StringComparison.Ordinal))
        {
            failureReason = "session_id_mismatch";
        }
        else if (!string.IsNullOrWhiteSpace(expectedSource) && string.IsNullOrWhiteSpace(normalizedSource))
        {
            failureReason = "missing_source_identity";
        }
        else if (!string.IsNullOrWhiteSpace(expectedSource) &&
                 !AddressMatchesForSessionPolicy(normalizedSource, expectedSource))
        {
            if (allowBulkPeerSource &&
                !string.IsNullOrWhiteSpace(expectedBulkSource) &&
                AddressMatchesForSessionPolicy(normalizedSource, expectedBulkSource))
            {
                return true;
            }

            failureReason = "source_identity_mismatch";
        }
        else
        {
            return true;
        }

        NknRuntimeDiagnostics.SetLastError($"{messageType}_{failureReason}");
        NknRuntimeDiagnostics.SetLastEnvelopeDropReason($"{messageType}_{failureReason}");
        LocalOperationalLog.Warn(
            "SessionSecurity",
            $"event=control_message_rejected; message_type={messageType}; reason={failureReason}; session_id={normalizedMessageSessionId ?? "(none)"}; expected_session_id={expectedSessionId ?? "(none)"}; request_id={requestId ?? "(none)"}; source={normalizedSource ?? "(none)"}; expected_source={expectedSource ?? "(none)"}; expected_bulk_source={expectedBulkSource ?? "(none)"}");
        Log($"Control message rejected (type={messageType}, msg_id={messageId}, reason={failureReason}, request_id={requestId ?? "(none)"})");
        return false;
    }

    private string CanonicalizeRemoteControlLifecycleSource(string source)
    {
        var normalizedSource = string.IsNullOrWhiteSpace(source) ? null : source.Trim();
        var expectedSource = ResolveExpectedRemotePeerAddressForCurrentSession();
        var expectedBulkSource = ResolveExpectedRemoteBulkPeerAddressForCurrentSession();
        if (!string.IsNullOrWhiteSpace(normalizedSource) &&
            !string.IsNullOrWhiteSpace(expectedSource) &&
            !string.IsNullOrWhiteSpace(expectedBulkSource) &&
            AddressMatchesForSessionPolicy(normalizedSource, expectedBulkSource))
        {
            return expectedSource.Trim();
        }

        return normalizedSource ?? source;
    }

    private bool TryValidateScreenShareMessageSession(
        string messageType,
        string? messageSessionId,
        string messageId,
        string? requestId,
        string? source)
    {
        var expectedSessionId = currentSessionSecurityState.SessionId?.Value;
        var expectedSource = string.Equals(messageType, "screenshare_frame", StringComparison.Ordinal)
            ? ResolveExpectedRemoteScreenShareFrameSourcesForLog()
            : ResolveExpectedRemotePeerAddressForCurrentSession();
        var expectedBulkSource = string.Equals(messageType, "screenshare_stop", StringComparison.Ordinal)
            ? ResolveExpectedRemoteBulkPeerAddressForCurrentSession()
            : null;
        var normalizedMessageSessionId = string.IsNullOrWhiteSpace(messageSessionId) ? null : messageSessionId.Trim();
        var normalizedSource = string.IsNullOrWhiteSpace(source) ? null : source.Trim();
        string failureReason;

        if (string.IsNullOrWhiteSpace(normalizedMessageSessionId))
        {
            failureReason = "missing_session_id";
        }
        else if (string.IsNullOrWhiteSpace(expectedSessionId))
        {
            failureReason = "session_unavailable";
        }
        else if (!string.Equals(normalizedMessageSessionId, expectedSessionId, StringComparison.Ordinal))
        {
            failureReason = "session_id_mismatch";
        }
        else if (!string.IsNullOrWhiteSpace(expectedSource) && string.IsNullOrWhiteSpace(normalizedSource))
        {
            failureReason = "missing_source_identity";
        }
        else if (string.Equals(messageType, "screenshare_frame", StringComparison.Ordinal))
        {
            if (!MatchesExpectedRemoteScreenShareFrameSource(normalizedSource))
            {
                failureReason = "source_identity_mismatch";
            }
            else
            {
                return true;
            }
        }
        else if (!string.IsNullOrWhiteSpace(expectedSource) &&
                 !AddressMatchesForSessionPolicy(normalizedSource, expectedSource))
        {
            if (string.Equals(messageType, "screenshare_stop", StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(expectedBulkSource) &&
                AddressMatchesForSessionPolicy(normalizedSource, expectedBulkSource))
            {
                return true;
            }

            failureReason = "source_identity_mismatch";
        }
        else
        {
            return true;
        }

        NknRuntimeDiagnostics.SetLastError($"{messageType}_{failureReason}");
        NknRuntimeDiagnostics.SetLastEnvelopeDropReason($"{messageType}_{failureReason}");
        if (string.Equals(messageType, "screenshare_frame", StringComparison.Ordinal))
        {
            NknRuntimeDiagnostics.IncrementMediaPlaneSessionMismatchRejectCount();
            NknRuntimeDiagnostics.SetLastMediaPlaneRejectReason(failureReason);
        }

        LocalOperationalLog.Warn(
            "SessionSecurity",
            $"event=screen_share_message_rejected; message_type={messageType}; reason={failureReason}; session_id={normalizedMessageSessionId ?? "(none)"}; source={normalizedSource ?? "(none)"}; expected_source={expectedSource ?? "(none)"}; expected_bulk_source={expectedBulkSource ?? "(none)"}; request_id={requestId ?? "(none)"}; msg_id={messageId}");
        Log($"ScreenShare message rejected (type={messageType}, msg_id={messageId}, request_id={requestId ?? "(none)"}, reason={failureReason})");
        return false;
    }

    private bool MatchesExpectedRemoteScreenShareFrameSource(string? source)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return false;
        }

        var normalizedSource = source.Trim();

        var expectedMediaSource = ResolveExpectedRemoteMediaPeerAddressForCurrentSession();
        if (!string.IsNullOrWhiteSpace(expectedMediaSource))
        {
            var normalizedExpectedMediaSource = expectedMediaSource.Trim();
            if (string.Equals(normalizedSource, normalizedExpectedMediaSource, StringComparison.Ordinal) ||
                AddressMatchesForSessionPolicy(normalizedSource, normalizedExpectedMediaSource))
            {
                return true;
            }
        }

        var expectedControlSource = ResolveExpectedRemotePeerAddressForCurrentSession();
        if (string.IsNullOrWhiteSpace(expectedControlSource))
        {
            return false;
        }

        var normalizedExpectedControlSource = expectedControlSource.Trim();
        return string.Equals(normalizedSource, normalizedExpectedControlSource, StringComparison.Ordinal) ||
               AddressMatchesForSessionPolicy(normalizedSource, normalizedExpectedControlSource);
    }

    private string? ResolveExpectedRemoteScreenShareFrameSourcesForLog()
    {
        var expectedMediaSource = ResolveExpectedRemoteMediaPeerAddressForCurrentSession();
        var expectedControlSource = ResolveExpectedRemotePeerAddressForCurrentSession();
        if (string.IsNullOrWhiteSpace(expectedMediaSource))
        {
            return expectedControlSource;
        }

        if (string.IsNullOrWhiteSpace(expectedControlSource) ||
            string.Equals(expectedMediaSource, expectedControlSource, StringComparison.Ordinal))
        {
            return expectedMediaSource;
        }

        return $"{expectedMediaSource}|{expectedControlSource}";
    }

    private byte[] CreateSecureControlPayload(MsgType messageType, string? requestId, byte[] plaintextPayload)
    {
        ArgumentNullException.ThrowIfNull(plaintextPayload);

        var sessionId = currentSessionSecurityState.SessionId
            ?? throw new InvalidOperationException("Session security state does not have an active session id.");
        var senderIdentity = ResolveLocalPeerAddressForSecureEnvelope();
        var key = GetControlSessionSharedKeyOrThrow();
        var metadata = new SessionSecureEnvelopeMetadata(
            Family: SessionSecureMessageFamily.RemoteControl,
            MessageType: MapSecureControlMessageType(messageType),
            SessionId: sessionId,
            SenderIdentity: senderIdentity,
            Sequence: Interlocked.Increment(ref nextOutboundControlSecureSequence),
            RequestId: string.IsNullOrWhiteSpace(requestId) ? null : requestId.Trim());
        return SessionSecureEnvelopeCodec.Encrypt(key, metadata, plaintextPayload);
    }

    private static bool IsExpectedControlReplayDuplicate(MsgType messageType)
        => messageType is MsgType.ScreenSharePressureState or
            MsgType.ScreenShareCursorState or
            MsgType.ControlDisplayInfo or
            MsgType.TransportAccelerationOffer or
            MsgType.TransportAccelerationAnswer or
            MsgType.TransportAccelerationAnswerAck or
            MsgType.SessionPreparationOffer or
            MsgType.SessionPreparationAnswer or
            MsgType.SessionPreparationAnswerAck or
            MsgType.TransportAccelerationDown or
            MsgType.TransportAccelerationPayerIntent;

    private bool TrySuppressExpectedControlReplayDuplicate(
        MsgType messageType,
        string mappedMessageType,
        string sessionId,
        string? source,
        long sequence,
        string messageId)
    {
        if (!IsExpectedControlReplayDuplicate(messageType))
        {
            return false;
        }

        var now = DateTimeOffset.UtcNow;
        var normalizedSource = string.IsNullOrWhiteSpace(source) ? "(none)" : source.Trim();
        var key = $"{mappedMessageType}|{sessionId}|{normalizedSource}";
        long suppressedCount = 0;
        long sampleWindowMs = 0;
        long lastSequence = sequence;
        string lastMessageId = messageId;
        string lastSource = normalizedSource;
        var shouldLogSummary = false;

        lock (expectedControlReplayDuplicateLogGate)
        {
            if (!expectedControlReplayDuplicateSuppressions.TryGetValue(key, out var state))
            {
                state = new ExpectedControlReplayDuplicateSuppressionState
                {
                    WindowStartedUtc = now,
                };
                expectedControlReplayDuplicateSuppressions[key] = state;
            }

            state.SuppressedCount++;
            state.LastSequence = sequence;
            state.LastMessageId = messageId;
            state.LastSource = normalizedSource;

            var elapsed = now - state.WindowStartedUtc;
            if (elapsed >= ExpectedControlReplayDuplicateSummaryWindow)
            {
                shouldLogSummary = true;
                suppressedCount = state.SuppressedCount;
                sampleWindowMs = Math.Max(0, (long)elapsed.TotalMilliseconds);
                lastSequence = state.LastSequence;
                lastMessageId = state.LastMessageId;
                lastSource = state.LastSource;
                state.SuppressedCount = 0;
                state.WindowStartedUtc = now;
            }
        }

        if (shouldLogSummary)
        {
            LocalOperationalLog.Info(
                "SessionSecurity",
                $"event=control_duplicate_replay_suppressed; message_type={mappedMessageType}; reason=replay_duplicate; session_id={sessionId}; source={lastSource}; suppressed_count={suppressedCount}; sample_window_ms={sampleWindowMs}; last_sequence={lastSequence}; last_msg_id={lastMessageId}");
        }

        return true;
    }

    private bool TryDecryptControlPayload(
        string? source,
        Envelope env,
        MsgType messageType,
        out SessionSecureEnvelopePayload securePayload)
    {
        securePayload = null!;

        if (currentSessionSecurityState.SessionId is not SessionId sessionId)
        {
            NknRuntimeDiagnostics.SetLastError($"{MapSecureControlMessageType(messageType)}_session_unavailable");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason($"{MapSecureControlMessageType(messageType)}_session_unavailable");
            Log($"Control secure envelope rejected (type={messageType}, msg_id={env.MessageId}, reason=session_unavailable)");
            return false;
        }

        var expectedSender = ResolveExpectedRemotePeerAddressForCurrentSession();
        if (string.IsNullOrWhiteSpace(expectedSender) || !PeerAddress.TryParse(expectedSender, out var senderIdentity))
        {
            NknRuntimeDiagnostics.SetLastError($"{MapSecureControlMessageType(messageType)}_expected_sender_unavailable");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason($"{MapSecureControlMessageType(messageType)}_expected_sender_unavailable");
            Log($"Control secure envelope rejected (type={messageType}, msg_id={env.MessageId}, reason=expected_sender_unavailable)");
            return false;
        }

        byte[] key;
        try
        {
            key = GetControlSessionSharedKeyOrThrow();
        }
        catch (InvalidOperationException)
        {
            NknRuntimeDiagnostics.SetLastError($"{MapSecureControlMessageType(messageType)}_session_key_unavailable");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason($"{MapSecureControlMessageType(messageType)}_session_key_unavailable");
            Log($"Control secure envelope rejected (type={messageType}, msg_id={env.MessageId}, reason=session_key_unavailable)");
            return false;
        }

        try
        {
            securePayload = SessionSecureEnvelopeCodec.Decrypt(
                key,
                env.Payload,
                new SessionSecureEnvelopeExpectation(
                    Family: SessionSecureMessageFamily.RemoteControl,
                    MessageType: MapSecureControlMessageType(messageType),
                    SessionId: sessionId,
                    SenderIdentity: senderIdentity));
        }
        catch (Exception ex) when (ex is CryptographicException or InvalidOperationException or JsonException or FormatException)
        {
            NknRuntimeDiagnostics.SetLastError($"{MapSecureControlMessageType(messageType)}_secure_envelope_invalid");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason($"{MapSecureControlMessageType(messageType)}_secure_envelope_invalid");
            LocalOperationalLog.Warn(
                "SessionSecurity",
                $"event=control_message_rejected; message_type={MapSecureControlMessageType(messageType)}; reason=secure_envelope_invalid; session_id={sessionId.Value}; source={source ?? "(none)"}; expected_source={expectedSender}; msg_id={env.MessageId}; ex={ex.GetType().Name}");
            Log($"Control secure envelope rejected (type={messageType}, msg_id={env.MessageId}, reason=secure_envelope_invalid, ex={ex.GetType().Name})");
            return false;
        }

        SessionReplaySequenceResult replay;
        lock (controlSecureStateGate)
        {
            replay = inboundControlReplayWindow.EvaluateAndTrack(securePayload.Metadata.Sequence);
        }

        if (replay != SessionReplaySequenceResult.Accepted)
        {
            var mappedMessageType = MapSecureControlMessageType(messageType);
            var replayReason = replay switch
            {
                SessionReplaySequenceResult.Duplicate => "replay_duplicate",
                SessionReplaySequenceResult.Stale => "replay_stale",
                SessionReplaySequenceResult.TooFarAhead => "replay_too_far_ahead",
                _ => "replay_invalid",
            };
            if (replay == SessionReplaySequenceResult.Duplicate &&
                TrySuppressExpectedControlReplayDuplicate(
                    messageType,
                    mappedMessageType,
                    sessionId.Value,
                    source,
                    securePayload.Metadata.Sequence,
                    env.MessageId))
            {
                NknRuntimeDiagnostics.SetLastEnvelopeDropReason($"{mappedMessageType}_duplicate_suppressed");
                return false;
            }

            NknRuntimeDiagnostics.SetLastError($"{mappedMessageType}_{replayReason}");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason($"{mappedMessageType}_{replayReason}");
            LocalOperationalLog.Warn(
                "SessionSecurity",
                $"event=control_message_rejected; message_type={mappedMessageType}; reason={replayReason}; session_id={sessionId.Value}; source={source ?? "(none)"}; sequence={securePayload.Metadata.Sequence}; msg_id={env.MessageId}");
            Log($"Control secure envelope rejected (type={messageType}, msg_id={env.MessageId}, reason={replayReason}, seq={securePayload.Metadata.Sequence})");
            return false;
        }

        // Preparation authentication is evidence only. In particular, a stale
        // or wrong-episode reply must not refresh transfer recovery liveness.
        if (!IsSessionPreparationMessageType(messageType))
        {
            RaiseSessionLivenessProof(
                securePayload.Metadata.SessionId.Value,
                generation: 0,
                securePayload.Metadata.Sequence,
                MapSecureControlMessageType(messageType),
                "control");
        }
        return true;
    }

    private bool TryValidateControlSecureMetadata(
        string messageType,
        SessionSecureEnvelopeMetadata metadata,
        string? requestId,
        string messageId)
    {
        var normalizedRequestId = string.IsNullOrWhiteSpace(requestId) ? null : requestId.Trim();
        var normalizedMetadataRequestId = string.IsNullOrWhiteSpace(metadata.RequestId) ? null : metadata.RequestId.Trim();
        if (!string.Equals(normalizedMetadataRequestId, normalizedRequestId, StringComparison.Ordinal))
        {
            NknRuntimeDiagnostics.SetLastError($"{messageType}_secure_request_id_mismatch");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason($"{messageType}_secure_request_id_mismatch");
            LocalOperationalLog.Warn(
                "SessionSecurity",
                $"event=control_message_rejected; message_type={messageType}; reason=secure_request_id_mismatch; request_id={normalizedRequestId ?? "(none)"}; secure_request_id={normalizedMetadataRequestId ?? "(none)"}");
            Log($"Control secure envelope rejected (type={messageType}, msg_id={messageId}, reason=secure_request_id_mismatch)");
            return false;
        }

        return true;
    }

    private byte[] CreateSecureLifecyclePayload(MsgType messageType, string? requestId, byte[] plaintextPayload)
    {
        ArgumentNullException.ThrowIfNull(plaintextPayload);

        var sessionId = currentSessionSecurityState.SessionId
            ?? throw new InvalidOperationException("Session security state does not have an active session id.");
        var senderIdentity = ResolveLocalPeerAddressForSecureEnvelope();
        var key = GetControlSessionSharedKeyOrThrow();
        var metadata = new SessionSecureEnvelopeMetadata(
            Family: SessionSecureMessageFamily.Lifecycle,
            MessageType: MapSecureLifecycleMessageType(messageType),
            SessionId: sessionId,
            SenderIdentity: senderIdentity,
            Sequence: Interlocked.Increment(ref nextOutboundLifecycleSecureSequence),
            RequestId: string.IsNullOrWhiteSpace(requestId) ? null : requestId.Trim());
        return SessionSecureEnvelopeCodec.Encrypt(key, metadata, plaintextPayload);
    }

    private byte[] CreateSecureScreenSharePayload(MsgType messageType, byte[] plaintextPayload)
    {
        ArgumentNullException.ThrowIfNull(plaintextPayload);

        var sessionId = currentSessionSecurityState.SessionId
            ?? throw new InvalidOperationException("Session security state does not have an active session id.");
        var senderIdentity = messageType == MsgType.ScreenShareStop
            ? ResolveLocalPeerAddressForSecureEnvelope()
            : ResolveLocalMediaPeerAddressForSecureEnvelope();
        var key = GetControlSessionSharedKeyOrThrow();
        var metadata = new SessionSecureEnvelopeMetadata(
            Family: SessionSecureMessageFamily.ScreenShare,
            MessageType: MapSecureScreenShareMessageType(messageType),
            SessionId: sessionId,
            SenderIdentity: senderIdentity,
            Sequence: Interlocked.Increment(ref nextOutboundScreenShareSecureSequence),
            RequestId: null);
        return SessionSecureEnvelopeCodec.Encrypt(key, metadata, plaintextPayload);
    }

    private byte[] CreateSecureFileTransferPayload(
        MsgType messageType,
        string transferId,
        byte[] plaintextPayload,
        bool useBulkIdentity = false)
        => CreateSecureFileTransferPayloadWithEvidence(messageType, transferId, plaintextPayload,
            useBulkIdentity, out _, captureEvidence: false);

    private byte[] CreateSecureFileTransferPayloadWithEvidence(
        MsgType messageType,
        string transferId,
        byte[] plaintextPayload,
        bool useBulkIdentity,
        out FileTransferSecurityEvidence? evidence,
        bool captureEvidence = true)
    {
        evidence = null;
        ArgumentNullException.ThrowIfNull(plaintextPayload);

        var sessionId = currentSessionSecurityState.SessionId
            ?? throw new InvalidOperationException("Session security state does not have an active session id.");
        var senderIdentity = useBulkIdentity || messageType == MsgType.FileTransferChunk
            ? ResolveLocalBulkPeerAddressForSecureEnvelope()
            : ResolveLocalPeerAddressForSecureEnvelope();
        var key = GetFileTransferKeyWithSecurityEvidence(out var securityContext);
        var normalizedTransferId = NormalizeRequiredFileTransferId(transferId);
        var metadata = new SessionSecureEnvelopeMetadata(
            Family: SessionSecureMessageFamily.FileTransfer,
            MessageType: MapSecureFileTransferMessageType(messageType),
            SessionId: sessionId,
            SenderIdentity: senderIdentity,
            Sequence: Interlocked.Increment(ref nextOutboundFileTransferSecureSequence),
            RequestId: normalizedTransferId);
        var encryptedPayload = SessionSecureEnvelopeCodec.Encrypt(key, metadata, plaintextPayload);
        if (captureEvidence && messageType == MsgType.FileTransferDataFrame)
        {
            evidence = CaptureFileTransferSecurityEvidence(securityContext, metadata, encryptedPayload);
        }
        return encryptedPayload;
    }

    private byte[] CreateSecureFileTransferPayloadForBudgetEstimate(
        MsgType messageType,
        string transferId,
        byte[] plaintextPayload,
        bool useBulkIdentity = false)
    {
        ArgumentNullException.ThrowIfNull(plaintextPayload);

        var sessionId = currentSessionSecurityState.SessionId
            ?? throw new InvalidOperationException("Session security state does not have an active session id.");
        var senderIdentity = useBulkIdentity || messageType == MsgType.FileTransferChunk
            ? ResolveLocalBulkPeerAddressForSecureEnvelope()
            : ResolveLocalPeerAddressForSecureEnvelope();
        var key = GetFileTransferSessionSharedKeyOrThrow();
        var normalizedTransferId = NormalizeRequiredFileTransferId(transferId);
        var metadata = new SessionSecureEnvelopeMetadata(
            Family: SessionSecureMessageFamily.FileTransfer,
            MessageType: MapSecureFileTransferMessageType(messageType),
            SessionId: sessionId,
            SenderIdentity: senderIdentity,
            Sequence: Math.Max(1L, Interlocked.Read(ref nextOutboundFileTransferSecureSequence) + 1),
            RequestId: normalizedTransferId);
        return SessionSecureEnvelopeCodec.Encrypt(key, metadata, plaintextPayload);
    }

    private bool TryDecryptLifecyclePayload(
        string? source,
        string messageId,
        string messageType,
        byte[] encodedPayload,
        byte[]? key,
        SessionSecureEnvelopeExpectation expectation,
        SessionReplayWindow replayWindow,
        out SessionSecureEnvelopePayload securePayload)
    {
        securePayload = null!;

        if (key is null || key.Length == 0)
        {
            NknRuntimeDiagnostics.SetLastError($"{messageType}_session_key_unavailable");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason($"{messageType}_session_key_unavailable");
            Log($"Lifecycle secure envelope rejected (type={messageType}, msg_id={messageId}, reason=session_key_unavailable)");
            return false;
        }

        try
        {
            securePayload = SessionSecureEnvelopeCodec.Decrypt(key, encodedPayload, expectation);
        }
        catch (Exception ex) when (ex is CryptographicException or InvalidOperationException or JsonException or FormatException)
        {
            NknRuntimeDiagnostics.SetLastError($"{messageType}_secure_envelope_invalid");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason($"{messageType}_secure_envelope_invalid");
            LocalOperationalLog.Warn(
                "SessionSecurity",
                $"event=lifecycle_message_rejected; message_type={messageType}; reason=secure_envelope_invalid; session_id={expectation.SessionId?.Value ?? "(none)"}; source={source ?? "(none)"}; expected_source={expectation.SenderIdentity?.Value ?? "(none)"}; msg_id={messageId}; ex={ex.GetType().Name}");
            Log($"Lifecycle secure envelope rejected (type={messageType}, msg_id={messageId}, reason=secure_envelope_invalid, ex={ex.GetType().Name})");
            return false;
        }

        SessionReplaySequenceResult replay;
        lock (controlSecureStateGate)
        {
            replay = replayWindow.EvaluateAndTrack(securePayload.Metadata.Sequence);
        }

        if (replay != SessionReplaySequenceResult.Accepted)
        {
            var replayReason = replay switch
            {
                SessionReplaySequenceResult.Duplicate => "replay_duplicate",
                SessionReplaySequenceResult.Stale => "replay_stale",
                SessionReplaySequenceResult.TooFarAhead => "replay_too_far_ahead",
                _ => "replay_invalid",
            };
            NknRuntimeDiagnostics.SetLastError($"{messageType}_{replayReason}");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason($"{messageType}_{replayReason}");
            LocalOperationalLog.Warn(
                "SessionSecurity",
                $"event=lifecycle_message_rejected; message_type={messageType}; reason={replayReason}; session_id={securePayload.Metadata.SessionId.Value}; source={source ?? "(none)"}; sequence={securePayload.Metadata.Sequence}; msg_id={messageId}");
            Log($"Lifecycle secure envelope rejected (type={messageType}, msg_id={messageId}, reason={replayReason}, seq={securePayload.Metadata.Sequence})");
            return false;
        }

        if (!string.Equals(messageType, "session_heartbeat", StringComparison.Ordinal))
        {
            RaiseSessionLivenessProof(
                securePayload.Metadata.SessionId.Value,
                generation: 0,
                securePayload.Metadata.Sequence,
                messageType,
                "lifecycle");
        }
        return true;
    }

    private bool TryDecryptScreenSharePayload(
        string? source,
        Envelope env,
        MsgType messageType,
        out SessionSecureEnvelopePayload securePayload)
    {
        securePayload = null!;

        if (currentSessionSecurityState.SessionId is not SessionId sessionId)
        {
            NknRuntimeDiagnostics.SetLastError($"{MapSecureScreenShareMessageType(messageType)}_session_unavailable");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason($"{MapSecureScreenShareMessageType(messageType)}_session_unavailable");
            Log($"ScreenShare secure envelope rejected (type={messageType}, msg_id={env.MessageId}, reason=session_unavailable)");
            return false;
        }

        var expectedSender = messageType == MsgType.ScreenShareStop
            ? ResolveExpectedRemotePeerAddressForCurrentSession()
            : ResolveExpectedRemoteMediaPeerAddressForCurrentSession();
        if (string.IsNullOrWhiteSpace(expectedSender) || !PeerAddress.TryParse(expectedSender, out var senderIdentity))
        {
            NknRuntimeDiagnostics.SetLastError($"{MapSecureScreenShareMessageType(messageType)}_expected_sender_unavailable");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason($"{MapSecureScreenShareMessageType(messageType)}_expected_sender_unavailable");
            Log($"ScreenShare secure envelope rejected (type={messageType}, msg_id={env.MessageId}, reason=expected_sender_unavailable)");
            return false;
        }

        byte[] key;
        try
        {
            key = GetControlSessionSharedKeyOrThrow();
        }
        catch (InvalidOperationException)
        {
            NknRuntimeDiagnostics.SetLastError($"{MapSecureScreenShareMessageType(messageType)}_session_key_unavailable");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason($"{MapSecureScreenShareMessageType(messageType)}_session_key_unavailable");
            Log($"ScreenShare secure envelope rejected (type={messageType}, msg_id={env.MessageId}, reason=session_key_unavailable)");
            return false;
        }

        try
        {
            securePayload = SessionSecureEnvelopeCodec.Decrypt(
                key,
                env.Payload,
                new SessionSecureEnvelopeExpectation(
                    Family: SessionSecureMessageFamily.ScreenShare,
                    MessageType: MapSecureScreenShareMessageType(messageType),
                    SessionId: sessionId,
                    SenderIdentity: senderIdentity));
        }
        catch (Exception ex) when (ex is CryptographicException or InvalidOperationException or JsonException or FormatException)
        {
            NknRuntimeDiagnostics.SetLastError($"{MapSecureScreenShareMessageType(messageType)}_secure_envelope_invalid");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason($"{MapSecureScreenShareMessageType(messageType)}_secure_envelope_invalid");
            LocalOperationalLog.Warn(
                "SessionSecurity",
                $"event=screen_share_message_rejected; message_type={MapSecureScreenShareMessageType(messageType)}; reason=secure_envelope_invalid; session_id={sessionId.Value}; source={source ?? "(none)"}; expected_source={expectedSender}; msg_id={env.MessageId}; ex={ex.GetType().Name}");
            Log($"ScreenShare secure envelope rejected (type={messageType}, msg_id={env.MessageId}, reason=secure_envelope_invalid, ex={ex.GetType().Name})");
            return false;
        }

        SessionReplaySequenceResult replay;
        var replayWindowSize = 0;
        var replayHighestSequence = 0L;
        var replayLowestSequence = 0L;
        var replaySequenceDeltaFromHighest = 0L;
        lock (controlSecureStateGate)
        {
            replay = inboundScreenShareReplayWindow.EvaluateAndTrack(securePayload.Metadata.Sequence);
            replayWindowSize = inboundScreenShareReplayWindow.WindowSize;
            if (inboundScreenShareReplayWindow.HasHighestSequence)
            {
                replayHighestSequence = inboundScreenShareReplayWindow.HighestAcceptedSequence;
                replayLowestSequence = inboundScreenShareReplayWindow.LowestAcceptedSequence;
                replaySequenceDeltaFromHighest = securePayload.Metadata.Sequence - replayHighestSequence;
            }
        }

        if (replay != SessionReplaySequenceResult.Accepted)
        {
            var replayReason = replay switch
            {
                SessionReplaySequenceResult.Duplicate => "replay_duplicate",
                SessionReplaySequenceResult.Stale => "replay_stale",
                SessionReplaySequenceResult.TooFarAhead => "replay_too_far_ahead",
                _ => "replay_invalid",
            };
            NknRuntimeDiagnostics.SetLastError($"{MapSecureScreenShareMessageType(messageType)}_{replayReason}");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason($"{MapSecureScreenShareMessageType(messageType)}_{replayReason}");
            NknRuntimeDiagnostics.SetLastMediaPlaneRejectReason(replayReason);
            NknRuntimeDiagnostics.IncrementMediaPlaneReplayRejectCount();
            LocalOperationalLog.Warn(
                "SessionSecurity",
                $"event=screen_share_message_rejected; message_type={MapSecureScreenShareMessageType(messageType)}; reason={replayReason}; session_id={sessionId.Value}; source={source ?? "(none)"}; sequence={securePayload.Metadata.Sequence}; msg_id={env.MessageId}; window_size={replayWindowSize}; highest_sequence={replayHighestSequence}; lowest_sequence={replayLowestSequence}; sequence_delta_from_highest={replaySequenceDeltaFromHighest}");
            Log($"ScreenShare secure envelope rejected (type={messageType}, msg_id={env.MessageId}, reason={replayReason}, seq={securePayload.Metadata.Sequence}, window={replayWindowSize}, highest={replayHighestSequence}, lowest={replayLowestSequence}, delta={replaySequenceDeltaFromHighest})");
            return false;
        }

        RaiseSessionLivenessProof(
            securePayload.Metadata.SessionId.Value,
            generation: 0,
            securePayload.Metadata.Sequence,
            MapSecureScreenShareMessageType(messageType),
            "screen_share");
        return true;
    }

    private bool TryValidateScreenShareSecureMetadata(
        string messageType,
        SessionSecureEnvelopeMetadata metadata,
        string messageId)
    {
        if (!string.IsNullOrWhiteSpace(metadata.RequestId))
        {
            NknRuntimeDiagnostics.SetLastError($"{messageType}_secure_request_id_present");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason($"{messageType}_secure_request_id_present");
            LocalOperationalLog.Warn(
                "SessionSecurity",
                $"event=screen_share_message_rejected; message_type={messageType}; reason=secure_request_id_present; secure_request_id={metadata.RequestId}");
            Log($"ScreenShare secure envelope rejected (type={messageType}, msg_id={messageId}, reason=secure_request_id_present)");
            return false;
        }

        return true;
    }

    private bool TryDecryptFileTransferPayload(
        string? source,
        Envelope env,
        MsgType messageType,
        out SessionSecureEnvelopePayload securePayload,
        NknBridgeChannel? channel = null)
        => TryDecryptFileTransferPayloadWithEvidence(source, env, messageType,
            out securePayload, out _, channel, captureEvidence: false);

    private bool TryDecryptFileTransferPayloadWithEvidence(
        string? source,
        Envelope env,
        MsgType messageType,
        out SessionSecureEnvelopePayload securePayload,
        out FileTransferSecurityEvidence? evidence,
        NknBridgeChannel? channel = null,
        bool captureEvidence = true)
    {
        evidence = null;
        securePayload = null!;

        if (currentSessionSecurityState.SessionId is not SessionId sessionId)
        {
            NknRuntimeDiagnostics.SetLastError($"{MapSecureFileTransferMessageType(messageType)}_session_unavailable");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason($"{MapSecureFileTransferMessageType(messageType)}_session_unavailable");
            Log($"FileTransfer secure envelope rejected (type={messageType}, msg_id={env.MessageId}, reason=session_unavailable)");
            return false;
        }

        var expectedSender = ResolveExpectedRemoteFileTransferSenderForMessage(messageType, source, channel);
        if (string.IsNullOrWhiteSpace(expectedSender) || !PeerAddress.TryParse(expectedSender, out var senderIdentity))
        {
            NknRuntimeDiagnostics.SetLastError($"{MapSecureFileTransferMessageType(messageType)}_expected_sender_unavailable");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason($"{MapSecureFileTransferMessageType(messageType)}_expected_sender_unavailable");
            Log($"FileTransfer secure envelope rejected (type={messageType}, msg_id={env.MessageId}, reason=expected_sender_unavailable)");
            return false;
        }

        byte[] key;
        FileTransferSecurityContext? securityContext;
        try
        {
            key = GetFileTransferKeyWithSecurityEvidence(out securityContext);
        }
        catch (InvalidOperationException)
        {
            NknRuntimeDiagnostics.SetLastError($"{MapSecureFileTransferMessageType(messageType)}_session_key_unavailable");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason($"{MapSecureFileTransferMessageType(messageType)}_session_key_unavailable");
            Log($"FileTransfer secure envelope rejected (type={messageType}, msg_id={env.MessageId}, reason=session_key_unavailable)");
            return false;
        }

        try
        {
            securePayload = SessionSecureEnvelopeCodec.Decrypt(
                key,
                env.Payload,
                new SessionSecureEnvelopeExpectation(
                    Family: SessionSecureMessageFamily.FileTransfer,
                    MessageType: MapSecureFileTransferMessageType(messageType),
                    SessionId: sessionId,
                    SenderIdentity: senderIdentity));
        }
        catch (Exception ex) when (ex is CryptographicException or InvalidOperationException or JsonException or FormatException)
        {
            NknRuntimeDiagnostics.SetLastError($"{MapSecureFileTransferMessageType(messageType)}_secure_envelope_invalid");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason($"{MapSecureFileTransferMessageType(messageType)}_secure_envelope_invalid");
            LocalOperationalLog.Warn(
                "SessionSecurity",
                $"event=filetransfer_message_rejected; message_type={MapSecureFileTransferMessageType(messageType)}; reason=secure_envelope_invalid; session_id={sessionId.Value}; source={source ?? "(none)"}; expected_source={expectedSender}; msg_id={env.MessageId}; ex={ex.GetType().Name}");
            Log($"FileTransfer secure envelope rejected (type={messageType}, msg_id={env.MessageId}, reason=secure_envelope_invalid, ex={ex.GetType().Name})");
            return false;
        }

        SessionReplaySequenceResult replay;
        lock (controlSecureStateGate)
        {
            replay = inboundFileTransferReplayWindow.EvaluateAndTrack(securePayload.Metadata.Sequence);
        }

        if (replay != SessionReplaySequenceResult.Accepted)
        {
            var replayReason = replay switch
            {
                SessionReplaySequenceResult.Duplicate => "replay_duplicate",
                SessionReplaySequenceResult.Stale => "replay_stale",
                SessionReplaySequenceResult.TooFarAhead => "replay_too_far_ahead",
                _ => "replay_invalid",
            };
            NknRuntimeDiagnostics.SetLastError($"{MapSecureFileTransferMessageType(messageType)}_{replayReason}");
            NknRuntimeDiagnostics.SetLastEnvelopeDropReason($"{MapSecureFileTransferMessageType(messageType)}_{replayReason}");
            LocalOperationalLog.Warn(
                "SessionSecurity",
                $"event=filetransfer_message_rejected; message_type={MapSecureFileTransferMessageType(messageType)}; reason={replayReason}; session_id={sessionId.Value}; source={source ?? "(none)"}; sequence={securePayload.Metadata.Sequence}; msg_id={env.MessageId}");
            Log($"FileTransfer secure envelope rejected (type={messageType}, msg_id={env.MessageId}, reason={replayReason}, seq={securePayload.Metadata.Sequence})");
            return false;
        }

        if (captureEvidence && messageType == MsgType.FileTransferDataFrame)
        {
            evidence = CaptureFileTransferSecurityEvidence(securityContext, securePayload.Metadata, env.Payload);
        }

        RaiseSessionLivenessProof(
            securePayload.Metadata.SessionId.Value,
            generation: 0,
            securePayload.Metadata.Sequence,
            MapSecureFileTransferMessageType(messageType),
            channel?.ToString().ToLowerInvariant() ?? "file_transfer");
        return true;
    }

    private bool TryValidateFileTransferSecureMetadata(
        string messageType,
        SessionSecureEnvelopeMetadata metadata,
        string transferId,
        string messageId)
    {
        var normalizedTransferId = NormalizeRequiredFileTransferId(transferId);
        var normalizedMetadataTransferId = string.IsNullOrWhiteSpace(metadata.RequestId) ? null : metadata.RequestId.Trim();
        if (string.Equals(normalizedMetadataTransferId, normalizedTransferId, StringComparison.Ordinal))
        {
            return true;
        }

        NknRuntimeDiagnostics.SetLastError($"{messageType}_secure_transfer_id_mismatch");
        NknRuntimeDiagnostics.SetLastEnvelopeDropReason($"{messageType}_secure_transfer_id_mismatch");
        LocalOperationalLog.Warn(
            "SessionSecurity",
            $"event=filetransfer_message_rejected; message_type={messageType}; reason=secure_transfer_id_mismatch; transfer_id={normalizedTransferId}; secure_transfer_id={normalizedMetadataTransferId ?? "(none)"}");
        Log($"FileTransfer secure envelope rejected (type={messageType}, msg_id={messageId}, reason=secure_transfer_id_mismatch)");
        return false;
    }

    private bool TryValidateFileTransferMessageSession(
        string messageType,
        string? messageSessionId,
        string transferId,
        string messageId,
        string? source,
        NknBridgeChannel? channel = null)
    {
        var expectedSessionId = currentSessionSecurityState.SessionId?.Value;
        var expectedSource = ResolveExpectedRemoteFileTransferSourceForMessage(messageType, source, channel);
        var normalizedMessageSessionId = string.IsNullOrWhiteSpace(messageSessionId) ? null : messageSessionId.Trim();
        var normalizedTransferId = NormalizeRequiredFileTransferId(transferId);
        var normalizedSource = string.IsNullOrWhiteSpace(source) ? null : source.Trim();
        string failureReason;

        if (string.IsNullOrWhiteSpace(normalizedMessageSessionId))
        {
            failureReason = "missing_session_id";
        }
        else if (string.IsNullOrWhiteSpace(expectedSessionId))
        {
            failureReason = "session_unavailable";
        }
        else if (!string.Equals(normalizedMessageSessionId, expectedSessionId, StringComparison.Ordinal))
        {
            failureReason = "session_id_mismatch";
        }
        else if (!string.IsNullOrWhiteSpace(expectedSource) && string.IsNullOrWhiteSpace(normalizedSource))
        {
            failureReason = "missing_source_identity";
        }
        else if (!string.IsNullOrWhiteSpace(expectedSource) &&
                 !AddressMatchesForSessionPolicy(normalizedSource, expectedSource))
        {
            failureReason = "source_identity_mismatch";
        }
        else
        {
            return true;
        }

        NknRuntimeDiagnostics.SetLastError($"{messageType}_{failureReason}");
        NknRuntimeDiagnostics.SetLastEnvelopeDropReason($"{messageType}_{failureReason}");
        LocalOperationalLog.Warn(
            "SessionSecurity",
            $"event=filetransfer_message_rejected; message_type={messageType}; reason={failureReason}; session_id={normalizedMessageSessionId ?? "(none)"}; expected_session_id={expectedSessionId ?? "(none)"}; transfer_id={normalizedTransferId}; source={normalizedSource ?? "(none)"}; expected_source={expectedSource ?? "(none)"}");
        Log($"FileTransfer message rejected (type={messageType}, msg_id={messageId}, reason={failureReason}, transfer_id={normalizedTransferId})");
        return false;
    }

    private string? ResolveExpectedRemoteFileTransferSenderForMessage(
        MsgType messageType,
        string? source,
        NknBridgeChannel? channel)
    {
        if (messageType == MsgType.FileTransferChunk)
        {
            return ResolveExpectedRemoteBulkPeerAddressForCurrentSession();
        }

        if (messageType == MsgType.FileTransferDataFrame &&
            channel == NknBridgeChannel.Bulk)
        {
            return ResolveExpectedRemoteBulkPeerAddressForCurrentSession();
        }

        if (messageType == MsgType.FileTransferDataFrame &&
            SourceMatchesExpectedRemoteBulkPeer(source))
        {
            return ResolveExpectedRemoteBulkPeerAddressForCurrentSession();
        }

        if (IsBulkDuplicatedFileTransferLifecycleMessage(messageType) &&
            channel == NknBridgeChannel.Bulk)
        {
            return ResolveExpectedRemoteBulkPeerAddressForCurrentSession();
        }

        if (IsBulkDuplicatedFileTransferLifecycleMessage(messageType) &&
            SourceMatchesExpectedRemoteBulkPeer(source))
        {
            return ResolveExpectedRemoteBulkPeerAddressForCurrentSession();
        }

        return ResolveExpectedRemotePeerAddressForCurrentSession();
    }

    private string? ResolveExpectedRemoteFileTransferSourceForMessage(
        string messageType,
        string? source,
        NknBridgeChannel? channel)
    {
        if (string.Equals(messageType, "file_transfer_chunk", StringComparison.Ordinal))
        {
            return ResolveExpectedRemoteBulkPeerAddressForCurrentSession();
        }

        if (string.Equals(messageType, "file_transfer_data_frame", StringComparison.Ordinal) &&
            channel == NknBridgeChannel.Bulk)
        {
            return ResolveExpectedRemoteBulkPeerAddressForCurrentSession();
        }

        if (string.Equals(messageType, "file_transfer_data_frame", StringComparison.Ordinal) &&
            SourceMatchesExpectedRemoteBulkPeer(source))
        {
            return ResolveExpectedRemoteBulkPeerAddressForCurrentSession();
        }

        if (IsBulkDuplicatedFileTransferLifecycleMessage(messageType) &&
            channel == NknBridgeChannel.Bulk)
        {
            return ResolveExpectedRemoteBulkPeerAddressForCurrentSession();
        }

        if (IsBulkDuplicatedFileTransferLifecycleMessage(messageType) &&
            SourceMatchesExpectedRemoteBulkPeer(source))
        {
            return ResolveExpectedRemoteBulkPeerAddressForCurrentSession();
        }

        return ResolveExpectedRemotePeerAddressForCurrentSession();
    }

    private static bool IsBulkDuplicatedFileTransferLifecycleMessage(string messageType)
        => string.Equals(messageType, "file_transfer_cancel", StringComparison.Ordinal) ||
           string.Equals(messageType, "file_transfer_error", StringComparison.Ordinal) ||
           string.Equals(messageType, "file_transfer_complete", StringComparison.Ordinal) ||
           string.Equals(messageType, "file_transfer_pause_control", StringComparison.Ordinal) ||
           string.Equals(messageType, "file_transfer_transport_epoch", StringComparison.Ordinal) ||
           string.Equals(messageType, "file_transfer_transport_probe", StringComparison.Ordinal) ||
           string.Equals(messageType, "file_transfer_repair_proof", StringComparison.Ordinal);

    private static bool IsBulkDuplicatedFileTransferLifecycleMessage(MsgType messageType)
        => messageType is MsgType.FileTransferCancel or
            MsgType.FileTransferError or
            MsgType.FileTransferComplete or
            MsgType.FileTransferPauseControl or
            MsgType.FileTransferTransportEpoch or
            MsgType.FileTransferTransportProbe or
            MsgType.FileTransferRepairProof;

    private bool SourceMatchesExpectedRemoteBulkPeer(string? source)
    {
        var expectedBulkSource = ResolveExpectedRemoteBulkPeerAddressForCurrentSession();
        var normalizedSource = string.IsNullOrWhiteSpace(source) ? null : source.Trim();
        var normalizedExpectedBulkSource = string.IsNullOrWhiteSpace(expectedBulkSource) ? null : expectedBulkSource.Trim();
        return !string.IsNullOrWhiteSpace(normalizedSource) &&
               !string.IsNullOrWhiteSpace(normalizedExpectedBulkSource) &&
               string.Equals(normalizedSource, normalizedExpectedBulkSource, StringComparison.Ordinal);
    }

    private PeerAddress ResolveLocalPeerAddressForSecureEnvelope()
    {
        if (PeerAddress.TryParse(LocalPeerAddress, out var localAddress))
        {
            return localAddress;
        }

        throw new InvalidOperationException("Local peer address is not available for secure control payloads.");
    }

    private PeerAddress ResolveLocalMediaPeerAddressForSecureEnvelope()
    {
        var mediaAddress = string.IsNullOrWhiteSpace(client.MediaAddress) ? LocalPeerAddress : client.MediaAddress;
        if (PeerAddress.TryParse(mediaAddress, out var localAddress))
        {
            return localAddress;
        }

        throw new InvalidOperationException("Local media peer address is not available for secure screen-share payloads.");
    }

    private PeerAddress ResolveLocalBulkPeerAddressForSecureEnvelope()
    {
        var bulkAddress = string.IsNullOrWhiteSpace(client.BulkAddress) ? LocalPeerAddress : client.BulkAddress;
        if (PeerAddress.TryParse(bulkAddress, out var localAddress))
        {
            return localAddress;
        }

        throw new InvalidOperationException("Local bulk peer address is not available for secure file-transfer payloads.");
    }

    private byte[] GetControlSessionSharedKeyOrThrow()
    {
        lock (controlSecureStateGate)
        {
            if (controlSessionSharedKey is null || controlSessionSharedKey.Length == 0)
            {
                throw new InvalidOperationException("Session shared key is not available.");
            }

            return controlSessionSharedKey.AsSpan().ToArray();
        }
    }

    private byte[]? TryGetControlSessionSharedKey()
    {
        lock (controlSecureStateGate)
        {
            return controlSessionSharedKey is null || controlSessionSharedKey.Length == 0
                ? null
                : controlSessionSharedKey.AsSpan().ToArray();
        }
    }

    private void SetControlSessionSharedKey(byte[] sharedKey)
        => InstallControlSessionSharedKey(sharedKey, null, null);

    private void InstallControlSessionSharedKey(byte[] sharedKey, string? sessionId, byte[]? approvalBytes)
    {
        ArgumentNullException.ThrowIfNull(sharedKey);
        RetireFallbackListenerPreparation();

        lock (controlSecureStateGate)
        {
            sessionPreparationLifecycle.InstallKey(approvalBytes is { Length: > 0 } ? sessionId : null);
            RetireFileTransferSecurityContextLocked();
            if (controlSessionSharedKey is not null)
            {
                CryptographicOperations.ZeroMemory(controlSessionSharedKey);
            }

            if (fileTransferSessionSharedKey is not null)
            {
                CryptographicOperations.ZeroMemory(fileTransferSessionSharedKey);
            }

            controlSessionSharedKey = sharedKey.AsSpan().ToArray();
            fileTransferSessionSharedKey = SessionKeyDerivation.DeriveFileTransferKey(sharedKey);
            nextOutboundControlSecureSequence = 0;
            nextOutboundChatSecureSequence = 0;
            nextOutboundLifecycleSecureSequence = 0;
            nextOutboundScreenShareSecureSequence = 0;
            nextOutboundFileTransferSecureSequence = 0;
            inboundChatReplayWindow.Reset();
            inboundControlReplayWindow.Reset();
            inboundLifecycleReplayWindow.Reset();
            inboundScreenShareReplayWindow.Reset();
            inboundFileTransferReplayWindow.Reset();
            ClearActiveFileTransferRuntimeTrackingLocked("control_session_key_reset");
            issuedFileOfferIds.Clear();
            receivedFileOfferInstances.Clear();
            fileTransferStates.Clear();
            fileFallbackOffers = [];
            fileTransferTerminalTombstones.Clear();
            fileTransferCompleteEchoLastSent.Clear();
            InstallFileTransferSecurityContextLocked(sessionId, approvalBytes);
        }

        ClearFileTransferDataSessionRemoteOpenSuppressed();
        ResetInboundFileTransferDispatchQueue();
    }

    private void ResetControlSecureState()
    {
        RetireFallbackListenerPreparation();
        lock (controlSecureStateGate)
        {
            sessionPreparationLifecycle.ResetKey();
            RetireFileTransferSecurityContextLocked();
            if (controlSessionSharedKey is not null)
            {
                CryptographicOperations.ZeroMemory(controlSessionSharedKey);
                controlSessionSharedKey = null;
            }

            if (fileTransferSessionSharedKey is not null)
            {
                CryptographicOperations.ZeroMemory(fileTransferSessionSharedKey);
                fileTransferSessionSharedKey = null;
            }

            nextOutboundControlSecureSequence = 0;
            nextOutboundChatSecureSequence = 0;
            nextOutboundLifecycleSecureSequence = 0;
            nextOutboundScreenShareSecureSequence = 0;
            nextOutboundFileTransferSecureSequence = 0;
            inboundChatReplayWindow.Reset();
            inboundControlReplayWindow.Reset();
            inboundLifecycleReplayWindow.Reset();
            inboundScreenShareReplayWindow.Reset();
            inboundFileTransferReplayWindow.Reset();
            ClearActiveFileTransferRuntimeTrackingLocked("control_secure_state_reset");
            issuedFileOfferIds.Clear();
            receivedFileOfferInstances.Clear();
            fileTransferStates.Clear();
            fileFallbackOffers = [];
            fileTransferTerminalTombstones.Clear();
            fileTransferCompleteEchoLastSent.Clear();
        }

        ClearFileTransferDataSessionRemoteOpenSuppressed();
        ResetInboundFileTransferDispatchQueue();
    }

    private void ClearFileTransferDataSessionRemoteOpenSuppressed()
    {
        lock (gate)
        {
            fileTransferDataSessionRemoteOpenSuppressed.Clear();
        }
    }

    private byte[] GetFileTransferSessionSharedKeyOrThrow()
    {
        lock (controlSecureStateGate)
        {
            if (fileTransferSessionSharedKey is null || fileTransferSessionSharedKey.Length == 0)
            {
                if (controlSessionSharedKey is { Length: > 0 })
                {
                    fileTransferSessionSharedKey = SessionKeyDerivation.DeriveFileTransferKey(controlSessionSharedKey);
                    LocalOperationalLog.Warn(
                        "SessionSecurity",
                        "event=filetransfer_session_key_rederived_from_control_key; reason=filetransfer_key_missing_control_key_current");
                }
                else
                {
                    throw new InvalidOperationException("File transfer session shared key is not available.");
                }
            }

            return fileTransferSessionSharedKey.AsSpan().ToArray();
        }
    }

    private bool TryValidateAndTrackFileTransferMessage(
        MsgType messageType,
        string transferId,
        bool inbound,
        bool applyStateChange,
        out string failureReason,
        FileTransferContentTerminalCapture? terminalContentOwner = null)
        => TryTrackFileTransferMessage(messageType, transferId, inbound, applyStateChange, out failureReason, terminalContentOwner, null);

    private bool TryTrackFileTransferMessage(MsgType messageType, string transferId, bool inbound, bool applyStateChange,
        out string failureReason, FileTransferContentTerminalCapture? terminalContentOwner, FileTransferOfferV2? inboundOffer,
        FileTransferAcceptV1? inboundAccept = null)
    {
        var normalizedTransferId = NormalizeRequiredFileTransferId(transferId);

        lock (controlSecureStateGate)
        {
            if (!TryGetNextFileTransferState(messageType, normalizedTransferId, inbound, out var nextState, out failureReason))
            {
                return false;
            }

            if (applyStateChange)
            {
                if (inboundOffer is not null)
                {
                    var reused = !issuedFileOfferIds.Add(normalizedTransferId);
                    if (reused && inboundOffer.OfferInstanceId is null) { failureReason = "ambiguous_legacy_offer"; return false; }
                    if (inboundOffer.OfferInstanceId is { } wireId && !receivedFileOfferInstances.Add((normalizedTransferId, wireId)))
                    {
                        failureReason = "retired_offer_instance";
                        return false;
                    }
                    nextState = nextState with { InboundOffer = inboundOffer, WireOfferId = inboundOffer.OfferInstanceId,
                        ServiceOfferId = inboundOffer.OfferInstanceId ?? Guid.NewGuid(), RequireOfferId = reused };
                }
                if (inboundAccept is { OfferInstanceId: not null })
                    nextState = nextState with { RecordedAccept = inboundAccept };
                CommitFileTransferStateLocked(normalizedTransferId, nextState, terminalContentOwner);
            }

            return true;
        }
    }

    private bool TryValidateAndTrackFileTransferDataFrame(
        FileTransferDataFrame frame,
        bool inbound,
        bool applyStateChange,
        out string failureReason,
        FileTransferContentTerminalCapture? terminalContentOwner = null)
    {
        var normalizedTransferId = NormalizeRequiredFileTransferId(frame.TransferId);

        lock (controlSecureStateGate)
        {
            if (!TryGetNextFileTransferDataFrameState(frame, normalizedTransferId, inbound, out var nextState, out failureReason))
            {
                return false;
            }

            if (applyStateChange && !IsBootstrapEvidenceOnlyDataFrame(frame))
            {
                CommitFileTransferStateLocked(normalizedTransferId, nextState, terminalContentOwner);
            }

            return true;
        }
    }

    private void TrackOutboundFileTransferDataFrameLifecycle(FileTransferDataFrame frame,
        TransportFileTransferDataSession? originatingDataSession = null)
    {
        if (!TryValidateAndTrackFileTransferDataFrame(frame, inbound: false, applyStateChange: true, out var failureReason,
            originatingDataSession is null ? null : new FileTransferContentTerminalCapture(originatingDataSession)))
        {
            var level = IsBenignLateFileTransferDataFrameRejection(frame, failureReason) ? "Info" : "Warn";
            var message =
                $"event=filetransfer_data_frame_state_race; transport=nkn; frame_type={frame.Type}; reason={failureReason}; transfer_id={frame.TransferId}; session_id={frame.SessionId}; source={LocalPeerAddress}";
            if (string.Equals(level, "Info", StringComparison.Ordinal))
            {
                LocalOperationalLog.Info("SessionSecurity", message);
            }
            else
            {
                LocalOperationalLog.Warn("SessionSecurity", message);
            }
        }
    }

    private bool TryGetNextFileTransferState(
        MsgType messageType,
        string transferId,
        bool inbound,
        out FileTransferTransportState nextState,
        out string failureReason)
    {
        var hasExisting = fileTransferStates.TryGetValue(transferId, out var currentState);
        nextState = default;
        failureReason = string.Empty;

        if (messageType == MsgType.FileTransferOffer)
        {
            if (hasExisting)
            {
                failureReason = currentState.IsTerminal ? "transfer_id_reused_after_terminal_state" : "duplicate_transfer_id";
                return false;
            }

            var initiatedLocally = !inbound;
            if (HasActiveFileTransferLocked(initiatedLocally))
            {
                failureReason = "concurrent_transfer_busy";
                return false;
            }

            nextState = new FileTransferTransportState(initiatedLocally, FileTransferTransportPhase.Offered)
                { OfferLifetime = new(currentSessionSecurityState.SessionId?.Value, transferId, initiatedLocally) };
            return true;
        }

        if (!hasExisting)
        {
            if (messageType == MsgType.FileTransferCancel &&
                IsRecentTerminalFileTransferLocked(transferId, out var terminalPhase) &&
                terminalPhase == FileTransferTransportPhase.Canceled)
            {
                NknRuntimeDiagnostics.IncrementFileTransferDuplicateCancelAcked();
                nextState = fileTransferTerminalTombstones[transferId].Owner;
                return true;
            }

            failureReason = "unknown_transfer_id";
            return false;
        }

        if (currentState.IsTerminal)
        {
            if (messageType == MsgType.FileTransferCancel &&
                currentState.Phase == FileTransferTransportPhase.Canceled)
            {
                NknRuntimeDiagnostics.IncrementFileTransferDuplicateCancelAcked();
                nextState = currentState;
                return true;
            }

            failureReason = "transfer_already_terminal";
            return false;
        }

        if (messageType == MsgType.FileTransferAccept)
        {
            if (currentState.Phase != FileTransferTransportPhase.Offered)
            {
                failureReason = "accept_requires_offer";
                return false;
            }

            if (currentState.InitiatedLocally != inbound)
            {
                failureReason = inbound ? "unexpected_inbound_accept_for_remote_offer" : "unexpected_outbound_accept_for_local_offer";
                return false;
            }

            nextState = currentState with { Phase = FileTransferTransportPhase.Accepted };
            return true;
        }

        if (messageType == MsgType.FileTransferDecline)
        {
            if (currentState.Phase != FileTransferTransportPhase.Offered)
            {
                failureReason = "decline_requires_offer";
                return false;
            }

            if (currentState.InitiatedLocally != inbound)
            {
                failureReason = inbound ? "unexpected_inbound_decline_for_remote_offer" : "unexpected_outbound_decline_for_local_offer";
                return false;
            }

            nextState = currentState with { Phase = FileTransferTransportPhase.Declined };
            return true;
        }

        if (messageType == MsgType.FileTransferStart)
        {
            if (currentState.Phase != FileTransferTransportPhase.Accepted)
            {
                failureReason = "start_requires_accept";
                return false;
            }

            if (currentState.InitiatedLocally != !inbound)
            {
                failureReason = inbound ? "unexpected_inbound_start_for_local_receiver" : "unexpected_outbound_start_for_local_receiver";
                return false;
            }

            nextState = currentState with { Phase = FileTransferTransportPhase.Started };
            return true;
        }

        if (messageType == MsgType.FileTransferSessionOpen)
        {
            if (currentState.Phase is not FileTransferTransportPhase.Accepted
                and not FileTransferTransportPhase.Started
                and not FileTransferTransportPhase.Transferring)
            {
                failureReason = "session_open_requires_accept";
                return false;
            }

            if (currentState.InitiatedLocally != !inbound)
            {
                failureReason = inbound ? "unexpected_inbound_session_open_for_local_receiver" : "unexpected_outbound_session_open_for_local_receiver";
                return false;
            }

            nextState = currentState.Phase == FileTransferTransportPhase.Accepted
                ? currentState with { Phase = FileTransferTransportPhase.Started }
                : currentState;
            return true;
        }

        if (messageType == MsgType.FileTransferChunk)
        {
            if (currentState.Phase is not FileTransferTransportPhase.Started and not FileTransferTransportPhase.Transferring)
            {
                failureReason = "chunk_requires_start";
                return false;
            }

            if (currentState.InitiatedLocally != !inbound)
            {
                failureReason = inbound ? "unexpected_inbound_chunk_for_local_receiver" : "unexpected_outbound_chunk_for_local_receiver";
                return false;
            }

            nextState = currentState with { Phase = FileTransferTransportPhase.Transferring };
            return true;
        }

        if (messageType is MsgType.FileTransferWindowUpdate or MsgType.FileTransferMissingRange or MsgType.FileTransferPressureState)
        {
            if (currentState.Phase is not FileTransferTransportPhase.Accepted and not FileTransferTransportPhase.Started and not FileTransferTransportPhase.Transferring)
            {
                failureReason = messageType == MsgType.FileTransferWindowUpdate
                    ? "window_update_requires_start"
                    : messageType == MsgType.FileTransferMissingRange
                        ? "missing_range_requires_start"
                        : "pressure_state_requires_start";
                return false;
            }

            if (currentState.InitiatedLocally != inbound)
            {
                failureReason = messageType == MsgType.FileTransferWindowUpdate
                    ? (inbound ? "unexpected_inbound_window_update_for_local_receiver" : "unexpected_outbound_window_update_for_remote_receiver")
                    : messageType == MsgType.FileTransferMissingRange
                        ? (inbound ? "unexpected_inbound_missing_range_for_local_receiver" : "unexpected_outbound_missing_range_for_remote_receiver")
                        : (inbound ? "unexpected_inbound_pressure_state_for_local_receiver" : "unexpected_outbound_pressure_state_for_remote_receiver");
                return false;
            }

            nextState = currentState;
            return true;
        }

        if (messageType is MsgType.FileTransferPauseControl
            or MsgType.FileTransferHeartbeat
            or MsgType.FileTransferTransportEpoch
            or MsgType.FileTransferTransportProbe
            or MsgType.FileTransferRepairProof)
        {
            if (currentState.Phase is not FileTransferTransportPhase.Accepted
                and not FileTransferTransportPhase.Started
                and not FileTransferTransportPhase.Transferring)
            {
                failureReason = $"{MapSecureFileTransferMessageType(messageType)}_requires_accept";
                return false;
            }

            nextState = currentState;
            return true;
        }

        if (messageType == MsgType.FileTransferComplete)
        {
            if (currentState.Phase is not FileTransferTransportPhase.Started and not FileTransferTransportPhase.Transferring)
            {
                failureReason = "complete_requires_transfer";
                return false;
            }

            if (currentState.InitiatedLocally != inbound)
            {
                failureReason = inbound ? "unexpected_inbound_complete_for_remote_sender" : "unexpected_outbound_complete_for_local_sender";
                return false;
            }

            nextState = currentState with { Phase = FileTransferTransportPhase.Completed };
            return true;
        }

        if (messageType == MsgType.FileTransferCancel)
        {
            if (!CanTransitionToTerminalFileTransferState(currentState.Phase))
            {
                failureReason = "cancel_not_allowed_in_current_state";
                return false;
            }

            nextState = currentState with { Phase = FileTransferTransportPhase.Canceled };
            return true;
        }

        if (messageType == MsgType.FileTransferError)
        {
            if (!CanTransitionToTerminalFileTransferState(currentState.Phase))
            {
                failureReason = "error_not_allowed_in_current_state";
                return false;
            }

            nextState = currentState with { Phase = FileTransferTransportPhase.Failed };
            return true;
        }

        failureReason = "unsupported_message_type";
        return false;
    }

    private bool TryGetNextFileTransferDataFrameState(
        FileTransferDataFrame frame,
        string transferId,
        bool inbound,
        out FileTransferTransportState nextState,
        out string failureReason)
    {
        var hasExisting = fileTransferStates.TryGetValue(transferId, out var currentState);
        nextState = default;
        failureReason = string.Empty;

        if (!hasExisting)
        {
            var hasRecentTerminal = IsRecentTerminalFileTransferLocked(transferId, out var terminalPhase);
            failureReason = FileTransferV4TransportStateClassifier.ClassifyMissingTransferDataFrame(
                isSenderDataFrame: IsSenderDataFrame(frame),
                hasRecentTerminal,
                terminalPhase);
            return false;
        }

        if (currentState.IsTerminal)
        {
            failureReason = "transfer_already_terminal";
            return false;
        }

        // These redundant frames have no offer nonce. Reused IDs require the correlated lifecycle copies.
        if (currentState.RequireOfferId && frame is FileTransferCancelFrameV4 or FileTransferErrorFrameV4 or FileTransferCompleteFrameV4)
        {
            failureReason = "ambiguous_terminal_frame";
            return false;
        }

        if (frame is FileTransferCancelFrameV4)
        {
            if (currentState.Phase is not FileTransferTransportPhase.Accepted
                and not FileTransferTransportPhase.Started
                and not FileTransferTransportPhase.Transferring)
            {
                failureReason = "cancel_frame_requires_start";
                return false;
            }

            nextState = currentState with { Phase = FileTransferTransportPhase.Canceled };
            return true;
        }

        if (frame is FileTransferCompleteFrameV4)
        {
            if (currentState.Phase is not FileTransferTransportPhase.Started and not FileTransferTransportPhase.Transferring)
            {
                failureReason = "complete_frame_requires_transfer";
                return false;
            }

            if (currentState.InitiatedLocally != inbound)
            {
                failureReason = inbound ? "unexpected_inbound_complete_frame_for_remote_sender" : "unexpected_outbound_complete_frame_for_local_sender";
                return false;
            }

            nextState = currentState with { Phase = FileTransferTransportPhase.Completed };
            return true;
        }

        if (frame is FileTransferErrorFrameV4)
        {
            if (!CanTransitionToTerminalFileTransferState(currentState.Phase))
            {
                failureReason = "error_frame_not_allowed_in_current_state";
                return false;
            }

            nextState = currentState with { Phase = FileTransferTransportPhase.Failed };
            return true;
        }

        if (frame is FileTransferPauseControlFrameV4)
        {
            failureReason = "lifecycle_data_frame_unsupported";
            return false;
        }

        if (IsBootstrapEvidenceOnlyDataFrame(frame))
        {
            if (currentState.Phase is not FileTransferTransportPhase.Accepted
                and not FileTransferTransportPhase.Started
                and not FileTransferTransportPhase.Transferring)
            {
                failureReason = "bootstrap_control_requires_start";
                return false;
            }
            nextState = currentState;
            return true;
        }

        if (IsV6RecoveryControlDataFrame(frame))
        {
            if (currentState.Phase is not FileTransferTransportPhase.Accepted
                and not FileTransferTransportPhase.Started
                and not FileTransferTransportPhase.Transferring)
            {
                failureReason = "recovery_control_requires_start";
                return false;
            }

            nextState = currentState with { Phase = FileTransferTransportPhase.Transferring };
            return true;
        }

        if (IsSenderStateControlDataFrame(frame, currentState, inbound))
        {
            if (currentState.Phase is not FileTransferTransportPhase.Accepted
                and not FileTransferTransportPhase.Started
                and not FileTransferTransportPhase.Transferring)
            {
                failureReason = "state_control_requires_start";
                return false;
            }

            nextState = currentState with { Phase = FileTransferTransportPhase.Transferring };
            return true;
        }

        if (IsReceiverFeedbackDataFrame(frame, currentState, inbound))
        {
            if (currentState.Phase is not FileTransferTransportPhase.Accepted
                and not FileTransferTransportPhase.Started
                and not FileTransferTransportPhase.Transferring)
            {
                failureReason = "feedback_requires_start";
                return false;
            }

            nextState = currentState;
            return true;
        }

        if (frame is FileTransferStateFrameV4)
        {
            failureReason = inbound
                ? "unexpected_inbound_state_frame_direction"
                : "unexpected_outbound_state_frame_direction";
            return false;
        }

        if (IsSenderDataFrame(frame))
        {
            if (currentState.Phase is not FileTransferTransportPhase.Accepted
                and not FileTransferTransportPhase.Started
                and not FileTransferTransportPhase.Transferring)
            {
                failureReason = "data_frame_requires_start";
                return false;
            }

            if (currentState.InitiatedLocally != !inbound)
            {
                failureReason = inbound ? "unexpected_inbound_data_frame_for_local_sender" : "unexpected_outbound_data_frame_for_local_receiver";
                return false;
            }

            nextState = currentState with { Phase = FileTransferTransportPhase.Transferring };
            return true;
        }

        failureReason = "unsupported_data_frame_type";
        return false;
    }

    private bool ShouldEchoCancelForLateFileTransferDataFrame(FileTransferDataFrame frame, string failureReason)
    {
        if (frame is FileTransferCancelFrameV4 || IsBootstrapEvidenceOnlyDataFrame(frame))
        {
            return false;
        }

        if (failureReason == "post_terminal_late_frame_canceled")
        {
            return true;
        }

        return failureReason == "transfer_already_terminal" &&
               IsRecentTerminalFileTransferLocked(frame.TransferId, out var terminalPhase) &&
               terminalPhase == FileTransferTransportPhase.Canceled;
    }

    private bool ShouldEchoCompleteForLateFileTransferDataFrame(FileTransferDataFrame frame, string failureReason)
    {
        if (frame is FileTransferCompleteFrameV4 || IsBootstrapEvidenceOnlyDataFrame(frame))
        {
            return false;
        }

        if (failureReason is not ("post_completion_late_sender_frame" or "transfer_already_terminal" or "unknown_transfer_id"))
        {
            return false;
        }

        if (!IsSenderDataFrame(frame) &&
            !IsV6RecoveryControlDataFrame(frame) &&
            !IsReceiverFeedbackDataFrame(frame))
        {
            return false;
        }

        lock (controlSecureStateGate)
        {
            return TryGetCompletedFileTransferTombstoneMessageLocked(frame.TransferId, frame.SessionId, out _);
        }
    }

    private void ScheduleFileTransferCancelEcho(
        FileTransferDataFrame frame,
        string? source,
        NknBridgeChannel channel,
        string triggerReason)
    {
        var normalizedTransferId = NormalizeRequiredFileTransferId(frame.TransferId);
        var normalizedSessionId = string.IsNullOrWhiteSpace(frame.SessionId) ? CurrentSessionSecurityState.SessionId?.Value : frame.SessionId.Trim();
        if (string.IsNullOrWhiteSpace(normalizedSessionId))
        {
            return;
        }

        Guid? wireId;
        Func<bool>? owns;
        var now = DateTimeOffset.UtcNow;
        lock (controlSecureStateGate)
        {
            if (!IsRecentTerminalFileTransferLocked(normalizedTransferId, out var phase) || phase != FileTransferTransportPhase.Canceled ||
                !CaptureTerminalOwner(normalizedTransferId, null, true, out wireId, out owns) || owns is null) return;
            if (fileTransferCancelEchoLastSent.TryGetValue(normalizedTransferId, out var lastSent) &&
                now - lastSent < FileTransferCancelEchoMinInterval)
            {
                return;
            }

            fileTransferCancelEchoLastSent[normalizedTransferId] = now;
        }

        _ = Task.Run(
            async () =>
            {
                try
                {
                    using var timeout = new CancellationTokenSource(AckWaitTimeout);
                    await SendFileTransferCancelEnvelopeAsync(normalizedTransferId,
                            FileTransferPayloadCodec.Serialize(new FileTransferCancelV1
                            {
                                SessionId = normalizedSessionId,
                                TransferId = normalizedTransferId,
                                OfferInstanceId = wireId,
                                Reason = FileTransferResultCodes.CanceledLocal,
                            }), FileTransferResultCodes.CanceledLocal, timeout.Token, owns)
                        .ConfigureAwait(false);
                    LocalOperationalLog.Info(
                        "SessionSecurity",
                        $"event=filetransfer_cancel_echo_sent; transport=nkn; transfer_id={normalizedTransferId}; session_id={normalizedSessionId}; trigger_reason={triggerReason}; late_frame_type={frame.Type}; source={source ?? "(none)"}; lane={MapBridgeChannel(channel)}");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    LocalOperationalLog.Warn(
                        "SessionSecurity",
                        $"event=filetransfer_cancel_echo_failed; transport=nkn; transfer_id={normalizedTransferId}; session_id={normalizedSessionId}; trigger_reason={triggerReason}; late_frame_type={frame.Type}; error={ex.GetType().Name}");
                }
            },
            CancellationToken.None);
    }

    private void ScheduleFileTransferCompleteEcho(
        FileTransferDataFrame frame,
        string? source,
        NknBridgeChannel channel,
        string triggerReason)
    {
        var normalizedTransferId = NormalizeRequiredFileTransferId(frame.TransferId);
        var normalizedSessionId = string.IsNullOrWhiteSpace(frame.SessionId) ? CurrentSessionSecurityState.SessionId?.Value : frame.SessionId.Trim();
        if (string.IsNullOrWhiteSpace(normalizedSessionId))
        {
            return;
        }

        FileTransferCompleteV1 complete;
        var now = DateTimeOffset.UtcNow;
        lock (controlSecureStateGate)
        {
            if (!TryGetCompletedFileTransferTombstoneMessageLocked(normalizedTransferId, normalizedSessionId, out complete))
            {
                return;
            }

            if (fileTransferCompleteEchoLastSent.TryGetValue(normalizedTransferId, out var lastSent) &&
                now - lastSent < FileTransferCompleteEchoMinInterval)
            {
                return;
            }

            fileTransferCompleteEchoLastSent[normalizedTransferId] = now;
        }

        _ = Task.Run(
            async () =>
            {
                try
                {
                    using var timeout = new CancellationTokenSource(AckWaitTimeout);
                    await SendCompletedFileTransferTombstoneEchoAsync(complete, timeout.Token).ConfigureAwait(false);
                    LocalOperationalLog.Info(
                        "SessionSecurity",
                        $"event=filetransfer_complete_echo_sent; transport=nkn; transfer_id={normalizedTransferId}; session_id={normalizedSessionId}; trigger_reason={triggerReason}; late_frame_type={frame.Type}; source={source ?? "(none)"}; lane={MapBridgeChannel(channel)}");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    LocalOperationalLog.Warn(
                        "SessionSecurity",
                        $"event=filetransfer_complete_echo_failed; transport=nkn; transfer_id={normalizedTransferId}; session_id={normalizedSessionId}; trigger_reason={triggerReason}; late_frame_type={frame.Type}; error={ex.GetType().Name}");
                }
            },
            CancellationToken.None);
    }

    private async Task SendCompletedFileTransferTombstoneEchoAsync(FileTransferCompleteV1 complete, CancellationToken ct)
    {
        if (!TryGetCurrentEnvelopeCode(out var envelopeCode))
        {
            throw new InvalidOperationException("Session context is not set.");
        }

        if (string.IsNullOrWhiteSpace(remoteEndpoint))
        {
            throw new InvalidOperationException("Remote endpoint is not known yet.");
        }

        var normalizedTransferId = NormalizeRequiredFileTransferId(complete.TransferId);
        var plaintextPayload = FileTransferPayloadCodec.Serialize(complete);
        var controlPayload = CreateSecureFileTransferPayload(MsgType.FileTransferComplete, normalizedTransferId, plaintextPayload);
        var controlEnvelope = CreateEnvelope(envelopeCode, MsgType.FileTransferComplete, controlPayload, replyTo: null);
        var controlTask = SendFileTransferLifecycleCopyAsync(
            MsgType.FileTransferComplete,
            remoteEndpoint,
            controlEnvelope,
            useBulkLane: false,
            lane: "control_echo",
            ct);

        Task<LifecycleCopySendResult>? bulkTask = null;
        if (!string.IsNullOrWhiteSpace(remoteBulkEndpoint))
        {
            var bulkPayload = CreateSecureFileTransferPayload(
                MsgType.FileTransferComplete,
                normalizedTransferId,
                plaintextPayload,
                useBulkIdentity: true);
            var bulkEnvelope = CreateEnvelope(envelopeCode, MsgType.FileTransferComplete, bulkPayload, replyTo: null);
            bulkTask = SendFileTransferLifecycleCopyAsync(
                MsgType.FileTransferComplete,
                remoteBulkEndpoint,
                bulkEnvelope,
                useBulkLane: true,
                lane: "bulk_echo",
                ct);
        }

        var controlResult = await controlTask.ConfigureAwait(false);
        var bulkResult = bulkTask is null
            ? new LifecycleCopySendResult("bulk_echo", false, null)
            : await bulkTask.ConfigureAwait(false);
        if (!controlResult.Succeeded && !bulkResult.Succeeded)
        {
            throw controlResult.Error ?? bulkResult.Error ?? new InvalidOperationException("File-transfer completion echo failed on all lanes.");
        }
    }

    private static bool IsSenderDataFrame(FileTransferDataFrame frame)
        => frame is FileTransferManifestFrameV4
            or FileTransferChunkBatchFrameV4;

    private static bool ShouldUseDedicatedChunkDispatchForFileTransferDataFrame(FileTransferDataFrame frame)
        => IsSenderDataFrame(frame);

    private static bool IsSenderStateControlDataFrame(
        FileTransferDataFrame frame,
        FileTransferTransportState currentState,
        bool inbound)
        => frame is FileTransferStateFrameV4 state &&
           currentState.InitiatedLocally == !inbound &&
           (state.TransferPaused || !string.IsNullOrWhiteSpace(state.TransferPauseReason));

    private static bool IsReceiverFeedbackDataFrame(
        FileTransferDataFrame frame,
        FileTransferTransportState currentState,
        bool inbound)
        => frame is FileTransferStateFrameV4 &&
           currentState.InitiatedLocally == inbound;

    private static bool IsReceiverFeedbackDataFrame(FileTransferDataFrame frame)
        => frame is FileTransferStateFrameV4;

    private static bool IsV6RecoveryControlDataFrame(FileTransferDataFrame frame)
        => frame is FileTransferTransportEpochFrameV6
            or FileTransferTransportProbeFrameV6
            or FileTransferRuntimeUnlockPreCommitProbeFrame
            or FileTransferRuntimeUnlockPreCommitProbeAckFrame
            or FileTransferFallbackTailYieldFrameV6
            or FileTransferFrontierRequestFrameV6
            or FileTransferRepairProofFrameV6;

    private static bool IsCorrelatedBootstrapDataFrame(FileTransferDataFrame frame)
        => frame is FileTransferFallbackBootstrapFrameV6 ||
           frame is FileTransferTransportEpochFrameV6 epoch && epoch.RecoveryMode == FileTransferBootstrapCorrelation.RecoveryMode;

    private static bool IsTerminalDataFrame(FileTransferDataFrame frame)
        => frame is FileTransferCompleteFrameV4
            or FileTransferCancelFrameV4
            or FileTransferErrorFrameV4;

    private static string MapFileTransferTerminalPhase(FileTransferTransportPhase phase)
        => phase switch
        {
            FileTransferTransportPhase.Completed => "completed",
            FileTransferTransportPhase.Declined => "declined",
            FileTransferTransportPhase.Canceled => "canceled",
            FileTransferTransportPhase.Failed => "failed",
            _ => "unknown",
        };

    private static class FileTransferV4TransportStateClassifier
    {
        public static string ClassifyMissingTransferDataFrame(
            bool isSenderDataFrame,
            bool hasRecentTerminal,
            FileTransferTransportPhase terminalPhase)
        {
            if (hasRecentTerminal &&
                terminalPhase == FileTransferTransportPhase.Canceled)
            {
                return "post_terminal_late_frame_canceled";
            }

            if (!isSenderDataFrame || !hasRecentTerminal)
            {
                return "unknown_transfer_id";
            }

            return terminalPhase == FileTransferTransportPhase.Completed
                ? "post_completion_late_sender_frame"
                : $"post_terminal_late_sender_frame_{MapFileTransferTerminalPhase(terminalPhase)}";
        }
    }

    private bool HasActiveFileTransferLocked(bool initiatedLocally)
    {
        foreach (var state in fileTransferStates.Values)
        {
            if (!state.IsTerminal && state.InitiatedLocally == initiatedLocally)
            {
                return true;
            }
        }

        return false;
    }

    private void CommitFileTransferStateLocked(string transferId, FileTransferTransportState nextState,
        FileTransferContentTerminalCapture? terminalContentOwner = null)
    {
        if (nextState.IsTerminal)
        {
            if (nextState.OfferLifetime is { End: FileOfferEnd.Live } owner)
                owner.End = nextState.Phase == FileTransferTransportPhase.Canceled ? FileOfferEnd.Canceled : FileOfferEnd.OtherTerminal;
            var diagnosticOwner = terminalContentOwner.HasValue ? terminalContentOwner.Value.Owner
                : fileTransferContentEvidenceSlot?.Owner;
            if (diagnosticOwner?.TransferId == transferId) { RetireFileTransferContentEvidenceLocked(diagnosticOwner); }
            PruneExpiredFileTransferTerminalTombstonesLocked();
            fileTransferTerminalTombstones[transferId] = new FileTransferTerminalTombstone(
                nextState.Phase,
                DateTimeOffset.UtcNow.UtcTicks,
                null,
                nextState.CorrelatedBootstrapSelected) { Owner = nextState };
            fileTransferStates.Remove(transferId);
            PublishFileFallbackOffersLocked();
            UnregisterActiveFileTransferRuntime(transferId);
            return;
        }

        fileTransferTerminalTombstones.Remove(transferId);
        SetFileTransferStateLocked(transferId, nextState);
        if (nextState.Phase is not FileTransferTransportPhase.Offered)
        {
            RegisterActiveFileTransferRuntime(transferId);
        }
    }

    private bool IsRecentTerminalFileTransferLocked(string transferId, out FileTransferTransportPhase terminalPhase)
    {
        PruneExpiredFileTransferTerminalTombstonesLocked();

        if (fileTransferTerminalTombstones.TryGetValue(transferId, out var tombstone))
        {
            terminalPhase = tombstone.Phase;
            return true;
        }

        terminalPhase = default;
        return false;
    }

    private void RememberFileTransferCompletedTombstoneMessage(string transferId, FileTransferCompleteV1 complete)
    {
        lock (controlSecureStateGate)
        {
            PruneExpiredFileTransferTerminalTombstonesLocked();
            if (!fileTransferTerminalTombstones.TryGetValue(transferId, out var tombstone) ||
                tombstone.Phase != FileTransferTransportPhase.Completed)
            {
                return;
            }

            fileTransferTerminalTombstones[transferId] = tombstone with { CompleteMessage = complete };
        }
    }

    private bool TryGetCompletedFileTransferTombstoneMessageLocked(
        string transferId,
        string? sessionId,
        out FileTransferCompleteV1 complete)
    {
        var normalizedTransferId = NormalizeRequiredFileTransferId(transferId);
        PruneExpiredFileTransferTerminalTombstonesLocked();
        complete = default!;
        if (!fileTransferTerminalTombstones.TryGetValue(normalizedTransferId, out var tombstone) ||
            tombstone.Phase != FileTransferTransportPhase.Completed ||
            tombstone.CompleteMessage is null)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(sessionId) &&
            !string.Equals(tombstone.CompleteMessage.SessionId, sessionId.Trim(), StringComparison.Ordinal))
        {
            return false;
        }

        complete = tombstone.CompleteMessage;
        return true;
    }

    private void PruneExpiredFileTransferTerminalTombstonesLocked()
    {
        if (fileTransferTerminalTombstones.Count == 0)
        {
            return;
        }

        var cutoffTicks = DateTimeOffset.UtcNow.UtcTicks - FileTransferTerminalTombstoneRetention.Ticks;
        List<string>? expiredTransferIds = null;
        foreach (var entry in fileTransferTerminalTombstones)
        {
            if (entry.Value.CompletedUtcTicks > cutoffTicks)
            {
                continue;
            }

            expiredTransferIds ??= new List<string>();
            expiredTransferIds.Add(entry.Key);
        }

        if (expiredTransferIds is null)
        {
            return;
        }

        foreach (var expiredTransferId in expiredTransferIds)
        {
            fileTransferTerminalTombstones.Remove(expiredTransferId);
            fileTransferCompleteEchoLastSent.Remove(expiredTransferId);
        }
    }

    private static bool CanTransitionToTerminalFileTransferState(FileTransferTransportPhase phase)
        => phase is FileTransferTransportPhase.Offered or
            FileTransferTransportPhase.Accepted or
            FileTransferTransportPhase.Started or
            FileTransferTransportPhase.Transferring;

    private static string NormalizeRequiredFileTransferId(string? transferId)
    {
        if (string.IsNullOrWhiteSpace(transferId))
        {
            throw new ArgumentException("Transfer id is required.", nameof(transferId));
        }

        var normalized = transferId.Trim();
        if (normalized.Length == 0 || normalized.Length > FileTransferProtocol.MaxTransferIdLength)
        {
            throw new ArgumentException("Transfer id is invalid.", nameof(transferId));
        }

        return normalized;
    }

    private static string MapSecureControlMessageType(MsgType messageType)
    {
        return messageType switch
        {
            MsgType.ControlRequest => "control_request",
            MsgType.ControlResponse => "control_response",
            MsgType.ControlStart => "control_start",
            MsgType.ControlStop => "control_stop",
            MsgType.ControlInput => "control_input",
            MsgType.ControlAck => "control_ack",
            MsgType.ControlStateSnapshot => "control_state_snapshot",
            MsgType.ControlDisplayInfo => "control_display_info",
            MsgType.ScreenSharePressureState => "screenshare_pressure_state",
            MsgType.ScreenShareVideoStreamConfig => "screenshare_video_stream_config",
            MsgType.ScreenShareVideoKeyframeRequest => "screenshare_video_keyframe_request",
            MsgType.ScreenShareRecoveryReceipt => "screenshare_recovery_receipt",
            MsgType.ScreenShareCursorState => "screenshare_cursor_state",
            MsgType.TransportAccelerationOffer => "transport_acceleration_offer",
            MsgType.TransportAccelerationAnswer => "transport_acceleration_answer",
            MsgType.TransportAccelerationAnswerAck => "transport_acceleration_answer_ack",
            MsgType.SessionPreparationOffer => "session_preparation_offer",
            MsgType.SessionPreparationAnswer => "session_preparation_answer",
            MsgType.SessionPreparationAnswerAck => "session_preparation_answer_ack",
            MsgType.TransportAccelerationDown => "transport_acceleration_down",
            MsgType.TransportAccelerationPayerIntent => "transport_acceleration_payer_intent",
            _ => throw new ArgumentOutOfRangeException(nameof(messageType), messageType, "Unsupported secure control message type."),
        };
    }

    private static string MapSecureLifecycleMessageType(MsgType messageType)
    {
        return messageType switch
        {
            MsgType.Approve => "approve",
            MsgType.Reject => "reject",
            MsgType.SessionEnd => "session_end",
            MsgType.SessionHeartbeat => "session_heartbeat",
            _ => throw new ArgumentOutOfRangeException(nameof(messageType), messageType, "Unsupported secure lifecycle message type."),
        };
    }

    private static string MapSecureScreenShareMessageType(MsgType messageType)
    {
        return messageType switch
        {
            MsgType.ScreenShareFrame => "screenshare_frame",
            MsgType.ScreenShareStop => "screenshare_stop",
            _ => throw new ArgumentOutOfRangeException(nameof(messageType), messageType, "Unsupported secure screen-share message type."),
        };
    }

    private static string MapSecureFileTransferMessageType(MsgType messageType)
    {
        return messageType switch
        {
            MsgType.FileTransferOffer => "file_transfer_offer",
            MsgType.FileTransferAccept => "file_transfer_accept",
            MsgType.FileTransferDecline => "file_transfer_decline",
            MsgType.FileTransferStart => "file_transfer_start",
            MsgType.FileTransferChunk => "file_transfer_chunk",
            MsgType.FileTransferWindowUpdate => "file_transfer_window_update",
            MsgType.FileTransferMissingRange => "file_transfer_missing_range",
            MsgType.FileTransferPressureState => "file_transfer_pressure_state",
            MsgType.FileTransferCancel => "file_transfer_cancel",
            MsgType.FileTransferError => "file_transfer_error",
            MsgType.FileTransferComplete => "file_transfer_complete",
            MsgType.FileTransferSessionOpen => "file_transfer_session_open",
            MsgType.FileTransferDataFrame => "file_transfer_data_frame",
            MsgType.FileTransferPauseControl => "file_transfer_pause_control",
            MsgType.FileTransferHeartbeat => "file_transfer_heartbeat",
            MsgType.FileTransferTransportEpoch => "file_transfer_transport_epoch",
            MsgType.FileTransferTransportProbe => "file_transfer_transport_probe",
            MsgType.FileTransferRepairProof => "file_transfer_repair_proof",
            _ => throw new ArgumentOutOfRangeException(nameof(messageType), messageType, "Unsupported secure file-transfer message type."),
        };
    }

    private static string MapSecureChatMessageType() => "chat_message";

    private void DeliverFileTransferDataFrame(
        FileTransferDataFrame frame,
        NknBridgeChannel channel,
        FileTransferTransportKind receivedTransportKind,
        string? source,
        FileTransferFallbackTailYieldEvidence? yieldEvidence = null)
    {
        TransportFileTransferDataSession? session;
        var createdSession = false;
        var bootstrapEvidenceOnly = IsBootstrapEvidenceOnlyDataFrame(frame);
        lock (gate)
        {
            fileTransferDataSessions.TryGetValue(frame.TransferId, out var existingSession);
            session = existingSession;
            if (bootstrapEvidenceOnly &&
                (session is null || session.IsDisposed || session.SessionId != frame.SessionId))
            {
                LocalOperationalLog.Info("SessionSecurity",
                    $"event=filetransfer_data_frame_ignored; transport=nkn; transfer_id={frame.TransferId}; session_id={frame.SessionId}; frame_type={frame.Type}; reason=bootstrap_current_data_session_required");
                return;
            }
            if (session is not null &&
                session.IsDisposed)
            {
                fileTransferDataSessions.Remove(frame.TransferId);
                RemoveFileTransferRouteHintsForTransferUnsafe(frame.TransferId, frame.SessionId);
                LocalOperationalLog.Warn(
                    "SessionSecurity",
                    $"event=filetransfer_data_session_recreated; {FileTransferDiagnosticScopeEvidence.Format(frame.SessionId, frame.TransferId)}transport=nkn; transfer_id={frame.TransferId}; session_id={frame.SessionId}; frame_type={frame.Type}; chunk_index={GetFileTransferDataFrameChunkIndex(frame)}; reason=disposed_existing_session_on_deliver");
                session = null;
            }

            if (session is null)
            {
                if (fileTransferDataSessionRemoteOpenSuppressed.Contains(frame.TransferId))
                {
                    if (ShouldResumeSuppressedFileTransferDataSessionForV6RecoveryFrame(frame))
                    {
                        fileTransferDataSessionRemoteOpenSuppressed.Remove(frame.TransferId);
                        LocalOperationalLog.Info(
                            "SessionSecurity",
                            $"event=filetransfer_data_session_resume_required_reopened_for_v6_recovery_frame; transport=nkn; transfer_id={frame.TransferId}; session_id={frame.SessionId}; frame_type={frame.Type}; chunk_index={GetFileTransferDataFrameChunkIndex(frame)}; reason=v6_recovery_control_frame");
                    }
                    else
                    {
                        LocalOperationalLog.Warn(
                            "SessionSecurity",
                            $"event=filetransfer_data_frame_ignored; transport=nkn; transfer_id={frame.TransferId}; session_id={frame.SessionId}; frame_type={frame.Type}; chunk_index={GetFileTransferDataFrameChunkIndex(frame)}; reason=data_session_resume_required");
                        return;
                    }
                }

                session = new TransportFileTransferDataSession(
                    this,
                    frame.SessionId,
                    frame.TransferId,
                    ++fileTransferDataSessionNextGeneration);
                fileTransferDataSessions[frame.TransferId] = session;
                createdSession = true;
            }
            else if (!string.Equals(session.SessionId, frame.SessionId, StringComparison.Ordinal))
            {
                LocalOperationalLog.Warn(
                    "SessionSecurity",
                    $"event=filetransfer_data_frame_ignored; transport=nkn; transfer_id={frame.TransferId}; session_id={frame.SessionId}; frame_type={frame.Type}; chunk_index={GetFileTransferDataFrameChunkIndex(frame)}; reason=session_id_mismatch_existing_queue");
                return;
            }
        }

        if (createdSession)
        {
            session!.InitializeActivationPause("remote_open");
        }

        if (createdSession) RecheckPendingStartupTransferActivation();

        session!.Deliver(frame, channel, receivedTransportKind, source, yieldEvidence);
    }

    private void RaiseFileTransferFallbackTailYieldProofReceived(FileTransferFallbackTailYieldFrameV6 frame, string? peerId,
        FileTransferFallbackTailYieldEvidence? yieldEvidence)
        => FileTransferFallbackTailYieldProofReceived?.Invoke(
            this,
            new FileTransferFallbackTailYieldProofReceivedEventArgs(frame, peerId) { YieldEvidence = yieldEvidence });

    private static void LogFileTransferEnvelopeEvent(
        string direction,
        MsgType messageType,
        string transferId,
        string? source,
        string? effectiveTransport = null)
    {
        if (messageType == MsgType.FileTransferChunk)
        {
            return;
        }

        if (messageType == MsgType.FileTransferDataFrame &&
            !FileTransferDiagnosticLogPolicy.TraceEnabled)
        {
            return;
        }

        effectiveTransport ??= handlingTunaAcceleratedInboundMessage ? "tuna" : "nkn";
        var accelerated = string.Equals(effectiveTransport, "tuna", StringComparison.Ordinal) ? 1 : 0;
        LocalOperationalLog.Info(
            "SessionSecurity",
            $"event=filetransfer_envelope_{direction}; transport=nkn; effective_transport={effectiveTransport}; accelerated={accelerated}; message_type={MapSecureFileTransferMessageType(messageType)}; transfer_id={transferId}; source={source ?? "(none)"}");
    }

    private static void LogFileTransferChunkIngress(string transferId, int chunkIndex, int payloadBytes, NknBridgeChannel channel)
    {
        LocalOperationalLog.Info(
            "SessionSecurity",
            $"event=filetransfer_chunk_ingress; transport=nkn; transfer_id={transferId}; chunk_index={chunkIndex}; payload_bytes={payloadBytes}; bridge_channel={MapBridgeChannel(channel)}; dispatch_path=chunk");
    }

    private static void LogFileTransferChunkValidated(string transferId, int chunkIndex, int payloadBytes, NknBridgeChannel channel)
    {
        LocalOperationalLog.Info(
            "SessionSecurity",
            $"event=filetransfer_chunk_validated; transport=nkn; transfer_id={transferId}; chunk_index={chunkIndex}; payload_bytes={payloadBytes}; bridge_channel={MapBridgeChannel(channel)}; dispatch_path=chunk");
    }

    private static void LogFileTransferChunkDispatched(string transferId, int chunkIndex, int payloadBytes, NknBridgeChannel channel)
    {
        LocalOperationalLog.Info(
            "SessionSecurity",
            $"event=filetransfer_chunk_dispatched; transport=nkn; transfer_id={transferId}; chunk_index={chunkIndex}; payload_bytes={payloadBytes}; bridge_channel={MapBridgeChannel(channel)}; dispatch_path=chunk");
    }

    private static void LogFileTransferChunkRejected(string? transferId, int? chunkIndex, int payloadBytes, NknBridgeChannel channel, string reason)
    {
        LocalOperationalLog.Warn(
            "SessionSecurity",
            $"event=filetransfer_chunk_rejected; transport=nkn; transfer_id={transferId ?? "(unknown)"}; chunk_index={(chunkIndex?.ToString() ?? "(unknown)")}; payload_bytes={payloadBytes}; bridge_channel={MapBridgeChannel(channel)}; dispatch_path=chunk; reason={reason}");
    }

    private static int GetBase64PayloadBytes(string? dataBase64)
    {
        if (string.IsNullOrWhiteSpace(dataBase64))
        {
            return 0;
        }

        var normalized = dataBase64.Trim();
        var paddingCount = 0;
        if (normalized.EndsWith("==", StringComparison.Ordinal))
        {
            paddingCount = 2;
        }
        else if (normalized.EndsWith("=", StringComparison.Ordinal))
        {
            paddingCount = 1;
        }

        return Math.Max(0, (normalized.Length * 3 / 4) - paddingCount);
    }

    private static string MapBridgeChannel(NknBridgeChannel channel)
        => channel switch
        {
            NknBridgeChannel.Media => "media",
            NknBridgeChannel.Bulk => "bulk",
            _ => "control",
        };

    private void LogNknInboundEnvelopeReceived(NknIncomingMessage message, Envelope env)
    {
        if (message.Channel != NknBridgeChannel.Bulk &&
            !IsFileTransferMessageType(env.Type))
        {
            return;
        }

        if (env.Type == MsgType.FileTransferDataFrame &&
            !FileTransferDiagnosticLogPolicy.TraceEnabled)
        {
            return;
        }

        LogNknInboundEnvelopeEvidence("nkn_inbound_envelope_received", message, reason: null, env);
    }

    private void LogNknInboundEnvelopeDrop(NknIncomingMessage message, string reason, Envelope? env)
        => LogNknInboundEnvelopeEvidence("nkn_inbound_envelope_drop", message, reason, env);

    private void LogNknInboundEnvelopeEvidence(
        string eventName,
        NknIncomingMessage message,
        string? reason,
        Envelope? env)
    {
        var expectedSource = ResolveExpectedSourceForEnvelopeDiagnostics(env?.Type);
        var expectedSourceAvailable = string.IsNullOrWhiteSpace(expectedSource) ? 0 : 1;
        var sourceMatchesExpected = expectedSourceAvailable > 0 &&
            AddressMatchesForSessionPolicy(message.Source, expectedSource);
        LocalOperationalLog.Info(
            "NKN.Transport",
            $"event={eventName}; channel={MapBridgeChannel(message.Channel)}; reason={reason ?? "(none)"}; envelope_type={(env is null ? "(none)" : MapEnvelopeTypeForDiagnostics(env.Type))}; payload_len={message.Payload.Length}; envelope_payload_len={(env?.Payload.Length ?? 0)}; msg_id={env?.MessageId ?? "(none)"}; source_len={message.Source.Length}; source_matches_local={(IsSelfSource(message.Source) ? 1 : 0)}; expected_source_available={expectedSourceAvailable}; source_matches_expected={(sourceMatchesExpected ? 1 : 0)}; is_topic={(message.IsTopic ? 1 : 0)}");
    }

    private string? ResolveExpectedSourceForEnvelopeDiagnostics(MsgType? messageType)
    {
        if (messageType is null)
        {
            return null;
        }

        return messageType.Value switch
        {
            MsgType.FileTransferChunk or MsgType.FileTransferDataFrame => ResolveExpectedRemoteBulkPeerAddressForCurrentSession(),
            MsgType.ScreenShareFrame => ResolveExpectedRemoteMediaPeerAddressForCurrentSession(),
            MsgType.ScreenShareStop => ResolveExpectedRemotePeerAddressForCurrentSession(),
            _ => ResolveExpectedRemotePeerAddressForCurrentSession(),
        };
    }

    private static bool IsFileTransferMessageType(MsgType messageType)
        => messageType is MsgType.FileTransferOffer
            or MsgType.FileTransferAccept
            or MsgType.FileTransferDecline
            or MsgType.FileTransferStart
            or MsgType.FileTransferChunk
            or MsgType.FileTransferWindowUpdate
            or MsgType.FileTransferMissingRange
            or MsgType.FileTransferPressureState
            or MsgType.FileTransferCancel
            or MsgType.FileTransferError
            or MsgType.FileTransferComplete
            or MsgType.FileTransferSessionOpen
            or MsgType.FileTransferDataFrame
            or MsgType.FileTransferPauseControl
            or MsgType.FileTransferHeartbeat
            or MsgType.FileTransferTransportEpoch
            or MsgType.FileTransferTransportProbe
            or MsgType.FileTransferRepairProof;

    private static string MapEnvelopeTypeForDiagnostics(MsgType messageType)
        => IsFileTransferMessageType(messageType)
            ? MapSecureFileTransferMessageType(messageType)
            : messageType.ToString();

    private FileTransferOfferV2 EnsureFileTransferSessionId(FileTransferOfferV2 message)
        => message with
        {
            SessionId = ResolveControlSessionId(message.SessionId),
            TransferId = NormalizeRequiredFileTransferId(message.TransferId),
        };

    private FileTransferAcceptV1 EnsureFileTransferSessionId(FileTransferAcceptV1 message)
        => message with
        {
            SessionId = ResolveControlSessionId(message.SessionId),
            TransferId = NormalizeRequiredFileTransferId(message.TransferId),
        };

    private FileTransferDeclineV1 EnsureFileTransferSessionId(FileTransferDeclineV1 message)
        => message with
        {
            SessionId = ResolveControlSessionId(message.SessionId),
            TransferId = NormalizeRequiredFileTransferId(message.TransferId),
        };

    private FileTransferSessionOpenV2 EnsureFileTransferSessionId(FileTransferSessionOpenV2 message)
        => message with
        {
            SessionId = ResolveControlSessionId(message.SessionId),
            TransferId = NormalizeRequiredFileTransferId(message.TransferId),
        };

    private FileTransferCancelV1 EnsureFileTransferSessionId(FileTransferCancelV1 message)
        => message with
        {
            SessionId = ResolveControlSessionId(message.SessionId),
            TransferId = NormalizeRequiredFileTransferId(message.TransferId),
        };

    private FileTransferErrorV1 EnsureFileTransferSessionId(FileTransferErrorV1 message)
        => message with
        {
            SessionId = ResolveControlSessionId(message.SessionId),
            TransferId = NormalizeRequiredFileTransferId(message.TransferId),
        };

    private FileTransferCompleteV1 EnsureFileTransferSessionId(FileTransferCompleteV1 message)
        => message with
        {
            SessionId = ResolveControlSessionId(message.SessionId),
            TransferId = NormalizeRequiredFileTransferId(message.TransferId),
        };

    private FileTransferPauseControlV6 EnsureFileTransferSessionId(FileTransferPauseControlV6 message)
        => message with
        {
            SessionId = ResolveControlSessionId(message.SessionId),
            TransferId = NormalizeRequiredFileTransferId(message.TransferId),
        };

    private FileTransferHeartbeatV6 EnsureFileTransferSessionId(FileTransferHeartbeatV6 message)
        => message with
        {
            SessionId = ResolveControlSessionId(message.SessionId),
            TransferId = NormalizeRequiredFileTransferId(message.TransferId),
        };

    private FileTransferTransportEpochV6 EnsureFileTransferSessionId(FileTransferTransportEpochV6 message)
        => message with
        {
            SessionId = ResolveControlSessionId(message.SessionId),
            TransferId = NormalizeRequiredFileTransferId(message.TransferId),
        };

    private FileTransferTransportProbeV6 EnsureFileTransferSessionId(FileTransferTransportProbeV6 message)
        => message with
        {
            SessionId = ResolveControlSessionId(message.SessionId),
            TransferId = NormalizeRequiredFileTransferId(message.TransferId),
        };

    private FileTransferRepairProofV6 EnsureFileTransferSessionId(FileTransferRepairProofV6 message)
        => message with
        {
            SessionId = ResolveControlSessionId(message.SessionId),
            TransferId = NormalizeRequiredFileTransferId(message.TransferId),
        };

    private enum FileTransferTransportPhase
    {
        Offered = 0,
        Accepted = 1,
        Started = 2,
        Transferring = 3,
        Completed = 4,
        Declined = 5,
        Canceled = 6,
        Failed = 7,
    }

    // Written under controlSecureStateGate; read without nesting it inside gate.
    private volatile (FileOfferLifetime Owner, bool Admitted, FileAcceptReservation? Reservation)[] fileFallbackOffers = [];

    private void PublishFileFallbackOffersLocked()
    {
        var next = fileTransferStates.Values.Where(s => s.OfferLifetime is not null)
            .Select(s => (s.OfferLifetime!, s.Phase != FileTransferTransportPhase.Offered, s.AcceptReservation)).ToArray();
        lock (activationPausePublicationGate) fileFallbackOffers = next;
    }

    // A veto on unowned handshake work, not evidence that either file can change route.
    private bool HasDuplexFileOffers(string sessionId)
    {
        bool outbound = false, inbound = false;
        foreach (var (owner, _, _) in fileFallbackOffers)
        {
            if (owner.SessionId != sessionId || owner.End != FileOfferEnd.Live) continue;
            if (owner.InitiatedLocally) outbound = true;
            else inbound = true;
            if (outbound && inbound) return true;
        }
        return false;
    }

    private void SetFileTransferStateLocked(string transferId, FileTransferTransportState next)
    {
        var changed = !fileTransferStates.TryGetValue(transferId, out var previous) ||
            !ReferenceEquals(previous.OfferLifetime, next.OfferLifetime) ||
            !ReferenceEquals(previous.AcceptReservation, next.AcceptReservation) ||
            (previous.Phase == FileTransferTransportPhase.Offered) != (next.Phase == FileTransferTransportPhase.Offered);
        fileTransferStates[transferId] = next;
        if (changed) PublishFileFallbackOffersLocked();
    }

    private enum FileOfferEnd { Live, Canceled, OtherTerminal }

    private sealed class FileAcceptReservation { public volatile bool RolledBack; }

    private readonly record struct FileFallbackParticipant(FileOfferLifetime Owner, FileAcceptReservation? Reservation);

    private sealed class FileOfferLifetime(string? sessionId, string transferId, bool initiatedLocally)
    {
        public string? SessionId { get; } = sessionId;
        public string TransferId { get; } = transferId;
        public bool InitiatedLocally { get; } = initiatedLocally;
        public volatile FileOfferEnd End;
        // Under activationPausePublicationGate. A replacement offer, even with the same ID, does not inherit this.
        public long RetainedOrdinaryPauseGeneration { get; set; }
    }

    private readonly record struct FileTransferTransportState(
        bool InitiatedLocally,
        FileTransferTransportPhase Phase,
        bool CorrelatedBootstrapSelected = false)
    {
        public FileTransferOfferV2? InboundOffer { get; init; }
        public FileOfferLifetime? OfferLifetime { get; init; }
        public FileTransferAcceptV1? RecordedAccept { get; init; }
        public FileAcceptReservation? AcceptReservation { get; init; }
        public CancellationToken ConsentLifetime { get; init; }
        public bool AcceptWriteCompleted { get; init; }
        public Guid? WireOfferId { get; init; }
        public Guid? ServiceOfferId { get; init; }
        public bool RequireOfferId { get; init; }
        public string? BootstrapLocalIssuer { get; init; }

        public bool IsTerminal =>
            Phase is FileTransferTransportPhase.Completed or
                FileTransferTransportPhase.Declined or
                FileTransferTransportPhase.Canceled or
                FileTransferTransportPhase.Failed;
    }

    private readonly record struct FileTransferTerminalTombstone(
        FileTransferTransportPhase Phase,
        long CompletedUtcTicks,
        FileTransferCompleteV1? CompleteMessage,
        bool CorrelatedBootstrapSelected = false)
    {
        public FileTransferTransportState Owner { get; init; }
        public FileTransferDeclineV1? DeclineMessage { get; init; }
        public bool DeclineSendSuppressed { get; init; }
    }

    private readonly record struct InboundFileTransferDispatchWork(
        long Generation,
        long Order,
        MsgType Type,
        string TransferId,
        bool UsesDedicatedChunkDispatch,
        bool BlocksChunkDispatch,
        Action Dispatch,
        TaskCompletionSource<bool>? LifecycleCompletion);

    private void RegisterActiveFileTransferDataSession(string transferId)
    {
        if (regularV4PressureAdapter is { } realClient)
        {
            realClient.RegisterActiveFileTransferDataSession(transferId);
        }
    }

    private void RegisterActiveFileTransferRuntime(string transferId)
    {
        if (regularV4PressureAdapter is { } realClient)
        {
            realClient.RegisterActiveFileTransferRuntime(transferId);
        }
    }

    private void UnregisterActiveFileTransferRuntime(string transferId)
    {
        if (regularV4PressureAdapter is { } realClient)
        {
            realClient.UnregisterActiveFileTransferRuntime(transferId);
        }
    }

    private void ClearActiveFileTransferRuntimeTrackingLocked(string reason)
    {
        if (regularV4PressureAdapter is not { } realClient)
        {
            return;
        }

        foreach (var state in fileTransferStates.Values)
        {
            if (!state.IsTerminal && state.Phase is not FileTransferTransportPhase.Offered)
            {
                realClient.ClearActiveFileTransferRuntimeTransfers(reason);
                return;
            }
        }
    }

    private void UnregisterActiveFileTransferDataSession(string transferId)
    {
        if (regularV4PressureAdapter is { } realClient)
        {
            realClient.UnregisterActiveFileTransferDataSession(transferId);
        }
    }

    // Caller holds gate. Release the registration before another generation can open this ID.
    private void DetachFileTransferDataSessionLocked(TransportFileTransferDataSession session, bool requireLocalOpenForRemoteDelivery, string reason)
    {
        if (!fileTransferDataSessions.TryGetValue(session.TransferId, out var current) || !ReferenceEquals(current, session))
            return;
        if (requireLocalOpenForRemoteDelivery) fileTransferDataSessionRemoteOpenSuppressed.Add(session.TransferId);
        fileTransferDataSessions.Remove(session.TransferId);
        RemoveFileTransferRouteHintsForTransferUnsafe(session.TransferId, session.SessionId);
        fileTransferPostTunaFallbackHandoffEvidence.Remove(session.TransferId);
        LocalOperationalLog.Info(
            "SessionSecurity",
            $"event=filetransfer_data_session_removed; {FileTransferDiagnosticScopeEvidence.Format(session.SessionId, session.TransferId)}transport=nkn; transfer_id={session.TransferId}; session_id={session.SessionId}; reason={reason}");
        ClearPendingFileTransferV6Handoffs($"data_session_removed_{reason}", session.SessionId);
        UnregisterActiveFileTransferDataSession(session.TransferId);
    }

    private void RemoveFileTransferDataSession(TransportFileTransferDataSession session, bool requireLocalOpenForRemoteDelivery = false, string reason = "disposed")
    {
        lock (gate) { DetachFileTransferDataSessionLocked(session, requireLocalOpenForRemoteDelivery, reason); }
        // Do not nest the route gate and security gate. Late removal of an old
        // owner must not retire a replacement owner's diagnostic scope.
        lock (controlSecureStateGate) { RetireFileTransferContentEvidenceLocked(session); }

        lock (accelerationGate)
        {
            if (initialReceiverBarriers.TryGetValue(session.TransferId, out var barrier) &&
                ReferenceEquals(barrier.Authority.Source.DataSession, session))
            {
                initialReceiverBarriers.Remove(session.TransferId);
            }
        }
    }

    private static byte[] SerializeFileTransferDataFrameForWire(FileTransferDataFrame frame)
        => FileTransferProtocol.IsV4DataFrame(frame)
            ? FileTransferDataFrameCodec.SerializeLegacyV4(frame)
            : FileTransferDataFrameCodec.Serialize(frame);

    private static bool TryDeserializeFileTransferDataFrameFromWire(
        ReadOnlySpan<byte> payload,
        out FileTransferDataFrame? frame)
        => FileTransferDataFrameCodec.TryDeserialize(payload, out frame) ||
           FileTransferDataFrameCodec.TryDeserializeLegacyV4(payload, out frame);

    private sealed class TransportFileTransferDataSession :
        IFileTransferDataSession,
        IFileTransferDataSessionGenerationProvider,
        IFileTransferDataPathAuthoritySession,
        IFileTransferPhysicalSendSubmissionSession,
        IFileTransferRuntimeUnlockPreCommitProbeAckAuthorizer,
        IFileTransferRuntimeUnlockTunaProbeSender,
        IFileTransferRuntimeUnlockAuthorityFrameReceiver
    {
        private const long QueuedControlFrameEstimatedBytes = 1024L;
        private static readonly TimeSpan RuntimeUnlockPreCommitAckAuthorityTtl = TimeSpan.FromSeconds(10);

        private readonly NknSignalingTransport owner;
        private readonly object queueGate = new();
        private readonly object transportSummaryGate = new();
        private readonly object preCommitAckAuthorityGate = new();
        private readonly object availabilityGate = new();
        private readonly Channel<QueuedFileTransferDataFrame> frames = Channel.CreateBounded<QueuedFileTransferDataFrame>(
            new BoundedChannelOptions(FileTransferDataSessionMaxQueuedFrames)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait,
                AllowSynchronousContinuations = false,
            });
        private readonly Channel<QueuedFileTransferDataFrame> priorityFrames = Channel.CreateUnbounded<QueuedFileTransferDataFrame>(
            new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false,
            });
        private readonly Channel<QueuedFileTransferDataFrame> runtimeUnlockAuthorityFrames = Channel.CreateUnbounded<QueuedFileTransferDataFrame>(
            new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false,
            });
        private int queuedFrameCount;
        private long queuedBytes;
        private int queuedPriorityControlFrameCount;
        private long queuedPriorityControlBytes;
        private int disposed;
        internal bool ContentEvidenceRetired; // Accessed only under the owner's security gate.
        private int activeReader;
        private int available = 1;
        private long chunkBatchTransportSummaryCount;
        private long chunkBatchTransportSummaryNormalCount;
        private long chunkBatchTransportSummaryRepairCount;
        private long chunkBatchTransportSummaryRawBytes;
        private long chunkBatchTransportSummaryBridgePayloadBytes;
        private long chunkBatchTransportSummaryChunkCount;
        private int chunkBatchTransportSummaryMaxChunkCount;
        private CancellationTokenSource tunaActivationPauseCts = new();
        private string availabilityReason = "available";
        private string? lastTunaActivationPauseReason;
        private long lastTunaActivationPauseRecoveredUtcTicks;
        private RuntimeUnlockPreCommitAckSendAuthority? preCommitAckSendAuthority;
        private long availabilityGeneration = 1;
        private long initialReceiverBarrierPauseGeneration;
        // Protected by availabilityGate while the ordinary handshake is the visible hold.
        private string? overlappingRecoveryReason;
        private readonly TaskCompletionSource openFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private InitialActivationReceiverBarrierExecutionFence? initialReceiverBarrierExecution;
        private EventHandler<FileTransferDataSessionAvailabilityChangedEventArgs>? availabilityChanged;
        // A release and the normal ACK broadcast may race. Claim once per waiting subscription.
        private readonly Dictionary<EventHandler<FileTransferDataSessionAvailabilityChangedEventArgs>, (long Generation, bool Delivered)> ordinaryWaiters = new();

        internal bool HasWaitingOrdinarySubscriber(long generation)
        {
            lock (owner.accelerationGate) return ordinaryWaiters.Values.Any(w => w.Generation == generation && !w.Delivered);
        }
        private EventHandler<FileTransferRuntimeUnlockAuthorityFrameReceivedEventArgs>? runtimeUnlockAuthorityFrameReceived;

        public TransportFileTransferDataSession(
            NknSignalingTransport owner,
            string sessionId,
            string transferId,
            long generation)
        {
            this.owner = owner;
            SessionId = sessionId;
            TransferId = transferId;
            Generation = generation;
            OfferOwner = owner.fileFallbackOffers.FirstOrDefault(o =>
                o.Owner.SessionId == sessionId && o.Owner.TransferId == transferId).Owner;
            owner.RegisterActiveFileTransferDataSession(transferId);
        }

        public FileOfferLifetime? OfferOwner { get; }

        public string SessionId { get; }

        public string TransferId { get; }

        public long Generation { get; }

        public bool IsAvailable => Volatile.Read(ref available) != 0;

        public bool IsDisposed => Volatile.Read(ref disposed) != 0;

        public string CurrentAvailabilityReason => Volatile.Read(ref availabilityReason);

        public Task OpenFinished => openFinished.Task;

        public void InitializeActivationPause(string trigger)
        {
            try
            {
                owner.NewChannelRegisteredForTests?.Invoke(this);
                owner.ApplyActiveTunaActivationPauseToNewFileTransferDataSession(this, trigger);
                openFinished.TrySetResult();
            }
            catch
            {
                Dispose(); // Retire the failed channel and wake any concurrent opener.
                throw;
            }
        }

        public int AvailabilitySubscriberCount
            => availabilityChanged?.GetInvocationList().Length ?? 0;

        public void AuthorizeRuntimeUnlockPreCommitProbeAck(
            FileTransferRuntimeUnlockPreCommitProbeFrame probe,
            FileTransferTransportKind receivedTransportKind)
        {
            ArgumentNullException.ThrowIfNull(probe);

            if (receivedTransportKind != FileTransferTransportKind.Tuna ||
                !string.Equals(probe.TargetTransport, "tuna", StringComparison.OrdinalIgnoreCase))
            {
                LocalOperationalLog.Warn(
                    "NKN.Tuna",
                    $"event=runtime_unlock_precommit_ack_authority_failed; session_id={SanitizeLogToken(probe.SessionId)}; transfer_id={SanitizeLogToken(probe.TransferId)}; transaction_generation={probe.TransactionGeneration}; offer_generation={probe.OfferGeneration}; tuna_path_lease_generation={probe.TunaPathLeaseGeneration}; probe_id={SanitizeLogToken(probe.ProbeId ?? string.Empty)}; reason=probe_not_received_on_tuna; received_transport={FormatFileTransferTransportKindForLog(receivedTransportKind)}; target_transport={SanitizeLogToken(probe.TargetTransport)}");
                return;
            }

            GrantRuntimeUnlockPreCommitAckAuthority(
                probe.SessionId,
                probe.TransferId,
                probe.TransactionGeneration,
                probe.OfferGeneration,
                probe.TunaPathLeaseGeneration,
                probe.ProbeId ?? string.Empty);
        }

        public void AuthorizeRuntimeUnlockPreCommitProbeAck(
            FileTransferRuntimeUnlockPreCommitProbeAckFrame ack,
            FileTransferTransportKind receivedTransportKind)
        {
            ArgumentNullException.ThrowIfNull(ack);

            if (receivedTransportKind != FileTransferTransportKind.Tuna ||
                !string.Equals(ack.TargetTransport, "tuna", StringComparison.OrdinalIgnoreCase))
            {
                LocalOperationalLog.Warn(
                    "NKN.Tuna",
                    $"event=runtime_unlock_precommit_ack_authority_failed; session_id={SanitizeLogToken(ack.SessionId)}; transfer_id={SanitizeLogToken(ack.TransferId)}; transaction_generation={ack.TransactionGeneration}; offer_generation={ack.OfferGeneration}; tuna_path_lease_generation={ack.TunaPathLeaseGeneration}; probe_id={SanitizeLogToken(ack.ProbeId ?? string.Empty)}; reason=ack_not_received_on_tuna; received_transport={FormatFileTransferTransportKindForLog(receivedTransportKind)}; target_transport={SanitizeLogToken(ack.TargetTransport)}");
                return;
            }

            GrantRuntimeUnlockPreCommitAckAuthority(
                ack.SessionId,
                ack.TransferId,
                ack.TransactionGeneration,
                ack.OfferGeneration,
                ack.TunaPathLeaseGeneration,
                ack.ProbeId ?? string.Empty);
        }

        private void GrantRuntimeUnlockPreCommitAckAuthority(
            string sessionId,
            string transferId,
            long transactionGeneration,
            long offerGeneration,
            long tunaPathLeaseGeneration,
            string probeId)
        {
            var authority = new RuntimeUnlockPreCommitAckSendAuthority(
                sessionId,
                transferId,
                transactionGeneration,
                offerGeneration,
                tunaPathLeaseGeneration,
                probeId,
                DateTimeOffset.UtcNow.Add(RuntimeUnlockPreCommitAckAuthorityTtl).UtcDateTime.Ticks);
            lock (preCommitAckAuthorityGate)
            {
                preCommitAckSendAuthority = authority;
            }

            LocalOperationalLog.Info(
                "NKN.Tuna",
                $"event=runtime_unlock_precommit_ack_authority_granted; session_id={SanitizeLogToken(authority.SessionId)}; transfer_id={SanitizeLogToken(authority.TransferId)}; transaction_generation={authority.TransactionGeneration}; offer_generation={authority.OfferGeneration}; tuna_path_lease_generation={authority.TunaPathLeaseGeneration}; probe_id={SanitizeLogToken(authority.ProbeId)}; received_transport=tuna; expires_utc_ticks={authority.ExpiresUtcTicks}");
        }

        public async Task SendRuntimeUnlockTunaPreCommitProbeAsync(
            FileTransferRuntimeUnlockPreCommitProbeFrame probe,
            CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(probe);
            if (!string.Equals(probe.TargetTransport, "tuna", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Runtime-unlock precommit probe target is not Tuna.");
            }

            await SendAsync(probe, ct).ConfigureAwait(false);
            LocalOperationalLog.Info(
                "NKN.Tuna",
                $"event=runtime_unlock_tuna_probe_sent; transport=tuna; session_id={SanitizeLogToken(probe.SessionId)}; transfer_id={SanitizeLogToken(probe.TransferId)}; transaction_generation={probe.TransactionGeneration}; offer_generation={probe.OfferGeneration}; tuna_path_lease_generation={probe.TunaPathLeaseGeneration}; probe_id={SanitizeLogToken(probe.ProbeId ?? string.Empty)}; target_transport={SanitizeLogToken(probe.TargetTransport)}");
        }

        public async Task SendRuntimeUnlockTunaPreCommitProbeAckAsync(
            FileTransferRuntimeUnlockPreCommitProbeAckFrame ack,
            CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(ack);
            if (!string.Equals(ack.TargetTransport, "tuna", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Runtime-unlock precommit probe ACK target is not Tuna.");
            }

            await SendAsync(ack, ct).ConfigureAwait(false);
            LocalOperationalLog.Info(
                "NKN.Tuna",
                $"event=runtime_unlock_tuna_probe_ack_sent; transport=tuna; session_id={SanitizeLogToken(ack.SessionId)}; transfer_id={SanitizeLogToken(ack.TransferId)}; transaction_generation={ack.TransactionGeneration}; offer_generation={ack.OfferGeneration}; tuna_path_lease_generation={ack.TunaPathLeaseGeneration}; probe_id={SanitizeLogToken(ack.ProbeId ?? string.Empty)}; reason={SanitizeLogToken(ack.Reason ?? string.Empty)}; accepted={(ack.Accepted ? 1 : 0)}");
        }

        public async Task<bool> TryWritePairedCommitConfirmationAsync(FileTransferRuntimeUnlockPreCommitProbeAckFrame reply,
            Func<Func<Task>, Task?> startIfCurrent, CancellationToken ct)
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);
            if (reply.SessionId != SessionId || reply.TransferId != TransferId || !reply.Accepted ||
                reply.Reason is not ("precommit_probe_commit_confirmed" or "precommit_probe_commit_confirmed_reply") ||
                !ShouldRequireTunaBulk(reply)) return false;
            var expires = DateTimeOffset.UtcNow.Add(RuntimeUnlockPreCommitAckAuthorityTtl).UtcDateTime.Ticks;
            var authority = new RuntimeUnlockPreCommitAckSendAuthority(SessionId, TransferId, reply.TransactionGeneration,
                reply.OfferGeneration, reply.TunaPathLeaseGeneration, reply.ProbeId!, expires,
                write => DateTime.UtcNow.Ticks < expires && !IsDisposed ? startIfCurrent(write) : null);
            await SendAsyncCore(reply, ct, null, commitReply: authority).ConfigureAwait(false);
            return true;
        }

        public event EventHandler<FileTransferDataSessionAvailabilityChangedEventArgs>? AvailabilityChanged
        {
            add
            {
                if (value is null)
                {
                    return;
                }

                lock (owner.accelerationGate)
                {
                    availabilityChanged += value;
                    var held = owner.runtimeUnlockAckHoldGeneration;
                    if (held == owner.fileActivationHandoffResetGeneration &&
                        (SessionId == owner.accelerationSessionId || SessionId == owner.pendingAccelerationAnswerAckSessionId))
                        ordinaryWaiters[value] = (held, false);
                }
                if (TryReplayTunaActivationPauseAvailability(value))
                {
                    return;
                }

                if (!owner.TryReplayPendingFileTransferV6Handoff(this, "subscriber_added"))
                {
                    owner.TryRequestCurrentTunaActivationHandoffForFileTransferSession(this, "subscriber_added");
                }

                owner.TryScheduleRuntimeUnlockPreCommitProbeStartTimeoutForFileTransferSession(this, "subscriber_added");
            }
            remove
            {
                if (value is null) return;
                lock (owner.accelerationGate)
                {
                    availabilityChanged -= value;
                    if (ordinaryWaiters.ContainsKey(value) && availabilityChanged?.GetInvocationList().Contains(value) != true)
                        ordinaryWaiters.Remove(value);
                }
            }
        }

        public event EventHandler<FileTransferRuntimeUnlockAuthorityFrameReceivedEventArgs>? RuntimeUnlockAuthorityFrameReceived
        {
            add => runtimeUnlockAuthorityFrameReceived += value;
            remove => runtimeUnlockAuthorityFrameReceived -= value;
        }

        private bool TryReplayTunaActivationPauseAvailability(EventHandler<FileTransferDataSessionAvailabilityChangedEventArgs> handler)
        {
            if (!IsUnavailableForTunaActivationPause(out var pauseReason))
            {
                return false;
            }

            handler.Invoke(
                this,
                new FileTransferDataSessionAvailabilityChangedEventArgs(
                    isAvailable: false,
                    reason: pauseReason,
                    requiresResumeRequest: false,
                    handoffKind: FileTransferTransportHandoffKind.None,
                    targetTransport: FileTransferTransportKind.RegularNkn));
            return true;
        }

        public async ValueTask<FileTransferDataFrame> ReceiveAsync(CancellationToken ct)
            => (await ReceiveWithMetadataAsync(ct).ConfigureAwait(false)).Frame;

        public async ValueTask<FileTransferReceivedDataFrame> ReceiveWithMetadataAsync(CancellationToken ct)
        {
            if (Interlocked.CompareExchange(ref activeReader, 1, 0) != 0)
            {
                LocalOperationalLog.Warn(
                    "FileTransferService",
                    $"event=filetransfer_receive_loop_overlap_detected; transfer_id={TransferId}; session_id={SessionId}; reason=transport_session_multiple_readers");
            }

            try
            {
                var queuedFrame = await ReadQueuedFrameAsync(ct).ConfigureAwait(false);
                if (queuedFrame.CountsAgainstQueueBudget ||
                    queuedFrame.CountsAgainstPriorityControlBudget)
                {
                    ReleaseQueuedFrame(queuedFrame.EstimatedBytes, queuedFrame.CountsAgainstPriorityControlBudget);
                }

                return queuedFrame.ReceivedFrame;
            }
            finally
            {
                Volatile.Write(ref activeReader, 0);
            }
        }

        private async ValueTask<QueuedFileTransferDataFrame> ReadQueuedFrameAsync(CancellationToken ct)
        {
            while (true)
            {
                if (runtimeUnlockAuthorityFrames.Reader.TryRead(out var authorityFrame))
                {
                    return authorityFrame;
                }

                if (priorityFrames.Reader.TryRead(out var priorityFrame))
                {
                    return priorityFrame;
                }

                if (frames.Reader.TryRead(out var regularFrame))
                {
                    return regularFrame;
                }

                var authorityReady = runtimeUnlockAuthorityFrames.Reader.WaitToReadAsync(ct).AsTask();
                var priorityReady = priorityFrames.Reader.WaitToReadAsync(ct).AsTask();
                var regularReady = frames.Reader.WaitToReadAsync(ct).AsTask();
                var completed = await Task.WhenAny(authorityReady, priorityReady, regularReady).ConfigureAwait(false);
                var canRead = await completed.ConfigureAwait(false);
                if (!canRead &&
                    runtimeUnlockAuthorityFrames.Reader.Completion.IsCompleted &&
                    priorityFrames.Reader.Completion.IsCompleted &&
                    frames.Reader.Completion.IsCompleted)
                {
                    throw new ChannelClosedException();
                }
            }
        }

        public async Task SendAsync(FileTransferDataFrame frame, CancellationToken ct)
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);
            ArgumentNullException.ThrowIfNull(frame);

            await SendAsyncCore(frame, ct, dataPathSendAuthority: null).ConfigureAwait(false);
            owner.TrackOutboundFileTransferDataFrameLifecycle(frame, this);
        }

        public async Task SendAsync(
            FileTransferDataFrame frame,
            FileTransferDataPathSendAuthority authority,
            CancellationToken ct)
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);
            ArgumentNullException.ThrowIfNull(frame);
            ValidateDataPathSendAuthority(frame, authority);

            await SendAsyncCore(frame, ct, authority).ConfigureAwait(false);
            owner.TrackOutboundFileTransferDataFrameLifecycle(frame, this);
        }

        public FileTransferPhysicalSendSubmission SubmitPhysicalSend(
            FileTransferDataFrame frame,
            FileTransferDataPathSendAuthority? authority,
            CancellationToken ct)
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);
            ArgumentNullException.ThrowIfNull(frame);
            if (authority is not null)
            {
                ValidateDataPathSendAuthority(frame, authority);
            }

            var bootstrapFrame = IsCorrelatedBootstrapPhysicalFrame(frame);
            var bootstrapIdentity = bootstrapFrame ? new PostTunaFallbackPeerProofFrameIdentity(frame.Type,
                frame is IFileTransferTransportMetadataFrame metadata ? metadata.TransportEpoch : ((FileTransferTransportEpochFrameV6)frame).TransportEpoch,
                Convert.ToHexString(SHA256.HashData(FileTransferDataFrameCodec.Serialize(frame))).ToLowerInvariant()) : null;
            var completion = new PhysicalSendCompletionTracker(bootstrapIdentity);
            var deliveryTask = SendWithPhysicalCompletionTrackingAsync(
                frame,
                authority,
                completion,
                ct);
            return new FileTransferPhysicalSendSubmission(
                deliveryTask,
                completion.WaitForCompletionAsync(deliveryTask))
            {
                BootstrapCopies = bootstrapFrame ? completion.CaptureBootstrapCopies : null,
            };
        }

        private static bool IsCorrelatedBootstrapPhysicalFrame(FileTransferDataFrame frame)
            => frame is FileTransferFallbackBootstrapFrameV6 ||
               frame is FileTransferTransportEpochFrameV6 epoch && epoch.RecoveryMode == FileTransferBootstrapCorrelation.RecoveryMode;

        private async Task SendWithPhysicalCompletionTrackingAsync(
            FileTransferDataFrame frame,
            FileTransferDataPathSendAuthority? authority,
            PhysicalSendCompletionTracker completion,
            CancellationToken ct)
        {
            try
            {
                await SendAsyncCore(frame, ct, authority, completion).ConfigureAwait(false);
                owner.TrackOutboundFileTransferDataFrameLifecycle(frame, this);
            }
            finally
            {
                completion.Seal();
            }
        }

        private void ValidateDataPathSendAuthority(
            FileTransferDataFrame frame,
            FileTransferDataPathSendAuthority authority)
        {
            if (!string.Equals(authority.SessionId, SessionId, StringComparison.Ordinal) ||
                !string.Equals(authority.SessionId, frame.SessionId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("File-transfer data path authority session mismatch.");
            }

            if (!string.Equals(authority.TransferId, TransferId, StringComparison.Ordinal) ||
                !string.Equals(authority.TransferId, frame.TransferId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("File-transfer data path authority transfer mismatch.");
            }

            if (authority.RoutePublicationGeneration <= 0 ||
                authority.RuntimeGeneration <= 0 ||
                authority.LegGeneration <= 0)
            {
                throw new InvalidOperationException("File-transfer data path authority is not current.");
            }
        }

        private async Task SendAsyncCore(
            FileTransferDataFrame frame,
            CancellationToken ct,
            FileTransferDataPathSendAuthority? dataPathSendAuthority,
            PhysicalSendCompletionTracker? physicalSendCompletion = null,
            RuntimeUnlockPreCommitAckSendAuthority? commitReply = null)
        {
            var sendCt = ct;
            CancellationTokenSource? activationPauseLinkedCts = null;
            var activationPauseLifetimeRetained = false;
            try
            {
                var runtimeUnlockPreCommitProbe = IsRuntimeUnlockPreCommitProbeFrame(frame);
                if (!runtimeUnlockPreCommitProbe &&
                    TryGetTunaActivationPauseBlockingReason(out var pauseReason))
                {
                    throw new InvalidOperationException($"File-transfer data session is unavailable: {pauseReason}.");
                }

                if (runtimeUnlockPreCommitProbe)
                {
                    LocalOperationalLog.Info(
                        "SessionSecurity",
                        $"event=runtime_unlock_precommit_probe_activation_pause_bypassed; transport=nkn; transfer_id={frame.TransferId}; session_id={frame.SessionId}; frame_type={frame.Type}");
                }
                else
                {
                    activationPauseLinkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                        ct,
                        Volatile.Read(ref tunaActivationPauseCts).Token);
                    sendCt = activationPauseLinkedCts.Token;
                    if (physicalSendCompletion is not null)
                    {
                        physicalSendCompletion.RetainCancellationLifetime(activationPauseLinkedCts);
                        activationPauseLifetimeRetained = true;
                    }
                }

                if (frame is FileTransferChunkBatchFrameV4 v4Batch && v4Batch.DataSegments.Count > 0)
                {
                    await SendChunkBatchV4Async(
                            v4Batch,
                            dataPathSendAuthority,
                            physicalSendCompletion,
                            sendCt)
                        .ConfigureAwait(false);
                    return;
                }

                var serializedFrame = SerializeFileTransferDataFrameForWire(frame);
                if (ShouldSendV4ReceiverFeedbackWithBulkRedundancy(frame))
                {
                    await SendDataFrameWithBulkRedundancyAsync(
                            frame,
                            serializedFrame,
                            protocolVersion: FileTransferProtocol.IsV4DataFrame(frame)
                                ? FileTransferProtocol.ProtocolVersionV4
                                : FileTransferProtocol.ProtocolVersionV6,
                            bothFailedMessage: FileTransferProtocol.IsV4DataFrame(frame)
                                ? "V4 redundant feedback send failed on both lanes."
                                : "V6 redundant feedback send failed on both lanes.",
                            dataPathSendAuthority: dataPathSendAuthority,
                            ct: sendCt,
                            physicalSendCompletion: physicalSendCompletion)
                        .ConfigureAwait(false);
                    return;
                }

                var useBulkLane = ShouldUseBulkLane(frame);
                var requireTunaBulk = ShouldRequireTunaBulk(frame) ||
                    (dataPathSendAuthority is { } authority &&
                     IsFileTunaV4TargetTuna(authority) &&
                     IsFileTransferV4DataPathFrame(frame.Type, ResolveFileTransferDataPathBatchProfile(frame)));
                var preCommitProbeAuthority = TryCreateRuntimeUnlockPreCommitProbeAuthority(frame);
                var preCommitAckAuthority = commitReply ?? TryConsumeRuntimeUnlockPreCommitAckAuthority(frame);

                var singleSend = owner.SendFileTransferEnvelopeRawAsync(
                        MsgType.FileTransferDataFrame,
                        TransferId,
                        serializedFrame,
                        useBulkLane,
                        frame.Type,
                        ct: sendCt,
                        rawPayloadBytes: GetFrameRawPayloadBytes(frame),
                        batchChunkCount: GetFrameBatchChunkCount(frame),
                        batchProfile: ResolvePayloadEfficiencyProfileNameForDiagnostics(),
                        forceRegularNknBulk: ShouldForceRegularNknBulk(frame) && !requireTunaBulk,
                        requireAcceleratedBulk: requireTunaBulk,
                        allowAccelerationDuringRegularNknFallback: requireTunaBulk,
                        runtimeUnlockPreCommitProbeAuthority: preCommitProbeAuthority,
                        runtimeUnlockPreCommitAckAuthority: preCommitAckAuthority,
                        dataPathSendAuthority: dataPathSendAuthority,
                        dataFrame: frame);
                physicalSendCompletion?.RegisterBootstrapCopy(useBulkLane ? "bulk" : "control", singleSend);
                await singleSend.ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && IsTunaActivationPauseSendCancellation(out var pauseReason))
            {
                LocalOperationalLog.Warn(
                    "SessionSecurity",
                    $"event=filetransfer_data_session_send_canceled_for_tuna_activation_pause; transport=nkn; transfer_id={frame.TransferId}; session_id={frame.SessionId}; frame_type={frame.Type}; reason={SanitizeLogToken(pauseReason)}");
                throw new InvalidOperationException($"File-transfer data session is unavailable: {pauseReason}.", ex);
            }
            finally
            {
                if (!activationPauseLifetimeRetained)
                {
                    activationPauseLinkedCts?.Dispose();
                }
            }
        }

        private RuntimeUnlockPreCommitAckSendAuthority? TryConsumeRuntimeUnlockPreCommitAckAuthority(FileTransferDataFrame frame)
        {
            if (frame is not FileTransferRuntimeUnlockPreCommitProbeAckFrame ack)
            {
                return null;
            }

            RuntimeUnlockPreCommitAckSendAuthority? authority;
            lock (preCommitAckAuthorityGate)
            {
                authority = preCommitAckSendAuthority;
                if (authority is null)
                {
                    return null;
                }

                preCommitAckSendAuthority = null;
            }

            var snapshot = authority.Value;
            if (DateTimeOffset.UtcNow.UtcDateTime.Ticks > snapshot.ExpiresUtcTicks)
            {
                LocalOperationalLog.Warn(
                    "NKN.Tuna",
                    $"event=runtime_unlock_precommit_ack_authority_failed; session_id={SanitizeLogToken(snapshot.SessionId)}; transfer_id={SanitizeLogToken(snapshot.TransferId)}; transaction_generation={snapshot.TransactionGeneration}; offer_generation={snapshot.OfferGeneration}; tuna_path_lease_generation={snapshot.TunaPathLeaseGeneration}; probe_id={SanitizeLogToken(snapshot.ProbeId)}; reason=expired; frame_type={SanitizeLogToken(ack.Type)}");
                return null;
            }

            if (!snapshot.Matches(ack))
            {
                LocalOperationalLog.Warn(
                    "NKN.Tuna",
                    $"event=runtime_unlock_precommit_ack_authority_failed; session_id={SanitizeLogToken(snapshot.SessionId)}; transfer_id={SanitizeLogToken(snapshot.TransferId)}; transaction_generation={snapshot.TransactionGeneration}; offer_generation={snapshot.OfferGeneration}; tuna_path_lease_generation={snapshot.TunaPathLeaseGeneration}; probe_id={SanitizeLogToken(snapshot.ProbeId)}; reason=tuple_mismatch; frame_session_id={SanitizeLogToken(ack.SessionId)}; frame_transfer_id={SanitizeLogToken(ack.TransferId)}; frame_transaction_generation={ack.TransactionGeneration}; frame_offer_generation={ack.OfferGeneration}; frame_tuna_path_lease_generation={ack.TunaPathLeaseGeneration}; frame_probe_id={SanitizeLogToken(ack.ProbeId ?? string.Empty)}");
                return null;
            }

            LocalOperationalLog.Info(
                "NKN.Tuna",
                $"event=runtime_unlock_precommit_ack_authority_consumed; session_id={SanitizeLogToken(snapshot.SessionId)}; transfer_id={SanitizeLogToken(snapshot.TransferId)}; transaction_generation={snapshot.TransactionGeneration}; offer_generation={snapshot.OfferGeneration}; tuna_path_lease_generation={snapshot.TunaPathLeaseGeneration}; probe_id={SanitizeLogToken(snapshot.ProbeId)}");
            return snapshot;
        }

        private static RuntimeUnlockPreCommitProbeSendAuthority? TryCreateRuntimeUnlockPreCommitProbeAuthority(
            FileTransferDataFrame frame)
        {
            if (frame is not FileTransferRuntimeUnlockPreCommitProbeFrame probe)
            {
                return null;
            }

            return new RuntimeUnlockPreCommitProbeSendAuthority(
                probe.SessionId,
                probe.TransferId,
                probe.TransactionGeneration,
                probe.OfferGeneration,
                probe.TunaPathLeaseGeneration,
                probe.ProbeId ?? string.Empty);
        }

        private bool TryGetTunaActivationPauseBlockingReason(out string pauseReason)
        {
            pauseReason = Volatile.Read(ref availabilityReason) ?? "available";
            return Volatile.Read(ref tunaActivationPauseCts).IsCancellationRequested ||
                   IsUnavailableForTunaActivationPause(out pauseReason);
        }

        private bool IsUnavailableForTunaActivationPause(out string reason)
        {
            reason = Volatile.Read(ref availabilityReason) ?? string.Empty;
            return Volatile.Read(ref available) == 0 &&
                   IsTunaActivationNegotiationAvailabilityReason(reason);
        }

        private bool IsTunaActivationPauseSendCancellation(out string reason)
        {
            if (IsUnavailableForTunaActivationPause(out reason))
            {
                return true;
            }

            var recoveredTicks = Volatile.Read(ref lastTunaActivationPauseRecoveredUtcTicks);
            if (recoveredTicks <= 0)
            {
                reason = string.Empty;
                return false;
            }

            var age = DateTimeOffset.UtcNow - new DateTimeOffset(recoveredTicks, TimeSpan.Zero);
            if (age < TimeSpan.Zero ||
                age > TunaActivationPauseCancellationRecoveryWindow)
            {
                reason = string.Empty;
                return false;
            }

            reason = Volatile.Read(ref lastTunaActivationPauseReason) ?? "tuna_activation_negotiating";
            return IsTunaActivationNegotiationAvailabilityReason(reason);
        }

        private static bool IsTunaActivationNegotiationAvailabilityReason(string? reason)
            => string.Equals(reason, "tuna_activation_negotiating", StringComparison.OrdinalIgnoreCase);

        private void CancelTunaActivationPauseSends()
        {
            try
            {
                Volatile.Read(ref tunaActivationPauseCts).Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private void ResetTunaActivationPauseSends()
        {
            var previous = Interlocked.Exchange(ref tunaActivationPauseCts, new CancellationTokenSource());
            if (previous.IsCancellationRequested)
            {
                try
                {
                    previous.Dispose();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        private async Task SendDataFrameWithBulkRedundancyAsync(
            FileTransferDataFrame frame,
            byte[] serializedFrame,
            int protocolVersion,
            string bothFailedMessage,
            FileTransferDataPathSendAuthority? dataPathSendAuthority,
            CancellationToken ct,
            PhysicalSendCompletionTracker? physicalSendCompletion = null)
        {
            await SendDataFrameWithParallelFirstSuccessBulkRedundancyAsync(
                    frame,
                    serializedFrame,
                    protocolVersion,
                    bothFailedMessage,
                    dataPathSendAuthority,
                    ct,
                    physicalSendCompletion)
                .ConfigureAwait(false);
        }

        private async Task SendDataFrameWithParallelFirstSuccessBulkRedundancyAsync(
            FileTransferDataFrame frame,
            byte[] serializedFrame,
            int protocolVersion,
            string bothFailedMessage,
            FileTransferDataPathSendAuthority? dataPathSendAuthority,
            CancellationToken ct,
            PhysicalSendCompletionTracker? physicalSendCompletion = null)
        {
            var started = Stopwatch.StartNew();
            var controlTask = SendRedundantFeedbackCopyAsync(
                frame,
                serializedFrame,
                useBulkLane: false,
                lane: "control",
                protocolVersion: protocolVersion,
                dataPathSendAuthority: dataPathSendAuthority,
                ct: ct);
            physicalSendCompletion?.RegisterBootstrapCopy("control", controlTask, () => CaptureRedundantBootstrapOutcome(controlTask));
            var bulkTask = SendRedundantFeedbackCopyAsync(
                frame,
                serializedFrame,
                useBulkLane: true,
                lane: "bulk",
                protocolVersion: protocolVersion,
                dataPathSendAuthority: dataPathSendAuthority,
                ct: ct);
            physicalSendCompletion?.RegisterBootstrapCopy("bulk", bulkTask, () => CaptureRedundantBootstrapOutcome(bulkTask));
            var firstTask = await Task.WhenAny(controlTask, bulkTask).ConfigureAwait(false);
            var first = await firstTask.ConfigureAwait(false);
            var secondTask = ReferenceEquals(firstTask, controlTask) ? bulkTask : controlTask;

            if (first.Succeeded)
            {
                LogFeedbackFirstSuccess(frame, first.Lane, started.ElapsedMilliseconds, firstLaneFailed: false, protocolVersion);
                _ = ObserveRedundantFeedbackCopyAfterFirstSuccessAsync(frame, secondTask, protocolVersion);
                return;
            }

            var second = await secondTask.ConfigureAwait(false);
            if (second.Succeeded)
            {
                LogFeedbackFirstSuccess(frame, second.Lane, started.ElapsedMilliseconds, firstLaneFailed: true, protocolVersion);
                return;
            }

            if (ShouldDeferRedundantFeedbackBothFailedForTunaActivationPause(first.Error, second.Error, out var pauseReason))
            {
                LocalOperationalLog.Warn(
                    "SessionSecurity",
                    $"event=filetransfer_v4_feedback_deferred_for_tuna_activation_pause; transport=nkn; transfer_id={frame.TransferId}; session_id={frame.SessionId}; frame_type={frame.Type}; first_lane={first.Lane}; second_lane={second.Lane}; first_error={first.Error?.GetType().Name ?? "(none)"}; second_error={second.Error?.GetType().Name ?? "(none)"}; reason={SanitizeLogToken(pauseReason)}");
                throw new InvalidOperationException($"File-transfer data session is unavailable: {pauseReason}.", first.Error ?? second.Error);
            }

            if (ShouldDeferRedundantFeedbackBothFailedForPostTunaFallbackRecovery(frame, protocolVersion, first.Error, second.Error, out var fallbackReason))
            {
                LocalOperationalLog.Warn(
                    "SessionSecurity",
                    $"event=filetransfer_v6_post_tuna_fallback_feedback_both_failed_deferred_for_recovery; transport=nkn; transfer_id={frame.TransferId}; session_id={frame.SessionId}; route={FileTransferRouteResolver.PostTunaFallbackV6Token}; protocol_version={FileTransferProtocol.ProtocolVersionV6}; frame_type={frame.Type}; first_lane={first.Lane}; second_lane={second.Lane}; first_error={first.Error?.GetType().Name ?? "(none)"}; second_error={second.Error?.GetType().Name ?? "(none)"}; reason={SanitizeLogToken(fallbackReason)}");
                throw first.Error ?? second.Error ?? new InvalidOperationException(bothFailedMessage);
            }

            LocalOperationalLog.Warn(
                "SessionSecurity",
                $"event={GetFeedbackEventName(protocolVersion, "both_failed")}; transport=nkn; transfer_id={frame.TransferId}; session_id={frame.SessionId}; frame_type={frame.Type}; first_lane={first.Lane}; second_lane={second.Lane}; first_error={first.Error?.GetType().Name ?? "(none)"}; second_error={second.Error?.GetType().Name ?? "(none)"}");
            throw first.Error ?? second.Error ?? new InvalidOperationException(bothFailedMessage);
        }

        private bool ShouldDeferRedundantFeedbackBothFailedForTunaActivationPause(
            Exception? firstError,
            Exception? secondError,
            out string pauseReason)
        {
            if (!IsTunaActivationPauseSendCancellation(out pauseReason) &&
                !IsUnavailableForTunaActivationPause(out pauseReason))
            {
                return false;
            }

            return IsTunaActivationPauseFeedbackFailure(firstError) &&
                   IsTunaActivationPauseFeedbackFailure(secondError);
        }

        private bool ShouldDeferRedundantFeedbackBothFailedForPostTunaFallbackRecovery(
            FileTransferDataFrame frame,
            int protocolVersion,
            Exception? firstError,
            Exception? secondError,
            out string reason)
        {
            reason = string.Empty;
            if (protocolVersion != FileTransferProtocol.ProtocolVersionV6 ||
                !IsPostTunaFallbackRecoverableFeedbackFrame(frame))
            {
                return false;
            }

            if (!owner.HasActivePostTunaFallbackFileTransferRouteHint(SessionId))
            {
                return false;
            }

            if (!IsPostTunaFallbackRecoverableFeedbackFailure(firstError) ||
                !IsPostTunaFallbackRecoverableFeedbackFailure(secondError))
            {
                return false;
            }

            reason = "post_tuna_fallback_recovery_active";
            return true;
        }

        private static bool IsPostTunaFallbackRecoverableFeedbackFrame(FileTransferDataFrame frame)
            => frame.Type is FileTransferProtocol.ReceiverStateFrameTypeV6
                or FileTransferProtocol.FrontierRequestFrameTypeV6;

        private static bool IsPostTunaFallbackRecoverableFeedbackFailure(Exception? ex)
        {
            if (ex is null)
            {
                return false;
            }

            if (ex is OperationCanceledException)
            {
                return true;
            }

            if (IsPostTunaFallbackBridgeRecoveryFeedbackFailure(ex))
            {
                return true;
            }

            if (ex is AggregateException aggregate)
            {
                return aggregate.InnerExceptions.Count > 0 &&
                       aggregate.InnerExceptions.All(IsPostTunaFallbackRecoverableFeedbackFailure);
            }

            return IsPostTunaFallbackRecoverableFeedbackFailure(ex.InnerException);
        }

        private static bool IsPostTunaFallbackBridgeRecoveryFeedbackFailure(Exception ex)
        {
            if (ex is not InvalidOperationException)
            {
                return false;
            }

            return ex.Message.Contains("NKN bridge is not running", StringComparison.OrdinalIgnoreCase) ||
                   ex.Message.Contains("bridge is not running", StringComparison.OrdinalIgnoreCase) ||
                   ex.Message.Contains("NKN bridge process is not available", StringComparison.OrdinalIgnoreCase) ||
                   ex.Message.Contains("Bridge disconnected", StringComparison.OrdinalIgnoreCase) ||
                   ex.Message.Contains("Not connected", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsTunaActivationPauseFeedbackFailure(Exception? ex)
        {
            if (ex is null)
            {
                return false;
            }

            if (ex is OperationCanceledException)
            {
                return true;
            }

            if (ex is InvalidOperationException &&
                ex.Message.Contains("File-transfer data session is unavailable", StringComparison.OrdinalIgnoreCase) &&
                ex.Message.Contains("tuna_activation_negotiating", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (ex is AggregateException aggregate)
            {
                return aggregate.InnerExceptions.Count > 0 &&
                       aggregate.InnerExceptions.All(IsTunaActivationPauseFeedbackFailure);
            }

            return IsTunaActivationPauseFeedbackFailure(ex.InnerException);
        }

        private async Task<RedundantFeedbackSendResult> SendRedundantFeedbackCopyAsync(
            FileTransferDataFrame frame,
            byte[] serializedFrame,
            bool useBulkLane,
            string lane,
            int protocolVersion,
            FileTransferDataPathSendAuthority? dataPathSendAuthority,
            CancellationToken ct)
        {
            try
            {
                await owner.SendFileTransferEnvelopeRawAsync(
                        MsgType.FileTransferDataFrame,
                        TransferId,
                        serializedFrame,
                        useBulkLane,
                        frame.Type,
                        ct: ct,
                        rawPayloadBytes: 0,
                        batchChunkCount: 0,
                        batchProfile: ResolvePayloadEfficiencyProfileNameForDiagnostics(),
                        dataPathSendAuthority: dataPathSendAuthority,
                        dataFrame: frame)
                    .ConfigureAwait(false);

                if (useBulkLane)
                {
                    LocalOperationalLog.Info(
                        "SessionSecurity",
                        $"event={GetFeedbackEventName(protocolVersion, "bulk_sent")}; transport=nkn; transfer_id={frame.TransferId}; session_id={frame.SessionId}; frame_type={frame.Type}; primary_control_failed=0; send_mode=parallel_first_success");
                }

                return new RedundantFeedbackSendResult(lane, true, null);
            }
            catch (Exception ex)
            {
                if (useBulkLane)
                {
                    LocalOperationalLog.Warn(
                        "SessionSecurity",
                        $"event={GetFeedbackEventName(protocolVersion, "bulk_failed")}; transport=nkn; transfer_id={frame.TransferId}; session_id={frame.SessionId}; frame_type={frame.Type}; primary_control_failed=0; error={ex.GetType().Name}; send_mode=parallel_first_success");
                }
                else
                {
                    LocalOperationalLog.Warn(
                        "SessionSecurity",
                        $"event={GetFeedbackEventName(protocolVersion, "control_failed")}; transport=nkn; transfer_id={frame.TransferId}; session_id={frame.SessionId}; frame_type={frame.Type}; error={ex.GetType().Name}; send_mode=parallel_first_success");
                }

                return new RedundantFeedbackSendResult(lane, false, ex);
            }
        }

        private static async Task ObserveRedundantFeedbackCopyAfterFirstSuccessAsync(
            FileTransferDataFrame frame,
            Task<RedundantFeedbackSendResult> copyTask,
            int protocolVersion)
        {
            try
            {
                var result = await copyTask.ConfigureAwait(false);
                LocalOperationalLog.Info(
                    "SessionSecurity",
                    $"event={GetFeedbackEventName(protocolVersion, "secondary_completed")}; transport=nkn; transfer_id={frame.TransferId}; session_id={frame.SessionId}; frame_type={frame.Type}; lane={result.Lane}; succeeded={(result.Succeeded ? 1 : 0)}; error={result.Error?.GetType().Name ?? "(none)"}");
            }
            catch (Exception ex)
            {
                LocalOperationalLog.Warn(
                    "SessionSecurity",
                    $"event={GetFeedbackEventName(protocolVersion, "secondary_observe_failed")}; transport=nkn; transfer_id={frame.TransferId}; session_id={frame.SessionId}; frame_type={frame.Type}; error={ex.GetType().Name}");
            }
        }

        private static void LogFeedbackFirstSuccess(
            FileTransferDataFrame frame,
            string lane,
            long elapsedMs,
            bool firstLaneFailed,
            int protocolVersion)
        {
            LocalOperationalLog.Info(
                "SessionSecurity",
                $"event={GetFeedbackEventName(protocolVersion, "first_success")}; transport=nkn; transfer_id={frame.TransferId}; session_id={frame.SessionId}; frame_type={frame.Type}; lane={lane}; elapsed_ms={elapsedMs}; first_lane_failed={(firstLaneFailed ? 1 : 0)}");
        }

        private readonly record struct RedundantFeedbackSendResult(string Lane, bool Succeeded, Exception? Error);

        private static FileTransferBootstrapCopyOutcome CaptureRedundantBootstrapOutcome(Task<RedundantFeedbackSendResult> task)
            => !task.IsCompleted ? FileTransferBootstrapCopyOutcome.Pending
                : task.IsCanceled ? FileTransferBootstrapCopyOutcome.Canceled
                : !task.IsCompletedSuccessfully ? FileTransferBootstrapCopyOutcome.Failed
                : task.Result.Succeeded ? FileTransferBootstrapCopyOutcome.Succeeded
                : task.Result.Error is OperationCanceledException ? FileTransferBootstrapCopyOutcome.Canceled
                : FileTransferBootstrapCopyOutcome.Failed;

        private sealed class PhysicalSendCompletionTracker
        {
            private readonly object gate = new();
            private readonly List<Task> physicalOperations = [];
            private readonly PostTunaFallbackPeerProofFrameIdentity? bootstrapFrameIdentity;
            private readonly List<(string Lane, Task Task, Func<FileTransferBootstrapCopyOutcome>? Capture)> bootstrapCopies = [];
            private CancellationTokenSource? retainedCancellationLifetime;
            private bool sealedForRegistration;

            public PhysicalSendCompletionTracker(PostTunaFallbackPeerProofFrameIdentity? bootstrapFrameIdentity = null)
                => this.bootstrapFrameIdentity = bootstrapFrameIdentity;

            public void RegisterBootstrapCopy(string lane, Task operation, Func<FileTransferBootstrapCopyOutcome>? capture = null)
            {
                if (bootstrapFrameIdentity is null)
                {
                    Register(operation);
                    return;
                }
                lock (gate)
                {
                    if (sealedForRegistration)
                    {
                        throw new InvalidOperationException("Physical bootstrap submission is sealed.");
                    }
                    physicalOperations.Add(operation);
                    bootstrapCopies.Add((lane, operation, capture));
                }
            }

            public ImmutableArray<FileTransferBootstrapPhysicalCopy> CaptureBootstrapCopies()
            {
                lock (gate)
                {
                    return bootstrapCopies.Select(copy => new FileTransferBootstrapPhysicalCopy(copy.Lane, bootstrapFrameIdentity!,
                        copy.Capture?.Invoke() ?? (!copy.Task.IsCompleted ? FileTransferBootstrapCopyOutcome.Pending
                            : copy.Task.IsCompletedSuccessfully ? FileTransferBootstrapCopyOutcome.Succeeded
                            : copy.Task.IsCanceled ? FileTransferBootstrapCopyOutcome.Canceled : FileTransferBootstrapCopyOutcome.Failed)))
                        .ToImmutableArray();
                }
            }

            public void RetainCancellationLifetime(CancellationTokenSource lifetime)
            {
                ArgumentNullException.ThrowIfNull(lifetime);
                lock (gate)
                {
                    if (sealedForRegistration)
                    {
                        throw new InvalidOperationException("Physical send completion registration is closed.");
                    }

                    if (retainedCancellationLifetime is not null)
                    {
                        throw new InvalidOperationException("Physical send cancellation lifetime is already retained.");
                    }

                    retainedCancellationLifetime = lifetime;
                }
            }

            public void Register(Task operation)
            {
                ArgumentNullException.ThrowIfNull(operation);
                lock (gate)
                {
                    if (sealedForRegistration)
                    {
                        throw new InvalidOperationException("Physical send completion registration is closed.");
                    }

                    physicalOperations.Add(operation);
                }
            }

            public void Seal()
            {
                lock (gate)
                {
                    sealedForRegistration = true;
                }
            }

            public async Task WaitForCompletionAsync(Task deliveryTask)
            {
                try
                {
                    try
                    {
                        await deliveryTask.ConfigureAwait(false);
                    }
                    catch
                    {
                        // Delivery failures remain observable through DeliveryTask. Drain proof only waits for settlement.
                    }

                    Task[] operations;
                    lock (gate)
                    {
                        operations = physicalOperations.ToArray();
                    }

                    if (operations.Length == 0)
                    {
                        return;
                    }

                    try
                    {
                        await Task.WhenAll(operations).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Individual delivery status is already reported by the existing send path.
                    }
                }
                finally
                {
                    CancellationTokenSource? cancellationLifetime;
                    lock (gate)
                    {
                        cancellationLifetime = retainedCancellationLifetime;
                        retainedCancellationLifetime = null;
                    }

                    cancellationLifetime?.Dispose();
                }
            }
        }

        private async Task SendV4RepairChunkBatchWithBulkRedundancyAsync(
            FileTransferChunkBatchFrameV4 batch,
            byte[] serializedFrame,
            FileTransferDataPathSendAuthority? dataPathSendAuthority,
            PhysicalSendCompletionTracker? physicalSendCompletion,
            CancellationToken ct)
        {
            var started = Stopwatch.StartNew();
            var controlTask = SendRedundantV4RepairChunkBatchCopyAsync(
                batch,
                serializedFrame,
                useBulkLane: false,
                lane: "control",
                dataPathSendAuthority: dataPathSendAuthority,
                ct: ct);
            var bulkTask = SendRedundantV4RepairChunkBatchCopyAsync(
                batch,
                serializedFrame,
                useBulkLane: true,
                lane: "bulk",
                dataPathSendAuthority: dataPathSendAuthority,
                ct: ct);
            physicalSendCompletion?.Register(Task.WhenAll(controlTask, bulkTask));
            var firstTask = await Task.WhenAny(controlTask, bulkTask).ConfigureAwait(false);
            var first = await firstTask.ConfigureAwait(false);
            var secondTask = ReferenceEquals(firstTask, controlTask) ? bulkTask : controlTask;

            if (first.Succeeded)
            {
                LogV4RepairDeliveryFirstSuccess(batch, first.Lane, started.ElapsedMilliseconds, firstLaneFailed: false);
                _ = ObserveRedundantV4RepairChunkBatchCopyAfterFirstSuccessAsync(batch, secondTask);
                return;
            }

            var second = await secondTask.ConfigureAwait(false);
            if (second.Succeeded)
            {
                LogV4RepairDeliveryFirstSuccess(batch, second.Lane, started.ElapsedMilliseconds, firstLaneFailed: true);
                return;
            }

            LocalOperationalLog.Warn(
                "SessionSecurity",
                $"event=filetransfer_v4_repair_delivery_both_failed; transport=nkn; transfer_id={batch.TransferId}; session_id={batch.SessionId}; frame_type={batch.Type}; first_lane={first.Lane}; second_lane={second.Lane}; first_error={first.Error?.GetType().Name ?? "(none)"}; second_error={second.Error?.GetType().Name ?? "(none)"}; batch_profile={ResolveBatchProfileNameForDiagnostics(batch)}; repair_delivery_mode={ResolveV4RepairDeliveryModeName(batch.RepairDeliveryMode)}");
            throw first.Error ?? second.Error ?? new InvalidOperationException("V4 repair chunk batch send failed on both lanes.");
        }

        private async Task<RedundantFeedbackSendResult> SendRedundantV4RepairChunkBatchCopyAsync(
            FileTransferChunkBatchFrameV4 batch,
            byte[] serializedFrame,
            bool useBulkLane,
            string lane,
            FileTransferDataPathSendAuthority? dataPathSendAuthority,
            CancellationToken ct)
        {
            var batchProfile = ResolveBatchProfileNameForDiagnostics(batch);
            var rawBytes = batch.DataSegments.Sum(static segment => segment?.Length ?? 0);
            try
            {
                await owner.SendFileTransferEnvelopeRawAsync(
                        MsgType.FileTransferDataFrame,
                        TransferId,
                        serializedFrame,
                        useBulkLane,
                        batch.Type,
                        ct: ct,
                        rawPayloadBytes: rawBytes,
                        batchChunkCount: batch.DataSegments.Count,
                        batchProfile: batchProfile,
                        forceRegularNknBulk: batch.ForceRegularNknBulk && useBulkLane,
                        dataPathSendAuthority: dataPathSendAuthority,
                        dataFrame: batch,
                        originatingDataSession: this)
                    .ConfigureAwait(false);

                return new RedundantFeedbackSendResult(lane, true, null);
            }
            catch (Exception ex)
            {
                LocalOperationalLog.Warn(
                    "SessionSecurity",
                    $"event=filetransfer_v4_repair_delivery_{lane}_failed; transport=nkn; transfer_id={batch.TransferId}; session_id={batch.SessionId}; frame_type={batch.Type}; error={ex.GetType().Name}; batch_profile={batchProfile}; repair_delivery_mode={ResolveV4RepairDeliveryModeName(batch.RepairDeliveryMode)}");
                return new RedundantFeedbackSendResult(lane, false, ex);
            }
        }

        private static async Task ObserveRedundantV4RepairChunkBatchCopyAfterFirstSuccessAsync(
            FileTransferChunkBatchFrameV4 batch,
            Task<RedundantFeedbackSendResult> copyTask)
        {
            try
            {
                var result = await copyTask.ConfigureAwait(false);
                LocalOperationalLog.Info(
                    "SessionSecurity",
                    $"event=filetransfer_v4_repair_delivery_secondary_completed; transport=nkn; transfer_id={batch.TransferId}; session_id={batch.SessionId}; frame_type={batch.Type}; lane={result.Lane}; succeeded={(result.Succeeded ? 1 : 0)}; error={result.Error?.GetType().Name ?? "(none)"}; batch_profile={ResolveBatchProfileNameForDiagnostics(batch)}; repair_delivery_mode={ResolveV4RepairDeliveryModeName(batch.RepairDeliveryMode)}");
            }
            catch (Exception ex)
            {
                LocalOperationalLog.Warn(
                    "SessionSecurity",
                    $"event=filetransfer_v4_repair_delivery_secondary_observe_failed; transport=nkn; transfer_id={batch.TransferId}; session_id={batch.SessionId}; frame_type={batch.Type}; error={ex.GetType().Name}; batch_profile={ResolveBatchProfileNameForDiagnostics(batch)}; repair_delivery_mode={ResolveV4RepairDeliveryModeName(batch.RepairDeliveryMode)}");
            }
        }

        private static void LogV4RepairDeliveryFirstSuccess(
            FileTransferChunkBatchFrameV4 batch,
            string lane,
            long elapsedMs,
            bool firstLaneFailed)
        {
            LocalOperationalLog.Info(
                "SessionSecurity",
                $"event=filetransfer_v4_repair_delivery_first_success; transport=nkn; transfer_id={batch.TransferId}; session_id={batch.SessionId}; frame_type={batch.Type}; lane={lane}; elapsed_ms={elapsedMs}; first_lane_failed={(firstLaneFailed ? 1 : 0)}; batch_profile={ResolveBatchProfileNameForDiagnostics(batch)}; repair_delivery_mode={ResolveV4RepairDeliveryModeName(batch.RepairDeliveryMode)}");
        }

        private static string GetFeedbackEventName(int protocolVersion, string suffix)
            => suffix switch
            {
                "first_success" => "filetransfer_v4_feedback_first_success",
                "secondary_completed" => "filetransfer_v4_feedback_secondary_completed",
                "secondary_observe_failed" => "filetransfer_v4_feedback_secondary_observe_failed",
                "both_failed" => "filetransfer_v4_feedback_both_failed",
                "bulk_sent" => "filetransfer_v4_feedback_bulk_sent",
                "bulk_failed" => "filetransfer_v4_feedback_bulk_failed",
                "control_failed" => "filetransfer_v4_feedback_control_failed",
                _ => $"filetransfer_v4_feedback_{suffix}",
            };

        private async Task SendChunkBatchV4Async(
            FileTransferChunkBatchFrameV4 batch,
            FileTransferDataPathSendAuthority? dataPathSendAuthority,
            PhysicalSendCompletionTracker? physicalSendCompletion,
            CancellationToken ct)
        {
            byte[]? serializedFrame = null;
            FileTransferTransportBudgetMeasurement budgetMeasurement = default;
            var fitsTransportBudget = false;
            try
            {
                serializedFrame = SerializeFileTransferDataFrameForWire(batch);
                fitsTransportBudget = owner.TryMeasureFileTransferDataFrameTransportBudget(
                        TransferId,
                        MsgType.FileTransferDataFrame,
                        serializedFrame,
                        useBulkLane: true,
                        out budgetMeasurement) &&
                    budgetMeasurement.Fits;
            }
            catch (InvalidOperationException)
            {
                // Oversized V4 batches are split below into smaller V4 sub-batches.
            }

            if (fitsTransportBudget && serializedFrame is not null)
            {
                await SendFittingChunkBatchV4Async(
                        batch,
                        serializedFrame,
                        budgetMeasurement,
                        dataPathSendAuthority,
                        physicalSendCompletion,
                        ct)
                    .ConfigureAwait(false);
                return;
            }

            await SendChunkBatchAsFittingV4SubBatchesAsync(
                    batch,
                    "payload_budget_fallback",
                    dataPathSendAuthority,
                    physicalSendCompletion,
                    ct)
                .ConfigureAwait(false);
        }

        private async Task SendFittingChunkBatchV4Async(
            FileTransferChunkBatchFrameV4 batch,
            byte[] serializedFrame,
            FileTransferTransportBudgetMeasurement budgetMeasurement,
            FileTransferDataPathSendAuthority? dataPathSendAuthority,
            PhysicalSendCompletionTracker? physicalSendCompletion,
            CancellationToken ct)
        {
            var rawBytes = batch.DataSegments.Sum(static segment => segment?.Length ?? 0);
            var finalChunkIndex = batch.StartChunkIndex + batch.DataSegments.Count - 1;
            var batchProfile = ResolveBatchProfileNameForDiagnostics(batch);
            var isRepairBatch = IsV4RepairChunkBatch(batch);
            var useControlBulkRepair = isRepairBatch &&
                batch.RepairDeliveryMode == FileTransferV4RepairDeliveryMode.ControlBulkRedundant;
            var lane = useControlBulkRepair ? "control_bulk" : "bulk";
            var repairDeliveryMode = isRepairBatch
                ? ResolveV4RepairDeliveryModeName(batch.RepairDeliveryMode)
                : "none";
            var rawToBridgePayloadRatio = budgetMeasurement.BridgePayloadBytes > 0
                ? rawBytes / (double)budgetMeasurement.BridgePayloadBytes
                : 0D;
            var bridgePayloadFillPercent = budgetMeasurement.BridgePayloadBytes * 100D / FileTransferMaxBridgePayloadBytes;
            RecordChunkBatchTransportSummary(
                rawBytes,
                budgetMeasurement.BridgePayloadBytes,
                batch.DataSegments.Count,
                isRepairBatch);
            if (isRepairBatch || FileTransferDiagnosticLogPolicy.TraceEnabled)
            {
                LocalOperationalLog.Info(
                    "SessionSecurity",
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "event=filetransfer_chunk_batch_sent_as_batch; transport=nkn; transfer_id={0}; session_id={1}; frame_type={2}; chunk_range={3}-{4}; chunk_frame_count={5}; batch_chunk_count={5}; raw_bytes={6}; lane={7}; batch_profile={8}; repair_delivery_mode={9}; raw_to_bridge_payload_ratio={10:F3}; bridge_payload_fill_percent={11:F2}",
                        batch.TransferId,
                        batch.SessionId,
                        batch.Type,
                        batch.StartChunkIndex,
                        finalChunkIndex,
                        batch.DataSegments.Count,
                        rawBytes,
                        lane,
                        batchProfile,
                        repairDeliveryMode,
                        rawToBridgePayloadRatio,
                        bridgePayloadFillPercent));
            }

            if (useControlBulkRepair)
            {
                if (dataPathSendAuthority is { } authority && IsFileTunaV4TargetTuna(authority))
                {
                    await owner.SendFileTransferEnvelopeRawAsync(
                            MsgType.FileTransferDataFrame,
                            TransferId,
                            serializedFrame,
                            useBulkLane: true,
                            batch.Type,
                            ct: ct,
                            rawPayloadBytes: rawBytes,
                            batchChunkCount: batch.DataSegments.Count,
                            batchProfile: batchProfile,
                            forceRegularNknBulk: false,
                            requireAcceleratedBulk: true,
                            allowAccelerationDuringRegularNknFallback: true,
                            dataPathSendAuthority: dataPathSendAuthority,
                            dataFrame: batch,
                            originatingDataSession: this)
                        .ConfigureAwait(false);
                    return;
                }

                await SendV4RepairChunkBatchWithBulkRedundancyAsync(
                        batch,
                        serializedFrame,
                        dataPathSendAuthority,
                        physicalSendCompletion,
                        ct)
                    .ConfigureAwait(false);
                return;
            }

            var requireTunaBulk = dataPathSendAuthority is { } sendAuthority &&
                IsFileTunaV4TargetTuna(sendAuthority);

            await owner.SendFileTransferEnvelopeRawAsync(
                    MsgType.FileTransferDataFrame,
                    TransferId,
                    serializedFrame,
                    useBulkLane: true,
                    batch.Type,
                    ct: ct,
                    rawPayloadBytes: rawBytes,
                    batchChunkCount: batch.DataSegments.Count,
                    batchProfile: batchProfile,
                    forceRegularNknBulk: batch.ForceRegularNknBulk && !requireTunaBulk,
                    requireAcceleratedBulk: requireTunaBulk,
                    allowAccelerationDuringRegularNknFallback: requireTunaBulk,
                    dataPathSendAuthority: dataPathSendAuthority,
                    dataFrame: batch,
                    originatingDataSession: this)
                .ConfigureAwait(false);
        }

        private async Task SendChunkBatchAsFittingV4SubBatchesAsync(
            FileTransferChunkBatchFrameV4 batch,
            string reason,
            FileTransferDataPathSendAuthority? dataPathSendAuthority,
            PhysicalSendCompletionTracker? physicalSendCompletion,
            CancellationToken ct)
        {
            var perFrameRawBytes = string.Join(",", batch.DataSegments.Select(static segment => segment?.Length ?? 0));
            var finalChunkIndex = batch.StartChunkIndex + batch.DataSegments.Count - 1;
            LocalOperationalLog.Info(
                "SessionSecurity",
                $"event=filetransfer_chunk_batch_split_for_transport; transport=nkn; transfer_id={batch.TransferId}; session_id={batch.SessionId}; original_frame_type={batch.Type}; split_chunk_range={batch.StartChunkIndex}-{finalChunkIndex}; chunk_frame_count={batch.DataSegments.Count}; per_frame_raw_bytes={perFrameRawBytes}; lane=bulk; reason={reason}");

            var v6MetadataBatch = batch as FileTransferChunkBatchFrameV6;
            var startOffset = 0;
            while (startOffset < batch.DataSegments.Count)
            {
                ct.ThrowIfCancellationRequested();
                FileTransferChunkBatchFrameV4? lastFittingBatch = null;
                byte[]? lastFittingPayload = null;
                FileTransferTransportBudgetMeasurement lastFittingMeasurement = default;
                var endOffsetExclusive = startOffset;
                for (var candidateEndExclusive = startOffset + 1; candidateEndExclusive <= batch.DataSegments.Count; candidateEndExclusive++)
                {
                    var candidateSegments = batch.DataSegments
                        .Skip(startOffset)
                        .Take(candidateEndExclusive - startOffset)
                        .ToArray();
                    var candidateBatch = new FileTransferChunkBatchFrameV6
                    {
                        SessionId = batch.SessionId,
                        TransferId = batch.TransferId,
                        StartChunkIndex = batch.StartChunkIndex + startOffset,
                        ChunkCount = candidateSegments.Length,
                        DataSegments = candidateSegments,
                        BatchProfile = ResolveBatchProfileNameForDiagnostics(batch),
                        RepairDeliveryMode = batch.RepairDeliveryMode,
                        ForceRegularNknBulk = batch.ForceRegularNknBulk,
                        TransportEpoch = v6MetadataBatch?.TransportEpoch ?? 0,
                        BatchId = v6MetadataBatch?.BatchId,
                        RepairRequestId = v6MetadataBatch?.RepairRequestId,
                        Priority = v6MetadataBatch?.Priority,
                        RecoveryMode = v6MetadataBatch?.RecoveryMode,
                    };
                    byte[] candidatePayload;
                    try
                    {
                        candidatePayload = SerializeFileTransferDataFrameForWire(candidateBatch);
                    }
                    catch (InvalidOperationException)
                    {
                        break;
                    }

                    if (!owner.TryMeasureFileTransferDataFrameTransportBudget(
                            TransferId,
                            MsgType.FileTransferDataFrame,
                            candidatePayload,
                            useBulkLane: true,
                            out var candidateMeasurement) ||
                        !candidateMeasurement.Fits)
                    {
                        break;
                    }

                    lastFittingBatch = candidateBatch;
                    lastFittingPayload = candidatePayload;
                    lastFittingMeasurement = candidateMeasurement;
                    endOffsetExclusive = candidateEndExclusive;
                }

            if (lastFittingBatch is null || lastFittingPayload is null)
            {
                LocalOperationalLog.Warn(
                    "SessionSecurity",
                    $"event=filetransfer_chunk_batch_split_no_fit; transport=nkn; transfer_id={batch.TransferId}; session_id={batch.SessionId}; frame_type={batch.Type}; chunk_index={batch.StartChunkIndex + startOffset}; raw_bytes={batch.DataSegments[startOffset]?.Length ?? 0}; lane=bulk; reason=payload_budget_or_transport_context_unavailable");
                throw new InvalidOperationException("A V6 chunk segment could not fit inside the transport payload budget or the NKN transport context was unavailable.");
            }

                await SendFittingChunkBatchV4Async(
                        lastFittingBatch,
                        lastFittingPayload,
                        lastFittingMeasurement,
                        dataPathSendAuthority,
                        physicalSendCompletion,
                        ct)
                    .ConfigureAwait(false);
                startOffset = endOffsetExclusive;
            }
        }

        private static bool IsV4RepairChunkBatch(FileTransferChunkBatchFrameV4 batch)
            => batch.RepairDeliveryMode == FileTransferV4RepairDeliveryMode.ControlBulkRedundant ||
               batch.BatchProfile.StartsWith("v4_repair_", StringComparison.OrdinalIgnoreCase);

        private static string ResolveV4RepairDeliveryModeName(FileTransferV4RepairDeliveryMode mode)
            => mode == FileTransferV4RepairDeliveryMode.ControlBulkRedundant
                ? "control_bulk_escalated"
                : "bulk_only";

        public bool TryDeliverOwnedCompletion(FileTransferCompleteFrameV4 frame, NknBridgeChannel channel, FileTransferTransportKind transportKind)
        {
            int queuedFrames = 0;
            long queuedBytes = 0;
            bool Enqueue()
            {
                lock (queueGate)
                {
                    if (!TryReserveQueuedFrame(QueuedControlFrameEstimatedBytes, false, out queuedFrames, out queuedBytes))
                        return false;
                    var receipt = new FileTransferReceivedDataFrame(frame, transportKind, MapBridgeChannel(channel), DateTimeOffset.UtcNow);
                    if (priorityFrames.Writer.TryWrite(new(receipt, QueuedControlFrameEstimatedBytes, true, false)))
                        return true;
                    ReleaseQueuedFrame(QueuedControlFrameEstimatedBytes, false);
                    return false;
                }
            }
            if (!owner.TryTrackOwnedBinaryCompletion(frame, this, Enqueue, out var reason))
            {
                // Overflow notifies subscribers. Never do that under the offer's state lock.
                if (reason == "completion_enqueue_rejected") FailQueueOverflow(frame, channel, QueuedControlFrameEstimatedBytes);
                return false;
            }
            TraceQueuedFrame(frame, channel, true, queuedFrames, queuedBytes);
            return true;
        }

        public void Deliver(
            FileTransferDataFrame frame,
            NknBridgeChannel channel,
            FileTransferTransportKind receivedTransportKind = FileTransferTransportKind.Unknown,
            string? peerId = null,
            FileTransferFallbackTailYieldEvidence? yieldEvidence = null)
        {
            var isRuntimeUnlockPreCommitFrame = IsRuntimeUnlockPreCommitProbeFrame(frame);
            var isRuntimeUnlockPreCommitAckFrame = frame is FileTransferRuntimeUnlockPreCommitProbeAckFrame;
            var runtimeUnlockAuthorityHandler = isRuntimeUnlockPreCommitAckFrame
                ? runtimeUnlockAuthorityFrameReceived
                : null;
            var effectiveTransportKind = receivedTransportKind == FileTransferTransportKind.Unknown
                ? ResolveInboundFileTransferDataFrameTransportKind(channel)
                : receivedTransportKind;
            if (disposed != 0)
            {
                if (isRuntimeUnlockPreCommitFrame)
                {
                    owner.LogRuntimeUnlockPreCommitProbeReceiveDispatch(
                        frame,
                        channel,
                        effectiveTransportKind,
                        "rejected",
                        "session_disposed",
                        priority: false,
                        queuedFramesAfter: 0,
                        queuedBytesAfter: 0);
                }

                return;
            }

            if (isRuntimeUnlockPreCommitFrame)
            {
                owner.LogRuntimeUnlockPreCommitProbeReceiveDispatch(
                    frame,
                    channel,
                    effectiveTransportKind,
                    "attempted",
                    runtimeUnlockAuthorityHandler is not null ? "direct_core_handoff" : "queue_handoff",
                    priority: runtimeUnlockAuthorityHandler is not null,
                    queuedFramesAfter: 0,
                    queuedBytesAfter: 0);
            }

            var receivedFrame = new FileTransferReceivedDataFrame(
                frame,
                effectiveTransportKind,
                MapBridgeChannel(channel),
                DateTimeOffset.UtcNow) { YieldEvidence = yieldEvidence };
            if (isRuntimeUnlockPreCommitAckFrame &&
                runtimeUnlockAuthorityHandler is not null)
            {
                runtimeUnlockAuthorityHandler(
                    this,
                    new FileTransferRuntimeUnlockAuthorityFrameReceivedEventArgs(receivedFrame));
                return;
            }

            var estimatedBytes = EstimateQueuedFrameBytes(frame);
            var prioritized = ShouldPrioritizeQueuedFileTransferDataFrame(frame);
            var bypassRegularQueueCapacity =
                prioritized &&
                ShouldBypassRegularQueueCapacityForPriorityControlFrame(frame);
            if (!TryReserveQueuedFrame(estimatedBytes, bypassRegularQueueCapacity, out var queuedFramesAfter, out var queuedBytesAfter))
            {
                if (bypassRegularQueueCapacity)
                {
                    LogPriorityControlFrameQueueOutcome(
                        frame,
                        channel,
                        effectiveTransportKind,
                        "rejected",
                        "priority_control_queue_capacity_exceeded",
                        bypassRegularQueueCapacity,
                        queuedFramesAfter,
                        queuedBytesAfter);
                    return;
                }

                if (isRuntimeUnlockPreCommitFrame)
                {
                    owner.LogRuntimeUnlockPreCommitProbeReceiveDispatch(
                        frame,
                        channel,
                        effectiveTransportKind,
                        "rejected",
                        "queue_capacity_exceeded",
                        priority: false,
                        queuedFramesAfter,
                        queuedBytesAfter);
                }

                LogPriorityControlFrameQueueOutcome(
                    frame,
                    channel,
                    effectiveTransportKind,
                    "rejected",
                    "queue_capacity_exceeded",
                    bypassRegularQueueCapacity,
                    queuedFramesAfter,
                    queuedBytesAfter);
                FailQueueOverflow(frame, channel, estimatedBytes);
                return;
            }

            var writer = isRuntimeUnlockPreCommitAckFrame
                ? runtimeUnlockAuthorityFrames.Writer
                : prioritized
                    ? priorityFrames.Writer
                    : frames.Writer;
            if (!writer.TryWrite(new QueuedFileTransferDataFrame(receivedFrame, estimatedBytes, !bypassRegularQueueCapacity, bypassRegularQueueCapacity)))
            {
                ReleaseQueuedFrame(estimatedBytes, bypassRegularQueueCapacity);

                if (isRuntimeUnlockPreCommitFrame)
                {
                    owner.LogRuntimeUnlockPreCommitProbeReceiveDispatch(
                        frame,
                        channel,
                        effectiveTransportKind,
                        "rejected",
                        "queue_write_failed",
                        isRuntimeUnlockPreCommitAckFrame || prioritized,
                        queuedFramesAfter,
                        queuedBytesAfter);
                }

                LogPriorityControlFrameQueueOutcome(
                    frame,
                    channel,
                    effectiveTransportKind,
                    "rejected",
                    "queue_write_failed",
                    bypassRegularQueueCapacity,
                    queuedFramesAfter,
                    queuedBytesAfter);
                if (disposed == 0)
                {
                    FailQueueOverflow(frame, channel, estimatedBytes);
                }

                return;
            }

            if (isRuntimeUnlockPreCommitFrame)
            {
                owner.LogRuntimeUnlockPreCommitProbeReceiveDispatch(
                    frame,
                    channel,
                    effectiveTransportKind,
                    isRuntimeUnlockPreCommitAckFrame ? "queued" : "dispatched",
                    isRuntimeUnlockPreCommitAckFrame ? "queued_for_core_authority_handler" : "queued_for_core",
                    isRuntimeUnlockPreCommitAckFrame || prioritized,
                    queuedFramesAfter,
                    queuedBytesAfter);
            }

            LogPriorityControlFrameQueueOutcome(
                frame,
                channel,
                effectiveTransportKind,
                "queued",
                isRuntimeUnlockPreCommitAckFrame ? "queued_for_core_authority_handler" : "queued_for_core",
                bypassRegularQueueCapacity,
                queuedFramesAfter,
                queuedBytesAfter);

            if (frame is FileTransferFallbackTailYieldFrameV6 yieldFrame)
            {
                owner.RaiseFileTransferFallbackTailYieldProofReceived(yieldFrame, peerId, yieldEvidence);
            }

            TraceQueuedFrame(frame, channel, prioritized, queuedFramesAfter, queuedBytesAfter);
        }

        private static void TraceQueuedFrame(FileTransferDataFrame frame, NknBridgeChannel channel, bool prioritized,
            int queuedFramesAfter, long queuedBytesAfter)
        {
            if (FileTransferDiagnosticLogPolicy.TraceEnabled)
            {
                LocalOperationalLog.Info(
                    "SessionSecurity",
                    $"event=filetransfer_data_frame_dispatched; transport=nkn; transfer_id={frame.TransferId}; session_id={frame.SessionId}; frame_type={frame.Type}; chunk_index={GetFileTransferDataFrameChunkIndex(frame)}; lane={MapBridgeChannel(channel)}; priority={(prioritized ? 1 : 0)}; queued_frames={queuedFramesAfter}; queued_bytes={queuedBytesAfter}");
            }
        }

        private static bool ShouldPrioritizeQueuedFileTransferDataFrame(FileTransferDataFrame frame)
            => IsCorrelatedBootstrapDataFrame(frame) ||
               IsReceiverFeedbackDataFrame(frame) ||
               IsV6RecoveryControlDataFrame(frame) ||
               IsTerminalDataFrame(frame) ||
               IsRuntimeUnlockPreCommitProbeFrame(frame) ||
               frame is FileTransferPauseControlFrameV4;

        private static bool ShouldBypassRegularQueueCapacityForPriorityControlFrame(FileTransferDataFrame frame)
            => frame is FileTransferFrontierRequestFrameV6 or FileTransferFallbackBootstrapRequestFrameV6;

        private void LogPriorityControlFrameQueueOutcome(
            FileTransferDataFrame frame,
            NknBridgeChannel channel,
            FileTransferTransportKind transportKind,
            string outcome,
            string reason,
            bool bypassedQueueCapacity,
            int queuedFramesAfter,
            long queuedBytesAfter)
        {
            if (frame is not FileTransferFrontierRequestFrameV6 request)
            {
                return;
            }

            LocalOperationalLog.Info(
                "SessionSecurity",
                $"event=filetransfer_v6_frontier_request_transport_{outcome}; {FileTransferDiagnosticScopeEvidence.Format(request.SessionId, request.TransferId)}transport=nkn; transfer_id={SanitizeLogToken(request.TransferId)}; session_id={SanitizeLogToken(request.SessionId)}; frame_type={SanitizeLogToken(request.Type)}; lane={MapBridgeChannel(channel)}; actual_transport={FormatFileTransferTransportKindForLog(transportKind)}; priority=1; queue_capacity_bypassed={(bypassedQueueCapacity ? 1 : 0)}; queued_frames={queuedFramesAfter}; queued_bytes={queuedBytesAfter}; transport_epoch={request.TransportEpoch}; repair_request_id={SanitizeLogToken(request.RepairRequestId ?? "(none)")}; request_correlation_id={SanitizeLogToken(request.RequestCorrelationId ?? "(none)")}; range_count={request.MissingRanges.Count}; first_start_chunk_index={(request.MissingRanges.Count > 0 ? request.MissingRanges[0].StartChunkIndex : -1)}; requested_chunk_count={(request.MissingRanges.Count > 0 ? request.MissingRanges[0].ChunkCount : 0)}; decision_reason={SanitizeLogToken(reason)}");
            if (string.Equals(outcome, "rejected", StringComparison.Ordinal))
            {
                owner.LogFallbackFrontierRequestReceiveDispatchRejectedFromTransportQueue(
                    request,
                    channel,
                    transportKind,
                    reason);
            }
        }

        private void RecordChunkBatchTransportSummary(
            long rawBytes,
            int bridgePayloadBytes,
            int chunkCount,
            bool repairBatch)
        {
            lock (transportSummaryGate)
            {
                chunkBatchTransportSummaryCount++;
                if (repairBatch)
                {
                    chunkBatchTransportSummaryRepairCount++;
                }
                else
                {
                    chunkBatchTransportSummaryNormalCount++;
                }

                chunkBatchTransportSummaryRawBytes += Math.Max(0L, rawBytes);
                chunkBatchTransportSummaryBridgePayloadBytes += Math.Max(0, bridgePayloadBytes);
                chunkBatchTransportSummaryChunkCount += Math.Max(0, chunkCount);
                chunkBatchTransportSummaryMaxChunkCount = Math.Max(chunkBatchTransportSummaryMaxChunkCount, chunkCount);
            }
        }

        private void LogChunkBatchTransportSummary()
        {
            long count;
            long normalCount;
            long repairCount;
            long rawBytes;
            long bridgePayloadBytes;
            long chunkCount;
            int maxChunkCount;
            lock (transportSummaryGate)
            {
                count = chunkBatchTransportSummaryCount;
                if (count <= 0)
                {
                    return;
                }

                normalCount = chunkBatchTransportSummaryNormalCount;
                repairCount = chunkBatchTransportSummaryRepairCount;
                rawBytes = chunkBatchTransportSummaryRawBytes;
                bridgePayloadBytes = chunkBatchTransportSummaryBridgePayloadBytes;
                chunkCount = chunkBatchTransportSummaryChunkCount;
                maxChunkCount = chunkBatchTransportSummaryMaxChunkCount;
            }

            var rawToBridgePayloadRatio = bridgePayloadBytes > 0
                ? rawBytes / (double)bridgePayloadBytes
                : 0D;
            var bridgePayloadFillPercent = count > 0
                ? bridgePayloadBytes * 100D / (FileTransferMaxBridgePayloadBytes * (double)count)
                : 0D;
            var averageChunkCount = count > 0
                ? chunkCount / (double)count
                : 0D;
            LocalOperationalLog.Info(
                "SessionSecurity",
                string.Format(
                    CultureInfo.InvariantCulture,
                    "event=filetransfer_chunk_batch_transport_summary; transport=nkn; transfer_id={0}; session_id={1}; batch_frames_sent_total={2}; normal_batch_frames_sent_total={3}; repair_batch_frames_sent_total={4}; raw_bytes_sent_total={5}; bridge_payload_bytes_total={6}; chunk_count_sent_total={7}; batch_chunk_count={8:F2}; average_batch_chunk_count={8:F2}; max_batch_chunk_count={9}; raw_to_bridge_payload_ratio={10:F3}; bridge_payload_fill_percent={11:F2}",
                    TransferId,
                    SessionId,
                    count,
                    normalCount,
                    repairCount,
                    rawBytes,
                    bridgePayloadBytes,
                    chunkCount,
                    averageChunkCount,
                    maxChunkCount,
                    rawToBridgePayloadRatio,
                    bridgePayloadFillPercent));
        }

        private bool TryReserveQueuedFrame(
            long estimatedBytes,
            bool bypassRegularQueueCapacity,
            out int queuedFramesAfter,
            out long queuedBytesAfter)
        {
            lock (queueGate)
            {
                queuedFramesAfter = queuedFrameCount;
                queuedBytesAfter = queuedBytes;
                if (disposed != 0)
                {
                    return false;
                }

                if (bypassRegularQueueCapacity)
                {
                    queuedFramesAfter = queuedFrameCount + queuedPriorityControlFrameCount;
                    queuedBytesAfter = queuedBytes + queuedPriorityControlBytes;
                    if (queuedPriorityControlFrameCount >= FileTransferDataSessionMaxPriorityControlFrames ||
                        queuedPriorityControlBytes > FileTransferDataSessionMaxPriorityControlBytes - estimatedBytes)
                    {
                        return false;
                    }

                    queuedPriorityControlFrameCount++;
                    queuedPriorityControlBytes += estimatedBytes;
                    queuedFramesAfter = queuedFrameCount + queuedPriorityControlFrameCount;
                    queuedBytesAfter = queuedBytes + queuedPriorityControlBytes;
                    return true;
                }

                if (queuedFrameCount >= FileTransferDataSessionMaxQueuedFrames ||
                    queuedBytes > FileTransferDataSessionMaxQueuedBytes - estimatedBytes)
                {
                    return false;
                }

                queuedFrameCount++;
                queuedBytes += estimatedBytes;
                queuedFramesAfter = queuedFrameCount + queuedPriorityControlFrameCount;
                queuedBytesAfter = queuedBytes + queuedPriorityControlBytes;
                return true;
            }
        }

        private void ReleaseQueuedFrame(long estimatedBytes, bool priorityControlBudget)
        {
            lock (queueGate)
            {
                if (priorityControlBudget)
                {
                    if (queuedPriorityControlFrameCount > 0)
                    {
                        queuedPriorityControlFrameCount--;
                    }

                    queuedPriorityControlBytes = Math.Max(0L, queuedPriorityControlBytes - estimatedBytes);
                    return;
                }

                if (queuedFrameCount > 0)
                {
                    queuedFrameCount--;
                }

                queuedBytes = Math.Max(0L, queuedBytes - estimatedBytes);
            }
        }

        private bool TryBeginRetirement(bool suppressRemoteOpen, string reason)
        {
            lock (owner.gate)
            {
                lock (queueGate)
                {
                    if (disposed != 0) return false;
                    Volatile.Write(ref disposed, 1);
                    openFinished.TrySetResult();
                }
                lock (owner.activationPausePublicationGate)
                {
                    var held = initialReceiverBarrierPauseGeneration;
                    if (OfferOwner is { End: FileOfferEnd.Live } offer && held > 0 &&
                        held == owner.fileTransferTunaActivationPauseGeneration && held == owner.ordinaryNegotiationPauseGeneration &&
                        OwnedReceiverBarrierPauseGeneration != held && owner.IsSessionNegotiationPauseCurrent(SessionId) &&
                        IsUnavailableForTunaActivationPause(out _))
                        offer.RetainedOrdinaryPauseGeneration = held;
                }
                owner.DetachFileTransferDataSessionLocked(this, suppressRemoteOpen, reason);
                return true;
            }
        }

        private void FailQueueOverflow(FileTransferDataFrame frame, NknBridgeChannel channel, long estimatedBytes)
        {
            if (!TryBeginRetirement(suppressRemoteOpen: true, FileTransferResultCodes.ReceiverBufferExhausted)) return;
            int queuedFramesSnapshot;
            long queuedBytesSnapshot;
            lock (queueGate)
            {
                queuedFramesSnapshot = queuedFrameCount + queuedPriorityControlFrameCount;
                queuedBytesSnapshot = queuedBytes + queuedPriorityControlBytes;
            }

            Interlocked.Exchange(ref available, 0);
            LocalOperationalLog.Warn(
                "SessionSecurity",
                $"event=filetransfer_data_session_overflow; transport=nkn; transfer_id={frame.TransferId}; session_id={frame.SessionId}; frame_type={frame.Type}; chunk_index={GetFileTransferDataFrameChunkIndex(frame)}; lane={MapBridgeChannel(channel)}; queued_frames={queuedFramesSnapshot}; queued_bytes={queuedBytesSnapshot}; frame_estimated_bytes={estimatedBytes}; reason={FileTransferResultCodes.ReceiverBufferExhausted}");

            availabilityChanged?.Invoke(
                this,
                new FileTransferDataSessionAvailabilityChangedEventArgs(
                    isAvailable: false,
                    reason: FileTransferResultCodes.ReceiverBufferExhausted,
                    requiresResumeRequest: true));

            frames.Writer.TryComplete(new InvalidOperationException(FileTransferResultCodes.ReceiverBufferExhausted));
            priorityFrames.Writer.TryComplete(new InvalidOperationException(FileTransferResultCodes.ReceiverBufferExhausted));
            owner.RemoveFileTransferDataSession(
                this,
                requireLocalOpenForRemoteDelivery: true,
                reason: FileTransferResultCodes.ReceiverBufferExhausted);
        }

        private static long EstimateQueuedFrameBytes(FileTransferDataFrame frame)
        {
            if (frame is not FileTransferChunkBatchFrameV4 batch)
            {
                return QueuedControlFrameEstimatedBytes;
            }

            long rawBytes = QueuedControlFrameEstimatedBytes;
            foreach (var segment in batch.DataSegments)
            {
                rawBytes += segment?.Length ?? 0;
                if (rawBytes >= FileTransferDataSessionMaxQueuedBytes)
                {
                    return FileTransferDataSessionMaxQueuedBytes;
                }
            }

            return rawBytes;
        }

        public void SetAvailability(
            bool isAvailable,
            string reason,
            bool requiresResumeRequest,
            FileTransferTransportHandoffKind handoffKind = FileTransferTransportHandoffKind.None,
            FileTransferTransportKind targetTransport = FileTransferTransportKind.Unknown,
            PostTunaFallbackHandoffEvidence? postTunaFallbackHandoffEvidence = null,
            PostTunaFallbackAvailabilityProofEvidence? postTunaFallbackProofBoundary = null,
            long receiverBarrierPauseGeneration = 0,
            long? expectedPauseGeneration = null,
            long? expectedAdmissionGeneration = null,
            long? releaseOfPauseGeneration = null,
            bool initializingChannel = false)
        {
            if (disposed != 0)
            {
                return;
            }

            var next = isAvailable ? 1 : 0;
            string? previousReason;
            var normalizedReason = string.IsNullOrWhiteSpace(reason) ? "transport_state_changed" : reason.Trim();
            var activationBarrier = !isAvailable && IsTunaActivationNegotiationAvailabilityReason(normalizedReason);
            if (postTunaFallbackHandoffEvidence is { IsComplete: true } evidence &&
                string.Equals(evidence.SessionId, SessionId, StringComparison.Ordinal) &&
                string.Equals(evidence.TransferId, TransferId, StringComparison.Ordinal))
            {
                var proofHandler = availabilityChanged;
                LocalOperationalLog.Info(
                    "NKN.Tuna",
                    $"event=filetransfer_data_session_availability_invoking; transfer_id={TransferId}; session_id={SessionId}; is_available={(IsAvailable ? 1 : 0)}; previous_available={(IsAvailable ? 1 : 0)}; reason={SanitizeLogToken(reason)}; requires_resume_request={(requiresResumeRequest ? 1 : 0)}; handoff_kind={FormatFileTransferTransportHandoffKindForLog(handoffKind)}; target_transport={FormatFileTransferTransportKindForLog(targetTransport)}; subscriber_count={proofHandler?.GetInvocationList().Length ?? 0}; proof_scoped_fallback_boundary=1; proof_transport_epoch={evidence.SourceTransportEpoch}");
                proofHandler?.Invoke(
                    this,
                    new FileTransferDataSessionAvailabilityChangedEventArgs(
                        IsAvailable,
                        reason,
                        requiresResumeRequest,
                        handoffKind,
                        targetTransport,
                        runtimeUnlockPreCommitProbeSnapshot: null,
                        evidence));
                return;
            }

            if (postTunaFallbackProofBoundary is { IsComplete: true } boundary &&
                string.Equals(boundary.PeerProofEvidence.SessionId, SessionId, StringComparison.Ordinal) &&
                string.Equals(boundary.PeerProofEvidence.TransferId, TransferId, StringComparison.Ordinal))
            {
                var proofHandler = availabilityChanged;
                LocalOperationalLog.Info(
                    "NKN.Tuna",
                    $"event=filetransfer_data_session_availability_invoking; transfer_id={TransferId}; session_id={SessionId}; is_available={(IsAvailable ? 1 : 0)}; previous_available={(IsAvailable ? 1 : 0)}; reason={SanitizeLogToken(reason)}; requires_resume_request={(requiresResumeRequest ? 1 : 0)}; handoff_kind={FormatFileTransferTransportHandoffKindForLog(handoffKind)}; target_transport={FormatFileTransferTransportKindForLog(targetTransport)}; subscriber_count={proofHandler?.GetInvocationList().Length ?? 0}; proof_scoped_fallback_boundary=1; proof_transport_epoch={boundary.PeerProofEvidence.TransportEpoch}; transaction_generation={boundary.PreCommitSnapshot.TransactionGeneration}; offer_generation={boundary.PreCommitSnapshot.OfferGeneration}; tuna_path_lease_generation={boundary.PreCommitSnapshot.TunaPathLeaseGeneration}; launch_generation={boundary.PreCommitSnapshot.LaunchGeneration}");
                proofHandler?.Invoke(
                    this,
                    new FileTransferDataSessionAvailabilityChangedEventArgs(
                        IsAvailable,
                        reason,
                        requiresResumeRequest,
                        handoffKind,
                        targetTransport,
                        runtimeUnlockPreCommitProbeSnapshot: null,
                        postTunaFallbackHandoffEvidence: null,
                        boundary));
                return;
            }

            // A plain recovery release can beat the open callback. Inherit the handshake
            // before processing that release, using the same ownership checks as the opener.
            if (!OpenFinished.IsCompleted && isAvailable && !requiresResumeRequest && handoffKind == FileTransferTransportHandoffKind.None &&
                targetTransport == FileTransferTransportKind.RegularNkn && IsBridgeRecoveryHoldReason(CurrentAvailabilityReason) &&
                string.Equals(normalizedReason, "transport_recovered", StringComparison.OrdinalIgnoreCase))
                owner.ApplyActiveTunaActivationPauseToNewFileTransferDataSession(this, "recovered_during_open", ordinaryOnly: true);

            int previous;
            lock (availabilityGate)
            {
                previousReason = availabilityReason;
                if (ShouldSuppressTransportLifecycleAvailabilityDuringTunaActivationPause(
                        isAvailable, normalizedReason, requiresResumeRequest, handoffKind, targetTransport))
                {
                    if (initialReceiverBarrierPauseGeneration == Interlocked.Read(ref owner.ordinaryNegotiationPauseGeneration))
                        overlappingRecoveryReason = isAvailable ? null : normalizedReason;
                    return;
                }

                if (expectedPauseGeneration is long expected)
                {
                    lock (owner.activationPausePublicationGate)
                    {
                        if (owner.fileTransferTunaActivationPauseGeneration != expected ||
                            (expectedAdmissionGeneration is long admission && owner.fileActivationResetGeneration != admission) ||
                            (activationBarrier && !owner.CanPublishFileActivationPause(this, expected, initializingChannel))) return;
                        // On open, only an ordinary handshake may share an existing bridge-recovery hold.
                        if (initializingChannel && available == 0 &&
                            (owner.ordinaryNegotiationPauseGeneration != expected || !IsBridgeRecoveryHoldReason(availabilityReason)))
                            return;
                        if (activationBarrier && owner.ordinaryNegotiationPauseGeneration == expected &&
                            available == 0 && !IsTunaActivationNegotiationAvailabilityReason(availabilityReason))
                        {
                            // Recovery already owns a hold. Keep it while installing this handshake's pause.
                            if (!IsBridgeRecoveryHoldReason(availabilityReason)) return;
                            overlappingRecoveryReason = availabilityReason;
                        }
                        if (releaseOfPauseGeneration is long held &&
                            (available != 0 || initialReceiverBarrierPauseGeneration != held ||
                             !IsTunaActivationNegotiationAvailabilityReason(availabilityReason))) return;
                        if (isAvailable) owner.ActivationPausePublishingForTests?.Invoke(false);
                        if (isAvailable && overlappingRecoveryReason is { } recoveryReason)
                        {
                            // End the handshake pause, not the recovery hold on this channel.
                            isAvailable = false;
                            next = 0;
                            reason = normalizedReason = recoveryReason;
                        }
                        previous = WriteAvailabilityLocked();
                        if (initializingChannel && OfferOwner is { } offer && offer.RetainedOrdinaryPauseGeneration == expected)
                            offer.RetainedOrdinaryPauseGeneration = 0;
                    }
                }
                else previous = WriteAvailabilityLocked();
                // Synchronous token callbacks may enter the transport. Never run them under the publication gate.
                if (activationBarrier) CancelTunaActivationPauseSends();
            }

            int WriteAvailabilityLocked()
            {
                if (!activationBarrier) overlappingRecoveryReason = null;
                var prior = Interlocked.Exchange(ref available, next);
                Volatile.Write(ref availabilityReason, normalizedReason);
                if (activationBarrier)
                {
                    initialReceiverBarrierPauseGeneration = receiverBarrierPauseGeneration;
                    Volatile.Write(ref lastTunaActivationPauseReason, normalizedReason);
                }

                if (isAvailable && prior == 0)
                {
                    if (IsTunaActivationNegotiationAvailabilityReason(previousReason))
                    {
                        Volatile.Write(ref lastTunaActivationPauseReason, previousReason);
                        Volatile.Write(ref lastTunaActivationPauseRecoveredUtcTicks, DateTimeOffset.UtcNow.UtcTicks);
                    }

                    ResetTunaActivationPauseSends();
                }

                availabilityGeneration = Math.Max(1, availabilityGeneration + 1);
                return prior;
            }

            var explicitHandoff = requiresResumeRequest &&
                                  handoffKind != FileTransferTransportHandoffKind.None;
            var activationBarrierReasonChanged =
                previous == next &&
                !string.Equals(previousReason, normalizedReason, StringComparison.OrdinalIgnoreCase) &&
                (activationBarrier || IsTunaActivationNegotiationAvailabilityReason(previousReason));
            if (previous == next && !explicitHandoff && !activationBarrierReasonChanged)
            {
                return;
            }

            var handler = availabilityChanged;
            var subscriberCount = handler?.GetInvocationList().Length ?? 0;
            if (requiresResumeRequest || explicitHandoff)
            {
                LocalOperationalLog.Info(
                    "NKN.Tuna",
                    $"event=filetransfer_data_session_availability_invoking; transfer_id={TransferId}; session_id={SessionId}; is_available={(isAvailable ? 1 : 0)}; previous_available={(previous != 0 ? 1 : 0)}; reason={SanitizeLogToken(reason)}; requires_resume_request={(requiresResumeRequest ? 1 : 0)}; handoff_kind={FormatFileTransferTransportHandoffKindForLog(handoffKind)}; target_transport={FormatFileTransferTransportKindForLog(targetTransport)}; subscriber_count={subscriberCount}");
            }

            if (handler is null)
            {
                if (requiresResumeRequest || explicitHandoff)
                {
                    LocalOperationalLog.Warn(
                        "NKN.Tuna",
                        $"event=filetransfer_data_session_availability_no_subscribers; transfer_id={TransferId}; session_id={SessionId}; is_available={(isAvailable ? 1 : 0)}; reason={SanitizeLogToken(reason)}; requires_resume_request={(requiresResumeRequest ? 1 : 0)}; handoff_kind={FormatFileTransferTransportHandoffKindForLog(handoffKind)}; target_transport={FormatFileTransferTransportKindForLog(targetTransport)}");
                }

                return;
            }

            handler.Invoke(
                this,
                new FileTransferDataSessionAvailabilityChangedEventArgs(
                    isAvailable,
                    reason,
                    requiresResumeRequest,
                    handoffKind,
                    targetTransport));
            if (isAvailable && previous == 0)
            {
                var generation = Interlocked.Read(ref owner.fileActivationHandoffResetGeneration);
                if (HasWaitingOrdinarySubscriber(generation))
                    owner.TryRequestCurrentTunaActivationHandoffForFileTransferSession(this, "file_channel_released", generation);
            }
        }

        private bool ShouldSuppressTransportLifecycleAvailabilityDuringTunaActivationPause(
            bool isAvailable,
            string normalizedReason,
            bool requiresResumeRequest,
            FileTransferTransportHandoffKind handoffKind,
            FileTransferTransportKind targetTransport)
        {
            if (!IsUnavailableForTunaActivationPause(out var pauseReason) ||
                !IsTransportLifecycleAvailabilityReason(normalizedReason) ||
                IsNormalToTunaActivationHandoff(handoffKind, targetTransport))
            {
                return false;
            }

            LocalOperationalLog.Info(
                "NKN.Tuna",
                $"event=filetransfer_tuna_activation_negotiation_availability_suppressed; transfer_id={SanitizeLogToken(TransferId)}; session_id={SanitizeLogToken(SessionId)}; pause_reason={SanitizeLogToken(pauseReason)}; incoming_reason={SanitizeLogToken(normalizedReason)}; incoming_available={(isAvailable ? 1 : 0)}; requires_resume_request={(requiresResumeRequest ? 1 : 0)}; handoff_kind={FormatFileTransferTransportHandoffKindForLog(handoffKind)}; target_transport={FormatFileTransferTransportKindForLog(targetTransport)}");
            return true;
        }

        private static bool IsTransportLifecycleAvailabilityReason(string? reason)
            => IsBridgeRecoveryHoldReason(reason) ||
               string.Equals(reason, "transport_recovered", StringComparison.OrdinalIgnoreCase);

        private static bool IsBridgeRecoveryHoldReason(string? reason)
            => string.Equals(reason, "receive_stall_recovery", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(reason, "transport_recovered_unproven", StringComparison.OrdinalIgnoreCase);

        public bool TryPublishHandoff(
            string reason,
            FileTransferTransportHandoffKind handoffKind,
            FileTransferTransportKind targetTransport,
            RuntimeUnlockRouteCommitSnapshot? runtimeUnlockPreCommitProbeSnapshot,
            long? ordinaryGeneration)
            => PublishHandoffToSubscribers(reason, handoffKind, targetTransport, runtimeUnlockPreCommitProbeSnapshot, ordinaryGeneration, false);

        public bool PublishHandoffToSubscribers(string reason, FileTransferTransportHandoffKind handoffKind,
            FileTransferTransportKind targetTransport, RuntimeUnlockRouteCommitSnapshot? runtimeUnlockPreCommitProbeSnapshot,
            long? ordinaryGeneration, bool waitingOnly)
        {
            if (disposed != 0 ||
                handoffKind == FileTransferTransportHandoffKind.None ||
                !ProbeBelongsToChannel(runtimeUnlockPreCommitProbeSnapshot, this))
            {
                return false;
            }

            Func<bool>? isCurrent = null;
            Task<bool>? finalAck = null;
            if (runtimeUnlockPreCommitProbeSnapshot is null && ShouldPersistPendingFileTransferV6Handoff(handoffKind, targetTransport))
            {
                if (ordinaryGeneration is not long generation) return false;
                lock (owner.accelerationGate)
                    if (owner.ordinaryFileFinalAck is { } ack && ack.Generation == generation) finalAck = ack.Result;
                isCurrent = () => owner.IsOrdinaryFileHandoffCurrent(generation, SessionId) &&
                    (finalAck?.IsCompletedSuccessfully != true || finalAck.Result);
                owner.OrdinaryFileHandoffBeforeDispatchForTests?.Invoke();
                if (!isCurrent()) return false;
            }
            var handler = availabilityChanged;
            var subscriberCount = handler?.GetInvocationList().Length ?? 0;
            LocalOperationalLog.Info(
                "NKN.Tuna",
                $"event=filetransfer_data_session_handoff_invoking; transfer_id={TransferId}; session_id={SessionId}; is_available={(IsAvailable ? 1 : 0)}; reason={SanitizeLogToken(reason)}; handoff_kind={FormatFileTransferTransportHandoffKindForLog(handoffKind)}; target_transport={FormatFileTransferTransportKindForLog(targetTransport)}; subscriber_count={subscriberCount}");

            if (handler is null)
            {
                if (waitingOnly) return false;
                var recorded = owner.TryRecordPendingFileTransferV6Handoff(
                    SessionId,
                    reason,
                    handoffKind,
                    targetTransport,
                    "session_no_subscribers",
                    runtimeUnlockPreCommitProbeSnapshot, ordinaryGeneration);
                LocalOperationalLog.Warn(
                    "NKN.Tuna",
                    $"event=filetransfer_data_session_handoff_no_subscribers; transfer_id={TransferId}; session_id={SessionId}; reason={SanitizeLogToken(reason)}; handoff_kind={FormatFileTransferTransportHandoffKindForLog(handoffKind)}; target_transport={FormatFileTransferTransportKindForLog(targetTransport)}");
                return recorded;
            }

            var args = new FileTransferDataSessionAvailabilityChangedEventArgs(
                    IsAvailable,
                    reason,
                    requiresResumeRequest: true,
                    handoffKind,
                    targetTransport,
                    runtimeUnlockPreCommitProbeSnapshot) { OrdinaryTunaHandoffIsCurrent = isCurrent, OrdinaryTunaFinalAck = finalAck };
            var delivered = false;
            foreach (EventHandler<FileTransferDataSessionAvailabilityChangedEventArgs> subscriber in handler.GetInvocationList())
            {
                if (isCurrent?.Invoke() == false) return false;
                if (isCurrent is not null && ordinaryGeneration is long source)
                {
                    lock (owner.accelerationGate)
                    {
                        if (IsDisposed || !isCurrent()) return false;
                        if (!ReferenceEquals(handler, availabilityChanged) && availabilityChanged?.GetInvocationList().Contains(subscriber) != true)
                            continue;
                        if (ordinaryWaiters.TryGetValue(subscriber, out var waiter) && waiter.Generation == source)
                        {
                            if (waiter.Delivered)
                            {
                                delivered = true; // An overlapping broadcast is satisfied, not rejected.
                                continue;
                            }
                            // ACK + commit permit the handoff, but do not release this channel's pause.
                            if (!args.IsAvailable || !IsAvailable) continue;
                            ordinaryWaiters[subscriber] = (source, true);
                        }
                        else if (waitingOnly) continue;
                    }
                }
                subscriber(this, args);
                delivered = true;
            }
            return delivered;
        }

        internal InitialActivationReceiverBarrierCloseReceipt ApplyInitialReceiverBarrierClose(
            InitialActivationReceiverBarrierCloseCommand command,
            long expectedTransportDataSessionGeneration)
        {
            lock (availabilityGate)
            {
                if (disposed != 0 || !ReferenceEquals(command.Authority.Source.DataSession, this) ||
                    expectedTransportDataSessionGeneration != Generation || available != 0 ||
                    initialReceiverBarrierPauseGeneration != command.Authority.PauseGeneration ||
                    !IsTunaActivationNegotiationAvailabilityReason(availabilityReason))
                {
                    return new(command, InitialActivationReceiverBarrierCloseApplyStatus.Stale,
                        "receiver_barrier_data_session_not_paused");
                }
                // Only this receiver is released. The session-wide pause and every
                // other transfer remain untouched; Core accepts the receipt before
                // resuming its state publisher. No generic availability callback.
                lock (owner.activationPausePublicationGate) OwnedReceiverBarrierPauseGeneration = null;
                available = 1;
                availabilityReason = "initial_activation_receiver_barrier_closed";
                availabilityGeneration++;
                ResetTunaActivationPauseSends();
                return new(command, InitialActivationReceiverBarrierCloseApplyStatus.Applied, "receiver_barrier_close_applied");
            }
        }

        internal long? OwnedReceiverBarrierPauseGeneration { get; private set; }
        internal void RegisterInitialReceiverBarrierExecution(InitialActivationReceiverBarrierExecutionFence execution, long pauseGeneration)
        {
            OwnedReceiverBarrierPauseGeneration = pauseGeneration;
            Volatile.Write(ref initialReceiverBarrierExecution, execution);
        }

        public void Dispose()
        {
            if (!TryBeginRetirement(suppressRemoteOpen: false, "disposed")) return;

            Volatile.Read(ref initialReceiverBarrierExecution)?.Invalidate();

            LogChunkBatchTransportSummary();
            frames.Writer.TryComplete();
            priorityFrames.Writer.TryComplete();
            runtimeUnlockAuthorityFrames.Writer.TryComplete();
            owner.RemoveFileTransferDataSession(this);
        }

        private readonly record struct QueuedFileTransferDataFrame(
            FileTransferReceivedDataFrame ReceivedFrame,
            long EstimatedBytes,
            bool CountsAgainstQueueBudget,
            bool CountsAgainstPriorityControlBudget);
    }

    private static string GetFileTransferDataFrameChunkIndex(FileTransferDataFrame frame)
        => frame switch
        {
            FileTransferChunkBatchFrameV4 batch => $"{batch.StartChunkIndex}-{batch.StartChunkIndex + batch.DataSegments.Count - 1}",
            _ => "(none)",
        };

    private static bool ShouldResumeSuppressedFileTransferDataSessionForV6RecoveryFrame(FileTransferDataFrame frame)
        => !IsCorrelatedBootstrapDataFrame(frame) && frame.Type is FileTransferProtocol.ReceiverStateFrameTypeV6
            or FileTransferProtocol.TransportEpochFrameTypeV6
            or FileTransferProtocol.TransportProbeFrameTypeV6
            or FileTransferProtocol.RuntimeUnlockPreCommitProbeFrameType
            or FileTransferProtocol.RuntimeUnlockPreCommitProbeAckFrameType
            or FileTransferProtocol.FallbackTailYieldFrameTypeV6
            or FileTransferProtocol.FrontierRequestFrameTypeV6
            or FileTransferProtocol.RepairProofFrameTypeV6;

        private static bool ShouldUseBulkLane(FileTransferDataFrame frame)
            => frame is FileTransferChunkBatchFrameV4
                or FileTransferTransportProbeFrameV6
                or FileTransferRuntimeUnlockPreCommitProbeFrame
                or FileTransferRuntimeUnlockPreCommitProbeAckFrame;

        private static bool IsRuntimeUnlockPreCommitProbeFrame(FileTransferDataFrame frame)
            => frame is FileTransferRuntimeUnlockPreCommitProbeFrameBase;

        private static bool ShouldForceRegularNknBulk(FileTransferDataFrame frame)
            => frame is FileTransferTransportProbeFrameV6 probe &&
               string.Equals(probe.TargetTransport, "regular_nkn", StringComparison.OrdinalIgnoreCase);

    private static bool ShouldRequireTunaBulk(FileTransferDataFrame frame)
        => frame is FileTransferRuntimeUnlockPreCommitProbeFrameBase probe &&
           string.Equals(probe.TargetTransport, "tuna", StringComparison.OrdinalIgnoreCase);

    private static bool ShouldSendV4ReceiverFeedbackWithBulkRedundancy(FileTransferDataFrame frame)
    {
        if (IsV4ReceiverFeedbackBulkRedundancyDisabled())
        {
            return false;
        }

        return frame is FileTransferStateFrameV4
            or FileTransferPauseControlFrameV4
            or FileTransferCompleteFrameV4
            or FileTransferCancelFrameV4
            or FileTransferErrorFrameV4
            or FileTransferTransportEpochFrameV6
            or FileTransferFrontierRequestFrameV6
            or FileTransferRepairProofFrameV6
            or FileTransferFallbackBootstrapFrameV6;
    }

    private static bool IsV4ReceiverFeedbackBulkRedundancyDisabled()
    {
        var value = ReleaseOverridePolicy.ReadUnsafeEnvironmentVariable("NLINK_FILETRANSFER_V4_FEEDBACK_BULK_REDUNDANCY", category: "filetransfer_tuning");
        return string.Equals(value, "0", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(value, "false", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(value, "off", StringComparison.OrdinalIgnoreCase);
    }

    private static int GetFrameRawPayloadBytes(FileTransferDataFrame frame)
        => frame switch
        {
            FileTransferChunkBatchFrameV4 batch => batch.DataSegments.Sum(static segment => segment?.Length ?? 0),
            _ => 0,
        };

    private static int GetFrameBatchChunkCount(FileTransferDataFrame frame)
        => frame switch
        {
            FileTransferChunkBatchFrameV4 batch => batch.DataSegments.Count,
            _ => 0,
        };

    private static string ResolveBatchProfileNameForDiagnostics(FileTransferChunkBatchFrameV4 batch)
        => string.IsNullOrWhiteSpace(batch.BatchProfile)
            ? "v4_default_21k"
            : batch.BatchProfile;

    private static string ResolvePayloadEfficiencyProfileNameForDiagnostics()
        => FileTransferPayloadEfficiencyProfile.ResolveRequestedFromEnvironment(out _).Name;

    private static void LogFileTransferPayloadBudget(
        string transferId,
        MsgType messageType,
        string? frameType,
        string lane,
        int serializedPayloadBytes,
        int securePayloadBytes,
        int bridgePayloadBytes,
        int bridgeCommandBytes,
        int rawPayloadBytes,
        int batchChunkCount,
        string? batchProfile,
        bool rejected)
    {
        if (messageType != MsgType.FileTransferDataFrame ||
            !string.Equals(frameType, FileTransferProtocol.ChunkBatchFrameTypeV6, StringComparison.Ordinal))
        {
            return;
        }

        var suffix = string.Empty;
        if (rawPayloadBytes > 0 || batchChunkCount > 0 || !string.IsNullOrWhiteSpace(batchProfile))
        {
            var rawToBridgePayloadRatio = bridgePayloadBytes > 0 && rawPayloadBytes > 0
                ? rawPayloadBytes / (double)bridgePayloadBytes
                : 0D;
            var bridgePayloadFillPercent = bridgePayloadBytes * 100D / FileTransferMaxBridgePayloadBytes;
            suffix = string.Format(
                CultureInfo.InvariantCulture,
                "; batch_profile={0}; batch_chunk_count={1}; raw_to_bridge_payload_ratio={2:F3}; bridge_payload_fill_percent={3:F2}",
                string.IsNullOrWhiteSpace(batchProfile) ? "(none)" : batchProfile,
                batchChunkCount,
                rawToBridgePayloadRatio,
                bridgePayloadFillPercent);
        }

        LocalOperationalLog.Info(
            "SessionSecurity",
            $"event={(rejected ? "filetransfer_transport_payload_rejected" : "filetransfer_transport_payload_budget")}; transport=nkn; transfer_id={transferId}; message_type={MapSecureFileTransferMessageType(messageType)}; frame_type={frameType}; lane={lane}; serialized_payload_bytes={serializedPayloadBytes}; secure_payload_bytes={securePayloadBytes}; bridge_payload_bytes={bridgePayloadBytes}; bridge_command_bytes={bridgeCommandBytes}; max_allowed_bytes={FileTransferMaxBridgePayloadBytes}{suffix}");
    }

    private readonly record struct FileTransferTransportBudgetMeasurement(
        int SerializedPayloadBytes,
        int SecurePayloadBytes,
        int BridgePayloadBytes,
        int BridgeCommandBytes,
        bool Fits);
}
