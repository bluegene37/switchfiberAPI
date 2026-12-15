<#
.SYNOPSIS
    Hardened CI/CD IIS publish and rollback script for SwitchReadApi (API v2).

.DESCRIPTION
    Builds/stages SwitchReadApi before touching IIS, preserves environment-specific settings
    (appsettings.Staging.json / appsettings.Production.json / web.config), takes a rolling
    timestamped backup, drains the IIS In-Process AppPool safely, syncs binaries via robocopy,
    verifies both loopback /health/db and public /api/v2/health/db, and automatically rolls
    back on failure. Supports -DryRun for zero-downtime pre-flight checks.

.EXAMPLE
    .\publish.ps1 -Environment Staging

.EXAMPLE
    .\publish.ps1 -Environment Production -ReleaseVersion v2.0.0 -CommitSha abc1234

.EXAMPLE
    .\publish.ps1 -Environment Production -DryRun
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet("Staging", "Production")]
    [string]$Environment,

    [switch]$SkipAppPoolRestart,

    [string]$PublishSourceDir = "",

    [string]$BackupRoot = "C:\inetpub\wwwroot\_backups",

    [ValidateRange(1, 50)]
    [int]$MaxBackups = 5,

    [string]$RollbackBackupPath = "",

    [switch]$SkipBackup,

    [switch]$DryRun,

    [string]$ReleaseVersion = "",

    [string]$CommitSha = ""
)

$ErrorActionPreference = "Stop"
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

$projectDir = $PSScriptRoot
$dotnetExe = "C:\Program Files\dotnet\dotnet.exe"
$lockRoot = "C:\ProgramData\SwitchFiber-CICD\locks"

if ($Environment -eq "Staging") {
    $publishDir = "C:\inetpub\wwwroot\SwitchReadApiStaging"
    $appPoolName = "SwitchReadApiStagingPool"
    $loopbackHealthUrl = "http://127.0.0.1:8092/health/db"
    $publicHealthUrl = "https://staging-api.switchfiber.ph/api/v2/health/db"
    $expectedDb = "SWITCH_Staging"
    $backupPrefix = "SwitchReadApiStaging_"
} else {
    $publishDir = "C:\inetpub\wwwroot\SwitchReadApi"
    $appPoolName = "SwitchReadApiPool"
    $loopbackHealthUrl = "http://127.0.0.1:8091/health/db"
    $publicHealthUrl = "https://api.switchfiber.ph/api/v2/health/db"
    $expectedDb = "SWITCH_Prod"
    $backupPrefix = "SwitchReadApi_"
}

function Assert-Administrator {
    $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw "Administrator privileges are required to manage IIS AppPools and deploy to $publishDir."
    }
}

function Invoke-RobocopySync {
    param(
        [Parameter(Mandatory = $true)][string]$Source,
        [Parameter(Mandatory = $true)][string]$Destination,
        [string[]]$ExcludeDirs = @(),
        [string[]]$ExcludeFiles = @()
    )

    if (-not (Test-Path $Destination)) {
        New-Item -ItemType Directory -Path $Destination -Force | Out-Null
    }

    $args = @($Source, $Destination, "/E", "/R:5", "/W:2", "/NP", "/NFL", "/NDL")
    if ($ExcludeDirs.Count -gt 0) {
        $args += "/XD"
        $args += $ExcludeDirs
    }
    if ($ExcludeFiles.Count -gt 0) {
        $args += "/XF"
        $args += $ExcludeFiles
    }

    & robocopy @args | Out-Null
    $rc = $LASTEXITCODE
    $global:LASTEXITCODE = 0
    if ($rc -ge 8) {
        throw "robocopy failed from '$Source' to '$Destination' with exit code $rc."
    }
}

