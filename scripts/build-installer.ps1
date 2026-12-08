param(
    [switch]$SkipTests,
    [string]$Runtime = "win-x64"
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot
try {
    if (-not $SkipTests) {
        Write-Host "==> Running tests..." -ForegroundColor Cyan
        dotnet test MessengerLoc.slnx
        if ($LASTEXITCODE -ne 0) { throw "Tests failed." }
    }

    $publishDir = Join-Path $repoRoot "artifacts\publish\$Runtime"
    $payloadDir = Join-Path $repoRoot "artifacts\payload"
    $installerOutDir = Join-Path $repoRoot "artifacts\installer-build"
    $finalInstaller = Join-Path $repoRoot "artifacts\MessengerLoc-Setup-$Runtime.exe"

    if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
    if (Test-Path $payloadDir) { Remove-Item $payloadDir -Recurse -Force }
    if (Test-Path $installerOutDir) { Remove-Item $installerOutDir -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $publishDir, $payloadDir, $installerOutDir | Out-Null

    Write-Host "==> Publishing MessengerLoc.Tui ($Runtime, NativeAOT)..." -ForegroundColor Cyan
    dotnet publish src/MessengerLoc.Tui/MessengerLoc.Tui.csproj `
        -c Release `
        -r $Runtime `
        -p:PublishAot=true `
        -o $publishDir
    if ($LASTEXITCODE -ne 0) { throw "NativeAOT publish failed." }

    $fontFile = Join-Path $repoRoot "assets\fonts\CascadiaMono.ttf"
    if (-not (Test-Path $fontFile)) {
        throw "Bundled font not found at $fontFile"
    }

    $payloadFiles = @(
        @{ Source = (Join-Path $publishDir "MessengerLoc.exe"); Name = "MessengerLoc.exe" },
        @{ Source = (Join-Path $publishDir "e_sqlite3.dll"); Name = "e_sqlite3.dll" },
        @{ Source = $fontFile; Name = "CascadiaMono.ttf" }
    )

    $payloadBin = Join-Path $payloadDir "payload.bin"
    Write-Host "==> Compressing payload (Brotli SmallestSize)..." -ForegroundColor Cyan
    $fs = [System.IO.File]::Create($payloadBin)
    try {
        $brotli = New-Object System.IO.Compression.BrotliStream($fs, [System.IO.Compression.CompressionLevel]::SmallestSize)
        try {
            $writer = New-Object System.IO.BinaryWriter($brotli, [System.Text.Encoding]::UTF8, $true)
            $writer.Write([int]$payloadFiles.Count)
            foreach ($entry in $payloadFiles) {
                if (-not (Test-Path $entry.Source)) {
                    throw "Missing payload file: $($entry.Source)"
                }

                $bytes = [System.IO.File]::ReadAllBytes($entry.Source)
                $writer.Write([string]$entry.Name)
                $writer.Write([int]$bytes.Length)
                $writer.Write($bytes)
                Write-Host ("    + {0} ({1:N0} bytes)" -f $entry.Name, $bytes.Length)
            }
            $writer.Flush()
        }
        finally {
            $brotli.Dispose()
        }
    }
    finally {
        $fs.Dispose()
    }

    $payloadSize = (Get-Item $payloadBin).Length
    Write-Host ("    Compressed payload.bin: {0:N0} bytes" -f $payloadSize)

    Write-Host "==> Publishing MessengerLoc.Installer ($Runtime, NativeAOT)..." -ForegroundColor Cyan
    dotnet publish installer/MessengerLoc.Installer/MessengerLoc.Installer.csproj `
        -c Release `
        -r $Runtime `
        -p:PublishAot=true `
        -p:AssemblyName=MessengerLoc-Setup-$Runtime `
        -p:PayloadFile=$payloadBin `
        -o $installerOutDir
    if ($LASTEXITCODE -ne 0) { throw "Installer NativeAOT publish failed." }

    $builtExe = Join-Path $installerOutDir "MessengerLoc-Setup-$Runtime.exe"
    if (-not (Test-Path $builtExe)) {
        throw "Expected installer executable not found at $builtExe"
    }

    Copy-Item $builtExe $finalInstaller -Force
    $finalSizeMb = [Math]::Round(((Get-Item $finalInstaller).Length / 1MB), 2)
    Write-Host "==> Done! Installer ready at: $finalInstaller ($finalSizeMb MB)" -ForegroundColor Green
}
finally {
    Pop-Location
}
