# Tsuzuri: search and read the mail of the editor's own mailer (the Mail tab), save attachments and save drafts (SPEC 23).
# Only the accounts the user marked "pass to the AI" in the mail settings. Nothing here sends, deletes or moves mail, or marks it read.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File mail.ps1 -Folders [-Account "<name>"]
#       the folders of each account (name to pass as -Folder, role, unread, total). The app writes them to a file and this prints its path.
#   powershell -NoProfile -ExecutionPolicy Bypass -File mail.ps1 -Search [-Account "<name>"] [-Folder "<folder>"] [-Text "<text>"] [-From "<text>"] [-Subject "<text>"]
#                                                               [-Since 2026-11-01] [-Until 2026-11-30] [-Limit 50] [-Local]
#       lists the mail (newest first): date, account, folder, ID, sender, subject, marks. It looks in what the app keeps on this PC and on the server
#       (-Local: only on this PC). No -Folder: every folder but Trash and Junk. -Text: subject, sender, recipients or body. -Limit: up to 200 (50 when left out).
#   powershell -NoProfile -ExecutionPolicy Bypass -File mail.ps1 -Read [-Account "<name>"] -Folder "<folder>" -Id "<ID>"
#       one mail: headers, the numbered attachments and the text of the body. It is not marked read. The app writes it to a file and this prints its path.
#   powershell -NoProfile -ExecutionPolicy Bypass -File mail.ps1 -Attachment [-Account "<name>"] -Folder "<folder>" -Id "<ID>" -Index <number from -Read>
#       saves that attachment under the AI folder of the app (removed after half a day); a ZIP is also unpacked there. Runnable files are not saved.
#   powershell -NoProfile -ExecutionPolicy Bypass -File mail.ps1 -Draft [-Account "<name>"]
#       saves a new draft from mail-draft-<name>.txt next to this script (UTF-8; removed once sent, kept when nothing was sent):
#       lines "To: ...", "Cc: ..." and "Subject: ..." first, an empty line, then the body.
#   powershell -NoProfile -ExecutionPolicy Bypass -File mail.ps1 -Draft -ReplyTo "<ID>" [-Account "<name>"] -Folder "<folder>" [-All]
#       saves a reply (-All: reply to all) to that mail as a draft, with the whole file as the text put above the quoted mail.
#   powershell -NoProfile -ExecutionPolicy Bypass -File mail.ps1 -Compose
#       the mail being written in the compose screen of this window (sender account, To, Cc, Bcc, Subject, attachments, the quoted mail, the Markdown body).
#       Only when the sender account is passed to the AI. The app writes it to a file and this prints its path.
#   powershell -NoProfile -ExecutionPolicy Bypass -File mail.ps1 -ComposeSet
#       changes the mail being written from mail-compose-<name>.txt next to this script (UTF-8; removed once applied, kept when nothing was changed):
#       lines "To: ...", "Cc: ...", "Bcc: ..." and "Subject: ..." first (only the lines given are changed; an empty value clears it), then an empty line and
#       the whole new body (no empty line: the body is kept). It does not send.
#   -Account can be left out when only one account is passed to the AI (-Compose and -ComposeSet take no -Account).
#
# It goes through the pipe of the window (TSUZURI_AI_PIPE). Exit code 1 when it failed.
# A wrong call (two modes, an unknown parameter, a missing -Folder or -Id, a bad date) fails before sending anything.
# Keep this file ASCII only: PowerShell 5.1 reads a script without BOM as the ANSI code page.

[CmdletBinding(PositionalBinding = $false)]
param(
    [switch]$Folders,
    [switch]$Search,
    [switch]$Read,
    [switch]$Draft,
    [switch]$Attachment,
    [switch]$Compose,
    [switch]$ComposeSet,
    [string]$Account = '',
    [string]$Folder = '',
    [string]$Id = '',
    [int]$Index = 0,
    [string]$Text = '',
    [string]$From = '',
    [string]$Subject = '',
    [string]$Since = '',
    [string]$Until = '',
    [int]$Limit = 50,
    [switch]$Local,
    [string]$ReplyTo = '',
    [switch]$All
)

$ErrorActionPreference = 'Stop'
# the tool that runs this waits 120 seconds (the instructions): give up before it does, counting from the start of this process
$started = (Get-Process -Id $PID).StartTime
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

function Fail([string]$message) { [Console]::Error.WriteLine($message); exit 1 }
function B64([string]$value) { return [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes($value)) }

