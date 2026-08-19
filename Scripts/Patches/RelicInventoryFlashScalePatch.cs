using Godot;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Relics;
using STS2RitsuLib.Patching.Models;

namespace FBECore.Scripts.Patches;

/// <summary>
/// Normalizes the inventory flash effect for relic icons that use full-size source textures instead of atlas sprites.
/// </summary>
internal sealed class RelicInventoryFlashScalePatch : IPatchMethod
{
    private const float TargetTextureEdge = 80f;
    private const float OversizedTextureThreshold = 96f;

    public static string PatchId => "fbe_core_normalize_relic_inventory_flash";
    public static string Description => "Normalize inventory flash size for oversized relic textures";
    public static bool IsCritical => false;

    public static ModPatchTarget[] GetTargets() =>
    [
        PatchTarget.Method<NRelicInventoryHolder>("DoFlash"),
    ];

    /// <summary>
    /// Replaces the native implementation so the particle material is normalized before the scene enters the tree and
    /// starts emitting. Scaling the parent Node2D is ineffective because this particle scene uses global coordinates.
    /// </summary>
    public static bool Prefix(NRelicInventoryHolder __instance)
    {
        var flashVfx = PreloadManager.Cache
            .GetScene(SceneHelper.GetScenePath("vfx/relic_inventory_flash_vfx"))
            .Instantiate<Node2D>(PackedScene.GenEditState.Disabled);
        var particles = flashVfx.GetNode<GpuParticles2D>("Particles");

        particles.Texture = __instance.Relic.Model.Icon;
        NormalizeParticleScale(particles);

        flashVfx.GlobalPosition = __instance.GlobalPosition + __instance.Size * 0.5f;
        NRun.Instance!.GlobalUi.AboveTopBarVfxContainer.AddChildSafely(flashVfx);
        return false;
    }

    private static void NormalizeParticleScale(GpuParticles2D particles)
    {
        if (particles.Texture is null || particles.ProcessMaterial is not ParticleProcessMaterial material)
            return;

        var textureSize = particles.Texture.GetSize();
        var longestEdge = Mathf.Max(textureSize.X, textureSize.Y);
        if (longestEdge <= OversizedTextureThreshold)
            return;

        var scaleFactor = TargetTextureEdge / longestEdge;
        var normalizedMaterial = (ParticleProcessMaterial)material.Duplicate();
        normalizedMaterial.ScaleMin *= scaleFactor;
        normalizedMaterial.ScaleMax *= scaleFactor;
        particles.ProcessMaterial = normalizedMaterial;
    }
}
