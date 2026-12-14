#!/usr/bin/env bash
# ターミナルごとの付箋（Tsuzuri/NoteRules.cs）の確かめ（2026-12-12）。
# Claude が尋ねずに書いてよい場所（自分のターミナルの付箋のフォルダの直下の .md だけ）の判断と、カードの題と初めの数行の取り方を見る。
# 「題を付け直す」で Haiku に渡す会話の抜き書きと、答えから題を取り出す所（Tsuzuri/AiTopicText.cs。2026-12-14）も見る。
# 判断を間違うと、Claude がほかの場所（exe の隣の app.json やパスワードのファイルなど）を尋ねずに書き換えられるので、見つかった形は直す前にここへ足す。
# NG が1つでもあれば終了コード 1。
#
#   bash tools/note-check.sh
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
dotnet="$HOME/.dotnet/dotnet"
[ -x "$dotnet" ] || dotnet="dotnet"

# Dropbox の上でビルドすると obj/ を取り合うので、作業用のフォルダにコピーしてからビルドする
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
mkdir -p "$work/tools/note-check" "$work/Tsuzuri"
cp "$root/tools/note-check/"*.cs "$root/tools/note-check/NoteCheck.csproj" "$work/tools/note-check/"
cp "$root/Tsuzuri/NoteRules.cs" "$root/Tsuzuri/AiTopicText.cs" "$work/Tsuzuri/"
mkdir -p "$work/TsuzuriMcp"
cp "$root/TsuzuriMcp/Json.cs" "$work/TsuzuriMcp/"

export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
"$dotnet" build "$work/tools/note-check/NoteCheck.csproj" -c Release -nologo -v q -clp:ErrorsOnly
"$dotnet" "$work/tools/note-check/bin/Release/net8.0/NoteCheck.dll"
