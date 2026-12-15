using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Assets.Utilities;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace GGXRuPatch;

static class UiText
{
    static readonly Regex Edges = new(@"^((?:<[^>]+>|\s)*)(.*?)((?:<[^>]+>|\s)*)$", RegexOptions.Singleline | RegexOptions.Compiled);
    static readonly HashSet<int> fitted = new();

    // ---- caches (the hooks run on every set_text; keep them cheap) ----
    sealed class TextResult
    {
        public string Out;
        public bool Translated;
        public bool FromUi;
    }
    static readonly TextResult Untouched = new();
    static readonly Dictionary<string, TextResult> textCache = new();
    static int cacheRevision = -1;

    sealed class LabelInfo
    {
        public bool UserName, Private, Header, InButton, MissionCtx, HasMarquee;
        public string LastKey, LastOut;
    }
    static readonly Dictionary<int, LabelInfo> labelInfos = new();

    static bool HasLetters(string s)
    {
        foreach (var c in s)
            if (char.IsLetter(c)) return true;
        return false;
    }

    static LabelInfo GetInfo(TMP_Text label)
    {
        var id = label.GetInstanceID();
        if (labelInfos.TryGetValue(id, out var info)) return info;
        info = new LabelInfo();
        var n = label.name ?? "";
        info.UserName = n is "UserNameText" or "UserName" or "PlayerName";
        bool placeholder = n.Contains("Placeholder", StringComparison.OrdinalIgnoreCase);
        if (!placeholder && n is "UserNameText" or "UserName" or "FriendName" or "PlayerName" or "CircleName" or "TextViewText")
            info.Private = true;
        bool headerName = n.Contains("Speaker", StringComparison.OrdinalIgnoreCase)
                          || n.Contains("Team", StringComparison.OrdinalIgnoreCase)
                          || n.Contains("Group", StringComparison.OrdinalIgnoreCase)
                          || n.Equals("NameText", StringComparison.OrdinalIgnoreCase)
                          || n.Equals("Name", StringComparison.OrdinalIgnoreCase);
        bool missionDecided = false;
        for (var t = label.transform; t != null; t = t.parent)
        {
            var tn = t.name ?? "";
            if (!placeholder && (tn.Contains("InputField") || tn.Contains("Chat"))) info.Private = true;
            if (headerName && (tn.Contains("Scenario", StringComparison.OrdinalIgnoreCase) || tn.Contains("Adv", StringComparison.OrdinalIgnoreCase)))
                info.Header = true;
            if (!missionDecided)
            {
                if (tn.Contains("Popup", StringComparison.OrdinalIgnoreCase) || tn.Contains("Dialog", StringComparison.OrdinalIgnoreCase))
                    missionDecided = true;
                else if (tn.Contains("Mission", StringComparison.OrdinalIgnoreCase))
                {
                    info.MissionCtx = true;
                    missionDecided = true;
                }
            }
        }
        info.InButton = label.GetComponentInParent<Button>() != null;
        try
        {
            var mq = label.GetComponent<TextMarquee>();
            if (mq != null)
            {
                info.HasMarquee = true;
                if (!mq.enabled) mq.enabled = true; // the game's own scrolling for long lines
            }
        }
        catch { }
        if (info.Header && label.verticalAlignment != VerticalAlignmentOptions.Bottom)
            label.verticalAlignment = VerticalAlignmentOptions.Bottom;
        if (labelInfos.Count > 20000) labelInfos.Clear();
        labelInfos[id] = info;
        return info;
    }

    static bool IsMissionRow(LabelInfo info, TMP_Text label, string text)
    {
        if (!info.MissionCtx || info.InButton || string.IsNullOrEmpty(text) || text.Length <= 20) return false;
        var rt = label.rectTransform;
        return rt == null || rt.rect.height <= 88f;
    }

    static bool IsCompactButton(LabelInfo info, string ru, bool fromUi)
    {
        if (string.IsNullOrEmpty(ru) || ru.Length > 32) return false;
        if (fromUi && ru.Contains('\n')) return true;
        return info.InButton;
    }

    static TextResult TextFor(string raw)
    {
        var store = Plugin.Store;
        if (cacheRevision != store.Revision)
        {
            cacheRevision = store.Revision;
            textCache.Clear();
        }
        if (textCache.TryGetValue(raw, out var r)) return r;
        r = ComputeText(store, raw);
        if (textCache.Count > 30000) textCache.Clear();
        textCache[raw] = r;
        return r;
    }

