using Godot;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.HoverTips;
using MegaCrit.Sts2.Core.Nodes.Potions;
using MegaCrit.Sts2.Core.Nodes.Relics;

namespace FBECore.Scripts.SettingsPreview;

/// <summary>
/// 设置页内容预览的显示选项。
/// </summary>
public sealed class ContentSettingsPreviewOptions
{
	/// <summary>
	/// 用于诊断与本次进程内故障隔离的稳定标识。建议使用“模组 ID:卡牌 ID”。
	/// </summary>
	public string? DiagnosticKey { get; init; }

	/// <summary>
	/// 是否同时显示卡牌提供的全部悬浮提示。
	/// </summary>
	public bool ShowHoverTips { get; init; } = true;
}

/// <summary>
/// 为任意 Godot 控件附加设置页内容预览。
/// </summary>
/// <remarks>
/// 此 API 不依赖或修改任何设置框架。调用方只需把自己的设置行或开关控件作为悬浮目标传入。
/// </remarks>
public static partial class ContentSettingsPreview
{
	private static ContentSettingsPreviewHandle? _activeHandle;
	private static readonly HashSet<string> FailedPreviewKeys = new(StringComparer.Ordinal);

	/// <summary>
	/// 将卡牌、遗物或药水预览附加到 <paramref name="hoverTarget"/>。目标销毁时会自动解绑；若目标会在
	/// 仍存活时更换其对应内容，调用方应先释放返回的句柄，再重新附加。
	/// </summary>
	public static IDisposable Attach(
		Control hoverTarget,
		Func<AbstractModel?> contentProvider,
		ContentSettingsPreviewOptions? options = null)
	{
		ArgumentNullException.ThrowIfNull(hoverTarget);
		ArgumentNullException.ThrowIfNull(contentProvider);

		return new ContentSettingsPreviewHandle(hoverTarget, contentProvider, options ?? new ContentSettingsPreviewOptions());
	}

	/// <summary>
	/// 清除本次游戏进程内已被隔离的预览项，使其可在之后再次尝试渲染。
	/// </summary>
	public static void ClearFailedPreviewKeys()
	{
		FailedPreviewKeys.Clear();
	}

	private sealed class ContentSettingsPreviewHandle : IDisposable
	{
		private readonly Control _hoverTarget;
		private readonly Func<AbstractModel?> _contentProvider;
		private readonly ContentSettingsPreviewOptions _options;
		private readonly ContentSettingsPreviewLifecycleNode _lifecycleNode;
		private NHoverTipSet? _hoverTipSet;
		private HoverTipAlignment _alignment;
		private int _pendingLayoutRefreshFrames;
		private bool _hoverTipsVisible;
		private bool _disposed;

		public ContentSettingsPreviewHandle(
			Control hoverTarget,
			Func<AbstractModel?> contentProvider,
			ContentSettingsPreviewOptions options)
		{
			_hoverTarget = hoverTarget;
			_contentProvider = contentProvider;
			_options = options;
			_lifecycleNode = new ContentSettingsPreviewLifecycleNode(this);

			_hoverTarget.MouseEntered += OnMouseEntered;
			_hoverTarget.MouseExited += OnMouseExited;
			_hoverTarget.VisibilityChanged += OnVisibilityChanged;
			_hoverTarget.TreeExiting += Dispose;
			_hoverTarget.AddChild(_lifecycleNode);
		}

		private void OnMouseEntered()
		{
			TryShow();
		}

		private void OnMouseExited()
		{
			Hide();
		}

		private void OnVisibilityChanged()
		{
			if (!_hoverTarget.IsVisibleInTree())
				Hide();
		}

		internal void CheckVisibility()
		{
			if (_disposed || _hoverTipSet is null)
				return;

			try
			{
				if (_pendingLayoutRefreshFrames > 0)
				{
					_hoverTipSet.SetAlignment(_hoverTarget, _alignment);
					_pendingLayoutRefreshFrames--;
				}

				if (!_hoverTarget.IsVisibleInTree() ||
				    !_hoverTarget.GetGlobalRect().Intersects(_hoverTarget.GetViewport().GetVisibleRect()))
				{
					Hide();
				}
			}
			catch (Exception exception)
			{
				Entry.Log.Warn($"[ContentSettingsPreview] Failed to check preview visibility: {exception}");
				Hide();
			}
		}

