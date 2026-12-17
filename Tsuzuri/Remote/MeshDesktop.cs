using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;

namespace Tsuzuri.Remote
{
    /// <summary>
    /// 端末の画面を、マウスとキーボードで操作する（2026-12-15。MeshCentral の Web の画面の「デスクトップ」と同じ口。利用者の希望: MeshCentral をフルに使えるように）。
    /// 画面の絵は受け取らない（見るのは「画面を撮る」）。つないで、画面の大きさの知らせを待ち、操作を順に送って、閉じる。
    /// 操作は 1 行に 1 つの台本で受ける（Parse。画面に頼らないので tools/mesh-check で確かめる）:
    ///   move X Y / click X Y [left|right|middle] / dblclick X Y / drag X1 Y1 X2 Y2 / scroll X Y 量（上が正。1 目盛り 120） / type 文 / key ctrl+s / wait ミリ秒
    /// 送る形は MeshCentral 1.3.2 の public/scripts/agent-desktop-0.0.2.js に合わせた。
    /// </summary>
    public static class MeshDesktop
    {
        public sealed class Step
        {
            /// <summary>move・down・up・dblclick・scroll・text・keydown・keyup・wait。</summary>
            public string Kind;
            public int X, Y;
            /// <summary>マウスのボタン（2 = 左・8 = 右・0x20 = 中）、キーの番号（仮想キー）、スクロールの量、待つミリ秒。</summary>
            public int Value;
            public string Text;
        }

        public const int MaxSteps = 400;
        public const int MaxWait = 10000;

        private static readonly Dictionary<string, int> Keys = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            { "enter", 13 }, { "return", 13 }, { "tab", 9 }, { "esc", 27 }, { "escape", 27 }, { "backspace", 8 }, { "delete", 46 }, { "del", 46 }, { "insert", 45 },
            { "home", 36 }, { "end", 35 }, { "pageup", 33 }, { "pagedown", 34 }, { "left", 37 }, { "up", 38 }, { "right", 39 }, { "down", 40 }, { "space", 32 },
            { "ctrl", 17 }, { "control", 17 }, { "shift", 16 }, { "alt", 18 }, { "win", 91 }, { "windows", 91 }, { "apps", 93 }, { "menu", 93 },
            { "printscreen", 44 }, { "pause", 19 }, { "capslock", 20 }, { "numlock", 144 },
        };

        /// <summary>キーの名前を番号にする（a〜z・0〜9・f1〜f24・名前のあるキー）。知らなければ 0。</summary>
        public static int KeyCode(string name)
        {
            name = (name ?? string.Empty).Trim();
            int code;
            if (Keys.TryGetValue(name, out code)) return code;
            if (name.Length == 1)
            {
                var c = char.ToUpperInvariant(name[0]);
                if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')) return c;
            }
            int number;
            if (name.Length >= 2 && (name[0] == 'f' || name[0] == 'F') && int.TryParse(name.Substring(1), NumberStyles.None, CultureInfo.InvariantCulture, out number) && number >= 1 && number <= 24) return 111 + number;
            return 0;
        }

        private static bool Point(string[] words, int at, out int x, out int y)
        {
            x = y = 0;
            return words.Length > at + 1 && int.TryParse(words[at], NumberStyles.None, CultureInfo.InvariantCulture, out x) && int.TryParse(words[at + 1], NumberStyles.None, CultureInfo.InvariantCulture, out y)
                   && x <= 65535 && y <= 65535;
        }

