# Tsuzuri: operate (mouse and keyboard) the target the user has chosen with the buttons on the "screen" row under the
# terminal of a conversation in the session switcher: either one window itself, or the area of the display where that
# window was when it was chosen. Works from the moment the user chooses until the user presses the stop button there.
# Every call acts once, waits a moment, and prints what changed on the screen (the path of an image to read).
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File operate.ps1 -Look
#       no action: prints the path of a picture of the whole area now, and its size (width x height)
#   ... -Click -X 300 -Y 200 -Width 1568 -Height 882 [-Right] [-Double] [-Mods "cmd+shift"]
#   ... -Move -X 300 -Y 200 -Width 1568 -Height 882
#   ... -Drag -X 300 -Y 200 -ToX 500 -ToY 200 -Width 1568 -Height 882
#   ... -Scroll -X 300 -Y 200 -Lines 5 -Width 1568 -Height 882        (positive: down; -Across for sideways)
#   ... -Type "text"            (or -TypeFile <UTF-8 file>; a line break presses Return)
#   ... -Key enter              (or "cmd+a", "shift+tab", ... : modifiers joined with +, the key last)
#   common: [-Wait 0.6] seconds to wait before looking at the result (0 to 5), [-Whole] return the whole screen
#
# -X/-Y are pixels from the top left of the WHOLE picture; -Width/-Height are the size of that whole picture
# (printed by every answer). When an answer gives only the changed part, add its left/top offset to positions in it.
#
# It sends one line to the editor through the pipe (TSUZURI_AI_PIPE, set for the claude of each conversation)
# and prints the answer. Exit code 1 when refused. Texts and answers travel as Base64 of UTF-8.
# A call that mixes modes or gives an option that the mode does not take fails before sending anything.
# Keep this file ASCII only: PowerShell 5.1 reads a script without BOM as the ANSI code page.

