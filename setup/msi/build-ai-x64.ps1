$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

$toolsDir = Join-Path $env:USERPROFILE '.dotnet\tools'
if (Test-Path $toolsDir) {
    $env:PATH = "$toolsDir;$env:PATH"
}

$null = Get-Command wix -ErrorAction Stop

$repoRoot = (Resolve-Path '..\..').Path
$buildDir = Join-Path $repoRoot 'build'
$exePath = Join-Path $buildDir 'WinDirStat_x64.exe'
$companionDir = Join-Path $buildDir 'companion'
if (-not (Test-Path $exePath)) { throw "Missing $exePath" }
if (-not (Test-Path (Join-Path $companionDir 'DiskAssistant.exe'))) { throw "Missing DiskAssistant.exe in $companionDir" }
$wv2LoaderSrc = Join-Path $repoRoot 'contrib\webview2\x64\WebView2Loader.dll'
$wv2LoaderDst = Join-Path $companionDir 'WebView2Loader.dll'
if (Test-Path $wv2LoaderSrc) {
    Copy-Item $wv2LoaderSrc $wv2LoaderDst -Force
}
if (-not (Test-Path $wv2LoaderDst)) { throw "Missing WebView2Loader.dll in $companionDir" }

$versionHeader = Get-Content (Join-Path $repoRoot 'windirstat\Version.h') -Raw
$maj = if ($versionHeader -match '#define\s+PRD_MAJVER\s+(\d+)') { $Matches[1] } else { throw 'PRD_MAJVER not found' }
$min = if ($versionHeader -match '#define\s+PRD_MINVER\s+(\d+)') { $Matches[1] } else { throw 'PRD_MINVER not found' }
$patch = if ($versionHeader -match '#define\s+PRD_PATCH\s+(\d+)') { $Matches[1] } else { throw 'PRD_PATCH not found' }
$buildCount = (& git -C $repoRoot rev-list --count HEAD).Trim()

$companionBytes = (Get-ChildItem $companionDir -Recurse -File | Where-Object { $_.Extension -ne '.pdb' } | Measure-Object -Property Length -Sum).Sum
$totalBytes = (Get-Item $exePath).Length + [int64]$companionBytes
$estimatedSizeKb = [int][Math]::Ceiling($totalBytes / 1024.0)

& "$PSScriptRoot\make-multilingual.ps1" -GenerateOnly
if ($LASTEXITCODE -ne 0) { throw "make-multilingual.ps1 failed with exit code $LASTEXITCODE" }

$licenseBuild = Join-Path $PSScriptRoot 'license-build.rtf'
$tempWxlDir = Join-Path $PSScriptRoot 'temp_wxl'
$outMsi = Join-Path $buildDir 'WinDirStat-AI-x64.msi'

try {
    $rtf = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'license.rtf'))
    $rtf = $rtf.Replace('\afs24', '\afs16').Replace('\fs24', '\fs16').Replace('\fs28', '\fs20')
    [IO.File]::WriteAllText($licenseBuild, $rtf)

    $productCode = [guid]::NewGuid().ToString().ToUpperInvariant()

    & wix build -arch x64 'WinDirStat.wxs' `
        -loc 'temp_wxl\WinDirStat_en.wxl' `
        -culture en-US `
        -o $outMsi `
        -d RELTYPE=BETA `
        -d "MAJVER=$maj" `
        -d "MINVER=$min" `
        -d "PATCH=$patch" `
        -d "BUILD=$buildCount" `
        -d "EstimatedSize=$estimatedSizeKb" `
        -d "ProductCode=$productCode" `
        -d "LicenseRtf=$licenseBuild" `
        -ext WixToolset.UI.wixext `
        -ext WixToolset.Util.wixext

    if ($LASTEXITCODE -ne 0) {
        throw "wix build failed with exit code $LASTEXITCODE"
    }

    Write-Host "MSI_BUILT=$outMsi (EstimatedSize=${estimatedSizeKb}KB, Version=$maj.$min.$patch.$buildCount)"
}
finally {
    if (Test-Path $licenseBuild) { Remove-Item $licenseBuild -Force -ErrorAction SilentlyContinue }
    if (Test-Path $tempWxlDir) { Remove-Item $tempWxlDir -Recurse -Force -ErrorAction SilentlyContinue }
}
