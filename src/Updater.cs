using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Threading;

namespace CarDealFinder
{
    /// <summary>
    /// Checks the GitHub repo's latest release. If it is newer than this copy, downloads
    /// CarDealFinder-Setup.exe, checks its SHA-256 fingerprint, and runs it silently.
    /// </summary>
    public static class Updater
    {
        public class Release
        {
            public string version, tag, notes, page, url, name, sha256;
            public long size;
        }

        public static volatile Release Available;
        public static volatile string State = "idle";      // idle | checking | downloading | installing | error
        public static volatile string Error = "";
        public static double LastChecked;
        static readonly object Lk = new object();
        static string notifiedVersion;

        static string ApiUrl
        {
            get
            {
                var o = Environment.GetEnvironmentVariable("CDF_UPDATE_API");   // for testing
                return !string.IsNullOrEmpty(o) ? o : "https://api.github.com/repos/" + AppInfo.Repo + "/releases/latest";
            }
        }

        public static void StartBackgroundChecks()
        {
            new Thread(() =>
            {
                Thread.Sleep(15000);
                while (true)
                {
                    try { Check(true); } catch { }
                    Thread.Sleep(TimeSpan.FromMinutes(55 + new Random().Next(10)));   // about hourly, so updates land quickly
                }
            }) { IsBackground = true, Name = "updater" }.Start();
        }

        static HttpWebRequest Request(string url)
        {
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;   // TLS 1.2 for GitHub
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = "CarDealFinder/" + AppInfo.Version;
            req.Accept = "application/vnd.github+json";
            req.Timeout = 20000;
            req.ReadWriteTimeout = 60000;
            if (url.StartsWith("http://127.0.0.1") || url.StartsWith("http://localhost")) req.Proxy = null;
            return req;
        }

        public static Version Parse(string v)
        {
            v = (v ?? "").Trim().TrimStart('v', 'V');
            int dash = v.IndexOfAny(new[] { '-', '+', ' ' });
            if (dash > 0) v = v.Substring(0, dash);
            Version r;
            if (!Version.TryParse(v.Contains(".") ? v : v + ".0", out r)) return null;
            return r;
        }

        public static bool IsNewer(string candidate, string current)
        {
            var a = Parse(candidate); var b = Parse(current);
            if (a == null || b == null) return false;
            return Norm(a).CompareTo(Norm(b)) > 0;
        }

        static Version Norm(Version v)
        {
            return new Version(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision));
        }