    /// <summary>
    /// Cached fast path used by the Harmony hooks. Everything that depends only on the string is memoized,
    /// everything that depends on the label is computed once per label (GetInfo) and re-styled only when
    /// the label receives a different text.
    /// </summary>
    internal static string TranslateFast(string raw, TMP_Text label)
    {
        if (label != null) FontFixRunner.EnsurePatchedFast(label);
        if (string.IsNullOrEmpty(raw)) return raw;
        if (!HasLetters(raw) && raw.IndexOf('%') < 0) return raw;
        if (RuStore.IsMultiplier(raw)) return raw; // x2 / x3 battle speed & target multipliers

        LabelInfo info = null;
        if (label != null)
        {
            info = GetInfo(label);
            if (info.UserName) UserNameResolver.CaptureFromLabel(raw);
            if (info.Private && raw != "Stamp sent") return raw;
            // TextMarquee re-writes the (already Russian) text doubled for looping: leave it exactly as is,
            // otherwise every rewrite looks like a new text to the marquee and it never scrolls.
            if (info.HasMarquee && RuStore.HasCyrillic(raw)) return raw;
        }

        var r = TextFor(raw);
        var outText = ReferenceEquals(r, Untouched) ? raw : r.Out;
        if (outText.IndexOf("%username", StringComparison.OrdinalIgnoreCase) >= 0)
            outText = UserNameResolver.Resolve(outText);
        if (info != null && (!ReferenceEquals(r, Untouched) || info.MissionCtx))
            outText = Style(info, label, raw, r, outText);
        return outText;
    }

    static string Style(LabelInfo info, TMP_Text label, string raw, TextResult r, string outText)
    {
        if (info.LastKey == outText) return info.LastOut;
        var key = outText;
        if (info.HasMarquee)
        {
            // keep the original font size; the marquee scrolls long text inside the field
            info.LastKey = key;
            info.LastOut = outText;
            return outText;
        }
        try
        {
            if (!r.Translated)
            {
                if (IsMissionRow(info, label, outText)) FitMissionRow(label);
            }
            else
            {
                if (IsSmartDevice(outText))
                {
                    label.textWrappingMode = TextWrappingModes.NoWrap;
                    label.overflowMode = TextOverflowModes.Overflow;
                    label.fontSizeMax = label.enableAutoSizing ? label.fontSizeMax : label.fontSize;
                    label.fontSizeMin = 8f;
                    label.enableAutoSizing = true;
                }
                else if (IsMissionRow(info, label, outText))
                {
                    FitMissionRow(label);
                }
                else if (IsCompactButton(info, outText, r.FromUi))
                {
                    var rt = label.rectTransform;
                    if (rt != null && rt.rect.height > 0f && rt.rect.width >= rt.rect.height * 3.2f
                        && (outText == "Профиль\nученицы" || outText == "Базовые\nхар-ки" || outText == "Базовые\nхар\u2011ки"))
                    {
                        outText = outText.Replace("\n", " ");
                        label.textWrappingMode = TextWrappingModes.NoWrap;
                    }
                    else
                    {
                        label.lineSpacing = -72f;
                    }
                }
                FitIfNeeded(label, raw, outText, r.FromUi);
            }
        }
        catch (Exception e)
        {
            Plugin.Logger.LogError(e);
        }
        info.LastKey = key;
        info.LastOut = outText;
        return outText;
    }

