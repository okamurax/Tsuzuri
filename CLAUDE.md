# Tsuzuri の運用ルール

- **機能を足したり変えたりしたら、README.md を必ず最新にする。** 主な機能の表、AI の欄・WordPress などの説明、設定ファイル、構成、使っているもの（ライブラリとライセンス）が今の動きと合っているかを見直す。細かい仕様は SPEC.md に書き、README には利用者と開発者が最初に知るべきことだけを書く
- このリポジトリは GitHub に公開する。パスワード・個人のパス・接続先（`wordpress.json`・`app.json`）・個人の名前やサイト名をコードと文書に書かない。例は `example.com`・`mysite`・`xxxx` を使う
- コンパイルの確認は Mac で `bash tools/check-build.sh`。XAML は Windows のビルドでしか確かめられない
- **コードを変えたら、最後に `bash tools/win-build.sh` で Windows の VM の中でもビルドしておく**（AiLink や共有のファイルを変えたら `all`）。利用者が Visual Studio で毎回ビルドしなくて済むように（利用者の希望。2026-12-05）。ビルドできたら起動まで行う（利用者の希望）。Tsuzuri が動いていて断られたら、閉じてもらってからもう一度（こちらで勝手に閉じない。書きかけがあるかもしれない）
- **WordPress の変換（`Tsuzuri/WordPress/`）を変えたら、`bash tools/wp-check.sh` を回し、OK でなければコミットしない。** サイトの全記事で、送る HTML の見える文字が元と同じか・往復で変わらないかを見る。問題の出た記事と例だけで「確かめた」としない（それで何度も取りこぼした。2026-10-31）。コミットの前のフック（`tools/git-hooks/pre-commit`）も同じものを回す。消すか残すかを決めるのは、出力の「HTML のまま残る」一覧を見てから。効果があるか分からないものは、思い込みで消さずに利用者に尋ねる
- 解析（`Tsuzuri/Markdown/`）や MarkdownView の部分解析（`TryPatchModel`・`TryPatchLines` など）を変えたら、`tools/parse-fuzz/Program.cs` の写しを合わせ、`bash tools/parse-fuzz.sh` が OK になってからコミットする
- アウトラインの操作（`MarkdownView.Sections.cs`）や解析を変えたら、`tools/struct-fuzz/Port.cs` の写しを合わせ、`bash tools/struct-fuzz.sh` が OK になってからコミットする。見出しの並びだけでなく、親子・リストや引用の中か・ほかの段落が崩れないかを見る（並びの確かめだけで通して、文書の形を壊したことがある。2026-11-07）
- カレンダーの予定の保存先と繰り返し（`Tsuzuri/Markdown/Schedule*.cs`）を変えたら、`bash tools/schedule-file.sh` と `bash tools/schedule-fuzz.sh` が OK になってからコミットする
- 自前のメーラー（`Tsuzuri/Mail/`）を変えたら、`bash tools/mail-check.sh` が OK になってからコミットする（コミットの前のフックも回す）。偽の IMAP・SMTP のサーバーと本物の MailKit で、本体の MailClient・MailStore・MailCounts をそのまま動かす。レビューや不具合で見つかった場面は、直す前にまずこの試験に足して NG になるのを確かめ、直して OK にする（コードを読むだけで直したつもりになり、別のスレッドのレビューで同じ所を何度も指摘された。2026-11-29）。画面（MailLink）の決まりは、画面に頼らない部品（MailCounts など）に分けてから試験に足す
- 共通ターミナル（`Tsuzuri/SharedTerminal.cs`・`Tsuzuri/TerminalText.cs`）を変えたら、`bash tools/terminal-text.sh` が OK になってからコミットする（コミットの前のフックも回す）。Claude が Enter まで押してよいか・行を伏せるかの判断は、間違うと機器に意図しないコマンドが走ったり、パスワードが Claude に渡ったりする。文字だけで決まる判断は `TerminalText.cs` に置き、見つかった場面は直す前にこの試験に足す（2026-12-08）
- 変更を確かめるための試験は、頼まれていなくても足してよい。残す価値のあるものは `tools/` に置く。公開されるので、絶対パス・個人の名前やサイト名・パスワード・鍵・接続先を入れない
- ページの読み書き（`Tsuzuri/Markdown/PageDocument.cs`）・表の書き戻し（`TableModel.cs`）・サブページの作成と解除（`MainWindow.Pages.cs`。`tools/page-fuzz/Program.cs` に写しがある）を変えたら、`bash tools/page-fuzz.sh` が OK になってからコミットする（コミットの前のフックも回す）。BUG を known に移すのは、直せない理由（ファイルの形・見分けられない）を TODO.md に書いたものだけ（決まりに入っていなかったので、BUG が7種類残ったまま気づかなかった。2026-11-29）
- 保存の共通部分（`Tsuzuri/SafeFile.cs`）や、保存できないときの別名の書き出し（`PageDocument.cs` の `WriteRecovery`）を変えたら、`bash tools/safe-file.sh` が OK になってからコミットする（コミットの前のフックも回す）。SafeFile は AiLink も使うので、Windows のビルドは `all`。新しく作るファイルは `SafeFile.CreateNew` で置く（「無いのを確かめてから Write」は、間に届いたファイルを上書きする。2026-12-08）
- MeshCentral の端末（`Tsuzuri/Remote/`。Claude が端末でコマンドを動かす）を変えたら、`bash tools/mesh-check.sh` が OK になってからコミットする（コミットの前のフックも回す）。偽の MeshCentral で、本体の MeshClient をそのまま動かす。答えの形は MeshCentral の meshuser.js・meshcore.js に合わせてあるので、MeshCentral の版で形が変わったら試験も合わせる
- MCP の受け口（`TsuzuriMcp/`）を変えたら、`bash tools/mcp-check.sh` が OK になってからコミットする（コミットの前のフックも回す）。道具の答えの文と説明は AI に渡す文なので、下の AI に渡す文の決まりのとおり、別のエージェントの見直しも通す
- テキストファイル（.txt）の読み書き（`PageDocument.cs` の `_plain`・`_shiftJis` の所）を変えたら、`bash tools/text-file.sh` が OK になってからコミットする
- 検索の置換（`Tsuzuri/Markdown/SearchReplace.cs`・`MarkdownView` の `ReplaceAll`）を変えたら、`bash tools/replace-fuzz.sh` が OK になってからコミットする。置換は間違うと文書を壊すので、別のエージェントのレビューも通す（2026-11-22）
- AI に渡す文（`MainWindow.Ai.cs` の `AiInstructions`・`AiContext` とその下の関数、`MainWindow.AiPin.cs`・`MainWindow.AiShell.cs`・`MainWindow.Calendar.cs` の今の状態に書く所、フック、`Tsuzuri/Ai/drawing-format.md`、指示の Excel の段 `Tsuzuri/Office/ExcelInstructions.cs`（AiLink も同じものを使うので、両方のアプリの文を作って確かめる）、自前のメーラーの指示 `Tsuzuri/Mail/MailInstructions.cs` と今の状態 `MainWindow.Mail.cs`）を変えたら、別のエージェントに、指示と今の状態の食い違い・コードの動きとの食い違い・取り違えうる言い方がないかを見てもらってからコミットする。固定したカーソルの有無・どの会話か分からない・文書を開いていない・AI に渡さない場所などの場合ごとに、指示が引く呼び名が今の状態にそのまま出るかを確かめる。簡潔さより、取り違えない書き方を優先する（直すたびに別の所との食い違いが生まれ、4回のレビューでやっと収まった。2026-11-22）