        /// <summary>操作の台本を読む。読めなければ null（problem に、どの行がなぜ読めないか）。</summary>
        public static List<Step> Parse(string script, out string problem)
        {
            problem = null;
            var steps = new List<Step>();
            var number = 0;
            foreach (var raw in (script ?? string.Empty).Replace("\r", string.Empty).Split('\n'))
            {
                number++;
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;
                var words = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                var verb = words[0].ToLowerInvariant();
                int x, y;
                switch (verb)
                {
                    case "move":
                        if (!Point(words, 1, out x, out y) || words.Length != 3) { problem = number + " 行目: move は「move X Y」"; return null; }
                        steps.Add(new Step { Kind = "move", X = x, Y = y });
                        break;
                    case "click":
                    {
                        if (!Point(words, 1, out x, out y) || words.Length > 4) { problem = number + " 行目: click は「click X Y」か「click X Y right」（left・right・middle）"; return null; }
                        var button = words.Length == 4 ? words[3].ToLowerInvariant() : "left";
                        var code = button == "left" ? 2 : button == "right" ? 8 : button == "middle" ? 0x20 : 0;
                        if (code == 0) { problem = number + " 行目: ボタンは left・right・middle のどれか"; return null; }
                        steps.Add(new Step { Kind = "move", X = x, Y = y });
                        steps.Add(new Step { Kind = "down", X = x, Y = y, Value = code });
                        steps.Add(new Step { Kind = "up", X = x, Y = y, Value = code });
                        break;
                    }
                    case "dblclick":
                        if (!Point(words, 1, out x, out y) || words.Length != 3) { problem = number + " 行目: dblclick は「dblclick X Y」"; return null; }
                        steps.Add(new Step { Kind = "move", X = x, Y = y });
                        steps.Add(new Step { Kind = "dblclick", X = x, Y = y });
                        break;
                    case "drag":
                    {
                        int x2, y2;
                        if (!Point(words, 1, out x, out y) || !Point(words, 3, out x2, out y2) || words.Length != 5) { problem = number + " 行目: drag は「drag X1 Y1 X2 Y2」"; return null; }
                        steps.Add(new Step { Kind = "move", X = x, Y = y });
                        steps.Add(new Step { Kind = "down", X = x, Y = y, Value = 2 });
                        // 途中を何点か通る（1 度に飛ぶと、ドラッグと受け取らないアプリがある）
                        for (var i = 1; i <= 8; i++) steps.Add(new Step { Kind = "move", X = x + (x2 - x) * i / 8, Y = y + (y2 - y) * i / 8 });
                        steps.Add(new Step { Kind = "up", X = x2, Y = y2, Value = 2 });
                        break;
                    }
                    case "scroll":
                    {
                        int amount;
                        if (!Point(words, 1, out x, out y) || words.Length != 4 || !int.TryParse(words[3], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out amount) || amount == 0 || Math.Abs(amount) > 12000)
                        { problem = number + " 行目: scroll は「scroll X Y 量」（上が正・下が負。1 目盛り 120。±12000 まで）"; return null; }
                        steps.Add(new Step { Kind = "move", X = x, Y = y });
                        steps.Add(new Step { Kind = "scroll", X = x, Y = y, Value = amount });
                        break;
                    }
                    case "type":
                    {
                        var text = raw.TrimStart().Substring(4);
                        if (text.Length > 0 && (text[0] == ' ' || text[0] == '\t')) text = text.Substring(1);
                        if (text.Length == 0) { problem = number + " 行目: type は「type 打つ文」"; return null; }
                        steps.Add(new Step { Kind = "text", Text = text });
                        break;
                    }
                    case "key":
                    {
                        if (words.Length != 2) { problem = number + " 行目: key は「key enter」「key ctrl+s」（+ でつなぐ。空白を入れない）"; return null; }
                        var codes = new List<int>();
                        foreach (var name in words[1].Split('+'))
                        {
                            var code = KeyCode(name);
                            if (code == 0) { problem = number + " 行目: 知らないキー「" + name + "」（a〜z・0〜9・f1〜f24・enter・tab・esc・backspace・delete・insert・home・end・pageup・pagedown・left・up・right・down・space・ctrl・shift・alt・win・apps・printscreen）"; return null; }
                            codes.Add(code);
                        }
                        foreach (var code in codes) steps.Add(new Step { Kind = "keydown", Value = code });
                        foreach (var code in Enumerable.Reverse(codes)) steps.Add(new Step { Kind = "keyup", Value = code });
                        break;
                    }
                    case "wait":
                    {
                        int ms;
                        if (words.Length != 2 || !int.TryParse(words[1], NumberStyles.None, CultureInfo.InvariantCulture, out ms) || ms < 1 || ms > MaxWait) { problem = number + " 行目: wait は「wait ミリ秒」（1〜" + MaxWait + "）"; return null; }
                        steps.Add(new Step { Kind = "wait", Value = ms });
                        break;
                    }
                    default:
                        problem = number + " 行目: 知らない操作「" + verb + "」（move・click・dblclick・drag・scroll・type・key・wait）";
                        return null;
                }
                if (steps.Count > MaxSteps) { problem = "操作が多すぎる（1 回に " + MaxSteps + " 個まで。分けて送る）"; return null; }
            }
            if (steps.Count == 0) { problem = "操作が無い"; return null; }
            return steps;
        }

        private static byte[] Mouse(int button, int x, int y)
        {
            return new byte[] { 0, 2, 0, 10, 0, (byte)button, (byte)(x >> 8), (byte)x, (byte)(y >> 8), (byte)y };
        }

