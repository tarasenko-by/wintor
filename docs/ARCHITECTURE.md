# Architecture

A map for contributors: where things live and how data flows. The rules are in [AGENTS.md](../AGENTS.md),
the look in [DESIGN.md](DESIGN.md).

## Three layers

```
Wintor.App  (WinUI 3: views, view models, services)
    │  uses only ITorrentEngine and the records from Core
    ▼
Wintor.Core  (plain .NET: ITorrentEngine, snapshots, formatting, parsing — no UI, no MonoTorrent)
    ▲
    │  implements ITorrentEngine
Wintor.Engine.MonoTorrent  (the only place that references MonoTorrent)
```

You can work on one layer without knowing the others. A new engine feature is: a method or a field in
`Core`, its implementation and test in `Engine.MonoTorrent`, then the UI in `App`.

| Where | What |
|---|---|
| `Core/ITorrentEngine.cs` | Everything the app can ask the engine: add, start, pause, remove, details, limits, priorities |
| `Core/TorrentSnapshot.cs` | Immutable state of one torrent at one moment — what the table shows |
| `Core/TorrentDetails.cs` | Files, peers, trackers and piece maps for the details pane |
| `Core/TorrentProblem.cs` | Failures the UI can explain (files missing, disk full, no access) |
| `Core/SpeedSchedule.cs` | Which pair of speed limits applies now: the schedule, the choice made by hand, clock and time zone changes |
| `Core/KeepAwakeWatch.cs` | When the PC must not go to sleep by itself; `App/Services/KeepAwakeService` asks Windows |
| `Core/FolderInbox.cs` | Which .torrent files of the watched folder are to be added; `App/Services/WatchFolderService` lists the folder and adds them |
| `Core/ITorrentCreator.cs`, `TrackerList.cs` | Making a .torrent: the request and its checks; implemented by `Engine.MonoTorrent/MonoTorrentCreator.cs`, apart from the engine |
| `Core/TorrentQuery.cs`, `Formatting.cs`, `TorrentInput.cs`, `RateMeter.cs` | Filtering/sorting, human-readable sizes and speeds, magnet/file detection, payload speed |
| `Engine.MonoTorrent/MonoTorrentEngine.cs` | The adapter: state files, start/pause bookkeeping (many torrents side by side; `StartStopRooms` keeps starts and stops apart), mapping MonoTorrent types to Core records |
| `Engine.MonoTorrent/MonoTorrentEngine.Checking.cs` | "Check files": one torrent at a time, back to its earlier state afterwards |
| `Core/FilesMove.cs`, `Engine.MonoTorrent/MonoTorrentEngine.Moving.cs`, `TorrentPaths.cs` | "Move to another folder": what happens to the files, the order of steps with the torrent, and MonoTorrent's paths (set by reflection: its own `MoveFilesAsync` loses the folder and hides errors) |
| `Engine.MonoTorrent/MonoTorrentEngine.Trackers.cs` | Trackers the user added or removed, made again at every launch. Addresses may hold personal keys and never go into the log |
| `Core/SeedingLimit.cs`, `Engine.MonoTorrent/MonoTorrentEngine.Seeding.cs` | Counts what torrents seeded over all sessions and pauses them at their limit |
| `App/Services/SeedingLimitService.cs` | The general seeding limit from Settings: tells the engine once the user has stopped changing it |
| `Engine.MonoTorrent/Network` | `NetworkGate`: the only source of the engine's sockets and DNS answers, tied to the chosen adapter or not. `EngineNetwork` watches the adapter, closes the gate at once when it goes away and has the adapter hold and resume its torrents. `Socks5Tunnel` is the way through a proxy: the gate opens only once the proxy has accepted Wintor, closes when it stops answering, and gives out no UDP, listening sockets or DNS answers meanwhile. Never create a `ClientEngine` without its `Factories` |
| `Core/Network/INetworkHttp.cs` | The app's own HTTP requests (feeds, .torrent files) through the torrents' network: `GetClient()` is null while that network is closed, `Restored` says when to try again. Never use a plain `HttpClient` for them. Implemented by `Engine.MonoTorrent/Network/EngineHttp.cs` |
| `Core/Feeds` | `FeedService` owns the feeds, rules and history, and decides what is due and what a rule may add: never the same torrent twice, nor one the user removed. `FeedParser` reads untrusted XML (no DTDs, no external entities), `FeedDownloader` limits size and redirects and allows only http and https. It adds torrents through `IFeedTarget` |
| `App/Services/FeedHost.cs`, `FeedTarget.cs`, `DemoFeeds.cs` | When feeds are checked (a timer, the network coming back); how a torrent from a feed is added (folder, label, paused, queue) with one notification per batch; the feeds of `--demo`, without a network |
| `Core/Network/IpFilterFile.cs`, `App/Services/IpFilterService.cs` | The list of blocked addresses: Wintor's own copy of the chosen file, read off the UI thread; until it is read, `AppSettings.ToEngineOptions` blocks everyone |
| `App/Services/ConnectionService.cs`, `ProxyPassword.cs` | The chosen network adapter and proxy (its password is in Windows' `PasswordVault`, never in `settings.json` or the log), and why torrents have no network, in words; `MainWindow` shows it above every page |
| `App/ViewModels` | `TorrentsViewModel` (the table, filters, labels, queue), `TorrentDetailsViewModel`, `SettingsViewModel`, `FeedsViewModel` |
| `App/Views` | Pages and dialogs; dialogs and pickers live in code-behind |
| `App/Services` | Settings, strings, dialogs, tray icon, notifications, theme/backdrop, shell helpers |
| `App/Controls` | Small custom controls: piece bar, speed graph, splitter, column resizer |
| `App/Icons` | Hugeicons rendered as `PathIcon`s; `HugeIcons.g.cs` is generated by `tools/Wintor.IconTool` |

## Data flow

The engine is not observed through events. `TorrentsViewModel` asks for `GetSnapshots()` once a second
(a `DispatcherQueueTimer`, so it runs on the UI thread) and updates its rows **in place**: one
`TorrentItemViewModel` per torrent, kept by id, so the list never flickers and selection survives.
The details pane does the same with `GetDetailsAsync` for the selected torrent only.

Commands go the other way: a view model calls the engine (`StartAsync`, `SetSpeedLimitsAsync`, …) and then
refreshes right away instead of waiting for the next tick.

## State on disk

All under the app's local data folder (`AppSettings` knows the path):

| File | Owner | Holds |
|---|---|---|
| `settings.json` | `AppSettings` | Preferences, labels and their colors, queue order and download limit, column layout, network adapter, proxy without its password, IP filter, files already seen in the watched folder |
| `settings.json.bak` | `AppSettings` | The settings before the last save (`Core/SafeFile`), used when `settings.json` cannot be read: losing it would lose the VPN choice too |
| `ipfilter.txt` | `IpFilterService` | Wintor's copy of the IP filter list; the original may be moved or deleted |
| `feeds/feeds.json`, `items-*.json` | `Core/Feeds/FeedStore` | Feeds and rules; the last items of each feed |
| `feeds/history.json` | `Core/Feeds/FeedStore` | What was added from feeds, so that nothing comes twice |
| `engine.state` | MonoTorrent | The torrents themselves (restored on launch) |
| `cache/` | MonoTorrent | Fast-resume data, magnet metadata, DHT nodes |
| `paused.txt` | engine adapter | Ids the user paused — MonoTorrent restores everything as stopped |
| `queued.txt` | engine adapter | Ids waiting in the download queue, kept stopped on launch (the app's `DownloadQueue` decides when they start) |
| `checks.txt` | engine adapter | Ids whose files are being checked at the user's wish; the check starts again on launch |
| `trackers.json` | engine adapter | Trackers added to or removed from a torrent by the user — MonoTorrent reads them from the .torrent at every launch |
| `seeding.json` | engine adapter | Bytes uploaded and time seeded per torrent, its own seeding limit and whether that stopped it. Saved every minute |
| `moves.json` | engine adapter | Files on their way to another folder: written before each step, so that the next launch finishes the move or takes it back |
| `had-data.txt` | engine adapter | Ids that had downloaded data, to notice when their files were deleted |
| `download-order.txt` | engine adapter | Torrents set to download in order or first and last pieces first — MonoTorrent does not save it |

State is saved on every change and on a graceful exit (`wintor --quit`, tray → Exit). Killing the process
can lose the last few seconds of progress, which a recheck recovers.

## Process model

- **Single instance** (`Program.cs`): a second launch — a `.torrent` double-click, a `magnet:` link, the Start
  menu — is redirected to the running instance and routed in `App.Route`. Two instances would overwrite each
  other's state.
- Closing the window hides it; Wintor keeps seeding in the notification area (`TrayIcon`).
- Packaged as MSIX (`Package.appxmanifest`): file and protocol associations, the `wintor` execution alias,
  start with Windows.

## Tests

- `tests/Wintor.Core.Tests` — pure logic, fast.
- `wintor --demo --fault=enqueue:800706BA` (Debug builds) — throws that error on purpose, to check what survives and
  what the log says; the other places are in `App/Services/FaultInjection.cs`.
- `tests/Wintor.Engine.MonoTorrent.Tests` — the real engine against temporary folders: a legal magnet link that
  stays in the metadata phase and small torrents made from generated files. No downloads.
- `tests/ui/ui-tests.ps1` — UI Automation in the background (or in Windows Sandbox). What it cannot judge goes
  to `tests/ui/manual-checks.md`.
