#!/usr/bin/env bash
# MeshCentral の端末（Tsuzuri/Remote/MeshClient.cs。2026-12-10。SPEC 19章「MeshCentral の端末」）の確かめ。
# 本体の MeshClient をそのまま .NET 8 でコンパイルし、偽の MeshCentral（control.ashx の WebSocket。ログイン・端末の一覧・コマンドの答え・断り・遅れて届く答え・
# 大きな出力・切れる・自分で作った証明書）につないで動かす。送ったコマンドの帳面（MeshLedger）と記録（MeshLog）も確かめる。Tsuzuri/Remote/ を変えたら回す（コミットの前のフックも回す）。
#
#   bash tools/mesh-check.sh
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
dotnet="$HOME/.dotnet/dotnet"
[ -x "$dotnet" ] || dotnet="dotnet"

# Dropbox の上でビルドしないよう、作業用のフォルダに写してからビルドする
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
mkdir -p "$work/tools/mesh-check" "$work/Tsuzuri/Remote" "$work/TsuzuriMcp"
cp "$root/tools/mesh-check/Program.cs" "$root/tools/mesh-check/FilesCheck.cs" "$root/tools/mesh-check/TunnelCheck.cs" "$root/tools/mesh-check/MeshCheck.csproj" "$work/tools/mesh-check/"
cp "$root/Tsuzuri/Remote/MeshClient.cs" "$root/Tsuzuri/Remote/MeshLedger.cs" "$root/Tsuzuri/Remote/MeshLog.cs" "$root/Tsuzuri/Remote/MeshFiles.cs" "$root/Tsuzuri/Remote/MeshTunnel.cs" "$root/Tsuzuri/Remote/MeshTerminal.cs" "$root/Tsuzuri/Remote/MeshTerminalText.cs" "$root/Tsuzuri/Remote/MeshFileTunnel.cs" "$root/Tsuzuri/Remote/MeshFileOps.cs" "$root/Tsuzuri/Remote/MeshDesktop.cs" "$work/Tsuzuri/Remote/"
cp "$root/Tsuzuri/SafeFile.cs" "$work/Tsuzuri/"
mkdir -p "$work/Tsuzuri/Markdown" && cp "$root/Tsuzuri/Markdown/AiGuard.cs" "$work/Tsuzuri/Markdown/"
cp "$root/TsuzuriMcp/Json.cs" "$work/TsuzuriMcp/"

export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
"$dotnet" build "$work/tools/mesh-check/MeshCheck.csproj" -c Release -nologo -v q -clp:ErrorsOnly
"$dotnet" "$work/tools/mesh-check/bin/Release/net8.0/MeshCheck.dll"
