using System;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;

namespace Tsuzuri
{
    /// <summary>
    /// 頼みへの答え。<see cref="Line"/> を 1 行で返す。答えを返さない頼み（知らせだけ）は、答えそのものを null にする。
    /// </summary>
    internal sealed class AiPipeReply
    {
        /// <summary>返す 1 行（改行は付けない。受け口が付ける）。</summary>
        public readonly string Line;

        /// <summary>相手が読み終えてから呼ぶもの（無ければ null）。途中で切れたら呼ばない。</summary>
        public readonly Action Delivered;

        public AiPipeReply(string line, Action delivered = null)
        {
            Line = line;
            Delivered = delivered;
        }
    }

    /// <summary>
    /// AI の会話のフックと台本（〜.ps1）・MCP の受け口からの頼みを受ける、名前付きパイプの口（2026-12-18。前は MainWindow.AiHost.cs の StartListener と Serve の中にあった）。
    /// ここは運ぶだけ: 口を開いて待つ・1 行読む・答えを 1 行書く。頼みの中身を見て振り分けるのは、渡された route（MainWindow.AiRoute.cs）。
    /// 待つのは別のスレッドで、つながったら、そのつながりは別のスレッドに任せて、すぐ次の口を開く（2026-10-27）。前は口が1つだけで、
    /// あるタブの「prompt」に応えている間（保存の確かめのダイアログを出している間など）、ほかのタブの知らせがつながらずに落ちた。
    /// </summary>
    internal sealed class AiPipeServer
    {
        private readonly string _name;
        private readonly Func<string, AiPipeReply> _route;
        private Thread _listener;

        /// <summary>つながりを待っている口（閉じるときに閉じて、待つスレッドを終わらせる）。</summary>
        private volatile NamedPipeServerStream _waiting;

        private volatile bool _stopping;

        /// <param name="name">パイプの名前。</param>
        /// <param name="route">頼みの 1 行から答えを作る（そのつながり用のスレッドで呼ぶ）。答えを返さないなら null。例外なら、答えずに切る。</param>
        public AiPipeServer(string name, Func<string, AiPipeReply> route)
        {
            _name = name;
            _route = route;
        }

        /// <summary>待ち受けを始めたか。</summary>
        public bool Started
        {
            get { return _listener != null; }
        }

        /// <summary>待ち受けを始める（始めていれば何もしない）。</summary>
        public void Start()
        {
            if (_listener != null) return;

            // 閉じたら（Stop）、待っている口を閉じてループを抜ける（2026-11-02）。前は止めず、スレッドが残っていた。
            _listener = new Thread(delegate ()
            {
                while (!_stopping)
                {
                    NamedPipeServerStream server = null;
                    try
                    {
                        server = new NamedPipeServerStream(_name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                            PipeTransmissionMode.Byte, PipeOptions.None, 0, 0, Security());
                        _waiting = server;
                        if (_stopping) throw new ObjectDisposedException(_name);
                        server.WaitForConnection();
                        _waiting = null;
                    }
                    catch (Exception)
                    {
                        // つないですぐ切られた等。少し置いて待ち直す。閉じたのなら終わる。
                        _waiting = null;
                        if (server != null) server.Dispose();
                        if (_stopping) break;
                        Thread.Sleep(100);
                        continue;
                    }

                    var connection = server;
                    try
                    {
                        var worker = new Thread(delegate () { Serve(connection); });
                        worker.IsBackground = true;   // 終了を止めない
                        worker.Start();
                    }
                    catch (Exception)
                    {
                        connection.Dispose();   // スレッドを作れなかった。落ちずに待ち受けを続ける（2026-11-26 のレビュー）
                    }
                }
            });
            _listener.IsBackground = true;   // 終了を止めない
            _listener.Start();
        }

        /// <summary>待ち受けをやめる。つながりを待っている口を閉じて、待つスレッドを終わらせる。</summary>
        public void Stop()
        {
            _stopping = true;
            var waiting = _waiting;
            if (waiting != null)
            {
                try
                {
                    waiting.Dispose();
                }
                catch (Exception)
                {
                }
            }
        }

        /// <summary>つながった1つの頼みに応える（そのつながり用のスレッドで）。</summary>
        private void Serve(NamedPipeServerStream server)
        {
            try
            {
                using (server)
                {
                    var reader = new StreamReader(server, new UTF8Encoding(false), false, 256, true);
                    var request = reader.ReadLine();
                    // つないですぐ切れた相手（何も送らなかった）には答えない（「書き換えたあと」の扱いに落として、図の描き直しや一覧の読み直しを走らせないように。2026-11-26 のレビュー）
                    if (request == null) return;

                    var reply = _route(request);
                    if (reply == null) return;

                    var writer = new StreamWriter(server, new UTF8Encoding(false), 256, true);
                    writer.WriteLine(reply.Line);
                    writer.Flush();
                    server.WaitForPipeDrain();
                    if (reply.Delivered != null) reply.Delivered();
                }
            }
            catch (Exception)
            {
                // つないですぐ切られた・エディタを閉じている途中等。フックは前の状態を出す。
            }
        }

        /// <summary>
        /// パイプに入れるのは、このエディタを動かしている利用者だけ（2026-10-27）。ネットワーク越しのつなぎは断る。
        /// 前は既定の権限で、ほかの利用者やネットワーク越しからも「prompt」を送って保存させることができた。
        /// </summary>
        private static PipeSecurity Security()
        {
            var security = new PipeSecurity();
            security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User, PipeAccessRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
                PipeAccessRights.FullControl, AccessControlType.Deny));
            return security;
        }
    }
}
