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
if ((Get-Item -LiteralPath $distDir).Attributes -band [IO.FileAttributes]::ReparsePoint) {
    throw "dist must be a local directory inside the project"
}

function Remove-PublishStagingDirectory([string]$Path) {
    $item = Get-Item -LiteralPath $Path
    if ($item.Parent.FullName -ne $distDir -or $item.Name -notmatch '^tmp-(standalone|lite)-[0-9a-f]{32}$' -or
        ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Unexpected publish directory"
    }
    Remove-Item -LiteralPath $item.FullName -Recurse -Force
}

Write-Output "=== 1. Publishing Standalone Single-File Setup (No .NET runtime required on target PC) ==="
$standaloneOut = Join-Path $distDir ("tmp-standalone-" + [guid]::NewGuid().ToString('N'))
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
Remove-PublishStagingDirectory $standaloneOut

Write-Output "=== 2. Publishing Lightweight Single-File Setup (.NET 8 Desktop Runtime required) ==="
$liteOut = Join-Path $distDir ("tmp-lite-" + [guid]::NewGuid().ToString('N'))
& $DotnetExe publish $csproj -c Release -r win-x64 --self-contained false `
    -p:PublishSingleFile=true `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $liteOut --nologo
if ($LASTEXITCODE -ne 0) { throw "Lite publish failed" }

$liteExe = Join-Path $distDir "StreamPrivacyBlur-Setup-Lite.exe"
Copy-Item (Join-Path $liteOut "StreamPrivacyBlur-Setup.exe") $liteExe -Force
Remove-PublishStagingDirectory $liteOut

Write-Output "=== 3. Running Automated Self-Tests on Standalone Installer ==="
$p = Start-Process -FilePath $standaloneExe -ArgumentList "--self-test" -WindowStyle Hidden -Wait -PassThru
Write-Output "SELF_TEST_EXIT_CODE=$($p.ExitCode)"
if ($p.ExitCode -ne 0) { throw "Standalone self-test failed with code $($p.ExitCode)" }

Write-Output "=== 4. Packaging SHA-256 Checksums ==="
$hashes = @(
    Get-FileHash $standaloneExe -Algorithm SHA256
    Get-FileHash $liteExe -Algorithm SHA256
) | ForEach-Object { "$($_.Hash.ToLowerInvariant())  $(Split-Path $_.Path -Leaf)" }
[System.IO.File]::WriteAllText((Join-Path $distDir "SHA256SUMS.txt"), ($hashes -join "`n") + "`n", [System.Text.UTF8Encoding]::new($false))

Get-ChildItem $distDir | Select-Object Name, @{N='SizeMB';E={[Math]::Round($_.Length/1MB, 2)}} | Format-Table -AutoSize
Write-Output "RELEASE_BUILD_COMPLETE"
