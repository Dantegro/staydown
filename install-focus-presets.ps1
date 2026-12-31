#Requires -RunAsAdministrator
# Focus Presets installer. Builds the app from the source below with the compiler that ships with Windows, then installs it.
# Run from an admin PowerShell window. Run it again to update; your presets are kept.
# To remove it, run this same file with -Uninstall (your presets stay in %LOCALAPPDATA%\FocusPresets).
param([string]$User = "$env:COMPUTERNAME\tinpr", [switch]$Uninstall)
$ErrorActionPreference = 'Stop'
$task = 'Focus Presets'
$dir = Join-Path $env:ProgramFiles 'focus-presets'
$data = Join-Path $env:ProgramData 'focus-presets'
$link = Join-Path ([Environment]::GetFolderPath('CommonPrograms')) 'Focus Presets.lnk'
$exe = Join-Path $dir 'FocusPresets.exe'

function Stop-Everything {
    # Task first, or its every-minute relaunch could bring the old version back
    if (Get-ScheduledTask -TaskName $task -ErrorAction SilentlyContinue) {
        Stop-ScheduledTask -TaskName $task
        Unregister-ScheduledTask -TaskName $task -Confirm:$false
    }
    Get-CimInstance Win32_Process -Filter "Name='FocusPresets.exe' OR Name='powershell.exe'" |
        Where-Object { $_.Name -eq 'FocusPresets.exe' -or $_.CommandLine -like '*focus-presets\focus.ps1*' } |
        ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
    Start-Sleep -Seconds 1
}

if ($Uninstall) {
    Stop-Everything
    foreach ($p in $dir, $data, $link) { if (Test-Path -LiteralPath $p) { Remove-Item -LiteralPath $p -Recurse -Force } }
    Write-Host 'Focus Presets is removed.'
    return
}

$source = @'
// Focus Presets: minimizes the apps in a preset for a set time or on a weekly schedule.
// Written for the C# 5 compiler that ships with Windows, so it can be built without installing anything.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using IOPath = System.IO.Path;

[assembly: AssemblyTitle("Focus Presets")]
[assembly: AssemblyProduct("Focus Presets")]
[assembly: AssemblyVersion("2.0.0.0")]

namespace FocusPresets
{
    // ---------------------------------------------------------------- data

    [DataContract]
    public class Preset
    {
        [DataMember(Name = "id")] public string Id;
        [DataMember(Name = "name")] public string Name;
        [DataMember(Name = "minimize")] public List<string> Apps;
    }

    [DataContract]
    public class PresetFile
    {
        [DataMember(Name = "presets")] public List<Preset> Presets;
    }

    // A session carries its own app list, so editing a preset cannot weaken a running block
    [DataContract]
    public class Session
    {
        [DataMember(Name = "name")] public string Name;
        [DataMember(Name = "apps")] public List<string> Apps;
        [DataMember(Name = "endTicks")] public long EndTicks;
    }

    [DataContract]
    public class Slot
    {
        [DataMember(Name = "presetId")] public string PresetId;
        [DataMember(Name = "name")] public string Name;
        [DataMember(Name = "apps")] public List<string> Apps;
        [DataMember(Name = "days")] public List<string> Days;
        [DataMember(Name = "start")] public string Start;
        [DataMember(Name = "end")] public string End;
    }

    [DataContract]
    public class Schedule
    {
        [DataMember(Name = "on")] public bool On;
        [DataMember(Name = "skipUntilTicks")] public long SkipUntilTicks;
        [DataMember(Name = "slots")] public List<Slot> Slots;
    }

    public class Block
    {
        public string Name;
        public List<string> Apps;
        public DateTime End;      // UTC
        public bool Scheduled;
    }

    public class UserError : Exception { public UserError(string m) : base(m) { } }

    // ---------------------------------------------------------------- rules (no UI, no disk)

    public static class Rules
    {
        public static readonly string[] Days = { "Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun" };
        static readonly TimeZoneInfo London = TimeZoneInfo.FindSystemTimeZoneById("GMT Standard Time");

        public static TimeSpan ParseTime(string text)
        {
            DateTime t;
            if (!DateTime.TryParseExact((text ?? "").Trim(), new[] { "H:mm", "HH:mm" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out t))
                throw new UserError("\u201C" + text + "\u201D isn\u2019t a time. Use 24-hour time, like 13:30.");
            return t.TimeOfDay;
        }

        public static string CleanApp(string s)
        {
            s = (s ?? "").Trim();
            if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) s = s.Substring(0, s.Length - 4);
            return s;
        }

        public static void CheckApp(string app)
        {
            if (app.Equals("explorer", StringComparison.OrdinalIgnoreCase))
                throw new UserError("explorer is the Windows desktop and taskbar, so it can\u2019t be minimized.");
            if (app.Equals("FocusPresets", StringComparison.OrdinalIgnoreCase))
                throw new UserError("Focus Presets can\u2019t minimize itself.");
        }

        public static void CheckPreset(Preset p, IEnumerable<Preset> all)
        {
            if (string.IsNullOrWhiteSpace(p.Name)) throw new UserError("Give the preset a name.");
            if (all.Any(o => o.Id != p.Id && o.Name.Equals(p.Name, StringComparison.OrdinalIgnoreCase)))
                throw new UserError("You already have a preset called " + p.Name + ".");
            if (p.Apps.Count == 0) throw new UserError("Add at least one app to minimize.");
            foreach (string a in p.Apps) CheckApp(a);
        }

        public static void CheckSchedule(Schedule s)
        {
            if (s.On && s.Slots.Count == 0) throw new UserError("Add a time before turning the schedule on.");
            foreach (Slot t in s.Slots)
            {
                if (t.Apps == null || t.Apps.Count == 0 || string.IsNullOrEmpty(t.Name)) throw new UserError("Choose a preset for every time.");
                if (t.Days == null || t.Days.Count == 0 || t.Days.Any(d => !Days.Contains(d))) throw new UserError("Pick at least one day for " + t.Name + ".");
                if (ParseTime(t.Start) == ParseTime(t.End)) throw new UserError(t.Name + " starts and ends at the same time.");
            }
        }

        public static List<Block> Active(IEnumerable<Session> sessions, Schedule sched, DateTime utcNow)
        {
            List<Block> found = new List<Block>();
            foreach (Session s in sessions)
                if (s.EndTicks > utcNow.Ticks)
                    found.Add(new Block { Name = s.Name, Apps = s.Apps, End = new DateTime(s.EndTicks, DateTimeKind.Utc) });
            if (!sched.On || sched.SkipUntilTicks > utcNow.Ticks) return found;

            DateTime local = TimeZoneInfo.ConvertTimeFromUtc(utcNow, London);
            foreach (Slot t in sched.Slots)
            {
                TimeSpan a = ParseTime(t.Start), b = ParseTime(t.End);
                if (b <= a) b = b.Add(TimeSpan.FromDays(1));      // runs past midnight
                for (int back = 0; back <= 1; back++)
                {
                    DateTime day = local.Date.AddDays(-back);
                    if (!t.Days.Contains(day.DayOfWeek.ToString().Substring(0, 3))) continue;
                    if (local >= day + a && local < day + b)
                        found.Add(new Block { Name = t.Name, Apps = t.Apps, End = utcNow + (day + b - local), Scheduled = true });
                }
            }
            return found;
        }
    }

    // ---------------------------------------------------------------- disk

    public static class Store
    {
        // Admin-only folder. The one exception is Sessions, where a standard user may add files but not change or delete them.
        public static readonly string Shared = IOPath.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "focus-presets");
        public static readonly string Sessions = IOPath.Combine(Shared, "sessions");
        public static readonly string ScheduleFile = IOPath.Combine(Shared, "schedule.json");
        public static readonly string Mine = IOPath.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FocusPresets");
        public static readonly string PresetsFile = IOPath.Combine(Mine, "presets.json");
        static readonly string OldConfig = IOPath.Combine(Mine, "config.json");

        public static string ToJson<T>(T value)
        {
            using (MemoryStream m = new MemoryStream())
            {
                new DataContractJsonSerializer(typeof(T)).WriteObject(m, value);
                return Encoding.UTF8.GetString(m.ToArray());
            }
        }

        public static T FromJson<T>(string json)
        {
            using (MemoryStream m = new MemoryStream(Encoding.UTF8.GetBytes(json)))
                return (T)new DataContractJsonSerializer(typeof(T)).ReadObject(m);
        }

        public static void Write(string path, string text)
        {
            string tmp = path + ".tmp";       // write then swap, so a crash cannot leave half a file
            File.WriteAllText(tmp, text, new UTF8Encoding(false));
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }

        public static List<Preset> LoadPresets(out bool first, out string notice)
        {
            notice = null;
            Directory.CreateDirectory(Mine);
            first = !File.Exists(PresetsFile);
            List<Preset> list = null;
            string source = first ? OldConfig : PresetsFile;
            if (File.Exists(source))
            {
                try { list = FromJson<PresetFile>(File.ReadAllText(source)).Presets; }
                catch (Exception e) { Log(e); notice = "Your saved presets couldn\u2019t be read, so you\u2019re seeing the starter ones."; }
            }
            if (list == null)
                list = new List<Preset> { new Preset { Name = "Trading", Apps = new List<string> { "brave", "steam", "steamwebhelper" } } };
            list.RemoveAll(p => p == null || string.IsNullOrWhiteSpace(p.Name) || p.Apps == null);
            foreach (Preset p in list) if (string.IsNullOrEmpty(p.Id)) p.Id = Guid.NewGuid().ToString("N");
            if (first) SavePresets(list);
            return list;
        }

        public static void SavePresets(List<Preset> list) { Write(PresetsFile, ToJson(new PresetFile { Presets = list })); }

        public static Schedule LoadSchedule()
        {
            Schedule s = null;
            try { if (File.Exists(ScheduleFile)) { s = FromJson<Schedule>(File.ReadAllText(ScheduleFile)); if (s.Slots != null) Rules.CheckSchedule(s); } }
            catch (Exception e) { Log(e); s = null; }
            if (s == null) s = new Schedule();
            if (s.Slots == null) s.Slots = new List<Slot>();
            return s;
        }

        public static List<Session> LoadSessions()
        {
            List<Session> list = new List<Session>();
            if (!Directory.Exists(Sessions)) return list;
            foreach (string f in Directory.GetFiles(Sessions, "*.json"))
            {
                try
                {
                    Session s = FromJson<Session>(File.ReadAllText(f));
                    if (s.Apps != null && s.EndTicks > DateTime.UtcNow.Ticks && s.EndTicks <= DateTime.MaxValue.Ticks) list.Add(s);
                }
                catch (Exception e) { Log(e); }
            }
            return list;
        }

