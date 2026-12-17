using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace Tsuzuri.Markdown
{
    /// <summary>部分解析（IncrementalParser）に見せる、行の並びとしての文書。行は 1 から数える。位置は文書の頭からの字の数（改行も数える）。</summary>
    internal interface ILineText
    {
        int LineCount { get; }
        int TextLength { get; }
        /// <summary>その行の文字（改行は含めない）。</summary>
        string LineText(int number);
        /// <summary>その行の頭の位置。</summary>
        int LineOffset(int number);
        /// <summary>その位置のある行（行の終わり・改行の手前は、その行）。</summary>
        int LineAt(int offset);
        /// <summary>位置から length 字（改行もそのまま）。</summary>
        string Text(int offset, int length);
    }

    /// <summary>
    /// 部分解析（SPEC 8.6。2026-11-04）: 打った段落だけを Markdig で解析し直して、文書全体の解析結果に継ぎ足す。
    /// 守る約束は「継ぎ足した結果が、全体を解析し直した結果と必ず同じ」。使えるか分からないときは false を返す（呼ぶ側が全体を解析し直す）。
    /// 2026-12-18 に、編集面（Views/MarkdownView.cs の TryPatchModel・TryPatchLines）から、画面に頼らないここへ移した。
    /// 前は tools/parse-fuzz に写しを置いて確かめていて、写しと本体が少しずつ食い違っていた。今は tools/parse-fuzz がこのファイルをそのままコンパイルして動かす。
    /// ここを変えたら `bash tools/parse-fuzz.sh` を回す。
    /// </summary>
    internal static class IncrementalParser
    {
        /// <summary>解析し直すかたまりの行数の上限。これより長いかたまり（空行の無い長い表など）は全体を解析し直す。</summary>
        private const int PatchLineLimit = 400;

        /// <summary>
        /// 1 つの書き換え（editOffset の位置で removed を消して inserted を足した。document は書き換えたあと）を、model に継ぎ足す。
        /// できたら true と、差し替えた行（1 始まり）。できなければ model を変えずに false。
        /// </summary>
        /// <param name="spansLines">消した・足した文字に改行があるか（行の数が変わりうる）。</param>
        /// <param name="depthsChanged">段差を決め直したか。</param>
        /// <param name="linesShifted">後ろの行がずれたか（model は新しいものに替わっている）。</param>
        public static bool TryPatch(ref DocumentModel model, ILineText document, int editOffset, string removed, string inserted, bool spansLines,
            out int from, out int to, out bool depthsChanged, out bool linesShifted)
        {
            from = to = -1;
            depthsChanged = false;
            linesShifted = false;
            if (model == null || model.Fragile) return false;

            if (spansLines)
            {
                if (!PatchLines(ref model, document, editOffset, removed, inserted, out from, out to)) return false;

                depthsChanged = true;
                linesShifted = true;
                return true;
            }

            return PatchInLine(model, document, editOffset, removed, inserted, out from, out to, out depthsChanged);
        }

        /// <summary>
        /// 同じ行の中の書き換え（行の数は変わらない）。打った行を含むかたまりだけを解析し直して、model の中身を差し替える。
        /// </summary>
        private static bool PatchInLine(DocumentModel _model, ILineText document, int _editOffset, string _editRemoved, string _editInserted, out int from, out int to, out bool depthsChanged)
        {
            from = to = -1;
            depthsChanged = false;

            var count = document.LineCount;
            if (_model.Lines.Length != count) return false;

            var line = document.LineAt(Math.Min(_editOffset, document.TextLength));
            var editedOffset = document.LineOffset(line);

            // 空行（空白とタブだけ）だった行に打った・空行にした行は、前後のかたまりがつながる・分かれる。
            // そのときは、つながった全体を取り出し、下で「形が変わった」として扱う（本文と # の見出しだけのときだけ差し替える。2026-11-04）。
            // 全角の空白（U+3000）だけの行は Markdown では空行ではない。空行に全角の空白を打っても、前後の段落がつながる。
            var editedText = document.LineText(line);
            var editedBefore = TextBeforeEdit(editedText, _editOffset - editedOffset, _editRemoved, _editInserted);
            var blankChanged = IsBlank(editedText) != IsBlank(editedBefore) || IsBlank(editedText);

            from = line;
            while (from > 1 && !IsBlankText(document, from - 1))
            {
                from--;
                if (line - from > PatchLineLimit) return false;
            }

            to = line;
            while (to < count && !IsBlankText(document, to + 1))
            {
                to++;
                if (to - line > PatchLineLimit) return false;
            }

            var texts = BlockTexts(document, from, to);

            // かたまりの始まり（取り出した1行目と、空行のすぐ後ろの行）が字下げで始まるなら、前のリストの項目の続きかもしれない。
            // 項目の中での解釈は、取り出すと変わるので使わない（2026-11-04 のレビュー）。書き換える前の行も見る（字下げを消してリストの外に出した、空行を消した、など）。
            for (var number = from; number <= to; number++)
            {
                var now = texts[number - from];
                var before = number == line ? editedBefore : now;
                var startsNow = number == from || IsBlank(texts[number - 1 - from]);
                var startsBefore = number == from || IsBlank(number - 1 == line ? editedBefore : texts[number - 1 - from]);

                if ((startsNow && StartsIndented(now)) || (startsBefore && StartsIndented(before))) return false;
            }

            // かたまりの外の空行の向こうがコードなら使わない。字下げのコードは、後ろの空行を、さらにその後ろに何が来るかでコードに含めたり含めなかったりする。
            // かたまりを書き換えると、外の空行の種類が変わることがある（2026-11-04。確かめの途中で見つかった）。
            if (TouchesCode(_model, from - 1, -1) || TouchesCode(_model, to + 1, 1)) return false;

            // 空行をまたいで続く HTML のかたまり（<script>・<!-- --> など）に触れるなら使わない（2026-11-04）。
            if (_model.TouchesHtml(from - 1, to + 1)) return false;

            // かたまりの1行目がリストの印・HTML で始まるなら使わない。読み方が上のかたまり（空行の向こう）で変わるのに、取り出すと上が無くなる（2026-11-04）。
            if (MayNotInterrupt(texts[0]) || (line == from && MayNotInterrupt(editedBefore))) return false;

            // 空行に打った・行を空にしたときは、上で続いていたリストの項目が、ここで閉じる・閉じなくなる。
            // すると空行の向こうの字下げした行（項目の続き）の意味が変わるので、下の最初の行が字下げで始まるなら使わない（2026-11-04。確かめの途中で見つかった）。
            if (blankChanged && StartsIndented(FirstTextBelow(_model, to))) return false;

            var patch = ParseBlock(document, from, to, texts);
            if (patch == null) return false;

            var shapeChanged = blankChanged;
            for (var i = 0; i < patch.Lines.Length; i++)
            {
                var before = _model.Lines[from - 1 + i];
                var after = patch.Lines[i];

                if (before.Kind != after.Kind || before.Level != after.Level || before.ContinuesHeading != after.ContinuesHeading) shapeChanged = true;
            }

            // 打った行の行頭（字下げ・- や 1. の印・その後の空白）が変わったときも、形が変わったとみなす。リストの印の幅（1. と 10.）や字下げが変わると、
            // 空行の向こうの行（項目の続き・字下げしたコード）の解釈まで変わり、取り出した段落を比べても分からない（2026-11-04 のレビュー）。
            if (!string.Equals(_model.Lines[line - 1].Marker, patch.Lines[line - from].Marker, StringComparison.Ordinal)) shapeChanged = true;

            // 形が変わっても、かたまりが前も後も本文と見出し（# の見出し）だけなら差し替える（見出しの記号の付け外し。2026-11-04）。
            // 本文と # の見出しは、空行の向こうへ続くもの（リストの項目・引用・フェンス）を持たないので、変わるのは後ろの行の段差だけ。段差は決め直す。
            if (shapeChanged && !(OnlyTextAndHeadings(_model.Lines, from - 1, patch.Lines.Length) && OnlyTextAndHeadings(patch.Lines, 0, patch.Lines.Length)))
                return false;

            if (shapeChanged && MayNotInterrupt(FirstTextBelow(_model, to))) return false;

            for (var i = 0; i < patch.Lines.Length; i++)
            {
                // 段差は前の見出しで決まる。かたまりの外の見出しは変わっていないので、前の値を引き継ぐ。
                patch.Lines[i].Depth = _model.Lines[from - 1 + i].Depth;
                _model.Lines[from - 1 + i] = patch.Lines[i];
                _model.Inlines[from - 1 + i] = patch.Inlines[i];
            }

            if (shapeChanged)
            {
                _model.RecomputeDepths();
                depthsChanged = true;
            }

            return true;
        }

        /// <summary>
        /// 改行を足した・消した（行の数が変わりうる）書き換えのとき、前後のかたまりだけを解析し直して、新しい解析結果を組み立てる（2026-11-04）。
        /// 改行をよく入れる書き方だと、Enter のたびに文書全体を解析し直していて、大きな文書で遅れていたため。
        /// 差し替えるのは、書き換えた行を含む「空行で区切られたかたまり」が、前も後も本文と # の見出しだけのときだけ（リストの中などは全体を解析し直す）。
        /// かたまりより前の行はそのまま、後ろの行は行の数の差だけずらして使い回す。段差は決め直す。できたら true と、差し替えた行（新しい行番号）。
        /// </summary>
        private static bool PatchLines(ref DocumentModel _model, ILineText document, int _editOffset, string _editRemoved, string _editInserted, out int from, out int to)
        {
            from = to = -1;

            var old = _model.Lines;
            var count = document.LineCount;
            var delta = count - old.Length;
            var end = _editOffset + _editInserted.Length;
            if (_editOffset < 0 || end > document.TextLength) return false;

            var first = document.LineAt(_editOffset);
            var last = document.LineAt(end);

            from = first;
            while (from > 1 && !IsBlankText(document, from - 1))
            {
                from--;
                if (first - from > PatchLineLimit) return false;
            }

            to = last;
            while (to < count && !IsBlankText(document, to + 1))
            {
                to++;
                if (to - last > PatchLineLimit) return false;
            }

            // 前の解析結果での、かたまりの最後の行。
            var oldTo = to - delta;
            if (oldTo < from || oldTo > old.Length || oldTo - from > 2 * PatchLineLimit + 1000) return false;

            // 前の行と今の行の対応が合っているかを確かめる。かたまりの今の文字から書き換えを戻すと、前の解析結果のかたまりの文字と同じになるはず。
            // 合わなければ（改行の \r と \n が書き換えの境目でくっついた等）全体を解析し直す。
            var start = document.LineOffset(from);
            var stop = document.LineOffset(to) + document.LineText(to).Length;
            if (_editOffset < start || end > stop) return false;

            var restored = document.Text(start, _editOffset - start) + _editRemoved + document.Text(end, stop - end);
            var oldText = new StringBuilder();
            for (var number = from; number <= oldTo; number++)
            {
                if (number > from) oldText.Append('\n');
                oldText.Append(old[number - 1].Source);
            }

            if (!string.Equals(UnifyLineBreaks(restored), oldText.ToString(), StringComparison.Ordinal)) return false;

            // かたまりのすぐ外の行（空行）も、前と同じか。
            if (from > 1 && !string.Equals(document.LineText(from - 1), old[from - 2].Source, StringComparison.Ordinal)) return false;
            if (to < count && !string.Equals(document.LineText(to + 1), old[oldTo].Source, StringComparison.Ordinal)) return false;

            var texts = BlockTexts(document, from, to);

            // かたまりの始まり（1行目と、空行のすぐ後ろの行）が字下げで始まるなら、前のリストの項目の続きかもしれないので使わない。今の行も前の行も見る。
            for (var i = 0; i < texts.Count; i++)
            {
                if ((i == 0 || IsBlank(texts[i - 1])) && StartsIndented(texts[i])) return false;
            }

            for (var number = from; number <= oldTo; number++)
            {
                if ((number == from || IsBlank(old[number - 2].Source)) && StartsIndented(old[number - 1].Source)) return false;
            }

            // 1行の中の書き換えで空行が変わったときと同じ確かめ（字下げのコードが外の空行を含むか・下で続くリストの項目が閉じるか）。
            if (TouchesCode(_model, from - 1, -1) || TouchesCode(_model, oldTo + 1, 1)) return false;
            if (StartsIndented(FirstTextBelow(_model, oldTo))) return false;
            if (_model.TouchesHtml(from - 1, oldTo + 1)) return false;
            if (MayNotInterrupt(texts[0]) || MayNotInterrupt(old[from - 1].Source)) return false;

            var patch = ParseBlock(document, from, to, texts);
            if (patch == null) return false;

            if (!OnlyTextAndHeadings(old, from - 1, oldTo - from + 1) || !OnlyTextAndHeadings(patch.Lines, 0, patch.Lines.Length)) return false;
            if (MayNotInterrupt(FirstTextBelow(_model, oldTo))) return false;

            var lines = new LineInfo[count];
            var inlines = new InlineScan[count];

            Array.Copy(old, 0, lines, 0, from - 1);
            Array.Copy(_model.Inlines, 0, inlines, 0, from - 1);
            Array.Copy(patch.Lines, 0, lines, from - 1, patch.Lines.Length);
            Array.Copy(patch.Inlines, 0, inlines, from - 1, patch.Inlines.Length);
            Array.Copy(old, oldTo, lines, to, old.Length - oldTo);
            Array.Copy(_model.Inlines, oldTo, inlines, to, old.Length - oldTo);

            var model = new DocumentModel(lines, inlines, 0);
            model.RecomputeDepths();

            // かたまりより後ろの HTML の行は、行の数の差だけずらす（かたまりに触れるものは無いことを上で確かめた）。
            foreach (var range in _model.HtmlRanges)
            {
                model.HtmlRanges.Add(range.Key + 1 > oldTo
                    ? new KeyValuePair<int, int>(range.Key + delta, range.Value + delta)
                    : range);
            }

            _model = model;

            return true;
        }

        /// <summary>from から to の行の文字。</summary>
        private static List<string> BlockTexts(ILineText document, int from, int to)
        {
            var texts = new List<string>(to - from + 1);

            for (var number = from; number <= to; number++)
            {
                texts.Add(document.LineText(number));
            }

            return texts;
        }

        /// <summary>
        /// かたまり（from から to の行。文字は texts）を取り出して解析する。かたまりの行だけの解析結果を返す。使えなければ null。
        /// かたまりのすぐ外の空行も付けて解析する。Markdig は、段落が文書の終わりで切れるか空行で切れるかで、リンクの定義の読み方が変わる
        /// （「[a]: /x 節」は、後ろに空行があると定義として読まれる。2026-11-04。確かめの途中で見つかった）。
        /// </summary>
        private static DocumentModel ParseBlock(ILineText document, int from, int to, List<string> texts)
        {
            var lead = from > 1 ? 1 : 0;
            var trail = to < document.LineCount ? 1 : 0;

            var all = new List<string>(texts.Count + 2);
            if (lead > 0) all.Add(document.LineText(from - 1));
            all.AddRange(texts);
            if (trail > 0) all.Add(document.LineText(to + 1));

            var offsets = new List<int>(all.Count);
            var text = new StringBuilder();
            for (var i = 0; i < all.Count; i++)
            {
                offsets.Add(text.Length);
                text.Append(all[i]);
                if (i < all.Count - 1) text.Append('\n');
            }

            var parsed = MarkdownParser.Parse(text.ToString(), all, offsets);
            if (parsed.Fragile || parsed.HtmlRanges.Count > 0 || parsed.Lines.Length != all.Count) return null;

            var lines = new LineInfo[texts.Count];
            var inlines = new InlineScan[texts.Count];
            Array.Copy(parsed.Lines, lead, lines, 0, texts.Count);
            Array.Copy(parsed.Inlines, lead, inlines, 0, texts.Count);
            return new DocumentModel(lines, inlines, 0);
        }

        /// <summary>\r\n と \r を \n にそろえる（前の解析結果の行は、改行を含まずに並んでいるので、\n でつないで比べる）。</summary>
        private static string UnifyLineBreaks(string text)
        {
            return text.IndexOf('\r') < 0 ? text : text.Replace("\r\n", "\n").Replace('\r', '\n');
        }

        /// <summary>
        /// start から count 行が、本文（全角空白だけの行を含む）と1行の # の見出しだけか。
        /// 下線式の見出し（=== / ---）は下の行で前の段落を見出しに変えるので含めない。
        /// </summary>
        private static bool OnlyTextAndHeadings(LineInfo[] lines, int start, int count)
        {
            for (var i = start; i < start + count; i++)
            {
                var kind = lines[i].Kind;
                if (kind == LineKind.Heading && !lines[i].ContinuesHeading && AtxHeading.IsMatch(lines[i].Source)) continue;
                if (kind == LineKind.Paragraph || kind == LineKind.Blank) continue;
                return false;
            }

            return true;
        }

        /// <summary>
        /// 前のかたまりが段落かどうかで読み方の変わる行か（リストの印・HTML で始まる行）。Markdig は、空の項目（「- 」だけ）や HTML の一部が段落の後ろに来られないという決まりを、
        /// 間に空行があっても当てる。かたまりの行の種類が変わる（見出し ⇔ 本文）と、空行の向こうのその行の読み方まで変わる（2026-11-04。確かめの途中で見つかった）。
        /// </summary>
        private static bool MayNotInterrupt(string text)
        {
            return InterruptSensitive.IsMatch(text);
        }

        private static readonly Regex InterruptSensitive = new Regex(@"^ {0,3}(?:[-+*]|[0-9]{1,9}[.)])(?:[ \t]|$)|^ {0,3}<", RegexOptions.Compiled);

        /// <summary># の見出しの行（行頭の空白は 3 つまで）。</summary>
        private static readonly Regex AtxHeading = new Regex(@"^ {0,3}#{1,6}(?:[ \t]|$)", RegexOptions.Compiled);

        /// <summary>
        /// Markdown の空行か（空白とタブだけの行）。全角の空白（U+3000）だけの行は空行ではなく段落の続きなので、区切りにしない（2026-11-04 のレビュー）。
        /// </summary>
        private static bool IsBlankText(ILineText document, int lineNumber)
        {
            return IsBlank(document.LineText(lineNumber));
        }

        /// <summary>start の行から step の向きに空行をたどり、空行がコードの一部か、その先の行がコード・フェンスなら true。</summary>
        private static bool TouchesCode(DocumentModel _model, int start, int step)
        {
            for (var number = start; number >= 1 && number <= _model.Lines.Length; number += step)
            {
                var kind = _model.Lines[number - 1].Kind;
                if (kind == LineKind.Code || kind == LineKind.Fence) return true;
                if (!IsBlank(_model.Lines[number - 1].Source)) return false;
            }

            return false;
        }

        /// <summary>その行より下で、空行でない最初の行の文字。無ければ空。</summary>
        private static string FirstTextBelow(DocumentModel _model, int lineNumber)
        {
            for (var number = lineNumber + 1; number <= _model.Lines.Length; number++)
            {
                var source = _model.Lines[number - 1].Source;
                if (!IsBlank(source)) return source;
            }

            return string.Empty;
        }

        private static bool IsBlank(string text)
        {
            foreach (var c in text)
            {
                if (c != ' ' && c != '\t') return false;
            }

            return true;
        }

        private static bool StartsIndented(string text)
        {
            return text.Length > 0 && (text[0] == ' ' || text[0] == '\t');
        }

        /// <summary>書き換える前の行。今の行の column から、足した文字を消した文字に戻す。</summary>
        private static string TextBeforeEdit(string current, int column, string _editRemoved, string _editInserted)
        {
            if (column < 0 || column + _editInserted.Length > current.Length) return " ";   // 組み立てられなければ、字下げありとして扱う（使わない側）
            return current.Substring(0, column) + _editRemoved + current.Substring(column + _editInserted.Length);
        }
    }
}
