using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;

namespace Tsuzuri.Traffic
{
    /// <summary>
    /// 宛先の見分けの表を取りに行って手元に置く（2026-12-12。通信の解析）。どれも公開されている表で、送るのは表を取る GET だけ（こちらの情報は送らない）。
    /// ・MAC のメーカー: IEEE の MA-L（oui.csv。30 日ごとに取り直す）
    /// ・クラウド・CDN のアドレス: AWS・Google・Cloudflare（7 日ごと）
    /// 取れなかったときは前のファイルを使い、10 分は取り直さない（毎回待たせない）。並べて取りに行き、45 秒より長くは待たない。置き場所は %LOCALAPPDATA%\Tsuzuri\net（リポジトリには入れない）。
    /// </summary>
    public sealed class TrafficData
    {
        private readonly string _folder;
        private readonly object _gate = new object();
        private Lookup _lookup;
        private DateTime _loaded;
        private readonly Dictionary<string, DateTime> _failedAt = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        private readonly Dictionary<string, Task<Exception>> _pending = new Dictionary<string, Task<Exception>>(StringComparer.Ordinal);

        private sealed class Source
        {
            public string File;
            public string Url;
            public int Days;
            public string What;
        }

        private static readonly Source[] Sources =
        {
            new Source { File = "oui.csv", Url = "https://standards-oui.ieee.org/oui/oui.csv", Days = 30, What = "MAC のメーカー表（IEEE）" },
            new Source { File = "aws-ip-ranges.json", Url = "https://ip-ranges.amazonaws.com/ip-ranges.json", Days = 7, What = "AWS のアドレスの表" },
            new Source { File = "google-cloud.json", Url = "https://www.gstatic.com/ipranges/cloud.json", Days = 7, What = "Google Cloud のアドレスの表" },
            new Source { File = "google.json", Url = "https://www.gstatic.com/ipranges/goog.json", Days = 7, What = "Google のアドレスの表" },
            new Source { File = "cloudflare-v4.txt", Url = "https://www.cloudflare.com/ips-v4", Days = 7, What = "Cloudflare のアドレスの表" },
            new Source { File = "cloudflare-v6.txt", Url = "https://www.cloudflare.com/ips-v6", Days = 7, What = "Cloudflare のアドレスの表（IPv6）" },
        };

        public TrafficData(string folder)
        {
            _folder = folder;
        }

        public string Folder
        {
            get { return _folder; }
        }

