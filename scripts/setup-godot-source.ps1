param(
    [string]$GodotDir = $(if ($env:GODOT_DIR) { $env:GODOT_DIR } else { Join-Path $PSScriptRoot "..\vendor\godot" }),
    [string]$GodotRepo = $(if ($env:GODOT_REPO) { $env:GODOT_REPO } else { "https://github.com/godotengine/godot.git" }),
    [string]$GodotRef = $(if ($env:GODOT_REF) { $env:GODOT_REF } else { "4.5.1-stable" })
)

$ErrorActionPreference = "Stop"

$root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$expectedGodotCommit = "f62fdbde15035c5576dad93e586201f4d41ef0cb"
. (Join-Path $PSScriptRoot "godot-source-utils.ps1")

$GodotDir = Resolve-GodotSourceDirectory -GodotDir $GodotDir -Root $root
$venvDir = Join-Path $root "venv"

New-Item -ItemType Directory -Force -Path (Split-Path -Parent $GodotDir) | Out-Null

if (-not (Test-Path -LiteralPath (Join-Path $GodotDir ".git"))) {
    Write-Host "Cloning Godot source: $GodotRepo#$GodotRef"
    git clone --depth 1 --branch $GodotRef $GodotRepo $GodotDir
} else {
    Write-Host "Godot source already exists at $GodotDir"
}

$godotCommitOutput = @(git -C $GodotDir rev-parse HEAD 2>&1)
$godotCommitExitCode = $LASTEXITCODE
$actualGodotCommit = ($godotCommitOutput -join "`n").Trim()
if ($godotCommitExitCode -ne 0 -or $actualGodotCommit -ne $expectedGodotCommit) {
    throw "Godot checkout is '$actualGodotCommit', expected pinned 4.5.1-stable commit $expectedGodotCommit."
}

Apply-GodotPatches -GodotDir $GodotDir -Root $root

# Swappy (Android frame pacing). Godot links it only when the prebuilt static libraries for all
# four Android ABIs are in thirdparty/swappy-frame-pacing; without them the engine builds anyway
# but presents frames unevenly, which shows up as stutter even at a steady frame rate. Godot's
# own builds use this release; the hash pins the exact archive.
$swappyUrl = "https://github.com/godotengine/godot-swappy/releases/download/from-source-2025-01-31/godot-swappy.zip"
$swappySha256 = "2dd05484de29a3040106658d6f95915778fd71abc3261130eada6090ed1c153d"
$swappyDir = Join-Path $GodotDir "thirdparty\swappy-frame-pacing"
if (-not (Test-Path -LiteralPath (Join-Path $swappyDir "arm64-v8a\libswappy_static.a"))) {
    $swappyZip = Join-Path ([IO.Path]::GetTempPath()) "godot-swappy-2025-01-31.zip"
    Write-Host "Downloading Swappy frame pacing: $swappyUrl"
    Invoke-WebRequest -UseBasicParsing -Uri $swappyUrl -OutFile $swappyZip
    $actualSwappySha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $swappyZip).Hash.ToLowerInvariant()
    if ($actualSwappySha256 -ne $swappySha256) {
        throw "godot-swappy.zip SHA-256 is $actualSwappySha256, expected $swappySha256."
    }
    # Only the per-ABI library folders go next to Godot's bundled Swappy headers, so Godot's own
    # LICENSE file there is left as it is.
    # A new, uniquely named folder each time: extracting into a fixed folder that was never
    # cleared copied any leftover or planted files into thirdparty/ along with the checked zip.
    $swappyTemp = Join-Path ([IO.Path]::GetTempPath()) ("godot-swappy-" + [Guid]::NewGuid().ToString("N"))
    try {
        Expand-Archive -LiteralPath $swappyZip -DestinationPath $swappyTemp
        foreach ($abi in "arm64-v8a", "armeabi-v7a", "x86", "x86_64") {
            Copy-Item -LiteralPath (Join-Path $swappyTemp $abi) -Destination $swappyDir -Recurse -Force
        }
    }
    finally {
        Remove-Item -LiteralPath $swappyTemp -Recurse -Force -ErrorAction SilentlyContinue
    }
}

if (-not (Test-Path -LiteralPath $venvDir)) {
    python -m venv $venvDir
}

$venvPython = Join-Path $venvDir "Scripts\python.exe"
& $venvPython -m pip install --require-hashes -r (Join-Path $root "scripts\requirements-godot-build.txt")
if ($LASTEXITCODE -ne 0) {
    throw "Failed to install hash-pinned SCons 4.10.1."
}

Write-Host ""
Write-Host "Godot source is ready."
Write-Host ""
Write-Host "For emulator work, arm64-v8a and x86_64 libgodot_android.so must be built from the same engine checkout."
Write-Host "Pinned Godot commit: $expectedGodotCommit"
Write-Host ""
Write-Host "Next:"
Write-Host "  .\scripts\build-godot.ps1"
