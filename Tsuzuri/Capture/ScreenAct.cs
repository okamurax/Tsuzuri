using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Tsuzuri.Capture
{
    /// <summary>
    /// 画面の操作の頼み 1 つ（2026-12-09。利用者の考え: Claude が画面を自分で見て、マウスとキーボードで操作する）。
    /// Claude の頼み（operate.ps1 → パイプ）を読んで、Mac の受け口に渡す行と、利用者・Claude に見せる言い方を作る。
    /// 画面に頼らない（tools/capture-check で確かめる）。送る・歯止めは MacCapture.Act と MainWindow.Operate.cs。
    /// </summary>
    public sealed class ScreenAct
    {
        /// <summary>look・click・move・drag・scroll・type・key。</summary>
        public string Kind { get; private set; }

        /// <summary>受け口に渡す行（操作と、その引数をタブで）。</summary>
        public string Line { get; private set; }

        /// <summary>何をするか（「クリック（左から 300・上から 200）」など）。</summary>
        public string Describe { get; private set; }

        /// <summary>Claude が見た絵の大きさ（位置のある操作で要る）。</summary>
        public int SeenWidth { get; private set; }
        public int SeenHeight { get; private set; }

        /// <summary>操作のあと、撮るまで待つ時間（ミリ秒）。</summary>
        public int WaitMs { get; private set; }

        /// <summary>変わった所だけでなく、全体を返す。</summary>
        public bool Whole { get; private set; }

        /// <summary>頼んだ会話の印。</summary>
        public string Owner { get; private set; }

        /// <summary>操作そのものにかかる時間の見積もり（ミリ秒。長い文字は、打つのに時間がかかる。答えを待つ時間に足す）。</summary>
        public int WorkMs { get; private set; }

        public const int DefaultWaitMs = 600, MaxWaitMs = 5000, MaxText = 2000;

        /// <summary>1 回に打つ文字の中の、改行とタブの上限（1 つずつキーとして押すので、多いと時間がかかり、その間は止めにくい）。</summary>
        public const int MaxTextKeys = 100;

        public bool IsLook
        {
            get { return Kind == "look"; }
        }

        public bool Positional
        {
            get { return Kind == "click" || Kind == "move" || Kind == "drag" || Kind == "scroll"; }
        }

        private static readonly string[] Modifiers = { "cmd", "shift", "alt", "ctrl" };

        /// <summary>修飾キー（cmd+shift など）をそろえる。知らない名前があれば null。空は空。</summary>
        public static string CleanModifiers(string text)
        {
            var found = new List<string>();
            foreach (var part in (text ?? string.Empty).ToLowerInvariant().Split(new[] { '+', ' ', ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var name = part == "command" ? "cmd" : part == "option" || part == "opt" ? "alt" : part == "control" ? "ctrl" : part;
                if (!Modifiers.Contains(name)) return null;
                if (!found.Contains(name)) found.Add(name);
            }
            return string.Join("+", Modifiers.Where(found.Contains));
        }

        /// <summary>
        /// 「cmd+shift+a」のような書き方を、キーの名前と修飾キーに分ける（最後がキー）。読めなければ false。
        /// </summary>
        public static bool SplitKey(string text, out string key, out string modifiers)
        {
            key = null;
            modifiers = null;
            var value = (text ?? string.Empty).Trim().ToLowerInvariant();
            if (value.Length == 0) return false;
            // 「+」そのものは打てるキーに無い。最後の + の後ろがキー
            var cut = value.LastIndexOf('+');
            if (cut == value.Length - 1) return false;
            key = cut < 0 ? value : value.Substring(cut + 1).Trim();
            modifiers = CleanModifiers(cut < 0 ? string.Empty : value.Substring(0, cut));
            return modifiers != null && key.Length > 0 && key.IndexOfAny(new[] { '\t', '\n', '\r', ' ' }) < 0;
        }

        /// <summary>
        /// Claude の頼みを読む。fields は、パイプで届いた 1 行をタブで分けたもの:
        /// act→操作→会話の印→見た絵の幅→高さ→待つ時間(ミリ秒。空なら標準)→全体を返すか(0/1)→操作ごとの引数…
        ///   look（引数なし）／click→x→y→left か right→回数→修飾キー／move→x→y／drag→x→y→x2→y2／scroll→x→y→横→縦／type→文字の Base64／key→キー（cmd+a など）
        /// 読めなければ null と、わけ（何も操作していない）。
        /// </summary>
        public static ScreenAct Parse(string[] fields, out string problem)
        {
            problem = null;
            Func<int, string> field = index => fields.Length > index ? (fields[index] ?? string.Empty).Trim() : string.Empty;
            Func<int, int?> number = index =>
            {
                int value;
                return int.TryParse(field(index), NumberStyles.Integer, CultureInfo.InvariantCulture, out value) ? value : (int?)null;
            };
            var act = new ScreenAct { Kind = field(1), Owner = field(2), Whole = field(6) == "1", WaitMs = DefaultWaitMs };
            if (act.Owner.Length == 0)
            {
                problem = "どの会話の頼みか分からない（会話の印が無い）。Tsuzuri のセッションの切り替えの会話の中から、operate.ps1 で頼む。何も操作していない。";
                return null;
            }
            act.SeenWidth = number(3) ?? 0;
            act.SeenHeight = number(4) ?? 0;
            if (field(5).Length > 0)
            {
                var wait = number(5);
                if (wait == null || wait < 0 || wait > MaxWaitMs)
                {
                    problem = "待つ時間（-Wait）は 0〜" + (MaxWaitMs / 1000) + " 秒。何も操作していない。";
                    return null;
                }
                act.WaitMs = wait.Value;
            }
            if (act.Positional)
            {
                if (act.SeenWidth <= 0 || act.SeenHeight <= 0)
                {
                    problem = "位置のある操作には、見た画像の全体の大きさ（-Width と -Height。答えに出ている「全体 幅×高さ」）が要る。何も操作していない。";
                    return null;
                }
                var x = number(7);
                var y = number(8);
                if (x == null || y == null || x < 0 || y < 0 || x >= act.SeenWidth || y >= act.SeenHeight)
                {
                    problem = "位置（-X・-Y）は、全体の左上からの画素で、0 以上・全体の大きさ（" + act.SeenWidth + "×" + act.SeenHeight + "）より小さい数。何も操作していない。";
                    return null;
                }
            }
            switch (act.Kind)
            {
                case "look":
                    act.Line = "look";
                    act.Describe = "見るだけ";
                    return act;
                case "click":
                {
                    var right = field(9) == "right";
                    var count = number(10) ?? 1;
                    var modifiers = CleanModifiers(field(11));
                    if (count < 1 || count > 3 || modifiers == null)
                    {
                        problem = "クリックの回数は 1〜3、修飾キーは cmd・shift・alt・ctrl（+ でつなぐ）。何も操作していない。";
                        return null;
                    }
                    act.Line = "click\t" + number(7) + "\t" + number(8) + "\t" + (right ? "right" : "left") + "\t" + count + "\t" + modifiers;
                    act.Describe = (modifiers.Length > 0 ? modifiers + " を押しながら" : string.Empty) + (right ? "右クリック" : count == 2 ? "ダブルクリック" : count == 3 ? "3 回クリック" : "クリック") + Where(number(7).Value, number(8).Value);
                    return act;
                }
                case "move":
                    act.Line = "move\t" + number(7) + "\t" + number(8);
                    act.Describe = "マウスを動かす" + Where(number(7).Value, number(8).Value);
                    return act;
                case "drag":
                {
                    var x2 = number(9);
                    var y2 = number(10);
                    if (x2 == null || y2 == null || x2 < 0 || y2 < 0 || x2 >= act.SeenWidth || y2 >= act.SeenHeight)
                    {
                        problem = "動かす先（-ToX・-ToY）は、全体の左上からの画素で、0 以上・全体の大きさ（" + act.SeenWidth + "×" + act.SeenHeight + "）より小さい数。何も操作していない。";
                        return null;
                    }
                    act.Line = "drag\t" + number(7) + "\t" + number(8) + "\t" + x2 + "\t" + y2;
                    act.Describe = "ドラッグ" + Where(number(7).Value, number(8).Value) + "から" + Where(x2.Value, y2.Value) + "へ";
                    return act;
                }
                case "scroll":
                {
                    var across = number(9) ?? 0;
                    var down = number(10) ?? 0;
                    if ((across == 0 && down == 0) || Math.Abs(across) > 50 || Math.Abs(down) > 50)
                    {
                        problem = "スクロールの量（-Lines。横は -Across）は、0 でない -50〜50 の行数。何も操作していない。";
                        return null;
                    }
                    act.Line = "scroll\t" + number(7) + "\t" + number(8) + "\t" + across + "\t" + down;
                    act.Describe = "スクロール" + Where(number(7).Value, number(8).Value) + "で、" + (down != 0 ? (down > 0 ? "下へ " : "上へ ") + Math.Abs(down) + " 行" : string.Empty) + (across != 0 ? (down != 0 ? "・" : string.Empty) + (across > 0 ? "右へ " : "左へ ") + Math.Abs(across) + " 行" : string.Empty);
                    return act;
                }
                case "type":
                {
                    string text;
                    try
                    {
                        text = Encoding.UTF8.GetString(Convert.FromBase64String(field(7)));
                    }
                    catch (FormatException)
                    {
                        problem = "打つ文字を読めない（Base64 でない）。何も操作していない。";
                        return null;
                    }
                    text = text.Replace("\r\n", "\n").Replace('\r', '\n');
                    // 終わりの改行は打たない（ファイルに書くと終わりに改行が付きやすく、それが Enter になると、1 行の欄に打っただけでフォームが送信される）
                    var kept = text.TrimEnd('\n');
                    var dropped = kept.Length < text.Length;
                    text = kept;
                    if (text.Length == 0 && dropped)
                    {
                        problem = "打つ文字が改行だけ。Enter を押すなら、-Key enter で頼む。何も操作していない。";
                        return null;
                    }
                    if (text.Length == 0 || text.Length > MaxText)
                    {
                        problem = "打つ文字は 1〜" + MaxText + " 字。何も操作していない。";
                        return null;
                    }
                    if (text.Any(each => char.IsControl(each) && each != '\n' && each != '\t'))
                    {
                        problem = "打つ文字に、改行とタブのほかの制御文字がある。何も操作していない。";
                        return null;
                    }
                    act.Line = "type\t" + Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
                    var breaks = text.Count(each => each == '\n');
                    var tabs = text.Count(each => each == '\t');
                    if (breaks + tabs > MaxTextKeys)
                    {
                        problem = "打つ文字の中の改行とタブは、1 回に合わせて " + MaxTextKeys + " 個まで（分けて頼む）。何も操作していない。";
                        return null;
                    }
                    act.WorkMs = text.Length * 5 + (breaks + tabs) * 80;
                    act.Describe = "文字を打つ（" + text.Length + " 字"
                                   + (breaks > 0 ? "。間の改行 " + breaks + " 個は Enter として押す" : string.Empty)
                                   + (tabs > 0 ? "。タブ " + tabs + " 個は Tab として押す" : string.Empty)
                                   + (dropped ? "。終わりの改行は打っていない（Enter を押すなら、別に -Key enter）" : string.Empty) + "）";
                    return act;
                }
                case "key":
                {
                    string key, modifiers;
                    if (!SplitKey(field(7), out key, out modifiers))
                    {
                        problem = "キーの書き方が違う（-Key enter、-Key cmd+a のように、修飾キーを + でつないで最後にキー）。何も操作していない。";
                        return null;
                    }
                    act.Line = "key\t" + key + "\t" + modifiers;
                    act.Describe = "キーを押す（" + (modifiers.Length > 0 ? modifiers + "+" : string.Empty) + key + "）";
                    return act;
                }
                default:
                    problem = "知らない操作（" + act.Kind + "）。operate.ps1 を使う。何も操作していない。";
                    return null;
            }
        }

        private static string Where(int x, int y)
        {
            return "（左から " + x + "・上から " + y + "）";
        }

        /// <summary>
        /// 操作させない画面か（させないなら、わけ。させてよければ null）。
        /// Tsuzuri 自身の画面は操作させない: 会話の端末には Claude Code の許可の尋ねが出るので、操作できると Claude が自分で「許す」を押せる。
        /// 許しのボタンも自分で押せる。Mac の設定（許可を自分に与えられる）と、受け口そのものも同じ。
        /// ownTitles は、Tsuzuri の今出ている窓の題（MainWindow.Operate.cs が渡す）。
        /// </summary>
        public static string Forbidden(CaptureWindow target, IEnumerable<string> ownTitles = null)
        {
            if (target == null) return null;
            var owner = (target.Owner ?? string.Empty).Trim();
            var label = target.Label ?? string.Empty;
            // Tsuzuri の今出ている窓と同じ題の画面（「メールの設定」など、題に Tsuzuri と出ない窓。Mac から見たアプリの名前には頼らない）
            var title = (target.Title ?? string.Empty).Trim();
            if (title.Length > 0 && ownTitles != null && ownTitles.Any(each => string.Equals((each ?? string.Empty).Trim(), title, StringComparison.OrdinalIgnoreCase)))
                return "Tsuzuri の今出ているウィンドウと同じ題の画面は、操作できない（Tsuzuri 自身の画面かもしれない。会話の端末の許可の尋ねを、Claude が自分で押せてしまうため）";
            if (label.IndexOf("Tsuzuri", StringComparison.OrdinalIgnoreCase) >= 0) return "アプリの名前か題に「Tsuzuri」を含む画面は、操作できない（Tsuzuri 自身の画面かもしれない。会話の端末の許可の尋ねを、Claude が自分で押せてしまうため。題に Tsuzuri と出ているだけのほかのアプリの画面も、見分けられないので同じ）";
            foreach (var name in new[] { "システム設定", "システム環境設定", "System Settings", "System Preferences", "設定", "Settings" })
            {
                if (string.Equals(owner, name, StringComparison.OrdinalIgnoreCase)) return "Mac・Windows の設定の画面は、操作できない（許可や設定を、Claude が自分で変えられてしまうため）";
            }
            // VM の画面の全体（Coherence でない表示）・画面共有: その中に Tsuzuri 自身が写りうる
            foreach (var name in new[] { "Parallels Desktop", "画面共有", "Screen Sharing" })
            {
                if (string.Equals(owner, name, StringComparison.OrdinalIgnoreCase)) return "VM やほかの機器の画面の全体を写す画面は、操作できない（その中に Tsuzuri 自身が写りうるため）";
            }
            return null;
        }

        /// <summary>操作の結果を、Claude への文にする。image は置いた絵の場所（same のときは無い）。</summary>
        /// <param name="ranged">対象が範囲か（利用者が「ウィンドウ範囲を選ぶ」で選んだ）。false なら、選んだウィンドウそのもの。</param>
        public string Answer(ShotResult result, string image, bool ranged = true)
        {
            var text = new StringBuilder();
            var label = result.Window != null ? result.Window.Label : string.Empty;
            var range = ranged
                ? "対象の範囲（利用者が選んだ画面「" + label + "」が、選んだときにあった所。今そこに見えているもの）"
                : "対象のウィンドウ「" + label + "」（そのウィンドウだけ。重なったほかの画面や、そこから出たメニュー・ダイアログは写らない）";
            if (IsLook) text.Append(range).Append("の全体（").Append(result.FullWidth).Append("×").Append(result.FullHeight).Append("）。");
            else if (result.Stale) text.Append("何も操作していない（頼みは: ").Append(Describe).Append("）。").Append(range).Append("。");
            else text.Append("操作した: ").Append(Describe).Append("。").Append(range).Append("。");
            text.Append('\n');
            if (result.Stale)
            {
                text.Append("押す所の辺りが、この会話が最後に見た画面から変わっていた（読み込みが済んで並びが動いた、など）ので、古い位置では押さなかった。今の全体（")
                    .Append(result.FullWidth).Append("×").Append(result.FullHeight).Append("）を返す。この画像を読んで、位置を決め直してから頼み直す。\n");
            }
            else if (!IsLook)
            {
                var waited = (WaitMs / 1000.0).ToString("0.0", CultureInfo.InvariantCulture);
                if (result.Kind == ShotResult.Same)
                {
                    text.Append("操作の ").Append(waited).Append(" 秒あとの画面は、この会話が最後に見た画面から変わっていない（画像は無い）。効いていないか、変わるのにもっと時間がかかっている。\n");
                }
                else if (result.Kind == ShotResult.Parts)
                {
                    text.Append("操作の ").Append(waited).Append(" 秒あとの画面のうち、この会話が最後に見た画面から変わった所だけを、").Append(result.Pieces.Count).Append(" つに分けた画像（全体 ")
                        .Append(result.FullWidth).Append("×").Append(result.FullHeight).Append(" のうち。ほかは最後に見た画面と同じ。この操作のせいでない変化も入る）:\n");
                    for (var index = 0; index < result.Pieces.Count; index++)
                    {
                        var piece = result.Pieces[index];
                        text.Append("  ").Append(index + 1).Append(") 左から ").Append(piece.X).Append("・上から ").Append(piece.Y).Append(" の ").Append(piece.Width).Append("×").Append(piece.Height)
                            .Append("  画像のファイル（Read で読む）: ").Append(piece.Image).Append('\n');
                    }
                    text.Append("どの画像も、その画像の中の位置に、その行の「左から・上から」の数を足すと、全体の中の位置になる。要る画像だけ読めばよい（押した所に近いものから）。\n");
                }
                else if (result.Kind == ShotResult.Part)
                {
                    text.Append("操作の ").Append(waited).Append(" 秒あとの画面のうち、この会話が最後に見た画面から変わった所だけ: 全体 ").Append(result.FullWidth).Append("×").Append(result.FullHeight)
                        .Append(" のうち、左から ").Append(result.X).Append("・上から ").Append(result.Y).Append(" の ").Append(result.Width).Append("×").Append(result.Height)
                        .Append("（ほかは最後に見た画面と同じ。この操作のせいでない変化も入る。この画像の中の位置に、左から ").Append(result.X).Append("・上から ").Append(result.Y).Append(" を足すと、全体の中の位置になる）\n");
                }
                else
                {
                    text.Append("操作の ").Append(waited).Append(" 秒あとの全体（").Append(result.FullWidth).Append("×").Append(result.FullHeight).Append("）\n");
                }
            }
            if (image != null && result.Kind != ShotResult.Parts) text.Append("画像のファイル（Read で読む）: ").Append(image).Append('\n');
            text.Append("次に位置を言うときは、全体の左上からの画素で、-Width ").Append(result.FullWidth).Append(" -Height ").Append(result.FullHeight).Append(" を付ける。");
            return text.ToString();
        }
    }
}
