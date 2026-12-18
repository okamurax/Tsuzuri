#!/usr/bin/env bash
# 同じ文書のタブの並び（Tsuzuri/DocTabOrder.cs）の確かめ（2026-12-18）。
# タブを足す・出すタブを替える・閉じる・まとめて外す・起動のときに戻す、で並びと「出しているタブの場所」が合うかを、
# 足し引きの無い素直な作りと比べる（でたらめな操作も）。タブの段でドラッグした数を画面の数に直す所も見る。
# NG が1つでもあれば終了コード 1。
#
#   bash tools/doc-tabs.sh
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
dotnet="$HOME/.dotnet/dotnet"
[ -x "$dotnet" ] || dotnet="dotnet"

# Dropbox の上でビルドすると obj/ を取り合うので、作業用のフォルダにコピーしてからビルドする
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
mkdir -p "$work/tools/doc-tabs" "$work/Tsuzuri"
cp "$root/tools/doc-tabs/"*.cs "$root/tools/doc-tabs/DocTabs.csproj" "$work/tools/doc-tabs/"
cp "$root/Tsuzuri/DocTabOrder.cs" "$work/Tsuzuri/"

export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
"$dotnet" build "$work/tools/doc-tabs/DocTabs.csproj" -c Release -nologo -v q -clp:ErrorsOnly
"$dotnet" "$work/tools/doc-tabs/bin/Release/net8.0/DocTabs.dll"
