using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Windows.Media;
using IOPath = System.IO.Path;

namespace StayDown
{
    public static class Win
    {
        delegate bool EnumProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] static extern int GetWindowTextLength(IntPtr h);
        [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int index);
        [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string kind, string title);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] static extern bool ShowWindowAsync(IntPtr h, int cmd);
        [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
        [DllImport("kernel32.dll")] static extern IntPtr OpenThread(uint access, bool inherit, uint id);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr p, uint flags, StringBuilder name, ref uint size);
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool SetKernelObjectSecurity(IntPtr h, int info, byte[] sd);
        [DllImport("ntdll.dll")] static extern int NtQueryInformationProcess(IntPtr p, int kind, IntPtr[] info, int size, IntPtr used);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder name, int size);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int value, int size);
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);

        static readonly uint self = (uint)Process.GetCurrentProcess().Id;

        public static string PathOf(uint pid)
        {
            IntPtr p = OpenProcess(0x1000, false, pid);
            if (p == IntPtr.Zero) return "";
            try
            {
                foreach (int size in new[] { 1024, 32768 })      // nearly always enough, then the longest Windows allows
                {
                    StringBuilder sb = new StringBuilder(size); uint n = (uint)size;
                    if (QueryFullProcessImageName(p, 0, sb, ref n)) return sb.ToString();
                }
                return "";
            }
            finally { CloseHandle(p); }
        }

        // The process that started this one, or 0
        public static uint ParentOf(uint pid)
        {
            IntPtr p = OpenProcess(0x1000, false, pid);
            if (p == IntPtr.Zero) return 0;
            try
            {
                IntPtr[] info = new IntPtr[6];      // PROCESS_BASIC_INFORMATION, where the last field is the parent
                return NtQueryInformationProcess(p, 0, info, info.Length * IntPtr.Size, IntPtr.Zero) == 0 ? (uint)info[5].ToInt64() : 0;
            }
            finally { CloseHandle(p); }
        }

        // Whether another copy of this exe, or the installed one, is running on this desktop
        public static bool OtherCopyRunning()
        {
            string mine = PathOf(self);
            string installed = IOPath.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Store.App, Store.App + ".exe");
            int session = Process.GetCurrentProcess().SessionId;
            foreach (Process p in Process.GetProcessesByName(Store.App))
                using (p)
                {
                    if (p.Id == self || p.SessionId != session) continue;
                    string path = PathOf((uint)p.Id);
                    if (path.Equals(mine, StringComparison.OrdinalIgnoreCase) || path.Equals(installed, StringComparison.OrdinalIgnoreCase)) return true;
                }
            return false;
        }

        static bool IsMainWindow(IntPtr h)
        {
            if (!IsWindowVisible(h) || IsHiddenStoreWindow(h)) return false;
            // Most windows without a title are helpers nobody sees, unless they have a minimize button
            if (GetWindowTextLength(h) == 0 && (GetWindowLong(h, -16) & 0x20000) == 0) return false;
            // Dialogs hide together with the window that owns them, but one opened after that stays up
            IntPtr owner = GetWindow(h, 4);
            return owner == IntPtr.Zero || !IsWindowVisible(owner) || IsIconic(owner);
        }

        // A suspended Store app leaves windows behind that count as visible, but Windows doesn't draw them ("cloaked").
        // Only for Store apps, because ordinary windows are cloaked too while they're on another virtual desktop.
        static bool IsHiddenStoreWindow(IntPtr h)
        {
            int cloaked;
            if (DwmGetWindowAttribute(h, 14, out cloaked, 4) != 0 || cloaked == 0) return false;
            StringBuilder kind = new StringBuilder(256);
            GetClassName(h, kind, kind.Capacity);
            return kind.ToString() == "Windows.UI.Core.CoreWindow" || kind.ToString() == "ApplicationFrameWindow";
        }

        // Store apps are drawn inside a window that belongs to ApplicationFrameHost. Returns the app's own process, or 0.
        static uint StoreApp(IntPtr h)
        {
            IntPtr inner = FindWindowEx(h, IntPtr.Zero, "Windows.UI.Core.CoreWindow", null);
            uint pid = 0;
            if (inner != IntPtr.Zero) GetWindowThreadProcessId(inner, out pid);
            return pid;
        }

        static string Match(Targets targets, IntPtr h, uint pid) { return targets.Match(pid) ?? targets.Match(StoreApp(h)); }

        // Dialogs put down on their own, with their process. They have no taskbar button, and the app behind one can't be used until it's back.
        static readonly Dictionary<IntPtr, uint> dialogs = new Dictionary<IntPtr, uint>();

        // Call on every tick. Brings back the dialogs of apps that are no longer kept down.
        public static void RestoreDialogs(Targets targets)
        {
            foreach (KeyValuePair<IntPtr, uint> d in dialogs.ToList())
            {
                uint pid; GetWindowThreadProcessId(d.Key, out pid);
                bool same = pid == d.Value;      // or it has closed, and Windows may have reused its handle
                if (same && Match(targets, d.Key, pid) != null) continue;
                if (same && IsIconic(d.Key)) ShowWindowAsync(d.Key, 4);      // without taking the focus
                dialogs.Remove(d.Key);
            }
        }

        // Returns the name of an app it just put down, or null
        public static string MinimizeAll(Targets targets)
        {
            string caught = null;
            EnumWindows(delegate(IntPtr h, IntPtr l)
            {
                if (!IsMainWindow(h)) return true;
                uint pid; GetWindowThreadProcessId(h, out pid);
                if (pid == self) return true;
                // Minimized ones are checked too, so their exe is known before anyone renames it
                string name = Match(targets, h, pid);
                if (name == null || IsIconic(h)) return true;
                IntPtr owner = GetWindow(h, 4);
                if (IsWindowVisible(owner) && IsIconic(owner)) dialogs[h] = pid;
                ShowWindowAsync(h, 6); caught = name;
                return true;
            }, IntPtr.Zero);
            return caught;
        }

        public static List<string> OpenApps()
        {
            SortedDictionary<string, bool> found = new SortedDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            EnumWindows(delegate(IntPtr h, IntPtr l)
            {
                if (!IsMainWindow(h)) return true;
                uint pid; GetWindowThreadProcessId(h, out pid);
                uint inner = StoreApp(h);
                string name = pid == self ? "" : Exe.Of(inner == 0 ? pid : inner).Name;
                if (name.Length > 0) found[name] = true;
                return true;
            }, IntPtr.Zero);
            foreach (string skip in new[] { "explorer", "TextInputHost", "ApplicationFrameHost" }) found.Remove(skip);
            return found.Keys.ToList();
        }

        // The exes now running under a process name
        public static List<string> RunningPaths(string name)
        {
            List<string> found = new List<string>();
            foreach (Process p in Process.GetProcessesByName(name)) using (p) found.Add(PathOf((uint)p.Id));
            return found.Where(f => f != "").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        // Stop this account ending or freezing the process. Admin and Windows itself still can.
        // On from the start, because a copy frozen before a block would never notice it begin.
        public static void GuardProcess()
        {
            if (Store.Dev) return;
            try
            {
                if (!SetKernelObjectSecurity(GetCurrentProcess(), 4, OnlyLook("0x101000"))) throw new Win32Exception();
                byte[] look = OnlyLook("0x100800");
                using (Process p = Process.GetCurrentProcess())
                    foreach (ProcessThread t in p.Threads)
                    {
                        IntPtr h = OpenThread(0x40000, false, (uint)t.Id);
                        if (h == IntPtr.Zero) continue;      // closed, or guarded already
                        SetKernelObjectSecurity(h, 4, look);
                        CloseHandle(h);
                    }
            }
            catch (Exception e) { Store.Log(e); }
        }

        // Permissions that let this account wait for something and ask about it, but not change it
        static byte[] OnlyLook(string rights)
        {
            RawSecurityDescriptor sd = new RawSecurityDescriptor("D:P(A;;0x1FFFFF;;;SY)(A;;0x1FFFFF;;;BA)(A;;" + rights + ";;;" + WindowsIdentity.GetCurrent().User.Value + ")(A;;0x20000;;;S-1-3-4)");
            byte[] raw = new byte[sd.BinaryLength];
            sd.GetBinaryForm(raw, 0);
            return raw;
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
}
