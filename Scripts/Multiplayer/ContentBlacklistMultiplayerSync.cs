using System.Text.Json;
using FBECore.Scripts.ContentBlacklist;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;
using STS2RitsuLib.Networking.Sidecar;

namespace FBECore.Scripts.Multiplayer;

/// <summary>
/// 为选择加入的内容黑名单目录提供房主权威同步、目录校验和客户端确认。
/// </summary>
internal static class ContentBlacklistMultiplayerSync
{
	private const int CurrentProtocolVersion = 1;
	private const int MaxTargets = 32;
	private const int MaxDisabledItemsPerTarget = 4096;
	private const int MaxIdLength = 256;
	private const int MaxAcknowledgementReasonLength = 256;
	private static readonly object Gate = new();
	private static readonly HashSet<ulong> PendingAcknowledgements = [];
	private static readonly Dictionary<ulong, string> RejectedAcknowledgements = [];

	private static INetGameService? _hostNetService;
	private static string? _hostSessionKey;
	private static string? _localSessionKey;
	private static ContentBlacklistSessionSnapshot? _currentSnapshot;
	private static bool _frozen;

	private static readonly RitsuLibSidecarSyncMessageDescriptor<SnapshotMessage> SnapshotDescriptor = new(
		ModuleId: Entry.ModId,
		MessageKey: "content_blacklist_snapshot_v1",
		Serialize: message => JsonSerializer.SerializeToUtf8Bytes(message),
		Deserialize: DeserializeSnapshot,
		Handle: HandleSnapshot,
		LocationTargeted: false,
		ShouldBuffer: true,
		FailurePolicy: RitsuLibSidecarSyncFailurePolicy.Required,
		BroadcastScope: RitsuLibSidecarSyncBroadcastScope.AllConnectedPeers,
		DispatchLocalOnBroadcast: false,
		ShouldBroadcast: false);

	private static readonly RitsuLibSidecarSyncMessageDescriptor<AcknowledgementMessage> AcknowledgementDescriptor = new(
		ModuleId: Entry.ModId,
		MessageKey: "content_blacklist_ack_v1",
		Serialize: message => JsonSerializer.SerializeToUtf8Bytes(message),
		Deserialize: DeserializeAcknowledgement,
		Handle: HandleAcknowledgement,
		LocationTargeted: false,
		ShouldBuffer: true,
		FailurePolicy: RitsuLibSidecarSyncFailurePolicy.Required,
		BroadcastScope: RitsuLibSidecarSyncBroadcastScope.AllConnectedPeers,
		DispatchLocalOnBroadcast: false,
		ShouldBroadcast: false);

	internal static void Register()
	{
		RitsuLibSidecarSyncMessages.Register(SnapshotDescriptor);
		RitsuLibSidecarSyncMessages.Register(AcknowledgementDescriptor);
		ContentBlacklistRegistry.LocalPolicyChanged += NotifyLocalPolicyChanged;
	}

	internal static void OnClientJoined(INetGameService netService, ulong peerNetId)
	{
		if (!ContentBlacklistRegistry.HasHostSynchronizedTargets || netService is not NetHostGameService)
			return;

		ObserveHost(netService);
		SnapshotMessage message;
		lock (Gate)
		{
			message = EnsureCurrentSnapshotUnsafe();
			PendingAcknowledgements.Add(peerNetId);
			RejectedAcknowledgements.Remove(peerNetId);
		}

		if (!RitsuLibSidecarSyncMessages.SendToPeer(netService, peerNetId, SnapshotDescriptor, message))
		{
			ContentBlacklistDiagnostics.WarnThrottled(
				$"sync-send-peer:{peerNetId}",
				$"Could not send content-blacklist snapshot to peer {peerNetId}; run start remains blocked.");
		}
	}

	internal static void OnClientDisconnected(ulong peerNetId)
	{
		lock (Gate)
		{
			PendingAcknowledgements.Remove(peerNetId);
			RejectedAcknowledgements.Remove(peerNetId);
		}
	}

