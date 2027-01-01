using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;

namespace StayDown
{
    public class MainWindow : Window
    {
        static readonly FontFamily Display = new FontFamily("Bahnschrift, Segoe UI, Open Sans");
        enum View { Home, Presets, Edit, Times, Zones }

        public readonly bool FirstRun;
        List<Preset> presets;
        List<Session> sessions;
        Schedule schedule;
        List<Block> active = new List<Block>();
        string activeKey = "", notice, selectedId;
        View view = View.Home;
        int minutes = 120;
        // What the - and + buttons step through, in minutes. Anything in between can be typed.
        static readonly int[] Lengths = new[] { 1, 2, 3, 4, 5, 10, 15, 20, 25, 30, 45, 60, 90, 120, 150, 180, 210, 240 }
            .Concat(new[] { 5, 6, 7, 8, 10, 12, 18, 24, 48, 72, 96, 120, 144, 168 }.Select(h => h * 60)).ToArray();
        bool confirming, quitting, waiting, unlocked;
        bool finished, endedByAdmin;                  // how the last block ended
        TextBlock countdown, speech;
        Buddy buddy;
        ScrollViewer scroller;
        View drawn;                                   // the view Render last drew
        DateTime quietUntil, lineUntil, lastCaught;   // pacing for what the buddy does and says
        int line;
        readonly Dictionary<string, int> tries = new Dictionary<string, int>();      // how often each app has come back this block
        string question;                              // what the home screen asks
        static readonly Random Dice = new Random();
        Action<string> setTip; Action<string, string> toast;
        string toastTitle, toastText;

        List<KeyValuePair<string, Exe>> installed;      // looked up once per edit, because it's slow
        Preset draft; bool draftIsNew, deleting;      // preset being edited, and whether we're asking to delete it
        Schedule draftTimes; Slot picked;             // schedule being edited, and the time open in it
        Action drawWeek;                              // redraws the blocks on the timetable

        public MainWindow()
        {
            Title = Store.App;
            Width = 420; Height = 680;
            ResizeMode = ResizeMode.CanMinimize;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            FontFamily = new FontFamily("Segoe UI, Open Sans"); FontSize = 14;
            UseLayoutRounding = true;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
            using (Stream ico = Assembly.GetExecutingAssembly().GetManifestResourceStream("app.ico"))
                Icon = BitmapFrame.Create(ico, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);

            presets = Store.LoadPresets(out FirstRun, out notice);
            sessions = Store.LoadSessions();
            schedule = Store.LoadSchedule();
            if (presets.Count > 0) selectedId = presets[0].Id;

            SourceInitialized += delegate { PaintTitle(); };
            IsVisibleChanged += delegate { if (IsVisible) PickQuestion(); Render(); };
            StateChanged += delegate { Render(); };
            Closing += delegate(object s, CancelEventArgs e) { if (!Program.Exiting) { e.Cancel = true; Hide(); } };
            PreviewKeyDown += delegate(object s, KeyEventArgs e) { if (e.Key == Key.Escape && !waiting) { e.Handled = true; Back(); } };
            // Holding Enter would press Start and then its confirmation, as each one gets the focus
            PreviewKeyDown += delegate(object s, KeyEventArgs e) { if (e.Key == Key.Enter && e.IsRepeat) e.Handled = true; };

            DispatcherTimer timer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(500) };
            timer.Tick += delegate { Tick(); };
            Tick(); Render();
            timer.Start();
        }

        public void Reveal()
        {
            Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate(); Topmost = true; Topmost = false;
        }

        // ---- tray

        public void Connect(Action<string> tip, Action<string, string> message)
        {
            setTip = tip; toast = message;
            UpdateTip();
            if (toastTitle != null) Toast(toastTitle, toastText);
        }

        void UpdateTip()
        {
            if (setTip == null) return;
            Block last = active.OrderByDescending(b => b.End).FirstOrDefault();
            string s = last == null ? Store.App + ": nothing running" : last.Name + " until " + Clock(last.End);
            setTip(s.Length > 63 ? s.Substring(0, 62) + "\u2026" : s);      // Windows allows 63 characters
        }

        // A block can start before the tray icon exists, so keep the message until it does
        void Toast(string title, string text)
        {
            if (toast == null) { toastTitle = title; toastText = text; return; }
            toastTitle = null;
            toast(title, text);
        }

        public bool CanQuit { get { return active.Count == 0 && !waiting; } }

        public string QuitText { get { return !CanQuit ? "Quit (when this block ends)" : schedule.On ? "Quit until the next scheduled time" : "Quit"; } }

        public void Quit()
        {
            Tick();      // a scheduled block may have started this second
            if (!CanQuit) return;
            Store.HasQuit = true;
            Program.Exiting = true;
            Application.Current.Shutdown();
        }

        void Tick()
        {
            active = Rules.Active(sessions, schedule, DateTime.UtcNow);
            string key = string.Join("|", active.Select(b => b.Name + b.Scheduled + b.End.Ticks));
            if (key != activeKey)
            {
                bool was = activeKey != "", now = key != "";
                activeKey = key;
                foreach (Block b in active.Where(b => b.Scheduled)) Targets.Refresh(b.Files);
                if (was != now)
                {
                    Win.GuardProcess();      // again, for threads that weren't there at startup
                    if (view == View.Presets && !now) view = View.Home;
                    Block due = active.FirstOrDefault(b => b.Scheduled);
                    if (due != null) Toast(due.Name + " has started", "Keeping " + Names(due.Apps) + Down(due.Mute) + " until " + Clock(due.End) + ".");
                    finished = was && !now && !endedByAdmin;
                    PickQuestion();
                    if (finished) Toast("That\u2019s time", Dice.Next(3) == 0 ? "They\u2019re free. So are you." : "Everything can come back up.");
                    tries.Clear(); lastCaught = DateTime.UtcNow;
                }
                endedByAdmin = false;
                UpdateTip();
                if (view == View.Home || view == View.Presets) { confirming = quitting = false; Render(); } else Theme();
            }
            Sound.KeepMuted(new Targets(active.Where(b => b.Mute).ToArray()));      // also when nothing is running, to bring the sound back
            Targets targets = new Targets(active.ToArray());
            Win.RestoreDialogs(targets);      // also when nothing is running, like the sound
            if (active.Count == 0) return;
            string caught = Win.MinimizeAll(targets);
            if (countdown != null) countdown.Text = Remaining();
            DateTime t = DateTime.UtcNow;
            bool stomp = caught != null && t > quietUntil;      // some apps fight back, so don't stomp on every tick
            string app = null; int times = 0;
            if (stomp)
            {
                app = Rules.AppName(caught);
                tries.TryGetValue(app, out times); tries[app] = ++times;
                quietUntil = t.AddSeconds(3); lastCaught = t;
            }
            if (speech == null) return;
            if (stomp)
            {
                string[] say = times % 5 == 0 ? Again : Lines;
                speech.Text = string.Format(say[line++ % say.Length], app);
                buddy.Stomp();
                lineUntil = t.AddSeconds(6);
            }
            else if (t > lineUntil)
            {
                double calm = (t - lastCaught).TotalMinutes;
                speech.Text = calm >= 5 && calm % 5 < 0.25 ? "Quiet. I like quiet." : Watching;
            }
        }

