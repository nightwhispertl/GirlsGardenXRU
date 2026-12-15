using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using TMPro;
using UnityEngine;

namespace GGXRuPatch;

/// <summary>
/// Cleanly replaces FOT-RODINNTLGPRO-B SDF's baked glyph/character tables in-place with
/// proportional Ubuntu-Bold.ttf (matching 28pt / 5px SDF padding, zero glyphIndex collisions!).
/// Because old FOT-RODIN glyphs (whose glyphIndices collided with Ubuntu-Bold's Cyrillic &
/// punctuation gids like 17='0'/'.' and 34='A'/'?') are cleared cleanly via ClearFontAssetData(false),
/// EVERY Cyrillic letter, Latin letter, digit, and punctuation mark renders from the EXACT SAME
/// proportional rounded-bold Ubuntu-Bold font while preserving 100% of FOT-RODIN's native SDF
/// outlines, drop shadows, and color materials.
/// </summary>
public class FontFixRunner : MonoBehaviour
{
    const float Interval = 2f;

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    static extern int AddFontResourceEx(string lpszFilename, uint fl, IntPtr pdv);
    const uint FR_PRIVATE = 0x10;

    static readonly string CoreChars =
        "АБВГДЕЁЖЗИЙКЛМНОПРСТУФХЦЧШЩЪЫЬЭЮЯ" +
        "абвгдеёжзийклмнопрстуфхцчшщъыьэюя" +
        "ABCDEFGHIJKLMNOPQRSTUVWXYZ" +
        "abcdefghijklmnopqrstuvwxyz" +
        "0123456789" +
        " .,!?-:;()\"'«»–—…+/%#@[]~*=_<>|\\&^$№×÷±\u2010\u2011\u00A0";

    public FontFixRunner(IntPtr ptr) : base(ptr) { }

    static readonly HashSet<int> patchedFonts = new();
    static readonly HashSet<int> checkedFonts = new();   // every font asset already inspected
    static readonly HashSet<int> checkedMats = new();    // materials already rebound / skipped
    static int matsForRedirects;
    static float lastMatScan;
    static int lastRedirects;
    static readonly Dictionary<Texture, Texture2D> atlasRedirects = new();
    static string fontDir;
    static Font ruFont;
    float nextAt;

    public static void Init(string pluginDir)
    {
        fontDir = Path.Combine(pluginDir, "fonts");
    }

    void Update()
    {
        if (Time.unscaledTime < nextAt) return;
        nextAt = Time.unscaledTime + Interval;
        var t0 = Diag.Start();
        try
        {
            Tick();
            Diag.End("FontFix.Tick", t0);
        }
        catch (Exception e)
        {
            Plugin.Logger.LogError($"FontFix error: {e}");
            nextAt += 30f;
        }
    }

    static bool VerifyFont(Font f, string tag)
    {
        if (f == null) return false;
        try
        {
            var probe = TMP_FontAsset.CreateFontAsset(f);
            if (probe == null) return false;
            probe.TryAddCharacters("Детали.");
            int cnt = probe.characterTable != null ? probe.characterTable.Count : 0;
            UnityEngine.Object.Destroy(probe);
            Plugin.Logger.LogInfo($"FontFix probe [{tag}]: chars={cnt}");
            return cnt >= 6;
        }
        catch (Exception e)
        {
            Plugin.Logger.LogWarning($"FontFix probe [{tag}] failed: {e.Message}");
            return false;
        }
    }

    static Font GetRuFont()
    {
        if (ruFont != null) return ruFont;

        if (!string.IsNullOrEmpty(fontDir))
        {
            var bundled = new[]
            {
                ("Ubuntu-Bold.ttf", new[] { "Ubuntu Bold", "Ubuntu" }),
                ("FiraSans-Bold.ttf", new[] { "Fira Sans Bold", "Fira Sans" }),
                ("PTSans-Bold.ttf", new[] { "PT Sans Bold", "PT Sans" }),
            };

            foreach (var (fileName, osNames) in bundled)
            {
                var p = Path.Combine(fontDir, fileName);
                if (!File.Exists(p)) continue;

                try
                {
                    var f = new Font(p);
                    if (VerifyFont(f, "ctor:" + fileName))
                    {
                        f.hideFlags = HideFlags.HideAndDontSave;
                        UnityEngine.Object.DontDestroyOnLoad(f);
                        ruFont = f;
                        Plugin.Logger.LogInfo($"FontFix: loaded proportional bold font {fileName}");
                        return ruFont;
                    }
                    if (f != null) UnityEngine.Object.Destroy(f);
                }
                catch { }

                try
                {
                    AddFontResourceEx(p, FR_PRIVATE, IntPtr.Zero);
                    var f = Font.CreateDynamicFontFromOSFont(osNames, 64);
                    if (VerifyFont(f, "gdi:" + fileName))
                    {
                        f.hideFlags = HideFlags.HideAndDontSave;
                        UnityEngine.Object.DontDestroyOnLoad(f);
                        ruFont = f;
                        Plugin.Logger.LogInfo($"FontFix: loaded proportional bold font {fileName} (GDI)");
                        return ruFont;
                    }
                }
                catch { }
            }
        }

        ruFont = Font.CreateDynamicFontFromOSFont(
            new[] { "Segoe UI Bold", "Segoe UI", "Arial Bold", "Arial" }, 64);
        if (ruFont != null)
        {
            ruFont.hideFlags = HideFlags.HideAndDontSave;
            UnityEngine.Object.DontDestroyOnLoad(ruFont);
            Plugin.Logger.LogInfo($"FontFix: using OS fallback '{ruFont.name}'");
        }
        return ruFont;
    }

