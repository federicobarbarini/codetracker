# CodeTracker

> [Leggi in italiano](README.it.md)

Complete time tracking system for development teams, with coding time calculated **per Git commit**. Multiple clients send data to a central server:

```
┌─────────────────┐     heartbeats + commit     ┌──────────────────┐
│  VS Code ext.   │ ──────────────────────────► │                  │
└─────────────────┘        (HTTP, API key)      │  Central Server  │──► SQL Server
┌─────────────────┐                             │  ASP.NET :8443   │
│ Visual Studio   │ ──────────────────────────► │  + web dashboard │
│ ext. (VSIX)     │                             └──────────────────┘
└─────────────────┘                                      ▲
┌─────────────────┐   time on sites + GitHub issues      │
│ Browser ext.    │ ─────────────────────────────────────┤
│ (Chrome/Firefox)│   ◄── tracked sites list (GET /api/tracked-sites)
└─────────────────┘                                      │
┌─────────────────┐   time from prompt sessions          │
│ Claude Code     │ ─────────────────────────────────────┘
│ (terminal hook) │
└─────────────────┘
```

**How it works.** Extensions send a "heartbeat" (timestamp, project, repo, branch, file, language) when they detect activity in the editor, with a 2-minute throttle per file. When a new commit is detected, it is reported to the server, which assigns all unassigned heartbeats for that user/repo/branch to the commit and calculates its duration using the WakaTime-style timeout algorithm (gaps > 15 minutes are not counted). Data stays entirely on your server.

---

## 1. Central Server (`server-aspnet/`)

Server in C# (.NET 8, minimal API) on **Microsoft SQL Server**, with **HTTPS** and **application logging to the database** reset monthly. Everything is configured in `appsettings.json`. Exposes the web dashboard and APIs used by the extensions.

- Web dashboard: `https://server:8443/` (login with your own API key)
- Main APIs (`X-Api-Key` header required):
  - `POST /api/heartbeats` — batch of heartbeats
  - `POST /api/commits` — reports a commit, returns the calculated duration
  - `GET /api/report/commits?days=30&repo=...&user_name=...` — commits with durations for the whole team
  - `GET /api/report/issues?days=30` — time per issue, split into *coding* (commits) and *browsing* (browser extension)
  - `GET /api/report/summary?days=7` — totals per user and project
  - `GET /api/today` — today's total (used by the status bar)
  - `GET /api/tracked-sites` — list of sites the browser extension should track

Database setup (once, from SSMS or sqlcmd):

```sql
CREATE DATABASE CodeTracker;
CREATE LOGIN codetracker WITH PASSWORD = 'AStrongPassword!';
USE CodeTracker;
CREATE USER codetracker FOR LOGIN codetracker;
ALTER ROLE db_owner ADD MEMBER codetracker;  -- or more granular permissions
```

Tables (`users`, `heartbeats`, `commits`, `server_log`) are created automatically on first startup.

Configuration in `appsettings.json`:

- `ConnectionStrings:Default` — connection string (SQL auth or Integrated Security).
- `Kestrel:Endpoints:Https` — URL and PFX certificate. For a development certificate: `dotnet dev-certs https -ep codetracker.pfx -p <password>`; in production use a corporate certificate. If you don't need the plain HTTP endpoint, remove the `Http` entry.
- `DbLog` — log to the `dbo.server_log` table: `Enabled`, `MinimumLevel`, `MonthlyReset` (monthly reset), `ResetDayOfMonth` (day it triggers), `FlushSeconds` (buffer write frequency).
- `TrackedSites` — sites tracked by the browser extension, communicated to clients via `GET /api/tracked-sites`. Each entry has `domain` (subdomains included), `type` (`github` for issue/PR linking from the URL, `plain` for time counting only) and `label` (name shown as "project"). Adding/removing a site here and restarting the server enables/disables it across all installed extensions.

Startup:

```bash
cd server-aspnet
dotnet run -- add-user "John Smith"   # creates a dev and prints the API key
dotnet run -- list-users
dotnet run                             # HTTPS on :8443 (+ HTTP :8077)
```

For deployment: `dotnet publish -c Release` and start the executable as a service (systemd or Windows Service). In the extensions set the URL `https://server:8443`; with self-signed certificates clients must trust the certificate (install it among the trusted CAs on dev machines).

## 2. VS Code Extension (`vscode-extension/`)

Already compiled and packaged: install `codetracker-1.1.0.vsix` via *Extensions → ⋯ → Install from VSIX*, or:

```bash
code --install-extension codetracker-1.1.0.vsix
```

Then in settings (`Ctrl+,`, search for "codetracker"):

