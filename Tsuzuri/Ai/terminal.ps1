# Tsuzuri: the shared terminals (T1, T2, ...) in the shared terminals window (a side tab), used by the user and Claude (SPEC 19).
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File terminal.ps1 -Type "show status"
#       puts the text in the input line of the terminal, without Enter (the user presses Enter)
#   powershell -NoProfile -ExecutionPolicy Bypass -File terminal.ps1 -TypeFile <file>
#       the same, with the text (several lines) read from a UTF-8 file
#   -Enter (with -Type or -TypeFile): also presses Enter (runs it). Needs -Terminal. It is refused unless the last line of the
#       terminal is a bare prompt. Several lines are always sent one by one, each after the prompt has come back; the rest is
#       not sent when the program asks for a password or (Y/N), when no prompt comes back in 30 seconds, or when the user stops it
#   -Lines (with -Type or -TypeFile, without -Enter): several lines are placed one by one (never as one paste). For network devices
#   powershell -NoProfile -ExecutionPolicy Bypass -File terminal.ps1 -Read
#       writes everything the terminal keeps (up to 10000 lines) to a file and prints its path
#   powershell -NoProfile -ExecutionPolicy Bypass -File terminal.ps1 -Open
#       shows the terminal (starts PowerShell in it if needed) and waits until it runs. It does not take the keyboard
#   -Terminal T1 (with -Type, -TypeFile, -Read, -Open): which terminal, for a conversation of the session switcher.
#       The shared terminals window has terminals T1, T2, .... Not needed when there is only one (but always needed with -Enter).
#   -Open -New: makes another terminal in the shared terminals window and prints its name
#
# It sends one line to the editor through the pipe of the window (TSUZURI_AI_PIPE, set for the claude of each conversation)
# and prints the answer. Exit code 1 when the editor refused.
# The line ends with the id of the conversation (MDEDITOR_AI_TAB), the name of the terminal (-Terminal) and, for -Open,
# 'new' (-New) or, for -Type, 'enter' (-Enter) and 'lines' (-Lines), separated by tabs (2026-12-08). Empty when not given.
# A call that mixes modes or gives an option that the mode does not take fails before sending anything.
# Keep this file ASCII only: PowerShell 5.1 reads a script without BOM as the ANSI code page.

param(
    [string]$Type,
    [string]$TypeFile,
    [switch]$Read,
    [switch]$Open,
    [string]$Terminal,
    [switch]$New,
    [switch]$Enter,
    [switch]$Lines
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

function Fail([string]$message) { [Console]::Error.WriteLine($message); exit 1 }

$pipe = $env:TSUZURI_AI_PIPE
if (-not $pipe) { Fail 'TSUZURI_AI_PIPE is not set. Run this from claude in a conversation of the session switcher of Tsuzuri (a conversation started before this feature needs a restart).' }

$usage = 'usage: -Type "text" [-Enter | -Lines] | -TypeFile <file> [-Enter | -Lines] | -Read | -Open [-New], with -Terminal T1 to choose a terminal (always needed with -Enter)'
$hasType = $PSBoundParameters.ContainsKey('Type')
$hasFile = $PSBoundParameters.ContainsKey('TypeFile')
$modes = 0
if ($Open) { $modes++ }
if ($Read) { $modes++ }
if ($hasType) { $modes++ }
if ($hasFile) { $modes++ }
if ($modes -ne 1) { Fail ('give exactly one of -Type, -TypeFile, -Read, -Open (nothing was sent). ' + $usage) }
if ($New -and -not $Open) { Fail ('-New goes with -Open only (nothing was sent). ' + $usage) }
if ($New -and $Terminal) { Fail ('-Open -New makes a new terminal, so it does not take -Terminal (nothing was sent). ' + $usage) }
if (($Enter -or $Lines) -and ($Open -or $Read)) { Fail ('-Enter and -Lines go with -Type or -TypeFile only (nothing was sent). ' + $usage) }
if ($Enter -and $Lines) { Fail ('-Enter already sends several lines one by one, so do not add -Lines (nothing was sent). ' + $usage) }
if ($Enter -and -not $Terminal) { Fail ('-Enter needs -Terminal with the name shown in the current state, such as T1 (nothing was sent). ' + $usage) }

if ($Open) {
    $request = 'shell-open'
} elseif ($Read) {
    $request = 'shell-dump'
} else {
    if ($hasFile) { $text = [System.IO.File]::ReadAllText($TypeFile, [System.Text.Encoding]::UTF8) }
    else { $text = $Type }
    $request = 'shell-type' + [char]9 + [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes($text))
}
$request += [char]9 + [string]$env:MDEDITOR_AI_TAB + [char]9 + [string]$Terminal
if ($Open -and $New) { $request += [char]9 + 'new' }
elseif ($hasType -or $hasFile) {
    $request += [char]9
    if ($Enter) { $request += 'enter' }
    if ($Lines) { $request += [char]9 + 'lines' }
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
$message = if ($parts.Count -gt 1) { $parts[1] } else { '' }
if ($parts[0] -eq 'ok') { [Console]::Out.WriteLine($message); exit 0 }
Fail $message
