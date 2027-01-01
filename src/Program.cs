using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Principal;
using System.Threading;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace StayDown
{
    public static class Program
    {
        const string ShowSignal = "Local\\" + Store.App + ".Show";
        public static bool Exiting;

        [STAThread]
        public static int Main(string[] args)
        {
            try
            {
                if (args.Length > 0 && args[0] == "--admin") return AdminTask(args);
                if (args.Length > 1 && args[0] == "--guard") return Guard.Run(args[1]);
                if (args.Contains("--unmute"))      // the uninstaller runs this once the app has stopped
                {
                    if (!Win.OtherCopyRunning()) Sound.KeepMuted(new Targets());
                    return 0;
                }
                return RunApp(args.Contains("--background"));
            }
            catch (Exception e) { Store.Log(e); return 1; }
        }

        // Runs as a separate, elevated copy: the only code that can end a session or change the schedule
        static int AdminTask(string[] args)
        {
            if (!Store.Dev && !new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator)) return 5;
            if (args[1] == "end")
            {
                Schedule s = Store.LoadSchedule();
                long skip = long.Parse(args[2], CultureInfo.InvariantCulture);
                if (skip > DateTime.UtcNow.Ticks && Store.ScheduleUnread) return 3;      // saving would replace it with an empty one. Before deleting, so a failure changes nothing.
                foreach (string f in Directory.GetFiles(Store.Sessions, "*.json")) File.Delete(f);
                if (skip > DateTime.UtcNow.Ticks) { s.SkipUntilTicks = skip; Store.Write(Store.ScheduleFile, Store.ToJson(s)); }
                return 0;
            }
            if (args[1] == "schedule")
            {
                string json = Store.Unpack(args[2]);
                Rules.CheckSchedule(Store.FromJson<Schedule>(json));
                Store.Write(Store.ScheduleFile, json);
                return 0;
            }
            return 2;
        }

        static int RunApp(bool background)
        {
            if (Store.Dev) Directory.CreateDirectory(Store.Sessions);      // the installer does this for the real one
            if (background && Store.HasQuit && Rules.Active(Store.LoadSessions(), Store.LoadSchedule(), DateTime.UtcNow).Count == 0)
            {
                Sound.KeepMuted(new Targets());      // an app that was closed when its block ended may be back
                return 0;
            }
            bool first;
            using (Mutex one = Lock(out first))
            {
                // Any program can take the lock's name, so only step aside for a real copy of the app
                if (!first && Win.OtherCopyRunning()) { if (!background) SignalShow(); return 0; }
                using (EventWaitHandle show = ListenForShow()) return RunFirst(background, show);
            }
        }

        static Mutex Lock(out bool first)
        {
            try { return new Mutex(true, "Local\\" + Store.App, out first); }
            catch (Exception e) { Store.Log(e); first = false; return null; }      // the name is taken by something else
        }

        static void SignalShow()
        {
            try { using (EventWaitHandle show = EventWaitHandle.OpenExisting(ShowSignal)) show.Set(); }
            catch (Exception e) { Store.Log(e); }
        }

        // Null if another program already holds the name. The app then runs without it, and opens from the tray.
        static EventWaitHandle ListenForShow()
        {
            try
            {
                bool created;
                EventWaitHandle show = new EventWaitHandle(false, EventResetMode.AutoReset, ShowSignal, out created);
                if (created) return show;
                show.Dispose();
            }
            catch (Exception e) { Store.Log(e); }
            return null;
        }

        static int RunFirst(bool background, EventWaitHandle show)
        {
            Win.GuardProcess();
            Store.HasQuit = false;
            Environment.SetEnvironmentVariable("__COMPAT_LAYER", null);      // the guard sets it, and the admin copy must not inherit it
            // Otherwise clock times stay on the old time zone after travelling
            SystemEvents.TimeChanged += delegate { TimeZoneInfo.ClearCachedData(); };

            Application app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.DispatcherUnhandledException += delegate(object s, DispatcherUnhandledExceptionEventArgs e) { Store.Log(e.Exception); e.Handled = true; };
            app.SessionEnding += delegate { Exiting = true; };
            app.Resources = (ResourceDictionary)XamlReader.Parse(Look.Styles);

            MainWindow win = new MainWindow();
            if (show != null) ThreadPool.RegisterWaitForSingleObject(show, delegate { win.Dispatcher.BeginInvoke(new Action(win.Reveal)); }, null, -1, false);

            using (Forms.NotifyIcon tray = new Forms.NotifyIcon())
            {
                using (Stream ico = Assembly.GetExecutingAssembly().GetManifestResourceStream("app.ico"))
                    tray.Icon = new System.Drawing.Icon(ico, Forms.SystemInformation.SmallIconSize);
                Forms.ContextMenuStrip menu = new Forms.ContextMenuStrip { ShowImageMargin = false };
                menu.Items.Add("Open " + Store.App, null, delegate { win.Reveal(); });
                Forms.ToolStripItem quit = menu.Items.Add("", null, delegate { win.Quit(); });
                menu.Opening += delegate { quit.Text = win.QuitText; quit.Enabled = win.CanQuit; };
                quit.Text = "Quit";
                tray.ContextMenuStrip = menu;
                tray.MouseClick += delegate(object s, Forms.MouseEventArgs e) { if (e.Button == Forms.MouseButtons.Left) win.Reveal(); };
                tray.Visible = true;
                win.Connect(delegate(string tip) { tray.Text = tip; }, delegate(string title, string text) { tray.ShowBalloonTip(6000, title, text, Forms.ToolTipIcon.None); });
                if (!background || win.FirstRun) win.Reveal();
                app.Run();
                tray.Visible = false;
            }
            return 0;
        }

        // Asks Windows for an admin sign-in, runs the elevated copy, then reports back on the UI thread: whether someone signed in, and whether it worked
        public static void RunAsAdmin(string arguments, Dispatcher ui, Action<bool, bool> done)
        {
            string exe = Assembly.GetExecutingAssembly().Location;
            Thread t = new Thread(delegate()
            {
                bool signedIn = true, ok = false;
                try
                {
                    using (Process p = Process.Start(new ProcessStartInfo(exe, "--admin " + arguments) { UseShellExecute = true, Verb = Store.Dev ? "" : "runas" }))
                    { p.WaitForExit(); ok = p.ExitCode == 0; }
                }
                catch (Win32Exception e) { signedIn = e.NativeErrorCode != 1223; if (signedIn) Store.Log(e); }      // 1223: the prompt was cancelled or refused
                catch (Exception e) { Store.Log(e); }
                ui.BeginInvoke(new Action(delegate { done(signedIn, ok); }));
            });
            t.SetApartmentState(ApartmentState.STA);
            t.IsBackground = true;
            t.Start();
        }
    }
}
