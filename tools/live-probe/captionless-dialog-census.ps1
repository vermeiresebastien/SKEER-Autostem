param(
    [switch]$ParseOnly,
    [switch]$SelfTest,
    [switch]$Live,
    [string]$EvidenceRoot = ''
)

$ErrorActionPreference = 'Stop'

$modeCount = 0
if ($ParseOnly) { $modeCount++ }
if ($SelfTest) { $modeCount++ }
if ($Live) { $modeCount++ }
if ($modeCount -ne 1) {
    [Console]::Error.WriteLine('Choose exactly one of -ParseOnly, -SelfTest, or -Live.')
    exit 2
}

$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$projectPath = Join-Path $PSScriptRoot 'CaptionlessDialogCensus\CaptionlessDialogCensus.csproj'
$programPath = Join-Path $PSScriptRoot 'CaptionlessDialogCensus\Program.cs'
$hostPath = Join-Path $PSScriptRoot 'CaptionlessDialogCensus\bin\Release\net10.0-windows\CaptionlessDialogCensus.exe'
$coreDllPath = Join-Path $repoRoot 'src\StemForge.Core\bin\Release\net10.0-windows\StemForge.Core.dll'

if ($ParseOnly) {
    [pscustomobject]@{
        mode = 'parse-only'
        repoRoot = $repoRoot
        projectPath = $projectPath
        evidenceRoot = $EvidenceRoot
        hostInvoked = $false
        liveAccessPerformed = $false
    } | ConvertTo-Json -Compress | Write-Output
    exit 0
}

$mode = if ($SelfTest) { 'self-test' } else { 'live' }
$startedUtc = [DateTime]::UtcNow
if ([string]::IsNullOrWhiteSpace($EvidenceRoot)) {
    $stamp = $startedUtc.ToString('yyyyMMddTHHmmssfffffffZ')
    $EvidenceRoot = Join-Path 'D:\out\autostem-41-evidence' ($stamp + '-pid' + $PID)
}
$EvidenceRoot = [IO.Path]::GetFullPath($EvidenceRoot)
$dataRoot = Join-Path $EvidenceRoot 'data-root'
[void][IO.Directory]::CreateDirectory($EvidenceRoot)
[void][IO.Directory]::CreateDirectory($dataRoot)

function Write-NewText {
    param(
        [string]$Path,
        [string]$Text
    )

    $fullPath = [IO.Path]::GetFullPath($Path)
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($fullPath))
    $encoding = New-Object Text.UTF8Encoding($false)
    $stream = [IO.File]::Open(
        $fullPath,
        [IO.FileMode]::CreateNew,
        [IO.FileAccess]::Write,
        [IO.FileShare]::Read)
    try {
        $bytes = $encoding.GetBytes($Text)
        $stream.Write($bytes, 0, $bytes.Length)
    }
    finally {
        $stream.Dispose()
    }
}

function Invoke-CapturedProcess {
    param(
        [string]$FileName,
        [string]$Arguments,
        [string]$WorkingDirectory,
        [string]$StdoutPath,
        [string]$StderrPath,
        [string]$DataRoot
    )

    $startInfo = New-Object Diagnostics.ProcessStartInfo
    $startInfo.FileName = $FileName
    $startInfo.Arguments = $Arguments
    $startInfo.WorkingDirectory = $WorkingDirectory
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    $startInfo.EnvironmentVariables['STEMFORGE_DATA_ROOT'] = $DataRoot

    $process = New-Object Diagnostics.Process
    $process.StartInfo = $startInfo
    [void]$process.Start()
    $stdoutTask = $process.StandardOutput.ReadToEndAsync()
    $stderrTask = $process.StandardError.ReadToEndAsync()
    $process.WaitForExit()
    $exitCode = $process.ExitCode
    $stdout = $stdoutTask.GetAwaiter().GetResult()
    $stderr = $stderrTask.GetAwaiter().GetResult()
    $process.Dispose()

    Write-NewText -Path $StdoutPath -Text $stdout
    Write-NewText -Path $StderrPath -Text $stderr

    return [pscustomobject]@{
        FileName = $FileName
        Arguments = $Arguments
        ExitCode = $exitCode
        StdoutPath = $StdoutPath
        StderrPath = $StderrPath
    }
}

