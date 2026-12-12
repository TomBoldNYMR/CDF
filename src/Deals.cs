using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace CarDealFinder
{
    /// <summary>Make/model detection, typical prices, keyword and fault matching.</summary>
    public class Deals
    {
        public const int AvgMilesPerYear = 7500;   // UK average is roughly 7-8k

        public Dictionary<string, List<string>> Makes = new Dictionary<string, List<string>>();
        public object FaultsRaw;
        public Dictionary<string, List<string>> General, Good;
        public Dictionary<string, Dictionary<string, List<string>>> ByMake = new Dictionary<string, Dictionary<string, List<string>>>();
        readonly List<KeyValuePair<string, string>> makePatterns = new List<KeyValuePair<string, string>>();

        static readonly Dictionary<string, string> Aliases = new Dictionary<string, string>
        {
            {"vw","Volkswagen"}, {"volkswagon","Volkswagen"}, {"merc","Mercedes-Benz"}, {"mercedes","Mercedes-Benz"},
            {"mercedes benz","Mercedes-Benz"}, {"landrover","Land Rover"}, {"range rover","Land Rover"},
            {"citroën","Citroen"}, {"škoda","Skoda"}, {"alfa","Alfa Romeo"}, {"chevy","Chevrolet"}, {"mini cooper","Mini"},
        };

        static readonly Regex FixedAfter = new Regex(@"^\W{0,3}(\w+\W+){0,3}?(done|changed|replaced|renewed|fixed|recently|kit fitted|receipts|just been|has been|was done|new)\b");
        static readonly Regex FixedBefore = new Regex(@"\b(new|no|recent|replaced|fresh|brand new|not|never)\W+(\w+\W+){0,1}$");

        public class Gen { public string code; public int from, to; }
        public class VariantInfo
        {
            public List<string> chassis = new List<string>(); public bool chassisFromYear;
            public List<string> variants = new List<string>();      // everything it mentions: "1.6 CDTi", "SRi", "Sports Tourer"
            public string variant;                                    // the main one (an engine if there is one)
        }

        public Dictionary<string, Dictionary<string, List<Gen>>> Chassis = new Dictionary<string, Dictionary<string, List<Gen>>>();
        public Dictionary<string, Dictionary<string, List<string>>> VariantNames = new Dictionary<string, Dictionary<string, List<string>>>();
        public object VariantsRaw;
        readonly System.Collections.Concurrent.ConcurrentDictionary<string, KeyValuePair<string, VariantInfo>> idCache =
            new System.Collections.Concurrent.ConcurrentDictionary<string, KeyValuePair<string, VariantInfo>>();

        void LoadVariants(string path)
        {
            if (!File.Exists(path)) return;
            VariantsRaw = Json.Read(File.ReadAllText(path));
            foreach (var mk in Json.Obj(VariantsRaw))
            {
                if (mk.Key.StartsWith("_")) continue;
                var m = Json.Obj(mk.Value);
                var ch = new Dictionary<string, List<Gen>>();
                if (m.ContainsKey("chassis"))
                    foreach (var model in Json.Obj(m["chassis"]))
                        ch[model.Key] = Json.Arr(model.Value).Select(g => { var a = Json.Arr(g); return new Gen {
                            code = a[0].ToString(), from = Json.Int(a[1]) ?? 0, to = Json.Int(a[2]) ?? 9999 }; }).ToList();
                Chassis[mk.Key] = ch;
                var vn = new Dictionary<string, List<string>>();
                if (m.ContainsKey("variants"))
                    foreach (var model in Json.Obj(m["variants"])) vn[model.Key] = Json.Strings(model.Value);
                VariantNames[mk.Key] = vn;
            }
        }

        /// <summary>Regex for a name as people type it: "320Cd" also matches "320cd", "320 CD"; "1.9 TDI" matches "1.9tdi".</summary>
        static string Flex(string name)
        {
            var parts = name.ToLowerInvariant().Split(new[] { ' ', '-' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(t => Regex.Replace(Regex.Escape(t), @"(?<=[0-9])(?=[a-z])|(?<=[a-z])(?=[0-9])", @"\s?"));
            return string.Join(@"[\s\-]*", parts);
        }

        static bool NeedsModelNextToIt(string code)
        {
            // Plain numbers ("993", "90", "313") and very short codes ("H", "R", "GT") are only trusted next to the model name.
            return code.Length <= 2;
        }

        static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Regex> rxCache =
            new System.Collections.Concurrent.ConcurrentDictionary<string, Regex>();
        static bool Rx(string text, string pattern)
        {
            return rxCache.GetOrAdd(pattern, p => new Regex(p, RegexOptions.Compiled | RegexOptions.CultureInvariant)).IsMatch(text);
        }

        static bool Found(string text, string name, string model)
        {
            string core;
            var mk = Regex.Match(name, @"^Mk(\d+)$", RegexOptions.IgnoreCase);
            if (mk.Success) core = @"(?:mk|mark)\s?" + mk.Groups[1].Value;
            else core = Flex(name);
            if (NeedsModelNextToIt(name) || mk.Success && model != null)
            {
                if (model == null) return false;
                var mm = Flex(model) + @"(?:\W{1,3}[a-z]{1,2})?";   // allow one short word between: "astra h 1.6"
                if (mk.Success)   // "Mk5 Golf", "Golf Mk5", "golf mk 5"
                    return Rx(text, @"(?<![a-z0-9])(?:" + mm + @"\W{0,3}" + core + "|" + core + @"\W{0,3}" + mm + @")(?![a-z0-9])")
                        || Rx(text, @"(?<![a-z0-9])" + core + @"(?![a-z0-9])");
                return Rx(text, @"(?<![a-z0-9])(?:" + mm + @"\W{0,3}" + core + "|" + core + @"\W{1,3}" + mm + @")(?![a-z0-9])");
            }
            if (Regex.IsMatch(name, @"^[\d.\/]+$"))   // numbers: not a price, mileage, engine size in cc or power
                return Rx(text, @"(?<![£$a-z0-9.,])" + core + @"(?![a-z0-9]|,\d|\s?(?:k\b|miles|mi\b|cc|bhp|hp|ps|reg|owners?|mpg|km))");
            return Rx(text, @"(?<![a-z0-9])" + core + @"(?![a-z0-9])");
        }

        static string BmwVariant(string text)
        {
            var m = Regex.Match(text, @"(?<![a-z0-9])([1-8]\d{2})\s?(cd|ci|tds|td|ti|is|si|d|i|e)(?![a-z0-9])");
            if (!m.Success) return null;
            var suf = m.Groups[2].Value;
            suf = suf == "ci" ? "Ci" : suf == "cd" ? "Cd" : suf;
            return m.Groups[1].Value + suf;
        }

        static string MercVariant(string text)
        {
            var m = Regex.Match(text, @"(?<![a-z0-9])(clk|slk|cls|ml|gl|a|b|c|e|s)\s?(\d{3})(?![a-z0-9])");
            return m.Success ? m.Groups[1].Value.ToUpperInvariant() + m.Groups[2].Value : null;
        }

        /// <summary>
        /// Which chassis (E46, Mk5, W204...) and engine variant (320Cd, GTI, C220...) a listing is. Uses what the
        /// seller wrote first; otherwise works the chassis out from the model and year.
        /// </summary>
        public VariantInfo Identify(Listing l)
        {
            var key = (l.title ?? "") + "|" + (l.description ?? "").Length + "|" + l.year + "|" + l.model;
            KeyValuePair<string, VariantInfo> hit;
            if (l.id != null && idCache.TryGetValue(l.id, out hit) && hit.Key == key) return hit.Value;
            var v = Identify(l.make, l.model, l.year, l.title, l.description);
            if (l.id != null) idCache[l.id] = new KeyValuePair<string, VariantInfo>(key, v);
            return v;
        }

        public VariantInfo Identify(string make, string model, int? year, string title, string description)
        {
            var r = new VariantInfo();
            if (make == null) return r;
            var t = Regex.Replace((title ?? "").ToLowerInvariant(), @"\s+", " ");
            var all = t + " \n " + Regex.Replace((description ?? "").ToLowerInvariant(), @"\s+", " ");
            Dictionary<string, List<Gen>> gens;
            if (Chassis.TryGetValue(make, out gens))
            {
                var models = model != null && gens.ContainsKey(model) ? new[] { model } : gens.Keys.ToArray();
                foreach (var text in new[] { t, all })
                {
                    foreach (var md in models)
                        foreach (var g in gens[md])
                            if (!r.chassis.Contains(g.code) && Found(text, g.code, md)) r.chassis.Add(g.code);
                    if (r.chassis.Count > 0) break;
                }
                if (r.chassis.Count == 0 && model != null && year.HasValue && gens.ContainsKey(model))
                {
                    r.chassis = gens[model].Where(g => year >= g.from && year <= g.to).Select(g => g.code).ToList();
                    r.chassisFromYear = r.chassis.Count > 0;
                }
            }
            Dictionary<string, List<string>> names;
            var candidates = new List<KeyValuePair<string, string>>();   // name, model it belongs to
            if (VariantNames.TryGetValue(make, out names))
                foreach (var md in (model != null && names.ContainsKey(model) ? new[] { model } : names.Keys.ToArray()))
                    foreach (var n in names[md]) candidates.Add(new KeyValuePair<string, string>(n, md));
            // Collect every variant mentioned (title and description), in the list's own order (engines first).
            var order = candidates.Select((c, i) => new { c, i }).ToDictionary(x => x.c.Key + "|" + x.c.Value, x => x.i);
            var hits = new List<KeyValuePair<string, string>>();
            foreach (var c in candidates)
                if (!hits.Any(h => h.Key.Equals(c.Key, StringComparison.OrdinalIgnoreCase)) && Found(all, c.Key, c.Value)) hits.Add(c);
            // drop ones that are only part of a longer match ("Cooper" inside "Cooper S", "1.6" inside "1.6 TDI")
            var hitNames = hits.Select(h => h.Key).ToList();
            r.variants = hitNames.Where(n => !hitNames.Any(m => m.Length > n.Length &&
                              Regex.IsMatch(m.ToLowerInvariant(), @"(?<![a-z0-9.])" + Regex.Escape(n.ToLowerInvariant()) + @"(?![a-z0-9])")))
                              .OrderBy(n => order[n + "|" + hits.First(h => h.Key == n).Value]).Take(5).ToList();
            if (make == "BMW") { var bv = BmwVariant(t) ?? BmwVariant(all); if (bv != null && !r.variants.Any(x => x.Equals(bv, StringComparison.OrdinalIgnoreCase))) r.variants.Insert(0, bv); }
            if (make == "Mercedes-Benz") { var mv = MercVariant(t) ?? MercVariant(all); if (mv != null && !r.variants.Any(x => x.Equals(mv, StringComparison.OrdinalIgnoreCase))) r.variants.Insert(0, mv); }
            // the main one: an engine/model code (has a digit) mentioned in the title, else any with a digit, else the first
            r.variant = r.variants.FirstOrDefault(v => Regex.IsMatch(v, @"\d") && Found(t, v, model))
                        ?? r.variants.FirstOrDefault(v => Regex.IsMatch(v, @"\d")) ?? r.variants.FirstOrDefault();
            return r;
        }

        public Deals(string dataDir)
        {
            LoadVariants(Path.Combine(dataDir, "variants.json"));
            foreach (var kv in Json.Obj(Json.Read(File.ReadAllText(Path.Combine(dataDir, "makes_models.json")))))
                Makes[kv.Key] = Json.Strings(kv.Value);
            FaultsRaw = Json.Read(File.ReadAllText(Path.Combine(dataDir, "faults.json")));
            var f = Json.Obj(FaultsRaw);
            General = Groups(f.ContainsKey("general") ? f["general"] : null);
            Good = Groups(f.ContainsKey("good_keywords") ? f["good_keywords"] : null);
            if (f.ContainsKey("by_make"))
                foreach (var kv in Json.Obj(f["by_make"])) ByMake[kv.Key] = Groups(kv.Value);

            foreach (var m in Makes.Keys) makePatterns.Add(new KeyValuePair<string, string>(m.ToLowerInvariant(), m));
            foreach (var a in Aliases) makePatterns.Add(a);
            makePatterns.Sort((x, y) => y.Key.Length.CompareTo(x.Key.Length));
        }

        static Dictionary<string, List<string>> Groups(object o)
        {
            var r = new Dictionary<string, List<string>>();
            foreach (var kv in Json.Obj(o)) r[kv.Key] = Json.Strings(kv.Value).Select(s => s.ToLowerInvariant()).ToList();
            return r;
        }

        static bool HasWord(string text, string word)
        {
            return Regex.IsMatch(text, @"(?<![a-z0-9])" + Regex.Escape(word) + @"(?![a-z0-9])");
        }

        public void DetectMakeModel(string title, out string make, out string model)
        {
            make = null; model = null;
            var t = " " + Regex.Replace((title ?? "").ToLowerInvariant(), @"[^a-z0-9.+\-ëš ]", " ") + " ";
            // The make named first wins ("Seat Leon Cupra" is a Seat; "Mini Cooper" isn't a Cooper).
            int best = int.MaxValue;
            foreach (var p in makePatterns)
            {
                if (!HasWord(t, p.Key)) continue;
                int at = Regex.Match(t, @"(?<![a-z0-9])" + Regex.Escape(p.Key) + @"(?![a-z0-9])").Index;
                if (at < best) { best = at; make = p.Value; }
            }
            if (make == null) return;
            foreach (var m in Makes[make].OrderByDescending(x => x.Length))
                if (HasWord(t, m.ToLowerInvariant())) { model = m; return; }
            if (make == "BMW")
            {
                var bm = Regex.Match(t, @"\b([1-8])\d\d(?:cd|ci|tds|td|ti|is|si|d|i|x|e)?\b");
                if (bm.Success) { model = bm.Groups[1].Value + " Series"; return; }
            }
            else if (make == "Mercedes-Benz")
            {
                var mm = Regex.Match(t, @"\b([abcegs])\s?\d{3}\b");
                if (mm.Success) { model = mm.Groups[1].Value.ToUpperInvariant() + "-Class"; return; }
            }
            model = ModelFromChassis(make, t);
        }

        /// <summary>
        /// "BMW E46 coupe", "VW Mk5 GTI"? Work the model out from a chassis code in the title. Only codes of 3+
        /// characters with a digit (E46, W204, 8P, not "Mk5" on its own, which every model has). If several models
        /// share it (E46 = 3 Series and M3) the everyday one wins: the one with the most engines listed.
        /// </summary>
        string ModelFromChassis(string make, string lowTitle)
        {
            Dictionary<string, List<Gen>> ch;
            if (!Chassis.TryGetValue(make, out ch)) return null;
            Dictionary<string, List<string>> vn; VariantNames.TryGetValue(make, out vn);
            string best = null; int bestN = -1;
            foreach (var m in ch)
                foreach (var g in m.Value)
                {
                    var code = (g.code ?? "").ToLowerInvariant();
                    if (code.Length < 3 || !Regex.IsMatch(code, @"\d") || code.StartsWith("mk") || code.Contains(" ")) continue;
                    if (!Regex.IsMatch(lowTitle, @"(?<![a-z0-9])" + Regex.Escape(code) + @"(?![a-z0-9])")) continue;
                    List<string> vl; int n = vn != null && vn.TryGetValue(m.Key, out vl) ? vl.Count : 0;
                    if (n > bestN) { best = m.Key; bestN = n; }
                }
            return best;
        }

        /// <summary>Which keyword groups appear in the text. For faults, skips "cambelt done", "new clutch", "no rust".</summary>
        public static List<string> KeywordHits(string text, Dictionary<string, List<string>> groups, bool skipFixed)
        {
            var low = (text ?? "").ToLowerInvariant();
            var hits = new List<string>();
            foreach (var g in groups)
            {
                bool found = false;
                foreach (var k in g.Value)
                {
                    foreach (Match m in Regex.Matches(low, @"(?<![a-z])" + Regex.Escape(k) + @"(?![a-z])"))
                    {
                        if (skipFixed)
                        {
                            var after = low.Substring(m.Index + m.Length, Math.Min(30, low.Length - m.Index - m.Length));
                            int bs = Math.Max(0, m.Index - 20);
                            var before = low.Substring(bs, m.Index - bs);
                            if (FixedAfter.IsMatch(after) || FixedBefore.IsMatch(before)) continue;
                        }
                        found = true; break;
                    }
                    if (found) break;
                }
                if (found) hits.Add(g.Key);
            }
            return hits;
        }

        static Dictionary<string, object> View(Dictionary<string, object> s)
        {
            object v; return s.TryGetValue("view", out v) ? Json.Obj(v) : new Dictionary<string, object>();
        }

        static bool VBool(Dictionary<string, object> v, string k, bool fallback)
        {
            object o; if (!v.TryGetValue(k, out o) || o == null) return fallback;
            return o is bool ? (bool)o : o.ToString().ToLowerInvariant() == "true";
        }

        static List<string> VList(Dictionary<string, object> v, string k)
        {
            object o; return v.TryGetValue(k, out o) ? Json.Strings(o) : new List<string>();
        }

        static bool Has(Dictionary<string, object> r, string k) { object o; return r.TryGetValue(k, out o) && o is bool && (bool)o; }
        static double Num(Dictionary<string, object> r, string k, double fallback = 0) { object o; return r.TryGetValue(k, out o) && o != null ? Json.Dbl(o, fallback) : fallback; }
        static List<string> Strs(Dictionary<string, object> r, string k) { object o; return r.TryGetValue(k, out o) ? Json.Strings(o) : new List<string>(); }

        /// <summary>Same rules as the dashboard's deal and fault filters (kept in settings.view).</summary>
        public static bool MatchesView(Dictionary<string, object> r, Dictionary<string, object> s)
        {
            var v = View(s);
            var tr = Settings.Str(s, "transmission"); var fuel = Settings.Str(s, "fuel");
            var rt = r["transmission"] as string; var rf = r["fuel"] as string;
            if (tr != "" && tr != "any" && rt != null && rt != tr) return false;
            if (fuel != "" && fuel != "any" && rf != null && !rf.Contains(fuel)) return false;
            if (VBool(v, "hideSuspect", true) && Has(r, "suspect_price")) return false;
            var status = r["status"] as string;
            if (VBool(v, "hideSold", true) && (status == "sold" || status == "pending")) return false;
            int? minBelow = Json.Int(v.ContainsKey("minBelow") ? v["minBelow"] : null);
            if (minBelow.HasValue && minBelow > 0 && !(r["pct_below"] != null && Num(r, "pct_below") >= minBelow.Value)) return false;
            int? minDays = Json.Int(v.ContainsKey("minDays") ? v["minDays"] : null);
            if (minDays.HasValue && minDays > 0 && Num(r, "days_listed") < minDays.Value) return false;
            if (VBool(v, "lowMilesOnly", false) && !Has(r, "low_mileage")) return false;
            if (VBool(v, "priceDropOnly", false) && !Has(r, "price_drop")) return false;
            var goodKw = VList(v, "goodKw");
            var good = Strs(r, "good_keywords");
            if (goodKw.Count > 0 && !goodKw.Any(good.Contains)) return false;
            var faults = Strs(r, "faults");
            var mode = v.ContainsKey("faultMode") ? v["faultMode"] as string : "ignore";
            var wanted = VList(v, "faults");
            if (mode == "only")
            {
                if (wanted.Count == 0) { if (faults.Count == 0) return false; }
                else if (!wanted.Any(faults.Contains)) return false;
            }
            if (mode == "hide" && faults.Count > 0) return false;
            return true;
        }

        /// <summary>
        /// Is this an exceptional deal worth pinning as a Top pick? Returns the reasons, or null.
        /// Needs a reliable typical price (enough similar cars seen) so it doesn't cry wolf.
        /// </summary>
        public static List<string> TopPickReasons(Dictionary<string, object> r, string level)
        {
            if (level == "off") return null;
            if ((r["status"] as string ?? "available") != "available" || Has(r, "suspect_price")) return null;
            double below = r["pct_below"] != null ? Num(r, "pct_below") : double.NaN;
            int comps = (int)Num(r, "comparables");
            double days = Num(r, "days_listed");
            int cuts = (int)Num(r, "price_cuts");
            bool lowMiles = Has(r, "low_mileage");
            bool quick = Strs(r, "good_keywords").Contains("Quick sale");
            if (double.IsNaN(below) || comps < 4) return null;

            bool hot;
            switch (level)
            {
                case "strict":
                    hot = below >= 25 && comps >= 6;
                    break;
                case "relaxed":
                    hot = below >= 12 || (below >= 5 && (days >= 14 || cuts > 0 || lowMiles));
                    break;
                default: // balanced
                    hot = below >= 18 || (below >= 10 && (days >= 14 || cuts > 0 || lowMiles || quick));
                    break;
            }
            if (!hot) return null;
            var why = new List<string> { Math.Round(below) + "% under typical (" + comps + " similar)" };
            if (lowMiles) why.Add("low miles for its age");
            if (days >= 14) why.Add("listed " + (days >= 60 ? Math.Floor(days / 30) + " months" : Math.Floor(days / 7) + " weeks"));
            if (cuts > 0) why.Add(cuts == 1 ? "price already cut" : cuts + " price cuts");
            if (quick) why.Add("seller wants a quick sale");
            return why;
        }

        /// <summary>Hard filters from the search settings (Facebook sometimes ignores its own).</summary>
        public static bool PassesSearchFilters(Listing r, Dictionary<string, object> s) { return PassesSearchFilters(r, s, false); }

        static List<string> PerMake(Dictionary<string, object> s, string key, string make)
        {
            object v; if (make == null || !s.TryGetValue(key, out v)) return new List<string>();
            object m; return Json.Obj(v).TryGetValue(make, out m) ? Json.Strings(m) : new List<string>();
        }

        /// <summary>
        /// lenient = also let through cars whose chassis/engine isn't known yet, so the app still opens their
        /// listing to find out (used when choosing what to read, not for what's shown).
        /// </summary>
        public static bool PassesSearchFilters(Listing r, Dictionary<string, object> s, bool lenient)
        {
            return FilterReason(r, s, lenient) == null;
        }

        /// <summary>Why a car is left out of your search (null = it's in). Used for the "why not more?" breakdown.</summary>
        public static string FilterReason(Listing r, Dictionary<string, object> s, bool lenient = false)
        {
            if (r.price.HasValue)
            {
                var mx = Settings.Int(s, "max_price"); var mn = Settings.Int(s, "min_price");
                if (mx.HasValue && mx > 0 && r.price > mx) return "price_high";
                if (mn.HasValue && mn > 0 && r.price < mn) return "price_low";
            }
            if (r.mileage.HasValue && r.mileage > 0)
            {
                var mx = Settings.Int(s, "max_mileage"); var mn = Settings.Int(s, "min_mileage");
                if (mx.HasValue && mx > 0 && r.mileage > mx) return "mileage";
                if (mn.HasValue && mn > 0 && r.mileage < mn) return "mileage";
            }
            if (r.year.HasValue)
            {
                var mn = Settings.Int(s, "min_year"); var mx = Settings.Int(s, "max_year");
                if (mn.HasValue && mn > 0 && r.year < mn) return "year";
                if (mx.HasValue && mx > 0 && r.year > mx) return "year";
            }
            var makes = Settings.Makes(s);
            if (makes.Count > 0)
            {
                if (r.make == null || !makes.Contains(r.make)) return "other_make";
                var models = Settings.ModelsFor(s, r.make);
                if (models.Count > 0 && r.model == null) return "model_unknown";
                if (models.Count > 0 && !models.Contains(r.model)) return "other_model";
            }
            var chCh = PerMake(s, "chassis", r.make);
            var chV = PerMake(s, "variants", r.make);
            if ((chCh.Count > 0 || chV.Count > 0) && App.Deals != null)
            {
                var vi = App.Deals.Identify(r);
                if (chCh.Count > 0)
                {
                    if (vi.chassis.Count == 0) { if (!lenient) return "chassis_unknown"; }
                    else if (!vi.chassis.Any(chCh.Contains)) return "other_chassis";
                }
                if (chV.Count > 0)
                {
                    if (vi.variants.Count == 0) { if (!lenient && !Settings.Bool(s, "include_unknown_variant", true)) return "engine_unknown"; }
                    else if (!chV.Any(x => vi.variants.Any(v => v.Equals(x, StringComparison.OrdinalIgnoreCase)))) return "other_engine";
                }
            }
            return null;
        }

        /// <summary>Adds typical price, % below, low-mileage flag, keywords and faults to each listing.</summary>
        public List<Dictionary<string, object>> Enrich(List<Listing> rows)
        {
            int yearNow = DateTime.Now.Year;
            var pool = new Dictionary<string, List<Listing>>();
            foreach (var r in rows)
                if (r.make != null && r.model != null && r.year.HasValue && r.price.HasValue && r.price >= 300)
                {
                    var key = r.make + "|" + r.model;
                    if (!pool.ContainsKey(key)) pool[key] = new List<Listing>();
                    pool[key].Add(r);
                }

            // Same engine variant compared with itself when there are enough examples (a 320Cd with other 320Cds).
            var vinfo = rows.ToDictionary(x => x.id, x => Identify(x));
            var poolV = new Dictionary<string, List<Listing>>();
            foreach (var r in rows)
                if (r.make != null && vinfo[r.id].variant != null && r.year.HasValue && r.price.HasValue && r.price >= 300)
                {
                    var key = r.make + "|" + vinfo[r.id].variant.ToLowerInvariant();
                    if (!poolV.ContainsKey(key)) poolV[key] = new List<Listing>();
                    poolV[key].Add(r);
                }
            var output = new List<Dictionary<string, object>>();
            foreach (var r in rows)
            {
                var vi = vinfo[r.id];
                string comparedWith = r.model;
                var text = (r.title ?? "") + "\n" + (r.description ?? "");
                int? typical = null; double? pctBelow = null; int comps = 0;
                if (r.make != null && r.model != null && r.year.HasValue && r.price.HasValue)
                {
                    List<Listing> group;
                    if (pool.TryGetValue(r.make + "|" + r.model, out group))
                    {
                        var prices = group.Where(o => Math.Abs(o.year.Value - r.year.Value) <= 1 && o.id != r.id)
                                          .Select(o => (double)o.price.Value).OrderBy(p => p).ToList();
                        comps = prices.Count;
                        if (prices.Count >= 4)
                        {
                            double med = prices.Count % 2 == 1 ? prices[prices.Count / 2]
                                       : (prices[prices.Count / 2 - 1] + prices[prices.Count / 2]) / 2;
                            typical = (int)med;
                            pctBelow = Math.Round((med - r.price.Value) / med * 100, 1);
                        }
                    }
                }
                List<Listing> vgroup;
                if (vi.variant != null && r.year.HasValue && r.price.HasValue &&
                    poolV.TryGetValue(r.make + "|" + vi.variant.ToLowerInvariant(), out vgroup))
                {
                    var vp = vgroup.Where(o => Math.Abs(o.year.Value - r.year.Value) <= 2 && o.id != r.id)
                                   .Select(o => (double)o.price.Value).OrderBy(p => p).ToList();
                    if (vp.Count >= 4)
                    {
                        double med = vp.Count % 2 == 1 ? vp[vp.Count / 2] : (vp[vp.Count / 2 - 1] + vp[vp.Count / 2]) / 2;
                        typical = (int)med; comps = vp.Count; comparedWith = vi.variant;
                        pctBelow = Math.Round((med - r.price.Value) / med * 100, 1);
                    }
                }
                bool lowMiles = false; int? milesPerYear = null;
                if (r.year.HasValue && r.mileage.HasValue && r.mileage > 0)
                {
                    int age = Math.Max(1, yearNow - r.year.Value);
                    milesPerYear = r.mileage.Value / age;
                    lowMiles = r.mileage.Value < 0.7 * age * AvgMilesPerYear;
                }
                var good = KeywordHits(text, Good, false);
                var faults = KeywordHits(text, General, true);
                Dictionary<string, List<string>> mk;
                if (r.make != null && ByMake.TryGetValue(r.make, out mk))
                    faults.AddRange(KeywordHits(text, mk, true).Select(n => r.make + ": " + n));
                bool suspect = r.price.HasValue && r.price < 300;
                bool drop = r.old_price.HasValue && r.price.HasValue && r.old_price > r.price;
                double score = 0;
                if (pctBelow.HasValue && pctBelow > 0) score += Math.Min(pctBelow.Value, 50);
                if (lowMiles) score += 10;
                if (drop) score += 5;
                score += 4 * good.Count;

                // ---- How long it's been for sale, price cuts, and a suggested opening offer ----
                double now = Time.Now();
                bool listedKnown = r.listed_at.HasValue;
                double since = r.listed_at ?? r.first_seen;
                double daysListed = Math.Max(0, (now - since) / 86400.0);
                var hist = r.price_history ?? new List<PricePoint>();
                int? firstPrice = hist.Count > 0 ? (int?)hist.Max(h => h.price) : null;
                if (r.old_price.HasValue && (!firstPrice.HasValue || r.old_price > firstPrice)) firstPrice = r.old_price;
                int totalDrop = firstPrice.HasValue && r.price.HasValue ? Math.Max(0, firstPrice.Value - r.price.Value) : 0;
                int cuts = 0;
                for (int i = 1; i < hist.Count; i++) if (hist[i].price < hist[i - 1].price) cuts++;
                if (r.old_price.HasValue && r.price.HasValue && r.old_price > r.price && cuts == 0) cuts = 1;
                bool quickSale = good.Contains("Quick sale");

                // Rough guide: the longer it's sat, the more room to haggle. Faults are leverage too.
                double disc = daysListed < 3 ? 3 : daysListed < 7 ? 6 : daysListed < 14 ? 10 : daysListed < 30 ? 14 : 18;
                if (cuts > 0) disc += 3;           // already cutting the price = motivated seller
                if (quickSale) disc += 3;
                if (faults.Count > 0) disc += 5;
                if (pctBelow.HasValue && pctBelow > 15) disc -= 5;   // already cheap, less room
                disc = Math.Max(2, Math.Min(30, disc));
                int? offer = null;
                if (r.price.HasValue && r.price >= 300)
                    offer = (int)(Math.Round(r.price.Value * (1 - disc / 100.0) / 50.0) * 50);
                double haggle = Math.Min(daysListed, 45) / 45.0 * 20 + (cuts > 0 ? 6 : 0) + (quickSale ? 4 : 0) + (faults.Count > 0 ? 3 : 0);

                output.Add(new Dictionary<string, object>
                {
                    {"id", r.id}, {"url", r.url}, {"title", r.title}, {"price", r.price}, {"old_price", r.old_price},
                    {"mileage", r.mileage}, {"year", r.year}, {"make", r.make}, {"model", r.model},
                    {"location", r.location}, {"img", r.img}, {"first_seen", r.first_seen}, {"last_seen", r.last_seen},
                    {"description", r.description}, {"about", r.about ?? new List<string>()}, {"listed", r.listed},
                    {"transmission", r.transmission}, {"fuel", r.fuel}, {"owners", r.owners},
                    {"hidden", r.hidden}, {"starred", r.starred},
                    {"typical_price", typical}, {"pct_below", pctBelow}, {"comparables", comps},
                    {"low_mileage", lowMiles}, {"miles_per_year", milesPerYear},
                    {"good_keywords", good}, {"faults", faults}, {"suspect_price", suspect}, {"price_drop", drop},
                    {"deal_score", Math.Round(score, 1)},
                    {"status", r.status ?? "available"}, {"listed_known", listedKnown}, {"listed_since", since},
                    {"days_listed", Math.Round(daysListed, 1)}, {"price_cuts", cuts}, {"total_drop", totalDrop},
                    {"first_price", firstPrice}, {"suggested_offer", offer}, {"offer_discount", Math.Round(disc)},
                    {"haggle_score", Math.Round(haggle, 1)}, {"overall_score", Math.Round(score + haggle, 1)},
                    {"last_checked", r.last_checked},
                    {"chassis", vi.chassis}, {"chassis_from_year", vi.chassisFromYear}, {"variant", vi.variant}, {"variants", vi.variants},
                    {"compared_with", comparedWith},
                });
            }
            return output;
        }
    }
}
