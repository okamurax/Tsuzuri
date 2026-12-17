#!/usr/bin/env bash
# プロジェクトフォルダがネットワークのパスのときのドライブの割り当ての、文字だけで決まる決まり（Tsuzuri/NetDriveRules.cs）の確かめ（2026-12-15）。
# ネットワークのパスの分け方・ドライブのパスとの行き来で字が変わらないか・ほかの共有を取り違えないか・コマンドの文の書き換え・文字の選び方・覚え書きの読み書きを見る。
# 実際の割り当て（Tsuzuri/NetDrive.cs）は Windows に頼るので、ここでは動かさない。
# NG が1つでもあれば終了コード 1。NetDriveRules.cs を変えたら回す。
#
#   bash tools/net-drive-check.sh
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
dotnet="$HOME/.dotnet/dotnet"
[ -x "$dotnet" ] || dotnet="dotnet"

# Dropbox の上でビルドすると obj/ を取り合うので、作業用のフォルダにコピーしてからビルドする
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
mkdir -p "$work/tools/net-drive-check" "$work/Tsuzuri"
cp "$root/tools/net-drive-check/"*.cs "$root/tools/net-drive-check/NetDriveCheck.csproj" "$work/tools/net-drive-check/"
cp "$root/Tsuzuri/NetDriveRules.cs" "$work/Tsuzuri/"

export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
"$dotnet" build "$work/tools/net-drive-check/NetDriveCheck.csproj" -c Release -nologo -v q -clp:ErrorsOnly
"$dotnet" "$work/tools/net-drive-check/bin/Release/net8.0/NetDriveCheck.dll"
