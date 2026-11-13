using System.Runtime.CompilerServices;
using FBECore.Scripts.ContentBlacklist;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Unlocks;
using STS2RitsuLib.Patching.Models;

namespace FBECore.Scripts.Patches.ContentBlacklist;

/// <summary>
/// 在章节房间集完成自然生成后移除被禁用的事件和遭遇，并修正单个先古之民或首领结果。
/// </summary>
internal sealed class ContentBlacklistActRoomPatch : IPatchMethod
{
	public static string PatchId => "fbe_core_content_blacklist_act_rooms";

	public static string Description =>
		"Filter registered blacklisted events, ancients, and encounters from generated act rooms";

	public static bool IsCritical => false;

	public static ModPatchTarget[] GetTargets() =>
	[
#if STS2_Stable
		new(typeof(ActModel), nameof(ActModel.GenerateRooms),
			[typeof(Rng), typeof(UnlockState), typeof(bool)]),
#else
		// 0.113.0 为 Blitz 模式新增了第四个布尔参数。
		new(typeof(ActModel), nameof(ActModel.GenerateRooms),
			[typeof(Rng), typeof(UnlockState), typeof(bool), typeof(bool)]),
#endif
	];

	public static void Postfix(ActModel __instance, UnlockState unlockState)
	{
		try
		{
			ref var rooms = ref Rooms(__instance);
			FilterList(rooms.events, ContentBlacklistKind.Event, eventModel => eventModel.Id.Entry, __instance);
			FilterList(rooms.normalEncounters, ContentBlacklistKind.Encounter, encounter => encounter.Id.Entry,
				__instance);
			FilterList(rooms.eliteEncounters, ContentBlacklistKind.Encounter, encounter => encounter.Id.Entry,
				__instance);
			RepairBoss(__instance, rooms);
			RepairSecondBoss(__instance, rooms);
			RepairAncient(__instance, rooms, unlockState);
		}
		catch (Exception exception)
		{
			ContentBlacklistDiagnostics.Error(
				$"Failed while filtering generated rooms for act '{__instance.Id}'. Rooms may be only partially filtered.",
				exception);
		}
	}

	private static void FilterList<TModel>(
		List<TModel> candidates,
		ContentBlacklistKind kind,
		Func<TModel, string> getContentId,
		ActModel act)
	{
		if (candidates.Count == 0)
			return;

		var filtered = ContentBlacklistRegistry.Filter(candidates, kind, getContentId).ToArray();
		if (filtered.Length == candidates.Count)
			return;

		if (filtered.Length == 0)
		{
			ContentBlacklistDiagnostics.WarnThrottled(
				$"empty-list:{act.Id}:{kind}",
				$"Filtering {kind} candidates for act '{act.Id}' would leave a required room list empty. " +
				"The original list was retained to prevent a run failure.");
			return;
		}

		candidates.Clear();
		candidates.AddRange(filtered);
	}

	private static void RepairBoss(ActModel act, RoomSet rooms)
	{
		if (!ContentBlacklistRegistry.IsDisabled(ContentBlacklistKind.Encounter, rooms.Boss.Id.Entry))
			return;

		var replacement = act.AllBossEncounters
			.FirstOrDefault(encounter =>
				!ContentBlacklistRegistry.IsDisabled(ContentBlacklistKind.Encounter, encounter.Id.Entry));
		if (replacement is null)
		{
			ContentBlacklistDiagnostics.WarnThrottled(
				$"empty-boss:{act.Id}",
				$"All boss encounters for act '{act.Id}' are blacklisted. The generated boss was retained.");
			return;
		}

		rooms.Boss = replacement;
	}

	private static void RepairSecondBoss(ActModel act, RoomSet rooms)
	{
		if (rooms.SecondBoss is not { } secondBoss ||
		    !ContentBlacklistRegistry.IsDisabled(ContentBlacklistKind.Encounter, secondBoss.Id.Entry))
			return;

		var replacement = act.AllBossEncounters.FirstOrDefault(encounter =>
			!ContentBlacklistRegistry.IsDisabled(ContentBlacklistKind.Encounter, encounter.Id.Entry) &&
			encounter.Id != rooms.Boss.Id);
		replacement ??= act.AllBossEncounters.FirstOrDefault(encounter =>
			!ContentBlacklistRegistry.IsDisabled(ContentBlacklistKind.Encounter, encounter.Id.Entry));
		if (replacement is null)
		{
			ContentBlacklistDiagnostics.WarnThrottled(
				$"empty-second-boss:{act.Id}",
				$"All boss encounters for act '{act.Id}' are blacklisted. The generated second boss was retained.");
			return;
		}

		rooms.SecondBoss = replacement;
	}

	private static void RepairAncient(ActModel act, RoomSet rooms, UnlockState unlockState)
	{
		// 例如结局章节可以没有先古之民槽位，此时读取 Ancient 会抛出异常。
		if (!rooms.HasAncient)
			return;

		if (!ContentBlacklistRegistry.IsDisabled(ContentBlacklistKind.Ancient, rooms.Ancient.Id.Entry))
			return;

		var sharedAncients = SharedAncientSubset(act) ?? [];
		var replacement = act.GetUnlockedAncients(unlockState)
			.Concat(sharedAncients)
			.FirstOrDefault(ancient =>
				!ContentBlacklistRegistry.IsDisabled(ContentBlacklistKind.Ancient, ancient.Id.Entry));
		if (replacement is null)
		{
			ContentBlacklistDiagnostics.WarnThrottled(
				$"empty-ancient:{act.Id}",
				$"All available ancients for act '{act.Id}' are blacklisted. The generated ancient was retained.");
			return;
		}

		rooms.Ancient = replacement;
	}

	[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_rooms")]
	private static extern ref RoomSet Rooms(ActModel instance);

	[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_sharedAncientSubset")]
	private static extern ref List<AncientEventModel>? SharedAncientSubset(ActModel instance);
}