function Write-ArtifactLedger {
    param(
        [string]$Root,
        [string]$LedgerPath,
        [string[]]$AdditionalPaths
    )

    $files = @(Get-ChildItem -LiteralPath $Root -File -Recurse |
        Where-Object { $_.FullName -ne $LedgerPath } |
        Select-Object -ExpandProperty FullName)
    foreach ($path in $AdditionalPaths) {
        if ($path -and (Test-Path -LiteralPath $path -PathType Leaf) -and ($files -notcontains $path)) {
            $files += $path
        }
    }
    $files = @($files | Sort-Object -Unique)
    $rows = @(foreach ($path in $files) {
        $hash = Get-FileHash -LiteralPath $path -Algorithm SHA256
        [pscustomobject]@{
            path = $hash.Path
            bytes = (Get-Item -LiteralPath $path).Length
            sha256 = $hash.Hash
        }
    })
    Write-NewText -Path $LedgerPath -Text (ConvertTo-Json -InputObject $rows -Depth 4)
    $ledgerHash = (Get-FileHash -LiteralPath $LedgerPath -Algorithm SHA256).Hash
    Write-Host ('ARTIFACT_HASHES=' + $LedgerPath)
    Write-Host ('ARTIFACT_HASHES_SHA256=' + $ledgerHash)
}

$buildArguments = 'build "' + $projectPath + '" -c Release --nologo --verbosity minimal'
$buildResult = Invoke-CapturedProcess `
    -FileName 'dotnet' `
    -Arguments $buildArguments `
    -WorkingDirectory $repoRoot `
    -StdoutPath (Join-Path $EvidenceRoot 'build-stdout.txt') `
    -StderrPath (Join-Path $EvidenceRoot 'build-stderr.txt') `
    -DataRoot $dataRoot

$buildExitCode = $buildResult.ExitCode
$hostExitCode = $null
$hostArguments = $null
$hostResult = $null
if ($buildExitCode -eq 0 -and -not (Test-Path -LiteralPath $hostPath -PathType Leaf)) {
    $buildExitCode = 3
    Write-NewText -Path (Join-Path $EvidenceRoot 'host-missing.txt') -Text 'Build succeeded but the probe host was not found.'
}

if ($buildExitCode -eq 0) {
    $hostArguments = '-' + $(if ($SelfTest) { 'SelfTest' } else { 'Live' }) + ' -EvidenceRoot "' + $EvidenceRoot + '"'
    $hostResult = Invoke-CapturedProcess `
        -FileName $hostPath `
        -Arguments $hostArguments `
        -WorkingDirectory $repoRoot `
        -StdoutPath (Join-Path $EvidenceRoot 'host-stdout.txt') `
        -StderrPath (Join-Path $EvidenceRoot 'host-stderr.txt') `
        -DataRoot $dataRoot
    $hostExitCode = $hostResult.ExitCode
}

$endedUtc = [DateTime]::UtcNow
$record = [ordered]@{
    mode = $mode
    repoRoot = $repoRoot
    evidenceRoot = $EvidenceRoot
    dataRoot = $dataRoot
    startedUtc = $startedUtc.ToString('o')
    endedUtc = $endedUtc.ToString('o')
    wrapperPath = $PSCommandPath
    wrapperSha256 = (Get-FileHash -LiteralPath $PSCommandPath -Algorithm SHA256).Hash
    programPath = $programPath
    programSha256 = if (Test-Path -LiteralPath $programPath -PathType Leaf) { (Get-FileHash -LiteralPath $programPath -Algorithm SHA256).Hash } else { $null }
    projectPath = $projectPath
    projectSha256 = (Get-FileHash -LiteralPath $projectPath -Algorithm SHA256).Hash
    buildCommand = 'dotnet ' + $buildArguments
    buildExitCode = $buildExitCode
    buildStdoutPath = $buildResult.StdoutPath
    buildStderrPath = $buildResult.StderrPath
    hostPath = $hostPath
    hostSha256 = if (Test-Path -LiteralPath $hostPath -PathType Leaf) { (Get-FileHash -LiteralPath $hostPath -Algorithm SHA256).Hash } else { $null }
    hostCommand = if ($hostArguments) { $hostPath + ' ' + $hostArguments } else { $null }
    hostExitCode = $hostExitCode
    hostStdoutPath = if ($hostResult) { $hostResult.StdoutPath } else { $null }
    hostStderrPath = if ($hostResult) { $hostResult.StderrPath } else { $null }
}
Write-NewText -Path (Join-Path $EvidenceRoot 'wrapper-invocation.json') -Text (ConvertTo-Json -InputObject $record -Depth 6)

$ledgerPath = Join-Path $EvidenceRoot 'artifact-hashes.json'
Write-ArtifactLedger `
    -Root $EvidenceRoot `
    -LedgerPath $ledgerPath `
    -AdditionalPaths @($PSCommandPath, $programPath, $projectPath, $hostPath, $coreDllPath)

Write-Host ('EVIDENCE_ROOT=' + $EvidenceRoot)
Write-Host ('BUILD_EXIT=' + $buildExitCode)
Write-Host ('HOST_EXIT=' + $hostExitCode)

if ($null -ne $hostExitCode) {
    exit $hostExitCode
}
exit $buildExitCode
