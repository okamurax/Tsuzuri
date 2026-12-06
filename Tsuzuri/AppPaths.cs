using System;
using System.IO;

namespace Tsuzuri
{
    /// <summary>
    /// プログラムと、設定・鍵・記録の置き場（2026-12-06）。
    /// ふつうはどちらも exe の隣。exe の隣に data-folder.txt があれば、設定・鍵・記録は、その1行目のフォルダ（%USERPROFILE% などの環境変数を使える）に置く。
    /// 仮想マシン（Parallels）で、exe をローカルに写して起動し（Mac の Dock にアプリのアイコンで出るように。共有フォルダの exe は Parallels のアイコンになる）、
    /// 設定は今までどおり共有フォルダの bin\Release のものを使うため（tools/win-run.ps1 が写して、data-folder.txt を書く）。
    /// 置き場が見つからないときは、新しい設定で始めない（App.OnStartup が知らせて終わる。空の app.json を作って、前の設定を見失わないように）。
    /// </summary>
    internal static class AppPaths
    {
        /// <summary>exe の隣。プログラムの一部（Ai・Terminal・ConPty・git）はここから読む。</summary>
        public static string Program
        {
            get { return AppDomain.CurrentDomain.BaseDirectory; }
        }

        /// <summary>設定・鍵・記録の置き場（app.json・mail.json・google.json・wordpress.json・*.dat・ssh・perf.log など）。</summary>
        public static readonly string Data = ResolveData();

        /// <summary>data-folder.txt で置き場を指しているか。</summary>
        public static bool Redirected { get; private set; }

        private static string ResolveData()
        {
            var program = AppDomain.CurrentDomain.BaseDirectory;
            try
            {
                var pointer = Path.Combine(program, "data-folder.txt");
                if (!File.Exists(pointer)) return program;
                foreach (var line in File.ReadAllLines(pointer))
                {
                    var folder = Environment.ExpandEnvironmentVariables(line.Trim().Trim('"'));
                    if (folder.Length == 0 || folder.StartsWith("#", StringComparison.Ordinal)) continue;
                    Redirected = true;
                    return folder;
                }
            }
            catch (Exception)
            {
                // 読めなければ exe の隣
            }
            return program;
        }
    }
}
