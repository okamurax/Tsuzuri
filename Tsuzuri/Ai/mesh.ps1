# Tsuzuri: work on the MeshCentral devices the user has chosen ("MeshCentral" row under the terminal of a conversation
# in the session switcher; the user can choose several). Works from the moment the user chooses a device there until
# the user presses the stop button or takes the device off. -Run runs one command at a time and prints its output;
# -Term keeps interactive shells open; -Files is the file manager; -Desktop sends mouse and keyboard input;
# -Power and -Info are the power actions and the stored device details.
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
#   powershell -NoProfile -ExecutionPolicy Bypass -File mesh.ps1 -Term open -Device "name #mark" [-Shell powershell|cmd|sh] [-AsUser]
#       opens an interactive shell on the device (the same as the Terminal tab of MeshCentral) and prints its name (M1, M2, ...)
#       and what it printed first. It stays open and keeps running on the device; several can be open at once.
#   powershell -NoProfile -ExecutionPolicy Bypass -File mesh.ps1 -Term send -Name M1 (-Text "..." | -TextFile path | -Key ctrl+c) [-NoEnter] [-Seconds 10] [-Until "text"]
#       types the text into that shell (with Enter unless -NoEnter), or sends one key, then waits and prints the new output:
#       without -Until: until the output has been quiet for 1.5 seconds, at most -Seconds (1 to 540; 10 when not given).
#       with -Until: until that text appears, at most -Seconds (a quiet output does not end the wait).
#   powershell -NoProfile -ExecutionPolicy Bypass -File mesh.ps1 -Term read -Name M1 [-Seconds 10] [-Until "text"]
#       prints the output not read yet (waits the same way). Exit code 2 when it is still going after -Seconds.
#   powershell -NoProfile -ExecutionPolicy Bypass -File mesh.ps1 -Term close -Name M1
#       closes that shell (whatever runs in it ends too).
#   powershell -NoProfile -ExecutionPolicy Bypass -File mesh.ps1 -Files ls -Device "name #mark" [-Path "C:\folder"]
#   powershell -NoProfile -ExecutionPolicy Bypass -File mesh.ps1 -Files mkdir|rm -Device "name #mark" -Path "C:\folder\name" [-Recurse]
#   powershell -NoProfile -ExecutionPolicy Bypass -File mesh.ps1 -Files rename|copy|move -Device "name #mark" -Path "C:\folder\name" -To "new name or target folder"
#   powershell -NoProfile -ExecutionPolicy Bypass -File mesh.ps1 -Files get -Device "name #mark" -Path "C:\on\device\file" [-Seconds 300]
#   powershell -NoProfile -ExecutionPolicy Bypass -File mesh.ps1 -Files put -Device "name #mark" -File "C:\on\this\pc" -Path "C:\on\device\file" [-Overwrite] [-Seconds 300]
#   powershell -NoProfile -ExecutionPolicy Bypass -File mesh.ps1 -Files cancel -Device "name #mark"
#       the file manager of MeshCentral (any device, Windows or not; no size limit; does not use the one-command slot of -Run).
#       ls without -Path lists the drives (Windows) or / (others). rm -Recurse removes a folder with its contents.
#       rename takes the new name only; copy and move take the target folder (files only). get and put go on in the
#       editor when they take longer than -Seconds (read the result with -Status; stop them with -Files cancel).
#   powershell -NoProfile -ExecutionPolicy Bypass -File mesh.ps1 -Desktop -Device "name #mark" (-Actions "..." | -ActionsFile path) [-Image 1920x1080]
#       sends mouse and keyboard input to the screen of the device, one action per line:
#       move X Y / click X Y [left|right|middle] / dblclick X Y / drag X1 Y1 X2 Y2 / scroll X Y amount / type text / key ctrl+s / wait ms.
#       With -Image, X and Y are points of a picture of that size (the screenshot); without it, points of the real screen.
#   powershell -NoProfile -ExecutionPolicy Bypass -File mesh.ps1 -Power wake|reset|sleep|off -Device "name #mark"
#       wakes the device over the LAN, restarts it, puts it to sleep, or powers it off.
#   powershell -NoProfile -ExecutionPolicy Bypass -File mesh.ps1 -Info -Device "name #mark"
#       prints what MeshCentral has stored about the device (hardware, OS, network, last connection).
#   powershell -NoProfile -ExecutionPolicy Bypass -File mesh.ps1 -Status
#       prints the chosen devices (and whether each is connected now), the interactive shells this conversation opened,
#       the -Files transfers still going, the command each device is still running (sent by this or another
#       conversation), and every answer of this conversation not delivered yet (also after the permission ended).
#
# It sends one line to the editor through the pipe (TSUZURI_AI_PIPE, set for the claude of each conversation)
# and prints the answer. Exit code 1 when the editor refused or the command could not run; 2 when the command did not
# finish in time. Answers travel as Base64 of UTF-8. It gives up waiting for the editor after -Seconds + 50 seconds
# (-Status, -Cancel: 70 seconds; -Term: -Seconds + 80 seconds; -Desktop: 590 seconds), so give the Bash tool a timeout
# of at least (-Seconds + 60) * 1000 milliseconds (-Term: (-Seconds + 90) * 1000; -Desktop: always 600000).
# Keep this file ASCII only: PowerShell 5.1 reads a script without BOM as the ANSI code page.

