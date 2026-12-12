# Car Deal Finder

A Windows app that checks Facebook Marketplace for cars every hour. It filters them by your settings and marks the good deals and the cars with the mechanical faults you choose.

You don't need to install anything. The app runs on the .NET Framework that comes with Windows 10 and 11, and uses Microsoft Edge, which is also built in.

## Install

1. Open the [latest release](../../releases/latest) and download **CarDealFinder-Setup.exe**.
2. Run it. Windows may say "Windows protected your PC", because the app isn't signed. Click **More info**, then **Run anyway**. You'll only see this the first time; updates install without it.
3. Choose whether you want a desktop shortcut and whether it should start with Windows, then click **Install**.
4. Open Car Deal Finder and click **Log in to Facebook**. Facebook's login page opens right inside the app, with a Car Deal Finder bar at the bottom. Log in as normal, including any security code. Once you're in, you go straight back to your tracker and the first check starts. You only do this once.
   - Click **Cancel** on the bar to go back without logging in.
   - Your login is kept on your PC, in the app's own Edge profile. The app never sees or stores your password.
   - If Facebook ever logs you out, the **Log in to Facebook** banner comes back.

The app installs just for you, so no administrator password is needed. To remove it, go to **Settings → Apps → Installed apps → Car Deal Finder → Uninstall**.

## Updates

The app checks this GitHub repo for a newer release when it starts, then every 6 hours.
- **When a new version is found:** you get a notification, and the app downloads it, checks its SHA-256 fingerprint and installs it. Your settings, listings and Facebook login are kept.
- **If a check is running:** the app waits for it to finish before updating, then reopens itself.
- **To update yourself instead:** turn off **Install updates automatically** under **Advanced**. You'll then get an **Update now** button.
- **To check straight away:** use **Check for updates** in the tray menu or under **Advanced**.

## Releasing new versions

This is automatic. Every change committed to `main` is built and published as a new release, numbered in order: 1.0.0, 1.0.1, 1.0.2 and so on.
- Installed copies pick up a new release when they next open, or within 6 hours if they're already running.
- Changes that only touch README or docs files don't make a release.
- **Bigger version jumps:** put `#minor` in the commit message for 1.1.0, or `#major` for 2.0.0.
- **A specific number:** if you ever need one, go to **Actions → Build and release → Run workflow** and type it in.

## How fast a check is

A typical check takes about a minute, and cars start appearing on screen within seconds. These settings help:
- **Results show as they're found.** Cars appear in the Live tracker as soon as the search pages are read. Details such as how long a car has been listed, faults and keywords fill in after that.
- **Several listings at once:** listings are read in up to 4 tabs at a time. The default is 3; change it under **Advanced → Listings read at once**.
- **No photos or videos in the background:** the hidden browser skips them, which makes pages much quicker. Your dashboard still shows the photos.
- **Smart scrolling:** results pages are only scrolled until the app reaches cars it already knows from the last check, or the results run out.

## Account safety: browsing like a person

To keep the risk to your Facebook account low, the app behaves like someone checking Marketplace now and then:

- **Random times:** "about every hour" means roughly every 40–80 minutes, at random minutes, never exactly on the hour. Now and then it skips a check, like someone who got busy.
- **Active hours:** there are no automatic checks overnight. The default is 7:00 to 23:30; change it under **Account safety**. Opening the app or clicking **Refresh now** still checks straight away.
- **Human browsing:** it scrolls with mouse-wheel movements at random spots, spends time reading each listing and scrolls through it, and pauses naturally: mostly short, occasionally longer. Sometimes it opens the Marketplace home page first, shuffles the order of its searches, and doesn't run every search every time.
- **A daily limit:** once it has loaded the day's limit of Facebook pages, it stops until the next morning. You can see today's count under **Account safety**.

**Browsing style** (under Account safety):

| Style | Tabs | Pages per day | A typical check |
|---|---|---|---|
| Careful | 1 | 300 | about 8 minutes, lowest risk |
| Balanced (default) | 2 | 600 | about 3–4 minutes |
| Fast | 3 (see Advanced) | 1,200 | about 2 minutes |

## Runs in the background, keeps tracking

- **In the background:** Car Deal Finder starts with Windows and runs in the tray (the car icon by the clock). It keeps checking even when its window is closed. You can turn **Start with Windows** off from the tray menu. If the app ever crashes, it restarts itself.
- **After sleep:** when your PC wakes up, the app reconnects its window and catches up with a check if one was missed. If the dashboard ever loses touch with the app, it keeps retrying until it's back.
- **Every car is followed until it's gone:** your saved cars, Top picks and matches are kept in `listings.json` in the data folder. It's reloaded each time the app starts. Each car is re-checked about once a day: whether it's still for sale, whether the price has changed and how long it's been listed. Cars aren't dropped just because they've slipped down the search results; they stay until they're confirmed sold or removed. Sold ones are shown as "Sold / removed" for a week.
- **Alerts:** you get a notification when a saved car or Top pick **drops in price** or **sells**. Each car shows when it was last verified.

