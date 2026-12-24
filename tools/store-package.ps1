# Builds the Microsoft Store upload. Wintor.msixupload is a zip of the unsigned x64 + ARM64 bundle and one symbol file
# (.appxsym, a zip of the .pdb files) per architecture; "winapp package" alone makes only the bundle.
param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '..'),
    [string]$WinApp = 'winapp'
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$OutputDirectory = (New-Item -ItemType Directory -Force $OutputDirectory).FullName
$project = Join-Path $PSScriptRoot '..\src\Wintor.App\Wintor.App.csproj'
$bundle = Join-Path $OutputDirectory 'Wintor.msixbundle'
$upload = Join-Path $OutputDirectory 'Wintor.msixupload'
Remove-Item $bundle, $upload -ErrorAction SilentlyContinue

& $WinApp package $project -c Release --arch x64 --arch arm64 --no-sign --output $bundle | Out-Host
if ($LASTEXITCODE -ne 0) { throw "winapp package failed (exit $LASTEXITCODE)" }

$work = Join-Path ([IO.Path]::GetTempPath()) "wintor-store-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory "$work\packages", "$work\upload" | Out-Null
try {
    # The symbols come out of the packages themselves, so they always match the binaries.
    [IO.Compression.ZipFile]::ExtractToDirectory($bundle, "$work\packages")
    foreach ($msix in Get-ChildItem "$work\packages" -Filter *.msix) {
        $symbols = "$work\$($msix.BaseName)"
        New-Item -ItemType Directory $symbols | Out-Null
        $package = [IO.Compression.ZipFile]::OpenRead($msix.FullName)
        try {
            foreach ($entry in $package.Entries | Where-Object Name -Like '*.pdb') {
                [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, "$symbols\$($entry.Name)")
            }
        } finally { $package.Dispose() }
        if (-not (Test-Path "$symbols\Wintor.pdb")) { throw "Wintor.pdb is not in $($msix.Name)" }
        [IO.Compression.ZipFile]::CreateFromDirectory($symbols, "$work\upload\$($msix.BaseName).appxsym")
    }

    Copy-Item $bundle "$work\upload"
    [IO.Compression.ZipFile]::CreateFromDirectory("$work\upload", $upload)
}
finally { Remove-Item -Recurse -Force $work }

Write-Host "Upload to Partner Center: $upload"
