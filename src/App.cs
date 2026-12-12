using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;


namespace CarDealFinder
{
    public static class App
    {
        public static string DataDir;
        public static Deals Deals;
        public static Store Store;
        public static Worker Worker;
        static Tray tray;
        static bool noGuiMode;

        [STAThread]
        static int Main(string[] args)
        {
            // Test output: --out FILE (a windowed app has no console on Windows).
            int oi = Array.FindIndex(args, x => x.Equals("--out", StringComparison.OrdinalIgnoreCase));
            if (oi >= 0 && oi + 1 < args.Length)
            {
                var sw = new StreamWriter(args[oi + 1], false, new System.Text.UTF8Encoding(false)) { AutoFlush = true };
                Console.SetOut(sw); Console.SetError(sw);
            }
            // Crash protection: log anything unexpected instead of the app silently dying.
            AppDomain.CurrentDomain.UnhandledException += (s, e) =>
            {
                Log.Write("Unexpected error: " + e.ExceptionObject);
                if (e.IsTerminating) RestartAfterCrash();
            };
            System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (s, e) => { Log.Write("Background error: " + e.Exception); e.SetObserved(); };
            try
            {
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += (s, e) => Log.Write("Window error: " + e.Exception);
            }
            catch { }
            var a = new HashSet<string>(args.Select(x => x.ToLowerInvariant()));
            if (a.Contains("--selftest")) return Tests.SelfTest();
            if (a.Contains("--updatetest"))
            {
                DataDir = Path.Combine(Path.GetTempPath(), "cdf-updatetest"); Directory.CreateDirectory(DataDir);
                Settings.FilePath = Path.Combine(DataDir, "settings.json");
                var r = Updater.Check(false);
                Console.WriteLine("this version: " + AppInfo.Version + "  found: " + (r == null ? "none" : r.version + " sha=" + r.sha256));
                Console.WriteLine("state: " + Updater.State + " " + Updater.Error);
                if (r != null && a.Contains("--install")) { Updater.Install(); Thread.Sleep(3000); Console.WriteLine("after install: " + Updater.State + " " + Updater.Error); }
                return 0;
            }
            if (a.Contains("--cdptest")) return Tests.BrowserTest(args.SkipWhile(x => x != "--cdptest").Skip(1).ToArray());
            bool demo = a.Contains("--demo"), noGui = a.Contains("--nogui"), trayOnly = a.Contains("--tray");

            bool created;
            var mutex = new Mutex(true, "CarDealFinder_" + (demo ? "Demo" : "Main"), out created);
            if (!created && a.Contains("--restarted"))
            {   // the crashed copy may still be shutting down: wait for it
                try { created = mutex.WaitOne(15000); } catch (AbandonedMutexException) { created = true; }
            }
            appMutex = mutex;
            var showName = "CarDealFinder_Show_" + (demo ? "Demo" : "Main");
            if (!created)
            {
                // Already running: ask that copy to show its window.
                try { EventWaitHandle.OpenExisting(showName).Set(); } catch { }
                return 0;
            }
            var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, showName);
            new Thread(() => { while (true) { showEvent.WaitOne(); UiWindow.Open(); } }) { IsBackground = true }.Start();

            DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CarDealFinder");
            Directory.CreateDirectory(DataDir);
            Log.FilePath = Path.Combine(DataDir, "log.txt");
            Settings.FilePath = Path.Combine(DataDir, demo ? "settings-demo.json" : "settings.json");
            PageBudget.FilePath = Path.Combine(DataDir, demo ? "pages-today-demo.txt" : "pages-today.txt");
            try
            {
                Res.ExtractDataFiles(DataDir);
                Deals = new Deals(Path.Combine(DataDir, "data"));
                Store = new Store(Path.Combine(DataDir, demo ? "listings-demo.json" : "listings.json"), Deals);
                Worker = new Worker(Store, DataDir, demo);
                if (args.Contains("--diagtest"))
                {
                    Worker.Run("diagnose");
                    Console.WriteLine(File.ReadAllText(Worker.LastDiagnostics));
                    return 0;
                }
                if (args.Contains("--benchtest"))
                {
                    if (Environment.GetEnvironmentVariable("CDF_TEST_STAR_ALL") == "1")
                        foreach (var l in Store.All(60)) Store.Mark(l.id, "starred", true);
                    var st = Store.All(30).Count;
                    Worker.BenchRefresh();
                    var after = Store.All(30).Count; var detailed = Store.All(30).Count(l => l.details_done);
                    Console.WriteLine("BENCH listings stored: before=" + st + " after=" + after + " with details=" + detailed +
                                      (Worker.Health != "" ? " HEALTH: " + Worker.Health : ""));
                    Worker.Shutdown();
                    return Worker.State == "idle" && after > 0 && detailed > 0 && Worker.Health == "" ? 0 : 1;
                }
                Worker.Start();
                UiWindow.Prepare(DataDir);
            }
            catch (Exception e)
            {
                Log.Write("Startup failed: " + e);
                if (!noGui) MessageBox.Show("Car Deal Finder couldn't start:\n\n" + e.Message, "Car Deal Finder",
                                            MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
            Log.Write("Car Deal Finder " + AppInfo.Version + " started (data in " + DataDir + ")");
            if (!a.Contains("--uitest") && Environment.GetEnvironmentVariable("CDF_NO_UPDATES") != "1")
                Updater.StartBackgroundChecks();

            if (a.Contains("--uitest")) return Tests.UiTest();
            if (a.Contains("--logintest")) return Tests.LoginTest();
            if (a.Contains("--reconnecttest")) return Tests.ReconnectTest();
            noGuiMode = noGui;
            if (Environment.GetEnvironmentVariable("CDF_TEST_CRASH") == "1" && !a.Contains("--restarted"))
                new Thread(() => { Thread.Sleep(3000); throw new InvalidOperationException("test crash"); }).Start();
            if (noGui) { Thread.Sleep(Timeout.Infinite); return 0; }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            tray = new Tray(demo);
            UiWindow.StartKeepAlive();
            if (!trayOnly) UiWindow.Open();
            else UiWindow.OnResume();   // started in the tray: re-attach if its window is still open
            tray.FirstRunHint();
            Tray.EnsureStartsWithWindows();
            // When the PC wakes from sleep: reconnect the window and check soon (if it's within active hours).
            Microsoft.Win32.SystemEvents.PowerModeChanged += (s, e) =>
            {
                if (e.Mode != Microsoft.Win32.PowerModes.Resume) return;
                Log.Write("PC woke up");
                UiWindow.OnResume();
                Worker.OnResume();
            };
            Application.Run();
            Worker.Shutdown();
            GC.KeepAlive(mutex);
            return 0;
        }

        /// <summary>The app is about to crash: start a fresh copy (in the tray) - unless it keeps crashing.</summary>
        public static void RestartAfterCrash()
        {
            try
            {
                if (DataDir == null || Environment.GetEnvironmentVariable("CDF_NO_RESTART") == "1") return;
                var f = Path.Combine(DataDir, "restarts.txt");
                var recent = File.Exists(f) ? File.ReadAllLines(f).Select(x => Json.Dbl(x)).Where(t => Time.Now() - t < 600).ToList() : new List<double>();
                if (recent.Count >= 3) { Log.Write("Crashed 3 times in 10 minutes - not restarting"); return; }
                recent.Add(Time.Now());
                File.WriteAllLines(f, recent.Select(t => t.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                try { if (appMutex != null) appMutex.ReleaseMutex(); } catch { }
                var self = System.Reflection.Assembly.GetExecutingAssembly().Location;
                var psi = Environment.OSVersion.Platform == PlatformID.Win32NT
                    ? new ProcessStartInfo(self, "--tray --restarted") : new ProcessStartInfo("mono", "\"" + self + "\" --tray --restarted --nogui");
                psi.UseShellExecute = false;
                Process.Start(psi);
                Log.Write("Restarted after a crash");
            }
            catch (Exception e) { Log.Write("Couldn't restart: " + e.Message); }
        }

        static Mutex appMutex;

        public static void Notify(string title, string body) { Notify(title, body, null); }

        /// <summary>Show a Windows notification. onClick runs if it's clicked (default: open the window).</summary>
        public static void Notify(string title, string body, Action onClick)
        {
            if (tray != null) tray.Notify(title, body, onClick);
            else Log.Write("NOTIFY: " + title + " - " + body);
        }

        /// <summary>Start installing the available update, telling the user what's happening.</summary>
        public static void StartUpdate()
        {
            var u = Updater.Available;
            if (u == null) return;
            Notify("Updating Car Deal Finder to " + u.version, "This takes a few seconds. The app will reopen by itself.", () => { });
            ThreadPool.QueueUserWorkItem(_ => Updater.Install());
        }

        /// <summary>Close everything so the installer can replace this copy.</summary>
        public static void QuitForUpdate()
        {
            try { Worker.Shutdown(); } catch { }
            try { UiWindow.CloseWindow(); } catch { }
            if (tray != null && !noGuiMode) tray.Quit();
            else Environment.Exit(0);
        }

        public static void ShowError(string msg)
        {
            if (tray != null) tray.ShowError(msg);
            else Log.Write("ERROR: " + msg);
        }

        public static void OpenDataFolder()
        {
            try { Process.Start("explorer.exe", "\"" + DataDir + "\""); } catch { }
        }
    }

    /// <summary>
    /// Shows the dashboard in its own Edge app window, loaded from a file. The page talks to the app
    /// through Edge's DevTools connection (a "binding"), so the app runs no web server of its own -
    /// nothing for a firewall or security software to block.
    /// </summary>
    public static class UiWindow
    {
        static Browser b;
        static readonly object Lk = new object();
        static string pagePath, profile;
        public static Browser Current { get { return b; } }

        public static void Prepare(string dataDir)
        {
            var dir = Path.Combine(dataDir, "ui");
            Directory.CreateDirectory(dir);
            pagePath = Path.Combine(dir, "dashboard.html");
            File.WriteAllBytes(pagePath, Res.Bytes("dashboard.html"));
            profile = Path.Combine(dataDir, "AppWindow");
        }

        public static void Open() { ThreadPool.QueueUserWorkItem(_ => OpenNow()); }

        public static bool IsOpen { get { var x = b; return x != null && x.Connected; } }

        static volatile bool wanted;   // the window was open, so keep it connected

        /// <summary>Connect to the dashboard window if it's open. Returns true if connected.</summary>
        static bool Reattach()
        {
            var nb = new Browser();
            if (!nb.AttachToExisting(profile, "dashboard.html")) return false;
            var old = b;
            nb.Event += OnEvent;
            try
            {
                nb.Send("Runtime.enable");
                try { nb.Send("Runtime.addBinding", new Dictionary<string, object> { { "name", "cdfApi" } }); } catch { }
            }
            catch { return false; }
            b = nb;
            wanted = true;
            if (old != null && old != nb) { try { old.DropConnection(); } catch { } }
            Log.Write("Re-attached to the dashboard window");
            // nudge the page so it asks for fresh data straight away
            try { nb.Eval("window.__cdfReconnected && window.__cdfReconnected()", 5000); } catch { }
            return true;
        }

        /// <summary>
        /// Every few seconds: if the link to the window dropped (sleep, Edge hiccup) but the window is still
        /// there, quietly re-attach. If you closed the window, leave it closed - the app keeps running in the tray.
        /// </summary>
        public static void StartKeepAlive()
        {
            new Thread(() =>
            {
                while (true)
                {
                    Thread.Sleep(4000);
                    try
                    {
                        var x = b;
                        if (!wanted || loginActive || (x != null && x.Connected)) continue;
                        lock (Lk) { if (!Reattach()) { Thread.Sleep(6000); if (!Reattach()) wanted = false; } }
                    }
                    catch { }
                }
            }) { IsBackground = true, Name = "ui-keepalive" }.Start();
        }

        /// <summary>After the PC wakes up: reconnect the window if it's open.</summary>
        public static void OnResume()
        {
            ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(5000); lock (Lk) { if (!IsOpen) Reattach(); } });
        }

        /// <summary>
        /// Raise the app window above other programs. Windows won't let a background program steal
        /// focus, but restoring a window from minimised always brings it forward - so minimise, then restore.
        /// </summary>
        static void BringToFront(Browser br)
        {
            try
            {
                var w = br.Send("Browser.getWindowForTarget", null, 5000);
                var id = Json.Int(w["windowId"]);
                Func<string, Dictionary<string, object>> state = s => new Dictionary<string, object> {
                    { "windowId", id }, { "bounds", new Dictionary<string, object> { { "windowState", s } } } };
                br.Send("Browser.setWindowBounds", state("minimized"), 5000);
                Thread.Sleep(150);
                br.Send("Browser.setWindowBounds", state("normal"), 5000);
            }
            catch (Exception e) { Log.Write("Couldn't raise window: " + e.Message); }
            try { br.Send("Page.bringToFront", null, 5000); } catch { }
        }

        public static void CloseWindow()
        {
            lock (Lk) { wanted = false; if (b != null) { try { b.Close(); } catch { } b = null; } }
        }

        public static bool OpenNow()
        {
            lock (Lk)
            {
                try
                {
                    if (b != null && b.Connected)
                    {
                        try { BringToFront(b); return true; } catch { }
                    }
                    // Is the dashboard window already open (from before sleep, or a previous run of the app)?
                    // Then re-attach to it instead of opening a second one.
                    if (Reattach()) { try { BringToFront(b); } catch { } return true; }
                    if (b != null) { try { b.Dispose(); } catch { } }
                    b = new Browser();
                    b.Event += OnEvent;
                    b.LaunchApp(profile, new Uri(pagePath).AbsoluteUri);
                    b.Send("Runtime.enable");
                    b.Send("Runtime.addBinding", new Dictionary<string, object> { { "name", "cdfApi" } });
                    wanted = true;
                    return true;
                }
                catch (Exception e)
                {
                    Log.Write("Couldn't open the window: " + e);
                    App.ShowError("Car Deal Finder couldn't open its window.\n\n" + e.Message +
                        "\n\nIf this is a work computer, its security software may be blocking the app from controlling Edge.");
                    return false;
                }
            }
        }

        static volatile bool loginActive;
        public static volatile int LastImportedCookies;

        // A slim Car Deal Finder bar shown at the bottom of Facebook's pages during login.
        // Built with DOM calls (no innerHTML) so it works under Facebook's security rules.
        const string LoginBarJs = @"(() => {
  if (!/(^|\.)facebook\.com$/.test(location.hostname) && !window.__cdfLoginTest) return;
  const add = () => {
    if (!document.body || document.getElementById('__cdf_bar')) return;
    const bar = document.createElement('div');
    bar.id = '__cdf_bar';
    bar.style.cssText = 'position:fixed;left:0;right:0;bottom:0;z-index:2147483647;display:flex;align-items:center;gap:14px;' +
      'padding:10px 18px;background:#161920;color:#e8eaef;font:14px system-ui,Segoe UI,sans-serif;border-top:1px solid #272c36;' +
      'box-shadow:0 -6px 24px rgba(0,0,0,.35)';
    const name = document.createElement('b'); name.textContent = 'Car Deal Finder'; name.style.color = '#34c793';
    const msg = document.createElement('span'); msg.style.flex = '1';
    msg.textContent = 'Log in to Facebook here. You’ll go back to your tracker automatically once you’re in.';
    const btn = document.createElement('button'); btn.textContent = 'Cancel';
    btn.style.cssText = 'font:inherit;padding:6px 14px;border-radius:8px;border:1px solid #3a414e;background:#1d212a;color:#e8eaef;cursor:pointer';
    btn.onclick = () => { window.__cdfCancel = true; msg.textContent = 'Going back…'; };
    bar.append(name, msg, btn);
    document.body.appendChild(bar);
  };
  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', add); else add();
  setInterval(add, 1500);
})()";

