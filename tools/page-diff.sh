#!/usr/bin/env bash
# ブラウザのページの変化の解析（Tsuzuri/Web/PageTree.cs）の確かめ（2026-12-12）。
# 2 つの時点の木を番号で合わせて、増えた・消えた・字・属性・見える見えないを出すか、ページが移ったら比べないか、
# 記録の時間の流れで動き続ける所をまとめるか、を見る。NG が1つでもあれば終了コード 1。
#
#   bash tools/page-diff.sh
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
dotnet="$HOME/.dotnet/dotnet"
[ -x "$dotnet" ] || dotnet="dotnet"

# Dropbox の上でビルドすると obj/ を取り合うので、作業用のフォルダにコピーしてからビルドする（table-check.sh と同じ）
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
mkdir -p "$work/tools/page-diff" "$work/Tsuzuri/Web"
cp "$root/tools/page-diff/"*.cs "$root/tools/page-diff/PageDiffCheck.csproj" "$work/tools/page-diff/"
cp "$root/Tsuzuri/Web/PageTree.cs" "$root/Tsuzuri/Web/FavoriteNotes.cs" "$work/Tsuzuri/Web/"

export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
"$dotnet" build "$work/tools/page-diff/PageDiffCheck.csproj" -c Release -nologo -v q -clp:ErrorsOnly
"$dotnet" "$work/tools/page-diff/bin/Release/net8.0/PageDiffCheck.dll"
