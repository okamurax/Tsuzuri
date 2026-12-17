// アウトラインの操作（Tsuzuri/Markdown/SectionEditor.cs）を、確かめの道具から呼ぶ所。
// 書き換えを決めるコードは、本体のものをそのままコンパイルして動かす（2026-12-18。前は、MarkdownView.Sections.cs の写しをここに置いていた）。
// ここにあるのは、文字列を行の並びとして見せる部品（Doc。AvalonEdit と同じ行の数え方: 区切りは \r\n・\n・\r。行の長さは区切りを含めない。
// 区切りの中の位置は、その行のもの）と、編集面と同じ手順（見出しを読む → 決める → 当てる）で本体を呼ぶ包みだけ。
// 編集面の EnsureOutline() の代わりに MarkdownParser.Headings(text) を使う（編集面の解析結果は、全体の解析か、parse-fuzz が全体の解析と同じだと確かめている継ぎ足し。
// MarkdownParser.Headings は \n でだけ行を分けるので、\r だけの改行が無いかぎり AvalonEdit と合う。作る文書に \r だけの改行は出ない）。
// 下の DropTarget・SectionEndIndex・ShallowestOutside は、まだ MainWindow.OutlineDrag.cs の写し（落とした場所から引数を決める所。本体を変えたら、ここも合わせる）。
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Tsuzuri.Markdown;

public sealed class Doc : ILineText
{
    public readonly string Text;
    public readonly List<int> Starts = new List<int>();
    public readonly List<int> Lengths = new List<int>();
    public Doc(string text)
    {
        Text = text;
        int start = 0;
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c == '\r' || c == '\n')
            {
                Starts.Add(start); Lengths.Add(i - start);
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                i++;
                start = i;
                continue;
            }
            i++;
        }
        Starts.Add(start); Lengths.Add(text.Length - start);
    }
    public int LineCount => Starts.Count;
    public int TextLength => Text.Length;
    public int Offset(int lineNumber) => Starts[lineNumber - 1];
    public int Length(int lineNumber) => Lengths[lineNumber - 1];
    public string LineText(int lineNumber) => Text.Substring(Starts[lineNumber - 1], Lengths[lineNumber - 1]);
    public int LineOffset(int number) => Starts[number - 1];
    public int LineAt(int offset) => LineNumberOfOffset(offset);
    string ILineText.Text(int offset, int length) => Text.Substring(offset, length);
    public int LineNumberOfOffset(int offset)
    {
        int lo = 0, hi = Starts.Count - 1;
        while (lo < hi) { int m = (lo + hi + 1) / 2; if (Starts[m] <= offset) lo = m; else hi = m - 1; }
        return lo + 1;
    }
}

internal static class Port
{
    public const int MoveChangesMeaning = SectionEditor.MoveChangesMeaning;
    public const int MoveUnchanged = SectionEditor.MoveUnchanged;
    public const int LevelNotAtx = SectionEditor.LevelNotAtx;
    public const int LevelOutOfRange = SectionEditor.LevelOutOfRange;
    public const int LevelNotPlain = SectionEditor.LevelNotPlain;
    public const int HeadingNotEditable = SectionEditor.HeadingNotEditable;
    public const int SiblingsTooFew = SectionEditor.SiblingsTooFew;

    /// 編集面の MoveSectionTo と同じ手順。動かした見出しの新しい行番号（取りやめたら負の値。result は元のまま）。
    public static int MoveSectionTo(string text0, int headingLine, int beforeLine, int newLevel, out string result)
    {
        result = text0;
        string candidate; int moved;
        var code = SectionEditor.MoveSectionTo(new Doc(text0), text0, MarkdownParser.Headings(text0), headingLine, beforeLine, newLevel, out candidate, out moved);
        if (code != 0) return code;
        result = candidate;
        var nd = new Doc(candidate);
        return nd.LineNumberOfOffset(Math.Min(moved, nd.TextLength));
    }

    public static int RotateSiblings(string text0, int headingLine, bool up, out string result, out SectionEditor.RotatePlan info)
    {
        result = text0;
        string candidate;
        var line = SectionEditor.RotateSiblings(new Doc(text0), text0, MarkdownParser.Headings(text0), headingLine, up, out candidate, out info);
        if (line >= 0) result = candidate;
        return line;
    }

    /// 消したあとに残した定義があったか（1 なら残した）。
    public static int KeptDefs;

    public static int DeleteSection(string text0, int headingLine, out string result, out int startOut, out int stopOut, out string gapOut)
    {
        result = text0;
        var code = SectionEditor.DeleteSection(new Doc(text0), text0, MarkdownParser.Headings(text0), headingLine, out startOut, out stopOut, out gapOut);
        if (code < 0) return code;
        KeptDefs = code == SectionEditor.DefinitionsKept ? 1 : 0;
        result = text0.Substring(0, startOut) + gapOut + text0.Substring(stopOut);
        return 0;
    }

    public static int SectionEnd(List<OutlineHeading> entries, int index) { return SectionEditor.SectionEnd(entries, index); }

    // ---- MainWindow.OutlineDrag.DropTarget / SectionEndIndex / ShallowestOutside (UI argument derivation) ----
    public enum Drop { Before, After, Into, End }

    public static bool DropTarget(List<OutlineHeading> entries, int from, Drop kind, int anchor, out int beforeIndex, out int level)
    {
        beforeIndex = entries.Count;
        level = entries[from].Level;
        var end = SectionEndIndex(entries, from);
        switch (kind)
        {
            case Drop.Before: beforeIndex = anchor; level = entries[anchor].Level; break;
            case Drop.After:
                if (anchor > from && anchor < end) return false;
                beforeIndex = SectionEndIndex(entries, anchor); level = entries[anchor].Level; break;
            case Drop.Into:
                if (anchor >= from && anchor < end) return false;
                beforeIndex = SectionEndIndex(entries, anchor); level = entries[anchor].Level + 1; break;
            default: level = ShallowestOutside(entries, from); break;
        }
        if (level < 1 || level > 6) return false;
        if (beforeIndex > from && beforeIndex < end) return false;
        if ((beforeIndex == from || beforeIndex == end) && level == entries[from].Level) return false;
        return true;
    }

    public static int SectionEndIndex(List<OutlineHeading> entries, int index)
    {
        for (var k = index + 1; k < entries.Count; k++) if (entries[k].Level <= entries[index].Level) return k;
        return entries.Count;
    }

    public static int ShallowestOutside(List<OutlineHeading> entries, int index)
    {
        var end = entries.Count;
        for (var k = index + 1; k < entries.Count; k++) if (entries[k].Level <= entries[index].Level) { end = k; break; }
        var shallowest = 0;
        for (var k = 0; k < entries.Count; k++)
        {
            if (k >= index && k < end) continue;
            if (shallowest == 0 || entries[k].Level < shallowest) shallowest = entries[k].Level;
        }
        return shallowest == 0 ? entries[index].Level : shallowest;
    }
}
