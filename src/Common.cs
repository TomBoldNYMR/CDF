using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Web.Script.Serialization;

namespace CarDealFinder
{
    /// <summary>JSON helpers built on the serializer that ships with .NET Framework.</summary>
    public static class Json
    {
        static readonly JavaScriptSerializer S = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 256 };
        public static string Write(object o) { return S.Serialize(o); }
        public static object Read(string s) { return S.DeserializeObject(s); }
        public static T Read<T>(string s) { return S.Deserialize<T>(s); }

        public static Dictionary<string, object> Obj(object o)
        {
            return o as Dictionary<string, object> ?? new Dictionary<string, object>();
        }

        public static List<object> Arr(object o)
        {
            var e = o as IEnumerable;
            if (e == null || o is string) return new List<object>();
            return e.Cast<object>().ToList();
        }

        public static List<string> Strings(object o)
        {
            return Arr(o).Where(x => x != null).Select(x => x.ToString()).ToList();
        }

        public static int? Int(object v)
        {
            if (v == null) return null;
            var s = v as string;
            if (s != null && s.Trim() == "") return null;
            try { return (int)Math.Round(Convert.ToDouble(v, CultureInfo.InvariantCulture)); }
            catch { return null; }
        }

        public static double Dbl(object v, double fallback = 0)
        {
            try { return v == null ? fallback : Convert.ToDouble(v, CultureInfo.InvariantCulture); }
            catch { return fallback; }
        }
    }

    public static class Time
    {
        static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        public static double Now() { return (DateTime.UtcNow - Epoch).TotalSeconds; }
    }

    public static class Res
    {
        static readonly Assembly Asm = typeof(Res).Assembly;

        public static Stream Open(string name)
        {
            var full = Asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith(name, StringComparison.OrdinalIgnoreCase));
            if (full == null) throw new FileNotFoundException("Missing embedded resource " + name);
            return Asm.GetManifestResourceStream(full);
        }

        public static byte[] Bytes(string name)
        {
            using (var s = Open(name)) using (var m = new MemoryStream()) { s.CopyTo(m); return m.ToArray(); }
        }

        public static string Text(string name)
        {
            using (var r = new StreamReader(Open(name))) return r.ReadToEnd();
        }

        /// <summary>Copy the keyword lists to the data folder once, so they can be edited.</summary>
        public static void ExtractDataFiles(string dataDir)
        {
            var dir = Path.Combine(dataDir, "data");
            Directory.CreateDirectory(dir);
            foreach (var f in new[] { "faults.json", "makes_models.json", "variants.json" })
            {
                var p = Path.Combine(dir, f);
                if (!File.Exists(p)) { File.WriteAllBytes(p, Bytes(f)); continue; }
                if (f != "variants.json") continue;
                // Newer built-in list of chassis codes and engines? Replace the old copy (kept as .bak).
                try
                {
                    int mine = Json.Int(Json.Obj(Json.Read(File.ReadAllText(p))).ContainsKey("_version") ? Json.Obj(Json.Read(File.ReadAllText(p)))["_version"] : null) ?? 1;
                    int bundled = Json.Int(Json.Obj(Json.Read(Text(f)))["_version"]) ?? 1;
                    if (bundled > mine)
                    {
                        File.Copy(p, p + ".bak", true);
                        File.WriteAllBytes(p, Bytes(f));
                        Log.Write("Updated the chassis/engine list to version " + bundled + " (old copy kept as variants.json.bak)");
                    }
                }
                catch (Exception e) { Log.Write("Couldn't check the chassis/engine list: " + e.Message); }
            }
        }
    }

    public static class SafeFile
    {
        /// <summary>
        /// Write a file so a power cut or crash can never leave it half-written: write a temporary copy,
        /// then swap it in, keeping the previous version as .bak.
        /// </summary>
        public static void Write(string path, string text)
        {
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, text);
            if (File.Exists(path))
            {
                try { File.Replace(tmp, path, path + ".bak", true); return; }
                catch (Exception) { /* fall back below (e.g. file systems without Replace) */ }
                try { File.Copy(path, path + ".bak", true); } catch { }
                File.Delete(path);
            }
            File.Move(tmp, path);
        }

        /// <summary>Read a file, falling back to its .bak if the main copy is missing or damaged.</summary>
        public static T Read<T>(string path, Func<string, T> parse, out bool fromBackup)
        {
            fromBackup = false;
            if (File.Exists(path))
            {
                try { return parse(File.ReadAllText(path)); }
                catch (Exception e) { Log.Write("Couldn't read " + Path.GetFileName(path) + " (" + e.Message + "), trying the backup"); }
            }
            if (File.Exists(path + ".bak"))
            {
                fromBackup = true;
                return parse(File.ReadAllText(path + ".bak"));
            }
            throw new FileNotFoundException(path);
        }
    }

    public static class Log
    {
        public static string FilePath;
        static readonly object Lk = new object();
        public static void Write(string msg)
        {
            var line = DateTime.Now.ToString("HH:mm:ss") + " " + msg;
            Console.WriteLine(line);
            if (FilePath == null) return;
            lock (Lk)
            {
                try
                {
                    var fi = new FileInfo(FilePath);
                    if (fi.Exists && fi.Length > 2000000) fi.Delete();
                    File.AppendAllText(FilePath, DateTime.Now.ToString("yyyy-MM-dd ") + line + Environment.NewLine);
                }
                catch { }
            }
        }
    }

    /// <summary>Settings live in settings.json as a plain dictionary shared with the dashboard.</summary>
    public static class Settings
    {
        public static string FilePath;
        static readonly object Lk = new object();

        public static Dictionary<string, object> Defaults()
        {
            return new Dictionary<string, object>
            {
                {"location", ""}, {"radius_miles", 500}, {"include_unknown_variant", true}, {"unknown_engine_v2", true},
                {"min_price", null}, {"max_price", 8000},
                {"min_mileage", null}, {"max_mileage", 120000},
                {"min_year", 2008}, {"max_year", null},
                {"makes", new List<string>()}, {"models", new Dictionary<string, object>()},
                {"transmission", "any"}, {"fuel", "any"},
                {"scrolls", 8}, {"detail_limit", 40}, {"max_keyword_searches", 8},
                {"headless", true}, {"refresh_minutes", 60}, {"recheck_limit", 10}, {"auto_update", true}, {"top_picks", "balanced"}, {"parallel_tabs", 3}, {"browsing_style", "balanced"}, {"active_from", "07:00"}, {"active_to", "23:30"},
            };
        }

        public static Dictionary<string, object> Load()
        {
            lock (Lk)
            {
                var s = Defaults();
                try
                {
                    if (File.Exists(FilePath) || File.Exists(FilePath + ".bak"))
                    {
                        bool bak;
                        var saved = SafeFile.Read(FilePath, t => Json.Obj(Json.Read(t)), out bak);
                        foreach (var kv in saved) s[kv.Key] = kv.Value;
                        // v1.8.1: cars that don't say their engine are now shown by default (badged "Engine not stated").
                        // Most Marketplace titles don't, so hiding them left only a handful of cars.
                        if (!saved.ContainsKey("unknown_engine_v2"))
                        {
                            s["include_unknown_variant"] = true; s["unknown_engine_v2"] = true;
                            try { SafeFile.Write(FilePath, Json.Write(s)); } catch { }
                        }
                    }
                }
                catch (Exception e) { Log.Write("Couldn't read settings: " + e.Message); }
                return s;
            }
        }

        public static Dictionary<string, object> Update(Dictionary<string, object> patch)
        {
            lock (Lk)
            {
                var s = Load();
                foreach (var kv in patch) s[kv.Key] = kv.Value;
                SafeFile.Write(FilePath, Json.Write(s));
                return s;
            }
        }

        public static int? Int(Dictionary<string, object> s, string k)
        {
            object v; return s.TryGetValue(k, out v) ? Json.Int(v) : null;
        }

        public static string Str(Dictionary<string, object> s, string k)
        {
            object v; return s.TryGetValue(k, out v) && v != null ? v.ToString() : "";
        }

        public static bool Bool(Dictionary<string, object> s, string k, bool fallback)
        {
            object v; if (!s.TryGetValue(k, out v) || v == null) return fallback;
            if (v is bool) return (bool)v;
            return v.ToString().ToLowerInvariant() == "true";
        }

        public static List<string> Makes(Dictionary<string, object> s)
        {
            object v; return s.TryGetValue("makes", out v) ? Json.Strings(v) : new List<string>();
        }

        public static List<string> ModelsFor(Dictionary<string, object> s, string make)
        {
            object v; if (!s.TryGetValue("models", out v)) return new List<string>();
            object m; return Json.Obj(v).TryGetValue(make, out m) ? Json.Strings(m) : new List<string>();
        }
    }
}