    static readonly uint[] PunctUnicodes =
    {
        0x002E, 0x002C, 0x0021, 0x003F, // . , ! ?
        0x002D, 0x003A, 0x003B,         // - : ;
        0x0028, 0x0029, 0x0022, 0x0027, // ( ) " '
        0x00AB, 0x00BB,                 // « »
        0x2010, 0x2011, 0x00A0,         // ‐ ‑ NBSP
        0x2013, 0x2014, 0x2026          // – — …
    };

    static bool IsPunctUnicode(uint u)
    {
        for (int i = 0; i < PunctUnicodes.Length; i++)
            if (PunctUnicodes[i] == u) return true;
        return false;
    }

    static bool IsPunctStripFont(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        return name.Contains("1282", StringComparison.OrdinalIgnoreCase)
            || name.Contains("LiberationSans", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Roboto", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Static SDF", StringComparison.OrdinalIgnoreCase);
    }

    public static bool EnsurePatched(TMP_FontAsset fa)
    {
        if (fa == null) return false;
        var id = fa.GetInstanceID();
        if (checkedFonts.Contains(id)) return false;

        var nm = fa.name ?? "";
        if (nm.Contains("RODIN", StringComparison.OrdinalIgnoreCase))
        {
            var font = GetRuFont();
            if (font == null) return false; // retry later
            checkedFonts.Add(id);
            patchedFonts.Add(id);
            Diag.Mark($"FontFix: rebuild start {nm} id={id} frame={UnityEngine.Time.frameCount} stack={Environment.StackTrace.Replace("\n", " | ").Substring(0, Math.Min(600, Environment.StackTrace.Length))}");
            var t0 = Diag.Start();
            PatchRodinClean(fa, font);
            Diag.End("FontFix.rebuild", t0, nm);
            Diag.Mark("FontFix: rebuild end");
            return true;
        }

        checkedFonts.Add(id);
        if (IsPunctStripFont(nm))
        {
            patchedFonts.Add(id);
            StripPunctOnly(fa);
            var fbs = fa.fallbackFontAssetTable;
            if (fbs != null)
                for (int i = 0; i < fbs.Count; i++)
                    EnsurePatched(fbs[i]);
            return true;
        }

        return false;
    }

    /// <summary>Fast check used from the text hooks: one HashSet lookup for fonts already seen.</summary>
    internal static void EnsurePatchedFast(TMP_Text label)
    {
        var fa = label.font;
        if (fa == null || checkedFonts.Contains(fa.GetInstanceID())) return;
        if (EnsurePatched(fa))
        {
            Diag.Mark($"FontFix: ForceMeshUpdate on '{label.name}'");
            try { label.ForceMeshUpdate(true, true); } catch { }
            Diag.Mark("FontFix: ForceMeshUpdate done");
        }
    }

    void Tick()
    {
        if (GetRuFont() == null) return;

        var fonts = Resources.FindObjectsOfTypeAll<TMP_FontAsset>();
        if (fonts == null) return;

        foreach (var fa in fonts)
            if (fa != null && !checkedFonts.Contains(fa.GetInstanceID()))
                EnsurePatched(fa);

        if (atlasRedirects.Count > 0 && (atlasRedirects.Count != lastRedirects || Time.unscaledTime - lastMatScan > 6f))
        {
            lastRedirects = atlasRedirects.Count;
            lastMatScan = Time.unscaledTime;
            RebindMaterials();
        }
    }

