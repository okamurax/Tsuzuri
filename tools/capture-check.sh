#!/usr/bin/env bash
# Claude が画面を見る仕組みの確かめ（2026-12-03。2026-12-10 から、見る・録画するだけ。SPEC 19章）。Mac の受け口（tools/mac-capture/TsuzuriCapture.swift）を
# コンパイルして作業用のフォルダで動かし、本体の Capture/MacCapture.cs（MacLink）・ScreenWatch.cs をそのままコンパイルして、つなぐ・一覧・許し・撮る・断る・止まった受け口を見る。
# 画面の見張り（Tsuzuri の中で比べる）とつなぎ直しは、受け口をもう 1 つ、決まった絵を画面として撮る形で動かして見る。Tsuzuri の中で撮る見張り（Capture/FrameDiff.cs・LocalWatch.cs）は、決まった絵を返す偽の相手で見る（LocalCheck.cs）。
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
trap 'kill $helper $faker 2>/dev/null || true; pkill -f "$work/TsuzuriCapture" 2>/dev/null || true; rm -rf "$work"' EXIT
mkdir -p "$work/tools/capture-check" "$work/Tsuzuri/Capture" "$work/box" "$work/fakebox" "$work/fake"
cp "$root/tools/capture-check/Program.cs" "$root/tools/capture-check/WatchCheck.cs" "$root/tools/capture-check/RegionCheck.cs" "$root/tools/capture-check/LocalCheck.cs" "$root/tools/capture-check/CaptureCheck.csproj" "$work/tools/capture-check/"
cp "$root/Tsuzuri/Capture/MacCapture.cs" "$root/Tsuzuri/Capture/ScreenWatch.cs" "$root/Tsuzuri/Capture/ShotRegion.cs" "$root/Tsuzuri/Capture/FrameDiff.cs" "$root/Tsuzuri/Capture/LocalWatch.cs" "$work/Tsuzuri/Capture/"

swiftc -O -o "$work/TsuzuriCapture" "$root/tools/mac-capture/TsuzuriCapture.swift"
# 試験では、自分の中だけ（127.0.0.1）で、空いている番号で待ち受ける。偽の画面の受け口は、許しの長さを 2 秒にする（途切れたときの試験）
TSUZURI_CAPTURE_LISTEN=127.0.0.1 TSUZURI_CAPTURE_PORT=0 "$work/TsuzuriCapture" "$work/box" &
helper=$!
TSUZURI_CAPTURE_FAKE="$work/fake" TSUZURI_CAPTURE_LISTEN=127.0.0.1 TSUZURI_CAPTURE_PORT=0 TSUZURI_CAPTURE_ALLOW_LIFE=2 "$work/TsuzuriCapture" "$work/fakebox" &
faker=$!

export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
"$dotnet" build "$work/tools/capture-check/CaptureCheck.csproj" -c Release -nologo -v q -clp:ErrorsOnly
for _ in 1 2 3 4 5 6 7 8 9 10; do
    [ -f "$work/box/link.txt" ] && [ -f "$work/fakebox/link.txt" ] && break
    sleep 0.5
done
# 試験が偽の画面の受け口を起動し直すので、止めるのは試験の側（ここで止めるのは、試験が落ちたときの残り）
"$dotnet" "$work/tools/capture-check/bin/Release/net8.0/CaptureCheck.dll" "$work/box" "$work" "$helper" "$work/fakebox" "$work/fake" "$faker" "$work/TsuzuriCapture"