# check the arguments before touching any file: a wrong call fails here and sends nothing
$modes = @($Folders, $Search, $Read, $Draft, $Attachment, $Compose, $ComposeSet) | Where-Object { $_ }
if (@($modes).Count -ne 1) { Fail 'give exactly one of -Folders, -Search, -Read, -Attachment, -Draft, -Compose and -ComposeSet. Nothing was sent' }
$given = $PSBoundParameters
if (($Compose -or $ComposeSet) -and @($given.Keys | Where-Object { $_ -ne 'Compose' -and $_ -ne 'ComposeSet' }).Count -gt 0) {
    Fail '-Compose and -ComposeSet take no other parameter (they work on the compose screen of this window). Nothing was sent'
}
if (-not $Search) {
    foreach ($name in 'Text', 'From', 'Subject', 'Since', 'Until', 'Limit', 'Local') { if ($given.ContainsKey($name)) { Fail ('-' + $name + ' is only for -Search. Nothing was sent') } }
}
if ($Folders -and $given.ContainsKey('Folder')) { Fail '-Folders lists every folder and takes no -Folder. Nothing was sent' }
if (-not ($Read -or $Attachment) -and $given.ContainsKey('Id')) { Fail '-Id is only for -Read and -Attachment (a reply draft takes -ReplyTo). Nothing was sent' }
if (-not $Attachment -and $given.ContainsKey('Index')) { Fail '-Index is only for -Attachment. Nothing was sent' }
if (-not $Draft) {
    foreach ($name in 'ReplyTo', 'All') { if ($given.ContainsKey($name)) { Fail ('-' + $name + ' is only for -Draft. Nothing was sent') } }
}
if (($Read -or $Attachment) -and -not $Folder) { Fail '-Folder is needed (the folder column of the -Search list). Nothing was sent' }
if ($Read -and -not $Id) { Fail '-Read needs -Id (the ID column of the -Search list). Nothing was sent' }
if ($Attachment) {
    if (-not $Id) { Fail '-Attachment needs -Id (the ID of the mail). Nothing was sent' }
    if ($Index -lt 1) { Fail '-Attachment needs -Index (the number of the attachment in the -Read output, from 1). Nothing was sent' }
}
if ($Draft) {
    if ($All -and -not $ReplyTo) { Fail '-All is only for a reply draft (-ReplyTo). Nothing was sent' }
    if ($ReplyTo -and -not $Folder) { Fail '-ReplyTo needs -Folder (the folder of that mail). Nothing was sent' }
    if (-not $ReplyTo -and $given.ContainsKey('Folder')) { Fail 'a new draft does not take -Folder (it is saved in Drafts). Nothing was sent' }
}
if ($Search) {
    if ($Limit -lt 1 -or $Limit -gt 200) { Fail '-Limit is from 1 to 200. Nothing was sent' }
    foreach ($date in @($Since, $Until)) {
        if ($date) {
            $parsed = [DateTime]::MinValue
            if (-not [DateTime]::TryParseExact($date, 'yyyy-MM-dd', [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::None, [ref]$parsed)) {
                Fail ('-Since and -Until are dates such as 2026-11-01 (not ' + $date + '). Nothing was sent')
            }
        }
    }
}

if (-not $env:TSUZURI_AI_PIPE) {
    Fail 'TSUZURI_AI_PIPE is not set. Run this from a conversation in the session switcher of Tsuzuri (a conversation started before this feature needs a restart).'
}
$pipe = $env:TSUZURI_AI_PIPE
$name = $env:TSUZURI_AI_NAME
$work = $PSScriptRoot

$tab = [char]9
$utf8 = New-Object System.Text.UTF8Encoding($false, $true)
$unsure = ' (the draft may or may not have been saved: ask the user to look in the Drafts folder before trying again)'
$File = $null
$claimed = $null

# put the draft file back when nothing was sent, so the same call can be tried again (unless a new one was written meanwhile)
function Restore {
    if ($script:claimed -and -not (Test-Path -LiteralPath $script:File)) {
        try { [System.IO.File]::Move($script:claimed, $script:File) } catch { }
    }
    $script:claimed = $null
}

$content = $null
if ($ComposeSet) {
    if (-not $name) { Fail 'TSUZURI_AI_NAME is not set: in the session switcher of Tsuzuri, close this conversation and make a new one (a conversation started before this feature needs a restart)' }
    $File = Join-Path $work ('mail-compose-' + $name + '.txt')
    if (-not (Test-Path -LiteralPath $File)) { Fail ('file not found: ' + $File + ' (write it first)') }
    try {
        $content = [System.IO.File]::ReadAllText($File, $utf8)
    } catch {
        Fail ('could not read ' + $File + ' as UTF-8: ' + $_.Exception.Message + '. Nothing was changed (the file is kept)')
    }
    if (-not $content.Trim()) { Fail ($File + ' is empty. Nothing was changed (the file is kept)') }
}
if ($Draft) {
    if (-not $name) { Fail 'TSUZURI_AI_NAME is not set: in the session switcher of Tsuzuri, close this conversation and make a new one (a conversation started before this feature needs a restart)' }
    $File = Join-Path $work ('mail-draft-' + $name + '.txt')
    if (-not (Test-Path -LiteralPath $File)) { Fail ('file not found: ' + $File + ' (write it first)') }
    # take the draft file by moving it to a name of its own: only the call that moved it sends it, and it is never sent twice
    $claimed = Join-Path $work ('mail-draft-' + $name + '-sending-' + [Guid]::NewGuid().ToString('N').Substring(0, 12) + '.txt')
    try {
        [System.IO.File]::Move($File, $claimed)
    } catch {
        $claimed = $null
        Fail ('could not take ' + $File + ': ' + $_.Exception.Message + '. Nothing was sent')
    }
    try {
        $content = [System.IO.File]::ReadAllText($claimed, $utf8)
    } catch {
        Restore
        Fail ('could not read ' + $File + ' as UTF-8: ' + $_.Exception.Message + '. Nothing was sent (the file is kept)')
    }
    if (-not $content.Trim()) {
        Restore
        Fail ($File + ' is empty. Nothing was sent (the file is kept)')
    }
}

$client = New-Object System.IO.Pipes.NamedPipeClientStream('.', $pipe, [System.IO.Pipes.PipeDirection]::InOut)
$sent = $false
try {
    try {
        $client.Connect(15000)
    } catch {
        Restore
        Fail ('could not reach the editor: ' + $_.Exception.Message + '. Nothing was sent' + $(if ($Draft) { ' (the file is kept)' } else { '' }))
    }

    if ($Folders) {
        $request = 'mail-folders' + $tab + (B64 $Account) + $tab + 'end'
    } elseif ($Search) {
        $request = 'mail-search' + $tab + (B64 $Account) + $tab + (B64 $Folder) + $tab + (B64 $Text) + $tab + (B64 $From) + $tab + (B64 $Subject) +
                   $tab + (B64 $Since) + $tab + (B64 $Until) + $tab + (B64 ([string]$Limit)) + $tab + (B64 $(if ($Local) { '1' } else { '0' })) + $tab + 'end'
    } elseif ($Read) {
        $request = 'mail-read' + $tab + (B64 $Account) + $tab + (B64 $Folder) + $tab + (B64 $Id) + $tab + 'end'
    } elseif ($Attachment) {
        $request = 'mail-attachment' + $tab + (B64 $Account) + $tab + (B64 $Folder) + $tab + (B64 $Id) + $tab + (B64 ([string]$Index)) + $tab + 'end'
    } elseif ($Compose) {
        $request = 'mail-compose' + $tab + 'end'
    } elseif ($ComposeSet) {
        $request = 'mail-compose-set' + $tab + (B64 $content) + $tab + 'end'
    } else {
        $request = 'mail-draft' + $tab + (B64 $Account) + $tab + (B64 $Folder) + $tab + (B64 $ReplyTo) + $tab + (B64 $(if ($All) { '1' } else { '0' })) + $tab + (B64 $content) + $tab + 'end'
    }

    $sent = $true
    $writer = New-Object System.IO.StreamWriter($client, (New-Object System.Text.UTF8Encoding($false)))
    $writer.WriteLine($request)
    $writer.Flush()
    $reader = New-Object System.IO.StreamReader($client, [System.Text.Encoding]::UTF8)
    $limitSeconds = 90
    $left = [Math]::Max(1000, [int](($limitSeconds - ((Get-Date) - $started).TotalSeconds) * 1000))
    $pending = $reader.ReadLineAsync()
    if (-not $pending.Wait($left)) { Fail ('no answer from the editor in ' + $limitSeconds + ' seconds' + $(if ($Draft) { $unsure } else { '' })) }
    $answer = $pending.Result
} catch {
    if ($sent) { Fail ('no answer from the editor: ' + $_.Exception.GetBaseException().Message + $(if ($Draft) { $unsure } else { '' })) }
    Restore
    Fail ('could not send to the editor: ' + $_.Exception.GetBaseException().Message + '. Nothing was sent')
} finally {
    $client.Dispose()
    if ($claimed) { Remove-Item -LiteralPath $claimed -ErrorAction SilentlyContinue }
}

if (-not $answer) { Fail ('no answer from the editor' + $(if ($Draft) { $unsure } else { '' })) }
$parts = $answer.Split([char]9, 2)
if ($parts[0] -ne 'ok' -and $parts[0] -ne 'error') { Fail ('an answer from the editor that could not be read' + $(if ($Draft) { $unsure } else { '' })) }
$message = if ($parts.Count -gt 1) { $parts[1] } else { '' }
if ($parts[0] -eq 'ok') {
    if (-not $message) { Fail 'an answer from the editor without a message' }
    if ($ComposeSet) { Remove-Item -LiteralPath $File -ErrorAction SilentlyContinue }
    [Console]::Out.WriteLine($message)
    exit 0
}
Fail $message
