# Tsuzuri: read and operate the page in the browser of Tsuzuri (the "browser" side tab), while the user has handed
# it over with the "AI" button next to its address bar. Works until the user presses the stop button there.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File browser.ps1 -Read [-From 20000]
#       the address, the title, the text of the page (20000 characters from -From), and the numbered parts that
#       can be pressed or filled. The numbers belong to this reading: read again after the page changes.
#   ... -Click -Ref 12 [-Double]            press part 12
#   ... -Fill -Ref 13 -Text "words"         replace what is in the field 13 (or -TextFile <UTF-8 file>)
#   ... -Select -Ref 14 -Choice "label"     choose the option with this label (or value) in the select box 14
#   ... -Key enter                          press a key where the focus is (enter, tab, escape, backspace, delete,
#                                           space, up, down, left, right, pageup, pagedown, home, end)
#   ... -Scroll -Pages 1                    scroll by screens (negative: up)
#   ... -Go "https://example.com/"          open an address (http and https only)
#   ... -Back                               go back to the previous page
#   ... -Tabs                               list the tabs (number, title, address; the front one is acted on)
#   ... -Tab 3                              bring tab 3 to the front (then -Read again)
#
# Developer tools (for Claude only; recorded from the moment the user hands the page over):
#   ... -Net [-Filter "words"] [-From n]    the recorded requests (method, status, type, MIME, size, time, address)
#   ... -Net -Request 7 [-From n]           headers, sent data and the returned body of request 7 (secrets hidden)
#   ... -Net -Save 7                        save the returned body of request 7 to a file and print its path
#   ... -Net -Clear                         forget the recorded requests
#   ... -Console [-From n]                  console messages and page errors
#   ... -Dom [-Selector "css"] [-Depth 6]   the element tree (from body, or from the first match)
#   ... -Html -Selector "css" [-From n]     the outer HTML of the first match
#
# Page changes analysed by Tsuzuri (the parts are matched by number, not guessed; kept while the page is handed over):
#   ... -Snap [-Selector "css"]             keep the tree of the front tab now (snapshot n)
#   ... -Diff -Base n [-Target m]           what changed from snapshot n to snapshot m (or to now)
#   ... -Record -Every 60 -Duration 600 [-After 0] [-Selector "css"]
#                                           keep taking the tree every 60 seconds for 600 seconds (record n)
#   ... -Record -Id n [-From k]             the changes of record n, interval by interval (also while it runs)
#   ... -Record -Id n -Stop                 stop record n
#   ... -Changes                            list the snapshots and records
#
# It sends one line to the editor through the pipe (TSUZURI_AI_PIPE, set for the claude of each conversation)
# and prints the answer. Exit code 1 when refused. Texts and answers travel as Base64 of UTF-8.
# A call that mixes modes or gives an option that the mode does not take fails before sending anything.
# Keep this file ASCII only: PowerShell 5.1 reads a script without BOM as the ANSI code page.

