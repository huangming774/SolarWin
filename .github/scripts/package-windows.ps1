[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('x86', 'x64', 'ARM64')][string]$Platform,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$MSBuild = 'msbuild'
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$project = Join-Path $root 'SolarWin/SolarWin.csproj'
$arch = $Platform.ToLowerInvariant()
$rid = "win-$arch"
[xml]$projectXml = Get-Content $project -Raw
[xml]$manifest = Get-Content "$root/SolarWin/Package.appxmanifest" -Raw
$version = $projectXml.SelectSingleNode('/Project/PropertyGroup/Version').InnerText
$identity = $manifest.Package.Identity
if ($identity.Version -ne "$version.0") { throw "MSIX version $($identity.Version) differs from $version.0." }
if ($env:GITHUB_REF -like 'refs/tags/v*' -and $env:GITHUB_REF_NAME -cne "v$version") {
    throw "Release tag must be v$version."
}

function Invoke-Build([string[]]$BuildArguments) {
    & $MSBuild @BuildArguments
    if ($LASTEXITCODE) { throw "MSBuild failed ($LASTEXITCODE)." }
}

$dist = (New-Item -ItemType Directory -Force -Path $OutputDirectory).FullName
$stage = Join-Path ([IO.Path]::GetTempPath()) ("solarwin-" + [guid]::NewGuid())
$portable = "$stage/portable"
$packages = "$stage/packages"
$common = @($project, '/m', '/p:Configuration=Release', "/p:Platform=$Platform", "/p:RuntimeIdentifier=$rid",
    '/p:BuildProjectReferences=false', '/p:AppxPackageSigningEnabled=false', '/p:SelfContained=true',
    '/p:GenerateAppInstallerFile=false', '/p:AppxAutoIncrementPackageRevision=false', '/nologo', '/nr:false')
try {
    # The C++ project calls its x86 configuration Win32. ARM64 uses the managed fallback.
    if ($Platform -ne 'ARM64') {
        $nativePlatform = if ($Platform -eq 'x86') { 'Win32' } else { 'x64' }
        Invoke-Build @("$root/SolarWin.Native/SolarWin.Native.vcxproj", '/m', '/t:Build', "/p:Platform=$nativePlatform", '/p:Configuration=Release')
    }
    # A directory publish keeps WinUI and third-party native assets next to the executable.
    Invoke-Build ($common + @('/restore', '/t:Publish', '/p:WindowsPackageType=None', '/p:PublishSingleFile=false',
        '/p:GenerateAppxPackageOnBuild=false', "/p:PublishDir=$portable"))
    $required = @('SolarWin.exe', 'e_sqlite3.dll')
    if ($arch -ne 'arm64') { $required += 'SolarWin.Native.dll' }
    if ($arch -ne 'x86') { $required += 'livekit_ffi.dll' }
    if ($arch -eq 'x64') { $required += 'SolarWin.Mls.Native.dll' }
    foreach ($file in $required) {
        if (!(Test-Path -LiteralPath "$portable/$file")) { throw "Portable $rid missing $file." }
    }
    # Strip any stray debug symbol files (.pdb) before zipping the portable package.
    Get-ChildItem -LiteralPath $portable -Filter '*.pdb' -Recurse -File | Remove-Item -Force
    $base = "SolarWin-$version-$rid"
    [IO.Compression.ZipFile]::CreateFromDirectory($portable, "$dist/$base-portable.zip")

    Invoke-Build ($common + @('/restore', '/t:Build', '/p:WindowsPackageType=MSIX', '/p:GenerateAppxPackageOnBuild=true',
        '/p:PublishSingleFile=false', "/p:AppxPackageDir=$packages/", '/p:UapAppxPackageBuildMode=SideloadOnly', '/p:AppxBundle=Never'))
    $matchesFound = @(Get-ChildItem $packages -Recurse -Filter '*.msix' -File | Where-Object Name -Like "SolarWin*")
    if ($matchesFound.Count -ne 1) { throw "Expected one SolarWin MSIX, found $($matchesFound.Count)." }
    $zip = [IO.Compression.ZipFile]::OpenRead($matchesFound[0].FullName)
    try {
        [xml]$packed = [xml]::new()
        $packed.Load($zip.GetEntry('AppxManifest.xml').Open())
        if ($packed.Package.Identity.ProcessorArchitecture -ne $arch -or $packed.Package.Identity.Version -ne $identity.Version) {
            throw "Unexpected MSIX identity for $rid."
        }
        foreach ($file in $required) {
            if (!$zip.GetEntry($file)) { throw "MSIX $rid missing $file." }
        }
        $packedPdbs = @($zip.Entries | Where-Object { $_.FullName -like '*.pdb' })
        if ($packedPdbs.Count -gt 0) {
            throw "MSIX $rid unexpectedly contains debug symbols: $($packedPdbs.FullName -join ', ')."
        }
    } finally { $zip.Dispose() }
    Copy-Item $matchesFound[0].FullName "$dist/$base-unsigned.msix"
} finally {
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
}
