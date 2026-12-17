using System;
using System.Collections.Generic;
using System.Linq;

namespace Tsuzuri.Remote
{
    /// <summary>
    /// 送ったコマンドの帳面（2026-12-10。MainWindow.Mesh.cs が持つ。画面には頼らないので tools/mesh-check で確かめる）。
    /// 答えを待っているものと、済んだのに頼んだ会話へまだ渡していないもの（遅れて済んだ・台本が先に切れた）を持つ。渡し終えたものは除く。
    /// 端末は一度に 1 つしか動かさず、動いている間に届いたものは黙って捨てる（MeshCentral の agents/meshcore.js）ので、答えを待っている端末には次を送らせない。
    /// どのメソッドもスレッドをまたいで呼んでよい。
    /// </summary>
    public sealed class MeshLedger
    {
        private readonly object _gate = new object();
        private readonly List<MeshRun> _runs = new List<MeshRun>();
        private readonly int _keep;
        private bool _sending;

        /// <param name="keep">済んで渡していないものを、新しいものから何個まで持つか（それより古いものは捨てる）。</param>
        public MeshLedger(int keep)
        {
            _keep = keep;
        }

        private static bool SameOwner(MeshRun run, string owner)
        {
            return !string.IsNullOrEmpty(owner) && string.Equals(run.Owner ?? string.Empty, owner, StringComparison.Ordinal);
        }

        /// <summary>送り始める（つなぐ間、ほかの送りを断るため）。今ほかが送っている最中なら false。その端末で答えを待っているものがあれば、それを busy に入れて false。</summary>
        public bool TryBeginSend(string deviceId, out MeshRun busy)
        {
            lock (_gate)
            {
                busy = Pending(deviceId);
                if (_sending || busy != null) return false;
                _sending = true;
                return true;
            }
        }

        /// <summary>送り終えた（run は送れたもの。送れなければ null）。</summary>
        public void EndSend(MeshRun run)
        {
            lock (_gate)
            {
                _sending = false;
                if (run == null) return;
                _runs.Add(run);
                var drop = _runs.Count(item => item.Done) - _keep;
                if (drop > 0) foreach (var old in _runs.Where(item => item.Done).Take(drop).ToList()) _runs.Remove(old);
            }
        }

        /// <summary>
        /// 中継の口でのファイルの送り受け（run.Tunnel。2026-12-15）を帳面に載せる。端末のコマンドの枠を使わないので、ほかの送りを断らない。
        /// 済んだら、コマンドと同じく、頼んだ会話が読むまで残る。
        /// </summary>
        public void AddTunnel(MeshRun run)
        {
            lock (_gate)
            {
                run.Tunnel = true;
                _runs.Add(run);
                var drop = _runs.Count(item => item.Done) - _keep;
                if (drop > 0) foreach (var old in _runs.Where(item => item.Done).Take(drop).ToList()) _runs.Remove(old);
            }
        }

        /// <summary>その会話が頼んで、まだ続いている送り受け（古い順）。</summary>
        public List<MeshRun> Transfers(string owner)
        {
            lock (_gate) return _runs.Where(run => !run.Done && run.Tunnel && SameOwner(run, owner)).ToList();
        }

        /// <summary>
        /// -Cancel してよいか（2026-12-11。利用者の判断）。その端末で答えを待っているもの（pending）が、ほかの会話のもの・会話の分からないものなら止めない
        /// （止める直前に、この会話のものが済んでほかの会話の次のコマンドに替わっていると、それを止めてしまうため。止めるのは送った会話か、利用者が MeshCentral の画面で）。
        /// 何も待っていなければ止めてよい（Tsuzuri の外のもの・待つのをやめたもの。止めるのは利用者が止めてよいと言ったときだけ、と決まりに書いた）。
        /// </summary>
        public bool CanCancel(string deviceId, string owner, out MeshRun pending)
        {
            lock (_gate)
            {
                pending = Pending(deviceId);
                return pending == null || SameOwner(pending, owner);
            }
        }

        /// <summary>止める頼みを送る直前に、確かめたとき（expected。CanCancel の pending）と同じ様子か。ほかの会話が送っている最中・待つものが替わったなら false。</summary>
        public bool StillTarget(string deviceId, MeshRun expected)
        {
            lock (_gate) return !_sending && Pending(deviceId) == expected;
        }

        /// <summary>その端末で答えを待っているもの（無ければ null）。</summary>
        public MeshRun Pending(string deviceId)
        {
            // 中継の口でのファイルの送り受け（Tunnel）は、端末の「一度に 1 つ」のコマンドの枠を使わないので数えない
            lock (_gate) return _runs.LastOrDefault(run => !run.Done && !run.Tunnel && run.DeviceId == deviceId);
        }

        /// <summary>この会話が送り、済んだのにまだ渡していないもの（古い順）。会話が分からなければ（空）無し。</summary>
        public List<MeshRun> Undelivered(string owner)
        {
            lock (_gate) return _runs.Where(run => run.Done && !run.Delivered && SameOwner(run, owner)).ToList();
        }

        /// <summary>このコマンドを、この会話が送ったか（会話が分からなければ false）。</summary>
        public static bool Mine(MeshRun run, string owner)
        {
            return SameOwner(run, owner);
        }

        /// <summary>渡した（相手が答えを読んだ）。帳面から除く。</summary>
        public void MarkDelivered(IEnumerable<MeshRun> runs)
        {
            lock (_gate)
            {
                foreach (var run in runs) run.Delivered = true;
                _runs.RemoveAll(run => run.Done && run.Delivered);
            }
        }

        /// <summary>
        /// その会話が送って答えを待っているものだけ、待つのをやめる（2026-12-15。許しが会話ごとになった: その会話で利用者が「停止」を押した・端末を選び直した・会話を閉じた）。
        /// ほかの会話のもの・会話の分からないものには触らない。済んだものは、まだ渡していなければ残る。
        /// </summary>
        /// <param name="deviceId">あれば、その端末のものだけ（その端末を外した）。</param>
        public void AbandonOwner(string owner, string reason, string deviceId = null)
        {
            List<MeshRun> pending;
            lock (_gate) pending = _runs.Where(run => !run.Done && SameOwner(run, owner) && (deviceId == null || run.DeviceId == deviceId)).ToList();
            foreach (var run in pending) run.Abandon(reason);
        }

        /// <summary>答えを待っているものを全部、待つのをやめる（利用者が「停止」を押した・端末を選び直した・設定を変えた）。済んだものは、まだ渡していなければ残る。</summary>
        public void AbandonAll(string reason)
        {
            List<MeshRun> pending;
            lock (_gate) pending = _runs.Where(run => !run.Done).ToList();
            foreach (var run in pending) run.Abandon(reason);
        }
    }
}
