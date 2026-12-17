# Tsuzuri: read Mattermost and leave a draft, through the Mattermost REST API with the user's personal access token
# (kept by Tsuzuri; this script never sees it). It cannot post, edit or delete: sending is done by the user.
# Works only after the user turned on "let Claude read and leave drafts" in the settings of the Mattermost tab of Tsuzuri.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File mattermost.ps1 -Me
#       check the connection; answers the user name
#   ... -Channels                                   list the channels and direct messages the user is in (written to a file)
#   ... -Read -Channel 'team/channel' [-Count 60] [-Before <post id>] [-Since 2026-12-01]
#   ... -Read -With 'username' [...]                read posts, oldest first (written to a file). -With is a direct message.
#                                                   -Count 1..200 (default 60, newest ones). -Before: older than that post.
#                                                   -Since: everything from that day (up to 1000 posts; not with -Count).
#   ... -Thread -Id <post id>                       read one thread (root and replies, written to a file)
#   ... -Draft -Channel 'team/channel' -Name <name> [-Replace]
#   ... -Draft -With 'username' -Name <name> [-Replace]
#   ... -Draft -ReplyTo <post id> -Name <name> [-Replace]
#       leave a draft (not sent). The text is read from mattermost-draft-<name>.txt next to this script (UTF-8; write it
#       first; -Name is letters, digits, - and _, up to 40). Refused when a draft is already there; -Replace works only after such a refusal, and only while the draft is still as reported.
#
# It sends one line to the editor through the pipe (TSUZURI_AI_PIPE, set for the claude of each conversation)
# and prints the answer. Exit code 1 when refused. Texts and answers travel as Base64 of UTF-8.
# A call that mixes modes or gives an option that the mode does not take fails before sending anything.
# Keep this file ASCII only: PowerShell 5.1 reads a script without BOM as the ANSI code page.

param(
    [switch]$Me,
    [switch]$Channels,
    [switch]$Read,
    [switch]$Thread,
    [switch]$Draft,
    [string]$Channel,
    [string]$With,
    [int]$Count,
    [string]$Before,
    [string]$Since,
    [string]$Id,
    [string]$ReplyTo,
    [string]$Name,
    [switch]$Replace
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
$usage = "usage: -Me | -Channels | -Read (-Channel 'team/channel' | -With 'username') [-Count n] [-Before id] [-Since yyyy-MM-dd] | -Thread -Id id | -Draft (-Channel 'team/channel' | -With 'username' | -ReplyTo id) -Name name [-Replace]"
$modes = 0
foreach ($mode in @('Me', 'Channels', 'Read', 'Thread', 'Draft')) { if (Has $mode) { $modes++ } }
if ($modes -ne 1) { Fail ('give exactly one of -Me, -Channels, -Read, -Thread, -Draft (nothing was done). ' + $usage) }
if (((Has 'Channel') -or (Has 'With')) -and -not ($Read -or $Draft)) { Fail ('-Channel and -With go with -Read and -Draft only (nothing was done). ' + $usage) }
if (((Has 'Count') -or (Has 'Before') -or (Has 'Since')) -and -not $Read) { Fail ('-Count, -Before and -Since go with -Read only (nothing was done). ' + $usage) }
if ((Has 'Id') -and -not $Thread) { Fail ('-Id goes with -Thread only (nothing was done). ' + $usage) }
if ($Thread -and -not (Has 'Id')) { Fail ('-Thread needs -Id (nothing was done). ' + $usage) }
if (((Has 'ReplyTo') -or (Has 'Name') -or $Replace) -and -not $Draft) { Fail ('-ReplyTo, -Name and -Replace go with -Draft only (nothing was done). ' + $usage) }
if ($Draft -and -not (Has 'Name')) { Fail ('-Draft needs -Name (nothing was done). ' + $usage) }

$pairs = @()
function Add([string]$key, [string]$value) {
    if ($value -match "[`r`n]") { Fail ('a value must be one line (nothing was done). ' + $usage) }
    $script:pairs += ($key + '=' + $value)
}
if ($Me) { $kind = 'me' }
elseif ($Channels) { $kind = 'channels' }
elseif ($Read) {
    $kind = 'read'
    if (Has 'Channel') { Add 'channel' $Channel }
    if (Has 'With') { Add 'with' $With }
    if (Has 'Count') { Add 'count' ([string]$Count) }
    if (Has 'Before') { Add 'before' $Before }
    if (Has 'Since') { Add 'since' $Since }
}
elseif ($Thread) { $kind = 'thread'; Add 'id' $Id }
elseif ($Draft) {
    $kind = 'draft'
    if (Has 'Channel') { Add 'channel' $Channel }
    if (Has 'With') { Add 'with' $With }
    if (Has 'ReplyTo') { Add 'reply' $ReplyTo }
    Add 'name' $Name
    if ($Replace) { Add 'replace' '1' }
}

$sep = [char]9
$line = (@('mattermost', $kind, ([string]$tab).Replace([string]$sep, ' '), (Encode ($pairs -join "`n")))) -join $sep

$unknown = if ($Draft) { 'it is not known whether the draft was left; ask the user to look at Drafts in Mattermost' } else { 'nothing was changed' }
$client = New-Object System.IO.Pipes.NamedPipeClientStream('.', $pipe, [System.IO.Pipes.PipeDirection]::InOut)
try {
    $client.Connect(5000)
    $writer = New-Object System.IO.StreamWriter($client, (New-Object System.Text.UTF8Encoding($false)))
    $writer.WriteLine($line)
    $writer.Flush()
    $reader = New-Object System.IO.StreamReader($client, [System.Text.Encoding]::UTF8)
    $answer = $reader.ReadLine()
} catch {
    Fail ('could not reach the editor (' + $unknown + '): ' + $_.Exception.Message)
} finally {
    $client.Dispose()
}

if (-not $answer) { Fail ('no answer from the editor (' + $unknown + ')') }
$parts = $answer.Split([char]9, 2)
$message = ''
if ($parts.Count -gt 1 -and $parts[1]) {
    try { $message = [System.Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($parts[1])) } catch { $message = $parts[1] }
}
if ($parts[0] -eq 'ok') { [Console]::Out.WriteLine($message); exit 0 }
Fail $message
