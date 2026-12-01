#Requires -Version 5.1
<#
.SYNOPSIS
    Disables (or restores) the Windows services behind Windows.Gaming.Input, so the Windows shell
    stops moving the focus around / navigating Explorer with a gamepad.

.DESCRIPTION
    Windows 11 24H2 and newer serve Windows.Gaming.Input through the GameInput service. That is also
    the path the shell uses to drive Explorer with a pad, which most people find annoying.

    Disabling the service leaves these working:
      * XInput                     (Xbox pads, and PlayStation pads virtualised by DS4Windows/Steam)
      * DirectInput / joy.cpl      (a bare DualSense or DS4)
    That combination is enough for CommandCenter-style launchers, which read pads with XInput and
    winmm instead of Windows.Gaming.Input.

    Every change is recorded in %ProgramData%\GameInputToggle\backup.json, and -Action Enable restores
    the ORIGINAL start type per service, so nothing has to be remembered by hand.

.PARAMETER Action
    Disable  - record the current start types, stop the services and set them to Disabled.
    Enable   - restore the recorded start types and start the services again.
    Status   - show the current state of every target service (default, needs no admin rights).

.PARAMETER IncludeXboxGip
    Also touch XboxGipSvc (Xbox Accessory Management Service, the GIP driver service).
    WARNING: this is the aggressive variant - it can break Xbox controller input in games too.
    Only use it if the shell keeps reacting to the pad with GameInputSvc alone disabled.

.PARAMETER FallbackStartType
    Start type used when no backup exists yet and a service was already Disabled by hand
    (or by another tool). Manual is the safe default.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\GameInputServices.ps1 -Action Status

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\GameInputServices.ps1 -Action Disable

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\GameInputServices.ps1 -Action Enable
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [ValidateSet('Disable', 'Enable', 'Status')]
    [string]$Action = 'Status',

    [switch]$IncludeXboxGip,

    [ValidateSet('Automatic', 'Manual')]
    [string]$FallbackStartType = 'Manual'
)

$ErrorActionPreference = 'Stop'

# Services that carry the Windows.Gaming.Input stack. Name / what it is / why it matters.
$targets = @(
    [pscustomobject]@{
        Name        = 'GameInputSvc'
        Description = 'GameInput service - backs Windows.Gaming.Input on Win11 24H2+ (the shell gamepad navigation)'
        Optional    = $false
    }
)

if ($IncludeXboxGip) {
    $targets += [pscustomobject]@{
        Name        = 'XboxGipSvc'
        Description = 'Xbox Accessory Management Service (GIP) - Xbox pad driver service; can affect games'
        Optional    = $true
    }
}

$stateDir  = Join-Path $env:ProgramData 'GameInputToggle'
$stateFile = Join-Path $stateDir 'backup.json'
$logFile   = Join-Path $stateDir 'actions.log'

function Test-Administrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Write-Log {
    param([string]$Message)

    if (-not (Test-Path -LiteralPath $stateDir)) {
        return
    }

    $line = '[' + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + '] ' + $Message
    Add-Content -LiteralPath $logFile -Value $line -Encoding UTF8
}

function Read-Backup {
    if (-not (Test-Path -LiteralPath $stateFile)) {
        return @{}
    }

    try {
        $raw = Get-Content -LiteralPath $stateFile -Raw
        if ([string]::IsNullOrWhiteSpace($raw)) {
            return @{}
        }

        $data = $raw | ConvertFrom-Json
        $table = @{}
        foreach ($property in $data.PSObject.Properties) {
            $table[$property.Name] = [pscustomobject]@{
                StartType = [string]$property.Value.StartType
                Status    = [string]$property.Value.Status
                SavedAt   = [string]$property.Value.SavedAt
            }
        }

        return $table
    }
    catch {
        Write-Warning ('Backup file is unreadable (' + $_.Exception.Message + '); treating it as empty.')
        return @{}
    }
}