        const string Watching = "I\u2019ll keep them down.";
        static readonly string[] Lines = { "Stay down, {0}.", "Not now, {0}.", "Nice try, {0}.", "Down you go, {0}.", "{0}, no.", "We talked about this, {0}.", "Down, boy." };
        static readonly string[] Again = { "{0} really misses you.", "Persistent, isn\u2019t it." };      // every fifth time

        static string Down(bool mute) { return mute ? " down and muted" : " down"; }

        static string Names(List<string> processes)
        {
            List<string> apps = Rules.AppNames(processes).ToList();
            return apps.Count < 2 ? string.Join("", apps) : string.Join(", ", apps.Take(apps.Count - 1)) + " and " + apps.Last();
        }

        string Remaining()
        {
            TimeSpan t = active.Max(b => b.End) - DateTime.UtcNow;
            if (t < TimeSpan.Zero) t = TimeSpan.Zero;
            t = TimeSpan.FromSeconds(Math.Ceiling(t.TotalSeconds));
            return (t.Days > 0 ? t.Days + "d " + t.Hours.ToString("00") : t.Hours.ToString()) + ":" + t.Minutes.ToString("00") + ":" + t.Seconds.ToString("00");
        }

        // ---- navigation

        void Go(View v) { view = v; confirming = quitting = deleting = false; Render(); }

        void Back()
        {
            notice = null;
            if (confirming || quitting || deleting) { confirming = quitting = deleting = false; Render(); }
            else if (view == View.Zones) Go(View.Times);
            else if (view == View.Home) Hide();
            else Go(view == View.Edit && active.Count > 0 ? View.Presets : View.Home);
        }

        void Theme() { Look.Theme(active.Count > 0); PaintTitle(); }

        void PaintTitle()
        {
            IntPtr h = new WindowInteropHelper(this).Handle;
            bool night = active.Count > 0;
            if (h != IntPtr.Zero) Win.TitleBar(h, Look.C(night ? "#1D2B47" : view == View.Home ? "#D6E8F2" : "#FBFCFD"), Look.C(night ? "#F2F6FB" : "#22304D"), night);
        }

        void Render()
        {
            Theme();
            if (buddy != null) buddy.Stop();
            countdown = speech = null; buddy = null;
            // Nothing to draw while hidden, and dropping the page stops its animations
            if (!IsVisible || WindowState == WindowState.Minimized) { Content = null; return; }

            // Redrawing the same page keeps the scroll position and keyboard focus
            bool same = view == drawn && Content != null;
            double offset = same && scroller != null ? scroller.VerticalOffset : 0;
            string focus = same ? FocusKey(Keyboard.FocusedElement as DependencyObject) : null;
            drawn = view; scroller = null;

            SetResourceReference(BackgroundProperty, "Page");
            Content = view == View.Edit ? EditPage() : view == View.Times ? TimesPage() : view == View.Zones ? ZonesPage()
                    : view == View.Home && active.Count > 0 ? RunningPage() : HomePage();
            if (!same) return;
            UpdateLayout();
            if (scroller != null) scroller.ScrollToVerticalOffset(offset);
            if (focus != null) FocusOn((DependencyObject)Content, focus);
        }

        static string FocusKey(DependencyObject e)
        {
            if (!(e is Control)) return null;
            string name = AutomationProperties.GetName(e);
            if (name == "" && e is ContentControl) name = ((ContentControl)e).Content as string;
            return string.IsNullOrEmpty(name) ? null : e.GetType().Name + ":" + name;
        }

