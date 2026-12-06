﻿# win-build.sh から呼ぶ: ビルドしたアプリを VM の画面で起動する（2026-12-06）。
# -Install を付けると（Tsuzuri）、プログラムを %LOCALAPPDATA%\Programs\<名前> に写し（変わったものだけ）、そこから起動し、スタートメニューに「<名前>」を置く。
# Parallels は、ローカルの exe だけを Mac のアプリにする。\\Mac\Home の exe は（リンクを通しても、Windows は元の場所として扱う）Dock に Parallels のアイコンで出るため。
# 設定・鍵・記録（app.json・mail.json・google.json・*.dat・ssh・perf.log など）は写さない。写した exe の隣の data-folder.txt に bin\Release を書き、
# 今までどおり bin\Release のものを読み書きする（AppPaths）。
# -Install が無ければ、今までどおり \\Mac\Home の bin\Release から起動する（AiLink）。
param(
    [Parameter(Mandatory = $true)][string]$Name,     # Tsuzuri・AiLink
    [Parameter(Mandatory = $true)][string]$Folder,   # \\Mac\Home\...\bin\Release
    [switch]$Install
)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8   # Mac の端末に出す文字（win-build.cmd の chcp 65001 と同じ）
$exe = "$Name.exe"
$dir = $Folder
if ($Install) {
    $dir = Join-Path $env:LOCALAPPDATA "Programs\$Name"
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    # 一番上は、プログラムのファイルだけ（設定・鍵・記録は写さない）
    robocopy $Folder $dir *.exe *.dll *.config *.pdb *.xml /R:2 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "写せませんでした（robocopy $LASTEXITCODE）" }
    # プログラムの一部のフォルダ（ssh は鍵なので写さない）
    foreach ($sub in 'Ai', 'ConPty', 'Terminal', 'runtimes', 'git') {
        $from = Join-Path $Folder $sub
        if (-not (Test-Path -LiteralPath $from)) { continue }
        robocopy $from (Join-Path $dir $sub) /MIR /R:2 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null
        if ($LASTEXITCODE -ge 8) { throw "写せませんでした（$sub。robocopy $LASTEXITCODE）" }
    }
    # 設定の置き場は bin\Release（AppPaths）
    Set-Content -LiteralPath (Join-Path $dir 'data-folder.txt') -Value $Folder -Encoding UTF8
    $target = Join-Path $dir $exe
    $menu = Join-Path ([Environment]::GetFolderPath('Programs')) "$Name.lnk"
    $shell = New-Object -ComObject WScript.Shell
    $link = $shell.CreateShortcut($menu)
    if ($link.TargetPath -ne $target) {
        $link.TargetPath = $target
        $link.WorkingDirectory = $dir
        $link.IconLocation = $target + ',0'
        $link.Save()
        Write-Output "スタートメニューに $Name を置きました"
    }
}
Start-Process -FilePath (Join-Path $dir $exe) -WorkingDirectory $dir
Write-Output "$exe を起動しました（$dir）"
