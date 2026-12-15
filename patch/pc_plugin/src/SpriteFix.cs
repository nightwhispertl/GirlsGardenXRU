using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace GGXRuPatch;

/// <summary>
/// Data-driven in-memory sprite/texture replacer.
/// Loads every *.png in BepInEx/plugins/GGXRuPatch/sprites/ on demand with HideFlags.HideAndDontSave
/// and replaces matching UI Images & RawImages (including unnamed DirectCache 576x912 & 540x260
/// banners via fast 4x4 RGB fingerprint matching in dc_signatures.json) without touching game files.
/// </summary>
public static class SpriteFix
{
    sealed class DcSig
    {
        public string Key;
        public int W;
        public int H;
        public byte[] Rgb; // 16 * 3 = 48 bytes (top-to-bottom 4x4 RGB)
    }

    static string spriteDir;
    static readonly Dictionary<string, (Texture2D Tex, Sprite Spr)> byKey = new(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<int, string> dcMatchCache = new();
    static readonly List<DcSig> dcSigs = new();
    static readonly HashSet<(int W, int H)> dcDims = new();
    static bool initialized;

    public static void Init(string pluginDir)
    {
        spriteDir = Path.Combine(pluginDir, "sprites");
        initialized = false;
    }

    static void EnsureLoaded()
    {
        if (string.IsNullOrEmpty(spriteDir) || !Directory.Exists(spriteDir)) return;

        if (initialized && byKey.Count > 0)
        {
            bool anyDead = false;
            foreach (var kv in byKey)
            {
                if (kv.Value.Tex == null || kv.Value.Spr == null) { anyDead = true; break; }
            }
            if (!anyDead) return;
        }

        initialized = true;
        byKey.Clear();
        dcSigs.Clear();
        dcDims.Clear();

        foreach (var path in Directory.GetFiles(spriteDir, "*.png"))
        {
            var key = Path.GetFileNameWithoutExtension(path);
            if (string.IsNullOrEmpty(key)) continue;
            try
            {
                var bytes = File.ReadAllBytes(path);
                var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                tex.name = "ru_" + key;
                tex.hideFlags = HideFlags.HideAndDontSave;
                if (!ImageConversion.LoadImage(tex, bytes, false)) continue;
                UnityEngine.Object.DontDestroyOnLoad(tex);

                var spr = Sprite.Create(tex, new Rect(0, 0, tex.width, tex.height), new Vector2(0.5f, 0.5f), 100f);
                spr.name = "ru_" + key;
                spr.hideFlags = HideFlags.HideAndDontSave;
                UnityEngine.Object.DontDestroyOnLoad(spr);

                byKey[key] = (tex, spr);
            }
            catch (Exception e)
            {
                Plugin.Logger.LogError($"SpriteFix failed loading {path}: {e}");
            }
        }

        // Load DirectCache 4x4 RGB banner signatures (for unnamed 540x260 mission/gacha/shop/news banners)
        var sigPath = Path.Combine(spriteDir, "dc_signatures.json");
        if (File.Exists(sigPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(sigPath));
                foreach (var el in doc.RootElement.EnumerateArray())
                {
                    var key = el.GetProperty("key").GetString();
                    int w = el.GetProperty("w").GetInt32();
                    int h = el.GetProperty("h").GetInt32();
                    var arr = el.GetProperty("rgb");
                    var rgb = new byte[48];
                    int i = 0;
                    foreach (var b in arr.EnumerateArray())
                        if (i < 48) rgb[i++] = (byte)b.GetInt32();
                    if (i == 48 && !string.IsNullOrEmpty(key) && byKey.ContainsKey(key))
                    {
                        dcSigs.Add(new DcSig { Key = key, W = w, H = h, Rgb = rgb });
                        dcDims.Add((w, h));
                    }
                }
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning($"SpriteFix failed loading dc_signatures.json: {e.Message}");
            }
        }

        Plugin.Logger.LogInfo($"SpriteFix: loaded {byKey.Count} Russian UI sprite(s) + {dcSigs.Count} DirectCache sig(s) from {spriteDir}");
    }

