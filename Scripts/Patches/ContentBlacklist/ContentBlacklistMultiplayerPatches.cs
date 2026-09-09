using FBECore.Scripts.Multiplayer;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Game.PeerInput;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Runs;
using STS2RitsuLib.Patching.Models;

namespace FBECore.Scripts.Patches.ContentBlacklist;

/// <summary>
/// 在新开局前等待全部客户端确认房主权威黑名单快照。
/// </summary>
internal sealed class ContentBlacklistStartRunGatePatch : IPatchMethod
{
	public static string PatchId => "fbe_core_content_blacklist_start_run_gate";
	public static string Description => "Block new multiplayer runs until content-blacklist snapshots are acknowledged";
	public static bool IsCritical => false;

	public static ModPatchTarget[] GetTargets() =>
	[
		new(typeof(StartRunLobby), "BeginRunForAllPlayers", [typeof(string), typeof(List<ModifierModel>)]),
	];

	public static bool Prefix(StartRunLobby __instance)
	{
		// 正常新开局前清理上一个 run 残留的会话；快速 SL 不会重新走大厅，因此不会误清理。
		ContentBlacklistMultiplayerSync.EndSessionIfStale();

		if (ContentBlacklistMultiplayerSync.TryAllowRunStart(__instance.NetService))
			return true;
		ContentBlacklistMultiplayerSync.WaitForRunStart(() =>
		{
			// 重新走原版准备检查，玩家取消准备后不能强行开局。
			AccessTools.Method(typeof(StartRunLobby), "BeginRunForAllPlayersIfAllReady").Invoke(__instance, null);
		});
		return false;
	}
}

/// <summary>
/// 读取存档继续时也要求房主快照已获确认并被冻结。
/// </summary>
internal sealed class ContentBlacklistLoadRunGatePatch : IPatchMethod
{
	public static string PatchId => "fbe_core_content_blacklist_load_run_gate";

	public static string Description =>
		"Block multiplayer load-run continuation until content-blacklist snapshots are acknowledged";

	public static bool IsCritical => false;

	public static ModPatchTarget[] GetTargets() =>
	[
		new(typeof(LoadRunLobby), "TryBeginRunForAllPlayers"),
	];

	public static bool Prefix(LoadRunLobby __instance, ref Task __result)
	{
		// 正常读档前清理上一个 run 残留的会话；快速 SL 不会重新走大厅，因此不会误清理。
		ContentBlacklistMultiplayerSync.EndSessionIfStale();

		if (ContentBlacklistMultiplayerSync.TryAllowRunStart(__instance.NetService))
			return true;

		__result = Task.CompletedTask;
		ContentBlacklistMultiplayerSync.WaitForRunStart(() =>
		{
			AccessTools.Method(typeof(LoadRunLobby), "BeginRunForAllPlayersIfAllReady").Invoke(__instance, null);
		});
		return false;
	}
}

/// <summary>
/// 在客户端通过原版大厅加入校验后向其补发当前权威快照。
/// </summary>
internal sealed class ContentBlacklistStartLobbyJoinPatch : IPatchMethod
{
	public static string PatchId => "fbe_core_content_blacklist_start_lobby_join";
	public static string Description => "Send content-blacklist snapshot to a newly joined start-run lobby peer";
	public static bool IsCritical => false;

	public static ModPatchTarget[] GetTargets() =>
	[
		new(typeof(StartRunLobby), "HandleClientLobbyJoinRequestMessage",
			[typeof(ClientLobbyJoinRequestMessage), typeof(ulong)]),
	];

	public static void Postfix(StartRunLobby __instance, ulong senderId)
	{
		if (__instance.Players.Any(player => player.id == senderId))
			ContentBlacklistMultiplayerSync.OnClientJoined(__instance.NetService, senderId);
	}
}

/// <summary>
/// 在读取存档大厅中同样向新加入客户端发送房主权威快照。
/// </summary>
internal sealed class ContentBlacklistLoadLobbyJoinPatch : IPatchMethod
{
	public static string PatchId => "fbe_core_content_blacklist_load_lobby_join";
	public static string Description => "Send content-blacklist snapshot to a newly joined load-run lobby peer";
	public static bool IsCritical => false;

	public static ModPatchTarget[] GetTargets() =>
	[
		new(typeof(LoadRunLobby), "HandleClientLoadJoinRequestMessage",
			[typeof(ClientLoadJoinRequestMessage), typeof(ulong)]),
	];

	public static void Postfix(LoadRunLobby __instance, ulong senderId)
	{
		// 0.107 使用 ConnectedPlayerIds，较新版本则公开 PlayerIds。
		// SerializableRun.Players 是两者共有的成功加入记录，故以它判定。
		if (__instance.Run.Players.Any(player => player.NetId == senderId))
			ContentBlacklistMultiplayerSync.OnClientJoined(__instance.NetService, senderId);
	}
}

/// <summary>
/// 已运行房间的玩家重连时补发快照，避免其恢复本地配置。
/// </summary>
internal sealed class ContentBlacklistRunLobbyRejoinPatch : IPatchMethod
{
	public static string PatchId => "fbe_core_content_blacklist_run_lobby_rejoin";
	public static string Description => "Send content-blacklist snapshot to a rejoining run peer";
	public static bool IsCritical => false;

