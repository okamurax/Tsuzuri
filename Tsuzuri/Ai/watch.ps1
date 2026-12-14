# Tsuzuri: take a picture of, or watch for a while, the screen the user has chosen ("screen" row under the terminal
# of a conversation in the session switcher). Works from the moment the user chooses a target there until the user presses the stop button.
# The pictures are taken locally; you get a text record of what changed and when, and you choose which frames to look at.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File watch.ps1 -Shot [-Ref n | -Area "x,y,w,h"]
#       takes one picture of the screen now and prints the path of the image (read it with the Read tool).
#       -Area cuts out that rectangle (pixels of the whole picture); -Ref cuts out the part with that number
#       from browser.ps1 -Read (only when the screen is the window of the Tsuzuri browser)
#   powershell -NoProfile -ExecutionPolicy Bypass -File watch.ps1 -Start [-Seconds 30] [-Interval 1] [-Small] [-NoWait]
#                                                                  [-Area "x,y,w,h"] [-Until change|settle] [-All]
#       watches the screen for -Seconds (0.2 to 10 seconds between pictures), keeps only the frames that changed,
#       waits until the watch has ended and prints the record. -Small also keeps tiny changes (a blinking caret).
#       -NoWait returns at once (needed when -Seconds is over 90; then use -Status)
#       -Area watches only that rectangle (pixels of the whole picture). -Until change ends the watch as soon as
#       the picture has changed; -Until settle ends it once the picture has stayed the same for about a second.
#       -All keeps every frame, also the ones that did not change (3600 frames at most)
#   powershell -NoProfile -ExecutionPolicy Bypass -File watch.ps1 -Status
#       prints the record of the running watch, or of the last one
#   powershell -NoProfile -ExecutionPolicy Bypass -File watch.ps1 -Frame 2 [-Whole]
#       prints the path of the image of frame 2: only the part that changed, or with -Whole the whole screen
#   powershell -NoProfile -ExecutionPolicy Bypass -File watch.ps1 -Stop
#       stops the running watch and prints the record
#
# It sends one line to the editor through the pipe (TSUZURI_AI_PIPE, set for the claude of each conversation)
# and prints the answer. Exit code 1 when the editor refused. Answers travel as Base64 of UTF-8.
# A call that mixes modes or gives an option that the mode does not take fails before sending anything.
# Keep this file ASCII only: PowerShell 5.1 reads a script without BOM as the ANSI code page.

