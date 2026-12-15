using System;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace GGXLauncher
{
    public class MainForm : Form
    {
        // design canvas
        const int W = 1280, H = 720;
        static readonly Color Pink = Color.FromArgb(255, 72, 140), Blue = Color.FromArgb(58, 140, 255), Ink = Color.FromArgb(28, 22, 48);

        readonly Updater up = new Updater();
        readonly CancellationTokenSource cts = new CancellationTokenSource();
        float scale = 1f;

        Image bg, logo; readonly Image[] charas = new Image[5];
        int chara, prevChara = -1; float fade = 1f; DateTime nextSwap;
        PrivateFontCollection pfc; FontFamily fam;

        // state shown
        string title = "Запуск…", detail = "", summary = "", versions = "";
        double frac = -1; float spin;
        MainAction action = MainAction.Busy;
        bool busy = true;
        string hover; bool pressed;

        readonly Dictionary<string, RectangleF> hit = new Dictionary<string, RectangleF>();
        readonly System.Windows.Forms.Timer anim = new System.Windows.Forms.Timer { Interval = 33 };
        bool settingsOpen; string settingsNote; DateTime settingsNoteUntil;
        Image icoBoosty, icoTg, tlLogo;

        public MainForm()
        {
            Text = "Muv-Luv Girls Garden X — русская версия";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            try { Icon = Icon.ExtractAssociatedIcon(Paths.ExePath); } catch { }
            using (var g = CreateGraphics()) scale = Math.Max(1f, g.DpiX / 96f);
            var wa = Screen.PrimaryScreen.WorkingArea;
            scale = Math.Min(scale, Math.Min(wa.Width * 0.92f / W, wa.Height * 0.92f / H));
            ClientSize = new Size((int)(W * scale), (int)(H * scale));
            Location = new Point(wa.X + (wa.Width - Width) / 2, wa.Y + (wa.Height - Height) / 2);

            bg = Res.Img("bg.jpg"); logo = Res.Img("logo.png"); tlLogo = Res.Img("tl_logo.png");
            for (int i = 0; i < 5; i++) charas[i] = Res.Img($"chara{i + 1}.png");
            chara = new Random().Next(5);
            nextSwap = DateTime.Now.AddSeconds(9);
            pfc = Res.Fonts(); fam = pfc.Families.Length > 0 ? pfc.Families[0] : FontFamily.GenericSansSerif;

            anim.Tick += (s, e) => Tick();
            anim.Start();
            trayCheck.Tick += (s, e) => TrayCheckTick(); trayCheck.Start();
            LoadLinkIcons();

            Shown += async (s, e) =>
            {
                if (up.Cfg.AgeConfirmedByInstaller && !up.St.AgeConfirmed) { up.St.AgeConfirmed = true; SaveState(); }
                if (!up.St.AgeConfirmed && !up.IsSteam)
                {
                    var ok = await Ask("18+", "Игра содержит материалы для взрослых.\nПродолжая, вы подтверждаете, что вам исполнилось 18 лет\nи что это разрешено законами вашей страны.", "Мне есть 18 лет", "Выйти");
                    if (!ok) { forceClose = true; Close(); return; }
                    up.St.AgeConfirmed = true; try { up.St.Save(); } catch { }
                }
                await Startup();
            };
            FormClosing += OnClosingGuard;
        }

        // ------------------------------------------------------------- flow
        async Task Startup()
        {
            Updater.CleanupOld();
            if (!Paths.Writable())
            {
                busy = false; action = MainAction.None;
                title = "Нет прав на запись в папку лаунчера: " + Paths.Root;
                detail = summary = "Переустановите игру в другую папку или запустите лаунчер от имени администратора";
                Invalidate(); return;
            }
            await Refresh(allowSelfUpdate: true);
            _ = Collect.Upload(up, cts.Token);
        }

        async Task Refresh(bool allowSelfUpdate)
        {
            SetBusy(true, "Проверка обновлений…");
            var p = new Progress<Prog>(OnProg);
            try
            {
                await up.Check(p, cts.Token);
                if (allowSelfUpdate && up.LauncherUpdateAvailable)
                {
                    var L = up.Man.Launcher;
                    busy = false; Invalidate();
                    if (await Ask("Новая версия лаунчера",
                        $"Доступен лаунчер {L.Version} (у вас {Program.Version.ToString(3)})" + (L.Size > 0 ? $", {Fmt.Size(L.Size)}" : "") + "." +
                        Bullets("Что нового:", L) + "\n\nПосле обновления лаунчер перезапустится.", "Обновить", "Позже"))
                    {
                        SetBusy(true, "Обновление лаунчера…");
                        if (await up.SelfUpdate(p, cts.Token)) { forceClose = true; Close(); return; }
                    }
                }
                up.RecordAdoptedBuild();
                up.Evaluate();
            }
            catch (Exception e) { Log.W("check: " + e); }
            ShowIdle();
            await ShowNotes(true);
        }

        static string Bullets(string head, Package pk)
        {
            if (pk == null) return "";
            var items = pk.Changes.Count > 0 ? pk.Changes : (string.IsNullOrEmpty(pk.Notes) ? new List<string>() : new List<string> { pk.Notes });
            if (items.Count == 0) return "";
            return "\n\n" + head + "\n" + string.Join("\n", items.Select(c => "• " + c));
        }

        /// <summary>Patch notes. auto=true: only once, right after the launcher was updated.</summary>
        async Task ShowNotes(bool auto)
        {
            var cur = Program.Version.ToString(3);
            var L = up.Man?.Launcher;
            bool matches = L != null && L.Version == cur;
            if (auto)
            {
                var seen = up.St.LauncherSeen;
                up.St.LauncherSeen = cur; try { up.St.Save(); } catch { }
                if (!matches || seen == cur || (seen == null && !Program.JustUpdated)) return;
            }
            var text = matches ? Bullets($"Лаунчер {cur}:", L).TrimStart('\n') : $"Лаунчер {cur}";
            var tr = up.Man?.Translation;
            if (!auto && tr != null) text += Bullets($"Перевод {tr.Version}:", tr);
            if (text.Trim().Length == 0) text = "Описание изменений недоступно.";
            await Ask3(auto ? "Лаунчер обновлён" : "Что нового", text, "Понятно", null, null);
        }

        void ShowIdle()
        {
            busy = false; frac = -1; detail = "";
            action = up.Action;
            title = action == MainAction.Running ? "Игра запущена" : up.Summary;
            summary = up.Man?.News ?? "";
            if (action == MainAction.Play && !up.TranslationEnabled) title = "Всё готово · русификатор выключен";
            UpdateVersions();
            Invalidate();
        }

        void UpdateVersions()
        {
            var parts = new List<string>();
            parts.Add("Игра " + (Updater.Pretty(up.LocalBuild) ?? "—"));
            parts.Add("Перевод " + (up.St.TranslationVersion ?? "—"));
            parts.Add("Лаунчер " + Program.Version.ToString(3));
            versions = string.Join("   ·   ", parts);
        }

        async Task DoMain()
        {
            if (busy) return;
            switch (action)
            {
                case MainAction.Retry: await Refresh(true); return;
                case MainAction.Locate: await ChangeFolder(); return;
                case MainAction.Running: return;
                case MainAction.Play:
                    if (!await EnsureWebView2()) return;
                    await Play(); return;
                case MainAction.Install:
                case MainAction.Update:
                    if (!await Ask(action == MainAction.Install ? "Установка игры" : "Обновление", up.DownloadPlan(), "Скачать", "Отмена")) { Log.W("update declined"); return; }
                    Log.W("update accepted: " + up.DownloadPlan().Replace("\n", " | "));
                    SetBusy(true, "Подготовка…");
                    try
                    {
                        await up.UpdateAll(new Progress<Prog>(OnProg), cts.Token);
                        ShowIdle();
                        if (action == MainAction.Play) title = "Обновление завершено · можно играть";
                    }
                    catch (OperationCanceledException) { ShowIdle(); }
                    catch (Exception e)
                    {
                        Log.W("update: " + e);
                        ShowIdle();
                        title = "Ошибка: " + e.Message;
                    }
                    Invalidate();
                    return;
            }
        }

        /// <summary>Ero Labs build logs in through an embedded browser (WebView2). Offer to install it if missing.</summary>
        async Task<bool> EnsureWebView2()
        {
            if (up.IsSteam || WebView2.Installed) return true;
            Log.W("webview2 missing");
            var r = await Ask3("Нужен компонент Microsoft WebView2",
                "Для входа в аккаунт Ero Labs игре нужен компонент Microsoft Edge WebView2, а на этом компьютере его нет.\n\n" +
                "Лаунчер скачает официальный установщик Microsoft (около 2 МБ) и поставит компонент. Windows может спросить разрешение на установку.",
                "Установить", "Запустить без него", "Отмена");
            if (r == 0) return false;
            if (r == 2) { Log.W("webview2 install skipped"); return true; }
            try
            {
                SetBusy(true, "Загрузка компонента WebView2…");
                bool ok = await WebView2.Install(new Progress<Prog>(OnProg), cts.Token);
                ShowIdle();
                if (!ok)
                {
                    await Ask3("WebView2 не установлен", "Не удалось установить компонент автоматически.\n\nСкачайте его вручную с сайта Microsoft: «Microsoft Edge WebView2 Runtime», вариант Evergreen Bootstrapper.", "Понятно", null, null);
                    return false;
                }
                title = "WebView2 установлен"; Invalidate();
                return true;
            }
            catch (OperationCanceledException) { ShowIdle(); return false; }
            catch (Exception e)
            {
                Log.W("webview2 install: " + e);
                ShowIdle(); title = "Не удалось установить WebView2: " + e.Message; Invalidate();
                return false;
            }
        }

        async Task Play()
        {
            Process proc; var started = DateTime.Now.AddSeconds(-2);
            bool firstRun = up.InteropMissing;
            Collect.Apply(up);
            try { SetBusy(true, up.IsSteam ? "Запуск через Steam…" : "Запуск игры…"); proc = await Task.Run(() => up.Launch()); }
            catch (Exception e) { title = "Не удалось запустить игру: " + e.Message; Invalidate(); return; }
            SetBusy(true, firstRun ? "Первый запуск после обновления: подготовка (несколько минут)…" : "Запуск игры…");
            action = MainAction.Running;
            var sw = Stopwatch.StartNew();
            while (!proc.HasExited)
            {
                proc.Refresh();
                if (proc.MainWindowHandle != IntPtr.Zero && sw.Elapsed.TotalSeconds > 1.5) {
                    Log.W($"game window shown after {sw.Elapsed.TotalSeconds:0}s (firstRun={firstRun})");
                    HideToTray(); title = "Игра запущена"; detail = ""; busy = false; await WaitExit(proc); return;
                }
                if (firstRun)
                {
                    var l = up.LastBepInExLine(started);
                    if (l != null && l.Length > 100) l = l.Substring(0, 100) + "…";
                    detail = $"{Fmt.Time(sw.Elapsed.TotalSeconds)} · " + (l ?? "BepInEx подготавливает файлы под новую версию игры. Это нужно один раз.");
                }
                Invalidate();
                await Task.Delay(500);
            }
            ShowIdle();
            title = sw.Elapsed.TotalSeconds < 15 ? $"Игра закрылась сразу после запуска (код {proc.ExitCode})" : "Игра закрыта";
            Log.W($"game exited code={proc.ExitCode} after {sw.Elapsed.TotalSeconds:0}s");
            Invalidate();
        }

        async Task WaitExit(Process proc)
        {
            while (!proc.HasExited) await Task.Delay(1000);
            int code = -1; try { code = proc.ExitCode; } catch { }
            Log.W($"game exited code={code}");
            ShowIdle(); title = "Игра закрыта";
            _ = Collect.Upload(up, cts.Token);
            if (!Visible) RestoreFromTray();
            Invalidate();
            // the game was running for a while: refresh update info
            try { await Refresh(allowSelfUpdate: true); } catch (Exception e) { Log.W("recheck: " + e.Message); }
        }

        void SetBusy(bool b, string t) { busy = b; title = t; detail = ""; frac = -1; action = b ? MainAction.Busy : action; Invalidate(); }

        void OnProg(Prog p)
        {
            if (p.Title != null) title = p.Title;
            frac = p.Fraction;
            detail = p.Detail ?? "";
            Invalidate();
        }

        bool forceClose;
        void OnClosingGuard(object s, FormClosingEventArgs e)
        {
            if (forceClose) { tray?.Dispose(); return; }
            if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; BeginInvoke(new Action(async () => await RequestClose())); return; }
            if (up.Critical) { e.Cancel = true; title = "Подождите, идёт замена файлов игры…"; Invalidate(); return; }
            cts.Cancel();
            tray?.Dispose();
        }

        void SaveState() { try { up.St.Save(); } catch { } }

        /// <summary>Close button / Alt+F4: ask (or use the saved choice) whether to hide to tray or exit.</summary>
        async Task RequestClose()
        {
            if (dlg != null && dlg.Title == "Закрыть лаунчер") return;
            var act = up.St.CloseAction;
            if (act != "tray" && act != "exit")
            {
                var d = Ask3("Закрыть лаунчер", "Свернуть лаунчер в трей (рядом с часами)?\nОн продолжит работу и сообщит о новых обновлениях.", "Свернуть в трей", "Выйти", "Отмена");
                dlg.Check = "Запомнить выбор и больше не спрашивать";
                var r = await d;
                if (r == 0) return;
                act = r == 1 ? "tray" : "exit";
                if (lastCheck) { up.St.CloseAction = act; SaveState(); Log.W("close action saved: " + act); }
            }
            if (act == "tray") HideToTray();
            else ExitApp();
        }
        bool lastCheck;

        void ExitApp()
        {
            if (up.Critical) { RestoreFromTray(); title = "Подождите, идёт замена файлов игры…"; Invalidate(); return; }
            forceClose = true; cts.Cancel(); tray?.Dispose(); Close();
        }

        // ------------------------------------------------------------- tray
        NotifyIcon tray;
        bool trayHintShown;

        void EnsureTray()
        {
            if (tray != null) return;
            var m = new ContextMenuStrip { Renderer = new DarkRenderer(), ShowImageMargin = false };
            m.Items.Add("Открыть лаунчер", null, (s, e) => RestoreFromTray());
            var play = new ToolStripMenuItem("Играть", null, async (s, e) => { RestoreFromTray(); await DoMain(); });
            m.Items.Add(play);
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("Выход", null, (s, e) => ExitApp());
            m.Opening += (s, e) => play.Visible = !busy && action == MainAction.Play;
            tray = new NotifyIcon { Icon = Icon, Text = "Muv-Luv Girls Garden X — лаунчер", ContextMenuStrip = m };
            tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) RestoreFromTray(); };
            tray.BalloonTipClicked += (s, e) => RestoreFromTray();
        }

        public void HideToTray()
        {
            EnsureTray();
            tray.Visible = true;
            Hide();
            Log.W("hidden to tray");
            if (!trayHintShown && !up.St.TrayHintShown)
            {
                trayHintShown = true; up.St.TrayHintShown = true; SaveState();
                tray.ShowBalloonTip(4000, "Лаунчер работает в трее", "Нажмите на значок, чтобы открыть его снова.", ToolTipIcon.Info);
            }
        }

        public void RestoreFromTray()
        {
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate(); BringToFront();
            if (tray != null) tray.Visible = false;
        }

        // second instance asks us to show up
        public static readonly int WM_SHOWME = RegisterWindowMessage("GGXLauncher_ShowMe");
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int RegisterWindowMessage(string s);
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_SHOWME && WM_SHOWME != 0) { RestoreFromTray(); return; }
            base.WndProc(ref m);
        }

        // periodic update check while hidden in tray
        readonly System.Windows.Forms.Timer trayCheck = new System.Windows.Forms.Timer { Interval = 3 * 60 * 60 * 1000 };
        async void TrayCheckTick()
        {
            if (Visible || busy || tray == null || !tray.Visible) return;
            try
            {
                await up.Check(new Progress<Prog>(_ => { }), cts.Token);
                ShowIdle();
                if (up.LauncherUpdateAvailable || action == MainAction.Update)
                    tray.ShowBalloonTip(6000, "Доступно обновление", up.LauncherUpdateAvailable ? "Вышла новая версия лаунчера." : up.Summary, ToolTipIcon.Info);
            }
            catch (Exception e) { Log.W("tray check: " + e.Message); }
        }

        // ------------------------------------------------------------- animation
        void Tick()
        {
            bool dirty = false;
            if (busy) { spin += 0.08f; dirty = true; }
            if (fade < 1f) { fade = Math.Min(1f, fade + 0.04f); dirty = true; }
            else if (DateTime.Now > nextSwap)
            {
                prevChara = chara; chara = (chara + 1) % charas.Length; fade = 0f; nextSwap = DateTime.Now.AddSeconds(9); dirty = true;
            }
            if (dirty) Invalidate();
        }

        // ------------------------------------------------------------- painting
        Font F(float size, FontStyle st = FontStyle.Bold) => new Font(fam, size, fam.IsStyleAvailable(st) ? st : FontStyle.Bold, GraphicsUnit.Pixel);

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.ScaleTransform(scale, scale);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            hit.Clear();

            g.DrawImage(bg, 0, 0, W, H);
            // soft vignette
            using (var b = new LinearGradientBrush(new Rectangle(0, 0, W, H), Color.FromArgb(70, 20, 10, 60), Color.FromArgb(0, 0, 0, 0), 0f)) g.FillRectangle(b, 0, 0, W, H);

            // characters (crossfade), shifted right so the left side stays readable
            var cr = new RectangleF(260, 0, W, H);
            if (fade < 1f && prevChara >= 0) DrawAlpha(g, charas[prevChara], cr, 1f - fade);
            DrawAlpha(g, charas[chara], cr, fade);

            // bottom panel
            using (var b = new LinearGradientBrush(new Rectangle(0, 470, W, 251), Color.FromArgb(0, Ink), Color.FromArgb(235, Ink), 90f)) g.FillRectangle(b, 0, 470, W, 250);
            // left diagonal band behind logo
            using (var path = new GraphicsPath())
            {
                path.AddPolygon(new[] { new PointF(0, 0), new PointF(560, 0), new PointF(470, 210), new PointF(0, 210) });
                using (var b = new LinearGradientBrush(new Rectangle(0, 0, 560, 210), Color.FromArgb(215, 255, 255, 255), Color.FromArgb(120, 255, 255, 255), 0f)) g.FillPath(b, path);
            }
            g.FillPolygon(new SolidBrush(Pink), new[] { new PointF(470, 210), new PointF(560, 0), new PointF(572, 0), new PointF(482, 210) });
            g.FillPolygon(new SolidBrush(Blue), new[] { new PointF(486, 210), new PointF(576, 0), new PointF(582, 0), new PointF(492, 210) });

            float lw = 420, lh = lw * logo.Height / logo.Width;
            g.DrawImage(logo, 34, 40, lw, lh);
            using (var f = F(22, FontStyle.Bold))
            {
                var badge = new RectangleF(40, 52 + lh, 196, 34);
                using (var bp = Skew(badge, 10)) using (var b = new LinearGradientBrush(badge, Pink, Blue, 0f)) g.FillPath(b, bp);
                Center(g, "РУССКАЯ ВЕРСИЯ", f, Brushes.White, badge);
                float bx2 = badge.Right + 8;
                if (up.IsSteam)
                {
                    var st = new RectangleF(bx2, badge.Y, 92, 34); bx2 = st.Right + 8;
                    using (var bp = Skew(st, 10)) using (var b = new SolidBrush(Color.FromArgb(27, 40, 56))) g.FillPath(b, bp);
                    Center(g, "STEAM", f, Brushes.White, st);
                }
                if (up.Cfg.IsDev)
                {
                    var dev = new RectangleF(bx2, badge.Y, 70, 34);
                    using (var bp = Skew(dev, 10)) using (var b = new SolidBrush(Color.FromArgb(255, 190, 40))) g.FillPath(b, bp);
                    Center(g, "DEV", f, new SolidBrush(Ink), dev);
                }
            }
            // translator credit
            {
                var cr2 = new RectangleF(40, 236, 212, 66);
                bool hov = hover == "site";
                hit["site"] = cr2;
                using (var b = new SolidBrush(hov ? Color.FromArgb(185, 40, 28, 70) : Color.FromArgb(150, 20, 14, 40))) FillRound(g, b, cr2, 26);
                var lr = new RectangleF(cr2.X + 5, cr2.Y + 10, 46, 46);
                if (tlLogo != null) g.DrawImage(tlLogo, lr);
                using (var f = F(12, FontStyle.Bold)) using (var b = new SolidBrush(Color.FromArgb(200, 230, 225, 250))) g.DrawString("ПЕРЕВОД", f, b, lr.Right + 8, cr2.Y + 6);
                using (var f = F(18, FontStyle.Bold)) g.DrawString("NightwhisperTL", f, Brushes.White, lr.Right + 7, cr2.Y + 20);
                using (var f = F(12)) using (var b = new SolidBrush(hov ? Pink : Color.FromArgb(185, 210, 200, 240))) g.DrawString("nightwhisper.moe", f, b, lr.Right + 8, cr2.Y + 44);
            }

            // window buttons
            DrawWinBtn(g, "close", new RectangleF(W - 46, 10, 36, 30), "✕");
            DrawWinBtn(g, "min", new RectangleF(W - 86, 10, 36, 30), "—");
            DrawWinBtn(g, "menu", new RectangleF(W - 126, 10, 36, 30), "⚙");
            DrawLinkBtn(g, "tg", new RectangleF(40, 354, 212, 34), "Telegram-канал", Color.FromArgb(42, 171, 238), icoTg, plane: true);
            DrawLinkBtn(g, "boosty", new RectangleF(40, 312, 212, 34), "Поддержать проект", Color.FromArgb(241, 95, 44), icoBoosty, plane: false);

            // status
            using (var f = F(20, FontStyle.Bold)) DrawShadowText(g, Ellipsize(g, title, f, 820), f, Brushes.White, 44, 598);
            var bar = new RectangleF(44, 632, 820, 8);
            using (var b = new SolidBrush(Color.FromArgb(70, 255, 255, 255))) FillRound(g, b, bar, 4);
            if (busy && frac >= 0)
            {
                var fr = new RectangleF(bar.X, bar.Y, Math.Max(8, bar.Width * (float)Math.Min(1, frac)), bar.Height);
                using (var b = new LinearGradientBrush(bar, Pink, Blue, 0f)) FillRound(g, b, fr, 4);
            }
            else if (busy)
            {
                float seg = 180, x = (float)((spin * 120) % (bar.Width + seg)) - seg;
                var fr = RectangleF.Intersect(bar, new RectangleF(bar.X + x, bar.Y, seg, bar.Height));
                if (fr.Width > 0) using (var b = new LinearGradientBrush(bar, Pink, Blue, 0f)) FillRound(g, b, fr, 4);
            }
            else
            {
                using (var b = new LinearGradientBrush(bar, Color.FromArgb(160, Pink), Color.FromArgb(160, Blue), 0f)) FillRound(g, b, bar, 4);
            }
            using (var f = F(15)) using (var br = new SolidBrush(Color.FromArgb(225, 235, 230, 255)))
            {
                var d = busy ? detail : summary;
                if (!string.IsNullOrEmpty(d)) g.DrawString(Ellipsize(g, d, f, 820), f, br, 44, 648);
            }
            using (var f = F(13)) using (var br = new SolidBrush(Color.FromArgb(150, 220, 215, 240))) g.DrawString(versions, f, br, 44, 688);

            // main button
            var mb = new RectangleF(908, 588, 330, 92);
            hit["main"] = mb;
            bool enabled = !busy && action != MainAction.Running && action != MainAction.None;
            string label = busy ? "ПОДОЖДИТЕ" : action switch
            {
                MainAction.Install => "УСТАНОВИТЬ",
                MainAction.Update => "ОБНОВИТЬ",
                MainAction.Play => "ИГРАТЬ",
                MainAction.Running => "ИГРА ЗАПУЩЕНА",
                MainAction.Retry => "ПОВТОРИТЬ",
                MainAction.Locate => "УКАЗАТЬ ПАПКУ",
                _ => "…"
            };
            using (var path = Skew(mb, 22))
            {
                Color a = enabled ? Pink : Color.FromArgb(110, 105, 130), c = enabled ? Blue : Color.FromArgb(80, 78, 100);
                if (enabled && hover == "main") { a = Light(a, pressed ? -0.1f : 0.15f); c = Light(c, pressed ? -0.1f : 0.15f); }
                using (var sh = Skew(new RectangleF(mb.X + 4, mb.Y + 6, mb.Width, mb.Height), 22)) using (var sb = new SolidBrush(Color.FromArgb(90, 0, 0, 0))) g.FillPath(sb, sh);
                using (var b = new LinearGradientBrush(mb, a, c, 0f)) g.FillPath(b, path);
                using (var hl = new LinearGradientBrush(mb, Color.FromArgb(70, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), 90f))
                using (var top = Skew(new RectangleF(mb.X, mb.Y, mb.Width, mb.Height / 2), 11)) g.FillPath(hl, top);
                using (var pen = new Pen(Color.FromArgb(enabled ? 230 : 120, 255, 255, 255), 2f)) g.DrawPath(pen, path);
            }
            using (var f = F(label.Length > 10 ? 26 : 34, FontStyle.Bold)) Center(g, label, f, Brushes.White, mb, shadow: true);

            if (settingsOpen) DrawSettings(g);
            if (dlg != null) DrawDialog(g);
        }

        // ------------------------------------------------------------- settings panel
        void Note(string s) { settingsNote = s; settingsNoteUntil = DateTime.Now.AddSeconds(8); Invalidate(); }

        void DrawBtn(Graphics g, string id, RectangleF r, string text, bool primary)
        {
            hit[id] = r;
            bool h = hover == id;
            using (var p = Skew(r, 10))
            {
                if (primary) using (var b = new LinearGradientBrush(r, h ? Light(Pink, .15f) : Pink, h ? Light(Blue, .15f) : Blue, 0f)) g.FillPath(b, p);
                else using (var b = new SolidBrush(h ? Color.FromArgb(110, 100, 150) : Color.FromArgb(72, 64, 104))) g.FillPath(b, p);
            }
            using (var f = F(16, FontStyle.Bold)) Center(g, text, f, Brushes.White, r);
        }

        int settingsTab;
        static readonly string[] SettingsTabs = { "Игра", "Русификатор", "Лаунчер", "Обновления", "Диагностика" };

        void DrawSettings(Graphics g)
        {
            using (var b = new SolidBrush(Color.FromArgb(190, 12, 8, 28))) g.FillRectangle(b, 0, 0, W, H);
            var box = new RectangleF(200, 80, 880, 560);
            using (var b = new SolidBrush(Color.FromArgb(248, 30, 24, 52))) FillRound(g, b, box, 14);
            using (var b = new LinearGradientBrush(box, Pink, Blue, 0f)) g.FillRectangle(b, box.X, box.Y, box.Width, 6);
            hit.Clear();
            hit["close"] = new RectangleF(W - 46, 10, 36, 30);
            using (var f = F(26, FontStyle.Bold)) g.DrawString("Настройки", f, Brushes.White, box.X + 30, box.Y + 26);
            var xr = new RectangleF(box.Right - 54, box.Y + 22, 36, 36);
            hit["set_close"] = xr;
            using (var b = new SolidBrush(hover == "set_close" ? Color.FromArgb(220, 232, 60, 90) : Color.FromArgb(60, 255, 255, 255))) FillRound(g, b, xr, 8);
            using (var f = new Font("Segoe UI Symbol", 16, FontStyle.Bold, GraphicsUnit.Pixel)) Center(g, "✕", f, Brushes.White, xr);

            // tabs (left column)
            float ty = box.Y + 86;
            for (int i = 0; i < SettingsTabs.Length; i++)
            {
                var r = new RectangleF(box.X + 18, ty + i * 54, 200, 46);
                var id = "set_tab" + i; hit[id] = r;
                bool sel = settingsTab == i, h = hover == id;
                if (sel) using (var b = new LinearGradientBrush(r, Color.FromArgb(200, Pink), Color.FromArgb(200, Blue), 0f)) FillRound(g, b, r, 8);
                else if (h) using (var b = new SolidBrush(Color.FromArgb(40, 255, 255, 255))) FillRound(g, b, r, 8);
                using (var f = F(17, FontStyle.Bold)) using (var b = new SolidBrush(sel || h ? Color.White : Color.FromArgb(190, 215, 210, 240)))
                using (var sf = new StringFormat { LineAlignment = StringAlignment.Center })
                    g.DrawString(SettingsTabs[i], f, b, new RectangleF(r.X + 16, r.Y, r.Width - 20, r.Height), sf);
            }
            using (var pen = new Pen(Color.FromArgb(40, 255, 255, 255))) g.DrawLine(pen, box.X + 236, box.Y + 80, box.X + 236, box.Bottom - 24);

            // content
            float lx = box.X + 262, cw = box.Right - 30 - lx, y = box.Y + 86;
            void head(string text, string sub)
            {
                using (var f = F(13, FontStyle.Bold)) using (var b = new SolidBrush(Pink)) g.DrawString(text, f, b, lx, y);
                y += 22;
                if (sub != null) { using (var f = F(17)) g.DrawString(Ellipsize(g, sub, f, cw), f, Brushes.White, lx, y); y += 28; }
            }
            void line(string text)
            {
                using (var f = F(14)) using (var b = new SolidBrush(Color.FromArgb(185, 215, 210, 240))) g.DrawString(Ellipsize(g, text, f, cw), f, b, lx, y);
                y += 22;
            }
            void gap(float d = 18) { y += d; }
            void sep() { using (var pen = new Pen(Color.FromArgb(35, 255, 255, 255))) g.DrawLine(pen, lx, y, lx + cw, y); y += 18; }

            switch (settingsTab)
            {
                case 0:
                    head(up.IsSteam ? "ПАПКА ИГРЫ (STEAM)" : "ПАПКА ИГРЫ", up.GameFolder);
                    line(up.GameInstalled ? "Игра найдена" : up.IsSteam ? "Игра в этой папке не найдена" : "Игра здесь пока не установлена");
                    gap(10);
                    DrawBtn(g, "set_move", new RectangleF(lx, y, 190, 46), up.IsSteam ? "Указать папку" : "Изменить папку", true);
                    DrawBtn(g, "set_open", new RectangleF(lx + 200, y, 160, 46), "Открыть", false);
                    if (up.IsSteam) DrawBtn(g, "set_steamfind", new RectangleF(lx + 370, y, 170, 46), "Найти в Steam", false);
                    y += 64; sep();
                    if (up.IsSteam)
                    {
                        line("Издание: Steam. Саму игру обновляет Steam, лаунчер ставит");
                        line("и обновляет только русификатор.");
                    }
                    else line("При смене папки лаунчер предложит перенести уже установленную игру.");
                    break;
                case 1:
                    bool on = up.TranslationEnabled;
                    head("РУСИФИКАТОР", up.GameInstalled ? (on ? "Включён" : "Выключен — игра запустится на английском") : "Игра не установлена");
                    line("Версия перевода: " + (up.St.TranslationVersion ?? "—"));
                    line("Компоненты BepInEx: " + (up.St.CoreVersion ?? "—"));
                    gap(10);
                    if (up.GameInstalled)
                    {
                        DrawBtn(g, "set_toggle", new RectangleF(lx, y, 170, 46), on ? "Выключить" : "Включить", !on);
                        DrawBtn(g, "set_reinstall", new RectangleF(lx + 180, y, 190, 46), "Переустановить", false);
                        y += 64;
                    }
                    {
                        bool help = !up.St.CollectOff;
                        var r = new RectangleF(lx, y, cw, 36); hit["set_collect"] = r;
                        var c = new RectangleF(r.X, r.Y + 7, 22, 22);
                        using (var pen = new Pen(help ? Pink : Color.FromArgb(hover == "set_collect" ? 220 : 140, 255, 255, 255), 2f)) g.DrawRectangle(pen, c.X, c.Y, c.Width, c.Height);
                        if (help) using (var pen = new Pen(Pink, 3f)) g.DrawLines(pen, new[] { new PointF(c.X + 5, c.Y + 11), new PointF(c.X + 9, c.Y + 16), new PointF(c.X + 17, c.Y + 6) });
                        using (var f = F(17)) using (var b = new SolidBrush(hover == "set_collect" ? Color.White : Color.FromArgb(225, 235, 230, 255)))
                        using (var sf = new StringFormat { LineAlignment = StringAlignment.Center })
                            g.DrawString("Помогать улучшать перевод", f, b, new RectangleF(c.Right + 12, r.Y, r.Width - 40, r.Height), sf);
                        y += 40;
                        line("Сцены, где остались реплики на английском, анонимно отправляются");
                        line("переводчикам — так их быстрее исправят. Передаётся только текст игры.");
                        int pend = Collect.Pending(up);
                        if (pend > 0) line("Ждут отправки: " + pend);
                    }
                    break;
                case 2:
                    head("ПРИ ЗАКРЫТИИ ОКНА", null);
                    gap(4);
                    void radio(string id, string text, bool sel)
                    {
                        var r = new RectangleF(lx, y, cw, 36); hit[id] = r;
                        var c = new RectangleF(r.X, r.Y + 7, 22, 22);
                        using (var pen = new Pen(sel ? Pink : Color.FromArgb(hover == id ? 220 : 140, 255, 255, 255), 2f)) g.DrawEllipse(pen, c);
                        if (sel) using (var b = new SolidBrush(Pink)) g.FillEllipse(b, c.X + 5, c.Y + 5, 12, 12);
                        using (var f = F(17)) using (var b = new SolidBrush(sel || hover == id ? Color.White : Color.FromArgb(200, 225, 220, 245)))
                        using (var sf = new StringFormat { LineAlignment = StringAlignment.Center })
                            g.DrawString(text, f, b, new RectangleF(c.Right + 12, r.Y, r.Width - 40, r.Height), sf);
                        y += 40;
                    }
                    var ca = up.St.CloseAction;
                    radio("set_close_ask", "Спрашивать каждый раз", ca != "tray" && ca != "exit");
                    radio("set_close_tray", "Сворачивать в трей (рядом с часами)", ca == "tray");
                    radio("set_close_exit", "Закрывать лаунчер", ca == "exit");
                    gap(8); sep();
                    line("В трее лаунчер раз в несколько часов проверяет обновления");
                    line("и сообщает о них. Во время игры он ждёт в трее и открывается");
                    line("снова, когда вы из неё выходите.");
                    break;
                case 3:
                    head("ВЕРСИИ", null);
                    line($"Лаунчер: {Program.Version.ToString(3)}" + (up.Cfg.IsDev ? "   (канал разработки)" : ""));
                    if (up.IsSteam) line("Игра: Steam-версия (обновляется через Steam)"); else line($"Игра: {Updater.Pretty(up.LocalBuild) ?? "—"}" + (up.Remote != null ? $"   ·   на Ero Labs: {Updater.Pretty(up.Remote.Build)}" : ""));
                    line($"Перевод: {up.St.TranslationVersion ?? "—"}" + (up.Man?.Translation != null ? $"   ·   на сервере: {up.Man.Translation.Version}" : ""));
                    if (up.ManifestError != null) line("Сервер перевода недоступен");
                    if (up.RemoteError != null) line("Ero Labs недоступен");
                    gap(10);
                    DrawBtn(g, "set_check", new RectangleF(lx, y, 190, 46), "Проверить", true);
                    DrawBtn(g, "set_notes", new RectangleF(lx + 200, y, 190, 46), "Что нового", false);
                    y += 64;
                    break;
                case 4:
                    head("ОТЧЁТ ДЛЯ РАЗРАБОТЧИКА", "Если что-то не работает");
                    line("Нажмите кнопку — подробный отчёт скопируется в буфер обмена.");
                    line("Вставьте его (Ctrl+V) в сообщение нам в Telegram.");
                    gap(10);
                    DrawBtn(g, "set_report", new RectangleF(lx, y, 260, 46), "Скопировать отчёт", true);
                    y += 64;
                    break;
            }

            if (settingsNote != null && DateTime.Now < settingsNoteUntil)
                using (var f = F(15, FontStyle.Bold)) using (var b = new SolidBrush(Color.FromArgb(120, 230, 160)))
                    g.DrawString(Ellipsize(g, settingsNote, f, cw), f, b, lx, box.Bottom - 50);
        }

        // ------------------------------------------------------------- modal dialog
        class Dlg { public string Title, Text, Yes, Alt, No, Check; public bool Checked; public TaskCompletionSource<int> Tcs = new TaskCompletionSource<int>(); }
        Dlg dlg;

        async Task<bool> Ask(string title, string text, string yes, string no) => await Ask3(title, text, yes, null, no) == 1;

        /// <summary>Returns 1 = yes, 2 = alt, 0 = no/cancel.</summary>
        Task<int> Ask3(string title, string text, string yes, string alt, string no)
        {
            dlg?.Tcs.TrySetResult(0);
            dlg = new Dlg { Title = title, Text = text, Yes = yes, Alt = alt, No = no };
            hover = null; Invalidate();
            return dlg.Tcs.Task;
        }

        void Answer(int v) { var d = dlg; dlg = null; lastCheck = d?.Checked ?? false; Invalidate(); d?.Tcs.TrySetResult(v); }

        void DrawDialog(Graphics g)
        {
            using (var b = new SolidBrush(Color.FromArgb(200, 12, 8, 28))) g.FillRectangle(b, 0, 0, W, H);
            float tw = 560;
            SizeF ts;
            using (var f = F(18)) ts = g.MeasureString(dlg.Text, f, (int)tw);
            float bh = 26 + 44 + 14 + ts.Height + 30 + 62 + 34 + (dlg.Check != null ? 44 : 0);
            var box = new RectangleF(340, Math.Max(40, (H - bh) / 2), 600, bh);
            using (var b = new SolidBrush(Color.FromArgb(245, 30, 24, 52))) FillRound(g, b, box, 14);
            using (var b = new LinearGradientBrush(box, Pink, Blue, 0f)) g.FillRectangle(b, box.X, box.Y, box.Width, 6);
            using (var f = F(28, FontStyle.Bold)) Center(g, dlg.Title, f, Brushes.White, new RectangleF(box.X, box.Y + 26, box.Width, 44));
            bool list = dlg.Text.Contains("\n•");
            using (var f = F(18)) using (var br = new SolidBrush(Color.FromArgb(230, 235, 230, 255)))
            {
                var tr = new RectangleF(box.X + 20, box.Y + 84, box.Width - 40, ts.Height + 6);
                if (list) using (var sf = new StringFormat()) g.DrawString(dlg.Text, f, br, new RectangleF(box.X + 20 + (box.Width - 40 - tw) / 2, tr.Y, tw + 4, tr.Height), sf);
                else Center(g, dlg.Text, f, br, tr);
            }
            float by = box.Bottom - 34 - 62;
            RectangleF yes, no, alt = RectangleF.Empty, chk = RectangleF.Empty;
            if (dlg.Check != null) chk = new RectangleF(box.X + 40, by - 48, box.Width - 80, 32);
            if (dlg.No == null) { yes = new RectangleF(box.X + 175, by, 250, 62); no = RectangleF.Empty; }
            else if (dlg.Alt == null) { yes = new RectangleF(box.X + 48, by, 250, 62); no = new RectangleF(box.X + 318, by, 234, 62); }
            else { yes = new RectangleF(box.X + 30, by, 180, 62); alt = new RectangleF(box.X + 218, by, 180, 62); no = new RectangleF(box.X + 406, by, 164, 62); }
            hit.Clear(); hit["dlg_yes"] = yes; if (dlg.No != null) hit["dlg_no"] = no;
            if (dlg.Check != null)
            {
                hit["dlg_check"] = chk;
                var cb = new RectangleF(chk.X, chk.Y + 5, 22, 22);
                using (var b = new SolidBrush(dlg.Checked ? Pink : Color.FromArgb(hover == "dlg_check" ? 90 : 50, 255, 255, 255))) FillRound(g, b, cb, 5);
                if (dlg.Checked) using (var pen = new Pen(Color.White, 2.6f)) g.DrawLines(pen, new[] { new PointF(cb.X + 5, cb.Y + 11), new PointF(cb.X + 9.5f, cb.Y + 16), new PointF(cb.X + 17, cb.Y + 6) });
                using (var f = F(16)) using (var b = new SolidBrush(Color.FromArgb(220, 235, 230, 255))) using (var sf = new StringFormat { LineAlignment = StringAlignment.Center })
                    g.DrawString(dlg.Check, f, b, new RectangleF(cb.Right + 10, chk.Y, chk.Width - 40, chk.Height), sf);
            }
            using (var p = Skew(yes, 14)) using (var b = new LinearGradientBrush(yes, hover == "dlg_yes" ? Light(Pink, .15f) : Pink, hover == "dlg_yes" ? Light(Blue, .15f) : Blue, 0f)) g.FillPath(b, p);
            if (dlg.No != null) using (var p = Skew(no, 14)) using (var b = new SolidBrush(hover == "dlg_no" ? Color.FromArgb(110, 100, 140) : Color.FromArgb(80, 74, 105))) g.FillPath(b, p);
            if (dlg.Alt != null)
            {
                hit["dlg_alt"] = alt;
                using (var p = Skew(alt, 14)) using (var b = new SolidBrush(hover == "dlg_alt" ? Color.FromArgb(130, 118, 170) : Color.FromArgb(100, 90, 135))) g.FillPath(b, p);
            }
            using (var f = F(dlg.Alt == null ? 20 : 18, FontStyle.Bold))
            {
                Center(g, dlg.Yes, f, Brushes.White, yes); if (dlg.No != null) Center(g, dlg.No, f, Brushes.White, no);
                if (dlg.Alt != null) Center(g, dlg.Alt, f, Brushes.White, alt);
            }
        }

        void DrawLinkBtn(Graphics g, string id, RectangleF r, string text, Color accent, Image icon, bool plane)
        {
            hit[id] = r;
            bool h = hover == id;
            using (var sh = new SolidBrush(Color.FromArgb(60, 0, 0, 0))) FillRound(g, sh, new RectangleF(r.X + 1, r.Y + 2, r.Width, r.Height), r.Height / 2);
            using (var b = new SolidBrush(h ? accent : Color.FromArgb(235, 255, 255, 255))) FillRound(g, b, r, r.Height / 2);
            var ic = new RectangleF(r.X + 4, r.Y + 4, r.Height - 8, r.Height - 8);
            if (icon != null)
            {
                using (var clip = new GraphicsPath()) { clip.AddEllipse(ic); var st = g.Save(); g.SetClip(clip); g.DrawImage(icon, ic); g.Restore(st); }
                if (h) using (var pen = new Pen(Color.White, 1.5f)) g.DrawEllipse(pen, ic);
            }
            else
            {
                using (var b = new SolidBrush(h ? Color.White : accent)) g.FillEllipse(b, ic);
                var fg = h ? accent : Color.White;
                var c = new RectangleF(ic.X + 6, ic.Y + 6, ic.Width - 12, ic.Height - 12);
                using (var b = new SolidBrush(fg))
                {
                    if (plane) g.FillPolygon(b, new[] { new PointF(c.X, c.Y + c.Height * .45f), new PointF(c.Right, c.Y), new PointF(c.X + c.Width * .7f, c.Bottom), new PointF(c.X + c.Width * .4f, c.Y + c.Height * .6f) });
                    else
                        using (var path = new GraphicsPath())
                        {
                            float w = c.Width;
                            path.AddArc(c.X, c.Y, w / 2, w / 2, 135, 225); path.AddArc(c.X + w / 2, c.Y, w / 2, w / 2, 180, 225);
                            path.AddLine(c.X + w - 1, c.Y + w * .42f, c.X + w / 2, c.Y + w * .95f); path.CloseFigure(); g.FillPath(b, path);
                        }
                }
            }
            using (var f = F(15, FontStyle.Bold)) using (var b = new SolidBrush(h ? Color.White : Ink))
            using (var sf = new StringFormat { LineAlignment = StringAlignment.Center, Alignment = StringAlignment.Center })
                g.DrawString(text, f, b, new RectangleF(ic.Right + 2, r.Y, r.Right - ic.Right - 8, r.Height), sf);
        }

        void LoadLinkIcons()
        {
            async void load(string key, string url, Action<Image> set)
            {
                try
                {
                    var dir = Path.Combine(Paths.Cache, "icons"); Directory.CreateDirectory(dir);
                    var f = Path.Combine(dir, key + ".png");
                    if (!File.Exists(f) || (DateTime.Now - File.GetLastWriteTime(f)).TotalDays > 30)
                    {
                        var bytes = await Net.Http.GetByteArrayAsync(url);
                        File.WriteAllBytes(f, bytes);
                    }
                    set(Image.FromStream(new MemoryStream(File.ReadAllBytes(f))));
                    Invalidate();
                }
                catch (Exception e) { Log.W($"icon {key}: {e.Message}"); }
            }
            load("boosty", "https://boosty.to/apple-touch-icon-120x120.png", i => icoBoosty = i);
            load("telegram", "https://telegram.org/img/apple-touch-icon.png", i => icoTg = i);
        }

        static void OpenUrl(string url) { try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch (Exception e) { Log.W("url: " + e.Message); } }

        // ------------------------------------------------------------- settings
        async Task ChangeFolder()
        {
            if (busy) return;
            var cur = up.GameFolder;

            var picked = FolderPicker.Pick(this, up.IsSteam ? "Укажите папку Steam-версии игры" : "Выберите папку для игры", Directory.Exists(cur) ? Path.GetDirectoryName(cur.TrimEnd('\\')) : Paths.Root);
            if (picked == null) return;
            string target;
            try { target = Updater.ResolveTarget(picked); }
            catch (Exception e) { title = "Не удалось открыть папку: " + e.Message; Invalidate(); return; }
            if (Updater.SamePath(target, cur)) { title = "Игра уже находится в этой папке"; Invalidate(); return; }

            bool adopting = File.Exists(Path.Combine(target, Config.GameExe)) || (up.IsSteam && Steam.FindUnityExe(target) != null);
            bool move = false;
            if (up.IsSteam && !adopting) { title = "В этой папке нет игры. Укажите папку Steam-версии игры"; Invalidate(); return; }
            if (up.IsSteam) { }
            else if (adopting)
            {
                if (!await Ask("Папка игры", "В выбранной папке уже есть игра:\n" + target + "\n\nИспользовать её? Лаунчер проверит версию и перевод.", "Использовать", "Отмена")) return;
            }
            else if (up.GameInstalled)
            {
                var r = await Ask3("Перенос игры", "Новая папка игры:\n" + target + "\n\nПеренести туда уже установленную игру?\nИначе игру нужно будет скачать заново.",
                    "Перенести", "Не переносить", "Отмена");
                if (r == 0) return;
                move = r == 1;
                if (move)
                {
                    long need = 0;
                    try { need = new DirectoryInfo(cur).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length); } catch { }
                    if (!string.Equals(Path.GetPathRoot(cur), Path.GetPathRoot(target), StringComparison.OrdinalIgnoreCase) && FsUtil.FreeSpace(target) < need + (200L << 20))
                    { title = $"Недостаточно места: нужно {Fmt.Size(need)}"; Invalidate(); return; }
                }
            }
            SetBusy(true, "Смена папки игры…");
            try { await up.ChangeGameDir(target, move, new Progress<Prog>(OnProg), cts.Token); if (up.IsSteam) await Refresh(false); ShowIdle(); title = "Папка игры: " + target; }
            catch (Exception e) { Log.W("move: " + e); ShowIdle(); title = "Ошибка: " + e.Message; }
            Invalidate();
        }

        void DrawWinBtn(Graphics g, string id, RectangleF r, string glyph)
        {
            hit[id] = r;
            var bgc = hover == id ? (id == "close" ? Color.FromArgb(220, 232, 60, 90) : Color.FromArgb(200, 255, 255, 255)) : Color.FromArgb(120, 255, 255, 255);
            using (var b = new SolidBrush(bgc)) FillRound(g, b, r, 6);
            using (var f = new Font("Segoe UI Symbol", 13, FontStyle.Bold, GraphicsUnit.Pixel))
                Center(g, glyph, f, new SolidBrush(hover == id && id == "close" ? Color.White : Ink), r);
        }

        static void DrawAlpha(Graphics g, Image img, RectangleF r, float a)
        {
            if (a <= 0.01f) return;
            if (a >= 0.99f) { g.DrawImage(img, r); return; }
            using (var ia = new System.Drawing.Imaging.ImageAttributes())
            {
                ia.SetColorMatrix(new System.Drawing.Imaging.ColorMatrix { Matrix33 = a });
                g.DrawImage(img, Rectangle.Round(r), 0, 0, img.Width, img.Height, GraphicsUnit.Pixel, ia);
            }
        }

        static GraphicsPath Skew(RectangleF r, float k)
        {
            var p = new GraphicsPath();
            p.AddPolygon(new[] { new PointF(r.X + k, r.Y), new PointF(r.Right, r.Y), new PointF(r.Right - k, r.Bottom), new PointF(r.X, r.Bottom) });
            return p;
        }

        static void FillRound(Graphics g, Brush b, RectangleF r, float rad)
        {
            rad = Math.Min(rad, Math.Min(r.Width, r.Height) / 2);
            if (rad < 0.5f) { g.FillRectangle(b, r); return; }
            using (var p = new GraphicsPath())
            {
                float d = rad * 2;
                p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
                p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
                p.CloseFigure(); g.FillPath(b, p);
            }
        }

        static void Center(Graphics g, string s, Font f, Brush b, RectangleF r, bool shadow = false)
        {
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                if (shadow) using (var sb = new SolidBrush(Color.FromArgb(90, 0, 0, 0))) g.DrawString(s, f, sb, new RectangleF(r.X + 2, r.Y + 2, r.Width, r.Height), sf);
                g.DrawString(s, f, b, r, sf);
            }
        }

        static void DrawShadowText(Graphics g, string s, Font f, Brush b, float x, float y)
        {
            using (var sb = new SolidBrush(Color.FromArgb(140, 0, 0, 0))) g.DrawString(s, f, sb, x + 1.5f, y + 1.5f);
            g.DrawString(s, f, b, x, y);
        }

        static string Ellipsize(Graphics g, string s, Font f, float w)
        {
            if (string.IsNullOrEmpty(s) || g.MeasureString(s, f).Width <= w) return s;
            while (s.Length > 4 && g.MeasureString(s + "…", f).Width > w) s = s.Substring(0, s.Length - 1);
            return s + "…";
        }

        static Color Light(Color c, float k)
        {
            int f(int v) => Math.Max(0, Math.Min(255, (int)(k >= 0 ? v + (255 - v) * k : v * (1 + k))));
            return Color.FromArgb(c.A, f(c.R), f(c.G), f(c.B));
        }

        // ------------------------------------------------------------- input
        string HitTest(Point p)
        {
            var q = new PointF(p.X / scale, p.Y / scale);
            foreach (var kv in hit) if (kv.Value.Contains(q)) return kv.Key;
            return null;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            var h = HitTest(e.Location);
            if (h != hover) { hover = h; Cursor = h != null ? Cursors.Hand : Cursors.Default; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e) { hover = null; Invalidate(); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            var h = HitTest(e.Location);
            if (h == null) { ReleaseCapture(); SendMessage(Handle, 0xA1, (IntPtr)2, IntPtr.Zero); return; }
            pressed = true; Invalidate();
        }

        protected override async void OnMouseUp(MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            pressed = false;
            var h = HitTest(e.Location);
            Invalidate();
            switch (h)
            {
                case "close": await RequestClose(); break;
                case "dlg_check": if (dlg != null) { dlg.Checked = !dlg.Checked; Invalidate(); } break;
                case "set_close_ask": up.St.CloseAction = null; SaveState(); Invalidate(); break;
                case "set_close_tray": up.St.CloseAction = "tray"; SaveState(); Invalidate(); break;
                case "set_close_exit": up.St.CloseAction = "exit"; SaveState(); Invalidate(); break;
                case "min": WindowState = FormWindowState.Minimized; break;
                case "menu": if (!busy) { settingsOpen = true; settingsNote = null; Invalidate(); } break;
                case "set_close": settingsOpen = false; Invalidate(); break;
                case "set_tab0": case "set_tab1": case "set_tab2": case "set_tab3": case "set_tab4":
                    settingsTab = h[7] - '0'; settingsNote = null; Invalidate(); break;
                case "set_move": settingsOpen = false; Invalidate(); await ChangeFolder(); break;
                case "set_steamfind":
                    {
                        var f = Steam.FindGame();
                        if (f == null) { Note("Игра не найдена в библиотеках Steam"); break; }
                        settingsOpen = false; SetBusy(true, "Смена папки игры…");
                        try { await up.ChangeGameDir(f, false, new Progress<Prog>(OnProg), cts.Token); } catch (Exception ex) { Log.W("steamfind: " + ex); }
                        await Refresh(false);
                        break;
                    }
                case "set_open": try { Process.Start("explorer.exe", "\"" + up.GameFolder + "\""); } catch { } break;
                case "set_collect":
                    up.St.CollectOff = !up.St.CollectOff; SaveState(); Collect.Apply(up);
                    Log.W("collect " + (up.St.CollectOff ? "off" : "on")); Invalidate(); break;
                case "set_toggle":
                    if (up.GameRunning) { Note("Закройте игру, чтобы переключить русификатор"); break; }
                    up.TranslationEnabled = !up.TranslationEnabled; Log.W("translation enabled = " + up.TranslationEnabled); ShowIdle(); break;
                case "set_reinstall":
                    if (up.Man == null) { Note("Нет связи с сервером перевода"); break; }
                    settingsOpen = false; up.ReinstallTranslation(); action = MainAction.Update; await DoMain(); break;
                case "set_check": settingsOpen = false; await Refresh(true); break;
                case "set_notes": await ShowNotes(false); break;
                case "set_report":
                    try { Clipboard.SetText(up.BuildReport()); Note("Отчёт скопирован в буфер обмена — вставьте его в сообщение (Ctrl+V)"); }
                    catch (Exception ex) { Note("Не удалось скопировать: " + ex.Message); }
                    break;
                case "main": await DoMain(); break;
                case "dlg_yes": Answer(1); break;
                case "dlg_alt": Answer(2); break;
                case "dlg_no": Answer(0); break;
                case "boosty": OpenUrl("https://boosty.to/nightwhispertl/donate"); break;
                case "tg": OpenUrl("https://t.me/NightwhisperTL"); break;
                case "site": OpenUrl("https://nightwhisper.moe"); break;
            }
        }

        [DllImport("user32.dll")] static extern bool ReleaseCapture();
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);

        protected override CreateParams CreateParams
        {
            get { var cp = base.CreateParams; cp.ClassStyle |= 0x20000; /* CS_DROPSHADOW */ cp.Style |= 0x20000; /* WS_MINIMIZEBOX */ return cp; }
        }

        class DarkRenderer : ToolStripProfessionalRenderer
        {
            public DarkRenderer() : base(new DarkColors()) { RoundedEdges = false; }
            protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
            {
                e.TextColor = e.Item.Enabled ? Color.White : Color.FromArgb(120, 120, 140);
                base.OnRenderItemText(e);
            }
            protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e) { }
        }
        class DarkColors : ProfessionalColorTable
        {
            public override Color ToolStripDropDownBackground => Color.FromArgb(34, 28, 56);
            public override Color MenuItemSelected => Color.FromArgb(70, 58, 110);
            public override Color MenuItemBorder => Color.FromArgb(255, 72, 140);
            public override Color MenuBorder => Color.FromArgb(255, 72, 140);
            public override Color SeparatorDark => Color.FromArgb(80, 70, 120);
            public override Color SeparatorLight => Color.FromArgb(34, 28, 56);
            public override Color ImageMarginGradientBegin => Color.FromArgb(34, 28, 56);
            public override Color ImageMarginGradientMiddle => Color.FromArgb(34, 28, 56);
            public override Color ImageMarginGradientEnd => Color.FromArgb(34, 28, 56);
        }
    }

    static class Res
    {
        static readonly Assembly A = Assembly.GetExecutingAssembly();
        public static Image Img(string name)
        {
            using (var s = A.GetManifestResourceStream(name)) return Image.FromStream(new MemoryStream(ReadAll(s)));
        }
        static byte[] ReadAll(Stream s) { var m = new MemoryStream(); s.CopyTo(m); return m.ToArray(); }

        static IntPtr fontMem;
        public static PrivateFontCollection Fonts()
        {
            var pfc = new PrivateFontCollection();
            try
            {
                byte[] data;
                using (var s = A.GetManifestResourceStream("font.ttf")) data = ReadAll(s);
                fontMem = Marshal.AllocCoTaskMem(data.Length);
                Marshal.Copy(data, 0, fontMem, data.Length);
                pfc.AddMemoryFont(fontMem, data.Length);
                uint n = 0; AddFontMemResourceEx(fontMem, (uint)data.Length, IntPtr.Zero, ref n);
            }
            catch (Exception e) { Log.W("font: " + e.Message); }
            return pfc;
        }
        [DllImport("gdi32.dll")] static extern IntPtr AddFontMemResourceEx(IntPtr pbFont, uint cbFont, IntPtr pdv, ref uint pcFonts);
    }
}
