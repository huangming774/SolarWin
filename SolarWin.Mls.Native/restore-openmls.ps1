$ErrorActionPreference = 'Stop'
$revision = '6e2d0385e6c20309c8c200b717eb0067396295c2'
$vendor = Join-Path $PSScriptRoot 'vendor'
$destination = Join-Path $vendor 'openmls'
if (!(Test-Path (Join-Path $destination 'rust/Cargo.toml'))) {
    New-Item -ItemType Directory -Path $vendor -Force | Out-Null
    $archive = Join-Path ([IO.Path]::GetTempPath()) ("solarwin-openmls-" + [guid]::NewGuid().ToString('N') + ".tar.gz")
    try {
        Invoke-WebRequest -Uri "https://codeload.github.com/djx-y-z/openmls_dart/tar.gz/$revision" -OutFile $archive
        & tar -xzf $archive -C $vendor
        if ($LASTEXITCODE) { throw 'Could not extract the pinned OpenMLS source.' }
        Move-Item -LiteralPath (Join-Path $vendor "openmls_dart-$revision") -Destination $destination
    } finally {
        Remove-Item -LiteralPath $archive -ErrorAction SilentlyContinue
    }
}

$root = Split-Path $PSScriptRoot -Parent
$patch = Join-Path $PSScriptRoot 'member-add-outbox.patch'
$apply = @('-C', $root, 'apply', '--no-index', '--directory=SolarWin.Mls.Native/vendor/openmls')
& git @apply --reverse --check $patch 2>$null
if ($LASTEXITCODE -eq 0) { return }
& git @apply --check $patch
if ($LASTEXITCODE) { throw 'OpenMLS source does not match the member-add patch.' }
& git @apply $patch
if ($LASTEXITCODE) { throw 'Could not apply the OpenMLS member-add patch.' }
