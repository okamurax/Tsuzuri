# Tsuzuri: read a PDF that the user has open in the PDF viewer of Tsuzuri (the "PDF" side tab).
# It only reads: it cannot open, close, turn pages of, or change a PDF. A PDF in a place the user keeps from AI is refused.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File pdf.ps1 -List
#       list the PDFs open in the viewer (path, number of pages, page shown)
#   ... -Text [-Pages '3-5'] [-File 'C:\path\file.pdf']
#       the text of the pages, as extracted from the PDF (written to a file; the answer gives its path).
#       -Pages is one page ('3') or a range ('3-5'); without it, the page shown in the viewer.
#   ... -Image [-Page 3] [-Area 'left,top,right,bottom'] [-File 'C:\path\file.pdf']
#       one page rendered as a PNG (written to a file; the answer gives its path). Without -Page, the page shown.
#       -Area takes a part of the page, in percent of the page (top-left is 0,0; bottom-right is 100,100),
#       rendered larger: use it to read small print, a table or a figure.
#   -File picks one of the open PDFs by its path (as written in the state); without it, the PDF of the tab shown.
#   Page numbers count from 1 at the first page of the file (they may differ from the numbers printed on the pages).
#
# It sends one line to the editor through the pipe (TSUZURI_AI_PIPE, set for the claude of each conversation)
# and prints the answer. Exit code 1 when refused. Texts and answers travel as Base64 of UTF-8.
# A call that mixes modes or gives an option that the mode does not take fails before sending anything.
# Keep this file ASCII only: PowerShell 5.1 reads a script without BOM as the ANSI code page.

param(
    [switch]$List,
    [switch]$Text,
    [switch]$Image,
    [string]$Pages,
    [string]$Page,
    [string]$Area,
    [string]$File
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

function Fail([string]$message) { [Console]::Error.WriteLine($message); exit 1 }
function Encode([string]$value) { [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes([string]$value)) }
function Has([string]$name) { $script:bound.ContainsKey($name) }

$pipe = $env:TSUZURI_AI_PIPE
if (-not $pipe) { Fail 'TSUZURI_AI_PIPE is not set (nothing was done). Run this from claude in a conversation of the session switcher of Tsuzuri.' }
$tab = $env:MDEDITOR_AI_TAB

$bound = $PSBoundParameters
$usage = "usage: -List | -Text [-Pages '3' or '3-5'] [-File path] | -Image [-Page n] [-Area 'left,top,right,bottom' in percent] [-File path]"
$modes = 0
foreach ($mode in @('List', 'Text', 'Image')) { if (Has $mode) { $modes++ } }
if ($modes -ne 1) { Fail ('give exactly one of -List, -Text, -Image (nothing was done). ' + $usage) }
if ((Has 'Pages') -and -not $Text) { Fail ('-Pages goes with -Text only; -Image takes -Page (nothing was done). ' + $usage) }
if (((Has 'Page') -or (Has 'Area')) -and -not $Image) { Fail ('-Page and -Area go with -Image only; -Text takes -Pages (nothing was done). ' + $usage) }
if ((Has 'File') -and $List) { Fail ('-File does not go with -List (nothing was done). ' + $usage) }
if ((Has 'Pages') -and ($Pages -notmatch '^\s*\d+\s*(-\s*\d+\s*)?$')) { Fail ("-Pages is one page ('3') or a range ('3-5') (nothing was done). " + $usage) }
if ((Has 'Page') -and ($Page -notmatch '^\s*\d+\s*$')) { Fail ('-Page is one page number (nothing was done). ' + $usage) }

$pairs = @()
function Add([string]$key, [string]$value) {
    if ($value -match "[`r`n]") { Fail ('a value must be one line (nothing was done). ' + $usage) }
    $script:pairs += ($key + '=' + $value)
}
if ($List) { $kind = 'list' }
elseif ($Text) {
    $kind = 'text'
    if (Has 'Pages') { Add 'pages' ($Pages -replace '\s', '') }
}
elseif ($Image) {
    $kind = 'image'
    if (Has 'Page') { Add 'page' ($Page -replace '\s', '') }
    if (Has 'Area') { Add 'area' $Area }
}
if (Has 'File') { Add 'file' $File }

$sep = [char]9
$line = (@('pdf', $kind, ([string]$tab).Replace([string]$sep, ' '), (Encode ($pairs -join "`n")))) -join $sep

$client = New-Object System.IO.Pipes.NamedPipeClientStream('.', $pipe, [System.IO.Pipes.PipeDirection]::InOut)
try {
    $client.Connect(5000)
    $writer = New-Object System.IO.StreamWriter($client, (New-Object System.Text.UTF8Encoding($false)))
    $writer.WriteLine($line)
    $writer.Flush()
    $reader = New-Object System.IO.StreamReader($client, [System.Text.Encoding]::UTF8)
    $answer = $reader.ReadLine()
} catch {
    Fail ('could not reach the editor (nothing was changed): ' + $_.Exception.Message)
} finally {
    $client.Dispose()
}

if (-not $answer) { Fail 'no answer from the editor (nothing was changed)' }
$parts = $answer.Split([char]9, 2)
$message = ''
if ($parts.Count -gt 1 -and $parts[1]) {
    try { $message = [System.Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($parts[1])) } catch { $message = $parts[1] }
}
if ($parts[0] -eq 'ok') { [Console]::Out.WriteLine($message); exit 0 }
Fail $message
