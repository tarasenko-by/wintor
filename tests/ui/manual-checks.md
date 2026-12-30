# Manual UI checks

Things the automated UIA run (`tests/ui/ui-tests.ps1`) cannot judge. Claude adds items here
while testing; tick them off after a look by hand. Newest on top.

## Open

- [ ] **General seeding limit** — Settings → Downloads → Seeding limit, with two legal torrents seeding, one of them on "No
      limit" (right-click → Seeding limit…): 0.01 hours stops the other one only. Restart: the same. Clear the box: it seeds
      again. Hold the up button of the ratio box down to 5: no torrent with a lower ratio stops on the way.
- [ ] **Seeding limit** — a legal torrent that is seeding: a limit of 0.01 hours stops it within a minute with "Limit
      reached"; restart, it still says so. Resume seeds again; the "Transfer" section shows ratio, time and limit.
- [ ] **Trackers** — a private torrent of your own (Create torrent → Private): the Trackers tab has no "Add trackers…" and no
      remove buttons, and says why. A public legal torrent: remove its tracker, add it again, "Ask for peers now", restart.
- [ ] **Feeds** — with a real feed of legal torrents (for example https://distrowatch.com/news/torrents.xml): a rule that
      fits a few items, "Only new ones"; leave Wintor in the notification area for a day. New items arrive by themselves
      with one notification per batch, a click on it opens Wintor. Restart, sleep and wake the PC: nothing comes twice.
      Remove a torrent that a rule added: it does not come back.
- [ ] **Feeds through a VPN or proxy** — disconnect the VPN: the feed says it waits for the network and Resource Monitor
      shows no request to its site; connect it: the feed is checked within a minute.
- [ ] **Feeds, how they look and sound** — high contrast, 200 % text size, and Narrator: feeds, items and rules are read
      with their state once, a feed's error is announced, and the "what fits now" line of a rule is not read at every key.
- [ ] **Feed texts in ten machine-translated languages** — the empty page, the rule dialog and the question about items
      that are already there make sense to a native speaker.

- [ ] **Torrents only through a VPN** — on a PC with a real VPN, with a legal torrent downloading. Settings → Connection →
      Network adapter: the VPN is in the list under the name Windows shows. Choose it: the torrent goes on within a minute.
      Disconnect the VPN: speeds drop to zero within seconds, the row says "Waiting for network…", the warning above every
      page names the VPN, and Resource Monitor → Network shows no Wintor traffic. Connect it again: the torrent goes on by
      itself. Restart Wintor with the VPN off: the adapter is still chosen, nothing is downloaded. The same with each kind
      you have (WireGuard, OpenVPN, the VPN's own app) and after the PC slept. Compare the address a torrent IP check
      page sees with the VPN's.
- [ ] **SOCKS5 proxy** — with a real proxy that needs a login, and a legal torrent with an HTTP(S) tracker. Settings →
      Connection → SOCKS5 proxy: enter the address, port, name and password, turn it on: the torrent goes on, a torrent IP
      check page sees the proxy's address. A wrong password: the warning says so and nothing is downloaded; the right one:
      it goes on. Restart Wintor: the password is still known. Clear the password: "Wintor SOCKS5
      proxy" is gone from Credential Manager → Web Credentials. Stop the proxy or block its port: within about a minute the
      warning says it does not answer, and Resource Monitor → Network shows Wintor connecting only to the proxy. A proxy on this
      PC (127.0.0.1) together with a chosen network adapter does not work: torrents wait, that is expected.
- [ ] **IP filter file** — Settings → Connection → IP filter: the picker opens, Cancel leaves it off; a real list (.dat or
      .p2p, also one of a few hundred thousand lines) says how many lines were loaded and skipped, and the window stays
      responsive meanwhile. "Read the filter file again" after editing the file changes the numbers. A photo renamed to .dat:
      a warning, the numbers stay. Restart: still on.
- [ ] **Connection cards in high contrast** — a contrast theme with a disconnected adapter chosen: the warning above the page
      and the marked adapter are readable; Narrator reads the warning when it appears.
- [ ] **Move files** — a seeding legal torrent with several files, right-click → Files → Move to another folder…: Cancel in
      the picker changes nothing. To a USB stick: a percentage, then seeding from there, the old folder is gone. Pull the
      stick out on the way: a message, the torrent goes on from the old folder. Play a video of it in VLC and move it on the
      same drive (the message names the file) and to another one (it works; the old file goes after VLC is closed).
- [ ] **Find moved files** — move a torrent's folder in Explorer while Wintor is closed: "Files not found"; right-click →
      Find moved files… and pick the new folder: it checks them and seeds.
- [ ] **Check files** — a finished legal torrent and a half-done one, both selected, right-click → Files → Check files: one shows
      a moving percentage, the other waits. Change a few bytes in a file first: its torrent ends below 100 % and gets the
      bad part again. A paused one stays paused. Close Wintor on the way (`wintor --quit`): the check goes on after a start.
- [ ] **Torrents from a folder** — Settings → Downloads → Add torrents from a folder: the picker opens, Cancel leaves it
      off; a folder with .torrent files asks "Add them / Only new ones / Cancel". Save a legal .torrent there from Edge,
      Chrome and Firefox: it is added within seconds, the file stays. A folder on a network share and on a USB stick:
      unplug it, a warning appears within half a minute; plug it in, the warning goes and new files are added.
- [ ] **Keep the PC awake** — Settings → Windows, on. With a legal torrent downloading, `powercfg /requests` (as
      administrator) lists Wintor under SYSTEM and nothing under DISPLAY; it is gone within seconds after Pause all, after
      turning the setting off, after pulling the laptop's plug, and after quitting. On a PC you can spare, with sleep set to
      1 minute: it stays on while downloading, the screen goes off, and it falls asleep after the download is done; "When
      done → Sleep" still puts it to sleep (also a Modern Standby laptop), and it does not wake up again by itself.
- [ ] **Alternative speed limits** — Settings → Speed → Alternative speed limits, 200 / 50 KB/s; with a legal torrent
      downloading, Actions → "Turn on alternative speed limits": the speed drops within seconds, Actions gets a dot, its
      tooltip says so; the notification area menu now offers to turn them off, and that works. Schedule from two minutes
      from now until four: they go on and off by themselves, also when the PC slept through the start. Change the Windows
      time zone while Settings is open: "Turns on / off" follows within seconds. High contrast: chosen days stand out.
- [ ] **Compact density** — Settings → Appearance → Density → Compact, back to the torrents: rows, command bar and
      margins shrink at once, nothing flickers between light and dark, scrolling and the selection stay. Narrow window:
      commands in "…" have icon and label. Restart: still compact. High contrast and 200 % scaling look right.
- [ ] **Store rating question** — only in the build installed from the Microsoft Store (a `winapp run` / sideloaded
      package and `wintor --demo` never ask). With Wintor first launched at least 3 days ago, let the 3rd torrent
      finish while the window is open and active: the system "Rate and review" dialog opens over Wintor, once. Close it
      without rating: it never comes back (settings.json has `"ReviewPromptShown": true`), also after a restart and
      more finished torrents. A torrent finishing while Wintor sits in the tray or behind another window only counts
      (`"CompletedTorrents"`) and asks nothing. Offline: nothing appears, no error. Settings → About → "Rate Wintor"
      opens the Store's ratings page; the About header links fit in a narrow window in English, German and Russian.

- [ ] **Availability as copies** — select a downloading torrent with peers (or `wintor --demo`): General →
      "Availability" reads like "25.9 copies" ("25,9 копии" in Russian), one decimal, and fits its column without
      trimming in English, German and Russian; the bars do not shift as the number changes; "—" without peers.
      Hovering the "Availability" label explains it. Light and dark theme, narrow and wide window.
- [ ] **Resume after pause** — pause a torrent in the middle of a download and resume it: it reconnects within a
      few seconds and finishes, never sitting at 99 % with seeds connected and 0 B/s.
- [ ] **Many at once** — select all of 20+ torrents (some with a dead tracker) and press Pause, then Resume: every
      row changes right after the click, none waits for another. Pause, Resume and Pause again quickly: all end up
      paused. The same with "Resume all" / "Pause all" in the tray menu, and Remove with several selected.

- [ ] **Download queue** — Settings → Downloads → "Downloads at a time" = 2, then add four small legal torrents (or
      resume four paused ones with Actions → Resume all): two download, two read "Queued" with a grey bar and show
      in the Downloading view. Pause a downloading one: within a second the first queued one (by №) starts. Right-click
      a queued row: "Start now" starts it at once and the other two keep going (three run). Move a queued row to the
      top (Order → Move to top): it is the next to start, nothing running stops. Set the limit to 0: everything queued
      starts. Quit (`wintor --quit`) with torrents queued and start again: they are still "Queued", not downloading.
      With "When done → Quit when downloads finish" on, Wintor waits for the queued ones too.

- [ ] **When done (Actions)** — side pane → Actions → When done: Off is ticked; on a PC without hibernation (or
      Modern Standby) Hibernate is not listed. Pick "Quit Wintor when downloads finish" with a small legal torrent
      downloading: Actions gets a dot and the tooltip names the choice; when it finishes the window comes back (also
      from the tray) with "Wintor will quit in 60 s", the number counts down, Cancel keeps Wintor running and the
      choice is Off again; "Quit now" / the time running out quits and the torrent resumes on the next start.
      Then once each, on a PC you can spare: Sleep (also on a Modern Standby laptop: the screen goes off and it
      sleeps), Hibernate, Restart, Shut down — after Restart / Shut down Wintor's torrents come back intact.
      Narrator reads the countdown when the dialog opens.

- [ ] **Column widths** — hover a header's right edge: the resize cursor and a thin line appear; dragging changes
      the width (the name column gives way), double-click resets; widths are back after a restart.
- [ ] **Columns menu** — right-click the header and the ⚙ button at its end both open it; Name, Progress and Status
      are ticked and greyed; "Reset columns" brings back №, Name, Size, Progress, Status, Down, Time left.

- [ ] **Table** — hover highlights a row; click selects and fills the pane below; Ctrl/Shift-click selects several;
      column headers sort (arrow shows the direction, click again flips); narrow the window — Seeds/Peers, Time left,
      Up, Status, Size, № disappear in that order and come back.
- [ ] **Drag rows (№ order)** — sorted by №, drag a row up and down with the mouse: a gap opens where it lands, it stays
      there after the drop and after a restart, and the numbers follow; hold it for a few seconds before dropping (the
      table refreshes every second meanwhile). Also: several selected rows, a row dropped where it was, Esc during the
      drag, № sorted backwards, the Downloading view, and a drag near the edge of a long list (it scrolls). Sorted by Name:
      the row does not move and a tip offers "Sort by №". With touch: press, hold and drag.
- [ ] **Drop from Explorer on the rows** — drop a `.torrent` file and a magnet text right on the table's rows, on its
      header and on the details pane: the "Drop" caption appears and the add dialog opens in all three places, also after
      a row was dragged.
- [ ] **Order without a limit** — Settings → "Downloads at a time" = 0, `"OrderHintShown": false` in settings.json, two or
      more torrents downloading: moving one shows "The order has no effect yet" once; "Limit to N" sets the limit and the
      last ones read "Queued"; "Not now" closes it for good. "Download first" is greyed on the first download.
- [ ] **File priorities** — Files tab: Ctrl/Shift-click several files, then right-click → a priority, or the box of a
      selected row: all of them change; the box of a row outside the selection changes only that row. Add dialog:
      unticking a file greys its box; the chosen priorities show in the Files tab after adding.
- [ ] **Status icons** — each status has its icon in the text's grey; an error row (delete a finished torrent's
      folder, restart) has a red icon and text; dragging the Status column to its minimum keeps the icon and trims the text.
- [ ] **Progress colors** — downloading green, seeding blue, paused / stopped grey, error red.
- [ ] **Details pane** — drag the splitter (the line lights up), double-click resets; the height is remembered.
      General: "Downloaded" fills while downloading, "Availability" shows parts peers have; Speed graph moves.
- [ ] **Labels** — right-click → Label → New label…: the label appears in the side pane with a count and as a pill
      on the row; picking it in the side pane filters; right-click the label in the side pane → Delete label.
- [ ] **Order (№)** — right-click → Order → Move up / down / top / bottom, Alt+↑/↓, and the command bar's Move up /
      Move down (Move to top / bottom under "…") move the row and switch the table to the № order; the bar's
      buttons are greyed with nothing selected.

- [ ] **Tray** — close the window: Wintor stays in the notification area, a one-time "still running"
      notification appears; left-click the icon brings the window back; right-click menu: Open, Resume all,
      Pause all, Exit (Exit really quits). Settings → "Keep running when the window is closed" off: closing quits.
- [ ] **Tray icon style** — Settings → "Notification area icon" → Monochrome: the tray shows a solid bolt over a tray (the logo without its tile) at once,
      white on a dark taskbar, dark on a light one; switch Windows "Choose your mode" between Light and Dark (and a
      contrast theme on and off): the icon follows without a restart. Color brings the logo back. Check at 100% and
      150% display scale: the icon is sharp, not blurry.
- [ ] **"Download finished" notification** — when a torrent completes, the notification shows its name;
      "Open folder" opens Explorer on it; clicking the body brings the window back (also when Wintor was hidden).
- [ ] **.torrent double-click / magnet in a browser** — pick Wintor as the default app for `.torrent` and
      `magnet:`; both open the add dialog (folder + file choice), also when Wintor runs in the tray.
- [ ] **Add dialog for a multi-file .torrent** — "All files" ticks/unticks everything, the summary updates,
      "Add" is disabled with no files; unticked files show "Don't download" on the details page.
- [ ] **Window background** — Settings → Window background: Mica, Mica Alt, Acrylic, Acrylic Thin apply at once;
      with Windows transparency effects off (or high contrast) it stays solid; back to "Solid" restores the palette.
- [ ] **Theme switch** — Settings → Theme: light / dark / as in Windows apply at once, caption buttons
      (minimize/maximize/close) follow, dialogs open in the same theme.
- [ ] **Context menu** — right-click a card: Resume/Pause, Open folder, Details, Copy magnet link, Remove…;
      with several cards selected the menu acts on all of them.
- [ ] **Multi-select** — Ctrl/Shift-click, Ctrl+A selects all, Esc clears; Remove asks once for all.
- [ ] **Speed limits and port** — limits change speed while downloading; a new port works after change.
- [ ] **Start with Windows** — turn it on, sign out and in: Wintor starts hidden in the tray.
- [ ] **Speed while actually downloading** — add a torrent with seeders: ↓ speed and ETA update
      smoothly (rates count payload only, averaged over 5 s).
- [ ] **Hover and press states** — command bar buttons, list cards, the ⓘ button, Settings cards:
      hover/pressed visuals look right in light and dark theme.
- [ ] **Drag and drop** — drop a `.torrent` file and a magnet text onto the Torrents page; the
      "Drop" caption appears and the add dialog opens.
- [ ] **Keyboard shortcuts** — Ctrl+N (magnet), Ctrl+O (open file), Ctrl+F (search), Esc (clear search /
      selection), Delete (remove selected), Enter (details).
- [ ] **Narrow window** — commands move into the "…" overflow; nothing is clipped.
- [ ] **High contrast** — switch Windows to a contrast theme with the app open: readable, no backdrop.
- [ ] **Icon-only Resume / Pause / Remove** — hover each: the tooltip shows its name.
- [ ] **Speed limit dialog** — right-click a torrent → "Speed limit…": the fields show its current limits; set
      e.g. 100 / 20 KB/s → General → Transfer shows them and the download rate stays under the limit; 0 clears.
- [ ] **Deleted files** — finish a small legal torrent, quit (`wintor --quit`), delete its folder, start Wintor:
      the row says "Files not found — resume…", grey bar; Resume rechecks and downloads it again.
- [ ] **No network** — turn Wi-Fi/Ethernet off: the "No network connection" bar appears above the table and
      goes away when the network is back.
- [ ] **Not enough space** — add a .torrent bigger than the free space of the chosen drive (or pick a small USB
      stick as the folder): a caution line under the folder names free vs. needed space; unticking files updates it.
- [ ] **Close to tray** — close the window with ×: a "Wintor is still running" notification appears once per launch;
      clicking it brings the window back.
- [ ] **Language** — Settings → Language → pick another → Restart: Wintor closes and comes back in that language
      with the same torrents; "As in Windows" + Restart returns to the system language.
- [ ] **What's new after an update** — set `WhatsNewSeenVersion` in settings.json to an older version ("0.1.0"),
      start Wintor: "What's new" opens once; the next start it does not; with the switch in About off it never does.
- [ ] **GitHub link** — Settings → About → "Source code on GitHub" opens the repository in the browser.
- [ ] **Resume/Pause** — select a running torrent: the bar shows Pause; pause it: the same place shows Resume.
- [ ] **Window place** — move and resize the window, quit from the tray, start again: same place and size;
      maximize, quit, start: maximized, and restoring gives the old size back; unplug the monitor it was on: it opens
      on the main screen.
- [ ] **Long languages** — switch the Windows display language to German, then Polish (Settings → Time &
      language), restart Wintor: column headers, status cells, side pane, dialogs and Settings are not clipped.
      Also look at Japanese or Chinese once for font fallback.
- [ ] **Narrator** — Files, Peers and Trackers rows read as one line each (not a class name); the current label
      in the Label submenu is announced as "Current label".
- [ ] **Download order** — right-click a downloading torrent → Download order → From start to end: the menu shows it
      ticked next time, the Downloaded bar fills from the left; it survives a restart. Several selected with mixed
      settings: unticked, clicking turns it on for all.
- [ ] **Create torrent, pickers** — … → Create torrent…: File…, Folder… and Change… open the Windows pickers, and
      Change… asks before it replaces a file. The new torrent opened in another client seeds from Wintor.
- [ ] **Play, finished file** — right-click a finished torrent with a video → Play: it opens in the default player.
- [ ] **Play while downloading, VLC** — with VLC installed (default or not), Play on a torrent at a few percent: VLC
      opens a 127.0.0.1 link and starts once the first pieces arrive; seeking forward waits a moment, then plays.
      Closing VLC: after about two minutes the torrent goes back to its usual order.
- [ ] **Play, no player for links** — with only Media Player (no VLC/mpv): the "Play while downloading" dialog
      shows the link; Copy link puts it on the clipboard.
- [ ] **Files tab** — video and audio rows have a Play button (same column for every row), others leave it empty;
      Narrator reads it as "Play".
- [ ] **About header in long languages** — Settings → About in Russian and German (longest link texts): at the
      default window size the five links sit on one line next to "Wintor / Version …"; narrower, they move under
      the title instead of squeezing it. Checked in English only (light, dark, wide, narrow).
- [ ] **About links in a very narrow window** — below about 560 px the header links are cut off after GitHub
      (a horizontal row cannot wrap). Known, not fixed in 0.4.2.

## Done

- [x] Placeholder app icon — replaced by the Wintor logo (tools/Wintor.IconTool `logo`) (2026-10-23).
- [x] "Torrents" in the side pane did nothing on the details page — now goes back (2026-10-23).
- [x] Search typed through UI Automation did not filter — the app now follows the box's Text property (2026-10-23).
- [x] "Remove" hidden in "…" on a wide window — Resume/Pause/Remove are icon-only with tooltips (2026-10-23).
- [x] "Параметры" vs "Настройки" — ru-RU page title is now "Параметры", matching the nav item (2026-10-23).
- [x] Speed with zero peers — rates no longer include protocol overhead; a finished torrent shows 0 B/s (2026-10-23).
