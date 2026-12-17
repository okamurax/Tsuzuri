using System;
using System.Collections.Generic;
using ICSharpCode.AvalonEdit.Document;
using Tsuzuri.Markdown;

namespace Tsuzuri.Views
{
    // MarkdownView の一部: 見出しの節を動かす・レベルを変える・同じ階層を回す・消す（アウトラインから呼ぶ）。
    // 書き換えを決める所は、画面に頼らない Markdown/SectionEditor.cs にある（2026-12-18。tools/struct-fuzz が同じコードをそのまま動かす）。
    // ここは、今の本文と見出しの並びを渡して、決まった書き換えを文書に当てるだけ。
    public partial class MarkdownView
    {
        /// <summary>入れ替えた結果、Markdown の読み方が変わるので取りやめた。</summary>
        public const int MoveChangesMeaning = SectionEditor.MoveChangesMeaning;

        /// <summary>その位置へ動かしても並びが変わらないので、何もしなかった。成功（行番号）と区別する。</summary>
        public const int MoveUnchanged = SectionEditor.MoveUnchanged;

        /// <summary>見出しのレベルを変えられなかった。下線式（=== / ---）の見出しで、# が無い。</summary>
        public const int LevelNotAtx = SectionEditor.LevelNotAtx;

        /// <summary>レベルをずらすと、6 より深くなる（または 1 より浅くなる）見出しがある。</summary>
        public const int LevelOutOfRange = SectionEditor.LevelOutOfRange;

        /// <summary>見出しのレベルを変えられなかった。引用（&gt;）やリストの中の見出しで、行の頭が # ではない。</summary>
        public const int LevelNotPlain = SectionEditor.LevelNotPlain;

        /// <summary>引用・リストの中の見出しが節の切れ目になるので、消せない（DeleteSection）。</summary>
        public const int HeadingNotEditable = SectionEditor.HeadingNotEditable;

        /// <summary>回す見出しが2つ未満。</summary>
        public const int SiblingsTooFew = SectionEditor.SiblingsTooFew;

        /// <summary>節を消した。中にあったリンクの定義・脚注の定義は残した。</summary>
        public const int DefinitionsKept = SectionEditor.DefinitionsKept;

        /// <summary>
        /// 節を、before の見出しの手前へ動かす（before が -1 なら文書の最後へ）。newLevel が 1〜6 なら、そのレベルにして配下も同じだけずらす。
        /// 決まり（動かせない場合・取りやめる場合の値）は SectionEditor.MoveSectionTo。
        /// 変わった部分だけを1回で置き換えるので、元に戻すも1回で戻る。動かした見出しの新しい行番号を返す。
        /// </summary>
        public int MoveSectionTo(int headingLine, int beforeLine, int newLevel = 0)
        {
            if (IsReadOnly) return -1;

            var entries = EnsureOutline();
            var text = Document.Text;
            string candidate;
            int moved;
            var code = SectionEditor.MoveSectionTo(new DocumentLines(Document), text, entries, headingLine, beforeLine, newLevel, out candidate, out moved);
            if (code != 0) return code;

            ReplaceChanged(text, candidate);
            return Document.GetLineByOffset(Math.Min(moved, Document.TextLength)).LineNumber;
        }

        // 見出しのレベルを変える（アウトラインの右クリック）は、MoveSectionTo をその場に置いたまま使う（MainWindow.ChangeHeadingLevel）。

        /// <summary>
        /// その見出しと同じ階層の見出しを、1つずつ回す（up なら先頭が末尾へ）。決まりは SectionEditor.RotateSiblings。
        /// 変わった部分だけを1回で置き換えるので、元に戻すも1回で戻る。成功なら、回したあとの先頭の見出しの行番号。
        /// </summary>
        public int RotateSiblings(int headingLine, bool up)
        {
            if (IsReadOnly) return -1;

            var entries = EnsureOutline();
            var text = Document.Text;
            var started = PerfLog.Start();
            string candidate;
            SectionEditor.RotatePlan plan;
            var line = SectionEditor.RotateSiblings(new DocumentLines(Document), text, entries, headingLine, up, out candidate, out plan);
            PerfLog.Step("確かめの解析", started);   // 回す中身を決める所も含む（2026-12-18 から）
            if (line < 0) return line;

            PerfLog.StepNote("塊", plan.Children.Count);
            started = PerfLog.Start();
            PerfLog.StepNote("書き換える文字", ReplaceChanged(text, candidate));
            PerfLog.Step("書き換え", started);   // 書き換えの後始末（OnTextChanged）も含む
            return line;
        }

        /// <summary>
        /// 見出しの節（中身と小見出しも含む）を消す。消せたら 0、リンクの定義・脚注の定義を残して消したら DefinitionsKept。
        /// 決まりは SectionEditor.DeleteSection。
        /// </summary>
        public int DeleteSection(int headingLine)
        {
            if (IsReadOnly) return -1;

            var entries = EnsureOutline();
            int start, stop;
            string gap;
            var code = SectionEditor.DeleteSection(new DocumentLines(Document), Document.Text, entries, headingLine, out start, out stop, out gap);
            if (code < 0) return code;

            Document.Replace(start, stop - start, gap);
            return code;
        }

        /// <summary>text を candidate にする。変わった部分だけを1回で置き換える（元に戻すも1回で戻る）。置き換えた元の字の数を返す。</summary>
        private int ReplaceChanged(string text, string candidate)
        {
            var prefix = 0;
            var limit = Math.Min(text.Length, candidate.Length);
            while (prefix < limit && text[prefix] == candidate[prefix]) prefix++;

            var suffix = 0;
            while (suffix < limit - prefix
                   && text[text.Length - 1 - suffix] == candidate[candidate.Length - 1 - suffix]) suffix++;

            Document.Replace(prefix, text.Length - prefix - suffix,
                candidate.Substring(prefix, candidate.Length - prefix - suffix));
            return text.Length - prefix - suffix;
        }
    }
}
