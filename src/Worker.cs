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
            b.BlockHeavyDownloads();
        }

        public class NeedsLoginException : Exception
        {
            public NeedsLoginException() : base("Facebook needs you to log in.") { }
        }

        /// <summary>Facebook is limiting the account ("temporarily blocked", "can't use this feature right now").</summary>
        public class BlockedException : Exception
        {
            public BlockedException(string what) : base(what) { }
        }

        static readonly string[] BlockPhrases = {
            "temporarily blocked", "you can't use this feature right now", "you can’t use this feature right now",
            "we limit how often", "you've been temporarily", "you’ve been temporarily", "your account has been locked",
            "suspicious activity", "you can't use marketplace", "you can’t use marketplace", "too many requests" };

        /// <summary>Throws if the page is a login, security check or a "you're blocked" page.</summary>
        void CheckForWalls(Browser page)
        {
            var href = (page.Eval("location.href") as string) ?? "";
            if (href.Contains("checkpoint")) throw new BlockedException("Facebook wants a security check");
            if (LoginWall(page)) throw new NeedsLoginException();
            var text = ((page.Eval("(document.body ? document.body.innerText : '').slice(0, 3000)") as string) ?? "").ToLowerInvariant();
            foreach (var p in BlockPhrases)
                if (text.Contains(p)) throw new BlockedException("Facebook says: \"" + p + "\"");
        }

        const string IdsJs = @"(() => { const s = new Set(); document.querySelectorAll('a[href*=""/marketplace/item/""]').forEach(a => {
  const m = a.href.match(/\/marketplace\/item\/(\d+)/); if (m) s.add(m[1]); }); return [...s]; })()";

        static List<string> Ids(Browser page) { return Json.Strings(page.Eval(IdsJs)); }

        bool LoginWall(Browser page)
        {
            var href = (page.Eval("location.href") as string) ?? "";
            if (href.Contains("/login") || href.Contains("checkpoint")) return true;
            return page.Eval("!!document.querySelector('input[name=\"pass\"]')") as bool? == true;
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

        /// <summary>
        /// Read a results page. Scrolls only as far as needed: it waits for each new batch of cars to appear
        /// (instead of a fixed time) and stops when the results run out or, for newest-first searches,
        /// when it reaches cars it already knows from earlier checks.
        /// </summary>
        public List<Card> Search(string url, int maxScrolls, Random rnd, HashSet<string> known, bool stopAtKnown)
        {
            return Search(url, maxScrolls, Human.For(Settings.Load()), known, stopAtKnown);
        }

        public List<Card> Search(string url, int maxScrolls, Human h, HashSet<string> known, bool stopAtKnown)
        {
            b.Navigate(url);
            bool ready = b.WaitFor("document.querySelector('a[href*=\"/marketplace/item/\"]') || " +
                                   "document.querySelector('input[name=\"pass\"]') || /\\/login|checkpoint/.test(location.href)", 20000);
            CheckForWalls(b);
            if (!ready)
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
            var seen = new HashSet<string>(Ids(b));
            int stalls = 0;
            for (int i = 0; i < maxScrolls; i++)
            {
                b.HumanScroll(h, h.Next(2200, 3800));
                // wait for the next batch to appear (up to ~3s), then a short human-like pause
                var sw = Stopwatch.StartNew();
                List<string> now;
                do { Thread.Sleep(200); now = Ids(b); } while (now.Count <= seen.Count && sw.ElapsedMilliseconds < 3000);
                var fresh = now.Where(x => !seen.Contains(x)).ToList();
                foreach (var x in fresh) seen.Add(x);
                if (fresh.Count == 0) { if (++stalls >= 2) break; }   // results ran out
                else stalls = 0;
                if (stopAtKnown && fresh.Count >= 6 && fresh.All(known.Contains)) break;   // caught up with last check
                Thread.Sleep(h.ScrollPause());
            }
            var cards = new List<Card>();
            var raw = Json.Arr(b.Eval(CardsJs));
            LastSearchRaw = raw.Count;
            foreach (var o in raw)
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

        public Detail Details(string url) { return DetailsOn(b, url); }
        public int LastSearchRaw;
        public volatile bool SampleSaved;

        public static bool Recognised(Detail d)
        {
            return d != null && (d.description != "" || d.about.Count > 0 || d.listed != null || d.status == "sold");
        }

        void SaveSample(Browser page, string name, string text)
        {
            try
            {
                Directory.CreateDirectory(debugDir);
                File.WriteAllText(Path.Combine(debugDir, name + ".txt"), ((page.Eval("location.href") as string) ?? "") + "\n\n" + (text ?? ""));
                File.WriteAllBytes(Path.Combine(debugDir, name + ".png"), page.Screenshot());
            }
            catch { }
        }

        /// <summary>A quick trial read for the diagnostics report: one results page and one listing.</summary>
        public List<string> Probe(string searchUrl)
        {
            var r = new List<string>();
            var sw = Stopwatch.StartNew();
            b.Navigate(searchUrl);
            r.Add("Results page loaded in " + sw.Elapsed.TotalSeconds.ToString("0.0") + "s: " + b.Eval("location.href"));
            b.WaitFor("document.querySelector('a[href*=\"/marketplace/item/\"]')", 15000);
            try { CheckForWalls(b); r.Add("Logged in: yes. Blocked/security check: no."); }
            catch (NeedsLoginException) { r.Add("PROBLEM: Facebook is asking you to log in."); return r; }
            catch (BlockedException e) { r.Add("PROBLEM: " + e.Message); return r; }
            var raw = Json.Arr(b.Eval(CardsJs));
            var cards = raw.Select(o => Parsing.ParseCard(Json.Obj(o)["text"] as string)).ToList();
            r.Add("Listings on the page: " + raw.Count + ". With a title: " + cards.Count(c => c.title != null) +
                  ", with a price: " + cards.Count(c => c.price.HasValue) + ", with mileage: " + cards.Count(c => c.mileage.HasValue) + ".");
            foreach (var o in raw.Take(3))
            {
                var t = (Json.Obj(o)["text"] as string ?? "").Replace("\n", " / ");
                var c = Parsing.ParseCard(Json.Obj(o)["text"] as string);
                r.Add("  card text: \"" + (t.Length > 120 ? t.Substring(0, 120) : t) + "\" -> title=" + c.title + ", price=" + c.price +
                      ", miles=" + c.mileage + ", place=" + c.location);
            }
            if (raw.Count == 0) { SaveSample(b, "diagnostics_results_page", b.Eval("document.body.innerText.slice(0, 20000)") as string); return r; }
            var id = Json.Obj(raw[0])["id"] as string;
            sw.Restart();
            var d = DetailsOn(b, Parsing.FB + "/marketplace/item/" + id + "/");
            r.Add("Listing page read in " + sw.Elapsed.TotalSeconds.ToString("0.0") + "s. Recognised: " + (Recognised(d) ? "yes" : "NO") +
                  ". Listed: " + (d.listed ?? "?") + ", status: " + (d.status ?? "?") + ", price: " + d.price +
                  ", gearbox: " + (d.transmission ?? "?") + ", fuel: " + (d.fuel ?? "?") + ", description: " + d.description.Length + " chars.");
            if (!Recognised(d)) SaveSample(b, "diagnostics_listing_page", b.Eval("document.body.innerText.slice(0, 20000)") as string);
            return r;
        }

        /// <summary>Visit Marketplace's home page first, the way a person would open it.</summary>
        public void WarmUp(Human h)
        {
            b.Navigate(Parsing.FB + "/marketplace/");
            CheckForWalls(b);
            Thread.Sleep(Human.PauseMs(1.5, 4));
            b.HumanScroll(h, h.Next(400, 1400));
            Thread.Sleep(Human.PauseMs(1, 3));
        }

        Detail DetailsOn(Browser page, string url) { return DetailsOn(page, url, null); }

        Detail DetailsOn(Browser page, string url, Human h)
        {
            page.Navigate(url);
            if (!page.WaitFor("/Seller's description|About this vehicle|Listed /.test(document.body.innerText)", 12000))
                CheckForWalls(page);   // nothing readable: is it a block/login page?
            page.Eval(DismissJs);
            if (h != null)
            {
                // "read" the listing: a pause, a scroll down through the photos and details, another pause
                Thread.Sleep(h.ReadTime() / 2);
                page.HumanScroll(h, h.Next(300, 1100));
                Thread.Sleep(h.ReadTime() / 2);
            }
            try { if (page.Eval(SeeMoreJs) as bool? == true) Thread.Sleep(400); } catch { }
            var text = page.Eval("(document.querySelector('div[role=\"main\"]') || document.body).innerText") as string;
            var d = Parsing.ParseDetail(text);
            if (!Recognised(d) && !SampleSaved) { SampleSaved = true; SaveSample(page, "unreadable_listing", text); }
            return d;
        }

        /// <summary>Read several listings at once, each in its own tab of the same (hidden) Edge.</summary>
        public void DetailsMany(List<Listing> items, int tabs, Action<Listing, Detail> done, Action<int> progress)
        {
            DetailsMany(items, Human.For(Settings.Load()), done, progress, () => false);
        }

        public void DetailsMany(List<Listing> items, Human h, Action<Listing, Detail> done, Action<int> progress, Func<bool> stop)
        {
            int tabs = h.Tabs;
            if (items.Count == 0) return;
            tabs = Math.Max(1, Math.Min(tabs, Math.Min(4, items.Count)));
            var pages = new List<Browser> { b };
            for (int i = 1; i < tabs; i++)
            {
                try { var t = b.OpenTab(); t.BlockHeavyDownloads(); pages.Add(t); }
                catch (Exception e) { Log.Write("Couldn't open an extra tab: " + e.Message); break; }
            }
            var queue = new System.Collections.Concurrent.ConcurrentQueue<Listing>(items);
            int finished = 0;
            var threads = pages.Select((page, n) => new Thread(() =>
            {
                var r = new Random(Environment.TickCount + n * 7919);
                if (n > 0) Thread.Sleep(r.Next(300, 900) * n);   // don't open them all at the same instant
                Listing item;
                while (!stop() && queue.TryDequeue(out item))
                {
                    try { done(item, DetailsOn(page, item.url, h)); }
                    catch (Exception e) { Log.Write("Couldn't read " + item.url + ": " + e.Message); }
                    progress(Interlocked.Increment(ref finished));
                    Thread.Sleep(h.Between());
                }
            }) { IsBackground = true }).ToList();
            threads.ForEach(t => t.Start());
            threads.ForEach(t => t.Join());
            foreach (var p in pages.Skip(1)) { try { p.Close(); } catch { } }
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
        public volatile int DataVersion;
        public volatile string Health = "";     // a warning when Facebook's pages aren't being read properly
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
            ScheduleNext(DateTime.Now);
            new Thread(Loop) { IsBackground = true, Name = "worker" }.Start();
            new Thread(Watchdog) { IsBackground = true, Name = "watchdog" }.Start();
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
            var from = last != null ? DateTime.Now.AddSeconds(last.finished - Time.Now()) : DateTime.Now;
            ScheduleNext(from);
            if (NextAuto < Time.Now() + 30) NextAuto = Time.Now() + 30 + new Random().Next(0, 90);
            q.Add("noop");   // wake the loop so it waits for the new time
        }

        public volatile string NextNote = "";

        /// <summary>Pick the next automatic check like a person would: random-ish times, not overnight.</summary>
        void ScheduleNext(DateTime from)
        {
            var s = Settings.Load();
            var h = Human.For(s);
            string note;
            var next = h.NextCheck(from, RefreshEveryMin, ActiveFrom(s), ActiveTo(s), out note);
            NextAuto = Time.Now() + (next - DateTime.Now).TotalSeconds;
            NextNote = note;
            if (note != "") Log.Write("Next check " + next.ToString("ddd HH:mm") + " (" + note + ")");
        }

        static TimeSpan ActiveFrom(Dictionary<string, object> s) { return Human.ParseTime(Settings.Str(s, "active_from"), new TimeSpan(7, 0, 0)); }
        static TimeSpan ActiveTo(Dictionary<string, object> s) { return Human.ParseTime(Settings.Str(s, "active_to"), new TimeSpan(23, 30, 0)); }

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

        public volatile int RecheckDue, LastChanges;

        /// <summary>Tell the user when a saved car or Top pick drops in price, or sells.</summary>
        void ReportChanges()
        {
            var all = store.TakeChanges();
            LastChanges = all.Count;
            if (all.Count == 0) return;
            Log.Write("Changes found by re-checks: " + string.Join("; ", all.Select(c => c.kind + " " + c.title + " " + c.from + "->" + c.to)));
            var hot = new HashSet<string>(store.All(60).Where(l => l.hot_since.HasValue).Select(l => l.id));
            var important = all.Where(c => (c.starred || hot.Contains(c.id)) && (c.kind == "drop" || c.kind == "sold")).ToList();
            if (important.Count == 0) return;
            Func<Store.Change, string> line = c => c.kind == "sold" ? c.title + " has sold or been removed"
                : c.title + ": £" + (c.from ?? 0).ToString("N0") + " → £" + (c.to ?? 0).ToString("N0");
            if (important.Count == 1)
                App.Notify(important[0].kind == "sold" ? "Gone: a car you're tracking" : "📉 Price drop on a car you're tracking", line(important[0]));
            else
                App.Notify("📉 " + important.Count + " changes on cars you're tracking", string.Join("\n", important.Take(3).Select(line)));
        }

        /// <summary>After the PC wakes up: if a check was due while it slept, do one soon.</summary>
        public void OnResume()
        {
            if (State == "running" || State == "login") return;
            var s = Settings.Load();
            if (!Human.IsActive(DateTime.Now, ActiveFrom(s), ActiveTo(s))) return;
            if (NextAuto < Time.Now() + 5 * 60)
            {
                NextAuto = Time.Now() + 60 + new Random().Next(0, 180);
                q.Add("noop");
            }
        }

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
                if (!q.TryTake(out cmd, wait))
                {
                    // An automatic check is due - but not during quiet hours (settings may have changed).
                    var s = Settings.Load();
                    if (!Human.IsActive(DateTime.Now, ActiveFrom(s), ActiveTo(s))) { ScheduleNext(DateTime.Now); continue; }
                    cmd = "refresh";
                }
                Run(cmd);
            }
        }

        /// <summary>Run one command, handling every kind of failure so the app keeps going.</summary>
        public void Run(string cmd)
        {
                try
                {
                    if (cmd == "noop") return;
                    if (cmd == "refresh") Refresh();
                    else if (cmd == "login") LoginFlow();
                    else if (cmd == "diagnose") Diagnose();
                    else if (cmd == "import_login")
                    {
                        var c = pendingCookies; pendingCookies = null;
                        if (c == null) return;
                        Say("Saving your Facebook login…");
                        scraper.ImportCookies(c);
                        if (Environment.GetEnvironmentVariable("CDF_LOGIN_URL") != null)
                        {   // test mode: prove the login survived a browser restart
                            Log.Write("Login test: background browser now has " +
                                      scraper.CookieCount(new Uri(Environment.GetEnvironmentVariable("CDF_LOGIN_URL")).GetLeftPart(UriPartial.Authority) + "/") + " cookies");
                            State = "idle";
                            return;
                        }
                        Refresh();
                    }
                }
                catch (OfflineException e)
                {
                    // No internet: try again soon, quietly.
                    State = "offline";
                    Message = "No internet connection. Trying again in 10 minutes.";
                    NextAuto = Time.Now() + 10 * 60;
                    Log.Write(e.Message);
                    try { scraper.Close(); } catch { }
                }
                catch (Scraper.BlockedException e)
                {
                    // Facebook is limiting the account: back off for longer each time, and tell the user.
                    blocks++;
                    double hours = Math.Min(24, 6 * Math.Pow(2, blocks - 1));
                    NextAuto = Time.Now() + hours * 3600;
                    State = "paused";
                    Message = e.Message + ". Checks are paused until " + DateTime.Now.AddHours(hours).ToString("ddd HH:mm") +
                              " to protect your account. Open Facebook in the app (Log in) if it asks for a security check.";
                    Log.Write("Blocked: " + e.Message + " - pausing " + hours + "h");
                    App.Notify("Car Deal Finder paused for " + hours + " hours", e.Message + ". Pausing protects your Facebook account.");
                    try { scraper.Close(); } catch { }
                }
                catch (Exception e)
                {
                    State = "error";
                    Message = e.Message;
                    Log.Write("Error: " + e);
                    try { scraper.Close(); } catch { }
                    // A one-off failure: try again in 10 minutes rather than waiting the full interval.
                    if (++errorsInARow == 1) NextAuto = Math.Min(NextAuto, Time.Now() + 10 * 60);
                }
                finally { checkStartedAt = 0; }
        }

        int blocks, errorsInARow;
        volatile bool capHit;

        /// <summary>Today's page limit is used up: rest until the active hours start tomorrow.</summary>
        void DailyLimitReached(Dictionary<string, object> s, Human h)
        {
            var next = Human.NextActiveStart(DateTime.Now.Date.AddDays(1).AddMinutes(-1), ActiveFrom(s)).AddMinutes(h.Next(4, 45));
            NextAuto = Time.Now() + (next - DateTime.Now).TotalSeconds;
            State = "paused";
            Message = "Today's limit of " + h.DailyPageCap + " Facebook pages (" + h.Style + " browsing) is used up. " +
                      "Checks resume around " + next.ToString("ddd HH:mm") + ".";
            Log.Write("Daily page limit reached (" + PageBudget.Used + "); next check " + next.ToString("ddd HH:mm"));
            try { scraper.Close(); } catch { }
        }
        volatile int checkGen;
        double checkStartedAt;

        /// <summary>Stops a check that has been running far too long (e.g. a page that never finishes).</summary>
        void Watchdog()
        {
            while (true)
            {
                Thread.Sleep(30000);
                var started = checkStartedAt;
                if (started > 0 && Time.Now() - started > 15 * 60)
                {
                    Log.Write("Watchdog: a check has run for over 15 minutes - stopping it");
                    checkStartedAt = 0;
                    try { scraper.Kill(); } catch { }
                }
            }
        }

        /// <summary>Write a one-page report about how well Facebook can be read, and open it in Notepad.</summary>
        void Diagnose()
        {
            var r = new List<string>();
            var prevState = State;
            State = "running"; Say("Creating diagnostics report…");
            r.Add("Car Deal Finder diagnostics - " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            r.Add("App version: " + AppInfo.Version + "   Windows: " + Environment.OSVersion + "   .NET: " + Environment.Version +
                  "   64-bit: " + Environment.Is64BitProcess);
            var exe = Browser.FindExecutable();
            string ev = "?";
            try { if (exe != null) ev = FileVersionInfo.GetVersionInfo(exe).ProductVersion; } catch { }
            r.Add("Browser: " + (exe ?? "NOT FOUND") + " (version " + ev + ")");
            var s = Settings.Load();
            r.Add("Search: location='" + Settings.Str(s, "location") + "' radius=" + Settings.Int(s, "radius_miles") + "mi price<=" +
                  Settings.Int(s, "max_price") + " miles<=" + Settings.Int(s, "max_mileage") + " year>=" + Settings.Int(s, "min_year") +
                  " makes=" + string.Join(",", Settings.Makes(s)) + " tabs=" + (Settings.Int(s, "parallel_tabs") ?? 3));
            var last = store.LastRefresh();
            r.Add("Last check: " + (last == null ? "never" : DateTime.Now.AddSeconds(last.finished - Time.Now()).ToString("HH:mm") +
                  ", " + last.found + " seen, " + last.@new + " new") + ". State before report: " + prevState + " " + Message);
            r.Add("Listings saved: " + store.All(30).Count + ", fully read: " + store.All(30).Count(l => l.details_done));
            r.Add("Reading health: " + (Health == "" ? "OK" : Health));
            r.Add("");
            r.Add("--- Trial read ---");
            try
            {
                var sw = Stopwatch.StartNew();
                scraper.Open(Settings.Bool(s, "headless", true));
                r.Add("Browser started in " + sw.Elapsed.TotalSeconds.ToString("0.0") + "s");
                r.AddRange(scraper.Probe(Parsing.BuildSearchUrls(s)[0].Value));
            }
            catch (Exception e) { r.Add("PROBLEM: " + e.Message); }
            finally { try { scraper.Close(); } catch { } }
            r.Add("");
            r.Add("--- Last 60 log lines ---");
            try
            {
                if (File.Exists(Log.FilePath))
                    r.AddRange(File.ReadAllLines(Log.FilePath).Reverse().Take(60).Reverse());
            }
            catch { }
            var dir = Path.Combine(App.DataDir, "debug");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "diagnostics.txt");
            File.WriteAllLines(path, r);
            Log.Write("Diagnostics report written to " + path);
            State = prevState == "running" ? "idle" : prevState;
            Progress = "";
            if (Environment.OSVersion.Platform == PlatformID.Win32NT)
                try { Process.Start("notepad.exe", "\"" + path + "\""); } catch { }
            LastDiagnostics = path;
        }
        public volatile string LastDiagnostics;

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
            Run("refresh");
            Console.WriteLine("BENCH total=" + sw.Elapsed.TotalSeconds.ToString("0.0") + "s first_results=" +
                              (firstResultsAt < 0 ? "n/a" : firstResultsAt.ToString("0.0") + "s") + " state=" + State + " " + Message);
        }
        Stopwatch benchClock;
        double firstResultsAt = -1;
        void MarkResults() { if (benchClock != null && firstResultsAt < 0) firstResultsAt = benchClock.Elapsed.TotalSeconds; }

        void Refresh()
        {
            ScheduleNext(DateTime.Now);
            checkStartedAt = Time.Now();
            capHit = false;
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

            var human = Human.For(s);
            if (PageBudget.Used >= human.DailyPageCap) { DailyLimitReached(s, human); return; }
            Say("Starting browser…");
            scraper.Open(Settings.Bool(s, "headless", true));
            scraper.SampleSaved = false;
            if (human.Chance(human.WarmupChance))
            {
                Say("Opening Marketplace…");
                try { scraper.WarmUp(human); }
                catch (Scraper.NeedsLoginException) { scraper.Close(); NeedsLogin = true; State = "needs_login"; Message = "Facebook needs you to log in once."; return; }
            }
            int found = 0, rawLinks = 0, priced = 0;
            var newIds = new List<string>();
            var known = new HashSet<string>(store.All(30).Select(l => l.id));
            bool first = true;
            // Vary the route: shuffle the searches, and when there are many keyword searches run a random
            // selection each time (every one still gets its turn over a few checks).
            var searches = Parsing.BuildSearchUrls(s);
            var main = searches.Take(2).ToList();
            var extra = searches.Skip(2).OrderBy(x => rnd.Next()).ToList();
            if (extra.Count > 3) extra = extra.Take(Math.Max(3, (int)Math.Ceiling(extra.Count * 0.6))).ToList();
            var plan = main.Concat(extra).OrderBy(x => rnd.Next()).ToList();
            foreach (var u in plan)
            {
                if (PageBudget.Used >= human.DailyPageCap) { capHit = true; break; }
                if (!first) Thread.Sleep(human.Between());
                first = false;
                Say("Searching: " + u.Key + (found > 0 ? " (" + found + " listings so far)" : ""));
                List<Card> cards;
                try
                {
                    cards = scraper.Search(u.Value, Settings.Int(s, "scrolls") ?? 8, human, known,
                                           stopAtKnown: u.Key != "Cheapest first");
                }
                catch (Scraper.NeedsLoginException)
                {
                    scraper.Close();
                    NeedsLogin = true;
                    State = "needs_login";
                    Message = "Facebook needs you to log in once.";
                    return;
                }
                double now = Time.Now();
                rawLinks += scraper.LastSearchRaw;
                foreach (var c in cards)
                {
                    found++;
                    if (c.price.HasValue) priced++;
                    if (store.Upsert(c, u.Key, now)) newIds.Add(c.id);
                }
                store.Commit();
                DataVersion++;          // the dashboard shows these straight away
                MarkResults();
            }
            try { UpdateTopPicks(); } catch { }

            // Read descriptions of new matching listings, and re-check tracked cars (still for sale? price
            // dropped? how long listed?) - several at once, in separate tabs.
            int limit = Settings.Int(s, "detail_limit") ?? 40;
            int tabs = Settings.Int(s, "parallel_tabs") ?? 3;
            // Every matching car whose full listing hasn't been read yet - this check's new ones first, then the
            // backlog from earlier checks (newest first) - so nothing is left unread for long.
            var newSetForOrder = new HashSet<string>(newIds);
            var todo = store.All(14)
                            .Where(l => !l.details_done && !l.hidden && l.status != "sold" && Deals.PassesSearchFilters(l, s, true))
                            .OrderByDescending(l => newSetForOrder.Contains(l.id))
                            .ThenByDescending(l => l.first_seen)
                            .Take(limit).ToList();
            // Re-check every car being tracked (saved, Top picks and matches) so each is verified about once a
            // day: still for sale? price changed? The number per check adapts to how many are due and how many
            // checks are left today, within today's page limit.
            double cutoff = Time.Now() - Json.Dbl(Environment.GetEnvironmentVariable("CDF_RECHECK_HOURS"), 22) * 3600;
            var newSet = new HashSet<string>(newIds);
            var hotIds = new HashSet<string>(store.All(60).Where(l => l.hot_since.HasValue).Select(l => l.id));
            var due = store.All(60)
                .Where(l => l.status != "sold" && !l.hidden && !newSet.Contains(l.id) && l.details_done &&
                            (l.last_checked ?? 0) < cutoff && (l.starred || Deals.PassesSearchFilters(l, s, true)))
                .OrderByDescending(l => l.starred)
                .ThenByDescending(l => hotIds.Contains(l.id))
                .ThenBy(l => l.last_checked ?? 0)
                .ToList();
            int checksLeftToday = Math.Max(1, (int)((DateTime.Now.Date + ActiveTo(s) - DateTime.Now).TotalMinutes / Math.Max(10, RefreshEveryMin)));
            int pagesLeft = Math.Max(0, human.DailyPageCap - PageBudget.Used - todo.Count - 5);
            int recheckLimit = Math.Min(pagesLeft, Math.Max(Settings.Int(s, "recheck_limit") ?? 10,
                                        Math.Min(60, (int)Math.Ceiling(due.Count / (double)checksLeftToday))));
            var stale = due.Take(recheckLimit).ToList();
            RecheckDue = due.Count;
            var work = todo.Concat(stale).ToList();
            int saved = 0, recognised = 0;
            scraper.DetailsMany(work, human,
                (l, d) =>
                {
                    if (Scraper.Recognised(d)) Interlocked.Increment(ref recognised);
                    store.SaveDetails(l.id, d);
                    if (Interlocked.Increment(ref saved) % 5 == 0) { store.Commit(); DataVersion++; }
                },
                n => Say("Reading listings " + n + "/" + work.Count +
                         (todo.Count > 0 && stale.Count > 0 ? " (" + todo.Count + " new, " + stale.Count + " re-checks)" : "")),
                () => { if (PageBudget.Used >= human.DailyPageCap) { capHit = true; return true; } return false; });
            PageBudget.Flush();
            store.Commit();
            DataVersion++;

            // Reading health: if Facebook has changed its pages, say so rather than quietly showing less.
            var problems = new List<string>();
            if (rawLinks >= 10 && found < rawLinks / 2) problems.Add("listings on results pages aren't being recognised (" + found + " of " + rawLinks + ")");
            if (found >= 10 && priced < found / 2) problems.Add("prices aren't being read (" + priced + " of " + found + ")");
            if (work.Count >= 5 && recognised < work.Count / 2) problems.Add("listing pages aren't being read (" + recognised + " of " + work.Count + ")");
            Health = problems.Count == 0 ? "" :
                "Facebook may have changed its pages: " + string.Join("; ", problems) + ". Please create a diagnostics report and send it.";
            if (problems.Count > 0) Log.Write("Reading health: " + Health);

            scraper.Close();
            store.LogRefresh(started, found, newIds.Count, "");
            try { UpdateTopPicks(); } catch (Exception e) { Log.Write("Top picks failed: " + e.Message); }
            try { ReportChanges(); } catch (Exception e) { Log.Write("Change alerts failed: " + e.Message); }
            State = "idle";
            blocks = 0; errorsInARow = 0;
            if (capHit) { DailyLimitReached(s, human); return; }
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
