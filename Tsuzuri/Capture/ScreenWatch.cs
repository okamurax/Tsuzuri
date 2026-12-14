using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Tsuzuri.Capture
{
    /// <summary>変わった所の切り出し 1 つ（全体の左上からの場所と大きさ）。</summary>
    public sealed class ShotPiece
    {
        public int X { get; set; }
        public int Y { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
    }

    /// <summary>見張りで残したコマ（最後に残したコマから変わったもの。1 は初めの画面）。</summary>
    public sealed class WatchFrame
    {
        public int Number { get; set; }

        /// <summary>見張りを始めてからのミリ秒。</summary>
        public int Ms { get; set; }

        /// <summary>変わった所（全体の左上から）。</summary>
        public int X { get; set; }
        public int Y { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }

        public int FullWidth { get; set; }
        public int FullHeight { get; set; }

        /// <summary>変わった所だけの絵がある（無ければ、全体しか渡せない）。</summary>
        public bool HasPart { get; set; }

        public string WholeFile
        {
            get { return "frame-" + Number + ".png"; }
        }

        public string PartFile
        {
            get { return "frame-" + Number + ".part.png"; }
        }

        /// <summary>変わった所が離れていくつかあるとき、固まりごとの切り出し（2 つ以上。無ければ、変わった所は X・Y・Width・Height の 1 つ）。</summary>
        public List<ShotPiece> Pieces { get; private set; } = new List<ShotPiece>();

        public string PieceFile(int index)
        {
            return "frame-" + Number + ".p" + (index + 1) + ".png";
        }

        /// <summary>このコマの「変わった所だけ」の絵のファイル（1 つなら PartFile、分けてあればその全部）。</summary>
        public IEnumerable<string> PartFiles
        {
            get { return Pieces.Count > 1 ? Enumerable.Range(0, Pieces.Count).Select(PieceFile) : new[] { PartFile }; }
        }
    }

    /// <summary>見張りの様子（受け口の state.txt と log.txt）。画面にも Windows にも頼らない（tools/capture-check で確かめる）。</summary>
    public sealed class WatchState
    {
        public bool Done { get; set; }

        /// <summary>済んだわけ（time・frames・stopped・gone・replaced・changed・settled・resized・unsaved。Tsuzuri が足すもの: lost = 受け口が応えなくなった）。</summary>
        public string Reason { get; set; }

        public int Ms { get; set; }

        /// <summary>撮った回数。</summary>
        public int Samples { get; set; }

        public List<WatchFrame> Frames { get; private set; }

        public WatchState()
        {
            Frames = new List<WatchFrame>();
        }

        /// <summary>読めない行は飛ばす。state が読めなければ null。</summary>
        public static WatchState Parse(string state, string log)
        {
            var fields = (state ?? string.Empty).Trim().Split('\t');
            if (fields.Length < 4 || (fields[0] != "running" && fields[0] != "done")) return null;
            var result = new WatchState { Done = fields[0] == "done", Reason = fields[1] };
            int ms, samples;
            if (!int.TryParse(fields[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out ms) || !int.TryParse(fields[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out samples)) return null;
            result.Ms = ms;
            result.Samples = samples;
            foreach (var line in (log ?? string.Empty).Replace("\r\n", "\n").Split('\n'))
            {
                var parts = line.Split('\t');
                if (parts.Length < 9) continue;
                var numbers = new int[9];
                var ok = true;
                for (var index = 0; index < 9 && ok; index++) ok = int.TryParse(parts[index].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out numbers[index]) && numbers[index] >= 0;
                if (!ok || numbers[0] < 1 || numbers[6] < 1 || numbers[7] < 1) continue;
                var frame = new WatchFrame
                {
                    Number = numbers[0], Ms = numbers[1], X = numbers[2], Y = numbers[3], Width = numbers[4], Height = numbers[5],
                    FullWidth = numbers[6], FullHeight = numbers[7], HasPart = numbers[8] == 1,
                };
                // 10 個目: 分けた切り出し「x,y,幅,高さ;…」（読めなければ、分けていないものとして扱わず、全体だけ渡す）
                if (frame.HasPart && parts.Length > 9 && parts[9].Trim().Length > 0)
                {
                    foreach (var each in parts[9].Trim().Split(';'))
                    {
                        var values = each.Split(',');
                        int x, y, width, height;
                        if (values.Length == 4 && int.TryParse(values[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out x) && int.TryParse(values[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out y)
                            && int.TryParse(values[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out width) && int.TryParse(values[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out height)
                            && x >= 0 && y >= 0 && width > 0 && height > 0)
                        {
                            frame.Pieces.Add(new ShotPiece { X = x, Y = y, Width = width, Height = height });
                        }
                        else
                        {
                            frame.Pieces.Clear();
                            frame.HasPart = false;
                            break;
                        }
                    }
                    if (frame.Pieces.Count == 1) { frame.Pieces.Clear(); frame.HasPart = false; }
                }
                result.Frames.Add(frame);
            }
            return result;
        }

        public WatchFrame Find(int number)
        {
            return Frames.FirstOrDefault(frame => frame.Number == number);
        }

        /// <summary>
        /// 時刻の書き方（このパソコンの時計の「時:分:秒.ミリ秒」）。見張りのコマ・ブラウザの操作・通信・console で同じ書き方にして、Claude が並べて突き合わせられるようにする（2026-12-14）。
        /// </summary>
        public static string Clock(DateTime local)
        {
            return local.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
        }

        /// <summary>始めた時刻（UTC）から ms たった時刻。</summary>
        public static string Clock(DateTime startedUtc, int ms)
        {
            return Clock(startedUtc.AddMilliseconds(ms).ToLocalTime());
        }

        public static string Seconds(int ms)
        {
            return (ms / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + " 秒";
        }

        /// <summary>済んだわけを、Claude と利用者に見せる言葉にする。</summary>
        public static string ReasonText(string reason)
        {
            switch (reason)
            {
                case "time": return "頼んだ長さになった";
                case "frames": return "変わったコマが上限に達したので、早めに止まった（動き続ける画面は、間隔を長くして頼み直す）";
                case "stopped": return "止められた";
                case "gone": return "画面が無くなった・撮れなくなった（閉じた・しまった（Dock・最小化）・隠した・ほかの操作スペースへ行った）";
                case "replaced": return "次の見張りが始まった";
                case "disallowed": return "許しが切れた・届かなくなった（利用者が止めた・選び直した・Tsuzuri から Mac の受け口への知らせが途切れた）";
                case "unsaved": return "撮った絵を、続けて書けなかったので、済ませた（ディスクがいっぱい・フォルダが消えたなど。書けたコマだけが記録にある。利用者に伝える）";
                case "changed": return "見張っていた所が変わったので、そこで済ませた";
                case "settled": return "変わらないまま時間がたったので、落ち着いたとして済ませた";
                case "resized": return "ウィンドウの大きさが変わり、見張る範囲がずれたので、済ませた（全体を撮り直して、範囲を決め直す）";
                case "lost": return "撮る仕組みが応えなくなった（Mac の受け口が止まったなど）";
                default: return reason ?? string.Empty;
            }
        }

        /// <summary>変わった所が、全体のどの辺りか（左上・中央・右下など。広ければ「全体」）。</summary>
        public static string Where(WatchFrame frame)
        {
            return Where(frame.X, frame.Y, frame.Width, frame.Height, frame.FullWidth, frame.FullHeight);
        }

        public static string Where(int x, int y, int width, int height, int fullWidth, int fullHeight)
        {
            if ((long)width * height * 2 > (long)fullWidth * fullHeight) return "全体";
            var cx = (x + width / 2.0) / fullWidth;
            var cy = (y + height / 2.0) / fullHeight;
            var column = cx < 1 / 3.0 ? "左" : cx > 2 / 3.0 ? "右" : string.Empty;
            var row = cy < 1 / 3.0 ? "上" : cy > 2 / 3.0 ? "下" : string.Empty;
            if (column.Length == 0 && row.Length == 0) return "中央";
            return column + row;
        }

        /// <summary>コマの 1 行（「コマ 2  3.2 秒  右下の 400×120（左から 1500・上から 950）が変わった」）。</summary>
        /// <param name="startedUtc">見張りを始めた時刻（UTC）。あれば、秒の後ろにそのコマの時刻を書く。</param>
        /// <param name="cropped">範囲を指した見張り（絵は範囲だけ。「全体」と書かずに「見張った範囲」と書く）。</param>
        public static string FrameLine(WatchFrame frame, WatchFrame before, DateTime? startedUtc = null, bool cropped = false)
        {
            var head = "コマ " + frame.Number + "  " + Seconds(frame.Ms) + (startedUtc.HasValue ? "（" + Clock(startedUtc.Value, frame.Ms) + "）" : string.Empty) + "  ";
            if (frame.Number == 1) return head + "初めの画面（" + (cropped ? "見張った範囲 " : "全体 ") + frame.FullWidth + "×" + frame.FullHeight + "）";
            // 間引かない見張りで残した、変わっていないコマ（変わった所の広さが 0）
            if (frame.Width == 0 || frame.Height == 0) return head + "1 つ前のコマと同じ（変わっていない）";
            if (before != null && (before.FullWidth != frame.FullWidth || before.FullHeight != frame.FullHeight))
            {
                return head + "画面の大きさが変わった（" + frame.FullWidth + "×" + frame.FullHeight + "。全体だけ渡せる）";
            }
            var place = Where(frame);
            if (!frame.HasPart) return head + (cropped ? "見張った範囲の全体にわたって変わった（範囲の全体だけ渡せる）" : "全体にわたって変わった（全体だけ渡せる）");
            if (frame.Pieces.Count > 1)
            {
                return head + frame.Pieces.Count + " か所が変わった: " + string.Join("・", frame.Pieces.Select(piece =>
                    Where(piece.X, piece.Y, piece.Width, piece.Height, frame.FullWidth, frame.FullHeight) + "の " + piece.Width + "×" + piece.Height + "（左から " + piece.X + "・上から " + piece.Y + "）"));
            }
            return head + place + "の " + frame.Width + "×" + frame.Height + "（左から " + frame.X + "・上から " + frame.Y + "）が変わった";
        }

        /// <summary>
        /// 見張りの記録を、Claude に渡す文にする（画像は渡さない。コマの番号で選ばせる）。
        /// label は撮った画面、seconds・intervalMs は頼んだ長さと間隔。
        /// </summary>
        /// <summary>実際に撮った平均の間隔（ミリ秒。2 回より少なければ 0）。</summary>
        public int ActualIntervalMs()
        {
            return Samples >= 2 ? Ms / (Samples - 1) : 0;
        }

        /// <param name="extra">見張りの付け足しの説明（範囲・間引かない・早く済ませる決まり。行ごと。無ければ null）。cropped は範囲を指したか。</param>
        /// <summary>記録の文に出すコマの行（多すぎるときの、初めと終わりの行の数）。</summary>
        public const int LinesHead = 120;
        public const int LinesTail = 180;

        private static bool Unchanged(WatchFrame frame)
        {
            return frame.Number > 1 && (frame.Width == 0 || frame.Height == 0);
        }

        public string Describe(string label, int seconds, int intervalMs, DateTime? startedUtc = null, string extra = null, bool cropped = false, bool keepAll = false)
        {
            var text = new StringBuilder();
            text.Append("見張り: ").Append(Done ? "済んだ（" + ReasonText(Reason) + "）" : "続いている（" + Seconds(Ms) + " たった。頼んだ長さは " + seconds + " 秒）").Append("\n");
            text.Append("撮った画面: ").Append(label).Append("\n");
            if (startedUtc.HasValue)
                text.Append("始めた時刻: ").Append(Clock(startedUtc.Value, 0)).Append("（コマの「秒」は始めてからの秒、かっこの中はそのコマを撮り終えた時刻。時刻は Windows の時計で、ブラウザの操作・通信・console の時刻と同じ時計）\n");
            if (!string.IsNullOrEmpty(extra)) text.Append(extra.TrimEnd('\n')).Append("\n");
            text.Append(Seconds(intervalMs)).Append("ごとに ").Append(Samples).Append(" 回撮って、残したコマは ").Append(Frames.Count).Append(keepAll ? " 枚（間引かずに、撮れたコマを全部）。\n" : " 枚（初めの画面と、その前のコマから変わったもの）。\n");
            // 撮るのに時間がかかって、頼んだ間隔で撮れていなければ、実際の間隔も書く（2026-12-10。0.2 秒など短い間隔では、1 回撮るのに間隔より長くかかることがある）
            var actual = ActualIntervalMs();
            if (actual > intervalMs * 1.3) text.Append("（撮るのに時間がかかり、実際は平均 ").Append(Seconds(actual)).Append("ごとにしか撮れていない。それより短い変化は写っていないことがある）\n");
            WatchFrame before = null;
            var lines = new List<string>();
            for (var index = 0; index < Frames.Count; index++)
            {
                var frame = Frames[index];
                // 間引かない見張りで、変わっていないコマが 4 枚以上続く所は、1 行にまとめる（記録を長くしない）
                var last = index;
                while (Unchanged(frame) && last + 1 < Frames.Count && Unchanged(Frames[last + 1])) last++;
                if (last - index >= 3)
                {
                    var end = Frames[last];
                    lines.Add("コマ " + frame.Number + "〜" + end.Number + "  " + Seconds(frame.Ms) + "〜" + Seconds(end.Ms)
                              + (startedUtc.HasValue ? "（" + Clock(startedUtc.Value, frame.Ms) + "〜" + Clock(startedUtc.Value, end.Ms) + "）" : string.Empty)
                              + "  どれも 1 つ前のコマと同じ（変わっていない。" + (last - index + 1) + " 枚）");
                    before = end;
                    index = last;
                    continue;
                }
                lines.Add(FrameLine(frame, before, startedUtc, cropped));
                before = frame;
            }
            // 行が多すぎると、Claude に届く前に答えが切れる: 初めと終わりだけ出して、間は省いたと書く
            if (lines.Count > LinesHead + LinesTail + 20)
            {
                var skipped = lines.Count - LinesHead - LinesTail;
                foreach (var line in lines.Take(LinesHead)) text.Append(line).Append("\n");
                text.Append("（行が多いので、間の ").Append(skipped).Append(" 行は省いた。省いたコマの絵も -Frame で読める。行を全部見たいときは、-Interval を長くするか -Area で絞って、見張り直す）\n");
                foreach (var line in lines.Skip(lines.Count - LinesTail)) text.Append(line).Append("\n");
            }
            else foreach (var line in lines) text.Append(line).Append("\n");
            if (before != null && Ms - before.Ms >= intervalMs && Ms > 0)
            {
                text.Append("コマ ").Append(before.Number).Append(" のあと ").Append(Seconds(Ms - before.Ms)).Append("は、変わっていない");
                text.Append(Done ? "。\n" : "（今のところ）。\n");
            }
            return text.ToString().TrimEnd('\n');
        }
    }
}
