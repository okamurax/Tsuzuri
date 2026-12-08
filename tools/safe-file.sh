#!/usr/bin/env bash
# 保存の共通部分（Tsuzuri/SafeFile.cs）と、保存できないときの逃げ道（PageDocument.SaveRecoveryCopy）の確かめ（2026-12-08）。
# 新しく作るときに届いた同じ名前のファイルを上書きしないか、最後の手段の上書きが途中で切れても元の中身が残るか、
# 次の起動で消す場所（WordPress の記事）の逃げ道が消えない場所に添付ごと残るかを見る。
# NG が1つでもあれば終了コード 1。SafeFile.cs・PageDocument.cs の逃げ道を変えたら回す。
#
#   bash tools/safe-file.sh
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
dotnet="$HOME/.dotnet/dotnet"
[ -x "$dotnet" ] || dotnet="dotnet"

# Dropbox の上でビルドすると obj/ を取り合うので、作業用のフォルダにコピーしてからビルドする（text-file.sh と同じ）
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
mkdir -p "$work/tools/safe-file" "$work/Tsuzuri/Markdown"
cp "$root/tools/safe-file/"*.cs "$root/tools/safe-file/SafeFileCheck.csproj" "$work/tools/safe-file/"
cp "$root/Tsuzuri/Markdown/"*.cs "$work/Tsuzuri/Markdown/"
cp "$root/Tsuzuri/SafeFile.cs" "$work/Tsuzuri/"

export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
"$dotnet" build "$work/tools/safe-file/SafeFileCheck.csproj" -c Release -nologo -v q -clp:ErrorsOnly
"$dotnet" "$work/tools/safe-file/bin/Release/net8.0/SafeFileCheck.dll"
