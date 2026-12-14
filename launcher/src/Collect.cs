using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace GGXLauncher
{
    /// <summary>
    /// Sends story scenes with untranslated lines (saved by the plugin to BepInEx\ggx_collect)
    /// to the translators' collect server, then deletes them. Quiet, best effort.
    /// </summary>
    public static class Collect
    {
        const int Batch = 20;
        const long MaxBatchBytes = 900_000;
        static int running;

        static string Dir(Updater up) => Path.Combine(up.GameDir ?? "", "BepInEx", "ggx_collect");
        static string PluginCfg(Updater up) => Path.Combine(up.GameDir ?? "", "BepInEx", "config", "ggx.rupatch.cfg");

        public static int Pending(Updater up)
        {
            try { var d = Dir(up); return Directory.Exists(d) ? Directory.GetFiles(d, "scene_*.json").Length : 0; }
            catch { return 0; }
        }

        /// <summary>Turns collecting on/off in the plugin config; off also drops what was collected.</summary>
        public static void Apply(Updater up)
        {
            bool on = !up.St.CollectOff;
            try
            {
                var cfg = PluginCfg(up);
                if (File.Exists(cfg))
                {
                    var lines = File.ReadAllLines(cfg, Encoding.UTF8).ToList();
                    int i = lines.FindIndex(l => l.TrimStart().StartsWith("CollectUntranslated", StringComparison.OrdinalIgnoreCase));
                    var val = "CollectUntranslated = " + (on ? "true" : "false");
                    if (i >= 0) { if (lines[i].Trim() != val) { lines[i] = val; File.WriteAllLines(cfg, lines, new UTF8Encoding(false)); } }
                    else if (!on) { lines.Add(""); lines.Add("[Feedback]"); lines.Add(val); File.WriteAllLines(cfg, lines, new UTF8Encoding(false)); }
                }
                else if (!on && Directory.Exists(Path.GetDirectoryName(cfg)))
                    File.WriteAllText(cfg, "[Feedback]\n" + "CollectUntranslated = false\n", new UTF8Encoding(false));
                if (!on && Directory.Exists(Dir(up))) Directory.Delete(Dir(up), true);
            }
            catch (Exception e) { Log.W("collect apply: " + e.Message); }
        }

        public static async Task Upload(Updater up, CancellationToken ct)
        {
            var url = up.Man?.Collect;
            if (up.St.CollectOff || string.IsNullOrEmpty(url) || string.IsNullOrEmpty(up.GameDir)) return;
            if (Interlocked.Exchange(ref running, 1) == 1) return;
            try
            {
                var dir = Dir(up);
                if (!Directory.Exists(dir)) return;
                var files = Directory.GetFiles(dir, "scene_*.json").OrderBy(f => File.GetLastWriteTimeUtc(f)).ToList();
                if (files.Count == 0) return;
                int sent = 0, stored = 0;
                while (files.Count > 0 && !ct.IsCancellationRequested)
                {
                    var batch = new List<string>();
                    var parts = new List<string>();
                    long bytes = 0;
                    while (files.Count > 0 && batch.Count < Batch)
                    {
                        var f = files[0]; files.RemoveAt(0);
                        string txt;
                        try { txt = File.ReadAllText(f, Encoding.UTF8); } catch { continue; }
                        if (txt.Length > 64000 || !txt.TrimStart().StartsWith("{")) { TryDelete(f); continue; }
                        if (bytes + txt.Length > MaxBatchBytes && batch.Count > 0) { files.Insert(0, f); break; }
                        batch.Add(f); parts.Add(txt); bytes += txt.Length;
                    }
                    if (batch.Count == 0) break;
                    var body = "{\"launcher\":\"" + Program.Version.ToString(3) + "\",\"edition\":\"" + (up.IsSteam ? "steam" : "erolabs") +
                               "\",\"scenes\":[" + string.Join(",", parts) + "]}";
                    using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        cts.CancelAfter(TimeSpan.FromSeconds(40));
                        using (var req = new HttpRequestMessage(HttpMethod.Post, url.TrimEnd('/') + "/submit")
                        { Content = new StringContent(body, Encoding.UTF8, "application/json") })
                        using (var r = await Net.Http.SendAsync(req, cts.Token))
                        {
                            var resp = await r.Content.ReadAsStringAsync();
                            if (r.StatusCode == (HttpStatusCode)429) { Log.W("collect: rate limited, later"); break; }
                            if (!r.IsSuccessStatusCode) { Log.W($"collect: server {(int)r.StatusCode} {resp}"); break; }
                            try { var d = Json.Obj(resp); stored += (int)Json.Long(d, "stored"); } catch { }
                            foreach (var f in batch) TryDelete(f);
                            sent += batch.Count;
                        }
                    }
                    if (files.Count > 0) await Task.Delay(TimeSpan.FromSeconds(11), ct); // server allows ~6 requests/min
                }
                if (sent > 0) Log.W($"collect: sent {sent} scenes ({stored} new on server)");
            }
            catch (OperationCanceledException) { }
            catch (Exception e) { Log.W("collect: " + e.Message); }
            finally { Interlocked.Exchange(ref running, 0); }
        }

        static void TryDelete(string f) { try { File.Delete(f); } catch { } }
    }
}
