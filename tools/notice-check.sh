#!/usr/bin/env bash
# 通知を Mac の受け口に渡す所（Tsuzuri/MacNotice.cs）の確かめ（2026-12-15）。
# 偽の受け口（この機械の中だけで待ち受ける HTTP）で、本体の MacNotice をそのまま動かす。
# link.txt の読み方・渡す JSON が必ず 1 行で元に戻るか・合言葉と版を付けるか・断られた／つなげないときに「渡せなかった」になるかを見る。
# Mac で通知を押したときに戻る線（/events の WebSocket。MacNoticeEvents）のつなぎ方・知らせの読み方・切り方・つなぎ直し方も見る（2026-12-17）。
# NG が1つでもあれば終了コード 1。MacNotice.cs を変えたら回す。
#
#   bash tools/notice-check.sh
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
dotnet="$HOME/.dotnet/dotnet"
[ -x "$dotnet" ] || dotnet="dotnet"

# Dropbox の上でビルドすると obj/ を取り合うので、作業用のフォルダにコピーしてからビルドする
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
mkdir -p "$work/tools/notice-check" "$work/Tsuzuri"
cp "$root/tools/notice-check/"*.cs "$root/tools/notice-check/NoticeCheck.csproj" "$work/tools/notice-check/"
cp "$root/Tsuzuri/MacNotice.cs" "$work/Tsuzuri/"

export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
"$dotnet" build "$work/tools/notice-check/NoticeCheck.csproj" -c Release -nologo -v q -clp:ErrorsOnly
"$dotnet" "$work/tools/notice-check/bin/Release/net8.0/NoticeCheck.dll"
