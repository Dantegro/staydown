using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace StayDown
{
    public static class Rules
    {
        public static readonly string[] Days = { "Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun" };
        public const string London = "GMT Standard Time";      // what schedules used before they had a time zone

        public static TimeZoneInfo Zone(string id)
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(string.IsNullOrEmpty(id) ? London : id); }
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
            if (app.Equals("StayDown", StringComparison.OrdinalIgnoreCase))
                throw new UserError("StayDown can\u2019t minimize itself.");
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

            DateTime local = TimeZoneInfo.ConvertTimeFromUtc(utcNow, Zone(sched.TimeZone));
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

        // The next scheduled start after now, as a block whose End is the start time (UTC). Null if there is none.
        public static Block Next(Schedule sched, DateTime utcNow)
        {
            if (!sched.On) return null;
            TimeZoneInfo zone = Zone(sched.TimeZone);
            DateTime today = DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(utcNow, zone).Date, DateTimeKind.Unspecified);
            Func<DateTime, DateTime> utc = delegate(DateTime local)
            {
                if (zone.IsInvalidTime(local)) local = local.AddHours(1);      // skipped when the clocks go forward
                return TimeZoneInfo.ConvertTimeToUtc(local, zone);
            };
            DateTime skip = new DateTime(Math.Max(0, Math.Min(sched.SkipUntilTicks, DateTime.MaxValue.Ticks)), DateTimeKind.Utc);
            Block best = null;
            foreach (Slot t in sched.Slots)
                for (int ahead = -1; ahead <= 7; ahead++)
                {
                    DateTime day = today.AddDays(ahead);
                    if (!t.Days.Contains(day.DayOfWeek.ToString().Substring(0, 3))) continue;
                    TimeSpan a = ParseTime(t.Start), b = ParseTime(t.End);
                    if (b <= a) b = b.Add(TimeSpan.FromDays(1));
                    DateTime start = utc(day + a);
                    if (utc(day + b) <= skip) continue;      // ended early by an admin
                    if (start < skip) start = skip;
                    if (start > utcNow && (best == null || start < best.End)) best = new Block { Name = t.Name, Apps = t.Apps, End = start, Scheduled = true };
                }
            return best;
        }
    }
}
