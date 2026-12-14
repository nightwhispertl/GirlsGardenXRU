using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace GGXLauncher
{
    public static class Paths
    {
        public static readonly string ExePath = Process.GetCurrentProcess().MainModule.FileName;
        public static readonly string Root = Path.GetDirectoryName(ExePath);
        /// <summary>Service folder next to the exe: settings, state, log, cache.</summary>
        public static readonly string Data = Path.Combine(Root, "Launcher");
        public static string Ini => Path.Combine(Data, "launcher.ini");
        public static string StateFile => Path.Combine(Data, "launcher_state.json");
        public static string LogFile => Path.Combine(Data, "launcher.log");
        public static string Downloads => Path.Combine(Data, "downloads");
        public static string Cache => Path.Combine(Data, "cache");

        /// <summary>Create Launcher\ and move files left by 1.0.0/1.0.1 (which kept them next to the exe).</summary>
        public static void Prepare()
        {
            try { Directory.CreateDirectory(Data); } catch { return; }
            void mv(string from, string to)
            {
                try
                {
                    var a = Path.Combine(Root, from); var b = Path.Combine(Data, to);
                    if (File.Exists(a) && !File.Exists(b)) File.Move(a, b);
                    else if (Directory.Exists(a) && !Directory.Exists(b)) Directory.Move(a, b);
                }
                catch { }
            }
            mv("launcher.ini", "launcher.ini"); mv("launcher_state.json", "launcher_state.json");
            mv("launcher.log", "launcher.log"); mv("_cache", "cache"); mv("_downloads", "downloads");
        }

        public static bool Writable()
        {
            try
            {
                Directory.CreateDirectory(Data);
                var t = Path.Combine(Data, ".write_test");
                File.WriteAllText(t, "1"); File.Delete(t);
                return true;
            }
            catch { return false; }
        }
    }

    public static class Log
    {
        static readonly object L = new object();
        public static void W(string s)
        {
            try
            {
                lock (L)
                {
                    var fi = new FileInfo(Paths.LogFile);
                    if (fi.Exists && fi.Length > 2_000_000) fi.Delete();
                    File.AppendAllText(Paths.LogFile, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + s + Environment.NewLine, Encoding.UTF8);
                }
            }
            catch { }
        }
    }

    /// <summary>launcher.ini — key=value, optional.</summary>
    public class Config
    {
        const string Api = "https://api.github.com/repos/nightwhispertl/GirlsGardenXRU/contents/";
        const string Raw = "https://raw.githubusercontent.com/nightwhispertl/GirlsGardenXRU/main/";
        public string ManifestName => IsDev ? "manifest-dev.json" : "manifest.json";
        public string DefaultManifest => Api + ManifestName + "?ref=main";
        public string FallbackManifest => Raw + ManifestName;
        /// <summary>Channel=dev in launcher.ini → test builds (manifest-dev.json).</summary>
        public string Channel = "public";
        public bool IsDev => Channel == "dev";
        /// <summary>Edition=steam: patch the Steam game, never download the game itself.</summary>
        public string Edition = "erolabs";
        public bool IsSteam => Edition == "steam";
        public bool AgeConfirmedByInstaller;
        public bool GamePathFromIni;
        public const string ErolabsApi = "https://www.ero-labs.com/api/getSingleHGame";
        public const string ErolabsGameId = "283";
        public const string GameExe = "muv_luv_girlsgardenx_cl.exe";

        public string ManifestUrl;
        public string GamePath = Path.Combine(Paths.Root, "Game");
        public bool Debug;

        /// <summary>Write GamePath= into launcher.ini (null removes it → default Game\\).</summary>
        public static void SaveGamePath(string path)
        {
            var lines = File.Exists(Paths.Ini) ? File.ReadAllLines(Paths.Ini).ToList() : new List<string> { "# Настройки лаунчера" };
            lines.RemoveAll(l => l.TrimStart().StartsWith("GamePath", StringComparison.OrdinalIgnoreCase) && l.Contains("="));
            if (path != null) lines.Add("GamePath=" + path);
            WriteUninstallInfo(null, path);
            Directory.CreateDirectory(Paths.Data);
            File.WriteAllLines(Paths.Ini, lines, new UTF8Encoding(false));
        }

        /// <summary>Launcher\\uninstall.ini — read by the NSIS uninstaller (needs a [section]).</summary>
        public static void WriteUninstallInfo(string edition, string gamePath)
        {
            try
            {
                var f = Path.Combine(Paths.Data, "uninstall.ini");
                string ed = edition, gp = gamePath;
                if (File.Exists(f))
                    foreach (var l in File.ReadAllLines(f))
                    {
                        if (ed == null && l.StartsWith("Edition=")) ed = l.Substring(8);
                        if (gp == null && l.StartsWith("GamePath=")) gp = l.Substring(9);
                    }
                var lines = new[] { "[game]", "Edition=" + (ed ?? "erolabs"), "GamePath=" + (gp ?? Path.Combine(Paths.Root, "Game")) };
                if (File.Exists(f) && File.ReadAllLines(f).SequenceEqual(lines)) return;
                // UTF-16 with BOM: the NSIS uninstaller reads it through GetPrivateProfileStringW (Cyrillic paths)
                File.WriteAllLines(f, lines, Encoding.Unicode);
            }
            catch { }
        }

        public static Config Load()
        {
            var c = new Config();
            try
            {
                if (File.Exists(Paths.Ini))
                    foreach (var raw in File.ReadAllLines(Paths.Ini))
                    {
                        var line = raw.Trim();
                        if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
                        int i = line.IndexOf('=');
                        if (i <= 0) continue;
                        var k = line.Substring(0, i).Trim().ToLowerInvariant();
                        var v = line.Substring(i + 1).Trim();
                        if (k == "manifesturl" && v.Length > 0) c.ManifestUrl = v;
                        else if (k == "gamepath" && v.Length > 0) { c.GamePath = Path.IsPathRooted(v) ? v : Path.Combine(Paths.Root, v); c.GamePathFromIni = true; }
                        else if (k == "edition") c.Edition = v.ToLowerInvariant() == "steam" ? "steam" : "erolabs";
                        else if (k == "ageconfirmed") c.AgeConfirmedByInstaller = v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase);
                        else if (k == "channel") c.Channel = v.ToLowerInvariant();
                        else if (k == "debug") c.Debug = v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase);
                    }
            }
            catch (Exception e) { Log.W("ini: " + e.Message); }
            if (string.IsNullOrEmpty(c.ManifestUrl) || c.ManifestUrl.Contains("nightwhispertl/GirlsGardenXRU")) c.ManifestUrl = c.DefaultManifest; // channel decides
            if (c.IsSteam && !c.GamePathFromIni)
            {
                var found = Steam.FindGame();
                if (found != null) { c.GamePath = found; try { SaveGamePath(found); } catch { } Log.W("steam game found: " + found); }
            }
            return c;
        }
    }

    public class State
    {
        public string GameBuild, CoreVersion, TranslationVersion, LauncherSeen, CloseAction;
        public bool TrayHintShown;
        public bool CollectOff;
        public bool AgeConfirmed;

        public static State Load()
        {
            var s = new State();
            try
            {
                if (!File.Exists(Paths.StateFile)) return s;
                var d = Json.Obj(File.ReadAllText(Paths.StateFile, Encoding.UTF8));
                s.GameBuild = Json.Str(d, "gameBuild");
                s.CoreVersion = Json.Str(d, "coreVersion");
                s.TranslationVersion = Json.Str(d, "translationVersion");
                s.LauncherSeen = Json.Str(d, "launcherSeen");
                s.CloseAction = Json.Str(d, "closeAction");
                s.TrayHintShown = string.Equals(Json.Str(d, "trayHintShown"), "true", StringComparison.OrdinalIgnoreCase);
                s.CollectOff = string.Equals(Json.Str(d, "collectOff"), "true", StringComparison.OrdinalIgnoreCase);
                s.AgeConfirmed = Json.Str(d, "ageConfirmed") == "True" || Json.Str(d, "ageConfirmed") == "true";
            }
            catch (Exception e) { Log.W("state: " + e.Message); }
            return s;
        }

        public void Save()
        {
            var d = new Dictionary<string, object>
            {
                ["gameBuild"] = GameBuild, ["coreVersion"] = CoreVersion,
                ["translationVersion"] = TranslationVersion, ["ageConfirmed"] = AgeConfirmed, ["launcherSeen"] = LauncherSeen, ["closeAction"] = CloseAction, ["trayHintShown"] = TrayHintShown, ["collectOff"] = CollectOff
            };
            var tmp = Paths.StateFile + ".tmp";
            File.WriteAllText(tmp, new JavaScriptSerializer().Serialize(d), Encoding.UTF8);
            if (File.Exists(Paths.StateFile)) File.Delete(Paths.StateFile);
            File.Move(tmp, Paths.StateFile);
        }
    }

    public static class Json
    {
        public static Dictionary<string, object> Obj(string s) =>
            new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(s) as Dictionary<string, object>;
        public static Dictionary<string, object> Obj(Dictionary<string, object> d, string k) =>
            d != null && d.TryGetValue(k, out var v) ? v as Dictionary<string, object> : null;
        public static string Str(Dictionary<string, object> d, string k) =>
            d != null && d.TryGetValue(k, out var v) && v != null ? Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) : null;
        public static long Long(Dictionary<string, object> d, string k) =>
            long.TryParse(Str(d, k), out var l) ? l : 0;
    }

    public class Package
    {
        public string Version, Url, Sha256, Notes;
        public long Size;
        public List<string> Changes = new List<string>();
        public static Package From(Dictionary<string, object> d) => d == null ? null : new Package
        {
            Version = Json.Str(d, "version"), Url = Json.Str(d, "url"), Sha256 = Json.Str(d, "sha256"),
            Notes = Json.Str(d, "notes"), Size = Json.Long(d, "size"),
            Changes = d.TryGetValue("changes", out var c) && c is object[] arr ? arr.Select(x => Convert.ToString(x)).Where(x => !string.IsNullOrWhiteSpace(x)).ToList() : new List<string>()
        };
        public string FileName => Path.GetFileName(new Uri(Url, UriKind.RelativeOrAbsolute).IsAbsoluteUri ? new Uri(Url).LocalPath : Url);
    }

    public class Manifest
    {
        public Package Launcher, CoreP, Translation;
        public string News, Collect;
    }

    public class RemoteGame
    {
        public string Build, Url, SizeText, FileName;
    }

    public struct Prog
    {
        public string Title;      // main status line
        public double Fraction;   // -1 = indeterminate
        public string Detail;     // bytes / speed / eta
    }

    public static class Net
    {
        static HttpClient _http;
        public static HttpClient Http
        {
            get
            {
                if (_http != null) return _http;
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                ServicePointManager.DefaultConnectionLimit = 32;
                var h = new HttpClientHandler { AllowAutoRedirect = true, AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate };
                _http = new HttpClient(h) { Timeout = Timeout.InfiniteTimeSpan };
                _http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) GGXLauncher/" + Program.Version);
                return _http;
            }
        }

        static bool IsLocal(string url) => url.StartsWith("file:", StringComparison.OrdinalIgnoreCase) || Path.IsPathRooted(url);
        static string LocalPath(string url) => url.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ? new Uri(url).LocalPath : url;

        public static async Task<string> GetString(string url, CancellationToken ct, int timeoutSec = 20)
        {
            if (IsLocal(url)) return File.ReadAllText(LocalPath(url), Encoding.UTF8);
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                cts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
                var sep = url.Contains("?") ? "&" : "?";
                var req = new HttpRequestMessage(HttpMethod.Get, url + sep + "t=" + DateTime.UtcNow.Ticks / TimeSpan.TicksPerMinute);
                if (url.Contains("api.github.com")) req.Headers.Accept.ParseAdd("application/vnd.github.raw");
                req.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
                using (req)
                using (var r = await Http.SendAsync(req, cts.Token))
                {
                    r.EnsureSuccessStatusCode();
                    return await r.Content.ReadAsStringAsync();
                }
            }
        }

        public static async Task<RemoteGame> GetErolabs(CancellationToken ct)
        {
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                cts.CancelAfter(TimeSpan.FromSeconds(20));
                var body = new FormUrlEncodedContent(new[] {
                    new KeyValuePair<string,string>("lang","en"), new KeyValuePair<string,string>("id", Config.ErolabsGameId) });
                using (var req = new HttpRequestMessage(HttpMethod.Post, Config.ErolabsApi) { Content = body })
                {
                    req.Headers.Referrer = new Uri("https://www.ero-labs.com/en/game/muv-luv-girls-garden-x");
                    using (var r = await Http.SendAsync(req, cts.Token))
                    {
                        r.EnsureSuccessStatusCode();
                        var d = Json.Obj(await r.Content.ReadAsStringAsync());
                        var arr = d != null && d.TryGetValue("data", out var a) ? a as object[] : null;
                        var g = arr != null && arr.Length > 0 ? arr[0] as Dictionary<string, object> : null;
                        var url = Json.Str(g, "windows_url");
                        if (string.IsNullOrEmpty(url)) throw new Exception("windows_url пуст");
                        var file = Path.GetFileName(new Uri(url).LocalPath);
                        var m = Regex.Match(file, @"^(\d+_\d+_\d+)");
                        string size = null;
                        if (g.TryGetValue("fileSizes", out var fs) && fs is object[] fsa)
                            foreach (var o in fsa)
                                if (o is Dictionary<string, object> f && Json.Str(f, "type") == "windows_size") size = Json.Str(f, "size");
                        return new RemoteGame { Url = url, FileName = file, Build = m.Success ? m.Groups[1].Value : Path.GetFileNameWithoutExtension(file), SizeText = size };
                    }
                }
            }
        }

        /// <summary>Download with resume (.part) and progress. Returns final path.</summary>
        public static async Task Download(string url, string dest, string title, IProgress<Prog> p, CancellationToken ct, long expectedSize = 0)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(dest));
            var part = dest + ".part";
            var swAll = Stopwatch.StartNew();
            Log.W($"download start: {url} -> {dest}" + (File.Exists(part) ? $" (resume from {Fmt.Size(new FileInfo(part).Length)})" : ""));
            if (IsLocal(url))
            {
                await Task.Run(() => CopyWithProgress(LocalPath(url), part, title, p, ct), ct);
                if (File.Exists(dest)) File.Delete(dest);
                File.Move(part, dest);
                return;
            }
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    await DownloadOnce(url, part, title, p, ct);
                    break;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception e) when (attempt < 6 && !(e is InvalidDataException))
                {
                    Log.W($"download retry {attempt}: {e.GetType().Name}: {e.Message}");
                    p.Report(new Prog { Title = title, Fraction = -1, Detail = $"Связь прервалась, повтор через {attempt * 3} с…" });
                    await Task.Delay(attempt * 3000, ct);
                }
            }
            Log.W($"download done: {Path.GetFileName(dest)} {Fmt.Size(new FileInfo(part).Length)} in {swAll.Elapsed.TotalSeconds:0}s");
            if (expectedSize > 0 && new FileInfo(part).Length != expectedSize)
            {
                Log.W($"size mismatch: got {new FileInfo(part).Length}, expected {expectedSize}");
                File.Delete(part);
                throw new InvalidDataException("размер файла не совпадает");
            }
            if (File.Exists(dest)) File.Delete(dest);
            File.Move(part, dest);
        }

        const int Streams = 8;
        const long ChunkSize = 4L << 20;
        const long MinSegmented = 12L << 20;

        static async Task DownloadOnce(string url, string part, string title, IProgress<Prog> p, CancellationToken ct)
        {
            // Probe: does the server support ranges, and how big is the file?
            long total = -1;
            try
            {
                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    cts.CancelAfter(TimeSpan.FromSeconds(20));
                    using (var req = new HttpRequestMessage(HttpMethod.Get, url))
                    {
                        req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
                        using (var r = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token))
                            if (r.StatusCode == HttpStatusCode.PartialContent && r.Content.Headers.ContentRange?.Length is long len)
                                total = len;
                    }
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch (HttpRequestException) { }
            if (total >= MinSegmented)
            {
                await DownloadSegmented(url, part, total, title, p, ct);
                return;
            }
            if (File.Exists(part + ".map")) { File.Delete(part + ".map"); if (File.Exists(part)) File.Delete(part); }
            await DownloadSingle(url, part, title, p, ct);
        }

        /// <summary>Parallel ranged download: several connections, 4 MB chunks, resumable via .map file.</summary>
        static async Task DownloadSegmented(string url, string part, long total, string title, IProgress<Prog> p, CancellationToken ct)
        {
            var mapPath = part + ".map";
            int chunks = (int)((total + ChunkSize - 1) / ChunkSize);
            var done = new bool[chunks];
            long have = 0;
            if (File.Exists(part))
            {
                long len = new FileInfo(part).Length;
                if (File.Exists(mapPath) && len == total)
                {
                    foreach (var line in File.ReadAllLines(mapPath))
                        if (int.TryParse(line.Trim(), out int i) && i >= 0 && i < chunks) done[i] = true;
                }
                else if (!File.Exists(mapPath) && len > 0 && len <= total)
                {
                    // partial file from a single-stream download: its prefix is valid
                    for (int i = 0; i < chunks; i++)
                        if (Math.Min((i + 1) * ChunkSize, total) <= len) done[i] = true;
                    File.WriteAllLines(mapPath, Enumerable.Range(0, chunks).Where(i => done[i]).Select(i => i.ToString()));
                }
                else { File.Delete(part); if (File.Exists(mapPath)) File.Delete(mapPath); }
            }
            using (var f = new FileStream(part, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite)) f.SetLength(total);
            for (int i = 0; i < chunks; i++) if (done[i]) have += Math.Min((i + 1) * ChunkSize, total) - i * ChunkSize;

            var queue = new System.Collections.Concurrent.ConcurrentQueue<int>(Enumerable.Range(0, chunks).Where(i => !done[i]));
            int streams = Math.Min(Streams, Math.Max(1, queue.Count));
            Log.W($"segmented: {Fmt.Size(total)}, {chunks} chunks, {queue.Count} left, {streams} streams");
            long received = have;
            var mapLock = new object();
            var mapWriter = new StreamWriter(new FileStream(mapPath, FileMode.Append, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
            using (var all = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                async Task Worker()
                {
                    var buf = new byte[256 << 10];
                    using (var fs = new FileStream(part, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, 1 << 16, true))
                    {
                        while (queue.TryDequeue(out int idx))
                        {
                            long start = idx * ChunkSize, end = Math.Min(start + ChunkSize, total) - 1;
                            for (int attempt = 1; ; attempt++)
                            {
                                long got = 0;
                                try
                                {
                                    using (var cts = CancellationTokenSource.CreateLinkedTokenSource(all.Token))
                                    {
                                        cts.CancelAfter(TimeSpan.FromSeconds(30));
                                        using (var req = new HttpRequestMessage(HttpMethod.Get, url))
                                        {
                                            req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(start, end);
                                            using (var r = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token))
                                            {
                                                if (r.StatusCode != HttpStatusCode.PartialContent) throw new HttpRequestException("range not honoured: " + (int)r.StatusCode);
                                                using (var src = await r.Content.ReadAsStreamAsync())
                                                {
                                                    fs.Position = start;
                                                    int n;
                                                    while (got < end - start + 1 && (n = await src.ReadAsync(buf, 0, buf.Length, cts.Token)) > 0)
                                                    {
                                                        await fs.WriteAsync(buf, 0, n, cts.Token);
                                                        got += n; Interlocked.Add(ref received, n);
                                                        cts.CancelAfter(TimeSpan.FromSeconds(30)); // stall watchdog
                                                    }
                                                }
                                            }
                                        }
                                    }
                                    if (got != end - start + 1) throw new IOException($"chunk {idx} short: {got}");
                                    await fs.FlushAsync();
                                    lock (mapLock) mapWriter.WriteLine(idx);
                                    break;
                                }
                                catch (Exception e) when (!ct.IsCancellationRequested && attempt < 8)
                                {
                                    Interlocked.Add(ref received, -got);
                                    Log.W($"chunk {idx} retry {attempt}: {e.GetType().Name}: {e.Message}");
                                    await Task.Delay(Math.Min(attempt, 5) * 1500, ct);
                                }
                            }
                        }
                    }
                }

                var workers = Enumerable.Range(0, streams).Select(_ => Task.Run(Worker)).ToArray();
                var allDone = Task.WhenAll(workers);
                var sw = Stopwatch.StartNew();
                double lastT = 0, speed = 0; long lastBytes = Interlocked.Read(ref received);
                try
                {
                    while (true)
                    {
                        var fin = await Task.WhenAny(allDone, Task.Delay(300, ct));
                        double t = sw.Elapsed.TotalSeconds;
                        long cur = Interlocked.Read(ref received);
                        if (t - lastT >= 0.25)
                        {
                            double inst = Math.Max(0, (cur - lastBytes) / (t - lastT));
                            speed = speed <= 0 ? inst : speed * 0.85 + inst * 0.15;
                            lastBytes = cur; lastT = t;
                        }
                        string eta = speed > 1 ? " · осталось " + Fmt.Time((total - cur) / speed) : "";
                        p.Report(new Prog { Title = title, Fraction = (double)cur / total,
                            Detail = $"{Fmt.Size(cur)} из {Fmt.Size(total)} · {Fmt.Size((long)speed)}/с" + eta });
                        if (fin == allDone) { await allDone; break; }
                    }
                }
                catch (Exception e)
                {
                    all.Cancel(); try { await allDone; } catch { }
                    if (e is OperationCanceledException && !ct.IsCancellationRequested) throw new IOException("соединение зависло", e);
                    throw;
                }
                finally { mapWriter.Dispose(); }
                Log.W($"segmented done in {sw.Elapsed.TotalSeconds:0}s, avg {Fmt.Size((long)((total - have) / Math.Max(0.1, sw.Elapsed.TotalSeconds)))}/s");
            }
            File.Delete(mapPath);
        }

        static async Task DownloadSingle(string url, string part, string title, IProgress<Prog> p, CancellationToken ct)
        {
            long have = File.Exists(part) ? new FileInfo(part).Length : 0;
            using (var req = new HttpRequestMessage(HttpMethod.Get, url))
            {
                if (have > 0) req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(have, null);
                using (var r = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct))
                {
                    if (have > 0 && r.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable) return; // already complete
                    r.EnsureSuccessStatusCode();
                    bool resumed = have > 0 && r.StatusCode == HttpStatusCode.PartialContent;
                    if (!resumed) have = 0;
                    long total = (r.Content.Headers.ContentLength ?? -1);
                    if (total >= 0) total += have;
                    using (var src = await r.Content.ReadAsStreamAsync())
                    using (var dst = new FileStream(part, resumed ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
                    {
                        var buf = new byte[1 << 20];
                        var sw = Stopwatch.StartNew();
                        long done = have, lastBytes = have; double lastT = 0, speed = 0;
                        int n;
                        while ((n = await src.ReadAsync(buf, 0, buf.Length, ct)) > 0)
                        {
                            await dst.WriteAsync(buf, 0, n, ct);
                            done += n;
                            double t = sw.Elapsed.TotalSeconds;
                            if (t - lastT >= 0.25)
                            {
                                double inst = (done - lastBytes) / (t - lastT);
                                speed = speed <= 0 ? inst : speed * 0.8 + inst * 0.2;
                                lastBytes = done; lastT = t;
                                string eta = total > 0 && speed > 1 ? " · осталось " + Fmt.Time((total - done) / speed) : "";
                                p.Report(new Prog
                                {
                                    Title = title,
                                    Fraction = total > 0 ? (double)done / total : -1,
                                    Detail = (total > 0 ? $"{Fmt.Size(done)} из {Fmt.Size(total)}" : Fmt.Size(done)) + $" · {Fmt.Size((long)speed)}/с" + eta
                                });
                            }
                        }
                    }
                }
            }
        }

        static void CopyWithProgress(string src, string dst, string title, IProgress<Prog> p, CancellationToken ct)
        {
            using (var s = File.OpenRead(src))
            using (var d = File.Create(dst))
            {
                var buf = new byte[1 << 20]; long done = 0, total = s.Length; int n;
                while ((n = s.Read(buf, 0, buf.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    d.Write(buf, 0, n); done += n;
                    p.Report(new Prog { Title = title, Fraction = total > 0 ? (double)done / total : -1, Detail = $"{Fmt.Size(done)} из {Fmt.Size(total)}" });
                }
            }
        }

        public static string Sha256(string file)
        {
            using (var sha = SHA256.Create())
            using (var s = File.OpenRead(file))
                return BitConverter.ToString(sha.ComputeHash(s)).Replace("-", "").ToLowerInvariant();
        }
    }

    public static class Fmt
    {
        public static string Size(long b)
        {
            if (b >= 1L << 30) return (b / (double)(1L << 30)).ToString("0.00") + " ГБ";
            if (b >= 1L << 20) return (b / (double)(1L << 20)).ToString("0.0") + " МБ";
            if (b >= 1L << 10) return (b / 1024.0).ToString("0") + " КБ";
            return b + " Б";
        }
        public static string Time(double sec)
        {
            if (sec < 0 || double.IsInfinity(sec) || double.IsNaN(sec)) return "—";
            var t = TimeSpan.FromSeconds(sec);
            return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
        }
    }

    public static class Zip
    {
        /// <summary>Extract with progress. skipExisting: predicate for entries that must not overwrite existing files.</summary>
        public static void Extract(string zip, string dir, string title, IProgress<Prog> p, CancellationToken ct, Func<string, bool> keepIfExists = null)
        {
            using (var z = ZipFile.OpenRead(zip))
            {
                long total = z.Entries.Sum(e => e.Length), done = 0;
                var root = Path.GetFullPath(dir) + Path.DirectorySeparatorChar;
                var sw = Stopwatch.StartNew(); double lastT = -1;
                foreach (var e in z.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    var rel = e.FullName.Replace('/', Path.DirectorySeparatorChar);
                    var target = Path.GetFullPath(Path.Combine(dir, rel));
                    if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue; // zip-slip guard
                    if (rel.EndsWith(Path.DirectorySeparatorChar.ToString())) { Directory.CreateDirectory(target); continue; }
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    if (keepIfExists != null && File.Exists(target) && keepIfExists(rel)) { done += e.Length; continue; }
                    if (File.Exists(target)) File.SetAttributes(target, FileAttributes.Normal);
                    e.ExtractToFile(target, true);
                    done += e.Length;
                    var t = sw.Elapsed.TotalSeconds;
                    if (t - lastT > 0.2)
                    {
                        lastT = t;
                        p?.Report(new Prog { Title = title, Fraction = total > 0 ? (double)done / total : -1, Detail = $"{Fmt.Size(done)} из {Fmt.Size(total)}" });
                    }
                }
            }
        }
    }

    public static class FsUtil
    {
        public static void DeleteDir(string d)
        {
            if (!Directory.Exists(d)) return;
            foreach (var f in Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories))
                try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
            for (int i = 0; i < 5; i++)
            {
                try { Directory.Delete(d, true); return; }
                catch { Thread.Sleep(400); }
            }
        }

        public static void CopyDir(string src, string dst)
        {
            if (!Directory.Exists(src)) return;
            foreach (var f in Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories))
            {
                var t = Path.Combine(dst, f.Substring(src.Length).TrimStart(Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(t));
                File.Copy(f, t, true);
            }
        }

        public static long FreeSpace(string path)
        {
            try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))).AvailableFreeSpace; } catch { return long.MaxValue; }
        }
    }
}
