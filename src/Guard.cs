using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using IOPath = System.IO.Path;

namespace StayDown
{
    // Runs for a moment every minute as SYSTEM, from a task the installer adds. It does two things the app can't:
    // start the app during a block when the user's own Windows settings would stop it, and delete finished blocks.
    public static class Guard
    {
        [DllImport("wtsapi32.dll", SetLastError = true)] static extern bool WTSQueryUserToken(int session, out IntPtr token);
        [DllImport("userenv.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool GetUserProfileDirectory(IntPtr token, StringBuilder path, ref int size);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool CreateProcessAsUser(IntPtr token, string exe, StringBuilder command, IntPtr processRights, IntPtr threadRights, bool inherit,
            int flags, string environment, string folder, ref StartupInfo start, out ProcessInfo made);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct StartupInfo
        {
            public int Size; public string Reserved, Desktop, Title;
            public int X, Y, Width, Height, Columns, Rows, Fill, Flags; public short Show, Extra;
            public IntPtr ExtraData, Input, Output, Error;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct ProcessInfo { public IntPtr Process, Thread; public int ProcessId, ThreadId; }

        // "sid" is the account StayDown was installed for
        public static int Run(string sid)
        {
            Store.LogFolder = Store.Shared;
            Store.DeleteFinished(DateTime.UtcNow);
            bool block = Rules.Active(Store.LoadSessions(), Store.LoadSchedule(), DateTime.UtcNow).Count > 0;
            foreach (int session in Process.GetProcesses().Select(p => p.SessionId).Distinct().Where(s => s != 0))
            {
                IntPtr token;
                if (!WTSQueryUserToken(session, out token))
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error == 1314) throw new Win32Exception(error);      // not running as SYSTEM
                    continue;                                                // nobody is signed in there
                }
                try
                {
                    using (WindowsIdentity who = new WindowsIdentity(token))
                        // No need to check if the app is running, because a second copy steps aside by itself
                        if (block && who.User.Value == sid) Start(token, Assembly.GetExecutingAssembly().Location, "--background");
                }
                finally { CloseHandle(token); }
            }
            return 0;
        }

        static void Start(IntPtr token, string exe, string arguments)
        {
            StartupInfo start = new StartupInfo { Desktop = @"winsta0\default", Flags = 0x80 };      // no busy cursor
            start.Size = Marshal.SizeOf(start);
            ProcessInfo made;
            if (!CreateProcessAsUser(token, exe, new StringBuilder("\"" + exe + "\" " + arguments), IntPtr.Zero, IntPtr.Zero, false,
                0x400, CleanEnvironment(token), IOPath.GetDirectoryName(exe), ref start, out made)) throw new Win32Exception();
            CloseHandle(made.Process); CloseHandle(made.Thread);
        }

        // The system's own variables plus where the user's folders are. The user's variables are left out, because a bad one can stop a .NET app from starting.
        static string CleanEnvironment(IntPtr token)
        {
            int size = 1024;
            StringBuilder path = new StringBuilder(size);
            if (!GetUserProfileDirectory(token, path, ref size)) throw new Win32Exception();
            string home = path.ToString(), local = IOPath.Combine(home, @"AppData\Local"), temp = IOPath.Combine(local, "Temp");

            SortedDictionary<string, string> all = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (DictionaryEntry v in Environment.GetEnvironmentVariables()) all[(string)v.Key] = (string)v.Value;
            all["USERPROFILE"] = home; all["APPDATA"] = IOPath.Combine(home, @"AppData\Roaming"); all["LOCALAPPDATA"] = local;
            all["TEMP"] = all["TMP"] = temp;
            all["__COMPAT_LAYER"] = "RunAsInvoker";      // beats "Run as administrator" in the exe's compatibility settings
            return string.Concat(all.Select(v => v.Key + "=" + v.Value + "\0")) + "\0";
        }
    }
}
