using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CarDealFinder
{
    /// <summary>
    /// Drives Microsoft Edge (or Chrome) through the DevTools protocol, the same way
    /// automation tools do, without needing any extra libraries.
    /// </summary>
    /// <summary>The PC has no internet connection (or Facebook can't be reached).</summary>
    public class OfflineException : Exception
    {
        public OfflineException(string why) : base("No internet connection (" + why + ")") { }
        public static bool IsOffline(string err)
        {
            return err.Contains("INTERNET_DISCONNECTED") || err.Contains("NAME_NOT_RESOLVED") || err.Contains("NETWORK_CHANGED")
                || err.Contains("ADDRESS_UNREACHABLE") || err.Contains("CONNECTION_TIMED_OUT") || err.Contains("NETWORK_ACCESS_DENIED")
                || err.Contains("PROXY_CONNECTION_FAILED") || err.Contains("CONNECTION_REFUSED") || err.Contains("TIMED_OUT");
        }
    }

    public class Browser : IDisposable
    {
        Process proc;
        ClientWebSocket ws;
        int port, nextId;
        string browserWsPath;
        readonly ConcurrentDictionary<int, TaskCompletionSource<Dictionary<string, object>>> pending =
            new ConcurrentDictionary<int, TaskCompletionSource<Dictionary<string, object>>>();
        readonly object sendLock = new object();
        public bool Headless { get; private set; }
        public event Action<string, Dictionary<string, object>> Event;
        public bool Connected { get { return ws != null && ws.State == WebSocketState.Open; } }

        public bool Exited
        {
            get
            {
                if (attached) return !Connected;
                try { return proc == null || proc.HasExited; } catch { return true; }
            }
        }

        /// <summary>
        /// If the process we started was only a launcher, find the real browser (the Edge process using our
        /// profile that isn't a helper, i.e. has no --type=) and track that one instead.
        /// </summary>
        void AdoptRealBrowser(string profileDir)
        {
            if (!Exited || !IsWindows) return;
            try
            {
                using (var q = new ManagementObjectSearcher(
                    "SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name='msedge.exe' OR Name='chrome.exe'"))
                    foreach (ManagementObject o in q.Get())
                    {
                        var cl = o["CommandLine"] as string;
                        if (cl == null || cl.IndexOf(profileDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) < 0) continue;
                        if (cl.Contains("--type=")) continue;
                        proc = Process.GetProcessById(Convert.ToInt32(o["ProcessId"]));
                        Log.Write("Edge's launcher handed over to process " + proc.Id);
                        return;
                    }
            }
            catch (Exception e) { Log.Write("Couldn't find the real Edge process: " + e.Message); }
        }

        public static string FindExecutable()
        {
            var env = Environment.GetEnvironmentVariable("CDF_BROWSER");
            if (!string.IsNullOrEmpty(env) && File.Exists(env)) return env;
            var roots = new[]
            {
                Environment.GetEnvironmentVariable("ProgramFiles(x86)"),
                Environment.GetEnvironmentVariable("ProgramFiles"),
                Environment.GetEnvironmentVariable("ProgramW6432"),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            }.Where(r => !string.IsNullOrEmpty(r)).ToList();
            var rel = new[] { @"Microsoft\Edge\Application\msedge.exe", @"Google\Chrome\Application\chrome.exe" };
            foreach (var r in rel)
                foreach (var root in roots)
                {
                    var p = Path.Combine(root, r);
                    if (File.Exists(p)) return p;
                }
            foreach (var p in new[] { "/usr/bin/microsoft-edge", "/usr/bin/google-chrome", "/usr/bin/chromium" })
                if (File.Exists(p)) return p;
            return null;
        }

        static string Quote(string s) { return "\"" + s + "\""; }

        static bool IsWindows { get { return Environment.OSVersion.Platform == PlatformID.Win32NT; } }
        static volatile bool headlessBroken;
        string profile;

        /// <summary>Is an Edge/Chrome still holding this profile? (Windows keeps "lockfile" open while it runs.)</summary>
        public static bool ProfileInUse(string dir)
        {
            if (!IsWindows) return false;
            var lf = Path.Combine(dir, "lockfile");
            if (!File.Exists(lf)) return false;
            try { using (new FileStream(lf, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { } return false; }
            catch (IOException) { return true; }
            catch { return false; }
        }

        static bool WaitForProfile(string dir, int ms)
        {
            var sw = Stopwatch.StartNew();
            while (ProfileInUse(dir))
            {
                if (sw.ElapsedMilliseconds > ms) return false;
                Thread.Sleep(250);
            }
            return true;
        }

        /// <summary>Kill every Edge/Chrome process that was started with this profile folder.</summary>
        public static int KillProfileProcesses(string dir)
        {
            if (!IsWindows) return 0;
            int n = 0;
            try
            {
                using (var q = new ManagementObjectSearcher(
                    "SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name='msedge.exe' OR Name='chrome.exe'"))
                    foreach (ManagementObject o in q.Get())
                    {
                        var cl = o["CommandLine"] as string;
                        if (cl == null || cl.IndexOf(dir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) < 0) continue;
                        try { Process.GetProcessById(Convert.ToInt32(o["ProcessId"])).Kill(); n++; } catch { }
                    }
            }
            catch (Exception e) { Log.Write("Couldn't list browser processes: " + e.Message); }
            return n;
        }

        /// <summary>
        /// If a leftover browser (e.g. from an app that was force-closed) still holds the profile,
        /// close it - politely first, then by force - so a fresh one can start.
        /// </summary>
        public static void FreeProfile(string dir)
        {
            if (!ProfileInUse(dir)) return;
            Log.Write("Browser profile still in use by an old browser; closing it");
            try
            {
                var lines = File.ReadAllLines(Path.Combine(dir, "DevToolsActivePort"));
                using (var c = Connect("ws://127.0.0.1:" + lines[0].Trim() + lines[1].Trim()))
                {
                    var msg = Encoding.UTF8.GetBytes("{\"id\":1,\"method\":\"Browser.close\"}");
                    c.SendAsync(new ArraySegment<byte>(msg), WebSocketMessageType.Text, true, CancellationToken.None).Wait(3000);
                }
            }
            catch { }
            if (WaitForProfile(dir, 6000)) return;
            Log.Write("Force-closed " + KillProfileProcesses(dir) + " leftover browser process(es)");
            WaitForProfile(dir, 10000);
        }

        public void Launch(string profileDir, bool headless, string startUrl)
        {
            var exe = FindExecutable();
            if (exe == null) throw new Exception("Couldn't find Microsoft Edge or Google Chrome on this PC.");
            Directory.CreateDirectory(profileDir);
            profile = profileDir;
            FreeProfile(profileDir);
            var portFile = Path.Combine(profileDir, "DevToolsActivePort");
            try { File.Delete(portFile); } catch { }

            // Attempts: hidden (headless) -> hidden again after clearing leftovers -> normal window placed
            // off-screen. Once hidden mode has failed on this PC, go straight to the off-screen window.
            var plans = new List<string>();
            if (headless && !headlessBroken) { plans.Add("headless"); plans.Add("headless-retry"); }
            if (headless) plans.Add("offscreen");
            else { plans.Add("window"); plans.Add("window-retry"); }

            var failures = new List<string>();
            foreach (var plan in plans)
            {
                if (plan.EndsWith("-retry") || plan == "offscreen")
                {
                    Thread.Sleep(1000);
                    if (ProfileInUse(profileDir)) FreeProfile(profileDir);
                    else KillProfileProcesses(profileDir);
                    WaitForProfile(profileDir, 5000);
                }
                try { File.Delete(portFile); } catch { }
                var args = new List<string>
                {
                    "--remote-debugging-port=0", "--user-data-dir=" + Quote(profileDir), "--no-first-run",
                    "--no-default-browser-check", "--disable-blink-features=AutomationControlled",
                    "--window-size=1280,900", "--lang=en-GB", "--disable-session-crashed-bubble",
                    "--enable-logging=stderr", "--log-level=2",
                };
                if (plan.StartsWith("headless")) args.Add("--headless=new");
                if (plan == "offscreen")
                {
                    // A normal window placed off-screen; tell Edge not to slow down a window you can't see.
                    args.Add("--window-position=-32000,-32000");
                    args.Add("--disable-backgrounding-occluded-windows");
                    args.Add("--disable-renderer-backgrounding");
                    args.Add("--disable-background-timer-throttling");
                }
                if (Environment.GetEnvironmentVariable("CDF_NOSANDBOX") == "1") args.Add("--no-sandbox");
                if (Environment.GetEnvironmentVariable("CDF_TEST_BAD_FLAG") == "1" && plan.StartsWith("headless"))
                    args.Add("--user-data-dir=/proc/forbidden");   // test only: make hidden mode fail
                args.Add(Quote(startUrl));

                var output = new List<string>();
                var psi = new ProcessStartInfo(exe, string.Join(" ", args))
                { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true };
                proc = Process.Start(psi);
                DataReceivedEventHandler keep = (o, e) =>
                {
                    if (string.IsNullOrEmpty(e.Data)) return;
                    lock (output) { output.Add(e.Data); if (output.Count > 40) output.RemoveAt(0); }
                };
                proc.ErrorDataReceived += keep; proc.OutputDataReceived += keep;
                try { proc.BeginErrorReadLine(); proc.BeginOutputReadLine(); } catch { }
                Headless = plan.StartsWith("headless");

                var sw = Stopwatch.StartNew();
                string failure = null;
                while (true)
                {
                    if (sw.Elapsed.TotalSeconds > 40) { failure = "didn't start within 40 seconds"; break; }
                    if (Exited)
                    {
                        // Exit code 0 is normal on many PCs: the msedge.exe we start is only a launcher that
                        // hands over to the real browser process and quits. Keep waiting for the browser to
                        // report it's ready. Any other exit code, or no browser after a while, is a real failure.
                        int code = -1; try { code = proc.ExitCode; } catch { }
                        if (code != 0 || sw.Elapsed.TotalSeconds > 25)
                        {
                            Thread.Sleep(300);   // let the last output arrive
                            failure = code == 0 ? "handed over to another process that never became ready (exit code 0)"
                                                : "closed straight away (exit code " + code + ")";
                            break;
                        }
                    }
                    try
                    {
                        if (File.Exists(portFile))
                        {
                            var lines = File.ReadAllLines(portFile);
                            if (lines.Length >= 2 && int.TryParse(lines[0], out port)) { browserWsPath = lines[1]; break; }
                        }
                    }
                    catch (IOException) { }
                    Thread.Sleep(200);
                }
                if (failure == null)
                {
                    AdoptRealBrowser(profileDir);
                    if (failures.Count > 0) Log.Write("Edge started in '" + plan + "' mode after: " + string.Join("; ", failures));
                    break;
                }
                string tail; lock (output) tail = string.Join(" | ", output.Skip(Math.Max(0, output.Count - 8)));
                Log.Write("Edge (" + plan + ") " + failure + ". Edge said: " + (tail == "" ? "(nothing)" : tail));
                failures.Add(plan + ": " + failure);
                if (plan.StartsWith("headless") && plan.EndsWith("-retry")) headlessBroken = true;
                try { if (!proc.HasExited) proc.Kill(); } catch { }
                if (plan == plans[plans.Count - 1])
                    throw new Exception("Edge " + failure + " every time it was started (" + string.Join("; ", failures) +
                                        "). Details are in log.txt - open it from the tray menu (Open data folder).");
            }

            string pageWs = null;
            for (int i = 0; i < 50 && pageWs == null; i++)
            {
                try
                {
                    var targets = Json.Arr(Json.Read(HttpGet("http://127.0.0.1:" + port + "/json/list")));
                    var page = targets.Select(Json.Obj).FirstOrDefault(t => (t.ContainsKey("type") ? t["type"] as string : "") == "page");
                    if (page != null) pageWs = page["webSocketDebuggerUrl"] as string;
                }
                catch { }
                if (pageWs == null) Thread.Sleep(200);
            }
            if (pageWs == null) throw new Exception("Couldn't connect to the browser.");
            ws = Connect(pageWs);
            new Thread(ReceiveLoop) { IsBackground = true, Name = "cdp-recv" }.Start();
            Send("Page.enable");

            if (headless)
            {
                // Headless browsers announce themselves in the user agent; present as a normal browser.
                var ua = Eval("navigator.userAgent") as string;
                if (ua != null && ua.Contains("Headless"))
                    Send("Network.setUserAgentOverride", new Dictionary<string, object> { { "userAgent", ua.Replace("Headless", "") } });
            }
        }

        /// <summary>Open a page in an Edge app window (no tabs/address bar) and connect to it.</summary>
        public void LaunchApp(string profileDir, string appUrl)
        {
            var exe = FindExecutable();
            if (exe == null) throw new Exception("Couldn't find Microsoft Edge or Google Chrome on this PC.");
            Directory.CreateDirectory(profileDir);
            var portFile = Path.Combine(profileDir, "DevToolsActivePort");

            // Is an Edge for this profile already running (e.g. kept alive in the background)? Then reuse it.
            port = 0;
            try
            {
                var lines = File.ReadAllLines(portFile);
                int p;
                if (lines.Length >= 2 && int.TryParse(lines[0], out p))
                {
                    HttpGet("http://127.0.0.1:" + p + "/json/version");
                    port = p; browserWsPath = lines[1];
                }
            }
            catch { }
            if (port == 0) { try { File.Delete(portFile); } catch { } }
            var before = port > 0 ? PageIds() : new HashSet<string>();

            var args = new List<string>
            {
                "--remote-debugging-port=0", "--user-data-dir=" + Quote(profileDir), "--no-first-run",
                "--no-default-browser-check", "--window-size=1400,900", "--disable-session-crashed-bubble",
                "--disable-features=msEdgeSidebarV2,msHubApps", "--app=" + Quote(appUrl),
            };
            if (Environment.GetEnvironmentVariable("CDF_HEADLESS_UI") == "1") args.Add("--headless=new");
            if (Environment.GetEnvironmentVariable("CDF_NOSANDBOX") == "1") args.Add("--no-sandbox");
            var started = Process.Start(new ProcessStartInfo(exe, string.Join(" ", args)) { UseShellExecute = false });
            if (port == 0) proc = started;

            var sw = Stopwatch.StartNew();
            while (port == 0)
            {
                if (sw.Elapsed.TotalSeconds > 30) throw new Exception("Edge didn't start in time.");
                try
                {
                    if (File.Exists(portFile))
                    {
                        var lines = File.ReadAllLines(portFile);
                        int p;
                        if (lines.Length >= 2 && int.TryParse(lines[0], out p)) { port = p; browserWsPath = lines[1]; }
                    }
                }
                catch (IOException) { }
                if (port == 0) Thread.Sleep(200);
            }

            string pageWs = null;
            while (pageWs == null)
            {
                if (sw.Elapsed.TotalSeconds > 40) throw new Exception("Couldn't find the Car Deal Finder window in Edge.");
                try
                {
                    foreach (var t in Json.Arr(Json.Read(HttpGet("http://127.0.0.1:" + port + "/json/list"))).Select(Json.Obj))
                    {
                        var url = (t.ContainsKey("url") ? t["url"] as string : "") ?? "";
                        var id = t.ContainsKey("id") ? t["id"] as string : "";
                        if (url.IndexOf("dashboard.html", StringComparison.OrdinalIgnoreCase) >= 0 && !before.Contains(id))
                        { pageWs = t["webSocketDebuggerUrl"] as string; break; }
                    }
                }
                catch { }
                if (pageWs == null) Thread.Sleep(250);
            }
            ws = Connect(pageWs);
            new Thread(ReceiveLoop) { IsBackground = true, Name = "cdp-ui" }.Start();
        }

        /// <summary>
        /// Re-attach to an already-open page in the Edge using this profile (e.g. the dashboard window after the
        /// PC woke from sleep, or after the app restarted). Returns false if there's no such window.
        /// </summary>
        public bool AttachToExisting(string profileDir, string urlContains)
        {
            try
            {
                var lines = File.ReadAllLines(Path.Combine(profileDir, "DevToolsActivePort"));
                int p;
                if (lines.Length < 2 || !int.TryParse(lines[0].Trim(), out p)) return false;
                foreach (var t in Json.Arr(Json.Read(HttpGet("http://127.0.0.1:" + p + "/json/list"))).Select(Json.Obj))
                {
                    var url = (t.ContainsKey("url") ? t["url"] as string : "") ?? "";
                    var type = t.ContainsKey("type") ? t["type"] as string : "";
                    if (type != "page" || url.IndexOf(urlContains, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    port = p; browserWsPath = lines[1].Trim();
                    ws = Connect(t["webSocketDebuggerUrl"] as string);
                    new Thread(ReceiveLoop) { IsBackground = true, Name = "cdp-ui" }.Start();
                    return true;
                }
            }
            catch { }
            return false;
        }

        /// <summary>Test only: drop the connection, as happens when a PC goes to sleep.</summary>
        public void DropConnection() { try { ws.Abort(); } catch { } }

        HashSet<string> PageIds()
        {
            try
            {
                return new HashSet<string>(Json.Arr(Json.Read(HttpGet("http://127.0.0.1:" + port + "/json/list")))
                    .Select(Json.Obj).Select(t => t.ContainsKey("id") ? t["id"] as string : ""));
            }
            catch { return new HashSet<string>(); }
        }

        static ClientWebSocket Connect(string url)
        {
            var c = new ClientWebSocket();
            c.Options.Proxy = null;
            c.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            if (!c.ConnectAsync(new Uri(url), CancellationToken.None).Wait(15000))
                throw new Exception("Timed out connecting to the browser.");
            return c;
        }

        static string HttpGet(string url)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Proxy = null;
            req.Timeout = 5000;
            using (var resp = req.GetResponse()) using (var r = new StreamReader(resp.GetResponseStream())) return r.ReadToEnd();
        }

        void ReceiveLoop()
        {
            var buf = new byte[1 << 16];
            var ms = new MemoryStream();
            try
            {
                while (ws != null && ws.State == WebSocketState.Open)
                {
                    var res = ws.ReceiveAsync(new ArraySegment<byte>(buf), CancellationToken.None).Result;
                    if (res.MessageType == WebSocketMessageType.Close) break;
                    ms.Write(buf, 0, res.Count);
                    if (!res.EndOfMessage) continue;
                    var text = Encoding.UTF8.GetString(ms.ToArray());
                    ms.SetLength(0);
                    var msg = Json.Obj(Json.Read(text));
                    object idObj;
                    if (msg.TryGetValue("id", out idObj))
                    {
                        TaskCompletionSource<Dictionary<string, object>> tcs;
                        if (pending.TryRemove(Convert.ToInt32(idObj), out tcs)) tcs.TrySetResult(msg);
                    }
                    else if (msg.ContainsKey("method") && Event != null)
                    {
                        var h = Event;
                        var method = msg["method"] as string;
                        var prms = Json.Obj(msg.ContainsKey("params") ? msg["params"] : null);
                        ThreadPool.QueueUserWorkItem(_ =>
                        {
                            try { h(method, prms); } catch (Exception e) { Log.Write("Event error: " + e); }
                        });
                    }
                }
            }
            catch { }
            foreach (var p in pending.Values) p.TrySetException(new Exception("Browser connection closed."));
        }

        public Dictionary<string, object> Send(string method, Dictionary<string, object> prms = null, int timeoutMs = 45000)
        {
            int id = Interlocked.Increment(ref nextId);
            var tcs = new TaskCompletionSource<Dictionary<string, object>>();
            pending[id] = tcs;
            var msg = Json.Write(new Dictionary<string, object> { { "id", id }, { "method", method }, { "params", prms ?? new Dictionary<string, object>() } });
            lock (sendLock)
                ws.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(msg)), WebSocketMessageType.Text, true, CancellationToken.None).Wait();
            if (!tcs.Task.Wait(timeoutMs)) { pending.TryRemove(id, out tcs); throw new TimeoutException("Browser didn't answer: " + method); }
            var r = tcs.Task.Result;
            if (r.ContainsKey("error")) throw new Exception(method + " failed: " + Json.Write(r["error"]));
            return r.ContainsKey("result") ? Json.Obj(r["result"]) : new Dictionary<string, object>();
        }

        /// <summary>Run JavaScript in the page and return its result (strings, numbers, arrays, objects).</summary>
        public object Eval(string expression, int timeoutMs = 45000)
        {
            var r = Send("Runtime.evaluate", new Dictionary<string, object>
            {
                { "expression", expression }, { "returnByValue", true }, { "awaitPromise", true }
            }, timeoutMs);
            if (r.ContainsKey("exceptionDetails"))
                throw new Exception("Page script error: " + Json.Write(r["exceptionDetails"]));
            var res = Json.Obj(r.ContainsKey("result") ? r["result"] : null);
            return res.ContainsKey("value") ? res["value"] : null;
        }

        public void Navigate(string url)
        {
            // Mark the current page, then wait until a new page (without the mark) has loaded:
            // no fixed sleep, so fast pages are used straight away.
            try { Eval("window.__cdfOld = true", 5000); } catch { }
            if (!url.StartsWith("about:")) PageBudget.Add();
            var nav = Send("Page.navigate", new Dictionary<string, object> { { "url", url } });
            var err = nav.ContainsKey("errorText") ? nav["errorText"] as string : null;
            if (!string.IsNullOrEmpty(err))
            {
                if (OfflineException.IsOffline(err)) throw new OfflineException(err);
                Log.Write("Page didn't load (" + err + "): " + url);
            }
            if (!WaitFor("!window.__cdfOld && document.readyState !== 'loading'", 30000))
                WaitFor("document.readyState !== 'loading'", 5000);
        }

        /// <summary>
        /// Scroll like a person with a mouse: move the pointer somewhere on the page, then a few wheel
        /// "notches" with tiny gaps. Falls back to a plain scroll if the browser refuses.
        /// </summary>
        public void HumanScroll(Human h, int totalPixels)
        {
            try
            {
                int x = h.Next(200, 1000), y = h.Next(150, 750);
                Send("Input.dispatchMouseEvent", new Dictionary<string, object> { {"type", "mouseMoved"}, {"x", x}, {"y", y} }, 5000);
                int done = 0;
                while (done < totalPixels)
                {
                    int notch = h.Next(100, 360);
                    Send("Input.dispatchMouseEvent", new Dictionary<string, object> {
                        {"type", "mouseWheel"}, {"x", x + h.Next(-8, 9)}, {"y", y + h.Next(-6, 7)}, {"deltaX", 0}, {"deltaY", notch} }, 5000);
                    done += notch;
                    Thread.Sleep(h.Next(25, 110));
                }
            }
            catch { try { Eval("window.scrollBy(0, " + totalPixels + ")", 5000); } catch { } }
        }

        /// <summary>
        /// Don't download photos, videos or fonts in the background browser: the checker only reads text
        /// and the photo addresses, so pages load much faster. (Your dashboard still shows the photos.)
        /// </summary>
        public void BlockHeavyDownloads()
        {
            try
            {
                Send("Network.enable");
                Send("Network.setBlockedURLs", new Dictionary<string, object> { { "urls", new List<string> {
                    "*.jpg*", "*.jpeg*", "*.png*", "*.gif*", "*.webp*", "*.avif*", "*.ico*", "*.svg*",
                    "*.mp4*", "*.webm*", "*.m4a*", "*.mp3*", "*.woff*", "*.woff2*", "*.ttf*", "*.otf*",
                    "*fbcdn.net/v/*", "*fbcdn.net/safe_image*", "*/video/*" } } });
            }
            catch (Exception e) { Log.Write("Couldn't turn on download blocking: " + e.Message); }
        }

        bool attached;     // a tab opened inside another Browser's Edge
        string tabId;

        /// <summary>Open another tab in this same Edge and return a Browser that controls just that tab.</summary>
        public Browser OpenTab()
        {
            var req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + port + "/json/new?about:blank");
            req.Method = "PUT"; req.Proxy = null; req.Timeout = 10000;
            string text;
            using (var resp = req.GetResponse()) using (var r = new StreamReader(resp.GetResponseStream())) text = r.ReadToEnd();
            var t = Json.Obj(Json.Read(text));
            var tab = new Browser { attached = true, port = port, browserWsPath = browserWsPath, Headless = Headless,
                                    tabId = t["id"] as string, profile = null };
            tab.ws = Connect(t["webSocketDebuggerUrl"] as string);
            new Thread(tab.ReceiveLoop) { IsBackground = true, Name = "cdp-tab" }.Start();
            tab.Send("Page.enable");
            return tab;
        }

        void CloseTab()
        {
            try { HttpGet("http://127.0.0.1:" + port + "/json/close/" + tabId); } catch { }
            try { if (ws != null) ws.Dispose(); } catch { }
            ws = null;
        }

        public bool WaitFor(string jsCondition, int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                try { if (Eval("!!(" + jsCondition + ")", 10000) as bool? == true) return true; }
                catch (TimeoutException) { throw; }
                catch { }
                Thread.Sleep(400);
            }
            return false;
        }

        public byte[] Screenshot()
        {
            var r = Send("Page.captureScreenshot", new Dictionary<string, object> { { "format", "png" } });
            return Convert.FromBase64String((string)r["data"]);
        }

        /// <summary>Close politely so cookies (your Facebook login) are saved, then make sure it's gone.</summary>
        public void Close()
        {
            if (attached) { CloseTab(); return; }
            try
            {
                if (!Exited && port > 0 && browserWsPath != null)
                {
                    using (var b = Connect("ws://127.0.0.1:" + port + browserWsPath))
                    {
                        var msg = Encoding.UTF8.GetBytes("{\"id\":1,\"method\":\"Browser.close\"}");
                        b.SendAsync(new ArraySegment<byte>(msg), WebSocketMessageType.Text, true, CancellationToken.None).Wait(3000);
                    }
                }
            }
            catch { }
            try { if (proc != null && !proc.WaitForExit(8000)) proc.Kill(); } catch { }
            try { if (ws != null) ws.Dispose(); } catch { }
            ws = null;
            // Make sure the profile is really free before anything starts a new browser on it.
            if (profile != null && !WaitForProfile(profile, 5000)) KillProfileProcesses(profile);
        }

        /// <summary>Stop this browser and all its helper processes (used when the app quits or updates).</summary>
        public void Kill()
        {
            try { if (proc != null && !proc.HasExited) proc.Kill(); } catch { }
            if (profile != null) KillProfileProcesses(profile);
        }

        public void Dispose() { Close(); }
    }
}