        /// <summary>1 つの操作を、エージェントに送るバイトにする（wait は null）。座標は、端末の画面の点。</summary>
        public static byte[] Encode(Step step)
        {
            switch (step.Kind)
            {
                case "move": return Mouse(0, step.X, step.Y);
                case "down": return Mouse(step.Value, step.X, step.Y);
                case "up": return Mouse((step.Value * 2) & 0xFF, step.X, step.Y);
                case "dblclick": return Mouse(0x88, step.X, step.Y);
                case "scroll":
                {
                    var delta = step.Value;
                    byte high, low;
                    if (delta < 0) { high = (byte)(255 - (Math.Abs(delta) >> 8)); low = (byte)(255 - (Math.Abs(delta) & 0xFF)); }
                    else { high = (byte)(delta >> 8); low = (byte)(delta & 0xFF); }
                    return new byte[] { 0, 2, 0, 12, 0, 0, (byte)(step.X >> 8), (byte)step.X, (byte)(step.Y >> 8), (byte)step.Y, high, low };
                }
                case "keydown": return new byte[] { 0, 1, 0, 6, 0, (byte)step.Value };
                case "keyup": return new byte[] { 0, 1, 0, 6, 1, (byte)step.Value };
                case "text":
                {
                    // 1 字ずつ、Unicode の字として押して離す（キーボードの配列に頼らない。日本語もそのまま）
                    var bytes = new List<byte>();
                    foreach (var c in step.Text)
                    {
                        bytes.AddRange(new byte[] { 0, 85, 0, 7, 0, (byte)(c >> 8), (byte)c });
                        bytes.AddRange(new byte[] { 0, 85, 0, 7, 1, (byte)(c >> 8), (byte)c });
                    }
                    return bytes.ToArray();
                }
                default: return null;
            }
        }

        /// <summary>届いた知らせから、画面の大きさ（番号 7 の知らせ）を探す。あれば true。</summary>
        public static bool ScreenSize(byte[] data, out int width, out int height)
        {
            width = height = 0;
            if (data == null) return false;
            var at = 0;
            while (at + 4 <= data.Length)
            {
                var command = (data[at] << 8) | data[at + 1];
                var size = (data[at + 2] << 8) | data[at + 3];
                if (command == 27 || size < 4) return false;   // 大きな知らせ（絵）・読めない形
                if (command == 7 && size >= 8 && at + 8 <= data.Length)
                {
                    width = (data[at + 4] << 8) | data[at + 5];
                    height = (data[at + 6] << 8) | data[at + 7];
                    return width > 0 && height > 0;
                }
                at += size;
            }
            return false;
        }

