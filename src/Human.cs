using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace CarDealFinder
{
    /// <summary>
    /// Makes the app's use of Facebook look like a person's: when it checks (random times, not overnight,
    /// occasional breaks, a daily limit) and how it browses (pauses, reading time, how many tabs).
    /// </summary>
    public class Human
    {
        public string Style;
        public int Tabs;
        public double ScrollPauseMin, ScrollPauseMax;     // seconds after each scroll
        public double ReadMin, ReadMax;                   // seconds spent "reading" a listing
        public double BetweenMin, BetweenMax;             // seconds between searches / listings
        public double Jitter;                             // check interval varies by +/- this fraction
        public double SkipChance;                         // chance of skipping a scheduled check ("busy")
        public int DailyPageCap;                          // most Facebook pages loaded per day
        public double WarmupChance;                       // chance of visiting Marketplace home first

        public static Human For(Dictionary<string, object> s)
        {
            var style = Settings.Str(s, "browsing_style");
            switch (style)
            {
                case "careful":
                    return new Human { Style = "careful", Tabs = 1, ScrollPauseMin = 1.2, ScrollPauseMax = 3.5, ReadMin = 3, ReadMax = 9,
                        BetweenMin = 3, BetweenMax = 9, Jitter = 0.35, SkipChance = 0.10, DailyPageCap = 300, WarmupChance = 0.5 };
                case "fast":
                    return new Human { Style = "fast", Tabs = Math.Max(1, Math.Min(4, Settings.Int(s, "parallel_tabs") ?? 3)),
                        ScrollPauseMin = 0.3, ScrollPauseMax = 0.9, ReadMin = 0.6, ReadMax = 2, BetweenMin = 0.8, BetweenMax = 2.5,
                        Jitter = 0.2, SkipChance = 0.0, DailyPageCap = 1200, WarmupChance = 0.15 };
                default:
                    return new Human { Style = "balanced", Tabs = 2, ScrollPauseMin = 0.6, ScrollPauseMax = 1.8, ReadMin = 1.5, ReadMax = 5,
                        BetweenMin = 1.5, BetweenMax = 5, Jitter = 0.3, SkipChance = 0.07, DailyPageCap = 600, WarmupChance = 0.3 };
            }
        }

        [ThreadStatic] static Random rnd;
        static Random R { get { return rnd ?? (rnd = new Random(Guid.NewGuid().GetHashCode())); } }

        /// <summary>
        /// A human-looking pause between min and max seconds: usually near the short end, now and then
        /// noticeably longer (log-normal), rather than evenly spread like a machine's random numbers.
        /// </summary>
        public static int PauseMs(double min, double max)
        {
            double u1 = 1.0 - R.NextDouble(), u2 = R.NextDouble();
            double z = Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);   // normal(0,1)
            double lo = Math.Log(min), hi = Math.Log(max);
            double x = Math.Exp(lo + (hi - lo) * (0.35 + 0.22 * z));                     // skewed towards min
            if (R.NextDouble() < 0.06) x *= 1.5 + R.NextDouble() * 1.5;                   // occasional distraction
            return (int)(Math.Max(min, Math.Min(max * 2.5, x)) * 1000);
        }

        public int ScrollPause() { return PauseMs(ScrollPauseMin, ScrollPauseMax); }
        public int ReadTime() { return PauseMs(ReadMin, ReadMax); }
        public int Between() { return PauseMs(BetweenMin, BetweenMax); }
        public bool Chance(double p) { return R.NextDouble() < p; }
        public int Next(int a, int b) { return R.Next(a, b); }

        // ---------------- when to check ----------------

        public static TimeSpan ParseTime(string t, TimeSpan fallback)
        {
            TimeSpan v;
            return TimeSpan.TryParseExact((t ?? "").Trim(), new[] { @"h\:mm", @"hh\:mm" }, CultureInfo.InvariantCulture, out v) ? v : fallback;
        }

        /// <summary>Is this moment inside the active hours? (Handles windows that cross midnight.)</summary>
        public static bool IsActive(DateTime when, TimeSpan from, TimeSpan to)
        {
            if (from == to) return true;                        // same time = always active
            var t = when.TimeOfDay;
            return from < to ? (t >= from && t < to) : (t >= from || t < to);
        }

        /// <summary>The next moment the active hours start, from 'when'.</summary>
        public static DateTime NextActiveStart(DateTime when, TimeSpan from)
        {
            var start = when.Date + from;
            return start > when ? start : start.AddDays(1);
        }

        /// <summary>
        /// Pick the next automatic check: the interval varied randomly, at a random second, moved out of
        /// quiet hours (to a random few minutes after they end), and now and then skipped entirely.
        /// </summary>
        public DateTime NextCheck(DateTime now, int intervalMinutes, TimeSpan from, TimeSpan to, out string note)
        {
            note = "";
            double factor = 1 + (R.NextDouble() * 2 - 1) * Jitter;
            var next = now.AddMinutes(intervalMinutes * factor).AddSeconds(R.Next(0, 60));
            if (Chance(SkipChance))
            {
                next = next.AddMinutes(intervalMinutes * (0.6 + R.NextDouble() * 0.8));
                note = "taking a break this time";
            }
            if (next.Minute == 0) next = next.AddMinutes(R.Next(3, 17));   // never exactly on the hour
            if (!IsActive(next, from, to))
            {
                next = NextActiveStart(next, from).AddMinutes(R.Next(4, 45)).AddSeconds(R.Next(0, 60));
                note = "quiet hours - next check after " + from.ToString(@"h\:mm");
            }
            return next;
        }
    }

    /// <summary>Counts Facebook pages loaded today, kept on disk so restarts don't reset it.</summary>
    public static class PageBudget
    {
        static readonly object Lk = new object();
        static string day = "";
        static int count;
        public static string FilePath;

        static void Load()
        {
            var today = DateTime.Now.ToString("yyyy-MM-dd");
            if (day == today) return;
            day = today; count = 0;
            try
            {
                if (FilePath != null && File.Exists(FilePath))
                {
                    var parts = File.ReadAllText(FilePath).Trim().Split(' ');
                    if (parts.Length == 2 && parts[0] == today) int.TryParse(parts[1], out count);
                }
            }
            catch { }
        }

        public static int Used { get { lock (Lk) { Load(); return count; } } }

        public static void Add()
        {
            lock (Lk)
            {
                Load();
                count++;
                if (count % 5 == 0 && FilePath != null) { try { File.WriteAllText(FilePath, day + " " + count); } catch { } }
            }
        }

        public static void Flush()
        {
            lock (Lk) { if (FilePath != null && day != "") { try { File.WriteAllText(FilePath, day + " " + count); } catch { } } }
        }
    }
}
