using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Tsuzuri.Remote
{
    /// <summary>
    /// 端末で開いたままの対話のシェル（2026-12-15。MeshCentral の Web の画面の「ターミナル」と同じもの）。
    /// つなぎっぱなしで、出力は届くたびにたまり、途中で入力を送れる。runcommands（1 回ずつ）と違い、同じ端末で何本も同時に開け、長い処理を流したまま離れて、あとで続きを読める。
    /// 開いた会話（Owner）のもの。閉じる・「停止」・端末を外す・会話を閉じる・Tsuzuri を終えると、つながりが切れて、端末のシェルも終わる（中で動いていたものも止まる）。
    /// 画面には頼らない（tools/mesh-check で確かめる）。どのメソッドもスレッドをまたいで呼んでよい。
    /// </summary>
    public sealed class MeshTerminal
    {
        /// <summary>読まれないままためておく字数の上限（超えたら古い分を捨て、捨てたことを読むときに知らせる）。</summary>
        public const int MaxUnread = 2000000;

        public string Name;
        public string Owner;
        public MeshDevice Device;
        /// <summary>powershell・cmd・sh。</summary>
        public string Shell;
        /// <summary>端末にログインしている人として開いた（そうでなければエージェントの権限: Windows は LocalSystem・ほかは root）。</summary>
        public bool AsUser;
        public DateTime Started = DateTime.Now;
        public DateTime LastInput;
        public DateTime LastOutput;

        private readonly MeshTunnel _tunnel;
        private readonly object _gate = new object();
        private readonly MeshTerminalText _text = new MeshTerminalText();
        private readonly Decoder _decoder = new UTF8Encoding(false).GetDecoder();
        private readonly StringBuilder _unread = new StringBuilder();
        private readonly List<string> _notes = new List<string>();
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private string _shownPending = string.Empty;
        private long _dropped;
        private long _total;
        private string _ended;

        /// <summary>届いた出力（読める形にした文）を、届くたびに渡す（記録に書くため。null でよい）。</summary>
        public Action<MeshTerminal, string> Output;

        internal MeshTerminal(MeshTunnel tunnel)
        {
            _tunnel = tunnel;
        }

        /// <summary>つながりが切れたわけ（つながっていれば null）。</summary>
        public string Ended
        {
            get { lock (_gate) return _ended; }
        }

        /// <summary>まだ読んでいない出力がある。</summary>
        public bool HasUnread
        {
            get { lock (_gate) return _unread.Length > 0 || (_ended == null && _text.Pending != _shownPending); }
        }

        /// <summary>届いた出力の字数（読める形にしたあと。初めから）。</summary>
        public long Total
        {
            get { lock (_gate) return _total; }
        }

        /// <summary>
        /// 端末で対話のシェルを開く。開けなければ null（problem にわけ。証明書なら fingerprint）。
        /// shell は powershell・cmd（Windows）・sh（ほか）。asUser は、端末にログインしている人として開く。
        /// </summary>
        public static MeshTerminal Open(MeshAccount account, MeshDevice device, string shell, bool asUser, int columns, int rows, string owner, out string problem, out string fingerprint, Func<bool> stillAllowed = null)
        {
            int protocol;
            if (shell == "powershell") protocol = asUser ? MeshClient.TunnelUserPowerShell : MeshClient.TunnelPowerShell;
            else protocol = asUser ? MeshClient.TunnelUserTerminal : MeshClient.TunnelTerminal;
            var options = new Dictionary<string, object> { { "cols", (double)columns }, { "rows", (double)rows } };
            var tunnel = MeshClient.OpenTunnel(account, device, protocol, options, out problem, out fingerprint, stillAllowed);
            if (tunnel == null) return null;
            var terminal = new MeshTerminal(tunnel) { Device = device, Shell = shell, AsUser = asUser, Owner = owner };
            terminal.LastOutput = terminal.Started;
            Task.Run(() => terminal.Listen());
            return terminal;
        }

        private void Listen()
        {
            var chars = new char[65536];
            string why = null;
            try
            {
                while (true)
                {
                    byte[] data;
                    bool text;
                    if (!_tunnel.Receive(out data, out text, _stop.Token)) break;
                    var control = MeshTunnel.Control(data);
                    if (control != null)
                    {
                        // エージェントの知らせ（端末の側で許可を尋ねている・断られた、など）。ping・pong は捨てる
                        object type, message;
                        control.TryGetValue("type", out type);
                        if (type as string == "console" && control.TryGetValue("msg", out message) && message is string && ((string)message).Length > 0)
                            lock (_gate) if (_notes.Count < 20) _notes.Add(MeshClient.Outside((string)message));
                        continue;
                    }
                    string clean;
                    lock (_gate)
                    {
                        if (chars.Length < data.Length + 4) chars = new char[data.Length + 4];
                        var count = _decoder.GetChars(data, 0, data.Length, chars, 0);
                        _text.Feed(new string(chars, 0, count));
                        clean = _text.Take();
                        if (clean.Length > 0)
                        {
                            _unread.Append(clean);
                            _total += clean.Length;
                            if (_unread.Length > MaxUnread)
                            {
                                var drop = _unread.Length - MaxUnread / 2;
                                _dropped += drop;
                                _unread.Remove(0, drop);
                            }
                        }
                        LastOutput = DateTime.Now;
                        Monitor.PulseAll(_gate);
                    }
                    var sink = Output;
                    if (sink != null && clean.Length > 0)
                    {
                        try { sink(this, clean); } catch (Exception) { }
                    }
                }
            }
            catch (Exception ex)
            {
                why = "つながりを読む間に失敗した（" + ex.Message + "）";
            }
            lock (_gate)
            {
                if (_ended == null) _ended = why ?? "つながりが切れた（端末のシェルが終わった（exit など）・端末や MeshCentral とのつながりが切れた・端末の側で断られた、など）";
                // 書きかけの行を済ませる
                var rest = _text.Pending;
                if (rest.Length > 0 && rest != _shownPending) { _unread.Append(rest).Append('\n'); _total += rest.Length + 1; }
                _shownPending = string.Empty;
                Monitor.PulseAll(_gate);
            }
            _tunnel.Dispose();
        }

        /// <summary>入力を送る（打った字として。enter なら終わりに Enter）。送れなければ false。</summary>
        public bool Send(string text, bool enter)
        {
            if (Ended != null) return false;
            // 改行は Enter（CR）にそろえる（対話のシェルは、打った Enter を CR で受ける）
            var typed = (text ?? string.Empty).Replace("\r\n", "\r").Replace('\n', '\r') + (enter ? "\r" : string.Empty);
            if (typed.Length == 0) return true;
            LastInput = DateTime.Now;
            return _tunnel.SendBinary(Encoding.UTF8.GetBytes(typed));
        }

        /// <summary>
        /// まだ読んでいない出力を取り出す。until があれば、その文が出るまで・無ければ quiet の間出力が止まるまで・どちらも seconds まで待つ。
        /// waited に、待つのをやめたわけ（"until" = その文が出た・"quiet" = 出力が止まった・"time" = 時間切れ・"ended" = つながりが切れた）。
        /// </summary>
        public string Read(TimeSpan seconds, TimeSpan quiet, string until, out string waited, out long dropped, out List<string> notes)
        {
            var limit = DateTime.Now + seconds;
            lock (_gate)
            {
                while (true)
                {
                    var now = DateTime.Now;
                    if (_ended != null) { waited = "ended"; break; }
                    if (!string.IsNullOrEmpty(until))
                    {
                        // 探すのは、前に読んだあとで新しく出た字だけ（2026-12-15 のレビュー: 前に見せた書きかけの行（プロンプト）も探していたので、
                        // もう読んだプロンプトと同じ文を待つと、新しい出力が無いのに「出た」として済んだ。打った行は、そのプロンプトの続きに出るので、頭のその分も飛ばす）
                        var fresh = _unread.ToString() + (_text.Pending == _shownPending && _unread.Length == 0 ? string.Empty : _text.Pending);
                        var from = _shownPending.Length > 0 && fresh.StartsWith(_shownPending, StringComparison.Ordinal) ? _shownPending.Length : 0;
                        if (fresh.IndexOf(until, from, StringComparison.Ordinal) >= 0) { waited = "until"; break; }
                    }
                    else if (now - LastOutput >= quiet && now - LastInput >= quiet) { waited = "quiet"; break; }
                    if (now >= limit) { waited = "time"; break; }
                    var wait = limit - now;
                    if (string.IsNullOrEmpty(until))
                    {
                        var last = LastOutput > LastInput ? LastOutput : LastInput;
                        var left = last + quiet - now;
                        if (left < wait) wait = left;
                    }
                    if (wait < TimeSpan.FromMilliseconds(20)) wait = TimeSpan.FromMilliseconds(20);
                    Monitor.Wait(_gate, wait);
                }
                var text = _unread.ToString();
                _unread.Clear();
                // 書きかけの行（プロンプトなど。改行がまだ届いていない）は、前に見せたものと違うときだけ足す
                var pending = _ended == null ? _text.Pending : string.Empty;
                if (pending.Length > 0 && (text.Length > 0 || pending != _shownPending)) text += pending;
                _shownPending = pending;
                dropped = _dropped;
                _dropped = 0;
                notes = _notes.ToList();
                _notes.Clear();
                return text;
            }
        }

        /// <summary>端末の幅と行数を変える。</summary>
        public bool Resize(int columns, int rows)
        {
            return _tunnel.SendControl("termsize", new Dictionary<string, object> { { "cols", (double)columns }, { "rows", (double)rows } });
        }

        /// <summary>切れたことにする（もう打てない・待っている読みは終わる）。通信はしない（画面のスレッドから呼べる）。端末への合図と片付けは Close。</summary>
        public void End(string why)
        {
            lock (_gate)
            {
                if (_ended == null) _ended = why;
                Monitor.PulseAll(_gate);
            }
        }

        /// <summary>閉じる（端末のシェルも終わる。中で動いていたものも止まる）。why は、切れたわけとして残る。</summary>
        public void Close(string why)
        {
            lock (_gate) if (_ended == null) _ended = why;
            try { _tunnel.SendControl("close"); } catch (Exception) { }
            try { _stop.Cancel(); } catch (ObjectDisposedException) { }
            _tunnel.Dispose();
            lock (_gate) Monitor.PulseAll(_gate);
        }
    }

    /// <summary>
    /// 開いている対話のシェルの帳面（会話ごと。2026-12-15）。名前は M1・M2…（共通ターミナルの T1・T2 と取り違えないように M）（Tsuzuri を起動している間、使い回さない）。
    /// どのメソッドもスレッドをまたいで呼んでよい。
    /// </summary>
    public sealed class MeshTerminals
    {
        /// <summary>1 つの会話が同時に開いておける数。</summary>
        public const int MaxPerOwner = 8;

        private readonly object _gate = new object();
        private readonly List<MeshTerminal> _all = new List<MeshTerminal>();
        private int _serial;

        public string NextName()
        {
            return "M" + Interlocked.Increment(ref _serial).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        public void Add(MeshTerminal terminal)
        {
            lock (_gate) _all.Add(terminal);
        }

        /// <summary>その会話のもの（切れたものも、Forget するまで残る）。</summary>
        public List<MeshTerminal> Of(string owner)
        {
            lock (_gate) return _all.Where(item => !string.IsNullOrEmpty(owner) && item.Owner == owner).ToList();
        }

        /// <summary>その会話の、つながっているものの数。</summary>
        public int OpenCount(string owner)
        {
            return Of(owner).Count(item => item.Ended == null);
        }

        /// <summary>その会話の、その名前のもの（大文字と小文字は区別しない）。無ければ null。</summary>
        public MeshTerminal Find(string owner, string name)
        {
            return Of(owner).FirstOrDefault(item => string.Equals(item.Name, (name ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase));
        }

        public void Forget(MeshTerminal terminal)
        {
            lock (_gate) _all.Remove(terminal);
        }

        /// <summary>
        /// 条件に合うものを閉じて除く（会話を閉じた・「停止」・端末を外した・設定を変えた）。閉じたものを返す。
        /// 帳面から除く・切れたことにする（もう打てない）のは、その場で行う。端末への「閉じる」の合図とつながりの片付けは、裏のスレッドで行う
        /// （2026-12-15 のレビュー: 画面のスレッドで 1 本ずつ送っていたので、通信が悪いと「停止」で画面が固まった）。closed は、1 本閉じ終えるたびに裏のスレッドで呼ぶ（記録に書く）。
        /// </summary>
        public List<MeshTerminal> CloseWhere(Func<MeshTerminal, bool> which, string why, Action<MeshTerminal> closed = null)
        {
            List<MeshTerminal> closing;
            lock (_gate)
            {
                closing = _all.Where(which).ToList();
                foreach (var item in closing) _all.Remove(item);
            }
            foreach (var item in closing) item.End(why);
            if (closing.Count > 0)
                System.Threading.Tasks.Task.Run(() =>
                {
                    foreach (var item in closing)
                    {
                        try { item.Close(why); } catch (Exception) { }
                        if (closed != null)
                        {
                            try { closed(item); } catch (Exception) { }
                        }
                    }
                });
            return closing;
        }
    }
}
