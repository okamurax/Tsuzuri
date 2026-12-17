using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Tsuzuri.Remote
{
    /// <summary>
    /// MeshCentral の端末の画面を撮る・ファイルを受け取る・送る（2026-12-11。利用者の希望: できる限り操作できるように。SPEC 19章「MeshCentral の端末」）。
    /// どれも、Tsuzuri が決めた PowerShell の台本を runcommands で動かし、中身を Base64 で受け渡す（MeshCentral のファイルの口（meshrelay の files）は使わない。コマンドの権限だけで動くように）。
    /// 何回かに分けて動かすので、全体を 1 つの MeshRun（Operation に名前）にまとめて帳面に載せ、済むまで端末をふさぐ。Windows の端末だけ。
    /// 台本を作る所と答えを読む所は画面に頼らない（tools/mesh-check で確かめる）。本物の端末での確かめは tools/mesh-live。
    /// </summary>
    public static class MeshFiles
    {
        /// <summary>受け取れるファイルの大きさの上限。</summary>
        public const long MaxDownload = 100L * 1024 * 1024;

        /// <summary>送れるファイルの大きさの上限（1 回の頼みに入れる中身が小さいので、大きいと時間がかかる）。</summary>
        public const long MaxUpload = 20L * 1024 * 1024;

        /// <summary>1 回に受け取る大きさ（出力は Base64 で 4/3 倍）。</summary>
        public const int DownloadChunk = 2 * 1024 * 1024;

        /// <summary>1 回に送る大きさ（コマンドに Base64 で入れ、包むとさらに 4/3 倍。MeshClient.MaxSentBytes に収まるように）。</summary>
        public const int UploadChunk = 30 * 1024;

        private const string Tag = "TSZ-";

        /// <summary>PowerShell の台本に、文字列を埋める（Base64 の UTF-8 から戻す式。引用符や日本語を気にしなくてよい）。</summary>
        private static string Literal(string text)
        {
            return MeshClient.PowerShellString(text);
        }

        // ---------------------------------------------------------------
        // 台本

        /// <summary>
        /// 画面を撮る（端末にログインしている人のセッションで動かす。runAsUser 1）。仮想画面（全部のモニター）を撮り、幅が 1920 を超えれば縮め、JPEG にして端末の一時ファイル（path）に置く。
        /// 中身はこの台本では返さない（撮ることと Base64 で返すことを 1 つの台本にすると、Windows Defender（AMSI）が「悪意のある内容」として止めた。2026-12-11 の本物の端末）。
        /// 受け取りは DownloadScript、済んだら DeleteScript。
        /// </summary>
        public static string ScreenshotScript(string path)
        {
            return "Add-Type -AssemblyName System.Windows.Forms,System.Drawing\n" +
                   "'" + Tag + "SESSION:'+(Get-Process -Id $PID).SessionId\n" +
                   "$b=[System.Windows.Forms.SystemInformation]::VirtualScreen\n" +
                   "$bmp=New-Object System.Drawing.Bitmap $b.Width,$b.Height\n" +
                   "$g=[System.Drawing.Graphics]::FromImage($bmp)\n" +
                   "try{$g.CopyFromScreen($b.Left,$b.Top,0,0,$bmp.Size)}catch{'" + Tag + "ERR:'+$_.Exception.Message;return}\n" +
                   "$w=$b.Width;$h=$b.Height\n" +
                   "if($w -gt 1920){$h2=[int]($h*1920/$w);$small=New-Object System.Drawing.Bitmap 1920,$h2;$g2=[System.Drawing.Graphics]::FromImage($small);$g2.InterpolationMode='HighQualityBicubic';$g2.DrawImage($bmp,0,0,1920,$h2);$bmp=$small;$w=1920;$h=$h2}\n" +
                   // 品質を指す形（エンコーダーと EncoderParameters）は、Windows Defender（AMSI）に悪いものとして止められた。既定の品質で保存する形は通った（2026-12-11 の本物の端末）
                   "$bmp.Save(" + Literal(path) + ",[System.Drawing.Imaging.ImageFormat]::Jpeg)\n" +
                   // 答える大きさは、縮めたあとの絵の大きさ（-Desktop の -Image に渡す数。縮める前の画面の大きさを答えると、点が等倍のまま送られて違う所を押す。2026-12-17 のレビュー）
                   "'" + Tag + "SIZE:'+$w+'x'+$h\n";
        }

        /// <summary>端末のファイルを消す（画面の一時ファイルの片付け）。</summary>
        public static string DeleteScript(string path)
        {
            return "Remove-Item -LiteralPath " + Literal(path) + " -Force -ErrorAction SilentlyContinue;'" + Tag + "OK'\n";
        }

        /// <summary>ファイルの offset から length バイトを読む（ファイルの大きさ LEN と、中身 DATA）。無い・フォルダなら ERR。</summary>
        public static string DownloadScript(string path, long offset, int length)
        {
            return "$p=" + Literal(path) + "\n" +
                   "if(-not [IO.File]::Exists($p)){if([IO.Directory]::Exists($p)){'" + Tag + "ERR:folder'}else{'" + Tag + "ERR:missing'};return}\n" +
                   "$f=[IO.File]::Open($p,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::ReadWrite)\n" +
                   "try{$l=$f.Length;'" + Tag + "LEN:'+$l;$o=[long]" + offset.ToString(CultureInfo.InvariantCulture) + "\n" +
                   "if($o -lt $l){[void]$f.Seek($o,[IO.SeekOrigin]::Begin);$b=New-Object byte[] ([Math]::Min([long]" + length.ToString(CultureInfo.InvariantCulture) + ",$l-$o));$r=0\n" +
                   "while($r -lt $b.Length){$k=$f.Read($b,$r,$b.Length-$r);if($k -le 0){break};$r+=$k}\n" +
                   "'" + Tag + "DATA:'+[Convert]::ToBase64String($b,0,$r)}else{'" + Tag + "DATA:'}}finally{$f.Dispose()}\n";
        }

        /// <summary>ファイルの SHA-256（大文字の 16 進）。</summary>
        public static string HashScript(string path)
        {
            return "$p=" + Literal(path) + "\n" +
                   "$f=[IO.File]::Open($p,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::ReadWrite)\n" +
                   "try{$s=[Security.Cryptography.SHA256]::Create();'" + Tag + "HASH:'+(($s.ComputeHash($f)|ForEach-Object{$_.ToString('X2')}) -join '')}finally{$f.Dispose()}\n";
        }

        /// <summary>
        /// 送り始める: 置く所を確かめ、書きかけのファイル part（置く所 + .tsuzuri-12 字.part。操作ごとに違う名前）を空で新しく作る（あれば作らずに断る）。
        /// 前は書きかけの名前が置く所ごとに同じで、隣にある同じ名前のファイルを空にしていた（2026-12-11 の別のスレッドのレビュー）。
        /// </summary>
        public static string UploadBeginScript(string path, string part, bool overwrite)
        {
            return "$p=" + Literal(path) + ";$t=" + Literal(part) + "\n" +
                   "$d=[IO.Path]::GetDirectoryName($p)\n" +
                   "if(-not $d -or -not [IO.Directory]::Exists($d)){'" + Tag + "ERR:nofolder';return}\n" +
                   "if([IO.Directory]::Exists($p)){'" + Tag + "ERR:folder';return}\n" +
                   (overwrite ? string.Empty : "if([IO.File]::Exists($p)){'" + Tag + "ERR:exists';return}\n") +
                   "try{[IO.File]::Open($t,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None).Dispose()}catch{'" + Tag + "ERR:part:'+($_.Exception.Message -replace '[\\r\\n]',' ');return}\n" +
                   "'" + Tag + "LEN:0'\n";
        }

        /// <summary>書きかけのファイルの終わりに足す（足したあとの大きさ LEN）。書きかけが無くなっていれば作らずに断る。</summary>
        public static string UploadChunkScript(string part, byte[] data, int offset, int count)
        {
            return "$t=" + Literal(part) + "\n" +
                   "$b=[Convert]::FromBase64String('" + Convert.ToBase64String(data, offset, count) + "')\n" +
                   "$f=[IO.File]::Open($t,[IO.FileMode]::Open,[IO.FileAccess]::Write,[IO.FileShare]::None)\n" +
                   "try{[void]$f.Seek(0,[IO.SeekOrigin]::End);$f.Write($b,0,$b.Length);'" + Tag + "LEN:'+$f.Length}finally{$f.Dispose()}\n";
        }

        /// <summary>
        /// 送り終える: 書きかけの SHA-256 が hash と同じなら、置く所に移す。上書きしないときは、あれば失敗する移し方（File.Move）で、確かめと移すの間に置かれたものも置き換えない。
        /// 上書きするときは、あれば File.Replace（控えは作らない。$null は PowerShell が空の文字列にして「パスの形式が無効」になったので [NullString]::Value）、無ければ File.Move。移せなければ OK を出さない（前は Move-Item -Force が失敗しても OK を出した。2026-12-11 の別のスレッドのレビュー）。
        /// 失敗したら書きかけを消す（消せたかは、呼ぶ側が片付けで確かめる）。
        /// </summary>
        public static string UploadEndScript(string path, string part, string hash, bool overwrite)
        {
            return "$p=" + Literal(path) + ";$t=" + Literal(part) + "\n" +
                   "$f=[IO.File]::Open($t,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)\n" +
                   "try{$s=[Security.Cryptography.SHA256]::Create();$h=(($s.ComputeHash($f)|ForEach-Object{$_.ToString('X2')}) -join '')}finally{$f.Dispose()}\n" +
                   "if($h -ne '" + hash + "'){Remove-Item -LiteralPath $t -Force -ErrorAction SilentlyContinue;'" + Tag + "ERR:hash';return}\n" +
                   (overwrite
                       ? "try{if([IO.File]::Exists($p)){[IO.File]::Replace($t,$p,[NullString]::Value)}else{[IO.File]::Move($t,$p)};$m=$null}catch{$m=$_.Exception.Message}\n"
                       : "try{[IO.File]::Move($t,$p);$m=$null}catch{$m=$_.Exception.Message}\n") +
                   "if($m -eq $null){'" + Tag + "OK';return}\n" +
                   "Remove-Item -LiteralPath $t -Force -ErrorAction SilentlyContinue\n" +
                   (overwrite ? string.Empty : "if([IO.File]::Exists($p)){'" + Tag + "ERR:exists';return}\n") +
                   "'" + Tag + "ERR:move:'+($m -replace '[\\r\\n]',' ')\n";
        }

        /// <summary>送るのをやめたときに、書きかけのファイル part を消す（この操作が作った名前だけ）。</summary>
        public static string UploadCleanupScript(string part)
        {
            return "Remove-Item -LiteralPath " + Literal(part) + " -Force -ErrorAction SilentlyContinue;if([IO.File]::Exists(" + Literal(part) + ")){'" + Tag + "ERR:left'}else{'" + Tag + "OK'}\n";
        }

        // ---------------------------------------------------------------
        // 答えを読む

        /// <summary>台本の出力から「TSZ-name:値」の値を読む（無ければ null）。DATA のような長い値も 1 行。</summary>
        public static string Field(string output, string name)
        {
            if (output == null) return null;
            var head = Tag + name + ":";
            foreach (var raw in output.Split('\n'))
            {
                var line = raw.TrimEnd('\r');
                if (line.StartsWith(head, StringComparison.Ordinal)) return line.Substring(head.Length);
                if (line == Tag + name) return string.Empty;
            }
            return null;
        }

        /// <summary>台本が ERR を返さず、期待した値も無いときの説明（出力の頭を外の文として添える）。</summary>
        private static string Unexpected(string output)
        {
            var text = MeshClient.Outside((output ?? string.Empty).Trim());
            return "端末の台本の答えを読めなかった" + (text.Length > 0 ? "（端末から届いた出力（外の文）: " + text + "）" : "（出力が無かった）");
        }

        private static string ErrorText(string code, string path)
        {
            var shown = "「" + MeshClient.Outside(path) + "」";
            switch (code)
            {
                case "missing": return "端末に " + shown + " が無い";
                case "folder": return "端末の " + shown + " はフォルダ（ファイルを指す）";
                case "nofolder": return "端末に、" + shown + " を置くフォルダが無い（先にフォルダを作るか、場所を確かめる）";
                case "exists": return "端末に " + shown + " がもうある（置き換えていない。上書きしてよいと頼まれているときだけ、上書きを付けて送り直す。自分で作った台本を置くのなら、上書きを付けずに、端末に置く名前を変えて送り直す）";
                case "hash": return "端末に書いたファイルの中身が、送ったものと合わなかった";
                default:
                    if (code.StartsWith("move:", StringComparison.Ordinal))
                        return "端末で " + shown + " に置けなかった（ほかのプログラムが開いている・権限が無いなど。端末から届いたわけ（外の文）: " + MeshClient.Outside(code.Substring(5)) + "）";
                    if (code.StartsWith("part:", StringComparison.Ordinal))
                        return "端末で書きかけのファイルを作れなかった（端末から届いたわけ（外の文）: " + MeshClient.Outside(code.Substring(5)) + "。何も置いていない）";
                    return "端末の台本が失敗した（端末から届いたわけ（外の文）: " + MeshClient.Outside(code) + "）";
            }
        }

        // ---------------------------------------------------------------
        // 何回かに分けて動かす

        /// <summary>
        /// 1 回動かすための道具（本物は MeshClient.Start と Wait。試験では偽の端末）。答えの出力、届かなければ null と problem。
        /// cleanup は、Tsuzuri が端末に置いた一時のもの（書きかけ・画面の一時ファイル）の片付け: -Cancel で操作をやめたあとも送る（利用者が「停止」・選び直しをしたあとは送らない）。
        /// </summary>
        public delegate string StepRunner(string script, bool asUser, bool cleanup, out string problem);

        /// <summary>まとめの MeshRun を作る（帳面に載せる。Operation に何をするか）。</summary>
        public static MeshRun NewOperation(MeshDevice device, string owner, string operation, string summary)
        {
            return new MeshRun { DeviceId = device.Id, DeviceName = device.Name, Owner = owner, Shell = "powershell", Command = summary, Started = DateTime.Now, Operation = operation };
        }

        /// <summary>画面を撮って folder に JPEG で置く。済んだら op を済ませる（出力は Tsuzuri の文。置いた場所を書く）。</summary>
        public static void Screenshot(MeshRun op, StepRunner step, string folder)
        {
            string problem;
            var remote = "C:\\Windows\\Temp\\tsuzuri-screen-" + Guid.NewGuid().ToString("N").Substring(0, 12) + ".jpg";
            var output = step(ScreenshotScript(remote), true, false, out problem);
            if (output == null)
            {
                // 止めた・答えが届かないときも、撮る台本は一時ファイルを置いたかもしれない
                op.Finish(null, problem + RemoveShot(step, remote));
                return;
            }
            var error = Field(output, "ERR");
            var session = Field(output, "SESSION");
            var size = Field(output, "SIZE");
            if (error != null || size == null)
            {
                var left = RemoveShot(step, remote);
                op.Finish(null, (error == null ? Unexpected(output)
                    : session == "0" ? "画面を撮れなかった（端末にログインしている人がいない。サインインの画面やロックの画面は撮れない）"
                    : "画面を撮れなかった（画面がロックされている・切り替えの最中など。端末から届いたわけ（外の文）: " + MeshClient.Outside(error) + "）") + left);
                return;
            }
            var path = Path.Combine(folder, "screen-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".jpg");
            string why;
            var ok = Fetch(step, remote, path, out why);
            var rest = RemoveShot(step, remote);
            if (!ok)
            {
                op.Finish(null, "撮った画面を受け取れなかった（" + why + "）" + rest);
                return;
            }
            op.Finish("画面を撮った（" + size + (session == "0" ? "。ログインしている人のセッションではない" : string.Empty) + "）。画像は次のファイル（Read で見る）: " + path + rest, null);
        }

        /// <summary>端末の画面の一時ファイルを消す（片付けとして）。消せなかったら、そのことを書いた文（消せたら空）。</summary>
        private static string RemoveShot(StepRunner step, string remote)
        {
            string problem;
            string output = null;
            try
            {
                output = step(DeleteScript(remote), false, true, out problem);
            }
            catch (Exception)
            {
            }
            return Field(output, "OK") != null ? string.Empty : "（端末に画面の一時ファイル「" + remote + "」が残っているかもしれない）";
        }

        /// <summary>端末のファイルを、このパソコンの local に受け取る（新しく作る。SHA-256 で確かめる）。うまくいかなければ false（why にわけ。local は消す）。</summary>
        private static bool Fetch(StepRunner step, string remotePath, string local, out string why)
        {
            why = null;
            FileStream stream = null;
            var made = false;
            try
            {
                long offset = 0, length = -1;
                using (var sha = SHA256.Create())
                {
                    while (length < 0 || offset < length)
                    {
                        string problem;
                        var output = step(DownloadScript(remotePath, offset, DownloadChunk), false, false, out problem);
                        if (output == null) throw new OperationFailed(problem);
                        var error = Field(output, "ERR");
                        if (error != null) throw new OperationFailed(ErrorText(error, remotePath));
                        long now;
                        var data = Field(output, "DATA");
                        if (!long.TryParse(Field(output, "LEN"), NumberStyles.Integer, CultureInfo.InvariantCulture, out now) || data == null) throw new OperationFailed(Unexpected(output));
                        if (length < 0)
                        {
                            if (now > MaxDownload) throw new OperationFailed("ファイルが大きすぎる（" + now + " バイト。" + MaxDownload / 1024 / 1024 + " MB まで。圧縮するか、要る所だけをコマンドで読む）");
                            length = now;
                            Directory.CreateDirectory(Path.GetDirectoryName(local));
                            stream = new FileStream(local, FileMode.CreateNew, FileAccess.Write);
                            made = true;
                        }
                        else if (now != length) throw new OperationFailed("受け取っている間に、端末のファイルの大きさが変わった（" + length + " → " + now + " バイト。書いている最中のファイルかもしれない）");
                        var bytes = Convert.FromBase64String(data);
                        if (bytes.Length == 0 && offset < length) throw new OperationFailed("端末のファイルを読み終える前に、中身が届かなくなった");
                        stream.Write(bytes, 0, bytes.Length);
                        sha.TransformBlock(bytes, 0, bytes.Length, null, 0);
                        offset += bytes.Length;
                    }
                    sha.TransformFinalBlock(new byte[0], 0, 0);
                    var mine = string.Concat(sha.Hash.Select(b => b.ToString("X2")));
                    stream.Dispose();
                    stream = null;
                    string problem2;
                    var check = step(HashScript(remotePath), false, false, out problem2);
                    if (check == null) throw new OperationFailed(problem2);
                    var theirs = Field(check, "HASH");
                    if (theirs == null) throw new OperationFailed(Unexpected(check));
                    if (!string.Equals(theirs, mine, StringComparison.OrdinalIgnoreCase)) throw new OperationFailed("受け取った中身が、端末のファイルと合わなかった（受け取っている間に書き換わったかもしれない）");
                    LastLength = length;
                    LastHash = mine;
                    made = false;
                    return true;
                }
            }
            catch (OperationFailed ex)
            {
                why = ex.Message;
            }
            catch (Exception ex)
            {
                why = ex.GetType().Name + " " + ex.Message;
            }
            finally
            {
                if (stream != null) stream.Dispose();
                if (made)
                {
                    try
                    {
                        File.Delete(local);
                    }
                    catch (Exception)
                    {
                    }
                }
            }
            return false;
        }

        [ThreadStatic] private static long LastLength;
        [ThreadStatic] private static string LastHash;

        /// <summary>端末のファイルを受け取り、folder の下の新しいフォルダに同じ名前で置く。</summary>
        public static void Download(MeshRun op, StepRunner step, string remotePath, string folder)
        {
            var target = Path.Combine(folder, "download-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N").Substring(0, 6));
            var local = Path.Combine(target, LocalName(remotePath));
            string why;
            if (!Fetch(step, remotePath, local, out why))
            {
                try
                {
                    if (Directory.Exists(target) && !Directory.EnumerateFileSystemEntries(target).Any()) Directory.Delete(target);
                }
                catch (Exception)
                {
                }
                op.Finish(null, why);
                return;
            }
            op.Finish("端末の「" + MeshClient.Outside(remotePath) + "」を受け取った（" + LastLength + " バイト。SHA-256 " + LastHash + "。端末のものと同じ）。次のファイルに置いた（中身は端末から届いた外のもの）: " + local, null);
        }

        /// <summary>このパソコンのファイル（読んだ中身 data）を、端末の remotePath に置く（overwrite でなければ、もうあるときは断る）。</summary>
        public static void Upload(MeshRun op, StepRunner step, byte[] data, string localPath, string remotePath, bool overwrite)
        {
            string problem;
            var part = remotePath + ".tsuzuri-" + Guid.NewGuid().ToString("N").Substring(0, 12) + ".part";
            var begun = false;
            var ending = false;   // 送り終える台本を送った（答えが届かなければ、置いたかどうか分からない）
            try
            {
                var output = step(UploadBeginScript(remotePath, part, overwrite), false, false, out problem);
                if (output == null)
                {
                    begun = true;   // 答えが無くても、書きかけを作ったかもしれない
                    throw new OperationFailed(problem);
                }
                var error = Field(output, "ERR");
                if (error != null) throw new OperationFailed(ErrorText(error, remotePath));
                if (Field(output, "LEN") != "0") throw new OperationFailed(Unexpected(output));
                begun = true;
                for (var at = 0; at < data.Length; at += UploadChunk)
                {
                    var count = Math.Min(UploadChunk, data.Length - at);
                    output = step(UploadChunkScript(part, data, at, count), false, false, out problem);
                    if (output == null) throw new OperationFailed(problem);
                    if (Field(output, "LEN") != (at + count).ToString(CultureInfo.InvariantCulture)) throw new OperationFailed("端末の書きかけのファイルの大きさが合わない（" + Unexpected(output) + "）");
                }
                string hash;
                using (var sha = SHA256.Create()) hash = string.Concat(sha.ComputeHash(data).Select(b => b.ToString("X2")));
                ending = true;
                output = step(UploadEndScript(remotePath, part, hash, overwrite), false, false, out problem);
                if (output == null) throw new OperationFailed(problem);
                error = Field(output, "ERR");
                if (error != null)
                {
                    ending = false;   // 台本が置かないと決めた。書きかけを消しに行った（消せたかは片付けで確かめる）
                    throw new OperationFailed(ErrorText(error, remotePath));
                }
                if (Field(output, "OK") == null) throw new OperationFailed(Unexpected(output));
                begun = false;
                op.Finish("このパソコンの「" + localPath + "」を、端末の「" + MeshClient.Outside(remotePath) + "」に置いた（" + data.Length + " バイト。SHA-256 " + hash + "。端末で確かめて同じ" + (overwrite ? "。あれば上書きした" : string.Empty) + "）", null);
            }
            catch (OperationFailed ex)
            {
                op.Finish(null, ex.Message + Cleanup(step, part, begun, ending, overwrite));
            }
            catch (Exception ex)
            {
                op.Finish(null, "送れなかった（" + ex.GetType().Name + " " + ex.Message + "）" + Cleanup(step, part, begun, ending, overwrite));
            }
        }

        /// <summary>このパソコンの送るファイルを読む。送れなければ null と、わけ（refusal。「何も送っていない」まで書いた文）。</summary>
        public static byte[] ReadUpload(string local, out string refusal)
        {
            refusal = null;
            try
            {
                if (string.IsNullOrEmpty(local) || !File.Exists(local))
                {
                    refusal = "このパソコンのファイル（-File）が無い: " + local + "（何も送っていない）。";
                    return null;
                }
                // AI に渡さない場所（目印のあるフォルダの下）のファイルは読まない。MCP の道具はフックを通らないので、ここで断る（2026-12-11 の別のスレッドのレビュー）
                if (Tsuzuri.Markdown.AiGuard.IsGuarded(local))
                {
                    refusal = "このファイルは、利用者が AI に渡さない場所（目印 " + Tsuzuri.Markdown.AiGuard.MarkerName + " のあるフォルダの下）にあるので送れない（読んでいない。何も送っていない）。";
                    return null;
                }
                var length = new FileInfo(local).Length;
                if (length > MaxUpload)
                {
                    refusal = "送るファイルが大きすぎる（" + length + " バイト。" + MaxUpload / 1024 / 1024 + " MB まで。何も送っていない）。";
                    return null;
                }
                return File.ReadAllBytes(local);
            }
            catch (Exception ex)
            {
                refusal = "このパソコンのファイル（-File）を読めなかった（" + ex.Message + "。何も送っていない）。";
                return null;
            }
        }

        /// <summary>送りかけの書きかけのファイルを消し、そのことを文にする（送り始めていなければ空）。</summary>
        private static string Cleanup(StepRunner step, string part, bool begun, bool ending, bool overwrite)
        {
            if (!begun) return string.Empty;
            string problem;
            string output = null;
            try
            {
                output = step(UploadCleanupScript(part), false, true, out problem);
            }
            catch (Exception)
            {
            }
            // 送り終える台本の答えが届かなかった: 端末では移し終えているかもしれない（2026-12-11 の見直し）
            if (ending)
                return "（送り終える所の答えが届かなかった・読めなかったので、置いたかどうか分からない。確かめるまでは置いたとしない（許されていれば、端末でその場所にファイルがあるかと中身（大きさ・SHA-256）を確かめる。利用者が「停止」を押した・その端末を外したあとなら、確かめずに利用者に伝える）" +
                       (overwrite ? "。元のファイルがもう置き換わっていることもある" : string.Empty) +
                       (Field(output, "OK") != null ? "。書きかけのファイルは端末に残っていない）" : "。端末に書きかけのファイル「" + MeshClient.Outside(part) + "」が残っているかもしれない）");
            return Field(output, "OK") != null ? "（端末の書きかけのファイルは消した。置いていない）"
                : "（置いていない。端末に書きかけのファイル「" + MeshClient.Outside(part) + "」が残っているかもしれない）";
        }

        /// <summary>端末の場所から、このパソコンに置く名前（使えない字は _ に）。</summary>
        public static string LocalName(string remotePath)
        {
            var name = (remotePath ?? string.Empty).Replace('/', '\\');
            var slash = name.LastIndexOf('\\');
            if (slash >= 0) name = name.Substring(slash + 1);
            // Windows で名前に使えない字（試験を Mac で回しても同じになるよう、字を書いておく）
            var invalid = Path.GetInvalidFileNameChars().Concat("<>:\"/\\|?*").ToArray();
            name = new string(name.Select(c => invalid.Contains(c) || c < ' ' ? '_' : c).ToArray()).Trim(' ', '.');
            return name.Length == 0 ? "file" : name.Length > 120 ? name.Substring(name.Length - 120) : name;
        }

        private sealed class OperationFailed : Exception
        {
            public OperationFailed(string message) : base(message)
            {
            }
        }
    }
}