    static TextResult ComputeText(RuStore store, string raw)
    {
        var norm = RuStore.Normalize(raw);
        bool fromUi = false;
        string ru = Lookup(store, raw, out fromUi) ?? (norm != raw ? Lookup(store, norm, out fromUi) : null);
        if (ru == null)
        {
            ru = store.TranslateUiFormat(norm);
            if (ru != null) fromUi = true;
        }
        if (ru == null && (raw.IndexOf('<') >= 0 || char.IsWhiteSpace(raw[0]) || char.IsWhiteSpace(raw[^1])))
        {
            var m = Edges.Match(norm);
            if (m.Success && m.Groups[2].Length > 0 && (m.Groups[1].Length > 0 || m.Groups[3].Length > 0))
            {
                var innerRu = Lookup(store, m.Groups[2].Value, out fromUi);
                if (innerRu != null)
                    ru = m.Groups[1].Value + innerRu + m.Groups[3].Value;
            }
        }
        if (ru == null && raw.IndexOf('\n') >= 0)
        {
            var parts = norm.Split('\n');
            bool anyChanged = false;
            for (int i = 0; i < parts.Length; i++)
            {
                var line = parts[i];
                if (string.IsNullOrWhiteSpace(line)) continue;
                var lineRu = Lookup(store, line, out var lineUi) ?? store.TranslateUiFormat(line);
                if (lineRu == null && (line.IndexOf('<') >= 0 || char.IsWhiteSpace(line[0]) || char.IsWhiteSpace(line[^1])))
                {
                    var m = Edges.Match(line);
                    if (m.Success && m.Groups[2].Length > 0 && (m.Groups[1].Length > 0 || m.Groups[3].Length > 0))
                    {
                        var inner = Lookup(store, m.Groups[2].Value, out lineUi) ?? store.TranslateUiFormat(m.Groups[2].Value);
                        if (inner != null)
                            lineRu = m.Groups[1].Value + inner + m.Groups[3].Value;
                    }
                }
                if (lineRu != null && lineRu != line)
                {
                    parts[i] = lineRu;
                    anyChanged = true;
                    if (lineUi) fromUi = true;
                }
            }
            if (anyChanged)
                ru = string.Join("\n", parts);
        }
        if (ru != null && ru != raw)
            return new TextResult { Out = RuTypography.ReflowUiProseAndProtect(ru), Translated = true, FromUi = fromUi };
        if (RuStore.HasCyrillic(raw))
        {
            var re = RuTypography.ReflowUiProseAndProtect(raw);
            return re == raw ? Untouched : new TextResult { Out = re };
        }
        return Untouched;
    }

    static bool IsPrivateLabel(TMP_Text label)
    {
        if (label == null) return false;
        var n = label.name ?? "";
        // Still allow translating InputField placeholders like "Search" -> "Поиск"!
        if (n.Contains("Placeholder", StringComparison.OrdinalIgnoreCase))
            return false;
        if (n is "UserNameText" or "UserName" or "FriendName" or "PlayerName" or "CircleName" or "TextViewText")
            return true;
        for (var t = label.transform; t != null; t = t.parent)
            if (t.name.Contains("InputField") || t.name.Contains("Chat"))
                return true;
        return false;
    }

    static bool IsCompactButtonLabel(TMP_Text label, string ru, bool fromUi)
    {
        if (label == null || string.IsNullOrEmpty(ru) || ru.Length > 32) return false;
        if (fromUi && ru.Contains('\n')) return true;
        return label.GetComponentInParent<Button>() != null;
    }

