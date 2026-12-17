using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Tsuzuri
{
    /// <summary>
    /// ファイラーのアドレスの欄から、共有フォルダのサーバーに入るための Windows の呼び出し（2026-12-16。利用者の指摘: IP アドレスで共有フォルダに入れなかった）。
    /// ・Shares: サーバーの共有（ファイルの共有だけ。C$・IPC$ などの管理用は出さない）の名前を並べる
    /// ・Connect: 共有につなぐ。資格情報が要れば、Windows の標準の窓でユーザー名とパスワードを尋ねる（尋ねるのも覚えるのも Windows。Tsuzuri はパスワードを受け取らない・持たない）
    /// ドライブの文字は割り当てない（つなぐだけ。割り当ては NetDrive.cs）。打った字がサーバーだけかの判断は、文字だけで決まるので NetDriveRules.ServerOnly に置く。
    /// 時間がかかる（つながらないサーバーは数十秒）ので、画面のスレッドでは呼ばない。
    /// </summary>
    internal static class NetShare
    {
        public const int Cancelled = 1223;       // ERROR_CANCELLED（利用者が資格情報の窓を閉じた）
        public const int AccessDenied = 5;
        public const int LogonFailure = 1326;
        private const int MoreData = 234;

        /// <summary>サーバーの共有の名前（名前の順）。取れなければ null で、error に Windows のエラーの番号。</summary>
        public static List<string> Shares(string server, out int error)
        {
            var names = new List<string>();
            var resume = 0;
            while (true)
            {
                IntPtr buffer;
                int read, total;
                error = NetShareEnum(@"\\" + server, 1, out buffer, -1, out read, out total, ref resume);
                try
                {
                    if (error != 0 && error != MoreData) return null;
                    var size = Marshal.SizeOf(typeof(ShareInfo1));
                    for (var i = 0; i < read; i++)
                    {
                        var info = (ShareInfo1)Marshal.PtrToStructure(new IntPtr(buffer.ToInt64() + (long)i * size), typeof(ShareInfo1));
                        // ファイルの共有（種類の下の桁が 0）で、管理用（0x80000000）でないもの
                        if ((info.Type & 0xFF) == 0 && (info.Type & 0x80000000) == 0 && !string.IsNullOrEmpty(info.Name)) names.Add(info.Name);
                    }
                }
                finally
                {
                    if (buffer != IntPtr.Zero) NetApiBufferFree(buffer);
                }
                if (error != MoreData) break;
            }
            error = 0;
            names.Sort(StringComparer.OrdinalIgnoreCase);
            return names;
        }

        /// <summary>
        /// 共有（\\server\share。共有を並べる前の確かめなら \\server\IPC$）につなぐ。今の利用者のままで入れなければ、Windows の窓で資格情報を尋ねる（owner はその窓の持ち主）。
        /// 0 ならつながった。Cancelled なら利用者がやめた。
        /// </summary>
        public static int Connect(IntPtr owner, string remote)
        {
            var resource = new NetResource { Type = remote.EndsWith(@"\IPC$", StringComparison.OrdinalIgnoreCase) ? 0 : 1, RemoteName = remote };
            return WNetAddConnection3(owner, resource, null, null, 0x8);   // CONNECT_INTERACTIVE（要るときだけ尋ねる）
        }

        /// <summary>Windows のエラーの番号を、利用者に見せる文にする。</summary>
        public static string Message(int error)
        {
            if (error == Cancelled) return "やめました";
            try
            {
                return new Win32Exception(error).Message.Trim() + "（" + error + "）";
            }
            catch (Exception)
            {
                return "エラー " + error;
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ShareInfo1
        {
            [MarshalAs(UnmanagedType.LPWStr)] public string Name;
            public uint Type;
            [MarshalAs(UnmanagedType.LPWStr)] public string Remark;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private sealed class NetResource
        {
            public int Scope;
            public int Type;
            public int DisplayType;
            public int Usage;
            public string LocalName;
            public string RemoteName;
            public string Comment;
            public string Provider;
        }

        [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
        private static extern int NetShareEnum(string server, int level, out IntPtr buffer, int preferred, out int read, out int total, ref int resume);

        [DllImport("netapi32.dll")]
        private static extern int NetApiBufferFree(IntPtr buffer);

        [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
        private static extern int WNetAddConnection3(IntPtr owner, NetResource resource, string password, string user, int flags);
    }
}