	public static ModPatchTarget[] GetTargets() =>
	[
		new(typeof(RunLobby), "HandleClientRejoinRequestMessage",
			[typeof(ClientRejoinRequestMessage), typeof(ulong)]),
	];

	public static void Postfix(RunLobby __instance, ulong senderId)
	{
		// 原版处理完成后才确认该玩家确实被允许重连，避免向无资格连接泄露会话配置。
		// 0.107 为 ConnectedPlayerIds，较新版本重命名为 PlayerIds。
#if STS2_Stable
		if (__instance.ConnectedPlayerIds.Contains(senderId))
#else
		if (__instance.PlayerIds.Contains(senderId))
#endif
			ContentBlacklistMultiplayerSync.SendCurrentSnapshotToRejoiningPeer(senderId);
	}
}

/// <summary>
/// 已断开的客户端不再阻塞房主开始新一局游戏。
/// </summary>
internal sealed class ContentBlacklistStartLobbyDisconnectPatch : IPatchMethod
{
	public static string PatchId => "fbe_core_content_blacklist_start_lobby_disconnect";
	public static string Description => "Remove disconnected peers from content-blacklist snapshot acknowledgements";
	public static bool IsCritical => false;

	public static ModPatchTarget[] GetTargets() =>
	[
		new(typeof(StartRunLobby), "OnDisconnectedFromClientAsHost", [typeof(ulong), typeof(NetErrorInfo)]),
	];

	public static void Prefix(ulong playerId)
	{
		ContentBlacklistMultiplayerSync.OnClientDisconnected(playerId);
	}
}

/// <summary>
/// 读档大厅的客户端若在确认前断开，也必须移除其待确认状态。
/// </summary>
internal sealed class ContentBlacklistLoadLobbyDisconnectPatch : IPatchMethod
{
	public static string PatchId => "fbe_core_content_blacklist_load_lobby_disconnect";
	public static string Description => "Remove disconnected peers from load-run content-blacklist acknowledgements";
	public static bool IsCritical => false;

	public static ModPatchTarget[] GetTargets() =>
	[
		new(typeof(LoadRunLobby), "OnDisconnectedFromClientAsHost", [typeof(ulong), typeof(NetErrorInfo)]),
	];

	public static void Prefix(ulong playerId)
	{
		ContentBlacklistMultiplayerSync.OnClientDisconnected(playerId);
	}
}

/// <summary>
/// 离开大厅时清理会话覆盖层，恢复各端持久化的本地配置。
/// </summary>
internal sealed class ContentBlacklistLobbyCleanupPatch : IPatchMethod
{
	public static string PatchId => "fbe_core_content_blacklist_lobby_cleanup";
	public static string Description => "Clear content-blacklist authoritative session when leaving a lobby";
	public static bool IsCritical => false;

	public static ModPatchTarget[] GetTargets() =>
	[
		new(typeof(StartRunLobby), "CleanUp", [typeof(bool), typeof(NetError)]),
		new(typeof(LoadRunLobby), "CleanUp", [typeof(bool), typeof(NetError)]),
	];

	public static void Postfix(bool disconnectSession)
	{
		ContentBlacklistMultiplayerSync.CancelPendingRunStart();
		if (disconnectSession)
			ContentBlacklistMultiplayerSync.EndSession();
	}
}

/// <summary>
/// 运行管理器被清理时暂停会话，保留数据以便快速 SL 后恢复。
/// </summary>
internal sealed class ContentBlacklistRunCleanupPatch : IPatchMethod
{
	public static string PatchId => "fbe_core_content_blacklist_run_cleanup";

	public static string Description =>
		"Pause content-blacklist session when a run is cleaned up, preserving data for quick SL recovery";

	public static bool IsCritical => false;

	public static ModPatchTarget[] GetTargets() =>
	[
		new(typeof(RunManager), "CleanUp"),
	];

	public static void Postfix()
	{
		ContentBlacklistMultiplayerSync.PauseSession();
	}
}

/// <summary>
/// RunManager 重新初始化且网络仍连接时，恢复之前暂停的内容黑名单会话。
/// 兼容所有“保存 → 清理 → 重新初始化 RunManager”的快速 SL 实现。
/// </summary>
internal sealed class ContentBlacklistRunInitializePatch : IPatchMethod
{
	public static string PatchId => "fbe_core_content_blacklist_run_initialize";

	public static string Description =>
		"Resume content-blacklist session after RunManager re-initializes while network stays connected";

	public static bool IsCritical => false;

	public static ModPatchTarget[] GetTargets() =>
	[
		new(typeof(RunManager), "InitializeShared",
		[
			typeof(INetGameService), typeof(PeerInputSynchronizer), typeof(bool),
			typeof(DateTimeOffset?), typeof(long), typeof(long), typeof(long), typeof(int)
		]),
	];

	public static void Postfix(RunManager __instance)
	{
		var netService = __instance.NetService;
		if (netService?.IsConnected != true)
			return;
		if (!netService.Type.IsMultiplayer())
			return;

		ContentBlacklistMultiplayerSync.TryResumeSession(netService);
	}
}