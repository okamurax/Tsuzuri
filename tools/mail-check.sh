#!/usr/bin/env bash
# 自前のメーラーの確かめ（2026-11-29。SPEC 23章）。本体の Mail/MailClient・MailStore・MailCounts・MailBadge・MailCompose・MailAi と SafeFile をそのままコンパイルし、
# 偽の IMAP・SMTP のサーバーと本物の MailKit で、消しすぎない・取り違えない・数を間違えない・送れたかを言い違えないかを見る。
# Tsuzuri/Mail/ を変えたら回す（画面の MailLink・MailListView は動かさない）。
#
#   bash tools/mail-check.sh
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
dotnet="$HOME/.dotnet/dotnet"
[ -x "$dotnet" ] || dotnet="dotnet"

# Dropbox の上でビルドすると obj/ を取り合うので、作業用のフォルダにコピーしてからビルドする（ほかの試験と同じ）
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
mkdir -p "$work/tools/mail-check" "$work/Tsuzuri/Mail"
cp "$root/tools/mail-check/"*.cs "$root/tools/mail-check/MailCheck.csproj" "$work/tools/mail-check/"
cp "$root/Tsuzuri/Mail/MailAccount.cs" "$root/Tsuzuri/Mail/MailStore.cs" "$root/Tsuzuri/Mail/PstMail.cs" "$root/Tsuzuri/Mail/PstXst.cs" "$root/Tsuzuri/Mail/PstCache.cs" "$root/Tsuzuri/Mail/MailCounts.cs" "$root/Tsuzuri/Mail/MailPreview.cs" "$root/Tsuzuri/Mail/MailSearchWords.cs" "$root/Tsuzuri/Mail/MailFolderTree.cs" "$root/Tsuzuri/Mail/MailBadge.cs" "$root/Tsuzuri/Mail/MailArrivals.cs" "$root/Tsuzuri/Mail/MailAddresses.cs" "$root/Tsuzuri/Mail/MailClient.cs" "$root/Tsuzuri/Mail/MailLog.cs" \
   "$root/Tsuzuri/Mail/MailCompose.cs" "$root/Tsuzuri/Mail/MailComposeAi.cs" "$root/Tsuzuri/Mail/MailAi.cs" "$root/Tsuzuri/Mail/MailHtml.cs" "$root/Tsuzuri/Mail/MailMarkdown.cs" "$root/Tsuzuri/Mail/MailQuote.cs" "$work/Tsuzuri/Mail/"
cp "$root/Tsuzuri/SafeFile.cs" "$work/Tsuzuri/"
# PST を読む部品（手を入れた写し）
mkdir -p "$work/ThirdParty"
cp -R "$root/ThirdParty/XstReader.Api" "$work/ThirdParty/"
rm -rf "$work/ThirdParty/XstReader.Api/bin" "$work/ThirdParty/XstReader.Api/obj"

export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
"$dotnet" build "$work/tools/mail-check/MailCheck.csproj" -c Release -nologo -v q -clp:ErrorsOnly
"$dotnet" "$work/tools/mail-check/bin/Release/net8.0/MailCheck.dll" "$@"
