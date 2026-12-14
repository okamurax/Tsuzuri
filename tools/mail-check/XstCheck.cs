using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using XstReader;

// PST を読む部品（ThirdParty/XstReader.Api。XstReader.Api 1.0.6 に手を入れた写し）の確かめ（2026-12-14）。
// 元の 1.0.6 は、XstFile.Dispose のあとに裏のスレッドで中身を片づけ、その中でフォルダとメールの一覧を読み直していた（一覧は使うたびに PST を読む作り）。
// 読み直しが失敗すると（PST を消した・Outlook が開いた・PST が壊れていた）、裏のスレッドの例外でアプリごと落ちた（利用者の指摘: PST を登録したら Tsuzuri が落ちた）。
// 本物の PST は試験に置けないので、ルートのフォルダに「読むと数えて失敗する一覧」を差し込んで手放し、読み直さないか・落ちないかを見る。
// 元の部品では、この試験でプロセスごと落ちる。差し込みは部品の中の名前（_RootFolder・_Folders・_Messages）に頼るので、部品を直すときは合わせる。
public static class XstCheck
{
    private static int _reads;

    private static IEnumerable<T> Failing<T>()
    {
        Interlocked.Increment(ref _reads);
        throw new IOException("PST を読み直した（試験の偽の一覧）");
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }

    private static void Set(object target, string field, object value)
    {
        var type = target.GetType();
        FieldInfo info = null;
        for (; type != null && info == null; type = type.BaseType) info = type.GetField(field, BindingFlags.Instance | BindingFlags.NonPublic);
        if (info == null) throw new InvalidOperationException("部品の中に " + field + " が無い（試験を部品に合わせる）");
        info.SetValue(target, value);
    }

    public static void Run(Checker check, Func<string, string> store)
    {
        var root = store("xst");
        var path = Path.Combine(root, "old.pst");
        File.WriteAllBytes(path, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });
        Console.WriteLine("  （PST を手放したあとに裏で一覧を読み直すと、ここでプロセスごと落ちる）");
        var file = new XstFile(path);
        // フォルダの一覧とメールの一覧を、一度取ったあとの形にする（XstReader の一覧は、取ったときには読まず、使うたびに PST を読む）
        var folder = (XstFolder)RuntimeHelpers.GetUninitializedObject(typeof(XstFolder));
        Set(folder, "_Folders", Failing<XstFolder>());
        Set(folder, "_Messages", Failing<XstMessage>());
        Set(file, "_RootFolder", folder);
        _reads = 0;
        string error = null;
        try
        {
            file.Dispose();
        }
        catch (Exception e)
        {
            error = e.GetType().Name + ": " + e.Message;
        }
        // 元の部品は片づけを裏のスレッドで動かしていたので、少し待って、その間に読み直さないかを見る
        Thread.Sleep(500);
        check("PST を手放すときに、フォルダとメールの一覧を読み直さない", _reads == 0 && error == null, "読み直し " + _reads + " 回 " + error);

        // 手放したあとにフォルダを取ろうとしても、PST を開き直さない（開き直すと、次の GC まで PST を握ったままになる）
        string after = null;
        try
        {
            var again = file.RootFolder;
            after = "取れた";
        }
        catch (Exception e)
        {
            after = e.GetType().Name;
        }
        check("手放したあとにフォルダを取ると、開き直さずに ObjectDisposedException になる", after == nameof(ObjectDisposedException), after);

        // 2 度手放しても何もしない
        error = null;
        try
        {
            file.Dispose();
        }
        catch (Exception e)
        {
            error = e.GetType().Name;
        }
        check("2 度手放しても例外を出さない", error == null, error);
    }
}