        // Returns true if Windows refuses to let this account change the file afterwards
        public static bool AddSession(Session s)
        {
            string path = IOPath.Combine(Sessions, Guid.NewGuid().ToString("N") + ".json");
            byte[] data = Encoding.UTF8.GetBytes(ToJson(s));
            using (FileStream f = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) f.Write(data, 0, data.Length);
            try { using (new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite)) { } return false; }
            catch (UnauthorizedAccessException) { return true; }
        }

        public static void Log(Exception e)
        {
            try
            {
                Directory.CreateDirectory(Mine);
                string path = IOPath.Combine(Mine, "error.log");
                if (File.Exists(path) && new FileInfo(path).Length > 200000) File.Delete(path);
                File.AppendAllText(path, DateTime.Now.ToString("s") + " " + e + Environment.NewLine);
            }
            catch { }
        }
    }

    // ---------------------------------------------------------------- Windows calls

    public static class Win
    {
        delegate bool EnumProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] static extern int GetWindowTextLength(IntPtr h);
        [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] static extern bool ShowWindowAsync(IntPtr h, int cmd);
        [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr p, uint flags, StringBuilder name, ref uint size);
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool SetKernelObjectSecurity(IntPtr h, int info, byte[] sd);
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);

        static readonly uint self = (uint)Process.GetCurrentProcess().Id;

        static string NameOf(uint pid)
        {
            IntPtr p = OpenProcess(0x1000, false, pid);
            if (p == IntPtr.Zero) return "";
            try
            {
                StringBuilder sb = new StringBuilder(1024); uint n = 1024;
                return QueryFullProcessImageName(p, 0, sb, ref n) ? IOPath.GetFileNameWithoutExtension(sb.ToString()) : "";
            }
            finally { CloseHandle(p); }
        }

        static bool IsMainWindow(IntPtr h)
        {
            if (!IsWindowVisible(h) || GetWindowTextLength(h) == 0) return false;
            IntPtr owner = GetWindow(h, 4);     // dialogs hide together with the window that owns them
            return owner == IntPtr.Zero || !IsWindowVisible(owner);
        }

        public static void MinimizeAll(HashSet<string> names)
        {
            Dictionary<uint, bool> seen = new Dictionary<uint, bool>();
            EnumWindows(delegate(IntPtr h, IntPtr l)
            {
                if (!IsMainWindow(h) || IsIconic(h)) return true;
                uint pid; GetWindowThreadProcessId(h, out pid);
                if (pid == self) return true;
                bool hit;
                if (!seen.TryGetValue(pid, out hit)) { hit = names.Contains(NameOf(pid)); seen[pid] = hit; }
                if (hit) ShowWindowAsync(h, 6);
                return true;
            }, IntPtr.Zero);
        }

        public static List<string> OpenApps()
        {
            SortedDictionary<string, bool> found = new SortedDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            EnumWindows(delegate(IntPtr h, IntPtr l)
            {
                if (!IsMainWindow(h)) return true;
                uint pid; GetWindowThreadProcessId(h, out pid);
                string name = pid == self ? "" : NameOf(pid);
                if (name.Length > 0) found[name] = true;
                return true;
            }, IntPtr.Zero);
            foreach (string skip in new[] { "explorer", "TextInputHost" }) found.Remove(skip);
            return found.Keys.ToList();
        }

        // While a block runs, stop this account ending the process. Admin and Windows itself still can.
        public static void GuardProcess(bool on)
        {
            try
            {
                string me = WindowsIdentity.GetCurrent().User.Value;
                string sddl = "D:P(A;;0x1FFFFF;;;SY)(A;;0x1FFFFF;;;BA)" + (on
                    ? "(A;;0x101000;;;" + me + ")(A;;0x20000;;;S-1-3-4)"
                    : "(A;;0x1FFFFF;;;" + me + ")");
                RawSecurityDescriptor sd = new RawSecurityDescriptor(sddl);
                byte[] raw = new byte[sd.BinaryLength];
                sd.GetBinaryForm(raw, 0);
                if (!SetKernelObjectSecurity(GetCurrentProcess(), 4, raw)) throw new Win32Exception();
            }
            catch (Exception e) { Store.Log(e); }
        }

        // Match the Windows 11 title bar to the app. Older versions ignore this.
        public static void TitleBar(IntPtr h, Color back, Color text, bool dark)
        {
            try
            {
                int d = dark ? 1 : 0, b = back.R | back.G << 8 | back.B << 16, t = text.R | text.G << 8 | text.B << 16;
                DwmSetWindowAttribute(h, 20, ref d, 4);
                DwmSetWindowAttribute(h, 35, ref b, 4);
                DwmSetWindowAttribute(h, 36, ref t, 4);
            }
            catch { }
        }
    }

    // ---------------------------------------------------------------- program

    public static class Program
    {
        const string ShowSignal = "Local\\FocusPresets.Show";
        public static bool Exiting;

        [STAThread]
        public static int Main(string[] args)
        {
            try
            {
                if (args.Length > 0 && args[0] == "--admin") return AdminTask(args);
                return RunApp(args.Contains("--background"));
            }
            catch (Exception e) { Store.Log(e); return 1; }
        }

        // Runs as a separate, elevated copy: the only code that can end a session or change the schedule
        static int AdminTask(string[] args)
        {
            if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator)) return 5;
            if (args[1] == "end")
            {
                foreach (string f in Directory.GetFiles(Store.Sessions)) File.Delete(f);
                Schedule s = Store.LoadSchedule();
                long skip = long.Parse(args[2], CultureInfo.InvariantCulture);
                if (skip > DateTime.UtcNow.Ticks) { s.SkipUntilTicks = skip; Store.Write(Store.ScheduleFile, Store.ToJson(s)); }
                return 0;
            }
            if (args[1] == "schedule")
            {
                string json = Encoding.UTF8.GetString(Convert.FromBase64String(args[2]));
                Rules.CheckSchedule(Store.FromJson<Schedule>(json));
                Store.Write(Store.ScheduleFile, json);
                return 0;
            }
            return 2;
        }

        static int RunApp(bool background)
        {
            bool first;
            using (Mutex one = new Mutex(true, "Local\\FocusPresets", out first))
            using (EventWaitHandle show = new EventWaitHandle(false, EventResetMode.AutoReset, ShowSignal))
            {
                if (!first) { if (!background) show.Set(); return 0; }

                Application app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                app.DispatcherUnhandledException += delegate(object s, DispatcherUnhandledExceptionEventArgs e) { Store.Log(e.Exception); e.Handled = true; };
                app.SessionEnding += delegate { Exiting = true; };
                app.Resources = (ResourceDictionary)XamlReader.Parse(Look.Styles);

                MainWindow win = new MainWindow();
                ThreadPool.RegisterWaitForSingleObject(show, delegate { win.Dispatcher.BeginInvoke(new Action(win.Reveal)); }, null, -1, false);

                using (Forms.NotifyIcon tray = new Forms.NotifyIcon())
                {
                    using (Stream ico = Assembly.GetExecutingAssembly().GetManifestResourceStream("app.ico"))
                        tray.Icon = new System.Drawing.Icon(ico, Forms.SystemInformation.SmallIconSize);
                    tray.Text = "Focus Presets";
                    tray.Visible = true;
                    tray.MouseClick += delegate { win.Reveal(); };
                    if (!background || win.FirstRun) win.Reveal();
                    app.Run();
                    tray.Visible = false;
                }
            }
            return 0;
        }

        // Asks Windows for an admin sign-in, runs the elevated copy, then reports back on the UI thread
        public static void RunAsAdmin(string arguments, Dispatcher ui, Action<bool> done)
        {
            string exe = Assembly.GetExecutingAssembly().Location;
            Thread t = new Thread(delegate()
            {
                bool ok = false;
                try
                {
                    using (Process p = Process.Start(new ProcessStartInfo(exe, "--admin " + arguments) { UseShellExecute = true, Verb = "runas" }))
                    { p.WaitForExit(); ok = p.ExitCode == 0; }
                }
                catch (Win32Exception) { }                  // prompt was cancelled or refused
                catch (Exception e) { Store.Log(e); }
                ui.BeginInvoke(new Action(delegate { done(ok); }));
            });
            t.SetApartmentState(ApartmentState.STA);
            t.IsBackground = true;
            t.Start();
        }
    }

    // ---------------------------------------------------------------- look

    public static class Look
    {
        public static Color C(string hex) { return (Color)ColorConverter.ConvertFromString(hex); }

        public static void Theme(bool night)
        {
            ResourceDictionary r = Application.Current.Resources;
            Set(r, "Scene", night ? "#1D2B47" : "#D6E8F2");
            Set(r, "Page", night ? "#1D2B47" : "#FBFCFD");
            Set(r, "Ink", night ? "#F2F6FB" : "#22304D");
            Set(r, "Muted", night ? "#A9B8D0" : "#5A6982");
            Set(r, "Fill", night ? "#2B3B5C" : "#EAF1F6");
            Set(r, "FillHover", night ? "#364A70" : "#DCE8F0");
            Set(r, "Shelf", night ? "#4A5E88" : "#22304D");
            Set(r, "GoFill", night ? "#FFCF5C" : "#22304D");
            Set(r, "GoText", night ? "#22304D" : "#FFFFFF");
            Set(r, "Warn", night ? "#FFB39F" : "#B23A1E");
        }

        static void Set(ResourceDictionary r, string key, string hex)
        {
            SolidColorBrush b = new SolidColorBrush(C(hex)); b.Freeze(); r[key] = b;
        }

        public const string Styles = @"
<ResourceDictionary xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
  <Style x:Key='Ring'><Setter Property='Control.Template'><Setter.Value><ControlTemplate>
    <Rectangle Margin='-3' RadiusX='12' RadiusY='12' Stroke='#F58A72' StrokeThickness='2'/></ControlTemplate></Setter.Value></Setter></Style>

  <Style x:Key='Base' TargetType='ButtonBase'>
    <Setter Property='Cursor' Value='Hand'/><Setter Property='FocusVisualStyle' Value='{StaticResource Ring}'/>
    <Setter Property='Foreground' Value='{DynamicResource Ink}'/><Setter Property='Background' Value='Transparent'/>
    <Setter Property='Padding' Value='14,9'/><Setter Property='FontWeight' Value='SemiBold'/>
    <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='ButtonBase'>
      <Border x:Name='b' Background='{TemplateBinding Background}' CornerRadius='10' Padding='{TemplateBinding Padding}'>
        <ContentPresenter HorizontalAlignment='{TemplateBinding HorizontalContentAlignment}' VerticalAlignment='Center'/></Border>
      <ControlTemplate.Triggers>
        <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='b' Property='Opacity' Value='0.86'/></Trigger>
        <Trigger Property='IsEnabled' Value='False'><Setter TargetName='b' Property='Opacity' Value='0.45'/></Trigger>
      </ControlTemplate.Triggers></ControlTemplate></Setter.Value></Setter>
  </Style>
  <Style x:Key='Go' TargetType='ButtonBase' BasedOn='{StaticResource Base}'>
    <Setter Property='Background' Value='{DynamicResource GoFill}'/><Setter Property='Foreground' Value='{DynamicResource GoText}'/>
    <Setter Property='Padding' Value='18,13'/><Setter Property='FontSize' Value='15'/></Style>
  <Style x:Key='Soft' TargetType='ButtonBase' BasedOn='{StaticResource Base}'>
    <Setter Property='Background' Value='{DynamicResource Fill}'/></Style>
  <Style x:Key='Link' TargetType='ButtonBase' BasedOn='{StaticResource Base}'>
    <Setter Property='Foreground' Value='{DynamicResource Muted}'/><Setter Property='Padding' Value='8,6'/></Style>

  <Style x:Key='Row' TargetType='RadioButton'>
    <Setter Property='Cursor' Value='Hand'/><Setter Property='FocusVisualStyle' Value='{StaticResource Ring}'/>
    <Setter Property='Foreground' Value='{DynamicResource Ink}'/><Setter Property='Margin' Value='0,0,0,4'/>
    <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='RadioButton'>
      <Border x:Name='b' Background='Transparent' CornerRadius='12' Padding='14,10'><Grid>
        <Grid.ColumnDefinitions><ColumnDefinition Width='30'/><ColumnDefinition/></Grid.ColumnDefinitions>
        <Ellipse x:Name='o' Width='18' Height='18' HorizontalAlignment='Left' Stroke='{DynamicResource Muted}' StrokeThickness='2'/>
        <Ellipse x:Name='i' Width='18' Height='18' HorizontalAlignment='Left' Fill='#FFCF5C' Stroke='{DynamicResource Ink}' StrokeThickness='2' Visibility='Hidden'/>
        <ContentPresenter Grid.Column='1' VerticalAlignment='Center'/></Grid></Border>
      <ControlTemplate.Triggers>
        <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='b' Property='Background' Value='{DynamicResource Fill}'/></Trigger>
        <Trigger Property='IsChecked' Value='True'><Setter TargetName='b' Property='Background' Value='{DynamicResource Fill}'/><Setter TargetName='i' Property='Visibility' Value='Visible'/></Trigger>
      </ControlTemplate.Triggers></ControlTemplate></Setter.Value></Setter>
  </Style>

  <Style x:Key='Pick' TargetType='ToggleButton' BasedOn='{StaticResource Base}'>
    <Setter Property='Background' Value='{DynamicResource Page}'/><Setter Property='Padding' Value='9,6'/><Setter Property='Margin' Value='0,0,5,5'/>
    <Style.Triggers><Trigger Property='IsChecked' Value='True'>
      <Setter Property='Background' Value='#FFCF5C'/><Setter Property='Foreground' Value='#22304D'/></Trigger></Style.Triggers></Style>

  <Style x:Key='Switch' TargetType='ToggleButton'>
    <Setter Property='Cursor' Value='Hand'/><Setter Property='FocusVisualStyle' Value='{StaticResource Ring}'/>
    <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='ToggleButton'>
      <Border x:Name='t' Width='46' Height='26' CornerRadius='13' Background='{DynamicResource Muted}'>
        <Ellipse x:Name='k' Width='20' Height='20' Fill='White' HorizontalAlignment='Left' Margin='3,0'/></Border>
      <ControlTemplate.Triggers><Trigger Property='IsChecked' Value='True'>
        <Setter TargetName='t' Property='Background' Value='#2E8F6E'/><Setter TargetName='k' Property='HorizontalAlignment' Value='Right'/></Trigger>
      </ControlTemplate.Triggers></ControlTemplate></Setter.Value></Setter>
  </Style>

  <Style TargetType='TextBox'>
    <Setter Property='Foreground' Value='{DynamicResource Ink}'/><Setter Property='CaretBrush' Value='{DynamicResource Ink}'/>
    <Setter Property='Background' Value='{DynamicResource Fill}'/><Setter Property='Padding' Value='10,9'/><Setter Property='BorderBrush' Value='{DynamicResource Fill}'/>
    <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='TextBox'>
      <Border x:Name='b' Background='{TemplateBinding Background}' BorderBrush='{TemplateBinding BorderBrush}' BorderThickness='2' CornerRadius='10'>
        <ScrollViewer x:Name='PART_ContentHost' HorizontalScrollBarVisibility='Hidden' VerticalScrollBarVisibility='Hidden'/></Border>
      <ControlTemplate.Triggers><Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='b' Property='BorderBrush' Value='#F58A72'/></Trigger></ControlTemplate.Triggers>
    </ControlTemplate></Setter.Value></Setter>
  </Style>

  <Style TargetType='ScrollBar'>
    <Setter Property='Width' Value='8'/><Setter Property='MinWidth' Value='8'/>
    <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='ScrollBar'>
      <Track x:Name='PART_Track' IsDirectionReversed='True'><Track.Thumb><Thumb><Thumb.Template><ControlTemplate TargetType='Thumb'>
        <Border CornerRadius='4' Background='{DynamicResource Muted}' Opacity='0.5'/></ControlTemplate></Thumb.Template></Thumb></Track.Thumb></Track>
    </ControlTemplate></Setter.Value></Setter>
  </Style>
</ResourceDictionary>";

        static SolidColorBrush B(string hex) { return new SolidColorBrush(C(hex)); }

        // The character: a little app window. Asleep when nothing is running, awake while it keeps watch.
        public static FrameworkElement Buddy(bool awake, double size)
        {
            Canvas c = new Canvas { Width = 120, Height = 104 };
            Brush ink = B("#22304D"), butter = B("#FFCF5C"), blush = B("#F58A72");
            Put(c, new Rectangle { Width = 18, Height = 16, RadiusX = 7, RadiusY = 7, Fill = blush }, 32, 88);
            Put(c, new Rectangle { Width = 18, Height = 16, RadiusX = 7, RadiusY = 7, Fill = blush }, 70, 88);
            Put(c, new Rectangle { Width = 104, Height = 80, RadiusX = 22, RadiusY = 22, Fill = butter, Stroke = ink, StrokeThickness = 4 }, 8, 14);
            for (int i = 0; i < 3; i++) Put(c, new Ellipse { Width = 7, Height = 7, Fill = i == 0 ? blush : ink }, 24 + i * 11, 26);
            Put(c, new Ellipse { Width = 14, Height = 9, Fill = blush }, 22, 65);
            Put(c, new Ellipse { Width = 14, Height = 9, Fill = blush }, 84, 65);
            if (awake)
            {
                foreach (double x in new[] { 37.0, 72.0 })
                {
                    Canvas eye = new Canvas { Width = 12, Height = 16, RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new ScaleTransform() };
                    Put(eye, new Ellipse { Width = 12, Height = 16, Fill = ink }, 0, 0);
                    Put(eye, new Ellipse { Width = 4, Height = 5, Fill = Brushes.White }, 6, 3);
                    Put(c, eye, x, 46);
                    if (SystemParameters.ClientAreaAnimation)
                    {
                        DoubleAnimationUsingKeyFrames blink = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromSeconds(5), RepeatBehavior = RepeatBehavior.Forever };
                        blink.KeyFrames.Add(new LinearDoubleKeyFrame(1, TimeSpan.FromSeconds(4.7)));
                        blink.KeyFrames.Add(new LinearDoubleKeyFrame(0.1, TimeSpan.FromSeconds(4.8)));
                        blink.KeyFrames.Add(new LinearDoubleKeyFrame(1, TimeSpan.FromSeconds(4.9)));
                        eye.RenderTransform.BeginAnimation(ScaleTransform.ScaleYProperty, blink);
                    }
                }
                Line(c, "M 53,68 Q 60,75 67,68", ink, 4);
            }
            else
            {
                Line(c, "M 35,54 Q 43,62 51,54", ink, 4);
                Line(c, "M 69,54 Q 77,62 85,54", ink, 4);
                Line(c, "M 56,69 Q 60,72 64,69", ink, 4);
                Line(c, "M 96,8 L 105,8 L 96,18 L 105,18", ink, 3.5);
                Line(c, "M 111,-3 L 117,-3 L 111,4 L 117,4", ink, 3);
            }
            Viewbox v = new Viewbox { Width = size, Height = size * 104 / 120, Child = c, SnapsToDevicePixels = false };
            AutomationProperties.SetName(v, awake ? "Awake: a block is running" : "Asleep: nothing is running");
            return v;
        }

        static void Put(Canvas c, UIElement e, double x, double y) { Canvas.SetLeft(e, x); Canvas.SetTop(e, y); c.Children.Add(e); }

        static void Line(Canvas c, string d, Brush b, double w)
        {
            c.Children.Add(new System.Windows.Shapes.Path { Data = Geometry.Parse(d), Stroke = b, StrokeThickness = w, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round });
        }
    }

    // ---------------------------------------------------------------- window

    public class MainWindow : Window
    {
        static readonly FontFamily Display = new FontFamily("Bahnschrift, Segoe UI, Open Sans");
        enum View { Home, Presets, Edit, Times }

        public readonly bool FirstRun;
        List<Preset> presets;
        List<Session> sessions;
        Schedule schedule;
        List<Block> active = new List<Block>();
        string activeKey = "", notice, selectedId;
        View view = View.Home;
        int minutes = 120;
        bool confirming, waiting, unlocked;
        TextBlock countdown;

        Preset draft; bool draftIsNew;                // preset being edited
        Schedule draftTimes;                          // schedule being edited

        public MainWindow()
        {
            Title = "Focus Presets";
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
            Closing += delegate(object s, CancelEventArgs e) { if (!Program.Exiting) { e.Cancel = true; Hide(); } };
            PreviewKeyDown += delegate(object s, KeyEventArgs e) { if (e.Key == Key.Escape && !waiting) { e.Handled = true; Back(); } };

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

        void Tick()
        {
            active = Rules.Active(sessions, schedule, DateTime.UtcNow);
            string key = string.Join("|", active.Select(b => b.Name + b.Scheduled + (b.Scheduled ? "" : b.End.Ticks.ToString())));
            if (key != activeKey)
            {
                bool was = activeKey != "", now = key != "";
                activeKey = key;
                if (was != now) { Win.GuardProcess(now); if (view == View.Presets && !now) view = View.Home; }
                if (view == View.Home || view == View.Presets) { confirming = false; Render(); } else Theme();
            }
            if (active.Count == 0) return;
            HashSet<string> names = new HashSet<string>(active.SelectMany(b => b.Apps), StringComparer.OrdinalIgnoreCase);
            Win.MinimizeAll(names);
            if (countdown != null) countdown.Text = Remaining();
        }

        string Remaining()
        {
            TimeSpan t = active.Max(b => b.End) - DateTime.UtcNow;
            if (t < TimeSpan.Zero) t = TimeSpan.Zero;
            t = TimeSpan.FromSeconds(Math.Ceiling(t.TotalSeconds));
            return ((int)t.TotalHours) + ":" + t.Minutes.ToString("00") + ":" + t.Seconds.ToString("00");
        }

        // ---- navigation

        void Go(View v) { view = v; confirming = false; Render(); }

        void Back()
        {
            notice = null;
            if (confirming) { confirming = false; Render(); }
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
            countdown = null;
            SetResourceReference(BackgroundProperty, "Page");
            Content = view == View.Edit ? EditPage() : view == View.Times ? TimesPage()
                    : view == View.Home && active.Count > 0 ? RunningPage() : HomePage();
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

        static ScrollViewer Scroll(UIElement content)
        {
            return new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };
        }

        TextBlock Notice()
        {
            if (string.IsNullOrEmpty(notice)) return null;
            TextBlock t = At(Text(notice, 13, "Warn"), 0, 0, 0, 10);
            return t;
        }

        static string Hours(int m)
        {
            int h = m / 60, r = m % 60;
            return h == 0 ? r + " min" : r == 0 ? h + (h == 1 ? " hour" : " hours") : h + " h " + r + " min";
        }

        static string Clock(DateTime utc)
        {
            DateTime l = utc.ToLocalTime();
            return l.ToString(l.Date == DateTime.Now.Date ? "HH:mm" : "ddd HH:mm");
        }

        // The buddy sits on a taskbar, with whatever is being kept minimized lined up beside it
        FrameworkElement SceneTop(UIElement words, bool awake, double height)
        {
            Grid g = new Grid { Height = height };
            g.SetResourceReference(Panel.BackgroundProperty, "Scene");
            FrameworkElement shelf = new Border { Height = 10, VerticalAlignment = VerticalAlignment.Bottom };
            shelf.SetResourceReference(Border.BackgroundProperty, "Shelf");
            FrameworkElement buddy = Look.Buddy(awake, awake ? 164 : 112);
            buddy.VerticalAlignment = VerticalAlignment.Bottom; buddy.HorizontalAlignment = HorizontalAlignment.Right;
            At(buddy, 0, 0, 24, 9);
            g.Children.Add(shelf); g.Children.Add(buddy); g.Children.Add(words);
            return g;
        }

        // ---- home

        UIElement HomePage()
        {
            bool running = active.Count > 0;
            DockPanel page = new DockPanel();
            if (running)
                page.Children.Add(Dock(At(Stack(Head("Start another preset")), 24, 14, 24, 8), System.Windows.Controls.Dock.Top));
            else
            {
                TextBlock h = At(Text("What are you\nworking on?", 25, "Ink", true), 24, 22, 150, 0);
                page.Children.Add(Dock(SceneTop(h, false, 136), System.Windows.Controls.Dock.Top));
            }

            Preset chosen = presets.FirstOrDefault(p => p.Id == selectedId);
            page.Children.Add(Dock(At(StartPanel(chosen, running), 24, 12, 24, 16), System.Windows.Controls.Dock.Bottom));

            StackPanel list = new StackPanel();
            if (presets.Count == 0) list.Children.Add(At(Text("No presets yet. Make one and choose which apps it should keep minimized.", 14, "Muted"), 12, 12, 12, 12));
            foreach (Preset p in presets)
            {
                Preset it = p;
                TextBlock apps = Text(string.Join(", ", p.Apps), 12.5, "Muted"); apps.TextWrapping = TextWrapping.NoWrap; apps.TextTrimming = TextTrimming.CharacterEllipsis;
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
            if (confirming && chosen != null)
            {
                p.Children.Add(At(Text("Keep " + string.Join(", ", chosen.Apps) + " minimized until " + Clock(DateTime.UtcNow.AddMinutes(minutes)) + "? Only an admin can end it early.", 14, "Ink"), 0, 0, 0, 14));
                Button yes = Btn("Start", "Go", Start);
                p.Children.Add(Pair(Btn("Not yet", "Soft", Back), yes));
                yes.Loaded += delegate { yes.Focus(); };
            }
            else
            {
                Button less = Btn("\u2212", "Soft", delegate { minutes = Math.Max(30, minutes - 30); Render(); });
                Button more = Btn("+", "Soft", delegate { minutes = Math.Min(720, minutes + 30); Render(); });
                AutomationProperties.SetName(less, "30 minutes less"); AutomationProperties.SetName(more, "30 minutes more");
                less.Width = more.Width = 46; less.FontSize = more.FontSize = 17; less.Padding = more.Padding = new Thickness(0, 8, 0, 9);
                TextBlock len = Text(Hours(minutes), 20, "Ink", true); len.HorizontalAlignment = HorizontalAlignment.Center; len.VerticalAlignment = VerticalAlignment.Center;
                DockPanel row = new DockPanel();
                row.Children.Add(Dock(less, System.Windows.Controls.Dock.Left)); row.Children.Add(Dock(more, System.Windows.Controls.Dock.Right)); row.Children.Add(len);
                p.Children.Add(At(row, 0, 0, 0, 10));
                Button go = Btn(chosen == null ? "Start" : "Start " + chosen.Name, "Go", delegate { notice = null; confirming = true; Render(); });
                go.IsEnabled = chosen != null;
                p.Children.Add(go);
            }
            Button times = running ? Btn("Back to the timer", "Link", Back) : Btn(schedule.On ? "Schedule is on" : "Schedule is off", "Link", OpenTimes);
            times.HorizontalAlignment = HorizontalAlignment.Center;
            p.Children.Add(At(times, 0, 8, 0, 0));
            return p;
        }

        void Start()
        {
            Preset p = presets.FirstOrDefault(x => x.Id == selectedId);
            if (p == null) return;
            Session s = new Session { Name = p.Name, Apps = p.Apps.ToList(), EndTicks = DateTime.UtcNow.AddMinutes(minutes).Ticks };
            notice = null;
            try { unlocked = !Store.AddSession(s); }
            catch (Exception e) { Store.Log(e); unlocked = false; notice = "This block is running, but it couldn\u2019t be saved, so it won\u2019t survive a restart."; }
            sessions.Add(s);
            view = View.Home; confirming = false;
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
            foreach (string a in order.SelectMany(b => b.Apps).Distinct(StringComparer.OrdinalIgnoreCase))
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
            FrameworkElement scene = SceneTop(tiles, true, double.NaN);
            page.Children.Add(scene);
            return page;
        }

        void EndNow()
        {
            long skip = active.Where(b => b.Scheduled).Select(b => b.End.Ticks).DefaultIfEmpty(0).Max();
            AskAdmin("end " + skip.ToString(CultureInfo.InvariantCulture), delegate
            {
                sessions = Store.LoadSessions(); schedule = Store.LoadSchedule(); unlocked = false;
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
            notice = null; draftIsNew = p == null;
            draft = p == null ? new Preset { Id = Guid.NewGuid().ToString("N"), Name = "", Apps = new List<string>() }
                              : new Preset { Id = p.Id, Name = p.Name, Apps = p.Apps.ToList() };
            Go(View.Edit);
        }

        FrameworkElement Head(string s) { return At(Text(s, 25, "Ink", true), 0, 0, 0, 0); }

        TextBlock Label(string s) { TextBlock t = At(Text(s, 14, "Ink"), 0, 18, 0, 7); t.FontWeight = FontWeights.SemiBold; return t; }

        UIElement EditPage()
        {
            TextBox name = new TextBox { Text = draft.Name, MaxLength = 40, IsEnabled = !waiting };
            AutomationProperties.SetName(name, "Preset name");
            name.TextChanged += delegate { draft.Name = name.Text; };
            if (draftIsNew && draft.Name == "" && draft.Apps.Count == 0) name.Loaded += delegate { name.Focus(); };

            WrapPanel mine = new WrapPanel();
            foreach (string a in draft.Apps)
            {
                string app = a;
                Button x = Btn(app + "  \u00D7", "Soft", delegate { draft.Apps.Remove(app); notice = null; Render(); });
                AutomationProperties.SetName(x, "Remove " + app); x.ToolTip = "Remove";
                x.Padding = new Thickness(11, 6, 11, 7); mine.Children.Add(At(x, 0, 0, 6, 6));
            }
            if (draft.Apps.Count == 0) mine.Children.Add(Text("None yet. Pick from the open apps, or type a name.", 13, "Muted"));

            TextBox typed = new TextBox { IsEnabled = !waiting }; AutomationProperties.SetName(typed, "App name to add");
            Action addTyped = delegate { if (AddApp(typed.Text)) Render(); };
            typed.KeyDown += delegate(object s, KeyEventArgs e) { if (e.Key == Key.Enter) { e.Handled = true; addTyped(); } };
            Button add = Btn("Add", "Soft", addTyped);
            DockPanel row = new DockPanel();
            row.Children.Add(Dock(At(add, 8, 0, 0, 0), System.Windows.Controls.Dock.Right)); row.Children.Add(typed);

            WrapPanel open = new WrapPanel();
            foreach (string a in Win.OpenApps().Where(n => !draft.Apps.Contains(n, StringComparer.OrdinalIgnoreCase)))
            {
                string app = a;
                Button b = Btn("+ " + app, "Soft", delegate { if (AddApp(app)) Render(); });
                b.Padding = new Thickness(11, 6, 11, 7); open.Children.Add(At(b, 0, 0, 6, 6));
            }
            if (open.Children.Count == 0) open.Children.Add(Text("No other apps are open.", 13, "Muted"));

            StackPanel body = Stack(Head(draftIsNew ? "New preset" : "Edit preset"), Label("Name"), name, Label("Keep these minimized"), mine,
                                    Label("Open right now"), open, Label("Add by name, like foobar2000"), row);
            if (!draftIsNew)
            {
                Button del = Btn("Delete this preset", "Link", DeletePreset); del.HorizontalAlignment = HorizontalAlignment.Left;
                del.SetResourceReference(ForegroundProperty, "Warn"); body.Children.Add(At(del, -8, 16, 0, 8));
            }
            Button save = Btn(waiting ? "Waiting for admin sign-in" : "Save", "Go", SavePreset);
            return Page(body, Pair(Btn("Cancel", "Soft", Back), save));
        }

        UIElement Page(UIElement body, UIElement actions)
        {
            DockPanel page = new DockPanel();
            page.Children.Add(Dock(At(Stack(Notice(), actions), 24, 12, 24, 20), System.Windows.Controls.Dock.Bottom));
            page.Children.Add(At(Scroll(new Border { Child = body, Padding = new Thickness(24, 14, 16, 8) }), 0, 0, 4, 0));
            return page;
        }

        bool AddApp(string raw)
        {
            string app = Rules.CleanApp(raw);
            if (app == "") return false;
            notice = null;
            try { Rules.CheckApp(app); } catch (UserError e) { notice = e.Message; return true; }
            if (!draft.Apps.Contains(app, StringComparer.OrdinalIgnoreCase)) draft.Apps.Add(app);
            return true;
        }

        void SavePreset()
        {
            draft.Name = draft.Name.Trim();
            try { Rules.CheckPreset(draft, presets); } catch (UserError e) { notice = e.Message; Render(); return; }
            List<Preset> next = presets.Select(p => p.Id == draft.Id ? draft : p).ToList();
            if (draftIsNew) next.Add(draft);
            CommitPresets(next, draft.Id);
        }

        void DeletePreset() { CommitPresets(presets.Where(p => p.Id != draft.Id).ToList(), null); }

        // Presets on a live schedule are part of the lock, so changing one of those needs admin too
        void CommitPresets(List<Preset> next, string select)
        {
            Action save = delegate
            {
                try { Store.SavePresets(next); } catch (Exception e) { Store.Log(e); notice = "Your presets couldn\u2019t be saved. Check that the disk isn\u2019t full."; return; }
                presets = next;
                selectedId = select ?? (next.Count > 0 ? next[0].Id : null);
                view = active.Count > 0 ? View.Presets : View.Home;
            };
            Schedule after = WithCurrentPresets(schedule, next);
            if (schedule.On && Store.ToJson(after) != Store.ToJson(schedule))
            {
                if (after.Slots.Count == 0) after.On = false;
                SendSchedule(after, save, "Not saved. This preset is on your schedule, so changing it needs an admin sign-in.");
            }
            else { notice = null; save(); Render(); }
        }

        static Schedule WithCurrentPresets(Schedule s, List<Preset> list)
        {
            Schedule n = new Schedule { On = s.On, SkipUntilTicks = s.SkipUntilTicks, Slots = new List<Slot>() };
            foreach (Slot t in s.Slots)
            {
                Preset p = list.FirstOrDefault(x => x.Id == t.PresetId);
                if (p != null) n.Slots.Add(new Slot { PresetId = p.Id, Name = p.Name, Apps = p.Apps.ToList(), Days = t.Days.ToList(), Start = t.Start, End = t.End });
            }
            return n;
        }

        void SendSchedule(Schedule s, Action after, string refused)
        {
            AskAdmin("schedule " + Convert.ToBase64String(Encoding.UTF8.GetBytes(Store.ToJson(s))), delegate { schedule = Store.LoadSchedule(); after(); }, refused);
        }

        // ---- schedule

        void OpenTimes() { notice = null; draftTimes = WithCurrentPresets(schedule, presets); Go(View.Times); }

        UIElement TimesPage()
        {
            ToggleButton sw = new ToggleButton { IsChecked = draftTimes.On, IsEnabled = !waiting }; sw.SetResourceReference(StyleProperty, "Switch");
            AutomationProperties.SetName(sw, "Run on a schedule");
            sw.Click += delegate { draftTimes.On = sw.IsChecked == true; };
            DockPanel top = new DockPanel();
            TextBlock l = Text("Run on a schedule", 15, "Ink"); l.FontWeight = FontWeights.SemiBold; l.VerticalAlignment = VerticalAlignment.Center;
            top.Children.Add(Dock(sw, System.Windows.Controls.Dock.Right)); top.Children.Add(l);

            StackPanel body = Stack(Head("Schedule"), At(top, 0, 18, 0, 6), At(Text("Times are London time. Saving asks for your admin sign-in.", 13, "Muted"), 0, 0, 0, 14));
            foreach (Slot t in draftTimes.Slots) body.Children.Add(SlotBox(t));
            Button add = Btn("Add a time", "Link", delegate
            {
                Preset p = presets.FirstOrDefault();
                if (p == null) { notice = "Make a preset first, then add a time for it."; Render(); return; }
                notice = null;
                draftTimes.Slots.Add(new Slot { PresetId = p.Id, Name = p.Name, Apps = p.Apps.ToList(), Days = new List<string>(), Start = "13:30", End = "16:00" });
                Render();
            });
            add.HorizontalAlignment = HorizontalAlignment.Left; body.Children.Add(At(add, -8, 0, 0, 0));
            return Page(body, Pair(Btn("Cancel", "Soft", Back), Btn(waiting ? "Waiting for admin" : "Save", "Go", SaveTimes)));
        }

        UIElement SlotBox(Slot t)
        {
            WrapPanel which = new WrapPanel(), days = new WrapPanel();
            foreach (Preset p in presets)
            {
                Preset it = p;
                RadioButton r = new RadioButton { Content = p.Name, IsChecked = p.Id == t.PresetId, IsEnabled = !waiting };
                r.SetResourceReference(StyleProperty, "Pick");
                r.Click += delegate { t.PresetId = it.Id; t.Name = it.Name; t.Apps = it.Apps.ToList(); };
                which.Children.Add(r);
            }
            foreach (string d in Rules.Days)
            {
                string day = d;
                ToggleButton b = new ToggleButton { Content = d, IsChecked = t.Days.Contains(d), IsEnabled = !waiting, FontSize = 12.5 };
                b.SetResourceReference(StyleProperty, "Pick"); b.Padding = new Thickness(7, 6, 7, 6); b.Margin = new Thickness(0, 0, 3, 5);
                b.Click += delegate { if (b.IsChecked == true) t.Days.Add(day); else t.Days.Remove(day); };
                days.Children.Add(b);
            }
            TextBox from = new TextBox { Text = t.Start, Width = 74, IsEnabled = !waiting }, to = new TextBox { Text = t.End, Width = 74, IsEnabled = !waiting };
            foreach (TextBox b in new[] { from, to }) { b.SetResourceReference(BackgroundProperty, "Page"); b.SetResourceReference(BorderBrushProperty, "Page"); }
            AutomationProperties.SetName(from, "Start time"); AutomationProperties.SetName(to, "End time");
            from.TextChanged += delegate { t.Start = from.Text; }; to.TextChanged += delegate { t.End = to.Text; };
            Button remove = Btn("Remove", "Link", delegate { draftTimes.Slots.Remove(t); notice = null; Render(); });
            TextBlock dash = At(Text("to", 14, "Muted"), 9, 0, 9, 0); dash.VerticalAlignment = VerticalAlignment.Center;
            DockPanel row = new DockPanel { LastChildFill = false };
            row.Children.Add(from); row.Children.Add(dash); row.Children.Add(to); row.Children.Add(Dock(remove, System.Windows.Controls.Dock.Right));
            Border box = new Border { CornerRadius = new CornerRadius(14), Padding = new Thickness(12, 12, 8, 12), Margin = new Thickness(0, 0, 0, 10), Child = Stack(which, days, At(row, 0, 3, 0, 0)) };
            box.SetResourceReference(Border.BackgroundProperty, "Fill");
            return box;
        }

        void SaveTimes()
        {
            Schedule next = WithCurrentPresets(draftTimes, presets);
            try
            {
                Rules.CheckSchedule(next);
                foreach (Slot t in next.Slots) { t.Start = Rules.ParseTime(t.Start).ToString("hh\\:mm"); t.End = Rules.ParseTime(t.End).ToString("hh\\:mm"); }
            }
            catch (UserError e) { notice = e.Message; Render(); return; }
            SendSchedule(next, delegate { view = View.Home; }, "Not saved. Windows didn\u2019t get an admin sign-in.");
        }
    }
}
'@

$icon = @'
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
//1czv3/XdX//1mv0P9MKhr/T0U//1zO+v9d1v//Xdb//1zO+f9PRD//TCoa/1mv0P9d1v//XMz7/1zW//5SWVv/TCUT50woF8tSSkX/W9D//VzN/P9d2f//U2x2/0wnFP9MJhT/VpOs/13W/f9d1v3/VpOt/0wm
FP9MJxT/U2x2/13a//9cy/r/XNb//lJZW/9MJRPnTCgXy1JKRf9b0P/9XM7+/13U//9RWFn/TCsb/0wnFf9UfY3/Xdj//13Y//9UfY3/TCcV/0wrG/9RWFn/XdX//1zM+/9c1v/+Ullb/0wlE+dMKBfLUkpF/1vQ
//1czf3/Xdj//1Jjaf9MKhr/TCcW/1WLof9d2P//Xdj//1WLof9MJxb/TCoa/1Jjaf9d2P//XMv6/1zW//5SWVv/TCUT50woF8tSSkX/W9D//VzN/P9d2P//V5y3/0seCf9NMiX/Wrzi/1zS//9c0v//Wrzi/00y
Jf9LHgn/V5y3/13Y//9cy/r/XNb//lJZW/9MJRPnTCgXzFJLRv9b0P/9XM///1zO/v9c0///VpCn/1ijwv9d1v//XM7+/1zO/v9d1v//WKPC/1aQp/9c0///XM/+/1zO/f9c1v/+Ulpc/0slE+hLKRnGUkY//lvP
//1czv3/XM///1zO//9d2f//Xdb//1zO/v9cz///XM///1zO/v9d1v//Xdn//1zO//9cz///XM38/1zV//5SVVX+TCYV40wxJIZRLRz/WKjK+13d//9cyvn/XMz7/1zK+P9cy/n/XMz7/1zM+/9czPv/XMz7/1zL
+f9cyvj/XMz7/1zL+v9d2f//Wbrj+1E0Jf9MLiGpTz00HU0rGu1SRkD/Wbzf+l3b//5d2v/+Xdr//l3a//5d2v/+Xdr//l3a//5d2v/+Xdr//l3a//5d2v/+Xdv//lvG6vtRUlH+TikY+1A3MjMAAAAATTUoTE8s
G/ZTOCz/VW91/1aDkf9WgJH/VoGS/1aBkv9WgZL/VoGS/1aBkv9WgZL/VoGR/1aDkf9VdH3/Uz40/1ArGv9LMihlAAAAAH9/AAIAAAAASzkuLFAwIJ9NJRLcTCQR6UsjEOlLIhDqSyIQ6ksiEOpLIhDqSyIQ6ksi
EOpLIxDpTCQQ6U0kEuBPLh2rTTgrOwAAAABVAAADAAAAAH8AAAIAAAAAAAAAAFVxjQlVY2MSVVVVElVVVRJVVVUSVVVVElVVVRJVVVUSVVVVElVVVRJVY2MSVWpqDAAAAAAAAAAAVQAAAwAAAAAAAAAAAAAAAAAA
AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAACgAAAAYAAAAMAAAAAEAIAAAAAAAYAkAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAFVV
AAMAAAAAAAAAAEhISAdVRkYSVUY4ElVGOBJVRjgSVUY4ElVGOBJVRjgSVUY4ElVGOBJVRjgSVUY4ElVGRhJMTEwKAAAAAAAAAAB/AAACAAAAAAAAAAAAAAAAfwAAAgAAAABLMydATjQmpU4tHtlMKRrpTCkZ6Uwp
GepMKRnqTCkZ6kwpGepMKRnqTCkZ6kwpGepMKRnqTCkZ6UwpGulMLBzeTzQmrk40J04AAAAAAAAAAQAAAAFVVQADAAAAAE0yJIRRMCD/USkX/1E9M/9RS0X/UUlF/1FKRf9RSkX/UUpF/1FKRf9RSkX/UUpF/1FK
Rf9RSkX/UUlF/1FLRf9RQTf/USoZ/1IvHv9NMyWbfwAAAn9/AAIAAAAATTMlbVQxIP9NOC38VpSp+1vH7/1cz/3+XM7//lzP//5cz//+XM///lzP//5cz//+XM///lzP//5cz//+XM7//lzP/f5byfH+V523/E5A
OvpVMB7/TTMmiwAAAABRNi0cTS8h804yJPxZr9P9Xt///1zQ//9cz///XM///1zP//9cz///XM///1zN/P9czfz/XM/+/1zP//9cz///XM///1zP//9c0P//Xd3//1q95P5POjD7Ti4f/041JzRNNitwUCgV/1J0
gfxd3f//XMr5/1zO/v9cz///XM///1zP//9czf7/XND//13Z//9d2f//XNH//1zN/f9cz///XM/+/1zP//9cz/7/XMr5/13d//9ViJ38UCgU/040J5NNMyalUCoY/liiwfxd2P3/XM38/1zP//9cz///XM///1zO
/v9d1f//XM35/1eduv9XmbT/W8fy/13X//9czv7/XM///1zP//9cz///XM79/13V/v9ZtNn9UDAg/00xIsVNMiWsUCwa/1ioyfxd2P//XM38/1zP//9cz///XMz7/1zR+/9auNv/Tj0z/0sbBf9LGwX/TTIk/1mr
yv9c0/v/XMz6/1zP//9cz///XM79/13V//9ZueD9UDIl/0wvIcxNMiWrUCwa/1inyPxd2P//XM38/1zP//9czv7/Xdb//13d//9av+X/UmNq/1Ntd/9TdID/UmJp/1q42v9d3f//Xdb//1zP//9cz///XM79/13V
//9ZuN/9UDIk/0wvIctNMiWrUCwa/1inyPxd2P//XM38/1zO/f9d1v//VpKr/1FaXf9bvuX/Xt///13W//9d2P//Xd3//1vJ8/9SYWf/VYSX/13V//9czv7/XM79/13V//9ZuN/9UDIk/0wvIctNMiWrUCwa/1in
yPxd2P//XMz6/13V//9Zs9f/TCsb/0sdCP9QU1P/XNL8/1zM+/9cy/n/Xdf+/1Jlbf9LHgj/TCQS/1ehwP9d2P//XMz7/13V//9ZuN/9UDIk/0wvIctNMiWrUCwa/1inyPxd2P//XMr5/13b//9Uf5D/TCUT/001
Kf9NMCL/Wrff/1zU//9c0P//W8Xx/046MP9NMiX/TCcV/1Nsdf9d2v//XMv6/13V//9ZuN/9UDIk/0wvIctNMiWrUCwa/1inyPxd1///XMv5/13a//9Ta3P/TCYU/000J/9MKRn/WKTE/13W//9c0///Wrbb/00w
Iv9NMiT/TCkY/1FYWf9d1v//XMz7/13V//9ZuN/9UDIk/0wvIctNMiWrUCwa/1inyPxd1///XMr5/13b//9TdID/TCYT/000J/9MLB3/Wa3R/13V//9c0v//Wr3n/001KP9NMiX/TCgX/1JhZv9d2P//XMv6/13V
//9ZuN/9UDIk/0wvIctNMiWrUCwa/1inyPxd2P//XMv6/13Z//9XnLr/TCQR/00rG/9OPjX/XMr2/1zQ//9czv3/XNP+/1BNTP9MKRf/TCIP/1WInv9d2///XMv6/13V//9ZuN/9UDIk/0wvIctOMyWqUCwa/1in
x/xd2P//XM38/1zP/v9c0fv/UmBl/0wqGf9Xk6v/Xdj//1zN/P9czf3/Xdf//1ikwf9NMCH/UFFQ/1vJ8v9c0f7/XM38/13V//9ZuN79UDIk/00vIspNMiWsUCwa/1ioyfxd2P//XM38/1zO/v9c0v//XM7+/1q+
5/9d1f//XM7+/1zP//9cz///XM7+/13V//9bwOr/XMv5/1zT//9czv7/XM79/13V//9ZueD9UDMl/0wvIcxNNCahUCoX/lefvfxd2P3/XM38/1zP//9czv//XM///1zT//9czv3/XM///1zP//9cz///XM///1zO
/f9c0///XND//1zO/v9cz///XM78/13W/f9YsdX9UC8f/k0wI8JNNypmUCgW/1JrdPxd3f//XMv5/1zO/f9czv7/XM79/1zN/f9czv7/XM7+/1zO/v9czv7/XM7+/1zO/v9czf3/XM79/1zO/v9czv7/XMr5/13e
//9Tf5D8UCgU/041KIlQNSgTTS8i6k8uHv1YoMD8XuD//13T//9c0f//XNL//1zS//9c0v//XNL//1zS//9c0v//XNL//1zS//9c0v//XNL//1zR//9c0///Xt///1mx1P1ONCf8TS8g+UwzJigAAAAATDEmV1My
Iv9OMSL/VH6O+1q73fxbxvD9WsXw/VrF8f1axfH9WsXx/VrF8f1axfH9WsXx/VrF8f1axfH9WsXw/VvG8P1aveH9VYqc+002Kv1VMSD/TDIldAAAAABVVQADAAAAAEwxJGhPMSL3UikW/1EzJf9RPjL/UT0y/1E9
Mv9RPTL/UT0y/1E9Mv9RPTL/UT0y/1E9Mv9RPTL/UT0y/1E+Mv9RNij/UikW/08wIP9MMiZ/AAAAAFVVAAMAAAAAfwAAAgAAAABMMyYoTzYph00wIsFNLB7TTCwc1EwsHtRMLB7UTCwe1EwsHtRMLB7UTCwe1Ews
HtRMLB7UTCwc1E0sHtNOLyDGTzYokUsyKDMAAAAAfwAAAgAAAAAAAAAAAAAAAFVVAAMAAAAAAAAAAAAAAAAAAQEAAAEBAAABAQAAAQEAAAEBAAABAQAAAQEAAAEBAAABAQAAAQEAAAEBAAEBAQAAAAAAAAAAAAAA
AABVVQADAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAoAAAAIAAAAEAA
AAABACAAAAAAAIAQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAASy8lG1U2JCo4HBwJAAAAAAAAAAEAAAAAAAAAAAAAAAAAAAAAAAAAAQAAAAAAAAADTjAkKk8v
HyAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAFmMzMFfwAAAkswIYNQMiPuTjAj91AxI9hOMSA+fwAAAlUqKgY/PwAEPz8ABFUqKgY/Pz8ETjAkKk8x
Is1OMCL4TzEi80wwIZlIJCQHZjMzBX8AAAIAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAFVVQADAAAAAAAAAABOMCFEVTUm/04xI/9NMCL+UjQl/0wwIuUAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
AABNMSLKVDUm/0wwIv5NMCL/VjYm/0svI2UAAAAAAAAAAFVVAAMAAAABAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAABAAAAAAAAAABRRTkWUTkuWE0xI8JPMSP8TC8h/E0wIv5MLyH9TjAi/00uIa9MMCGfTC8hoEwv
IaBMMCGfTC8hpk0vIftMMCL9TTAi/kwvIfxPMSL8TTEj0083LWBMOzMeAAAAAAAAAAB/AAACAAAAAAAAAAAAAAAAAAAAAQAAAAA/PwAETTQog04sG+pRJxT/Ty0d/0wwIv9NMCL/TTAi/00wIv9NMCL+UTMk/1I0
Jf9SNCX/UjQl/1I0Jf9SMyX/TTAi/00wIv9NMCL/TTAi/00xIv9OLh7/USgV/04rGvFONSeVRDMiDwAAAAB/AAACAAAAAAAAAAIAAAABSy0eEU8zJb5TKhb/UEVA/1WFlfxYrc39Wrjc/1q23f9at93/Wrfd/1q3
3f9auN/8Wrjg+1q44PtauOD7Wrjg+1q44Ptat93/Wrfd/1q33f9att3/Wrfc/1mx0f1VjJ77UElE/1IqF/9PMiTRSjEpHwAAAAAAAAACf38AAlVVAANMMSW9UysY/1JvevlczfX+Xdv//13W//9d1P//XdX//13V
//9d1f//XdX//13V//9d1f//XdX//13V//9d1f//XdX//13V//9d1f//XdX//13V//9d1P//Xdb//13b//9c0Pn+U3qK+VEsG/9NMSPVSDYkDn8AAAIAAAAATjUoclMrGP9Ra3X5Xdz//1zQ//9czPv/XM39/1zO
/f9czv3/XM79/1zO/f9czv3/XM79/1zM+v9cy/r/XMv6/1zL+v9czf3/XM79/1zO/f9czv3/XM79/1zO/f9czv3/XMz7/1zP/v9e3///U3qK+lMqF/9MNCiSAAAAAExMTApLLB3hUD0z/VvH8/1c0v3/XM39/1zO
//9czv//XM7//1zP//9cz///XM///1zP//9czv7/Xdj//13b//9d2///Xdn//1zP//9czv7/XM///1zP//9cz///XM7//1zO//9czv//XM3+/1zP/P9c0Pz+UElF/UwpGvNVQjgbTzkuR04mE/9Td4T+Xdv//1zM
+/9c0f//WtT//1vU//9b0///XM///1zP//9czv//XNH//13W//9Yor7/U295/1Nsdf9XmbP/XNP//1zT//9czv7/XM///1zP//9b0///WtT//1rU//9b0f//XMz7/13b//9Vi6H9UCcU/0w1LGhMMyd7USoY/1if
vfxd2P7/W8/8/17J/v9oq/r/aqL5/2S2+/9c0P//XM///1zP/f9czvf/UmRp/0sbBf9MKhv/TS0e/0saBP9QVFP/W8fu/1zR/v9czv7/W9H//2O6/P9qo/n/aKj5/1/G/v9b0P3/XdX+/1my1vxRMCD+TDAinU0x
JItRLBv/WKjJ/F3Y//9czPz/b5T3/3SE9P9ziPT/dIL0/2es+v9a0/7/XdH+/1vC6P9QS0j/U295/1vE6P9bx+3/VH6O/09GQP9at9v/XdP//1rS/v9ktfv/dIP0/3OH9P90hfT/cY72/13J/f9c1v//Wrng/FE0
Jf9OLyCtTDIliFEsG/9Yp8j8Xdj//1zN/P9tmvj/dIT0/3OH9P9zhfT/ZrH6/1vR/P9cy/v/XNL//1zU//9c0///XdX//1zT//9d1f//XNT//1zT//9cy/v/W9D8/2O4+/9zh/X/c4b0/3SF9P9vlPf/Xcr9/1zW
//9auN/8UTMk/04wIapMMiWJUSwb/1inyPxd1///W878/1zN//9ltPv/aKv6/2K9/P9b0v//Xdn//13a//9c0P//XM7+/1zO/v9czv7/XM7+/1zO/f9czv7/XM///13a//9d2v//W9P//2DB/f9nrPr/ZrH7/13L
/v9b0P3/XdT//1q54PxRMyT/TS8gq0wyJYlRLBv/WKfI/F3Y//9czfz/XND//1vU//9a1P//W9P//1zP+/9VgZL/VHeF/1zK9P9c0f7/XM7+/1zP//9cz///XM/+/1zQ/v9cz/v/VYGS/1R3hf9cyfT/W9T+/1rU
//9a1P//XND//1zO/f9d1f//Wrng/FEzJP9NLyCrTDIliVEsG/9Yp8j8Xdj//1zN/P9cz///XM7//1zM/P9d2f//VYGS/0sfCv9LHgn/U213/13Z//9czfz/XM///1zP//9czfz/Xdr//1WBkv9LHwr/Sx4J/1Nt
d/9d2P//XMz8/1zO//9cz///XM79/13V//9aueD8UTMk/00vIKtMMiWJUSwb/1inyPxd2P//XM38/1zP//9cz///XND//1zN+/9PRD7/TS0e/00xJP9ONyz/W8Lu/1zS//9czv7/XM///1zQ//9czfv/T0Q+/00t
Hv9NMST/Tjcs/1vC7v9c0v//XM7+/1zP//9czv3/XdX//1q54PxRMyT/TS8gq0wyJYlRLBv/WKfI/F3Y//9czfz/XM///1zO/v9c0v//W8Pv/046MP9NLyD/TTAj/00wIv9atdv/XdX//1zO/f9czv7/XNL//1vD
7/9OOjD/TS8g/00wI/9NMCL/WrXb/13V//9czv3/XM///1zO/f9d1f//Wrng/FEzJP9NLyCrTDIliVEsG/9Yp8j8Xdj//1zN/P9cz///XM///1zP/v9c0P3/T0hD/00sHf9NMCP/Tjow/1vF8f9c0v//XM7+/1zP
//9cz/7/XND9/09IQ/9NLB3/TTAj/046MP9bxfH/XNL//1zO/v9cz///XM79/13V//9aueD8UTMk/00vIKtMMiWJUSwb/1inyPxd2P//XM38/1zP//9cz///XM38/13Z//9WjaP/SyEN/0seCf9Ueoj/Xdn//1zN
/P9cz///XM///1zN/P9d2f//Vo2j/0shDf9LHgn/VHqI/13Z//9czfz/XM///1zP//9czv3/XdX//1q54PxRMyT/TS8gq0wyJYlRLBv/WKfI/F3Y//9czfz/XM///1zP//9cz///XM/+/1zT//9WlK3/Vouh/1zP
/P9c0P7/XM/+/1zP//9cz///XM///1zP/v9c0///VpSt/1aLof9cz/z/XND+/1zP/v9cz///XM///1zO/f9d1f//Wrng/FEzJP9NLyCrSzEkilEsG/9Yp8j8Xdj//1zN/P9cz///XM///1zP//9cz///XM///13Z
//9d2v//XM///1zP//9cz///XM///1zP//9cz///XM///1zP//9d2f//Xdr//1zP//9cz///XM///1zP//9cz///XM79/13V//9aueD8UTMk/00vIKxMMyaFUSsa/1ilxvxd2P//XM38/1zP//9czv//XM///1zP
//9czv3/XMz7/1zL+v9czv7/XM79/1zO/v9czv7/XM///1zP//9cz///XM///1zN/P9czfz/XM///1zP//9cz///XM///1zP//9czv3/XdX//1q43vxRMiP/TS8hp0w2K11PJxT/VYuh/V3a/v9czPv/XM///1vS
//9b0f//W9D//13U//9c1P//XdX//1zQ//9d1f//XNT//1zT//9czv//XM///1zP//9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zN/P9d2f7/V527/FEqGP9MNCh/TEQzHkwnF/NRV1j+XNf//lzM
+/9b0P//aKn6/22X9f9fzf//WbPV/1BJRv9Vhpn/Xdn9/1R1gv9QUVD/Wr3j/13T/v9czv7/XM///1zP//9cz///XM///1zP//9cz///XM///1zP//9cz///XMz7/13b//9SZ27+TScV/U48MzcAAAAATDEkplIs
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
//9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zR//9d1f//Xdv//1zO9v9UfYz/TCob/kwuIPpUNif/Sy8hkQAAAABVVQADAAAAAFVVAAMAAAAATzAjOk8yI/5OMSP7TCgX/laM
of9d3f//XNH//1zM+/9czv3/XM7+/1zP//9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zO
/v9czv3/XMz8/1zP//9d3v//V5iy/0wrHP9NLyH6UjQl/04wIVUAAAAAVVUAA38AAAJ/AAACTDAhzlE1J/9LJRL8VYCT/13e//9czPr/XM7+/1zP//9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zP
//9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zO/v9cy/r/Xd7//1aQqf9LJxX9TzMl/kwvIuZVKioMAAAAAQAA
AABOLyJLUjUm/0soF/xQU1P/XdX//1zO+/9czv7/XM///1zP//9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zN/P9czfz/XM///1zP//9czfz/XM38/1zP//9cz///XM///1zP
//9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zP//9cz///XM37/13a//9SY2j/TCYU+1M2KP9NMCJpAAAAAAAAAABMMCKqUjUn/kwoF/tYpMP/Xdn//1zM/P9cz///XM///1zO//9czv//XM7//1zP
//9cz///XM///1zP//9cz///XM///1zP//9czv//XM7+/13Y//9d2f//XND//1zP//9d2P//Xdn//1zP//9czv7/XM///1zP//9cz///XM///1zP//9cz///XM///1zO//9czv//XM7//1zP//9cz///XM38/13W
/v9Zstf/TC0d/FEzJP5MMCLHAAAAAFUcHAlNMCPgTywc/05EP/5czfv/XM/+/1zP//9cz///XM7//1vS//9b1P//W9T//1vR//9czv//XM///1zP//9cz///XM///1zO//9c0P//XdX//1eduP9SZmz/UE5L/1BM
Sf9SYmf/VpSr/1zS//9c0v//XM7+/1zP//9cz///XM///1zP//9czv//XNH//1vT//9a1P//W9L//1zP//9cz///XM///1zO/f9d1P//UFNT/k0pGP9NMSTzUS0kHE4wJCpNMiX5TCcU/1Jmbf5d2f//XM38/1zP
//9c0P//W9L//2DD/f9ktfv/ZLb7/1/G/v9b0///XM///1zP//9cz///XM/+/1zQ/f9d1P//U2t0/0wlFP9MIxH/SyAM/0sgDP9MIxD/TCQS/1FcX/9czvf/XNL+/1zO/v9cz///XM///1zP//9b0///Xsj+/2O3
/P9ktfv/YMH9/1vR//9c0P//XM///1zM+/9d2///VHmI/0wkEv5PNCb/Sy4gR0wvIEZPNCb/TCQS/lR9jf9d2///XMz7/1zP//9c0P//aaX5/3OI9f90hvT/dIb0/3KJ9f9nrPr/W9H//1zO//9cz///XM38/13Y
//9Sa3b/SxkD/0wsHP9OPjb/Umlu/1Nscv9PQz7/TCwc/0saBP9RWVz/XdX9/1zO/f9cz///XM7//1vS//9lsvv/cov1/3OG9P90hvT/c4f1/2uf+P9dzf7/XND//1zM/P9d2v//VpGp/0slE/xRNSf/Sy8jZUsu
IEdPNCb/TCQS/lR/kf9d2///XMv7/1rU//9lsfv/dIP0/3KL9f9yi/X/cov1/3KL9f90hPT/Y7r8/1vT//9czv//XM7+/1zR/v9XmbD/UE9N/1FcX/9bxur/Xdn//13Z//9czfP/Umly/1BMSf9Xlqv/XM/8/1zP
/v9czv//W9L//2DB/f9zh/X/cor1/3KL9f9yi/X/coz1/3SC9P9oqfr/W9T//1zM+/9d2v//VpOt/0slE/xRNSf/TC8iZ0suIEdPNCb/TCQS/lR/kP9d2///XMv7/1vT//9ktfv/dIT0/3KK9f9yi/X/cov1/3OJ
9f9zhvT/Yr38/1vT//9czv//XM///1zP//9d2v//XNH//1zO/f9c1P//XMz8/1zM/P9c0///XND//1zQ//9d2///XM///1zP//9czv//W9H//1/E/f9yifX/c4j1/3KL9f9yi/X/cor1/3SC9P9nrfr/W9T//1zM
+/9d2v//VpOs/0slE/xRNSf/TC8iZ0suIEdPNCb/TCQS/lR/kP9d2///XMz7/1zP//9b0f//Z636/3GN9f9zh/X/c4j1/3GO9v9ls/v/W9L//1zN/v9czfz/XM79/1zP//9czfz/XM///1zP//9czv7/XM///1zP
//9czv7/XM///1zP//9czfz/XM///1zO/v9czfz/XM39/1vS//9juvz/cJH2/3OI9f9zh/X/cov1/2mn+f9cz///XM///1zN/P9d2v//VpOs/0slE/xRNSf/TC8iZ0suIEdPNCb/TCQS/lR/kP9d2///XMz7/1zP
//9cz///W9P//17K/v9ivfz/Yb79/13L/v9b0///XM39/1zT//9d2v//XdT//1zN/f9cz///XM///1zP/v9cz///XM///1zP//9cz///XM///1zP//9cz///XM39/1zT//9d2v//XNT//1zN/f9b0///XM3//2G/
/f9ivfz/Xsj+/1vT//9c0P//XM///1zN/P9d2v//VpOs/0slE/xRNSf/TC8iZ0suIEdPNCb/TCQS/lR/kP9d2///XMz7/1zP//9cz///XM7//1zQ//9b0///W9P//1zQ//9czP7/Xdf//1q+6P9Wkqr/Wrfe/13X
//9czv7/XM///1zP//9cz///XM///1zP//9cz///XM///1zP//9czf7/Xdf//1q+6P9Wkqr/Wrfe/13X//9czf7/XND//1vS//9b0///W9H//1zO//9cz///XM///1zN/P9d2v//VpOs/0slE/xRNSf/TC8iZ0su
IEdPNCb/TCQS/lR/kP9d2///XMz7/1zP//9cz///XM///1zP//9czv//XM7//1zN/f9d1v//WavK/002K/9MJBH/TS8g/1ectv9d2P//XM39/1zP//9cz///XM///1zP//9cz///XM///1zN/f9d1v//WavK/002
K/9MJBH/TS8g/1ectv9d2P//XM39/1zO//9czv//XM///1zP//9cz///XM///1zN/P9d2v//VpOs/0slE/xRNSf/TC8iZ0suIEdPNCb/TCQS/lR/kP9d2///XMz7/1zP//9cz///XM///1zP//9cz///XM///1zQ
/v9cz/n/T0ZB/0wnFf9NNSr/TCsb/043Lf9bxO7/XNL//1zO/v9cz///XM///1zP//9cz///XM///1zQ/v9cz/n/T0ZB/0wnFf9NNSr/TCsb/043Lf9bxO7/XNL//1zO/v9cz///XM///1zP//9cz///XM///1zN
/P9d2v//VpOs/0slE/xRNSf/TC8iZ0suIEdPNCb/TCQS/lR/kP9d2///XMz7/1zP//9cz///XM///1zP//9cz///XM38/13Y//9Yo8L/TCgX/00yJv9NMCL/TTMn/0wlE/9Wj6f/Xdr//1zN+/9cz///XM///1zP
//9cz///XM38/13Y//9Yo8L/TCgX/00yJv9NMCL/TTMn/0wlE/9Wj6f/Xdr//1zN+/9cz///XM///1zP//9cz///XM///1zN/P9d2v//VpOs/0slE/xRNSf/TC8iZ0suIEdPNCb/TCQS/lR/kP9d2///XMz7/1zP
//9cz///XM///1zP//9cz///XMz7/13b//9UgpX/TCQS/00zJv9NMCL/TTIl/0wlE/9Tb3r/Xdr//1zN/P9cz///XM///1zP//9cz///XMz7/13b//9UgpX/TCQS/00zJv9NMCL/TTIl/0wlE/9Tb3r/Xdr//1zN
/P9cz///XM///1zP//9cz///XM///1zN/P9d2v//VpOs/0slE/xRNSf/TC8iZ0suIEdPNCb/TCQS/lR/kP9d2///XMz7/1zP//9cz///XM///1zP//9cz///XMz7/13b//9Ufo7/TCQS/00zJv9NMCL/TTIl/0wl
FP9Ta3T/Xdr//1zN/P9cz///XM///1zP//9cz///XMz7/13b//9Ufo7/TCQS/00zJv9NMCL/TTIl/0wlFP9Ta3T/Xdr//1zN/P9cz///XM///1zP//9cz///XM///1zN/P9d2v//VpOs/0slE/xRNSf/TC8iZ0su
IEdPNCb/TCQS/lR/kP9d2///XMz7/1zP//9cz///XM///1zP//9cz///XM38/13a//9Wk63/TCUU/00yJv9NMCL/TTMm/0wkEv9Uf5D/Xdv//1zM+/9cz///XM///1zP//9cz///XM38/13a//9Wk63/TCUU/00y
Jv9NMCL/TTMm/0wkEv9Uf5D/Xdv//1zM+/9cz///XM///1zP//9cz///XM///1zN/P9d2v//VpOs/0slE/xRNSf/TC8iZ0suIEdPNCb/TCQS/lR/kP9d2///XMz7/1zP//9cz///XM///1zP//9cz///XM7+/1zT
//9bwOn/TTQn/00vIf9NMyf/TTIl/0wqGv9Zsdb/Xdb//1zO/f9cz///XM///1zP//9cz///XM7+/1zT//9bwOn/TTQn/00vIf9NMyf/TTIl/0wqGv9Zsdb/Xdb//1zO/f9cz///XM///1zP//9cz///XM///1zN
/P9d2v//VpOs/0slE/xRNSf/TC8iZ0suIEdPNCb/TCQS/lR/kP9d2///XMz7/1zP//9cz///XM///1zP//9cz///XM///1zN/P9d2f//VYGS/0sfC/9MKhn/Sx4K/1Nuef9d1///XM39/1zP//9cz///XM///1zP
//9cz///XM///1zN/P9d2f//VYGS/0sfC/9MKhn/Sx4K/1Nuef9d1///XM39/1zP//9cz///XM///1zP//9cz///XM///1zN/P9d2v//VpOs/0slE/xRNSf/TC8iZ0suIEdPNCb/TCQS/lR/kP9d2///XMz7/1zP
//9cz///XM///1zP//9cz///XM///1zP//9cz/3/XdT//1aNpP9RVlb/VYKU/1zR/f9c0P7/XM/+/1zP//9cz///XM///1zP//9cz///XM///1zP//9cz/3/XdT//1aNpP9RVlb/VYKU/1zR/f9c0P7/XM/+/1zP
//9cz///XM///1zP//9cz///XM///1zN/P9d2v//VpOs/0slE/xRNSf/TC8iZ0suIEdPNCb/TCQS/lR/kP9d2///XMz7/1zP//9cz///XM///1zP//9cz///XM///1zP//9cz///XM7+/13Z//9d1///Xdn//1zP
//9czv//XM///1zP//9cz///XM///1zP//9cz///XM///1zP//9cz///XM7+/13Z//9d1///Xdn//1zP//9czv//XM///1zP//9cz///XM///1zP//9cz///XM///1zN/P9d2v//VpOs/0slE/xRNSf/TC8iZ0su
IEdPNCb/TCQS/lR/kP9d2///XMz7/1zP//9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zN/P9czf3/XM38/1zP/v9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zN
/P9czf3/XM38/1zP/v9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zN/P9d2v//VpOs/0slE/xRNSf/TC8iZ0suIEdPNCb/TCQS/lR+j/9d2///XMz7/1zP//9cz///XM///1zP//9cz///XM///1zP
//9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zN
/P9d2v//VpKr/0slE/xRNSf/TC8iZ00xIS5NMSX7TCYT/1Jqcv5d2v//XM38/1zP//9cz///XM///1zO//9czv//XM7//1zP//9cz///XM7+/1zN/P9czfz/XM7+/1zP//9cz///XM38/1zN/P9czv3/XM///1zP
//9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zM+/9d2/7/VH2O/0wkEv5PNCb/SS4hTFUqFQxNMSPkTysb/09KR/5c0P3/XM/+/1zP
//9cz///XM///1vS//9b0///W9P//1zQ//9czv//XNP//13Y//9d2P//XNP//1zO//9c0P//Xdj//13Y//9d1f//XM7//1zP//9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zP
//9cz///XM///1zP//9cz///XM///1zN/f9d1///UVxf/k0oFv9NMSX2Ui0lIgAAAABMMCKzUjQm/ksqGvxYq87/Xdf+/1zN/P9czv//W9L//2HA/f9tmvf/aKr6/1zO/v9c0/7/W8Lp/1Jkav9SZGr/W8Lo/13T
/v9czvn/VHqI/1FWVv9Zrc7/Xdb//1zO/f9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zP//9cz///XM79/13U/v9au+T/TDIl/VAxI/5MMCLOAAAAAQAA
AABOMSJYUzUn/0smFfxRX2P/Xdn//1zM+/9cz///XM3+/3CS9v9zhvT/dIP0/2Ww+P9b3f//UmNq/0shDf9LIQ3/UmFn/17i//9ViqD/TCAM/0wmFP9PQTr/XMv2/1zQ/v9czv7/XM///1zP//9cz///XM///1zP
//9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zP//9cz///XMv6/13d//9Tcn3/TCQS+1M2KP9NMSJ3AAAAAAAAAAFVKioGTC8h21AzJv5LJxX9VpGq/13d//9by/r/XM3+/3CS9v9zhvT/dIP0/2Ww
+P9b3f//UmNq/0shDf9LIQ3/UmFn/17i//9ViqD/TCAM/0wmFP9PQTr/XMv2/1zQ/v9czv7/XM///1zP//9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zP//9cy/r/Xdz//1ij
wv9MKxv9TjEj/U0wIvBQNSgTAAAAAVVVAAMAAAAATS4hTFE0Jf9NLiD6TS8h/lilw/9e3P//W9H+/2C++v9tmvb/aKr5/1zO/f9c0/7/W8Lp/1Jkav9SZGr/W8Ho/13T/f9czvn/VHmI/1FWVv9Zrc7/Xdb//1zN
/f9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zP//9cz///XM///1zP//9czv7/XM38/1zN/P9d3f//Wa3N/000KP9MLB76UzUm/00wImkAAAAAVVUAAwAAAABVVQADAAAAAE0vIYtUNif/TC0f+kws
Hv5ViJr/XdP+/1zd//9b1v//W9P//1zO/f9czf3/XNH//13X//9d1///XNH//1zM/f9cz/7/Xdf//13W//9c1P//XM39/1zO/f9czv3/XM79/1zO/f9czv3/XM79/1zO/f9czv3/XM79/1zO/f9czv3/XM79/1zP
//9c0v//Xdn//13X//9Wk6n/TTIl/0wsHPlUNif/TDAhqQAAAABVVQADAAAAAAAAAAAAAAABVVVVAwAAAABNMCKkVDUm/00wIv1LJRP8UE9N/1eUqv9bwOf/XND//13W//9d1v//XdX//1zU//9c1P//XdX//13W
//9d1f//XNT//1zU//9c1P//Xdb//13W//9d1v//Xdb//13W//9d1v//Xdb//13W//9d1v//Xdb//13W//9d1v//Xdb//1zS//9bwur/V5y0/1FYWf9LJhX8TC4f/FM2J/9NMCG8TDMZCn8AAAIAAAABAAAAAAAA
AAAAAAAAAAAAAX8AAAIAAAAATjAifk8yJP9RNSf/TCkY/kwlFPtNNiv8T0xI/VFaW/5RWVv+UVlb/lFZW/5RWVv+UVlb/lFZW/5RWVv+UVlb/lFZW/5RWVv+UVlb/lFZW/5RWVv+UVlb/lFZW/5RWVv+UVlb/lFZ
W/5RWVv+UVlb/lFZW/5RWVv+UVpb/lBPTP1NOC38TCYV+0snFv1RNCb/UTQl/00wIpQ/Pz8EAAAAAAAAAAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAF/AAACAAAAAEstIT1PMSO6TzMl/1M2J/9RMSH/Tysa/00o
F/9OKBf/TigX/04oF/9OKBf/TigX/04oF/9OKBf/TigX/04oF/9OKBf/TigX/04oF/9OKBf/TigX/04oF/9OKBf/TigX/04oF/9OKBf/TigX/04oF/9OKBf/TSgX/04qGv9QMCH/UzUn/1E0Jv9PMSLHTDEhTQAA
AAAAAAAAAAAAAQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAVVUAAwAAAAAAAAAAUDEjOU8xI4dOMSS/TTIk300yJe1NMiTtTTIk7k0yJO5NMiTuTTIk7k0yJO5NMiTuTTIk7k0yJO5NMiTuTTIk7k0y
JO5NMiTuTTIk7k0yJO5NMiTuTTIk7k0yJO5NMiTuTTIk7k0yJO5NMiTtTTIk7U0yJeJOMSPETjEjj04wIUQAAAAAAAAAAFVVAAMAAAABAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAH8A
AAIAAAABAAAAAAAAAAAAAAAASCQkB0stHhFLLR4RSy0eEUstHhFLLR4RSy0eEUstHhFLLR4RSy0eEUstHhFLLR4RSy0eEUstHhFLLR4RSy0eEUstHhFLLR4RSy0eEUstHhFLLR4RSy0eEUstHhFLLR4RWi0eEVU4
HAkAAAAAAAAAAAAAAAAAAAAAVVUAAwAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAVQAAAz8/PwR/AAACAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAABPz8/BFVVAAMAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAQAAAAEAAAABAAAAAQAAAAEAAAABAAAAAQAAAAEAAAABAAAAAQAAAAEAAAABAAAAAQAAAAEAAAABAAAAAQAAAAEAAAABAAAAAQAA
AAEAAAABAAAAAQAAAAEAAAABAAAAAQAAAAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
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
AAAASUVORK5CYII=
'@

# 1. Build in a temporary folder first, so a failed build leaves the installed version alone
$sid = (New-Object System.Security.Principal.NTAccount($User)).Translate([System.Security.Principal.SecurityIdentifier]).Value
$net = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319'
$csc = Join-Path $net 'csc.exe'
if (-not (Test-Path -LiteralPath $csc)) { throw "The Windows C# compiler is missing: $csc" }
$build = Join-Path $env:ProgramFiles ('focus-presets-build-' + [guid]::NewGuid().ToString('N'))
[void](New-Item -ItemType Directory -Path $build)
try {
    [IO.File]::WriteAllText((Join-Path $build 'FocusPresets.cs'), $source)
    [IO.File]::WriteAllBytes((Join-Path $build 'app.ico'), [Convert]::FromBase64String($icon))
    $refs = @('System.dll', 'System.Core.dll', 'System.Drawing.dll', 'System.Runtime.Serialization.dll', 'System.Xml.dll', 'System.Windows.Forms.dll', 'System.Xaml.dll',
        'WPF\WindowsBase.dll', 'WPF\PresentationCore.dll', 'WPF\PresentationFramework.dll', 'WPF\UIAutomationTypes.dll', 'WPF\UIAutomationProvider.dll') |
        ForEach-Object { '/reference:' + (Join-Path $net $_) }
    Push-Location -LiteralPath $build
    try { $output = & $csc /nologo /noconfig /target:winexe /optimize+ /out:FocusPresets.exe /win32icon:app.ico '/resource:app.ico,app.ico' $refs FocusPresets.cs }
    finally { Pop-Location }
    $built = Join-Path $build 'FocusPresets.exe'
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $built)) { throw "The build failed, so nothing was changed:`n$($output -join "`n")" }

    # 2. Swap it in
    Stop-Everything
    [void](New-Item -ItemType Directory -Path $dir -Force)
    Copy-Item -LiteralPath $built -Destination $exe -Force
    foreach ($old in 'focus.ps1', 'config.json') {
        $p = Join-Path $dir $old
        if (Test-Path -LiteralPath $p) { Remove-Item -LiteralPath $p -Force }
    }
}
finally { Remove-Item -LiteralPath $build -Recurse -Force -ErrorAction SilentlyContinue }

# 3. Data folder: $User can read everything and start sessions, but only admin can change or delete them.
#    S-1-3-4 stops the owner of a file from giving themselves more rights.
$sessions = Join-Path $data 'sessions'
[void](New-Item -ItemType Directory -Path $sessions -Force)
$common = "O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;$sid)"
foreach ($rule in @(@($data, $common), @($sessions, "$common(A;;0x100002;;;$sid)(A;OIIO;0x120089;;;S-1-3-4)"))) {
    $acl = New-Object System.Security.AccessControl.DirectorySecurity
    $acl.SetSecurityDescriptorSddlForm($rule[1])
    Set-Acl -LiteralPath $rule[0] -AclObject $acl
}

# 4. Start with Windows, in the user's own session, and relaunch within a minute if it stops
$action = New-ScheduledTaskAction -Execute $exe -Argument '--background'
$triggers = @(
    (New-ScheduledTaskTrigger -AtLogOn -User $User),
    # Backdated so changing time zone cannot pause it
    (New-ScheduledTaskTrigger -Once -At (Get-Date).Date.AddDays(-2) -RepetitionInterval (New-TimeSpan -Minutes 1))
)
$principal = New-ScheduledTaskPrincipal -UserId $User -LogonType Interactive -RunLevel Limited
$settings = New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -ExecutionTimeLimit ([TimeSpan]::Zero) `
    -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
[void](Register-ScheduledTask -TaskName $task -Action $action -Trigger $triggers -Principal $principal -Settings $settings -Force)

$shell = New-Object -ComObject WScript.Shell
$lnk = $shell.CreateShortcut($link)
$lnk.TargetPath = $exe
$lnk.Description = 'Keep distracting apps minimized'
$lnk.Save()

Start-ScheduledTask -TaskName $task
Start-Sleep -Seconds 6
if ((Get-ScheduledTask -TaskName $task).State -eq 'Running') {
    Write-Host 'Installed and running. Open Focus Presets from the Start menu or the tray.'
} else {
    $code = (Get-ScheduledTaskInfo -TaskName $task).LastTaskResult
    Write-Warning "Installed, but not running (result $code). $User must be signed in. Otherwise check C:\Users\$(Split-Path $User -Leaf)\AppData\Local\FocusPresets\error.log"
}
