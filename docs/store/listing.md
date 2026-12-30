# Microsoft Store listing (English)

Copy these into Partner Center → the app → Store listings → English. Field limits are Partner Center's.
Keep the wording about legal use: torrent clients get a closer look in certification.

This is the master listing. The other 11 Store listing languages are in [listings/](listings/), one file per
language, with the same sections; when this file changes, change them too. How to paste them and which product
names to reserve: [release.md](release.md), "Store listings and localized names".

## Search notes

Checked on 2026-12-06 on apps.microsoft.com: Wintor ranks 11–12 for «торрент» in Russia but is not in the top 40
for "torrent", "torrent client", "torrent downloader" or "magnet" in the US. Store search weighs the product name
most, then the keywords, then the start of the description. So:

- Each language has its own product name in the form "Wintor – <torrent client in that language>" (reserved
  separately in Partner Center). Nothing more in the name: the Store policies forbid keyword stuffing in product names, and a
  name that lists search terms reads like the spam apps around it.
- The first ~200 characters of the description name what people search for: torrent client, torrent downloader,
  magnet links, .torrent files, open source. They are also what the search results page shows.
- Keywords use the phrases people type in that language, not a literal translation of the English ones.

## Product name

Wintor - Torrent Client (reserved in Partner Center; Start and the title bar say "Wintor")

## Short description (shown on some surfaces)

Torrent client for Windows: open magnet links and .torrent files, pick the files you need and download them in a
clean, modern app. Open source, no ads, no telemetry, no bundled offers.

## Description (up to 10,000 characters)

Wintor is an open-source torrent client and torrent downloader for Windows. Open magnet links and .torrent files,
pick the files you want and download them in a clean Fluent interface — no ads, no telemetry, no bundled offers.

Wintor is a BitTorrent client that feels like it belongs on Windows 11: Fluent design, a calm torrent table and
sensible defaults. It is free and open source (GPL-3.0).

Add a magnet link or a .torrent file — or double-click one in File Explorer, or click a magnet link in your
browser — choose the folder and the files you want, and Wintor does the rest. Progress is colored by state:
blue while downloading, green when done and seeding, grey when paused.

Under the table, a details pane shows what is going on: which pieces you have and how available the rest are,
the files with their priorities, connected peers, trackers and a live speed graph.

Organize with status filters and colored labels in the side pane, search from the title bar, sort by any column,
keep your own order, and pick which columns to show. A download queue keeps a few torrents downloading at a time
while the rest wait their turn. Set speed limits for everything or for a single torrent.
When the window is closed, Wintor keeps seeding quietly from the notification area and lets you know when a
download finishes.

Watch a video or listen to a song while it is still downloading, in your own player. When the downloads are done,
Wintor can put the PC to sleep or shut it down.

When something goes wrong, Wintor says so in plain words — files that were moved or deleted, a full disk, no
network — and Resume puts it right.

Wintor works in light, dark and high-contrast themes, with Mica or Acrylic if you like, and speaks 12 languages.

Wintor does not include any torrent search or content catalog. Use it for content you have the right to download
and share, such as Linux distributions, open-source software and public-domain or Creative Commons works.

Source code, issues and ideas: https://github.com/tarasenko-by/wintor

## What's new in this version (release notes)

Version 0.4.4:
- Wintor has a new icon, a lightning bolt over a tray: in the Start menu, on the taskbar and in the notification area.
- Fewer unexpected closings: Wintor now survives more failures in Windows and other apps, and a crash that could happen
  while quitting is fixed.

## Product features (up to 20, up to 200 characters each)

1. Torrent downloader for magnet links and .torrent files — from the app, File Explorer or your browser
2. Choose the folder and the files before a download starts
3. Play a video or a song while it downloads, in your own player; download in order
4. Progress colored by state: downloading, done and seeding, paused
5. Details pane with piece map, files and priorities, peers, trackers and a live speed graph
6. Status filters and colored labels; search from the title bar
7. Sortable, resizable columns; pick which ones to show; keep your own order
8. Download queue: a few torrents download at a time, the rest start by themselves in your order
9. Speed limits for all torrents and for each one
10. Keeps seeding from the notification area, with a color or monochrome icon; "download finished" notifications
11. Clear explanations for missing files, a full disk or no network
12. When done: quit, sleep, hibernate, restart or shut down the PC after the downloads
13. Light, dark and high-contrast themes; optional Mica or Acrylic
14. 12 interface languages
15. No ads, no telemetry, no bundled offers — free and open source (GPL-3.0)

