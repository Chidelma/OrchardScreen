# Collect the licenses from the same NuGet restore that supplied the published binaries.
param(
    [Parameter(Mandatory)] [string] $ProjectAssets,
    [Parameter(Mandatory)] [string] $FFmpegDirectory,
    [Parameter(Mandatory)] [string] $Destination
)
$ErrorActionPreference = 'Stop'
$assets = Get-Content -LiteralPath $ProjectAssets -Raw | ConvertFrom-Json -AsHashtable
$licenses = New-Item -ItemType Directory (Join-Path $Destination 'licenses')
$notices = [Collections.Generic.List[string]]::new()

function Find-PackageDirectory([string] $relativePath) {
    foreach ($folder in $assets.packageFolders.Keys) {
        $path = Join-Path $folder $relativePath
        if (Test-Path $path -PathType Container) { return $path }
    }
    throw "Missing restored package: $relativePath"
}

$sourceRelease = 'https://github.com/shenxianovo/OrchardScreen/releases/tag/ffmpeg-8.1.4-2'
$ffmpegLicenses = New-Item -ItemType Directory (Join-Path $licenses 'FFmpeg')
# build-ffmpeg.sh for x64, build-ffmpeg-windows-arm64.sh for ARM64: the recipe that built these DLLs.
$recipe = Get-ChildItem -LiteralPath $FFmpegDirectory -File -Filter 'build-ffmpeg*.sh' | Select-Object -First 1
if (-not $recipe) { throw "Missing the FFmpeg build recipe in $FFmpegDirectory." }
foreach ($file in 'LICENSE.txt','BUILD.txt',$recipe.Name,'notices') {
    Copy-Item -LiteralPath (Join-Path $FFmpegDirectory $file) -Destination $ffmpegLicenses -Recurse
}
$notices.Add(@"
FFmpeg 8.1.4 (OrchardScreen build 2) — GNU LGPL 2.1 or later
Exact sources (ffmpeg-8.1.4.tar.xz and nv-codec-headers-13.0.19.1.tar.gz): $sourceRelease
License and build recipe: licenses/FFmpeg/LICENSE.txt, licenses/FFmpeg/BUILD.txt, licenses/FFmpeg/$($recipe.Name)
FFmpeg, nv-codec-headers and winpthreads notices: licenses/FFmpeg/notices/

Use and redistribution of the bundled Microsoft Windows App SDK components (Base, Foundation,
InteractiveExperiences and WinUI) are subject to the Microsoft Software License Terms in
licenses/Microsoft.WindowsAppSDK.WinUI-LICENSE.txt.
"@)

# Some packages declare MIT by SPDX expression, with only the copyright in the nuspec.
# Pair their own notice with the permission and warranty text from the restored MIT license.
$autoGen = $assets.libraries.GetEnumerator() | Where-Object Key -like 'FFmpeg.AutoGen/*'
$mitLicense = Get-Content (Join-Path (Find-PackageDirectory $autoGen.Value.path) 'LICENSE.txt') -Raw
$mitTerms = $mitLicense.Substring($mitLicense.IndexOf('Permission is hereby granted'))

function Add-PackageNotice([string] $path, [string] $id) {
    $meta = ([xml](Get-Content -LiteralPath "$path/$id.nuspec" -Raw)).package.metadata
    $source = $meta.repository.url
    if (!$source) { $source = $meta.projectUrl }
    if (!$source) { $source = "https://www.nuget.org/packages/$id/$($meta.version)" }
    if ($meta.repository.commit -and $source -like 'https://github.com/*') {
        $source = "$($source.TrimEnd('/'))/tree/$($meta.repository.commit)"
    }

    # The Windows SDK projection publishes its terms as a URL in the package metadata.
    if (!$meta.license -and $meta.licenseUrl) {
        $notices.Add("$id $($meta.version) — Microsoft Windows SDK license`n$($meta.copyright)`nSource: $source`nTerms: $($meta.licenseUrl)")
        return
    }
    $copyright = $meta.copyright
    $license = "$id-LICENSE.txt"
    if ($meta.license.type -eq 'expression' -and $meta.license.InnerText -eq 'MIT') {
        $kind = 'MIT'
        if (Test-Path "$path/LICENSE.txt") {
            Copy-Item "$path/LICENSE.txt" "$licenses/$license"
        } else {
            if (!$meta.copyright) { throw "Missing MIT copyright in $id." }
            "MIT License`n`n$($meta.copyright)`n`n$mitTerms" | Set-Content "$licenses/$license"
        }
    } else {
        $kind = switch -Wildcard ($id) {
            'FFmpeg.AutoGen' { 'MIT' }
            'Microsoft.Web.WebView2' { 'BSD 3-Clause' }
            'Microsoft.WindowsAppSDK.*' { 'Microsoft Software License Terms' }
            default { throw "Unknown license for $id." }
        }
        $licensePath = Join-Path $path $meta.license.InnerText
        Copy-Item -LiteralPath $licensePath "$licenses/$license"
        if ($id -eq 'FFmpeg.AutoGen') {
            $copyright = (Select-String -Path $licensePath -Pattern '^Copyright').Line
        }
    }
    $included = @("licenses/$license")
    foreach ($file in 'NOTICE.txt','THIRD-PARTY-NOTICES.TXT') {
        if (Test-Path "$path/$file") {
            Copy-Item "$path/$file" "$licenses/$id-$file"
            $included += "licenses/$id-$file"
        }
    }
    $notices.Add("$id $($meta.version) — $kind`n$copyright`nSource: $source`nIncluded: $($included -join ', ')")
}

foreach ($entry in $assets.libraries.GetEnumerator() | Sort-Object Key) {
    $id = $entry.Key.Split('/')[0]
    if ($id -match '^(FFmpeg\.AutoGen$|NAudio\.|Vortice\.|SharpGen\.Runtime|Microsoft\.WindowsAppSDK\.|Microsoft\.Web\.WebView2$|System\.Numerics\.Tensors$)') {
        Add-PackageNotice (Find-PackageDirectory $entry.Value.path) $id
    }
}

# Runtime packs and the Windows SDK projection are download dependencies in project.assets.json.
$downloads = $assets.project.frameworks.Values.downloadDependencies
foreach ($dep in $downloads) {
    if ($dep.name -in 'Microsoft.NETCore.App.Runtime.NativeAOT.win-x64','Microsoft.Windows.SDK.NET.Ref') {
        $version = $dep.version.Trim('[',']').Split(',')[0].Trim()
        $path = Find-PackageDirectory "$($dep.name)/$version"
        Add-PackageNotice $path $dep.name
        if ($dep.name -like '*.NativeAOT.*') {
            $notices.Add(".NET NativeAOT runtime $version third-party notices: https://github.com/dotnet/runtime/blob/v$version/THIRD-PARTY-NOTICES.TXT")
        }
    }
}

$notices -join "`n`n" | Set-Content (Join-Path $Destination 'THIRD-PARTY-NOTICES.txt')
