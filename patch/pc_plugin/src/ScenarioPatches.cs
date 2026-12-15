using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Assets.GameUi.Scenario;
using Assets.GameUi.Scenario.Configuration;
using Assets.GameUi.Scenario.Text;
using Assets.GameUi.Services;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;

namespace GGXRuPatch;

internal static class UserNameResolver
{
    static readonly Regex PlaceholderRe = new(@"%username[a-z]*%", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    internal static IScenarioService CachedService;
    internal static string CachedUserName;
    internal static bool InInternalProbe;

    internal static void CaptureFromLabel(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 32) return;
        if (raw.IndexOf("%user", StringComparison.OrdinalIgnoreCase) >= 0) return;
        CachedUserName = raw.Trim();
    }

    internal static void CaptureService(IScenarioService svc)
    {
        if (svc == null) return;
        CachedService = svc;
        if (!string.IsNullOrEmpty(CachedUserName) || InInternalProbe) return;
        InInternalProbe = true;
        try
        {
            const string probe = "%usernameusernameuserna%";
            var res = svc.ReplaceUsernamePlaceholder(probe);
            if (!string.IsNullOrEmpty(res) && res != probe && res.IndexOf("%user", StringComparison.OrdinalIgnoreCase) < 0)
                CachedUserName = res;
        }
        catch { }
        finally
        {
            InInternalProbe = false;
        }
    }

    internal static string Resolve(string text, ScenarioController ctrl = null)
    {
        if (string.IsNullOrEmpty(text) || text.IndexOf("%username", StringComparison.OrdinalIgnoreCase) < 0)
            return text;
        try
        {
            var svc = ctrl?.scenarioService ?? CachedService;
            if (svc != null)
            {
                CaptureService(svc);
                InInternalProbe = true;
                try
                {
                    var r = svc.ReplaceUsernamePlaceholder(text);
                    if (!string.IsNullOrEmpty(r) && r.IndexOf("%username", StringComparison.OrdinalIgnoreCase) < 0)
                        return r;
                }
                finally
                {
                    InInternalProbe = false;
                }
            }
        }
        catch { }

        if (!string.IsNullOrEmpty(CachedUserName))
            return PlaceholderRe.Replace(text, CachedUserName);

        return text;
    }
}

[HarmonyPatch(typeof(ScenarioController), nameof(ScenarioController.GenerateFrames))]
static class ScenarioScenePatches
{
    static string ResolveUserName(ScenarioController ctrl, string text) =>
        UserNameResolver.Resolve(text, ctrl);

    static string TranslateNameWithTags(RuStore store, string s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        var direct = store.TranslateName(s);
        if (!ReferenceEquals(direct, s)) return direct;
        // Preserve wrapping <color=...>...</color> tags on TeamName / Affiliation
        if (s[0] == '<' && s[^1] == '>')
        {
            int gt = s.IndexOf('>');
            int lt = s.LastIndexOf('<');
            if (gt > 0 && lt > gt + 1)
            {
                var inner = s.Substring(gt + 1, lt - gt - 1);
                var tr = store.TranslateName(inner);
                if (!ReferenceEquals(tr, inner))
                    return s.Substring(0, gt + 1) + tr + s.Substring(lt);
            }
        }
        return s;
    }

    internal static bool InGenerateFrames;

    [HarmonyPrefix]
    static void BeforeGenerateFrames() => InGenerateFrames = true;