function Remove-ForbiddenStageItems {
    param([Parameter(Mandatory = $true)][string]$StageDir)

    $logsDir = Join-Path $StageDir "Logs"
    if (Test-Path $logsDir) {
        Remove-Item -Path $logsDir -Recurse -Force
    }

    $forbiddenFiles = @(
        "appsettings.Staging.json",
        "appsettings.Production.json",
        "appsettings.Development.json",
        "web.config",
        "app_offline.htm"
    )
    foreach ($fileName in $forbiddenFiles) {
        Get-ChildItem -Path $StageDir -Filter $fileName -File -Recurse -Force -ErrorAction SilentlyContinue | ForEach-Object {
            Remove-Item -Path $_.FullName -Force
        }
    }

    foreach ($fileName in $forbiddenFiles) {
        $remaining = Get-ChildItem -Path $StageDir -Filter $fileName -File -Recurse -Force -ErrorAction SilentlyContinue
        if ($remaining) {
            throw "Forbidden host-owned file remained in stage after cleanup: $($remaining[0].FullName)"
        }
    }
    if (Test-Path $logsDir) {
        throw "Forbidden directory 'Logs' remained in stage after cleanup."
    }
}

function Get-PreservedHashes {
    param([Parameter(Mandatory = $true)][string[]]$Paths)

    $hashes = @{}
    foreach ($p in $Paths) {
        if (-not (Test-Path $p)) {
            throw "Required host-owned file is missing: $p"
        }
        $hashes[$p] = (Get-FileHash -Path $p -Algorithm SHA256).Hash
    }
    return $hashes
}

function Assert-PreservedHashesUnchanged {
    param([Parameter(Mandatory = $true)][hashtable]$Baseline)

    foreach ($p in $Baseline.Keys) {
        if (-not (Test-Path $p)) {
            throw "Preserved file disappeared during deployment: $p"
        }
        $current = (Get-FileHash -Path $p -Algorithm SHA256).Hash
        if ($current -ne $Baseline[$p]) {
            throw "Preserved file hash changed unexpectedly: $p"
        }
    }
}

function Stop-TargetAppPoolAndWait {
    param(
        [Parameter(Mandatory = $true)][string]$PoolName,
        [Parameter(Mandatory = $true)][string]$DllPath
    )

    $state = (Get-WebAppPoolState -Name $PoolName).Value
    if ($state -ne "Stopped") {
        Write-Host "Stopping IIS AppPool $PoolName..."
        Stop-WebAppPool -Name $PoolName
        $stopped = $false
        for ($i = 0; $i -lt 60; $i++) {
            Start-Sleep -Milliseconds 500
            if ((Get-WebAppPoolState -Name $PoolName).Value -eq "Stopped") {
                $stopped = $true
                break
            }
        }
        if (-not $stopped) {
            throw "Timed out waiting 30s for IIS AppPool '$PoolName' to stop."
        }
    }

    if (Test-Path $DllPath) {
        $unlocked = $false
        for ($i = 0; $i -lt 40; $i++) {
            try {
                $fs = [System.IO.File]::Open($DllPath, [System.IO.FileMode]::Open, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)
                $fs.Dispose()
                $unlocked = $true
                break
            } catch {
                Start-Sleep -Milliseconds 500
            }
        }
        if (-not $unlocked) {
            throw "Timed out waiting 20s for file lock release on '$DllPath'."
        }
    }
}

function Write-AppOffline {
    param([Parameter(Mandatory = $true)][string]$TargetDirectory)

    $offlinePath = Join-Path $TargetDirectory "app_offline.htm"
    $html = "<!DOCTYPE html><html><head><title>Updating</title></head><body>SwitchReadApi deployment in progress.</body></html>"
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText($offlinePath, $html, $utf8NoBom)
    return $offlinePath
}

function Test-ReadApiHealth {
    param(
        [Parameter(Mandatory = $true)][string]$LoopbackUrl,
        [Parameter(Mandatory = $true)][string]$PublicUrl,
        [Parameter(Mandatory = $true)][string]$ExpectedDatabase,
        [int]$Attempts = 12,
        [int]$DelaySeconds = 5
    )

    $lastError = ""
    for ($attempt = 1; $attempt -le $Attempts; $attempt++) {
        try {
            $respLocal = Invoke-WebRequest -Uri $LoopbackUrl -UseBasicParsing -TimeoutSec 15
            if ($respLocal.StatusCode -ne 200) {
                throw "Loopback health returned HTTP $($respLocal.StatusCode)"
            }
            $localJson = $respLocal.Content | ConvertFrom-Json
            if ($localJson.status -ne "healthy" -or $localJson.database -ne $ExpectedDatabase) {
                throw "Unexpected loopback payload: $($respLocal.Content)"
            }

            $respPublic = Invoke-WebRequest -Uri $PublicUrl -UseBasicParsing -TimeoutSec 15
            if ($respPublic.StatusCode -ne 200) {
                throw "Public health returned HTTP $($respPublic.StatusCode)"
            }
            $publicJson = $respPublic.Content | ConvertFrom-Json
            if ($publicJson.status -ne "healthy" -or $publicJson.database -ne $ExpectedDatabase -or $publicJson.apiVersion -ne "v2") {
                throw "Unexpected public v2 payload: $($respPublic.Content)"
            }

            Write-Host "Health checks passed on attempt ${attempt}: loopback ($LoopbackUrl) & public ($PublicUrl) -> healthy ($ExpectedDatabase, v2)"
            return
        } catch {
            $lastError = $_.Exception.Message
        }

        if ($attempt -lt $Attempts) {
            Start-Sleep -Seconds $DelaySeconds
        }
    }

    throw "Health verification failed after $Attempts attempts. Last error: $lastError"
}

