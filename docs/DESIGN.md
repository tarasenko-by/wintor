# Wintor design guidelines

Wintor competes on design. These rules keep the app consistent no matter who contributes.
They are binding for all UI changes (see [AGENTS.md](../AGENTS.md)).

## Principles

1. **Feels like Windows 11.** Use platform controls and Fluent styles before anything custom.
   If an inbox app (Settings, File Explorer, Photos) solves a similar problem, look how it does it.
2. **Calm by default.** Show what most people need: name, progress, speed, time left.
   Peers, trackers, pieces and other details live one click away, not on the main screen.
3. **Sensible defaults.** A new user should never need settings to start downloading.
4. **No dead ends.** Every empty, loading and error state explains what is happening and what to do next.
5. **Fast to scan.** Clear hierarchy (one primary line, secondary caption lines), aligned columns,
   generous spacing.

## Layout

- Shell: `NavigationView` (Left) with the custom `TitleBar`. Content pages use `Padding="24,12,24,0"` and
  `Background="{ThemeResource ContentLayerBrush}"` (clear on the solid palette, translucent over a backdrop).
- Search lives in the title bar (`AutoSuggestBox`, Ctrl+F, Esc clears): magnifier on the left, the clear button (×)
  on the right only while there is text. Every page that implements `ISearchablePage` searches its own content with
  its own placeholder (torrents; settings cards). Matching: every word, any order, ignoring case and accents.
- Pages have no title: the selected side-pane item names the view. The torrent page's `CommandBar` is
  left-aligned, icon-only with tooltips, `IsDynamicOverflowEnabled="True"`; rare commands go to the overflow.
  Resume and Pause are one place, one button at a time: Pause while everything selected runs, Resume otherwise. The
  row menu follows the same rule. There is no separate Stop.
  Settings start straight with the first section. About shows the version and copyright, with "What's new", GitHub
  (and Microsoft Store once listed) as links in its header next to the chevron, as in the author's Mail app; inside
  it, the switch for showing "What's new" after updates.
