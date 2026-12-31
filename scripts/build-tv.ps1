[CmdletBinding()]
param(
    [string]$JavaHome,
    [string]$AndroidHome,
    [switch]$Lint
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$originalJava = $env:JAVA_HOME
$originalSdk = $env:ANDROID_HOME
$originalSdkRoot = $env:ANDROID_SDK_ROOT
$originalGradle = $env:GRADLE_USER_HOME

function Test-TvJdk([string]$path) {
    return $path -and (Test-Path -LiteralPath "$path\bin\javac.exe") -and
        (Test-Path -LiteralPath "$path\bin\jlink.exe") -and
        (Test-Path -LiteralPath "$path\release") -and
        (Select-String -LiteralPath "$path\release" -Pattern '^JAVA_VERSION="(17|21)[."]' -Quiet)
}

Push-Location $root
try {
    if (!$JavaHome) {
        $compiler = Get-Command javac.exe -ErrorAction SilentlyContinue
        $pathJdk = if ($compiler) { Split-Path -Parent (Split-Path -Parent $compiler.Source) }
        $JavaHome = @($originalJava, $pathJdk, "$root\.build\tv-jdk21", "$env:ProgramFiles\Android\Android Studio\jbr") |
            Where-Object { Test-TvJdk $_ } | Select-Object -First 1
    }
    if (!(Test-TvJdk $JavaHome)) { throw 'Set JAVA_HOME or pass -JavaHome with a full JDK 17 or 21.' }
    if (!$AndroidHome) {
        $AndroidHome = @($originalSdk, $originalSdkRoot, "$env:LOCALAPPDATA\Android\Sdk", "$root\.build\android-sdk") |
            Where-Object { $_ -and (Test-Path -LiteralPath "$_\platforms\android-36\android.jar") } | Select-Object -First 1
    }
    if (!$AndroidHome -or !(Test-Path -LiteralPath "$AndroidHome\platforms\android-36\android.jar")) {
        throw 'Install Android SDK Platform 36 and set ANDROID_HOME or pass -AndroidHome.'
    }
    $env:JAVA_HOME = (Resolve-Path -LiteralPath $JavaHome).Path
    $env:ANDROID_HOME = (Resolve-Path -LiteralPath $AndroidHome).Path
    $signer = Join-Path $env:ANDROID_HOME 'build-tools\35.0.0\lib\apksigner.jar'
    if (!(Test-Path -LiteralPath $signer)) { throw 'Install Android SDK Build-Tools 35.0.0.' }

    $env:ANDROID_SDK_ROOT = $env:ANDROID_HOME
    $env:GRADLE_USER_HOME = Join-Path $root '.build\gradle'
    $tasks = @(':app:assembleDebug')
    if ($Lint) { $tasks += ':app:lintDebug' }
    & .\tv\gradlew.bat -p tv @tasks
    if ($LASTEXITCODE -ne 0) { throw 'TV build failed.' }

    $apk = Join-Path $root 'tv\app\build\outputs\apk\debug\app-debug.apk'
    & "$env:JAVA_HOME\bin\java.exe" -jar $signer verify --verbose $apk
    if ($LASTEXITCODE -ne 0) { throw 'TV APK signature verification failed.' }
    New-Item -ItemType Directory -Force -Path dist | Out-Null
    Copy-Item -LiteralPath $apk -Destination 'dist\MiTVCast-TV.apk' -Force
    Write-Host "APK: $root\dist\MiTVCast-TV.apk"
} finally {
    $env:JAVA_HOME = $originalJava
    $env:ANDROID_HOME = $originalSdk
    $env:ANDROID_SDK_ROOT = $originalSdkRoot
    $env:GRADLE_USER_HOME = $originalGradle
    Pop-Location
}
