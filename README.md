# LiveActivityApp (Alarm and Auto Tool)

Windows desktop utility that schedules keyboard input into a target window and shows countdown alarms with sound/tray reminders.

**Requirements:** Windows + [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (or Visual Studio 2022 with the **.NET Desktop Development** workload). Does not run on macOS/Linux.

## Clone and run

```bash
dotnet restore
dotnet build -c Release
dotnet run --project LiveActivityApp
```

Or open `LiveActivityApp.sln` in Visual Studio and press F5.

Publish a single-folder Release build:

```bash
dotnet publish LiveActivityApp -c Release -r win-x64 --self-contained false -o .\publish
```

## Features

**Scheduler**
- Pick any visible window, set a full date/time, message, and up to two action tokens (ENTER, CTRL+ENTER, TAB, modifiers + letter).
- Optional delay **between** actions (0.5–5.0 s).
- Start/Stop the engine; add/edit/delete rows while running.
- Tray mode: minimize/close can hide to the system tray (Show / Start-Stop / Exit).

**Alarms**
- Custom message + date/time (including seconds).
- Live countdown; turns coral under 10 seconds.
- When due: sound + tray balloon (if tray visible) and a MessageBox if the main window is shown.

**Notes**
- Typing into an elevated (Admin) target requires running this app as Administrator.
- Schedules and alarms are not persisted across restarts.

## How to use (scheduler)

1. Refresh and select a **Target Window**.
2. Enter the message, optional actions/delay, and schedule time.
3. **Add to Schedule**, then **Start**.
4. Double-click a row to edit. **Stop** anytime.

## Release notes

### v0.1.5
- Overdue schedules run on the next tick (no more 2-second miss window).
- Schedule execution uses async delays so the UI timer stays responsive.
- Fixed `SendInput` INPUT union size for x64; SendKeys fallback escapes special characters.
- Skipped/closed-window rows are removed so the scheduler can auto-stop.
- Alarms alert with sound, tray balloon, and MessageBox when due.
- Locale-invariant delay parsing; dispose process handles on refresh.
- Schedule list shows full date+time; alarm picker includes seconds.
- Docs: `dotnet` build/run path; removed duplicate README.txt.

### v0.1.4
- Window handling and input reliability (clipboard fallback, fuzzy title match, foreground retries).

### v0.1.3
- Alt+Tab and admin focus improvements; more commands while running.

### v0.1.1
- Tray mode and inline schedule editor; richer action tokens and delays.
