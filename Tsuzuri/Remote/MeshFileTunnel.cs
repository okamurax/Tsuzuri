using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using TsuzuriMcp;

namespace Tsuzuri.Remote
{
    /// <summary>端末のフォルダの中の 1 つ（MeshCentral のファイルの口の ls の答え）。</summary>
    public sealed class MeshEntry
    {
        public string Name;
        /// <summary>1 = ドライブ・2 = フォルダ・3 = ファイル。</summary>
        public int Kind;
        public long Size;
        /// <summary>ドライブの空き（ドライブだけ）。</summary>
        public long Free;
        /// <summary>更新の時刻（エージェントが返した文のまま。無ければ空）。</summary>
        public string Date = string.Empty;
    }

    /// <summary>
    /// MeshCentral のファイルの口（meshrelay の files。Web の画面の「ファイル」と同じ。2026-12-15）: フォルダの一覧・フォルダを作る・消す・名前を変える・写す・移す・
    /// ファイルを送る・受け取る。コマンドに小分けして運ぶ形（MeshFiles）と違い、大きさの上限が無く、Windows でない端末でも使え、端末の「一度に 1 つ」のコマンドの枠をふさがない。
    /// 頼みと答えの形は MeshCentral 1.3.2 の agents/meshcore.js に合わせた。作る・消す・名前を変える・写す・移すは、エージェントが答えを返さないので、あとで一覧を読んで確かめる。
    /// 画面には頼らない（tools/mesh-check で確かめる）。
    /// </summary>
    public static class MeshFileTunnel
    {
        /// <summary>エージェントの答えを待つ長さ（1 つの知らせごと）。</summary>
        public static TimeSpan AnswerWait = TimeSpan.FromSeconds(45);

        private const int UploadBlock = 65000;
        private const int Window = 8;

        public static MeshTunnel Open(MeshAccount account, MeshDevice device, out string problem, out string fingerprint, Func<bool> stillAllowed = null)
        {
            return MeshClient.OpenTunnel(account, device, MeshClient.TunnelFiles, null, out problem, out fingerprint, stillAllowed);
        }

        /// <summary>端末の場所を、フォルダと名前に分ける（Windows は \、ほかは /。終わりの区切りは除く）。分けられなければ false（ドライブだけ・/ だけ）。</summary>
        public static bool Split(string path, bool windows, out string folder, out string name)
        {
            folder = name = null;
            var text = (path ?? string.Empty).Trim();
            if (windows) text = text.Replace('/', '\\');
            var separator = windows ? '\\' : '/';
            while (text.Length > 1 && text[text.Length - 1] == separator && !(windows && text.Length == 3 && text[1] == ':')) text = text.Substring(0, text.Length - 1);
            var at = text.LastIndexOf(separator);
            if (at < 0 || at == text.Length - 1) return false;
            name = text.Substring(at + 1);
            folder = text.Substring(0, at);
            // ドライブの直下・ルートの直下は、区切りを残す（C:\・/）
            if (windows && folder.Length == 2 && folder[1] == ':') folder += "\\";
            if (!windows && folder.Length == 0) folder = "/";
            return name.Length > 0;
        }

        /// <summary>端末の場所の形か（Windows は C:\… か \\…、ほかは / から）。</summary>
        public static bool Rooted(string path, bool windows)
        {
            var text = (path ?? string.Empty).Trim();
            if (!windows) return text.StartsWith("/", StringComparison.Ordinal);
            return System.Text.RegularExpressions.Regex.IsMatch(text, @"^([A-Za-z]:[\\/]|\\\\)");
        }

        // ---------------------------------------------------------------
        // 知らせを読む

        /// <summary>届いた知らせが JSON のオブジェクトならそれ（エージェントは JSON をバイトの知らせで送る）。ほかは null。</summary>
        private static Dictionary<string, object> AsJson(byte[] data)
        {
            if (data == null || data.Length < 2 || data[0] != (byte)'{') return null;
            try
            {
                return Json.Parse(Encoding.UTF8.GetString(data)) as Dictionary<string, object>;
            }
            catch (FormatException)
            {
                return null;
            }
        }

        private static string Text(Dictionary<string, object> map, string key)
        {
            object value;
            return map != null && map.TryGetValue(key, out value) && value is string ? (string)value : null;
        }

