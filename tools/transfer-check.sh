#!/usr/bin/env bash
# ファイラーの 2 つの列の間のコピーと移動（Tsuzuri/FileTransfer.cs）の確かめ（2026-12-16）。
# 上書きしないか・同じ名前に番号を付けるか・フォルダを自分の中へ運ばないか・添付フォルダを連れて行くか・失敗しても元が残るかを、
# 一時のフォルダの中だけで見る。NG が1つでもあれば終了コード 1。FileTransfer.cs を変えたら回す。
#
#   bash tools/transfer-check.sh
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
dotnet="$HOME/.dotnet/dotnet"
[ -x "$dotnet" ] || dotnet="dotnet"

# Dropbox の上でビルドすると obj/ を取り合うので、作業用のフォルダにコピーしてからビルドする（safe-file.sh と同じ）
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
mkdir -p "$work/tools/transfer-check" "$work/Tsuzuri"
cp "$root/tools/transfer-check/"*.cs "$root/tools/transfer-check/TransferCheck.csproj" "$work/tools/transfer-check/"
cp "$root/Tsuzuri/FileTransfer.cs" "$work/Tsuzuri/"

export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
"$dotnet" build "$work/tools/transfer-check/TransferCheck.csproj" -c Release -nologo -v q -clp:ErrorsOnly
"$dotnet" "$work/tools/transfer-check/bin/Release/net8.0/TransferCheck.dll"
