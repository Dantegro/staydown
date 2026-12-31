using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization.Json;
using System.Text;
using Microsoft.Win32;
using IOPath = System.IO.Path;

namespace StayDown
{
    public static class Store
    {
        // Admin-only folder. The one exception is Sessions, where a standard user may add files but not change or delete them.
        public static readonly string Shared = IOPath.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "StayDown");
        public static readonly string Sessions = IOPath.Combine(Shared, "sessions");
        public static readonly string ScheduleFile = IOPath.Combine(Shared, "schedule.json");
        public static readonly string Mine = IOPath.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StayDown");
        public static readonly string PresetsFile = IOPath.Combine(Mine, "presets.json");
        // Presets from before the app was renamed
        static readonly string OldPresets = IOPath.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FocusPresets", "presets.json");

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
            // This folder is the user's own, so nothing wrong with it may stop the app from starting
            try { Directory.CreateDirectory(Mine); } catch (Exception e) { Log(e); }
            first = !File.Exists(PresetsFile);
            List<Preset> list = null;
            string source = first ? OldPresets : PresetsFile;
            if (File.Exists(source))
            {
                try { list = FromJson<PresetFile>(File.ReadAllText(source)).Presets; }
                catch (Exception e) { Log(e); notice = "Your saved presets couldn\u2019t be read, so you\u2019re seeing the starter ones."; }
            }
            if (list == null)
                list = new List<Preset> { new Preset { Name = "Trading", Apps = new List<string> { "brave", "steam", "steamwebhelper" } } };
            list.RemoveAll(p => p == null || string.IsNullOrWhiteSpace(p.Name) || p.Apps == null);
            foreach (Preset p in list) p.Apps.RemoveAll(string.IsNullOrWhiteSpace);
            foreach (Preset p in list) if (string.IsNullOrEmpty(p.Id)) p.Id = Guid.NewGuid().ToString("N");
            if (first)
            {
                try { SavePresets(list); }
                catch (Exception e) { Log(e); notice = "Your presets couldn\u2019t be saved. Check the StayDown folder in AppData\\Local."; }
            }
            return list;
        }

        public static void SavePresets(List<Preset> list) { Write(PresetsFile, ToJson(new PresetFile { Presets = list })); }

        public static Schedule LoadSchedule()
        {
            Schedule s = null;
            try { if (File.Exists(ScheduleFile)) { s = FromJson<Schedule>(File.ReadAllText(ScheduleFile)); if (s.Slots != null) Rules.CheckSchedule(s); } }
            catch (Exception e) { Log(e); s = null; }
            if (s == null) s = new Schedule { TimeZone = TimeZoneInfo.Local.Id };
            if (string.IsNullOrEmpty(s.TimeZone)) s.TimeZone = Rules.London;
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

        // Remembers that the user quit, so the every-minute relaunch leaves the app closed until a block is due.
        // Volatile, so Windows forgets it at sign-out and the app starts normally next time.
        // The user can change this key, so trouble with it must never stop the app from starting.
        const string QuitKey = @"Software\StayDown";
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
                Directory.CreateDirectory(Mine);
                string path = IOPath.Combine(Mine, "error.log");
                if (File.Exists(path) && new FileInfo(path).Length > 200000) File.Delete(path);
                File.AppendAllText(path, DateTime.Now.ToString("s") + " " + e + Environment.NewLine);
            }
            catch { }
        }
    }
}
