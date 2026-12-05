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
        ContextMenuStrip menu;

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

            bg = Res.Img("bg.jpg"); logo = Res.Img("logo.png");
            for (int i = 0; i < 5; i++) charas[i] = Res.Img($"chara{i + 1}.png");
            chara = new Random().Next(5);
            nextSwap = DateTime.Now.AddSeconds(9);
            pfc = Res.Fonts(); fam = pfc.Families.Length > 0 ? pfc.Families[0] : FontFamily.GenericSansSerif;

            anim.Tick += (s, e) => Tick();
            anim.Start();
            BuildMenu();

            Shown += async (s, e) =>
            {
                if (!up.St.AgeConfirmed)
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
                        $"Доступен лаунчер {L.Version} (у вас {Program.Version.ToString(3)})." + (L.Size > 0 ? $"\nРазмер загрузки: {Fmt.Size(L.Size)}." : "") +
                        (string.IsNullOrEmpty(L.Notes) ? "" : "\n\n" + L.Notes) + "\n\nПосле обновления лаунчер перезапустится.", "Обновить", "Позже"))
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
                case MainAction.Running: return;
                case MainAction.Play: await Play(); return;
                case MainAction.Install:
                case MainAction.Update:
                    if (!await Ask(action == MainAction.Install ? "Установка игры" : "Обновление", up.DownloadPlan(), "Скачать", "Отмена")) return;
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

        async Task Play()
        {
            Process proc; var started = DateTime.Now.AddSeconds(-2);
            bool firstRun = up.InteropMissing;
            try { proc = up.Launch(); }
            catch (Exception e) { title = "Не удалось запустить игру: " + e.Message; Invalidate(); return; }
            SetBusy(true, firstRun ? "Первый запуск после обновления: подготовка (несколько минут)…" : "Запуск игры…");
            action = MainAction.Running;
            var sw = Stopwatch.StartNew();
            while (!proc.HasExited)
            {
                proc.Refresh();
                if (proc.MainWindowHandle != IntPtr.Zero && sw.Elapsed.TotalSeconds > 1.5) { forceClose = true; Close(); return; }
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
            Invalidate();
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
            if (forceClose) return;
            if (up.Critical) { e.Cancel = true; title = "Подождите, идёт замена файлов игры…"; Invalidate(); return; }
            cts.Cancel();
        }

        // ------------------------------------------------------------- menu
        void BuildMenu()
        {
            menu = new ContextMenuStrip { Renderer = new DarkRenderer(), ShowImageMargin = false, Font = new Font(fam, 10f * scale, fam.IsStyleAvailable(FontStyle.Regular) ? FontStyle.Regular : FontStyle.Bold) };
            var settings = new ToolStripMenuItem("Настройки…", null, async (s, e) => await Settings());
            var openDir = new ToolStripMenuItem("Открыть папку игры", null, (s, e) => { try { Process.Start("explorer.exe", "\"" + up.GameFolder + "\""); } catch { } });
            var toggle = new ToolStripMenuItem("Русификатор включён") { CheckOnClick = false };
            toggle.Click += (s, e) => { if (busy || up.GameRunning) return; up.TranslationEnabled = !up.TranslationEnabled; ShowIdle(); };
            var reinstall = new ToolStripMenuItem("Переустановить перевод", null, async (s, e) =>
            {
                if (busy) return;
                if (up.Man == null) { title = "Нет связи с сервером перевода"; Invalidate(); return; }
                up.ReinstallTranslation(); action = MainAction.Update; await DoMain();
            });
            var check = new ToolStripMenuItem("Проверить обновления", null, async (s, e) => { if (!busy) await Refresh(true); });
            var log = new ToolStripMenuItem("Открыть журнал лаунчера", null, (s, e) => { try { Process.Start("notepad.exe", "\"" + Paths.LogFile + "\""); } catch { } });
            menu.Items.AddRange(new ToolStripItem[] { settings, new ToolStripSeparator(), openDir, toggle, reinstall, check, new ToolStripSeparator(), log });
            menu.Opening += (s, e) =>
            {
                toggle.Text = up.TranslationEnabled ? "✓  Русификатор включён" : "✗  Русификатор выключен"; toggle.Enabled = up.GameInstalled && !busy;
                reinstall.Enabled = up.GameInstalled && !busy; check.Enabled = !busy;
                openDir.Enabled = Directory.Exists(up.GameFolder); settings.Enabled = !busy;
            };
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
            }

            // window buttons
            DrawWinBtn(g, "close", new RectangleF(W - 46, 10, 36, 30), "✕");
            DrawWinBtn(g, "min", new RectangleF(W - 86, 10, 36, 30), "—");
            DrawWinBtn(g, "menu", new RectangleF(W - 126, 10, 36, 30), "☰");
            DrawLinkBtn(g, "tg", new RectangleF(W - 250, 10, 114, 30), "Telegram", Color.FromArgb(42, 171, 238), plane: true);
            DrawLinkBtn(g, "boosty", new RectangleF(W - 404, 10, 146, 30), "Поддержать", Color.FromArgb(241, 95, 44), plane: false);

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

            if (dlg != null) DrawDialog(g);
        }

        // ------------------------------------------------------------- modal dialog
        class Dlg { public string Title, Text, Yes, Alt, No; public TaskCompletionSource<int> Tcs = new TaskCompletionSource<int>(); }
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

        void Answer(int v) { var d = dlg; dlg = null; Invalidate(); d?.Tcs.TrySetResult(v); }

        void DrawDialog(Graphics g)
        {
            using (var b = new SolidBrush(Color.FromArgb(200, 12, 8, 28))) g.FillRectangle(b, 0, 0, W, H);
            float tw = 560;
            SizeF ts;
            using (var f = F(18)) ts = g.MeasureString(dlg.Text, f, (int)tw);
            float bh = 26 + 44 + 14 + ts.Height + 30 + 62 + 34;
            var box = new RectangleF(340, Math.Max(40, (H - bh) / 2), 600, bh);
            using (var b = new SolidBrush(Color.FromArgb(245, 30, 24, 52))) FillRound(g, b, box, 14);
            using (var b = new LinearGradientBrush(box, Pink, Blue, 0f)) g.FillRectangle(b, box.X, box.Y, box.Width, 6);
            using (var f = F(28, FontStyle.Bold)) Center(g, dlg.Title, f, Brushes.White, new RectangleF(box.X, box.Y + 26, box.Width, 44));
            using (var f = F(18)) using (var br = new SolidBrush(Color.FromArgb(230, 235, 230, 255)))
                Center(g, dlg.Text, f, br, new RectangleF(box.X + 20, box.Y + 84, box.Width - 40, ts.Height + 6));
            float by = box.Bottom - 34 - 62;
            RectangleF yes, no, alt = RectangleF.Empty;
            if (dlg.Alt == null) { yes = new RectangleF(box.X + 48, by, 250, 62); no = new RectangleF(box.X + 318, by, 234, 62); }
            else { yes = new RectangleF(box.X + 30, by, 180, 62); alt = new RectangleF(box.X + 218, by, 180, 62); no = new RectangleF(box.X + 406, by, 164, 62); }
            hit.Clear(); hit["dlg_yes"] = yes; hit["dlg_no"] = no; hit["close"] = new RectangleF(W - 46, 10, 36, 30);
            using (var p = Skew(yes, 14)) using (var b = new LinearGradientBrush(yes, hover == "dlg_yes" ? Light(Pink, .15f) : Pink, hover == "dlg_yes" ? Light(Blue, .15f) : Blue, 0f)) g.FillPath(b, p);
            using (var p = Skew(no, 14)) using (var b = new SolidBrush(hover == "dlg_no" ? Color.FromArgb(110, 100, 140) : Color.FromArgb(80, 74, 105))) g.FillPath(b, p);
            if (dlg.Alt != null)
            {
                hit["dlg_alt"] = alt;
                using (var p = Skew(alt, 14)) using (var b = new SolidBrush(hover == "dlg_alt" ? Color.FromArgb(130, 118, 170) : Color.FromArgb(100, 90, 135))) g.FillPath(b, p);
            }
            using (var f = F(dlg.Alt == null ? 20 : 18, FontStyle.Bold))
            {
                Center(g, dlg.Yes, f, Brushes.White, yes); Center(g, dlg.No, f, Brushes.White, no);
                if (dlg.Alt != null) Center(g, dlg.Alt, f, Brushes.White, alt);
            }
        }

        void DrawLinkBtn(Graphics g, string id, RectangleF r, string text, Color accent, bool plane)
        {
            hit[id] = r;
            bool h = hover == id;
            using (var b = new SolidBrush(h ? accent : Color.FromArgb(150, 255, 255, 255))) FillRound(g, b, r, 15);
            var ic = new RectangleF(r.X + 8, r.Y + 5, 20, 20);
            var fg = h ? Color.White : accent;
            if (plane)
            {
                // generic paper plane
                using (var b = new SolidBrush(fg))
                    g.FillPolygon(b, new[] { new PointF(ic.X + 1, ic.Y + 9), new PointF(ic.Right - 1, ic.Y + 2), new PointF(ic.X + 14, ic.Bottom - 2), new PointF(ic.X + 8, ic.Y + 12) });
                using (var pen = new Pen(h ? accent : Color.White, 1.4f)) g.DrawLine(pen, ic.X + 8, ic.Y + 12, ic.Right - 2, ic.Y + 3);
            }
            else
            {
                // heart
                using (var path = new GraphicsPath())
                {
                    float x = ic.X + 1, y = ic.Y + 2, w = 18;
                    path.AddArc(x, y, w / 2, w / 2, 135, 225);
                    path.AddArc(x + w / 2, y, w / 2, w / 2, 180, 225);
                    path.AddLine(x + w - 1.3f, y + w * 0.42f, x + w / 2, y + w * 0.95f);
                    path.CloseFigure();
                    using (var b = new SolidBrush(fg)) g.FillPath(b, path);
                }
            }
            using (var f = F(14, FontStyle.Bold)) using (var b = new SolidBrush(h ? Color.White : Ink))
            using (var sf = new StringFormat { LineAlignment = StringAlignment.Center })
                g.DrawString(text, f, b, new RectangleF(r.X + 32, r.Y, r.Width - 36, r.Height), sf);
        }

        static void OpenUrl(string url) { try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch (Exception e) { Log.W("url: " + e.Message); } }

        // ------------------------------------------------------------- settings
        async Task Settings()
        {
            if (busy) return;
            var cur = up.GameFolder;
            var where = up.GameInstalled ? cur : cur + "\n(игра здесь пока не установлена)";
            if (!await Ask("Настройки", "Папка игры:\n" + where, "Изменить папку", "Закрыть")) return;

            var picked = FolderPicker.Pick(this, "Выберите папку для игры", Directory.Exists(cur) ? Path.GetDirectoryName(cur.TrimEnd('\\')) : Paths.Root);
            if (picked == null) return;
            string target;
            try { target = Updater.ResolveTarget(picked); }
            catch (Exception e) { title = "Не удалось открыть папку: " + e.Message; Invalidate(); return; }
            if (Updater.SamePath(target, cur)) { title = "Игра уже находится в этой папке"; Invalidate(); return; }

            bool adopting = File.Exists(Path.Combine(target, Config.GameExe));
            bool move = false;
            if (adopting)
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
            try { await up.ChangeGameDir(target, move, new Progress<Prog>(OnProg), cts.Token); ShowIdle(); title = "Папка игры: " + target; }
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
                case "close": Close(); break;
                case "min": WindowState = FormWindowState.Minimized; break;
                case "menu": menu.Show(this, new Point((int)((W - 126) * scale), (int)(44 * scale))); break;
                case "main": await DoMain(); break;
                case "dlg_yes": Answer(1); break;
                case "dlg_alt": Answer(2); break;
                case "dlg_no": Answer(0); break;
                case "boosty": OpenUrl("https://boosty.to/nightwhispertl/donate"); break;
                case "tg": OpenUrl("https://t.me/NightwhisperTL"); break;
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
