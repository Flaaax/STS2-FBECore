using FBECore.Scripts.ContentBlacklist;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Unlocks;
using STS2RitsuLib.Patching.Models;

namespace FBECore.Scripts.Patches.ContentBlacklist;

/// <summary>
/// 从卡牌池的已解锁候选中移除已登记且被黑名单禁用的卡牌。
/// </summary>
internal sealed class ContentBlacklistCardPoolPatch : IPatchMethod
{
	public static string PatchId => "fbe_core_content_blacklist_cards";
	public static string Description => "Filter registered blacklisted cards from unlocked card pools";
	public static bool IsCritical => false;

	public static ModPatchTarget[] GetTargets() =>
	[
		new(typeof(CardPoolModel), nameof(CardPoolModel.GetUnlockedCards),
			[typeof(UnlockState), typeof(CardMultiplayerConstraint)]),
	];

	public static void Postfix(ref IEnumerable<CardModel> __result)
	{
		__result = ContentBlacklistRegistry.Filter(__result, ContentBlacklistKind.Card, card => card.Id.Entry);
	}
}

/// <summary>
/// 从遗物池的已解锁候选中移除已登记且被黑名单禁用的遗物。
/// </summary>
internal sealed class ContentBlacklistRelicPoolPatch : IPatchMethod
{
	public static string PatchId => "fbe_core_content_blacklist_relics";
	public static string Description => "Filter registered blacklisted relics from unlocked relic pools";
	public static bool IsCritical => false;

	public static ModPatchTarget[] GetTargets() =>
	[
		new(typeof(RelicPoolModel), nameof(RelicPoolModel.GetUnlockedRelics), [typeof(UnlockState)]),
	];

	public static void Postfix(ref IEnumerable<RelicModel> __result)
	{
		__result = ContentBlacklistRegistry.Filter(__result, ContentBlacklistKind.Relic, relic => relic.Id.Entry);
	}
}

/// <summary>
/// 从药水池的已解锁候选中移除已登记且被黑名单禁用的药水。
/// </summary>
internal sealed class ContentBlacklistPotionPoolPatch : IPatchMethod
{
	public static string PatchId => "fbe_core_content_blacklist_potions";
	public static string Description => "Filter registered blacklisted potions from unlocked potion pools";
	public static bool IsCritical => false;

	public static ModPatchTarget[] GetTargets() =>
	[
		new(typeof(PotionPoolModel), nameof(PotionPoolModel.GetUnlockedPotions), [typeof(UnlockState)]),
	];

	public static void Postfix(ref IEnumerable<PotionModel> __result)
	{
		__result = ContentBlacklistRegistry.Filter(__result, ContentBlacklistKind.Potion, potion => potion.Id.Entry);
	}
}
