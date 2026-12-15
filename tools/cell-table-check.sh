#!/usr/bin/env bash
# 図エディタの表（図形の 1 つ）の中身の、画面に頼らない決まり（DrawingEditor/CellTable.cs）の確かめ（2026-12-14）。
# 場所の呼び名・列と行の数・列の幅と行の高さ・結合・罫線・行と列を足す消す（書式と罫線の引き継ぎ）・コピーと貼り付け・ファイルの往復・崩れたファイルを見る。
# NG が1つでもあれば終了コード 1。
#
#   bash tools/cell-table-check.sh
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
dotnet="$HOME/.dotnet/dotnet"
[ -x "$dotnet" ] || dotnet="dotnet"

# Dropbox の上でビルドすると obj/ を取り合うので、作業用のフォルダにコピーしてからビルドする（table-check.sh と同じ）
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
mkdir -p "$work/tools/cell-table-check" "$work/DrawingEditor"
cp "$root/tools/cell-table-check/"*.cs "$root/tools/cell-table-check/CellTableCheck.csproj" "$work/tools/cell-table-check/"
cp "$root/DrawingEditor/CellTable.cs" "$work/DrawingEditor/"

export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
"$dotnet" build "$work/tools/cell-table-check/CellTableCheck.csproj" -c Release -nologo -v q -clp:ErrorsOnly
"$dotnet" "$work/tools/cell-table-check/bin/Release/net8.0/CellTableCheck.dll"