	internal static void SendCurrentSnapshotToRejoiningPeer(ulong peerNetId)
	{
		var netService = RunManager.Instance?.NetService;
		if (netService is not NetHostGameService)
			return;

		OnClientJoined(netService, peerNetId);
	}

	internal static bool TryAllowRunStart(INetGameService netService)
	{
		if (!ContentBlacklistRegistry.HasHostSynchronizedTargets || netService is not NetHostGameService host)
			return true;

		ObserveHost(netService);
		SnapshotMessage? messageToBroadcast = null;
		lock (Gate)
		{
			if (_frozen)
				return true;

			if (_currentSnapshot is null)
				messageToBroadcast = CreateNextSnapshotUnsafe(host);
			else if (PendingAcknowledgements.Count > 0)
			messageToBroadcast = new SnapshotMessage(CurrentProtocolVersion, _hostSessionKey!, _currentSnapshot);
		}

		if (messageToBroadcast is not null &&
		    !RitsuLibSidecarSyncMessages.Broadcast(netService, SnapshotDescriptor, messageToBroadcast))
		{
			ContentBlacklistDiagnostics.WarnThrottled(
				"sync-broadcast-before-start",
				"Could not broadcast the content-blacklist snapshot before run start; run start remains blocked.");
			return false;
		}

		ContentBlacklistSessionSnapshot snapshot;
		string sessionKey;
		string? rejection;
		var pendingCount = 0;
		lock (Gate)
		{
			snapshot = _currentSnapshot!;
			sessionKey = _hostSessionKey!;
			rejection = RejectedAcknowledgements.Count == 0
				? null
				: string.Join(", ", RejectedAcknowledgements.Select(pair => $"{pair.Key}:{pair.Value}"));
			pendingCount = PendingAcknowledgements.Count;
		}

		if (rejection is not null)
		{
			ContentBlacklistDiagnostics.WarnThrottled(
				$"sync-rejected:{snapshot.Revision}",
				$"Content-blacklist snapshot revision {snapshot.Revision} was rejected by {rejection}; run start remains blocked.");
			return false;
		}

		if (pendingCount > 0)
		{
			ContentBlacklistDiagnostics.WarnThrottled(
				$"sync-pending:{snapshot.Revision}",
				$"Waiting for {pendingCount} peer(s) to confirm content-blacklist snapshot revision {snapshot.Revision}; run start remains blocked.");
			return false;
		}

		if (!ContentBlacklistRegistry.TryApplyHostAuthoritativeSnapshot(sessionKey, snapshot, out var error))
		{
			ContentBlacklistDiagnostics.WarnThrottled(
				$"sync-host-freeze:{snapshot.Revision}",
				$"Host could not freeze content-blacklist snapshot revision {snapshot.Revision}: {error}. Run start remains blocked.");
			return false;
		}

		lock (Gate)
			_frozen = true;
		ContentBlacklistDiagnostics.Info(
			$"Frozen host-authoritative content-blacklist snapshot revision {snapshot.Revision} for the running session.");
		return true;
	}

	internal static void EndSession()
	{
		string? sessionKey;
		lock (Gate)
		{
			sessionKey = _hostSessionKey ?? _localSessionKey;
			_hostNetService = null;
			_hostSessionKey = null;
			_localSessionKey = null;
			_currentSnapshot = null;
			_frozen = false;
			PendingAcknowledgements.Clear();
			RejectedAcknowledgements.Clear();
		}

		if (!string.IsNullOrWhiteSpace(sessionKey))
			ContentBlacklistRegistry.ClearAuthoritativeSessionSnapshot(sessionKey);
	}

	private static void NotifyLocalPolicyChanged()
	{
		if (!ContentBlacklistRegistry.HasHostSynchronizedTargets)
			return;

		INetGameService? netService;
		lock (Gate)
		{
			if (_frozen)
			{
				ContentBlacklistDiagnostics.WarnThrottled(
					"sync-change-after-freeze",
					"Content-blacklist settings changed during an active run. The change is deferred until the session ends.");
				return;
			}

			netService = _hostNetService;
		}

		if (netService is NetHostGameService)
			PublishNextSnapshot(netService, "local_policy_changed");
	}