param(
    [switch]$Look,
    [switch]$Click,
    [switch]$Move,
    [switch]$Drag,
    [switch]$Scroll,
    [string]$Type,
    [string]$TypeFile,
    [string]$Key,
    [int]$X,
    [int]$Y,
    [int]$ToX,
    [int]$ToY,
    [int]$Width,
    [int]$Height,
    [int]$Lines,
    [int]$Across,
    [switch]$Right,
    [switch]$Double,
    [string]$Mods,
    [double]$Wait,
    [switch]$Whole
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

function Fail([string]$message) { [Console]::Error.WriteLine($message); exit 1 }
function Encode([string]$value) { [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes([string]$value)) }
function Has([string]$name) { $script:bound.ContainsKey($name) }

$pipe = $env:TSUZURI_AI_PIPE
if (-not $pipe) { Fail 'TSUZURI_AI_PIPE is not set. Run this from claude in a conversation of the session switcher of Tsuzuri.' }
$owner = $env:MDEDITOR_AI_TAB

$bound = $PSBoundParameters
$usage = 'usage: -Look | -Click -X -Y -Width -Height [-Right] [-Double] [-Mods m] | -Move -X -Y -Width -Height | -Drag -X -Y -ToX -ToY -Width -Height | -Scroll -X -Y (-Lines n | -Across n) -Width -Height | -Type "text" | -TypeFile <file> | -Key name ; common: [-Wait s] [-Whole]'
$modes = 0
if ($Look) { $modes++ }
if ($Click) { $modes++ }
if ($Move) { $modes++ }
if ($Drag) { $modes++ }
if ($Scroll) { $modes++ }
if (Has 'Type') { $modes++ }
if (Has 'TypeFile') { $modes++ }
if (Has 'Key') { $modes++ }
if ($modes -ne 1) { Fail ('give exactly one of -Look, -Click, -Move, -Drag, -Scroll, -Type, -TypeFile, -Key (nothing was done). ' + $usage) }
$positional = $Click -or $Move -or $Drag -or $Scroll
if ($positional -and -not ((Has 'X') -and (Has 'Y') -and (Has 'Width') -and (Has 'Height'))) { Fail ('this action needs -X, -Y, -Width and -Height (nothing was done). ' + $usage) }
if (-not $positional -and ((Has 'X') -or (Has 'Y') -or (Has 'Width') -or (Has 'Height'))) { Fail ('-X, -Y, -Width and -Height go with -Click, -Move, -Drag, -Scroll only (nothing was done). ' + $usage) }
if (((Has 'ToX') -or (Has 'ToY')) -and -not $Drag) { Fail ('-ToX and -ToY go with -Drag only (nothing was done). ' + $usage) }
if ($Drag -and -not ((Has 'ToX') -and (Has 'ToY'))) { Fail ('-Drag needs -ToX and -ToY (nothing was done). ' + $usage) }
if (((Has 'Lines') -or (Has 'Across')) -and -not $Scroll) { Fail ('-Lines and -Across go with -Scroll only (nothing was done). ' + $usage) }
if ($Scroll -and -not ((Has 'Lines') -or (Has 'Across'))) { Fail ('-Scroll needs -Lines or -Across (nothing was done). ' + $usage) }
if (($Right -or $Double -or (Has 'Mods')) -and -not $Click) { Fail ('-Right, -Double and -Mods go with -Click only (nothing was done). ' + $usage) }
if ($Right -and $Double) { Fail ('-Right and -Double do not go together (nothing was done). ' + $usage) }
if ($Look -and ((Has 'Wait') -or $Whole)) { Fail ('-Look takes no other option (nothing was done). ' + $usage) }

$waitText = ''
if (Has 'Wait') {
    if ($Wait -lt 0 -or $Wait -gt 5) { Fail ('-Wait is 0 to 5 seconds (nothing was done). ' + $usage) }
    $waitText = [string][int][Math]::Round($Wait * 1000)
}
$wholeText = '0'
if ($Whole) { $wholeText = '1' }

$tab = [char]9
# a line break in -Key or -Mods would cut the request short (the pipe reads one line): refuse before sending
foreach ($value in @($Key, $Mods)) { if ($value -and ($value.IndexOf([char]10) -ge 0 -or $value.IndexOf([char]13) -ge 0)) { Fail ('-Key and -Mods take no line break (nothing was done). ' + $usage) } }
if ($Look) { $kind = 'look'; $rest = @() }
elseif ($Click) {
    $button = 'left'; if ($Right) { $button = 'right' }
    $count = 1; if ($Double) { $count = 2 }
    $kind = 'click'; $rest = @($X, $Y, $button, $count, $Mods)
}
elseif ($Move) { $kind = 'move'; $rest = @($X, $Y) }
elseif ($Drag) { $kind = 'drag'; $rest = @($X, $Y, $ToX, $ToY) }
elseif ($Scroll) { $kind = 'scroll'; $rest = @($X, $Y, $Across, $Lines) }
elseif (Has 'Key') { $kind = 'key'; $rest = @($Key) }
else {
    if (Has 'TypeFile') { $body = [System.IO.File]::ReadAllText($TypeFile, [System.Text.Encoding]::UTF8) } else { $body = $Type }
    $kind = 'type'; $rest = @((Encode $body))
}
$fields = @('act', $kind, $owner, $Width, $Height, $waitText, $wholeText) + $rest
$request = ($fields | ForEach-Object { ([string]$_).Replace([string]$tab, ' ') }) -join $tab

$client = New-Object System.IO.Pipes.NamedPipeClientStream('.', $pipe, [System.IO.Pipes.PipeDirection]::InOut)
try {
    $client.Connect(5000)
    $writer = New-Object System.IO.StreamWriter($client, (New-Object System.Text.UTF8Encoding($false)))
    $writer.WriteLine($request)
    $writer.Flush()
    $reader = New-Object System.IO.StreamReader($client, [System.Text.Encoding]::UTF8)
    $answer = $reader.ReadLine()
} catch {
    Fail ('could not reach the editor (it is not known whether the action was done; look at the screen again): ' + $_.Exception.Message)
} finally {
    $client.Dispose()
}

if (-not $answer) { Fail 'no answer from the editor (it is not known whether the action was done; look at the screen again)' }
$parts = $answer.Split([char]9, 2)
$message = ''
if ($parts.Count -gt 1 -and $parts[1]) {
    try { $message = [System.Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($parts[1])) } catch { $message = $parts[1] }
}
if ($parts[0] -eq 'ok') { [Console]::Out.WriteLine($message); exit 0 }
Fail $message