    static bool TryResolve(string rawName, out (Texture2D Tex, Sprite Spr) entry)
    {
        entry = default;
        if (string.IsNullOrEmpty(rawName) || rawName.StartsWith("ru_", StringComparison.Ordinal))
            return false;

        EnsureLoaded();
        if (byKey.Count == 0) return false;

        if (byKey.TryGetValue(rawName, out entry)) return true;

        var n = rawName;
        if (n.EndsWith("(Clone)", StringComparison.OrdinalIgnoreCase))
            n = n.Substring(0, n.Length - 7).Trim();
        if (n.EndsWith("_0", StringComparison.Ordinal))
            n = n.Substring(0, n.Length - 2);
        if (byKey.TryGetValue(n, out entry)) return true;

        if (n.EndsWith("_en", StringComparison.OrdinalIgnoreCase))
        {
            var baseN = n.Substring(0, n.Length - 3);
            if (byKey.TryGetValue(baseN, out entry)) return true;
        }

        if (n.IndexOf("logo", StringComparison.OrdinalIgnoreCase) < 0 &&
            n.IndexOf("mark", StringComparison.OrdinalIgnoreCase) < 0 &&
            n.IndexOf("weak", StringComparison.OrdinalIgnoreCase) < 0 &&
            n.IndexOf("week", StringComparison.OrdinalIgnoreCase) < 0 &&
            n.IndexOf("_bg", StringComparison.OrdinalIgnoreCase) < 0 &&
            (n.IndexOf("start_caution", StringComparison.OrdinalIgnoreCase) >= 0
             || n.IndexOf("game_caution", StringComparison.OrdinalIgnoreCase) >= 0
             || n.IndexOf("caution_rated", StringComparison.OrdinalIgnoreCase) >= 0
             || n.IndexOf("disclaimer", StringComparison.OrdinalIgnoreCase) >= 0
             || n.Equals("caution", StringComparison.OrdinalIgnoreCase)
             || n.Equals("caution_en", StringComparison.OrdinalIgnoreCase)))
        {
            if (byKey.TryGetValue("img_game_caution", out entry)) return true;
        }

        return false;
    }

