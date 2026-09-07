using FBECore.Scripts.SettingsPreview;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Saves;
using STS2RitsuLib.Patching.Models;

namespace FBECore.Scripts.Patches.SettingsPreview;

/// <summary>
/// 游戏的原生悬浮提示会把其内容记入图鉴发现记录；设置页预览不应产生该副作用。
/// </summary>
internal sealed class ContentSettingsPreviewDiscoveryPatch : IPatchMethod
{
	public static string PatchId => "fbe_core_content_settings_preview_discovery";
	public static string Description => "Prevent settings content previews from marking content as seen";
	public static bool IsCritical => false;

	public static ModPatchTarget[] GetTargets() =>
	[
		new(typeof(SaveManager), nameof(SaveManager.MarkCardAsSeen), [typeof(CardModel)]),
		new(typeof(SaveManager), nameof(SaveManager.MarkRelicAsSeen), [typeof(RelicModel)]),
		new(typeof(SaveManager), nameof(SaveManager.MarkPotionAsSeen), [typeof(PotionModel)]),
	];

	public static bool Prefix()
	{
		return !SettingsPreviewDiscoveryGuard.IsSuppressed;
	}
}
