using System;
using System.IO;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;

namespace GGXRuPatch;

public enum LineBreakMode
{
    Keep,
    Strip,
}

[BepInPlugin(Guid, "GGX RU Patch", Version)]
public class Plugin : BasePlugin
{
    public const string Guid = "ggx.rupatch";
    public const string Version = "0.2.2";

    internal static ManualLogSource Logger;
    internal static ConfigEntry<LineBreakMode> LineBreaks;
    internal static ConfigEntry<bool> FitUi;
    internal static ConfigEntry<bool> Demosaic;
    internal static ConfigEntry<bool> UninterruptedVoice;
    internal static ConfigEntry<bool> Collect;
    internal static RuStore Store;

    public override void Load()
    {
        Logger = Log;
        LineBreaks = Config.Bind("Text", "LineBreaks", LineBreakMode.Keep,
            "Keep: preserve line breaks from translation. Strip: replace with spaces.");
        FitUi = Config.Bind("Text", "FitUiLabels", true,
            "Shrink overflowing Russian UI labels (down to 65%) to fit containers.");
        Demosaic = Config.Bind("QoL", "Demosaic", false,
            "Disable mosaic filter in R18 scenes (client-side only).");
        UninterruptedVoice = Config.Bind("QoL", "UninterruptedVoice", false,
            "Let voice lines finish when advancing story lines.");

        Collect = Config.Bind("Feedback", "CollectUntranslated", true,
            "Save story scenes with untranslated lines to BepInEx/ggx_collect (the launcher sends them to the translators).");
        Collector.Init(Collect.Value);
        Diag.On = Config.Bind("Debug", "Trace", false, "Log slow calls and hook call rates (diagnostics).").Value;
        if (Diag.On) Logger.LogInfo("DIAG tracing enabled");

        var dir = Path.Combine(Paths.PluginPath, "GGXRuPatch");
        Store = new RuStore(Path.Combine(dir, "ru_pack.json"));
        Store.Reload();
        FontFixRunner.Init(dir);
        SpriteFix.Init(dir);

        PatchSafe(typeof(ScenarioScenePatches));
        PatchSafe(typeof(ScenarioTextComponentPatches));
        PatchSafe(typeof(ScenarioPatches));
        PatchSafe(typeof(ScenarioServicePatches));
        PatchSafe(typeof(UiTextPatches));
        PatchSafe(typeof(SpriteFixPatches));

        AddComponent<FontFixRunner>();
        AddComponent<SpriteFixRunner>();
        AddComponent<MasterTextRunner>();
        AddComponent<TextFitRunner>();

        if (Demosaic.Value) DemosaicPatches.Apply();
        if (UninterruptedVoice.Value) UninterruptedVoicePatches.Apply();

        Logger.LogInfo($"GGX RU Patch {Version} loaded!");
    }

    static void PatchSafe(Type t)
    {
        try { Harmony.CreateAndPatchAll(t); }
        catch (Exception e) { Logger.LogError($"PatchSafe({t.Name}) failed: {e}"); }
    }
}
