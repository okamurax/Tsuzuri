using System;
using System.IO;
using System.Linq;

namespace Tsuzuri
{
    /// <summary>
    /// Claude Code に渡すファイルの置き場と、会話ごとの作業ファイルの名前（2026-12-18。前は MainWindow.AiFolder と ExcelHost.AiExcelFileSuffix。
    /// メーラー・Outlook・PDF・MeshCentral など、どの機能も同じものを使うので、画面にも Excel にも頼らない所に置く）。
    /// </summary>
    internal static class AiFiles
    {
        /// <summary>Claude Code に渡す設定・指示・今の状態を置くところ。Dropbox の外（同期を走らせない）。</summary>
        public static readonly string Folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Tsuzuri", "ai");

        /// <summary>
        /// 会話の名前（#1）から、会話ごとの作業ファイルの名前に付ける形（tab1）を作る（2026-11-25）。会話の名前はアプリの中で重ならないので、
        /// 会話ごと（窓をまたいでも）に別のファイルになる。会話が2つ以上あると、同じ名前のファイルを取り合い、別の会話の中身を書いてしまったため。
        /// </summary>
        public static string TabSuffix(string name)
        {
            // 数字だけを使う（app.json から戻した名前に \ や .. が入っていても、AI の置き場所の外を指さないように）
            return "tab" + new string((name ?? string.Empty).Where(char.IsDigit).ToArray());
        }
    }
}
