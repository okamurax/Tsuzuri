#!/usr/bin/env bash
# 通信の解析（Tsuzuri/Traffic/。2026-12-12。net.ps1・MCP の net_*）の確かめ。本物のネットワークには送らない。
# 機器の答え（mDNS・NetBIOS・SSDP・UPnP・WS-Discovery・SNMP・HTTP）は手で組んだパケットを読ませ、でたらめなパケットでも投げないかを見る。
# 台帳の比べ（新しい・見えなくなった・IP や MAC が変わった）、表での見分け（メーカー・AWS・Google・Cloudflare・名前からの CDN）、
# ブラウザの通信のまとめ（宛先・動画・? から後ろを出さない）、聞き耳、受け口（TrafficHub）の断り・記録の始め・読む・止める・持ち主を見る。
# NG が1つでもあれば終了コード 1。Tsuzuri/Traffic/ を変えたら回す（コミットの前のフックも回す）。
#
#   bash tools/traffic-check.sh
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
dotnet="$HOME/.dotnet/dotnet"
[ -x "$dotnet" ] || dotnet="dotnet"

# Dropbox の上でビルドすると obj/ を取り合うので、作業用のフォルダにコピーしてからビルドする
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
mkdir -p "$work/tools/traffic-check" "$work/Tsuzuri/Traffic" "$work/TsuzuriMcp"
cp "$root/tools/traffic-check/Program.cs" "$root/tools/traffic-check/TrafficCheck.csproj" "$work/tools/traffic-check/"
cp "$root/Tsuzuri/Traffic/"*.cs "$work/Tsuzuri/Traffic/"
cp "$root/Tsuzuri/SafeFile.cs" "$work/Tsuzuri/"
cp "$root/TsuzuriMcp/Json.cs" "$work/TsuzuriMcp/"

export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
"$dotnet" build "$work/tools/traffic-check/TrafficCheck.csproj" -c Release -nologo -v q -clp:ErrorsOnly
"$dotnet" "$work/tools/traffic-check/bin/Release/net8.0/TrafficCheck.dll"
