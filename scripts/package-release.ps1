#requires -Version 7
param(
    [Parameter(Mandatory)] [ValidatePattern('^\d+\.\d+\.\d+(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$')] [string] $Version,
    [Parameter(Mandatory)] [ValidateSet('win-x64','win-arm64','linux-x64','linux-arm64')] [string] $Runtime,
    [Parameter(Mandatory)] [string] $Output
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$windows = $Runtime.StartsWith('win-')
$project = Join-Path $root ($windows ? 'src/OrchardScreen.Windows' : 'src/OrchardScreen.Linux')
$outDir = New-Item -ItemType Directory -Force $Output
$name = "OrchardScreen-v$Version-$Runtime"
$archiveName = $name + ($windows ? '.zip' : '.tar.gz')
$temp = New-Item -ItemType Directory (Join-Path $outDir ([guid]::NewGuid()))
$app = Join-Path $temp $name

try {
    $buildArgs = @('-c','Release','-r',$Runtime,'--self-contained','-p:PublishAot=true',"-p:Version=$Version")
    if ($windows) {
        $platform = $Runtime -eq 'win-arm64' ? 'ARM64' : 'x64'
        $buildArgs += "-p:Platform=$platform"
    }
    dotnet publish $project @buildArgs -o $app
    if ($LASTEXITCODE) { throw "dotnet publish exited with $LASTEXITCODE." }
    # A satellite left in a culture folder means NativeAOT didn't compile that translation in, and the app would
    # show English. (Microsoft.Windows.ApplicationModel.Resources.dll at the top level is a library, not a satellite.)
    $loose = Get-ChildItem $app -Directory | Get-ChildItem -Recurse -File -Filter '*.resources.dll'
    if ($loose) { throw "Satellite assemblies left out of the native binary: $($loose.Name -join ', ')." }

    if ($windows) {
        Move-Item "$app/OrchardScreen.pdb" "$temp/$name.pdb"
        $libraries = 'avcodec-62.dll','avutil-60.dll'
    } else {
        $libraries = 'libavcodec.so.62','libavutil.so.60'
        $machine = $Runtime -eq 'linux-arm64' ? 'AArch64' : 'Advanced Micro Devices X86-64'
        foreach ($binary in @('orchardscreen') + $libraries) {
            $header = env LC_ALL=C readelf --file-header "$app/$binary"
            if ($LASTEXITCODE -or !($header -match "Machine:\s+$machine\s*$")) {
                throw "$binary is missing or has the wrong ELF architecture for $Runtime."
            }
        }
        Remove-Item "$app/orchardscreen.dbg" -ErrorAction SilentlyContinue
    }
    foreach ($library in $libraries) {
        $source = Get-FileHash "$root/third_party/ffmpeg/$Runtime/$library"
        if ((Get-FileHash "$app/$library").Hash -ne $source.Hash) { throw "Incorrect published $library for $Runtime." }
    }
    Get-ChildItem $app -Recurse -File -Filter '*.pdb' | Remove-Item
    Copy-Item "$root/LICENSE" "$app/LICENSE.txt"
    & "$PSScriptRoot/release-notices.ps1" -ProjectAssets "$project/obj/project.assets.json" -Runtime $Runtime -Destination $app

    $archive = Join-Path $temp $archiveName
    if ($windows) {
        [IO.Compression.ZipFile]::CreateFromDirectory($app, $archive, [IO.Compression.CompressionLevel]::Optimal, $true)
    } else {
        tar -czf $archive -C $temp $name
        if ($LASTEXITCODE) { throw "Could not create $archiveName." }
    }
    $hash = (Get-FileHash $archive).Hash.ToLowerInvariant()
    "$hash  $archiveName`n" | Set-Content "$archive.sha256" -Encoding ascii -NoNewline
    Move-Item $archive,"$archive.sha256" -Destination $outDir -Force
    if ($windows) { Move-Item "$temp/$name.pdb" $outDir -Force }
}
finally { Remove-Item -LiteralPath $temp -Force -Recurse }