    [HarmonyPostfix]
    static void AfterGenerateFrames(
        ScenarioController __instance,
        ref Il2CppReferenceArray<ScenarioController.ScenarioFrameViewModel> __result)
    {
        InGenerateFrames = false;
        try
        {
            if (__result == null || __result.Length == 0) return;
            var store = Plugin.Store;
            store.ReloadIfChanged();
            try { if (__instance?.scenarioService != null) UserNameResolver.CaptureService(__instance.scenarioService); } catch { }

            var frames = new List<ScenarioController.ScenarioFrameViewModel>();
            var phrases = new List<ScenarioPhraseConfiguration>();
            var rawTexts = new List<string>();
            var speakers = new List<string>();
            var missingNames = new List<string>();

            for (int i = 0; i < __result.Length; i++)
            {
                var frame = __result[i];
                if (frame == null) continue;
                var ph = frame.PhraseConfiguration;
                var tv = frame.Text;
                var spRaw = ph?.SpeakerName ?? tv?.Name;
                if (Collector.Enabled)
                {
                    foreach (var nm in new[] { ph?.SpeakerName, ph?.TeamName, tv?.Name, tv?.Affiliation })
                        if (!string.IsNullOrEmpty(nm) && Collector.LooksEnglish(nm) && ReferenceEquals(TranslateNameWithTags(store, nm), nm))
                            missingNames.Add(nm);
                }

                // Always translate speaker & team names on BOTH PhraseConfiguration and TextViewModel
                if (ph != null)
                {
                    if (!string.IsNullOrEmpty(ph.SpeakerName))
                    {
                        var spRu = TranslateNameWithTags(store, ph.SpeakerName);
                        if (!ReferenceEquals(spRu, ph.SpeakerName)) ph.SpeakerName = spRu;
                        if (!string.IsNullOrEmpty(ph.DisplaySpeakerName))
                            ph.DisplaySpeakerName = ResolveUserName(__instance, spRu);
                    }
                    if (!string.IsNullOrEmpty(ph.TeamName))
                    {
                        var tmRu = TranslateNameWithTags(store, ph.TeamName);
                        if (!ReferenceEquals(tmRu, ph.TeamName)) ph.TeamName = tmRu;
                        if (!string.IsNullOrEmpty(ph.DisplayTeamName))
                            ph.DisplayTeamName = ResolveUserName(__instance, tmRu);
                    }
                }
                if (tv != null)
                {
                    if (!string.IsNullOrEmpty(tv.Name))
                    {
                        var nRu = TranslateNameWithTags(store, tv.Name);
                        if (!ReferenceEquals(nRu, tv.Name)) tv.Name = nRu;
                    }
                    if (!string.IsNullOrEmpty(tv.Affiliation))
                    {
                        var aRu = TranslateNameWithTags(store, tv.Affiliation);
                        if (!ReferenceEquals(aRu, tv.Affiliation)) tv.Affiliation = aRu;
                    }
                }

                // Translate branching dialogue choices if present
                var choice = frame.Choice;
                if (choice?.Selections != null)
                {
                    for (int c = 0; c < choice.Selections.Length; c++)
                    {
                        var sel = choice.Selections[c];
                        if (sel == null || string.IsNullOrEmpty(sel.Text)) continue;
                        var cRu = store.TranslateStory(sel.Text);
                        if (!ReferenceEquals(cRu, sel.Text))
                            sel.Text = ResolveUserName(__instance, ScenarioPatches.FormatLine(cRu));
                    }
                }

                var t = ph?.Text;
                if (string.IsNullOrEmpty(t)) t = tv?.Sentence?.Text;
                if (!string.IsNullOrEmpty(t))
                {
                    frames.Add(frame);
                    phrases.Add(ph);
                    rawTexts.Add(t);
                    speakers.Add(spRaw);
                }
            }

            if (rawTexts.Count == 0) return;

            var aligned = store.AlignScene(rawTexts, out int anchors, out int gapFilled, out int delta);
            int applied = 0;
            int updatedViewModels = 0;
            int missed = 0;
            var outRu = new string[frames.Count];

            for (int i = 0; i < frames.Count; i++)
            {
                var ru = aligned[i];
                if (string.IsNullOrEmpty(ru))
                {
                    var fb = store.TranslateStory(rawTexts[i]);
                    if (!ReferenceEquals(fb, rawTexts[i]))
                        ru = fb;
                }
                if (string.IsNullOrEmpty(ru)) ru = store.TranslateShort(rawTexts[i]);
                if (string.IsNullOrEmpty(ru))
                {
                    var t = rawTexts[i];
                    if (!string.IsNullOrEmpty(t) && Regex.IsMatch(t, "[A-Za-z]{3}"))
                    {
                        missed++;
                        if (missed <= 60) Plugin.Logger.LogInfo($"UNTRANSLATED[{i}/{rawTexts.Count}]: {t.Replace("\n", " ")}");
                    }
                    continue;
                }

                outRu[i] = ru;
                var formatted = ScenarioPatches.FormatLine(ru);
                var resolved = ResolveUserName(__instance, formatted);

                var ph = phrases[i];
                if (ph != null)
                {
                    ph.Text = formatted;
                    ph.DisplayText = resolved;
                }

                var sent = frames[i].Text?.Sentence;
                if (sent != null)
                {
                    sent.Text = resolved;
                    sent.ContainsRuby = false;
                    updatedViewModels++;
                }

                applied++;
            }

            Plugin.Logger.LogInfo(
                $"ScenarioAlign: aligned {applied}/{rawTexts.Count} lines, untranslated={missed} (vm={updatedViewModels}, anchors={anchors}, gapFilled={gapFilled}, delta={delta})");
            Diag.Mark("GenerateFrames postfix done");
            if (Collector.Enabled && (missed > 0 || missingNames.Count > 0))
                Collector.RecordScene(rawTexts, outRu, speakers, missingNames, anchors, gapFilled, delta);
        }
        catch (Exception e)
        {
            Plugin.Logger.LogError($"ScenarioScenePatches error: {e}");
        }
    }
}

[HarmonyPatch(typeof(ScenarioTextComponent))]
static class ScenarioTextComponentPatches
{
    static string TranslateNameWithTags(RuStore store, string s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        var direct = store.TranslateName(s);
        if (!ReferenceEquals(direct, s)) return direct;
        if (s[0] == '<' && s[^1] == '>')
        {
            int gt = s.IndexOf('>');
            int lt = s.LastIndexOf('<');
            if (gt > 0 && lt > gt + 1)
            {
                var inner = s.Substring(gt + 1, lt - gt - 1);
                var tr = store.TranslateName(inner);
                if (!ReferenceEquals(tr, inner))
                    return s.Substring(0, gt + 1) + tr + s.Substring(lt);
            }
        }
        return s;
    }

