# win-build.sh から呼ぶ: ビルドしたアプリを VM の画面で起動する（2026-12-06）。
# C:\<名前> に bin\Release へのリンク（mklink /D。初めに1回だけ、管理者のコマンドプロンプトで作る）があれば、そこから起動し、
# スタートメニューに「<名前>」のショートカットを置く（無ければ作る）。Parallels はローカルの exe だけを Mac のアプリ（Applications (Parallels) の .app）にするので、
# \\Mac\Home から起動すると Dock のアイコンが Parallels のものになる。リンクから起動すれば、そのアプリのアイコンで出る。
# リンクが無ければ、今までどおり \\Mac\Home の bin\Release から起動する。設定ファイル（app.json など）は、どちらでも bin\Release のもの。
param(
    [Parameter(Mandatory = $true)][string]$Name,     # Tsuzuri・AiLink
    [Parameter(Mandatory = $true)][string]$Folder    # \\Mac\Home\...\bin\Release
)
$ErrorActionPreference = 'Stop'
$exe = "$Name.exe"
$local = "C:\$Name"
$dir = $Folder
if (Test-Path -LiteralPath (Join-Path $local $exe)) {
    $dir = $local
    $menu = Join-Path ([Environment]::GetFolderPath('Programs')) "$Name.lnk"
    $shell = New-Object -ComObject WScript.Shell
    $link = $shell.CreateShortcut($menu)
    if ($link.TargetPath -ne (Join-Path $local $exe)) {
        $link.TargetPath = Join-Path $local $exe
        $link.WorkingDirectory = $local
        $link.IconLocation = (Join-Path $local $exe) + ',0'
        $link.Save()
        Write-Output "スタートメニューに $Name を置きました"
    }
}
Start-Process -FilePath (Join-Path $dir $exe) -WorkingDirectory $dir
Write-Output "$exe を起動しました（$dir）"
