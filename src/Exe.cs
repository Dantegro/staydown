using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using IOPath = System.IO.Path;

namespace StayDown
{
    // An app's exe file, with enough about it to recognize it after it's renamed, moved or copied
    public class Exe
    {
        static readonly Dictionary<uint, Exe> running = new Dictionary<uint, Exe>();

        public readonly string Path, Name;
        string original, print;

        public Exe(string path) { Path = path; Name = IOPath.GetFileNameWithoutExtension(path); }

        public static Exe Of(uint pid)
        {
            string path = Win.PathOf(pid);
            Exe e;
            if (running.TryGetValue(pid, out e) && e.Path == path) return e;
            if (running.Count > 1000) running.Clear();      // most of these have closed by now
            return running[pid] = new Exe(path);
        }

        // The name its developer built into the file, which renaming doesn't change. Empty if there is none.
        public string Original { get { return original ?? (original = ReadOriginal()); } }

        // A hash of the file's contents, for apps with no built-in name. Empty if the file can't be read.
        public string Print { get { return print ?? (print = ReadPrint()); } }

        string ReadOriginal()
        {
            try
            {
                string s = FileVersionInfo.GetVersionInfo(Path).OriginalFilename ?? "";
                // Newer .NET apps give the name of the dll beside the exe
                bool extra = s.EndsWith(".mui", StringComparison.OrdinalIgnoreCase) || s.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
                return Rules.CleanApp(extra ? s.Substring(0, s.Length - 4) : s);
            }
            catch (Exception) { return ""; }
        }

        // The size and both ends are enough to tell apps apart, and some files are too big to read in full
        string ReadPrint()
        {
            const int End = 1 << 20;
            try
            {
                using (FileStream f = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (MemoryStream m = new MemoryStream())
                using (SHA256 sha = SHA256.Create())
                {
                    m.Write(BitConverter.GetBytes(f.Length), 0, 8);
                    byte[] part = new byte[End];
                    m.Write(part, 0, Fill(f, part));
                    f.Position = Math.Max(f.Position, f.Length - End);
                    m.Write(part, 0, Fill(f, part));
                    return Convert.ToBase64String(sha.ComputeHash(m.ToArray()));
                }
            }
            catch (Exception) { return ""; }
        }

        static int Fill(Stream s, byte[] part)
        {
            int got = 0, n;
            while (got < part.Length && (n = s.Read(part, got, part.Length - got)) > 0) got += n;
            return got;
        }
    }

    // Finds apps that aren't running, through their Start menu shortcut or the path they registered with Windows
    public static class Installed
    {
        // Every app with its shortcut's title, which is empty if it has none. Takes a moment, so keep the list to look up several.
        public static List<KeyValuePair<string, Exe>> All()
        {
            return Shortcuts().Concat(Registered().Select(e => new KeyValuePair<string, Exe>("", e))).ToList();
        }

        // Apps whose process name is in the list, or whose shortcut has this title
        public static List<Exe> Find(List<KeyValuePair<string, Exe>> all, List<string> processes, string title = null)
        {
            StringComparer same = StringComparer.OrdinalIgnoreCase;
            return all.Where(s => processes.Contains(s.Value.Name, same) || same.Equals(s.Key, title)).Select(s => s.Value)
                // An updater whose app couldn't be found isn't the app
                .Where(e => !same.Equals(e.Name, "Update") && e.Path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(e.Path))
                .GroupBy(e => e.Path, same).Select(g => g.First()).ToList();
        }

        // Every Start menu shortcut's title and exe
        static List<KeyValuePair<string, Exe>> Shortcuts()
        {
            List<KeyValuePair<string, Exe>> found = new List<KeyValuePair<string, Exe>>();
            Try(delegate
            {
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
                List<string> links = new List<string>();
                foreach (Environment.SpecialFolder menu in new[] { Environment.SpecialFolder.CommonPrograms, Environment.SpecialFolder.Programs })
                    AddLinks(Environment.GetFolderPath(menu), links);
                foreach (string link in links)
                    Try(delegate
                    {
                        dynamic shortcut = shell.CreateShortcut(link);
                        string target = shortcut.TargetPath, arguments = shortcut.Arguments;
                        string app = UpdatedApp(target, arguments);
                        // With arguments, the exe is often shared, like Chrome for a web app. Then the title doesn't say what the exe is.
                        string title = app == null && arguments.Trim() != "" ? "" : IOPath.GetFileNameWithoutExtension(link);
                        found.Add(new KeyValuePair<string, Exe>(title, new Exe(app ?? target)));
                    });
            });
            return found;
        }

