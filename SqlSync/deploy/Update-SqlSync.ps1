<#
.SYNOPSIS
    Updates an existing SqlSync website and Worker service from a publish folder.

.DESCRIPTION
    Run on the server in PowerShell as Administrator. The script:
      1. Checks everything it needs. Nothing is changed if a check fails.
      2. Stops the Worker service and the IIS app pool.
      3. Backs up both folders. Backups contain passwords, so only Administrators and SYSTEM can read them.
      4. Copies the new files. appsettings.Local.json is never copied or overwritten.
      5. Starts the website. The Worker stays stopped unless -StartWorker is used, because it syncs as
         soon as it starts.
    If copying fails, both folders are restored from the backup.

    It does not change any database and does not do a first-time installation.

.EXAMPLE
    .\Update-SqlSync.ps1 -Source D:\Deploy\publish -WebPath C:\inetpub\SqlSync -WorkerPath C:\Services\SqlSync.Worker -AppPool SqlSync -WhatIf

    Runs the checks and shows what would happen, without changing anything.

.EXAMPLE
    .\Update-SqlSync.ps1 -Source D:\Deploy\publish -WebPath C:\inetpub\SqlSync -WorkerPath C:\Services\SqlSync.Worker -AppPool SqlSync -SiteUrl http://localhost

    Updates both programs, then checks that the sign-in page opens.

.EXAMPLE
    .\Update-SqlSync.ps1 -RestoreFrom C:\SqlSyncBackup\20260101-120000 -WebPath C:\inetpub\SqlSync -WorkerPath C:\Services\SqlSync.Worker -AppPool SqlSync

    Puts back both folders from an earlier backup.
#>
[CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'High', DefaultParameterSetName = 'Update')]
param(
    # The publish folder: website files at the top, Worker files in its "worker" subfolder.
    [Parameter(Mandatory = $true, ParameterSetName = 'Update')][string]$Source,
    # A backup folder made by this script.
    [Parameter(Mandatory = $true, ParameterSetName = 'Restore')][string]$RestoreFrom,

    [Parameter(Mandatory = $true)][string]$WebPath,
    [Parameter(Mandatory = $true)][string]$WorkerPath,
    [Parameter(Mandatory = $true)][string]$AppPool,
    [string]$ServiceName = 'SqlSyncWorker',
    [string]$BackupRoot = 'C:\SqlSyncBackup',
    # Optional, for example http://localhost. The sign-in page is opened after the update.
    [string]$SiteUrl,
    [switch]$StartWorker
)

$ErrorActionPreference = 'Stop'
$LocalSettings = 'appsettings.Local.json'
$appcmd = Join-Path $env:windir 'System32\inetsrv\appcmd.exe'

# --- Windows, IIS and service access -------------------------------------------------------------

