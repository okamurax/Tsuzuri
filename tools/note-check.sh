#!/usr/bin/env bash
# 共通ノート（Tsuzuri/SharedNotes.cs）の確かめ（2026-12-09）。
# メモを足しても今あるファイルに触れないか、同時に足してもぶつからないか、名前と題の決め方、一覧の順、
# Claude の頼み（足す・一覧・消す）が共通ノートのフォルダの外に届かないかを見る。
# NG が1つでもあれば終了コード 1。SharedNotes.cs を変えたら回す。
#
#   bash tools/note-check.sh
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
dotnet="$HOME/.dotnet/dotnet"
[ -x "$dotnet" ] || dotnet="dotnet"

# Dropbox の上でビルドすると obj/ を取り合うので、作業用のフォルダにコピーしてからビルドする（safe-file.sh と同じ）
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
mkdir -p "$work/tools/note-check" "$work/Tsuzuri"
cp "$root/tools/note-check/"*.cs "$root/tools/note-check/NoteCheck.csproj" "$work/tools/note-check/"
cp "$root/Tsuzuri/SharedNotes.cs" "$root/Tsuzuri/SafeFile.cs" "$work/Tsuzuri/"

export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
"$dotnet" build "$work/tools/note-check/NoteCheck.csproj" -c Release -nologo -v q -clp:ErrorsOnly
"$dotnet" "$work/tools/note-check/bin/Release/net8.0/NoteCheck.dll"
