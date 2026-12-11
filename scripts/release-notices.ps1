#requires -Version 7
# Collect notices from the restore that supplied this RID's managed and native binaries.
param(
    [Parameter(Mandatory)] [string] $ProjectAssets,
    [Parameter(Mandatory)] [ValidateSet('win-x64','win-arm64','linux-x64','linux-arm64')] [string] $Runtime,
    [Parameter(Mandatory)] [string] $Destination
)
$ErrorActionPreference = 'Stop'
$assets = Get-Content -LiteralPath $ProjectAssets -Raw | ConvertFrom-Json -AsHashtable
$licenses = New-Item -ItemType Directory (Join-Path $Destination 'licenses')
$notices = [Collections.Generic.List[string]]::new()
$windows = $Runtime.StartsWith('win-')
$ffmpeg = "$PSScriptRoot/../third_party/ffmpeg/$Runtime"
$extension = $windows ? 'zip' : 'tar\.gz'
$pin = @(Select-String -Path "$PSScriptRoot/ffmpeg.sha256" -Pattern "^[0-9a-f]{64}  (ffmpeg-(\d+\.\d+\.\d+)-r(\d+))-$Runtime\.$extension$")
if ($pin.Count -ne 1) { throw "Expected one $Runtime archive in scripts/ffmpeg.sha256." }
$tag, $version, $revision = $pin[0].Matches[0].Groups[1..3].Value
$sources = @("ffmpeg-$version.tar.xz")
if ($Runtime -eq 'win-x64') {
    $headers = @(Select-String -Path "$ffmpeg/BUILD.txt" -Pattern '^nv-codec-headers ([0-9.]+)$')
    if ($headers.Count -ne 1) { throw 'Missing nv-codec-headers version in BUILD.txt.' }
    $sources += "nv-codec-headers-$($headers[0].Matches[0].Groups[1].Value).tar.gz"
}
$ffmpegLicenses = New-Item -ItemType Directory "$licenses/FFmpeg"
foreach ($file in 'LICENSE.txt','BUILD.txt','build-ffmpeg.sh','notices') {
    Copy-Item -LiteralPath "$ffmpeg/$file" -Destination $ffmpegLicenses -Recurse
}
$notices.Add(@"
FFmpeg $version (OrchardScreen revision $revision, $Runtime) — GNU LGPL 2.1 or later
Exact sources ($($sources -join ', ')): https://github.com/shenxianovo/OrchardScreen/releases/tag/$tag
License, configure line and build recipe: licenses/FFmpeg/
Component notices: licenses/FFmpeg/notices/
"@)

function Find-PackageDirectory([string] $relativePath) {
    foreach ($folder in $assets.packageFolders.Keys) {
        $path = Join-Path $folder $relativePath.ToLowerInvariant()
        if (Test-Path $path -PathType Container) { return $path }
    }
    throw "Missing restored package: $relativePath"
}

# SPDX-only MIT packages carry the attribution in their nuspec. Pair it with the full grant.
$autoGen = @($assets.libraries.Keys -like 'FFmpeg.AutoGen/*')
if ($autoGen.Count -ne 1) { throw 'Expected one restored FFmpeg.AutoGen package.' }
$mitLicense = Get-Content (Join-Path (Find-PackageDirectory $assets.libraries[$autoGen[0]].path) 'LICENSE.txt') -Raw
$mitTerms = $mitLicense.Substring($mitLicense.IndexOf('Permission is hereby granted'))

function Add-PackageNotice([string] $path, [string] $id) {
    $meta = ([xml](Get-Content -LiteralPath (Join-Path $path "$($id.ToLowerInvariant()).nuspec") -Raw)).package.metadata
    $source = $meta.repository.url
    if (!$source) { $source = $meta.projectUrl }
    if (!$source) { $source = "https://www.nuget.org/packages/$id/$($meta.version)" }
    if ($meta.repository.commit -and $source -like 'https://github.com/*') {
        $source = "$($source.TrimEnd('/') -replace '\.git$','')/tree/$($meta.repository.commit)"
    }
    if ($id -eq 'Microsoft.Windows.SDK.NET.Ref' -and !$meta.license -and $meta.licenseUrl) {
        $notices.Add("$id $($meta.version) — Microsoft Windows SDK license`n$($meta.copyright)`nSource: $source`nTerms: $($meta.licenseUrl)")
        return
    }
    $license = "$id-LICENSE.txt"
    $files = Get-ChildItem -LiteralPath $path -File
    if ($meta.license.type -eq 'expression' -and $meta.license.InnerText -eq 'MIT') {
        $kind = 'MIT'
        $text = @($files | Where-Object Name -eq 'LICENSE.txt')
        if ($text.Count -eq 1) {
            Copy-Item -LiteralPath $text[0].FullName "$licenses/$license"
        } else {
            if (!$meta.copyright) { throw "Missing MIT copyright in $id." }
            "MIT License`n`n$($meta.copyright)`n`n$mitTerms" | Set-Content "$licenses/$license"
        }
    } elseif ($meta.license.type -eq 'file') {
        $kind = switch -Wildcard ($id) {
            'FFmpeg.AutoGen' { 'MIT' }
            'Microsoft.Web.WebView2' { 'BSD 3-Clause' }
            'Microsoft.WindowsAppSDK.*' { 'Microsoft Software License Terms' }
            default { throw "Unknown license for $id." }
        }
        Copy-Item -LiteralPath (Join-Path $path $meta.license.InnerText) "$licenses/$license"
    } else {
        throw "Unknown license for $id."
    }
    $included = @("licenses/$license")
    $thirdParty = @($files | Where-Object Name -in 'NOTICE.txt','THIRD-PARTY-NOTICES.txt')
    if ($id -in 'SkiaSharp.NativeAssets.Linux','HarfBuzzSharp.NativeAssets.Linux' -and !$thirdParty.Count) {
        throw "Missing native third-party notices for $id."
    }
    foreach ($file in $thirdParty) {
        Copy-Item -LiteralPath $file.FullName "$licenses/$id-$($file.Name)"
        $included += "licenses/$id-$($file.Name)"
    }
    if ($id -eq 'Avalonia.Fonts.Inter') {
        Copy-Item "$PSScriptRoot/notices/Inter-OFL.txt" $licenses
        $included += 'licenses/Inter-OFL.txt'
    }
    # Avalonia.Dialogs, which the X11 file picker falls back to, embeds Roboto Light.
    if ($id -eq 'Avalonia' -and !$windows) {
        Copy-Item "$PSScriptRoot/notices/Roboto-Apache-2.0.txt" $licenses
        $included += 'licenses/Roboto-Apache-2.0.txt'
    }
    $notices.Add("$id $($meta.version) — $kind`n$($meta.copyright)`nSource: $source`nIncluded: $($included -join ', ')")
}

$targets = @($assets.targets.Keys -like "*/$Runtime")
if ($targets.Count -ne 1) { throw "Expected one restored target for $Runtime." }
$target = $targets[0]
foreach ($entry in $assets.targets[$target].GetEnumerator() | Sort-Object Key) {
    if ($entry.Value.type -ne 'package') { continue }
    $id = $entry.Key.Split('/')[0]
    $payload = foreach ($group in 'runtime','native','resource','contentFiles') {
        $entry.Value[$group].Keys | Where-Object { $_ -and $_ -notlike '*/_._' }
    }
    # App SDK self-contained targets also copy native resources outside NuGet's runtime groups.
    if ($payload -or ($windows -and $id -like 'Microsoft.WindowsAppSDK.*')) {
        Add-PackageNotice (Find-PackageDirectory $assets.libraries[$entry.Key].path) $id
    }
}

# SDK download dependencies live outside the normal NuGet target graph.
$framework = $target.Split('/')[0]
$downloads = $assets.project.frameworks[$framework].downloadDependencies
$required = @("Microsoft.NETCore.App.Runtime.NativeAOT.$Runtime")
if ($windows) { $required += 'Microsoft.Windows.SDK.NET.Ref' }
foreach ($id in $required) {
    $dep = @($downloads | Where-Object name -eq $id)
    if ($dep.Count -ne 1) { throw "Missing exact $id runtime or SDK download in $ProjectAssets." }
    $packVersion = $dep[0].version.Trim('[',']').Split(',')[0].Trim()
    Add-PackageNotice (Find-PackageDirectory "$id/$packVersion") $id
}
$notices -join "`n`n" | Set-Content (Join-Path $Destination 'THIRD-PARTY-NOTICES.txt')