param(
    [switch]$Shot,
    [switch]$Start,
    [switch]$Status,
    [switch]$Stop,
    [int]$Frame,
    [int]$Seconds,
    [double]$Interval,
    [switch]$Small,
    [switch]$NoWait,
    [switch]$Whole,
    [int]$Ref,
    [string]$Area,
    [string]$Until,
    [switch]$All
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

function Fail([string]$message) { [Console]::Error.WriteLine($message); exit 1 }

$pipe = $env:TSUZURI_AI_PIPE
if (-not $pipe) { Fail 'TSUZURI_AI_PIPE is not set. Run this from claude in a conversation of the session switcher of Tsuzuri.' }

$usage = 'usage: -Shot [-Ref n | -Area "x,y,w,h"] | -Start [-Seconds N] [-Interval S] [-Small] [-NoWait] [-Area "x,y,w,h"] [-Until change|settle] [-All] | -Status | -Frame N [-Whole] | -Stop'
$hasFrame = $PSBoundParameters.ContainsKey('Frame')
$hasSeconds = $PSBoundParameters.ContainsKey('Seconds')
$hasInterval = $PSBoundParameters.ContainsKey('Interval')
$modes = 0
if ($Shot) { $modes++ }
if ($Start) { $modes++ }
if ($Status) { $modes++ }
if ($Stop) { $modes++ }
if ($hasFrame) { $modes++ }
if ($modes -ne 1) { Fail ('give exactly one of -Shot, -Start, -Status, -Frame, -Stop (nothing was sent). ' + $usage) }
if (($hasSeconds -or $hasInterval -or $Small -or $NoWait) -and -not $Start) { Fail ('-Seconds, -Interval, -Small and -NoWait go with -Start only (nothing was sent). ' + $usage) }
if ($Whole -and -not $hasFrame) { Fail ('-Whole goes with -Frame only (nothing was sent). ' + $usage) }
$hasRef = $PSBoundParameters.ContainsKey('Ref')
$hasArea = $PSBoundParameters.ContainsKey('Area')
$hasUntil = $PSBoundParameters.ContainsKey('Until')
if ($hasRef -and -not $Shot) { Fail ('-Ref goes with -Shot only (nothing was sent; to watch a part, take -Shot -Ref n first and give the rectangle of its answer to -Start -Area). ' + $usage) }
if ($hasArea -and -not ($Shot -or $Start)) { Fail ('-Area goes with -Shot and -Start only (nothing was sent). ' + $usage) }
if (($hasUntil -or $All) -and -not $Start) { Fail ('-Until and -All go with -Start only (nothing was sent). ' + $usage) }
if ($hasUntil -and $Until -ne 'change' -and $Until -ne 'settle') { Fail ('-Until is change or settle (nothing was sent). ' + $usage) }
if ($hasRef -and $hasArea) { Fail ('give -Ref or -Area, not both (nothing was sent). ' + $usage) }
if ($hasRef -and $Ref -lt 1) { Fail ('-Ref must be 1 or more: the number of a part in browser.ps1 -Read (nothing was sent). ' + $usage) }
if ($hasArea -and $Area -notmatch '^\s*[0-9]+\s*,\s*[0-9]+\s*,\s*[1-9][0-9]*\s*,\s*[1-9][0-9]*\s*$') { Fail ('-Area is "x,y,width,height" in pixels of the whole picture; x and y 0 or more, width and height 1 or more (nothing was sent). ' + $usage) }
if (-not $hasSeconds) { $Seconds = 30 }
if (-not $hasInterval) { $Interval = 1 }
if ($Start -and $Seconds -lt 1) { Fail ('-Seconds must be 1 or more; for one picture use -Shot (nothing was sent). ' + $usage) }
if ($Start -and -not $NoWait -and $Seconds -gt 90) { Fail ('-Seconds over 90 needs -NoWait (this call would wait longer than a command may run); then read the record with -Status (nothing was sent). ' + $usage) }

$tab = [char]9
if ($Shot -and $hasRef) {
    $request = 'watch-shot' + $tab + 'ref:' + $Ref
} elseif ($Shot -and $hasArea) {
    $request = 'watch-shot' + $tab + 'area:' + ($Area -replace '\s', '')
} elseif ($Shot) {
    $request = 'watch-start' + $tab + '0' + $tab + '1000' + $tab + '0'
} elseif ($Start) {
    $ms = [int][Math]::Round($Interval * 1000)
    $smallFlag = '0'
    if ($Small) { $smallFlag = '1' }
    if ($hasArea) { $smallFlag += ';area:' + ($Area -replace '\s', '') }
    if ($hasUntil) { $smallFlag += ';until:' + $Until }
    if ($All) { $smallFlag += ';all' }
    $request = 'watch-start' + $tab + $Seconds + $tab + $ms + $tab + $smallFlag
} elseif ($Status) {
    $request = 'watch-status'
} elseif ($Stop) {
    $request = 'watch-stop'
} else {
    $kind = 'part'
    if ($Whole) { $kind = 'whole' }
    $request = 'watch-frame' + $tab + $Frame + $tab + $kind
}

# Every request ends with the id of the conversation (MDEDITOR_AI_TAB): only the conversation that started a watch
# may read its record and frames, or stop it.
$me = [string]$env:MDEDITOR_AI_TAB
$request += $tab + $me

# Sends one request; returns the kind (ok, run, error) and the message.
function Ask([string]$line) {
    $client = New-Object System.IO.Pipes.NamedPipeClientStream('.', $pipe, [System.IO.Pipes.PipeDirection]::InOut)
    try {
        $client.Connect(5000)
        $writer = New-Object System.IO.StreamWriter($client, (New-Object System.Text.UTF8Encoding($false)))
        $writer.WriteLine($line)
        $writer.Flush()
        $reader = New-Object System.IO.StreamReader($client, [System.Text.Encoding]::UTF8)
        $answer = $reader.ReadLine()
    } catch {
        return @('error', ('could not reach the editor: ' + $_.Exception.Message))
    } finally {
        $client.Dispose()
    }
    if (-not $answer) { return @('error', 'no answer from the editor') }
    $parts = $answer.Split([char]9, 2)
    $message = ''
    if ($parts.Count -gt 1 -and $parts[1]) {
        try { $message = [System.Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($parts[1])) } catch { $message = $parts[1] }
    }
    return @($parts[0], $message)
}

$result = Ask $request
if ($result[0] -eq 'error') { Fail $result[1] }

# -Start without -NoWait: wait until the watch has ended, then print the record once.
if ($Start -and -not $NoWait -and $result[0] -eq 'run') {
    $deadline = (Get-Date).AddSeconds($Seconds + 25)
    $pause = 1000
    if ($hasUntil) { $pause = 300 }
    while ($true) {
        Start-Sleep -Milliseconds $pause
        $result = Ask ('watch-status' + $tab + $me)
        if ($result[0] -ne 'run') { break }
        if ((Get-Date) -gt $deadline) { break }
    }
    if ($result[0] -eq 'error') { Fail $result[1] }
}

[Console]::Out.WriteLine($result[1])
exit 0
