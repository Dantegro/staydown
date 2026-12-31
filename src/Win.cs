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

        static string NameOf(uint pid) { return IOPath.GetFileNameWithoutExtension(PathOf(pid)); }

        static string PathOf(uint pid)
        {
            IntPtr p = OpenProcess(0x1000, false, pid);
            if (p == IntPtr.Zero) return "";
            try
            {
                StringBuilder sb = new StringBuilder(1024); uint n = 1024;
                return QueryFullProcessImageName(p, 0, sb, ref n) ? sb.ToString() : "";
            }
            finally { CloseHandle(p); }
        }

        // Whether another copy of this exe, or the installed one, is running on this desktop
        public static bool OtherCopyRunning()
        {
            string mine = PathOf(self);
            string installed = IOPath.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "StayDown", "StayDown.exe");
            int session = Process.GetCurrentProcess().SessionId;
            foreach (Process p in Process.GetProcessesByName("StayDown"))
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
            if (!IsWindowVisible(h) || GetWindowTextLength(h) == 0) return false;
            IntPtr owner = GetWindow(h, 4);     // dialogs hide together with the window that owns them
            return owner == IntPtr.Zero || !IsWindowVisible(owner);
        }

        // Returns the name of an app it just put down, or null
        public static string MinimizeAll(HashSet<string> names)
        {
            string caught = null;
            Dictionary<uint, string> seen = new Dictionary<uint, string>();
            EnumWindows(delegate(IntPtr h, IntPtr l)
            {
                if (!IsMainWindow(h) || IsIconic(h)) return true;
                uint pid; GetWindowThreadProcessId(h, out pid);
                if (pid == self) return true;
                string name;
                if (!seen.TryGetValue(pid, out name)) { name = NameOf(pid); seen[pid] = name; }
                if (names.Contains(name)) { ShowWindowAsync(h, 6); caught = name; }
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
}
