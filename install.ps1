#Requires -RunAsAdministrator
# StayDown installer. Installs for whoever is signed in to this desktop, even if a different admin account approved it.
# Run from an admin PowerShell window. Run it again to update; presets, schedule and running blocks are kept.
# To remove StayDown, run this same file with -Uninstall (presets stay in %LOCALAPPDATA%\StayDown).
# Building from source first: dotnet build src -c Release
param([string]$User, [switch]$Uninstall)
$ErrorActionPreference = 'Stop'
$task = 'StayDown'
$guard = 'StayDown Guard'
$dir = Join-Path $env:ProgramFiles 'StayDown'
$data = Join-Path $env:ProgramData 'StayDown'
$programs = [Environment]::GetFolderPath('CommonPrograms')
$link = Join-Path $programs 'StayDown.lnk'
$exe = Join-Path $dir 'StayDown.exe'

function Get-DesktopUser {
    # An elevated window can belong to another account, so ask who owns the desktop (explorer) in this session
    $session = (Get-Process -Id $PID).SessionId
    $shells = @(Get-CimInstance Win32_Process -Filter "Name='explorer.exe' AND SessionId=$session" | Sort-Object CreationDate)
    foreach ($shell in $shells) {
        $sid = (Invoke-CimMethod -InputObject $shell -MethodName GetOwnerSid).Sid
        if ($sid) { return (New-Object System.Security.Principal.SecurityIdentifier($sid)).Translate([System.Security.Principal.NTAccount]).Value }
    }
    throw 'Could not tell who is signed in. Run this again with -User "PC-NAME\username".'
}

function Remove-Task([string]$Name) {
    if (Get-ScheduledTask -TaskName $Name -ErrorAction SilentlyContinue) {
        Stop-ScheduledTask -TaskName $Name
        Unregister-ScheduledTask -TaskName $Name -Confirm:$false
    }
}

function Stop-Everything {
    # Tasks first, or their every-minute relaunch could bring the old version back
    Remove-Task $guard
    Remove-Task $task
    Get-CimInstance Win32_Process -Filter "Name='StayDown.exe'" |
        ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
    Start-Sleep -Seconds 1
}

function Restore-Sound {
    # Mutes belong to the user's session and outlive the app, so its task runs one last time to undo them
    if (-not (Get-ScheduledTask -TaskName $task -ErrorAction SilentlyContinue)) { return }
    try {
        [void](Set-ScheduledTask -TaskName $task -Action (New-ScheduledTaskAction -Execute $exe -Argument '--background --unmute'))
        Stop-ScheduledTask -TaskName $task
        Get-CimInstance Win32_Process -Filter "Name='StayDown.exe'" |
            ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
        Start-Sleep -Seconds 1
        Start-ScheduledTask -TaskName $task
        $until = (Get-Date).AddSeconds(10)
        do { Start-Sleep -Milliseconds 500 } while ((Get-ScheduledTask -TaskName $task).State -eq 'Running' -and (Get-Date) -lt $until)
    } catch { Write-Warning "Could not unmute apps: $_" }
}

function Remove-Paths([string[]]$Paths) {
    foreach ($p in $Paths) { if (Test-Path -LiteralPath $p) { Remove-Item -LiteralPath $p -Recurse -Force } }
}

function Get-OwnerSid([string]$Path) { (Get-Acl -LiteralPath $Path).GetOwner([System.Security.Principal.SecurityIdentifier]).Value }