        /// <summary>
        /// answer が true を返す JSON の知らせが届くまで読む。届かなければ null（problem にわけ）。data があれば、JSON でない知らせ（ファイルの中身）をそこへ渡す。
        /// エージェントの知らせ（端末の側で許可を尋ねている、など）は notes にためる。
        /// </summary>
        private static Dictionary<string, object> Wait(MeshTunnel tunnel, Func<Dictionary<string, object>, bool> answer, CancellationToken cancel, List<string> notes, out string problem, Func<byte[], bool> data = null)
        {
            problem = null;
            while (true)
            {
                byte[] bytes;
                bool text;
                bool got;
                using (var limit = new CancellationTokenSource(AnswerWait))
                using (var either = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancel))
                {
                    got = tunnel.Receive(out bytes, out text, either.Token);
                    if (!got)
                    {
                        problem = cancel.IsCancellationRequested ? "やめた"
                            : limit.IsCancellationRequested ? "端末のエージェントが " + (int)AnswerWait.TotalSeconds + " 秒のうちに答えなかった" + Notes(notes)
                            : "端末のエージェントとのつながりが切れた（このアカウントに、その端末のファイルを扱う権限が無い・端末の側で、使っている人が許可を断った・端末が切れた、など）" + Notes(notes);
                        return null;
                    }
                }
                var control = MeshTunnel.Control(bytes);
                if (control != null)
                {
                    var message = Text(control, "msg");
                    if (Text(control, "type") == "console" && !string.IsNullOrEmpty(message) && notes != null && notes.Count < 10) notes.Add(MeshClient.Outside(message));
                    continue;
                }
                var json = AsJson(bytes);
                if (json != null && Text(json, "action") != null)
                {
                    if (answer(json)) return json;
                    continue;
                }
                if (data != null && !data(bytes)) return new Dictionary<string, object>();
            }
        }

        private static string Notes(List<string> notes)
        {
            return notes != null && notes.Count > 0 ? "。端末のエージェントからの知らせ（外の文）: " + string.Join(" / ", notes) : string.Empty;
        }

        // ---------------------------------------------------------------
        // 一覧・作る・消す・名前を変える・写す・移す