        /// <summary>表を用意して引く物を返す（古ければ取り直す。取れなかったことは notes に）。重いので画面のスレッドで呼ばない。</summary>
        public Lookup Get(List<string> notes)
        {
            lock (_gate)
            {
                var changed = false;
                Directory.CreateDirectory(_folder);
                // 古い表は並べて取りに行き、全部で 45 秒まで待つ（1 つずつ待つと、外へ出られない網で 2 分を超えた。2026-12-12 の見直し）。
                // 待ちきれなかったものは裏で取り続け、次に使うときに入る（同じ表を二重に取りに行かない）
                var started = new List<KeyValuePair<Source, Task<Exception>>>();
                foreach (var source in Sources)
                {
                    var path = Path.Combine(_folder, source.File);
                    var fresh = File.Exists(path) && File.GetLastWriteTimeUtc(path) > DateTime.UtcNow.AddDays(-source.Days);
                    if (fresh) continue;
                    Task<Exception> running;
                    if (_pending.TryGetValue(source.File, out running))
                    {
                        started.Add(new KeyValuePair<Source, Task<Exception>>(source, running));
                        continue;
                    }
                    DateTime failed;
                    if (_failedAt.TryGetValue(source.File, out failed) && failed > DateTime.UtcNow.AddMinutes(-10))
                    {
                        if (!File.Exists(path)) notes.Add(source.What + "を取りに行けなかった（10 分ほど前に失敗した）ので、それによる見分けは出していない");
                        continue;
                    }
                    var target = source;
                    var task = Task.Run(() =>
                    {
                        try
                        {
                            SafeFile.WriteAllBytes(Path.Combine(_folder, target.File), Download(target.Url));
                            return (Exception)null;
                        }
                        catch (Exception ex)
                        {
                            return ex;
                        }
                    });
                    _pending[source.File] = task;
                    started.Add(new KeyValuePair<Source, Task<Exception>>(source, task));
                }
                if (started.Count > 0)
                {
                    try
                    {
                        Task.WaitAll(started.Select(p => (Task)p.Value).ToArray(), TimeSpan.FromSeconds(45));
                    }
                    catch (AggregateException)
                    {
                    }
                }
                foreach (var pair in started)
                {
                    var source = pair.Key;
                    var path = Path.Combine(_folder, source.File);
                    if (!pair.Value.IsCompleted)
                    {
                        notes.Add(source.What + "を取りに行けなかった（45 秒で済まなかった。裏で取り続けている）" + (File.Exists(path) ? "ので、前に取ったものを使った" : "ので、それによる見分けは出していない"));
                        continue;
                    }
                    _pending.Remove(source.File);
                    var error = pair.Value.Result;
                    if (error == null)
                    {
                        changed = true;
                        continue;
                    }
                    _failedAt[source.File] = DateTime.UtcNow;
                    notes.Add(source.What + "を取りに行けなかった（" + Wire.Clean(error.Message, 120) + "）" + (File.Exists(path) ? "ので、前に取ったものを使った" : "ので、それによる見分けは出していない"));
                }
                if (_lookup == null || changed || _loaded < DateTime.UtcNow.AddHours(-12))
                {
                    var lookup = new Lookup();
                    lookup.LoadVendors(Read("oui.csv"));
                    lookup.LoadGoogle(Read("google-cloud.json"), true);
                    lookup.LoadGoogle(Read("google.json"), false);
                    lookup.LoadAws(Read("aws-ip-ranges.json"));
                    lookup.LoadLines(Read("cloudflare-v4.txt"), "Cloudflare");
                    lookup.LoadLines(Read("cloudflare-v6.txt"), "Cloudflare");
                    _lookup = lookup;
                    _loaded = DateTime.UtcNow;
                }
                return _lookup;
            }
        }

        /// <summary>手元にある表だけで引く物を返す（取りに行かない。記録を止めたあとに使う）。前に読んだものがあればそれを、無ければ今あるファイルから。</summary>
        public Lookup OnHand(List<string> notes)
        {
            // _gate は取らない（Get が表を取りに行っている間、45 秒まで持っている。止めるのを待たせない）
            var known = _lookup;
            if (known != null) return known;
            var lookup = new Lookup();
            lookup.LoadVendors(Read("oui.csv"));
            lookup.LoadGoogle(Read("google-cloud.json"), true);
            lookup.LoadGoogle(Read("google.json"), false);
            lookup.LoadAws(Read("aws-ip-ranges.json"));
            lookup.LoadLines(Read("cloudflare-v4.txt"), "Cloudflare");
            lookup.LoadLines(Read("cloudflare-v6.txt"), "Cloudflare");
            return lookup;
        }

        private string Read(string file)
        {
            try
            {
                var path = Path.Combine(_folder, file);
                return File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : string.Empty;
            }
            catch (IOException)
            {
                return string.Empty;
            }
            catch (UnauthorizedAccessException)
            {
                return string.Empty;
            }
        }

        private static byte[] Download(string url)
        {
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.Timeout = 20000;
            request.ReadWriteTimeout = 20000;
            request.UserAgent = "Tsuzuri";
            request.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            using (var response = (HttpWebResponse)request.GetResponse())
            using (var stream = response.GetResponseStream())
            using (var memory = new MemoryStream())
            {
                var buffer = new byte[65536];
                int count;
                while (stream != null && (count = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    memory.Write(buffer, 0, count);
                    if (memory.Length > 64L * 1024 * 1024) throw new IOException("大きすぎる");
                }
                if (memory.Length == 0) throw new IOException("空だった");
                return memory.ToArray();
            }
        }
    }
}
