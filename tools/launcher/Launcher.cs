// Tsuzuri の起動用のアプリ（2026-12-06。利用者の案: Tsuzuri のアイコンを持った起動用だけのアプリを C ドライブに置き、それを経由して起動する）。
// Parallels の仮想マシンでは、共有フォルダ（\\Mac\Home）の exe の窓は Mac の Dock に Parallels のアイコン（Dock Helper）で出る。
// Parallels は窓を出しているプロセスの exe で Mac のアプリを決めるので、この起動用のアプリ（ローカルの exe）のプロセスの中で Tsuzuri を動かす
// （別の AppDomain で Tsuzuri.exe を実行する。ApplicationBase を Tsuzuri.exe のフォルダにするので、設定・部品は今までどおり Tsuzuri.exe の隣のものを使う）。
// 動かす Tsuzuri.exe のパスは、この exe の隣の target.txt の1行目（tools/win-launcher.ps1 が書く）。
using System;
using System.IO;
using System.Windows.Forms;

internal static class Launcher
{
    [STAThread]
    private static int Main(string[] args)
    {
        string target = null;
        try
        {
            var pointer = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "target.txt");
            if (File.Exists(pointer))
                foreach (var line in File.ReadAllLines(pointer))
                {
                    var text = Environment.ExpandEnvironmentVariables(line.Trim().Trim('"'));
                    if (text.Length > 0)
                    {
                        target = text;
                        break;
                    }
                }
        }
        catch (Exception)
        {
        }
        if (target == null || !File.Exists(target))
        {
            MessageBox.Show("Tsuzuri.exe が見つかりません。\n" + (target ?? "（target.txt がありません）") + "\n\n共有フォルダなら、つながっているかを確かめてください。",
                "Tsuzuri", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 1;
        }
        var setup = new AppDomainSetup
        {
            ApplicationBase = Path.GetDirectoryName(target),
            ConfigurationFile = target + ".config",
            ApplicationName = "Tsuzuri",
        };
        var domain = AppDomain.CreateDomain("Tsuzuri", null, setup);
        return domain.ExecuteAssembly(target, args);
    }
}