        /// <summary>フォルダの中の一覧（path が空なら、Windows はドライブの一覧・ほかは /）。読めなければ null（problem にわけ。フォルダが無い・読めないときも）。</summary>
        public static List<MeshEntry> List(MeshTunnel tunnel, string path, CancellationToken cancel, out string problem)
        {
            var reqid = "tsz" + Guid.NewGuid().ToString("N").Substring(0, 8);
            var notes = new List<string>();
            if (!tunnel.SendText(Json.Write(new Dictionary<string, object> { { "action", "ls" }, { "reqid", reqid }, { "path", path ?? string.Empty } })))
            {
                problem = "端末のエージェントとのつながりが切れた";
                return null;
            }
            // ls の答えには action が無い（path と dir と reqid）
            Dictionary<string, object> found = null;
            while (found == null)
            {
                byte[] bytes;
                bool text;
                using (var limit = new CancellationTokenSource(AnswerWait))
                using (var either = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancel))
                {
                    if (!tunnel.Receive(out bytes, out text, either.Token))
                    {
                        problem = cancel.IsCancellationRequested ? "やめた"
                            : limit.IsCancellationRequested ? "端末のエージェントが " + (int)AnswerWait.TotalSeconds + " 秒のうちに一覧を返さなかった（端末の側で、使っている人に許可を尋ねているのかもしれない）" + Notes(notes)
                            : "端末のエージェントとのつながりが切れた（このアカウントに、その端末のファイルを扱う権限が無い・端末の側で、使っている人が許可を断った・端末が切れた、など）" + Notes(notes);
                        return null;
                    }
                }
                var control = MeshTunnel.Control(bytes);
                if (control != null)
                {
                    var message = Text(control, "msg");
                    if (Text(control, "type") == "console" && !string.IsNullOrEmpty(message) && notes.Count < 10) notes.Add(MeshClient.Outside(message));
                    continue;
                }
                var json = AsJson(bytes);
                if (json != null && Text(json, "reqid") == reqid && json.ContainsKey("dir")) found = json;
            }
            object dir;
            found.TryGetValue("dir", out dir);
            var items = dir as List<object>;
            if (items == null)
            {
                problem = "その場所が無いか、フォルダとして読めない";
                return null;
            }
            var list = new List<MeshEntry>();
            foreach (var item in items.OfType<Dictionary<string, object>>())
            {
                var entry = new MeshEntry { Name = Text(item, "n") ?? string.Empty };
                object value;
                if (item.TryGetValue("t", out value) && value is double) entry.Kind = (int)(double)value;
                if (item.TryGetValue("s", out value) && value is double) entry.Size = (long)(double)value;
                if (item.TryGetValue("f", out value) && value is double) entry.Free = (long)(double)value;
                if (item.TryGetValue("d", out value) && value != null) entry.Date = value is string ? (string)value : Convert.ToString(value, CultureInfo.InvariantCulture);
                list.Add(entry);
            }
            problem = null;
            return list.OrderBy(entry => entry.Kind == 3 ? 1 : 0).ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>その場所にあるもの（フォルダの一覧から探す。名前は、Windows なら大文字と小文字を区別しない）。無ければ null（problem は、一覧を読めなかったときだけ）。</summary>
        public static MeshEntry Find(MeshTunnel tunnel, string folder, string name, bool windows, CancellationToken cancel, out string problem)
        {
            var list = List(tunnel, folder, cancel, out problem);
            if (list == null) return null;
            return list.FirstOrDefault(entry => string.Equals(entry.Name, name, windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
        }

        /// <summary>答えの無い頼み（mkdir・rm・rename・copy・move）を送る。送れなければ false。</summary>
        public static bool Tell(MeshTunnel tunnel, Dictionary<string, object> request)
        {
            return tunnel.SendText(Json.Write(request));
        }

        /// <summary>端末のファイルの SHA-384（16 進の小文字）。計れなければ null。</summary>
        public static string Hash(MeshTunnel tunnel, string folder, string name, CancellationToken cancel, out string problem)
        {
            var reqid = "tsz" + Guid.NewGuid().ToString("N").Substring(0, 8);
            if (!tunnel.SendText(Json.Write(new Dictionary<string, object> { { "action", "uploadhash" }, { "reqid", reqid }, { "path", folder }, { "name", name }, { "tag", "tsuzuri" } })))
            {
                problem = "端末のエージェントとのつながりが切れた";
                return null;
            }
            var answer = Wait(tunnel, json => Text(json, "action") == "uploadhash" && Text(json, "reqid") == reqid, cancel, new List<string>(), out problem);
            if (answer == null) return null;
            var hash = Text(answer, "hash");
            if (string.IsNullOrEmpty(hash)) problem = "端末のエージェントが、ファイルのハッシュを計れなかった";
            return string.IsNullOrEmpty(hash) ? null : hash.ToLowerInvariant();
        }

        public static string Sha384(Stream stream)
        {
            using (var sha = SHA384.Create())
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", string.Empty).ToLowerInvariant();
        }

        // ---------------------------------------------------------------
        // 送る・受け取る

        /// <summary>
        /// このパソコンのファイル（local）を、端末の folder に name の名前で書く（あれば上書きする。呼ぶ側が、書きかけの名前で送ってから名前を変える）。
        /// 書けたら true。progress には、送り終えたバイト。
        /// </summary>
        public static bool Upload(MeshTunnel tunnel, string local, string folder, string name, CancellationToken cancel, Action<long> progress, out string problem)
        {
            var reqid = "tsz" + Guid.NewGuid().ToString("N").Substring(0, 8);
            var notes = new List<string>();
            using (var file = new FileStream(local, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var size = file.Length;
                if (!tunnel.SendText(Json.Write(new Dictionary<string, object> { { "action", "upload" }, { "reqid", reqid }, { "path", folder }, { "name", name }, { "size", (double)size } })))
                {
                    problem = "端末のエージェントとのつながりが切れた";
                    return false;
                }
                var started = Wait(tunnel, json => Text(json, "reqid") == reqid && (Text(json, "action") == "uploadstart" || Text(json, "action") == "uploaderror"), cancel, notes, out problem);
                if (started == null) return false;
                if (Text(started, "action") == "uploaderror")
                {
                    problem = "端末のエージェントが、その場所にファイルを作れなかった（フォルダが無い・書く権限が無い・ほかのプログラムが開いている、など）";
                    return false;
                }
                var buffer = new byte[UploadBlock + 1];
                long sent = 0;
                var inFlight = 0;
                var eof = false;
                while (!eof || inFlight > 0)
                {
                    while (!eof && inFlight < Window)
                    {
                        var count = file.Read(buffer, 1, UploadBlock);
                        if (count <= 0) { eof = true; break; }
                        // 中身の頭が 0 か { なら、頭に 0 を足す（エージェントが JSON の頼みと取り違えないように。meshcore.js の決まり）
                        var escape = buffer[1] == 0 || buffer[1] == (byte)'{';
                        if (escape) buffer[0] = 0;
                        if (!tunnel.SendBinary(buffer, escape ? 0 : 1, escape ? count + 1 : count))
                        {
                            problem = "送っている途中で、端末のエージェントとのつながりが切れた";
                            return false;
                        }
                        sent += count;
                        inFlight++;
                    }
                    if (inFlight == 0) break;
                    var ack = Wait(tunnel, json => Text(json, "action") == "uploadack" || Text(json, "action") == "uploaderror", cancel, notes, out problem);
                    if (ack == null) return false;
                    if (Text(ack, "action") == "uploaderror")
                    {
                        problem = "端末のエージェントが、ファイルに書けなかった（空きが無い、など）";
                        return false;
                    }
                    inFlight--;
                    if (progress != null) progress(sent);
                }
                if (!tunnel.SendText(Json.Write(new Dictionary<string, object> { { "action", "uploaddone" }, { "reqid", reqid } })))
                {
                    problem = "送り終える所で、端末のエージェントとのつながりが切れた";
                    return false;
                }
                var done = Wait(tunnel, json => Text(json, "action") == "uploaddone", cancel, notes, out problem);
                return done != null;
            }
        }

        /// <summary>送りかけをやめる（エージェントが書きかけのファイルを消す）。</summary>
        public static void CancelUpload(MeshTunnel tunnel)
        {
            tunnel.SendText(Json.Write(new Dictionary<string, object> { { "action", "uploadcancel" } }));
        }

        /// <summary>端末のファイル（remote）を、このパソコンの local（新しく作る。あれば失敗）に受け取る。受け取れたら true（length に大きさ）。</summary>
        public static bool Download(MeshTunnel tunnel, string remote, string local, CancellationToken cancel, Action<long> progress, out long length, out string problem)
        {
            length = 0;
            var id = "tsz" + Guid.NewGuid().ToString("N").Substring(0, 8);
            var notes = new List<string>();
            if (!tunnel.SendText(Json.Write(new Dictionary<string, object> { { "action", "download" }, { "sub", "start" }, { "id", id }, { "path", remote } })))
            {
                problem = "端末のエージェントとのつながりが切れた";
                return false;
            }
            var started = Wait(tunnel, json => Text(json, "action") == "download" && (Text(json, "id") == id || Text(json, "sub") == "cancel"), cancel, notes, out problem);
            if (started == null)
            {
                // 開けないとき、エージェントは答えを返せずに黙ることがある（1.3.2 の meshcore.js）
                if (problem != null && problem.Contains("秒のうちに答えなかった")) problem = "端末のエージェントが、そのファイルを開けなかったらしい（無い・読む権限が無い・フォルダだった、など。答えが無かった）";
                return false;
            }
            if (Text(started, "sub") != "start")
            {
                problem = "端末のエージェントが、そのファイルを開けなかった（無い・読む権限が無い・フォルダだった、など）";
                return false;
            }
            Func<string, bool> tell = sub => tunnel.SendText(Json.Write(new Dictionary<string, object> { { "action", "download" }, { "sub", sub }, { "id", id } }));
            using (var file = new FileStream(local, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                long written = 0;
                var ended = false;
                var broken = false;
                // 初めに何個か先に頼んでおく（1 つ届くたびに次を 1 つ頼むので、いつも Window 個が途中にある）
                if (!tell("startack")) { problem = "端末のエージェントとのつながりが切れた"; return false; }
                for (var i = 1; i < Window; i++) tell("ack");
                var answer = Wait(tunnel, json => Text(json, "action") == "download" && Text(json, "sub") == "cancel", cancel, notes, out problem, bytes =>
                {
                    if (bytes.Length < 4) return true;
                    try
                    {
                        file.Write(bytes, 4, bytes.Length - 4);
                    }
                    catch (Exception)
                    {
                        broken = true;
                        return false;
                    }
                    written += bytes.Length - 4;
                    if ((bytes[3] & 1) != 0)
                    {
                        ended = true;
                        return false;
                    }
                    tell("ack");
                    if (progress != null) progress(written);
                    return true;
                });
                length = written;
                if (ended) { problem = null; return true; }
                if (broken) problem = "このパソコンに書けなかった（空きが無い、など）";
                else if (answer != null && problem == null) problem = "端末のエージェントが、途中で送るのをやめた";
                tell("stop");
                return false;
            }
        }
    }
}
