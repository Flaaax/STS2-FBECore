using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace FBECore.Scripts.HoverTips;

/// <summary>
/// Options controlling a registered card-carousel preview.
/// </summary>
public sealed class CardCarouselPreviewOptions
{
	/// <summary>
	/// The time, in seconds, for which each card is shown.
	/// </summary>
	public double SwitchInterval { get; init; } = 0.66;

	/// <summary>
	/// Whether the carousel is also shown in the Compendium's card library and relic collection pages.
	/// </summary>
	public bool ShowInCompendium { get; init; }
}

/// <summary>
/// Registers card-carousel previews for hover tips whose source is a card or relic model.
/// </summary>
public static class CardCarouselPreview
{
	private sealed record Registration(
		Func<AbstractModel, IEnumerable<SerializableCard>> GetCards,
		CardCarouselPreviewOptions Options);

	private static readonly Dictionary<Type, Registration> Registrations = [];

	/// <summary>
	/// Registers a card-carousel preview source.
	/// This API is effective only for <see cref="CardModel"/> and <see cref="RelicModel"/> types;
	/// other <see cref="AbstractModel"/> types do not have a supported hover-tip source.
	/// </summary>
	/// <typeparam name="TModel">The card or relic model type that owns the previewed cards.</typeparam>
	/// <param name="getCards">Returns serializable snapshots of the cards to display.</param>
	/// <param name="options">Optional display settings for the carousel.</param>
	public static void RegisterForModel<TModel>(
		Func<TModel, IEnumerable<SerializableCard>> getCards,
		CardCarouselPreviewOptions? options = null)
		where TModel : AbstractModel
	{
		ArgumentNullException.ThrowIfNull(getCards);

		if (!typeof(CardModel).IsAssignableFrom(typeof(TModel)) &&
		    !typeof(RelicModel).IsAssignableFrom(typeof(TModel)))
		{
			throw new ArgumentException(
				$"{typeof(TModel).FullName} is not a card or relic model.",
				nameof(TModel));
		}

		var actualOptions = options ?? new CardCarouselPreviewOptions();
		if (!double.IsFinite(actualOptions.SwitchInterval) || actualOptions.SwitchInterval <= 0)
		{
			throw new ArgumentOutOfRangeException(
				nameof(options),
				"SwitchInterval must be a finite value greater than zero.");
		}

		Registrations[typeof(TModel)] = new Registration(
			model => getCards((TModel)model),
			actualOptions);
	}

	internal static bool TryGetPreviewCards(
		AbstractModel model,
		out List<SerializableCard> cards,
		out CardCarouselPreviewOptions options)
	{
		for (var type = model.GetType(); type is not null; type = type.BaseType)
		{
			if (!Registrations.TryGetValue(type, out var registration))
				continue;

			try
			{
				cards = registration.GetCards(model)
					.Where(card => card.Id is not null)
					.ToList();
				options = registration.Options;
				return cards.Count > 0;
			}
			catch (Exception exception)
			{
				Entry.Log.Error($"Failed to get card-carousel preview data from {model.GetType().FullName}: {exception}");
				break;
			}
		}

		cards = [];
		options = null!;
		return false;
	}
}
