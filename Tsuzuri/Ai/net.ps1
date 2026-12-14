# Tsuzuri: network analysis by Tsuzuri (no packet contents, no administrator rights). Claude may also analyse with its own
# commands in the shared terminal (ping, tracert, arp -a, Test-NetConnection...); this tool covers what is hard to build on the spot.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File net.ps1 -Lan [-Subnet 192.168.1.0/24] [-Snmp] [-Ports "8014,10443"]
#       find the devices on the LAN (ARP and ping), ask them to name themselves (reverse DNS, NetBIOS, mDNS, SSDP and UPnP,
#       WS-Discovery, SNMP "public" only with -Snmp), look at common ports (plus -Ports), banners, web pages and TTL, and guess
#       the kind. The answer ends with a short list "IP MAC name" in the same form every time (Tsuzuri itself does not compare
#       scans; see rules-net.md). Without -Subnet, the subnet of this PC (its /24 when wider than /22).
#       Private and link-local addresses only, up to /22. Waits up to 50 seconds (then -Read -Id n).
#   ... -Listen -Seconds 300 [-After 0]     listen to the announcements that devices send by themselves (mDNS, SSDP,
#                                           WS-Discovery, LLMNR) for 300 seconds, sending nothing while listening
#                                           (at the end, fetches the UPnP descriptions of up to 20 devices) (record n)
#   ... -Terminal -Seconds 120 [-After 0]   record whom the commands in the shared terminals connect to (record n)
#   ... -Browser [-After k]                 sum up the traffic of the browser (while handed over) by destination
#                                           (-After k: only the requests that started or finished after mark k, the
#                                           number the previous answer gave; not seconds, not a browser.ps1 -Net request number)
#   ... -Who 203.0.113.5                    what an address (or host name) is: MAC vendor, cloud, reverse name
#   ... -Read -Id n [-From k]               the result of scan or record n (-Listen and -Terminal also while they run)
#   ... -Stop -Id n                         stop record n (only the conversation that started it)
#   ... -List                               list the scans and records (all conversations)
#
# It sends one line to the editor through the pipe (TSUZURI_AI_PIPE, set for the claude of each conversation)
# and prints the answer. Exit code 1 when refused. Texts and answers travel as Base64 of UTF-8.
# A call that mixes modes or gives an option that the mode does not take fails before sending anything.
# Keep this file ASCII only: PowerShell 5.1 reads a script without BOM as the ANSI code page.

param(
    [switch]$Lan,
    [string]$Subnet,
    [switch]$Snmp,
    [switch]$Listen,
    [switch]$Terminal,
    [int]$Seconds,
    [int]$After,
    [switch]$Browser,
    [string]$Who,
    [string]$Ports,
    [switch]$Read,
    [int]$Id,
    [int]$From,
    [switch]$Stop,
    [switch]$List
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
$usage = 'usage: -Lan [-Subnet "192.168.1.0/24"] [-Snmp] [-Ports "8014,10443"] | -Listen -Seconds s [-After s] | -Terminal -Seconds s [-After s] | -Browser [-After mark] | -Who "address or host" | -Read -Id n [-From k] | -Stop -Id n | -List'
$modes = 0
foreach ($mode in @('Lan', 'Listen', 'Terminal', 'Browser', 'Who', 'Read', 'Stop', 'List')) { if (Has $mode) { $modes++ } }
if ($modes -ne 1) { Fail ('give exactly one of -Lan, -Listen, -Terminal, -Browser, -Who, -Read, -Stop, -List (nothing was done). ' + $usage) }
if (((Has 'Subnet') -or $Snmp -or (Has 'Ports')) -and -not $Lan) { Fail ('-Subnet, -Snmp and -Ports go with -Lan only (nothing was done). ' + $usage) }
if ((Has 'Seconds') -and -not ($Listen -or $Terminal)) { Fail ('-Seconds goes with -Listen and -Terminal only (nothing was done). ' + $usage) }
if (($Listen -or $Terminal) -and -not (Has 'Seconds')) { Fail ('-Listen and -Terminal need -Seconds (nothing was done). ' + $usage) }
if ((Has 'After') -and -not ($Listen -or $Terminal -or $Browser)) { Fail ('-After goes with -Listen, -Terminal and -Browser only (nothing was done). ' + $usage) }
if ((Has 'Id') -and -not ($Read -or $Stop)) { Fail ('-Id goes with -Read and -Stop only (nothing was done). ' + $usage) }
if (($Read -or $Stop) -and -not (Has 'Id')) { Fail ('-Read and -Stop need -Id (nothing was done). ' + $usage) }
if ((Has 'From') -and -not $Read) { Fail ('-From goes with -Read only (nothing was done). ' + $usage) }

$argument = ''
$option = ''
if ($Lan) {
    $kind = 'lan'; $argument = $Subnet
    $parts = @()
    if ($Snmp) { $parts += 'snmp' }
    if (Has 'Ports') { $parts += ('ports=' + ($Ports -replace '\s', '')) }
    $option = $parts -join ';'
}
elseif ($Listen) { $kind = 'listen'; $option = [string]$Seconds + ',' + [string]$After }
elseif ($Terminal) { $kind = 'terminal'; $option = [string]$Seconds + ',' + [string]$After }
elseif ($Browser) { $kind = 'browser'; $option = [string]$After }
elseif (Has 'Who') { $kind = 'who'; $argument = $Who }
elseif ($Read) { $kind = 'read'; $option = [string]$Id + ',' + [string]$From }
elseif ($Stop) { $kind = 'stop'; $option = [string]$Id }
elseif ($List) { $kind = 'list' }

$sep = [char]9
$line = (@('net', $kind, ([string]$tab).Replace([string]$sep, ' '), (Encode $argument), $option)) -join $sep

$client = New-Object System.IO.Pipes.NamedPipeClientStream('.', $pipe, [System.IO.Pipes.PipeDirection]::InOut)
try {
    $client.Connect(5000)
    $writer = New-Object System.IO.StreamWriter($client, (New-Object System.Text.UTF8Encoding($false)))
    $writer.WriteLine($line)
    $writer.Flush()
    $reader = New-Object System.IO.StreamReader($client, [System.Text.Encoding]::UTF8)
    $answer = $reader.ReadLine()
} catch {
    Fail ('could not reach the editor (it is not known whether it was done; -List to look): ' + $_.Exception.Message)
} finally {
    $client.Dispose()
}

if (-not $answer) { Fail 'no answer from the editor (it is not known whether it was done; -List to look)' }
$parts = $answer.Split([char]9, 2)
$message = ''
if ($parts.Count -gt 1 -and $parts[1]) {
    try { $message = [System.Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($parts[1])) } catch { $message = $parts[1] }
}
if ($parts[0] -eq 'ok') { [Console]::Out.WriteLine($message); exit 0 }
Fail $message
