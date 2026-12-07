using System;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace GGXLauncher
{
    /// <summary>Anonymous "who is online" heartbeat. Sends only a random install id, state and version.</summary>
    public static class Stats
    {
        public static int Online = -1, Playing = -1;
        static DateTime lastOk = DateTime.MinValue;

        public static bool Fresh => Online > 0 && (DateTime.UtcNow - lastOk).TotalMinutes < 6;

        static string Body(string id, string state, Updater up) =>
            "{\"id\":\"" + id + "\",\"s\":\"" + state + "\",\"v\":\"" + Program.Version.ToString(3) +
            "\",\"ed\":\"" + (up.IsSteam ? "steam" : "erolabs") + "\",\"ch\":\"" + (up.Cfg.IsDev ? "dev" : "public") + "\"}";

        static string Id(Updater up)
        {
            if (string.IsNullOrEmpty(up.St.InstallId))
            {
                up.St.InstallId = Guid.NewGuid().ToString("N");
                try { up.St.Save(); } catch { }
            }
            return up.St.InstallId;
        }

        public static async Task<bool> Ping(Updater up, bool inGame)
        {
            var url = up.Man?.Stats;
            if (string.IsNullOrEmpty(url)) return false;
            try
            {
                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
                using (var req = new HttpRequestMessage(HttpMethod.Post, url.TrimEnd('/') + "/ping")
                { Content = new StringContent(Body(Id(up), inGame ? "game" : "launcher", up), Encoding.UTF8, "application/json") })
                using (var r = await Net.Http.SendAsync(req, cts.Token))
                {
                    if (!r.IsSuccessStatusCode) return false;
                    var d = Json.Obj(await r.Content.ReadAsStringAsync());
                    Online = (int)Json.Long(d, "online");
                    Playing = (int)Json.Long(d, "playing");
                    lastOk = DateTime.UtcNow;
                    return true;
                }
            }
            catch (Exception e) { Log.W("stats: " + e.Message); return false; }
        }

        /// <summary>Tell the server we are gone (best effort, short timeout).</summary>
        public static void Bye(Updater up)
        {
            var url = up.Man?.Stats;
            if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(up.St.InstallId)) return;
            try
            {
                var t = Task.Run(async () =>
                {
                    using (var req = new HttpRequestMessage(HttpMethod.Post, url.TrimEnd('/') + "/bye")
                    { Content = new StringContent("{\"id\":\"" + up.St.InstallId + "\"}", Encoding.UTF8, "application/json") })
                    using (await Net.Http.SendAsync(req)) { }
                });
                t.Wait(1500);
            }
            catch { }
        }
    }
}
