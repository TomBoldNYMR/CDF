using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace CarDealFinder
{
    /// <summary>Answers the dashboard's requests. No network server: requests arrive through Edge (see UiWindow).</summary>
    public static class Api
    {
        class Req { public string Method, Path; public Dictionary<string, string> Query = new Dictionary<string, string>(); public Dictionary<string, object> BodyDict; }

        public static string Handle(string method, string target, Dictionary<string, object> body)
        {
            var r = new Req { Method = (method ?? "GET").ToUpperInvariant(), BodyDict = body ?? new Dictionary<string, object>() };
            int qi = target.IndexOf('?');
            r.Path = qi >= 0 ? target.Substring(0, qi) : target;
            if (qi >= 0)
                foreach (var part in target.Substring(qi + 1).Split('&'))
                {
                    var kv = part.Split(new[] { '=' }, 2);
                    if (kv[0] != "") r.Query[Uri.UnescapeDataString(kv[0])] = kv.Length > 1 ? Uri.UnescapeDataString(kv[1]) : "";
                }
            string type; int status;
            return Encoding.UTF8.GetString(Route(r, out type, out status));
        }

        static byte[] J(object o) { return Encoding.UTF8.GetBytes(Json.Write(o)); }

        static Dictionary<string, object> BodyObj(Req r) { return r.BodyDict; }

        static byte[] Route(Req r, out string type, out int status)
        {
            type = "application/json; charset=utf-8"; status = 200;
            var w = App.Worker;
            string key = r.Method + " " + r.Path;
            switch (key)
            {
                case "GET /api/meta":
                    var makes = App.Deals.Makes.ToDictionary(kv => kv.Key, kv => (object)kv.Value);
                    return J(new Dictionary<string, object> {
                        {"makes", makes}, {"faults", App.Deals.FaultsRaw}, {"settings", Settings.Load()}, {"demo", w.Demo},
                        {"version", AppInfo.Version}, {"variants", App.Deals.VariantsRaw} });
                case "POST /api/settings":
                {
                    var patch = BodyObj(r);
                    var saved = Settings.Update(patch);
                    if (patch.ContainsKey("refresh_minutes") || patch.ContainsKey("active_from") || patch.ContainsKey("active_to") ||
                        patch.ContainsKey("browsing_style")) w.Reschedule();
                    if (patch.ContainsKey("top_picks") || patch.ContainsKey("view"))
                        System.Threading.ThreadPool.QueueUserWorkItem(_ => { try { w.UpdateTopPicks(); } catch { } });
                    return J(new Dictionary<string, object> { {"ok", true}, {"settings", saved} });
                }
                case "GET /api/listings":
                {
                    var s = Settings.Load();
                    int days = 14;
                    string d;
                    if (r.Query.TryGetValue("days", out d)) int.TryParse(d, out days);
                    // Saved cars always come along (for the Saved tab), even if your make/model/price filters
                    // no longer match them; everything else must match the search filters.
                    var recent = App.Store.All(days);
                    var rows = recent.Where(l => l.starred || Deals.PassesSearchFilters(l, s)).ToList();
                    // "Why not more?" - what each filter is leaving out, for the cars Facebook gave us.
                    var leftOut = new Dictionary<string, object>();
                    foreach (var l in recent)
                    {
                        var why = Deals.FilterReason(l, s);
                        if (why == null || why == "other_make") continue;
                        leftOut[why] = (leftOut.ContainsKey(why) ? (int)leftOut[why] : 0) + 1;
                    }
                    var examples = new Dictionary<string, object>();
                    foreach (var grp in recent.Select(l => new { l, why = Deals.FilterReason(l, s) })
                                              .Where(x => x.why == "other_model" || x.why == "other_chassis" || x.why == "other_engine")
                                              .GroupBy(x => x.why))
                        examples[grp.Key] = grp.Select(x => x.why == "other_model" ? x.l.model
                                                 : x.why == "other_chassis" ? string.Join("/", App.Deals.Identify(x.l).chassis)
                                                 : App.Deals.Identify(x.l).variant)
                                               .Where(x => !string.IsNullOrEmpty(x)).GroupBy(x => x).OrderByDescending(g => g.Count())
                                               .Take(4).Select(g => (object)g.Key).ToList();
                    var inSearch = new HashSet<string>(rows.Where(l => Deals.PassesSearchFilters(l, s)).Select(l => l.id));
                    var enriched = App.Deals.Enrich(rows);
                    var level = Settings.Str(s, "top_picks");
                    if (level == "") level = "balanced";
                    foreach (var e in enriched)
                    {
                        bool matchesSearch = inSearch.Contains(e["id"] as string);
                        e["matches_search"] = matchesSearch;
                        var why = matchesSearch && Deals.MatchesView(e, s) ? Deals.TopPickReasons(e, level) : null;
                        var l = App.Store.Get(e["id"] as string);
                        e["is_hot"] = why != null;
                        e["hot_reasons"] = why ?? new List<string>();
                        e["hot_since"] = l != null ? l.hot_since : null;
                        e["pick_dismissed"] = l != null && l.pick_dismissed;
                    }
                    // Live tracker lists everything the recent checks pulled in, not just full matches: the other
                    // cars come too (seen in the last 2 days), marked found_only with the reason they don't match.
                    double since = Time.Now() - 2 * 86400;
                    var others = recent.Where(l => !l.starred && l.last_seen >= since)
                                       .Select(l => new { l, why = Deals.FilterReason(l, s) })
                                       .Where(x => x.why != null).OrderByDescending(x => x.l.last_seen).Take(1500).ToList();
                    var whyById = others.ToDictionary(x => x.l.id, x => x.why);
                    var otherRows = App.Deals.Enrich(others.Select(x => x.l).ToList());   // own price pool, so E90s don't skew E46 prices
                    foreach (var e in otherRows)
                    {
                        var id = e["id"] as string;
                        e["matches_search"] = false; e["found_only"] = true; e["left_out_reason"] = whyById[id];
                        e["is_hot"] = false; e["hot_reasons"] = new List<string>(); e["hot_since"] = null; e["pick_dismissed"] = false;
                        var desc = e.ContainsKey("description") ? e["description"] as string : null;
                        if (desc != null && desc.Length > 400) e["description"] = desc.Substring(0, 400) + "…";
                    }
                    enriched.AddRange(otherRows);
                    return J(new Dictionary<string, object> { {"listings", enriched}, {"left_out", leftOut}, {"left_out_examples", examples} });
                }
                case "GET /api/status":
                {
                    var last = App.Store.LastRefresh();
                    object lastObj = null;
                    if (last != null)
                        lastObj = new Dictionary<string, object> { {"id", last.id}, {"started", last.started},
                            {"finished", last.finished}, {"found", last.found}, {"new", last.@new}, {"note", last.note} };
                    return J(new Dictionary<string, object> { {"state", w.State}, {"message", w.Message},
                        {"progress", w.Progress}, {"needs_login", w.NeedsLogin}, {"last", lastObj}, {"next_auto", w.NextAuto},
                        {"refresh_minutes", Worker.RefreshEveryMin}, {"now", Time.Now()}, {"data_version", w.DataVersion}, {"health", w.Health}, {"next_note", w.NextNote}, {"recheck_due", w.RecheckDue}, {"last_changes", w.LastChanges},
                        {"pages_today", PageBudget.Used}, {"page_cap", Human.For(Settings.Load()).DailyPageCap}, {"update", Updater.StatusObj()} });
                }
                case "POST /api/refresh":
                {
                    string f;
                    var reason = w.RequestRefresh(r.Query.TryGetValue("force", out f) && f == "1");
                    return J(new Dictionary<string, object> { {"queued", reason == null}, {"reason", reason} });
                }
                case "POST /api/login":
                    UiWindow.StartLogin();
                    return J(new Dictionary<string, object> { {"ok", true} });
                case "POST /api/login_done":
                    w.Enqueue("login_done");
                    return J(new Dictionary<string, object> { {"ok", true} });
                case "POST /api/notify":
                {
                    var d = BodyObj(r);
                    object t, b;
                    d.TryGetValue("title", out t); d.TryGetValue("body", out b);
                    App.Notify(t as string ?? "Car Deal Finder", b as string ?? "");
                    return J(new Dictionary<string, object> { {"ok", true} });
                }
                case "POST /api/mark":
                {
                    var d = BodyObj(r);
                    object id, field, value;
                    if (d.TryGetValue("id", out id) && d.TryGetValue("field", out field) && d.TryGetValue("value", out value))
                        App.Store.Mark(id as string, field as string, Json.Dbl(value) != 0 || (value is bool && (bool)value));
                    return J(new Dictionary<string, object> { {"ok", true} });
                }
                case "POST /api/update/check":
                    Updater.Check(false);
                    return J(Updater.StatusObj());
                case "POST /api/update/install":
                    System.Threading.ThreadPool.QueueUserWorkItem(_ => Updater.Install());
                    return J(new Dictionary<string, object> { {"ok", true} });
                case "POST /api/diagnose":
                {
                    if (w.State == "running" || w.State == "login")
                        return J(new Dictionary<string, object> { {"queued", false}, {"reason", "A check is running - try again when it finishes."} });
                    w.Enqueue("diagnose");
                    return J(new Dictionary<string, object> { {"queued", true} });
                }
                case "POST /api/open_data_folder":
                    App.OpenDataFolder();
                    return J(new Dictionary<string, object> { {"ok", true} });
            }
            status = 404;
            return J(new Dictionary<string, object> { {"error", "not found"} });
        }
    }
}