		private void TryShow()
		{
			if (_disposed)
				return;

			var failureKey = GetFailureKey(null);
			try
			{
				if (!CanShowPreview() || FailedPreviewKeys.Contains(failureKey))
					return;

				if (ReferenceEquals(_activeHandle, this) && _hoverTipSet is not null &&
				    GodotObject.IsInstanceValid(_hoverTipSet))
					return;

				_activeHandle?.Hide();
				var sourceContent = _contentProvider();
				if (sourceContent is null)
					return;

				failureKey = GetFailureKey(sourceContent);
				if (FailedPreviewKeys.Contains(failureKey))
					return;

				// 永远渲染副本，避免预览修改 ModelDb 中的规范模型或其动态变量状态。
				var previewContent = CreatePreviewContent(sourceContent);
				var alignment = IsPreviewOnLeft() ? HoverTipAlignment.Right : HoverTipAlignment.Left;
				_hoverTipsVisible = true;
				NHoverTipSet? hoverTipSet;
				using (SettingsPreviewDiscoveryGuard.Suppress())
				{
					hoverTipSet = NHoverTipSet.CreateAndShow(
						_hoverTarget,
						GetHoverTips(previewContent),
						alignment);
				}
				if (hoverTipSet is null)
				{
					_hoverTipsVisible = false;
					return;
				}

				_hoverTipSet = hoverTipSet;
				AddContentVisual(hoverTipSet, previewContent);
				hoverTipSet.SetAlignment(_hoverTarget, alignment);
				_alignment = alignment;
				// 图标节点进入 VFlowContainer 后会在下一帧才完成最终尺寸计算，随后再重排两帧以避免卡牌列遮挡说明。
				_pendingLayoutRefreshFrames = 2;

				_activeHandle = this;
			}
			catch (Exception exception)
			{
				FailedPreviewKeys.Add(failureKey);
				Entry.Log.Error(
					$"[ContentSettingsPreview] Disabled preview '{failureKey}' for this game session after a rendering failure.\n{exception}");
				Hide();
			}
		}

		private bool CanShowPreview()
		{
			return _hoverTarget.IsVisibleInTree() &&
			       NGame.Instance is not null &&
			       NGame.Instance.HoverTipsContainer is not null;
		}

		private bool IsPreviewOnLeft()
		{
			var viewport = _hoverTarget.GetViewport().GetVisibleRect();
			return _hoverTarget.GetGlobalRect().GetCenter().X >= viewport.GetCenter().X;
		}

		private IEnumerable<IHoverTip> GetHoverTips(AbstractModel previewContent)
		{
			if (!_options.ShowHoverTips)
				return Array.Empty<IHoverTip>();

			return previewContent switch
			{
				CardModel card => card.HoverTips,
				RelicModel relic => relic.HoverTips,
				PotionModel potion => potion.HoverTips,
				_ => throw new NotSupportedException($"Settings preview does not support {previewContent.GetType().FullName}."),
			};
		}

		private static AbstractModel CreatePreviewContent(AbstractModel sourceContent)
		{
			return sourceContent switch
			{
				CardModel card => card.ToMutable(),
				RelicModel relic => relic.ToMutable(),
				PotionModel potion => potion.ToMutable(),
				_ => throw new NotSupportedException($"Settings preview does not support {sourceContent.GetType().FullName}."),
			};
		}

		private static void AddContentVisual(NHoverTipSet hoverTipSet, AbstractModel previewContent)
		{
			switch (previewContent)
			{
				case CardModel card:
				{
					var cardContainer = hoverTipSet.GetNodeOrNull<NHoverTipCardContainer>("cardHoverTipContainer")
					                    ?? throw new InvalidOperationException("Card hover-tip container was not created.");
					// 直接加入原生卡牌容器，既复用游戏的可靠显示路径，也不会把设置页预览写入发现记录。
					cardContainer.Add((CardHoverTip)HoverTipFactory.FromCard(card));
					return;
				}
				case RelicModel relic:
					AddIconVisual(hoverTipSet, NRelic.Create(relic, NRelic.IconSize.Large));
					return;
				case PotionModel potion:
					AddIconVisual(hoverTipSet, NPotion.Create(potion));
					return;
				default:
					throw new NotSupportedException($"Settings preview does not support {previewContent.GetType().FullName}.");
			}
		}

		private static void AddIconVisual(NHoverTipSet hoverTipSet, Control? visual)
		{
			if (visual is null)
				return;

			var textContainer = hoverTipSet.GetNodeOrNull<VFlowContainer>("textHoverTipContainer")
			                    ?? throw new InvalidOperationException("Text hover-tip container was not created.");
			visual.MouseFilter = Control.MouseFilterEnum.Ignore;
			textContainer.AddChild(visual);
			textContainer.MoveChild(visual, 0);
		}

		private string GetFailureKey(AbstractModel? content)
		{
			if (!string.IsNullOrWhiteSpace(_options.DiagnosticKey))
				return _options.DiagnosticKey.Trim();

			return content?.Id.ToString() ?? "<content-provider>";
		}

		public void Hide()
		{
			try
			{
				if (_hoverTipsVisible)
					NHoverTipSet.Remove(_hoverTarget);
			}
			catch (Exception exception)
			{
				Entry.Log.Warn($"[ContentSettingsPreview] Failed to remove hover tips: {exception}");
			}
			finally
			{
				_hoverTipsVisible = false;
			}

			_hoverTipSet = null;
			_pendingLayoutRefreshFrames = 0;

			if (ReferenceEquals(_activeHandle, this))
				_activeHandle = null;
		}

		public void Dispose()
		{
			if (_disposed)
				return;

			_disposed = true;
			Hide();
			_hoverTarget.MouseEntered -= OnMouseEntered;
			_hoverTarget.MouseExited -= OnMouseExited;
			_hoverTarget.VisibilityChanged -= OnVisibilityChanged;
			_hoverTarget.TreeExiting -= Dispose;
			if (GodotObject.IsInstanceValid(_lifecycleNode))
				_lifecycleNode.QueueFreeSafely();
		}
	}

	private sealed partial class ContentSettingsPreviewLifecycleNode(ContentSettingsPreviewHandle handle) : Node
	{
		public override void _Process(double delta)
		{
			handle.CheckVisibility();
		}
	}

}
