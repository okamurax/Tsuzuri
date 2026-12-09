#!/usr/bin/env bash
# 「画面を渡す」の確かめ（2026-12-03。SPEC 19章）。Mac の受け口（tools/mac-capture/TsuzuriCapture.swift）をコンパイルして作業用のフォルダで動かし、
# 本体の Capture/MacCapture.cs・ScreenWatch.cs をそのままコンパイルして、一覧・撮る・探し直す・断る・止まった受け口・応えない受け口を見る。
# 前に渡した絵と比べる（変わった所だけ・同じ）と、画面の見張り（2026-12-09）は、受け口をもう 1 つ、決まった絵を画面として撮る形で動かして見る。
# Mac で動かす（本物の画面を撮るので、動かす端末に「画面収録」の許可が要る）。Capture/ か tools/mac-capture を変えたら回す。
#
#   bash tools/capture-check.sh
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
dotnet="$HOME/.dotnet/dotnet"
[ -x "$dotnet" ] || dotnet="dotnet"

work="$(mktemp -d)"
helper=""
faker=""
# 止めるのに失敗しても（試験がもう止めている）、次の片づけへ進む
trap 'kill $helper $faker 2>/dev/null || true; rm -rf "$work"' EXIT
mkdir -p "$work/tools/capture-check" "$work/Tsuzuri/Capture" "$work/box" "$work/fakebox" "$work/fake"
cp "$root/tools/capture-check/Program.cs" "$root/tools/capture-check/WatchCheck.cs" "$root/tools/capture-check/CaptureCheck.csproj" "$work/tools/capture-check/"
cp "$root/Tsuzuri/Capture/MacCapture.cs" "$root/Tsuzuri/Capture/ScreenWatch.cs" "$root/Tsuzuri/Capture/ScreenAct.cs" "$work/Tsuzuri/Capture/"

swiftc -O -o "$work/TsuzuriCapture" "$root/tools/mac-capture/TsuzuriCapture.swift"
"$work/TsuzuriCapture" "$work/box" &
helper=$!
TSUZURI_CAPTURE_FAKE="$work/fake" "$work/TsuzuriCapture" "$work/fakebox" &
faker=$!

export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
"$dotnet" build "$work/tools/capture-check/CaptureCheck.csproj" -c Release -nologo -v q -clp:ErrorsOnly
sleep 1
"$dotnet" "$work/tools/capture-check/bin/Release/net8.0/CaptureCheck.dll" "$work/box" "$work" "$helper" "$work/fakebox" "$work/fake"