        /// <summary>
        /// 操作を送る。imageWidth・imageHeight が 0 でなければ、座標はその大きさの絵（撮った画面）の上の点として、端末の画面の点に直す。
        /// 送れたら、したことの文。送れなければ null（problem にわけ。証明書なら fingerprint）。
        /// </summary>
        public static string Run(MeshAccount account, MeshDevice device, List<Step> steps, int imageWidth, int imageHeight, CancellationToken cancel, out string problem, out string fingerprint, Func<bool> stillAllowed = null)
        {
            var tunnel = MeshClient.OpenTunnel(account, device, MeshClient.TunnelDesktop, null, out problem, out fingerprint, stillAllowed);
            if (tunnel == null) return null;
            using (tunnel)
            {
                // 画面の大きさの知らせを待つ（端末の側で、使っている人に許可を尋ねる設定なら、その答えも待つ）
                int width = 0, height = 0;
                var notes = new List<string>();
                using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45)))
                using (var either = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancel))
                {
                    while (width == 0)
                    {
                        byte[] data;
                        bool text;
                        if (!tunnel.Receive(out data, out text, either.Token))
                        {
                            problem = (cancel.IsCancellationRequested ? "やめた"
                                : limit.IsCancellationRequested ? "端末の画面の知らせが 45 秒のうちに届かなかった（端末の側で、使っている人に許可を尋ねている・画面が無い（だれもログインしていない・サーバーで画面が無い）、など）"
                                : "端末のエージェントとのつながりが切れた（このアカウントに、その端末の画面を操作する権限が無い・端末の側で、使っている人が許可を断った、など）") +
                                (notes.Count > 0 ? "。端末のエージェントからの知らせ（外の文）: " + string.Join(" / ", notes) : string.Empty) + "（何も操作していない）";
                            return null;
                        }
                        var control = MeshTunnel.Control(data);
                        if (control != null)
                        {
                            object type, message;
                            control.TryGetValue("type", out type);
                            if (type as string == "console" && control.TryGetValue("msg", out message) && message is string && ((string)message).Length > 0 && notes.Count < 10) notes.Add(MeshClient.Outside((string)message));
                            continue;
                        }
                        if (!text) ScreenSize(data, out width, out height);
                    }
                }
                if (stillAllowed != null && !stillAllowed())
                {
                    problem = "つないでいる間に、利用者が「停止」を押したか、端末を外したので、やめた（何も操作していない）";
                    return null;
                }
                // 届く絵は読み捨てる（読まないと、つながりが詰まる）
                var drain = new CancellationTokenSource();
                var draining = System.Threading.Tasks.Task.Run(() =>
                {
                    byte[] data;
                    bool text;
                    while (tunnel.Receive(out data, out text, drain.Token)) { }
                });
                // 送る前に、全部の点を端末の画面の点に直して、画面の中かを確かめる（2026-12-15 のレビュー: 1 つずつ送る直前に確かめていたので、
                // 終わりが画面の外のドラッグが、ボタンを押したまま止まった）
                var scaledSteps = new List<Step>();
                foreach (var step in steps)
                {
                    var scaled = step;
                    var pointed = step.Kind == "move" || step.Kind == "down" || step.Kind == "up" || step.Kind == "dblclick" || step.Kind == "scroll";
                    if (pointed && imageWidth > 0 && imageHeight > 0)
                        scaled = new Step { Kind = step.Kind, Value = step.Value, X = (int)((long)step.X * width / imageWidth), Y = (int)((long)step.Y * height / imageHeight) };
                    if (pointed && (scaled.X < 0 || scaled.Y < 0 || scaled.X >= width || scaled.Y >= height))
                    {
                        drain.Cancel();
                        problem = "座標（" + step.X + ", " + step.Y + "）が画面（" + (imageWidth > 0 ? imageWidth + "×" + imageHeight + " の絵" : width + "×" + height) + "）の外（何も操作していない）";
                        return null;
                    }
                    scaledSteps.Add(scaled);
                }
                var sent = 0;
                // 押したままのボタンとキー（途中でやめるとき、離してから終わる）
                var heldButton = 0;
                int heldX = 0, heldY = 0;
                var heldKeys = new List<int>();
                Func<string> release = () =>
                {
                    if (heldButton == 0 && heldKeys.Count == 0) return string.Empty;
                    var all = true;
                    if (heldButton != 0) all &= tunnel.SendBinary(Encode(new Step { Kind = "up", Value = heldButton, X = heldX, Y = heldY }));
                    for (var i = heldKeys.Count - 1; i >= 0; i--) all &= tunnel.SendBinary(Encode(new Step { Kind = "keyup", Value = heldKeys[i] }));
                    heldButton = 0;
                    heldKeys.Clear();
                    Thread.Sleep(200);
                    return all ? "。押したままだったボタン・キーは離した" : "。押したままだったボタン・キーを離す合図を送れなかった（端末で押したままになっているかもしれない。利用者に伝える）";
                };
                try
                {
                    foreach (var scaled in scaledSteps)
                    {
                        if (cancel.IsCancellationRequested || (stillAllowed != null && !stillAllowed()))
                        {
                            problem = "途中でやめた（" + sent + " 個の操作を送った。残りは送っていない" + release() + "）";
                            return null;
                        }
                        if (scaled.Kind == "wait")
                        {
                            if (cancel.WaitHandle.WaitOne(scaled.Value)) continue;
                            sent++;
                            continue;
                        }
                        var step = scaled;
                        if (!tunnel.SendBinary(Encode(scaled)))
                        {
                            problem = "操作を送っている途中で、端末のエージェントとのつながりが切れた（" + sent + " 個の操作を送った。残りは送っていない" +
                                      (heldButton != 0 || heldKeys.Count > 0 ? "。ボタンかキーを押したまま切れた（端末で押したままになっているかもしれない。利用者に伝える）" : string.Empty) + "）";
                            return null;
                        }
                        if (scaled.Kind == "down") { heldButton = scaled.Value; heldX = scaled.X; heldY = scaled.Y; }
                        else if (scaled.Kind == "up") heldButton = 0;
                        else if (scaled.Kind == "move" && heldButton != 0) { heldX = scaled.X; heldY = scaled.Y; }
                        else if (scaled.Kind == "keydown") heldKeys.Add(scaled.Value);
                        else if (scaled.Kind == "keyup") heldKeys.Remove(scaled.Value);
                        sent++;
                        // 操作の間を少し空ける（続けて送ると、押したまま動いたように受け取るアプリがある）
                        Thread.Sleep(step.Kind == "text" ? Math.Min(1500, 30 + step.Text.Length * 8) : 40);
                    }
                    Thread.Sleep(300);   // 最後の操作が届くのを待ってから閉じる
                }
                finally
                {
                    drain.Cancel();
                    try { draining.Wait(TimeSpan.FromSeconds(1)); } catch (Exception) { }
                }
                problem = null;
                return "操作を " + sent + " 個送った（端末の画面は " + width + "×" + height + (imageWidth > 0 ? "。座標は " + imageWidth + "×" + imageHeight + " の絵の点として直した" : string.Empty) +
                       (tunnel.Recorded ? "。MeshCentral がこの操作を録っている" : string.Empty) + "）";
            }
        }
    }
}
