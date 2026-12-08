# Tsuzuri: the shared terminals (T1, T2, ...) on the right of the session switcher, used by the user and Claude (SPEC 19).
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File terminal.ps1 -Type "show status"
#       puts the text in the input line of the terminal, without Enter (the user presses Enter)
#   powershell -NoProfile -ExecutionPolicy Bypass -File terminal.ps1 -TypeFile <file>
#       the same, with the text (several lines) read from a UTF-8 file
#   -Enter (with -Type or -TypeFile): also presses Enter (runs it). Several lines that the program cannot take as one paste
#       are sent one by one, each after the output has settled
#   powershell -NoProfile -ExecutionPolicy Bypass -File terminal.ps1 -Read
#       writes everything the terminal keeps (up to 10000 lines) to a file and prints its path
#   powershell -NoProfile -ExecutionPolicy Bypass -File terminal.ps1 -Open
#       shows the terminal (starts PowerShell in it if needed) and waits until it runs. It does not take the keyboard
#   -Terminal T1 (with -Type, -TypeFile, -Read, -Open): which terminal, for a conversation of the session switcher.
#       The session switcher has terminals T1, T2, ... on its right. Not needed when there is only one.
#   -Open -New: makes another terminal in the session switcher and prints its name
#
# It sends one line to the editor through the pipe of the window (TSUZURI_AI_PIPE, set for the claude of each conversation)
# and prints the answer. Exit code 1 when the editor refused.
# The line ends with the id of the conversation (MDEDITOR_AI_TAB), the name of the terminal (-Terminal) and, for -Open,
# 'new' (-New) or, for -Type, 'enter' (-Enter), separated by tabs (2026-12-08). Empty when not given.
# Keep this file ASCII only: PowerShell 5.1 reads a script without BOM as the ANSI code page.

param(
    [string]$Type,
    [string]$TypeFile,
    [switch]$Read,
    [switch]$Open,
    [string]$Terminal,
    [switch]$New,
    [switch]$Enter
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

function Fail([string]$message) { [Console]::Error.WriteLine($message); exit 1 }

$pipe = $env:TSUZURI_AI_PIPE
if (-not $pipe) { Fail 'TSUZURI_AI_PIPE is not set. Run this from claude in a conversation of the session switcher of Tsuzuri (a conversation started before this feature needs a restart).' }

if ($Open) {
    $request = 'shell-open'
} elseif ($Read) {
    $request = 'shell-dump'
} else {
    if ($TypeFile) { $text = [System.IO.File]::ReadAllText($TypeFile, [System.Text.Encoding]::UTF8) }
    elseif ($PSBoundParameters.ContainsKey('Type')) { $text = $Type }
    else { Fail 'usage: -Type "text" [-Enter] | -TypeFile <file> [-Enter] | -Read | -Open [-New], with -Terminal T1 to choose a terminal of the session switcher' }
    $request = 'shell-type' + [char]9 + [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes($text))
}
$request += [char]9 + [string]$env:MDEDITOR_AI_TAB + [char]9 + [string]$Terminal
if ($Open -and $New) { $request += [char]9 + 'new' }
elseif (-not $Open -and -not $Read -and $Enter) { $request += [char]9 + 'enter' }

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
$message = if ($parts.Count -gt 1) { $parts[1] } else { '' }
if ($parts[0] -eq 'ok') { [Console]::Out.WriteLine($message); exit 0 }
Fail $message
