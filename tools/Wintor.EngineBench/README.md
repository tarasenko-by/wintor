# Engine benchmark

Compares Wintor's engine with qBittorrent on the same computer, and Wintor's engine with itself under other limits.
It answers two questions before 1.0: is the engine good enough, and should its limits change. It is not part of
`Wintor.sln` and never ships.

```powershell
dotnet build tools/Wintor.EngineBench -c Release
```

`Wintor.EngineBench.exe` is then in `tools\Wintor.EngineBench\bin\Release\net10.0`; without arguments it lists all options.

## What it does

- **Wintor:** the engine runs through `ITorrentEngine` in a process of its own (`engine-host`), without the app.
- **qBittorrent:** the installed one, started a second time with `--profile` and `--configuration` in the work folder and
  controlled through its WebUI on 127.0.0.1 with a password made for each run.
- Every run starts cold: empty data folder, no known peers, no DHT nodes. Downloads are deleted after the run.
- Once a second `samples.csv` gets speed, progress, peers, seeds, CPU time, memory and disk traffic; `runs.csv` has one line
  per run (time to first data, time to 100 %, ...), `summary.md` the medians and verdicts, `environment.json` the computer.
  Times are read four times a second; qBittorrent refreshes its own numbers every 0.5 s here (1.5 s by default).
- In local runs the seeders record when the first and the last block went out: the same clock for both clients. qBittorrent
  reports late (its first data by about a second, 100 % by up to 0.7 s in trials), so `CompleteSeconds` is slightly unfair to it
  in short runs; `LastDataSeconds` shows by how much. CPU, memory and disk are read from Windows the same way for both.

### What it never does

- It does not read or change `%APPDATA%\qBittorrent` and `%LOCALAPPDATA%\qBittorrent`, and refuses them as a profile.
- It does not accept qBittorrent's **legal notice**. `qbt-setup` opens the new profile, the user reads and answers the
  window, and the answer stays in that profile. Until then every command that needs qBittorrent stops with an error. The
  tool can only read the answer; it has no code to give it, and drops `QBT_*` variables that could.
- It ends only processes it started, by their handle, also when the tool itself is killed. Other clients are only looked for
  in the process list. After a kill the folder of that run stays in the work folder and has to be deleted by hand.
- No file or `magnet:` association, no autostart, no update check in the benchmark profile.
- It deletes only folders it created in the same run. A local run stays on 127.0.0.0/8 without DHT, UPnP or discovery.

## Local test

Generated, incompressible data; seeders and a tracker of this tool on loopback addresses. The seeders compute the data in
memory and belong to neither client, so no client is limited by the other one's upload. Both clients use TCP without
encryption here (MonoTorrent has no uTP). After each run the files are compared byte by byte with what they should be.

