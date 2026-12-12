using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace CarDealFinder
{
    public class Card
    {
        public string id, url, title, location, img;
        public int? price, old_price, mileage;
    }

    public class Detail
    {
        public string description = "", listed, transmission, fuel, status;
        public int? owners, mileage, price;
        public double? listed_ago_sec;
        public List<string> about = new List<string>();
    }

    /// <summary>Turns Marketplace page text into data, and settings into Marketplace URLs.</summary>
    public static class Parsing
    {
        // Facebook's address. CDF_FB_BASE points the app at a pretend Marketplace, for timing tests only.
        public static readonly string FB = string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CDF_FB_BASE"))
            ? "https://www.facebook.com" : Environment.GetEnvironmentVariable("CDF_FB_BASE").TrimEnd('/');
        public const double MilesToKm = 1.609344;   // Facebook's radius URL parameter is in km
        const string VehiclesCategoryId = "807311116002614";

        static readonly Regex PriceRe = new Regex(@"£\s?([\d,]+)");
        static readonly Regex MilesRe = new Regex(@"([\d.,]+)\s*(K)?\s*(miles|mi|km)\b", RegexOptions.IgnoreCase);

        public static List<KeyValuePair<string, string>> BuildSearchUrls(Dictionary<string, object> s)
        {
            var loc = Settings.Str(s, "location").Trim().Trim('/');
            var q = new List<KeyValuePair<string, string>>
            {
                new KeyValuePair<string, string>("sortBy", "creation_time_descend"),
                new KeyValuePair<string, string>("exact", "false"),
            };
            var map = new[,] { {"min_price","minPrice"}, {"max_price","maxPrice"}, {"min_mileage","minMileage"},
                               {"max_mileage","maxMileage"}, {"min_year","minYear"}, {"max_year","maxYear"} };
            for (int i = 0; i < map.GetLength(0); i++)
            {
                var v = Settings.Int(s, map[i, 0]);
                if (v.HasValue && v.Value != 0) q.Add(new KeyValuePair<string, string>(map[i, 1], v.Value.ToString()));
            }
            var radius = Settings.Int(s, "radius_miles");
            if (radius.HasValue && radius.Value > 0)
                q.Add(new KeyValuePair<string, string>("radius", ((int)Math.Round(radius.Value * MilesToKm)).ToString()));
            var tr = Settings.Str(s, "transmission");
            if (tr == "automatic" || tr == "manual") q.Add(new KeyValuePair<string, string>("transmissionType", tr));

            var basePath = loc != "" ? FB + "/marketplace/" + Uri.EscapeDataString(loc) : FB + "/marketplace";
            var urls = new List<KeyValuePair<string, string>>();
            var vehicles = loc != "" ? basePath + "/vehicles" : FB + "/marketplace/category/vehicles";
            urls.Add(new KeyValuePair<string, string>("All vehicles", vehicles + "?" + Encode(q)));

            // Cheapest first as well: newest-first only finds fresh listings, this also finds cars that
            // have been sitting for weeks (the ones you can usually haggle on). Skip £1 placeholder prices.
            var cheap = q.Where(kv => kv.Key != "sortBy" && kv.Key != "minPrice").ToList();
            cheap.Insert(0, new KeyValuePair<string, string>("sortBy", "price_ascend"));
            cheap.Add(new KeyValuePair<string, string>("minPrice", Math.Max(300, Settings.Int(s, "min_price") ?? 0).ToString()));
            urls.Add(new KeyValuePair<string, string>("Cheapest first", vehicles + "?" + Encode(cheap)));

            var queries = new List<string>();
            foreach (var make in Settings.Makes(s))
            {
                var models = Settings.ModelsFor(s, make);
                // Ticked chassis codes and engine variants get their own searches first - they find exactly those cars.
                var specific = new List<string>();
                foreach (var key in new[] { "chassis", "variants" })
                {
                    object v; if (!s.TryGetValue(key, out v)) continue;
                    object list; if (!Json.Obj(v).TryGetValue(make, out list)) continue;
                    foreach (var code in Json.Strings(list))
                    {
                        // short or generic names read better with the model: "Golf Mk5", "Golf GTI", "Astra H"
                        var owner = App.Deals == null ? null : ModelFor(make, code, key, models);
                        bool generic = code.Length <= 3 || code.StartsWith("Mk", StringComparison.OrdinalIgnoreCase) || code.Contains(" ")
                                       || !Regex.IsMatch(code, @"\d");
                        specific.Add(make + " " + (generic && owner != null ? owner + " " : "") + code);
                    }
                }
                queries.AddRange(specific.Distinct());
                if (models.Count > 0) queries.AddRange(models.Select(m => make + " " + m));
                else if (specific.Count == 0) queries.Add(make);
            }
            int max = Settings.Int(s, "max_keyword_searches") ?? 8;
            foreach (var term in queries.Take(max))
            {
                var p = new List<KeyValuePair<string, string>>(q)
                {
                    new KeyValuePair<string, string>("query", term),
                    new KeyValuePair<string, string>("categoryID", VehiclesCategoryId),
                };
                urls.Add(new KeyValuePair<string, string>(term, basePath + "/search?" + Encode(p)));
            }
            return urls;
        }

        static string ModelFor(string make, string code, string key, List<string> preferred)
        {
            var d = App.Deals;
            IEnumerable<string> owners = key == "chassis"
                ? (d.Chassis.ContainsKey(make) ? d.Chassis[make].Where(kv => kv.Value.Any(g => g.code == code)).Select(kv => kv.Key) : new string[0])
                : (d.VariantNames.ContainsKey(make) ? d.VariantNames[make].Where(kv => kv.Value.Contains(code)).Select(kv => kv.Key) : new string[0]);
            var list = owners.ToList();
            return list.FirstOrDefault(preferred.Contains) ?? list.FirstOrDefault();
        }

        static string Encode(IEnumerable<KeyValuePair<string, string>> q)
        {
            return string.Join("&", q.Select(kv => kv.Key + "=" + Uri.EscapeDataString(kv.Value)));
        }

        static int ToMiles(Match m)
        {
            double n = double.Parse(m.Groups[1].Value.Replace(",", ""), CultureInfo.InvariantCulture);
            if (m.Groups[2].Success && m.Groups[2].Value != "") n *= 1000;
            if (m.Groups[3].Value.ToLowerInvariant() == "km") n /= MilesToKm;
            return (int)n;
        }

        /// <summary>A Marketplace card's text is usually: price / title / location / mileage.</summary>
        public static Card ParseCard(string text)
        {
            var c = new Card();
            var lines = (text ?? "").Split('\n').Select(l => l.Trim()).Where(l => l != "").ToList();
            var rest = new List<string>();
            foreach (var l in lines)
            {
                var prices = PriceRe.Matches(l);
                if (prices.Count > 0 && c.price == null && l.StartsWith("£"))
                {
                    c.price = int.Parse(prices[0].Groups[1].Value.Replace(",", ""));
                    if (prices.Count > 1) c.old_price = int.Parse(prices[1].Groups[1].Value.Replace(",", ""));
                    continue;
                }
                if (l.ToLowerInvariant() == "free" && c.price == null) { c.price = 0; continue; }
                var low = l.ToLowerInvariant();
                if (c.mileage == null && l.Length < 30 && (low.Contains("mile") || low.Contains("km") || low.EndsWith(" mi")))
                {
                    var m = MilesRe.Match(l);
                    if (m.Success) { c.mileage = ToMiles(m); continue; }
                }
                rest.Add(l);
            }
            rest = rest.Where(r => r.ToLowerInvariant() != "sponsored" && r.ToLowerInvariant() != "just listed"
                                   && r.ToLowerInvariant() != "new listing").ToList();
            if (rest.Count > 0) c.title = rest[0];
            if (rest.Count > 1) c.location = rest[1];
            return c;
        }

        static string Between(string t, string start, string[] stops)
        {
            int i = t.IndexOf(start, StringComparison.Ordinal);
            if (i < 0) return "";
            i += start.Length;
            var ends = stops.Select(s => t.IndexOf(s, i, StringComparison.Ordinal)).Where(e => e > 0).ToList();
            if (ends.Count > 0) return t.Substring(i, ends.Min() - i);
            return t.Substring(i, Math.Min(4000, t.Length - i));
        }

        /// <summary>Pull the description and 'About this vehicle' facts out of an item page.</summary>
        public static Detail ParseDetail(string text)
        {
            var t = text ?? "";
            var d = new Detail();
            var stops = new[] { "Location is approximate", "Seller information", "Seller details", "Today's picks",
                                "See translation", "Send seller a message", "Related listings" };
            d.description = Between(t, "Seller's description", stops).Replace("See less", "").Trim();
            var about = Between(t, "About this vehicle", new[] { "Seller's description" }.Concat(stops).ToArray());
            d.about = about.Split('\n').Select(l => l.Trim()).Where(l => l != "").Take(20).ToList();
            foreach (var l in d.about)
            {
                var low = l.ToLowerInvariant();
                if (low.Contains("transmission"))
                    d.transmission = low.Contains("auto") ? "automatic" : low.Contains("manual") ? "manual" : null;
                if (low.Contains("fuel type")) d.fuel = l.Split(':').Last().Trim().ToLowerInvariant();
                if (low.Contains("owner"))
                {
                    var n = Regex.Match(l, @"(\d+)");
                    if (n.Success) d.owners = int.Parse(n.Groups[1].Value);
                }
                if (low.StartsWith("driven"))
                {
                    var m = MilesRe.Match(l);
                    if (m.Success) d.mileage = ToMiles(m);
                }
            }
            var lm = Regex.Match(t, @"Listed (.{1,40}?) ago");
            if (lm.Success)
            {
                d.listed = lm.Groups[1].Value + " ago";
                d.listed_ago_sec = ParseAgo(lm.Groups[1].Value);
            }

            // Price and Sold/Pending labels sit near the top of the item page.
            var top = t.Split('\n').Select(l => l.Trim()).Where(l => l != "").Take(25).ToList();
            foreach (var l in top)
            {
                if (d.price == null && l.StartsWith("£"))
                {
                    var pm = PriceRe.Match(l);
                    if (pm.Success) d.price = int.Parse(pm.Groups[1].Value.Replace(",", ""));
                }
                var low = l.ToLowerInvariant();
                if (low == "sold" || low.StartsWith("sold ·") || low.StartsWith("sold·")) d.status = "sold";
                else if ((low == "pending" || low.StartsWith("pending ·")) && d.status == null) d.status = "pending";
            }
            var tl = t.ToLowerInvariant();
            if (tl.Contains("isn't available anymore") || tl.Contains("no longer available") || tl.Contains("this listing has been removed"))
                d.status = "sold";
            if (d.status == null && (d.description != "" || d.about.Count > 0 || d.listed != null)) d.status = "available";
            return d;
        }

        /// <summary>"3 weeks", "over a week", "an hour", "2 days" -> seconds.</summary>
        public static double? ParseAgo(string s)
        {
            var t = (s ?? "").ToLowerInvariant().Replace("over ", "").Replace("about ", "").Replace("almost ", "").Trim();
            var m = Regex.Match(t, @"^(a|an|\d+)\s*(second|minute|min|hour|day|week|month|year)s?\b");
            if (!m.Success) return null;
            double n = (m.Groups[1].Value == "a" || m.Groups[1].Value == "an") ? 1 : double.Parse(m.Groups[1].Value);
            switch (m.Groups[2].Value)
            {
                case "second": return n;
                case "minute": case "min": return n * 60;
                case "hour": return n * 3600;
                case "day": return n * 86400;
                case "week": return n * 7 * 86400;
                case "month": return n * 30 * 86400;
                default: return n * 365 * 86400;
            }
        }

        public static int? ParseYear(string title)
        {
            var m = Regex.Match(title ?? "", @"\b(19[6-9]\d|20[0-3]\d)\b");
            return m.Success ? (int?)int.Parse(m.Groups[1].Value) : null;
        }
    }
}