function Prune-TimestampedBackups {
    param(
        [Parameter(Mandatory = $true)][string]$Root,
        [Parameter(Mandatory = $true)][string]$Prefix,
        [Parameter(Mandatory = $true)][int]$KeepCount
    )

    $pattern = "^" + [regex]::Escape($Prefix) + "\d{8}_\d{6}$"
    $backups = Get-ChildItem -Path $Root -Directory -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -match $pattern } |
        Sort-Object Name -Descending

    if ($backups.Count -gt $KeepCount) {
        $backups | Select-Object -Skip $KeepCount | ForEach-Object {
            Write-Host "Pruning old backup: $($_.FullName)"
            Remove-Item -Path $_.FullName -Recurse -Force
        }
    }
}

Assert-Administrator

if (-not (Test-Path $dotnetExe)) {
    throw "dotnet CLI not found at '$dotnetExe'."
}
if (-not (Test-Path $publishDir)) {
    New-Item -ItemType Directory -Path $publishDir -Force | Out-Null
}

Import-Module WebAdministration -ErrorAction Stop
$poolExists = Test-Path "IIS:\AppPools\$appPoolName"
if (-not $poolExists) {
    throw "IIS AppPool '$appPoolName' does not exist."
}

$appSettingsEnvPath = Join-Path $publishDir "appsettings.$Environment.json"
$webConfigPath = Join-Path $publishDir "web.config"
$preservedPaths = @($appSettingsEnvPath)
$webConfigExisted = Test-Path $webConfigPath
if ($webConfigExisted) {
    $webConfigRaw = Get-Content -Path $webConfigPath -Raw
    if ($webConfigRaw -notmatch ("name=[`"']ASPNETCORE_ENVIRONMENT[`"']\s+value=[`"']" + [regex]::Escape($Environment) + "[`"']")) {
        throw "Safety check failed: '$webConfigPath' does not declare ASPNETCORE_ENVIRONMENT=$Environment."
    }
    $preservedPaths += $webConfigPath
}
$preservedHashes = Get-PreservedHashes -Paths $preservedPaths

if (-not (Test-Path $lockRoot)) {
    New-Item -ItemType Directory -Path $lockRoot -Force | Out-Null
}
$lockPath = Join-Path $lockRoot "SwitchReadApi_$Environment.lock"
$lockStream = $null
$stageDir = Join-Path $env:TEMP ("switchreadapi_stage_" + [Guid]::NewGuid().ToString("N"))
$appOfflinePath = Join-Path $publishDir "app_offline.htm"
$isRollback = -not [string]::IsNullOrWhiteSpace($RollbackBackupPath)

