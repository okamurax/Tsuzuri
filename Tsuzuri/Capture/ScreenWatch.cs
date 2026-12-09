using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Tsuzuri.Capture
{
    /// <summary>「キャプチャ画像を添付」で撮った結果（2026-12-09）。前に渡した絵と比べて、全体・変わった所だけ・同じ のどれを置いたか。</summary>
    /// <summary>変わった所の切り出し 1 つ（全体の左上からの場所と大きさ。Image は、持ってきた絵の場所）。</summary>
    public sealed class ShotPiece
    {
        public int X { get; set; }
        public int Y { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public string Image { get; set; }
    }

    public sealed class ShotResult
    {
        public const string Whole = "whole";
        public const string Same = "same";
        public const string Part = "part";

        /// <summary>操作の答えで: 変わった所が離れていくつかあり、固まりごとに分けて置いた（Pieces）。</summary>
        public const string Parts = "parts";

        public List<ShotPiece> Pieces { get; private set; } = new List<ShotPiece>();

        /// <summary>撮った画面（番号・題は今のもの）。</summary>
        public CaptureWindow Window { get; set; }

        /// <summary>whole・same・part。</summary>
        public string Kind { get; set; }

        /// <summary>変わった所（part のとき。全体の左上から）。</summary>
        public int X { get; set; }
        public int Y { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }

        /// <summary>操作の頼みで: 押す所の辺りが、その会話に最後に渡した絵から変わっていたので、操作せずに今の全体を置いた。</summary>
        public bool Stale { get; set; }


        /// <summary>全体の大きさ（古い受け口は言わないので 0）。</summary>
        public int FullWidth { get; set; }
        public int FullHeight { get; set; }

        /// <summary>受け口の答え（1 行目は撮った画面、2 行目は形）を読む。形が無い・読めないものは全体（古い受け口）。</summary>
        public static ShotResult Parse(string answer, CaptureWindow asked)
        {
            var lines = (answer ?? string.Empty).Replace("\r\n", "\n").Split('\n');
            var list = MacCapture.ParseList(lines.Length > 0 ? lines[0] : string.Empty);
            var result = new ShotResult { Window = list.Count > 0 ? list[0] : asked, Kind = Whole, Stale = lines.Length > 2 && lines[2].Trim() == "stale" };
            var parts = lines.Length > 1 ? lines[1].Split('\t') : new string[0];
            if (parts.Length > 4 && parts[0] == Parts)
            {
                // parts→全体の幅→全体の高さ→「x,y,幅,高さ」…（2 つ以上）
                int fullWidth, fullHeight;
                if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out fullWidth) || !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out fullHeight) || fullWidth <= 0 || fullHeight <= 0) return result;
                var pieces = new List<ShotPiece>();
                for (var index = 3; index < parts.Length; index++)
                {
                    var each = parts[index].Split(',');
                    int x, y, width, height;
                    if (each.Length != 4 || !int.TryParse(each[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out x) || !int.TryParse(each[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out y)
                        || !int.TryParse(each[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out width) || !int.TryParse(each[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out height)
                        || x < 0 || y < 0 || width <= 0 || height <= 0) return result;
                    pieces.Add(new ShotPiece { X = x, Y = y, Width = width, Height = height });
                }
                result.Kind = Parts;
                result.FullWidth = fullWidth;
                result.FullHeight = fullHeight;
                result.Pieces = pieces;
                return result;
            }
            var numbers = new List<int>();
            for (var index = 1; index < parts.Length; index++)
            {
                int number;
                if (!int.TryParse(parts[index].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number) || number < 0) return result;
                numbers.Add(number);
            }
            if (parts.Length > 0 && parts[0] == Part && numbers.Count == 6 && numbers[2] > 0 && numbers[3] > 0)
            {
                result.Kind = Part;
                result.X = numbers[0];
                result.Y = numbers[1];
                result.Width = numbers[2];
                result.Height = numbers[3];
                result.FullWidth = numbers[4];
                result.FullHeight = numbers[5];
            }
            else if (parts.Length > 0 && (parts[0] == Same || parts[0] == Whole) && numbers.Count == 2)
            {
                result.Kind = parts[0];
                result.FullWidth = numbers[0];
                result.FullHeight = numbers[1];
            }
            return result;
        }

        /// <summary>変わった所だけを渡すときに、会話の入力欄に添える一言（Claude が、どの画面のどこかを取り違えないように）。</summary>
        public string PartNote()
        {
            return "（この画像は、前に渡した画面 " + FullWidth + "×" + FullHeight + " のうち、変わった所だけ: 左から " + X + "・上から " + Y + " の " + Width + "×" + Height + "。ほかは前と同じ）";
        }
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

        /// <summary>済んだわけ（time・frames・stopped・gone・replaced。Tsuzuri が足すもの: lost = 受け口が応えなくなった）。</summary>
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
                case "gone": return "画面が無くなった・撮れなくなった（閉じた・Dock にしまった）";
                case "replaced": return "次の見張りが始まった";
                case "lost": return "Mac の受け口が応えなくなった";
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
        public static string FrameLine(WatchFrame frame, WatchFrame before)
        {
            var head = "コマ " + frame.Number + "  " + Seconds(frame.Ms) + "  ";
            if (frame.Number == 1) return head + "初めの画面（全体 " + frame.FullWidth + "×" + frame.FullHeight + "）";
            if (before != null && (before.FullWidth != frame.FullWidth || before.FullHeight != frame.FullHeight))
            {
                return head + "画面の大きさが変わった（" + frame.FullWidth + "×" + frame.FullHeight + "。全体だけ渡せる）";
            }
            var place = Where(frame);
            if (!frame.HasPart) return head + "全体にわたって変わった（全体だけ渡せる）";
            if (frame.Pieces.Count > 1)
            {
                return head + frame.Pieces.Count + " か所が変わった: " + string.Join("・", frame.Pieces.Select(piece =>
                    Where(piece.X, piece.Y, piece.Width, piece.Height, frame.FullWidth, frame.FullHeight) + "の " + piece.Width + "×" + piece.Height + "（左から " + piece.X + "・上から " + piece.Y + "）"));
            }
            return head + place + "の " + frame.Width + "×" + frame.Height + "（左から " + frame.X + "・上から " + frame.Y + "）が変わった";
        }

        /// <summary>
        /// 見張りの記録を、Claude に渡す文にする（画像は渡さない。コマの番号で選ばせる）。
        /// label は撮った画面、seconds・intervalMs は頼んだ長さと間隔、left はこの見張りでまだ渡せる画像の枚数。
        /// </summary>
        public string Describe(string label, int seconds, int intervalMs, int left)
        {
            var text = new StringBuilder();
            text.Append("見張り: ").Append(Done ? "済んだ（" + ReasonText(Reason) + "）" : "続いている（" + Seconds(Ms) + " たった。頼んだ長さは " + seconds + " 秒）").Append("\n");
            text.Append("撮った画面: ").Append(label).Append("\n");
            text.Append(Seconds(intervalMs)).Append("ごとに ").Append(Samples).Append(" 回撮って、残したコマは ").Append(Frames.Count).Append(" 枚（初めの画面と、その前のコマから変わったもの）。\n");
            WatchFrame before = null;
            foreach (var frame in Frames)
            {
                text.Append(FrameLine(frame, before)).Append("\n");
                before = frame;
            }
            if (before != null && Ms - before.Ms >= intervalMs && Ms > 0)
            {
                text.Append("コマ ").Append(before.Number).Append(" のあと ").Append(Seconds(Ms - before.Ms)).Append("は、変わっていない");
                text.Append(Done ? "。\n" : "（今のところ）。\n");
            }
            text.Append("この見張りで渡せる画像は、あと ").Append(Math.Max(0, left)).Append(" 枚。");
            return text.ToString();
        }
    }
}