	private static void ObserveHost(INetGameService netService)
	{
		if (netService is not NetHostGameService)
			return;

		lock (Gate)
			_hostNetService = netService;
	}

	private static void PublishNextSnapshot(INetGameService netService, string reason)
	{
		SnapshotMessage message;
		lock (Gate)
		{
			if (_frozen)
				return;
			message = CreateNextSnapshotUnsafe((NetHostGameService)netService);
		}

		if (!RitsuLibSidecarSyncMessages.Broadcast(netService, SnapshotDescriptor, message))
		{
			ContentBlacklistDiagnostics.WarnThrottled(
				$"sync-broadcast:{reason}:{message.Snapshot.Revision}",
				$"Could not broadcast content-blacklist snapshot revision {message.Snapshot.Revision} ({reason}).");
		}
	}

	private static SnapshotMessage EnsureCurrentSnapshotUnsafe()
	{
		if (_currentSnapshot is null)
			return CreateNextSnapshotUnsafe((NetHostGameService)_hostNetService!);

		return new SnapshotMessage(CurrentProtocolVersion, _hostSessionKey!, _currentSnapshot);
	}

	private static SnapshotMessage CreateNextSnapshotUnsafe(NetHostGameService host)
	{
		_hostSessionKey ??= Guid.NewGuid().ToString("N");
		var nextRevision = (_currentSnapshot?.Revision ?? 0) + 1;
		_currentSnapshot = ContentBlacklistRegistry.CaptureHostAuthoritativeSnapshot(nextRevision);
		PendingAcknowledgements.Clear();
		RejectedAcknowledgements.Clear();
		foreach (var peer in host.ConnectedPeers)
			PendingAcknowledgements.Add(peer.peerId);

		return new SnapshotMessage(CurrentProtocolVersion, _hostSessionKey, _currentSnapshot);
	}

	private static Task HandleSnapshot(RitsuLibSidecarSyncMessageContext<SnapshotMessage> context)
	{
		var message = context.Message;
		if (context.NetService is not NetClientGameService client || context.SenderNetId != client.HostNetId)
		{
			ContentBlacklistDiagnostics.WarnThrottled(
				$"sync-untrusted-snapshot:{context.SenderNetId}",
				$"Rejected content-blacklist snapshot from non-host peer {context.SenderNetId}.");
			return Task.CompletedTask;
		}

		var accepted = false;
		var reason = "invalid_snapshot";
		try
		{
			ValidateSnapshotMessage(message);
			accepted = ContentBlacklistRegistry.TryApplyHostAuthoritativeSnapshot(
				message.SessionKey,
				message.Snapshot,
				out reason);
			if (!accepted && reason == "stale_revision")
				accepted = true;
			if (accepted)
			{
				lock (Gate)
					_localSessionKey = message.SessionKey;
			}
		}
		catch (Exception exception)
		{
			reason = $"exception:{exception.GetType().Name}";
			ContentBlacklistDiagnostics.Error("Failed to apply host content-blacklist snapshot.", exception);
		}

		var acknowledgement = new AcknowledgementMessage(
			CurrentProtocolVersion,
			message.SessionKey,
			message.Snapshot.Revision,
			accepted,
			reason);
		if (!RitsuLibSidecarSyncMessages.SendToHost(context.NetService, AcknowledgementDescriptor, acknowledgement))
		{
			ContentBlacklistDiagnostics.WarnThrottled(
				$"sync-ack-send:{message.Snapshot.Revision}",
				$"Could not acknowledge content-blacklist snapshot revision {message.Snapshot.Revision} to the host.");
		}

		return Task.CompletedTask;
	}

