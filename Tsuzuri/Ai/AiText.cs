using System;

namespace Tsuzuri
{
    /// <summary>AI に渡す文を組むときの、画面に頼らない部品（2026-12-18。前は MainWindow.Fenced）。</summary>
    internal static class AiText
    {
        /// <summary>
        /// 中身を ``` で囲む（2026-11-22）。中に ``` があると囲みが途中で切れるので、中身のいちばん長い ` の並びより1つ長くする。
        /// </summary>
        public static string Fenced(string content)
        {
            var longest = 0;
            var run = 0;
            foreach (var c in content)
            {
                run = c == '`' ? run + 1 : 0;
                if (run > longest) longest = run;
            }
            var fence = new string('`', Math.Max(3, longest + 1));
            return fence + "\n" + content + "\n" + fence + "\n";
        }
    }
}
