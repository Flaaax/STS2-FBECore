using FBECore.Scripts.HoverTips;
using Godot;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.HoverTips;
using MegaCrit.Sts2.Core.Nodes.Relics;
using MegaCrit.Sts2.Core.Nodes.Screens.CardLibrary;
using MegaCrit.Sts2.Core.Nodes.Screens.RelicCollection;
using MegaCrit.Sts2.Core.Saves.Runs;
using STS2RitsuLib.Patching.Models;

namespace FBECore.Scripts.Patches;

internal sealed class CardCarouselPreviewPatch : IPatchMethod
{
	public static string PatchId => "fbe_core_card_carousel_preview";
	public static string Description => "Show registered card carousels in card and relic hover tips";
	public static bool IsCritical => false;

	public static ModPatchTarget[] GetTargets() =>
	[
		new ModPatchTarget(
			typeof(NHoverTipSet),
			nameof(NHoverTipSet.CreateAndShow),
			[typeof(Control), typeof(IEnumerable<IHoverTip>), typeof(HoverTipAlignment)]),
	];

	public static void Postfix(
		Control owner,
		IEnumerable<IHoverTip> hoverTips,
		HoverTipAlignment alignment,
		NHoverTipSet? __result)
	{
		if (__result is null || !TryGetSourceModel(owner, hoverTips, out var sourceModel))
			return;

		if (!CardCarouselPreview.TryGetPreviewCards(sourceModel, out var cards, out var options) ||
		    IsInCompendium(owner) && !options.ShowInCompendium)
			return;

		var cardContainer = __result.GetNodeOrNull<NHoverTipCardContainer>("cardHoverTipContainer");
		if (cardContainer is null)
			return;

		cardContainer.Add((CardHoverTip)HoverTipFactory.FromCard(CardModel.FromSerializable(cards[0])));
		// CreateAndShow 已在后置补丁运行前完成首次排版；加入卡牌后必须重新计算两列位置。
		__result.SetAlignment(owner, alignment);
		var previewTip = cardContainer.GetChild<Control>(cardContainer.GetChildCount() - 1);
		var previewCard = previewTip.GetNode<NCard>("%Card");
		__result.AddChild(new CardCarouselPreviewNode(cards, previewCard, options.SwitchInterval));
	}

	private static bool TryGetSourceModel(Control owner, IEnumerable<IHoverTip> hoverTips, out AbstractModel sourceModel)
	{
		if (owner is NCardHolder { CardModel: { } card })
		{
			sourceModel = card;
			return true;
		}

		var relicNode = owner.FindChild("*", true, false) as NRelic;
		if (relicNode is not null)
		{
			sourceModel = relicNode.Model;
			return true;
		}

		var canonicalModel = hoverTips
			.Select(tip => tip.CanonicalModel)
			.FirstOrDefault(model => model is CardModel or RelicModel);
		if (canonicalModel is not null)
		{
			sourceModel = canonicalModel;
			return true;
		}

		sourceModel = null!;
		return false;
	}

	private static bool IsInCompendium(Control owner)
	{
		for (Node? node = owner; node is not null; node = node.GetParent())
		{
			if (node is NCardLibrary or NRelicCollection)
				return true;
		}

		return false;
	}
}

internal sealed partial class CardCarouselPreviewNode : Node
{
	private readonly List<SerializableCard> _cards;
	private readonly NCard _previewCard;
	private readonly double _switchInterval;
	private double _elapsed;
	private int _currentIndex;

	public CardCarouselPreviewNode(
		IEnumerable<SerializableCard> cards,
		NCard previewCard,
		double switchInterval)
	{
		_cards = cards.ToList();
		_previewCard = previewCard;
		_switchInterval = switchInterval;
	}

	public override void _Process(double delta)
	{
		_elapsed += delta;
		if (_elapsed < _switchInterval)
			return;

		_elapsed %= _switchInterval;
		_currentIndex = (_currentIndex + 1) % _cards.Count;
		_previewCard.Model = CardModel.FromSerializable(_cards[_currentIndex]);
		_previewCard.UpdateVisuals(PileType.Deck, CardPreviewMode.Normal);
	}
}
