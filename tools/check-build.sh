#!/usr/bin/env bash
# Mac でコンパイルが通るかを確かめる。コンパイルが通るかを見るだけで、できた DLL は使わない（動かすのは Windows で）。
#
# 1. 表エディタ（TableEditor）・図エディタ（DrawingEditor）をまるごと
# 2. 本体（Tsuzuri）の C# をまるごと。XAML は Mac ではコンパイルできないので、XAML から作られる部品
#    （x:Name の付いた部品と、イベントのつなぎ）の代わりを MainWindow.xaml から作って足す（XamlStub.cs）。
#    XAML そのもの（見た目・リソース）の誤りは、Windows のビルドで確かめる
#
# - Dropbox の上でビルドすると、obj/ を Windows の Visual Studio と取り合うので、作業用のフォルダにコピーしてからビルドする
# - Windows 向けの部品（WPF）を参照するので EnableWindowsTargeting を付ける
# - .NET SDK は ~/.dotnet に入れたもの（dotnet-install.sh。2026-10-17）
# - 本体の NuGet の版（AvalonEdit・Markdig・WebView2・MailKit・ExcelNumberFormat）は Tsuzuri.csproj と揃える
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"

# 本体の Tsuzuri.csproj は古い形で、コンパイルするファイルを1つずつ並べている。並べ忘れると Mac では通って Windows で通らない（2026-11-23）ので、先に確かめる
missing=0
while read -r file; do
    if ! grep -qF "Include=\"${file//\//\\}\"" "$root/Tsuzuri/Tsuzuri.csproj"; then
        echo "Tsuzuri.csproj に並んでいないファイル: Tsuzuri/$file" >&2
        missing=1
    fi
done < <(cd "$root/Tsuzuri" && find . -name '*.cs' -not -path './obj/*' -not -path './bin/*' | sed 's#^\./##')
[ "$missing" = 0 ] || { echo "Tsuzuri.csproj の <Compile Include> に足してください" >&2; exit 1; }
# AI に渡す指示の文（Ai/Instructions/*.md）は exe に埋め込む。並べ忘れると、起動したときに読めずに落ちる（2026-12-18）ので、ここで確かめる。
# 本体が読む名前（AiInstructionText.Load("…")）のファイルがあるかも見る
for file in "$root/Tsuzuri/Ai/Instructions/"*.md; do
    name="$(basename "$file")"
    if ! grep -qF "<EmbeddedResource Include=\"Ai\\Instructions\\$name\"><LogicalName>Tsuzuri.AiInstructions.$name</LogicalName>" "$root/Tsuzuri/Tsuzuri.csproj"; then
        echo "Tsuzuri.csproj に埋め込みとして並んでいないファイル: Tsuzuri/Ai/Instructions/$name" >&2
        missing=1
    fi
done
while read -r name; do
    if [ ! -f "$root/Tsuzuri/Ai/Instructions/$name" ]; then
        echo "AiInstructionText.Load が読むファイルがありません: Tsuzuri/Ai/Instructions/$name" >&2
        missing=1
    fi
done < <(grep -rhoE 'AiInstructionText\.Load\("[^"]+"\)' "$root/Tsuzuri" --include='*.cs' | sed -E 's/.*\("([^"]+)"\)/\1/' | sort -u)
[ "$missing" = 0 ] || exit 1
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

mkdir -p "$work/te" "$work/de" "$work/main"
cp "$root/TableEditor/"*.cs "$root/TableEditor/TableEditor.csproj" "$work/te/"
cp "$root/DrawingEditor/"*.cs "$root/DrawingEditor/DrawingEditor.csproj" "$work/de/"

(cd "$root/Tsuzuri" && find . -name '*.cs' -not -path './obj/*' -not -path './bin/*' -not -path './Properties/*') | while read -r file; do
    mkdir -p "$work/main/src/$(dirname "$file")"
    cp "$root/Tsuzuri/$file" "$work/main/src/$file"
done