        static string LoginUrl
        {
            get
            {
                var t = Environment.GetEnvironmentVariable("CDF_LOGIN_URL");   // for testing
                return !string.IsNullOrEmpty(t) ? t
                    : "https://www.facebook.com/login/?next=" + Uri.EscapeDataString("https://www.facebook.com/marketplace/");
            }
        }

        /// <summary>
        /// Show Facebook's login page inside the app window. When the login cookies appear,
        /// hand them to the background checker and go back to the dashboard.
        /// </summary>
        public static void StartLogin()
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                if (loginActive) return;
                if (!IsOpen && !OpenNow()) { App.Worker.Enqueue("login"); return; }   // fall back to a separate Edge window
                loginActive = true;
                var browser = b;
                string scriptId = null;
                bool ok = false;
                var origin = new Uri(LoginUrl).GetLeftPart(UriPartial.Authority) + "/";
                try
                {
                    App.Worker.State = "login";
                    App.Worker.Message = "Logging in to Facebook in the app window…";
                    var testFlag = Environment.GetEnvironmentVariable("CDF_LOGIN_URL") != null ? "window.__cdfLoginTest=true;" : "";
                    browser.Send("Page.enable");
                    // Facebook's pages must not see the app's bridge at all while you log in.
                    try { browser.Send("Runtime.removeBinding", new Dictionary<string, object> { { "name", "cdfApi" } }); } catch { }
                    var r = browser.Send("Page.addScriptToEvaluateOnNewDocument",
                                         new Dictionary<string, object> { { "source", testFlag + LoginBarJs } });
                    scriptId = r.ContainsKey("identifier") ? r["identifier"] as string : null;
                    browser.Send("Page.navigate", new Dictionary<string, object> { { "url", LoginUrl } });

                    var sw = Stopwatch.StartNew();
                    while (sw.Elapsed.TotalMinutes < 20)
                    {
                        Thread.Sleep(1500);
                        if (!browser.Connected) break;                       // window closed
                        try { if (browser.Eval("!!window.__cdfCancel", 5000) as bool? == true) break; } catch { }
                        List<object> cookies;
                        try
                        {
                            cookies = Json.Arr(browser.Send("Network.getCookies", new Dictionary<string, object>
                                { { "urls", new List<string> { origin, "https://www.facebook.com/", "https://m.facebook.com/" } } }, 8000)["cookies"]);
                        }
                        catch { continue; }
                        var names = cookies.Select(Json.Obj).Select(c => c["name"] as string).ToList();
                        if (names.Contains("c_user") && names.Contains("xs"))
                        {
                            Thread.Sleep(2500);   // let Facebook finish setting the rest of its cookies
                            var all = Json.Arr(browser.Send("Network.getCookies", new Dictionary<string, object>
                                { { "urls", new List<string> { origin, "https://www.facebook.com/", "https://m.facebook.com/",
                                                               "https://web.facebook.com/", "https://www.messenger.com/" } } })["cookies"]);
                            LastImportedCookies = all.Count;
                            App.Worker.ImportLogin(all.Select(Json.Obj).ToList());
                            ok = true;
                            break;
                        }
                    }
                }
                catch (Exception e) { Log.Write("In-app login failed: " + e); }
                finally
                {
                    try
                    {
                        if (browser.Connected)
                        {
                            if (scriptId != null)
                                browser.Send("Page.removeScriptToEvaluateOnNewDocument", new Dictionary<string, object> { { "identifier", scriptId } });
                            loginActive = false;
                            try { browser.Send("Runtime.addBinding", new Dictionary<string, object> { { "name", "cdfApi" } }); } catch { }
                            browser.Send("Page.navigate", new Dictionary<string, object> { { "url", new Uri(pagePath).AbsoluteUri } });
                        }
                    }
                    catch { }
                    loginActive = false;
                    if (!ok && App.Worker.State == "login")
                    {
                        App.Worker.State = "needs_login";
                        App.Worker.Message = "Facebook needs you to log in once.";
                    }
                }
            });
        }

        static void OnEvent(string method, Dictionary<string, object> p)
        {
            if (method != "Runtime.bindingCalled" || (p.ContainsKey("name") ? p["name"] as string : "") != "cdfApi") return;
            // Only the dashboard may talk to the app - never Facebook's pages during login.
            if (loginActive) return;
            try { if ((b.Eval("location.protocol", 5000) as string) != "file:") return; } catch { return; }
            var req = Json.Obj(Json.Read(p["payload"] as string));
            var id = Json.Int(req.ContainsKey("id") ? req["id"] : null) ?? 0;
            string resp;
            try
            {
                resp = Api.Handle(req.ContainsKey("method") ? req["method"] as string : "GET",
                                  req.ContainsKey("path") ? req["path"] as string : "/",
                                  req.ContainsKey("body") ? req["body"] as Dictionary<string, object> : null);
            }
            catch (Exception e)
            {
                Log.Write("Request failed: " + e);
                resp = Json.Write(new Dictionary<string, object> { { "error", e.Message } });
            }
            var browser = b;
            if (browser == null) return;
            try { browser.Eval("window.__cdfResolve(" + id + "," + Json.Write(resp) + ")", 15000); }
            catch (Exception e) { Log.Write("Couldn't answer the window: " + e.Message); }
        }
    }

    /// <summary>The system-tray icon: keeps checking hourly after the window is closed, and shows notifications.</summary>
    public class Tray
    {
        readonly NotifyIcon icon;
        readonly Control ui;
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        public Tray(bool demo)
        {
            ui = new Control();
            ui.CreateControl();
            icon = new NotifyIcon
            {
                Icon = new Icon(new MemoryStream(Res.Bytes("icon.ico"))),
                Text = demo ? "Car Deal Finder (demo)" : "Car Deal Finder",
                Visible = true,
            };
            var menu = new ContextMenuStrip();
            var open = new ToolStripMenuItem("Open Car Deal Finder", null, (s, e) => UiWindow.Open());
            open.Font = new Font(open.Font, FontStyle.Bold);
            menu.Items.Add(open);
            menu.Items.Add("Check Marketplace now", null, (s, e) => App.Worker.RequestRefresh(true));
            var startup = new ToolStripMenuItem("Start with Windows") { CheckOnClick = true, Checked = StartupEnabled() };
            startup.CheckedChanged += (s, e) => SetStartup(startup.Checked);
            menu.Items.Add(startup);
            menu.Items.Add("Open data folder", null, (s, e) => App.OpenDataFolder());
            menu.Items.Add("Create diagnostics report", null, (s, e) => App.Worker.Enqueue("diagnose"));
            var install = new ToolStripMenuItem("Install update", null, (s, e) => App.StartUpdate()) { Visible = false };
            install.Font = new Font(install.Font, FontStyle.Bold);
            menu.Items.Add(install);
            menu.Opening += (s, e) =>
            {
                var u = Updater.Available;
                install.Visible = u != null;
                if (u != null) install.Text = "Install update " + u.version;
            };
            menu.Items.Add("Check for updates", null, (s, e) => ThreadPool.QueueUserWorkItem(_ =>
            {
                var r = Updater.Check(false);
                if (r != null) Notify("Version " + r.version + " is available", "Click here to update now. Your settings and listings are kept.", App.StartUpdate);
                else if (Updater.State == "error") Notify("Couldn't check for updates", Updater.Error);
                else Notify("You're up to date", "Car Deal Finder " + AppInfo.Version + " is the latest version.");
            }));
            menu.Items.Add(new ToolStripMenuItem("Version " + AppInfo.Version) { Enabled = false });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Quit", null, (s, e) => Quit());
            icon.ContextMenuStrip = menu;
            icon.DoubleClick += (s, e) => UiWindow.Open();
            icon.BalloonTipClicked += (s, e) =>
            {
                var a = clickAction;
                clickAction = null;
                if (a != null) a(); else UiWindow.Open();
            };
        }

        volatile Action clickAction;

        public void Quit()
        {
            ui.BeginInvoke((Action)(() =>
            {
                icon.Visible = false;
                try { App.Worker.Shutdown(); } catch { }
                try { UiWindow.CloseWindow(); } catch { }
                Application.Exit();
            }));
        }

        public void Notify(string title, string body) { Notify(title, body, null); }

        public void Notify(string title, string body, Action onClick)
        {
            ui.BeginInvoke((Action)(() =>
            {
                clickAction = onClick;
                icon.ShowBalloonTip(10000, title, body, ToolTipIcon.Info);
            }));
        }

        public void ShowError(string msg)
        {
            ui.BeginInvoke((Action)(() => MessageBox.Show(msg, "Car Deal Finder", MessageBoxButtons.OK, MessageBoxIcon.Warning)));
        }

        public void FirstRunHint()
        {
            var flag = Path.Combine(App.DataDir, ".welcomed");
            if (File.Exists(flag)) return;
            try { File.WriteAllText(flag, DateTime.Now.ToString("o")); } catch { }
            Notify("Car Deal Finder is running",
                   "It keeps checking every hour from the tray, even after you close the window. Right-click the car icon to quit.");
        }

        /// <summary>
        /// Run in the background from when Windows starts (once, as a default - if you turn it off in the
        /// tray menu it stays off).
        /// </summary>
        public static void EnsureStartsWithWindows()
        {
            try
            {
                var flag = Path.Combine(App.DataDir, ".startup-default-applied");
                if (File.Exists(flag)) return;
                File.WriteAllText(flag, DateTime.Now.ToString("o"));
                if (StartupEnabled()) return;
                SetStartup(true);
                App.Notify("Car Deal Finder now runs in the background",
                    "It starts with Windows and keeps checking from the tray. You can turn this off in the tray menu (Start with Windows).");
            }
            catch { }
        }

        static bool StartupEnabled()
        {
            try { using (var k = Registry.CurrentUser.OpenSubKey(RunKey)) return k != null && k.GetValue("CarDealFinder") != null; }
            catch { return false; }
        }

        static void SetStartup(bool on)
        {
            try
            {
                using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (on) k.SetValue("CarDealFinder", "\"" + Application.ExecutablePath + "\" --tray");
                    else k.DeleteValue("CarDealFinder", false);
                }
            }
            catch (Exception e) { Log.Write("Couldn't change startup setting: " + e.Message); }
        }
    }

    public static class Tests
    {
        public static int SelfTest()
        {
            int fails = 0;
            Action<bool, string> check = (ok, what) => { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; };
            var c = Parsing.ParseCard("£4,250£4,750\n2015 Volkswagen golf\nLeeds, United Kingdom\n82K miles");
            check(c.price == 4250 && c.old_price == 4750 && c.title == "2015 Volkswagen golf" && c.mileage == 82000 && c.location == "Leeds, United Kingdom", "card parse");
            var c2 = Parsing.ParseCard("Sponsored\n£995\n2009 Vauxhall Corsa 1.2 sxi\nHull\n110K km");
            check(c2.price == 995 && c2.mileage == 68350 && c2.title.StartsWith("2009"), "card km + sponsored");
            var d = Parsing.ParseDetail("Listed 3 hours ago in Leeds, United Kingdom\nAbout this vehicle\nDriven 82,000 miles\nManual transmission\nFuel type: Diesel\n2 owners\nSeller's description\nHead gasket gone, mayo under cap. FSH.\nSee less\nLocation is approximate");
            check(d.description == "Head gasket gone, mayo under cap. FSH." && d.transmission == "manual" && d.fuel == "diesel" && d.owners == 2 && d.mileage == 82000 && d.listed == "3 hours ago", "detail parse");

            check(Parsing.ParseAgo("3 weeks") == 21 * 86400 && Parsing.ParseAgo("over a week") == 7 * 86400
                  && Parsing.ParseAgo("an hour") == 3600 && Parsing.ParseAgo("2 days") == 2 * 86400
                  && Parsing.ParseAgo("a month") == 30 * 86400 && Parsing.ParseAgo("12 minutes") == 720, "listing age parse");
            check(d.listed_ago_sec == 3 * 3600 && d.status == "available", "detail listed age + available");
            var sold = Parsing.ParseDetail("2014 Ford Focus\nSold\n£2,500\nListed 5 weeks ago in York\nSeller's description\nNice car");
            check(sold.status == "sold" && sold.price == 2500 && sold.listed_ago_sec == 35 * 86400, "detail sold + price");
            var gone = Parsing.ParseDetail("This listing isn't available anymore");
            check(gone.status == "sold", "removed listing counts as gone");

            var dir = Path.Combine(Path.GetTempPath(), "cdf-selftest");
            Res.ExtractDataFiles(dir);
            var deals = new Deals(Path.Combine(dir, "data"));
            var cases = new Dictionary<string, string> {
                {"2014 VW Golf GTD", "Volkswagen|Golf"}, {"2016 BMW 320d M Sport", "BMW|3 Series"}, {"2012 Merc C220 cdi", "Mercedes-Benz|C-Class"},
                {"2018 Range Rover Evoque", "Land Rover|Range Rover Evoque"}, {"2011 Mini Cooper S", "Mini|Cooper S"},
                {"2015 Ford Fiesta Zetec", "Ford|Fiesta"}, {"2017 Toyota Yaris Cross", "Toyota|Yaris Cross"}, {"2013 Citroën C3 Picasso", "Citroen|C3 Picasso"} };
            foreach (var kv in cases)
            {
                string mk, md; deals.DetectMakeModel(kv.Key, out mk, out md);
                check(mk + "|" + md == kv.Value, "make/model " + kv.Key + " -> " + mk + "|" + md);
            }
            Func<string, string> faults = t => string.Join(",", Deals.KeywordHits(t, deals.General, true));
            check(faults("One owner from new, cambelt done at 60k.") == "", "cambelt done is not a fault");
            check(faults("Head gasket gone, mayo") == "Head gasket", "head gasket fault");
            check(faults("no rust at all") == "", "no rust is not a fault");
            check(faults("Rust on sills, needs welding").Contains("Rust"), "rust fault");
            check(Deals.KeywordHits("DSG mechatronic fault", deals.ByMake["Volkswagen"], true).Count == 1, "VW DSG fault");
            var s = Settings.Defaults();
            s["location"] = "leeds"; s["radius_miles"] = 40; s["makes"] = new List<string> { "Ford" };
            s["models"] = new Dictionary<string, object> { { "Ford", new List<string> { "Focus" } } };
            var urls = Parsing.BuildSearchUrls(s);
            foreach (var u in urls) Console.WriteLine("     " + u.Key + ": " + u.Value);
            check(urls.Count == 3 && urls[0].Value.Contains("/marketplace/leeds/vehicles?") && urls[0].Value.Contains("radius=64")
                  && urls[1].Value.Contains("sortBy=price_ascend") && urls[1].Value.Contains("minPrice=300")
                  && urls[2].Value.Contains("query=Ford%20Focus"), "search URLs");
            check(Updater.IsNewer("v1.2.0", "1.1.9") && !Updater.IsNewer("v1.0.0", "1.0.0") && Updater.IsNewer("1.0.10", "1.0.9")
                  && !Updater.IsNewer("v0.9", "1.0.0") && Updater.IsNewer("v2", "1.9.9"), "version compare");
            Func<double, int, double, int, bool, Dictionary<string, object>> car = (below, comps, days, cuts, low) =>
                new Dictionary<string, object> { {"status", "available"}, {"suspect_price", false}, {"pct_below", below},
                    {"comparables", comps}, {"days_listed", days}, {"price_cuts", cuts}, {"low_mileage", low},
                    {"good_keywords", new List<string>()}, {"faults", new List<string>()}, {"transmission", null}, {"fuel", null},
                    {"price_drop", cuts > 0} };
            check(Deals.TopPickReasons(car(20, 5, 1, 0, false), "balanced") != null, "top pick: 20% under");
            check(Deals.TopPickReasons(car(12, 5, 21, 0, false), "balanced") != null, "top pick: 12% under + listed 3 weeks");
            check(Deals.TopPickReasons(car(12, 5, 2, 0, false), "balanced") == null, "not a pick: 12% under, fresh");
            check(Deals.TopPickReasons(car(40, 2, 1, 0, false), "balanced") == null, "not a pick: too few similar cars to trust");
            check(Deals.TopPickReasons(car(20, 5, 1, 0, false), "strict") == null && Deals.TopPickReasons(car(26, 7, 1, 0, false), "strict") != null, "strict level");
            check(Deals.TopPickReasons(car(30, 9, 1, 0, false), "off") == null, "picks off");
            var vs = Settings.Defaults();
            vs["view"] = new Dictionary<string, object> { {"faultMode", "hide"} };
            var faulty = car(30, 9, 1, 0, false); faulty["faults"] = new List<string> { "Gearbox" };
            check(!Deals.MatchesView(faulty, vs) && Deals.MatchesView(car(30, 9, 1, 0, false), vs), "filters respected (hide faulty)");
            // ---- chassis and engine variants ----
            Func<string, int?, string, string, string> idf = (title, yr, desc, expect) =>
            {
                string mk, md; deals.DetectMakeModel(title, out mk, out md);
                var v = deals.Identify(mk, md, yr ?? Parsing.ParseYear(title), title, desc);
                var got = string.Join("/", v.chassis) + (v.chassisFromYear ? "(year)" : "") + " " + (v.variant ?? "-");
                if (v.variants.Count > 1) Console.WriteLine("     also mentions: " + string.Join(", ", v.variants.Where(x => x != v.variant)));
                check(got == expect, "identify '" + title + "' -> " + got + (got == expect ? "" : "   (expected " + expect + ")"));
                return got;
            };
            idf("2003 BMW 3 series 320Cd SE", null, "", "E46(year) 320Cd");
            idf("BMW E36 328i coupe", 1997, "", "E36 328i");
            idf("2004 BMW 320 cd sport", null, "", "E46(year) 320Cd");
            idf("2001 BMW 330CI M sport", null, "", "E46(year) 330Ci");
            idf("2008 BMW 3 Series", null, "e92 335i, full history", "E92 335i");
            idf("2006 BMW 320d", null, "", "E46/E90/E91/E92(year) 320d");
            idf("1995 BMW 318is", null, "", "E36(year) 318is");
            idf("2007 Volkswagen Golf GTI", null, "Mk5 in red", "Mk5 GTI");
            idf("2009 VW Golf 1.9 TDI", null, "", "Mk5/Mk6(year) 1.9 TDI");
            idf("2010 Mercedes C220 CDI Sport", null, "", "W204(year) C220");
            idf("2007 Vauxhall Astra H 1.6 SXi", null, "", "H 1.6");
            idf("2007 Vauxhall Astra 1.6", null, "2 owners, 90k miles, H reg", "H(year) 1.6");
            idf("1999 Porsche 911 Carrera", null, "996 manual, 90k", "996 Carrera");
            idf("2002 Ford Focus ST170", null, "", "Mk1(year) -");
            idf("2016 Ford Focus ST", null, "", "Mk3(year) ST");
            idf("2012 Land Rover Defender 90", null, "2.2 TDCi, 90k miles", "90 2.2 TDCi");
            // a spread of everyday listings across makes (generation worked out from the year, engine from the text)
            idf("2015 Skoda Octavia vRS 2.0 TDI estate", null, "", "5E(year) 2.0 TDI");
            idf("2012 Vauxhall Astra 1.6 SRi Sports Tourer", null, "", "J(year) 1.6");
            idf("2009 Seat Leon Cupra 2.0 TFSI", null, "", "1P(year) 2.0 TFSI");
            idf("2018 Kia Sportage 1.6 T-GDi GT-Line", null, "", "QL(year) 1.6 T-GDi");
            idf("2011 Renault Clio 1.2 Dynamique", null, "", "Mk3(year) 1.2");
            idf("2016 Mini Cooper S", null, "", "F56(year) Cooper S");
            idf("2007 Honda Jazz 1.4 Sport", null, "", "GD(year) 1.4");
            idf("2019 Toyota Yaris 1.5 Hybrid Icon", null, "", "Mk3(year) 1.5 Hybrid");
            idf("2013 Peugeot 208 1.6 THP GTi", null, "", "Mk1(year) 1.6 THP");
            idf("2017 Hyundai i30 1.4 T-GDi N Line", null, "", "GD/PD(year) 1.4 T-GDi");
            idf("2006 Volvo V70 D5 SE", null, "", "P2(year) D5");
            idf("2010 Audi A4 2.0 TDI S line avant", null, "", "B8(year) 2.0 TDI");
            idf("2021 Cupra Leon 2.0 TSI VZ2", null, "", "KL(year) 2.0 TSI");
            {   // "BMW E46 coupe" has no "3 Series" in it - the chassis code says which model
                string mk2, md2;
                deals.DetectMakeModel("2003 BMW E46 coupe 5 speed", out mk2, out md2); check(md2 == "3 Series", "model from chassis code (E46 -> 3 Series): " + md2);
                deals.DetectMakeModel("Mercedes W204 estate", out mk2, out md2); check(md2 == "C-Class", "model from chassis code (W204 -> C-Class): " + md2);
                deals.DetectMakeModel("VW golf mk5 gti", out mk2, out md2); check(md2 == "Golf", "named model still wins: " + md2);
            }
            idf("2008 Mitsubishi Lancer Evo X FQ-330", null, "", "Evo X FQ-330");
            idf("2014 Skoda Fabia 5J 1.2 TSI Monte Carlo", null, "", "5J 1.2 TSI");
            idf("2004 Vauxhall Astra 1.6", null, "£1,600 ono, 120k miles", "G/H(year) 1.6");
            idf("2005 Porsche 911", null, "£993 deposit taken", "996/997(year) -");
            var fs = Settings.Defaults();
            fs["min_year"] = null;
            fs["makes"] = new List<string> { "BMW" };
            fs["chassis"] = new Dictionary<string, object> { { "BMW", new List<string> { "E46" } } };
            fs["variants"] = new Dictionary<string, object> { { "BMW", new List<string> { "320Cd", "330Ci" } } };
            var saveDeals = App.Deals; App.Deals = deals;
            Func<string, string, bool> passes = (title, desc) =>
            {
                string mk, md; deals.DetectMakeModel(title, out mk, out md);
                var l = new Listing { id = title + desc, title = title, description = desc, make = mk, model = md, year = Parsing.ParseYear(title) };
                return Deals.PassesSearchFilters(l, fs);
            };
            check(passes("2003 BMW 320Cd", "") && passes("2002 BMW 330ci", "") && !passes("2003 BMW 318i", "")
                  && !passes("2009 BMW 320Cd", "") && passes("2003 BMW 3 Series", ""), "filter E46 + 320Cd/330Ci (engine not stated shown by default)");
            fs["include_unknown_variant"] = false;
            check(!passes("2003 BMW 3 Series", "") && passes("2003 BMW E46 320cd coupe", ""), "engine-not-stated hidden when you untick it");
            fs["include_unknown_variant"] = true; fs["max_price"] = 4000;
            check(Deals.FilterReason(new Listing { id = "w1", title = "2008 BMW 320d", make = "BMW", model = "3 Series", year = 2008 }, fs) == "other_chassis"
                  && Deals.FilterReason(new Listing { id = "w2", title = "2003 BMW 318i", make = "BMW", model = "3 Series", year = 2003 }, fs) == "other_engine"
                  && Deals.FilterReason(new Listing { id = "w3", title = "2003 BMW 320d", make = "BMW", model = "3 Series", year = 2003, price = 5000 }, fs) == "price_high",
                  "why-not reasons (E90 = other generation, 318i = other engine)");
            var lenientCar = new Listing { id = "x1", title = "2003 BMW 3 Series", make = "BMW", model = "3 Series", year = 2003 };
            check(Deals.PassesSearchFilters(lenientCar, fs, true), "unknown engine still gets its listing read");
            App.Deals = saveDeals;

            // ---- human-like scheduling ----
            var hs = Settings.Defaults(); hs["browsing_style"] = "balanced";
            var hb = Human.For(hs);
            var from7 = new TimeSpan(7, 0, 0); var to2330 = new TimeSpan(23, 30, 0);
            var noon = new DateTime(2026, 12, 9, 12, 0, 0);
            var gaps = new List<double>(); bool onHour = false, quiet = false; int breaks = 0;
            for (int i = 0; i < 2000; i++)
            {
                string note; var n = hb.NextCheck(noon, 60, from7, to2330, out note);
                gaps.Add((n - noon).TotalMinutes);
                if (n.Minute == 0 && n.Second < 60 && n.Minute == 0) onHour |= n.Minute == 0;
                if (!Human.IsActive(n, from7, to2330)) quiet = true;
                if (note.StartsWith("taking a break")) breaks++;
            }
            var normal = gaps.Where(g => g < 80).ToList();
            Console.WriteLine("     hourly checks from noon: " + normal.Min().ToString("0") + "-" + normal.Max().ToString("0") +
                              " min apart, breaks " + breaks + "/2000, distinct minutes " + gaps.Select(g => (int)g).Distinct().Count());
            check(!onHour && !quiet && normal.Min() >= 41 && normal.Max() <= 80 && breaks > 60 && breaks < 220, "random check times (no :00, no quiet hours, ~7% breaks)");
            bool allMorning = true;
            for (int i = 0; i < 500; i++)
            {
                string note; var n = hb.NextCheck(new DateTime(2026, 12, 9, 23, 0, 0), 60, from7, to2330, out note);
                if (!(n.Date == new DateTime(2026, 12, 10) && n.TimeOfDay >= new TimeSpan(7, 4, 0) && n.TimeOfDay < new TimeSpan(8, 30, 0))) allMorning = false;
            }
            check(allMorning, "late-night check moves to a random time after 7am next morning");
            check(Human.IsActive(new DateTime(2026,1,1,1,0,0), new TimeSpan(22,0,0), new TimeSpan(6,0,0)) &&
                  !Human.IsActive(new DateTime(2026,1,1,12,0,0), new TimeSpan(22,0,0), new TimeSpan(6,0,0)) &&
                  Human.IsActive(new DateTime(2026,1,1,3,0,0), from7, from7), "active hours across midnight / always-on");
            var pauses = Enumerable.Range(0, 3000).Select(_ => Human.PauseMs(1.5, 5) / 1000.0).OrderBy(p => p).ToList();
            double med = pauses[1500];
            Console.WriteLine("     pauses 1.5-5s: min " + pauses[0].ToString("0.0") + " median " + med.ToString("0.0") + " max " + pauses.Last().ToString("0.0"));
            check(pauses[0] >= 1.5 && med < 3.0 && pauses.Last() <= 12.5, "human-like pauses (mostly short, sometimes long)");
            check(Human.For(new Dictionary<string, object> { {"browsing_style", "careful"} }).Tabs == 1 && hb.Tabs == 2, "browsing styles");
            Console.WriteLine(fails == 0 ? "ALL PASSED" : fails + " FAILED");
            return fails == 0 ? 0 : 1;
        }

        /// <summary>--demo --uitest : open the dashboard window (headless) and check it talks to the app.</summary>
        public static int UiTest()
        {
            App.Worker.RequestRefresh(true);
            Thread.Sleep(1500);
            if (!UiWindow.OpenNow()) return 1;
            var b = UiWindow.Current;
            b.Send("Emulation.setDeviceMetricsOverride", new Dictionary<string, object> {
                {"width", 1440}, {"height", 950}, {"deviceScaleFactor", 1}, {"mobile", false} });
            Console.WriteLine("bring to front (window already open): " + UiWindow.OpenNow());
            b.Send("Page.reload");
            Thread.Sleep(5000);
            Console.WriteLine("count: " + b.Eval("document.querySelector('#count').textContent"));
            Console.WriteLine("live: " + b.Eval("[...document.querySelectorAll('.live-stats div')].map(d=>d.innerText.replace(/\\n/g,' ')).join(' | ')"));
            Console.WriteLine("js errors: " + b.Eval("window.__errs || 'none'"));
            Console.WriteLine("status: " + b.Eval("document.querySelector('#statusTxt').textContent"));
            b.Eval("document.querySelector('#refreshBtn').click()");
            Thread.Sleep(2500);
            Console.WriteLine("status after refresh: " + b.Eval("document.querySelector('#statusTxt').textContent"));
            File.WriteAllBytes(Path.Combine(Path.GetTempPath(), "cdf-ui.png"), b.Screenshot());
            b.Eval("document.querySelector('#tabs button[data-v=\"all\"]').click()");
            Thread.Sleep(800);
            Console.WriteLine("all tab: " + b.Eval("document.querySelector('#count').textContent"));
            File.WriteAllBytes(Path.Combine(Path.GetTempPath(), "cdf-ui-all.png"), b.Screenshot());
            var allCount = b.Eval("document.querySelector('#count').textContent") as string ?? "";
            var errs = b.Eval("window.__errs ? String(window.__errs) : 'none'") as string;
            b.Close();
            bool ok = allCount.Contains("car") && errs == "none";
            Console.WriteLine(ok ? "UITEST PASS" : "UITEST FAIL (count='" + allCount + "', js errors=" + errs + ")");
            return ok ? 0 : 1;
        }

        /// <summary>--demo --reconnecttest : drop the window's connection (like sleep) and check it heals.</summary>
        public static int ReconnectTest()
        {
            UiWindow.StartKeepAlive();
            if (!UiWindow.OpenNow()) return 1;
            Thread.Sleep(5000);
            var b1 = UiWindow.Current;
            Console.WriteLine("before: " + b1.Eval("document.querySelector('#count').textContent"));
            b1.DropConnection();                       // what a PC going to sleep does to the link
            Thread.Sleep(1500);
            Console.WriteLine("dropped; connected=" + UiWindow.IsOpen);
            for (int i = 0; i < 30 && !UiWindow.IsOpen; i++) Thread.Sleep(1000);
            Thread.Sleep(6000);
            var b2 = UiWindow.Current;
            var status = b2.Eval("document.querySelector('#statusTxt').textContent") as string ?? "";
            var count = b2.Eval("document.querySelector('#count').textContent") as string ?? "";
            Console.WriteLine("after: connected=" + UiWindow.IsOpen + " count='" + count + "' status='" + status + "'");
            bool ok = UiWindow.IsOpen && count.Contains("car") && !status.Contains("Reconnecting");
            b2.Close();
            Console.WriteLine(ok ? "RECONNECTTEST PASS" : "RECONNECTTEST FAIL");
            return ok ? 0 : 1;
        }

        /// <summary>--demo --logintest : in-app login against a mock page (CDF_LOGIN_URL).</summary>
        public static int LoginTest()
        {
            if (!UiWindow.OpenNow()) return 1;
            var b = UiWindow.Current;
            b.Send("Emulation.setDeviceMetricsOverride", new Dictionary<string, object> {
                {"width", 1280}, {"height", 800}, {"deviceScaleFactor", 1}, {"mobile", false} });
            Thread.Sleep(2500);
            UiWindow.StartLogin();
            Thread.Sleep(4000);
            Console.WriteLine("1. window shows: " + b.Eval("location.href") + " | bar: " + b.Eval("!!document.getElementById('__cdf_bar')"));
            Console.WriteLine("   Facebook page can't use the app's bridge: " + (b.Eval("typeof window.cdfApi") as string));
            File.WriteAllBytes(Path.Combine(Path.GetTempPath(), "cdf-login.png"), b.Screenshot());
            if (Environment.GetEnvironmentVariable("CDF_TEST_CANCEL") == "1") b.Eval("document.querySelector('#__cdf_bar button').click()");
            else b.Eval("document.getElementById('go').click()");
            Thread.Sleep(7000);
            Console.WriteLine("2. after login, window shows: " + b.Eval("location.href"));
            Thread.Sleep(4000);
            Console.WriteLine("   dashboard talking to app again: " + b.Eval("document.querySelector('#count').textContent"));
            Console.WriteLine("3. cookies handed over: " + UiWindow.LastImportedCookies);
            for (int i = 0; i < 30 && App.Worker.State != "idle"; i++) Thread.Sleep(1000);
            Thread.Sleep(1000);
            var back = (b.Eval("location.href") as string ?? "").Contains("dashboard.html");
            b.Close();
            bool cancelTest = Environment.GetEnvironmentVariable("CDF_TEST_CANCEL") == "1";
            bool ok = back && (cancelTest ? UiWindow.LastImportedCookies == 0 : UiWindow.LastImportedCookies >= 2);
            Console.WriteLine(ok ? "LOGINTEST PASS" : "LOGINTEST FAIL");
            return ok ? 0 : 1;
        }

        /// <summary>--cdptest searchUrl itemUrl : drive a real browser against given pages (for testing).</summary>
        public static int BrowserTest(string[] args)
        {
            var profile = Path.Combine(Path.GetTempPath(), "cdf-cdptest");
            var scraper = new Scraper(profile, Path.Combine(profile, "debug"));
            try
            {
                scraper.Open(true);
                var cards = scraper.Search(args[0], 2, new Random(1), new HashSet<string>(), false);
                Console.WriteLine("cards: " + cards.Count);
                foreach (var c in cards) Console.WriteLine("  " + Json.Write(c));
                if (args.Length > 1) Console.WriteLine("detail: " + Json.Write(scraper.Details(args[1])));
                return cards.Count > 0 ? 0 : 1;
            }
            finally { scraper.Close(); }
        }
    }
}