| Scenario | Contents | Shows |
|---|---|---|
| `peak` | 4 GiB, 8 unlimited seeders | The ceiling of the engine: network, hashing, disk |
| `latency` | 2 GiB, 40 seeders at 4 MiB/s, 50 ms | Whether enough blocks are requested ahead |
| `slowpeers` | 1 GiB, 300 seeders at 256 KiB/s, 50 ms, 300 dead addresses | Limit per torrent and connection attempts |
| `parallel` | 4 × 512 MiB, 150 own seeders each at 256 KiB/s | Limit for the whole engine |
| `hundred` | 100 × 32 MiB, then 60 s idle | Memory and CPU with 100 torrents |
| `hash` | 4 GiB already on disk | Checking existing files (they are in the system's cache, so this is hashing, not the drive) |
| `smoke` | 64 MiB | Only whether the tool works |

`--size 64M` shrinks any of them for a trial.

## Internet test

Official torrents only (`torrents.json`; `torrents` checks the links). Sizes on 2026-12-30:

| Torrent | Size | Web seeds |
|---|---|---|
| Big Buck Bunny (Blender Foundation, CC BY 3.0) | 264 MiB | 1 |
| Debian netinst 13.8.0 | 758 MiB | 2 |
| Ubuntu Server 26.04.1 | 2.73 GiB | none |

Web seeds are HTTP servers: with them one server can deliver most of a torrent, so **Ubuntu is the one that shows how well
an engine works with peers**. When a release is replaced its link breaks and has to be updated.

- Same port for all clients, one after another; both keep their defaults for DHT, peer exchange, UPnP, uTP and encryption
  as a user would have them. Upload is limited to 1 MiB/s for everyone, which also bounds the traffic.
- Runs come in blocks: every client once, the next block in reverse order (A B, B A). A steady drift of the network, and
  the advantage of being second, cancel out. Two minutes between runs let trackers and peers drop the previous client.
  They may still remember the address; that affects every client alike and is one reason for the reversed order.
- Provider and time of day: split the series over two times of day, `--repeats 2` in each, and join them with `summary`.
- The tool checks for the size of the torrent plus 10 GiB of free space before each run.

## What counts as a difference

Decided before the measurement. Both conditions have to hold:

1. The medians differ by at least the threshold, in either direction (1.2 or 1 / 1.2):

   | | Local | Internet |
   |---|---|---|
   | Time to 100 % | 10 % | 20 % |
   | Time to first data | 20 % | 30 % |
   | CPU per GiB | 15 % | 20 % |
   | Memory | 20 % | 20 % |

2. Chance alone would do it in less than 5 % of series. Local and per torrent: exact rank test; five runs each can reach
   p = 0.008, but four cannot get below 0.029. Internet over all torrents: exact sign-flip test on the ratios within blocks.

A large difference with p ≥ 0.05 is "unclear, more runs needed", not a result. With several variants some difference will
pass by luck, so **a winner has to win again in a fresh series** before a default changes.

A run is left out only for a reason that does not depend on its speed: files wrong, client error, time limit, or other
programs using more than 10 % of the processor around the download. More than one in five left out: fix the cause and
repeat the whole series.

## Limits

| Variant | All / per torrent | Attempts at once | Disk cache | Question |
|---|---|---|---|---|
| `default` | 150 / 60 | 8 | 5 MiB | MonoTorrent's values, today's Wintor |
| `halfopen` | 150 / 60 | 30 | 5 MiB | Do dead addresses hold up the start? (qBittorrent opens 30 a second) |
| `connections` | 500 / 100 | 8 | 5 MiB | Do more peers help? (qBittorrent's limits) |
| `cache` | 150 / 60 | 8 | 64 MiB | Does the disk hold it back? |
| `combined` | 500 / 100 | 30 | 64 MiB | All together |
| `wide` | 1000 / 200 | 50 | 64 MiB | Only if `combined` wins: is there more to gain? |

Change a default when the variant is better in time in `slowpeers`, `parallel` or `peak` **and** in no scenario worse in
time or CPU, uses less than 100 MiB more memory with 100 torrents, and the internet test does not contradict it. Of two
equally good variants take the lower limits: home routers suffer from many connections, and this test cannot see that.

### How the limits get in, and how they should

`EngineOptions` has no such limits. The tool changes them from outside: after `InitializeAsync`, before the first torrent
starts, it takes the adapter's private `_engine` field and calls `ClientEngine.UpdateSettingsAsync`; torrents are added held
back, get their own limit, then start. If the field is renamed, the tool fails instead of measuring something else, and every
run records the limits read back from the engine. This holds until `ApplyOptionsAsync` is called, which the tool never does.

To ship other limits:

1. `EngineOptions` gets `MaxConnections`, `MaxConnectionsPerTorrent`, `MaxHalfOpenConnections` and `DiskCacheBytes`.
2. `MonoTorrentEngine.CreateSettings` passes the first, third and fourth on; that covers restart and `ApplyOptionsAsync`.
3. The limit per torrent is a `TorrentSettings` value given to `AddAsync` for files and magnet links. It is saved with the
   engine state, so torrents restored from an earlier version need `UpdateSettingsAsync` once in `InitializeAsync`.
4. `EngineLimits.Apply` here is then replaced by the options.

## What to keep in mind when reading the results

- qBittorrent is measured with its window (minimized), Wintor's engine without the app. Compare memory **above the empty
  client**, not the totals; the app itself has to be looked at separately.
- libtorrent 2 maps files into memory: its working set is large and its writes are missing from `process_written`. Compare
  `private_bytes`, and `disk_written`, which counts the whole drive.
- `other_cpu` during a download includes the system's network work and the antivirus scan of the new files. Leave the
  antivirus on, as users have it.
- On loopback `peak` says nothing about a real connection beyond "this is not the bottleneck".

## Running the full measurement

Before it:

- no builds, no other sessions, no games or video; the user has quit their own qBittorrent and Wintor (the tool refuses to
  start otherwise); mains power, sleep and pending Windows updates off; antivirus as usual; no VPN change in between;
- 15 GiB free on the drive of the work folder (`%TEMP%` unless `--work`): at most 4 GiB are there at a time, 10 are reserve;
- for step 3 nobody else uses the connection, the user agreed to the traffic, and Windows Firewall treats
  `Wintor.EngineBench.exe` and `qbittorrent.exe` alike. It asks about the engine host the first time; the user decides. If
  only one of them takes incoming connections, the comparison is not fair.
- `selftest` passes, and `qbt-setup` was done once for the profile.

```powershell
cd tools\Wintor.EngineBench\bin\Release\net10.0

# 1. Wintor against qBittorrent
.\Wintor.EngineBench.exe local --scenario peak --scenario latency --scenario slowpeers --scenario parallel --scenario hundred --scenario hash --client wintor:default --client qbittorrent

# 2. Limits
.\Wintor.EngineBench.exe local --scenario peak --scenario slowpeers --scenario parallel --scenario hundred --client wintor:default --client wintor:halfopen --client wintor:connections --client wintor:cache --client wintor:combined

# 3. Internet: once in the evening, once in the morning with another folder; then both together
.\Wintor.EngineBench.exe internet --repeats 2 --client wintor:default --client wintor:combined --client qbittorrent --out $env:TEMP\wintor-enginebench\results\evening
.\Wintor.EngineBench.exe internet --repeats 2 --client wintor:default --client wintor:combined --client qbittorrent --out $env:TEMP\wintor-enginebench\results\morning
.\Wintor.EngineBench.exe summary $env:TEMP\wintor-enginebench\results\evening $env:TEMP\wintor-enginebench\results\morning
```

In step 3 replace `combined` with whichever variant won step 2.

| Step | Runs | Down | Up | Written to disk | Time, roughly |
|---|---|---|---|---|---|
| 1 | 60 | none | none | 161 GiB | 1 h |
| 2 | 100 | none | none | 253 GiB | 2 h |
| 3 | 36 | 45 GiB | 4 GiB at most at 100 Mbit/s | 45 GiB | 2 × 70 min at 100 Mbit/s, 2 × 50 min at 300 Mbit/s |

### Short version

About 1 h 45 min, 22 GiB down, up to 2 GiB up, 113 GiB written. It answers "is the engine good enough" and "do higher limits
help", but not which of the limits does it, and the internet part rests on one torrent and one time of day.

```powershell
.\Wintor.EngineBench.exe local --scenario slowpeers --scenario parallel --scenario hundred --client wintor:default --client wintor:combined --client qbittorrent
.\Wintor.EngineBench.exe internet --torrent ubuntu-server --client wintor:default --client qbittorrent
```

The times are estimates: from the scenarios' own speed limits and small trials on a busy computer, and for the internet
only if the peers fill the connection. `--dry-run` prints runs and traffic of any command.

## Checked with the real qBittorrent

5.3.2 with libtorrent 2.1.3, small local runs on 2026-12-30: it starts as a process of its own while the user's one keeps
running, takes the settings, finds the seeders on 127.0.0.x, writes the right data, and is gone after every run and after the
tool was killed. **Not checked:** an internet run, and the scenarios at full size.