function Write-Backup {
    param([hashtable]$Table)

    if (-not (Test-Path -LiteralPath $stateDir)) {
        New-Item -ItemType Directory -Path $stateDir -Force | Out-Null
    }

    $Table | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $stateFile -Encoding UTF8
}

function Get-TargetService {
    param([string]$Name)

    return Get-Service -Name $Name -ErrorAction SilentlyContinue
}

function Show-Status {
    Write-Host ''
    Write-Host 'Windows.Gaming.Input related services' -ForegroundColor Cyan
    Write-Host ('Backup file: ' + $stateFile) -ForegroundColor DarkGray
    Write-Host ''

    $backup = Read-Backup

    foreach ($target in $targets) {
        $service = Get-TargetService -Name $target.Name

        if ($null -eq $service) {
            Write-Host ('  {0,-14} not present on this Windows build' -f $target.Name) -ForegroundColor DarkGray
            continue
        }

        $startType = [string]$service.StartType
        $status = [string]$service.Status
        $color = 'Green'
        if ($startType -eq 'Disabled') {
            $color = 'Yellow'
        }
        elseif ($status -ne 'Running' -and $startType -ne 'Manual') {
            $color = 'Yellow'
        }

        $restoreNote = ''
        if ($backup.ContainsKey($target.Name)) {
            $restoreNote = ' (backup: ' + $backup[$target.Name].StartType + ')'
        }

        Write-Host ('  {0,-14} start={1,-12} state={2,-9}{3}' -f $target.Name, $startType, $status, $restoreNote) -ForegroundColor $color
        Write-Host ('  {0,-14} {1}' -f '', $target.Description) -ForegroundColor DarkGray
    }

    Write-Host ''
    Write-Host '  Disable: -Action Disable    Restore: -Action Enable' -ForegroundColor DarkGray
    Write-Host ''
}

function Invoke-Disable {
    $backup = Read-Backup
    $changed = $false
    $failed = 0

    foreach ($target in $targets) {
        $service = Get-TargetService -Name $target.Name
        if ($null -eq $service) {
            Write-Host ('  [skip]    ' + $target.Name + ' is not present on this Windows build') -ForegroundColor DarkGray
            continue
        }

        if (-not $backup.ContainsKey($target.Name)) {
            $backup[$target.Name] = [pscustomobject]@{
                StartType = [string]$service.StartType
                Status    = [string]$service.Status
                SavedAt   = (Get-Date -Format 'o')
            }

            $changed = $true
            Write-Host ('  [record]  ' + $target.Name + ' original start type: ' + $service.StartType) -ForegroundColor DarkGray
            Write-Log ('recorded ' + $target.Name + ' start=' + $service.StartType + ' status=' + $service.Status)
        }

        if ($PSCmdlet.ShouldProcess($target.Name, 'stop service and set start type to Disabled')) {
            try {
                if ($service.Status -ne 'Stopped') {
                    Stop-Service -Name $target.Name -Force -ErrorAction Stop
                }

                Set-Service -Name $target.Name -StartupType Disabled -ErrorAction Stop

                $after = Get-Service -Name $target.Name
                if ([string]$after.StartType -eq 'Disabled') {
                    Write-Host ('  [ok]      ' + $target.Name + ' is now Disabled and stopped') -ForegroundColor Green
                    Write-Log ('disabled ' + $target.Name)
                }
                else {
                    $failed++
                    Write-Host ('  [FAILED]  ' + $target.Name + ' still reports start type ' + $after.StartType) -ForegroundColor Red
                }
            }
            catch {
                $failed++
                Write-Host ('  [FAILED]  ' + $target.Name + ': ' + $_.Exception.Message) -ForegroundColor Red
                Write-Log ('FAILED disabling ' + $target.Name + ': ' + $_.Exception.Message)
            }
        }
    }

    if ($changed) {
        if (-not (Test-Path -LiteralPath $stateDir)) {
            New-Item -ItemType Directory -Path $stateDir -Force | Out-Null
        }

        Write-Backup -Table $backup
    }

    Write-Host ''
    if ($failed -eq 0) {
        Write-Host '  Done. Sign out and back in (or restart) so the shell drops its pad hooks.' -ForegroundColor Green
        Write-Host '  XInput and DirectInput/joy.cpl keep working - only Windows.Gaming.Input goes quiet.' -ForegroundColor DarkGray
    }
    else {
        Write-Host ('  Finished WITH ERRORS: ' + $failed + ' service(s) could not be changed.') -ForegroundColor Red
        Write-Host '  Run this from an elevated PowerShell (Run as administrator).' -ForegroundColor Yellow
    }

    Write-Host ''
}

