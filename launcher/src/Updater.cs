using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace GGXLauncher
{
    public enum MainAction { None, Install, Update, Play, Running, Busy, Retry, Locate }

    public class Updater
    {
        public readonly Config Cfg = Config.Load();
        public readonly State St = State.Load();
        public Manifest Man;
        public RemoteGame Remote;
        public string ManifestError, RemoteError;

        public bool NeedGame, NeedCore, NeedTranslation;
        public bool Critical; // do not close while true

        public string GameDir => Cfg.GamePath;
        string GameExe => Cfg.IsSteam ? (Steam.FindUnityExe(GameDir) ?? Path.Combine(GameDir, "?.exe")) : Path.Combine(GameDir, Config.GameExe);
        public bool IsSteam => Cfg.IsSteam;
        public bool GameInstalled => File.Exists(GameExe);
        bool CoreInstalled => File.Exists(Path.Combine(GameDir, "winhttp.dll")) && File.Exists(Path.Combine(GameDir, "BepInEx", "core", "BepInEx.Unity.IL2CPP.dll"));
        bool TranslationInstalled => File.Exists(Path.Combine(GameDir, "BepInEx", "plugins", "GGXRuPatch", "GGXRuPatch.dll"));

        public string LocalBuild
        {
            get
            {
                if (!GameInstalled) return null;
                if (!string.IsNullOrEmpty(St.GameBuild)) return St.GameBuild;
                var m = Regex.Match(Path.GetFileName(GameDir.TrimEnd('\\', '/')), @"^(\d+_\d+_\d+)_");
                return m.Success ? m.Groups[1].Value : null;
            }
        }

        public bool GameRunning =>
            Process.GetProcessesByName(Path.GetFileNameWithoutExtension(GameExe))
                .Any(p => { try { return string.Equals(Path.GetFullPath(p.MainModule.FileName), Path.GetFullPath(GameExe), StringComparison.OrdinalIgnoreCase); } catch { return true; } });

        public bool TranslationEnabled
        {
            get
            {
                var ini = Path.Combine(GameDir, "doorstop_config.ini");
                if (!File.Exists(ini)) return false;
                return !File.ReadAllLines(ini).Any(l => Regex.IsMatch(l, @"^\s*enabled\s*=\s*false", RegexOptions.IgnoreCase));
            }
            set
            {
                var ini = Path.Combine(GameDir, "doorstop_config.ini");
                if (!File.Exists(ini)) return;
                var lines = File.ReadAllLines(ini).Select(l => Regex.IsMatch(l, @"^\s*enabled\s*=", RegexOptions.IgnoreCase) ? "enabled = " + (value ? "true" : "false") : l).ToArray();
                File.WriteAllLines(ini, lines);
            }
        }

        // ---------------------------------------------------------------- check
        public async Task Check(IProgress<Prog> p, CancellationToken ct)
        {
            p.Report(new Prog { Title = "Проверка обновлений…", Fraction = -1 });
            var tMan = LoadManifest(ct);
            var tRem = Cfg.IsSteam ? Task.CompletedTask : LoadRemote(ct);
            await Task.WhenAll(tMan, tRem);
            Evaluate();
        }

        async Task LoadManifest(CancellationToken ct)
        {
            ManifestError = null;
            try
            {
                string txt;
                try { txt = await Net.GetString(Cfg.ManifestUrl, ct); }
                catch (Exception e) when (Cfg.ManifestUrl == Cfg.DefaultManifest)
                {
                    Log.W("manifest api failed, using raw: " + e.Message);
                    txt = await Net.GetString(Cfg.FallbackManifest, ct);
                }
                var d = Json.Obj(txt);
                Man = new Manifest
                {
                    Launcher = Package.From(Json.Obj(d, "launcher")),
                    CoreP = Package.From(Json.Obj(d, "core")),
                    Translation = Package.From(Json.Obj(d, "translation")),
                    News = Json.Str(d, "news"),
                    Collect = Json.Str(d, "collect")
                };
            }
            catch (Exception e) { ManifestError = e.Message; Log.W("manifest: " + e); }
        }

        async Task LoadRemote(CancellationToken ct)
        {
            RemoteError = null;
            try { Remote = await Net.GetErolabs(ct); Log.W("erolabs: " + Remote.Build + " " + Remote.Url); }
            catch (Exception e) { RemoteError = e.Message; Log.W("erolabs: " + e); }
        }

        public void Evaluate()
        {
            NeedGame = !Cfg.IsSteam && (!GameInstalled || (Remote != null && LocalBuild != Remote.Build));
            Config.WriteUninstallInfo(Cfg.Edition, GameDir);
            NeedCore = Man?.CoreP != null && (!CoreInstalled || St.CoreVersion != Man.CoreP.Version);
            NeedTranslation = Man?.Translation != null && (!TranslationInstalled || St.TranslationVersion != Man.Translation.Version);
            var line = $"eval: dir={GameDir} installed={GameInstalled} local={LocalBuild ?? "-"} remote={Remote?.Build ?? "-"} core={St.CoreVersion ?? "-"}/{Man?.CoreP?.Version ?? "-"} tr={St.TranslationVersion ?? "-"}/{Man?.Translation?.Version ?? "-"} need: game={NeedGame} core={NeedCore} tr={NeedTranslation}";
            if (line != lastEval) { Log.W(line); lastEval = line; }
        }
        string lastEval;

        /// <summary>Diagnostic report for the clipboard.</summary>
        public string BuildReport()
        {
            var sb = new StringBuilder();
            void kv(string k, object v) => sb.Append(k).Append(": ").Append(v ?? "—").Append('\n');
            sb.Append("=== GGX RU — отчёт лаунчера ===\n");
            kv("Время", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"));
            kv("Лаунчер", Program.Version.ToString(3) + (Cfg.IsDev ? " (dev)" : ""));
            kv("Windows", Environment.OSVersion.VersionString + (Environment.Is64BitOperatingSystem ? " x64" : " x86"));
            kv(".NET", Environment.Version);
            kv("WebView2", WebView2.Version);
            kv("Папка лаунчера", Paths.Root);
            kv("Папка игры", GameDir);
            kv("Игра установлена", GameInstalled);
            kv("Версия игры (локально)", LocalBuild);
            kv("Издание", Cfg.IsSteam ? "Steam" : "Ero Labs");
            kv("Версия игры (Ero Labs)", Cfg.IsSteam ? "— (Steam)" : Remote?.Build ?? ("ошибка: " + RemoteError));
            kv("BepInEx", (St.CoreVersion ?? "—") + " / сервер " + (Man?.CoreP?.Version ?? "—"));
            kv("Перевод", (St.TranslationVersion ?? "—") + " / сервер " + (Man?.Translation?.Version ?? "—"));
            if (ManifestError != null) kv("Ошибка manifest", ManifestError);
            kv("Русификатор включён", TranslationEnabled);
            kv("Помощь переводу", St.CollectOff ? "выкл" : $"вкл, ждут отправки: {Collect.Pending(this)}");
            kv("interop", Directory.Exists(Path.Combine(GameDir, "BepInEx", "interop")) ? "есть" : "нет");
            kv("Игра запущена", GameRunning);
            try { kv("Свободно на диске", Fmt.Size(FsUtil.FreeSpace(GameDir))); } catch { }
            foreach (var rel in new[] { Path.GetFileName(GameExe), "GameAssembly.dll", "winhttp.dll", "doorstop_config.ini", @"BepInEx\core\BepInEx.Unity.IL2CPP.dll", @"BepInEx\plugins\GGXRuPatch\GGXRuPatch.dll", @"BepInEx\plugins\GGXRuPatch\ru_pack.json" })
            {
                var f = Path.Combine(GameDir, rel);
                kv("  " + rel, File.Exists(f) ? $"{new FileInfo(f).Length} байт, {File.GetLastWriteTime(f):yyyy-MM-dd HH:mm}" : "НЕТ");
            }
            sb.Append("\n--- launcher.log (конец) ---\n").Append(Tail(Paths.LogFile, 150));
            sb.Append("\n--- BepInEx/LogOutput.log (конец) ---\n").Append(Tail(Path.Combine(GameDir, "BepInEx", "LogOutput.log"), 120));
            sb.Append("\n--- BepInEx/ErrorLog.log (конец) ---\n").Append(Tail(Path.Combine(GameDir, "BepInEx", "ErrorLog.log"), 60));
            return sb.ToString();
        }

        static string Tail(string file, int lines)
        {
            try
            {
                if (!File.Exists(file)) return "(нет файла)\n";
                using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var r = new StreamReader(fs, Encoding.UTF8))
                {
                    var all = r.ReadToEnd().Replace("\r", "").Split('\n');
                    return string.Join("\n", all.Skip(Math.Max(0, all.Length - lines))) + "\n";
                }
            }
            catch (Exception e) { return "(ошибка чтения: " + e.Message + ")\n"; }
        }

        public bool LauncherUpdateAvailable =>
            Man?.Launcher?.Version != null && Version.TryParse(Man.Launcher.Version, out var v) && v > Program.Version;

        public MainAction Action
        {
            get
            {
                if (GameRunning) return MainAction.Running;
                if (!GameInstalled && Cfg.IsSteam) return MainAction.Locate;
                if (!GameInstalled) return Remote != null ? MainAction.Install : MainAction.Retry;
                if (NeedGame || NeedCore || NeedTranslation) return MainAction.Update;
                return MainAction.Play;
            }
        }

        public string Summary
        {
            get
            {
                if (!GameInstalled && Cfg.IsSteam)
                    return "Steam-версия игры не найдена — установите её в Steam или укажите папку вручную";
                if (!GameInstalled)
                    return Remote != null ? $"Игра не установлена · версия {Pretty(Remote.Build)}" + (Remote.SizeText != null ? $" · {Remote.SizeText}" : "")
                                          : "Нет связи с Ero Labs — не удаётся получить игру";
                var parts = new System.Collections.Generic.List<string>();
                if (NeedGame) parts.Add(Remote != null ? $"игра {Pretty(LocalBuild) ?? "?"} → {Pretty(Remote.Build)}" : "игра");
                if (NeedCore) parts.Add("компоненты BepInEx");
                if (NeedTranslation) parts.Add($"перевод {Man.Translation.Version}");
                if (parts.Count > 0) return "Доступно обновление: " + string.Join(", ", parts);
                var warn = RemoteError != null ? " · не удалось проверить версию игры" : ManifestError != null ? " · не удалось проверить перевод" : "";
                return "Всё готово к игре" + warn;
            }
        }

        /// <summary>Human-readable list of what UpdateAll is going to download.</summary>
        public string DownloadPlan()
        {
            var lines = new System.Collections.Generic.List<string>();
            long total = 0;
            if (NeedGame && Remote != null)
                lines.Add($"• Игра {Pretty(Remote.Build)}" + (Remote.SizeText != null ? $" — {Remote.SizeText.Replace("GB", "ГБ").Replace("MB", "МБ")}" : ""));
            void pkg(Package pk, bool need, string name)
            {
                if (pk == null || !(need || NeedGame)) return;
                var cached = File.Exists(Path.Combine(Paths.Cache, pk.Version + "_" + pk.FileName));
                lines.Add($"• {name} {pk.Version}" + (cached ? " — уже загружено" : pk.Size > 0 ? $" — {Fmt.Size(pk.Size)}" : ""));
                if (!cached) total += pk.Size;
                if (need) foreach (var c in pk.Changes.Count > 0 ? pk.Changes : (string.IsNullOrEmpty(pk.Notes) ? new System.Collections.Generic.List<string>() : new System.Collections.Generic.List<string> { pk.Notes })) lines.Add("    – " + c);
            }
            pkg(Man?.CoreP, NeedCore, "Компоненты BepInEx");
            pkg(Man?.Translation, NeedTranslation, "Перевод");
            var head = NeedGame && !GameInstalled ? "Будет загружено и установлено:" : "Будет загружено:";
            var tail = NeedGame ? "\n\nНужно около 4 ГБ свободного места. Загрузку можно прервать —\nпри следующем запуске она продолжится с того же места." : "";
            return head + "\n" + string.Join("\n", lines) + tail;
        }

        public static string Pretty(string build) => build?.Replace('_', '.');

        // ---------------------------------------------------------------- self update
        public async Task<bool> SelfUpdate(IProgress<Prog> p, CancellationToken ct)
        {
            var pkg = Man.Launcher;
            var newExe = Paths.ExePath + ".new";
            await Net.Download(pkg.Url, newExe, $"Обновление лаунчера до {pkg.Version}…", p, ct);
            if (!string.IsNullOrEmpty(pkg.Sha256) && !string.Equals(Net.Sha256(newExe), pkg.Sha256, StringComparison.OrdinalIgnoreCase))
            { File.Delete(newExe); throw new InvalidDataException("контрольная сумма лаунчера не совпала"); }
            var old = Paths.ExePath + ".old";
            if (File.Exists(old)) File.Delete(old);
            File.Move(Paths.ExePath, old);
            File.Move(newExe, Paths.ExePath);
            Log.W("self-updated to " + pkg.Version);
            Process.Start(new ProcessStartInfo(Paths.ExePath, "--updated") { UseShellExecute = false, WorkingDirectory = Paths.Root });
            return true;
        }

        public static void CleanupOld()
        {
            var old = Paths.ExePath + ".old";
            for (int i = 0; i < 10 && File.Exists(old); i++)
            {
                try { File.Delete(old); } catch { Thread.Sleep(300); }
            }
        }

        // ---------------------------------------------------------------- update all
        public async Task UpdateAll(IProgress<Prog> p, CancellationToken ct)
        {
            Log.W($"update start: game={NeedGame} core={NeedCore} tr={NeedTranslation}");
            if (GameRunning) throw new Exception("Закройте игру перед обновлением");

            string corePkg = null, trPkg = null;
            if (Man?.CoreP != null && (NeedCore || NeedGame)) corePkg = await Fetch(Man.CoreP, "компонентов BepInEx", p, ct);
            if (Man?.Translation != null && (NeedTranslation || NeedGame)) trPkg = await Fetch(Man.Translation, "перевода", p, ct);

            if (NeedGame)
            {
                if (Remote == null) throw new Exception("Нет связи с Ero Labs: " + RemoteError);
                await InstallGame(p, ct);
                // a fresh game folder needs both packages even if versions did not change
                if (corePkg == null && Man?.CoreP != null) corePkg = await Fetch(Man.CoreP, "компонентов BepInEx", p, ct);
                if (trPkg == null && Man?.Translation != null) trPkg = await Fetch(Man.Translation, "перевода", p, ct);
            }

            if (corePkg != null)
            {
                p.Report(new Prog { Title = "Установка компонентов BepInEx…", Fraction = -1 });
                bool coreChanged = St.CoreVersion != Man.CoreP.Version;
                await Task.Run(() =>
                {
                    Zip.Extract(corePkg, GameDir, "Установка компонентов BepInEx…", p, ct,
                        rel => rel.StartsWith(@"BepInEx\config\", StringComparison.OrdinalIgnoreCase) || rel.Equals("doorstop_config.ini", StringComparison.OrdinalIgnoreCase));
                    if (coreChanged)
                    {
                        FsUtil.DeleteDir(Path.Combine(GameDir, "BepInEx", "interop"));
                        FsUtil.DeleteDir(Path.Combine(GameDir, "BepInEx", "cache"));
                    }
                }, ct);
                St.CoreVersion = Man.CoreP.Version; St.Save();
            }
            if (trPkg != null)
            {
                await Task.Run(() =>
                {
                    var plug = Path.Combine(GameDir, "BepInEx", "plugins", "GGXRuPatch");
                    FsUtil.DeleteDir(plug);
                    Zip.Extract(trPkg, GameDir, "Установка перевода…", p, ct);
                }, ct);
                St.TranslationVersion = Man.Translation.Version; St.Save();
            }
            ApplyQuietConsole();
            CleanCache();
            Log.W("update finished");
            Evaluate();
        }

        async Task<string> Fetch(Package pkg, string what, IProgress<Prog> p, CancellationToken ct)
        {
            var dest = Path.Combine(Paths.Cache, pkg.Version + "_" + pkg.FileName);
            if (File.Exists(dest) && (string.IsNullOrEmpty(pkg.Sha256) || Net.Sha256(dest) == pkg.Sha256.ToLowerInvariant())) return dest;
            await Net.Download(pkg.Url, dest, $"Загрузка {what}…", p, ct, pkg.Size);
            if (!string.IsNullOrEmpty(pkg.Sha256))
            {
                p.Report(new Prog { Title = $"Проверка {what}…", Fraction = -1 });
                var h = await Task.Run(() => Net.Sha256(dest), ct);
                if (!string.Equals(h, pkg.Sha256, StringComparison.OrdinalIgnoreCase))
                { File.Delete(dest); throw new InvalidDataException($"файл {what} повреждён, попробуйте ещё раз"); }
            }
            return dest;
        }

        void CleanCache()
        {
            try
            {
                var keep = new[] { Man?.CoreP, Man?.Translation }.Where(x => x != null).Select(x => x.Version + "_" + x.FileName).ToList();
                if (Directory.Exists(Paths.Cache))
                    foreach (var f in Directory.GetFiles(Paths.Cache))
                        if (!keep.Contains(Path.GetFileName(f))) File.Delete(f);
            }
            catch { }
        }

        async Task InstallGame(IProgress<Prog> p, CancellationToken ct)
        {
            var parent = Path.GetDirectoryName(Path.GetFullPath(GameDir).TrimEnd('\\'));
            Directory.CreateDirectory(parent);
            var zip = Path.Combine(Paths.Downloads, Remote.FileName);
            long need = 3L * 1300 * 1024 * 1024;
            if (FsUtil.FreeSpace(parent) < need && !File.Exists(zip))
                throw new Exception($"Мало места на диске: нужно около {Fmt.Size(need)}");

            if (!File.Exists(zip))
                await Net.Download(Remote.Url, zip, $"Загрузка игры {Pretty(Remote.Build)}…", p, ct);

            var staging = Path.Combine(parent, "_ggx_staging");
            p.Report(new Prog { Title = "Распаковка игры…", Fraction = 0 });
            string newDir = await Task.Run(() =>
            {
                FsUtil.DeleteDir(staging);
                Directory.CreateDirectory(staging);
                try { Zip.Extract(zip, staging, "Распаковка игры…", p, ct); }
                catch (InvalidDataException) { File.Delete(zip); throw new InvalidDataException("архив игры повреждён, он будет скачан заново"); }
                var exe = Directory.EnumerateFiles(staging, Config.GameExe, SearchOption.AllDirectories).FirstOrDefault();
                if (exe == null) throw new Exception("в архиве игры не найден " + Config.GameExe);
                return Path.GetDirectoryName(exe);
            }, ct);

            p.Report(new Prog { Title = "Замена файлов игры…", Fraction = -1 });
            Critical = true;
            try
            {
                await Task.Run(() =>
                {
                    var old = GameDir.TrimEnd('\\') + "_old";
                    FsUtil.DeleteDir(old);
                    if (Directory.Exists(GameDir)) Directory.Move(GameDir, old);
                    try { Directory.Move(newDir, GameDir); }
                    catch { if (Directory.Exists(old) && !Directory.Exists(GameDir)) Directory.Move(old, GameDir); throw; }
                    // keep user's BepInEx settings and patch files; new game build needs fresh interop
                    FsUtil.CopyDir(Path.Combine(old, "BepInEx", "config"), Path.Combine(GameDir, "BepInEx", "config"));
                    foreach (var f in new[] { "doorstop_config.ini" })
                        if (File.Exists(Path.Combine(old, f))) File.Copy(Path.Combine(old, f), Path.Combine(GameDir, f), true);
                    St.GameBuild = Remote.Build; St.Save();
                    FsUtil.DeleteDir(old);
                    FsUtil.DeleteDir(staging);
                    try { File.Delete(zip); } catch { }
                }, ct);
            }
            finally { Critical = false; }
            Log.W("game installed " + Remote.Build);
        }

        public void RecordAdoptedBuild()
        {
            // first run against an existing install: remember the build we deduced
            if (string.IsNullOrEmpty(St.GameBuild) && LocalBuild != null) { St.GameBuild = LocalBuild; St.Save(); }
        }

        /// <summary>Hide BepInEx console unless Debug=1 in launcher.ini.</summary>
        public void ApplyQuietConsole()
        {
            try
            {
                var cfg = Path.Combine(GameDir, "BepInEx", "config", "BepInEx.cfg");
                if (!File.Exists(cfg)) return;
                var lines = File.ReadAllLines(cfg);
                bool inSec = false, changed = false;
                for (int i = 0; i < lines.Length; i++)
                {
                    var l = lines[i].Trim();
                    if (l.StartsWith("[")) inSec = l == "[Logging.Console]";
                    else if (inSec && l.StartsWith("Enabled", StringComparison.OrdinalIgnoreCase))
                    {
                        var want = "Enabled = " + (Cfg.Debug ? "true" : "false");
                        if (lines[i] != want) { lines[i] = want; changed = true; }
                    }
                }
                if (changed) File.WriteAllLines(cfg, lines, new UTF8Encoding(false));
            }
            catch (Exception e) { Log.W("console cfg: " + e.Message); }
        }

        public bool InteropMissing => TranslationEnabled && !Directory.Exists(Path.Combine(GameDir, "BepInEx", "interop"));

        public Process Launch()
        {
            ApplyQuietConsole();
            if (Cfg.IsSteam)
            {
                Log.W("launch via steam://rungameid/" + Steam.AppId);
                Steam.Run();
                // Steam starts the exe itself: wait for its process to appear
                var name = Path.GetFileNameWithoutExtension(GameExe);
                for (int i = 0; i < 120; i++)
                {
                    var pr = Process.GetProcessesByName(name).FirstOrDefault();
                    if (pr != null) return pr;
                    Thread.Sleep(500);
                }
                throw new Exception("Steam не запустил игру за минуту");
            }
            var psi = new ProcessStartInfo(GameExe) { WorkingDirectory = GameDir, UseShellExecute = false };
            Log.W("launch " + GameExe);
            return Process.Start(psi);
        }

        public string LastBepInExLine(DateTime since)
        {
            try
            {
                var log = Path.Combine(GameDir, "BepInEx", "LogOutput.log");
                if (!File.Exists(log) || File.GetLastWriteTime(log) < since) return null;
                using (var fs = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var len = fs.Length; var take = (int)Math.Min(len, 4096);
                    fs.Seek(len - take, SeekOrigin.Begin);
                    var buf = new byte[take]; fs.Read(buf, 0, take);
                    var lines = Encoding.UTF8.GetString(buf).Split('\n').Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
                    return lines.Length > 0 ? lines[lines.Length - 1] : null;
                }
            }
            catch { return null; }
        }

        public void ReinstallTranslation()
        {
            St.TranslationVersion = null; St.CoreVersion = null; St.Save();
            Evaluate();
            NeedCore = NeedTranslation = Man != null;
        }

        public string GameFolder => GameDir;
        public static string DefaultGameDir => Path.Combine(Paths.Root, "Game");

        /// <summary>Where the game would live if the user picks this folder.</summary>
        public static string ResolveTarget(string picked)
        {
            picked = Path.GetFullPath(picked).TrimEnd('\\');
            if (File.Exists(Path.Combine(picked, Config.GameExe)) || Steam.FindUnityExe(picked) != null) return picked;
            if (!Directory.EnumerateFileSystemEntries(picked).Any()) return picked;
            return Path.Combine(picked, "Game");
        }

        public static bool SamePath(string a, string b) =>
            string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

        /// <summary>Change game folder; optionally move the current files there.</summary>
        public async Task ChangeGameDir(string target, bool move, IProgress<Prog> p, CancellationToken ct)
        {
            if (GameRunning) throw new Exception("Закройте игру перед переносом");
            var src = Path.GetFullPath(GameDir).TrimEnd('\\');
            target = Path.GetFullPath(target).TrimEnd('\\');
            if (target.StartsWith(src + "\\", StringComparison.OrdinalIgnoreCase)) throw new Exception("Нельзя перенести игру внутрь её же папки");
            bool adopting = File.Exists(Path.Combine(target, Config.GameExe)) || (Cfg.IsSteam && Steam.FindUnityExe(target) != null);
            if (move && GameInstalled && !adopting)
            {
                Critical = true;
                try
                {
                    await Task.Run(() =>
                    {
                        if (Directory.Exists(target) && !Directory.EnumerateFileSystemEntries(target).Any()) Directory.Delete(target);
                        Directory.CreateDirectory(Path.GetDirectoryName(target));
                        if (string.Equals(Path.GetPathRoot(src), Path.GetPathRoot(target), StringComparison.OrdinalIgnoreCase))
                        {
                            p.Report(new Prog { Title = "Перенос игры…", Fraction = -1 });
                            Directory.Move(src, target);
                        }
                        else
                        {
                            var files = Directory.GetFiles(src, "*", SearchOption.AllDirectories);
                            long total = files.Sum(f => new FileInfo(f).Length), done = 0;
                            var buf = new byte[1 << 20];
                            foreach (var f in files)
                            {
                                ct.ThrowIfCancellationRequested();
                                var t = Path.Combine(target, f.Substring(src.Length + 1));
                                Directory.CreateDirectory(Path.GetDirectoryName(t));
                                using (var a = File.OpenRead(f)) using (var b = File.Create(t))
                                {
                                    int n;
                                    while ((n = a.Read(buf, 0, buf.Length)) > 0)
                                    {
                                        b.Write(buf, 0, n); done += n;
                                        p.Report(new Prog { Title = "Перенос игры на другой диск…", Fraction = (double)done / total, Detail = $"{Fmt.Size(done)} из {Fmt.Size(total)}" });
                                    }
                                }
                            }
                            p.Report(new Prog { Title = "Удаление файлов из старой папки…", Fraction = -1 });
                            FsUtil.DeleteDir(src);
                        }
                    }, ct);
                }
                finally { Critical = false; }
            }
            else if (adopting)
            {
                // another existing install: we do not know its build / patch versions
                St.GameBuild = null; St.CoreVersion = null; St.TranslationVersion = null; St.Save();
            }
            else if (!move)
            {
                St.GameBuild = null; St.Save();
            }
            Cfg.GamePath = target;
            Config.SaveGamePath(SamePath(target, DefaultGameDir) ? null : target);
            Log.W($"game dir: {src} -> {target} (move={move}, adopt={adopting})");
            Evaluate();
        }
    }
}