# XAML から作られる部品の代わり。x:Name の付いた部品はフィールドに、イベントは型の合う関数か確かめる代入にする。
python3 - "$root/Tsuzuri/MainWindow.xaml" > "$work/main/src/XamlStub.cs" <<'PY'
import re, sys
xaml = open(sys.argv[1], encoding="utf-8").read()
types = {"TextBlock": "System.Windows.Controls.TextBlock", "Grid": "System.Windows.Controls.Grid",
         "ColumnDefinition": "System.Windows.Controls.ColumnDefinition", "Border": "System.Windows.Controls.Border",
         "Button": "System.Windows.Controls.Button", "TextBox": "System.Windows.Controls.TextBox",
         "ItemsControl": "System.Windows.Controls.ItemsControl", "TreeView": "System.Windows.Controls.TreeView",
         "ScrollViewer": "System.Windows.Controls.ScrollViewer", "StackPanel": "System.Windows.Controls.StackPanel", "WrapPanel": "System.Windows.Controls.WrapPanel",
         "DockPanel": "System.Windows.Controls.DockPanel", "GridSplitter": "System.Windows.Controls.GridSplitter",
         "RowDefinition": "System.Windows.Controls.RowDefinition", "Path": "System.Windows.Shapes.Path",
         "Thumb": "System.Windows.Controls.Primitives.Thumb"}
handlers = {"Click": "System.Windows.RoutedEventHandler",
            "DragCompleted": "System.Windows.Controls.Primitives.DragCompletedEventHandler",
            "DragDelta": "System.Windows.Controls.Primitives.DragDeltaEventHandler",
            "MouseLeftButtonDown": "System.Windows.Input.MouseButtonEventHandler",
            "PreviewMouseLeftButtonDown": "System.Windows.Input.MouseButtonEventHandler",
            "SizeChanged": "System.Windows.SizeChangedEventHandler",
            "TextChanged": "System.Windows.Controls.TextChangedEventHandler",
            "Loaded": "System.Windows.RoutedEventHandler"}
print("#pragma warning disable 0649   // 代わりの部品は、XAML が入れるので割り当てない")
print("namespace Tsuzuri {")
print("  public partial class MainWindow {")
for tag, name in re.findall(r'<([A-Za-z]+)\b[^>]*?\bx:Name="([^"]+)"', xaml, re.S):
    if tag not in types: sys.exit("XamlStub: 型が分からない部品 " + tag)
    print("    internal %s %s;" % (types[tag], name))
print("    public void InitializeComponent() {")
for event, method in sorted(set(re.findall(r'\b(\w+)="(\w+)"', xaml))):
    if event in handlers and not method[0].islower():
        print("      { %s h = %s; }" % (handlers[event], method))
print("    }")
print("  }")
print("  public partial class App { public void InitializeComponent() { } }")
print("}")
PY

cat > "$work/main/Main.csproj" <<'EOF'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Library</OutputType>
    <TargetFramework>net48</TargetFramework>
    <UseWPF>true</UseWPF>
    <LangVersion>7.3</LangVersion>
    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include="src/**/*.cs" />
  </ItemGroup>
  <ItemGroup>
    <PackageReference Include="AvalonEdit" Version="6.3.1.120" />
    <PackageReference Include="Markdig" Version="0.33.0" />
    <PackageReference Include="MailKit" Version="4.18.2" />
    <PackageReference Include="ExcelNumberFormat" Version="1.1.0" />
    <Reference Include="Microsoft.VisualBasic" />
    <Reference Include="Microsoft.CSharp" />
    <Reference Include="System.Runtime.Serialization" />
    <Reference Include="System.Web.Extensions" />
    <Reference Include="System.Security" />
    <Reference Include="System.Drawing" />
    <Reference Include="System.Windows.Forms" />
    <Reference Include="System.IO.Compression" />
    <PackageReference Include="Microsoft.Web.WebView2" Version="1.0.4258.31" />
    <ProjectReference Include="../te/TableEditor.csproj" />
    <ProjectReference Include="../de/DrawingEditor.csproj" />
    <ProjectReference Include="../mcp/TsuzuriMcp.csproj" />
    <ProjectReference Include="../xst/XstReader.Api.csproj" />
  </ItemGroup>
</Project>
EOF

# PST を読む部品（XstReader.Api 1.0.6 に手を入れた写し。2026-12-14）
cp -R "$root/ThirdParty/XstReader.Api" "$work/xst"
rm -rf "$work/xst/bin" "$work/xst/obj"

# MCP の受け口（TsuzuriMcp。2026-12-10）。本体が参照して出力に並べる。本体も、その小さな JSON（Json）を MeshCentral の通信に使う（Remote/MeshClient.cs）
mkdir -p "$work/mcp"
cp "$root/TsuzuriMcp/"*.cs "$root/TsuzuriMcp/TsuzuriMcp.csproj" "$root/TsuzuriMcp/app.manifest" "$work/mcp/"

export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
"$HOME/.dotnet/dotnet" build "$work/main/Main.csproj" -c Release -nologo \
    -p:EnableWindowsTargeting=true -clp:ErrorsOnly
echo "コンパイルできました（表エディタ・図エディタと、本体の C#・MCP の受け口。XAML そのものは Windows で確かめる）。"
