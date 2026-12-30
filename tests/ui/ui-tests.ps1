# UI smoke tests driven through UI Automation (winapp ui).
#
# Uses only UIA patterns (invoke, set-value, wait-for) and window capture, so it does not move
# the mouse or steal focus — you can keep working while it runs. Things UIA cannot judge
# (hover, drag-and-drop, animations, real look and feel) go to manual-checks.md instead.
#
#   .\tests\ui\ui-tests.ps1 -Target sandbox   # preferred: isolated guest, may add/remove torrents
#   .\tests\ui\ui-tests.ps1 -Target local     # this machine: read-only flows, never adds torrents
#   .\tests\ui\ui-tests.ps1 -Target local -AppPid <pid> -AppScope local -Demo   # a running "wintor --demo"
#
# Results: tests\ui\artifacts\<run>\results.json plus screenshots.

param(
    [Parameter(Mandatory)][ValidateSet('sandbox', 'local')][string]$Target,
    [int]$AppPid = 0,
    [ValidateSet('sandbox', 'local')][string]$AppScope,
    [switch]$NoBuild,
    # The app under test is "wintor --demo": its torrents and settings are thrown away, so tests may change them.
    [switch]$Demo,
    [ValidateNotNullOrEmpty()][string]$WorkflowId = [guid]::NewGuid().ToString('N'),
    [string]$ArtifactDirectory = (Join-Path $PSScriptRoot "artifacts\$(Get-Date -Format 'yyyyMMdd-HHmmss')")
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '..\..\tools\row-menu.ps1')
$PSNativeCommandUseErrorActionPreference = $false
$AppProject = Join-Path $PSScriptRoot '..\..\src\Wintor.App'
$ScopeArgs = @(if ($Target -eq 'sandbox') { '--on'; 'sandbox' })
$previousWorkflowId = $env:WINAPP_UI_WORKFLOW_ID
$env:WINAPP_UI_WORKFLOW_ID = $WorkflowId
$results = [Collections.Generic.List[object]]::new()
$screenshots = [Collections.Generic.List[string]]::new()
$uiStarted = $false
$canChange = $Demo -or $Target -eq 'sandbox'

# A legal, well-seeded test torrent (Big Buck Bunny). Only ever added inside the sandbox.
$TestMagnet = 'magnet:?xt=urn:btih:dd8255ecdc7ca55fb0bbf81323d87062db1f6d1c&dn=Big+Buck+Bunny'

