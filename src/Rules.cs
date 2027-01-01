using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace StayDown
{
    public static class Rules
    {
        public static readonly string[] Days = { "Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun" };

        public static TimeZoneInfo Zone(string id)
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id ?? ""); }
            catch (Exception e)
            {
                if (e is TimeZoneNotFoundException || e is InvalidTimeZoneException) throw new UserError("Windows doesn\u2019t know that time zone. Pick another one.");
                throw;
            }
        }

        public static TimeSpan ParseTime(string text)
        {
            DateTime t;
            if (!DateTime.TryParseExact((text ?? "").Trim(), new[] { "H:mm", "HH:mm" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out t))
                throw new UserError("\u201C" + text + "\u201D isn\u2019t a time. Use 24-hour time, like 13:30.");
            return t.TimeOfDay;
        }

        public const int MaxMinutes = 7 * 24 * 60;      // the longest timer

        static readonly Regex Length = new Regex(@"^(?:(?<w>N)\s*w(?:ks?|eeks?)?)?\s*(?:(?<d>N)\s*d(?:ays?)?)?\s*(?:(?<h>N)\s*h(?:(?:ou)?rs?)?)?\s*(?:(?<m>[0-9]+)\s*(?:m(?:in(?:ute)?s?)?)?)?$"
            .Replace("N", "[0-9]+(?:[.,][0-9]+)?"), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // Reads a typed length like "90", "1h 30m", "1:30", "1.5 hours" or "2 days". A plain number is minutes. Null if it makes no sense or is out of range.
        public static int? ParseLength(string text)
        {
            text = (text ?? "").Trim();
            Match clock = Regex.Match(text, "^([0-9]+):([0-5][0-9])$");
            Match m = clock.Success ? clock : Length.Match(text);
            if (!m.Success) return null;
            double total = clock.Success ? Number(m.Groups[1]) * 60 + Number(m.Groups[2])
                : ((Number(m.Groups["w"]) * 7 + Number(m.Groups["d"])) * 24 + Number(m.Groups["h"])) * 60 + Number(m.Groups["m"]);
            total = Math.Round(total);
            return total >= 1 && total <= MaxMinutes ? (int?)total : null;
        }

        static double Number(Group g) { return g.Success ? double.Parse(g.Value.Replace(',', '.'), CultureInfo.InvariantCulture) : 0; }

        public static string CleanApp(string s)
        {
            s = (s ?? "").Trim();
            if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) s = s.Substring(0, s.Length - 4);
            return s;
        }

        // What to call processes people wouldn't recognize or guess. One app can have several.
        // Presets, schedules and blocks always keep the process names.
        static readonly Dictionary<string, string> Friendly = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "steam", "Steam" }, { "steamwebhelper", "Steam" },      // the second one owns the main window
            { "EpicGamesLauncher", "Epic Games" },
            { "msedge", "Edge" }, { "chrome", "Chrome" }, { "firefox", "Firefox" }, { "brave", "Brave" },
            { "ms-teams", "Teams" }, { "outlook", "Outlook" }, { "olk", "Outlook" },
            { "winword", "Word" }, { "excel", "Excel" }, { "powerpnt", "PowerPoint" },
            { "Code", "VS Code" }, { "devenv", "Visual Studio" },
            { "mspaint", "Paint" }, { "vlc", "VLC" }, { "obs64", "OBS Studio" },
            { "claude", "Claude" }, { "slack", "Slack" }, { "WhatsApp.Root", "WhatsApp" },
            { "EADesktop", "EA app" }, { "upc", "Ubisoft Connect" }, { "GalaxyClient", "GOG Galaxy" },
            { "RobloxPlayerBeta", "Roblox" }, { "VALORANT-Win64-Shipping", "Valorant" }, { "FortniteClient-Win64-Shipping", "Fortnite" },
            { "LeagueClientUx", "League of Legends" }, { "League of Legends", "League of Legends" }      // the client, then the game
        };

        public static string AppName(string process)
        {
            string name;
            return Friendly.TryGetValue(process, out name) ? name : process;
        }

        public static bool IsListed(string name)
        {
            return Friendly.Any(f => f.Key.Equals(name, StringComparison.OrdinalIgnoreCase) || f.Value.Equals(name, StringComparison.OrdinalIgnoreCase));
        }

        public static IEnumerable<string> AppNames(IEnumerable<string> processes)
        {
            return processes.Select(AppName).Distinct(StringComparer.OrdinalIgnoreCase);
        }

        // Every process behind a name, so "Steam" gives steam and steamwebhelper.
        // The name itself stays in, because it can be a real process too: classic Teams is Teams.exe.
        public static List<string> ProcessesFor(string name)
        {
            List<string> found = Friendly.Where(f => f.Value.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(f => f.Key).ToList();
            if (!found.Contains(name, StringComparer.OrdinalIgnoreCase)) found.Add(name);
            return found;
        }

        public static void CheckApp(string app)
        {
            if (app.Equals("explorer", StringComparison.OrdinalIgnoreCase))
                throw new UserError("explorer is the Windows desktop and taskbar, so it can\u2019t be minimized.");
            if (app.Equals("StayDown", StringComparison.OrdinalIgnoreCase))
                throw new UserError("StayDown can\u2019t minimize itself.");
        }

        public static bool CanBlock(string app)
        {
            try { CheckApp(app); return true; } catch (UserError) { return false; }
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
            Zone(s.TimeZone);
            if (s.On && s.Slots.Count == 0) throw new UserError("Add a time before turning the schedule on.");
            foreach (Slot t in s.Slots) CheckSlot(t);
        }

        static void CheckSlot(Slot t)
        {
            if (t.Apps == null || t.Apps.Count == 0 || string.IsNullOrEmpty(t.Name)) throw new UserError("Choose a preset for every time.");
            if (t.Days == null || t.Days.Count == 0 || t.Days.Any(d => !Days.Contains(d))) throw new UserError("Pick at least one day for " + t.Name + ".");
            if (ParseTime(t.Start) == ParseTime(t.End)) throw new UserError(t.Name + " starts and ends at the same time.");
            if (t.Break < 0 || t.Break >= SlotMinutes(t)) throw new UserError("The break time for " + t.Name + " has to be shorter than the block.");
        }

        public static int SlotMinutes(Slot t)
        {
            int length = (int)(ParseTime(t.End) - ParseTime(t.Start)).TotalMinutes;
            return length > 0 ? length : length + 24 * 60;      // runs past midnight
        }

        // Joins a timer with the files that extended it. The user can add files too, so joining may only ever make a block stricter.
        public static List<Session> Merge(IEnumerable<Session> all)
        {
            return all.GroupBy(s => s.Id).Select(g => g.Count() == 1 ? g.First() : new Session
            {
                Id = g.Key, PresetId = g.First().PresetId, Name = g.First().Name, Mute = g.Any(s => s.Mute), EndTicks = g.Max(s => s.EndTicks), Break = g.Min(s => s.Break),
                Apps = g.SelectMany(s => s.Apps).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                Files = g.Where(s => s.Files != null).SelectMany(s => s.Files).Where(f => f != null).GroupBy(f => f.Name + "|" + f.Print).Select(f => f.First()).ToList()
            }).ToList();
        }

        public static bool IsValid(Slot t)
        {
            try { CheckSlot(t); return true; } catch (UserError) { return false; }
        }

        public static List<Block> Active(IEnumerable<Session> sessions, Schedule sched, DateTime utcNow)
        {
            List<Block> found = new List<Block>();
            foreach (Session s in sessions)
                if (s.EndTicks > utcNow.Ticks)
                    found.Add(new Block { Key = "timer " + s.Id, Break = s.Break, Name = s.Name, Apps = s.Apps, Files = s.Files, Mute = s.Mute, End = new DateTime(s.EndTicks, DateTimeKind.Utc) });
            if (!sched.On || sched.SkipUntilTicks > utcNow.Ticks) return found;

            TimeZoneInfo zone = Zone(sched.TimeZone);
            DateTime today = TimeZoneInfo.ConvertTimeFromUtc(utcNow, zone).Date;
            foreach (Slot t in sched.Slots)
            {
                TimeSpan a = ParseTime(t.Start), b = ParseTime(t.End);
                if (b <= a) b = b.Add(TimeSpan.FromDays(1));      // runs past midnight
                for (int back = 0; back <= 1; back++)
                {
                    DateTime day = today.AddDays(-back);
                    if (!t.Days.Contains(day.DayOfWeek.ToString().Substring(0, 3))) continue;
                    DateTime end = ToUtc(day + b, zone);
                    if (utcNow >= ToUtc(day + a, zone) && utcNow < end)
                        found.Add(new Block { Key = "slot " + t.PresetId + " " + t.Start + " " + end.Ticks, Break = t.Break, Name = t.Name, Apps = t.Apps, Files = t.Files, Mute = t.Mute, End = end, Scheduled = true });
                }
            }
            // Breaks are tracked by key, so the same time added twice gets the stricter of its two limits
            foreach (IGrouping<string, Block> same in found.GroupBy(b => b.Key).Where(g => g.Count() > 1).ToList())
            {
                int least = same.Min(b => b.Break);
                foreach (Block b in same) b.Break = least;
            }
            return found;
        }

        // Compare times in UTC, or a block that runs while the clocks change ends an hour out
        static DateTime ToUtc(DateTime local, TimeZoneInfo zone)
        {
            local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
            if (zone.IsInvalidTime(local)) local = local.AddHours(1);      // skipped when the clocks go forward
            return TimeZoneInfo.ConvertTimeToUtc(local, zone);
        }

        // The next scheduled start after now, as a block whose End is the start time (UTC). Null if there is none.
        public static Block Next(Schedule sched, DateTime utcNow) { return NextAll(sched, utcNow).FirstOrDefault(); }

        // The same, with every block that starts at that time
        public static List<Block> NextAll(Schedule sched, DateTime utcNow)
        {
            List<Block> best = new List<Block>();
            if (!sched.On) return best;
            TimeZoneInfo zone = Zone(sched.TimeZone);
            DateTime today = TimeZoneInfo.ConvertTimeFromUtc(utcNow, zone).Date;
            DateTime skip = new DateTime(Math.Max(0, Math.Min(sched.SkipUntilTicks, DateTime.MaxValue.Ticks)), DateTimeKind.Utc);
            foreach (Slot t in sched.Slots)
                for (int ahead = -1; ahead <= 7; ahead++)
                {
                    DateTime day = today.AddDays(ahead);
                    if (!t.Days.Contains(day.DayOfWeek.ToString().Substring(0, 3))) continue;
                    TimeSpan a = ParseTime(t.Start), b = ParseTime(t.End);
                    if (b <= a) b = b.Add(TimeSpan.FromDays(1));
                    DateTime start = ToUtc(day + a, zone);
                    if (ToUtc(day + b, zone) <= skip) continue;      // ended early by an admin
                    if (start < skip) start = skip;
                    if (start <= utcNow || best.Count > 0 && start > best[0].End) continue;
                    if (best.Count > 0 && start < best[0].End) best.Clear();
                    best.Add(new Block { Name = t.Name, Apps = t.Apps, End = start, Scheduled = true });
                }
            return best;
        }
    }
}