## When things go wrong

The app is built to cope on its own:
- **Facebook limits your account** ("temporarily blocked", security check): checks pause for 6 hours, then longer if it happens again, and you get a notification.
- **No internet:** it tries again in 10 minutes, quietly.
- **A check fails:** it tries again in 10 minutes. A check that hangs is stopped after 15 minutes.
- **Facebook changes its pages:** a warning appears if prices or listing details stop being read properly.
- **Power cut while saving:** your listings and settings are restored from an automatic backup.
- **Create diagnostics report** (Advanced, or the tray menu) does a quick trial read of Facebook and writes a one-page report you can send.

Every release is tested on a real Windows PC with Microsoft Edge before it's published:
- **Self-tests** of the app's logic.
- **A full check** against a pretend Marketplace.
- **The dashboard window.**
- **The in-app login.**
- **Installing and uninstalling.**

If any test fails, the release isn't published.

### Live tracker layout
1. **Top picks** at the top: the stand-out deals.
2. **Matches everything:** cars that pass all your filters.
3. **Everything else found:** every other car from recent checks (the last 2 days), each with a badge saying which filter it misses, such as "✕ Other generation (E90)", "✕ Over £4,000" or "✕ Engine not ticked (318i)". The other tabs still show only your matches.

## Chassis codes and engines

This works for **all 520 models of all 51 makes**: about 1,100 generations and 3,400 engines and trims. After you pick a make and model, you can also pick:
- **Chassis or generation,** shown with their years. For example BMW **E36 / E46 / E90 / F30**, VW Golf **Mk4 / Mk5**, Mercedes **W203 / W204**, Vauxhall Astra **G / H**, Mazda MX-5 **NA / NB**, Porsche **996 / 997** and Audi A4 **B6 / B7**.
- **More generations:** Skoda Octavia **1U / 1Z / 5E / NX**, Seat Leon **1M / 1P / 5F / KL**, Vauxhall Corsa **B–F**, Nissan Qashqai **J10 / J11 / J12**, Hyundai i30 **FD / GD / PD**, Volvo **P2 / P3 / SPA**, Toyota RAV4 **XA20–XA50** and Range Rover **L322 / L405 / L460**. Where a car has no well-known code it uses **Mk1, Mk2** and so on.
- **Engine or variant.** For example **318i, 320d, 320Cd, 330i, 330Ci**, C220, E320, Golf GTI / GTD, Focus ST, 1.9 TDI, 1.6 CDTi, 1.0 EcoBoost, 1.2 TSI, 2.0 TFSI, D5, vRS, Cupra, SRi, Cooper S, Evo X and FQ-330. The list also picks up engines it has seen on Marketplace for that make.

How it works:
- **Chassis:** if the listing states it ("E46"), that's used. Otherwise it's worked out from the model and year, and the badge says "(by year)".
- **Engine:** comes from the title or the seller's description. "320cd", "320 Cd" and "320CD" all count as 320Cd. A car can show more than one, such as "1.6 CDTi · SRi". Ticking either finds it.
- **Cars that don't say which engine** are shown by default with an **Engine not stated** badge, because most Marketplace titles only say "BMW 3 Series". Untick **Also show cars that don't say which engine** to hide them. Either way, the app opens their listings to find out.
- **Titles with only a chassis code,** such as "BMW E46 touring" or "Mercedes W204 estate", are matched to the right model.
- **Why not more?** Under your matches, a box shows what each filter left out, such as other generations (E90…), engines you didn't tick (318i…) and cars over your max price, with a button to show cars that don't say their engine.
- **Extra Facebook searches** run for what you tick, such as "BMW E46" and "BMW 320Cd".
- **Fairer prices:** a car is compared with others of the same engine (a 320Cd with other 320Cds) when there are enough of them.

To add or change codes and engines, edit `variants.json` in the data folder, then restart the app. When an update brings a bigger built-in list, it replaces that file and keeps your old one as `variants.json.bak`. To stop your edits being replaced, set `"_version"` in your file to a high number, such as 99.

The list is written in a short format in `tools/variants_*.txt` and built with `python3 tools/build_variants.py <version>`.

## Live tracker

The app opens on the **Live tracker** tab. It lists every car that matches everything you've set and updates on its own whenever a check finishes:
- Each new car slides in highlighted.
- The panel at the top shows how many cars match, how many arrived in the last check, how many have been listed for 2+ weeks, and a countdown to the next check.
- **Check every** sets how often it checks: 15 min, 30 min, 1 hour (default) or 2 hours. Checking more often raises the risk to your Facebook account.

### 🔥 Top picks

Stand-out deals among your matches are pinned at the top of the Live tracker, and you get a 🔥 Windows notification the moment one turns up, even if the window is closed. Each pick says why it qualified, for example "26% under typical (6 similar) · listed 4 weeks · price already cut".

