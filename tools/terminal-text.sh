#!/usr/bin/env bash
# 共通ターミナルの、文字だけで決まる判断（Tsuzuri/TerminalText.cs）の確かめ（2026-12-08）。
# 画面の最後の行がプロンプトだけか・問いか、打ったキーの意味、Claude に渡す画面の秘密を伏せるか、を見る。
# NG が1つでもあれば終了コード 1。TerminalText.cs を変えたら回す。
#
#   bash tools/terminal-text.sh
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
dotnet="$HOME/.dotnet/dotnet"
[ -x "$dotnet" ] || dotnet="dotnet"

# Dropbox の上でビルドすると obj/ を取り合うので、作業用のフォルダにコピーしてからビルドする（ai-guard.sh と同じ）
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
mkdir -p "$work/tools/terminal-text" "$work/Tsuzuri"
cp "$root/tools/terminal-text/"*.cs "$root/tools/terminal-text/TerminalTextCheck.csproj" "$work/tools/terminal-text/"
cp "$root/Tsuzuri/TerminalText.cs" "$root/Tsuzuri/TerminalFlow.cs" "$work/Tsuzuri/"

export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
"$dotnet" build "$work/tools/terminal-text/TerminalTextCheck.csproj" -c Release -nologo -v q -clp:ErrorsOnly >/dev/null
"$dotnet" "$work/tools/terminal-text/bin/Release/net8.0/TerminalTextCheck.dll"
