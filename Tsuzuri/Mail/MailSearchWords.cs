using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Tsuzuri.Mail
{
    /// <summary>
    /// メーラーの画面の検索の言葉（2026-12-14。利用者の希望: 「A B」で A と B の両方を含むメールを探したい）。
    /// 空白（全角の空白も）で区切った語の全部を、どれかの項目（件名・差出人・宛先・CC・本文）に含むメールを探す（語ごとに別の項目でもよい）。
    /// "…"（全角の “…”・＂…＂ も）で囲んだ所は区切らず、そのまま1つの語にする。画面にも Windows にも頼らない（tools/mail-check で確かめる）。
    /// AI の検索（MailAi の -Search）は今までどおり、渡された字をそのまま1つの語として探す（これは使わない）。
    /// </summary>
    public static class MailSearchWords
    {
        /// <summary>語に分ける（空の語は除き、大文字小文字を問わず同じ語は1つにする）。閉じていない引用は、終わりまでを1つの語にする。</summary>
        public static List<string> Split(string text)
        {
            var words = new List<string>();
            if (string.IsNullOrWhiteSpace(text)) return words;
            var current = new StringBuilder();
            var quoted = false;
            Action flush = () =>
            {
                var word = current.ToString().Trim();
                current.Clear();
                if (word.Length > 0 && !words.Contains(word, StringComparer.OrdinalIgnoreCase)) words.Add(word);
            };
            foreach (var c in text)
            {
                if (c == '"' || c == '“' || c == '”' || c == '＂')
                {
                    flush();
                    quoted = !quoted;
                    continue;
                }
                if (!quoted && char.IsWhiteSpace(c))
                {
                    flush();
                    continue;
                }
                current.Append(c);
            }
            flush();
            return words;
        }

        /// <summary>words のうち、fields のどれにも含まれない語（大文字小文字を問わない）。空なら全部の語がどこかにある。</summary>
        public static List<string> Missing(IEnumerable<string> words, params string[] fields)
        {
            return words.Where(word => !fields.Any(field => !string.IsNullOrEmpty(field) && field.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0)).ToList();
        }
    }
}