## Keywords (up to 7, 40 characters each, no more than 21 words in total)

torrent, torrent downloader, torrent client, torrent app, magnet link, p2p file sharing, magnet downloader

Changed on 2026-12-21: "torrent" (~500K Bing impressions in 3 months) replaced "open source torrent" (almost none);
open source is still said in the short description and the description.

Dropped on 2026-12-06: "download manager" (too broad: it competes with download managers, not torrent clients)
and "torrent manager" (also the title of another app in the Store, so policy 10.1.3 may count it as a product name).

No other products' names, "Windows 11" included: certification rejected "windows 11 torrent" (policy 10.1.3).
No "free" either: certification rejected "free torrent app" for 0.3.0 (policy 10.1.3, rules updated in October 2026).
No "bittorrent": a Store health review on 2026-11-02 flagged it as another publisher's product title (policy 10.1.3),
even though it is also the protocol's name. The descriptions may still say "BitTorrent client".
Each of the 12 Store listing languages has its own translated keywords; these rules apply to all of them, and to
their translations ("kostenlos", «бесплатный», "gratis"…).
No translations of other apps' titles either: "torrent manager" became "gestionnaire de torrents" (fr),
"gestore torrent" (it) and "gestor de descargas torrent" (es) in the 0.4.2 keywords; they were replaced on 2026-12-07
before certification. Translate the meaning ("torrent app"), not a title.

## Screenshots (1366×768 or larger, PNG)

From `docs/screenshots` (retake with `tools/screenshots.ps1`), in this order, each with its caption:

1. `details-light.png` — Torrent client for Windows: all your torrents at a glance, with details for the one you pick
2. `speed-dark.png` — A live speed graph for every torrent
3. `row-menu-light.png` — Play a video while it downloads, or fetch it from start to end
4. `when-done-dark.png` — Sleep, hibernate or shut down the PC when downloads finish
5. `torrents-dark.png` — Labels and status filters keep things tidy, in light or dark
6. `peers-light.png` — See who you are connected to
7. `settings-light.png` — Sensible defaults, everything else one click away

The screenshots are in English for every listing (they come from `wintor --demo`); only the captions are translated.

## Other fields

- **Short title:** Wintor
- **Additional license terms:** Wintor is free software under the GNU General Public License, version 3 or later,
  with an additional permission for app stores. Source code: https://github.com/tarasenko-by/wintor
- **Category:** Utilities + tools → File managers; secondary category Productivity
- **Privacy policy URL:** https://github.com/tarasenko-by/wintor/blob/main/docs/PRIVACY.md
- **Website:** https://github.com/tarasenko-by/wintor
- **Support contact:** https://github.com/tarasenko-by/wintor/issues
- **Copyright:** © 2026 Siarhei Tarasenka and Wintor contributors
- **Developed by:** Siarhei Tarasenka
- **Pricing:** Free
- **Age rating questionnaire:** no violence, no user-generated content shared through the app, no in-app purchases,
  no ads. The app accesses the internet to download files the user adds. Expected rating: 3+ / Everyone.
- **Restricted capability `runFullTrust`** — justification for certification: "Wintor is a desktop app built with
  WinUI 3 and the Windows App SDK; runFullTrust is required for every packaged Win32 desktop app (it runs its own
  BitTorrent engine, listens on a network port and writes downloaded files to the folder the user chooses)."
- **Notes for certification:** "Wintor is a BitTorrent client without any content search or catalog. To test, add
  a legal torrent, e.g. the Ubuntu desktop image from https://ubuntu.com/download/alternative-downloads, or use the
  Blender Foundation's Big Buck Bunny magnet link. No account is needed."