        // One folder at a time, so one that can't be opened doesn't hide the others
        static void AddLinks(string folder, List<string> links)
        {
            Try(delegate { links.AddRange(Directory.GetFiles(folder, "*.lnk")); });
            Try(delegate
            {
                foreach (string inner in Directory.GetDirectories(folder))
                    if ((File.GetAttributes(inner) & FileAttributes.ReparsePoint) == 0) AddLinks(inner, links);      // a link could lead back here
            });
        }

        // Apps like Discord start through "Update.exe --processStart Discord.exe", with the app in a folder for its version.
        // Returns the newest version's exe, or null if this isn't one of those.
        static string UpdatedApp(string target, string arguments)
        {
            if (!IOPath.GetFileName(target).Equals("Update.exe", StringComparison.OrdinalIgnoreCase)) return null;
            Match m = Regex.Match(arguments, "--processStart[= ]+(?:\"([^\"]+)\"|(\\S+))", RegexOptions.IgnoreCase);
            if (!m.Success) return null;
            string name = IOPath.GetFileName(m.Groups[1].Value + m.Groups[2].Value);
            return Directory.GetDirectories(IOPath.GetDirectoryName(target), "app-*").Select(d => IOPath.Combine(d, name))
                .Where(File.Exists).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        }

        static List<Exe> Registered()
        {
            List<Exe> found = new List<Exe>();
            foreach (RegistryKey root in new[] { Registry.LocalMachine, Registry.CurrentUser })
                Try(delegate
                {
                    using (RegistryKey apps = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\App Paths"))
                        foreach (string name in apps == null ? new string[0] : apps.GetSubKeyNames())
                            Try(delegate { using (RegistryKey k = apps.OpenSubKey(name)) found.Add(new Exe((k.GetValue("") as string ?? "").Trim('"'))); });
                });
            return found;
        }

        // One broken entry shouldn't hide the rest
        static void Try(Action step) { try { step(); } catch (Exception e) { Store.Log(e); } }
    }

    // The apps being kept down right now
    public class Targets
    {
        // Every exe a block has known by name, and the names it had, so renaming it later doesn't free it.
        // Saved, so this holds after a restart. Names only add up, because the user can add files there but not change them.
        static readonly Dictionary<string, HashSet<string>> known = new Dictionary<string, HashSet<string>>();

        static Targets() { foreach (AppFile f in Store.LoadKnown()) Add(f); }

        readonly HashSet<string> names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, string> prints = new Dictionary<string, string>();

        public Targets(params Block[] blocks)
        {
            names.UnionWith(blocks.SelectMany(b => b.Apps));
            foreach (AppFile f in blocks.Where(b => b.Files != null).SelectMany(b => b.Files))
                if (f != null && !string.IsNullOrEmpty(f.Name) && !string.IsNullOrEmpty(f.Print)) prints[f.Print] = f.Name;
        }

        public bool None { get { return names.Count == 0; } }

        // The name this process is blocked under, or null if it isn't blocked
        public string Match(uint pid)
        {
            if (None) return null;
            Exe e = Exe.Of(pid);
            if (names.Contains(e.Name))
            {
                Learn(e);
                return e.Name;
            }
            if (names.Contains(e.Original)) return e.Original;
            string name;
            if (prints.TryGetValue(e.Print, out name)) return name;
            HashSet<string> had;
            return known.TryGetValue(e.Print, out had) ? had.FirstOrDefault(names.Contains) : null;
        }

        // Call when a block starts. An app may have updated since its file was picked, which changes its fingerprint.
        public static void Refresh(List<AppFile> files)
        {
            if (files == null) return;
            foreach (string path in files.Where(f => f != null && !string.IsNullOrEmpty(f.Path)).Select(f => f.Path).Distinct())
            {
                // Paths come from the user's own presets file, and a broken one must not stop the app or the block
                try { Learn(new Exe(path)); } catch (Exception e) { Store.Log(e); }
            }
        }

        static void Learn(Exe e)
        {
            AppFile f = new AppFile { Name = e.Name, Path = e.Path, Print = e.Print };
            if (f.Print != "" && Add(f)) Store.SaveKnown(f);
        }

        static bool Add(AppFile f)
        {
            HashSet<string> had;
            if (!known.TryGetValue(f.Print, out had)) known[f.Print] = had = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            return had.Add(f.Name);
        }
    }
}