	private static Task HandleAcknowledgement(RitsuLibSidecarSyncMessageContext<AcknowledgementMessage> context)
	{
		if (context.NetService is not NetHostGameService host || context.SenderNetId == host.NetId)
			return Task.CompletedTask;

		var message = context.Message;
		if (!IsValidAcknowledgement(message))
		{
			ContentBlacklistDiagnostics.WarnThrottled(
				$"sync-invalid-ack:{context.SenderNetId}",
				$"Rejected malformed content-blacklist acknowledgement from peer {context.SenderNetId}.");
			return Task.CompletedTask;
		}

		lock (Gate)
		{
			if (_hostSessionKey != message.SessionKey || _currentSnapshot?.Revision != message.Revision)
				return Task.CompletedTask;

			if (!PendingAcknowledgements.Contains(context.SenderNetId))
				return Task.CompletedTask;

			if (message.ProtocolVersion != CurrentProtocolVersion)
			{
				RejectedAcknowledgements[context.SenderNetId] = "protocol_mismatch";
				return Task.CompletedTask;
			}

			if (message.Accepted)
			{
				PendingAcknowledgements.Remove(context.SenderNetId);
				RejectedAcknowledgements.Remove(context.SenderNetId);
			}
			else
			{
				RejectedAcknowledgements[context.SenderNetId] = string.IsNullOrWhiteSpace(message.Reason)
					? "rejected"
					: message.Reason;
			}
		}

		return Task.CompletedTask;
	}

	private static SnapshotMessage DeserializeSnapshot(ReadOnlySpan<byte> bytes)
	{
		return JsonSerializer.Deserialize<SnapshotMessage>(bytes)
			?? throw new InvalidOperationException("Content-blacklist snapshot payload was empty.");
	}

	private static AcknowledgementMessage DeserializeAcknowledgement(ReadOnlySpan<byte> bytes)
	{
		return JsonSerializer.Deserialize<AcknowledgementMessage>(bytes)
			?? throw new InvalidOperationException("Content-blacklist acknowledgement payload was empty.");
	}

	private static void ValidateSnapshotMessage(SnapshotMessage message)
	{
		if (message.ProtocolVersion != CurrentProtocolVersion)
			throw new InvalidOperationException($"Unsupported content-blacklist protocol {message.ProtocolVersion}.");
		if (string.IsNullOrWhiteSpace(message.SessionKey) || message.SessionKey.Length > MaxIdLength)
			throw new InvalidOperationException("Invalid content-blacklist session key.");
		if (message.Snapshot is null || message.Snapshot.Targets is null ||
		    message.Snapshot.Targets.Count > MaxTargets)
			throw new InvalidOperationException("Invalid content-blacklist target count.");

		foreach (var target in message.Snapshot.Targets)
		{
			if (target is null || string.IsNullOrWhiteSpace(target.TargetModId) ||
			    target.TargetModId.Length > MaxIdLength ||
			    string.IsNullOrWhiteSpace(target.CatalogFingerprint) ||
			    target.CatalogFingerprint.Length > MaxIdLength ||
			    target.DisabledContent is null || target.DisabledContent.Count > MaxDisabledItemsPerTarget)
			{
				throw new InvalidOperationException("Invalid content-blacklist target snapshot.");
			}

			if (target.DisabledContent.Any(content =>
				string.IsNullOrWhiteSpace(content.ContentId) || content.ContentId.Length > MaxIdLength))
			{
				throw new InvalidOperationException("Invalid content-blacklist content ID.");
			}
		}
	}

	private static bool IsValidAcknowledgement(AcknowledgementMessage message)
	{
		return message.ProtocolVersion == CurrentProtocolVersion &&
		       !string.IsNullOrWhiteSpace(message.SessionKey) &&
		       message.SessionKey.Length <= MaxIdLength &&
		       message.Revision >= 0 &&
		       message.Reason is { Length: <= MaxAcknowledgementReasonLength };
	}

	private sealed record SnapshotMessage(
		int ProtocolVersion,
		string SessionKey,
		ContentBlacklistSessionSnapshot Snapshot);

	private sealed record AcknowledgementMessage(
		int ProtocolVersion,
		string SessionKey,
		long Revision,
		bool Accepted,
		string Reason);
}