function Invoke-Enable {
    $backup = Read-Backup
    $failed = 0

    foreach ($target in $targets) {
        $service = Get-TargetService -Name $target.Name
        if ($null -eq $service) {
            Write-Host ('  [skip]    ' + $target.Name + ' is not present on this Windows build') -ForegroundColor DarkGray
            continue
        }

        $restoreType = $FallbackStartType
        if ($backup.ContainsKey($target.Name)) {
            $recorded = $backup[$target.Name].StartType
            if (-not [string]::IsNullOrWhiteSpace($recorded) -and $recorded -ne 'Disabled') {
                $restoreType = $recorded
            }
        }
        else {
            Write-Host ('  [info]    no backup for ' + $target.Name + ', using ' + $FallbackStartType) -ForegroundColor Yellow
        }

        if ($restoreType -eq 'AutomaticDelayedStart') {
            # Set-Service cannot always write delayed-start; plain Automatic is close enough and safe.
            $restoreType = 'Automatic'
        }

        if ($PSCmdlet.ShouldProcess($target.Name, 'set start type to ' + $restoreType + ' and start it')) {
            try {
                Set-Service -Name $target.Name -StartupType $restoreType -ErrorAction Stop
                Start-Service -Name $target.Name -ErrorAction Stop

                $after = Get-Service -Name $target.Name
                Write-Host ('  [ok]      ' + $target.Name + ' start=' + $after.StartType + ' state=' + $after.Status) -ForegroundColor Green
                Write-Log ('enabled ' + $target.Name + ' as ' + $after.StartType)
            }
            catch {
                $failed++
                Write-Host ('  [FAILED]  ' + $target.Name + ': ' + $_.Exception.Message) -ForegroundColor Red
                Write-Log ('FAILED enabling ' + $target.Name + ': ' + $_.Exception.Message)
            }
        }
    }

    Write-Host ''
    if ($failed -eq 0) {
        Write-Host '  Done. Signs of life return after a sign-out / restart.' -ForegroundColor Green
    }
    else {
        Write-Host ('  Finished WITH ERRORS: ' + $failed + ' service(s) could not be changed.') -ForegroundColor Red
    }

    Write-Host ''
}

Write-Host ''
Write-Host 'GameInputServices.ps1 - Windows.Gaming.Input service toggle' -ForegroundColor Cyan
if ($IncludeXboxGip) {
    Write-Host '  XboxGipSvc included: this can break Xbox controller input in games.' -ForegroundColor Yellow
}

switch ($Action) {
    'Status' {
        Show-Status
        exit 0
    }

    'Disable' {
        if (-not (Test-Administrator)) {
            Write-Host '  [ERROR]   Disabling services needs an elevated PowerShell (Run as administrator).' -ForegroundColor Red
            exit 1
        }

        if (-not (Test-Path -LiteralPath $stateDir)) {
            New-Item -ItemType Directory -Path $stateDir -Force | Out-Null
        }

        Invoke-Disable
    }

    'Enable' {
        if (-not (Test-Administrator)) {
            Write-Host '  [ERROR]   Enabling services needs an elevated PowerShell (Run as administrator).' -ForegroundColor Red
            exit 1
        }

        if (-not (Test-Path -LiteralPath $stateDir)) {
            New-Item -ItemType Directory -Path $stateDir -Force | Out-Null
        }

        Invoke-Enable
    }

    default {
        Write-Host ('  [ERROR]   Unknown action: ' + $Action) -ForegroundColor Red
        exit 1
    }
}

exit 0
