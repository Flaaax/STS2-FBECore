using System.Reflection;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;
using STS2RitsuLib;
using STS2RitsuLib.Interop;
using STS2RitsuLib.Patching.Core;
using FBECore.Scripts.Multiplayer;
using FBECore.Scripts.Patches;
using FBECore.Scripts.Patches.ContentBlacklist;
using FBECore.Scripts.Patches.SettingsPreview;

namespace FBECore.Scripts;

[ModInitializer("Init")]
public static class Entry
{
    public const string ModId = "FBECore";

    public static Logger Log { get; } = RitsuLibFramework.CreateLogger(ModId);
    public static bool EnableRelicInventoryFlashScalePatch { get; private set; } = true;

    private static readonly ModPatcher Patcher =
        RitsuLibFramework.CreatePatcher(ModId, "keywords", "keywords");

    public static void Init()
    {
        var assembly = Assembly.GetExecutingAssembly();
        AssociateRuntimeAssemblyWithMod(assembly);

        RitsuLibFramework.EnsureGodotScriptsRegistered(assembly, Log);
        ModTypeDiscoveryHub.RegisterModAssembly(ModId, assembly);
        AuthoritativeCardCandidateSync.Register();
        ContentBlacklistMultiplayerSync.Register();

        Patcher.RegisterPatch<FleetingDescriptionPatch>();
        Patcher.RegisterPatch<CardCarouselPreviewPatch>();
		Patcher.RegisterPatch<ContentSettingsPreviewDiscoveryPatch>();
        Patcher.RegisterPatch<ContentBlacklistCardPoolPatch>();
        Patcher.RegisterPatch<ContentBlacklistRelicPoolPatch>();
        Patcher.RegisterPatch<ContentBlacklistPotionPoolPatch>();
        Patcher.RegisterPatch<ContentBlacklistActRoomPatch>();
        Patcher.RegisterPatch<ContentBlacklistStartRunGatePatch>();
        Patcher.RegisterPatch<ContentBlacklistLoadRunGatePatch>();
        Patcher.RegisterPatch<ContentBlacklistStartLobbyJoinPatch>();
        Patcher.RegisterPatch<ContentBlacklistLoadLobbyJoinPatch>();
        Patcher.RegisterPatch<ContentBlacklistRunLobbyRejoinPatch>();
        Patcher.RegisterPatch<ContentBlacklistStartLobbyDisconnectPatch>();
        Patcher.RegisterPatch<ContentBlacklistLoadLobbyDisconnectPatch>();
        Patcher.RegisterPatch<ContentBlacklistLobbyCleanupPatch>();
        Patcher.RegisterPatch<ContentBlacklistRunCleanupPatch>();
        Patcher.RegisterPatch<ContentBlacklistRunInitializePatch>();
        if (EnableRelicInventoryFlashScalePatch)
            Patcher.RegisterPatch<RelicInventoryFlashScalePatch>();
        Patcher.PatchAll();

        Log.Info("FBECore initialized.");
    }

    private static void AssociateRuntimeAssemblyWithMod(Assembly assembly)
    {
        // The normal single-DLL load is already associated by the game.
        if (assembly.GetName().Name == ModId)
            return;

        ModManager.AssociateAssemblyWithMod(ModId, assembly);
    }
}
