using System;
using System.IO;
using System.Text;

namespace Tsuzuri
{
    /// <summary>
    /// AI に渡す指示の文（基本の指示と、決まりのファイル）を、exe に埋め込んだ Ai/Instructions/*.md から読む
    /// （2026-12-18。前は MainWindow.Ai.cs に C# の文字列で書いていた。文を直すのに C# の "" の書き方を気にしなくて済むように）。
    /// ファイルの中身は、渡す文＋最後の改行 1 つ。{…} を埋めるのは今までどおり MainWindow.FillAiInstructions。
    /// </summary>
    internal static class AiInstructionText
    {
        /// <summary>埋め込んだ名前の頭（Tsuzuri.csproj の LogicalName と合わせる）。</summary>
        private const string Prefix = "Tsuzuri.AiInstructions.";

        /// <summary>
        /// Ai/Instructions の下のファイルの文。改行は \n にそろえ（Windows で取り出すと \r\n になることがある）、最後の改行 1 つは文に入れない。
        /// 無ければ例外（csproj に並べ忘れると、指示の欠けたまま Claude が動くので、黙って空にしない）。
        /// </summary>
        public static string Load(string name)
        {
            using (var stream = typeof(AiInstructionText).Assembly.GetManifestResourceStream(Prefix + name))
            {
                if (stream == null)
                    throw new InvalidOperationException("AI の指示のファイルが埋め込まれていません: " + name);
                using (var reader = new StreamReader(stream, new UTF8Encoding(false)))
                {
                    var text = reader.ReadToEnd().Replace("\r\n", "\n");
                    return text.EndsWith("\n", StringComparison.Ordinal) ? text.Substring(0, text.Length - 1) : text;
                }
            }
        }
    }
}