- Side pane: status views (All / Downloading / Completed / Paused) and the user's **labels**, each with a count on
  the right in `TertiaryCaptionStyle`. Labels have a color (Services/LabelColors: 8 mid-tones that read on both
  themes) shown on their tag icon, the row's pill and menus. The "Labels" header and hint hide in the compact pane.
  At the bottom, above Settings, **Actions** (flash icon) is not a page: it opens a menu. Its first item, "When
  done" (shut-down icon), is µTorrent's auto-shutdown: Off (ticked by default), then Quit Wintor / Sleep /
  Hibernate / Restart / Shut down, each "when downloads finish" or "when downloads and seeding finish" (radio
  items, a separator between actions; Sleep and Hibernate only where the PC has them), then Resume all / Pause all.
  The choice lasts for this run only — it is never saved, so Wintor never shuts a PC down because of a choice made
  days ago. While one waits, Actions shows a dot (`InfoBadge`) and names it in its tooltip. It waits for something
  to finish (picked with nothing downloading, it waits for the next torrent); paused, stopped and failed torrents
  are not waited for. When the time comes, the window comes back and a dialog counts down 60 s ("Windows will shut
  down in 60 s"), Cancel focused, "Shut down now" as the primary button; when the time runs out it goes ahead, as
  the PC may be unattended. Quit, Restart and Shut down first stop the torrents as `wintor --quit` does.
  Below it, **"Turn on / off alternative speed limits"** (turtle icon; also in the notification area icon's menu) switches
  to the second pair of limits from Settings → Speed. The text says what choosing it does, as menus here have no ticks.
  While they are on, Actions wears the same dot and its tooltip says until when. The rules (`Core/SpeedSchedule`):
  - The schedule is off by default. Its hours are wall-clock time where the PC is; "Until" at or before "From" means the
    next day, and the chosen days are those on which the period starts.
  - By hand without a schedule: stays until switched back, also after a restart.
  - By hand with a schedule: holds until the schedule itself next turns the limits on or off. Turned off during the
    period, they come back with the next period; turned on early, they run into the period and end with it.
  - Changing the schedule drops the choice made by hand.
- **Keeping the PC awake** (Settings → Windows, on by default; `Core/KeepAwakeWatch`): while something downloads or
  waits in the download queue, the PC does not go to sleep by itself. The screen may turn off, and on battery the PC sleeps
  as always, which is why one switch is enough. Paused, stopped and failed torrents and seeding do not count, and after 30
  minutes without a byte the PC is let go: a torrent without seeds must not keep it on for good. "When done" is not
  disturbed: the PC also stays up while it still waits for seeding with traffic and during its countdown, and is let go
  before Wintor puts it to sleep.
- **Adding torrents from a folder** (Settings → Downloads, off by default; `Core/FolderInbox`): a .torrent file that
  appears in the chosen folder is added without a dialog to the download folder, by the rules of the queue; the view the
  user is in stays. Subfolders are not looked at.
  - The files are never moved, renamed or deleted: the folder is the user's, often the browser's Downloads. Wintor
    remembers the ones it has seen instead (name, size, time and content) for as long as they lie there. So a torrent the
    user removed does not come back, a copy under another name is not added twice, and a file taken away and put back is.
  - Files already there when the folder is chosen: Wintor asks, "Add them" or "Only new ones". Files that came while Wintor
    was closed are added at the next start.
  - A file still being written is left until it stays the same for 2 seconds; one that is no torrent is tried for 30 seconds,
    then named once on the torrents page and in Settings until it is replaced or gone.
  - The folder gone, or its network: a warning under the card, nothing is forgotten, and Wintor keeps looking.
  - What a torrent itself downloads into the folder is never added.
- **Network adapter** (Settings → Connection, "Any" by default; `Services/ConnectionService`): torrents use only the chosen
  adapter, usually a VPN.
  - The names are the ones Windows shows. A chosen adapter that is off or gone stays in the list, marked "not connected".
    It never turns into "Any" by itself, and Wintor never switches to another network.
  - While torrents have no network because of it, a warning above **every** page says why and that they continue by
    themselves; the tray tooltip says it too. The second or two in which a VPN connects does not open the warning.
  - Leaving a chosen adapter asks first: the mouse wheel or an arrow key over the box must not reveal the real IP address.
  - Never promise "no leaks" in the interface; say what Wintor does.
- **SOCKS5 proxy** (same place, off by default; `Services/ConnectionService`): torrents go through the proxy or not at all.
  - The card says that DHT, UDP trackers and incoming connections do not work with it.
  - No answer, a refused login or a missing address is the same warning above every page as a missing adapter, each with its
    own words. Never offer to go on without the proxy there: only the switch does that.
  - The boxes apply when left or on Enter, not on every letter: each try is a login at someone's server.
- **IP filter** (same place, off by default; `Services/IpFilterService`): the switch asks for a file the first time, the card
  then says how many lines were loaded and skipped. Trackers are not filtered.
  - Torrents connect to no one until an enabled list is loaded. A list that cannot be read at launch is a warning above
    every page, with the filter still on: only the user turns it off.
  - A new file that cannot be read, or has no addresses in it, leaves the previous list in use and says so.
- **Creating a torrent** (torrents page → … → Create torrent…; `Core/ITorrentCreator`): one dialog from the choice of a
  file or folder to the finished .torrent. It asks only what Wintor cannot know; the piece size is chosen by itself.
  - Trackers: one per line, a blank line starts the next tier. None is suggested: Wintor favors no one's tracker. A private
    torrent without one is refused, since nobody could find it.
  - The .torrent goes next to its files unless changed, never over an existing file without Windows asking, and not into
    the folder being shared.
  - Cancel while the files are read comes back to the form with everything still typed; no half-written file stays.
  - "Start seeding right away" is on. Wintor checks the files where they lie, past the download queue, and downloads
    nothing; no "Download finished" notification follows. Hidden files of a folder are left out.
- **Feeds** (side pane → Feeds; `Core/Feeds`): written for someone who does not know the word RSS. No feed is suggested
  and nothing is searched: only addresses the user adds.
  - Two tabs: "Feeds" (feeds on the left, the chosen one's items on the right; one below the other in a narrow window)
    and "Automatic downloads", the rules. The empty page says what a feed is and where to find one.
  - A new address is tried before the dialog closes; the reason it does not work stands under the box, never with the
    address, which may hold a personal key. It is shown only in that box.
  - A feed that fails keeps its items and says why and when Wintor tries again. A closed network is not an error of the
    feed: "Waiting for the network", in a neutral bar.
  - A rule is words that must and must not be in the name; the list of what fits now changes while they are typed and says
    why the others do not. Name, sizes, episodes and regular expressions are under "More options".
  - A rule never downloads old items without asking. When it is created, changed or turned on and items fit already, Wintor
    asks "Download (N) / Only new ones / Cancel". "Only new ones" is the default; Cancel leaves everything as it was.
  - One torrent in two feeds is added once, and one the user removed comes back only by hand ("Download again").
  - One notification for all that a check added, not one for each.
- **Torrent list = table + details pane, no drill-in** (as in µTorrent / BitTorrent, Windows 11 look):
  - The table sits in a card. Column headers are quiet buttons: click sorts, again flips, the active one shows an
    arrow. Numbers are right-aligned, text left-aligned, one line per row (40 px, 32 in the compact density), names trimmed with a tooltip.
  - **Density** (Settings → Appearance; `TorrentsPage.ApplyDensity`), Normal by default. Compact is for mouse and
    keyboard and only takes away empty space on the torrents page: table rows 32 px instead of 40, command bar 40 px
    with 48 px wide buttons instead of 48 and 68, page margins 12 instead of 24. Text and icon sizes, the columns, the
    side pane, the details pane and dialogs are the same in both, and nothing clickable gets smaller than 24 px.
  - Columns: №, Name (+ label pill), Size, Progress, Status, Down, Up, Time left, Seeds, Peers. Up, Seeds and
    Peers are off by default: with Up on, the name no longer fits a typical torrent at the default window size. An
    update may turn a column on once (`Core/ColumnDefaults`), never again after the user hides it. Right-click the header (or its ⚙ button) to pick columns; **Name, Progress and Status are
    locked on**. Dividers between headers are always drawn (stronger on hover). Dragging one trades width between
    the two columns next to it only, so it follows the pointer and nothing else moves; each column stops at its
    minimum (the name at 200 px). No divider after the last column. Double-click resets. Turning a column on gives
    back room from widened columns. Header hover is square, no rounding.
    Choices and widths are remembered. A narrower window never hides a chosen column: the name shrinks to 200 px,
    then every other column shrinks in proportion to its width down to its minimum (wide enough for its header and
    values), and below that the header and rows scroll sideways together (`TableColumns.Fit`, `ColumnFit.Shrink`).
  - Progress color says the state: **blue** downloading, **green** finished and seeding, **grey** paused / stopped /
    queued (red on error). Piece bars use `PieceBarBrush` (green).
    Use the `Torrent*Brush` palette keys, never ad-hoc colors.
  - Status is an icon and text (`Core/StatusGroup`), both in secondary text color; only an error is red
    (`SystemFillColorCriticalBrush`). The icons for downloading, done and paused are those of the side pane's views.
    The icon is hidden from screen readers: the row's name already says the status. In a narrow column the text is
    trimmed (full text in the tooltip) and the icon stays.
  - Click selects (Ctrl/Shift for several, Ctrl+A, Esc clears); the selected torrent shows in the pane below.
    Right-click menu acts on the whole selection when the row is part of it. № order: dragging rows, Alt+↑/↓, the
    "Order" menu, or the command bar (Move up / Move down, and Move to top / bottom under "…"). "Download first" in the
    row menu is the one-click way: it puts unfinished torrents on top, and is greyed when they already are.
  - Rows can be dragged only while the table is sorted by № (either way, in any view or search: a row lands next to its
    new visible neighbour, `Core/QueueOrder`). Sorted by anything else, they would jump right back, so the drag does not
    start and a `TeachingTip` offers "Sort by №". Files and links dropped on the table are still added.
  - Order is the only priority a torrent has; there is no high/low scale next to it. Without a download limit it does
    nothing, so the first change of the order then offers one in a `TeachingTip` (the usual 3, or fewer with few
    downloads, so that something waits). It is shown once.
    "Speed limit…" sets per-torrent download/upload limits in KB/s (0 = none); the global limit from Settings still
    applies. The Transfer section shows them.
    "Seeding limit…" pauses finished torrents at a ratio or after a time, whichever comes first; off by default. The general
    limit is in Settings → Downloads; a torrent goes by it ("As in Settings", which names the value), or has no limit, or
    one of its own, and its own choice always wins. With several torrents that differ, nothing is chosen beforehand. A
    change in Settings applies once the box has stood still for a moment: on the way to 3, 1 must not stop torrents. The ratio
    is uploaded ÷ size over all sessions, so it means something for files the user already had. The status then reads
    "Limit reached" instead of "Done", and the Transfer section says which part. Files are never deleted. One past
    the limit already stops right away, as the dialog says. Started again by hand it seeds up to the limit once more;
    a higher limit lets it go on by itself. "Resume all" leaves it alone: it is done, not waiting.
  - **Download queue** (`Core/DownloadQueue`): at most N torrents download at a time (Settings → Downloads →
    "Downloads at a time"; 3 on a new install, 0 = no limit, which is what an install from before the queue keeps so
    an update never stops a running download). The rest read "Queued" and start in № order as downloads finish, are
    paused or removed. Seeding takes no slot; a torrent checking its files is never stopped for the queue. New torrents
    join the end of the queue. What the user starts by hand runs at once, past the limit, and nobody else is paused
    for it: Resume, "Start now" (the row menu of a queued torrent, next to Pause) and Play. It takes a slot while it
    downloads, so the queue waits until the total is under the limit again. "Resume all" keeps to the limit.
    Moving a queued torrent up the № order makes it next; it never stops a running one.
    "Download order" (a submenu, off by default) has "From start to end" and "First and last pieces first"; a tick
    means every chosen torrent has it. "Play" (single torrent with a video or audio file) opens its largest one; rows
    of the Files tab have a Play button. A finished file opens in its default app; one still downloading streams to
    a player that takes links (the default one if it does, else VLC, mpv, MPC or PotPlayer), or a dialog offers the
    link.
  - **File priorities** (Don't download, Low, Normal, High; Normal unless the user says otherwise): a box on every row of
    the Files tab and the row menu, both for the whole selection when the row is part of it. In the add dialog the
    tick is "download or not" and a quiet box next to the size has the other three.
  - **"Files"** (submenu of the row menu, as these are rarely needed): check, move, find. What is going on has its "Stop"
    in the row menu itself, and "Find moved files…" is there too when files are missing.
  - **"Check files"** (one or several torrents) reads what is on the disk again and corrects the progress. One
    torrent is checked at a time, as they would only slow each other down on one disk; the others read "Waiting to check
    files". The bar shows how far the check is. It asks nothing, as it deletes nothing. Afterwards the torrent goes back to
    what it did: paused, queued, downloading or seeding. "Stop checking files" keeps what was known before, and
    closing Wintor on the way starts the check again next time. A check brings no "Download finished" notification.
  - **"Move to another folder…"** (one or several) starts as soon as a folder is picked: the files that are there move, and
    the rest is downloaded to the new place. One torrent at a time, with progress; paused and queued ones stay so. No file is
    ever replaced, and the old files go only after the new ones are complete, so stopping, a full disk, a file open in a
    player or a power cut leave every file in one of the two places. On the same drive it is a rename; to another drive an
    open file is no obstacle, its old copy is deleted later. If a torrent cannot move, the message names the file and why.
  - **"Find moved files…"** is for files the user moved. It takes the folder that holds them or the torrent's own folder,
    also a renamed one, then checks them. A folder without them, or with a file of another size, is refused, because the
    torrent would write into somebody else's file.
  - **Trackers tab**: "Add trackers…" takes one address per line, as when creating a torrent; removing one asks first, since
    an address with a personal key is hard to get back. "Ask for peers now" rests for 30 seconds after a click: trackers ban
    clients that ask all the time. A private torrent says that its trackers cannot be changed, instead of offering it.
  - Problems are said in plain words with the way out, not as exception text: "Files not found — resume to
    download them again", "Not enough disk space — free some and resume" (`TorrentProblem`). Resume fixes each
    of them. No network shows one warning `InfoBar` above the table instead of every row looking stuck.
  - The pane (resizable with the splitter, double-click resets) has tabs in a `SelectorBar`: General (piece bars
    "Downloaded" and "Availability", Transfer, General info), Files, Peers, Trackers, Speed (graph).
  - When `Microsoft.UI.Xaml.Controls.Tabular.TableView` ships in a stable Windows App SDK (it is experimental-only
    in 2.5.x), replace the header + `ListView` pair with it.
- Every list has an empty state (icon, one line, the next action) and a separate "nothing found" state.
- Settings use `SettingsCard` / `SettingsExpander` from the Community Toolkit, grouped under
  `BodyStrongTextBlockStyle` section headers.
- Spacing on a 4 px grid: 4 / 8 / 12 / 16 / 24.
- The window must work from 640×480 up to full screen. Test narrow and wide.

## Typography

Use only the built-in type ramp: `TitleTextBlockStyle`, `SubtitleTextBlockStyle`, `BodyStrongTextBlockStyle`,
`BodyTextBlockStyle`, `CaptionTextBlockStyle`. No custom font sizes or font families.
Secondary text uses `TextFillColorSecondaryBrush`, tertiary `TextFillColorTertiaryBrush`.
Long names are trimmed with `TextTrimming="CharacterEllipsis"` and show the full text in a tooltip.

## Color and theme

- Only `{ThemeResource}` brushes, named by purpose. No hex colors in XAML or code — the only exception is
  `Themes/Palette.xaml`, which defines them.
- **Default look is solid:** the zinc palette in `Themes/Palette.xaml`. Mica, Mica Alt, Acrylic and Acrylic Thin
  are opt-in in Settings (`Services/Appearance.cs`) and only apply while Windows transparency effects are on,
  never in high contrast. Cards always stay on solid "paper".
- Theme (as in Windows / light / dark) is set on the window root; caption buttons follow the window's theme and
  dialogs get the window's theme (`Shell.Prepare`).
- Accent color is the user's Windows accent — do not override it.
- Torrent state colors come from the palette (`TorrentDownloadingBrush`, `TorrentSeedingBrush`,
  `TorrentInactiveBrush`); errors use the standard `ShowError` / `InfoBar` severities.
- Check light, dark and a high-contrast theme for every UI change.

## Icons

- [Hugeicons](https://hugeicons.com) **free set (MIT), Stroke Rounded style only** — never Pro icons.
- One style and stroke width across the whole app: 20 px in the torrent command bar, 16 px on the details pane tabs,
  16 px in menus (including the "…" overflow), navigation and small buttons, 20 px for card and settings header
  icons, 40–48 px in empty states.
- Icons follow `Foreground` so they adapt to the theme. How to add one: see [AGENTS.md](../AGENTS.md#icons).
- Different settings get different icons; do not reuse one icon for two meanings.
- Every icon in a button has a text label or a tooltip; icon-only buttons need `AutomationProperties.Name`.

## Feedback and dialogs

| Situation | Use |
|---|---|
| Blocking choice or destructive action | `ContentDialog` with a verb on the primary button ("Remove", not "OK") |
| Error or warning on a page | `InfoBar` at the top of the page |
| Background event (download finished) | Windows app notification |
| Hint or onboarding | `TeachingTip` |
| Long operation | `ProgressRing` / indeterminate `ProgressBar` with text |
| Progress of a torrent or file | 16 px `ProgressBar` with 4 px corners on the grey `ProgressTrackBrush` track (App.xaml) |

### Dialogs (ContentDialog) — the same rules as the author's Mail app

Helpers: `src/Wintor.App/Services/Dialogs.cs`. Every dialog, new or changed:

- **Fluent style with a footer band.** The body is the card color (white in light theme) with rounded corners; the
  buttons sit in the dialog's own footer band (its background and the divider above it), never inside the content.
  `Dialogs.Prepare(dialog, XamlRoot)` sets it, plus the window's theme and XamlRoot. A `ContentDialog` **subclass**
  (like `AddTorrentDialog`) does not get the app's implicit style: set `Style="{StaticResource DefaultContentDialogStyle}"`.
- **Shown with `dialog.ShowQueuedAsync()`**, never `ShowAsync()`: WinUI keeps one dialog per window, the rest wait.
- **The primary (accent) button is on the right, Cancel on the left** (`ShowQueuedAsync` mirrors the footer).
  The primary button says what happens: "Add", "Remove", "Create" — never "OK".
- **Destructive actions:** `dialog.MakeDestructive()` — a red primary button with the focus, so Enter confirms.
  The dialog names what is affected (the torrent's name, or "3 torrents").
- **Long content scrolls edge to edge:** a `ScrollViewer` as the content scrolls right up to the footer band.
- Esc and the mouse's Back button close the dialog.

## Motion

Use the built-in control animations and `NavigationThemeTransition`. No custom animations unless they
explain a change of state, and respect the system "Animation effects" setting.

## Accessibility

- Everything reachable and operable with the keyboard; common actions have shortcuts
  (Ctrl+N add magnet, Ctrl+O open file, Delete remove).
- Interactive elements have a name for screen readers; list items expose the torrent name.
- Do not convey information by color alone.

## Writing

- Short, plain, sentence case: "Add magnet link", not "Add Magnet Link".
- Talk about what the user wants, not how BitTorrent works: "Getting file list…" over "Fetching metadata".
- Same term everywhere: "torrent", "pause", "resume", "remove".
