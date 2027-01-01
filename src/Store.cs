using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Xml;
using Microsoft.Win32;
using IOPath = System.IO.Path;

namespace StayDown
{
    public static class Store
    {
        // Debug builds get their own name and data, so they run beside the installed app. They need no admin and lock nothing.
#if DEBUG
        public const string App = "StayDown Dev";
        public static readonly bool Dev = true;
#else
        public const string App = "StayDown";
        public static readonly bool Dev = false;
#endif

        // Admin-only folder. The one exception is Sessions, where a standard user may add files but not change or delete them.
        public static readonly string Shared = IOPath.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), App);
        public static readonly string Sessions = IOPath.Combine(Shared, "sessions");
        public static readonly string ScheduleFile = IOPath.Combine(Shared, "schedule.json");
        public static readonly string Mine = IOPath.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), App);
        public static readonly string PresetsFile = IOPath.Combine(Mine, "presets.json");
        public static string LogFolder = Mine;
        public static readonly string MutedFile = IOPath.Combine(Mine, "muted.json");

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
            // Without a depth limit, a file of endless nesting would crash the app past any catch, and the user can add files
            XmlDictionaryReaderQuotas limits = new XmlDictionaryReaderQuotas();
            XmlDictionaryReaderQuotas.Max.CopyTo(limits);
            limits.MaxDepth = 32;
            using (XmlDictionaryReader r = JsonReaderWriterFactory.CreateJsonReader(Encoding.UTF8.GetBytes(json), limits))
                return (T)new DataContractJsonSerializer(typeof(T)).ReadObject(r);
        }

        // For passing JSON on a command line, which Windows limits to about 32,000 characters
        public static string Pack(string json)
        {
            using (MemoryStream m = new MemoryStream())
            {
                using (GZipStream z = new GZipStream(m, CompressionMode.Compress)) { byte[] b = Encoding.UTF8.GetBytes(json); z.Write(b, 0, b.Length); }
                return Convert.ToBase64String(m.ToArray());
            }
        }

        public static string Unpack(string packed)
        {
            using (GZipStream z = new GZipStream(new MemoryStream(Convert.FromBase64String(packed)), CompressionMode.Decompress))
            using (StreamReader r = new StreamReader(z, Encoding.UTF8)) return r.ReadToEnd();
        }

        public static void Write(string path, string text)
        {
            string tmp = path + ".tmp";       // write then swap, so a crash cannot leave half a file
            File.WriteAllText(tmp, text, new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(tmp, path, null); else File.Move(tmp, path);
        }

        // Backup and antivirus programs can hold a file for a moment, and giving up at once would lose a block until the next restart
        static string Read(string path)
        {
            for (int tries = 1; ; tries++)
            {
                try { return File.ReadAllText(path); }
                catch (IOException) { if (tries == 5 || !File.Exists(path)) throw; }
                Thread.Sleep(100);
            }
        }

        // What the home screen was last set to, kept with the presets
        public static string LastId;
        public static int LastMinutes;

        // Whether the schedule or a block's file was there but couldn't be read the last time each was loaded
        static bool scheduleUnread, sessionsUnread;
        public static bool ScheduleUnread { get { return scheduleUnread; } }
        public static bool Unread { get { return scheduleUnread || sessionsUnread; } }

        public static List<Preset> LoadPresets(out bool first, out string notice)
        {
            notice = null;
            // This folder is the user's own, so nothing wrong with it may stop the app from starting
            try { Directory.CreateDirectory(Mine); } catch (Exception e) { Log(e); }
            first = !File.Exists(PresetsFile);
            List<Preset> list = null;
            if (!first)
            {
                try
                {
                    PresetFile saved = FromJson<PresetFile>(Read(PresetsFile));
                    list = saved.Presets; LastId = saved.LastId;
                    if (saved.LastMinutes > 0 && saved.LastMinutes <= Rules.MaxMinutes) LastMinutes = saved.LastMinutes;
                }
                catch (Exception e)
                {
                    Log(e); notice = "Your saved presets couldn\u2019t be read, so the list is empty.";
                    // The next save replaces the file, so keep what was in it
                    try { File.Copy(PresetsFile, IOPath.Combine(Mine, "presets.damaged.json"), true); notice += " The old file is kept as presets.damaged.json."; }
                    catch (Exception x) { Log(x); }
                }
            }
            if (list == null) list = new List<Preset>();
            list.RemoveAll(p => p == null || string.IsNullOrWhiteSpace(p.Name) || p.Apps == null);
            foreach (Preset p in list)
            {
                p.Apps.RemoveAll(string.IsNullOrWhiteSpace);
                if (p.Files != null) p.Files.RemoveAll(f => f == null || string.IsNullOrEmpty(f.Name) || string.IsNullOrEmpty(f.Print));
            }
            foreach (Preset p in list) if (string.IsNullOrEmpty(p.Id)) p.Id = Guid.NewGuid().ToString("N");
            if (first)
            {
                try { SavePresets(list); }
                catch (Exception e) { Log(e); notice = "Your presets couldn\u2019t be saved. Check the StayDown folder in AppData\\Local."; }
            }
            return list;
        }

        public static void SavePresets(List<Preset> list) { Write(PresetsFile, ToJson(new PresetFile { Presets = list, LastId = LastId, LastMinutes = LastMinutes })); }

        public static Schedule LoadSchedule()
        {
            Schedule s = null;
            scheduleUnread = false;
            try
            {
                if (File.Exists(ScheduleFile))
                {
                    s = FromJson<Schedule>(Read(ScheduleFile));
                    if (s.Slots == null) s.Slots = new List<Slot>();
                    Rules.CheckSchedule(s);
                }
            }
            catch (Exception e) { Log(e); s = null; scheduleUnread = true; }
            return s ?? new Schedule { TimeZone = TimeZoneInfo.Local.Id, Slots = new List<Slot>() };
        }

        // Finished ones are included, because the clock can be wrong at startup and corrected later. Rules.Active skips them.
        public static List<Session> LoadSessions()
        {
            List<Session> list = new List<Session>();
            sessionsUnread = false;
            if (!Directory.Exists(Sessions)) return list;
            foreach (string f in Directory.GetFiles(Sessions, "*.json"))
            {
                try
                {
                    Session s = FromJson<Session>(Read(f));
                    if (s.Apps != null) s.Apps.RemoveAll(string.IsNullOrWhiteSpace);      // the user can add files here, so expect anything
                    if (s.Apps != null && s.Apps.Count > 0 && s.EndTicks <= DateTime.MaxValue.Ticks)
                    {
                        if (string.IsNullOrEmpty(s.Id)) s.Id = IOPath.GetFileNameWithoutExtension(f);      // from before timers could be extended
                        list.Add(s);
                    }
                }
                catch (IOException e) { Log(e); sessionsUnread = true; }      // held open by another program, unlike junk, which stays junk
                catch (Exception e) { Log(e); }
            }
            return Rules.Merge(list);
        }

        // Break time is paid for in slices, before it's used. Each one is an empty file named after its block, because the user can
        // add files there but not delete them. So no crash, restart or locked file can win any of it back.
        public const int SliceSeconds = 30;

        static string BreakName(string block)
        {
            using (SHA256 sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(block)), 0, 16).Replace("-", "");
        }

        public static int SlicesUsed(string block) { return Directory.GetFiles(Sessions, BreakName(block) + ".*.break").Length; }

        public static void UseSlice(string block)
        {
            new FileStream(IOPath.Combine(Sessions, BreakName(block) + "." + Guid.NewGuid().ToString("N") + ".break"), FileMode.CreateNew, FileAccess.Write).Dispose();
        }

        // Only the guard has the rights for this. It waits a day, in case the PC started up with its clock wrong.
        public static void DeleteFinished(DateTime utcNow)
        {
            if (!Directory.Exists(Sessions)) return;
            foreach (string f in Directory.GetFiles(Sessions, "*.json"))
            {
                try
                {
                    long end;
                    string json = File.ReadAllText(f);      // if this fails, leave the file for later: someone may be holding a running block's file open
                    try { end = FromJson<Session>(json).EndTicks; }
                    catch (Exception) { end = File.GetLastWriteTimeUtc(f).Ticks; }      // junk, or still being written
                    if (end < utcNow.AddDays(-1).Ticks) File.Delete(f);
                }
                catch (Exception e) { Log(e); }
            }
            // A scheduled block lasts a day at most, but a timer can be extended for as long as you like
            HashSet<string> timers = new HashSet<string>(LoadSessions().Select(s => BreakName("timer " + s.Id)));
            if (sessionsUnread) return;
            foreach (string f in Directory.GetFiles(Sessions, "*.break"))
            {
                try { if (File.GetLastWriteTimeUtc(f) < utcNow.AddDays(-3) && !timers.Contains(IOPath.GetFileName(f).Split('.')[0])) File.Delete(f); }
                catch (Exception e) { Log(e); }
            }
        }

        // Exes recognized by name in earlier blocks. They share the sessions folder because a standard user can't delete from it.
        public static List<AppFile> LoadKnown()
        {
            List<AppFile> list = new List<AppFile>();
            try
            {
                foreach (string path in Directory.GetFiles(Sessions, "*.known"))
                {
                    try
                    {
                        AppFile f = FromJson<AppFile>(File.ReadAllText(path));
                        if (!string.IsNullOrEmpty(f.Name) && !string.IsNullOrEmpty(f.Print)) list.Add(f);
                    }
                    catch (Exception e) { Log(e); }
                }
            }
            catch (Exception e) { Log(e); }
            return list;
        }

        public static void SaveKnown(AppFile file)
        {
            try { AddFile(".known", ToJson(file)); }
            catch (Exception e) { Log(e); }
        }

        static string AddFile(string extension, string json)
        {
            string path = IOPath.Combine(Sessions, Guid.NewGuid().ToString("N") + extension);
            byte[] data = Encoding.UTF8.GetBytes(json);
            using (FileStream f = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) f.Write(data, 0, data.Length);
            return path;
        }

        // Returns true if Windows refuses to let this account change the file afterwards
        public static bool AddSession(Session s)
        {
            string path = AddFile(".json", ToJson(s));
            try { using (new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite)) { } return false; }
            catch (UnauthorizedAccessException) { return true; }
        }

        // Remembers that the user quit, so the every-minute relaunch leaves the app closed until a block is due.
        // Volatile, so Windows forgets it at sign-out and the app starts normally next time.
        // The user can change this key, so trouble with it must never stop the app from starting.
        const string QuitKey = @"Software\" + App;
        public static bool HasQuit
        {
            get
            {
                try { using (RegistryKey k = Registry.CurrentUser.OpenSubKey(QuitKey)) return k != null; }
                catch (Exception e) { Log(e); return false; }
            }
            set
            {
                try
                {
                    if (value) Registry.CurrentUser.CreateSubKey(QuitKey, RegistryKeyPermissionCheck.Default, RegistryOptions.Volatile).Dispose();
                    else Registry.CurrentUser.DeleteSubKeyTree(QuitKey, false);
                }
                catch (Exception e) { Log(e); }
            }
        }

        public static void Log(Exception e)
        {
            try
            {
                Directory.CreateDirectory(LogFolder);
                string path = IOPath.Combine(LogFolder, "error.log");
                if (File.Exists(path) && new FileInfo(path).Length > 200000) File.Delete(path);
                File.AppendAllText(path, DateTime.Now.ToString("s") + " " + e + Environment.NewLine);
            }
            catch { }
        }
    }
}
