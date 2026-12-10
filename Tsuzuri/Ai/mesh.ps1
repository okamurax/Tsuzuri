# Tsuzuri: run one command on the MeshCentral device the user has chosen ("MeshCentral" row under the terminal
# of a conversation in the session switcher), and print its output. Works from the moment the user chooses a device
# there until the user presses the stop button. One command at a time; there is no interactive shell.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File mesh.ps1 -Run -Device "name #mark" -Command "Get-Service" [-Shell powershell] [-Seconds 60]
#   powershell -NoProfile -ExecutionPolicy Bypass -File mesh.ps1 -Run -Device "name #mark" -CommandFile C:\path\cmd.txt [-Shell cmd|powershell|sh] [-Seconds 60]
#       -Run sends the command (or the text of the file, UTF-8) to the device, waits up to -Seconds (1 to 540; 60 when not given)
#       for it to finish and prints the output. -Shell: cmd or powershell on Windows devices (powershell when not given),
#       sh on the others (the only one there).
#       -Device is the device as the context shows it: its name, a space and its mark (# and 6 characters, made from
#       the MeshCentral id, so devices with the same name can be told apart). The editor sends nothing when the chosen
#       device has another name or mark now (the user chose another device after the context was written, or it was
#       miscopied).
#       When it does not finish in time, it says so; the device goes on running it, and the output can be read later with -Status.
#   powershell -NoProfile -ExecutionPolicy Bypass -File mesh.ps1 -Status
#       prints the chosen device (and whether it is connected now), the command the device is still running (sent by
#       this or another conversation), and every answer of this conversation not delivered yet (also after the
#       permission ended).
#
# It sends one line to the editor through the pipe (TSUZURI_AI_PIPE, set for the claude of each conversation)
# and prints the answer. Exit code 1 when the editor refused or the command could not run; 2 when the command did not
# finish in time. Answers travel as Base64 of UTF-8. It gives up waiting for the editor after -Seconds + 50 seconds
# (-Status: 70 seconds), so give the Bash tool a timeout of at least (-Seconds + 60) * 1000 milliseconds.
# Keep this file ASCII only: PowerShell 5.1 reads a script without BOM as the ANSI code page.

param(
    [switch]$Run,
    [switch]$Status,
    [string]$Device,
    [string]$Command,
    [string]$CommandFile,
    [string]$Shell,
    [int]$Seconds
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

function Fail([string]$message) { [Console]::Error.WriteLine($message); exit 1 }

$pipe = $env:TSUZURI_AI_PIPE
if (-not $pipe) { Fail 'TSUZURI_AI_PIPE is not set. Run this from claude in a conversation of the session switcher of Tsuzuri.' }

$usage = 'usage: -Run -Device "name #mark" (-Command "..." | -CommandFile path) [-Shell cmd|powershell|sh] [-Seconds N] | -Status'
$hasCommand = $PSBoundParameters.ContainsKey('Command')
$hasFile = $PSBoundParameters.ContainsKey('CommandFile')
$hasShell = $PSBoundParameters.ContainsKey('Shell')
$hasSeconds = $PSBoundParameters.ContainsKey('Seconds')
$hasDevice = $PSBoundParameters.ContainsKey('Device')
if (($Run -and $Status) -or (-not $Run -and -not $Status)) { Fail ('give exactly one of -Run, -Status (nothing was sent). ' + $usage) }
if ($Status -and ($hasCommand -or $hasFile -or $hasShell -or $hasSeconds -or $hasDevice)) { Fail ('-Status takes nothing else (nothing was sent). ' + $usage) }
if ($Run -and (-not $Device -or $Device.Trim().Length -eq 0)) { Fail ('-Run needs -Device with the device as the context shows it: the whole text inside the corner brackets of the device in the MeshCentral block of the context that allows commands and names a device (not from a -Status answer, and not the block that says it is not allowed), that is its name, a space and its # mark. If there is no such block, the user does not allow commands: do not -Run (nothing was sent). ' + $usage) }
if ($Run -and ($hasCommand -eq $hasFile)) { Fail ('-Run needs -Command or -CommandFile, not both (nothing was sent). ' + $usage) }
if ($hasShell -and @('cmd', 'powershell', 'sh') -notcontains $Shell) { Fail ('-Shell is cmd, powershell or sh (nothing was sent). ' + $usage) }
if (-not $hasSeconds) { $Seconds = 60 }
if ($Run -and ($Seconds -lt 1 -or $Seconds -gt 540)) { Fail ('-Seconds is 1 to 540 (nothing was sent). ' + $usage) }

$tab = [char]9
$me = [string]$env:MDEDITOR_AI_TAB
if ($Status) {
    $request = 'mesh-status' + $tab + $me
} else {
    if ($hasFile) {
        if (-not (Test-Path -LiteralPath $CommandFile -PathType Leaf)) { Fail ('-CommandFile not found: ' + $CommandFile + ' (nothing was sent)') }
        $text = [System.IO.File]::ReadAllText($CommandFile, [System.Text.Encoding]::UTF8)
    } else {
        $text = $Command
    }
    if (-not $text -or $text.Trim().Length -eq 0) { Fail ('the command is empty (nothing was sent). ' + $usage) }
    $encoded = [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes($text))
    $shellName = ''
    if ($hasShell) { $shellName = $Shell }
    $deviceName = [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes($Device.Trim()))
    $request = 'mesh-run' + $tab + $me + $tab + $shellName + $tab + $Seconds + $tab + $encoded + $tab + $deviceName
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
    if ($Run) { $limit = $Seconds + 50 }
    $pending = $reader.ReadLineAsync()
    if (-not $pending.Wait($limit * 1000)) {
        if ($Run) { Fail ('no answer from the editor within ' + $limit + ' seconds (whether the command was sent is unknown; check with -Status before sending it again)') }
        Fail ('no answer from the editor within ' + $limit + ' seconds')
    }
    $answer = $pending.Result
} catch {
    if ($Run) { Fail ('could not reach the editor: ' + $_.Exception.Message + ' (whether the command was sent is unknown; check with -Status before sending it again)') }
    Fail ('could not reach the editor: ' + $_.Exception.Message)
} finally {
    $client.Dispose()
}
if (-not $answer) {
    if ($Run) { Fail 'no answer from the editor (whether the command was sent is unknown; check with -Status before sending it again)' }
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
