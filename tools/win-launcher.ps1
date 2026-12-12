# win-build.sh から呼ぶ: Tsuzuri の起動用のアプリ（tools/launcher）を VM の %LOCALAPPDATA%\Programs\Tsuzuri\Tsuzuri.exe に作り、そこから起動する（2026-12-06。利用者の案）。
# Parallels はローカルの exe だけを Mac のアプリにするので、起動用のアプリ（Tsuzuri のアイコン）のプロセスの中で、共有フォルダの Tsuzuri.exe を動かす。
# Tsuzuri そのもの・設定・部品は、今までどおり bin\Release のものを使う（写さない）。スタートメニューの「Tsuzuri」も起動用のアプリを指す。
param(
    [Parameter(Mandatory = $true)][string]$Root,     # \\Mac\Home\...（リポジトリ）
    [switch]$NoRun
)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$release = Join-Path $Root 'Tsuzuri\bin\Release'
$dir = Join-Path $env:LOCALAPPDATA 'Programs\Tsuzuri'
$exe = Join-Path $dir 'Tsuzuri.exe'
New-Item -ItemType Directory -Force -Path $dir | Out-Null

# 起動用のアプリを作る（.NET Framework の csc。数秒で済むので毎回作る）。Tsuzuri はこのプロセスの中で動くので、ARM の Windows で ARM64 のまま動くようマニフェストを付ける（2026-12-11）
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
& $csc /nologo /codepage:65001 /target:winexe /platform:anycpu "/out:$exe" "/win32icon:$(Join-Path $Root 'Tsuzuri\App.ico')" "/win32manifest:$(Join-Path $Root 'tools\launcher\Launcher.manifest')" /r:System.Windows.Forms.dll (Join-Path $Root 'tools\launcher\Launcher.cs')
if ($LASTEXITCODE -ne 0) { throw "起動用のアプリを作れませんでした（csc $LASTEXITCODE）" }
Copy-Item -LiteralPath (Join-Path $Root 'tools\launcher\Launcher.exe.config') -Destination ($exe + '.config') -Force
Set-Content -LiteralPath (Join-Path $dir 'target.txt') -Value (Join-Path $release 'Tsuzuri.exe') -Encoding UTF8

# スタートメニューの「Tsuzuri」
$menu = Join-Path ([Environment]::GetFolderPath('Programs')) 'Tsuzuri.lnk'
$link = (New-Object -ComObject WScript.Shell).CreateShortcut($menu)
if ($link.TargetPath -ne $exe) {
    $link.TargetPath = $exe
    $link.WorkingDirectory = $dir
    $link.IconLocation = $exe + ',0'
    $link.Save()
    Write-Output 'スタートメニューの Tsuzuri を、起動用のアプリにしました'
}

if (-not $NoRun) {
    Start-Process -FilePath $exe -WorkingDirectory $dir
    Write-Output "Tsuzuri を起動しました（$exe 経由）"
}
