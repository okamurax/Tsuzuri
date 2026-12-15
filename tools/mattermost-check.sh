#!/usr/bin/env bash
# Mattermost の道具（Tsuzuri/Chat/MattermostClient.cs・MattermostText.cs。2026-12-14。SPEC 24章）の確かめ。
# 本体の MattermostClient・MattermostTool をそのまま .NET 8 でコンパイルし、偽の Mattermost（この PC の中だけの HTTP の受け口。本物のサーバーには送らない）につないで動かす。
# 読む（チャンネルの一覧・投稿・遡る・スレッド）・DM を作らずに探す・下書きを置く（書きかけを黙って置き換えない）・投稿する呼び出しを出さない・断りを確かめる。
# Tsuzuri/Chat/ を変えたら回す（コミットの前のフックも回す）。
#
#   bash tools/mattermost-check.sh
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
dotnet="$HOME/.dotnet/dotnet"
[ -x "$dotnet" ] || dotnet="dotnet"

# Dropbox の上でビルドしないよう、作業用のフォルダに写してからビルドする
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
mkdir -p "$work/tools/mattermost-check" "$work/Tsuzuri/Chat" "$work/TsuzuriMcp"
cp "$root/tools/mattermost-check/Program.cs" "$root/tools/mattermost-check/MattermostCheck.csproj" "$work/tools/mattermost-check/"
cp "$root/Tsuzuri/Chat/MattermostClient.cs" "$root/Tsuzuri/Chat/MattermostText.cs" "$root/Tsuzuri/Chat/MattermostWatch.cs" "$work/Tsuzuri/Chat/"
cp "$root/TsuzuriMcp/Json.cs" "$work/TsuzuriMcp/"

export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
"$dotnet" build "$work/tools/mattermost-check/MattermostCheck.csproj" -c Release -nologo -v q -clp:ErrorsOnly
"$dotnet" "$work/tools/mattermost-check/bin/Release/net8.0/MattermostCheck.dll"