- `codetracker.serverUrl` → `http://server:8077`
- `codetracker.apiKey` → the developer's personal API key
- `codetracker.trackWindowFocusTime` (default **on**) → also counts time when the VS Code window is focused, not just file editing: this includes Copilot/AI chat, reading and navigation. Disable to count only file edits.

The status bar shows today's coding time; the *CodeTracker: open team dashboard* command opens the dashboard. Commits are detected via VS Code's built-in Git extension.

To recompile from source: `npm install && npm run compile`, then `npx vsce package`.

## 3. Visual Studio Extension (`vs-extension/`)

Full C# source (VSIX for Visual Studio 2022, .NET Framework 4.7.2). **Must be built on Windows**: open `CodeTracker.VS.csproj` in Visual Studio with the *Visual Studio extension development* workload installed and build in Release → you get `bin/Release/CodeTracker.VS.vsix` to distribute to the team (double-click to install).

Configuration for each developer, file `%APPDATA%\CodeTracker\config.json`:

```json
{ "serverUrl": "http://server:8077", "apiKey": "ct_xxxxxxxx" }
```

Commits are detected by watching the reflog (`.git/logs/HEAD`), so it works with any git client (command line, Team Explorer, etc.).

## 4. Browser Extension (`browser-extension/`) — Chrome and Firefox

Single **Manifest V3** extension for Chrome and Firefox (109+). Tracks time spent on server-configured sites (`TrackedSites` in `appsettings.json`, downloaded via `GET /api/tracked-sites`) and, on `github` type sites, links time to issues/PRs by reading the URL (`github.com/owner/repo/issues/123` → repo `owner/repo`, issue `123`). Browsing time appears in the per-issue report alongside commit coding time (see the "Time per issue" section of the dashboard).

How it works: a service worker sends a heartbeat approximately every minute while the browser window is focused and the user is active (tracking stops after 60s of inactivity), as well as on tab/navigation changes. Heartbeats are queued and resent if the server is momentarily unreachable. No *content script* is installed: the extension only reads the URL of the active tab, never the page content.

Development installation:

- **Chrome/Edge**: `chrome://extensions` → *Developer mode* → *Load unpacked* → select the `browser-extension/` folder.
- **Firefox**: `about:debugging#/runtime/this-firefox` → *Load Temporary Add-on* → select `browser-extension/manifest.json`.

Configuration (extension icon → *Settings*):

- *Server URL* → e.g. `https://server:8443`
- *API key* → the same personal API key used by the VS Code extension

The *Save and verify* button checks the connection and shows the list of tracked sites received from the server. The popup shows time tracked today.

## 5. Tracking Claude Code from Terminal (`claude-code-hook/`)

Claude Code used in the terminal (including inside VS Code) is not seen by either the editor extension (which only watches editor events) or the browser extension. To track it, **Claude Code hooks** are used: on every `UserPromptSubmit`, `PostToolUse` and `Stop`, `heartbeat.js` is launched, which retrieves repo/branch from the current folder via git and sends a heartbeat with `editor: "claude-code"`. Not being `browser`, the server attributes it to the commit/issue as normal development time, adding up without double-counting to the editor heartbeats (duration is based on the time span, not the number of heartbeats). A 2-minute throttle per repo avoids redundant rows.

Installation on a PC (requires Node.js and git in PATH):

```bat
cd claude-code-hook
install-hook.bat "http://server/CodeTracker" "ct_your-api-key"
```

The installer (`install-hook.bat` → `install.js`) is idempotent and:

- copies `heartbeat.js` to `%APPDATA%\CodeTracker\` (stable location, independent of the repo path);
- saves `serverUrl` and `apiKey` to `%APPDATA%\CodeTracker\config.json` (the same file used by the Visual Studio extension);
- registers the three hooks in `%USERPROFILE%\.claude\settings.json` without touching other settings and without duplicating if already present.

Without arguments, `install-hook.bat` asks for URL and API key interactively. After installation, restart Claude Code (or open `/hooks` once) to activate tracking.

## Notes and Limitations

- Duration per commit is an estimate of activity *in the editor*. With `codetracker.trackWindowFocusTime` on (default) it also includes time with the VS Code window focused (AI chat, reading); it does not include browser searches, meetings, or design work. Note: window focus mode counts foreground time even if you're not typing, so it may include brief pauses with the window still focused.
- The first commit after installation absorbs all the time tracked so far on the branch.
- If a developer works offline, heartbeats stay in the queue and are resent as soon as the server becomes reachable again (within the session).
- Privacy: only relative file paths and metadata are sent, never the code content.
