#requires -Version 7
param(
    [ValidateSet('win-x64','win-arm64','linux-x64','linux-arm64')]
    [string] $Runtime
)
$ErrorActionPreference = 'Stop'
if (!$Runtime) {
    if (!$IsWindows) { throw 'Pass an explicit FFmpeg runtime on this host.' }
    $Runtime = switch ([Runtime.InteropServices.RuntimeInformation]::OSArchitecture) {
        X64 { 'win-x64' }
        Arm64 { 'win-arm64' }
        default { throw "Unsupported Windows architecture: $_" }
    }
}

$ext = $Runtime.StartsWith('win-') ? 'zip' : 'tar.gz'
$pattern = "^([0-9a-f]{64})  ((ffmpeg-\d+\.\d+\.\d+-r\d+)-$Runtime\.$([regex]::Escape($ext)))$"
$pin = @(Select-String -LiteralPath "$PSScriptRoot/ffmpeg.sha256" -Pattern $pattern)
if ($pin.Count -ne 1) { throw "Expected one $Runtime archive in scripts/ffmpeg.sha256." }
$hash, $file, $tag = $pin[0].Matches[0].Groups[1..3].Value
if ($hash -match '^0+$') { throw "Placeholder SHA256 for $file. Fill scripts/ffmpeg.sha256 from the published $tag release." }

$parent = New-Item -ItemType Directory -Force "$PSScriptRoot/../third_party/ffmpeg"
$work = New-Item -ItemType Directory (Join-Path $parent ".fetch-$Runtime-$([guid]::NewGuid())")
try {
    $archive = Join-Path $work $file
    Invoke-WebRequest "https://github.com/shenxianovo/OrchardScreen/releases/download/$tag/$file" -OutFile $archive
    if ((Get-FileHash $archive).Hash -ne $hash) { throw "SHA256 mismatch for $file." }
    $unpack = New-Item -ItemType Directory "$work/unpack"
    if ($ext -eq 'zip') {
        [IO.Compression.ZipFile]::ExtractToDirectory($archive, $unpack)
    } else {
        tar -xzf $archive -C $unpack
        if ($LASTEXITCODE) { throw "Could not extract $file." }
    }
    # The recipe and the notices it copies from this checkout must be what built the archive.
    $recipe = @('build-ffmpeg.sh', 'notices/sha2-BSD.txt')
    if ($Runtime.StartsWith('win-')) { $recipe += 'notices/compiler-rt-LICENSE.txt' }
    foreach ($file in $recipe) {
        if (!(Test-Path "$unpack/$file") -or
            (Get-FileHash "$unpack/$file").Hash -ne (Get-FileHash "$PSScriptRoot/$file").Hash) {
            throw "FFmpeg recipe mismatch in $file. Cut a new ffmpeg-* revision and update scripts/ffmpeg.sha256."
        }
    }
    $dest = Join-Path $parent $Runtime
    if (Test-Path $dest) { Remove-Item -LiteralPath $dest -Recurse -Force }
    [IO.Directory]::Move($unpack.FullName, $dest)
}
finally { Remove-Item -LiteralPath $work -Recurse -Force }
