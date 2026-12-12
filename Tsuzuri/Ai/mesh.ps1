# Tsuzuri: run one command on the MeshCentral device the user has chosen ("MeshCentral" row under the terminal
# of a conversation in the session switcher), and print its output. Works from the moment the user chooses a device
# there until the user presses the stop button. One command at a time; there is no interactive shell.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File mesh.ps1 -Run -Device "name #mark" -Command "Get-Service" [-Shell powershell] [-Seconds 60] [-AsUser]
#   powershell -NoProfile -ExecutionPolicy Bypass -File mesh.ps1 -Run -Device "name #mark" -CommandFile C:\path\cmd.txt [-Shell cmd|powershell|sh] [-Seconds 60] [-AsUser]
#       -Run sends the command (or the text of the file, UTF-8) to the device, waits up to -Seconds (1 to 540; 60 when not given)
#       for it to finish and prints the output. -Shell: cmd or powershell on Windows devices (powershell when not given),
#       sh on the others (the only one there). -AsUser runs it in the session of the person logged in on the device.
#       -Device is the device as the context shows it: its name, a space and its mark (# and 6 characters, made from
#       the MeshCentral id, so devices with the same name can be told apart). The editor sends nothing when the chosen
#       device has another name or mark now (the user chose another device after the context was written, or it was
#       miscopied).
#       When it does not finish in time, it says so; the device goes on running it, and the output can be read later with -Status.
#   powershell -NoProfile -ExecutionPolicy Bypass -File mesh.ps1 -Cancel -Device "name #mark"
#       stops the command the device is running now (the output so far can be read with -Status by the conversation that sent it).
#   powershell -NoProfile -ExecutionPolicy Bypass -File mesh.ps1 -Screenshot -Device "name #mark" [-Seconds 60]
#       takes a picture of the screen of the person logged in on the device (Windows), saves it as a JPEG file and prints its path.
#   powershell -NoProfile -ExecutionPolicy Bypass -File mesh.ps1 -Download -Device "name #mark" -Path "C:\on\device\file" [-Seconds 300]
#       copies a file of the device (Windows) to this PC and prints where it was put.
#   powershell -NoProfile -ExecutionPolicy Bypass -File mesh.ps1 -Upload -Device "name #mark" -File "C:\on\this\pc" -Path "C:\on\device\file" [-Overwrite] [-Seconds 300]
#       copies a file of this PC to the device (Windows). Without -Overwrite it refuses when the file exists there.
#   powershell -NoProfile -ExecutionPolicy Bypass -File mesh.ps1 -Lan -Device "name #mark" [-Subnet 192.168.1.0/24] [-Snmp] [-Ports "8014,10443"] [-Seconds 150]
#       finds the devices of the LAN of the device (Windows) the same way as net.ps1 -Lan does on this PC (ping, ARP, names,
#       common ports, banners, web pages), from the device itself. Without -Subnet, the subnet of the device (its /24 when wider than /22).
#       Private and link-local addresses only, up to /22; at most 120 seconds on the device (when it says it stopped after
#       120 seconds, split the range with -Subnet: /24 pieces, then /25, or drop -Ports and -Snmp). Leaves nothing on the device.
#       The answer ends with the same short list "IP MAC name" as net.ps1 -Lan (Tsuzuri itself does not compare scans).
#   powershell -NoProfile -ExecutionPolicy Bypass -File mesh.ps1 -Status
#       prints the chosen device (and whether it is connected now), the command the device is still running (sent by
#       this or another conversation), and every answer of this conversation not delivered yet (also after the
#       permission ended).
#
# It sends one line to the editor through the pipe (TSUZURI_AI_PIPE, set for the claude of each conversation)
# and prints the answer. Exit code 1 when the editor refused or the command could not run; 2 when the command did not
# finish in time. Answers travel as Base64 of UTF-8. It gives up waiting for the editor after -Seconds + 50 seconds
# (-Status, -Cancel: 70 seconds), so give the Bash tool a timeout of at least (-Seconds + 60) * 1000 milliseconds.
# Keep this file ASCII only: PowerShell 5.1 reads a script without BOM as the ANSI code page.

