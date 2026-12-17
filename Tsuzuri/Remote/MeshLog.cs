using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace Tsuzuri.Remote
{
    /// <summary>
    /// Claude が MeshCentral の端末で動かしたコマンドの記録（2026-12-10。利用者の考え: 選ばせるのではなく、全部残すほうが安全）。
    /// 送る前に「送る」を書き、書けなければ送らない（記録の無いコマンドを端末で動かさない）。送れなかったら「送れなかった」、答えが届いたら出力を全部書く。
    /// 置き場所は %LOCALAPPDATA%\Tsuzuri\mesh-log（AI に渡す置き場所の外。Claude には読ませない）。日ごとのファイル（yyyy-MM-dd.log。UTF-8）に足していくだけで、消さない。
    /// 1 件は「==== 日時 送る [番号]」の行で始まり、結果は「---- 日時 … [番号]」の行（日をまたげば、その日のファイル）。コマンドと出力の行は頭に「  | 」を付けるので、中身に同じ形の行があっても、記録の区切りと取り違えない。
    /// 画面には頼らない（tools/mesh-check で確かめる）。どのメソッドもスレッドをまたいで呼んでよい。
    /// </summary>
    public sealed class MeshLog
    {
        private readonly object _gate = new object();
        private int _serial;

        public MeshLog(string folder)
        {
            Folder = folder;
        }

        /// <summary>記録を置くフォルダ。</summary>
        public string Folder { get; private set; }

        /// <summary>
        /// 送る前に書く。書けたら番号（結果を書くときに使う）、書けなければ null と、わけ（そのときは送らない）。
        /// owner は頼んだ会話、account は MeshCentral のサーバーとユーザー（パスワードは書かない）。
        /// </summary>
        public string BeforeSend(string owner, MeshAccount account, MeshDevice device, string shell, string command, out string problem)
        {
            var at = DateTime.Now;
            var id = at.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Interlocked.Increment(ref _serial).ToString(CultureInfo.InvariantCulture);
            var text = new StringBuilder();
            text.Append("==== ").Append(Stamp(at)).Append(" 送る [").Append(id).Append("]\n");
            text.Append("会話: ").Append(Line(owner)).Append('\n');
            text.Append("サーバー: ").Append(Line(account != null ? account.Url : null)).Append("  ユーザー: ").Append(Line(account != null ? account.User : null)).Append('\n');
            text.Append("端末: ").Append(Line(device != null ? device.Label : null)).Append("  ID: ").Append(Line(device != null ? device.Id : null)).Append('\n');
            text.Append("シェル: ").Append(Line(shell)).Append('\n');
            text.Append("コマンド:\n");
            Quote(text, command);
            return Append(at, text.ToString(), out problem) ? id : null;
        }

        /// <summary>送れなかった（つながらない・断られた・送る前に止められた）。</summary>
        public void NotSent(string id, string why)
        {
            var at = DateTime.Now;
            var text = new StringBuilder();
            text.Append("---- ").Append(Stamp(at)).Append(" 送れなかった [").Append(id).Append("]\n");
            Quote(text, why);
            string problem;
            Append(at, text.ToString(), out problem);
        }

        /// <summary>答えが届いた（出力を全部書く）・届かなかった（わけ）。run が済んでいなければ、待つのをやめたと書く。</summary>
        public void Finished(string id, MeshRun run)
        {
            var at = DateTime.Now;
            var text = new StringBuilder();
            if (!run.Done)
            {
                text.Append("---- ").Append(Stamp(at)).Append(" 答えを待つのをやめた（時間切れ。端末では動き続けているかもしれない） [").Append(id).Append("]\n");
            }
            else if (run.Problem != null)
            {
                text.Append("---- ").Append(Stamp(at)).Append(" 答えが届かなかった [").Append(id).Append("]\n");
                Quote(text, run.Problem);
            }
            else
            {
                var output = run.Output ?? string.Empty;
                var seconds = (run.Ended - run.Started).TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture);
                text.Append("---- ").Append(Stamp(at)).Append(" 済んだ（").Append(seconds).Append(" 秒。出力 ").Append(output.Length).Append(" 字） [").Append(id).Append("]\n");
                if (output.Length == 0) text.Append("  （出力なし）\n");
                else Quote(text, output);
            }
            string problem;
            Append(at, text.ToString(), out problem);
        }

        /// <summary>
        /// 途中の出来事を書く（2026-12-15。対話の端末に届いた出力・送り受けの結果など）。id は BeforeSend の番号。書けなくても続ける（送る前の記録は BeforeSend で済んでいる）。
        /// </summary>
        public void Record(string id, string title, string body)
        {
            var at = DateTime.Now;
            var text = new StringBuilder();
            text.Append("---- ").Append(Stamp(at)).Append(' ').Append(Line(title)).Append(" [").Append(id).Append("]\n");
            if (!string.IsNullOrEmpty(body)) Quote(text, body);
            string problem;
            Append(at, text.ToString(), out problem);
        }

        /// <summary>その日のファイルに足す（ほかが開いていれば少し待ってやり直す）。</summary>
        private bool Append(DateTime at, string text, out string problem)
        {
            problem = null;
            var bytes = new UTF8Encoding(false).GetBytes(text + "\n");
            lock (_gate)
            {
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        Directory.CreateDirectory(Folder);
                        var path = Path.Combine(Folder, at.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".log");
                        using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read))
                        {
                            stream.Write(bytes, 0, bytes.Length);
                            stream.Flush(true);
                        }
                        return true;
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException || ex is NotSupportedException)
                    {
                        if (attempt >= 4)
                        {
                            problem = "コマンドの記録（" + Folder + "）に書けなかった: " + ex.Message;
                            return false;
                        }
                        Thread.Sleep(100 * (attempt + 1));
                    }
                }
            }
        }

        private static string Stamp(DateTime at)
        {
            return at.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        }

        /// <summary>1 行に収める（改行・制御文字は空白に）。</summary>
        private static string Line(string text)
        {
            if (string.IsNullOrEmpty(text)) return "（無し）";
            var line = new StringBuilder(text.Length);
            foreach (var c in text) line.Append(char.IsControl(c) ? ' ' : c);
            return line.ToString();
        }

        /// <summary>中身を、行ごとに頭に「  | 」を付けて書く（記録の区切りの行と取り違えないように）。</summary>
        private static void Quote(StringBuilder text, string body)
        {
            var lines = (body ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            var count = lines.Length;
            if (count > 1 && lines[count - 1].Length == 0) count--;   // 終わりの改行の分は行にしない
            for (var i = 0; i < count; i++) text.Append("  | ").Append(lines[i]).Append('\n');
        }
    }
}
