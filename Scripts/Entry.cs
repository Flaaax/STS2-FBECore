using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;
using STS2RitsuLib;
using STS2RitsuLib.Interop;
using STS2RitsuLib.Patching.Core;
using FBECore.Scripts.Patches;

namespace FBECore.Scripts;

[ModInitializer("Init")]
public static class Entry
{
    public const string ModId = "FBECore";

    public static Logger Log { get; } = RitsuLibFramework.CreateLogger(ModId);

    private static readonly ModPatcher Patcher =
        RitsuLibFramework.CreatePatcher(ModId, "keywords", "keywords");

    public static void Init()
    {
        var assembly = Assembly.GetExecutingAssembly();
        AssociateRuntimeAssemblyWithMod(assembly);

        RitsuLibFramework.EnsureGodotScriptsRegistered(assembly, Log);
        ModTypeDiscoveryHub.RegisterModAssembly(ModId, assembly);

        Patcher.RegisterPatch<FleetingDescriptionPatch>();
        Patcher.PatchAll();

        Log.Info("FBECore initialized.");
    }

    private static void AssociateRuntimeAssemblyWithMod(Assembly assembly)
    {
        // The normal single-DLL load is already associated by the game.
        if (assembly.GetName().Name == ModId)
            return;

#if STS2_Stable
        Action<Mod>? onModDetected = null;
        onModDetected = mod =>
        {
            if (mod.manifest?.id != ModId)
                return;

            mod.assembly = assembly;
            Traverse.Create(typeof(ReflectionHelper)).Field("_modTypes").SetValue(null);
            ModManager.OnModDetected -= onModDetected;
            Log.Info($"Associated runtime assembly {assembly} with mod {ModId} (0.107.1 compatibility path).");
        };
        ModManager.OnModDetected += onModDetected;
#else
        ModManager.AssociateAssemblyWithMod(ModId, assembly);
#endif
    }
}
