using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace CarDealFinder
{
    public class Listing
    {
        public string id, url, title, location, img, found_by, description, listed, transmission, fuel, make, model;
        public int? price, old_price, mileage, year, owners;
        public double first_seen, last_seen;
        public bool details_done, hidden, starred, hot_notified, pick_dismissed;
        public double? hot_since;
        public List<string> about = new List<string>();
        public double? listed_at, last_checked;
        public string status;
        public List<PricePoint> price_history = new List<PricePoint>();

        public void RecordPrice(int? p, double now)
        {
            if (!p.HasValue) return;
            if (price_history == null) price_history = new List<PricePoint>();
            if (price_history.Count == 0 || price_history[price_history.Count - 1].price != p.Value)
                price_history.Add(new PricePoint { t = now, price = p.Value });
        }
    }

    public class PricePoint
    {
        public double t;
        public int price;
    }

    public class RefreshLog
    {
        public int id;
        public double started, finished;
        public int found, @new;
        public string note;
    }

    public class StoreFile
    {
        public List<Listing> listings = new List<Listing>();
        public List<RefreshLog> refreshes = new List<RefreshLog>();
    }

    /// <summary>All listings, kept in one JSON file. Listings unseen for 30 days are dropped.</summary>
    public class Store
    {
        readonly string path;
        readonly object lk = new object();
        readonly Dictionary<string, Listing> items = new Dictionary<string, Listing>();
        readonly List<RefreshLog> refreshes = new List<RefreshLog>();
        readonly Deals deals;

        public Store(string path, Deals deals)
        {
            this.path = path; this.deals = deals;
            if (File.Exists(path) || File.Exists(path + ".bak"))
            {
                try
                {
                    bool fromBackup;
                    var f = SafeFile.Read(path, t => Json.Read<StoreFile>(t), out fromBackup);
                    foreach (var l in f.listings ?? new List<Listing>()) items[l.id] = l;
                    refreshes.AddRange(f.refreshes ?? new List<RefreshLog>());
                    if (fromBackup) Log.Write("Saved listings restored from the backup copy");
                }
                catch (Exception e) { Log.Write("Couldn't read saved listings or their backup, starting fresh: " + e.Message); }
            }
        }

        void Save()
        {
            // Keep every car until it's confirmed gone: sold/removed ones are kept a week (so you can see
            // they went), and only cars nobody has seen or verified for 60 days are dropped. Saved ones stay.
            double now = Time.Now();
            foreach (var old in items.Values.Where(l => !l.starred &&
                         ((l.status == "sold" && (l.last_checked ?? l.last_seen) < now - 7 * 86400) ||
                          (Math.Max(l.last_seen, l.last_checked ?? 0) < now - 60 * 86400))).Select(l => l.id).ToList())
                items.Remove(old);
            while (refreshes.Count > 200) refreshes.RemoveAt(0);
            SafeFile.Write(path, Json.Write(new StoreFile { listings = items.Values.ToList(), refreshes = refreshes }));
        }

        public bool Upsert(Card c, string foundBy, double now)
        {
            lock (lk)
            {
                Listing l;
                if (items.TryGetValue(c.id, out l))
                {
                    l.RecordPrice(c.price, now);
                    l.price = c.price; l.old_price = c.old_price; l.last_seen = now;
                    if (l.status == "sold") l.status = "available";   // it's back in the search results
                    if (c.img != null) l.img = c.img;
                    if (c.mileage.HasValue) l.mileage = c.mileage;
                    return false;
                }
                string make, model;
                deals.DetectMakeModel(c.title, out make, out model);
                var nl = new Listing
                {
                    id = c.id, url = c.url, title = c.title, price = c.price, old_price = c.old_price,
                    mileage = c.mileage, year = Parsing.ParseYear(c.title), make = make, model = model,
                    location = c.location, img = c.img, first_seen = now, last_seen = now, found_by = foundBy,
                    status = "available",
                };
                nl.RecordPrice(c.price, now);
                items[c.id] = nl;
                return true;
            }
        }

        public void SaveDetails(string id, Detail d) { SaveDetails(id, d, Time.Now()); }

        public class Change { public string id, title, kind; public int? from, to; public bool starred; }
        readonly List<Change> changes = new List<Change>();

        /// <summary>Price changes and sales found since the last call (cleared on read).</summary>
        public List<Change> TakeChanges() { lock (lk) { var c = changes.ToList(); changes.Clear(); return c; } }

        public void SaveDetails(string id, Detail d, double now)
        {
            lock (lk)
            {
                Listing l;
                if (!items.TryGetValue(id, out l)) return;
                if (l.details_done)
                {
                    if (d.status == "sold" && l.status != "sold")
                        changes.Add(new Change { id = id, title = l.title, kind = "sold", from = l.price, starred = l.starred });
                    else if (d.price.HasValue && l.price.HasValue && d.price != l.price && d.status != "sold")
                        changes.Add(new Change { id = id, title = l.title, kind = d.price < l.price ? "drop" : "rise",
                                                 from = l.price, to = d.price, starred = l.starred });
                }
                l.last_checked = now;
                if (d.listed_ago_sec.HasValue) l.listed_at = now - d.listed_ago_sec.Value;
                if (d.status != null) l.status = d.status;
                if (d.price.HasValue && d.status != "sold")
                {
                    l.RecordPrice(d.price, now);
                    l.price = d.price;
                    l.last_seen = now;
                }
                if (string.IsNullOrEmpty(d.description) && l.details_done && d.status == "sold") return;  // keep old text
                l.details_done = true; l.description = d.description; l.about = d.about; l.listed = d.listed;
                l.transmission = d.transmission; l.fuel = d.fuel; l.owners = d.owners;
                if (!l.mileage.HasValue) l.mileage = d.mileage;
            }
        }

        public void Commit() { lock (lk) Save(); }

        public List<Listing> All(int days)
        {
            double cutoff = Time.Now() - days * 86400;
            // A car counts as current if it was in the search results recently OR was re-checked recently
            // and is still for sale - so cars don't vanish just because they've slipped down the results.
            lock (lk) return items.Values.Where(l => l.last_seen >= cutoff || (l.last_checked ?? 0) >= cutoff || l.starred)
                                       .OrderByDescending(l => l.first_seen).ToList();
        }

        public Listing Get(string id)
        {
            lock (lk) { Listing l; return items.TryGetValue(id, out l) ? l : null; }
        }

        public void Mark(string id, string field, bool value)
        {
            lock (lk)
            {
                Listing l;
                if (!items.TryGetValue(id, out l)) return;
                if (field == "hidden") l.hidden = value;
                else if (field == "starred") l.starred = value;
                else if (field == "pick_dismissed") l.pick_dismissed = value;
                Save();
            }
        }

        public void LogRefresh(double started, int found, int newCount, string note)
        {
            lock (lk)
            {
                refreshes.Add(new RefreshLog
                {
                    id = refreshes.Count == 0 ? 1 : refreshes.Last().id + 1,
                    started = started, finished = Time.Now(), found = found, @new = newCount, note = note
                });
                Save();
            }
        }

        /// <summary>Record which listings are top picks now. Returns the ones never notified about before.</summary>
        public List<string> UpdatePicks(HashSet<string> hotIds, double now)
        {
            var fresh = new List<string>();
            lock (lk)
            {
                foreach (var l in items.Values)
                {
                    if (hotIds.Contains(l.id))
                    {
                        if (!l.hot_since.HasValue) l.hot_since = now;
                        if (!l.hot_notified && !l.pick_dismissed) { l.hot_notified = true; fresh.Add(l.id); }
                    }
                    else l.hot_since = null;   // no longer qualifies (sold, price went up, filters changed)
                }
                Save();
            }
            return fresh;
        }

        public RefreshLog LastRefresh()
        {
            lock (lk) return refreshes.LastOrDefault();
        }
    }
}
