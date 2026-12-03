#!/usr/bin/env bash
# 「画面を渡す」の確かめ（2026-12-03。SPEC 19章）。Mac の受け口（tools/mac-capture/TsuzuriCapture.swift）をコンパイルして作業用のフォルダで動かし、
# 本体の Capture/MacCapture.cs をそのままコンパイルして、一覧・撮る・探し直す・断る・止まった受け口・応えない受け口を見る。
# Mac で動かす（本物の画面を撮るので、動かす端末に「画面収録」の許可が要る）。Capture/ か tools/mac-capture を変えたら回す。
#
#   bash tools/capture-check.sh
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
dotnet="$HOME/.dotnet/dotnet"
[ -x "$dotnet" ] || dotnet="dotnet"

work="$(mktemp -d)"
helper=""
trap '[ -n "$helper" ] && kill "$helper" 2>/dev/null; rm -rf "$work"' EXIT
mkdir -p "$work/tools/capture-check" "$work/Tsuzuri/Capture" "$work/box"
cp "$root/tools/capture-check/Program.cs" "$root/tools/capture-check/CaptureCheck.csproj" "$work/tools/capture-check/"
cp "$root/Tsuzuri/Capture/MacCapture.cs" "$work/Tsuzuri/Capture/"

swiftc -O -o "$work/TsuzuriCapture" "$root/tools/mac-capture/TsuzuriCapture.swift"
"$work/TsuzuriCapture" "$work/box" &
helper=$!

export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
"$dotnet" build "$work/tools/capture-check/CaptureCheck.csproj" -c Release -nologo -v q -clp:ErrorsOnly
sleep 1
"$dotnet" "$work/tools/capture-check/bin/Release/net8.0/CaptureCheck.dll" "$work/box" "$work" "$helper"
