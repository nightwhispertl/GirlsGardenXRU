using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace GGXLauncher
{
    /// <summary>Finds the Steam edition of the game (app 4789870).</summary>
    public static class Steam
    {
        public const string AppId = "4789870";

        public static string SteamRoot()
        {
            foreach (var (hive, key, val) in new[] {
                (Registry.CurrentUser, @"Software\Valve\Steam", "SteamPath"),
                (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"),
                (Registry.LocalMachine, @"SOFTWARE\Valve\Steam", "InstallPath") })
            {
                try
                {
                    using (var k = hive.OpenSubKey(key))
                    {
                        var p = k?.GetValue(val) as string;
                        if (!string.IsNullOrEmpty(p) && Directory.Exists(p)) return Path.GetFullPath(p.Replace('/', '\\'));
                    }
                }
                catch { }
            }
            return null;
        }

        public static IEnumerable<string> Libraries()
        {
            var root = SteamRoot();
            if (root == null) yield break;
            yield return root;
            var vdf = Path.Combine(root, "steamapps", "libraryfolders.vdf");
            if (!File.Exists(vdf)) yield break;
            foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
            {
                var p = m.Groups[1].Value.Replace("\\\\", "\\");
                if (Directory.Exists(p) && !string.Equals(Path.GetFullPath(p), root, StringComparison.OrdinalIgnoreCase)) yield return Path.GetFullPath(p);
            }
        }

        /// <summary>Game folder from appmanifest_4789870.acf, or null.</summary>
        public static string FindGame()
        {
            try
            {
                foreach (var lib in Libraries())
                {
                    var acf = Path.Combine(lib, "steamapps", "appmanifest_" + AppId + ".acf");
                    if (!File.Exists(acf)) continue;
                    var m = Regex.Match(File.ReadAllText(acf), "\"installdir\"\\s+\"([^\"]+)\"");
                    if (!m.Success) continue;
                    var dir = Path.Combine(lib, "steamapps", "common", m.Groups[1].Value);
                    if (FindUnityExe(dir) != null) return dir;
                }
            }
            catch (Exception e) { Log.W("steam find: " + e.Message); }
            return null;
        }

        /// <summary>Unity player exe = X.exe with X_Data\il2cpp_data next to it.</summary>
        public static string FindUnityExe(string dir)
        {
            try
            {
                if (!Directory.Exists(dir)) return null;
                return Directory.GetFiles(dir, "*.exe")
                    .Where(f => !Path.GetFileName(f).StartsWith("UnityCrashHandler", StringComparison.OrdinalIgnoreCase))
                    .FirstOrDefault(f => Directory.Exists(Path.Combine(dir, Path.GetFileNameWithoutExtension(f) + "_Data")));
            }
            catch { return null; }
        }

        public static void Run() => Process.Start(new ProcessStartInfo("steam://rungameid/" + AppId) { UseShellExecute = true });
    }
}
