using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

namespace CarDealFinder
{
    /// <summary>Reads Facebook Marketplace pages through the browser.</summary>
    public class Scraper
    {
        readonly string profileDir, debugDir;
        Browser b;

        const string CardsJs = @"(() => {
  const out = [], seen = new Set();
  document.querySelectorAll('a[href*=""/marketplace/item/""]').forEach(a => {
    const m = a.href.match(/\/marketplace\/item\/(\d+)/);
    if (!m || seen.has(m[1])) return;
    seen.add(m[1]);
    const img = a.querySelector('img');
    out.push({id: m[1], text: a.innerText || '', img: img ? img.src : null});
  });
  return out;
})()";

        const string DismissJs = @"(() => {
  const labels = ['Close', 'Not now', 'Decline optional cookies', 'Allow all cookies'];
  document.querySelectorAll('[role=""button""],button').forEach(b => {
    const t = (b.getAttribute('aria-label') || b.innerText || '').trim();
    if (labels.includes(t) && b.closest('[role=""dialog""]')) { try { b.click(); } catch (e) {} }
  });
  return true;
})()";

        const string SeeMoreJs = @"(() => {
  const main = document.querySelector('div[role=""main""]') || document.body;
  for (const el of main.querySelectorAll('[role=""button""],span,div')) {
    if ((el.innerText || '').trim() === 'See more') { el.click(); return true; }
  }
  return false;
})()";

        public Scraper(string profileDir, string debugDir)
        {
            this.profileDir = profileDir; this.debugDir = debugDir;
        }

        public void Open(bool headless)
        {
            if (b != null && !b.Exited && b.Headless == headless) return;
            Close();
            b = new Browser();
            b.Launch(profileDir, headless, "about:blank");
        }

        public void OpenLoginWindow()
        {
            Close();
            b = new Browser();
            b.Launch(profileDir, false, Parsing.FB + "/login");
        }

        public bool WindowClosed { get { return b == null || b.Exited; } }

        public void Close()
        {
            if (b != null) { b.Close(); b = null; }
        }

        public void Kill()
        {
            if (b != null) b.Kill();
        }

        /// <summary>Copy the login made in the app window into this (background) browser's profile.</summary>
        public void ImportCookies(List<Dictionary<string, object>> cookies)
        {
            Open(true);
            double keepUntil = Time.Now() + 60 * 86400;
            var list = new List<Dictionary<string, object>>();
            foreach (var c in cookies)
            {
                var p = new Dictionary<string, object>();
                foreach (var k in new[] { "name", "value", "domain", "path", "secure", "httpOnly", "sameSite", "priority" })
                    if (c.ContainsKey(k) && c[k] != null) p[k] = c[k];
                bool session = c.ContainsKey("session") && c["session"] is bool && (bool)c["session"];
                double exp = c.ContainsKey("expires") ? Json.Dbl(c["expires"], -1) : -1;
                p["expires"] = session || exp <= 0 ? keepUntil : exp;   // keep the login after the browser closes
                list.Add(p);
            }
            b.Send("Network.setCookies", new Dictionary<string, object> { { "cookies", list } });
            Thread.Sleep(1500);
            Close();   // closing politely writes the cookies to disk
        }

        public int CookieCount(string url)
        {
            Open(true);
            var n = Json.Arr(b.Send("Network.getCookies", new Dictionary<string, object> { { "urls", new List<string> { url } } })["cookies"]).Count;
            Close();
            return n;
        }

        public bool IsLoggedIn()
        {
            b.Navigate(Parsing.FB + "/marketplace/");
            Thread.Sleep(2500);
            var href = (b.Eval("location.href") as string) ?? "";
            if (href.Contains("/login") || href.Contains("checkpoint")) return false;
            return !(b.Eval("!!document.querySelector('input[name=\"pass\"]')") as bool? ?? false);
        }

        public List<Card> Search(string url, int scrolls, Random rnd)
        {
            b.Navigate(url);
            if (!b.WaitFor("document.querySelector('a[href*=\"/marketplace/item/\"]')", 20000))
            {
                Log.Write("No listings appeared on " + url);
                try
                {
                    Directory.CreateDirectory(debugDir);
                    File.WriteAllText(Path.Combine(debugDir, "last_empty_search.txt"),
                        (b.Eval("location.href + '\\n\\n' + document.body.innerText.slice(0, 20000)") as string) ?? "");
                    File.WriteAllBytes(Path.Combine(debugDir, "last_empty_search.png"), b.Screenshot());
                }
                catch { }
                return new List<Card>();
            }
            b.Eval(DismissJs);
            for (int i = 0; i < scrolls; i++)
            {
                b.Eval("window.scrollBy(0, " + rnd.Next(2500, 4000) + ")");
                Thread.Sleep(rnd.Next(1400, 2800));
            }
            var cards = new List<Card>();
            foreach (var o in Json.Arr(b.Eval(CardsJs)))
            {
                var d = Json.Obj(o);
                var c = Parsing.ParseCard(d["text"] as string);
                if (c.title == null) continue;
                c.id = d["id"] as string;
                c.img = d["img"] as string;
                c.url = Parsing.FB + "/marketplace/item/" + c.id + "/";
                cards.Add(c);
            }
            return cards;
        }

        public Detail Details(string url)
        {
            b.Navigate(url);
            b.WaitFor("/Seller's description|About this vehicle|Listed /.test(document.body.innerText)", 12000);
            b.Eval(DismissJs);
            try { if (b.Eval(SeeMoreJs) as bool? == true) Thread.Sleep(500); } catch { }
            var text = b.Eval("(document.querySelector('div[role=\"main\"]') || document.body).innerText") as string;
            return Parsing.ParseDetail(text);
        }
    }

    /// <summary>Owns the browser. Runs a check when asked and every hour.</summary>
    public class Worker
    {
        public static int RefreshEveryMin
        {
            get { var m = Settings.Int(Settings.Load(), "refresh_minutes") ?? 60; return Math.Max(10, Math.Min(720, m)); }
        }
        public const int MinGapOnOpenMin = 10;

        public volatile string State = "idle", Message = "", Progress = "";
        public volatile bool NeedsLogin;
        public double NextAuto;
        public readonly bool Demo;

        readonly BlockingCollection<string> q = new BlockingCollection<string>();
        readonly Store store;
        readonly Scraper scraper;
        readonly Random rnd = new Random();
        readonly string scraperProfile;

        public Worker(Store store, string dataDir, bool demo)
        {
            this.store = store; Demo = demo;
            scraperProfile = Path.Combine(dataDir, "BrowserProfile");
            scraper = new Scraper(scraperProfile, Path.Combine(dataDir, "debug"));
        }

        public void Start()
        {
            // An earlier copy that was force-closed (e.g. by an installer) can leave a hidden Edge
            // holding the checker's profile. Clear it so checks can start.
            ThreadPool.QueueUserWorkItem(_ => { try { Browser.FreeProfile(scraperProfile); } catch { } });
            NextAuto = Time.Now() + RefreshEveryMin * 60;
            new Thread(Loop) { IsBackground = true, Name = "worker" }.Start();
        }

        public void Enqueue(string cmd) { q.Add(cmd); }

        List<Dictionary<string, object>> pendingCookies;

        /// <summary>Called by the app window once you've logged in to Facebook there.</summary>
        public void ImportLogin(List<Dictionary<string, object>> cookies)
        {
            pendingCookies = cookies;
            NeedsLogin = false;
            State = "running"; Message = "";
            q.Add("import_login");
        }

        /// <summary>Check frequency changed: work out the next check from the last one.</summary>
        public void Reschedule()
        {
            var last = store.LastRefresh();
            double from = last != null ? last.finished : Time.Now();
            NextAuto = Math.Max(Time.Now() + 30, from + RefreshEveryMin * 60);
            q.Add("noop");   // wake the loop so it waits for the new time
        }

        /// <summary>Returns null if queued, or a reason it wasn't.</summary>
        public string RequestRefresh(bool force)
        {
            var last = store.LastRefresh();
            bool recent = last != null && Time.Now() - last.finished < MinGapOnOpenMin * 60;
            if (State == "running" || State == "login") return State;
            if (recent && !force) return "recent";
            State = "running";
            q.Add("refresh");
            return null;
        }

        void Say(string msg) { Progress = msg; Log.Write(msg); }

        /// <summary>Find Top picks among cars matching all your filters; notify about new ones.</summary>
        public void UpdateTopPicks()
        {
            var s = Settings.Load();
            var level = Settings.Str(s, "top_picks");
            if (level == "") level = "balanced";
            var rows = store.All(14).Where(l => !l.hidden && Deals.PassesSearchFilters(l, s)).ToList();
            var enriched = App.Deals.Enrich(rows);
            var hot = new Dictionary<string, Dictionary<string, object>>();
            foreach (var e in enriched)
                if (Deals.MatchesView(e, s))
                {
                    var why = Deals.TopPickReasons(e, level);
                    if (why != null) { e["hot_reasons"] = why; hot[e["id"] as string] = e; }
                }
            var fresh = store.UpdatePicks(new HashSet<string>(hot.Keys), Time.Now());
            if (fresh.Count == 0) return;
            var best = fresh.Select(id => hot[id]).OrderByDescending(e => Json.Dbl(e["overall_score"])).ToList();
            var top = best[0];
            var price = Json.Int(top["price"]);
            var offer = Json.Int(top["suggested_offer"]);
            var line = (top["title"] as string) + " · £" + (price ?? 0).ToString("N0") +
                       (offer.HasValue ? " (offer ~£" + offer.Value.ToString("N0") + ")" : "");
            var reasons = string.Join(", ", Json.Strings(top["hot_reasons"]));
            if (best.Count == 1) App.Notify("🔥 Top pick: " + line, reasons);
            else App.Notify("🔥 " + best.Count + " new top picks", line + " — " + reasons);
            Log.Write("Top picks: " + best.Count + " new");
        }

        public void Shutdown() { try { scraper.Kill(); } catch { } }

        void Loop()
        {
            while (true)
            {
                string cmd;
                int wait = (int)Math.Max(1000, (NextAuto - Time.Now()) * 1000);
                if (!q.TryTake(out cmd, wait)) cmd = "refresh";
                try
                {
                    if (cmd == "noop") continue;
                    if (cmd == "refresh") Refresh();
                    else if (cmd == "login") LoginFlow();
                    else if (cmd == "import_login")
                    {
                        var c = pendingCookies; pendingCookies = null;
                        if (c == null) continue;
                        Say("Saving your Facebook login…");
                        scraper.ImportCookies(c);
                        if (Environment.GetEnvironmentVariable("CDF_LOGIN_URL") != null)
                        {   // test mode: prove the login survived a browser restart
                            Log.Write("Login test: background browser now has " +
                                      scraper.CookieCount(new Uri(Environment.GetEnvironmentVariable("CDF_LOGIN_URL")).GetLeftPart(UriPartial.Authority) + "/") + " cookies");
                            State = "idle";
                            continue;
                        }
                        Refresh();
                    }
                }
                catch (Exception e)
                {
                    State = "error";
                    Message = e.Message;
                    Log.Write("Error: " + e);
                    try { scraper.Close(); } catch { }
                }
            }
        }

        void LoginFlow()
        {
            State = "login";
            Message = "Log in to Facebook in the Edge window that opened. When you're in, close that window or click 'I've logged in'.";
            scraper.OpenLoginWindow();
            while (true)
            {
                string c;
                if (q.TryTake(out c, 1000) && c == "login_done") break;
                if (scraper.WindowClosed) break;
            }
            scraper.Close();
            NeedsLogin = false;
            State = "idle";
            Refresh();
        }

        /// <summary>--benchtest: run one full check now, on this thread, and report timings.</summary>
        public void BenchRefresh()
        {
            var sw = Stopwatch.StartNew();
            firstResultsAt = -1; benchClock = sw;
            Refresh();
            Console.WriteLine("BENCH total=" + sw.Elapsed.TotalSeconds.ToString("0.0") + "s first_results=" +
                              (firstResultsAt < 0 ? "n/a" : firstResultsAt.ToString("0.0") + "s") + " state=" + State + " " + Message);
        }
        Stopwatch benchClock;
        double firstResultsAt = -1;
        void MarkResults() { if (benchClock != null && firstResultsAt < 0) firstResultsAt = benchClock.Elapsed.TotalSeconds; }

        void Refresh()
        {
            NextAuto = Time.Now() + RefreshEveryMin * 60;
            var s = Settings.Load();
            double started = Time.Now();
            State = "running"; Message = "";
            if (Demo)
            {
                int f, n;
                DemoData.Generate(store, rnd, out f, out n);
                Say("Demo: made " + n + " listings");
                store.LogRefresh(started, f, n, "demo");
                try { UpdateTopPicks(); } catch (Exception e) { Log.Write("Top picks failed: " + e); }
                State = "idle";
                return;
            }

            Say("Starting browser…");
            scraper.Open(Settings.Bool(s, "headless", true));
            Say("Checking Facebook login…");
            if (!scraper.IsLoggedIn())
            {
                scraper.Close();
                NeedsLogin = true;
                State = "needs_login";
                Message = "Facebook needs you to log in once.";
                return;
            }
            int found = 0;
            var newIds = new List<string>();
            foreach (var u in Parsing.BuildSearchUrls(s))
            {
                Say("Searching: " + u.Key);
                var cards = scraper.Search(u.Value, Settings.Int(s, "scrolls") ?? 8, rnd);
                double now = Time.Now();
                foreach (var c in cards)
                {
                    found++;
                    if (store.Upsert(c, u.Key, now)) newIds.Add(c.id);
                }
                store.Commit();
                MarkResults();
                Thread.Sleep(rnd.Next(2000, 5000));
            }

            // Read descriptions of new listings that match the search, for fault and keyword matching.
            int limit = Settings.Int(s, "detail_limit") ?? 40;
            var todo = newIds.Select(store.Get)
                             .Where(l => l != null && !l.details_done && Deals.PassesSearchFilters(l, s))
                             .Take(limit).ToList();
            for (int i = 0; i < todo.Count; i++)
            {
                Say("Reading listing " + (i + 1) + "/" + todo.Count);
                try { store.SaveDetails(todo[i].id, scraper.Details(todo[i].url)); }
                catch (Exception e) { Log.Write("Couldn't read " + todo[i].url + ": " + e.Message); }
                if (i % 5 == 4) store.Commit();
                Thread.Sleep(rnd.Next(2000, 5000));
            }
            // Re-check cars already being tracked: is it still for sale, has the price dropped, how long listed?
            int recheckLimit = Settings.Int(s, "recheck_limit") ?? 10;
            double cutoff = Time.Now() - 20 * 3600;
            var newSet = new HashSet<string>(newIds);
            var stale = store.All(30)
                .Where(l => l.status != "sold" && !l.hidden && !newSet.Contains(l.id) && (l.last_checked ?? 0) < cutoff
                            && (l.starred || Deals.PassesSearchFilters(l, s)))
                .OrderByDescending(l => l.starred)
                .ThenBy(l => l.listed_at ?? l.first_seen)
                .Take(recheckLimit).ToList();
            for (int i = 0; i < stale.Count; i++)
            {
                Say("Re-checking tracked car " + (i + 1) + "/" + stale.Count);
                try { store.SaveDetails(stale[i].id, scraper.Details(stale[i].url)); }
                catch (Exception e) { Log.Write("Couldn't re-check " + stale[i].url + ": " + e.Message); }
                Thread.Sleep(rnd.Next(2000, 5000));
            }
            store.Commit();

            scraper.Close();
            store.LogRefresh(started, found, newIds.Count, "");
            try { UpdateTopPicks(); } catch (Exception e) { Log.Write("Top picks failed: " + e.Message); }
            State = "idle";
            Say("Done: " + found + " listings seen, " + newIds.Count + " new");
        }
    }

    /// <summary>Made-up listings, to try the app without Facebook (run with --demo).</summary>
    public static class DemoData
    {
        static readonly string[] Places = { "Leeds", "Manchester", "Birmingham", "Bristol", "Glasgow", "Cardiff", "Norwich",
            "Sheffield", "Newcastle", "Nottingham", "Brighton", "York", "Leicester", "Hull" };
        static readonly string[] Texts = { "Full service history, long MOT, drives lovely.", "One owner from new, cambelt done at 60k.",
            "Head gasket gone, mayo under cap. Spares or repair.", "Gearbox crunches into 2nd, otherwise fine.",
            "Clutch slipping, priced accordingly. Quick sale.", "DPF light on, needs regen or clean.",
            "Timing chain rattle on cold start.", "Non runner, project car, sold as seen.",
            "12 months MOT, new clutch last year, ULEZ compliant.", "Minor scratches, drives perfect.",
            "Puretech wet belt changed with receipts.", "DSG mechatronic fault, PN flashing.",
            "Rust on sills, needs welding for MOT.", "Engine light on, misfire on cylinder 2.", "" };
        static readonly string[,] Popular = { {"Ford","Fiesta"}, {"Ford","Focus"}, {"Vauxhall","Corsa"}, {"Vauxhall","Astra"},
            {"Volkswagen","Golf"}, {"Volkswagen","Polo"}, {"Toyota","Yaris"}, {"BMW","1 Series"}, {"Audi","A3"},
            {"Nissan","Qashqai"}, {"Peugeot","208"}, {"Honda","Jazz"}, {"Kia","Sportage"}, {"Mini","Cooper"}, {"Skoda","Octavia"} };

        public static void Generate(Store store, Random rnd, out int found, out int added)
        {
            found = 0; added = 0;
            double now = Time.Now();
            int thisYear = DateTime.Now.Year;
            for (int i = 0; i < 120; i++)
            {
                int k = rnd.Next(Popular.GetLength(0));
                int year = rnd.Next(2008, 2022);
                double basePrice = 14000 * Math.Pow(0.86, thisYear - 1 - year);
                int mileage = (int)Math.Max(5000, Gauss(rnd, (thisYear - year) * 8000, 20000)) / 1000 * 1000;
                int price = (int)Math.Max(400, Gauss(rnd, basePrice, basePrice * 0.22)) / 50 * 50;
                var id = ((long)(rnd.NextDouble() * 9e14) + 100000000000000L).ToString();
                var c = new Card
                {
                    id = id, url = Parsing.FB + "/marketplace/item/" + id + "/",
                    title = year + " " + Popular[k, 0] + " " + Popular[k, 1], price = price,
                    old_price = rnd.NextDouble() < 0.1 ? (int?)(price + 500) : null,
                    location = Places[rnd.Next(Places.Length)] + ", United Kingdom", mileage = mileage,
                };
                found++;
                if (store.Upsert(c, "demo", now - rnd.Next(0, 7200)))
                {
                    added++;
                    int ageDays = rnd.NextDouble() < 0.35 ? rnd.Next(0, 2) : rnd.Next(2, 50);
                    var l = store.Get(id);
                    if (ageDays > 5 && rnd.NextDouble() < 0.35)
                    {   // pretend we saw it at a higher price earlier
                        l.price_history.Insert(0, new PricePoint { t = now - ageDays * 86400, price = price + 250 * rnd.Next(1, 5) });
                    }
                    double r = rnd.NextDouble();
                    store.SaveDetails(id, new Detail
                    {
                        description = Texts[rnd.Next(Texts.Length)],
                        about = new List<string> { "Driven " + mileage.ToString("N0") + " miles" },
                        listed = ageDays == 0 ? "3 hours ago" : ageDays + " days ago",
                        listed_ago_sec = ageDays == 0 ? 3 * 3600 : ageDays * 86400.0,
                        status = r < 0.05 ? "sold" : r < 0.12 ? "pending" : "available",
                        transmission = rnd.Next(2) == 0 ? "manual" : "automatic",
                        fuel = rnd.Next(2) == 0 ? "petrol" : "diesel", mileage = mileage,
                    });
                }
            }
            store.Commit();
        }

        static double Gauss(Random r, double mean, double sd)
        {
            double u1 = 1.0 - r.NextDouble(), u2 = r.NextDouble();
            return mean + sd * Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Sin(2.0 * Math.PI * u2);
        }
    }
}
