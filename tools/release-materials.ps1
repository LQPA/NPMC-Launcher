#Requires -Version 5.1
param([string]$Stage, [string]$Runtime, [bool]$SelfContained)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
foreach ($name in 'LICENSE','THIRD-PARTY-NOTICES.md','licenses') {
    Copy-Item -LiteralPath (Join-Path $root $name) -Destination $Stage -Recurse -Force
}

# Inventory the actual publish graph, including transitive packages.
$assets = Get-Content (Join-Path $root 'src\NPMC.Launcher.App\obj\project.assets.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$cache = @($assets.packageFolders.PSObject.Properties.Name)[0]
function Copy-PackageNotices([string]$id, [string]$folder) {
    $files = Get-ChildItem -LiteralPath $folder -File | Where-Object Name -Match '^(LICENSE|THIRD-PARTY-NOTICES|COPYING)(\..*)?$'
    foreach ($file in $files) {
        Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $Stage "licenses\$id-$($file.Name)")
    }
}
$inventory = foreach ($entry in $assets.libraries.PSObject.Properties) {
    if ($entry.Value.type -ne 'package') { continue }
    $folder = Join-Path $cache $entry.Value.path
    $id = $entry.Name.Replace('/','-')
    $spec = Get-ChildItem -LiteralPath $folder -Filter '*.nuspec' | Select-Object -First 1
    $metadata = ([xml](Get-Content $spec.FullName -Raw -Encoding UTF8)).package.metadata
    $license = $metadata.license.InnerText
    if ($license -notin 'MIT','LICENSE') { throw "Review license for $id ($license)" }
    Copy-PackageNotices $id $folder
    "$($entry.Name)  $license"
}
if ($SelfContained) {
    $pack = $assets.project.frameworks.'net8.0'.downloadDependencies |
        Where-Object name -eq "Microsoft.NETCore.App.Runtime.$Runtime"
    if (!$pack) { throw 'Missing .NET runtime pack' }
    $version = $pack.version.TrimStart('[').Split(',')[0]
    Copy-PackageNotices $pack.name (Join-Path $cache "$($pack.name)\$version")
    $inventory += "$($pack.name)/$version"
}
$inventory | Set-Content (Join-Path $Stage 'licenses\PACKAGES.txt') -Encoding UTF8

# Snapshot working sources, including uncommitted edits. Never archive runtime or account directories.
Add-Type -AssemblyName System.IO.Compression.FileSystem
$inputs = @('LICENSE','README.md','THIRD-PARTY-NOTICES.md','global.json','Directory.Build.rsp','NPMC.Launcher.sln',
    'launch.cmd','launch-hidden.vbs','tools\publish.ps1','tools\start.cmd','tools\release-materials.ps1','tools\skin-agent\build.ps1')
$inputs += Get-ChildItem "$root\licenses\*.txt" -File
$inputs += Get-ChildItem "$root\tools\skin-agent\src" -Recurse -File -Filter '*.java'
foreach ($project in 'src\NPMC.Launcher.App','src\NPMC.Launcher.Cli','src\NPMC.Launcher.Core',
    'src\NPMC.Launcher.Infrastructure','tests\NPMC.Launcher.App.Tests','tests\NPMC.Launcher.Core.Tests') {
    $inputs += Get-ChildItem (Join-Path $root $project) -Recurse -File |
        Where-Object { ($_.Extension -in '.cs','.csproj','.axaml','.manifest' -or
            $_.FullName -match '\\Skins\\Agent\\nmpc-skin-[\w-]+\.jar$') -and
            $_.FullName.Substring($root.Length) -notmatch '\\(bin|obj|\.data|P2P)\\|\\P2PTestWindow\.' }
}
$zip = [IO.Compression.ZipFile]::Open((Join-Path $Stage 'SOURCE.zip'), 'Create')
try {
    foreach ($inputFile in $inputs) {
        $file = if ($inputFile -is [string]) { Join-Path $root $inputFile } else { $inputFile.FullName }
        $relative = $file.Substring($root.Length + 1).Replace('\','/')
        [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $file, $relative)
    }
} finally { $zip.Dispose() }
$revision = 'unknown'
if ((Test-Path "$root\.git") -and (Get-Command git -ErrorAction SilentlyContinue)) {
    $revision = git -C $root rev-parse HEAD
    if (git -C $root status --porcelain) { $revision += ' + working tree changes' }
}
@("Corresponding source: SOURCE.zip (see README.md for build instructions)",
  "Base revision: $revision", "Upstream: https://github.com/LQPA/NPMC-Launcher") |
    Set-Content (Join-Path $Stage 'SOURCE.txt') -Encoding UTF8
