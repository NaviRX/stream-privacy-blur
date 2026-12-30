param(
    [string]$DotnetExe = ""
)
$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($DotnetExe)) {
    if (Test-Path "$env:USERPROFILE\.dotnet\dotnet.exe") {
        $DotnetExe = "$env:USERPROFILE\.dotnet\dotnet.exe"
    } else {
        $DotnetExe = "dotnet"
    }
}

$root = $PSScriptRoot
$csproj = Join-Path $root "game-agent\StreamPrivacyBlur.Agent.csproj"
$distDir = Join-Path $root "dist"
New-Item -ItemType Directory -Force -Path $distDir | Out-Null

Write-Output "=== 1. Publishing Standalone Single-File Setup (No .NET runtime required on target PC) ==="
$standaloneOut = Join-Path $root "dist\tmp-standalone"
Remove-Item -Recurse -Force -ErrorAction SilentlyContinue $standaloneOut
& $DotnetExe publish $csproj -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true `
    -p:EnableCompressionInSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $standaloneOut --nologo
if ($LASTEXITCODE -ne 0) { throw "Standalone publish failed" }

$standaloneExe = Join-Path $distDir "StreamPrivacyBlur-Setup.exe"
Copy-Item (Join-Path $standaloneOut "StreamPrivacyBlur-Setup.exe") $standaloneExe -Force
Remove-Item -Recurse -Force $standaloneOut

Write-Output "=== 2. Publishing Lightweight Single-File Setup (.NET 8 Desktop Runtime required) ==="
$liteOut = Join-Path $root "dist\tmp-lite"
Remove-Item -Recurse -Force -ErrorAction SilentlyContinue $liteOut
& $DotnetExe publish $csproj -c Release -r win-x64 --self-contained false `
    -p:PublishSingleFile=true `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $liteOut --nologo
if ($LASTEXITCODE -ne 0) { throw "Lite publish failed" }

$liteExe = Join-Path $distDir "StreamPrivacyBlur-Setup-Lite.exe"
Copy-Item (Join-Path $liteOut "StreamPrivacyBlur-Setup.exe") $liteExe -Force
Remove-Item -Recurse -Force $liteOut

Write-Output "=== 3. Running Automated Self-Tests on Standalone Installer ==="
$p = Start-Process -FilePath $standaloneExe -ArgumentList "--self-test" -NoNewWindow -Wait -PassThru
Write-Output "SELF_TEST_EXIT_CODE=$($p.ExitCode)"
if ($p.ExitCode -ne 0) { throw "Standalone self-test failed with code $($p.ExitCode)" }

Write-Output "=== 4. Packaging Chrome Web Store ZIP ==="
$cwsDir = Join-Path $distDir "chrome-web-store"
New-Item -ItemType Directory -Force -Path $cwsDir | Out-Null
$cwsZip = Join-Path $cwsDir "StreamPrivacyBlur-ChromeWebStore-v2.3.0.zip"
Remove-Item -Force -ErrorAction SilentlyContinue $cwsZip
Compress-Archive -Path (Join-Path $root "edge-extension\*") -DestinationPath $cwsZip -Force
Write-Output "CWS_ZIP_CREATED: $cwsZip ($((Get-Item $cwsZip).Length) bytes)"

Write-Output "=== 5. Packaging SHA-256 Checksums ==="
$hashes = @(
    Get-FileHash $standaloneExe -Algorithm SHA256
    Get-FileHash $liteExe -Algorithm SHA256
    Get-FileHash $cwsZip -Algorithm SHA256
) | ForEach-Object { "$($_.Hash.ToLowerInvariant())  $(Split-Path $_.Path -Leaf)" }
[System.IO.File]::WriteAllText((Join-Path $distDir "SHA256SUMS.txt"), ($hashes -join "`n") + "`n", [System.Text.UTF8Encoding]::new($false))

Get-ChildItem $distDir | Select-Object Name, @{N='SizeMB';E={[Math]::Round($_.Length/1MB, 2)}} | Format-Table -AutoSize
Write-Output "RELEASE_BUILD_COMPLETE"