param(
    [switch]$Read,
    [int]$From,
    [switch]$Click,
    [switch]$Double,
    [switch]$Fill,
    [string]$Text,
    [string]$TextFile,
    [switch]$Select,
    [string]$Choice,
    [string]$Key,
    [switch]$Scroll,
    [double]$Pages,
    [string]$Go,
    [switch]$Back,
    [int]$Ref,
    [switch]$Net,
    [string]$Filter,
    [int]$Request,
    [int]$Save,
    [switch]$Clear,
    [switch]$Console,
    [switch]$Dom,
    [string]$Selector,
    [int]$Depth,
    [switch]$Html,
    [switch]$Tabs,
    [int]$Tab,
    [switch]$Snap,
    [switch]$Diff,
    [int]$Base,
    [int]$Target,
    [switch]$Record,
    [int]$Every,
    [int]$Duration,
    [int]$After,
    [int]$Id,
    [switch]$Stop,
    [switch]$Changes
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
$usage = 'usage: -Read [-From n] | -Click -Ref n [-Double] | -Fill -Ref n (-Text "words" | -TextFile <file>) | -Select -Ref n -Choice "label" | -Key name | -Scroll -Pages n | -Go "address" | -Back | -Net [-Filter "words"] [-From n] | -Net -Request n [-From n] | -Net -Save n | -Net -Clear | -Console [-From n] | -Dom [-Selector "css"] [-Depth n] | -Html -Selector "css" [-From n] | -Tabs | -Tab n | -Snap [-Selector "css"] | -Diff -Base n [-Target m] | -Record -Every s -Duration s [-After s] [-Selector "css"] | -Record -Id n [-From k] | -Record -Id n -Stop | -Changes'
$modes = 0
foreach ($mode in @('Read', 'Click', 'Fill', 'Select', 'Key', 'Scroll', 'Go', 'Back', 'Net', 'Console', 'Dom', 'Html', 'Tabs', 'Tab', 'Snap', 'Diff', 'Record', 'Changes')) { if (Has $mode) { $modes++ } }
if ($modes -ne 1) { Fail ('give exactly one of -Read, -Click, -Fill, -Select, -Key, -Scroll, -Go, -Back, -Net, -Console, -Dom, -Html, -Tabs, -Tab, -Snap, -Diff, -Record, -Changes (nothing was done). ' + $usage) }
$needsRef = $Click -or $Fill -or $Select
if ($needsRef -and -not (Has 'Ref')) { Fail ('this action needs -Ref (the number from -Read) (nothing was done). ' + $usage) }
if (-not $needsRef -and (Has 'Ref')) { Fail ('-Ref goes with -Click, -Fill, -Select only (nothing was done). ' + $usage) }
if ((Has 'From') -and -not ($Read -or $Net -or $Console -or $Html -or ($Record -and (Has 'Id')))) { Fail ('-From goes with -Read, -Net, -Console, -Html, -Record -Id only (nothing was done). ' + $usage) }
if ($Double -and -not $Click) { Fail ('-Double goes with -Click only (nothing was done). ' + $usage) }
if (((Has 'Text') -or (Has 'TextFile')) -and -not $Fill) { Fail ('-Text and -TextFile go with -Fill only (nothing was done). ' + $usage) }
if ($Fill -and -not ((Has 'Text') -xor (Has 'TextFile'))) { Fail ('-Fill needs one of -Text and -TextFile (nothing was done). ' + $usage) }
if ((Has 'Choice') -and -not $Select) { Fail ('-Choice goes with -Select only (nothing was done). ' + $usage) }
if ($Select -and -not (Has 'Choice')) { Fail ('-Select needs -Choice (nothing was done). ' + $usage) }
if ((Has 'Pages') -and -not $Scroll) { Fail ('-Pages goes with -Scroll only (nothing was done). ' + $usage) }
if ($Scroll -and -not (Has 'Pages')) { Fail ('-Scroll needs -Pages (nothing was done). ' + $usage) }
if (((Has 'Filter') -or (Has 'Request') -or (Has 'Save') -or $Clear) -and -not $Net) { Fail ('-Filter, -Request, -Save, -Clear go with -Net only (nothing was done). ' + $usage) }
$netParts = 0
foreach ($part in @('Filter', 'Request', 'Save', 'Clear')) { if (Has $part) { $netParts++ } }
if ($netParts -gt 1) { Fail ('give at most one of -Filter, -Request, -Save, -Clear with -Net (nothing was done). ' + $usage) }
if ((Has 'From') -and $Net -and ((Has 'Save') -or $Clear)) { Fail ('-From does not go with -Net -Save or -Net -Clear (nothing was done). ' + $usage) }
if ((Has 'Selector') -and -not ($Dom -or $Html -or $Snap -or ($Record -and -not (Has 'Id')))) { Fail ('-Selector goes with -Dom, -Html, -Snap and the start of -Record only (nothing was done). ' + $usage) }
if (((Has 'Base') -or (Has 'Target')) -and -not $Diff) { Fail ('-Base and -Target go with -Diff only (nothing was done). ' + $usage) }
if ($Diff -and -not (Has 'Base')) { Fail ('-Diff needs -Base (the snapshot number from -Snap) (nothing was done). ' + $usage) }
if (((Has 'Every') -or (Has 'Duration') -or (Has 'After') -or (Has 'Id') -or $Stop) -and -not $Record) { Fail ('-Every, -Duration, -After, -Id, -Stop go with -Record only (nothing was done). ' + $usage) }
if ($Record -and (Has 'Id') -and ((Has 'Every') -or (Has 'Duration') -or (Has 'After'))) { Fail ('-Record -Id reads or stops a record; -Every, -Duration, -After start a new one (nothing was done). ' + $usage) }
if ($Record -and -not (Has 'Id') -and -not ((Has 'Every') -and (Has 'Duration'))) { Fail ('-Record needs -Every and -Duration to start, or -Id to read or stop (nothing was done). ' + $usage) }
if ($Stop -and -not (Has 'Id')) { Fail ('-Stop needs -Id (nothing was done). ' + $usage) }
if ($Stop -and (Has 'From')) { Fail ('-From does not go with -Stop (nothing was done). ' + $usage) }
if ((Has 'Depth') -and -not $Dom) { Fail ('-Depth goes with -Dom only (nothing was done). ' + $usage) }
if ($Html -and -not (Has 'Selector')) { Fail ('-Html needs -Selector (a CSS selector such as "main" or "#id") (nothing was done). ' + $usage) }

$argument = ''
$option = ''
if ($Read) { $kind = 'read'; $argument = [string]$From }
elseif ($Click) { $kind = 'click'; $option = [string]$Ref; if ($Double) { $argument = 'double' } }
elseif ($Fill) {
    if (Has 'TextFile') {
        try { $body = [System.IO.File]::ReadAllText($TextFile, [System.Text.Encoding]::UTF8) }
        catch { Fail ('could not read -TextFile: ' + $_.Exception.Message + ' (nothing was done)') }
    } else { $body = $Text }
    $kind = 'fill'; $option = [string]$Ref; $argument = $body
}
elseif ($Select) { $kind = 'select'; $option = [string]$Ref; $argument = $Choice }
elseif (Has 'Key') { $kind = 'key'; $argument = $Key }
elseif ($Scroll) { $kind = 'scroll'; $argument = $Pages.ToString([System.Globalization.CultureInfo]::InvariantCulture) }
elseif (Has 'Go') { $kind = 'go'; $argument = $Go }
elseif ($Back) { $kind = 'back' }
elseif ($Net) {
    if (Has 'Request') { $kind = 'netshow'; $option = [string]$Request; $argument = [string]$From }
    elseif (Has 'Save') { $kind = 'netsave'; $option = [string]$Save }
    elseif ($Clear) { $kind = 'netclear' }
    else { $kind = 'net'; $argument = $Filter; $option = [string]$From }
}
elseif ($Console) { $kind = 'console'; $option = [string]$From }
elseif ($Dom) { $kind = 'dom'; $argument = $Selector; if (Has 'Depth') { $option = [string]$Depth } else { $option = '6' } }
elseif ($Html) { $kind = 'html'; $argument = $Selector; $option = [string]$From }
elseif ($Tabs) { $kind = 'tabs' }
elseif (Has 'Tab') { $kind = 'tab'; $argument = [string]$Tab }
elseif ($Snap) { $kind = 'snap'; $argument = $Selector }
elseif ($Diff) { $kind = 'diff'; $option = [string]$Base + ',' + [string]$Target }
elseif ($Record) {
    if ($Stop) { $kind = 'recordstop'; $option = [string]$Id }
    elseif (Has 'Id') { $kind = 'recordread'; $option = [string]$Id + ',' + [string]$From }
    else { $kind = 'record'; $argument = $Selector; $option = [string]$Every + ',' + [string]$Duration + ',' + [string]$After }
}
elseif ($Changes) { $kind = 'changes' }

$sep = [char]9
$line = (@('browser', $kind, ([string]$owner).Replace([string]$sep, ' '), (Encode $argument), $option)) -join $sep

$client = New-Object System.IO.Pipes.NamedPipeClientStream('.', $pipe, [System.IO.Pipes.PipeDirection]::InOut)
try {
    $client.Connect(5000)
    $writer = New-Object System.IO.StreamWriter($client, (New-Object System.Text.UTF8Encoding($false)))
    $writer.WriteLine($line)
    $writer.Flush()
    $reader = New-Object System.IO.StreamReader($client, [System.Text.Encoding]::UTF8)
    $answer = $reader.ReadLine()
} catch {
    Fail ('could not reach the editor (it is not known whether it was done; -Read to look at the page again): ' + $_.Exception.Message)
} finally {
    $client.Dispose()
}

if (-not $answer) { Fail 'no answer from the editor (it is not known whether it was done; -Read to look at the page again)' }
$parts = $answer.Split([char]9, 2)
$message = ''
if ($parts.Count -gt 1 -and $parts[1]) {
    try { $message = [System.Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($parts[1])) } catch { $message = $parts[1] }
}
if ($parts[0] -eq 'ok') { [Console]::Out.WriteLine($message); exit 0 }
Fail $message