function Test-Administrator {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    (New-Object Security.Principal.WindowsPrincipal $id).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Test-AspNetRuntime {
    Test-Path (Join-Path $env:ProgramFiles 'dotnet\shared\Microsoft.AspNetCore.App\10.*')
}

function Test-AspNetModule {
    Test-Path (Join-Path $env:ProgramFiles 'IIS\Asp.Net Core Module\V2\aspnetcorev2.dll')
}

# Started, Stopped, or empty when the pool does not exist.
function Get-PoolState {
    if (-not (Test-Path $appcmd)) { return '' }
    "$(& $appcmd list apppool "/name:$AppPool" /text:state)".Trim()
}

function Set-PoolState([string]$State) {
    if ((Get-PoolState) -eq $State) { return }
    $verb = if ($State -eq 'Started') { 'start' } else { 'stop' }
    $output = & $appcmd $verb apppool "/apppool.name:$AppPool"
    if ($LASTEXITCODE -ne 0) { throw "IIS could not $verb app pool '$AppPool': $output" }
    foreach ($i in 1..60) {
        if ((Get-PoolState) -eq $State) { return }
        Start-Sleep -Seconds 1
    }
    throw "App pool '$AppPool' did not reach the state '$State' within 60 seconds."
}

# The path of the program the service runs, or empty when the service does not exist.
function Get-WorkerExePath {
    $service = Get-CimInstance Win32_Service -Filter "Name='$($ServiceName.Replace("'", "\'"))'"
    if (-not $service) { return '' }
    if ($service.PathName -match '^\s*"([^"]+)"') { return $Matches[1] }
    if ($service.PathName -match '^\s*(.+?\.exe)') { return $Matches[1] }
    return $service.PathName
}

function Set-WorkerState([string]$State) {
    $service = Get-Service -Name $ServiceName
    if ($service.Status -eq $State) { return }
    # A running sync may need time to finish.
    if ($State -eq 'Running') { $service.Start() } else { $service.Stop() }
    $service.WaitForStatus($State, [TimeSpan]::FromMinutes(3))
}

# --- Files ---------------------------------------------------------------------------------------

function Get-CleanPath([string]$Path) {
    $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path).TrimEnd('\')
}

function Copy-Folder([string]$From, [string]$To, [string[]]$Options) {
    $output = & robocopy.exe $From $To $Options /R:5 /W:2 /NP /NFL /NDL /NJH /NJS
    # Robocopy uses 0-7 for success and 8 or more for failure.
    if ($LASTEXITCODE -ge 8) { throw "Copying '$From' to '$To' failed (robocopy code $LASTEXITCODE). $($output -join ' ')" }
    $global:LASTEXITCODE = 0
}

# Makes both folders exactly the same as the backup.
function Restore-Folders([string]$Backup) {
    Copy-Folder "$Backup\web" $WebPath @('/MIR')
    Copy-Folder "$Backup\worker" $WorkerPath @('/MIR')
}

# Returns a problem description, or nothing when the settings are usable. Never shows their values.
function Get-SettingsProblem([string]$Folder) {
    $file = Join-Path $Folder $LocalSettings
    if (-not (Test-Path -LiteralPath $file)) {
        return "$file is missing. Save this server's real settings there first. If they are in appsettings.json, copy that file to $LocalSettings."
    }
    try { $settings = Get-Content -LiteralPath $file -Raw | ConvertFrom-Json }
    catch { return "$file is not valid JSON." }
    $central = if ($settings.ConnectionStrings) { $settings.ConnectionStrings.CentralDb }
    if ([string]::IsNullOrWhiteSpace($central)) { return "$file has no ConnectionStrings:CentralDb value." }
    if ($central -match 'YOUR_') { return "$file still contains placeholder values." }
}

# --- Checks --------------------------------------------------------------------------------------

$WebPath = Get-CleanPath $WebPath
$WorkerPath = Get-CleanPath $WorkerPath
$BackupRoot = Get-CleanPath $BackupRoot
$restoring = $PSCmdlet.ParameterSetName -eq 'Restore'
$problems = @()

if (-not (Test-Administrator)) { $problems += 'PowerShell is not running as Administrator.' }

if ($restoring) {
    $RestoreFrom = Get-CleanPath $RestoreFrom
    $newWeb = "$RestoreFrom\web"; $newWorker = "$RestoreFrom\worker"
}
else {
    $Source = Get-CleanPath $Source
    $newWeb = $Source; $newWorker = "$Source\worker"
    if (-not (Test-AspNetRuntime)) { $problems += 'The ASP.NET Core 10 runtime is not installed. Install the .NET 10 Hosting Bundle.' }
    if (-not (Test-AspNetModule)) { $problems += 'The ASP.NET Core Module for IIS is not installed. Install the .NET 10 Hosting Bundle, then run iisreset.' }
}

foreach ($item in @(
        @{ New = $newWeb; Current = $WebPath; File = 'SqlSync.Web.dll' },
        @{ New = $newWorker; Current = $WorkerPath; File = 'SqlSync.WorkerService.exe' })) {
    if (-not (Test-Path -LiteralPath (Join-Path $item.New $item.File))) { $problems += "$($item.File) was not found in $($item.New)." }
    if (-not (Test-Path -LiteralPath (Join-Path $item.Current $item.File))) {
        $problems += "$($item.File) was not found in $($item.Current). Check the path. This script only updates an existing installation."
    }
    elseif (-not $restoring) {
        $problem = Get-SettingsProblem $item.Current
        if ($problem) { $problems += $problem }
    }
}

# Copying or mirroring between nested folders could overwrite or delete the wrong files.
$folders = @($WebPath, $WorkerPath, $BackupRoot) + $(if ($restoring) { $RestoreFrom } else { $Source })
for ($i = 0; $i -lt $folders.Count; $i++) {
    for ($j = 0; $j -lt $folders.Count; $j++) {
        if ($i -eq $j -or ($restoring -and $i -eq 3 -and $j -eq 2)) { continue }
        if ("$($folders[$i])\".StartsWith("$($folders[$j])\", [StringComparison]::OrdinalIgnoreCase)) {
            $problems += "$($folders[$i]) is the same as, or inside, $($folders[$j]). Use separate folders."
        }
    }
}

$poolState = Get-PoolState
if (-not $poolState) { $problems += "IIS app pool '$AppPool' was not found." }

$workerExe = Get-WorkerExePath
if (-not $workerExe) { $problems += "Service '$ServiceName' was not found." }
elseif ((Get-CleanPath $workerExe) -ne "$WorkerPath\SqlSync.WorkerService.exe") {
    $problems += "Service '$ServiceName' runs $workerExe, which is not in $WorkerPath."
}

if ($problems) {
    Write-Host 'Nothing was changed. Fix these problems first:' -ForegroundColor Red
    $problems | ForEach-Object { Write-Host "  - $_" -ForegroundColor Red }
    exit 1
}
Write-Host 'All checks passed.' -ForegroundColor Green

# --- Update or restore ---------------------------------------------------------------------------

if (-not $restoring) {
    Write-Host 'Before the Worker starts, add jobs that must run on both servers to Exclude Jobs.' -ForegroundColor Yellow
    Write-Host 'Its first sync disables jobs on secondaries that have the same name as a job on the primary.' -ForegroundColor Yellow
}

$action = if ($restoring) { "Stop SqlSync and restore both folders from $RestoreFrom" } else { "Stop SqlSync, back up both folders to $BackupRoot and install the files from $Source" }
if (-not $PSCmdlet.ShouldProcess("$WebPath and $WorkerPath", $action)) { exit 0 }

$backup = Join-Path $BackupRoot (Get-Date -Format 'yyyyMMdd-HHmmss')
$backupDone = $false
$filesTouched = $false
try {
    Write-Host 'Stopping the Worker service and the website...'
    Set-WorkerState 'Stopped'
    Set-PoolState 'Stopped'
    Start-Sleep -Seconds 3   # lets IIS release its file locks

    Write-Host "Backing up to $backup..."
    New-Item -ItemType Directory -Path $backup -Force | Out-Null
    # S-1-5-32-544 = Administrators, S-1-5-18 = SYSTEM. SIDs work in every Windows language.
    & icacls.exe $backup /inheritance:r /grant:r '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-18:(OI)(CI)F' | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Could not protect the backup folder $backup." }
    Copy-Folder $WebPath "$backup\web" @('/E')
    Copy-Folder $WorkerPath "$backup\worker" @('/E')
    $backupDone = $true

    $filesTouched = $true
    if ($restoring) {
        Write-Host 'Restoring both folders...'
        Restore-Folders $RestoreFrom
    }
    else {
        Write-Host 'Copying the new files...'
        Copy-Folder $newWeb $WebPath @('/E', '/XD', $newWorker, '/XF', $LocalSettings)
        Copy-Folder $newWorker $WorkerPath @('/E', '/XF', $LocalSettings)
    }
}
catch {
    Write-Host "FAILED: $($_.Exception.Message)" -ForegroundColor Red
    try {
        if ($filesTouched -and $backupDone) {
            Write-Host 'Putting back the previous files...'
            Restore-Folders $backup
            Write-Host 'The previous files are back.'
        }
        if ($poolState -eq 'Started') { Set-PoolState 'Started' }
    }
    catch { Write-Host "Recovery also failed: $($_.Exception.Message) The backup is in $backup." -ForegroundColor Red }
    Write-Host "Check the Worker service: it may be stopped. Start it with: Start-Service $ServiceName" -ForegroundColor Yellow
    exit 1
}

$failed = $false
Write-Host "The files are in place. Previous files: $backup" -ForegroundColor Green
try {
    Set-PoolState 'Started'
    Write-Host 'The website app pool is started.' -ForegroundColor Green
    if ($SiteUrl) {
        [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
        $page = Invoke-WebRequest -Uri "$($SiteUrl.TrimEnd('/'))/Account/Login" -UseBasicParsing -TimeoutSec 60
        Write-Host "The sign-in page opened (HTTP $($page.StatusCode))." -ForegroundColor Green
    }
}
catch {
    $failed = $true
    Write-Host "The website check failed: $($_.Exception.Message)" -ForegroundColor Red
}

if ($StartWorker -and -not $failed) {
    try {
        Set-WorkerState 'Running'
        Write-Host 'The Worker service is running.' -ForegroundColor Green
    }
    catch {
        $failed = $true
        Write-Host "The Worker service did not start: $($_.Exception.Message)" -ForegroundColor Red
    }
}
else {
    Write-Host 'The Worker service is stopped. Next:' -ForegroundColor Yellow
    Write-Host '  1. Sign in and check your instances, groups and live AG roles.'
    Write-Host '  2. Click Validate on each group. It changes nothing.'
    Write-Host "  3. Start-Service $ServiceName"
}

if ($failed) {
    Write-Host "To go back, run this script with -RestoreFrom `"$backup`" and the same paths." -ForegroundColor Yellow
    exit 1
}
