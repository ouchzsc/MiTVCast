[CmdletBinding()]
param(
    [switch]$WithAudio,
    [switch]$Test,
    [switch]$Discover
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Push-Location $root
try {
    $cache = Join-Path $root '.build\windows-tools'
    $flavour = if ($WithAudio) { 'MiTVCast-win-x64' } else { 'MiTVCast-win-x64-direct' }
    $stage = Join-Path $root "dist\$flavour"
    $tests = Join-Path $root 'Windows\MiTVCast.Tests\bin\Release\net48'
    $app = Join-Path $root 'Windows\MiTVCast\bin\Release\net48'
    New-Item -ItemType Directory -Force -Path $cache,$stage | Out-Null
    $project = if ($Test -or $Discover) { 'Windows\MiTVCast.Tests' } else { 'Windows\MiTVCast' }
    dotnet build $project -c Release -p:UseSharedCompilation=false
    if ($LASTEXITCODE -ne 0) { throw 'Windows build failed.' }

    $payload = @('MiTVCast.exe', 'MiTVCast.exe.config')
    foreach ($file in $payload) { Copy-Item -LiteralPath (Join-Path $app $file) -Destination $stage -Force }
    $helper = Join-Path $stage 'ffmpeg.exe'
    if ($WithAudio) {
        # Same imageio-ffmpeg release as the macOS build. Only the pinned Windows binary is extracted.
        $archive = Join-Path $cache 'imageio_ffmpeg-0.6.0-win64.zip'
        $url = 'https://files.pythonhosted.org/packages/2c/c6/fa760e12a2483469e2bf5058c5faff664acf66cadb4df2ad6205b016a73d/imageio_ffmpeg-0.6.0-py3-none-win_amd64.whl'
        $hash = '02FA47C83703C37DF6BFE4896AAB339013F62BF02C5EBF2DCE6DA56AF04FFC0A'
        if (!(Test-Path -LiteralPath $archive) -or (Get-FileHash -LiteralPath $archive).Hash -ne $hash) {
            Invoke-WebRequest -UseBasicParsing -Uri $url -OutFile $archive
        }
        if ((Get-FileHash -LiteralPath $archive).Hash -ne $hash) { throw 'FFmpeg package verification failed.' }
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $zip = [IO.Compression.ZipFile]::OpenRead($archive)
        try {
            [IO.Compression.ZipFileExtensions]::ExtractToFile(
                $zip.GetEntry('imageio_ffmpeg/binaries/ffmpeg-win-x86_64-v7.1.exe'), $helper, $true)
            [IO.Compression.ZipFileExtensions]::ExtractToFile(
                $zip.GetEntry('imageio_ffmpeg-0.6.0.dist-info/LICENSE'), "$stage\imageio-ffmpeg-LICENSE.txt", $true)
        } finally { $zip.Dispose() }
        & $helper -hide_banner -L | Out-File -Encoding utf8 "$stage\FFmpeg-license.txt"
        if ($LASTEXITCODE -ne 0) { throw 'FFmpeg verification failed.' }
        & $helper -hide_banner -loglevel error -y -f lavfi -i 'testsrc2=size=640x360:rate=24' -t 5 -an -c:v libx264 -pix_fmt yuv420p -movflags +faststart "$stage\sample.mp4"
        if ($LASTEXITCODE -ne 0) { throw 'Unable to create the silent sample.' }
        $payload += @('ffmpeg.exe', 'FFmpeg-license.txt', 'imageio-ffmpeg-LICENSE.txt', 'sample.mp4')
    }

    if ($Test -or $Discover) {
        # Run against the actual staged executable. Keep the direct-only tests isolated from FFmpeg.
        $testFolder = Join-Path $cache $flavour
        New-Item -ItemType Directory -Force -Path $testFolder | Out-Null
        Copy-Item -LiteralPath "$tests\MiTVCast.Tests.exe","$tests\MiTVCast.Tests.exe.config","$stage\MiTVCast.exe" -Destination $testFolder -Force
        $runner = Join-Path $testFolder 'MiTVCast.Tests.exe'
        if ($Test) {
            $arguments = @($cache)
            if ($WithAudio) {
                Copy-Item -LiteralPath $helper -Destination $testFolder -Force
                & $helper -hide_banner -loglevel error -y -f lavfi -i 'testsrc2=size=480x270:rate=24' -f lavfi -i 'anullsrc=r=48000:cl=stereo' -t 24 -c:v libx264 -preset ultrafast -g 24 -pix_fmt yuv420p -c:a ac3 -movflags +faststart "$cache\test-ac3.mp4"
                if ($LASTEXITCODE -ne 0) { throw 'Unable to create the AC-3 fixture.' }
                Copy-Item -LiteralPath "$stage\sample.mp4" -Destination $cache -Force
                $arguments += '--audio'
            }
            & $runner @arguments
            if ($LASTEXITCODE -ne 0) { throw 'MiTVCast tests failed.' }
            if ($WithAudio) {
                & $helper -hide_banner -loglevel error -xerror -i "$cache\output.ts" -map 0:v:0 -map 0:a:0 -f null -
                if ($LASTEXITCODE -ne 0) { throw 'Decoding the converted audio/video failed.' }
            }
        }
        if ($Discover) {
            & $runner --discover
            if ($LASTEXITCODE -eq 2) { Write-Warning 'No DLNA receiver found.' }
            elseif ($LASTEXITCODE -ne 0) { throw 'LAN discovery failed.' }
        }
    }

    $files = $payload | ForEach-Object { Join-Path $stage $_ }
    $package = "$stage.zip"
    Compress-Archive -LiteralPath $files -DestinationPath $package -Force
    Write-Host "App: $stage\MiTVCast.exe"
    Write-Host "ZIP: $package"
    if ($WithAudio) {
        # Keep the official, optional desktop host separate from the 1.8.1-compatible update ZIP.
        $desktop = Join-Path $root '.build\desktop-win'
        New-Item -ItemType Directory -Force -Path $desktop | Out-Null
        $msi = Join-Path $desktop 'Sunshine-Windows-AMD64-installer.msi'
        $sunshineUrl = 'https://github.com/SunshineStream/Sunshine/releases/download/v2026.914.233613/Sunshine-Windows-AMD64-installer.msi'
        $sunshineHash = '1d7fed8beecd5889dc7ff14cf9f42d6d38f37c3066c13c6c2a5f4e91847e0ccf'
        if (!(Test-Path -LiteralPath $msi) -or (Get-FileHash -LiteralPath $msi -Algorithm SHA256).Hash -ne $sunshineHash) {
            Invoke-WebRequest -UseBasicParsing -Uri $sunshineUrl -OutFile $msi
        }
        if ((Get-FileHash -LiteralPath $msi -Algorithm SHA256).Hash -ne $sunshineHash) {
            throw 'Sunshine package verification failed.'
        }
        dotnet build Windows\MiTVCast.Setup -c Release -p:UseSharedCompilation=false "-p:PackageZip=$package" "-p:SunshineMsi=$msi"
        if ($LASTEXITCODE -ne 0) { throw 'Windows setup build failed.' }
        $setup = Join-Path $root 'dist\MiTVCast-Setup.exe'
        Copy-Item -LiteralPath 'Windows\MiTVCast.Setup\bin\Release\net48\MiTVCast.Setup.exe' -Destination $setup -Force
        Write-Host "Setup: $setup"
    }
} finally { Pop-Location }
