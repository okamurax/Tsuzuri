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

        /// <summary>その端末で答えを待っているもの（無ければ null）。</summary>
        public MeshRun Pending(string deviceId)
        {
            lock (_gate) return _runs.LastOrDefault(run => !run.Done && run.DeviceId == deviceId);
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

        /// <summary>答えを待っているものを全部、待つのをやめる（利用者が「停止」を押した・端末を選び直した・設定を変えた）。済んだものは、まだ渡していなければ残る。</summary>
        public void AbandonAll(string reason)
        {
            List<MeshRun> pending;
            lock (_gate) pending = _runs.Where(run => !run.Done).ToList();
            foreach (var run in pending) run.Abandon(reason);
        }
    }
}
