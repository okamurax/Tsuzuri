# Tsuzuri: the sticky notes on the right of the session switcher, shared by the user and Claude.
# A note is text only. Notes are listed from the top; a new note goes to the bottom.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File sticky.ps1 -Add "text"
#       adds a note at the bottom and prints its number
#   powershell -NoProfile -ExecutionPolicy Bypass -File sticky.ps1 -AddFile <file>
#       the same, with the text (several lines) read from a UTF-8 file
#   powershell -NoProfile -ExecutionPolicy Bypass -File sticky.ps1 -List
#       prints every note in full, from the top, with its number
#   powershell -NoProfile -ExecutionPolicy Bypass -File sticky.ps1 -Set -Id 3 -Text "text"      (or -TextFile <file>)
#       replaces the text of note 3
#   powershell -NoProfile -ExecutionPolicy Bypass -File sticky.ps1 -Remove -Id 3
#       deletes note 3
#   powershell -NoProfile -ExecutionPolicy Bypass -File sticky.ps1 -Move -Id 3 -To 1
#       moves note 3 to the given place from the top (1 is the top)
#
# -Id is the number shown as "note 3" in the current state and in -List. It is not the place in the list,
# and a number is never used again after its note is deleted.
#
# It sends one line to the editor through the pipe (TSUZURI_AI_PIPE, set for the claude of each conversation)
# and prints the answer. Exit code 1 when the editor refused. Texts and answers travel as Base64 of UTF-8.
# A call that mixes modes or gives an option that the mode does not take fails before sending anything.
# Keep this file ASCII only: PowerShell 5.1 reads a script without BOM as the ANSI code page.

param(
    [string]$Add,
    [string]$AddFile,
    [switch]$List,
    [switch]$Set,
    [switch]$Remove,
    [switch]$Move,
    [int]$Id,
    [string]$Text,
    [string]$TextFile,
    [int]$To
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

function Fail([string]$message) { [Console]::Error.WriteLine($message); exit 1 }
function Encode([string]$value) { [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes([string]$value)) }

$pipe = $env:TSUZURI_AI_PIPE
if (-not $pipe) { Fail 'TSUZURI_AI_PIPE is not set. Run this from claude in a conversation of the session switcher of Tsuzuri.' }

$usage = 'usage: -Add "text" | -AddFile <file> | -List | -Set -Id N (-Text "text" | -TextFile <file>) | -Remove -Id N | -Move -Id N -To PLACE'
$hasAdd = $PSBoundParameters.ContainsKey('Add')
$hasAddFile = $PSBoundParameters.ContainsKey('AddFile')
$hasText = $PSBoundParameters.ContainsKey('Text')
$hasTextFile = $PSBoundParameters.ContainsKey('TextFile')
$hasId = $PSBoundParameters.ContainsKey('Id')
$hasTo = $PSBoundParameters.ContainsKey('To')
$modes = 0
if ($hasAdd) { $modes++ }
if ($hasAddFile) { $modes++ }
if ($List) { $modes++ }
if ($Set) { $modes++ }
if ($Remove) { $modes++ }
if ($Move) { $modes++ }
if ($modes -ne 1) { Fail ('give exactly one of -Add, -AddFile, -List, -Set, -Remove, -Move (nothing was sent). ' + $usage) }
if (($Set -or $Remove -or $Move) -and -not $hasId) { Fail ('-Set, -Remove and -Move need -Id (nothing was sent). ' + $usage) }
if ($hasId -and -not ($Set -or $Remove -or $Move)) { Fail ('-Id goes with -Set, -Remove or -Move only (nothing was sent). ' + $usage) }
if (($hasText -or $hasTextFile) -and -not $Set) { Fail ('-Text and -TextFile go with -Set only; to add a note use -Add or -AddFile (nothing was sent). ' + $usage) }
if ($Set -and ($hasText -eq $hasTextFile)) { Fail ('-Set needs exactly one of -Text and -TextFile (nothing was sent). ' + $usage) }
if ($hasTo -ne [bool]$Move) { Fail ('-To goes with -Move, and -Move needs -To (nothing was sent). ' + $usage) }

$tab = [char]9
if ($List) {
    $request = 'sticky-list'
} elseif ($hasAdd -or $hasAddFile) {
    if ($hasAddFile) { $body = [System.IO.File]::ReadAllText($AddFile, [System.Text.Encoding]::UTF8) } else { $body = $Add }
    $request = 'sticky-add' + $tab + (Encode $body)
} elseif ($Set) {
    if ($hasTextFile) { $body = [System.IO.File]::ReadAllText($TextFile, [System.Text.Encoding]::UTF8) } else { $body = $Text }
    $request = 'sticky-set' + $tab + $Id + $tab + (Encode $body)
} elseif ($Remove) {
    $request = 'sticky-remove' + $tab + $Id
} else {
    $request = 'sticky-move' + $tab + $Id + $tab + $To
}

$client = New-Object System.IO.Pipes.NamedPipeClientStream('.', $pipe, [System.IO.Pipes.PipeDirection]::InOut)
try {
    $client.Connect(5000)
    $writer = New-Object System.IO.StreamWriter($client, (New-Object System.Text.UTF8Encoding($false)))
    $writer.WriteLine($request)
    $writer.Flush()
    $reader = New-Object System.IO.StreamReader($client, [System.Text.Encoding]::UTF8)
    $answer = $reader.ReadLine()
} catch {
    Fail ('could not reach the editor: ' + $_.Exception.Message)
} finally {
    $client.Dispose()
}

if (-not $answer) { Fail 'no answer from the editor' }
$parts = $answer.Split([char]9, 2)
$message = ''
if ($parts.Count -gt 1 -and $parts[1]) {
    try { $message = [System.Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($parts[1])) } catch { $message = $parts[1] }
}
if ($parts[0] -eq 'ok') { [Console]::Out.WriteLine($message); exit 0 }
Fail $message
