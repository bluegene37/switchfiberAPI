param(
    [Parameter(Mandatory = $true)]
    [ValidateSet("Staging", "Production")]
    [string]$Environment,

    [switch]$SkipAppPoolRestart
)

$ErrorActionPreference = "Stop"
$projectDir = $PSScriptRoot
$dotnetExe = "C:\Program Files\dotnet\dotnet.exe"

if ($Environment -eq "Staging") {
    $publishDir = "C:\inetpub\wwwroot\SwitchReadApiStaging"
    $appPoolName = "SwitchReadApiStagingPool"
    $healthUrl = "http://127.0.0.1:8092/health/db"
} else {
    $publishDir = "C:\inetpub\wwwroot\SwitchReadApi"
    $appPoolName = "SwitchReadApiPool"
    $healthUrl = "http://127.0.0.1:8091/health/db"
}

if (-not (Test-Path $publishDir)) {
    New-Item -ItemType Directory -Path $publishDir -Force | Out-Null
}

Import-Module WebAdministration -ErrorAction SilentlyContinue
$poolExists = Test-Path "IIS:\AppPools\$appPoolName"

if (-not $SkipAppPoolRestart -and $poolExists) {
    $state = (Get-WebAppPoolState -Name $appPoolName).Value
    if ($state -ne "Stopped") {
        Write-Host "Stopping IIS AppPool $appPoolName..."
        Stop-WebAppPool -Name $appPoolName
        for ($i = 0; $i -lt 20; $i++) {
            Start-Sleep -Milliseconds 500
            if ((Get-WebAppPoolState -Name $appPoolName).Value -eq "Stopped") { break }
        }
    }
}

Write-Host "Publishing SwitchReadApi ($Environment) to $publishDir..."
& $dotnetExe publish "$projectDir\SwitchReadApi.csproj" -c Release -o $publishDir --no-self-contained
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

$webConfig = @"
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
Set-Content -Path "$publishDir\web.config" -Value $webConfig -Encoding UTF8

if (-not $SkipAppPoolRestart -and $poolExists) {
    Write-Host "Starting IIS AppPool $appPoolName..."
    Start-WebAppPool -Name $appPoolName
    Start-Sleep -Seconds 2
    try {
        $resp = Invoke-WebRequest -Uri $healthUrl -UseBasicParsing -TimeoutSec 15
        Write-Host "Health check ($healthUrl): HTTP $($resp.StatusCode) -> $($resp.Content)"
    } catch {
        Write-Warning "Health check failed: $($_.Exception.Message)"
    }
}

Write-Host "Publish complete."
