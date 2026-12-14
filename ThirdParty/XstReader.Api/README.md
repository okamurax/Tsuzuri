# XstReader.Api（手を入れた写し）

PST・OST ファイルを読む部品。元は [iluvadev/XstReader](https://github.com/iluvadev/XstReader) の `src/XstReader.Api`、NuGet の XstReader.Api 1.0.6（コミット 0eba39e）。ライセンスは Ms-PL（`license.md`）。
Copyright (c) 2016, Dijji; 2021, iluvadev.

Tsuzuri の自前のメーラーと PST Viewer が使う。NuGet の 1.0.6 をそのまま使うと、PST を手放すときにアプリごと落ちることがあったので、ソースを取り込んで直した（2026-12-14）。

## 元から変えた所

直した所には `// Tsuzuri:` と書いてある。

- `XstElement.ClearContents`: 片づけを新しいスレッドで動かさず（`GC.Collect` も呼ばない）、呼んだスレッドで動かす。裏のスレッドの例外は、アプリごと落とした
- `XstFolder.ClearFolders`・`ClearMessages`: フォルダとメールの一覧を、片づけるときに読み直さない。一覧は使うたびにファイルを読んで新しいものを作る作りなので、片づけで読み直しても意味がなく、ファイルを閉じたあとに開き直していた（その間に消された・書き換えられたファイルでは例外になる）
- `XstFile.Dispose`: 手放したあとは、ファイルを開き直さない（`ReadStream`・`RootFolder` は `ObjectDisposedException`）。2 度目の `Dispose` は何もしない。`ClearContents` は、フォルダを片づけてからファイルを閉じる
- 取り込まなかったもの: 元のプロジェクトでもビルドから外していた `ElementProperties/StandardProperties.cs` と `XstPropertySet - còpia.cs`、発行の設定（`Properties/PublishProfiles`）。プロジェクトのファイルは NuGet のパッケージを作る設定を外し、版を 1.0.6.1 にした

試験は `tools/mail-check/XstCheck.cs`（`bash tools/mail-check.sh`）。
