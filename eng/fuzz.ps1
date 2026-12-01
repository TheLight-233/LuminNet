[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Output,
    [Parameter(Mandatory)][string]$Driver,
    [ValidateRange(1, 21600)][int]$Seconds = 120,
    [ValidateRange(1, 2147483647)][int]$Seed = 233
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$destination = [IO.Path]::GetFullPath($Output)
$bridge = (Resolve-Path -LiteralPath $Driver).Path
$harnessProject = 'tests/LuminNet.Fuzzing/LuminNet.Fuzzing.csproj'
$published = Join-Path $destination 'publish'
$tools = Join-Path $destination 'tools'
$corpus = Join-Path $destination 'corpus'
$failures = Join-Path $destination 'failures'

function Invoke-Checked([string]$Program, [string[]]$Arguments) {
    & $Program @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Program exited with code $LASTEXITCODE." }
}

Push-Location (Split-Path -Parent $PSScriptRoot)
try {
    if ((Test-Path -LiteralPath $destination) -and (Get-ChildItem -LiteralPath $destination -Force | Select-Object -First 1)) {
        throw 'Select an empty output directory for this fuzz run.'
    }
    [IO.Directory]::CreateDirectory($failures) | Out-Null
    Invoke-Checked dotnet @('restore', $harnessProject, '--locked-mode')
    Invoke-Checked dotnet @('publish', $harnessProject, '-c', 'Release', '--no-restore', '-o', $published)
    $harness = Join-Path $published 'LuminNet.Fuzzing.dll'
    Invoke-Checked dotnet @($harness, '--seed', $corpus)
    Invoke-Checked dotnet @('tool', 'install', 'SharpFuzz.CommandLine', '--version', '2.3.0', '--tool-path', $tools)
    $instrumenter = Join-Path $tools $(if ($IsWindows) { 'sharpfuzz.exe' } else { 'sharpfuzz' })
    Invoke-Checked $instrumenter @((Join-Path $published 'LuminNet.dll'))

    $previous = $env:LUMINNET_LIBFUZZER
    try {
        $env:LUMINNET_LIBFUZZER = '1'
        $targetArgument = if ($IsWindows) { '--target_arg="' + $harness + '"' } else { "--target_arg=$harness" }
        $driverArguments = @(
            "-max_total_time=$Seconds", '-max_len=16384', '-timeout=10', '-rss_limit_mb=1024', "-seed=$Seed",
            "-artifact_prefix=$failures$([IO.Path]::DirectorySeparatorChar)",
            '--target_path=dotnet', $targetArgument, $corpus
        )
        $start = [Diagnostics.ProcessStartInfo]::new($bridge)
        $start.UseShellExecute = $false
        $start.CreateNoWindow = $true
        $start.RedirectStandardOutput = $true
        $start.RedirectStandardError = $true
        foreach ($argument in $driverArguments) { $start.ArgumentList.Add($argument) }
        $process = [Diagnostics.Process]::Start($start)
        try {
            $stdout = $process.StandardOutput.ReadToEndAsync()
            $stderr = $process.StandardError.ReadToEndAsync()
            $timedOut = !$process.WaitForExit(($Seconds + 45) * 1000)
            if ($timedOut -and !$process.HasExited) {
                $process.Kill($true)
                $process.WaitForExit()
            }
            $logPath = Join-Path $destination 'libfuzzer.log'
            @($stdout.GetAwaiter().GetResult(), $stderr.GetAwaiter().GetResult()) |
                Set-Content -LiteralPath $logPath -Encoding utf8
            Get-Content -LiteralPath $logPath -Tail 10
            if ($timedOut) { throw "libFuzzer did not exit within its time limit. See $logPath." }
            if ($process.ExitCode -ne 0) { throw "Fuzz run failed. See $destination for input artifacts and logs." }
        } finally { $process.Dispose() }
    } finally {
        $env:LUMINNET_LIBFUZZER = $previous
    }
} finally { Pop-Location }
