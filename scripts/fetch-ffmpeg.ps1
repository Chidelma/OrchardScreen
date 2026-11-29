# BtbN deletes older autobuilds. If this release expires, pin a new release and update its SHA256.
$ErrorActionPreference = 'Stop'
$url = 'https://github.com/BtbN/FFmpeg-Builds/releases/download/autobuild-2026-11-28-13-45/ffmpeg-n8.1.3-1004-g8524289d26-win64-lgpl-shared-8.1.zip'
$sha256 = '2e38ba854a985c50a7aa75ddff5a7390fb5eadb541854a5e70636eccfdbfdcd3'
$destination = Join-Path $PSScriptRoot '../third_party/ffmpeg'
$zip = [IO.Path]::GetTempFileName()
try {
    Invoke-WebRequest -Uri $url -OutFile $zip
    $actual = (Get-FileHash -Algorithm SHA256 $zip).Hash
    if ($actual -ne $sha256) { throw "FFmpeg archive SHA256 mismatch. Expected $sha256, got $actual." }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::OpenRead($zip)
    try {
        $root = [IO.Path]::GetFileNameWithoutExtension($url)
        New-Item -ItemType Directory -Force $destination | Out-Null
        foreach ($file in 'bin/avcodec-62.dll', 'bin/avutil-60.dll', 'bin/swresample-6.dll', 'LICENSE.txt') {
            $entry = $archive.GetEntry("$root/$file")
            if (!$entry) { throw "Missing $file in FFmpeg archive." }
            $path = Join-Path $destination $entry.Name
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $path, $true)
        }
    }
    finally { $archive.Dispose() }
}
finally { Remove-Item -LiteralPath $zip }