function Remove-Untrusted([string]$Path) {
    # Anyone can make a folder in ProgramData, so only keep one an earlier install made (owned by Administrators or SYSTEM)
    if (-not (Test-Path -LiteralPath $Path)) { return }
    $link = (Get-Item -LiteralPath $Path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint
    if (-not $link -and (Get-OwnerSid $Path) -in 'S-1-5-32-544', 'S-1-5-18') { return }
    Write-Warning "$Path was not made by this installer, so it is being replaced."
    & "$env:SystemRoot\System32\cmd.exe" /d /c rd /s /q "$Path"      # unlike Remove-Item, never follows links out of the folder
    if (Test-Path -LiteralPath $Path) { throw "Could not remove $Path. Delete it, then run this again." }
}

if ($Uninstall) {
    Remove-Task $guard      # or it could start the app again while the sound is being restored
    Restore-Sound
    Stop-Everything
    Remove-Paths $dir, $data, $link
    Write-Host 'StayDown is removed.'
    return
}

# 1. Check everything before touching the installed version
$built = @((Join-Path $PSScriptRoot 'StayDown.exe'), (Join-Path $PSScriptRoot 'src\bin\Release\net48\StayDown.exe')) |
    Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (-not $built) { throw 'StayDown.exe is missing. Build it first with: dotnet build src -c Release' }
if (-not $User) { $User = Get-DesktopUser }
$sid = (New-Object System.Security.Principal.NTAccount($User)).Translate([System.Security.Principal.SecurityIdentifier]).Value
Write-Host "Installing StayDown for $User"

# 2. Data folder: $User can read everything and start sessions, but only admin can change or delete them.
#    S-1-3-4 stops the owner of a file from giving themselves more rights.
Remove-Untrusted $data
$sessions = Join-Path $data 'sessions'
[void](New-Item -ItemType Directory -Path $sessions -Force)
$common = "O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;$sid)"
foreach ($rule in @(@($data, $common), @($sessions, "$common(A;;0x100002;;;$sid)(A;OIIO;0x120089;;;S-1-3-4)"))) {
    $acl = New-Object System.Security.AccessControl.DirectorySecurity
    $acl.SetSecurityDescriptorSddlForm($rule[1])
    Set-Acl -LiteralPath $rule[0] -AclObject $acl
}

# 3. Swap it in
Stop-Everything
[void](New-Item -ItemType Directory -Path $dir -Force)
# The old exe can stay locked for a moment after it stops, and giving up here would leave nothing installed
for ($try = 1; ; $try++) {
    try { Copy-Item -LiteralPath $built -Destination $exe -Force; break }
    catch { if ($try -eq 10) { throw }; Start-Sleep -Milliseconds 500 }
}

# A schedule the user owns was planted: the app only writes it as admin
$schedule = Join-Path $data 'schedule.json'
if ((Test-Path -LiteralPath $schedule) -and (Get-OwnerSid $schedule) -eq $sid) { Remove-Item -LiteralPath $schedule -Recurse -Force }

# 4. Start with Windows, in the user's own session, and relaunch within a minute if it stops
$action = New-ScheduledTaskAction -Execute $exe -Argument '--background'
# Backdated so changing time zone cannot pause it
$everyMinute = New-ScheduledTaskTrigger -Once -At (Get-Date).Date.AddDays(-2) -RepetitionInterval (New-TimeSpan -Minutes 1)
$triggers = @(
    (New-ScheduledTaskTrigger -AtLogOn -User $User),
    $everyMinute
)
$principal = New-ScheduledTaskPrincipal -UserId $User -LogonType Interactive -RunLevel Limited
# Tasks run below normal priority unless told otherwise, so a busy game could slow the app down. 5 is normal.
$settings = New-ScheduledTaskSettingsSet -Priority 5 -MultipleInstances IgnoreNew -ExecutionTimeLimit ([TimeSpan]::Zero) `
    -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
[void](Register-ScheduledTask -TaskName $task -Action $action -Trigger $triggers -Principal $principal -Settings $settings -Force)

# 5. The guard: starts the app during a block if the user's own Windows settings stop it, and deletes finished blocks.
#    It runs as SYSTEM for a moment each minute, and only ever starts this exe, which a standard account can't change.
$guardAction = New-ScheduledTaskAction -Execute $exe -Argument "--guard $sid"
$system = New-ScheduledTaskPrincipal -UserId 'S-1-5-18' -LogonType ServiceAccount -RunLevel Highest
# Same priority as above, because the app takes it over when the guard starts it
$brief = New-ScheduledTaskSettingsSet -Priority 5 -MultipleInstances IgnoreNew -ExecutionTimeLimit (New-TimeSpan -Minutes 5) `
    -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
[void](Register-ScheduledTask -TaskName $guard -Action $guardAction -Trigger $everyMinute -Principal $system -Settings $brief -Force)

$wsh = New-Object -ComObject WScript.Shell
$lnk = $wsh.CreateShortcut($link)
$lnk.TargetPath = $exe
$lnk.Description = 'Keep distracting apps minimized'
$lnk.Save()

# If the user had quit the app, forget that, or it would close again straight away
Remove-Paths "Registry::HKEY_USERS\$sid\Software\StayDown"
Start-ScheduledTask -TaskName $task
Start-ScheduledTask -TaskName $guard
Start-Sleep -Seconds 6
if ((Get-ScheduledTask -TaskName $task).State -eq 'Running') {
    Write-Host 'Installed and running. Open StayDown from the Start menu or the tray.'
} else {
    $code = (Get-ScheduledTaskInfo -TaskName $task).LastTaskResult
    Write-Warning "Installed, but not running (result $code). $User must be signed in. Otherwise check AppData\Local\StayDown\error.log in that user's folder."
}
$code = (Get-ScheduledTaskInfo -TaskName $guard).LastTaskResult
if ($code -ne 0) { Write-Warning "The guard isn't working (result $code), so StayDown can be stopped from starting. Check $data\error.log." }