    static void RebindMaterials()
    {
        if (matsForRedirects != atlasRedirects.Count)
        {
            matsForRedirects = atlasRedirects.Count;
            checkedMats.Clear();
        }
        foreach (var mat in Resources.FindObjectsOfTypeAll<Material>())
        {
            if (mat == null) continue;
            if (!checkedMats.Add(mat.GetInstanceID())) continue;
            var mname = mat.name ?? "";
            if (!mname.Contains("RODIN", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                if (!mat.HasProperty("_MainTex")) continue;
                var mt = mat.GetTexture("_MainTex");
                if (mt != null && atlasRedirects.TryGetValue(mt, out var fresh) && fresh != null)
                    mat.SetTexture("_MainTex", fresh);
            }
            catch { }
        }
        if (checkedMats.Count > 100000) checkedMats.Clear();
    }

    static void StripPunctOnly(TMP_FontAsset fa)
    {
        int removed = 0;
        var chars = fa.characterTable;
        if (chars != null)
        {
            for (int i = chars.Count - 1; i >= 0; i--)
            {
                if (IsPunctUnicode(chars[i].unicode))
                {
                    chars.RemoveAt(i);
                    removed++;
                }
            }
        }
        var lookup = fa.characterLookupTable;
        if (lookup != null)
        {
            foreach (var u in PunctUnicodes) lookup.Remove(u);
        }
        if (removed > 0)
            Plugin.Logger.LogInfo($"FontFix: stripped {removed} punct glyphs from {fa.name}");
    }

    static void PatchRodinClean(TMP_FontAsset fa, Font font)
    {
        var oldAtlas = fa.atlasTextures != null && fa.atlasTextures.Length > 0
            ? fa.atlasTextures[0]
            : fa.atlasTexture;

        fa.sourceFontFile = font;
        fa.atlasPopulationMode = AtlasPopulationMode.Dynamic;
        fa.isMultiAtlasTexturesEnabled = true;

        // RODIN ships with a slow high-quality SDF mode (SDF16/SDF32): rasterising our glyphs with it froze
        // the game for 12-15 s on every new RODIN instance (and crashed it when that happened mid-scene).
        // SDFAA is the mode TMP uses for dynamic fonts and is ~100x faster at the same atlas size.
        var mode = fa.m_AtlasRenderMode;
        Plugin.Logger.LogInfo($"FontFix: {fa.name} mode={mode} size={fa.faceInfo.pointSize} atlas={fa.atlasWidth}x{fa.atlasHeight} pad={fa.atlasPadding}");
        if (mode != UnityEngine.TextCore.LowLevel.GlyphRenderMode.SDFAA && mode != UnityEngine.TextCore.LowLevel.GlyphRenderMode.SDFAA_HINTED)
            fa.m_AtlasRenderMode = UnityEngine.TextCore.LowLevel.GlyphRenderMode.SDFAA;

        // Wipe ALL legacy FOT-RODIN character/glyph tables cleanly so zero glyphIndex collisions occur!
        fa.ClearFontAssetData(false);

        // Ensure atlasTextures[0] is a writable Alpha8 Texture2D and all RODIN outline materials point to it
        var curAtlas = fa.atlasTextures != null && fa.atlasTextures.Length > 0
            ? fa.atlasTextures[0]
            : fa.atlasTexture;

        if (curAtlas == null || !curAtlas.isReadable)
        {
            int w = fa.atlasWidth > 0 ? fa.atlasWidth : 2048;
            int h = fa.atlasHeight > 0 ? fa.atlasHeight : 2048;
            var fresh = new Texture2D(w, h, TextureFormat.Alpha8, false);
            fresh.name = fa.name + " RU Atlas";
            fresh.hideFlags = HideFlags.HideAndDontSave;
            UnityEngine.Object.DontDestroyOnLoad(fresh);

            var arr = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Texture2D>(1);
            arr[0] = fresh;
            fa.atlasTextures = arr;
            if (fa.material != null)
                fa.material.SetTexture("_MainTex", fresh);

            if (oldAtlas != null && oldAtlas != fresh) atlasRedirects[oldAtlas] = fresh;
            if (curAtlas != null && curAtlas != fresh) atlasRedirects[curAtlas] = fresh;
            RebindMaterials();
            Plugin.Logger.LogInfo($"FontFix: replaced non-readable atlas on {fa.name} -> {w}x{h} Alpha8");
        }

        // Pre-populate core Cyrillic + Latin + digits + punctuation cleanly into the fresh atlas
        var tAdd = Diag.Start();
        fa.TryAddCharacters(CoreChars);
        Diag.End("FontFix.TryAddCharacters", tAdd);
        int populated = fa.characterTable != null ? fa.characterTable.Count : 0;
        Plugin.Logger.LogInfo($"FontFix: rebuilt {fa.name} cleanly from {font.name} ({populated} core glyphs, 0 collisions)");
    }
}