param(
    [switch]$Run,
    [switch]$Status,
    [switch]$Cancel,
    [switch]$Screenshot,
    [switch]$Download,
    [switch]$Upload,
    [switch]$Lan,
    [string]$Term,
    [string]$Files,
    [switch]$Desktop,
    [string]$Power,
    [switch]$Info,
    [string]$Name,
    [string]$Text,
    [string]$TextFile,
    [string]$Key,
    [switch]$NoEnter,
    [string]$Until,
    [string]$To,
    [switch]$Recurse,
    [string]$Actions,
    [string]$ActionsFile,
    [string]$Image,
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

$more = ' | -Term open -Device "name #mark" [-Shell cmd|powershell|sh] [-AsUser] | -Term send -Name M1 (-Text "..." | -TextFile path | -Key ctrl+c) [-NoEnter] [-Seconds N] [-Until "text"] | -Term read -Name M1 [-Seconds N] [-Until "text"] | -Term close -Name M1 | -Files ls|mkdir|rm|rename|copy|move|get|put|cancel -Device "name #mark" [-Path "..."] [-To "..."] [-File "C:\on\this\pc"] [-Recurse] [-Overwrite] [-Seconds N] | -Desktop -Device "name #mark" (-Actions "..." | -ActionsFile path) [-Image WxH] | -Power wake|reset|sleep|off -Device "name #mark" | -Info -Device "name #mark"'
$usage = 'usage: -Run -Device "name #mark" (-Command "..." | -CommandFile path) [-Shell cmd|powershell|sh] [-Seconds N] [-AsUser] | -Cancel -Device "name #mark" | -Screenshot -Device "name #mark" [-Seconds N] | -Download -Device "name #mark" -Path "C:\on\device" [-Seconds N] | -Upload -Device "name #mark" -File "C:\on\this\pc" -Path "C:\on\device" [-Overwrite] [-Seconds N] | -Lan -Device "name #mark" [-Subnet "192.168.1.0/24"] [-Snmp] [-Ports "8014,10443"] [-Seconds N] | -Status' + $more
$hasCommand = $PSBoundParameters.ContainsKey('Command')
$hasFile = $PSBoundParameters.ContainsKey('CommandFile')
$hasShell = $PSBoundParameters.ContainsKey('Shell')
$hasSeconds = $PSBoundParameters.ContainsKey('Seconds')
$hasDevice = $PSBoundParameters.ContainsKey('Device')
$hasPath = $PSBoundParameters.ContainsKey('Path')
$hasLocal = $PSBoundParameters.ContainsKey('File')
$hasLanPart = $PSBoundParameters.ContainsKey('Subnet') -or $PSBoundParameters.ContainsKey('Ports') -or $Snmp
$hasTerm = $PSBoundParameters.ContainsKey('Term')
$hasFiles = $PSBoundParameters.ContainsKey('Files')
$hasPower = $PSBoundParameters.ContainsKey('Power')
$hasTermPart = $PSBoundParameters.ContainsKey('Name') -or $PSBoundParameters.ContainsKey('Text') -or $PSBoundParameters.ContainsKey('TextFile') -or $PSBoundParameters.ContainsKey('Key') -or $NoEnter -or $PSBoundParameters.ContainsKey('Until')
$hasDesktopPart = $PSBoundParameters.ContainsKey('Actions') -or $PSBoundParameters.ContainsKey('ActionsFile') -or $PSBoundParameters.ContainsKey('Image')
$hasTo = $PSBoundParameters.ContainsKey('To')
$modes = @($Run, $Status, $Cancel, $Screenshot, $Download, $Upload, $Lan, $hasTerm, $hasFiles, $Desktop, $hasPower, $Info) | Where-Object { $_ }
if ($modes.Count -ne 1) { Fail ('give exactly one of -Run, -Cancel, -Screenshot, -Download, -Upload, -Lan, -Term, -Files, -Desktop, -Power, -Info, -Status (nothing was sent). ' + $usage) }
if ($Status -and ($hasCommand -or $hasFile -or $hasShell -or $hasSeconds -or $hasDevice -or $hasPath -or $hasLocal -or $AsUser -or $Overwrite -or $hasLanPart -or $hasTermPart -or $hasDesktopPart -or $hasTo -or $Recurse)) { Fail ('-Status takes nothing else (nothing was sent). ' + $usage) }
if ($hasLanPart -and -not $Lan) { Fail ('-Subnet, -Snmp and -Ports go with -Lan only (nothing was sent). ' + $usage) }
if ($hasTermPart -and -not $hasTerm) { Fail ('-Name, -Text, -TextFile, -Key, -NoEnter and -Until go with -Term only (nothing was sent). ' + $usage) }
if ($hasDesktopPart -and -not $Desktop) { Fail ('-Actions, -ActionsFile and -Image go with -Desktop only (nothing was sent). ' + $usage) }
if (($hasTo -or $Recurse) -and -not $hasFiles) { Fail ('-To and -Recurse go with -Files only (nothing was sent). ' + $usage) }
if ($hasTerm -and @('open', 'send', 'read', 'close') -notcontains $Term) { Fail ('-Term is open, send, read or close (nothing was sent). ' + $usage) }
if ($hasFiles -and @('ls', 'mkdir', 'rm', 'rename', 'copy', 'move', 'get', 'put', 'cancel') -notcontains $Files) { Fail ('-Files is ls, mkdir, rm, rename, copy, move, get, put or cancel (nothing was sent). ' + $usage) }
if ($hasPower -and @('wake', 'reset', 'sleep', 'off') -notcontains $Power) { Fail ('-Power is wake, reset, sleep or off (nothing was sent). ' + $usage) }
$byName = $hasTerm -and $Term -ne 'open'
if ($byName) {
    if (-not $Name -or $Name.Trim().Length -eq 0) { Fail ('-Term ' + $Term + ' needs -Name (the name of the interactive shell, like M1, as -Term open printed it and as the context lists it) (nothing was sent). ' + $usage) }
    if ($hasDevice -or $hasShell -or $AsUser) { Fail ('-Term ' + $Term + ' takes -Name, not -Device, -Shell or -AsUser (nothing was sent). ' + $usage) }
    if ($Term -eq 'send') {
        $given = @($PSBoundParameters.ContainsKey('Text'), $PSBoundParameters.ContainsKey('TextFile'), $PSBoundParameters.ContainsKey('Key')) | Where-Object { $_ }
        if ($given.Count -ne 1) { Fail ('-Term send needs exactly one of -Text, -TextFile and -Key (nothing was sent). ' + $usage) }
    } elseif ($PSBoundParameters.ContainsKey('Text') -or $PSBoundParameters.ContainsKey('TextFile') -or $PSBoundParameters.ContainsKey('Key') -or $NoEnter) { Fail ('-Text, -TextFile, -Key and -NoEnter go with -Term send only (nothing was sent). ' + $usage) }
    if ($Term -eq 'close' -and ($hasSeconds -or $PSBoundParameters.ContainsKey('Until'))) { Fail ('-Term close takes -Name only (nothing was sent). ' + $usage) }
} elseif ($hasTerm -and ($hasTermPart -or $hasSeconds)) { Fail ('-Term open takes -Device and optionally -Shell and -AsUser (nothing was sent). ' + $usage) }
if (-not $Status -and -not $byName -and (-not $Device -or $Device.Trim().Length -eq 0)) { Fail ('-Device is needed: the whole text inside the corner brackets of the device in the MeshCentral block of the context that allows commands and names a device (not from a -Status answer, and not the block that says it is not allowed), that is its name, a space and its # mark. If there is no such block, the user does not allow it: do not send anything (nothing was sent). ' + $usage) }
if (-not $Run -and ($hasCommand -or $hasFile)) { Fail ('-Command and -CommandFile go with -Run only (nothing was sent). ' + $usage) }
if (-not $Run -and -not ($hasTerm -and $Term -eq 'open') -and ($hasShell -or $AsUser)) { Fail ('-Shell and -AsUser go with -Run and -Term open only (nothing was sent). ' + $usage) }
if ($Run -and ($hasCommand -eq $hasFile)) { Fail ('-Run needs -Command or -CommandFile, not both (nothing was sent). ' + $usage) }
if ($hasShell -and @('cmd', 'powershell', 'sh') -notcontains $Shell) { Fail ('-Shell is cmd, powershell or sh (nothing was sent). ' + $usage) }
$filesPut = $hasFiles -and $Files -eq 'put'
$filesNeedPath = $hasFiles -and $Files -ne 'ls' -and $Files -ne 'cancel'
if ($hasPath -and -not ($Download -or $Upload -or ($hasFiles -and $Files -ne 'cancel'))) { Fail ('-Path goes with -Download, -Upload and -Files only (nothing was sent). ' + $usage) }
if (($Download -or $Upload -or $filesNeedPath) -and (-not $hasPath -or -not $Path)) { Fail ('-Path (the place on the device, like C:\folder\file.txt) is needed (nothing was sent). ' + $usage) }
if (($Upload -or $filesPut) -ne $hasLocal -or ($hasLocal -and -not $File)) { Fail ('-File (the file on this PC) goes with -Upload and -Files put, and they need it (nothing was sent). ' + $usage) }
if ($Overwrite -and -not ($Upload -or $filesPut)) { Fail ('-Overwrite goes with -Upload and -Files put only (nothing was sent). ' + $usage) }
if ($Recurse -and $Files -ne 'rm') { Fail ('-Recurse goes with -Files rm only (nothing was sent). ' + $usage) }
$filesTo = $hasFiles -and @('rename', 'copy', 'move') -contains $Files
if ($filesTo -ne $hasTo -or ($hasTo -and -not $To)) { Fail ('-To (the new name for rename, the target folder for copy and move) goes with -Files rename, copy and move, and they need it (nothing was sent). ' + $usage) }
if ($Desktop -and ($PSBoundParameters.ContainsKey('Actions') -eq $PSBoundParameters.ContainsKey('ActionsFile'))) { Fail ('-Desktop needs -Actions or -ActionsFile, not both (nothing was sent). ' + $usage) }
if ($PSBoundParameters.ContainsKey('Image') -and $Image -notmatch '^[1-9][0-9]{1,4}x[1-9][0-9]{1,4}$') { Fail ('-Image is the size of the picture the points come from, like 1920x1080 (nothing was sent). ' + $usage) }
if (($Cancel -or $Desktop -or $hasPower -or $Info -or ($hasFiles -and $Files -eq 'cancel')) -and $hasSeconds) { Fail ('-Seconds does not go with that (nothing was sent). ' + $usage) }
if (-not $hasSeconds) { if ($Download -or $Upload -or $filesPut -or ($hasFiles -and $Files -eq 'get')) { $Seconds = 300 } elseif ($Lan) { $Seconds = 150 } elseif ($byName) { $Seconds = 10 } elseif ($Desktop) { $Seconds = 540 } else { $Seconds = 60 } }
if ($Seconds -lt 1 -or $Seconds -gt 540) { Fail ('-Seconds is 1 to 540 (nothing was sent). ' + $usage) }

function B64([string]$text) { return [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes($text)) }

$tab = [char]9
$me = [string]$env:MDEDITOR_AI_TAB
$sends = -not $Status
if ($Status) {
    $request = 'mesh-status' + $tab + $me
} elseif ($Cancel) {
    $request = 'mesh-cancel' + $tab + $me + $tab + (B64 $Device.Trim())
} elseif ($hasTerm) {
    if ($Term -eq 'open') {
        $shellName = ''
        if ($hasShell) { $shellName = $Shell }
        $user = '0'
        if ($AsUser) { $user = '1' }
        $request = 'mesh-term' + $tab + $me + $tab + 'open' + $tab + (B64 $Device.Trim()) + $tab + $shellName + $tab + $user
    } elseif ($Term -eq 'send') {
        $typed = ''
        $keyName = ''
        if ($PSBoundParameters.ContainsKey('Key')) {
            $keyName = ([string]$Key).Trim()
            if (-not $keyName) { Fail ('-Key is empty (nothing was sent). ' + $usage) }
        } elseif ($PSBoundParameters.ContainsKey('TextFile')) {
            if (-not (Test-Path -LiteralPath $TextFile -PathType Leaf)) { Fail ('-TextFile not found: ' + $TextFile + ' (nothing was sent)') }
            $typed = [System.IO.File]::ReadAllText($TextFile, [System.Text.Encoding]::UTF8)
        } else {
            $typed = [string]$Text
        }
        $enter = '1'
        if ($NoEnter) { $enter = '0' }
        $request = 'mesh-term' + $tab + $me + $tab + 'send' + $tab + $Name.Trim() + $tab + (B64 $typed) + $tab + $enter + $tab + $Seconds + $tab + (B64 ([string]$Until)) + $tab + $keyName
    } elseif ($Term -eq 'read') {
        $request = 'mesh-term' + $tab + $me + $tab + 'read' + $tab + $Name.Trim() + $tab + $Seconds + $tab + (B64 ([string]$Until))
        $sends = $false
    } else {
        $request = 'mesh-term' + $tab + $me + $tab + 'close' + $tab + $Name.Trim()
    }
} elseif ($hasFiles) {
    $second = ''
    $flag = '0'
    if ($Files -eq 'put') {
        if (-not (Test-Path -LiteralPath $File -PathType Leaf)) { Fail ('-File not found on this PC: ' + $File + ' (nothing was sent)') }
        $second = (Resolve-Path -LiteralPath $File).ProviderPath
        if ($Overwrite) { $flag = '1' }
    } elseif ($hasTo) {
        $second = $To
    }
    if ($Recurse) { $flag = '1' }
    $request = 'mesh-files' + $tab + $me + $tab + (B64 $Device.Trim()) + $tab + $Files + $tab + (B64 ([string]$Path)) + $tab + (B64 $second) + $tab + $flag + $tab + $Seconds
    if ($Files -eq 'ls') { $sends = $false }
} elseif ($Desktop) {
    if ($PSBoundParameters.ContainsKey('ActionsFile')) {
        if (-not (Test-Path -LiteralPath $ActionsFile -PathType Leaf)) { Fail ('-ActionsFile not found: ' + $ActionsFile + ' (nothing was sent)') }
        $script = [System.IO.File]::ReadAllText($ActionsFile, [System.Text.Encoding]::UTF8)
    } else {
        $script = [string]$Actions
    }
    if (-not $script -or $script.Trim().Length -eq 0) { Fail ('the actions are empty (nothing was sent). ' + $usage) }
    $w = '0'
    $h = '0'
    if ($PSBoundParameters.ContainsKey('Image')) { $size = $Image.Split('x'); $w = $size[0]; $h = $size[1] }
    $request = 'mesh-input' + $tab + $me + $tab + (B64 $Device.Trim()) + $tab + (B64 $script) + $tab + $w + $tab + $h
} elseif ($hasPower) {
    $request = 'mesh-power' + $tab + $me + $tab + (B64 $Device.Trim()) + $tab + $Power
} elseif ($Info) {
    $request = 'mesh-info' + $tab + $me + $tab + (B64 $Device.Trim())
    $sends = $false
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
    if ($Run -or $Screenshot -or $Download -or $Upload -or $Lan -or $hasFiles -or $Desktop) { $limit = $Seconds + 50 }
    if ($hasTerm) { $limit = $Seconds + 80 }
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
