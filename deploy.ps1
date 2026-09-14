#!/usr/bin/env pwsh
#Requires -Version 7
<#
.SYNOPSIS
    Publishes TankController and deploys it as a systemd service on Raspberry Pi.

.PARAMETER PiHost
    Hostname or IP address of the Raspberry Pi (default: tank-controller).

.PARAMETER PiUser
    SSH username on the Pi (e.g. pi). Must match User= in tank-controller.service.

.PARAMETER PiPass
    SSH password. Prefer passing this at runtime rather than storing in source.

.PARAMETER Runtime
    .NET RID. Use linux-arm64 for RPi 4/5 (64-bit OS) or linux-arm for 32-bit OS.

.EXAMPLE
    .\deploy.ps1
    .\deploy.ps1 -PiHost 192.168.1.50 -Runtime linux-arm
#>
[CmdletBinding()]
param(
    [string]$PiHost      = 'tank-controller',
    [string]$PiUser      = '',
    [string]$PiPass      = '',
    [string]$Runtime     = 'linux-arm64',
    [string]$ServiceName = 'tank-controller',
    [string]$DeployDir   = "/home/pi/tank-controller"
)

$ErrorActionPreference = 'Stop'
$ScriptDir = $PSScriptRoot

# ── 1. Ensure Posh-SSH ────────────────────────────────────────────────────────
if (-not (Get-Module -ListAvailable Posh-SSH)) {
    Write-Host '→ Installing Posh-SSH…' -ForegroundColor Yellow
    Install-Module Posh-SSH -Scope CurrentUser -Force
}
Import-Module Posh-SSH -Force

# ── 2. Publish ────────────────────────────────────────────────────────────────
# The publish output folder is named 'tank-controller' so SCP creates the right
# remote directory: /home/pi/tank-controller/
$PublishDir = Join-Path $ScriptDir 'publish' 'tank-controller'

Write-Host "→ Publishing for $Runtime…" -ForegroundColor Cyan
dotnet publish (Join-Path $ScriptDir 'TankController.csproj') `
    -c Release `
    -r $Runtime `
    --self-contained true `
    -o $PublishDir

if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed (exit $LASTEXITCODE)" }

# ── 3. Open SSH session ───────────────────────────────────────────────────────
$secPass    = ConvertTo-SecureString $PiPass -AsPlainText -Force
$credential = [pscredential]::new($PiUser, $secPass)

Write-Host "→ Connecting to $PiUser@$PiHost…" -ForegroundColor Cyan
$session = New-SSHSession -ComputerName $PiHost -Credential $credential -AcceptKey -Force

# Helper: run a command on the Pi, optionally with sudo (password piped via stdin)
function Invoke-Pi ([string]$Command, [switch]$Sudo, [int]$TimeOut = 60) {
    $cmd = $Sudo ? "echo '$PiPass' | sudo -S bash -c '$Command'" : $Command
    $r   = Invoke-SSHCommand -SSHSession $session -Command $cmd -TimeOut $TimeOut
    if ($r.ExitStatus -ne 0) {
        Write-Warning "  [exit $($r.ExitStatus)] $($r.Error)"
    }
    if ($r.Output) { Write-Verbose ($r.Output -join "`n") }
    return $r
}

