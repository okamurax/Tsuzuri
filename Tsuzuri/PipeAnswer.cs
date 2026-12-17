using System;
using System.Text;

namespace Tsuzuri
{
    /// <summary>
    /// パイプの頼み（watch.ps1・mesh.ps1 など、Claude の側の台本）に返す答えの形: 種類、タブ、文（UTF-8 の Base64）の 1 行。
    /// 画面に頼らないので、MainWindow の外（Remote/MeshHost.cs など）からも使う（2026-12-18。前は MainWindow の WatchAnswer だけだった）。
    /// </summary>
    internal static class PipeAnswer
    {
        public static string Make(string kind, string message)
        {
            return kind + "\t" + Convert.ToBase64String(Encoding.UTF8.GetBytes(message ?? string.Empty));
        }
    }
}
