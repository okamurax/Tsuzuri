# Tsuzuri: the shared notebook (the "shared notebook" window opened from the side tabs), shared by the user and every conversation.
# One note is one Markdown file in the notebook folder. Adding a note only creates a new file; it never touches another note.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File note.ps1 -Add -Title "title" -Text "body"
#   powershell -NoProfile -ExecutionPolicy Bypass -File note.ps1 -Add -Title "title" -TextFile <file>
#       adds a note (the body is Markdown, without the title line; -TextFile reads it from a UTF-8 file)
#       and prints the file name and the full path of the new note
#   powershell -NoProfile -ExecutionPolicy Bypass -File note.ps1 -List
#       prints the notebook folder and every note (file name, title, date), newest first
#   powershell -NoProfile -ExecutionPolicy Bypass -File note.ps1 -Remove -Name "file name.md"
#       sends that note to the recycle bin (refused while it is open in the editor)
#
# To read a note, read its file in the notebook folder. To change a note, edit that file like any document of Tsuzuri.
#
# It sends one line to the editor through the pipe (TSUZURI_AI_PIPE, set for the claude of each conversation)
# and prints the answer. Exit code 1 when the editor refused. Texts and answers travel as Base64 of UTF-8.
# A call that mixes modes or gives an option that the mode does not take fails before sending anything.
# Keep this file ASCII only: PowerShell 5.1 reads a script without BOM as the ANSI code page.

param(
    [switch]$Add,
    [switch]$List,
    [switch]$Remove,
    [string]$Title,
    [string]$Text,
    [string]$TextFile,
    [string]$Name
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

function Fail([string]$message) { [Console]::Error.WriteLine($message); exit 1 }
function Encode([string]$value) { [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes([string]$value)) }

$pipe = $env:TSUZURI_AI_PIPE
if (-not $pipe) { Fail 'TSUZURI_AI_PIPE is not set. Run this from claude in a conversation of the session switcher of Tsuzuri.' }

$usage = 'usage: -Add -Title "title" (-Text "body" | -TextFile <file>) | -List | -Remove -Name "file name.md"'
$hasTitle = $PSBoundParameters.ContainsKey('Title')
$hasText = $PSBoundParameters.ContainsKey('Text')
$hasTextFile = $PSBoundParameters.ContainsKey('TextFile')
$hasName = $PSBoundParameters.ContainsKey('Name')
$modes = 0
if ($Add) { $modes++ }
if ($List) { $modes++ }
if ($Remove) { $modes++ }
if ($modes -ne 1) { Fail ('give exactly one of -Add, -List, -Remove (nothing was sent). ' + $usage) }
if (($hasTitle -or $hasText -or $hasTextFile) -and -not $Add) { Fail ('-Title, -Text and -TextFile go with -Add only (nothing was sent). ' + $usage) }
if ($Add -and -not $hasTitle) { Fail ('-Add needs -Title (nothing was sent). ' + $usage) }
if ($Add -and ($hasText -eq $hasTextFile)) { Fail ('-Add needs exactly one of -Text and -TextFile (nothing was sent). ' + $usage) }
if ($hasName -ne [bool]$Remove) { Fail ('-Name goes with -Remove, and -Remove needs -Name (nothing was sent). ' + $usage) }

$tab = [char]9
if ($List) {
    $request = 'note-list'
} elseif ($Add) {
    if ($hasTextFile) { $body = [System.IO.File]::ReadAllText($TextFile, [System.Text.Encoding]::UTF8) } else { $body = $Text }
    $request = 'note-add' + $tab + (Encode $Title) + $tab + (Encode $body)
} else {
    $request = 'note-remove' + $tab + (Encode $Name)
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