    [HarmonyPrefix]
    [HarmonyPatch(nameof(ScenarioTextComponent.Apply))]
    static void BeforeApply(ScenarioController.TextViewModel __0)
    {
        var t0 = Diag.Start();
        try
        {
            var model = __0;
            Diag.Mark("Apply " + Diag.Short(model?.Sentence?.Text));
            if (model == null) return;
            var store = Plugin.Store;
            if (!string.IsNullOrEmpty(model.Name))
            {
                var nRu = UserNameResolver.Resolve(TranslateNameWithTags(store, model.Name));
                if (!ReferenceEquals(nRu, model.Name)) model.Name = nRu;
            }
            if (!string.IsNullOrEmpty(model.Affiliation))
            {
                var aRu = UserNameResolver.Resolve(TranslateNameWithTags(store, model.Affiliation));
                if (!ReferenceEquals(aRu, model.Affiliation)) model.Affiliation = aRu;
            }
            if (model.Sentence != null && !string.IsNullOrEmpty(model.Sentence.Text))
            {
                var cur = model.Sentence.Text;
                var ru = store.TranslateStory(cur);
                var next = !ReferenceEquals(ru, cur)
                    ? ScenarioPatches.FormatLine(ru)
                    : (RuStore.HasCyrillic(cur) ? ScenarioPatches.FormatLine(cur) : cur);
                next = UserNameResolver.Resolve(next);
                if (next != cur)
                {
                    model.Sentence.Text = next;
                    model.Sentence.ContainsRuby = false;
                }
            }
            Diag.End("Scenario.Apply", t0);
        }
        catch (Exception e)
        {
            Plugin.Logger.LogError($"ScenarioTextComponent.Apply patch error: {e}");
        }
    }

    [HarmonyPrefix]
    [HarmonyPatch(nameof(ScenarioTextComponent.ApplySentence))]
    static void BeforeApplySentence(ScenarioTextComponent.SentenceViewModel __0)
    {
        var t0 = Diag.Start();
        try
        {
            Diag.Mark("ApplySentence " + Diag.Short(__0?.Text));
            var model = __0;
            if (model == null || string.IsNullOrEmpty(model.Text)) return;
            var cur = model.Text;
            var ru = Plugin.Store.TranslateStory(cur);
            var next = !ReferenceEquals(ru, cur)
                ? ScenarioPatches.FormatLine(ru)
                : (RuStore.HasCyrillic(cur) ? ScenarioPatches.FormatLine(cur) : cur);
            next = UserNameResolver.Resolve(next);
            if (next != cur)
            {
                model.Text = next;
                model.ContainsRuby = false;
            }
            Diag.End("Scenario.ApplySentence", t0);
        }
        catch (Exception e)
        {
            Plugin.Logger.LogError($"ScenarioTextComponent.ApplySentence patch error: {e}");
        }
    }
}

[HarmonyPatch(typeof(ScenarioPhraseConfiguration), nameof(ScenarioPhraseConfiguration.ConvertStringToDisplay))]
static class ScenarioPatches
{
    [HarmonyPrefix]
    static void BeforeDisplay(ScenarioPhraseConfiguration __instance)
    {
        if (ScenarioScenePatches.InGenerateFrames) return;
        var t0 = Diag.Start();
        try
        {
            var store = Plugin.Store;
            store.ReloadIfChanged();

            var text = __instance.Text;
            if (!string.IsNullOrEmpty(text))
            {
                var ru = store.TranslateStory(text);
                if (!ReferenceEquals(ru, text))
                    __instance.Text = FormatLine(ru);
            }

            var speaker = __instance.SpeakerName;
            var speakerRu = store.TranslateName(speaker);
            if (!ReferenceEquals(speaker, speakerRu))
                __instance.SpeakerName = speakerRu;

            var team = __instance.TeamName;
            var teamRu = store.TranslateName(team);
            if (!ReferenceEquals(team, teamRu))
                __instance.TeamName = teamRu;
            Diag.End("Phrase.ConvertStringToDisplay", t0, text);
        }
        catch (Exception e)
        {
            Plugin.Logger.LogError(e);
        }
    }

    internal static string FormatLine(string ru) =>
        RuTypography.FormatScenarioLine(ru, Plugin.LineBreaks.Value == LineBreakMode.Strip);
}

[HarmonyPatch(typeof(ScenarioService), nameof(ScenarioService.ReplaceUsernamePlaceholder))]
static class ScenarioServicePatches
{
    [HarmonyPrefix]
    static void BeforeReplace(ScenarioService __instance, ref string text)
    {
        if (UserNameResolver.InInternalProbe) return;
        UserNameResolver.CaptureService(__instance.Cast<IScenarioService>());
        if (ScenarioScenePatches.InGenerateFrames) return;
        try
        {
            if (string.IsNullOrEmpty(text)) return;
            var store = Plugin.Store;
            store.ReloadIfChanged();
            var ru = store.TranslateStory(text);
            if (!ReferenceEquals(ru, text))
                text = ScenarioPatches.FormatLine(ru);
        }
        catch (Exception e)
        {
            Plugin.Logger.LogError(e);
        }
    }
}
