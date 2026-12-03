#requires -Version 7
param(
    [Parameter(Mandatory)] [ValidatePattern('^\d+\.\d+\.\d+(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$')] [string] $Version,
    [Parameter(Mandatory)] [string] $Output
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$project = Join-Path $root 'src/OrchardScreen.Windows'
$ffmpeg = Join-Path $root 'third_party/ffmpeg'
$outDir = New-Item -ItemType Directory -Force $Output
$name = "OrchardScreen-v$Version"
$zipName = "$name-win-x64.zip"
$temp = New-Item -ItemType Directory (Join-Path $outDir ([guid]::NewGuid()))
$app = Join-Path $temp $name

try {
    dotnet publish $project -c Release -p:PublishAot=true "-p:Version=$Version" -o $app
    if ($LASTEXITCODE) { throw "dotnet publish exited with $LASTEXITCODE." }
    $published = @(Get-ChildItem $app -File -Recurse)
    "NativeAOT publish: $($published.Count) files, $(($published | Measure-Object Length -Sum).Sum) bytes including symbols."

    Move-Item "$app/OrchardScreen.pdb" $temp
    Get-ChildItem $app -Recurse -File -Filter '*.pdb' | Remove-Item
    Copy-Item -LiteralPath "$ffmpeg/avcodec-62.dll","$ffmpeg/avutil-60.dll" -Destination $app -Force
    Copy-Item "$root/LICENSE" "$app/LICENSE.txt"
    & "$PSScriptRoot/release-notices.ps1" -ProjectAssets "$project/obj/project.assets.json" -FFmpegDirectory $ffmpeg -Destination $app

    $zip = Join-Path $temp $zipName
    [IO.Compression.ZipFile]::CreateFromDirectory($app, $zip, [IO.Compression.CompressionLevel]::Optimal, $true)
    $hash = (Get-FileHash $zip).Hash.ToLowerInvariant()
    "$hash  $zipName`n" | Set-Content "$temp/SHA256SUMS.txt" -Encoding ascii -NoNewline
    Move-Item $zip,"$temp/SHA256SUMS.txt","$temp/OrchardScreen.pdb" -Destination $outDir -Force
}
finally { Remove-Item -LiteralPath $temp -Force -Recurse }
