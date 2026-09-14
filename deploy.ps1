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

.PARAMETER ResetThresholds
    Deploy the thresholds in the repo's appsettings.json instead of keeping the ones on the Pi, which may have been
    changed over MQTT.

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
    [string]$DeployDir   = "/home/pi/tank-controller",
    [switch]$ResetThresholds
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

# Start from a fresh copy of appsettings.json, so thresholds merged by an earlier deploy (possibly to another Pi)
# never leak into this one
$settingsPath = Join-Path $PublishDir 'appsettings.json'
Copy-Item (Join-Path $ScriptDir 'appsettings.json') $settingsPath -Force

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

$serviceStopped = $false
try {
    # ── 4. MQTT broker ────────────────────────────────────────────────────────
    # Mosquitto for status and threshold changes, anonymous on the LAN (see README). Set up before the service stops,
    # so heater control keeps running during a slow apt install and a failure here can safely end the deploy.
    Write-Host '→ Ensuring Mosquitto MQTT broker…' -ForegroundColor Cyan
    # apt-get update fails immediately while apt-daily holds the package lists lock, so it's retried
    $install = Invoke-Pi 'command -v mosquitto >/dev/null || { for attempt in 1 2 3 4 5 6; do apt-get update && break; sleep 20; done; DEBIAN_FRONTEND=noninteractive apt-get -o DPkg::Lock::Timeout=300 install -y mosquitto mosquitto-clients; }' -Sudo -TimeOut 900
    if ($install.ExitStatus -ne 0) { throw "Could not install Mosquitto; $ServiceName was not stopped" }

    # Restart the broker only when its config changes, so a deploy doesn't drop the app's connection before it can
    # publish its final status
    $broker = Invoke-Pi 'conf=/etc/mosquitto/conf.d/tank-controller.conf; wanted="listener 1883\nallow_anonymous true\n"; if ! cmp -s <(printf "$wanted") "$conf"; then printf "$wanted" > "$conf" && systemctl restart mosquitto; fi && systemctl enable --now mosquitto' -Sudo
    if ($broker.ExitStatus -ne 0) { throw "Could not configure Mosquitto; $ServiceName was not stopped" }

    # ── 5. Prepare target directory ──────────────────────────────────────────
    Write-Host '→ Preparing target directory…' -ForegroundColor Cyan

    # Stop any running instance (ignore failure if not yet installed). Heater control is off from here until the
    # service starts again, so a failure below restarts the installed version (see catch).
    Invoke-Pi "systemctl stop $ServiceName 2>/dev/null; true" -Sudo
    $serviceStopped = $true

    # Create deploy dir and ensure gpio group membership for interactive use
    Invoke-Pi "mkdir -p $DeployDir && chown $PiUser`:$PiUser $DeployDir" -Sudo
    Invoke-Pi "usermod -aG gpio $PiUser" -Sudo

    # Thresholds may have been changed over MQTT, so the Pi's values replace the repo's unless -ResetThresholds is
    # given. They're read after the stop so no later MQTT edit is missed, and a pair with off below on isn't kept.
    if ($ResetThresholds) {
        Write-Host '  Using thresholds from the repo (-ResetThresholds)'
    }
    else {
        $remoteSettings = (Invoke-Pi "cat $DeployDir/appsettings.json 2>/dev/null || true").Output -join "`n"
        $patterns = @{}
        $remoteValues = @{}
        foreach ($name in 'TempThresholdDegF', 'TempThresholdOffDegF') {
            $patterns[$name] = [regex]('("' + $name + '"\s*:\s*)(-?\d+(?:\.\d+)?(?:[eE][+-]?\d+)?)')
            $match = $patterns[$name].Match($remoteSettings)
            if ($match.Success) { $remoteValues[$name] = $match.Groups[2].Value }
        }

        if ($remoteValues.Count -eq 2 -and [double]$remoteValues['TempThresholdOffDegF'] -ge [double]$remoteValues['TempThresholdDegF']) {
            $settings = [System.IO.File]::ReadAllText($settingsPath)
            foreach ($name in 'TempThresholdDegF', 'TempThresholdOffDegF') {
                $settings = $patterns[$name].Replace($settings, '${1}' + $remoteValues[$name], 1)
                Write-Host "  Keeping $name = $($remoteValues[$name]) from the Pi"
            }
            [System.IO.File]::WriteAllText($settingsPath, $settings)
        }
        elseif ($remoteValues.Count -gt 0) {
            Write-Warning "  Not keeping the Pi's thresholds (on $($remoteValues['TempThresholdDegF']), off $($remoteValues['TempThresholdOffDegF'])): incomplete, or off is below on. Using the repo's values."
        }
    }

    # ── 6. Upload application ─────────────────────────────────────────────────
    Write-Host '→ Uploading application files…' -ForegroundColor Cyan

    # Set-SCPItem uploads the tank-controller folder into /home/$PiUser/, producing
    # the correct path: /home/pi/tank-controller/
    Set-SCPItem -ComputerName $PiHost -Credential $credential -AcceptKey `
        -Path $PublishDir `
        -Destination "/home/$PiUser"

    # ── 7. Set executable bit ─────────────────────────────────────────────────
    Invoke-Pi "chmod +x $DeployDir/TankController"

    # ── 8. Install systemd unit ───────────────────────────────────────────────
    Write-Host '→ Installing systemd unit…' -ForegroundColor Cyan

    # Upload unit file to /tmp first (no elevated privileges needed), then install it owned by root
    Set-SCPItem -ComputerName $PiHost -Credential $credential -AcceptKey `
        -Path (Join-Path $ScriptDir 'tank-controller.service') `
        -Destination '/tmp'

    Invoke-Pi "install -o root -g root -m 0644 /tmp/$ServiceName.service /etc/systemd/system/$ServiceName.service" -Sudo
    Invoke-Pi 'systemctl daemon-reload' -Sudo

    # ── 9. Enable and start ───────────────────────────────────────────────────
    Write-Host '→ Enabling and starting service…' -ForegroundColor Cyan
    Invoke-Pi "systemctl enable $ServiceName"  -Sudo
    Invoke-Pi "systemctl start  $ServiceName"  -Sudo

    # ── 10. Show status ───────────────────────────────────────────────────────
    Start-Sleep -Seconds 2
    $status = Invoke-Pi "systemctl status $ServiceName --no-pager"
    Write-Host ($status.Output -join "`n")

    Write-Host "`n✔ Deployment complete!" -ForegroundColor Green
    Write-Host "  Watch logs : ssh $PiUser@$PiHost 'journalctl -u $ServiceName -f'"
    Write-Host "  Stop       : ssh $PiUser@$PiHost 'sudo systemctl stop $ServiceName'"
    Write-Host "  Restart    : ssh $PiUser@$PiHost 'sudo systemctl restart $ServiceName'"
}
catch {
    # Don't leave the heater without control: start whatever version is installed again
    if ($serviceStopped) {
        Write-Warning "Deployment failed after stopping $ServiceName; starting it again"
        try { Invoke-Pi "systemctl start $ServiceName" -Sudo | Out-Null }
        catch { Write-Warning "Could not start ${ServiceName}: $_" }
    }
    throw
}
finally {
    Remove-SSHSession -SessionId $session.SessionId | Out-Null
}
