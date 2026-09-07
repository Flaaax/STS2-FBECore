using System.Text.Json;
using Godot;
using FBECore.Scripts.ContentBlacklist;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Localization;
using STS2RitsuLib.Networking.Sidecar;
using STS2RitsuLib.Ui.Toast;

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
	private static INetGameService? _sessionNetService;
	private static Action? _resumeRunStart;
	private static bool _waitingForConfirmation;
	private static string? _hostSessionKey;
	private static string? _localSessionKey;
	private static ContentBlacklistSessionSnapshot? _currentSnapshot;
	private static bool _frozen;
	private static bool _fallback;
	private static long _waitStartedAt;
	private static int _sessionGeneration;
	private static bool _retryTimerActive;
	private static AcknowledgementMessage? _pendingAcknowledgement;
	private const long ConfirmationTimeoutMs = 5000;

	private static readonly RitsuLibSidecarSyncMessageDescriptor<SnapshotMessage> SnapshotDescriptor = new(
		ModuleId: Entry.ModId,
		MessageKey: "content_blacklist_snapshot_v1",
		Serialize: message => JsonSerializer.SerializeToUtf8Bytes(message),
		Deserialize: DeserializeSnapshot,
		Handle: HandleSnapshot,
		LocationTargeted: false,
		// 黑名单属于大厅控制面；开局后的消息缓冲不能延迟其确认。
		ShouldBuffer: false,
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
		// ACK 必须立即返回房主，不能等待局内消息缓冲区释放。
		ShouldBuffer: false,
		FailurePolicy: RitsuLibSidecarSyncFailurePolicy.Required,
		BroadcastScope: RitsuLibSidecarSyncBroadcastScope.AllConnectedPeers,
		DispatchLocalOnBroadcast: false,
		ShouldBroadcast: false);

	internal static void Register()
	{
		RitsuLibSidecarSyncMessages.Register(SnapshotDescriptor);
		RitsuLibSidecarSyncMessages.Register(AcknowledgementDescriptor);
		ContentBlacklistRegistry.LocalPolicyChanged += NotifyLocalPolicyChanged;
		// Sidecar 的消息上下文从 RunManager 取连接，大厅阶段可能为空。
		// 会话绑定事件直接提供大厅使用的真实连接，收包校验与回复都使用它。
		RitsuLibSidecarSessionManager.SessionBound += session =>
		{
			// 读档流程会为同一次逻辑联机先后构造多个网络服务对象。
			// 这里仅更新收发通道；清理权威快照只能由真实离开会话的路径完成。
			ObserveSessionTransport(session.NetService);
		};
		RitsuLibSidecarSessionManager.SessionUnbound += _ => EndSession();
	}

	internal static void WaitForRunStart(Action resume)
	{
		lock (Gate)
		{
			if (!_waitingForConfirmation)
				return;
			_resumeRunStart = resume;
		}
		// 新开局和多人读档共用此入口。读档大厅可能在门禁前后更换网络服务对象，
		// 因此此处重新确保重试计时器已运行，避免确认包永久缺失时把大厅卡住。
		StartRetryTimer();
		ScheduleRunStartIfConfirmed();
	}

	internal static void CancelPendingRunStart()
	{
		lock (Gate)
			_resumeRunStart = null;
	}

	private static void ScheduleRunStartIfConfirmed()
	{
		Action? resume;
		INetGameService? service;
		lock (Gate)
		{
			if (_resumeRunStart is null || (!_fallback && _currentSnapshot is null) ||
			    PendingAcknowledgements.Count != 0 || RejectedAcknowledgements.Count != 0)
				return;
			resume = _resumeRunStart;
			service = _sessionNetService;
		}
		// 收包回调不直接操作大厅；回到主线程后重新检查连接和玩家准备状态。
		Callable.From(() =>
		{
			lock (Gate)
			{
				if (_resumeRunStart != resume || service?.IsConnected != true ||
				    PendingAcknowledgements.Count != 0 ||
				    RejectedAcknowledgements.Count != 0)
					return;
				_resumeRunStart = null;
			}
			try { resume(); }
			catch (Exception exception)
			{
				ContentBlacklistDiagnostics.Error("Failed to resume lobby after blacklist confirmation.", exception);
			}
		}).CallDeferred();
	}

	private static INetGameService? ResolveSessionService(INetGameService? contextService)
	{
		lock (Gate)
			return _sessionNetService ?? contextService;
	}

	internal static void OnClientJoined(INetGameService netService, ulong peerNetId)
	{
		if (!ContentBlacklistRegistry.HasHostSynchronizedTargets || netService is not NetHostGameService)
			return;

		ObserveHost(netService);
		SnapshotMessage message;
		var requiresConfirmation = false;
		lock (Gate)
		{
			message = EnsureCurrentSnapshotUnsafe();
			// 已经进入运行中的玩家只需补发快照，不能重新加入开局门禁。
			requiresConfirmation = !_frozen;
			if (requiresConfirmation)
				PendingAcknowledgements.Add(peerNetId);
			RejectedAcknowledgements.Remove(peerNetId);
		}

		if (!TrySendSnapshot(netService, peerNetId, message))
		{
			ContentBlacklistDiagnostics.WarnThrottled(
				$"sync-send-peer:{peerNetId}",
				$"Could not send content-blacklist snapshot to peer {peerNetId}; retrying while in the lobby.");
		}
	}

	internal static void OnClientDisconnected(ulong peerNetId)
	{
		lock (Gate)
		{
			PendingAcknowledgements.Remove(peerNetId);
			RejectedAcknowledgements.Remove(peerNetId);
		}
		ScheduleRunStartIfConfirmed();
	}

	internal static void SendCurrentSnapshotToRejoiningPeer(ulong peerNetId)
	{
		var netService = RunManager.Instance?.NetService;
		if (netService is not NetHostGameService)
			return;

		SnapshotMessage? message;
		lock (Gate)
		{
			message = _currentSnapshot is null || string.IsNullOrWhiteSpace(_hostSessionKey)
				? null
				: new SnapshotMessage(CurrentProtocolVersion, _hostSessionKey, _currentSnapshot);
		}

		if (message is null)
		{
			ContentBlacklistDiagnostics.WarnThrottled(
				$"sync-rejoin-without-snapshot:{peerNetId}",
				$"Could not send a content-blacklist snapshot to rejoining peer {peerNetId}: no running-session snapshot exists.");
			return;
		}

		if (!RitsuLibSidecarSyncMessages.SendToPeer(netService, peerNetId, SnapshotDescriptor, message))
			ContentBlacklistDiagnostics.WarnThrottled(
				$"sync-rejoin-send:{peerNetId}",
				$"Could not send the running-session content-blacklist snapshot to rejoining peer {peerNetId}.");
	}

	internal static bool TryAllowRunStart(INetGameService netService)
	{
		if (!ContentBlacklistRegistry.HasHostSynchronizedTargets || netService is not NetHostGameService)
			return true;

		ObserveHost(netService);
		lock (Gate)
		{
			_waitingForConfirmation = false;
			if (_frozen)
				return true;
		}

		// 快照必须在玩家加入大厅时完成分发；此处只校验既有确认，不能把最终开局调用变成首次同步入口。
		ContentBlacklistSessionSnapshot? snapshot;
		lock (Gate)
			snapshot = _currentSnapshot;
		if (snapshot is null)
		{
			EnableFallback("missing_snapshot");
			return true;
		}

		string sessionKey;
		string? rejection;
		var pendingCount = 0;
		lock (Gate)
		{
			sessionKey = _hostSessionKey!;
			rejection = RejectedAcknowledgements.Count == 0
				? null
				: string.Join(", ", RejectedAcknowledgements.Select(pair => $"{pair.Key}:{pair.Value}"));
			pendingCount = PendingAcknowledgements.Count;
		}

		if (rejection is not null)
		{
			EnableFallback($"snapshot_rejected:{rejection}");
			return true;
		}

		if (pendingCount > 0)
		{
			lock (Gate)
			{
				_waitingForConfirmation = true;
				if (_waitStartedAt == 0)
					_waitStartedAt = System.Environment.TickCount64;
			}
			ContentBlacklistDiagnostics.WarnThrottled(
				$"sync-pending:{snapshot.Revision}",
				$"Waiting for {pendingCount} peer(s) to confirm content-blacklist snapshot revision {snapshot.Revision}; run start remains blocked.");
			return false;
		}

		if (!ContentBlacklistRegistry.TryApplyHostAuthoritativeSnapshot(sessionKey, snapshot, out var error))
		{
			EnableFallback($"host_snapshot_invalid:{error}");
			return true;
		}

		lock (Gate)
			_frozen = true;
		ContentBlacklistDiagnostics.Info(
			$"Frozen host-authoritative content-blacklist snapshot revision {snapshot.Revision} for the running session. " +
			$"Effective blacklist hash: {ContentBlacklistRegistry.ComputeEffectiveBlacklistHash()}.");
		return true;
	}

	internal static void EndSession()
	{
		string? sessionKey;
		lock (Gate)
		{
			sessionKey = _hostSessionKey ?? _localSessionKey;
			_hostNetService = null;
			_sessionNetService = null;
			_resumeRunStart = null;
			_waitingForConfirmation = false;
			_hostSessionKey = null;
			_localSessionKey = null;
			_currentSnapshot = null;
			_frozen = false;
			_fallback = false;
			_waitStartedAt = 0;
			_pendingAcknowledgement = null;
			_sessionGeneration++;
			_retryTimerActive = false;
			PendingAcknowledgements.Clear();
			RejectedAcknowledgements.Clear();
		}

		if (!string.IsNullOrWhiteSpace(sessionKey))
			ContentBlacklistRegistry.ClearAuthoritativeSessionSnapshot(sessionKey);
		ContentBlacklistRegistry.SetMultiplayerBypass(false);
	}

	/// <summary>
	/// 运行管理器被清理时暂停会话，但保留会话数据，以便在快速 SL 等场景下恢复。
	/// </summary>
	internal static void PauseSession()
	{
		lock (Gate)
		{
			_hostNetService = null;
			_sessionNetService = null;
			_resumeRunStart = null;
			_waitingForConfirmation = false;
			_retryTimerActive = false;
			// 保留 _hostSessionKey / _localSessionKey / _currentSnapshot / _frozen
			// 以便 RunManager 重新初始化时恢复。
		}
	}

	/// <summary>
	/// 在新开局/读档入口调用。如果上一个 run 已经结束且网络断开，就彻底清理残留会话。
	/// </summary>
	internal static void EndSessionIfStale()
	{
		lock (Gate)
		{
			if (_hostSessionKey is null && _localSessionKey is null)
				return;

			// 如果还有活跃网络连接，说明可能是快速 SL 中，不要清理。
			if (_sessionNetService?.IsConnected == true)
				return;
		}

		EndSession();
	}

	/// <summary>
	/// RunManager 重新初始化且网络仍连接时，尝试恢复之前暂停的会话。
	/// </summary>
	internal static void TryResumeSession(INetGameService netService)
	{
		string? sessionKey;
		ContentBlacklistSessionSnapshot? snapshot;
		lock (Gate)
		{
			sessionKey = _hostSessionKey ?? _localSessionKey;
			snapshot = _currentSnapshot;
			if (sessionKey is null || snapshot is null)
				return;

			// 已经恢复过了。
			if (_sessionNetService?.IsConnected == true && _frozen)
				return;
		}

		ObserveSessionTransport(netService);

		if (!ContentBlacklistRegistry.TryApplyHostAuthoritativeSnapshot(sessionKey, snapshot, out var error) &&
		    error != "stale_revision")
		{
			ContentBlacklistDiagnostics.WarnThrottled(
				$"sync-resume-failed:{sessionKey}",
				$"Could not resume content-blacklist session '{sessionKey}': {error}. Falling back to local policy.");
			EnableFallback($"resume_failed:{error}");
			return;
		}

		lock (Gate)
		{
			_frozen = true;
			_waitingForConfirmation = false;
			PendingAcknowledgements.Clear();
			RejectedAcknowledgements.Clear();
		}

		ContentBlacklistDiagnostics.Info(
			$"Resumed content-blacklist session '{sessionKey}' revision {snapshot.Revision} after run reload.");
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

		ObserveSessionTransport(netService);
	}

	/// <summary>
	/// 更新当前用于 Sidecar 收发的服务，不改变逻辑联机会话和已应用的权威快照。
	/// </summary>
	private static void ObserveSessionTransport(INetGameService netService)
	{
		lock (Gate)
		{
			_sessionNetService = netService;
			_hostNetService = netService is NetHostGameService ? netService : null;
		}
		StartRetryTimer();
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

		foreach (var peer in PendingAcknowledgements.ToArray())
			TrySendSnapshot(netService, peer, message);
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
		var netService = ResolveSessionService(context.NetService);
		lock (Gate)
			if (_frozen)
				return Task.CompletedTask;
		// 既核对接收方向，也核对真实连接上的房主 ID，不能仅凭消息自报身份。
		if (context.IsHostIngest || netService is not NetClientGameService client ||
		    !client.IsConnected || context.SenderNetId != client.HostNetId)
		{
			ContentBlacklistDiagnostics.WarnThrottled(
				$"sync-untrusted-snapshot:{context.SenderNetId}",
				$"Rejected content-blacklist snapshot from peer {context.SenderNetId} " +
				$"(hostIngest={context.IsHostIngest}, contextType={context.NetService?.Type.ToString() ?? "null"}, " +
				$"sessionType={netService?.Type.ToString() ?? "null"}).");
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
				ContentBlacklistDiagnostics.Info(
					$"Accepted host content-blacklist snapshot revision {message.Snapshot.Revision}; sending acknowledgement. " +
					$"Effective blacklist hash: {ContentBlacklistRegistry.ComputeEffectiveBlacklistHash()}.");
			}
			else
			{
				ContentBlacklistDiagnostics.WarnThrottled(
					$"sync-snapshot-rejected:{message.Snapshot.Revision}:{reason}",
					$"Rejected host content-blacklist snapshot revision {message.Snapshot.Revision}: {reason}.");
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
			message.Snapshot?.Revision ?? -1,
			accepted,
			reason);
		if (!accepted)
		{
			EnableFallback($"snapshot_rejected:{reason}");
			TrySendAcknowledgement(acknowledgement);
			return Task.CompletedTask;
		}

		lock (Gate)
		{
			_pendingAcknowledgement = acknowledgement;
			_waitStartedAt = System.Environment.TickCount64;
		}
		if (!TrySendAcknowledgement(acknowledgement))
			StartRetryTimer();

		return Task.CompletedTask;
	}

	private static Task HandleAcknowledgement(RitsuLibSidecarSyncMessageContext<AcknowledgementMessage> context)
	{
		// PendingAcknowledgements 只会在原版大厅已接受该玩家后写入。
		// 读档大厅会在确认包往返期间替换网络服务对象，因此不能再用易变的
		// ConnectedPeers/服务实例作为第二套身份依据，否则会静默丢弃合法确认。
		if (!context.IsHostIngest)
		{
			LogIgnoredAcknowledgement(context, "received_on_non_host");
			return Task.CompletedTask;
		}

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
			if (_hostSessionKey != message.SessionKey)
			{
				LogIgnoredAcknowledgement(context, "session_key_mismatch");
				return Task.CompletedTask;
			}

			if (_currentSnapshot?.Revision != message.Revision)
			{
				LogIgnoredAcknowledgement(context, "revision_mismatch");
				return Task.CompletedTask;
			}

			if (!PendingAcknowledgements.Contains(context.SenderNetId))
			{
				LogIgnoredAcknowledgement(context, "sender_not_pending");
				return Task.CompletedTask;
			}

			if (message.ProtocolVersion != CurrentProtocolVersion)
			{
				RejectedAcknowledgements[context.SenderNetId] = "protocol_mismatch";
				return Task.CompletedTask;
			}

			if (message.Accepted)
			{
				PendingAcknowledgements.Remove(context.SenderNetId);
				RejectedAcknowledgements.Remove(context.SenderNetId);
				ContentBlacklistDiagnostics.Info(
					$"Peer {context.SenderNetId} acknowledged content-blacklist snapshot revision {message.Revision}.");
			}
			else
			{
				RejectedAcknowledgements[context.SenderNetId] = string.IsNullOrWhiteSpace(message.Reason)
					? "rejected"
					: message.Reason;
				ContentBlacklistDiagnostics.WarnThrottled(
					$"sync-peer-rejected:{context.SenderNetId}:{message.Revision}",
					$"Peer {context.SenderNetId} rejected content-blacklist snapshot revision {message.Revision}: " +
					$"{RejectedAcknowledgements[context.SenderNetId]}.");
			}
		}

		ScheduleRunStartIfConfirmed();
		return Task.CompletedTask;
	}

	// 重试在 Godot 主线程运行；代次校验防止旧大厅的定时回调污染新会话。
	private static void StartRetryTimer()
	{
		if (_retryTimerActive || _frozen || _sessionNetService is not (NetHostGameService or NetClientGameService))
			return;
		var tree = NGame.Instance?.GetTree();
		if (tree is null)
			return;
		_retryTimerActive = true;
		var generation = _sessionGeneration;
		tree.CreateTimer(0.5).Timeout += () =>
		{
			if (generation != _sessionGeneration)
				return;
			_retryTimerActive = false;
			try { RetryPendingSync(); }
			catch (Exception exception)
			{
				ContentBlacklistDiagnostics.Error("Blacklist retry failed.", exception);
				if (_waitingForConfirmation && _sessionNetService is NetHostGameService)
					EnableFallback("retry_exception");
			}
			finally { StartRetryTimer(); }
		};
	}

	private static void RetryPendingSync()
	{
		if (_frozen || _sessionNetService?.IsConnected != true)
			return;
		if (_sessionNetService is NetClientGameService)
		{
			AcknowledgementMessage? acknowledgement;
			lock (Gate)
				acknowledgement = _pendingAcknowledgement;
			if (acknowledgement is null)
				return;
			if (TrySendAcknowledgement(acknowledgement))
				return;
			if (System.Environment.TickCount64 - _waitStartedAt >= ConfirmationTimeoutMs)
				EnableFallback("acknowledgement_send_timed_out");
			return;
		}
		if (_waitingForConfirmation &&
		    (RejectedAcknowledgements.Count > 0 || (PendingAcknowledgements.Count > 0 &&
		     System.Environment.TickCount64 - _waitStartedAt >= ConfirmationTimeoutMs)))
		{
			EnableFallback("confirmation_failed_or_timed_out");
			return;
		}
		if (_currentSnapshot is null)
			return;
		var message = new SnapshotMessage(CurrentProtocolVersion, _hostSessionKey!, _currentSnapshot);
		foreach (var peer in PendingAcknowledgements.ToArray())
			TrySendSnapshot(_sessionNetService, peer, message);
		ScheduleRunStartIfConfirmed();
	}

	private static bool TrySendSnapshot(INetGameService service, ulong peer, SnapshotMessage message)
	{
		try { return RitsuLibSidecarSyncMessages.SendToPeer(service, peer, SnapshotDescriptor, message); }
		catch (Exception exception)
		{
			ContentBlacklistDiagnostics.Error("Failed to send blacklist snapshot; retaining it for retry.", exception);
			return false;
		}
	}

	private static bool TrySendAcknowledgement(AcknowledgementMessage acknowledgement)
	{
		var service = _sessionNetService;
		if (service is not NetClientGameService || !service.IsConnected)
			return false;
		try
		{
			if (!RitsuLibSidecarSyncMessages.SendToHost(service, AcknowledgementDescriptor, acknowledgement))
				return false;
			lock (Gate)
			{
				if (_pendingAcknowledgement == acknowledgement)
					_pendingAcknowledgement = null;
			}
			ContentBlacklistDiagnostics.Info($"Sent content-blacklist acknowledgement for snapshot revision {acknowledgement.Revision}.");
			return true;
		}
		catch (Exception exception)
		{
			ContentBlacklistDiagnostics.Error("Failed to send blacklist acknowledgement.", exception);
			return false;
		}
	}

	private static void EnableFallback(string reason)
	{
		if (_fallback)
			return;
		_fallback = true;
		_frozen = true;
		_pendingAcknowledgement = null;
		PendingAcknowledgements.Clear();
		RejectedAcknowledgements.Clear();
		ContentBlacklistRegistry.SetMultiplayerBypass(true);
		ContentBlacklistDiagnostics.WarnThrottled("sync-fallback", $"All blacklists bypassed for this multiplayer session: {reason}.");
		// 通知异常不能中断恢复开局；UI 操作延迟到主线程。
		var generation = _sessionGeneration;
		Callable.From(() =>
		{
			if (generation != _sessionGeneration || !_fallback)
				return;
			try
			{
				RitsuToastService.ShowWarning(
					new LocString("gameplay_ui", "FBE_CORE.BLACKLIST_SYNC_FALLBACK.body").GetFormattedText(),
					new LocString("gameplay_ui", "FBE_CORE.BLACKLIST_SYNC_FALLBACK.title").GetFormattedText());
			}
			catch (Exception exception) { ContentBlacklistDiagnostics.Error("Could not show blacklist fallback toast.", exception); }
		}).CallDeferred();
		ScheduleRunStartIfConfirmed();
	}

	private static void LogIgnoredAcknowledgement(
		RitsuLibSidecarSyncMessageContext<AcknowledgementMessage> context,
		string reason)
	{
		ContentBlacklistDiagnostics.WarnThrottled(
			$"sync-ignored-ack:{context.SenderNetId}:{reason}",
			$"Ignored content-blacklist acknowledgement from peer {context.SenderNetId}: {reason}.");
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