Set how picky it is with the **Top picks** setting in the Live tracker:

| Setting | Becomes a Top pick when it is… |
|---|---|
| **Strict** | 25% or more under the typical price, compared against at least 6 similar cars |
| **Balanced** (default) | 18% or more under, or 10% or more under and also listed 2+ weeks, cut in price, low on miles or a quick sale |
| **Relaxed** | 12% or more under, or 5% or more under with one of those extras |
| **Off** | No Top picks and no 🔥 notifications |

A car must also match all your filters, including the fault settings. Picks need at least 4 similar cars to compare prices against, so they start appearing after a few checks. Click ✕ on a pick to remove it from Top picks; it stays in the list below.

Each car also shows:
- **How long it's been for sale.** "Listed 3 weeks ago" comes from the listing itself. "First seen 2 days ago" is used when Facebook doesn't say. The bar fills up the longer it's been for sale.
- **Price cuts** since the app first saw it.
- **Offer ~£X:** a suggested opening offer. It goes lower the longer the car has been listed, if the seller has already cut the price, if they want a quick sale, or if it has faults you can point out. Hover over it to see why. It's a rough guide only.

Useful settings:
- **Listed for at least** (under *What counts as a good deal*): show only cars that have sat for 1 week, 2 weeks or a month.
- **Sort:** choose **Most room to haggle** or **Longest listed**.

Each check also searches **cheapest first**, which finds older listings that a newest-first search misses. It also **re-checks up to 10 cars you're tracking** (saved cars first), so price cuts and sales show up. Sold and pending cars are hidden by default.

## How it runs

- **Opening the app runs a check.** It skips the check if the last one was less than 10 minutes ago. After that it checks on the schedule you set.
- **Closing the window doesn't stop it.** The app stays in the system tray (the car icon by the clock). From there it keeps checking on your schedule and shows a Windows notification when new cars match your filters.
- **Right-click the tray icon** to:
  - open the app
  - check now
  - turn **Start with Windows** on or off
  - open the data folder
  - quit
- **Search settings:** these are in the top half of the left panel. Click **Save & search** to fetch from Facebook with them.
- **Deal and fault options:** these are in the bottom half and apply straight away.
  - The fault modes are: *Ignore*, *Only these* (only cars mentioning the faults you ticked) and *Hide faulty*.
  - Picking a make adds the known problems for that make. For example, picking Ford adds EcoBoost wet belt.
- **Whole UK:** choose "500 miles".
- **Custom location:** if a city in the list doesn't work, open Marketplace in Edge and set your location there. Then copy the word or number after `/marketplace/` in the address bar and paste it into **Custom…**.

## Your data

Everything is kept in `%LOCALAPPDATA%\CarDealFinder`. To open it, use **Open data folder** in the tray menu or in the app's Advanced section. It contains:
- `data\faults.json`: the fault and good-deal keywords. Edit these freely, then restart the app.
- `data\makes_models.json`: the makes and models.
- `log.txt`: what the app did. Look here if something goes wrong.
- `debug\`: a screenshot and the page text, saved when a search finds nothing. Facebook changes its pages from time to time, and these files show what the page looked like.

**Try it without Facebook:** run `CarDealFinder.exe --demo` to see the app with made-up listings.

## Good to know

- **Work computers:** the app runs no web server of its own. However, it does control Edge, and some workplace security software blocks that. If you see a "couldn't open its window" message, that's the cause. The app will work on a home PC. Many workplaces also don't allow Facebook, or automated browsing, on their machines.

- **Typical price** is the median price of similar cars (same model, year ±1) that the finder has already seen. It improves the longer the app runs.
- **Facebook's rules:** automated browsing is against Facebook's terms, and an account that loads lots of pages fast can get restricted. The default settings (hourly checks, short pauses between pages) are deliberately gentle. Don't increase them much.

## Source code (C#)

What's in the repo:
- `src`: the app's C# source code.
- `installer`: the installer script (NSIS).
- `.github/workflows/release.yml`: builds the app and installer, then publishes the release.

To build it yourself:
- **Visual Studio:** open `CarDealFinder.csproj` in Visual Studio 2022 and build.
- **Without Visual Studio:** run `C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe`, which comes with Windows, using the same options as in `build.sh`.

What each file does:

| File | Job |
|---|---|
| `App.cs` | Startup, the tray icon, the app window, start with Windows |
| `Browser.cs` | Drives Edge through its DevTools protocol, without extra libraries |
| `Worker.cs` | Reads Marketplace pages, runs the hourly checks, demo data |
| `Parsing.cs` | Reads listing text and builds Marketplace search URLs |
| `Deals.cs` | Detects make and model, works out typical prices, matches faults and keywords |
| `Store.cs` | Saves listings |
| `Updater.cs` | Checks GitHub for new releases, verifies the download and installs it |
| `Api.cs` | Answers the dashboard's requests. These travel through Edge, so the app runs no web server and opens no network ports. |
| `Resources/dashboard.html` | The dashboard |
