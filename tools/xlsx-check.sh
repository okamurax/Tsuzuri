#!/usr/bin/env bash
# Excel のファイルを読む部品（Tsuzuri/Office/XlsxFile.cs・XlsxFormat.cs・XlsxDrawing.cs・CsvSheet.cs）の確かめ（2026-12-16）。
# 手で組んだ xlsx（ZIP の中の XML）を読ませて、セルの字・表示の形・書式・結合・列の幅・図形の場所が合うかと、壊れたファイル・大きすぎるファイルを断るかを見る。
# NG が1つでもあれば終了コード 1。
#
#   bash tools/xlsx-check.sh
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
dotnet="$HOME/.dotnet/dotnet"
[ -x "$dotnet" ] || dotnet="dotnet"

# Dropbox の上でビルドすると obj/ を取り合うので、作業用のフォルダにコピーしてからビルドする
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
mkdir -p "$work/tools/xlsx-check" "$work/Tsuzuri/Office"
cp "$root/tools/xlsx-check/"*.cs "$root/tools/xlsx-check/XlsxCheck.csproj" "$work/tools/xlsx-check/"
cp "$root/Tsuzuri/Office/XlsxFile.cs" "$root/Tsuzuri/Office/XlsxFormat.cs" "$root/Tsuzuri/Office/XlsxDrawing.cs" "$root/Tsuzuri/Office/CsvSheet.cs" "$root/Tsuzuri/Office/XlsFile.cs" "$work/Tsuzuri/Office/"

export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
"$dotnet" build "$work/tools/xlsx-check/XlsxCheck.csproj" -c Release -nologo -v q -clp:ErrorsOnly
"$dotnet" "$work/tools/xlsx-check/bin/Release/net8.0/XlsxCheck.dll"
