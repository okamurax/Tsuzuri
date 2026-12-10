#!/usr/bin/env bash
# 表エディタの、画面に頼らない決まり（TableEditor/TableData.cs）の確かめ（2026-12-10）。
# 上限より大きな表を開いても、字を切り捨てずに書き戻せるかを見る。NG が1つでもあれば終了コード 1。
#
#   bash tools/table-check.sh
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
dotnet="$HOME/.dotnet/dotnet"
[ -x "$dotnet" ] || dotnet="dotnet"

# Dropbox の上でビルドすると obj/ を取り合うので、作業用のフォルダにコピーしてからビルドする（safe-file.sh と同じ）
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
mkdir -p "$work/tools/table-check" "$work/TableEditor"
cp "$root/tools/table-check/"*.cs "$root/tools/table-check/TableCheck.csproj" "$work/tools/table-check/"
cp "$root/TableEditor/TableData.cs" "$work/TableEditor/"

export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
"$dotnet" build "$work/tools/table-check/TableCheck.csproj" -c Release -nologo -v q -clp:ErrorsOnly
"$dotnet" "$work/tools/table-check/bin/Release/net8.0/TableCheck.dll"
