#!/usr/bin/env bash
# MCP の受け口（TsuzuriMcp。2026-12-10。試し: 画面を見るを MCP の道具にする。SPEC 19章）の確かめ。
# 受け口の中身（McpServer）を偽の Tsuzuri で動かし、受け口そのもの（.NET 8 でコンパイルし直したもの）を別のプロセスで、標準入出力の MCP と本物の名前付きパイプで動かす。
# TsuzuriMcp/ を変えたら回す（コミットの前のフックも回す）。
#
#   bash tools/mcp-check.sh
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
dotnet="$HOME/.dotnet/dotnet"
[ -x "$dotnet" ] || dotnet="dotnet"

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
mkdir -p "$work/tools/mcp-check" "$work/TsuzuriMcp" "$work/bridge" "$work/files"
cp "$root/tools/mcp-check/Program.cs" "$root/tools/mcp-check/McpCheck.csproj" "$work/tools/mcp-check/"
cp "$root/TsuzuriMcp/"*.cs "$work/TsuzuriMcp/"

# 受け口そのもの: 本物は .NET Framework 4.8 なので、Mac で動かすために .NET 8 でコンパイルし直す（中身は同じファイル）
cat > "$work/bridge/Bridge.csproj" <<'EOF'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net8.0</TargetFramework>
    <LangVersion>7.3</LangVersion>
    <AssemblyName>TsuzuriMcp</AssemblyName>
    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include="../TsuzuriMcp/*.cs" />
  </ItemGroup>
</Project>
EOF

export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
"$dotnet" build "$work/bridge/Bridge.csproj" -c Release -nologo -v q -clp:ErrorsOnly
"$dotnet" build "$work/tools/mcp-check/McpCheck.csproj" -c Release -nologo -v q -clp:ErrorsOnly
PATH="$(dirname "$dotnet"):$PATH" "$dotnet" "$work/tools/mcp-check/bin/Release/net8.0/McpCheck.dll" "$work/bridge/bin/Release/net8.0/TsuzuriMcp.dll" "$work/files" "$root/Tsuzuri/MainWindow.Ai.cs"