function Invoke-WinAppChecked {
    param([string[]]$Arguments)
    $global:LASTEXITCODE = $null
    $output = @(& winapp @Arguments)
    $code = $global:LASTEXITCODE
    if ($null -eq $code -or $code -ne 0) {
        throw "winapp $($Arguments -join ' ') failed (exit $code). $($output -join "`n")"
    }
    # winapp colors its output even when it is redirected; the codes would end up in the selectors read from it.
    $output | ForEach-Object { "$_" -replace "$([char]27)\[[0-9;]*m", '' }
}

function Invoke-Ui {
    param([string[]]$Arguments, [string]$Window)
    $selector = if ($Window) { @('-w', $Window) } else { @('-a', "$AppPid") }
    Invoke-WinAppChecked (@('ui') + $Arguments + $ScopeArgs + $selector)
}

# -Attempts is for checks that use menus: a menu closes when the focus changes anywhere on the PC, and somebody may be
# working on it. Such a check must be able to start over.
function Test-UI {
    param([string]$Name, [scriptblock]$Script, [int]$Attempts = 1)
    foreach ($attempt in 1..$Attempts) {
        try {
            & $Script | Out-Null
            $results.Add(@{ name = $Name; status = 'PASS'; attempts = $attempt })
            return
        } catch {
            if ($attempt -eq $Attempts) { $results.Add(@{ name = $Name; status = 'FAIL'; detail = "$_"; attempts = $attempt }) }
        }
    }
}

function Save-Screenshot {
    param([string]$Name)
    $path = Join-Path $ArtifactDirectory $Name
    if (Test-Path -LiteralPath $path) { throw "Choose a new evidence path: $path" }
    # No --focus / --capture-screen: those bring the window to the foreground.
    Invoke-Ui @('screenshot', '--output', $path) -Window $hwnd | Out-Null
    if (-not (Test-Path -LiteralPath $path -PathType Leaf) -or (Get-Item -LiteralPath $path).Length -eq 0) {
        throw "Screenshot was not delivered to the host: $path"
    }
    $screenshots.Add($path)
}

# Opens a menu, which is a popup window of its own owned by the main one, and returns its handle.
function Open-Popup {
    param([string[]]$Arguments, [int]$MinHeight = 0)
    foreach ($attempt in 1..4) {
        Invoke-Ui $Arguments -Window $hwnd | Out-Null
        Start-Sleep -Milliseconds 400
        $popup = @(Invoke-Ui @('list-windows', '--json') | ConvertFrom-Json | ForEach-Object { $_ } |
            Where-Object { $_.title -eq 'PopupHost' -and $_.height -gt $MinHeight }) | Select-Object -Last 1
        if ($popup) { return [string]$popup.hwnd }
    }
    throw "No menu opened: $($Arguments -join ' ')"
}

# Opens the menu of the torrent whose name starts so, and returns its handle.
function Open-RowMenu {
    param([string]$Name)
    foreach ($attempt in 1..4) {
        Show-RowMenu $hwnd $Name
        $popup = @(Invoke-Ui @('list-windows', '--json') | ConvertFrom-Json | ForEach-Object { $_ } |
            Where-Object { $_.title -eq 'PopupHost' -and $_.height -gt 200 }) | Select-Object -Last 1
        if ($popup) { return [string]$popup.hwnd }
    }
    throw "The menu of $Name did not open."
}

# Chooses an entry of the row menu's "Files" submenu, which is a window of its own.
function Invoke-FilesEntry {
    param([string]$Name, [string]$Entry)
    $menu = Open-RowMenu $Name
    Invoke-Ui @('invoke', 'Menu_Files', '--action', 'expand') -Window $menu | Out-Null
    Start-Sleep -Milliseconds 600
    $popups = @(Invoke-Ui @('list-windows', '--json') | ConvertFrom-Json | ForEach-Object { $_ } |
        Where-Object { $_.title -eq 'PopupHost' -and [string]$_.hwnd -ne $menu })
    foreach ($popup in $popups) {
        if ("$(Invoke-Ui @('inspect', '--depth', '6') -Window ([string]$popup.hwnd))" -match $Entry) {
            return Invoke-Ui @('invoke', $Entry) -Window ([string]$popup.hwnd)
        }
    }
    throw "No $Entry in the Files menu of $Name."
}

# The row of the torrent whose name starts so, as screen readers get it.
function Get-Row {
    param([string]$Name)
    # winapp breaks long lines, so a row may take several, with color codes in between.
    $text = (Invoke-Ui @('inspect', 'TorrentList', '--depth', '1') -Window $hwnd) -join ' ' -replace "$([char]27)\[[0-9;]*m", '' -replace '\s+', ' '
    $row = '^ ListItem "' + $Name
    [string]($text -split '(?= ListItem )' | Where-Object { $_ -match $row } | Select-Object -First 1)
}

# Slugs of the elements of a type inside another one, top to bottom.
function Get-Slugs {
    param([string]$Inside, [string]$Type, [int]$Depth = 2)
    @(Invoke-Ui @('inspect', $Inside, '--depth', "$Depth") -Window $hwnd | Select-String "^\s*(\S+) $Type" |
        ForEach-Object { $_.Matches.Groups[1].Value })
}

# Opens a settings card that expands. Its toggle is a template part without a stable id: the first button inside.
function Expand-Card {
    param([string]$Id)
    $toggle = (Invoke-Ui @('inspect', $Id, '--depth', '2') -Window $hwnd | Select-String '^\s*(\S+) Button(.*)$' | Select-Object -First 1)
    if (-not $toggle) { throw "No expander toggle in $Id." }
    $slug = $toggle.Matches.Groups[1].Value
    if ($toggle.Matches.Groups[2].Value -notmatch 'expanded') { Invoke-Ui @('invoke', $slug) -Window $hwnd | Out-Null }
    Invoke-Ui @('wait-for', $slug, '-p', 'ExpandCollapseState', '--value', 'Expanded', '-t', '2000') -Window $hwnd | Out-Null
}

# ContentDialog buttons are template parts; their AutomationIds come from the template.
function Close-Dialog { Invoke-Ui @('invoke', 'CloseButton'); Invoke-Ui @('wait-for', 'CloseButton', '--gone', '-t', '3000') }

# Every control an app user can operate must be found by the tests.
function Assert-AutomationIds {
    # The table changes every second; an element that goes while the tree is read fails the whole read. Right after
    # the page changed the tree can also come back empty.
    foreach ($attempt in 1..3) {
        try {
            $inspection = Invoke-Ui @('inspect', '--interactive', '--json') -Window $hwnd | ConvertFrom-Json
            if (@($inspection.windows | ForEach-Object { $_.elements }).Count) { break }
            Start-Sleep -Milliseconds 500
        }
        catch { if ($attempt -eq 3 -or "$_" -notmatch 'stale') { throw } }
    }
    function Get-Elements($nodes) {
        foreach ($node in $nodes) {
            if ($null -ne $node) { $node; Get-Elements $node.children }
        }
    }
    $allElements = @(Get-Elements @($inspection.windows | ForEach-Object { $_.elements }))
    if (-not $allElements.Count) { throw 'Inspection returned no elements; not an accessibility PASS.' }
    $appElements = @($allElements | Where-Object {
        $_.type -match 'Button|TextBox|ComboBox|CheckBox|ToggleSwitch|TabItem|Edit' -and
        $_.name -notmatch 'Minimize|Maximize|Close|System' -and
        $_.className -notmatch 'PickerHost|#32770|CabinetWClass'
    })
    if (-not $appElements.Count) { throw 'No app controls were audited; adjust selectors rather than passing.' }
    $missingId = @($appElements | Where-Object { -not $_.automationId })
    if ($missingId.Count) {
        throw "Missing AutomationIds: $(($missingId | ForEach-Object { "$($_.type) '$($_.name)'" }) -join ', ')"
    }
}

try {
    $ArtifactDirectory = [IO.Path]::GetFullPath($ArtifactDirectory)
    New-Item -ItemType Directory -Force -Path $ArtifactDirectory | Out-Null
    if ($Demo -and $AppPid -eq 0) { throw '-Demo needs -AppPid: start "wintor --demo" first.' }
    if ($AppPid -lt 0) { throw 'AppPid must be positive, or zero to launch.' }
    if ($AppPid -gt 0) {
        if ($AppScope -ne $Target) {
            throw 'Reusing a PID requires matching -AppScope and -Target from the same live target.'
        }
    } else {
        if ($Target -eq 'local' -and (Get-Process Wintor -ErrorAction SilentlyContinue)) {
            # The app is single-instance: a second launch would hand off to the running copy.
            throw 'Wintor is already running on this machine. Close it, or pass -AppPid <pid> -AppScope local.'
        }
        $runArgs = @('run', $AppProject, '--arch', 'x64') + $ScopeArgs + @('--detach', '--json')
        if ($NoBuild) { $runArgs += '--no-build' }
        $launch = Invoke-WinAppChecked $runArgs | ConvertFrom-Json
        if ($launch.Error -or -not $launch.ProcessId -or [int]$launch.ProcessId -le 0) {
            throw "No app ProcessId. $($launch.Error)"
        }
        $AppPid = [int]$launch.ProcessId
        if ($Target -eq 'sandbox' -and
            ($launch.ProcessScope -ne 'sandbox' -or $launch.UiTargetArgs -ne "--on sandbox -a $AppPid")) {
            throw 'Launch response is missing the expected Sandbox ProcessScope / UiTargetArgs pair.'
        }
        if ($Target -eq 'local' -and $launch.ProcessScope -and $launch.ProcessScope -ne 'local') {
            throw 'Launch response belongs to a different target.'
        }
    }

    $uiStarted = $true
    Invoke-Ui @('wait-for', 'NavTorrents', '-t', '15000') | Out-Null
    # Windows PowerShell 5.1 emits a JSON array as one object: unroll it so each window is filtered on its own.
    $windows = @(Invoke-Ui @('list-windows', '--json') | ConvertFrom-Json | ForEach-Object { $_ })
    $main = $windows | Where-Object { $_.hwnd -and $_.hwnd -ne '0' -and $_.title -ne 'PopupHost' } |
        Select-Object -First 1
    if (-not $main) { throw 'No app window found in the selected target.' }
    $hwnd = [string]$main.hwnd

    # --- Torrents page -------------------------------------------------------------------
    Test-UI 'Torrents page loads with commands' {
        Invoke-Ui @('wait-for', 'AddMagnetButton', '-t', '5000')
        Invoke-Ui @('wait-for', 'OpenFileButton', '-t', '2000')
        # The command bar may move these into "…" on a narrow window, so only check they exist somewhere.
        foreach ($id in 'MoveUpButton', 'MoveDownButton') {
            try { Invoke-Ui @('wait-for', $id, '-t', '1000') | Out-Null } catch {
                Invoke-Ui @('invoke', 'MoreButton') | Out-Null
                Invoke-Ui @('wait-for', $id, '-t', '2000') | Out-Null
                Invoke-Ui @('invoke', 'MoreButton') | Out-Null
            }
        }
    }
    Test-UI 'Torrents page screenshot' { Save-Screenshot '01-torrents.png' }
    Test-UI 'Remove is reachable (directly or via the overflow menu)' {
        $inOverflow = $false
        try { Invoke-Ui @('wait-for', 'RemoveButton', '-t', '1000') | Out-Null } catch {
            Invoke-Ui @('invoke', 'MoreButton') | Out-Null
            Invoke-Ui @('wait-for', 'RemoveButton', '-t', '2000') | Out-Null
            $inOverflow = $true
        }
        $empty = $true
        try { Invoke-Ui @('wait-for', 'EmptyTitle', '-t', '500') | Out-Null } catch { $empty = $false }
        if ($empty) {
            # Nothing to select on an empty list, so Remove must be disabled.
            Invoke-Ui @('wait-for', 'RemoveButton', '-p', 'IsEnabled', '--value', 'False', '-t', '2000') | Out-Null
        }
        if ($inOverflow) { Invoke-Ui @('invoke', 'MoreButton') | Out-Null }
    }

    $hasTorrents = $true
    try { Invoke-Ui @('wait-for', 'EmptyTitle', '-t', '500') | Out-Null; $hasTorrents = $false } catch { }

    # --- Side pane, table and search (read-only) -----------------------------------------
    Test-UI 'Status filters are in the side pane' {
        foreach ($id in 'NavTorrents', 'NavDownloading', 'NavCompleted', 'NavPaused') {
            Invoke-Ui @('wait-for', $id, '-t', '2000') -Window $hwnd | Out-Null
        }
    }
    Test-UI 'Side pane filter switches the view' {
        Invoke-Ui @('invoke', 'NavCompleted') -Window $hwnd | Out-Null
        Start-Sleep -Milliseconds 400
        Save-Screenshot '01c-completed-view.png'
        Invoke-Ui @('invoke', 'NavTorrents') -Window $hwnd | Out-Null
        Invoke-Ui @('wait-for', 'AddMagnetButton', '-t', '2000') -Window $hwnd | Out-Null
    }
    Test-UI 'Column headers sort the table' {
        # Name, Progress and Status are always shown; the others depend on the user's columns and window width.
        foreach ($id in 'HeaderName', 'HeaderProgress', 'HeaderStatus') {
            Invoke-Ui @('wait-for', $id, '-t', '2000') -Window $hwnd | Out-Null
        }
        $queueShown = $true
        try { Invoke-Ui @('wait-for', 'HeaderQueue', '-t', '300') -Window $hwnd | Out-Null } catch { $queueShown = $false }
        # Sorting only when the № header is there to put the user's order back afterwards (the app remembers the sort).
        if ($queueShown) {
            Invoke-Ui @('invoke', 'HeaderStatus') -Window $hwnd | Out-Null
            Start-Sleep -Milliseconds 300
            Invoke-Ui @('invoke', 'HeaderQueue') -Window $hwnd | Out-Null
        }
    }
    Test-UI 'Columns menu turns a column on and off; locked ones cannot be turned off' {
        function Open-ColumnsMenu { Open-Popup @('invoke', 'ColumnsButton') 150 }
        $menu = Open-ColumnsMenu
        Invoke-Ui @('wait-for', 'ColumnToggleProgress', '-p', 'IsEnabled', '--value', 'False', '-t', '2000') -Window $menu | Out-Null
        Invoke-Ui @('wait-for', 'ColumnToggleStatus', '-p', 'IsEnabled', '--value', 'False', '-t', '1000') -Window $menu | Out-Null
        Save-Screenshot "01d-columns-$([guid]::NewGuid().ToString('N').Substring(0, 4)).png"
        if (-not $canChange) {
            # Turning a column on gives back room from widened columns, which would undo the user's own widths here.
            Invoke-Ui @('send-keys', 'escape') -Window $menu | Out-Null
            return
        }
        $seedsShown = $true
        try { Invoke-Ui @('wait-for', 'HeaderSeeds', '-t', '300') -Window $hwnd | Out-Null } catch { $seedsShown = $false }
        Invoke-Ui @('invoke', 'ColumnToggleSeeds') -Window $menu | Out-Null
        Start-Sleep -Milliseconds 400
        $nowShown = $true
        try { Invoke-Ui @('wait-for', 'HeaderSeeds', '-t', '500') -Window $hwnd | Out-Null } catch { $nowShown = $false }
        if ($nowShown -eq $seedsShown) { throw "Toggling Seeds did not change the table (shown before: $seedsShown)." }
        $menu = Open-ColumnsMenu
        Invoke-Ui @('invoke', 'ColumnToggleSeeds') -Window $menu | Out-Null

        # The defaults show the time left and leave the upload speed out.
        $menu = Open-ColumnsMenu
        Invoke-Ui @('invoke', 'ColumnsReset') -Window $menu | Out-Null
        Invoke-Ui @('wait-for', 'HeaderTimeLeft', '-t', '2000') -Window $hwnd | Out-Null
        Invoke-Ui @('wait-for', 'HeaderUploadSpeed', '--gone', '-t', '2000') -Window $hwnd | Out-Null
    } -Attempts 3
    Test-UI 'Search box is in the title bar' { Invoke-Ui @('wait-for', 'SearchBox', '-t', '2000') }
    if ($hasTorrents) {
        Test-UI 'Search with no match shows "nothing found", clearing it brings the list back' {
            # The AutoSuggestBox takes text through its inner template part, "TextBox".
            Invoke-Ui @('set-value', 'TextBox', 'zz-no-such-torrent-zz') -Window $hwnd
            Invoke-Ui @('wait-for', 'NothingFound', '-t', '3000') -Window $hwnd
            Save-Screenshot '01b-nothing-found.png'
            # PowerShell 5.1 drops empty native arguments; the app trims the query, so a space clears it.
            Invoke-Ui @('set-value', 'TextBox', ' ') -Window $hwnd
            Invoke-Ui @('wait-for', 'NothingFound', '--gone', '-t', '3000') -Window $hwnd
        }

        Test-UI 'A row says its status once to screen readers' {
            $tree = @(Invoke-Ui @('inspect', 'TorrentList', '--depth', '2') -Window $hwnd)
            $row = $tree | Select-String '^\s*\S+ ListItem' | Select-Object -First 1
            if (-not $row) { throw 'No torrent row found in the table.' }
            $status = 'Downloading', 'Seeding', 'Paused', 'Queued', 'Done' | Where-Object { $row.Line -match $_ }
            # Only English statuses are known here; in another language there is nothing to count.
            foreach ($s in $status) {
                if ([regex]::Matches($row.Line, $s).Count -ne 1) { throw "The row's name repeats '$s': $($row.Line)" }
            }
        }

        # --- Details pane (read-only: selects a row and looks) -----------------------------
        Test-UI 'Selecting a row shows its details in the pane below' {
            Invoke-Ui @('wait-for', 'DetailsNothingSelected', '-t', '2000') -Window $hwnd | Out-Null
            # Row slugs come from the row's text, so find the first one now; invoking selects it.
            $row = (Invoke-Ui @('inspect', 'TorrentList', '--depth', '2') -Window $hwnd |
                Select-String '^\s*(\S+) ListItem' | Select-Object -First 1).Matches.Groups[1].Value
            if (-not $row) { throw 'No torrent row found in the table.' }
            Invoke-Ui @('invoke', $row) -Window $hwnd | Out-Null
            Invoke-Ui @('wait-for', 'DownloadedLabel', '-t', '3000') -Window $hwnd | Out-Null
            Invoke-Ui @('wait-for', 'SectionTransfer', '-t', '1000') -Window $hwnd | Out-Null
            Start-Sleep -Milliseconds 1500
            Save-Screenshot '06-details-general.png'
        }
        Test-UI 'Details tabs: files, peers, trackers, speed' {
            foreach ($tab in @(@('TabFiles', 'FilesList'), @('TabTrackers', 'TrackersList'), @('TabSpeed', 'SpeedLegend'))) {
                Invoke-Ui @('invoke', $tab[0]) -Window $hwnd | Out-Null
                Invoke-Ui @('wait-for', $tab[1], '-t', '3000') -Window $hwnd | Out-Null
            }
            Start-Sleep -Milliseconds 500
            Save-Screenshot '07-details-speed.png'
            Invoke-Ui @('invoke', 'TabGeneral') -Window $hwnd | Out-Null
        }
        if ($Demo) {
            # The demo's second torrent (Sintel) has several files; its first one is a single download.
            Test-UI 'A file priority chosen in the Files tab sticks' {
                Invoke-Ui @('invoke', @(Get-Slugs 'TorrentList' 'ListItem')[1]) -Window $hwnd | Out-Null
                Invoke-Ui @('invoke', 'TabFiles') -Window $hwnd | Out-Null
                Start-Sleep -Milliseconds 1200
                $box = @(Get-Slugs 'FilesList' 'ComboBox' 4)[0]
                $list = Open-Popup @('invoke', $box, '--action', 'expand')
                Invoke-Ui @('invoke', 'High priority') -Window $list | Out-Null
                Start-Sleep -Milliseconds 1500
                $now = Invoke-Ui @('get-value', $box) -Window $hwnd
                if ("$now" -notmatch 'High') { throw "The priority reads '$now'." }
                Invoke-Ui @('invoke', 'TabGeneral') -Window $hwnd | Out-Null
            } -Attempts 3
            Test-UI 'Check files shows its progress, can be stopped, and the torrent goes back to what it did' {
                if ((Get-Row 'Sintel') -match 'Checking') {
                    Invoke-Ui @('invoke', 'Menu_StopChecking') -Window (Open-RowMenu 'Sintel') | Out-Null
                    Start-Sleep -Milliseconds 1500
                }
                $before = Get-Row 'Sintel'
                Invoke-FilesEntry 'Sintel' 'Menu_CheckFiles' | Out-Null
                Start-Sleep -Milliseconds 2500
                if ((Get-Row 'Sintel') -notmatch 'Checking files') { throw "Not checking: $(Get-Row 'Sintel')" }
                Save-Screenshot "11-check-files-$([guid]::NewGuid().ToString('N').Substring(0, 4)).png"
                Invoke-Ui @('invoke', 'Menu_StopChecking') -Window (Open-RowMenu 'Sintel') | Out-Null
                Start-Sleep -Milliseconds 1500
                $status = 'Downloading', 'Seeding', 'Paused', 'Queued' | Where-Object { $before -match $_ } | Select-Object -First 1
                if (-not $status -or (Get-Row 'Sintel') -notmatch $status) { throw "Before: $before After: $(Get-Row 'Sintel')" }
            } -Attempts 3
            Test-UI 'Files move to another folder with progress, one after the other, and can be stopped' {
                foreach ($name in 'Sintel', 'ubuntu') {
                    if ((Get-Row $name) -match 'Moving|to move') {
                        Invoke-Ui @('invoke', 'Menu_StopMoving') -Window (Open-RowMenu $name) | Out-Null
                        Start-Sleep -Milliseconds 1500
                    }
                }
                Invoke-FilesEntry 'Sintel' 'Menu_MoveFiles' | Out-Null
                Invoke-FilesEntry 'ubuntu' 'Menu_MoveFiles' | Out-Null
                Start-Sleep -Milliseconds 1500
                if ((Get-Row 'Sintel') -notmatch 'Moving files') { throw "Not moving: $(Get-Row 'Sintel')" }
                if ((Get-Row 'ubuntu') -notmatch 'Waiting to move files') { throw "Not waiting: $(Get-Row 'ubuntu')" }
                Save-Screenshot "12-move-files-$([guid]::NewGuid().ToString('N').Substring(0, 4)).png"
                foreach ($name in 'ubuntu', 'Sintel') {
                    Invoke-Ui @('invoke', 'Menu_StopMoving') -Window (Open-RowMenu $name) | Out-Null
                    Start-Sleep -Milliseconds 1500
                    if ((Get-Row $name) -match 'Moving|to move') { throw "Still moving: $(Get-Row $name)" }
                }
            } -Attempts 3
            function Set-SeedingLimit([string]$Ratio) {
                Show-RowMenu $hwnd 'Sintel'
                $menu = @(Invoke-Ui @('list-windows', '--json') | ConvertFrom-Json | ForEach-Object { $_ } |
                    Where-Object { $_.title -eq 'PopupHost' -and $_.height -gt 200 }) | Select-Object -Last 1
                Invoke-Ui @('invoke', 'Menu_SeedingLimit') -Window "$($menu.hwnd)" | Out-Null
                Invoke-Ui @('wait-for', 'SeedingLimitOwn', '-t', '3000') | Out-Null
                if ($Ratio -match '^\d') {
                    Invoke-Ui @('invoke', 'SeedingLimitOwn') | Out-Null
                    Invoke-Ui @('wait-for', 'SeedingLimitRatio', '-t', '3000') | Out-Null
                    Invoke-Ui @('set-value', 'SeedingLimitRatio', $Ratio) | Out-Null
                } else {
                    Invoke-Ui @('invoke', "SeedingLimit$Ratio") | Out-Null
                    Invoke-Ui @('wait-for', 'SeedingLimitRatio', '--gone', '-t', '3000') | Out-Null
                }
                Save-Screenshot "14-seeding-limit-$Ratio.png"
                Invoke-Ui @('invoke', 'PrimaryButton') | Out-Null
                Invoke-Ui @('wait-for', 'SeedingLimitOwn', '--gone', '-t', '3000') | Out-Null
                Start-Sleep -Milliseconds 1500
            }
            Test-UI 'A seeding limit stops a torrent and says why; a higher one lets it go on' {
                Set-SeedingLimit '1'
                $row = Get-Row 'Sintel'
                if ($row -notmatch 'Limit reached') { throw "Not stopped: $row" }
                Save-Screenshot '14-seeding-limit-reached.png'
                Set-SeedingLimit '5'
                $row = Get-Row 'Sintel'
                if ($row -match 'limit reached' -or $row -notmatch 'Seeding') { throw "Does not go on: $row" }
                Set-SeedingLimit 'AsSettings'
            }
            Test-UI 'The general seeding limit stops torrents, but not one with "No limit"' {
                function Set-General([string]$Ratio) {
                    Invoke-Ui @('invoke', 'SettingsItem') -Window $hwnd | Out-Null
                    Invoke-Ui @('wait-for', 'SeedingLimitCard', '-t', '3000') -Window $hwnd | Out-Null
                    Expand-Card 'SeedingLimitCard'
                    Invoke-Ui @('scroll-into-view', 'SeedingHoursBox') -Window $hwnd | Out-Null
                    Invoke-Ui @('set-value', 'SeedingRatioBox', $Ratio) -Window $hwnd | Out-Null
                    Start-Sleep -Milliseconds 2500 # applied once the box has stood still
                    Save-Screenshot "15-general-seeding-limit-$Ratio.png"
                    $card = "$(Invoke-Ui @('inspect', 'SeedingLimitCard', '--depth', '3') -Window $hwnd)" -replace '\s+', ' '
                    if ($card -notmatch $(if ($Ratio -eq '0') { 'Off:' } else { "ratio $Ratio" })) { throw "The card says: $card" }
                    Invoke-Ui @('invoke', 'NavTorrents') -Window $hwnd | Out-Null
                    Invoke-Ui @('wait-for', 'TorrentList', '-t', '3000') -Window $hwnd | Out-Null
                    Start-Sleep -Milliseconds 1500
                }
                Set-General '1'
                if ((Get-Row 'Sintel') -notmatch 'Limit reached') { throw "Not stopped: $(Get-Row 'Sintel')" }
                Set-SeedingLimit 'None'
                if ((Get-Row 'Sintel') -notmatch 'Seeding') { throw "Its own choice does not win: $(Get-Row 'Sintel')" }
                Set-SeedingLimit 'AsSettings'
                if ((Get-Row 'Sintel') -notmatch 'Limit reached') { throw "Does not go by Settings: $(Get-Row 'Sintel')" }
                Set-General '0'
                if ((Get-Row 'Sintel') -notmatch 'Seeding') { throw "Does not go on: $(Get-Row 'Sintel')" }
            }
            Test-UI 'Trackers can be added and removed; what is no address is refused' {
                Invoke-Ui @('invoke', @(Get-Slugs 'TorrentList' 'ListItem')[0]) -Window $hwnd | Out-Null
                Invoke-Ui @('invoke', 'TabTrackers') -Window $hwnd | Out-Null
                Invoke-Ui @('wait-for', 'AddTrackersButton', '-t', '3000') -Window $hwnd | Out-Null
                Start-Sleep -Milliseconds 1200
                $before = @(Get-Slugs 'TrackersList' 'ListItem' 1).Count
                Invoke-Ui @('invoke', 'AddTrackersButton') -Window $hwnd | Out-Null
                Invoke-Ui @('wait-for', 'TrackersInput', '-t', '3000') | Out-Null
                Invoke-Ui @('set-value', 'TrackersInput', 'no address') | Out-Null
                Invoke-Ui @('invoke', 'PrimaryButton') | Out-Null
                Invoke-Ui @('wait-for', 'TrackersProblem', '-t', '3000') | Out-Null
                Save-Screenshot '13-add-trackers.png'
                Invoke-Ui @('set-value', 'TrackersInput', 'udp://tracker.example.org:1337/announce') | Out-Null
                Invoke-Ui @('invoke', 'PrimaryButton') | Out-Null
                Invoke-Ui @('wait-for', 'TrackersInput', '--gone', '-t', '3000') | Out-Null
                Start-Sleep -Milliseconds 1500
                $rows = @(Get-Slugs 'TrackersList' 'ListItem' 1).Count
                if ($rows -ne $before + 1) { throw "$before trackers before, $rows after adding one." }
                Save-Screenshot '13-trackers.png'
                Invoke-Ui @('invoke', 'AskTrackersButton') -Window $hwnd | Out-Null
                Invoke-Ui @('wait-for', 'AskTrackersButton', '-p', 'IsEnabled', '--value', 'False', '-t', '3000') -Window $hwnd | Out-Null
                Invoke-Ui @('invoke', @(Get-Slugs 'TrackersList' 'Button' 3)[-1]) -Window $hwnd | Out-Null
                Invoke-Ui @('wait-for', 'PrimaryButton', '-t', '3000') | Out-Null
                Invoke-Ui @('invoke', 'PrimaryButton') | Out-Null
                Start-Sleep -Milliseconds 1800
                $rows = @(Get-Slugs 'TrackersList' 'ListItem' 1).Count
                if ($rows -ne $before) { throw "$before trackers before, $rows after removing the new one." }
                Invoke-Ui @('invoke', 'TabGeneral') -Window $hwnd | Out-Null
            }
            Test-UI 'Compact density makes the command bar and the rows lower, and Normal brings them back' {
                function Set-Density([string]$Name) {
                    Invoke-Ui @('invoke', 'SettingsItem') -Window $hwnd | Out-Null
                    Invoke-Ui @('wait-for', 'DensityCard', '-t', '3000') -Window $hwnd | Out-Null
                    $box = @(Get-Slugs 'DensityCard' 'ComboBox' 3)[0]
                    $list = Open-Popup @('invoke', $box, '--action', 'expand')
                    Invoke-Ui @('invoke', $Name) -Window $list | Out-Null
                    Invoke-Ui @('invoke', 'NavTorrents') -Window $hwnd | Out-Null
                    Start-Sleep -Milliseconds 1000
                }
                function Get-Heights {
                    $page = "$(Invoke-Ui @('inspect', 'OpenFileButton', '--depth', '0') -Window $hwnd)"
                    $rows = "$(Invoke-Ui @('inspect', 'TorrentList', '--depth', '1') -Window $hwnd)"
                    $row = [regex]::Match($rows, 'ListItem .*?\(-?\d+,-?\d+ \d+x(\d+)\)').Groups[1].Value
                    $button = [regex]::Match($page, '\(-?\d+,-?\d+ \d+x(\d+)\)').Groups[1].Value
                    if (-not $row -or -not $button) { throw "No sizes in: $page" }
                    [int]$button, [int]$row
                }
                Set-Density 'Normal'
                $normal = Get-Heights
                Set-Density 'Compact'
                Save-Screenshot "09-compact-$([guid]::NewGuid().ToString('N').Substring(0, 4)).png"
                $compact = Get-Heights
                Set-Density 'Normal'
                $back = Get-Heights
                if ($compact[0] -ge $normal[0] -or $compact[1] -ge $normal[1]) { throw "Normal $normal, compact $compact." }
                if ("$back" -ne "$normal") { throw "Normal $normal, after going back $back." }
            } -Attempts 3
            Test-UI 'Changing the order without a download limit offers one, once' {
                Invoke-Ui @('invoke', 'SettingsItem') -Window $hwnd | Out-Null
                Invoke-Ui @('wait-for', 'QueueBox', '-t', '3000') -Window $hwnd | Out-Null
                Invoke-Ui @('set-value', 'QueueBox', '0') -Window $hwnd | Out-Null
                Invoke-Ui @('invoke', 'NavTorrents') -Window $hwnd | Out-Null
                Start-Sleep -Milliseconds 1200
                $before = @(Get-Slugs 'TorrentList' 'ListItem')[2]
                Invoke-Ui @('invoke', $before) -Window $hwnd | Out-Null
                Invoke-Ui @('invoke', 'MoveUpButton') -Window $hwnd | Out-Null
                Invoke-Ui @('wait-for', 'ActionButton', '-t', '3000') -Window $hwnd | Out-Null
                Save-Screenshot '08-limit-tip.png'
                Invoke-Ui @('invoke', 'ActionButton') -Window $hwnd | Out-Null
                Invoke-Ui @('wait-for', 'ActionButton', '--gone', '-t', '3000') -Window $hwnd | Out-Null
                # Five were downloading, so with the limit of three some of them wait now.
                Start-Sleep -Milliseconds 1500
                $rows = "$(Invoke-Ui @('inspect', 'TorrentList', '--depth', '2') -Window $hwnd)"
                if ($rows -notmatch 'Queued') { throw 'The limit did not hold any torrent back.' }
                Invoke-Ui @('invoke', 'MoveUpButton') -Window $hwnd | Out-Null
                Start-Sleep -Milliseconds 600
                Invoke-Ui @('wait-for', 'ActionButton', '--gone', '-t', '500') -Window $hwnd | Out-Null
            }
        }
    }

    # --- Create a torrent (of a small file of our own, without seeding: the list stays as it is) ---
    $shared = Join-Path $ArtifactDirectory 'create-torrent'
    Test-UI 'Create a torrent of a file' {
        Remove-Item $shared -Recurse -Force -ErrorAction SilentlyContinue
        New-Item -ItemType Directory $shared | Out-Null
        Set-Content (Join-Path $shared 'notes.txt') 'Wintor UI test'
        $menu = Open-Popup @('invoke', 'MoreButton')
        Invoke-Ui @('invoke', 'CreateTorrentButton') -Window $menu | Out-Null
        Invoke-Ui @('wait-for', 'CreateDialogSource', '-t', '3000') | Out-Null
        Invoke-Ui @('wait-for', 'PrimaryButton', '-p', 'IsEnabled', '--value', 'False', '-t', '2000') | Out-Null
        Invoke-Ui @('set-value', 'CreateDialogSource', (Join-Path $shared 'notes.txt')) | Out-Null
        Invoke-Ui @('wait-for', 'PrimaryButton', '-p', 'IsEnabled', '--value', 'True', '-t', '2000') | Out-Null
        Invoke-Ui @('set-value', 'CreateDialogTrackers', 'not a tracker') | Out-Null
        Invoke-Ui @('invoke', 'PrimaryButton') | Out-Null
        Invoke-Ui @('wait-for', 'CreateDialogProblem', '-t', '3000') | Out-Null
        Invoke-Ui @('set-value', 'CreateDialogTrackers', 'udp://tracker.example:1337/announce') | Out-Null
        Invoke-Ui @('invoke', 'CreateDialogSeed') | Out-Null
        Save-Screenshot '02-create-torrent.png'
        Invoke-Ui @('invoke', 'PrimaryButton') | Out-Null
        Invoke-Ui @('wait-for', 'CreateDialogDonePath', '-t', '10000') | Out-Null
        Close-Dialog
        $made = Get-Content (Join-Path $shared 'notes.txt.torrent') -Raw
        if ($made -notmatch 'udp://tracker\.example:1337/announce' -or $made -notmatch '4:name9:notes\.txt') { throw 'The .torrent is not what was asked for.' }
    }
    Remove-Item $shared -Recurse -Force -ErrorAction SilentlyContinue

    # --- Add magnet dialog (validation only, nothing is added) ---------------------------
    Test-UI 'Magnet dialog opens' {
        Invoke-Ui @('invoke', 'AddMagnetButton')
        Invoke-Ui @('wait-for', 'MagnetInput', '-t', '3000')
    }
    Test-UI 'Magnet dialog rejects invalid input' {
        Invoke-Ui @('set-value', 'MagnetInput', 'not a magnet link')
        Invoke-Ui @('wait-for', 'PrimaryButton', '-p', 'IsEnabled', '--value', 'False', '-t', '2000')
    }
    Test-UI 'Magnet dialog accepts a magnet link' {
        Invoke-Ui @('set-value', 'MagnetInput', $TestMagnet)
        Invoke-Ui @('wait-for', 'PrimaryButton', '-p', 'IsEnabled', '--value', 'True', '-t', '2000')
    }
    Test-UI 'Magnet dialog screenshot' { Save-Screenshot '02-magnet-dialog.png' }

    if ($Target -eq 'sandbox') {
        # --- Add and remove a torrent (sandbox only: changes app state and downloads) ----
        Test-UI 'Adding a magnet shows it in the list' {
            Invoke-Ui @('invoke', 'PrimaryButton')
            Invoke-Ui @('wait-for', 'TorrentList', '-t', '10000')
            Invoke-Ui @('wait-for', 'Big Buck Bunny', '-t', '30000')
        }
        Test-UI 'Torrent list screenshot' { Save-Screenshot '03-torrent-added.png' }
        Test-UI 'Remove asks for confirmation and removes' {
            Invoke-Ui @('invoke', 'Big Buck Bunny')
            Invoke-Ui @('wait-for', 'RemoveButton', '-p', 'IsEnabled', '--value', 'True', '-t', '3000')
            Invoke-Ui @('invoke', 'RemoveButton')
            Invoke-Ui @('wait-for', 'DeleteFilesCheckBox', '-t', '3000')
            Save-Screenshot '04-remove-dialog.png'
            Invoke-Ui @('invoke', 'PrimaryButton')
            Invoke-Ui @('wait-for', 'EmptyTitle', '-t', '10000')
        }
    } else {
        Test-UI 'Magnet dialog cancels' { Close-Dialog }
    }

    # --- Actions -------------------------------------------------------------------------
    Test-UI 'Actions menu offers "When done", Off by default; a choice sticks and goes back to Off' {
        function Open-WhenDoneMenu {
            foreach ($attempt in 1..4) {
                try {
                    $popup = Open-Popup @('invoke', 'NavActions')
                    Invoke-Ui @('wait-for', 'ActionsPauseAll', '-t', '2000') -Window $popup | Out-Null
                    Invoke-Ui @('invoke', 'WhenDoneMenu') -Window $popup | Out-Null
                } catch { continue } # it closed again: see Open-Popup
                Start-Sleep -Milliseconds 400
                # The submenu is a popup of its own, opened last.
                $sub = @(Invoke-Ui @('list-windows', '--json') | ConvertFrom-Json | ForEach-Object { $_ } |
                    Where-Object { $_.title -eq 'PopupHost' -and "$($_.hwnd)" -ne $popup -and $_.height -gt 200 }) | Select-Object -Last 1
                if ($sub) { return [string]$sub.hwnd }
            }
            throw '"When done" submenu did not open.'
        }
        $menu = Open-WhenDoneMenu
        Invoke-Ui @('wait-for', 'WhenDone_Off', '-p', 'ToggleState', '--value', 'On', '-t', '2000') -Window $menu | Out-Null
        foreach ($id in 'WhenDone_Quit_Downloads', 'WhenDone_Restart_All', 'WhenDone_ShutDown_Downloads', 'WhenDone_ShutDown_All') {
            Invoke-Ui @('wait-for', $id, '-t', '1000') -Window $menu | Out-Null
        }
        Save-Screenshot "04b-when-done-$([guid]::NewGuid().ToString('N').Substring(0, 4)).png"
        # Only ever pick Quit here: even if it fired, it would close Wintor, never the PC running the tests.
        Invoke-Ui @('invoke', 'WhenDone_Quit_All') -Window $menu | Out-Null
        $menu = Open-WhenDoneMenu
        Invoke-Ui @('wait-for', 'WhenDone_Quit_All', '-p', 'ToggleState', '--value', 'On', '-t', '2000') -Window $menu | Out-Null
        Invoke-Ui @('invoke', 'WhenDone_Off') -Window $menu | Out-Null
    } -Attempts 3

    # --- Settings ------------------------------------------------------------------------
    Test-UI 'Settings page opens' {
        Invoke-Ui @('invoke', 'SettingsItem')
        Invoke-Ui @('wait-for', 'ThemeCard', '-t', '3000')
        Invoke-Ui @('wait-for', 'ChangeFolderButton', '-t', '2000')
    }
    Test-UI 'Search box searches settings too' {
        Invoke-Ui @('set-value', 'TextBox', 'zz-no-such-setting-zz') -Window $hwnd | Out-Null
        Invoke-Ui @('wait-for', 'SettingsNothingFound', '-t', '3000') -Window $hwnd | Out-Null
        Invoke-Ui @('set-value', 'TextBox', ' ') -Window $hwnd | Out-Null
        Invoke-Ui @('wait-for', 'SettingsNothingFound', '--gone', '-t', '3000') -Window $hwnd | Out-Null
    }
    Test-UI 'Settings has appearance, speed, connection and Windows sections' {
        foreach ($id in 'ThemeBox', 'BackdropBox', 'WatchFolderSwitch', 'NotifySwitch', 'QueueBox', 'SeedingLimitCard', 'DownloadLimitBox', 'UploadLimitBox', 'PortBox', 'NetworkBox', 'ProxySwitch', 'IpFilterSwitch', 'StartupSwitch', 'KeepAwakeSwitch', 'TraySwitch', 'TrayIconBox') {
            Invoke-Ui @('wait-for', $id, '-t', '2000') | Out-Null
        }
    }
    if ($canChange) {
        Test-UI 'Alternative speed limits: the schedule shows its hours and days, Actions switches them' {
            function Get-CardText([string]$Id) { "$(Invoke-Ui @('inspect', $Id, '--depth', '3') -Window $hwnd)" -replace '\s+', ' ' }
            function Switch-Limits([string]$Expected) {
                $menu = Open-Popup @('invoke', 'NavActions')
                $text = "$(Invoke-Ui @('inspect', 'ActionsAlternativeLimits', '--depth', '0') -Window $menu)"
                if ($text -notmatch $Expected) { throw "Expected '$Expected', the menu says: $text" }
                Invoke-Ui @('invoke', 'ActionsAlternativeLimits') -Window $menu | Out-Null
                Start-Sleep -Milliseconds 500
            }
            Expand-Card 'AltLimitsCard'
            Invoke-Ui @('wait-for', 'AltDownloadBox', '-t', '2000') -Window $hwnd | Out-Null
            # A failed attempt may have left them on.
            if ((Get-CardText 'ScheduleCard') -match 'Turns o') { Invoke-Ui @('invoke', 'ScheduleSwitch') -Window $hwnd | Out-Null }
            if ((Get-CardText 'AltLimitsCard') -match 'limits are on') { Switch-Limits 'Turn off' }

            Switch-Limits 'Turn on'
            if ((Get-CardText 'AltLimitsCard') -notmatch 'limits are on') { throw 'The card does not say the limits are on.' }
            Switch-Limits 'Turn off'
            if ((Get-CardText 'AltLimitsCard') -match 'limits are on') { throw 'The card still says the limits are on.' }

            Invoke-Ui @('wait-for', 'ScheduleDayMonday', '--gone', '-t', '1000') -Window $hwnd | Out-Null
            Invoke-Ui @('invoke', 'ScheduleSwitch') -Window $hwnd | Out-Null
            foreach ($id in 'ScheduleFromPicker', 'ScheduleToPicker', 'ScheduleDayMonday', 'ScheduleDaySunday') {
                Invoke-Ui @('wait-for', $id, '-t', '2000') -Window $hwnd | Out-Null
            }
            if ((Get-CardText 'ScheduleCard') -notmatch 'Turns (on|off):') { throw "No next change in: $(Get-CardText 'ScheduleCard')" }
            Invoke-Ui @('scroll-into-view', 'ScheduleDaySunday') -Window $hwnd | Out-Null
            Start-Sleep -Milliseconds 400
            Save-Screenshot "10-speed-schedule-$([guid]::NewGuid().ToString('N').Substring(0, 4)).png"
            Invoke-Ui @('invoke', 'ScheduleSwitch') -Window $hwnd | Out-Null
        } -Attempts 3
    }
    if ($Demo) {
        Test-UI 'Network adapter: a disconnected VPN stays chosen, says so on every page, and leaving it asks' {
            function Select-Adapter([string]$Name) {
                if ("$(Invoke-Ui @('inspect', 'NetworkBox', '--depth', '0') -Window $hwnd)" -notmatch '\[expanded\]') {
                    Invoke-Ui @('invoke', 'NetworkBox') -Window $hwnd | Out-Null
                    Start-Sleep -Milliseconds 500
                }
                $item = Invoke-Ui @('inspect', 'NetworkBox', '--depth', '2') -Window $hwnd |
                    Select-String "^\s*(\S+) ListItem `"$Name" | Select-Object -First 1
                if (-not $item) { throw "No adapter $Name in the list." }
                Invoke-Ui @('invoke', $item.Matches.Groups[1].Value) -Window $hwnd | Out-Null
                Start-Sleep -Milliseconds 800
            }
            function Assert-Chosen([string]$Expected) {
                $text = "$(Invoke-Ui @('get-value', 'NetworkBox') -Window $hwnd)"
                if ($text -notmatch $Expected) { throw "Expected '$Expected' to be chosen, the box says: $text" }
            }
            # A failed attempt may have left an adapter chosen: then going back to "Any" asks.
            function Reset-Adapter {
                Select-Adapter 'Any'
                try { Invoke-Ui @('invoke', 'PrimaryButton') -Window $hwnd | Out-Null } catch { }
                Invoke-Ui @('wait-for', 'ConnectionBar', '--gone', '-t', '3000') -Window $hwnd | Out-Null
            }

            Reset-Adapter
            Select-Adapter 'Work VPN'
            Invoke-Ui @('wait-for', 'ConnectionBar', '-t', '3000') -Window $hwnd | Out-Null
            Assert-Chosen 'Work VPN.+not connected'
            Invoke-Ui @('invoke', 'NavTorrents') -Window $hwnd | Out-Null
            Invoke-Ui @('wait-for', 'ConnectionBarButton', '-t', '3000') -Window $hwnd | Out-Null
            Invoke-Ui @('invoke', 'ConnectionBarButton') -Window $hwnd | Out-Null
            Invoke-Ui @('wait-for', 'NetworkBox', '-t', '3000') -Window $hwnd | Out-Null

            Select-Adapter 'Any'
            Invoke-Ui @('invoke', 'CloseButton') -Window $hwnd | Out-Null
            Start-Sleep -Milliseconds 600
            Assert-Chosen 'Work VPN'
            Invoke-Ui @('wait-for', 'ConnectionBar', '-t', '1000') -Window $hwnd | Out-Null

            Select-Adapter 'Any'
            Invoke-Ui @('invoke', 'PrimaryButton') -Window $hwnd | Out-Null
            Invoke-Ui @('wait-for', 'ConnectionBar', '--gone', '-t', '3000') -Window $hwnd | Out-Null
            Assert-Chosen 'Any'
        } -Attempts 2
        Test-UI 'SOCKS5 proxy: without an address or an answer torrents stop, and every page says so' {
            function Set-Proxy([bool]$On) {
                Invoke-Ui @('scroll-into-view', 'ProxySwitch') -Window $hwnd | Out-Null
                $isOn = "$(Invoke-Ui @('inspect', 'ProxySwitch', '--depth', '0') -Window $hwnd)" -match '\[on\]'
                if ($isOn -ne $On) { Invoke-Ui @('invoke', 'ProxySwitch') -Window $hwnd | Out-Null }
                Start-Sleep -Milliseconds 800
            }
            function Assert-Bar([string]$Expected) {
                $text = "$(Invoke-Ui @('inspect', 'ConnectionBar', '--depth', '2') -Window $hwnd)"
                if ($text -notmatch $Expected) { throw "Expected '$Expected' above the page: $text" }
            }

            # Turning it on opens the card: the address is the next thing to enter.
            Set-Proxy $false
            Set-Proxy $true
            Invoke-Ui @('wait-for', 'ProxyHostBox', '-t', '3000') -Window $hwnd | Out-Null
            foreach ($id in 'ProxyPortBox', 'ProxyUserBox', 'ProxyPasswordBox') {
                Invoke-Ui @('wait-for', $id, '-t', '2000') -Window $hwnd | Out-Null
            }
            Invoke-Ui @('set-value', 'ProxyHostBox', 'proxy.invalid') -Window $hwnd | Out-Null
            Invoke-Ui @('invoke', 'NavTorrents') -Window $hwnd | Out-Null
            Invoke-Ui @('wait-for', 'ConnectionBarButton', '-t', '3000') -Window $hwnd | Out-Null
            Assert-Bar 'proxy\.invalid:1080 does not answer'
            Invoke-Ui @('invoke', 'ConnectionBarButton') -Window $hwnd | Out-Null
            Invoke-Ui @('wait-for', 'ProxySwitch', '-t', '3000') -Window $hwnd | Out-Null
            Set-Proxy $false
            Set-Proxy $true
            if ("$(Invoke-Ui @('inspect', 'ConnectionBar', '--depth', '2') -Window $hwnd)" -notmatch 'proxy\.invalid') { throw 'The address was forgotten.' }
            Set-Proxy $false
            Invoke-Ui @('wait-for', 'ConnectionBar', '--gone', '-t', '3000') -Window $hwnd | Out-Null
        } -Attempts 1
    }
    Test-UI 'About expander opens' {
        Expand-Card 'AboutCard'
        foreach ($id in 'WhatsNewLink', 'GitHubLink', 'PrivacyLink', 'StoreLink', 'RateLink') {
            Invoke-Ui @('wait-for', $id, '-t', '2000') | Out-Null
        }
        Start-Sleep -Milliseconds 400
        Save-Screenshot '05-settings.png'
    }
    Test-UI 'Back to torrents' {
        Invoke-Ui @('invoke', 'NavTorrents')
        Invoke-Ui @('wait-for', 'AddMagnetButton', '-t', '3000')
    }

    # --- Feeds ---------------------------------------------------------------------------
    Test-UI 'Feeds page opens' {
        Invoke-Ui @('invoke', 'NavFeeds') -Window $hwnd | Out-Null
        # The list of feeds, or what feeds are and how to add the first one.
        try { Invoke-Ui @('wait-for', 'FeedsList', '-t', '4000') -Window $hwnd | Out-Null }
        catch { Invoke-Ui @('wait-for', 'FeedsEmptyAdd', '-t', '1000') -Window $hwnd | Out-Null }
        Save-Screenshot '10-feeds.png'
    }
    if ($Demo) {
        # DemoFeeds answers these addresses without a network: page.html is no feed, moved.xml is one only the first time.
        function Get-Tree([string]$Id, [int]$Depth = 4) { "$(Invoke-Ui @('inspect', $Id, '--depth', "$Depth") -Window $hwnd)" }
        function Wait-Tree([string]$Id, [string]$Pattern) {
            foreach ($i in 1..12) {
                $tree = Get-Tree $Id
                if ($tree -match $Pattern) { return }
                Start-Sleep -Milliseconds 300
            }
            throw "'$Pattern' did not appear in $Id`: $tree"
        }
        Test-UI 'A wrong feed address is explained in the dialog, without the address' {
            Invoke-Ui @('invoke', 'FeedsAdd') -Window $hwnd | Out-Null
            Invoke-Ui @('wait-for', 'FeedAddressBox', '-t', '3000') -Window $hwnd | Out-Null
            foreach ($case in @(
                @('magnet:?xt=urn:btih:0', 'not a web address'),
                @('feeds.example.org/page.html?passkey=SECRET', 'no feed at this address'),
                @('https://feeds.example.org/none.xml', 'nothing at this address'))) {
                Invoke-Ui @('set-value', 'FeedAddressBox', $case[0]) -Window $hwnd | Out-Null
                Invoke-Ui @('invoke', 'PrimaryButton') -Window $hwnd | Out-Null
                Wait-Tree 'FeedDialogError' $case[1]
                if ((Get-Tree 'FeedDialogError') -match 'SECRET') { throw 'The message shows the key in the address.' }
            }
            Close-Dialog
        }
        Test-UI 'A feed is added, its failure is shown, it is renamed and removed; the others stay' {
            Invoke-Ui @('invoke', 'FeedsAdd') -Window $hwnd | Out-Null
            Invoke-Ui @('wait-for', 'FeedAddressBox', '-t', '3000') -Window $hwnd | Out-Null
            Invoke-Ui @('set-value', 'FeedAddressBox', 'https://feeds.example.org/moved.xml') -Window $hwnd | Out-Null
            Invoke-Ui @('invoke', 'PrimaryButton') -Window $hwnd | Out-Null
            Wait-Tree 'FeedsList' 'Moved feed'
            Invoke-Ui @('invoke', 'FeedCheck') -Window $hwnd | Out-Null
            Invoke-Ui @('wait-for', 'FeedProblemBar', '-t', '3000') -Window $hwnd | Out-Null
            Wait-Tree 'FeedItems' 'Big Buck Bunny'
            Save-Screenshot '11-feed-problem.png'

            $menu = Open-Popup @('invoke', 'FeedMore')
            Invoke-Ui @('invoke', 'Feeds_Edit') -Window $menu | Out-Null
            Invoke-Ui @('wait-for', 'FeedNameBox', '-t', '3000') -Window $hwnd | Out-Null
            Invoke-Ui @('set-value', 'FeedNameBox', 'Renamed feed') -Window $hwnd | Out-Null
            Invoke-Ui @('invoke', 'PrimaryButton') -Window $hwnd | Out-Null
            Wait-Tree 'FeedsList' 'Renamed feed'

            $menu = Open-Popup @('invoke', 'FeedMore')
            Invoke-Ui @('invoke', 'Feeds_Remove') -Window $menu | Out-Null
            Invoke-Ui @('wait-for', 'PrimaryButton', '-t', '3000') -Window $hwnd | Out-Null
            Invoke-Ui @('invoke', 'PrimaryButton') -Window $hwnd | Out-Null
            Start-Sleep -Milliseconds 800
            $tree = Get-Tree 'FeedsList'
            if ($tree -match 'Renamed feed' -or $tree -notmatch 'Linux releases') { throw "After removing: $tree" }
        }
        Test-UI 'An item is downloaded by hand and says so' {
            Invoke-Ui @('invoke', @(Get-Slugs 'FeedsList' 'ListItem')[0]) -Window $hwnd | Out-Null
            Wait-Tree 'FeedItems' 'Debian'
            $before = ([regex]::Matches((Get-Tree 'FeedItems' 5), '"Added"')).Count
            Invoke-Ui @('invoke', 'FeedItemDownload') -Window $hwnd | Out-Null
            Start-Sleep -Milliseconds 1000
            $after = ([regex]::Matches((Get-Tree 'FeedItems' 5), '"Added"')).Count
            if ($after -ne $before + 1) { throw "Added items: $before before, $after after." }
        }
        Test-UI 'A rule shows what fits while it is written, and asks before it downloads what is there' {
            Invoke-Ui @('invoke', 'FeedsRulesTab') -Window $hwnd | Out-Null
            Invoke-Ui @('wait-for', 'FeedsRuleList', '-t', '3000') -Window $hwnd | Out-Null
            Invoke-Ui @('invoke', 'FeedsAdd') -Window $hwnd | Out-Null
            Invoke-Ui @('wait-for', 'FeedRuleContains', '-t', '3000') -Window $hwnd | Out-Null
            Invoke-Ui @('set-value', 'FeedRuleContains', 'zz-nothing') -Window $hwnd | Out-Null
            Wait-Tree 'FeedRulePreviewSummary' 'Nothing in the feeds fits'
            Invoke-Ui @('set-value', 'FeedRuleContains', 'mint') -Window $hwnd | Out-Null
            Wait-Tree 'FeedRulePreviewSummary' 'Fits now: 1 of 8'
            Save-Screenshot '12-feed-rule.png'
            Invoke-Ui @('invoke', 'PrimaryButton') -Window $hwnd | Out-Null
            Invoke-Ui @('wait-for', 'SecondaryButton', '-t', '3000') -Window $hwnd | Out-Null
            Wait-Tree 'FeedAskDialog' 'Linux Mint'
            Invoke-Ui @('invoke', 'SecondaryButton') -Window $hwnd | Out-Null
            Wait-Tree 'FeedsRuleList' '"mint'
            Invoke-Ui @('invoke', 'FeedsTab') -Window $hwnd | Out-Null
            Start-Sleep -Milliseconds 500
            if ((Get-Tree 'FeedItems' 2) -match 'Linux Mint[^"]*, Added') { throw 'It was downloaded without consent.' }
        }
    }

    # --- Accessibility -------------------------------------------------------------------
    Test-UI 'Controls of the feeds page have AutomationIds' { Assert-AutomationIds }
    Test-UI 'App controls have AutomationIds' {
        Invoke-Ui @('invoke', 'NavTorrents') -Window $hwnd | Out-Null
        Invoke-Ui @('wait-for', 'AddMagnetButton', '-t', '3000') -Window $hwnd | Out-Null
        Assert-AutomationIds
    }
} catch {
    $results.Add(@{ name = 'Target setup / test execution'; status = 'FAIL'; detail = "$_" })
} finally {
    try {
        if ($uiStarted) { Invoke-WinAppChecked (@('ui', 'yield') + $ScopeArgs) | Out-Null }
    } catch {
        $results.Add(@{ name = 'Release UI workflow'; status = 'FAIL'; detail = "$_" })
    } finally {
        $env:WINAPP_UI_WORKFLOW_ID = $previousWorkflowId
    }
}

$failed = @($results | Where-Object { $_.status -eq 'FAIL' }).Count
$report = [ordered]@{
    target = $Target; appPid = $AppPid; workflowId = $WorkflowId
    passed = $results.Count - $failed; failed = $failed
    results = @($results.ToArray()); screenshots = @($screenshots.ToArray())
}
$resultsPath = Join-Path $ArtifactDirectory 'results.json'
$report | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $resultsPath -Encoding utf8
Write-Host "Passed: $($report.passed) | Failed: $failed | Results: $resultsPath"
if ($failed) { exit 1 }
exit 0
