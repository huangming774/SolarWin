[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('x86', 'x64', 'ARM64')][string]$Platform,
    [Parameter(Mandatory)][string]$ArtifactDirectory
)

$ErrorActionPreference = 'Stop'
$arch = $Platform.ToLowerInvariant()
$expectedHost = if ($arch -eq 'arm64') { 'Arm64' } else { 'X64' }
$hostArchitecture = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
if ($hostArchitecture -ne $expectedHost) { throw "Expected a $expectedHost runner, got $hostArchitecture." }

$archives = @(Get-ChildItem -LiteralPath $ArtifactDirectory -File -Filter "*-win-$arch-portable.zip")
if ($archives.Count -ne 1) { throw "Expected one win-$arch portable ZIP, found $($archives.Count)." }

$temporaryRoot = [IO.Path]::TrimEndingDirectorySeparator((Resolve-Path -LiteralPath ([IO.Path]::GetTempPath())).Path)
$scratch = (New-Item -ItemType Directory -Path (Join-Path $temporaryRoot ('solarwin-smoke-' + [guid]::NewGuid().ToString('N')))).FullName
try {
    $portable = Join-Path $scratch 'portable'
    Expand-Archive -LiteralPath $archives[0].FullName -DestinationPath $portable

    $resultDirectory = (New-Item -ItemType Directory -Path (Join-Path $scratch 'result')).FullName
    $startInfo = [Diagnostics.ProcessStartInfo]::new()
    $startInfo.FileName = Join-Path $portable 'SolarWin.exe'
    $startInfo.WorkingDirectory = $portable
    $startInfo.UseShellExecute = $false
    $startInfo.ArgumentList.Add('--package-smoke')
    $startInfo.Environment['SOLARWIN_PACKAGE_SMOKE_DIRECTORY'] = $resultDirectory
    $process = [Diagnostics.Process]::Start($startInfo)
    try {
        if (!$process.WaitForExit(90000)) {
            $process.Kill($true)
            $null = $process.WaitForExit(5000)
            throw "SolarWin win-$arch smoke test timed out."
        }

        $resultPath = Join-Path $resultDirectory 'result.json'
        if (!(Test-Path -LiteralPath $resultPath -PathType Leaf)) {
            throw "SolarWin win-$arch exited with code $($process.ExitCode) and produced no smoke result."
        }
        $result = Get-Content -LiteralPath $resultPath -Raw | ConvertFrom-Json
        if ($process.ExitCode -ne 0 -or $result.success -ne $true) {
            throw "SolarWin win-$arch smoke test exited with code $($process.ExitCode). $($result.error)"
        }
        if ($result.architecture -ne $arch -or !$result.sqliteVersion) {
            throw "Unexpected smoke result for win-${arch}: architecture '$($result.architecture)', SQLite '$($result.sqliteVersion)'."
        }
        Write-Output "SolarWin win-$arch created the WinUI window and passed SQLite migration, write, read, and FTS checks with SQLite $($result.sqliteVersion)."
    } finally {
        $process.Dispose()
    }
} finally {
    if ((Split-Path -LiteralPath $scratch) -eq $temporaryRoot -and (Test-Path -LiteralPath $scratch)) {
        Remove-Item -LiteralPath $scratch -Recurse -Force
    }
}
