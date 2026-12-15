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
$patches = @('member-add-outbox.patch', 'batch-ops.patch')
foreach ($patchName in $patches) {
    $patchSource = Join-Path $PSScriptRoot $patchName
    $patch = Join-Path ([IO.Path]::GetTempPath()) ("solarwin-openmls-" + [guid]::NewGuid().ToString('N') + '.patch')
    try {
        # Git on Windows may check out patches as CRLF while the extracted tarball uses LF.
        # Always normalize the patch to LF and ignore EOL differences during git apply.
        $patchText = [IO.File]::ReadAllText($patchSource).Replace("`r`n", "`n").Replace("`r", "`n")
        [IO.File]::WriteAllText($patch, $patchText, [Text.UTF8Encoding]::new($false))

        $apply = @('-C', $root, 'apply', '--no-index', '--ignore-whitespace', '--directory=SolarWin.Mls.Native/vendor/openmls')
        $prevErrorAction = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try {
            & git @apply --reverse --check $patch 2>$null
            $alreadyApplied = ($LASTEXITCODE -eq 0)
        } finally {
            $ErrorActionPreference = $prevErrorAction
        }
        if ($alreadyApplied) { continue }

        & git @apply --check $patch
        if ($LASTEXITCODE) { throw "OpenMLS source does not match $patchName." }
        & git @apply $patch
        if ($LASTEXITCODE) { throw "Could not apply $patchName." }
    } finally {
        Remove-Item -LiteralPath $patch -Force -ErrorAction SilentlyContinue
    }
}
