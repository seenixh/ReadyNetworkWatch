# Ready Network Watch

> [!IMPORTANT]
> **Ready Network Watch does not monitor your entire network's traffic.** It only monitors the traffic of the PCs it is installed on: the PC running the app, and each PC running its companion app. Other devices on your network (phones, TVs, consoles, smart-home devices, and PCs without the app or its companion) aren't monitored.

A Windows app that watches every connection your PC makes, puts each remote server on a zoomable world map, and turns the history into reports. It also has a small desktop widget.

Everything stays on your PC. Ready Network Watch doesn't upload what it records.

**Download:** [latest release](https://github.com/seenixh/ReadyNetworkWatch/releases/latest) · **Source:** [github.com/seenixh/ReadyNetworkWatch](https://github.com/seenixh/ReadyNetworkWatch) · **Problems and ideas:** [issues](https://github.com/seenixh/ReadyNetworkWatch/issues)

![The world map: every server the PC talks to, with arcs from your location and the servers active now](docs/screenshots/dashboard.png)

<p>
  <img src="docs/screenshots/widget.png" width="380" alt="The desktop widget: a live mini map, speeds, data used this month and the busiest connections">
  <img src="docs/screenshots/widget-speed-tests.png" width="380" alt="The widget with speed tests showing instead of the map, during an internet test">
</p>

*The desktop widget, with its live map (left) and with speed tests in place of the map (right).*

All screenshots show demo mode (generated sample traffic). More in [Screenshots](#screenshots).

## What it shows

- **World map**: every server your PC talks to, shown as a dot. Size = data volume, brightness = activity. Arcs run from your location, and moving particles show data flowing (blue = download, orange = upload). Dots that crowd together merge into numbered clusters. Click one to zoom in, or to fan out servers that share a location. Hover any dot to see the host name, company, city, apps, ports, bytes each way, speed and first/last seen. The time filter switches between live, 15 min, 1 h, session, today, 7 days and 30 days. Right-click the map to set your own location.
- **Connections**: a live table of which app is talking to which server, with state, data, speed and duration. Inbound connections are marked **IN**. Filter, sort, or click a row to see everything about that server.
- **Apps**: every program that used the network, with its publisher and signature status (signed / unsigned), data and share of traffic. Each app has its own page with a timeline, a map of where it connects, its top servers, countries and ports, and a button to block it in Windows Firewall.
- **Reports** (last hour → 30 days or a custom range): totals, a bandwidth timeline (with a table view), top apps, traffic by network, destination categories (streaming, ads & tracking, cloud…), TCP vs UDP, a country map with a list, an **app → country flow diagram**, companies/networks, domains, a weekday × hour **busy-times heatmap**, services and ports, first-time apps, new servers and alerts. You can export to CSV or print to PDF.
- **Network**:
  - **Data used this month**: internet traffic since your billing day, with an optional monthly allowance. You get alerts at 80% and 100%, a daily chart with a "daily budget" line, and a forecast for the whole month. The sidebar and the widget show the same meter.
  - **Speed tests**:
    - *Internet*: download, upload, ping and ping under load, measured by [M-Lab](https://www.measurementlab.net) (NDT7). You can pick which adapter to test through.
    - *Wi-Fi and Ethernet*: ping, jitter and loss to your router for each connection, with link speed, Wi-Fi band and signal.
    - *To another PC*: raw speed across your local network to a second PC running Ready Network Watch. On that PC, turn on **Let another PC test this one**, then type the 6-digit code it shows.
  - **Traffic by network**: today, 7 days and 30 days split by the network the data went over, such as a named Wi-Fi network, Ethernet or a VPN.
  - **Adapters**: each connected adapter with its link speed, Wi-Fi signal and gateway.
  - **Speed test history**.
- **Search**: find a domain, IP address (or the start of one), company, country, city or app anywhere in your history (24 hours → all of it). From the results you can open a server, watch a company or country, or exclude it.
- **Alerts**:
  - a new app went online;
  - a new country was contacted;
  - an upload spike happened (threshold is configurable);
  - an inbound connection arrived from the internet;
  - an unsigned/invalid program used the network;
  - an app talked to a server on a **threat list**;
  - an app connected to a company or country on your **watch list**;
  - your **monthly data** reached 80% or 100%;
  - a newer **location database** was installed.

  Warnings can also pop up as Windows notifications.
- **Threat lists** (its own page, under Alerts in the sidebar; everything off until you turn it on): warn when an app talks to a known-bad server. Built in are the [Spamhaus DROP](https://www.spamhaus.org/blocklists/do-not-route-or-peer/) list (networks run by spammers and cyber-criminals) and the [abuse.ch Feodo Tracker](https://feodotracker.abuse.ch) list (botnet command-and-control servers). You can add your own https lists (IPs, CIDR ranges, host names or hosts files). Turn on the warnings, then choose which lists to use: each list is off by default too, and nothing is downloaded until both are on. Matching servers get a **Blocklisted** badge and a critical alert; one click blocks the IP in Windows Firewall. The page also lists the blocklisted servers the PC talked to this session, and the sidebar counts them in red.
- **Watch list**: get an alert whenever any app connects to a company (for example "Meta") or a country. Add one from Search, a server's details panel or Settings.
- **Desktop widget**: a frameless window whose sections you can turn on and off (right-click the widget, or Settings):
  - a live mini map with one small dot per server (blue = mostly incoming data, orange = mostly outgoing);
  - download and upload speed in a slim strip under the map, with a two-minute chart;
  - the five busiest open connections;
  - the five servers this PC sent the most data to, and the five it received the most from, this session (both off by default);
  - data used this month, with your allowance if you set one.

  The gauge button next to the pin swaps the map for speed tests: the live readout, buttons for the internet and Wi-Fi/Ethernet tests, and your latest results. While the tests show, the button becomes a globe; press it to bring the map back. The PC button shows a monitored PC in the widget instead of this one: pick it from the list (its name replaces the app name, in gold) and pick this PC to go back; the widget remembers the choice. Right-click exclusions then go to that PC, and opening the dashboard opens it on that PC. Hovering a dot shows its details in a card beside the widget, so it doesn't cover the map. Right-clicking a server (a dot or a list row) offers to exclude it, its host name, its app, its company or its country. The pin button keeps the widget on top; unpinned, it is a normal window, or it can sit on the desktop behind your windows. Drag the top edge to move it (it snaps to screen edges). Drag any edge or corner to resize it, up to 880 × 1000. Double-click it to open the dashboard.
- **Themes**: dark, dark gray, medium gray, light gray and light, or follow Windows (Settings → Appearance & units). Each gray has its own chart and map colors, checked to stay readable on that gray (medium gray uses lighter colors for every mark).
- **Settings**: beside the cards is a list of the sections that follows the scrolling; click one to go to it. **Find a setting** above it (Ctrl+F) finds a setting by the words on it, in its description or among its choices, the best matches first. Enter or a click goes to one and outlines it for a moment, the arrow keys go through the results, and Esc clears the search. In a narrow window the list makes way for the settings.
- **Save logs**: puts the app's log and a summary of its setup into one text file, with personal details masked, for tracking down a bug. More under [Saving the logs](#saving-the-logs).
- **Tray icon**: the app's gold up/down mark, full size. Each arrow turns solid black while data moves that way (up = sending, down = receiving) and fades when idle. Paused shows a pause sign; limited mode adds an amber dot. Hover it for current speeds and the top apps.
- **Monitored PCs**: watch other PCs from this one. Install **Ready Network Watch Companion** on another PC (the same installer; choose *Companion*), pair it with a one-time code, and it appears under **Monitored PCs** in the sidebar. Click a PC and every page (map, connections, apps, network, reports, search, alerts, settings) shows that PC; its name is in the page header, the selected PC is in gold, a dot shows whether it is online (hover for its address and when its data last arrived), and a red badge counts its new alerts. Right-click a PC to rename or remove it. More under [Watching other PCs](#watching-other-pcs).
- **Exclusions**: traffic you don't want to see. Exclude an IP address, a host name (which also covers its subdomains), an app, a company or a country from the widget's right-click menu, a server's details panel, an app's page, Search, or **Settings → Exclusions**. Excluded traffic isn't counted, mapped, recorded or alerted on, and reports leave out history recorded before you excluded it. It is not blocked; use a firewall rule for that. Removing an exclusion brings its history back into reports.

## Screenshots

| | |
|---|---|
| ![Connections: which app talks to which server right now](docs/screenshots/connections.png) | ![Apps: every program that used the network, with publisher and signature](docs/screenshots/apps.png) |
| **Connections**: which app is talking to which server, right now | **Apps**: every program that used the network, and how much |
| ![Reports: totals, a bandwidth timeline, top apps and service categories](docs/screenshots/reports.png) | ![Network: data used this month across all PCs, and speed tests](docs/screenshots/network.png) |
| **Reports**: totals, bandwidth over time, top apps and kinds of services | **Network**: this month's data use for all PCs, and speed tests |
| ![Threat lists: the warnings switch, the lists, and blocklisted servers this session](docs/screenshots/threat-lists.png) | ![A monitored PC: the Apps page showing another PC's traffic](docs/screenshots/monitored-pc.png) |
| **Threat lists**: warnings about known-bad servers (off until you turn them on) | **Monitored PCs**: another PC's apps, viewed through its companion |
| ![The world map in the light gray theme](docs/screenshots/theme-light-grey.png) | ![The companion window on another PC, showing a pairing code](docs/screenshots/companion.png) |
| **Themes**: the light gray theme | **Companion**: the window on a monitored PC, with a pairing code |

## Running it

Requirements: Windows 10/11 64-bit and the WebView2 runtime (already included in Windows 11).

Download `ReadyNetworkWatch-Setup-<version>.exe` from the [latest release](https://github.com/seenixh/ReadyNetworkWatch/releases/latest) and run it. Choose the full app, or the companion for a PC you want to watch from another one (see [Watching other PCs](#watching-other-pcs)). The installer isn't code-signed, so Windows SmartScreen may say it "protected your PC"; choose **More info › Run anyway**.

From source (needs the .NET 10 SDK):

```powershell
dotnet run --project src\ReadyNetworkWatch
```

To build a standalone copy in `dist\ReadyNetworkWatch`:

```powershell
.\publish.ps1
```

### Installer

To build `installer\Output\ReadyNetworkWatch-Setup-<version>.exe` (needs [Inno Setup 6](https://jrsoftware.org/isinfo.php)):

```powershell
powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1
```

The script publishes a self-contained build, so the PC you install on doesn't need .NET. It takes the version from `<Version>` in `src\ReadyNetworkWatch\ReadyNetworkWatch.csproj`, and writes `ReadyNetworkWatch-Setup-<version>.exe.sha256` next to the installer for the GitHub release.

Setup installs to `C:\Program Files\Ready Network Watch` and adds a Start menu shortcut (a desktop icon is optional). The **Start when I sign in, with full capture** option is on by default. It creates the same administrator sign-in task as **Settings → Start with Windows**. The task has no time limit and also runs on battery power (Windows would otherwise stop it after 3 days, and not run it on battery); tasks made by versions before 1.6.1 are corrected the next time the app starts with full capture. Starting Ready Network Watch from the Start menu then hands over to that task, so you get full capture without a UAC prompt. Running the installer again upgrades in place.

### Updates

New versions are published as [GitHub releases](https://github.com/seenixh/ReadyNetworkWatch/releases). Each release has the installer and a `.sha256` checksum file for it.

- **Settings → Updates and source code** (in the companion, its window) shows your version, when GitHub was last checked, and a **Check for updates** button. When there's a new version, the card shows its notes with **Download and install**, **Release page** and **Skip this version**. The sidebar and the tray also say so once (not for a skipped version).
- **Download and install** gets the installer and checks it: its size, the published checksum, GitHub's own checksum of the file, that it's the Ready Network Watch installer and that it's newer. Windows then asks for administrator rights. Setup closes Ready Network Watch (the engine too), installs the update with its progress showing, and opens it again on the Updates card, which says whether the update went in, and if not, why. If you decline Windows' prompt, nothing changes and the card says so. History, settings and paired PCs are kept.
- **Updates are installed only when you click Download and install**, because Setup needs administrator rights; the app never installs one by itself or from an elevated background task.
- **Check for updates automatically** (on by default) checks a minute after the app starts and then about once a day. The check is an anonymous request to `api.github.com`; nothing about you, your PCs or your traffic is sent. **Check for updates** still works when it's off.
- **The companion** updates the same way, from its own window. Each PC updates itself; the main PC doesn't update its companions.
- You can always download an installer from the releases page yourself and run it over the installed version. Versions before 1.7.0 install updates their old way (Setup closes the app and starts it again), which still works.

The app used to be called Traffic Atlas. Installing Ready Network Watch over it removes the old program folder, shortcuts, sign-in task and capture sessions, and keeps your firewall blocks. On its first start the app moves your history, settings and location database from `%LOCALAPPDATA%\TrafficAtlas` to `%LOCALAPPDATA%\ReadyNetworkWatch`.

Uninstalling stops the app, removes the sign-in task and startup entry, and ends its capture sessions. It then asks two questions, both defaulting to **No**: whether to also remove the Windows Firewall blocks you made from Ready Network Watch, and whether to delete your history, settings and location database in `%LOCALAPPDATA%\ReadyNetworkWatch`.

### Watching other PCs

On the other PC, run the same installer and choose **Ready Network Watch Companion** on the "What should this PC run?" page (a quiet install takes `/TYPE=companion`). The companion records that PC's traffic on that PC, with the same capture as the full app. It has no dashboard or widget of its own, only a small window and a tray icon that always says who can see the PC.

To pair:

1. On the companion PC, open the companion (or right-click its tray icon) and click **Show a pairing code**. The code works once, for 10 minutes.
2. On the PC with the full app, click **+ Add a PC** under **Monitored PCs** in the sidebar (or in **Settings → Monitored PCs**), pick the PC from the list of companions found on your network (or type its name or IP address), and type the code.

How it works:

- **View only by default.** A paired PC can look at everything but can't change anything. To allow pausing, blocking, exclusions, the watch list, threat lists and alert settings from the main PC, turn on **Allow paired PCs to make changes** in the companion. Appearance, units, the widget, the location database and the monthly allowance always belong to the main PC.
- **Alerts**: a companion's warnings show as Windows notifications on the main PC ("MEDIAPC: …"); clicking one opens that PC's alerts. The Alerts page can show **All PCs** at once, each alert tagged with its PC.
- **Data usage**: the Network page shows this month's internet use for all PCs together, and for each PC. The monthly allowance and its 80% / 100% alerts count all PCs, since they share the connection.
- **Speed tests**: **To another PC** gets a one-click button for each paired PC (no code to type).
- **Location database**: the main PC sends its database to each companion (and each new monthly edition), so companions never download one.
- **Offline PCs**: a companion keeps recording while the main PC can't reach it (PC asleep, off the network). Its traffic shows again when it's back; the sidebar dot turns gray meanwhile. If its address changes, the main PC finds it again on the network.
- The companion starts at sign-in like the full app (same elevated sign-in task), not at boot before anyone signs in.
- The widget shows this PC unless you pick another with its PC button. Its theme, units and layout always belong to the PC it runs on.

### Administrator vs limited mode

| | Run as administrator (**full capture**) | Run normally (**limited mode**) |
|---|---|---|
| Which apps connect where | ✓ | ✓ (polled every second) |
| Bytes sent/received per app, server and connection | ✓ (kernel event tracing) | ✗ (only total PC speed) |
| Host names from your PC's DNS lookups | ✓ | reverse DNS only |
| Block apps / IPs in Windows Firewall | ✓ | ✗ |

In limited mode, a banner offers **Restart as administrator**. **Settings → Start with Windows** creates a sign-in task that already has admin rights, so you don't get a UAC prompt each time.

With full capture, Ready Network Watch runs as two processes. A background engine runs as administrator for the capture. The tray icon, dashboard and widget run as a normal process that talks to the engine over the local web server. Windows doesn't let ordinary programs reach administrator windows, so with this split, software KVMs (such as ReadyKVM), input tools and on-screen keyboards keep working while a Ready Network Watch window has focus. In limited mode everything runs in one process.

### Locations (one-time setup)

Placing servers on the map needs the free **DB-IP Lite** databases (city + ASN, ~70 MB download, ~130 MB unpacked, CC BY 4.0). Install them in **Settings → Geolocation database** (or follow the banner). After that, all lookups run offline. DB-IP publishes a new edition each month. Settings shows which edition you have, and **Update** only downloads when a newer one is available. Turn on **Update automatically** to let the app check every 12 hours and install a new edition when one comes out. Each time, you get an info alert.

### Saving the logs

**Save logs…** is in **Settings → Logs**, in the tray menu, and in the companion's window. It asks where to save, writes one text file there and tells you where it is. The app doesn't send it anywhere.

The file has the app and Windows versions, how the app is set up, the latest errors and warnings, and the log: starts and stops, errors and crashes with their details, and warnings.

Personal details are masked when the log is written, and again when it is saved: names, user and account names, the names of PCs and networks, email, IP and hardware addresses, home folders, locations, IDs and keys. The same name always gets the same tag on a PC, such as `<pc-1a2b>`, so you can still tell which lines belong together. Which servers, apps and places your traffic went to is not in the file. Lines written by versions before 1.8.0 are masked the first time 1.8.0 starts. Masking looks for known names and patterns, so have a look through the file before you give it to anyone.

### Demo mode

To try every screen with realistic sample traffic (stored separately from your real history):

```powershell
dotnet run --project src\ReadyNetworkWatch -- --demo
```

Other flags: `--minimized` (start in the tray), `--devtools` (enable WebView2 dev tools). For testing and screenshots: `--data-dir=<folder>` (or the `READYNETWORKWATCH_DATA` environment variable) runs a separate copy with its own data (for example a main app and a `--companion` side by side), and `--pc-name=<name>` shows that name instead of the computer's. A test copy never uses the sign-in task. When it isn't running as administrator, it can take releases from a test feed (`READYNETWORKWATCH_UPDATE_URL`, which may be on this PC). Installers built with `/DTestDir=<folder>` install into `<folder>\app` for the current user only and change nothing else on the PC, for trying updates with such a copy. `--test-updates=<report file>` runs checks of the update logic that need no network. `--test-logs=<report file>` checks that personal details are masked in the log and the saved file.

## Data & privacy

- Data lives in `%LOCALAPPDATA%\ReadyNetworkWatch`: `history.db` (SQLite), `settings.json`, `geo\` and the log (`readynetworkwatch.log`, with [personal details masked](#saving-the-logs)).
- Minute-level history is kept 3 days and hourly history 365 days. Both can be changed in Settings, where you can also export or delete everything.
- The dashboard is served only on `127.0.0.1` and protected by a random per-install token.
- The app itself makes only these network requests:
  - the update check (api.github.com), a minute after start and once a day, unless you turn it off in Settings → Updates and source code; installers download from github.com only when you choose to install;
  - the location database download (download.db-ip.com), when you start it, or monthly if you turn that on;
  - "detect my location" (api.ipify.org), when you click it;
  - threat lists, once you turn them on: spamhaus.org every 12 hours, feodotracker.abuse.ch every 2 hours, and any list URLs you add;
  - internet speed tests: locate.measurementlab.net picks a nearby M-Lab server, and the test runs against it. **M-Lab publishes every test result as open data, including your public IP address**, so the app asks before your first test (withdraw that in Settings → Data & privacy). It runs at most 20 internet tests a day;
  - reverse-DNS lookups through your normal DNS server (which you can turn off).
- Wi-Fi network names and signal come from Windows, which hides them from apps unless **Let desktop apps access your location** is on (Settings → Privacy & security → Location). The Network page links there when it's off.
- **Companion PCs** answer only on your local network: TCP port 47820 (HTTPS, for paired PCs) and UDP port 47821 (so the main app can find them). Setup adds a Windows Firewall rule, "Ready Network Watch Companion", limited to your local subnet; uninstalling removes it. Pairing uses a one-time 6-digit code (5 tries); the main PC then remembers the companion's own certificate and a random key, so the connection is encrypted and nothing else on the network can pose as either side. The companion keeps only a hash of the key. Traffic history stays on the companion and is read on demand; nothing goes to the internet. **Remove** on either side ends the pairing.
- The full app keeps its paired PCs in `devices.json` and a companion its pairings in `companion.json` (both in the data folder).
- **Let another PC test this one** (for the speed test to another PC) listens on TCP port 47810 for 15 minutes. It adds a Windows Firewall rule that only allows your local subnet, removes the rule when it stops, and accepts only senders that give its one-time code.

## Project layout

```
src/ReadyNetworkWatch/
  Capture/      ETW kernel capture (admin), TCP-table polling (limited), demo generator
  Enrichment/   GeoIP (DB-IP mmdb), DNS/reverse DNS names, process & signature info, classifier
  Core/         traffic engine, SQLite history, report builder, settings, firewall/startup helpers, updates, log and masking
  Web/          local HTTP API (Kestrel) for the UI
  Remote/       companion server (pairing, HTTPS relay, discovery) and the main app's paired-PC manager
  UI/           tray, dashboard window, desktop widget (WebView2)
  wwwroot/      dashboard + widget (plain ES modules, canvas world map, SVG charts)
tools/make_world.py   rebuilds the map outlines from Natural Earth GeoJSON
installer/            Inno Setup script and build-installer.ps1
design/icons/         black-and-gold icon options (SVG) with preview pages; set-2/5-up-down.svg is the one in use
docs/screenshots/     the screenshots in this README (demo mode)
```

Credits: IP geolocation by [DB-IP](https://db-ip.com) (CC BY 4.0). Country outlines from [Natural Earth](https://www.naturalearthdata.com) (public domain). Threat lists from [The Spamhaus Project](https://www.spamhaus.org) (DROP) and [abuse.ch](https://abuse.ch) (Feodo Tracker, CC0). Internet speed tests by [Measurement Lab](https://www.measurementlab.net) (NDT7). Built with Microsoft.Diagnostics.Tracing.TraceEvent, MaxMind.Db, Microsoft.Data.Sqlite and WebView2.

## Contributors

- **seenixh**: creator and maintainer.
- **Claude** (Anthropic's AI model, working in Claude Code): co-developer of the app's design, code and documentation.
