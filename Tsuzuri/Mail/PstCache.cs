using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Tsuzuri.Mail
{
    /// <summary>PST の写しの 1 通（一覧と探すのに使う見出しと、本文の文字）。</summary>
    public sealed class PstCacheEntry
    {
        public string Subject;
        public string From;
        public string To;
        public string Cc;
        public string MessageId;
        public DateTime? Date;
        public bool Read;
        public bool Flagged;
        public bool Attached;
        public long Size;
        /// <summary>本文の文字（探す・本文の頭に使う。HTML はタグを除いたもの）。写しを作るときに読めなかったら null（探すときに PST から読む）。</summary>
        public string Text;
    }

    /// <summary>PST の写し（フォルダの名前 → メール。並びは PST の中の並びで、番号（UID）はこの並びの 1 から）。</summary>
    public sealed class PstCacheData
    {
        /// <summary>作ったときの PST の番号の世代（PstMail.Validity）。</summary>
        public uint Validity;
        /// <summary>作ったときの PST の印（<see cref="PstCache.Identity"/>）。</summary>
        public string Identity;
        public readonly Dictionary<string, List<PstCacheEntry>> Folders = new Dictionary<string, List<PstCacheEntry>>(StringComparer.Ordinal);
    }

    /// <summary>
    /// PST の写しのファイル（2026-12-13。利用者の希望: 数万通の PST を探すのが遅いので、一度読んだものを写しておく）。
    /// PST は見るだけで Tsuzuri からは書かないので、ファイルが変わらない間は写しと食い違わない（Outlook が書き換えたら、大きさか更新日時が変わるので作り直す）。
    /// 中身はメールの文字の写しなので、縮めてから Windows の利用者ごとの暗号（DPAPI）で包む（ほかのユーザー・別の PC では読めない）。
    /// </summary>
    public static class PstCache
    {
        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("TSZPSTC1");
        /// <summary>写しの形の版。2: 読めなかった本文を空ではなく「無し」で持つ（2026-12-14。1 の写しは読めなかった本文も空で持っていたので、作り直す）。</summary>
        private const int FormatVersion = 2;
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Tsuzuri.Mail.PstCache");

        /// <summary>包む仕方（試験は Windows の暗号の代わりに替える）。</summary>
        public static Func<byte[], byte[]> Protect = data => ProtectedData.Protect(data, Entropy, DataProtectionScope.CurrentUser);
        /// <summary>解く仕方（解けなければ例外）。</summary>
        public static Func<byte[], byte[]> Unprotect = data => ProtectedData.Unprotect(data, Entropy, DataProtectionScope.CurrentUser);

        /// <summary>
        /// PST ファイルの印（大きさ・更新日時と、頭と終わりの 64KB から）。番号の世代（大きさと更新日時だけ）が偶然同じ別のファイルの写しを使わないように。読めなければ null。
        /// </summary>
        public static string Identity(string path)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists) return null;
                using (var sha = SHA256.Create())
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var head = Encoding.ASCII.GetBytes(info.Length + "|" + info.LastWriteTimeUtc.Ticks + "|");
                    sha.TransformBlock(head, 0, head.Length, null, 0);
                    var buffer = new byte[64 * 1024];
                    var read = stream.Read(buffer, 0, buffer.Length);
                    sha.TransformBlock(buffer, 0, read, null, 0);
                    if (stream.Length > buffer.Length)
                    {
                        stream.Seek(Math.Max(read, stream.Length - buffer.Length), SeekOrigin.Begin);
                        read = stream.Read(buffer, 0, buffer.Length);
                        sha.TransformBlock(buffer, 0, read, null, 0);
                    }
                    sha.TransformFinalBlock(new byte[0], 0, 0);
                    return BitConverter.ToString(sha.Hash).Replace("-", string.Empty);
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>写しをファイルに書く（縮めて包む。書きかけで壊さないよう SafeFile で置き換える）。</summary>
        public static void Save(string file, PstCacheData data)
        {
            byte[] plain;
            using (var buffer = new MemoryStream())
            {
                using (var zip = new GZipStream(buffer, CompressionLevel.Fastest, true))
                using (var writer = new BinaryWriter(zip, Encoding.UTF8))
                {
                    writer.Write(FormatVersion);
                    writer.Write(data.Validity);
                    writer.Write(data.Identity ?? string.Empty);
                    writer.Write(data.Folders.Count);
                    foreach (var folder in data.Folders)
                    {
                        writer.Write(folder.Key);
                        writer.Write(folder.Value.Count);
                        foreach (var entry in folder.Value)
                        {
                            Text(writer, entry.Subject);
                            Text(writer, entry.From);
                            Text(writer, entry.To);
                            Text(writer, entry.Cc);
                            Text(writer, entry.MessageId);
                            writer.Write(entry.Date.HasValue ? entry.Date.Value.ToUniversalTime().Ticks : -1L);
                            writer.Write((byte)((entry.Read ? 1 : 0) | (entry.Flagged ? 2 : 0) | (entry.Attached ? 4 : 0)));
                            writer.Write(entry.Size);
                            Text(writer, entry.Text);
                        }
                    }
                }
                plain = buffer.ToArray();
            }
            var sealedBytes = Protect(plain);
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            SafeFile.Write(file, stream =>
            {
                stream.Write(Magic, 0, Magic.Length);
                stream.Write(sealedBytes, 0, sealedBytes.Length);
            });
        }

        /// <summary>写しを読む（無い・壊れている・解けない（別のユーザー・別の PC）なら null）。</summary>
        public static PstCacheData Load(string file)
        {
            try
            {
                if (!File.Exists(file)) return null;
                var bytes = File.ReadAllBytes(file);
                if (bytes.Length < Magic.Length) return null;
                for (var i = 0; i < Magic.Length; i++)
                    if (bytes[i] != Magic[i]) return null;
                var sealedBytes = new byte[bytes.Length - Magic.Length];
                Buffer.BlockCopy(bytes, Magic.Length, sealedBytes, 0, sealedBytes.Length);
                var plain = Unprotect(sealedBytes);
                using (var zip = new GZipStream(new MemoryStream(plain), CompressionMode.Decompress))
                using (var reader = new BinaryReader(zip, Encoding.UTF8))
                {
                    if (reader.ReadInt32() != FormatVersion) return null;
                    var data = new PstCacheData { Validity = reader.ReadUInt32(), Identity = reader.ReadString() };
                    var folders = reader.ReadInt32();
                    for (var f = 0; f < folders; f++)
                    {
                        var name = reader.ReadString();
                        var count = reader.ReadInt32();
                        var list = new List<PstCacheEntry>(count);
                        for (var i = 0; i < count; i++)
                        {
                            var entry = new PstCacheEntry
                            {
                                Subject = Text(reader),
                                From = Text(reader),
                                To = Text(reader),
                                Cc = Text(reader),
                                MessageId = Text(reader),
                            };
                            var ticks = reader.ReadInt64();
                            entry.Date = ticks < 0 ? (DateTime?)null : new DateTime(ticks, DateTimeKind.Utc);
                            var flags = reader.ReadByte();
                            entry.Read = (flags & 1) != 0;
                            entry.Flagged = (flags & 2) != 0;
                            entry.Attached = (flags & 4) != 0;
                            entry.Size = reader.ReadInt64();
                            entry.Text = Text(reader);
                            list.Add(entry);
                        }
                        data.Folders[name] = list;
                    }
                    return data;
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static void Text(BinaryWriter writer, string text)
        {
            writer.Write(text != null);
            if (text != null) writer.Write(text);
        }

        private static string Text(BinaryReader reader)
        {
            return reader.ReadBoolean() ? reader.ReadString() : null;
        }
    }
}