        static bool FocusOn(DependencyObject from, string key)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(from); i++)
            {
                DependencyObject kid = VisualTreeHelper.GetChild(from, i);
                if (FocusKey(kid) == key) return ((Control)kid).Focus();
                if (FocusOn(kid, key)) return true;
            }
            return false;
        }

        // ---- small builders

        static TextBlock Text(string s, double size, string brush, bool display = false)
        {
            TextBlock t = new TextBlock { Text = s, FontSize = size, TextWrapping = TextWrapping.Wrap };
            t.SetResourceReference(TextBlock.ForegroundProperty, brush);
            if (display) { t.FontFamily = Display; t.FontWeight = FontWeights.SemiBold; }
            return t;
        }

        Button Btn(string s, string style, Action click)
        {
            Button b = new Button { Content = s, IsEnabled = !waiting };
            b.SetResourceReference(StyleProperty, style);
            b.Click += delegate { click(); };
            return b;
        }

        // Not Click, which screen readers don't raise when they flip a switch
        static void OnToggle(ToggleButton b, Action<bool> set) { b.Checked += delegate { set(true); }; b.Unchecked += delegate { set(false); }; }

        static T At<T>(T e, double l, double t, double r, double b) where T : FrameworkElement { e.Margin = new Thickness(l, t, r, b); return e; }

        static T Dock<T>(T e, Dock d) where T : UIElement { DockPanel.SetDock(e, d); return e; }

        static StackPanel Stack(params UIElement[] kids) { StackPanel p = new StackPanel(); foreach (UIElement k in kids) if (k != null) p.Children.Add(k); return p; }

        static UIElement Pair(UIElement left, UIElement right)
        {
            Grid g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition()); g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) }); g.ColumnDefinitions.Add(new ColumnDefinition());
            Grid.SetColumn(right, 2); g.Children.Add(left); g.Children.Add(right);
            return g;
        }

        ScrollViewer Scroll(UIElement content)
        {
            return scroller = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };
        }

        TextBlock Notice()
        {
            if (string.IsNullOrEmpty(notice)) return null;
            TextBlock t = At(Text(notice, 13, "Warn"), 0, 0, 0, 10);
            return t;
        }

        static string Hours(int m)
        {
            int d = m / 1440, h = m / 60 % 24, r = m % 60;
            return string.Join(" ", new[] { d == 0 ? null : d + (d == 1 ? " day" : " days"), h == 0 ? null : h + (h == 1 ? " hour" : " hours"), r == 0 ? null : r + " min" }.Where(x => x != null));
        }

        static string Clock(DateTime utc)
        {
            DateTime l = utc.ToLocalTime();
            int days = (l.Date - DateTime.Now.Date).Days;
            return l.ToString(days == 0 ? "HH:mm" : days < 7 ? "ddd HH:mm" : "ddd d MMM HH:mm");      // a week away is the same weekday as today
        }

        // The buddy sits on a taskbar, with whatever is being kept minimized lined up beside it
        FrameworkElement SceneTop(UIElement words, bool awake, double height)
        {
            Grid g = new Grid { Height = height, ClipToBounds = true };
            g.SetResourceReference(Panel.BackgroundProperty, "Scene");
            FrameworkElement shelf = new Border { Height = 10, VerticalAlignment = VerticalAlignment.Bottom };
            shelf.SetResourceReference(Border.BackgroundProperty, "Shelf");
            buddy = new Buddy(awake, awake ? 164 : 112);
            buddy.VerticalAlignment = VerticalAlignment.Bottom; buddy.HorizontalAlignment = HorizontalAlignment.Right;
            At(buddy, 0, 0, 24, 9);
            g.Children.Add(buddy); g.Children.Add(shelf);      // in front, so the buddy can sink behind it
            g.Children.Add(words);
            return g;
        }

        // ---- home

        // Always about work. Picked when the window opens or a block ends, so it doesn't change while you look at it.
        void PickQuestion()
        {
            int roll = Dice.Next(6);
            if (finished) question = roll < 2 ? "Good session.\nSame again?" : "Nice work.\nWhat\u2019s next?";
            else question = roll == 0 ? "What needs\ndoing first?" : roll == 1 ? "What are you\nputting off?" : "What are you\nworking on?";
        }

        UIElement HomePage()
        {
            bool running = active.Count > 0;
            DockPanel page = new DockPanel();
            if (running)
                page.Children.Add(Dock(At(Stack(Head("Start another preset")), 24, 14, 24, 8), System.Windows.Controls.Dock.Top));
            else
            {
                TextBlock h = At(Text(question, 25, "Ink", true), 24, 22, 150, 0);
                page.Children.Add(Dock(SceneTop(h, false, 136), System.Windows.Controls.Dock.Top));
            }

            Preset chosen = presets.FirstOrDefault(p => p.Id == selectedId);
            page.Children.Add(Dock(At(StartPanel(chosen, running), 24, 12, 24, 16), System.Windows.Controls.Dock.Bottom));

            StackPanel list = new StackPanel();
            if (presets.Count == 0) list.Children.Add(At(Text("No presets yet. Make one and choose which apps it should keep down.", 14, "Muted"), 12, 12, 12, 12));
            foreach (Preset p in presets)
            {
                Preset it = p;
                TextBlock apps = Text(string.Join(", ", Rules.AppNames(p.Apps)), 12.5, "Muted"); apps.TextWrapping = TextWrapping.NoWrap; apps.TextTrimming = TextTrimming.CharacterEllipsis;
                TextBlock name = Text(p.Name, 15, "Ink"); name.FontWeight = FontWeights.SemiBold; name.TextWrapping = TextWrapping.NoWrap; name.TextTrimming = TextTrimming.CharacterEllipsis;
                Button edit = Btn("Edit", "Link", delegate { OpenEdit(it); });
                AutomationProperties.SetName(edit, "Edit " + p.Name);
                DockPanel line = new DockPanel();
                line.Children.Add(Dock(edit, System.Windows.Controls.Dock.Right)); line.Children.Add(Stack(name, apps));
                RadioButton r = new RadioButton { GroupName = "presets", Content = line, IsChecked = p.Id == selectedId };
                AutomationProperties.SetName(r, p.Name);
                r.SetResourceReference(StyleProperty, "Row");
                r.Checked += delegate { if (selectedId == it.Id) return; selectedId = it.Id; notice = null; confirming = false; Dispatcher.BeginInvoke(new Action(Render)); };
                list.Children.Add(r);
            }
            Button add = Btn("New preset", "Link", delegate { OpenEdit(null); });
            add.HorizontalAlignment = HorizontalAlignment.Left; At(add, 36, 2, 0, 0);
            list.Children.Add(add);
            page.Children.Add(At(Scroll(list), 12, 12, 12, 0));
            return page;
        }

        FrameworkElement StartPanel(Preset chosen, bool running)
        {
            StackPanel p = Stack(Notice());
            if (quitting)
            {
                p.Children.Add(At(Text("Quit for now? StayDown comes back by itself when your next scheduled time starts.", 14, "Ink"), 0, 0, 0, 14));
                Button bye = Btn("Quit", "Go", Quit);
                p.Children.Add(Pair(Btn("Stay open", "Soft", Back), bye));
                bye.Loaded += delegate { bye.Focus(); };
            }
            else if (confirming && chosen != null)
            {
                p.Children.Add(At(Text("Keep " + Names(chosen.Apps) + Down(chosen.Mute) + " until " + Clock(DateTime.UtcNow.AddMinutes(minutes)) + "? Only an admin can end it early.", 14, "Ink"), 0, 0, 0, 14));
                Button yes = Btn("Keep them down", "Go", Start);
                p.Children.Add(Pair(Btn("Not yet", "Soft", Back), yes));
                yes.Loaded += delegate { yes.Focus(); };
            }
            else
            {
                TextBox len = new TextBox { Text = Hours(minutes), MaxLength = 30, IsEnabled = !waiting, FontSize = 20, FontFamily = Display, FontWeight = FontWeights.SemiBold,
                    TextAlignment = TextAlignment.Center, Padding = new Thickness(4, 8, 4, 4) };
                AutomationProperties.SetName(len, "Timer length");
                TextBlock hint = Text("", 12.5, "Muted"); hint.HorizontalAlignment = HorizontalAlignment.Center;
                // A length that makes no sense goes back to the last good one
                Action read = delegate { minutes = Rules.ParseLength(len.Text) ?? minutes; len.Text = Hours(minutes); };
                Button less = Btn("\u2212", "Soft", delegate { read(); minutes = Lengths.Where(m => m < minutes).DefaultIfEmpty(minutes).Last(); len.Text = Hours(minutes); });
                Button more = Btn("+", "Soft", delegate { read(); minutes = Lengths.Where(m => m > minutes).DefaultIfEmpty(minutes).First(); len.Text = Hours(minutes); });
                AutomationProperties.SetName(less, "Shorter"); AutomationProperties.SetName(more, "Longer");
                less.Width = more.Width = 46; less.FontSize = more.FontSize = 17; less.Padding = more.Padding = new Thickness(0, 8, 0, 9);
                DockPanel row = new DockPanel();
                row.Children.Add(Dock(less, System.Windows.Controls.Dock.Left)); row.Children.Add(Dock(more, System.Windows.Controls.Dock.Right)); row.Children.Add(At(len, 8, 0, 8, 0));
                p.Children.Add(At(row, 0, 0, 0, 6));
                p.Children.Add(At(hint, 0, 0, 0, 12));
                Button go = Btn(chosen == null ? "Start" : "Start " + chosen.Name, "Go", delegate { read(); notice = null; confirming = true; Render(); });
                Action check = delegate
                {
                    int? typed = Rules.ParseLength(len.Text);
                    bool wrong = typed == null && len.Text.Trim() != "";
                    hint.Text = wrong ? "Use minutes, hours or days, up to 7 days" : "Type minutes, or a time like 1h 30m or 2 days";
                    hint.SetResourceReference(TextBlock.ForegroundProperty, wrong ? "Warn" : "Muted");
                    AutomationProperties.SetHelpText(len, hint.Text);
                    go.IsEnabled = typed != null && chosen != null;
                    less.IsEnabled = !waiting && (typed ?? minutes) > Lengths.First(); more.IsEnabled = !waiting && (typed ?? minutes) < Lengths.Last();
                };
                check();
                len.TextChanged += delegate { check(); };
                len.LostFocus += delegate { read(); };
                // Enter only moves on to Start, so a block still takes a deliberate press
                len.KeyDown += delegate(object s, KeyEventArgs e)
                {
                    if (e.Key != Key.Enter) return;
                    e.Handled = true;
                    if (Rules.ParseLength(len.Text) != null && !go.Focus()) read();
                };
                // The first click selects it all, so typing replaces it
                len.GotKeyboardFocus += delegate { len.SelectAll(); };
                len.PreviewMouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e) { if (!len.IsKeyboardFocusWithin) { len.Focus(); e.Handled = true; } };
                p.Children.Add(go);
            }
            if (running)
            {
                Button back = Btn("Back to the timer", "Link", Back); back.HorizontalAlignment = HorizontalAlignment.Center;
                p.Children.Add(At(back, 0, 8, 0, 0));
                return p;
            }
            DockPanel foot = new DockPanel { LastChildFill = false };
            foot.Children.Add(Btn(NextUp(), "Link", OpenTimes));
            Button quit = Btn("Quit", "Link", delegate { if (schedule.On) { notice = null; confirming = false; quitting = true; Render(); } else Quit(); });
            foot.Children.Add(Dock(quit, System.Windows.Controls.Dock.Right));
            p.Children.Add(At(foot, -8, 8, -8, 0));
            TextBlock built = Text(Built, 11.5, "Muted"); built.HorizontalAlignment = HorizontalAlignment.Center;
            p.Children.Add(At(built, 0, 6, 0, 0));
            return p;
        }

        // The project file stamps the time of every build
        static readonly string Built = "Built " + DateTime.Parse(Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>().First(a => a.Key == "Built").Value,
            CultureInfo.InvariantCulture).ToString("d MMM yyyy, HH:mm", CultureInfo.InvariantCulture);

        string NextUp()
        {
            Block next = Rules.Next(schedule, DateTime.UtcNow);
            if (next == null) return "Schedule is off";
            string name = next.Name.Length > 20 ? next.Name.Substring(0, 19) + "\u2026" : next.Name;
            return "Next: " + name + ", " + Clock(next.End);
        }

        void Start()
        {
            Preset p = presets.FirstOrDefault(x => x.Id == selectedId);
            if (p == null) return;
            Session s = new Session { PresetId = p.Id, Name = p.Name, Apps = p.Apps.ToList(), Files = Copy(p.Files), Mute = p.Mute, EndTicks = DateTime.UtcNow.AddMinutes(minutes).Ticks };
            notice = null;
            Targets.Refresh(p.Files);
            try { unlocked = !Store.AddSession(s) && !Store.Dev; }
            catch (Exception e) { Store.Log(e); unlocked = false; notice = "This block is running, but it couldn\u2019t be saved, so it won\u2019t survive a restart."; }
            sessions.Add(s);
            view = View.Home; confirming = false; finished = false;
            Tick(); Render();
        }

        // ---- running

        UIElement RunningPage()
        {
            DockPanel page = new DockPanel();
            countdown = Text(Remaining(), 62, "Ink", true);
            Block[] order = active.OrderByDescending(b => b.End).ToArray();
            StackPanel lines = Stack(countdown);
            foreach (Block b in order) lines.Children.Add(Text(b.Name + " until " + Clock(b.End) + (b.Scheduled ? ", from your schedule" : ""), 15, "Ink"));

            // Apps lie on the shelf next to the buddy
            WrapPanel tiles = new WrapPanel { VerticalAlignment = VerticalAlignment.Bottom, MaxWidth = 190, HorizontalAlignment = HorizontalAlignment.Left };
            foreach (string a in Rules.AppNames(order.SelectMany(b => b.Apps)))
            {
                TextBlock t = Text(a, 12.5, "Ink"); t.TextWrapping = TextWrapping.NoWrap;
                Border tile = new Border { Child = t, CornerRadius = new CornerRadius(7, 7, 0, 0), Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(0, 5, 5, 0) };
                tile.SetResourceReference(Border.BackgroundProperty, "Fill");
                tiles.Children.Add(tile);
            }
            At(tiles, 24, 0, 0, 10);

            Button end = Btn(waiting ? "Waiting for admin sign-in" : "End now with admin", "Soft", EndNow);
            Button more = Btn("Start another preset", "Link", delegate { notice = null; Go(View.Presets); });
            more.HorizontalAlignment = HorizontalAlignment.Center;
            string own = notice;
            if (unlocked) notice = "Windows isn\u2019t protecting this session\u2019s file, so it could be edited without admin. Run the installer again to fix it.";
            TextBlock warning = Notice(); notice = own;
            page.Children.Add(Dock(At(Stack(warning, end, At(more, 0, 8, 0, 0)), 24, 18, 24, 16), System.Windows.Controls.Dock.Bottom));
            page.Children.Add(Dock(At(lines, 24, 18, 24, 0), System.Windows.Controls.Dock.Top));
            Grid scene = (Grid)SceneTop(tiles, true, double.NaN);
            scene.Children.Add(Bubble());
            buddy.FedUp += delegate { speech.Text = "Fine. I\u2019ll go down too."; lineUntil = DateTime.UtcNow.AddSeconds(4); };
            page.Children.Add(scene);
            return page;
        }

        // What the buddy is saying, just above its head
        FrameworkElement Bubble()
        {
            speech = Text(Watching, 14, "Ink"); speech.FontWeight = FontWeights.SemiBold;
            AutomationProperties.SetLiveSetting(speech, AutomationLiveSetting.Polite);
            Border box = new Border { Child = speech, CornerRadius = new CornerRadius(14, 14, 4, 14), Padding = new Thickness(14, 9, 14, 10), MaxWidth = 250,
                                      HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom };
            box.SetResourceReference(Border.BackgroundProperty, "Fill");
            return At(box, 24, 0, 60, 170);
        }

        void EndNow()
        {
            long skip = active.Where(b => b.Scheduled).Select(b => b.End.Ticks).DefaultIfEmpty(0).Max();
            AskAdmin("end " + skip.ToString(CultureInfo.InvariantCulture), delegate
            {
                sessions = Store.LoadSessions(); schedule = Store.LoadSchedule(); unlocked = false;
                // Not if it ran out while the prompt was open, or another block has started since
                endedByAdmin = active.Count > 0 && Rules.Active(sessions, schedule, DateTime.UtcNow).Count == 0;
            }, "Not ended. Windows didn\u2019t get an admin sign-in.");
        }

        void AskAdmin(string args, Action after, string refused)
        {
            waiting = true; notice = null; Render();
            Program.RunAsAdmin(args, Dispatcher, delegate(bool ok)
            {
                waiting = false;
                if (ok) after(); else notice = refused;
                Tick(); Render();
            });
        }

        // ---- edit a preset

        void OpenEdit(Preset p)
        {
            notice = null; draftIsNew = p == null; installed = null;
            draft = p == null ? new Preset { Id = Guid.NewGuid().ToString("N"), Name = "", Apps = new List<string>() }
                              : new Preset { Id = p.Id, Name = p.Name, Apps = p.Apps.ToList(), Files = Copy(p.Files), Mute = p.Mute };
            Go(View.Edit);
        }

        // Null rather than empty, so a schedule saved without any still compares as unchanged
        static List<AppFile> Copy(List<AppFile> files) { return files == null || files.Count == 0 ? null : files.ToList(); }

        FrameworkElement Head(string s) { return At(Text(s, 25, "Ink", true), 0, 0, 0, 0); }

        TextBlock Label(string s) { TextBlock t = At(Text(s, 14, "Ink"), 0, 18, 0, 7); t.FontWeight = FontWeights.SemiBold; return t; }

        UIElement EditPage()
        {
            TextBox name = new TextBox { Text = draft.Name, MaxLength = 40, IsEnabled = !waiting };
            AutomationProperties.SetName(name, "Preset name");
            name.TextChanged += delegate { draft.Name = name.Text; };
            if (draftIsNew && draft.Name == "" && draft.Apps.Count == 0) name.Loaded += delegate { name.Focus(); };

            WrapPanel mine = new WrapPanel();
            foreach (string a in Rules.AppNames(draft.Apps))
            {
                string app = a;
                Predicate<string> same = n => Rules.AppName(n).Equals(app, StringComparison.OrdinalIgnoreCase);
                string file = FileOf(app);
                Button x = Btn("", "Soft", delegate
                {
                    draft.Apps.RemoveAll(same);
                    if (draft.Files != null) draft.Files.RemoveAll(f => same(f.Name));
                    notice = null; Render();
                });
                StackPanel chip = new StackPanel { Orientation = Orientation.Horizontal };
                chip.Children.Add(At(AppIcon(file), 0, 0, 7, 0)); chip.Children.Add(new TextBlock { Text = app + "  \u00D7" });
                x.Content = chip;
                IEnumerable<string> paths = (draft.Files ?? new List<AppFile>()).Where(f => same(f.Name)).Select(f => f.Path)
                    .Concat(new[] { file ?? "Its file wasn\u2019t found on this PC" }).Distinct(StringComparer.OrdinalIgnoreCase);
                AutomationProperties.SetName(x, "Remove " + app); x.ToolTip = string.Join("\n", new[] { "Remove" }.Concat(paths));
                x.Padding = new Thickness(11, 6, 11, 7); mine.Children.Add(At(x, 0, 0, 6, 6));
            }
            if (draft.Apps.Count == 0) mine.Children.Add(Text("None yet. Pick from the open apps, type a name, or browse for the file.", 13, "Muted"));

            ToggleButton mute = new ToggleButton { IsChecked = draft.Mute, IsEnabled = !waiting }; mute.SetResourceReference(StyleProperty, "Switch");
            AutomationProperties.SetName(mute, "Mute them too");
            OnToggle(mute, on => draft.Mute = on);
            TextBlock muteTitle = Text("Mute them too", 14, "Ink"); muteTitle.FontWeight = FontWeights.SemiBold;
            DockPanel quiet = new DockPanel();
            quiet.Children.Add(Dock(At(mute, 10, 0, 0, 0), System.Windows.Controls.Dock.Right));
            quiet.Children.Add(Stack(muteTitle, Text("Their sound comes back when the block ends.", 13, "Muted")));

            TextBox typed = new TextBox { IsEnabled = !waiting }; AutomationProperties.SetName(typed, "App name to add");
            Action addTyped = delegate { if (AddTyped(typed.Text)) Render(); };
            typed.KeyDown += delegate(object s, KeyEventArgs e) { if (e.Key == Key.Enter) { e.Handled = true; addTyped(); } };
            Button add = Btn("Add", "Soft", addTyped);
            DockPanel row = new DockPanel();
            row.Children.Add(Dock(At(Btn("Browse\u2026", "Soft", Browse), 8, 0, 0, 0), System.Windows.Controls.Dock.Right));
            row.Children.Add(Dock(At(add, 8, 0, 0, 0), System.Windows.Controls.Dock.Right)); row.Children.Add(typed);

            WrapPanel open = new WrapPanel();
            IEnumerable<string> others = Win.OpenApps().Where(n => !draft.Apps.Contains(n, StringComparer.OrdinalIgnoreCase));
            foreach (string a in Rules.AppNames(others).OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
            {
                string app = a;
                Button b = Btn("+ " + app, "Soft", delegate { PickOpen(app); });
                b.Padding = new Thickness(11, 6, 11, 7); open.Children.Add(At(b, 0, 0, 6, 6));
            }
            if (open.Children.Count == 0) open.Children.Add(Text("No other apps are open.", 13, "Muted"));

            StackPanel body = Stack(Head(draftIsNew ? "New preset" : "Edit preset"), Label("Name"), name, Label("Apps to keep down"), mine, At(quiet, 0, 12, 0, 0),
                                    Label("Open right now"), open, Label("Add by name, like discord, or find its file"), row);
            if (!draftIsNew)
            {
                Button del = Btn("Delete this preset", "Link", AskDelete); del.HorizontalAlignment = HorizontalAlignment.Left;
                del.SetResourceReference(ForegroundProperty, "Warn"); body.Children.Add(At(del, -8, 16, 0, 8));
            }
            if (deleting)
            {
                List<Slot> lost = schedule.Slots.Where(t => t.PresetId == draft.Id).ToList();
                string times = string.Join("\n", lost.Take(4).Select(t => string.Join(", ", t.Days) + ", " + t.Start + " to " + t.End)) + (lost.Count > 4 ? "\nand " + (lost.Count - 4) + " more" : "");
                TextBlock ask = At(Text("Deleting this preset also removes " + (lost.Count == 1 ? "this time" : "these times") + " from your schedule"
                    + (lost.Count == schedule.Slots.Count ? " and turns it off" : "") + ":\n" + times, 14, "Ink"), 0, 0, 0, 14);
                Button yes = Btn(waiting ? "Waiting for admin" : "Delete", "Go", DeletePreset);
                return Page(body, Stack(ask, Pair(Btn("Keep it", "Soft", Back), yes)));
            }
            Button save = Btn(waiting ? "Waiting for admin sign-in" : "Save", "Go", SavePreset);
            return Page(body, Pair(Btn("Cancel", "Soft", Back), save));
        }

        // The exe an app in the draft stands for: the one saved with it, else one that's running, else an installed one. Null if there's no sign of it.
        string FileOf(string app)
        {
            List<string> names = Rules.ProcessesFor(app);      // the main process comes first
            string path = names.SelectMany(n => (draft.Files ?? new List<AppFile>()).Where(f => n.Equals(f.Name, StringComparison.OrdinalIgnoreCase)).Select(f => f.Path))
                .FirstOrDefault(File.Exists) ?? names.SelectMany(Win.RunningPaths).FirstOrDefault();
            if (path != null) return path;
            if (installed == null) installed = Installed.All();
            return Installed.Find(installed, names).OrderBy(e => names.FindIndex(n => n.Equals(e.Name, StringComparison.OrdinalIgnoreCase))).Select(e => e.Path).FirstOrDefault();
        }

        // The exe's own icon, or a question mark if there is none to show
        static FrameworkElement AppIcon(string path)
        {
            if (path != null)
                try
                {
                    using (System.Drawing.Icon icon = System.Drawing.Icon.ExtractAssociatedIcon(path))
                    {
                        Image i = new Image { Source = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions()), Width = 18, Height = 18 };
                        RenderOptions.SetBitmapScalingMode(i, BitmapScalingMode.HighQuality);
                        return i;
                    }
                }
                catch (Exception e) { Store.Log(e); }
            TextBlock none = Text("?", 13, "Muted"); none.Width = 18; none.TextAlignment = TextAlignment.Center; none.VerticalAlignment = VerticalAlignment.Center;
            return none;
        }

        UIElement Page(UIElement body, UIElement actions)
        {
            DockPanel page = new DockPanel();
            page.Children.Add(Dock(At(Stack(Notice(), actions), 24, 12, 24, 20), System.Windows.Controls.Dock.Bottom));
            page.Children.Add(At(Scroll(new Border { Child = body, Padding = new Thickness(24, 14, 16, 8) }), 0, 0, 4, 0));
            return page;
        }

        // For a name someone typed, which could be a process, an app's title or a typo
        bool AddTyped(string raw)
        {
            string app = Rules.CleanApp(raw);
            if (app == "") return false;
            notice = null;
            try { Rules.CheckApp(app); } catch (UserError e) { notice = e.Message; return true; }
            List<string> names = Rules.ProcessesFor(app);
            if (names.Any(n => Win.RunningPaths(n).Count > 0)) { AddApp(app); return true; }

            List<Exe> found = Installed.Find(Installed.All(), names, app).Where(e => Rules.CanBlock(e.Name)).ToList();
            bool known = Rules.IsListed(app);
            // "OBS Studio" is only the title of a shortcut. The process to look for is obs64.
            if (known || found.Count == 0 || found.Any(e => names.Contains(e.Name, StringComparer.OrdinalIgnoreCase))) AddApp(app);
            foreach (Exe e in found) { AddName(e.Name); AddFile(e); }
            if (!known && found.Count == 0) notice = "Added, but there\u2019s no sign of \u201C" + app + "\u201D on this PC. Check the spelling, or browse for its file.";
            return true;
        }

        void PickOpen(string app)
        {
            notice = null;
            try { Rules.CheckApp(app); AddApp(app); } catch (UserError e) { notice = e.Message; }
            Render();
        }

        void AddApp(string app)
        {
            foreach (string n in Rules.ProcessesFor(app))
            {
                AddName(n);
                foreach (string path in Win.RunningPaths(n)) AddFile(new Exe(path));
            }
        }

        void AddName(string process)
        {
            if (!draft.Apps.Contains(process, StringComparer.OrdinalIgnoreCase)) draft.Apps.Add(process);
        }

        void AddFile(Exe e)
        {
            if (e.Print == "") return;
            if (draft.Files == null) draft.Files = new List<AppFile>();
            if (draft.Files.All(f => f.Print != e.Print)) draft.Files.Add(new AppFile { Name = e.Name, Path = e.Path, Print = e.Print });
        }

        void Browse()
        {
            OpenFileDialog pick = new OpenFileDialog { Title = "Choose apps to keep down", Filter = "Apps (*.exe)|*.exe", Multiselect = true };
            if (pick.ShowDialog(this) != true) return;
            string problem = null;
            foreach (Exe e in pick.FileNames.Select(f => new Exe(f)))
            {
                try { Rules.CheckApp(e.Name); Rules.CheckApp(e.Original); } catch (UserError u) { problem = u.Message; continue; }
                AddApp(Rules.AppName(e.Name));
                AddFile(e);
            }
            notice = problem;
            Render();
        }

        void SavePreset()
        {
            draft.Name = draft.Name.Trim();
            try { Rules.CheckPreset(draft, presets); } catch (UserError e) { notice = e.Message; Render(); return; }
            List<Preset> next = presets.Select(p => p.Id == draft.Id ? draft : p).ToList();
            if (draftIsNew) next.Add(draft);
            CommitPresets(next, draft.Id, WithCurrentPresets(schedule, new List<Preset> { draft }));
        }

        // Deleting a preset on a live schedule takes its times with it, so say which ones first.
        // A timer would carry on without its preset, which looks as if the delete didn't work, so that has to end first.
        void AskDelete()
        {
            if (sessions.Any(s => s.PresetId == draft.Id && s.EndTicks > DateTime.UtcNow.Ticks))
            {
                notice = "This preset is running now. You can delete it once the block ends."; Render(); return;
            }
            if (!schedule.On || schedule.Slots.All(t => t.PresetId != draft.Id)) { DeletePreset(); return; }
            notice = null; deleting = true; Render();
        }

        void DeletePreset()
        {
            Schedule after = WithCurrentPresets(schedule, new List<Preset>());
            after.Slots.RemoveAll(t => t.PresetId == draft.Id);
            CommitPresets(presets.Where(p => p.Id != draft.Id).ToList(), null, after);
        }

        // Presets on a live schedule are part of the lock, so changing one of those needs admin too.
        // "after" is the schedule with only this one change in it.
        void CommitPresets(List<Preset> next, string select, Schedule after)
        {
            Action save = delegate
            {
                try { Store.SavePresets(next); } catch (Exception e) { Store.Log(e); notice = "Your presets couldn\u2019t be saved. Check that the disk isn\u2019t full."; return; }
                presets = next; deleting = false;
                selectedId = select ?? (next.Count > 0 ? next[0].Id : null);
                view = active.Count > 0 ? View.Presets : View.Home;
            };
            if (schedule.On && Store.ToJson(after) != Store.ToJson(schedule))
            {
                if (after.Slots.Count == 0) after.On = false;
                SendSchedule(after, save, "Not saved. This preset is on your schedule, so changing it needs an admin sign-in.");
            }
            else { notice = null; save(); Render(); }
        }

        // A time whose preset isn't in the list keeps the name and apps it was saved with, so losing presets.json never drops it
        static Schedule WithCurrentPresets(Schedule s, List<Preset> list)
        {
            Schedule n = new Schedule { On = s.On, SkipUntilTicks = s.SkipUntilTicks, TimeZone = s.TimeZone, Slots = new List<Slot>() };
            foreach (Slot t in s.Slots)
            {
                Preset p = list.FirstOrDefault(x => x.Id == t.PresetId);
                n.Slots.Add(new Slot { PresetId = t.PresetId, Name = p == null ? t.Name : p.Name, Apps = (p == null ? t.Apps : p.Apps).ToList(), Files = Copy(p == null ? t.Files : p.Files), Mute = p == null ? t.Mute : p.Mute, Days = t.Days.ToList(), Start = t.Start, End = t.End });
            }
            return n;
        }

        void SendSchedule(Schedule s, Action after, string refused)
        {
            AskAdmin("schedule " + Store.Pack(Store.ToJson(s)), delegate { schedule = Store.LoadSchedule(); after(); }, refused);
        }

        // ---- schedule

        void OpenTimes() { notice = null; draftTimes = WithCurrentPresets(schedule, presets); picked = null; Go(View.Times); }

        UIElement TimesPage()
        {
            ToggleButton sw = new ToggleButton { IsChecked = draftTimes.On, IsEnabled = !waiting, VerticalAlignment = VerticalAlignment.Center }; sw.SetResourceReference(StyleProperty, "Switch");
            AutomationProperties.SetName(sw, "Run on a schedule"); sw.ToolTip = "Run on a schedule";
            OnToggle(sw, on => draftTimes.On = on);
            DockPanel top = new DockPanel();
            top.Children.Add(Dock(sw, System.Windows.Controls.Dock.Right)); top.Children.Add(Head("Schedule"));

            DockPanel zone = new DockPanel();
            TextBlock where = Text("Times in " + ZoneName(Rules.Zone(draftTimes.TimeZone)), 13, "Muted"); where.TextWrapping = TextWrapping.NoWrap; where.TextTrimming = TextTrimming.CharacterEllipsis;
            where.VerticalAlignment = VerticalAlignment.Center;
            Button change = Btn("Change", "Link", delegate { notice = null; Go(View.Zones); });
            AutomationProperties.SetName(change, "Change time zone");
            zone.Children.Add(Dock(At(change, 6, 0, -8, 0), System.Windows.Controls.Dock.Right)); zone.Children.Add(where);

            if (!draftTimes.Slots.Contains(picked)) picked = draftTimes.Slots.FirstOrDefault();
            StackPanel body = Stack(top, At(zone, 0, 4, 0, 8), Week(),
                                    At(picked == null ? Text("Nothing planned yet. Click a day to add a time.", 14, "Ink") : SlotBox(picked), 0, 12, 0, 0));
            Button add = Btn("Add a time", "Link", delegate { AddTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Rules.Zone(draftTimes.TimeZone)).DayOfWeek.ToString().Substring(0, 3), "13:30", "16:00"); });
            add.HorizontalAlignment = HorizontalAlignment.Left; body.Children.Add(At(add, -8, 4, 0, 4));
            body.Children.Add(Text("Times stay in this zone, even when you travel. Saving asks for your admin sign-in.", 13, "Muted"));
            return Page(body, Pair(Btn("Cancel", "Soft", Back), Btn(waiting ? "Waiting for admin" : "Save", "Go", SaveTimes)));
        }

        void AddTime(string day, string start, string end)
        {
            Preset p = presets.FirstOrDefault();
            if (p == null) { notice = "Make a preset first, then add a time for it."; Render(); return; }
            notice = null;
            picked = new Slot { PresetId = p.Id, Name = p.Name, Apps = p.Apps.ToList(), Files = Copy(p.Files), Mute = p.Mute, Days = new List<string> { day }, Start = start, End = end };
            draftTimes.Slots.Add(picked);
            Render();
        }

        const double HourHeight = 8;
        static readonly string[] PresetColors = { "#FFCF5C", "#F7A08C", "#8FD0B0", "#9CC4EE", "#C9B3EE" };

        Brush PresetBrush(string id) { return new SolidColorBrush(Look.C(PresetColors[Math.Max(0, presets.FindIndex(p => p.Id == id)) % PresetColors.Length])); }

        // The whole week, with a column for each day. Clicking a block edits it, and clicking a gap adds a time there.
        UIElement Week()
        {
            Grid week = new Grid();
            week.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); week.RowDefinitions.Add(new RowDefinition { Height = new GridLength(24 * HourHeight) });
            week.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
            Action<FrameworkElement, int, int> put = delegate(FrameworkElement e, int row, int column) { Grid.SetRow(e, row); Grid.SetColumn(e, column); week.Children.Add(e); };

            foreach (string d in Rules.Days)
            {
                week.ColumnDefinitions.Add(new ColumnDefinition());
                TextBlock head = At(Text(d, 12, "Muted"), 0, 0, 0, 4); head.FontWeight = FontWeights.SemiBold; head.HorizontalAlignment = HorizontalAlignment.Center;
                put(head, 0, week.ColumnDefinitions.Count - 1);
                Border back = new Border { CornerRadius = new CornerRadius(6), Margin = new Thickness(1.5, 0, 1.5, 0) }; back.SetResourceReference(Border.BackgroundProperty, "Fill");
                put(back, 1, week.ColumnDefinitions.Count - 1);
            }
            foreach (int hour in new[] { 6, 12, 18 })
            {
                put(At(Text(hour.ToString("00") + ":00", 11, "Muted"), 0, hour * HourHeight - 8, 0, 0), 1, 0);
                Border rule = new Border { Height = 1, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, hour * HourHeight, 0, 0) }; rule.SetResourceReference(Border.BackgroundProperty, "Page");
                Grid.SetColumnSpan(rule, 7); put(rule, 1, 1);
            }

            Grid[] columns = new Grid[7];
            for (int i = 0; i < 7; i++)
            {
                string day = Rules.Days[i];
                Grid column = columns[i] = new Grid { Background = Brushes.Transparent, Cursor = Cursors.Hand, ToolTip = "Add a time here", Margin = new Thickness(1.5, 0, 1.5, 0) };
                column.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
                {
                    if (waiting) return;
                    int hour = Math.Max(0, Math.Min(23, (int)(e.GetPosition(column).Y / HourHeight)));
                    AddTime(day, hour.ToString("00") + ":00", ((hour + 2) % 24).ToString("00") + ":00");
                };
                put(column, 1, i + 1);
            }
            drawWeek = delegate { DrawBlocks(columns); };
            drawWeek();
            return week;
        }

        void DrawBlocks(Grid[] columns)
        {
            foreach (Grid c in columns) c.Children.Clear();
            List<Tuple<int, double, double>> drawn = new List<Tuple<int, double, double>>();      // day, start and end hour
            foreach (Slot t in draftTimes.Slots)
            {
                double a, b;
                try { a = Rules.ParseTime(t.Start).TotalHours; b = Rules.ParseTime(t.End).TotalHours; }
                catch (UserError) { continue; }      // still being typed
                if (a == b) continue;
                foreach (string d in t.Days)
                {
                    int day = Array.IndexOf(Rules.Days, d);
                    if (day < 0) continue;
                    List<Tuple<int, double, double>> parts = new List<Tuple<int, double, double>> { Tuple.Create(day, a, b > a ? b : 24) };
                    if (b < a && b > 0) parts.Add(Tuple.Create((day + 1) % 7, 0.0, b));      // runs past midnight
                    foreach (Tuple<int, double, double> p in parts)
                    {
                        int under = drawn.Count(o => o.Item1 == p.Item1 && o.Item2 < p.Item3 && p.Item2 < o.Item3);
                        columns[p.Item1].Children.Add(BlockButton(t, d, p.Item2, p.Item3, Math.Min(under, 3) * 8));
                        drawn.Add(p);
                    }
                }
            }
        }

        // Overlapping blocks are indented, so the ones underneath can still be clicked
        Button BlockButton(Slot t, string day, double from, double to, double indent)
        {
            string label = t.Name + ", " + day + " " + t.Start + " to " + t.End;
            double height = Math.Max(8, (to - from) * HourHeight - 1);
            Button b = Btn("", "Block", delegate { picked = t; notice = null; Render(); });
            b.Height = height; b.VerticalAlignment = VerticalAlignment.Top; b.Background = PresetBrush(t.PresetId);
            b.Margin = new Thickness(indent, Math.Min(from * HourHeight, 24 * HourHeight - height), 0, 0);
            b.Content = height < 18 ? null : new TextBlock { Text = t.Name, FontSize = 10.5, TextTrimming = TextTrimming.CharacterEllipsis };
            if (t == picked) b.SetResourceReference(BorderBrushProperty, "Ink");
            AutomationProperties.SetName(b, "Edit " + label); b.ToolTip = label;
            return b;
        }

        FrameworkElement SlotBox(Slot t)
        {
            WrapPanel which = new WrapPanel(), days = new WrapPanel();
            List<Preset> choices = presets.ToList();
            if (choices.All(p => p.Id != t.PresetId)) choices.Insert(0, new Preset { Id = t.PresetId, Name = t.Name, Apps = t.Apps, Files = t.Files, Mute = t.Mute });      // its preset is gone
            foreach (Preset p in choices)
            {
                Preset it = p;
                Ellipse dot = new Ellipse { Width = 9, Height = 9, Fill = PresetBrush(p.Id), Stroke = new SolidColorBrush(Look.C("#22304D")), StrokeThickness = 1, Margin = new Thickness(0, 1, 6, 0) };
                StackPanel tag = new StackPanel { Orientation = Orientation.Horizontal }; tag.Children.Add(dot); tag.Children.Add(new TextBlock { Text = p.Name });
                RadioButton r = new RadioButton { Content = tag, IsChecked = p.Id == t.PresetId, IsEnabled = !waiting };
                AutomationProperties.SetName(r, p.Name);
                r.SetResourceReference(StyleProperty, "Pick");
                r.Checked += delegate { t.PresetId = it.Id; t.Name = it.Name; t.Apps = it.Apps.ToList(); t.Files = Copy(it.Files); t.Mute = it.Mute; drawWeek(); };
                which.Children.Add(r);
            }
            foreach (string d in Rules.Days)
            {
                string day = d;
                ToggleButton b = new ToggleButton { Content = d, IsChecked = t.Days.Contains(d), IsEnabled = !waiting, FontSize = 12.5 };
                b.SetResourceReference(StyleProperty, "Pick"); b.Padding = new Thickness(7, 6, 7, 6); b.Margin = new Thickness(0, 0, 3, 5);
                OnToggle(b, on => { if (on) t.Days.Add(day); else t.Days.Remove(day); drawWeek(); });
                days.Children.Add(b);
            }
            TextBox from = new TextBox { Text = t.Start, Width = 74, IsEnabled = !waiting }, to = new TextBox { Text = t.End, Width = 74, IsEnabled = !waiting };
            foreach (TextBox b in new[] { from, to }) { b.SetResourceReference(BackgroundProperty, "Page"); b.SetResourceReference(BorderBrushProperty, "Page"); }
            // Numbered, because Render finds the focused control again by its name
            string number = " " + (draftTimes.Slots.IndexOf(t) + 1);
            AutomationProperties.SetName(from, "Start time" + number); AutomationProperties.SetName(to, "End time" + number);
            TextBlock here = Text(HereTimes(t), 13, "Muted");
            from.TextChanged += delegate { t.Start = from.Text; here.Text = HereTimes(t); drawWeek(); }; to.TextChanged += delegate { t.End = to.Text; here.Text = HereTimes(t); drawWeek(); };
            Button remove = Btn("Remove", "Link", delegate { draftTimes.Slots.Remove(t); notice = null; Render(); });
            AutomationProperties.SetName(remove, "Remove time" + number);
            TextBlock dash = At(Text("to", 14, "Muted"), 9, 0, 9, 0); dash.VerticalAlignment = VerticalAlignment.Center;
            DockPanel row = new DockPanel { LastChildFill = false };
            row.Children.Add(from); row.Children.Add(dash); row.Children.Add(to); row.Children.Add(Dock(remove, System.Windows.Controls.Dock.Right));
            Border box = new Border { CornerRadius = new CornerRadius(14), Padding = new Thickness(12, 12, 8, 12), Child = Stack(which, days, At(row, 0, 3, 0, 0), SameClock() ? null : At(here, 2, 7, 0, 0)) };
            box.SetResourceReference(Border.BackgroundProperty, "Fill");
            return box;
        }

        // ---- time zone

        static string ZoneName(TimeZoneInfo z) { int i = z.DisplayName.IndexOf(") "); return i < 0 ? z.DisplayName : z.DisplayName.Substring(i + 2); }

        bool SameClock() { DateTime n = DateTime.UtcNow; return Rules.Zone(draftTimes.TimeZone).GetUtcOffset(n) == TimeZoneInfo.Local.GetUtcOffset(n); }

        // A slot's times on this PC's clock, for schedules set in another time zone
        string HereTimes(Slot t)
        {
            DateTime now = DateTime.UtcNow;
            TimeSpan shift = TimeZoneInfo.Local.GetUtcOffset(now) - Rules.Zone(draftTimes.TimeZone).GetUtcOffset(now);
            try { return (DateTime.Today + Rules.ParseTime(t.Start) + shift).ToString("HH:mm") + " to " + (DateTime.Today + Rules.ParseTime(t.End) + shift).ToString("HH:mm") + " on this PC\u2019s clock"; }
            catch (UserError) { return ""; }
        }

        // Places people search for that Windows doesn't mention in its own names
        static readonly Dictionary<string, string> Places = new Dictionary<string, string>
        {
            { "Eastern Standard Time", "New York, Toronto, Miami, Boston" }, { "Central Standard Time", "Chicago, Dallas, Houston" },
            { "Mountain Standard Time", "Denver" }, { "Pacific Standard Time", "Los Angeles, San Francisco, Seattle, Vancouver" },
            { "GMT Standard Time", "United Kingdom, UK, Ireland, Portugal" }, { "W. Europe Standard Time", "Germany, Frankfurt, Zurich, Italy, Netherlands" },
            { "Romance Standard Time", "France, Spain, Belgium" }, { "Central Europe Standard Time", "Czech, Hungary" },
            { "SE Asia Standard Time", "Vietnam, Ho Chi Minh, Saigon, Thailand" }, { "China Standard Time", "Shanghai, Shenzhen" },
            { "Tokyo Standard Time", "Japan" }, { "India Standard Time", "Delhi, Bangalore" }, { "Arabian Standard Time", "Dubai" }
        };

        UIElement ZonesPage()
        {
            string current = draftTimes.TimeZone, local = TimeZoneInfo.Local.Id;
            DateTime now = DateTime.UtcNow;
            // The chosen zone and this PC's own zone come first
            List<TimeZoneInfo> all = TimeZoneInfo.GetSystemTimeZones().OrderBy(z => z.Id == current ? 0 : z.Id == local ? 1 : 2).ToList();
            StackPanel list = new StackPanel();
            TextBox find = new TextBox(); AutomationProperties.SetName(find, "Search for a city or country");
            Action fill = delegate
            {
                list.Children.Clear();
                string want = find.Text.Trim();
                foreach (TimeZoneInfo z in all)
                {
                    string id = z.Id, places;
                    Places.TryGetValue(id, out places);
                    if ((z.DisplayName + " " + z.StandardName + " " + places).IndexOf(want, StringComparison.CurrentCultureIgnoreCase) < 0) continue;
                    TextBlock name = Text(ZoneName(z), 14, "Ink"); name.FontWeight = FontWeights.SemiBold;
                    string sub = TimeZoneInfo.ConvertTimeFromUtc(now, z).ToString("HH:mm") + " there now" + (id == local ? ", same as this PC" : "");
                    RadioButton r = new RadioButton { GroupName = "zones", Content = Stack(name, Text(sub, 12.5, "Muted")), IsChecked = id == current };
                    AutomationProperties.SetName(r, ZoneName(z));
                    r.SetResourceReference(StyleProperty, "Row");
                    r.Click += delegate { draftTimes.TimeZone = id; Go(View.Times); };
                    list.Children.Add(r);
                }
                if (list.Children.Count == 0) list.Children.Add(At(Text("No match. Try the nearest big city.", 14, "Muted"), 12, 12, 12, 12));
            };
            find.TextChanged += delegate { fill(); scroller.ScrollToTop(); };
            find.Loaded += delegate { find.Focus(); };
            fill();

            DockPanel page = new DockPanel();
            page.Children.Add(Dock(At(Stack(Head("Time zone"), Label("Search for a city or country"), find), 24, 14, 24, 10), System.Windows.Controls.Dock.Top));
            page.Children.Add(Dock(At(Btn("Back", "Soft", Back), 24, 12, 24, 20), System.Windows.Controls.Dock.Bottom));
            page.Children.Add(At(Scroll(list), 12, 0, 4, 0));
            return page;
        }

        void SaveTimes()
        {
            Schedule next = WithCurrentPresets(draftTimes, presets);
            try
            {
                Rules.CheckSchedule(next);
                foreach (Slot t in next.Slots) { t.Start = Rules.ParseTime(t.Start).ToString("hh\\:mm"); t.End = Rules.ParseTime(t.End).ToString("hh\\:mm"); }
            }
            catch (UserError e)
            {
                notice = e.Message;
                picked = draftTimes.Slots.FirstOrDefault(t => !Rules.IsValid(t)) ?? picked;      // open the one that needs fixing
                Render(); return;
            }
            SendSchedule(next, delegate { view = View.Home; }, "Not saved. Windows didn\u2019t get an admin sign-in.");
        }
    }
}
