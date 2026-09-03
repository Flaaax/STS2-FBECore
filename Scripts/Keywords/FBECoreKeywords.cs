using MegaCrit.Sts2.Core.Entities.Cards;
using STS2RitsuLib.Content;
using STS2RitsuLib.Interop.AutoRegistration;
using STS2RitsuLib.Keywords;

namespace FBECore.Scripts.Keywords;

[RegisterOwnedCardKeyword(
	nameof(Afterlife),
	CardDescriptionPlacement = ModKeywordCardDescriptionPlacement.None,
	IncludeInCardHoverTip = true)]
[RegisterOwnedCardKeyword(
	nameof(Automatic),
	CardDescriptionPlacement = ModKeywordCardDescriptionPlacement.BeforeCardDescription,
	IncludeInCardHoverTip = true)]
[RegisterOwnedCardKeyword(
	nameof(Fleeting),
	CardDescriptionPlacement = ModKeywordCardDescriptionPlacement.None,
	IncludeInCardHoverTip = true)]
[RegisterOwnedCardKeyword(
	nameof(OnDraw),
	CardDescriptionPlacement = ModKeywordCardDescriptionPlacement.None,
	IncludeInCardHoverTip = true)]
[RegisterOwnedCardKeyword(
	nameof(OnEndOfTurnInHand),
	CardDescriptionPlacement = ModKeywordCardDescriptionPlacement.None,
	IncludeInCardHoverTip = true)]
[RegisterOwnedCardKeyword(
	nameof(Offclass),
	CardDescriptionPlacement = ModKeywordCardDescriptionPlacement.None,
	IncludeInCardHoverTip = true)]
[RegisterOwnedCardKeyword(
	nameof(WhileInHand),
	CardDescriptionPlacement = ModKeywordCardDescriptionPlacement.None,
	IncludeInCardHoverTip = true)]
public sealed class FBECoreKeywords
{
	public static readonly CardKeyword Afterlife = ModContentRegistry
		.GetQualifiedKeywordId(Entry.ModId, nameof(Afterlife))
		.GetModCardKeyword();

	public static readonly CardKeyword Automatic = ModContentRegistry
		.GetQualifiedKeywordId(Entry.ModId, nameof(Automatic))
		.GetModCardKeyword();

	public static readonly CardKeyword Fleeting = ModContentRegistry
		.GetQualifiedKeywordId(Entry.ModId, nameof(Fleeting))
		.GetModCardKeyword();

	public static readonly CardKeyword OnDraw = ModContentRegistry
		.GetQualifiedKeywordId(Entry.ModId, nameof(OnDraw))
		.GetModCardKeyword();

	public static readonly CardKeyword OnEndOfTurnInHand = ModContentRegistry
		.GetQualifiedKeywordId(Entry.ModId, nameof(OnEndOfTurnInHand))
		.GetModCardKeyword();

	public static readonly CardKeyword Offclass = ModContentRegistry
		.GetQualifiedKeywordId(Entry.ModId, nameof(Offclass))
		.GetModCardKeyword();

	public static readonly CardKeyword WhileInHand = ModContentRegistry
		.GetQualifiedKeywordId(Entry.ModId, nameof(WhileInHand))
		.GetModCardKeyword();
}
