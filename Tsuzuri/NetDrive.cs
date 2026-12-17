using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Tsuzuri
{
    /// <summary>
    /// AI の会話のプロジェクトフォルダがネットワークのパス（\\server\share\…）のときに、共有の根をドライブに割り当てて、そのドライブのパスで Claude Code を起動する
    /// （2026-12-15。利用者の希望。cmd などはネットワークのパスを今のフォルダにできない）。利用者は意識しない: 尋ねずに割り当て、要らなくなったら外す。文字だけで決まる決まりは NetDriveRules。
    /// ・割り当ては一時のもの（サインインし直すと Windows が消す。次のサインインで戻さない）
    /// ・その共有がもうドライブに割り当ててあれば（利用者・Parallels が割り当てたもの）、それを借りる。借りたものは外さない
    /// ・Tsuzuri が割り当てたものは、使う会話が無くなったら外す（会話を閉じた・ほかのフォルダで起動し直した・Tsuzuri を終えた）
    /// ・Tsuzuri が落ちても残らないように: 割り当てたものをプロセスごとの覚え書きに書き、見張りのプロセスが Tsuzuri の終わりを待って外す。それも動かなかった分は、次の起動で引き取って外す
    /// ・外すときは、開いているファイルがあれば外さない（ほかのアプリがそのドライブで開いているファイルを壊さない）。あとでやり直す
    /// ・割り当てられなければ、ネットワークのパスのまま起動する（今までと同じ）
    /// </summary>
    internal static class NetDrive
    {
        /// <summary>割り当ての表を書き換える間の鍵。割り当てる・外す（Windows の呼び出し。遅いことがある）の間も握るので、読むだけの側はこれを待たず、Now（写し）を読む。</summary>
        private static readonly object Gate = new object();

        /// <summary>会話（タブの番号）→ 使っている文字。</summary>
        private static readonly Dictionary<string, char> Users = new Dictionary<string, char>(StringComparer.Ordinal);

        /// <summary>会話が使っている割り当て（Tsuzuri が割り当てたもの・借りたもの）。パスの行き来に使う。</summary>
        private static readonly Dictionary<char, string> Used = new Dictionary<char, string>();

        /// <summary>そのうち、Tsuzuri が割り当てたもの（外すのはこれだけ）。使う会話が無くなっても、外せるまで残る。</summary>
        private static readonly Dictionary<char, string> Owned = new Dictionary<char, string>();

        /// <summary>読むだけの側のための写し（フックのたびに読む。Gate を待たない）。書き換えたら Publish で差し替える。</summary>
        private sealed class Snapshot
        {
            public List<NetDriveMap> All = new List<NetDriveMap>();
            public List<NetDriveMap> Made = new List<NetDriveMap>();
            public Dictionary<string, NetDriveMap> ByUser = new Dictionary<string, NetDriveMap>(StringComparer.Ordinal);
        }

        private static volatile Snapshot Now = new Snapshot();

        private static bool _watching;
        private static bool _cleaned;

        private static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Tsuzuri");

        /// <summary>前に使った文字の覚え（共有ごと。次も同じ文字を使うため。書くのは Tsuzuri だけ）。</summary>
        private static readonly string RememberPath = Path.Combine(Folder, "net-drives.txt");

        private const string OwnedPrefix = "net-drive-";
        private static readonly string WatchPath = Path.Combine(Folder, "net-drive-watch.ps1");

        /// <summary>この Tsuzuri が今割り当てているものの覚え書き（プロセスごとのファイル。見張りのプロセスと次の起動が読む）。</summary>
        private static string OwnedPath(int process)
        {
            return Path.Combine(Folder, OwnedPrefix + process.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".txt");
        }

        /// <summary>パスの行き来に使う今の割り当て（借りたものも）。</summary>
        public static List<NetDriveMap> Maps()
        {
            return Now.All;
        }

        /// <summary>
        /// その会話にとってのパス: その会話を割り当てたドライブで起動していれば、そのドライブのパス（今の状態に書く。その会話の Claude Code が知っているのはドライブのパス）。
        /// ほかの会話のための割り当てでは書き換えない（その会話の Claude Code は、ネットワークのパスで起動している）。
        /// </summary>
        public static string ToDriveFor(string user, string path)
        {
            NetDriveMap map;
            return MapFor(user, out map) ? NetDriveRules.ToDrive(path, new[] { map }) : path;
        }

        /// <summary>その会話を起動したドライブと、その割り当て先（割り当てたドライブで起動していなければ false）。</summary>
        public static bool MapFor(string user, out NetDriveMap map)
        {
            map = default(NetDriveMap);
            return !string.IsNullOrEmpty(user) && Now.ByUser.TryGetValue(user, out map);
        }

        /// <summary>その会話を起動したドライブのパスを、ネットワークのパスに戻す（ほかの文字のパスは変えない）。</summary>
        public static string ToUncFor(string user, string path)
        {
            NetDriveMap map;
            return MapFor(user, out map) ? NetDriveRules.ToUnc(path, new[] { map }) : path;
        }

        /// <summary>割り当てたドライブのパスを、ネットワークのパスに戻す（借りたドライブのパスも。AI に渡さない場所の確かめ用）。</summary>
        public static string ToUnc(string path)
        {
            return NetDriveRules.ToUnc(path, Now.All);
        }

        /// <summary>
        /// Tsuzuri が割り当てたドライブのパスだけを、ネットワークのパスに戻す（Claude が書き換えたファイルを、開いている文書と照らすため）。
        /// 借りたドライブ（利用者が自分で割り当てたもの）のパスは変えない（利用者がそのドライブのパスで開いた文書と、字が食い違わないように）。
        /// </summary>
        public static string ToUncMade(string path)
        {
            return NetDriveRules.ToUnc(path, Now.Made);
        }

        /// <summary>文の中のドライブのパスを、ネットワークのパスに書き換える（AI に渡さない場所の確かめ用。cwd は、そのコマンドの今のフォルダ）。</summary>
        public static string ToUncText(string text, string cwd)
        {
            return NetDriveRules.ToUncText(text, Now.All, cwd);
        }

        /// <summary>
        /// 会話を起動するフォルダ。ネットワークのパスなら、共有の根をドライブに割り当てて（もう割り当ててあれば借りて）、そのドライブのパスを返す。
        /// ネットワークのパスでない・割り当てられないときは、元のまま。会話が前に使っていた割り当ては、要らなくなれば外す。
        /// </summary>
        public static string Open(string user, string folder)
        {
            string root, rest;
            if (string.IsNullOrEmpty(user) || !NetDriveRules.Split(folder, out root, out rest))
            {
                Close(user);
                return folder;
            }

            char letter;
            lock (Gate)
            {
                Clean();   // 前の Tsuzuri が残した割り当てを、借りる前に引き取る（借りてから外されると、起動した会話の足元が消える）
                char before;
                var had = Users.TryGetValue(user, out before);
                if (had && Used.ContainsKey(before) && string.Equals(Used[before], root, StringComparison.OrdinalIgnoreCase) && StillMapped(before, root))
                    return before + @":\" + rest;

                letter = Find(root);
                if (letter == '\0')
                {
                    if (had) Users.Remove(user);
                }
                else
                {
                    Users[user] = letter;
                    Used[letter] = root;
                }
                Publish();
            }
            SweepLater();   // 前に使っていた割り当てが要らなくなったら外す
            return letter == '\0' ? folder : letter + @":\" + rest;
        }

        /// <summary>会話を閉じた・ほかのフォルダで起動し直す。その会話が使っていた割り当てを、ほかの会話が使っていなければ外す（裏で。開いているファイルがあれば、あとでやり直す）。</summary>
        public static void Close(string user)
        {
            if (string.IsNullOrEmpty(user)) return;
            lock (Gate)
            {
                if (!Users.Remove(user)) return;
                Publish();
            }
            SweepLater();
        }

        /// <summary>Tsuzuri を終える。Tsuzuri が割り当てたものを全部外す（1 回だけ試す。外せなかった分は、見張りのプロセスと次の起動がやり直す）。</summary>
        public static void CloseAll()
        {
            lock (Gate)
            {
                Users.Clear();
                Sweep();
            }
        }

        /// <summary>
        /// 起動のとき。前の Tsuzuri が割り当てたまま残したもの（落ちた・外せなかった）を引き取って外す（Clean）。まだ動いている Tsuzuri のものには触らない。
        /// </summary>
        public static void CleanLeftovers()
        {
            lock (Gate) Clean();
        }

        // =====================================================================
        // 中身（どれも Gate の中で呼ぶ）
        // =====================================================================

        private static void Publish()
        {
            var next = new Snapshot();
            foreach (var pair in Used) next.All.Add(new NetDriveMap(pair.Key, pair.Value));
            foreach (var pair in Owned) next.Made.Add(new NetDriveMap(pair.Key, pair.Value));
            foreach (var pair in Users)
            {
                string root;
                if (Used.TryGetValue(pair.Value, out root)) next.ByUser[pair.Key] = new NetDriveMap(pair.Value, root);
            }
            Now = next;
        }

        /// <summary>
        /// 前の Tsuzuri の覚え書き（プロセスごとのファイル）を読み、その割り当てを引き取る（最初に 1 回だけ）。
        /// ・持ち主がまだ動いている Tsuzuri のものには触らない
        /// ・覚え書きは先に消す（前の Tsuzuri の見張りのプロセスがまだ試していても、覚え書きが無ければやめる。引き取ったあとで見張りに外されないように）
        /// ・サインインの印が違う覚え書きは、消すだけ（一時の割り当てはサインインし直すと消えるので、今その文字にあるのは利用者が割り当てたもの）
        /// ・印が同じで、文字が今もその割り当て先を指しているものだけ引き取り、使う会話が無いので外す。外せなければ（開いているファイルがある）、持ったままあとでやり直す
        /// </summary>
        private static void Clean()
        {
            if (_cleaned) return;
            _cleaned = true;
            var me = Process.GetCurrentProcess().Id;
            var logon = Logon();
            string[] files;
            try
            {
                files = Directory.Exists(Folder) ? Directory.GetFiles(Folder, OwnedPrefix + "*.txt") : new string[0];
            }
            catch (Exception)
            {
                return;
            }
            var adopted = false;
            foreach (var file in files)
            {
                int owner;
                var name = Path.GetFileNameWithoutExtension(file);
                if (!int.TryParse(name.Substring(OwnedPrefix.Length), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out owner)) continue;
                // この Tsuzuri はまだ何も割り当てていないので、同じ番号のファイルは、番号が使い回された前の Tsuzuri のもの
                if (owner != me && Alive(owner)) continue;
                string text;
                try
                {
                    text = File.ReadAllText(file, Encoding.UTF8);
                    File.Delete(file);
                }
                catch (Exception)
                {
                    continue;   // 読めない・消せない: 次の起動でまた試す
                }
                string written;
                List<NetDriveMap> maps;
                if (!NetDriveRules.ParseOwned(text, out written, out maps) || written != logon) continue;
                foreach (var map in maps)
                {
                    if (Owned.ContainsKey(map.Letter) || !StillMapped(map.Letter, map.Root)) continue;
                    Owned[map.Letter] = map.Root;
                    adopted = true;
                }
            }
            if (!adopted) return;
            WriteOwned();
            Watch();
            Sweep();
        }

        /// <summary>その共有に使う文字。もう割り当ててあれば、その文字（Tsuzuri のものでなければ借りる）。無ければ割り当てる。できなければ '\0'。</summary>
        private static char Find(string root)
        {
            var existing = Existing();
            foreach (var pair in existing)
                if (string.Equals(pair.Value, root, StringComparison.OrdinalIgnoreCase)) return pair.Key;

            var remembered = ReadRemembered();
            var used = new HashSet<char>(UsedLetters());
            foreach (var letter in existing.Keys) used.Add(letter);
            // ふさがっていると断られたら、次の文字で試す（切れたまま覚えられている割り当てなどは、空きに見えて使えない）
            for (var attempt = 0; attempt < 8; attempt++)
            {
                var letter = NetDriveRules.Pick(root, used, remembered);
                if (letter == '\0') return '\0';
                var code = Connect(letter, root);
                if (code == 0)
                {
                    Owned[letter] = root;
                    WriteOwned();
                    Remember(remembered, letter, root);
                    Watch();
                    return letter;
                }
                if (code != ErrorAlreadyAssigned && code != ErrorDeviceAlreadyRemembered) return '\0';   // つながらない・断られた: ネットワークのパスのまま起動する
                used.Add(letter);
            }
            return '\0';
        }

        /// <summary>Tsuzuri が割り当てたもののうち、使う会話が無いものを外す。外せたら true（外すものが無いときも）。</summary>
        private static bool Sweep()
        {
            var all = true;
            var changed = false;
            foreach (var letter in Owned.Keys.ToList())
            {
                if (Users.ContainsValue(letter)) continue;
                // 利用者が外した・ほかへ割り当て直した文字は、もう Tsuzuri のものではない（外さずに、持ち物から落とす）
                if (StillMapped(letter, Owned[letter]) && !Disconnect(letter))
                {
                    all = false;
                    continue;
                }
                Owned.Remove(letter);
                Used.Remove(letter);
                changed = true;
            }
            // 借りたもので、使う会話が無くなったものは、行き来の表から外すだけ
            foreach (var letter in Used.Keys.Where(each => !Owned.ContainsKey(each) && !Users.ContainsValue(each)).ToList())
            {
                Used.Remove(letter);
                changed = true;
            }
            if (changed)
            {
                WriteOwned();
                Publish();
            }
            return all;
        }

        private static int _sweeping;
        private static int _sweepAgain;

        /// <summary>
        /// 裏で外す。会話の端末を閉じた直後は、その中のプロセスがまだファイルを握っていることがあるので、少しずつ間を空けて何度か試す。
        /// それでも外せなければ（ほかのアプリがそのドライブでファイルを開いている）、次に会話を閉じたとき・Tsuzuri を終えるときにまた試す。
        /// </summary>
        private static void SweepLater()
        {
            if (Interlocked.Exchange(ref _sweeping, 1) != 0)
            {
                Interlocked.Exchange(ref _sweepAgain, 1);   // 試している最中に、また会話が閉じた: 済んだらもう一度
                return;
            }
            Task.Run(delegate
            {
                try
                {
                    foreach (var wait in new[] { 500, 1500, 3000, 5000, 10000, 20000 })
                    {
                        Thread.Sleep(wait);
                        lock (Gate)
                        {
                            if (Sweep()) break;
                        }
                    }
                }
                catch (Exception)
                {
                }
                finally
                {
                    Interlocked.Exchange(ref _sweeping, 0);
                }
                if (Interlocked.Exchange(ref _sweepAgain, 0) != 0) SweepLater();
            });
        }

        /// <summary>この Tsuzuri が今割り当てているものを、プロセスごとの覚え書きに書く（無ければファイルを消す）。</summary>
        private static void WriteOwned()
        {
            var path = OwnedPath(Process.GetCurrentProcess().Id);
            try
            {
                if (Owned.Count == 0)
                {
                    if (File.Exists(path)) File.Delete(path);
                    return;
                }
                Directory.CreateDirectory(Folder);
                SafeFile.WriteAllText(path, NetDriveRules.FormatOwned(Logon(), Owned.Select(pair => new NetDriveMap(pair.Key, pair.Value))), new UTF8Encoding(false));
            }
            catch (Exception)
            {
                // 書けなくても割り当ては使える（落ちたときに残るだけ。サインインし直せば消える）
            }
        }

        private static List<NetDriveRecord> ReadRemembered()
        {
            try
            {
                return File.Exists(RememberPath) ? NetDriveRules.ParseRecords(File.ReadAllText(RememberPath, Encoding.UTF8)) : new List<NetDriveRecord>();
            }
            catch (Exception)
            {
                return new List<NetDriveRecord>();
            }
        }

        /// <summary>その共有に使った文字を覚える（次も同じ文字を使う。その文字・その共有の前の覚えは消す）。</summary>
        private static void Remember(List<NetDriveRecord> records, char letter, string root)
        {
            if (records.Any(record => record.Letter == letter && string.Equals(record.Root, root, StringComparison.OrdinalIgnoreCase))) return;
            records.RemoveAll(record => record.Letter == letter || string.Equals(record.Root, root, StringComparison.OrdinalIgnoreCase));
            records.Add(new NetDriveRecord { Letter = letter, Root = root, Owner = 0 });
            try
            {
                Directory.CreateDirectory(Folder);
                SafeFile.WriteAllText(RememberPath, NetDriveRules.FormatRecords(records), new UTF8Encoding(false));
            }
            catch (Exception)
            {
                // 覚えられなくても割り当ては使える（次に文字が変わると、会話の続きを開けないことがある）
            }
        }

        private static bool Alive(int id)
        {
            try
            {
                using (var process = Process.GetProcessById(id))
                    return !process.HasExited && process.ProcessName.IndexOf("Tsuzuri", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// 見張りのプロセス（PowerShell。窓は出さない）を 1 つ起動する。Tsuzuri の終わりを待ち、この Tsuzuri の覚え書きにあるものを外して、覚え書きを消す
        /// （ふつうに終えたときは、もう外してあって覚え書きも無く、何もしない。落ちたときに効く）。文字が今もその割り当て先を指しているときだけ外し、開いているファイルがあれば外さない。
        /// 覚え書きは書き換えない（読むだけ。全部外せたら消す）。次の Tsuzuri が覚え書きを消して引き取ったら、何もせずに終わる。
        /// シェル経由で起動する（ハンドルを引き継がせない。引き継ぐと、Tsuzuri が閉じた通信の口を、見張りが握ったままになる）。
        /// </summary>
        private static void Watch()
        {
            if (_watching) return;
            try
            {
                Directory.CreateDirectory(Folder);
                SafeFile.WriteAllText(WatchPath, WatchScript, new UTF8Encoding(true));
                var me = Process.GetCurrentProcess().Id;
                var start = new ProcessStartInfo
                {
                    FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
                    Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + WatchPath + "\" " + me + " \"" + OwnedPath(me) + "\"",
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    WorkingDirectory = Environment.SystemDirectory,
                };
                using (Process.Start(start))
                {
                }
                _watching = true;
            }
            catch (Exception)
            {
                // 見張れなくても割り当ては使える（落ちたときの分は、次の起動で外す）
            }
        }

        private const string WatchScript =
            "param([int]$Owner, [string]$Record)\r\n" +
            "# Tsuzuri が割り当てたネットワークのドライブを、Tsuzuri が終わったあとに外す（Tsuzuri/NetDrive.cs が書いて起動する）。\r\n" +
            "try { Wait-Process -Id $Owner -ErrorAction SilentlyContinue } catch { }\r\n" +
            "$net = New-Object -ComObject WScript.Network\r\n" +
            "$tab = [char]9\r\n" +
            "for ($try = 0; $try -lt 6; $try++) {\r\n" +
            "    $left = $false\r\n" +
            "    # 覚え書きは、外す直前に読み直す（次の Tsuzuri が消して引き取っていたら、何もしない）\r\n" +
            "    if (-not (Test-Path -LiteralPath $Record)) { exit }\r\n" +
            "    $lines = @([IO.File]::ReadAllLines($Record))\r\n" +
            "    foreach ($line in $lines) {\r\n" +
            "        $part = $line.Split($tab)\r\n" +
            "        if ($part.Length -ne 2 -or $part[0].Length -ne 1) { continue }\r\n" +
            "        if (-not (Test-Path -LiteralPath $Record)) { exit }\r\n" +
            "        $drives = $net.EnumNetworkDrives()\r\n" +
            "        $now = $null\r\n" +
            "        for ($i = 0; $i + 1 -lt $drives.Count(); $i += 2) { if ($drives.Item($i) -ieq ($part[0] + ':')) { $now = $drives.Item($i + 1) } }\r\n" +
            "        if ($now -and $now -ieq $part[1]) { try { $net.RemoveNetworkDrive($part[0] + ':', $false, $false) } catch { $left = $true } }\r\n" +
            "    }\r\n" +
            "    if (-not $left) { try { Remove-Item -LiteralPath $Record -Force -ErrorAction SilentlyContinue } catch { }; exit }\r\n" +
            "    Start-Sleep -Seconds 5\r\n" +
            "}\r\n";

        // =====================================================================
        // Windows
        // =====================================================================

        private const int ResourceTypeDisk = 1;
        private const int ConnectTemporary = 4;   // 覚えない（次のサインインで戻さない）
        private const int ErrorAlreadyAssigned = 85;
        private const int ErrorDeviceAlreadyRemembered = 1202;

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

        [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
        private static extern int WNetAddConnection2(NetResource resource, string password, string user, int flags);

        [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
        private static extern int WNetCancelConnection2(string name, int flags, bool force);

        [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
        private static extern int WNetGetConnection(string local, StringBuilder remote, ref int length);

        [DllImport("kernel32.dll")]
        private static extern uint GetLogicalDrives();

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetTokenInformation(IntPtr token, int kind, byte[] information, int length, out int returned);

        private static string _logon;

        /// <summary>
        /// 今のサインインの印（ログオンセッションの番号）。一時の割り当てはサインインごとのものなので、覚え書きに添えて、サインインし直したあとの覚え書きを信じない。
        /// 分からなければ "?"（同じ印として扱う。外すのは、文字が今もその割り当て先を指しているときだけ）。
        /// </summary>
        private static string Logon()
        {
            if (_logon != null) return _logon;
            var logon = "?";
            var token = IntPtr.Zero;
            try
            {
                const uint tokenQuery = 0x0008;
                const int tokenStatistics = 10;
                if (OpenProcessToken(GetCurrentProcess(), tokenQuery, out token))
                {
                    // TOKEN_STATISTICS: TokenId（8 バイト）の次が AuthenticationId（LUID。下位 4 バイト・上位 4 バイト）
                    var information = new byte[56];
                    int returned;
                    if (GetTokenInformation(token, tokenStatistics, information, information.Length, out returned) && returned >= 16)
                        logon = BitConverter.ToInt32(information, 12).ToString("x8") + BitConverter.ToUInt32(information, 8).ToString("x8");
                }
            }
            catch (Exception)
            {
            }
            finally
            {
                if (token != IntPtr.Zero) CloseHandle(token);
            }
            _logon = logon;
            return logon;
        }

        /// <summary>今ふさがっている文字（どの種類のドライブでも）。</summary>
        private static IEnumerable<char> UsedLetters()
        {
            var bits = GetLogicalDrives();
            for (var index = 0; index < 26; index++)
                if ((bits & (1u << index)) != 0) yield return (char)('A' + index);
        }

        /// <summary>その文字の割り当て先（ネットワークのドライブでなければ null）。</summary>
        private static string Target(char letter)
        {
            try
            {
                var length = 1024;
                var remote = new StringBuilder(length);
                return WNetGetConnection(letter + ":", remote, ref length) == 0 ? remote.ToString().TrimEnd('\\') : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>今あるネットワークのドライブ（文字 → 割り当て先）。</summary>
        private static Dictionary<char, string> Existing()
        {
            var found = new Dictionary<char, string>();
            foreach (var letter in UsedLetters())
            {
                var target = Target(letter);
                string root, rest;
                if (target != null && NetDriveRules.Split(target, out root, out rest) && rest.Length == 0) found[letter] = root;
            }
            return found;
        }

        private static bool StillMapped(char letter, string root)
        {
            var target = Target(letter);
            return target != null && string.Equals(target, root, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>割り当てる（今つながっている資格で。パスワードは尋ねない）。0 なら成功。</summary>
        private static int Connect(char letter, string root)
        {
            try
            {
                return WNetAddConnection2(new NetResource { Type = ResourceTypeDisk, LocalName = letter + ":", RemoteName = root }, null, null, ConnectTemporary);
            }
            catch (Exception)
            {
                return -1;
            }
        }

        /// <summary>外す。開いているファイルがあれば外さない（false）。</summary>
        private static bool Disconnect(char letter)
        {
            try
            {
                return WNetCancelConnection2(letter + ":", 0, false) == 0;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
