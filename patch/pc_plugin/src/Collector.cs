using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BepInEx;

namespace GGXRuPatch;

/// <summary>
/// Records story scenes that still have untranslated (official EN) lines, so the translators can
/// map them. One JSON file per scene in BepInEx/ggx_collect; the launcher uploads and deletes them.
/// Only game text is stored: the player's nickname is replaced with the %username% placeholder.
/// </summary>
internal static class Collector
{
    const int MaxFiles = 400;
    static readonly Regex LatinRe = new(@"[A-Za-z]{3}", RegexOptions.Compiled);
    static readonly Regex CyrRe = new(@"[Ѐ-ӿ]", RegexOptions.Compiled);
    static readonly HashSet<string> Seen = new(StringComparer.Ordinal);
    static string dir;

    internal static bool Enabled { get; private set; }

    internal static void Init(bool enabled)
    {
        Enabled = enabled;
        if (!enabled) return;
        try
        {
            dir = Path.Combine(Paths.BepInExRootPath, "ggx_collect");
            Directory.CreateDirectory(dir);
        }
        catch (Exception e) { Enabled = false; Plugin.Logger.LogWarning("collector disabled: " + e.Message); }
    }

    internal static bool LooksEnglish(string s) => LatinRe.IsMatch(s) && !CyrRe.IsMatch(s);

    static string Scrub(string s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        var name = UserNameResolver.CachedUserName;
        if (!string.IsNullOrEmpty(name) && name.Length >= 2)
            s = s.Replace(name, "%usernameusernameuserna%");
        return s;
    }

    internal static void RecordScene(List<string> en, string[] ru, List<string> speakers, List<string> missingNames,
        int anchors, int gapFilled, int delta)
    {
        try
        {
            var lines = new List<string>(en.Count);
            for (int i = 0; i < en.Count; i++) lines.Add(Scrub(en[i]));
            var key = Hash(string.Join("\n", lines));
            if (!Seen.Add(key)) return;
            var path = Path.Combine(dir, "scene_" + key + ".json");
            if (File.Exists(path)) return;
            if (Directory.GetFiles(dir, "scene_*.json").Length >= MaxFiles) return;

            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteNumber("v", 1);
                w.WriteString("plugin", Plugin.Version);
                w.WriteString("pack", Plugin.Store?.PackVersion ?? "");
                w.WriteString("time", DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"));
                w.WriteNumber("anchors", anchors);
                w.WriteNumber("gapFilled", gapFilled);
                w.WriteNumber("delta", delta);
                w.WriteStartArray("lines");
                for (int i = 0; i < lines.Count; i++)
                {
                    w.WriteStartObject();
                    var sp = i < speakers.Count ? speakers[i] : null;
                    if (!string.IsNullOrEmpty(sp)) w.WriteString("sp", Scrub(sp));
                    w.WriteString("en", lines[i]);
                    var r = i < ru.Length ? ru[i] : null;
                    if (!string.IsNullOrEmpty(r)) w.WriteString("ru", Scrub(r));
                    else if (LooksEnglish(lines[i])) w.WriteBoolean("miss", true);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                if (missingNames.Count > 0)
                {
                    w.WriteStartArray("names");
                    foreach (var n in missingNames.Distinct()) w.WriteStringValue(Scrub(n));
                    w.WriteEndArray();
                }
                w.WriteEndObject();
            }
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, ms.ToArray());
            File.Move(tmp, path);
            Plugin.Logger.LogInfo($"collector: saved scene {key} ({lines.Count} lines)");
        }
        catch (Exception e) { Plugin.Logger.LogWarning("collector: " + e.Message); }
    }

    static string Hash(string s)
    {
        using var sha = SHA1.Create();
        var b = sha.ComputeHash(Encoding.UTF8.GetBytes(s));
        var sb = new StringBuilder(16);
        for (int i = 0; i < 8; i++) sb.Append(b[i].ToString("x2"));
        return sb.ToString();
    }
}
