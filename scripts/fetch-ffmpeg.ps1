$ErrorActionPreference = 'Stop'
$url = 'https://github.com/shenxianovo/OrchardScreen/releases/download/ffmpeg-8.1.4-2/orchardscreen-ffmpeg-8.1.4-2-win64.zip'
$sha256 = 'f4a510d13ab33fcf4fb9d4f381f42d6533ff0095c30dccc67e4ec8560749fbb0'
$destination = Join-Path $PSScriptRoot '../third_party/ffmpeg'
$zip = [IO.Path]::GetTempFileName()
try {
    Invoke-WebRequest -Uri $url -OutFile $zip
    $actual = (Get-FileHash -Algorithm SHA256 $zip).Hash
    if ($actual -ne $sha256) { throw "FFmpeg archive SHA256 mismatch. Expected $sha256, got $actual." }

    New-Item -ItemType Directory -Force $destination | Out-Null
    Get-ChildItem -LiteralPath $destination -Force | Remove-Item -Force -Recurse
    [IO.Compression.ZipFile]::ExtractToDirectory($zip, $destination)
}
finally { Remove-Item -LiteralPath $zip }