        /// <summary>Look for a newer release. Returns it, or null if this copy is up to date.</summary>
        public static Release Check(bool background)
        {
            lock (Lk)
            {
                if (State == "downloading" || State == "installing") return Available;
                State = "checking"; Error = "";
                try
                {
                    string text;
                    try
                    {
                        using (var resp = Request(ApiUrl).GetResponse())
                        using (var r = new StreamReader(resp.GetResponseStream())) text = r.ReadToEnd();
                    }
                    catch (WebException we)
                    {
                        var hr = we.Response as HttpWebResponse;
                        if (hr != null && hr.StatusCode == HttpStatusCode.NotFound) { State = "idle"; Available = null; return null; } // no releases yet
                        throw;
                    }
                    LastChecked = Time.Now();
                    var rel = Json.Obj(Json.Read(text));
                    var tag = rel.ContainsKey("tag_name") ? rel["tag_name"] as string : null;
                    if (tag == null || !IsNewer(tag, AppInfo.Version)) { Available = null; State = "idle"; return null; }

                    var asset = Json.Arr(rel.ContainsKey("assets") ? rel["assets"] : null).Select(Json.Obj)
                        .FirstOrDefault(a => ((a.ContainsKey("name") ? a["name"] as string : "") ?? "")
                                             .EndsWith("-Setup.exe", StringComparison.OrdinalIgnoreCase));
                    if (asset == null) { State = "idle"; return null; }   // release still being built
                    var info = new Release
                    {
                        version = Parse(tag).ToString(), tag = tag,
                        notes = rel.ContainsKey("body") ? rel["body"] as string : "",
                        page = rel.ContainsKey("html_url") ? rel["html_url"] as string : "",
                        url = asset["browser_download_url"] as string,
                        name = asset["name"] as string,
                        size = (long)Json.Dbl(asset.ContainsKey("size") ? asset["size"] : null),
                    };
                    var digest = asset.ContainsKey("digest") ? asset["digest"] as string : null;   // "sha256:..."
                    if (digest != null && digest.StartsWith("sha256:")) info.sha256 = digest.Substring(7).ToLowerInvariant();
                    if (info.sha256 == null)
                    {   // fall back to the SHA256SUMS.txt the release workflow attaches
                        var sums = Json.Arr(rel["assets"]).Select(Json.Obj)
                            .FirstOrDefault(a => (a["name"] as string ?? "").Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase));
                        if (sums != null)
                        {
                            using (var resp = Request(sums["browser_download_url"] as string).GetResponse())
                            using (var r = new StreamReader(resp.GetResponseStream()))
                                foreach (var line in r.ReadToEnd().Split('\n'))
                                {
                                    var parts = line.Trim().Split(new[] { ' ', '*' }, StringSplitOptions.RemoveEmptyEntries);
                                    if (parts.Length == 2 && parts[1].Equals(info.name, StringComparison.OrdinalIgnoreCase))
                                        info.sha256 = parts[0].ToLowerInvariant();
                                }
                        }
                    }
                    Available = info;
                    State = "idle";
                    Log.Write("Update available: " + info.version);
                    if (notifiedVersion != info.version)
                    {
                        notifiedVersion = info.version;
                        bool auto = Settings.Bool(Settings.Load(), "auto_update", true);
                        App.Notify("Car Deal Finder " + info.version + " is available",
                            auto ? "Installing it automatically in a moment. The app will reopen by itself. Your settings and listings are kept."
                                 : "Click here to update now. Your settings and listings are kept.",
                            App.StartUpdate);
                        // Automatic updates: no asking. Found by the hourly check -> install a minute later (after any
                        // Marketplace check finishes); found because you clicked "Check for updates" -> install now.
                    }
                    // (outside the notice, so a later click or the next hourly check retries if an install failed)
                    if (Settings.Bool(Settings.Load(), "auto_update", true))
                        ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(background ? 60000 : 3000); InstallWhenIdle(); });
                    return info;
                }
                catch (Exception e)
                {
                    State = "error";
                    Error = "Couldn't check for updates: " + e.Message;
                    Log.Write(Error);
                    return null;
                }
            }
        }

        static void InstallWhenIdle()
        {
            // Don't interrupt a Marketplace check; wait up to an hour for it to finish.
            for (int i = 0; i < 120 && App.Worker != null && App.Worker.State == "running"; i++) Thread.Sleep(30000);
            Install();
        }

        /// <summary>Download, verify and run the new installer, then quit so it can replace this copy.</summary>
        public static void Install()
        {
            var rel = Available;
            if (rel == null) return;
            lock (Lk)
            {
                if (State == "downloading" || State == "installing") return;
                State = "downloading"; Error = "";
            }
            try
            {
                var dir = Path.Combine(Path.GetTempPath(), "CarDealFinder-update");
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, "CarDealFinder-Setup-" + rel.version + ".exe");
                using (var resp = Request(rel.url).GetResponse())
                using (var src = resp.GetResponseStream())
                using (var dst = File.Create(path)) src.CopyTo(dst);

                if (rel.sha256 != null)
                {
                    string actual;
                    using (var sha = SHA256.Create()) using (var f = File.OpenRead(path))
                        actual = BitConverter.ToString(sha.ComputeHash(f)).Replace("-", "").ToLowerInvariant();
                    if (actual != rel.sha256)
                    {
                        File.Delete(path);
                        throw new Exception("The download didn't match its fingerprint, so it wasn't installed.");
                    }
                }
                else if (rel.size > 0 && new FileInfo(path).Length != rel.size)
                    throw new Exception("The download was incomplete.");

                State = "installing";
                Log.Write("Installing update " + rel.version);
                var args = "/S" + (UiWindow.IsOpen ? "" : " /TRAY");
                if (Environment.OSVersion.Platform == PlatformID.Unix)   // only matters for testing on Linux
                    Process.Start("chmod", "+x \"" + path + "\"").WaitForExit();
                Process.Start(new ProcessStartInfo(path, args) { UseShellExecute = false });
                App.QuitForUpdate();
            }
            catch (Exception e)
            {
                State = "error";
                Error = "Update failed: " + e.Message;
                Log.Write(Error);
                App.Notify("Car Deal Finder update failed", e.Message);
            }
        }

        public static Dictionary<string, object> StatusObj()
        {
            var a = Available;
            return new Dictionary<string, object>
            {
                {"current", AppInfo.Version}, {"state", State}, {"error", Error}, {"last_checked", LastChecked},
                {"available", a == null ? null : new Dictionary<string, object> {
                    {"version", a.version}, {"notes", a.notes}, {"page", a.page}, {"size", a.size} }},
            };
        }
    }
}
