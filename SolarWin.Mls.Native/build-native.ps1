$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot 'restore-openmls.ps1')
$toolchain = '1.89.0-x86_64-pc-windows-msvc'
$target = 'x86_64-pc-windows-msvc'
$targetDirectory = Join-Path $PSScriptRoot 'target'
$manifest = Join-Path $PSScriptRoot 'Cargo.toml'
$env:CARGO_NET_GIT_FETCH_WITH_CLI = 'true'
& cargo "+$toolchain" build --manifest-path $manifest --locked --release --target $target --target-dir $targetDirectory
if ($LASTEXITCODE) { throw 'SolarWin MLS native build failed.' }
$outputDirectory = Join-Path $targetDirectory 'win-x64'
New-Item -ItemType Directory -Path $outputDirectory -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $targetDirectory "$target/release/solarwin_mls_native.dll") -Destination (Join-Path $outputDirectory 'SolarWin.Mls.Native.dll') -Force
