using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace GGXLauncher
{
    /// <summary>Microsoft Edge WebView2 Runtime — the Ero Labs login window inside the game needs it.</summary>
    public static class WebView2
    {
        const string ClientKey = @"Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";
        public const string BootstrapperUrl = "https://go.microsoft.com/fwlink/p/?LinkId=2124703";

        static string Pv(RegistryHive hive, RegistryView view)
        {
            try
            {
                using (var b = RegistryKey.OpenBaseKey(hive, view))
                using (var k = b.OpenSubKey(@"SOFTWARE\" + ClientKey))
                {
                    var v = k?.GetValue("pv") as string;
                    return string.IsNullOrEmpty(v) || v == "0.0.0.0" ? null : v;
                }
            }
            catch { return null; }
        }

        /// <summary>Installed runtime version, or null.</summary>
        public static string Version =>
            Pv(RegistryHive.LocalMachine, RegistryView.Registry32) ??
            Pv(RegistryHive.LocalMachine, RegistryView.Registry64) ??
            Pv(RegistryHive.CurrentUser, RegistryView.Registry32) ??
            Pv(RegistryHive.CurrentUser, RegistryView.Registry64);

        public static bool Installed => Version != null;

        /// <summary>Downloads the small Evergreen bootstrapper and runs it silently. Returns true when the runtime is present afterwards.</summary>
        public static async Task<bool> Install(IProgress<Prog> p, CancellationToken ct)
        {
            var exe = Path.Combine(Paths.Downloads, "MicrosoftEdgeWebview2Setup.exe");
            if (File.Exists(exe)) try { File.Delete(exe); } catch { }
            await Net.Download(BootstrapperUrl, exe, "Загрузка компонента WebView2…", p, ct);
            p.Report(new Prog { Title = "Установка WebView2…", Fraction = -1, Detail = "Microsoft загружает и ставит компонент, это может занять пару минут" });
            Log.W("webview2: running bootstrapper");
            int code = await Task.Run(() =>
            {
                var psi = new ProcessStartInfo(exe, "/silent /install") { UseShellExecute = true, Verb = "runas" };
                Process pr;
                try { pr = Process.Start(psi); }
                catch (System.ComponentModel.Win32Exception)
                {
                    // UAC declined: per-user install works without admin rights
                    Log.W("webview2: elevation declined, per-user install");
                    pr = Process.Start(new ProcessStartInfo(exe, "/silent /install") { UseShellExecute = true });
                }
                pr.WaitForExit();
                return pr.ExitCode;
            }, ct);
            try { File.Delete(exe); } catch { }
            var v = Version;
            Log.W($"webview2: bootstrapper exit {code}, version now {v ?? "none"}");
            return v != null;
        }
    }
}