param(
    [switch]$Run,
    [switch]$Status,
    [switch]$Cancel,
    [switch]$Screenshot,
    [switch]$Download,
    [switch]$Upload,
    [switch]$Lan,
    [string]$Device,
    [string]$Command,
    [string]$CommandFile,
    [string]$Shell,
    [int]$Seconds,
    [switch]$AsUser,
    [string]$Path,
    [string]$File,
    [switch]$Overwrite,
    [string]$Subnet,
    [switch]$Snmp,
    [string]$Ports
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

function Fail([string]$message) { [Console]::Error.WriteLine($message); exit 1 }

$pipe = $env:TSUZURI_AI_PIPE
if (-not $pipe) { Fail 'TSUZURI_AI_PIPE is not set. Run this from claude in a conversation of the session switcher of Tsuzuri.' }

$usage = 'usage: -Run -Device "name #mark" (-Command "..." | -CommandFile path) [-Shell cmd|powershell|sh] [-Seconds N] [-AsUser] | -Cancel -Device "name #mark" | -Screenshot -Device "name #mark" [-Seconds N] | -Download -Device "name #mark" -Path "C:\on\device" [-Seconds N] | -Upload -Device "name #mark" -File "C:\on\this\pc" -Path "C:\on\device" [-Overwrite] [-Seconds N] | -Lan -Device "name #mark" [-Subnet "192.168.1.0/24"] [-Snmp] [-Ports "8014,10443"] [-Seconds N] | -Status'
$hasCommand = $PSBoundParameters.ContainsKey('Command')
$hasFile = $PSBoundParameters.ContainsKey('CommandFile')
$hasShell = $PSBoundParameters.ContainsKey('Shell')
$hasSeconds = $PSBoundParameters.ContainsKey('Seconds')
$hasDevice = $PSBoundParameters.ContainsKey('Device')
$hasPath = $PSBoundParameters.ContainsKey('Path')
$hasLocal = $PSBoundParameters.ContainsKey('File')
$hasLanPart = $PSBoundParameters.ContainsKey('Subnet') -or $PSBoundParameters.ContainsKey('Ports') -or $Snmp
$modes = @($Run, $Status, $Cancel, $Screenshot, $Download, $Upload, $Lan) | Where-Object { $_ }
if ($modes.Count -ne 1) { Fail ('give exactly one of -Run, -Cancel, -Screenshot, -Download, -Upload, -Lan, -Status (nothing was sent). ' + $usage) }
if ($Status -and ($hasCommand -or $hasFile -or $hasShell -or $hasSeconds -or $hasDevice -or $hasPath -or $hasLocal -or $AsUser -or $Overwrite -or $hasLanPart)) { Fail ('-Status takes nothing else (nothing was sent). ' + $usage) }
if ($hasLanPart -and -not $Lan) { Fail ('-Subnet, -Snmp and -Ports go with -Lan only (nothing was sent). ' + $usage) }
if (-not $Status -and (-not $Device -or $Device.Trim().Length -eq 0)) { Fail ('-Device is needed: the whole text inside the corner brackets of the device in the MeshCentral block of the context that allows commands and names a device (not from a -Status answer, and not the block that says it is not allowed), that is its name, a space and its # mark. If there is no such block, the user does not allow it: do not send anything (nothing was sent). ' + $usage) }
if (-not $Run -and ($hasCommand -or $hasFile -or $hasShell -or $AsUser)) { Fail ('-Command, -CommandFile, -Shell and -AsUser go with -Run only (nothing was sent). ' + $usage) }
if ($Run -and ($hasCommand -eq $hasFile)) { Fail ('-Run needs -Command or -CommandFile, not both (nothing was sent). ' + $usage) }
if ($hasShell -and @('cmd', 'powershell', 'sh') -notcontains $Shell) { Fail ('-Shell is cmd, powershell or sh (nothing was sent). ' + $usage) }
if (($Download -or $Upload) -ne $hasPath -or ($hasPath -and -not $Path)) { Fail ('-Path (the file on the device, like C:\folder\file.txt) goes with -Download and -Upload, and they need it (nothing was sent). ' + $usage) }
if ($Upload -ne $hasLocal -or ($hasLocal -and -not $File)) { Fail ('-File (the file on this PC) goes with -Upload, and -Upload needs it (nothing was sent). ' + $usage) }
if ($Overwrite -and -not $Upload) { Fail ('-Overwrite goes with -Upload only (nothing was sent). ' + $usage) }
if ($Cancel -and $hasSeconds) { Fail ('-Cancel takes no -Seconds (nothing was sent). ' + $usage) }
if (-not $hasSeconds) { if ($Download -or $Upload) { $Seconds = 300 } elseif ($Lan) { $Seconds = 150 } else { $Seconds = 60 } }
if ($Seconds -lt 1 -or $Seconds -gt 540) { Fail ('-Seconds is 1 to 540 (nothing was sent). ' + $usage) }

function B64([string]$text) { return [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes($text)) }

$tab = [char]9
$me = [string]$env:MDEDITOR_AI_TAB
$sends = -not $Status
if ($Status) {
    $request = 'mesh-status' + $tab + $me
} elseif ($Cancel) {
    $request = 'mesh-cancel' + $tab + $me + $tab + (B64 $Device.Trim())
} elseif ($Screenshot) {
    $request = 'mesh-shot' + $tab + $me + $tab + (B64 $Device.Trim()) + $tab + $Seconds
} elseif ($Lan) {
    $parts = @()
    if ($Snmp) { $parts += 'snmp' }
    if ($PSBoundParameters.ContainsKey('Ports')) { $parts += ('ports=' + ($Ports -replace '\s', '')) }
    $range = ([string]$Subnet).Trim()
    $request = 'mesh-lan' + $tab + $me + $tab + (B64 $Device.Trim()) + $tab + $Seconds + $tab + (B64 $range) + $tab + ($parts -join ';')
} elseif ($Download) {
    $request = 'mesh-get' + $tab + $me + $tab + (B64 $Device.Trim()) + $tab + $Seconds + $tab + (B64 $Path)
} elseif ($Upload) {
    if (-not (Test-Path -LiteralPath $File -PathType Leaf)) { Fail ('-File not found on this PC: ' + $File + ' (nothing was sent)') }
    $full = (Resolve-Path -LiteralPath $File).ProviderPath
    $over = '0'
    if ($Overwrite) { $over = '1' }
    $request = 'mesh-put' + $tab + $me + $tab + (B64 $Device.Trim()) + $tab + $Seconds + $tab + (B64 $Path) + $tab + (B64 $full) + $tab + $over
} else {
    if ($hasFile) {
        if (-not (Test-Path -LiteralPath $CommandFile -PathType Leaf)) { Fail ('-CommandFile not found: ' + $CommandFile + ' (nothing was sent)') }
        $text = [System.IO.File]::ReadAllText($CommandFile, [System.Text.Encoding]::UTF8)
    } else {
        $text = $Command
    }
    if (-not $text -or $text.Trim().Length -eq 0) { Fail ('the command is empty (nothing was sent). ' + $usage) }
    $shellName = ''
    if ($hasShell) { $shellName = $Shell }
    $user = '0'
    if ($AsUser) { $user = '1' }
    $request = 'mesh-run' + $tab + $me + $tab + $shellName + $tab + $Seconds + $tab + (B64 $text) + $tab + (B64 $Device.Trim()) + $tab + $user
}

$client = New-Object System.IO.Pipes.NamedPipeClientStream('.', $pipe, [System.IO.Pipes.PipeDirection]::InOut)
try {
    $client.Connect(5000)
    $writer = New-Object System.IO.StreamWriter($client, (New-Object System.Text.UTF8Encoding($false)))
    $writer.WriteLine($request)
    $writer.Flush()
    $reader = New-Object System.IO.StreamReader($client, [System.Text.Encoding]::UTF8)
    # Give up a little after the editor itself would have answered (connecting and sending take up to 40 seconds before
    # the wait starts), so that the caller hears "unknown" instead of being cut off without an answer.
    $limit = 70
    if ($Run -or $Screenshot -or $Download -or $Upload -or $Lan) { $limit = $Seconds + 50 }
    $pending = $reader.ReadLineAsync()
    if (-not $pending.Wait($limit * 1000)) {
        if ($sends) { Fail ('no answer from the editor within ' + $limit + ' seconds (whether it was sent is unknown; check with -Status before sending it again)') }
        Fail ('no answer from the editor within ' + $limit + ' seconds')
    }
    $answer = $pending.Result
} catch {
    if ($sends) { Fail ('could not reach the editor: ' + $_.Exception.Message + ' (whether it was sent is unknown; check with -Status before sending it again)') }
    Fail ('could not reach the editor: ' + $_.Exception.Message)
} finally {
    $client.Dispose()
}
if (-not $answer) {
    if ($sends) { Fail 'no answer from the editor (whether it was sent is unknown; check with -Status before sending it again)' }
    Fail 'no answer from the editor'
}
$parts = $answer.Split([char]9, 2)
$message = ''
if ($parts.Count -gt 1 -and $parts[1]) {
    try { $message = [System.Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($parts[1])) } catch { $message = $parts[1] }
}
if ($parts[0] -eq 'error') { Fail $message }
[Console]::Out.WriteLine($message)
if ($parts[0] -eq 'run') { exit 2 }
exit 0
