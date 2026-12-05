using System;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;

namespace GGXLauncher
{
    static class Program
    {
        public static readonly Version Version = Assembly.GetExecutingAssembly().GetName().Version;
        public static bool JustUpdated;

        [STAThread]
        static void Main(string[] args)
        {
            using (var mutex = new Mutex(true, "GGXLauncher_single_instance", out bool first))
            {
                if (!first)
                {
                    // just updated: the old process may still be exiting, give it a moment
                    if (Array.IndexOf(args, "--updated") < 0) return;
                    bool got;
                    try { got = mutex.WaitOne(8000); } catch (AbandonedMutexException) { got = true; }
                    if (!got) return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.ThreadException += (s, e) => Log.W("ui: " + e.Exception);
                AppDomain.CurrentDomain.UnhandledException += (s, e) => Log.W("fatal: " + e.ExceptionObject);
                JustUpdated = Array.IndexOf(args, "--updated") >= 0;
                Paths.Prepare();
                Log.W($"start {Version} args={string.Join(" ", args)}");
                Application.Run(new MainForm());
            }
        }
    }
}