try {
    try {
        $lockStream = [System.IO.File]::Open($lockPath, [System.IO.FileMode]::OpenOrCreate, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)
    } catch {
        throw "Another SwitchReadApi $Environment deployment is currently running (lock: $lockPath)."
    }

    New-Item -ItemType Directory -Path $stageDir -Force | Out-Null

    if ($isRollback) {
        if (-not (Test-Path $RollbackBackupPath)) {
            throw "Rollback backup path does not exist: $RollbackBackupPath"
        }
        if (-not (Test-Path (Join-Path $RollbackBackupPath "SwitchReadApi.dll"))) {
            throw "Rollback backup path does not contain SwitchReadApi.dll: $RollbackBackupPath"
        }
        Write-Host "Staging rollback binaries from $RollbackBackupPath ..."
        Invoke-RobocopySync -Source $RollbackBackupPath -Destination $stageDir -ExcludeDirs @("Logs") -ExcludeFiles @("appsettings.Staging.json", "appsettings.Production.json", "appsettings.Development.json", "web.config", "app_offline.htm")
    } else {
        if ([string]::IsNullOrWhiteSpace($PublishSourceDir)) {
            Write-Host "Publishing SwitchReadApi ($Environment) to temp stage $stageDir..."
            & $dotnetExe publish "$projectDir\SwitchReadApi.csproj" -c Release -o $stageDir --no-self-contained
            if ($LASTEXITCODE -ne 0) {
                throw "dotnet publish failed with exit code $LASTEXITCODE"
            }
        } else {
            if (-not (Test-Path $PublishSourceDir)) {
                throw "PublishSourceDir does not exist: $PublishSourceDir"
            }
            Write-Host "Copying pre-published output from $PublishSourceDir to $stageDir..."
            Invoke-RobocopySync -Source $PublishSourceDir -Destination $stageDir
        }
    }

    Remove-ForbiddenStageItems -StageDir $stageDir
    if (-not (Test-Path (Join-Path $stageDir "SwitchReadApi.dll"))) {
        throw "Staged output missing SwitchReadApi.dll in $stageDir"
    }

    $stagedFiles = Get-ChildItem -Path $stageDir -File -Recurse
    if ($DryRun) {
        $poolState = (Get-WebAppPoolState -Name $appPoolName).Value
        Write-Host "=== DRY RUN SUMMARY (API v2 / $Environment) ==="
        Write-Host "Target Directory : $publishDir"
        Write-Host "IIS AppPool      : $appPoolName (State: $poolState)"
        Write-Host "Mode             : $(if ($isRollback) { "Rollback from $RollbackBackupPath" } else { 'Build & Publish' })"
        Write-Host "Staged File Count: $($stagedFiles.Count) (env secrets & web.config verified absent)"
        foreach ($k in ($preservedHashes.Keys | Sort-Object)) {
            Write-Host "Preserved Hash   : $k -> $($preservedHashes[$k])"
        }
        Test-ReadApiHealth -LoopbackUrl $loopbackHealthUrl -PublicUrl $publicHealthUrl -ExpectedDatabase $expectedDb -Attempts 2 -DelaySeconds 2
        Write-Host "DryRun completed cleanly with zero IIS downtime."
        return
    }

    $backupPath = ""
    if (-not $SkipBackup -and -not $isRollback) {
        if (-not (Test-Path $BackupRoot)) {
            New-Item -ItemType Directory -Path $BackupRoot -Force | Out-Null
        }
        $stamp = (Get-Date).ToString("yyyyMMdd_HHmmss")
        $backupPath = Join-Path $BackupRoot ($backupPrefix + $stamp)
        Write-Host "Creating backup at $backupPath ..."
        Invoke-RobocopySync -Source $publishDir -Destination $backupPath -ExcludeDirs @("Logs")
        Prune-TimestampedBackups -Root $BackupRoot -Prefix $backupPrefix -KeepCount $MaxBackups
    }

    try {
        if (-not $SkipAppPoolRestart) {
            Write-AppOffline -TargetDirectory $publishDir | Out-Null
            Stop-TargetAppPoolAndWait -PoolName $appPoolName -DllPath (Join-Path $publishDir "SwitchReadApi.dll")
        }

        Write-Host "Syncing staged files into $publishDir ..."
        Invoke-RobocopySync -Source $stageDir -Destination $publishDir `
            -ExcludeDirs @("Logs") `
            -ExcludeFiles @("appsettings.Staging.json", "appsettings.Production.json", "appsettings.Development.json", "web.config", "app_offline.htm")

        Assert-PreservedHashesUnchanged -Baseline $preservedHashes

        if (-not $webConfigExisted) {
            $canonicalWebConfig = @"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <location path="." inheritInChildApplications="false">
    <system.webServer>
      <httpProtocol>
        <customHeaders>
          <remove name="X-Powered-By" />
        </customHeaders>
      </httpProtocol>
      <handlers>
        <remove name="OPTIONSVerbHandler" />
        <add name="aspNetCore" path="*" verb="*" modules="AspNetCoreModuleV2" resourceType="Unspecified" />
      </handlers>
      <aspNetCore processPath="dotnet" arguments=".\SwitchReadApi.dll" stdoutLogEnabled="false" stdoutLogFile=".\Logs\stdout" hostingModel="inprocess" requestTimeout="00:02:00">
        <environmentVariables>
          <environmentVariable name="ASPNETCORE_ENVIRONMENT" value="$Environment" />
        </environmentVariables>
      </aspNetCore>
    </system.webServer>
  </location>
</configuration>
"@
            $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
            [System.IO.File]::WriteAllText($webConfigPath, $canonicalWebConfig, $utf8NoBom)
        }

        if ([string]::IsNullOrWhiteSpace($CommitSha) -and (Get-Command git -ErrorAction SilentlyContinue)) {
            try {
                $CommitSha = (& git -C $projectDir rev-parse --short HEAD 2>$null)
                $global:LASTEXITCODE = 0
            } catch {
                $CommitSha = ""
            }
        }
        if ([string]::IsNullOrWhiteSpace($ReleaseVersion)) {
            $ReleaseVersion = "local-" + (Get-Date).ToString("yyyyMMddHHmmss")
        }

        $releaseInfo = [ordered]@{
            service = "SwitchReadApi"
            environment = $Environment
            releaseVersion = $ReleaseVersion
            commitSha = $CommitSha
            deployedAtUtc = (Get-Date).ToUniversalTime().ToString("o")
            backupPath = $backupPath
            machineName = $env:COMPUTERNAME
            isRollback = $isRollback
        }
        $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
        [System.IO.File]::WriteAllText((Join-Path $publishDir "release-info.json"), ($releaseInfo | ConvertTo-Json -Depth 4), $utf8NoBom)

        if (Test-Path $appOfflinePath) {
            Remove-Item -Path $appOfflinePath -Force
        }

        if (-not $SkipAppPoolRestart) {
            Write-Host "Starting IIS AppPool $appPoolName..."
            Start-WebAppPool -Name $appPoolName
            Test-ReadApiHealth -LoopbackUrl $loopbackHealthUrl -PublicUrl $publicHealthUrl -ExpectedDatabase $expectedDb -Attempts 12 -DelaySeconds 5
        }
        Write-Host "SwitchReadApi ($Environment) publish complete."
    } catch {
        $deployErr = $_
        Write-Warning "Publish failed: $($deployErr.Exception.Message)"

        if (-not $isRollback -and -not $SkipAppPoolRestart -and -not [string]::IsNullOrWhiteSpace($backupPath) -and (Test-Path (Join-Path $backupPath "SwitchReadApi.dll"))) {
            Write-Warning "Initiating automatic rollback from $backupPath ..."
            Write-AppOffline -TargetDirectory $publishDir | Out-Null
            Stop-TargetAppPoolAndWait -PoolName $appPoolName -DllPath (Join-Path $publishDir "SwitchReadApi.dll")
            Invoke-RobocopySync -Source $backupPath -Destination $publishDir `
                -ExcludeDirs @("Logs") `
                -ExcludeFiles @("appsettings.Staging.json", "appsettings.Production.json", "appsettings.Development.json", "web.config", "app_offline.htm")
            Assert-PreservedHashesUnchanged -Baseline $preservedHashes
            if (Test-Path $appOfflinePath) {
                Remove-Item -Path $appOfflinePath -Force
            }
            Start-WebAppPool -Name $appPoolName
            Test-ReadApiHealth -LoopbackUrl $loopbackHealthUrl -PublicUrl $publicHealthUrl -ExpectedDatabase $expectedDb -Attempts 12 -DelaySeconds 5
            Write-Warning "Automatic rollback succeeded; service restored to pre-deploy state."
        }
        throw $deployErr
    }
} finally {
    if ((Get-WebAppPoolState -Name $appPoolName -ErrorAction SilentlyContinue).Value -eq "Started" -and (Test-Path $appOfflinePath)) {
        Remove-Item -Path $appOfflinePath -Force -ErrorAction SilentlyContinue
    }
    if (Test-Path $stageDir) {
        Remove-Item -Path $stageDir -Recurse -Force -ErrorAction SilentlyContinue
    }
    if ($lockStream) {
        $lockStream.Dispose()
    }
    if (Test-Path $lockPath) {
        Remove-Item -Path $lockPath -Force -ErrorAction SilentlyContinue
    }
}