    static bool IsScenarioNameHeader(TMP_Text label)
    {
        if (label == null) return false;
        var n = label.name ?? "";
        if (!(n.Contains("Speaker", StringComparison.OrdinalIgnoreCase)
              || n.Contains("Team", StringComparison.OrdinalIgnoreCase)
              || n.Contains("Group", StringComparison.OrdinalIgnoreCase)
              || n.Equals("NameText", StringComparison.OrdinalIgnoreCase)
              || n.Equals("Name", StringComparison.OrdinalIgnoreCase)))
            return false;
        for (var t = label.transform; t != null; t = t.parent)
            if (t.name.Contains("Scenario", StringComparison.OrdinalIgnoreCase) || t.name.Contains("Adv", StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    static bool IsSmartDevice(string s) =>
        s == "Смарт-девайс" || s == "Смарт\u2011девайс";

    internal static void EnsureFontAndHeader(TMP_Text label)
    {
        if (label == null) return;
        if (label.font != null && FontFixRunner.EnsurePatched(label.font))
        {
            try { label.ForceMeshUpdate(true, true); } catch { }
        }
        // Keep "Смарт-девайс" always on 1 clean line
        if (IsSmartDevice(label.text))
        {
            label.textWrappingMode = TextWrappingModes.NoWrap;
            if (!label.enableAutoSizing)
            {
                label.fontSizeMax = label.fontSize;
                label.fontSizeMin = 10f;
                label.enableAutoSizing = true;
            }
        }
        // Align speaker name and team tag on the same bottom baseline in scenario dialogue
        if (IsScenarioNameHeader(label))
        {
            if (label.verticalAlignment != VerticalAlignmentOptions.Bottom)
                label.verticalAlignment = VerticalAlignmentOptions.Bottom;
        }
    }

    static bool IsMissionRowLabel(TMP_Text label, string text)
    {
        if (label == null || string.IsNullOrEmpty(text) || text.Length <= 20) return false;
        if (label.GetComponentInParent<Button>() != null) return false;
        var rt = label.rectTransform;
        if (rt != null && rt.rect.height > 88f) return false;
        for (var t = label.transform; t != null; t = t.parent)
        {
            var tn = t.name ?? "";
            if (tn.Contains("Popup", StringComparison.OrdinalIgnoreCase) || tn.Contains("Dialog", StringComparison.OrdinalIgnoreCase))
                return false;
            if (tn.Contains("Mission", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    internal static void FitMissionRow(TMP_Text label)
    {
        if (label == null) return;
        try
        {
            var mq = label.GetComponent<TextMarquee>();
            if (mq != null)
            {
                if (!mq.enabled) mq.enabled = true;
                return; // scrolling handles long lines; do not shrink the font
            }
        }
        catch { }
        label.textWrappingMode = TextWrappingModes.NoWrap;
        label.horizontalAlignment = HorizontalAlignmentOptions.Left;
        var maxSz = label.enableAutoSizing ? label.fontSizeMax : label.fontSize;
        if (maxSz > 10f)
        {
            label.fontSizeMax = Mathf.Min(maxSz, 26f);
            label.fontSizeMin = 10f;
            label.enableAutoSizing = true;
        }
    }

    internal static string Translate(string raw, TMP_Text label)
    {
        EnsureFontAndHeader(label);

        if (string.IsNullOrEmpty(raw)) return raw;
        if (label != null)
        {
            var ln = label.name ?? "";
            if (ln is "UserNameText" or "UserName" or "PlayerName")
                UserNameResolver.CaptureFromLabel(raw);
        }
        if (IsPrivateLabel(label) && raw != "Stamp sent") return raw;

        var store = Plugin.Store;
        var norm = RuStore.Normalize(raw);

        bool fromUi = false;
        string ru = Lookup(store, raw, out fromUi) ?? (norm != raw ? Lookup(store, norm, out fromUi) : null);
        if (ru == null)
        {
            ru = store.TranslateUiFormat(norm);
            if (ru != null) fromUi = true;
        }
        if (ru == null && (raw.IndexOf('<') >= 0 || char.IsWhiteSpace(raw[0]) || char.IsWhiteSpace(raw[^1])))
        {
            var m = Edges.Match(norm);
            if (m.Success && m.Groups[2].Length > 0 && (m.Groups[1].Length > 0 || m.Groups[3].Length > 0))
            {
                var innerRu = Lookup(store, m.Groups[2].Value, out fromUi);
                if (innerRu != null)
                    ru = m.Groups[1].Value + innerRu + m.Groups[3].Value;
            }
        }

        if (ru == null && raw.IndexOf('\n') >= 0)
        {
            var parts = norm.Split('\n');
            bool anyChanged = false;
            for (int i = 0; i < parts.Length; i++)
            {
                var line = parts[i];
                if (string.IsNullOrWhiteSpace(line)) continue;
                var lineRu = Lookup(store, line, out var lineUi) ?? store.TranslateUiFormat(line);
                if (lineRu == null && (line.IndexOf('<') >= 0 || char.IsWhiteSpace(line[0]) || char.IsWhiteSpace(line[^1])))
                {
                    var m = Edges.Match(line);
                    if (m.Success && m.Groups[2].Length > 0 && (m.Groups[1].Length > 0 || m.Groups[3].Length > 0))
                    {
                        var inner = Lookup(store, m.Groups[2].Value, out lineUi) ?? store.TranslateUiFormat(m.Groups[2].Value);
                        if (inner != null)
                            lineRu = m.Groups[1].Value + inner + m.Groups[3].Value;
                    }
                }
                if (lineRu != null && lineRu != line)
                {
                    parts[i] = lineRu;
                    anyChanged = true;
                    if (lineUi) fromUi = true;
                }
            }
            if (anyChanged)
                ru = string.Join("\n", parts);
        }

        if (ru != null && ru != raw)
        {
            ru = UserNameResolver.Resolve(ru);
            if (label != null)
            {
                if (IsSmartDevice(ru))
                {
                    label.textWrappingMode = TextWrappingModes.NoWrap;
                    label.overflowMode = TextOverflowModes.Overflow;
                    label.fontSizeMax = label.enableAutoSizing ? label.fontSizeMax : label.fontSize;
                    label.fontSizeMin = 8f;
                    label.enableAutoSizing = true;
                }
                else if (IsMissionRowLabel(label, ru))
                {
                    FitMissionRow(label);
                }
                else if (IsCompactButtonLabel(label, ru, fromUi))
                {
                    var rt = label.rectTransform;
                    // On wide top-bar page headers (e.g. "Профиль\nученицы"), collapse to 1 crisp line!
                    if (rt != null && rt.rect.height > 0f && rt.rect.width >= rt.rect.height * 3.2f
                        && (ru == "Профиль\nученицы" || ru == "Базовые\nхар-ки" || ru == "Базовые\nхар\u2011ки"))
                    {
                        ru = ru.Replace("\n", " ");
                        label.textWrappingMode = TextWrappingModes.NoWrap;
                    }
                    else
                    {
                        // FOT-RODIN has 2.0em lineHeight (56/28); -72 brings 2-line buttons to crisp ~1.28em!
                        label.lineSpacing = -72f;
                    }
                }
            }
            ru = RuTypography.ReflowUiProseAndProtect(ru);
            FitIfNeeded(label, raw, ru, fromUi);
            return ru;
        }
        var outRaw = raw.IndexOf("%username", StringComparison.OrdinalIgnoreCase) >= 0
            ? UserNameResolver.Resolve(raw)
            : raw;
        if (RuStore.HasCyrillic(outRaw))
            outRaw = RuTypography.ReflowUiProseAndProtect(outRaw);
        if (label != null && IsMissionRowLabel(label, outRaw))
            FitMissionRow(label);
        return outRaw;
    }

    static string Lookup(RuStore store, string key, out bool fromUi)
    {
        if (store.Ui.TryGetValue(key, out var v)) { fromUi = true; return v; }
        fromUi = false;
        if (store.Master.TryGetValue(key, out v)) return v;
        if (store.Names.TryGetValue(key, out v)) return v;
        return null;
    }

    static void FitIfNeeded(TMP_Text label, string orig, string ru, bool fromUi)
    {
        if (label == null || !Plugin.FitUi.Value) return;
        var id = label.GetInstanceID();
        if (!fitted.Add(id)) return;

        if (IsCompactButtonLabel(label, ru, fromUi))
            label.lineSpacing = -72f;
        else if (label.lineSpacing < 0f)
            label.lineSpacing = 0f;

        if (IsMissionRowLabel(label, ru))
        {
            FitMissionRow(label);
            return;
        }

        // Keep compact buttons/nav items on 1 clean line (e.g. Смарт-девайс, Ввести код, Скачать всё, Мощь)
        if (fromUi && !orig.Contains('\n') && !ru.Contains('\n'))
        {
            var rt = label.rectTransform;
            bool wideBox = rt != null && rt.rect.height > 0f && rt.rect.width >= rt.rect.height * 1.45f;
            if (IsSmartDevice(ru) || (wideBox && ru.Length <= 18))
                label.textWrappingMode = TextWrappingModes.NoWrap;
        }
        else if (ru.Length > 42)
        {
            // Ensure chapter synopses & descriptions wrap cleanly inside their page/panel bounds
            label.textWrappingMode = TextWrappingModes.Normal;
        }

        if (label.enableAutoSizing) return;
        var sz = label.fontSize;
        if (sz <= 10f) return;
        label.fontSizeMax = sz;
        label.fontSizeMin = Mathf.Max(8f, sz * 0.55f);
        label.enableAutoSizing = true;
    }
}

[HarmonyPatch]
static class UiTextPatches
{
    [HarmonyPatch(typeof(TMP_Text), nameof(TMP_Text.text), MethodType.Setter)]
    [HarmonyPrefix]
    static void SetTextProperty(TMP_Text __instance, ref string value)
    {
        var t0 = Diag.Start();
        try
        {
            var src = value;
            value = UiText.TranslateFast(value, __instance);
            Diag.End("TMP.text", t0, src);
        }
        catch (Exception e)
        {
            Plugin.Logger.LogError(e);
        }
    }

    [HarmonyPatch(typeof(TMP_Text), nameof(TMP_Text.SetText), typeof(string))]
    [HarmonyPrefix]
    static void SetText(TMP_Text __instance, ref string sourceText)
    {
        var t0 = Diag.Start();
        try
        {
            var src = sourceText;
            sourceText = UiText.TranslateFast(sourceText, __instance);
            Diag.End("TMP.SetText", t0, src);
        }
        catch (Exception e)
        {
            Plugin.Logger.LogError(e);
        }
    }

    [HarmonyPatch(typeof(TextMeshProUGUI), "OnEnable")]
    [HarmonyPostfix]
    static void Enabled(TextMeshProUGUI __instance)
    {
        var t0 = Diag.Start();
        try
        {
            var cur = __instance.text;
            var ru = UiText.TranslateFast(cur, __instance);
            if (!ReferenceEquals(ru, cur) && ru != cur)
                __instance.text = ru;
            Diag.End("TMP.OnEnable", t0, cur);
        }
        catch (Exception e)
        {
            Plugin.Logger.LogError(e);
        }
    }
}
