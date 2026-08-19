using System.Reflection;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;
using STS2RitsuLib.Content;
using STS2RitsuLib.Patching.Models;
using FBECore.Scripts.Keywords;

namespace FBECore.Scripts.Patches;

/// <summary>
/// Hides the native inline Exhaust and Ethereal labels for cards that explicitly use the Fleeting shorthand.
/// The native keywords remain on the card, so their game behavior, hover tips, and keyword queries are unchanged.
/// </summary>
internal sealed class FleetingDescriptionPatch : IPatchMethod
{
	public static string PatchId => "fbe_core_fleeting_description";
	public static string Description => "Hide Exhaust and Ethereal inline text for Fleeting cards";
	public static bool IsCritical => false;

	public static ModPatchTarget[] GetTargets()
	{
		var previewType = typeof(CardModel).GetNestedType(
			"DescriptionPreviewType",
			BindingFlags.NonPublic)
			?? throw new MissingMemberException(typeof(CardModel).FullName, "DescriptionPreviewType");

		return
		[
			new ModPatchTarget(
				typeof(CardModel),
				nameof(CardModel.GetDescriptionForPile),
				[typeof(PileType), previewType, typeof(Creature)]),
		];
	}

	public static void Postfix(CardModel __instance, ref string __result)
	{
		if (!__instance.Keywords.Contains(FBECoreKeywords.Fleeting))
			return;

		var etherealText = GetKeywordCardText("ETHEREAL");
		var exhaustText = GetKeywordCardText("EXHAUST");
		var eternalText = GetKeywordCardText("ETERNAL");
		var fleetingText = GetKeywordCardText(
			ModContentRegistry.GetQualifiedKeywordId(Entry.ModId, nameof(FBECoreKeywords.Fleeting)));
		var lines = __result.Split('\n')
			.Where(line => line != etherealText && line != exhaustText)
			.ToList();

		var eternalLineIndex = lines.FindIndex(line => line == eternalText);
		if (eternalLineIndex >= 0)
		{
			lines[eternalLineIndex] = $"{eternalText} {fleetingText}";
		}
		else
		{
			lines.Add(fleetingText);
		}

		__result = string.Join('\n', lines);
	}

	// CardKeywordExtensions.GetCardText is internal to the game assembly, so reproduce its public LocString logic.
	private static string GetKeywordCardText(string keywordId)
	{
		var title = new LocString("card_keywords", $"{keywordId}.title").GetFormattedText();
		var period = new LocString("card_keywords", "PERIOD").GetRawText();
		return $"[gold]{title}[/gold]{period}";
	}
}
