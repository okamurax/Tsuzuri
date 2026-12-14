using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Tsuzuri.Traffic
{
    /// <summary>ブラウザの通信の記録 1 件（BrowserView.DevTools の記録から写したもの）。</summary>
    public sealed class WebHit
    {
        public int Number;
        /// <summary>記録に入ったか、済んだ（受け取り終えた・失敗した・閉じた）ときに進む番号（-After に使う。あとから失敗した通信も、次の答えに出すため）。</summary>
        public int Change;
        /// <summary>まだ済んでいない（受け取りの途中・答え待ち）。</summary>
        public bool Pending;
        public DateTime Seen;
        public int Tab;
        public string Url = string.Empty;
        public string Method = string.Empty;
        /// <summary>DevTools の種類（Document・Script・Media・XHR・Fetch・WebSocket など）。</summary>
        public string Type = string.Empty;
        public string Mime = string.Empty;
        public int Status;
        public string Failed = string.Empty;
        public bool FromCache;
        /// <summary>受け取った量（バイト。圧縮されたまま）。</summary>
        public double Size;
        public string RemoteIp = string.Empty;
        public int RemotePort;
        /// <summary>h2・h3・http/1.1 など。</summary>
        public string Protocol = string.Empty;
        public string CertSubject = string.Empty;
        public string CertIssuer = string.Empty;
        public DateTime CertValidTo;
        /// <summary>iframe・Worker の中の通信なら、その場所（ページ本体なら空）。</summary>
        public string Frame = string.Empty;
    }

    /// <summary>
    /// ブラウザの通信を宛先ごとにまとめる（2026-12-12。通信の解析。利用者の考え: 動画の埋め込みがどこから届くかなど、今のページの通信を解析したい）。
    /// ホストごとに、IP とポート・プロトコル・数・量・種類・失敗・証明書・ファーストパーティか、をまとめ、動画・音声（マニフェストと細切れ）・WebSocket・失敗を別に出す。
    /// 場所の ? から後ろ（トークンが入りやすい）は出さない。画面にも Windows にも頼らない（tools/traffic-check で確かめる）。
    /// </summary>
    public static class WebTraffic
    {
        private static readonly string[] MediaExtensions = { ".m3u8", ".mpd", ".ts", ".m4s", ".mp4", ".m4v", ".m4a", ".webm", ".aac", ".mp3", ".ogg", ".mkv", ".cmfv", ".cmfa" };

        public static bool IsManifest(WebHit hit)
        {
            var path = PathOf(hit.Url).ToLowerInvariant();
            var mime = (hit.Mime ?? string.Empty).ToLowerInvariant();
            return path.EndsWith(".m3u8", StringComparison.Ordinal) || path.EndsWith(".mpd", StringComparison.Ordinal)
                   || mime.Contains("mpegurl") || mime.Contains("dash+xml");
        }

        public static bool IsMedia(WebHit hit)
        {
            if (IsManifest(hit)) return true;
            if (hit.Type == "Media") return true;
            var mime = (hit.Mime ?? string.Empty).ToLowerInvariant();
            if (mime.StartsWith("video/", StringComparison.Ordinal) || mime.StartsWith("audio/", StringComparison.Ordinal)) return true;
            var path = PathOf(hit.Url).ToLowerInvariant();
            if (MediaExtensions.Any(e => path.EndsWith(e, StringComparison.Ordinal))) return true;
            return path.EndsWith("/videoplayback", StringComparison.Ordinal);
        }

        /// <summary>場所の、? と # から前（スキームとホストを除いたパス）。</summary>
        public static string PathOf(string url)
        {
            Uri uri;
            if (!Uri.TryCreate(url ?? string.Empty, UriKind.Absolute, out uri)) return string.Empty;
            return uri.AbsolutePath;
        }

        public static string HostOf(string url)
        {
            Uri uri;
            if (!Uri.TryCreate(url ?? string.Empty, UriKind.Absolute, out uri)) return string.Empty;
            return uri.Scheme == "data" || uri.Scheme == "blob" ? string.Empty : uri.Host;
        }

        /// <summary>出すときの場所（? から後ろを除き、長ければ真ん中を詰める）。</summary>
        public static string Short(string url)
        {
            Uri uri;
            if (!Uri.TryCreate(url ?? string.Empty, UriKind.Absolute, out uri)) return Wire.Outside(Wire.Clean(url, 80));
            var text = uri.Scheme + "://" + uri.Authority + uri.AbsolutePath + (uri.Query.Length > 1 ? "?…" : string.Empty);
            return text.Length > 140 ? text.Substring(0, 90) + "…" + text.Substring(text.Length - 40) : text;
        }

        private static string Size(double bytes)
        {
            if (bytes >= 1024 * 1024) return (bytes / 1024 / 1024).ToString("0.0", CultureInfo.InvariantCulture) + " MB";
            if (bytes >= 1024) return (bytes / 1024).ToString("0", CultureInfo.InvariantCulture) + " KB";
            return ((long)bytes).ToString(CultureInfo.InvariantCulture) + " B";
        }

        private static readonly Dictionary<string, string> TypeNames = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "Document", "ページ" }, { "Stylesheet", "CSS" }, { "Image", "画像" }, { "Media", "動画・音声" }, { "Font", "フォント" }, { "Script", "スクリプト" },
            { "XHR", "XHR" }, { "Fetch", "Fetch" }, { "WebSocket", "WebSocket" }, { "Manifest", "マニフェスト" }, { "Ping", "ビーコン" }, { "Prefetch", "先読み" },
            { "EventSource", "EventSource" }, { "Preflight", "CORS の下見" }, { "Other", "ほか" },
        };

        private static string TypeName(WebHit hit)
        {
            if (IsMedia(hit)) return IsManifest(hit) ? "動画のマニフェスト" : "動画・音声";
            string name;
            return TypeNames.TryGetValue(hit.Type ?? string.Empty, out name) ? name : (string.IsNullOrEmpty(hit.Type) ? "ほか" : hit.Type);
        }

        /// <param name="who">IP → 見分けの一言（無ければ空）。</param>
        /// <param name="pageUrl">前に出ているタブの場所（ファーストパーティかの見当に使う）。</param>
        public static string Summarize(IList<WebHit> hits, string pageUrl, Func<string, string> who)
        {
            var text = new StringBuilder();
            var pageSite = Lookup.Site(HostOf(pageUrl));
            var real = hits.Where(h => HostOf(h.Url).Length > 0).ToList();
            text.Append("宛先（ホストごと。受け取った量の多い順。ページのサイト ").Append(pageSite.Length > 0 ? pageSite : "不明").Append(" と同じまとまりなら「同じサイト」、ほかは「よそ」）:\n");
            var hosts = real.GroupBy(h => HostOf(h.Url), StringComparer.OrdinalIgnoreCase)
                .Select(g => new { Host = g.Key, Hits = g.ToList(), Bytes = g.Sum(h => h.FromCache ? 0 : h.Size) })
                .OrderByDescending(g => g.Bytes).ThenByDescending(g => g.Hits.Count).ToList();
            var number = 0;
            foreach (var group in hosts)
            {
                number++;
                var line = new StringBuilder();
                line.Append(number).Append(". ").Append(group.Host);
                line.Append(Lookup.Site(group.Host) == pageSite && pageSite.Length > 0 ? "（同じサイト）" : "（よそ）");
                var addresses = group.Hits.Where(h => h.RemoteIp.Length > 0).Select(h => h.RemoteIp + ":" + h.RemotePort).Distinct().ToList();
                if (addresses.Count > 0)
                {
                    line.Append(" ").Append(string.Join("・", addresses.Take(4))).Append(addresses.Count > 4 ? " ほか " + (addresses.Count - 4) : string.Empty);
                    var named = addresses.Select(a => who(a.Substring(0, a.LastIndexOf(':')))).Where(w => w.Length > 0).Distinct().ToList();
                    if (named.Count > 0) line.Append("（").Append(string.Join("・", named.Take(2))).Append("）");
                }
                else if (group.Hits.All(h => h.FromCache)) line.Append(" 手元のキャッシュから");
                var protocols = group.Hits.Select(h => h.Protocol).Where(p => p.Length > 0).Distinct().ToList();
                if (protocols.Count > 0) line.Append(" ").Append(string.Join("・", protocols));
                line.Append(" ").Append(group.Hits.Count).Append(" 件 ").Append(Size(group.Bytes));
                var types = group.Hits.GroupBy(TypeName).OrderByDescending(g => g.Count()).Select(g => g.Key + " " + g.Count());
                line.Append("（").Append(string.Join("・", types)).Append("）");
                var failed = group.Hits.Count(h => h.Failed.Length > 0 || h.Status >= 400);
                if (failed > 0) line.Append(" 失敗 ").Append(failed);
                var frames = group.Hits.Where(h => h.Frame.Length > 0).Select(h => HostOf(h.Frame)).Where(h => h.Length > 0).Distinct().ToList();
                if (frames.Count > 0) line.Append(" iframe か Worker（").Append(string.Join("・", frames.Take(3))).Append("）の中から ").Append(group.Hits.Count(h => h.Frame.Length > 0)).Append(" 件");
                var cert = group.Hits.LastOrDefault(h => h.CertSubject.Length > 0);
                if (cert != null)
                    line.Append(" 証明書 ").Append(Wire.Outside(Wire.Clean(cert.CertSubject, 60))).Append(" 発行 ").Append(Wire.Outside(Wire.Clean(cert.CertIssuer, 50)))
                        .Append(cert.CertValidTo != default(DateTime) ? " 期限 " + cert.CertValidTo.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : string.Empty);
                text.Append(line).Append('\n');
            }

            var media = real.Where(IsMedia).ToList();
            if (media.Count > 0)
            {
                text.Append("\n動画・音声（").Append(media.Count).Append(" 件）:\n");
                foreach (var manifest in media.Where(IsManifest).GroupBy(h => Short(h.Url)).Take(10))
                {
                    var first = manifest.First();
                    var kind = PathOf(first.Url).EndsWith(".mpd", StringComparison.OrdinalIgnoreCase) || (first.Mime ?? string.Empty).Contains("dash") ? "DASH" : "HLS";
                    text.Append("マニフェスト（").Append(kind).Append("） ").Append(manifest.Key).Append(" ").Append(manifest.Count()).Append(" 回").Append(first.Frame.Length > 0 ? "（iframe " + HostOf(first.Frame) + " の中）" : string.Empty).Append('\n');
                }
                foreach (var group in media.Where(h => !IsManifest(h)).GroupBy(h => HostOf(h.Url)).OrderByDescending(g => g.Sum(h => h.Size)))
                {
                    var extensions = group.Select(h => System.IO.Path.GetExtension(PathOf(h.Url)).ToLowerInvariant()).Where(e => e.Length > 0 && e.Length <= 6).Distinct().Take(4).ToList();
                    var mimes = group.Select(h => h.Mime).Where(m => !string.IsNullOrEmpty(m)).Distinct().Take(3).ToList();
                    var ips = group.Where(h => h.RemoteIp.Length > 0).Select(h => h.RemoteIp).Distinct().ToList();
                    text.Append("中身 ").Append(group.Key).Append(" ").Append(group.Count()).Append(" 件 ").Append(Size(group.Sum(h => h.Size)));
                    if (extensions.Count > 0) text.Append(" ").Append(string.Join("・", extensions));
                    if (mimes.Count > 0) text.Append("（").Append(string.Join("・", mimes)).Append("）");
                    if (ips.Count > 0) text.Append(" IP ").Append(string.Join("・", ips.Take(3))).Append(ips.Count > 3 ? " ほか" : string.Empty);
                    if (group.Any(h => h.Status == 206)) text.Append(" 範囲を指して受け取り（206）");
                    text.Append(" ").Append(group.First().Seen.ToString("HH:mm:ss", CultureInfo.InvariantCulture)).Append("〜").Append(group.Last().Seen.ToString("HH:mm:ss", CultureInfo.InvariantCulture));
                    text.Append('\n');
                }
                text.Append("（blob: の場所の動画は、ここに出る細切れの通信を、ページのスクリプトがつないで再生しているもの）\n");
            }

            var sockets = real.Where(h => h.Type == "WebSocket").ToList();
            if (sockets.Count > 0)
            {
                text.Append("\nWebSocket（").Append(sockets.Count).Append("。行の頭は browser.ps1 -Net の通信の番号（-Net -Request n の n。-After には渡さない））:\n");
                foreach (var hit in sockets.Take(10)) text.Append(hit.Number).Append(" ").Append(Short(hit.Url)).Append(hit.Failed.Length > 0 ? " 失敗 " + Wire.Clean(hit.Failed, 80) : string.Empty).Append('\n');
            }

            var failures = real.Where(h => h.Failed.Length > 0 || h.Status >= 400).ToList();
            if (failures.Count > 0)
            {
                text.Append("\n失敗（").Append(failures.Count).Append(" 件。新しい 15 件。行の頭は browser.ps1 -Net の通信の番号（-Net -Request n の n。-After には渡さない））:\n");
                foreach (var hit in failures.Skip(Math.Max(0, failures.Count - 15)))
                    text.Append(hit.Number).Append(" ").Append(Short(hit.Url)).Append(" ").Append(hit.Failed.Length > 0 ? Wire.Clean(hit.Failed, 100) : hit.Status.ToString(CultureInfo.InvariantCulture)).Append('\n');
            }
            var hidden = hits.Count - real.Count;
            if (hidden > 0) text.Append("\n（data: と blob: の場所の ").Append(hidden).Append(" 件は、宛先が無いので数えていない）\n");
            return text.ToString();
        }
    }
}