try {
    # ── 4. Prepare target directory ──────────────────────────────────────────
    Write-Host '→ Preparing target directory…' -ForegroundColor Cyan

    # MQTT broker for status and threshold changes, anonymous on the LAN (see README). Installed before the service
    # stops, so heater control keeps running during a slow apt install.
    Write-Host '→ Ensuring Mosquitto MQTT broker…' -ForegroundColor Cyan
    Invoke-Pi 'command -v mosquitto >/dev/null || (apt-get update && DEBIAN_FRONTEND=noninteractive apt-get -o DPkg::Lock::Timeout=120 install -y mosquitto mosquitto-clients)' -Sudo -TimeOut 600
    Invoke-Pi 'printf "listener 1883\nallow_anonymous true\n" > /etc/mosquitto/conf.d/tank-controller.conf' -Sudo
    Invoke-Pi 'systemctl enable mosquitto && systemctl restart mosquitto' -Sudo

    # Stop any running instance (ignore failure if not yet installed)
    Invoke-Pi "systemctl stop $ServiceName 2>/dev/null; true" -Sudo

    # Create deploy dir and ensure gpio group membership for interactive use
    Invoke-Pi "mkdir -p $DeployDir && chown $PiUser`:$PiUser $DeployDir" -Sudo
    Invoke-Pi "usermod -aG gpio $PiUser" -Sudo

    # Thresholds may have been changed over MQTT; carry the Pi's values into a fresh copy of appsettings.json, so values
    # merged by an earlier deploy (possibly to another Pi) never leak into this one
    $remoteSettings = (Invoke-Pi "cat $DeployDir/appsettings.json 2>/dev/null || true").Output -join "`n"
    $settingsPath = Join-Path $PublishDir 'appsettings.json'
    Copy-Item (Join-Path $ScriptDir 'appsettings.json') $settingsPath -Force
    $settings = [System.IO.File]::ReadAllText($settingsPath)
    foreach ($name in 'TempThresholdDegF', 'TempThresholdOffDegF') {
        $pattern = [regex]('("' + $name + '"\s*:\s*)(-?\d+(?:\.\d+)?(?:[eE][+-]?\d+)?)')
        $remote = $pattern.Match($remoteSettings)
        if ($remote.Success) {
            $settings = $pattern.Replace($settings, '${1}' + $remote.Groups[2].Value, 1)
            Write-Host "  Keeping $name = $($remote.Groups[2].Value) from the Pi"
        }
    }
    [System.IO.File]::WriteAllText($settingsPath, $settings)

    # ── 5. Upload application ─────────────────────────────────────────────────
    Write-Host '→ Uploading application files…' -ForegroundColor Cyan

    # Set-SCPItem uploads the tank-controller folder into /home/$PiUser/, producing
    # the correct path: /home/pi/tank-controller/
    Set-SCPItem -ComputerName $PiHost -Credential $credential -AcceptKey `
        -Path $PublishDir `
        -Destination "/home/$PiUser"

    # ── 6. Set executable bit ─────────────────────────────────────────────────
    Invoke-Pi "chmod +x $DeployDir/TankController"

    # ── 7. Install systemd unit ───────────────────────────────────────────────
    Write-Host '→ Installing systemd unit…' -ForegroundColor Cyan

    # Upload unit file to /tmp first (no elevated privileges needed), then move
    Set-SCPItem -ComputerName $PiHost -Credential $credential -AcceptKey `
        -Path (Join-Path $ScriptDir 'tank-controller.service') `
        -Destination '/tmp'

    Invoke-Pi "mv /tmp/$ServiceName.service /etc/systemd/system/$ServiceName.service" -Sudo
    Invoke-Pi 'systemctl daemon-reload' -Sudo

    # ── 8. Enable and start ───────────────────────────────────────────────────
    Write-Host '→ Enabling and starting service…' -ForegroundColor Cyan
    Invoke-Pi "systemctl enable $ServiceName"  -Sudo
    Invoke-Pi "systemctl start  $ServiceName"  -Sudo

    # ── 9. Show status ────────────────────────────────────────────────────────
    Start-Sleep -Seconds 2
    $status = Invoke-Pi "systemctl status $ServiceName --no-pager"
    Write-Host ($status.Output -join "`n")

    Write-Host "`n✔ Deployment complete!" -ForegroundColor Green
    Write-Host "  Watch logs : ssh $PiUser@$PiHost 'journalctl -u $ServiceName -f'"
    Write-Host "  Stop       : ssh $PiUser@$PiHost 'sudo systemctl stop $ServiceName'"
    Write-Host "  Restart    : ssh $PiUser@$PiHost 'sudo systemctl restart $ServiceName'"
}
finally {
    Remove-SSHSession -SessionId $session.SessionId | Out-Null
}
