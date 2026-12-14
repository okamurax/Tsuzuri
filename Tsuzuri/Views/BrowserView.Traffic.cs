using System;
using System.Linq;
using Tsuzuri.Traffic;

namespace Tsuzuri.Views
{
    // BrowserView の一部: 通信の解析（2026-12-12。Traffic/TrafficHub.cs の -Browser）に渡す、通信の記録の写し。
    // 記録そのもの（任せてから・3000 件まで・iframe と Worker の中も）は BrowserView.DevTools.cs。画面のスレッドで呼ぶ。
    public sealed partial class BrowserView
    {
        internal BrowserSnapshot TrafficSnapshot()
        {
            var epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var snapshot = new BrowserSnapshot { PageUrl = Url ?? string.Empty, Title = PageTitle ?? string.Empty, TabId = TabId, Last = _netChange, Dropped = _netDropped };
            snapshot.Hits = _net.Select(entry => new WebHit
            {
                Number = entry.Number, Change = entry.Change, Pending = !entry.Settled, Seen = entry.Seen, Tab = entry.Tab != null ? entry.Tab.Id : 0, Url = entry.Url ?? string.Empty, Method = entry.Method ?? string.Empty,
                Type = entry.Type ?? string.Empty, Mime = entry.Mime ?? string.Empty, Status = entry.Status, Failed = entry.Failed ?? string.Empty, FromCache = entry.FromCache, Size = entry.Size,
                RemoteIp = (entry.RemoteAddress ?? string.Empty).Trim('[', ']'), RemotePort = entry.RemotePort, Protocol = entry.Protocol ?? string.Empty,
                CertSubject = entry.CertSubject ?? string.Empty, CertIssuer = entry.CertIssuer ?? string.Empty,
                CertValidTo = entry.CertValidTo > 0 ? epoch.AddSeconds(entry.CertValidTo).ToLocalTime() : default(DateTime), Frame = entry.Frame ?? string.Empty,
            }).ToList();
            return snapshot;
        }
    }
}
