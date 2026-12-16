# Builds the launcher and makes the release files in dist/:
#   SotF-Mods-Launcher-<version>.zip  everything for a game without mods: RedLoader 0.8.6 with this RedLoader.dll
#   RedLoader.dll                     the launcher alone (installed launchers update themselves from it)
#   SotF-Mods-Launcher-Setup.exe      finds the game, installs the Visual C++ runtime and the latest zip (setup/)
# Usage: powershell -ExecutionPolicy Bypass -File package.ps1 [-NoBuild]
param([switch]$NoBuild)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$upstreamTag = '0.8.6'
$upstreamUrl = "https://github.com/ToniMacaroni/RedLoader/releases/download/$upstreamTag/Redloader.zip"

if (-not $NoBuild) {
    dotnet build "$root/RedLoader/RedLoader.csproj" -c Release -nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'build failed' }
}
$dll = "$root/RedLoader/bin/Unity.IL2CPP/RedLoader.dll"
if (-not (Test-Path $dll)) { throw "no build at $dll" }
$version = (Select-String -Path "$root/RedLoader/Launcher/SelfUpdate.cs" -Pattern 'Version = "([0-9.]+)"').Matches[0].Groups[1].Value

$dist = "$root/dist"
$cache = "$dist/cache"
New-Item -ItemType Directory -Force $cache | Out-Null
$upstream = "$cache/Redloader-$upstreamTag.zip"
if (-not (Test-Path $upstream)) {
    Write-Host "downloading RedLoader $upstreamTag"
    Invoke-WebRequest $upstreamUrl -OutFile "$upstream.tmp" -UseBasicParsing
    Move-Item "$upstream.tmp" $upstream -Force
}

Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$out = "$dist/SotF-Mods-Launcher-$version.zip"
if (Test-Path $out) { Remove-Item $out }
$src = [IO.Compression.ZipFile]::OpenRead($upstream)
$zip = [IO.Compression.ZipFile]::Open($out, 'Create')
try {
    foreach ($e in $src.Entries) {
        # the upstream loader, its xml docs left out; ours replaces RedLoader.dll
        if ($e.FullName -in '_Redloader/net6/RedLoader.dll', '_Redloader/net6/RedLoader.xml') { continue }
        $n = $zip.CreateEntry($e.FullName, 'Optimal')
        $n.LastWriteTime = $e.LastWriteTime
        if ($e.FullName.EndsWith('/')) { continue }
        $r = $e.Open(); $w = $n.Open(); $r.CopyTo($w); $w.Dispose(); $r.Dispose()
    }
    [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $dll, '_Redloader/net6/RedLoader.dll', 'Optimal')
    [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, "$root/LICENSE", 'SotF-Mods-Launcher-LICENSE.txt', 'Optimal')
    $readme = $zip.CreateEntry('SotF-Mods-Launcher-README.txt')
    $w = New-Object IO.StreamWriter($readme.Open())
    $w.Write(@"
SotF Mods Launcher $version (RedLoader $upstreamTag inside)
https://github.com/ChoqueCastroLD/sotf-mods-launcher

INSTALL
Easiest: SotF-Mods-Launcher-Setup.exe from the release page finds the game, installs the
Visual C++ runtime if it is missing and does the steps below for you.

By hand:
0. The Visual C++ runtime (x64) is needed: https://aka.ms/vs/17/release/vc_redist.x64.exe
1. In Steam: Sons Of The Forest > Manage > Browse local files.
2. Extract everything in this zip into that folder (next to SonsOfTheForest.exe).
   Already have RedLoader? Extract over it: your mods, settings and saves stay.
3. Start the game from Steam. The first start takes a few minutes (RedLoader prepares the game once).

The launcher updates itself from the GitHub releases.

UNINSTALL
Delete version.dll and doorstop_config.ini from the game folder (mods then stay off),
or the _Redloader and Mods folders too to remove everything.

To skip the launcher once: start the game with --no-launcher.
"@)
    $w.Dispose()
}
finally {
    $zip.Dispose(); $src.Dispose()
}
Copy-Item $dll "$dist/RedLoader.dll" -Force
Push-Location "$root/setup"; try { cmd /c build-setup.bat; if ($LASTEXITCODE -ne 0) { throw 'setup build failed' } } finally { Pop-Location }
Copy-Item "$root/setup/SotF-Mods-Launcher-Setup.exe" "$dist/SotF-Mods-Launcher-Setup.exe" -Force
$hash = (Get-FileHash $out -Algorithm SHA256).Hash
Write-Host "dist/SotF-Mods-Launcher-$version.zip  $([math]::Round((Get-Item $out).Length / 1MB, 1)) MB  sha256 $hash"
Write-Host "dist/RedLoader.dll"
Write-Host "dist/SotF-Mods-Launcher-Setup.exe"