    static bool IsInsideMissionUi(Transform tr)
    {
        for (var t = tr; t != null; t = t.parent)
        {
            var n = t.name ?? "";
            if (n.IndexOf("SevenDays", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("Gradual", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("Mission", StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Box-averages a texture into a 4x4 sRGB grid by blitting to 32x16 first and averaging
    /// each 8x4 block on CPU — eliminates single-tap GPU point-sampling aliasing so it matches
    /// PIL's 4x4 box thumbnail within ~3/255!
    /// </summary>
    static Color32[] Sample4x4(Texture tex)
    {
        const int sw = 32, sh = 16;
        var rt = RenderTexture.GetTemporary(sw, sh, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
        var prev = RenderTexture.active;
        Graphics.Blit(tex, rt);
        RenderTexture.active = rt;
        var tmp = new Texture2D(sw, sh, TextureFormat.RGBA32, false);
        tmp.ReadPixels(new Rect(0, 0, sw, sh), 0, 0);
        tmp.Apply(false, false);
        RenderTexture.active = prev;
        RenderTexture.ReleaseTemporary(rt);
        var src = tmp.GetPixels32();
        UnityEngine.Object.Destroy(tmp);

        var out4 = new Color32[16];
        for (int by = 0; by < 4; by++)
        {
            for (int bx = 0; bx < 4; bx++)
            {
                int r = 0, g = 0, b = 0, a = 0;
                for (int dy = 0; dy < 4; dy++)
                {
                    int rowOff = (by * 4 + dy) * sw + bx * 8;
                    for (int dx = 0; dx < 8; dx++)
                    {
                        var p = src[rowOff + dx];
                        r += p.r; g += p.g; b += p.b; a += p.a;
                    }
                }
                out4[by * 4 + bx] = new Color32((byte)(r / 32), (byte)(g / 32), (byte)(b / 32), (byte)(a / 32));
            }
        }
        return out4;
    }

    static string MatchDirectCacheTexture(Texture tex, Transform host)
    {
        if (tex == null) return null;
        var n = tex.name ?? "";
        if (n.StartsWith("ru_", StringComparison.Ordinal)) return null;

        int w = tex.width, h = tex.height;
        bool is7DayVert = (w == 576 && h == 912);
        bool isSigDim = dcDims.Contains((w, h));
        if (!is7DayVert && !isSigDim) return null;

        var id = tex.GetInstanceID();
        if (dcMatchCache.TryGetValue(id, out var cached)) return cached;

        string key = null;
        try
        {
            if (is7DayVert)
            {
                if (host != null && !IsInsideMissionUi(host)) return null;
                var px = Sample4x4(tex);
                float sumRB = 0f;
                int cnt = 0;
                for (int i = 0; i < px.Length; i++)
                {
                    if (px[i].a < 16) continue;
                    sumRB += (px[i].r - px[i].b);
                    cnt++;
                }
                float avgRB = cnt > 0 ? sumRB / cnt : 0f;
                key = avgRB > -43f ? "7day_bootcamp" : "7day_beginner";
                Plugin.Logger.LogInfo($"SpriteFix: classified 576x912 7-Day banner avgRB={avgRB:F1} -> {key}");
            }
            else if (isSigDim)
            {
                var px = Sample4x4(tex);
                // Compare against raw, sRGB->Linear, and Linear->sRGB (Unity Linear color space shifts Blit values!)
                float bestDiff = 999f;
                string bestKey = null;
                foreach (var sig in dcSigs)
                {
                    if (sig.W != w || sig.H != h) continue;
                    float dRawN = 0f, dRawF = 0f, dLinN = 0f, dLinF = 0f, dGamN = 0f, dGamF = 0f;
                    for (int y = 0; y < 4; y++)
                    {
                        for (int x = 0; x < 4; x++)
                        {
                            int sIdx = (y * 4 + x) * 3;
                            var pN = px[y * 4 + x];
                            var pF = px[(3 - y) * 4 + x];
                            for (int c = 0; c < 3; c++)
                            {
                                byte sv = sig.Rgb[sIdx + c];
                                byte vn = c == 0 ? pN.r : (c == 1 ? pN.g : pN.b);
                                byte vf = c == 0 ? pF.r : (c == 1 ? pF.g : pF.b);
                                float sLin = Mathf.Pow(sv / 255f, 2.2f) * 255f;
                                float sGam = Mathf.Pow(sv / 255f, 1f / 2.2f) * 255f;
                                dRawN += Math.Abs(vn - sv);
                                dRawF += Math.Abs(vf - sv);
                                dLinN += Math.Abs(vn - sLin);
                                dLinF += Math.Abs(vf - sLin);
                                dGamN += Math.Abs(vn - sGam);
                                dGamF += Math.Abs(vf - sGam);
                            }
                        }
                    }
                    float d = Math.Min(Math.Min(dRawN, dRawF), Math.Min(Math.Min(dLinN, dLinF), Math.Min(dGamN, dGamF))) / 48f;
                    if (d < bestDiff)
                    {
                        bestDiff = d;
                        bestKey = sig.Key;
                    }
                }
                if (bestKey != null && bestDiff < 18f /* true matches 6..16, other event banners 20..31 */)
                {
                    key = bestKey;
                    Plugin.Logger.LogInfo($"SpriteFix: matched {w}x{h} DirectCache banner -> {key} (diff={bestDiff:F1})");
                }
                else
                {
                    Plugin.Logger.LogInfo($"SpriteFix: unmatched {w}x{h} tex '{n}' closest={bestKey} diff={bestDiff:F1}");
                }
            }
        }
        catch (Exception e)
        {
            Plugin.Logger.LogWarning($"SpriteFix MatchDirectCacheTexture failed: {e.Message}");
        }

        dcMatchCache[id] = key;
        return key;
    }

    // instance id -> replacement (null = none). Only host-independent, stable answers are cached,
    // so the periodic scan costs one dictionary lookup per Image instead of 2-3 name marshals.
    static readonly Dictionary<int, Sprite> spriteCache = new();
    static readonly Dictionary<int, Texture> texCache = new();

    static bool IsVolatile(Texture tex, string texName)
    {
        // unnamed = downloaded at runtime (may still be a placeholder); 576x912 = host-dependent 7-day banner
        if (string.IsNullOrEmpty(texName)) return true;
        return tex != null && tex.width == 576 && tex.height == 912;
    }

    internal static bool TryCached(Sprite orig, out Sprite rep) => spriteCache.TryGetValue(orig.GetInstanceID(), out rep);

    internal static Sprite MatchSprite(Sprite orig, Transform host = null)
    {
        if (orig == null) return null;
        var id = orig.GetInstanceID();
        if (spriteCache.TryGetValue(id, out var cached)) return cached;
        Sprite result = null;
        bool cacheable = true;
        var sname = orig.name;
        if (TryResolve(sname, out var e)) result = e.Spr;
        else
        {
            var tex = orig.texture;
            if (tex != null)
            {
                var tname = tex.name;
                if (TryResolve(tname, out e)) result = e.Spr;
                else
                {
                    if (string.IsNullOrEmpty(sname) && IsVolatile(tex, tname)) cacheable = false;
                    else if (tex.width == 576 && tex.height == 912) cacheable = false;
                    EnsureLoaded();
                    var k = MatchDirectCacheTexture(tex, host);
                    if (k != null && byKey.TryGetValue(k, out e)) result = e.Spr;
                }
            }
        }
        if (cacheable)
        {
            if (spriteCache.Count > 50000) spriteCache.Clear();
            spriteCache[id] = result;
        }
        return result;
    }

    internal static Texture MatchTexture(Texture orig, Transform host = null)
    {
        if (orig == null) return null;
        var id = orig.GetInstanceID();
        if (texCache.TryGetValue(id, out var cached)) return cached;
        Texture result = null;
        var tname = orig.name;
        bool cacheable = true;
        if (TryResolve(tname, out var e)) result = e.Tex;
        else
        {
            cacheable = !IsVolatile(orig, tname);
            EnsureLoaded();
            var k = MatchDirectCacheTexture(orig, host);
            if (k != null && byKey.TryGetValue(k, out e)) result = e.Tex;
        }
        if (cacheable)
        {
            if (texCache.Count > 50000) texCache.Clear();
            texCache[id] = result;
        }
        return result;
    }
}

public class SpriteFixRunner : MonoBehaviour
{
    public SpriteFixRunner(IntPtr ptr) : base(ptr) { }

    float nextAt;

    void Update()
    {
        if (Time.unscaledTime < nextAt) return;
        nextAt = Time.unscaledTime + (Time.unscaledTime < 20f ? 0.5f : 2.5f); // hooks do the real work; this is a safety net
        var t0 = Diag.Start();
        try
        {
            foreach (var img in UnityEngine.Object.FindObjectsByType<Image>(FindObjectsSortMode.None))
            {
                if (img == null) continue;
                var spr = img.sprite;
                if (spr == null) continue;
                var rep = SpriteFix.TryCached(spr, out var hit) ? hit : SpriteFix.MatchSprite(spr, img.transform);
                if (rep != null && rep != spr)
                    img.sprite = rep;
            }
            foreach (var raw in UnityEngine.Object.FindObjectsByType<RawImage>(FindObjectsSortMode.None))
            {
                if (raw == null) continue;
                var tex = raw.texture;
                if (tex == null) continue;
                var rep = SpriteFix.MatchTexture(tex, raw.transform);
                if (rep != null && rep != tex)
                    raw.texture = rep;
            }
            Diag.End("SpriteFix.Tick", t0);
        }
        catch (Exception e)
        {
            Plugin.Logger.LogError($"SpriteFixRunner error: {e}");
            nextAt += 30f;
        }
    }
}

[HarmonyPatch]
static class SpriteFixPatches
{
    [HarmonyPatch(typeof(Image), nameof(Image.sprite), MethodType.Setter)]
    [HarmonyPrefix]
    static void SetImageSprite(Image __instance, ref Sprite value)
    {
        try
        {
            var rep = SpriteFix.MatchSprite(value, __instance != null ? __instance.transform : null);
            if (rep != null) value = rep;
        }
        catch { }
    }

    [HarmonyPatch(typeof(RawImage), nameof(RawImage.texture), MethodType.Setter)]
    [HarmonyPrefix]
    static void SetRawTexture(RawImage __instance, ref Texture value)
    {
        var t0 = Diag.Start();
        try
        {
            if (Diag.On && value != null) Diag.Mark($"RawImage.texture {value.name} {value.width}x{value.height} {value.GetType().Name}");
            var rep = SpriteFix.MatchTexture(value, __instance != null ? __instance.transform : null);
            if (rep != null) value = rep;
            Diag.End("RawImage.texture", t0);
        }
        catch { }
    }
}
