using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Tsuzuri.Office
{
    /// <summary>
    /// 古い形の Excel のファイル（.xls。Excel 97〜2003 の BIFF8 と、Excel 5.0/95 の BIFF5）を読んで、Excel ビューワーが描ける形（XlsxBook）にする
    /// （2026-12-17。利用者の希望: .xls も Tsuzuri で開く）。読むだけ。書く口は無い。
    /// ・入れ物は OLE の複合ファイル（セクタの鎖）。その中の「Workbook」（BIFF5 は「Book」）の流れに、記録（番号・長さ・中身）が並ぶ
    /// ・読むもの: シートの名前・セルの見えている字（式は、Excel が最後に計算して入れた値）・書式（太字・色・塗り・寄せ・罫線・表示の形）・結合・列の幅・行の高さ・枠線の有無
    /// ・読まないもの: 式の字（数式バーには値が出る）・図形・画像・グラフ・条件付き書式・マクロ・暗号の掛かったファイル（パスワード付き・ブックの保護で暗号になったもの）
    /// ファイルは外から届くので、どの長さ・番号も確かめてから読む。崩れていても XlsxProblem のほかは投げない。
    /// 画面にも Windows にも頼らない（tools/xlsx-check で、別の部品（NPOI）に書かせた xls と、崩した xls を読ませて確かめる）。
    /// </summary>
    internal static class XlsFile
    {
        /// <summary>OLE の複合ファイルの頭か（.xls と、パスワードの付いた .xlsx）。</summary>
        public static bool IsCompound(byte[] bytes)
        {
            return bytes != null && bytes.Length >= 8 && bytes[0] == 0xD0 && bytes[1] == 0xCF && bytes[2] == 0x11 && bytes[3] == 0xE0
                   && bytes[4] == 0xA1 && bytes[5] == 0xB1 && bytes[6] == 0x1A && bytes[7] == 0xE1;
        }

        /// <summary>ファイルの中身から読む。読めなければ XlsxProblem。</summary>
        public static XlsxBook Open(byte[] bytes)
        {
            try
            {
                bool encryptedPackage;
                var stream = WorkbookStream(bytes, out encryptedPackage);
                if (stream == null)
                {
                    if (encryptedPackage) throw new XlsxProblem("パスワードの付いたファイルです。Excel で開いてください");
                    throw new XlsxProblem("Excel のファイル（.xls）の形ではありません（ブックがありません）。Excel で開いてください");
                }
                return ReadBook(stream);
            }
            catch (XlsxProblem)
            {
                throw;
            }
            catch (OutOfMemoryException)
            {
                throw new XlsxProblem("ファイルが大きすぎて読めませんでした。Excel で開いてください");
            }
            catch (Exception ex)
            {
                // 長さは確かめてから読んでいるが、崩れたファイルで思わぬ所に当たっても、画面を落とさない
                throw new XlsxProblem("ファイルの中身を読めませんでした（" + ex.GetType().Name + "）。Excel で開いてください");
            }
        }

        // ---------------------------------------------------------------
        // 入れ物（OLE の複合ファイル）
        // ---------------------------------------------------------------

        private const uint EndOfChain = 0xFFFFFFFE;
        private const uint FreeSector = 0xFFFFFFFF;

        private static ushort U16(byte[] data, int at)
        {
            return (ushort)(data[at] | data[at + 1] << 8);
        }

        private static uint U32(byte[] data, int at)
        {
            return (uint)(data[at] | data[at + 1] << 8 | data[at + 2] << 16 | data[at + 3] << 24);
        }

        /// <summary>「Workbook」（無ければ「Book」）の流れの中身。無ければ null（encryptedPackage は、パスワードの付いた xlsx の流れがあったか）。</summary>
        private static byte[] WorkbookStream(byte[] file, out bool encryptedPackage)
        {
            encryptedPackage = false;
            if (!IsCompound(file) || file.Length < 512) return null;
            var sectorShift = U16(file, 0x1E);
            var miniShift = U16(file, 0x20);
            if ((sectorShift != 9 && sectorShift != 12) || miniShift != 6) return null;
            var sectorSize = 1 << sectorShift;
            var sectors = (file.Length - sectorSize) / sectorSize;   // 頭の 1 つ（見出し）を除いた、まるごと入っているセクタの数
            if (sectors <= 0) return null;
            var firstDirectory = U32(file, 0x30);
            var miniCutoff = U32(file, 0x38);
            var firstMiniFat = U32(file, 0x3C);
            var firstDifat = U32(file, 0x44);

            // セクタの場所（頭の見出しの分だけ後ろ）。ファイルの外なら -1
            Func<uint, int> place = sector => sector < (uint)sectors ? (int)((sector + 1) * (long)sectorSize) : -1;

            // FAT のセクタの番号の並び（見出しの 109 個と、その続きのセクタ）
            var fatSectors = new List<uint>();
            for (var i = 0; i < 109; i++)
            {
                var sector = U32(file, 0x4C + i * 4);
                if (sector < (uint)sectors) fatSectors.Add(sector);
            }
            var perSector = sectorSize / 4;
            var next = firstDifat;
            for (var guard = 0; guard < sectors && next < (uint)sectors; guard++)
            {
                var at = place(next);
                for (var i = 0; i < perSector - 1; i++)
                {
                    var sector = U32(file, at + i * 4);
                    if (sector < (uint)sectors) fatSectors.Add(sector);
                }
                next = U32(file, at + (perSector - 1) * 4);
            }
            if (fatSectors.Count > sectors) return null;

            var fat = new uint[fatSectors.Count * perSector];
            for (var i = 0; i < fatSectors.Count; i++)
            {
                var at = place(fatSectors[i]);
                for (var k = 0; k < perSector; k++) fat[i * perSector + k] = U32(file, at + k * 4);
            }

            // 鎖をたどって中身を集める（輪になっていても、セクタの数より多くはたどらない）。size が負なら鎖の終わりまで
            Func<uint, long, byte[]> chain = (from, wanted) =>
            {
                var parts = new List<int>();
                var sector = from;
                while (sector < (uint)sectors && sector < (uint)fat.Length && parts.Count <= sectors)
                {
                    parts.Add(place(sector));
                    if (wanted >= 0 && (long)parts.Count * sectorSize >= wanted) break;
                    sector = fat[sector];
                }
                var total = (long)parts.Count * sectorSize;
                var length = wanted >= 0 ? Math.Min(wanted, total) : total;
                if (length > int.MaxValue) return null;
                var made = new byte[length];
                for (var i = 0; i < parts.Count; i++)
                {
                    var take = (int)Math.Min(sectorSize, length - (long)i * sectorSize);
                    if (take <= 0) break;
                    Buffer.BlockCopy(file, parts[i], made, i * sectorSize, take);
                }
                return made;
            };

            var directory = chain(firstDirectory, -1);
            if (directory == null || directory.Length < 128) return null;
            // 根（初めの 1 つ）が、小さな流れの置き場を持つ
            var rootStart = U32(directory, 0x74);
            var rootSize = U32(directory, 0x78);
            byte[] mini = null, miniFatBytes = null;

            uint start8 = FreeSector, size8 = 0, start5 = FreeSector, size5 = 0;
            for (var at = 0; at + 128 <= directory.Length; at += 128)
            {
                var type = directory[at + 0x42];
                if (type != 2) continue;   // 流れだけ
                var nameBytes = Math.Min((int)U16(directory, at + 0x40), 64);
                if (nameBytes < 2) continue;
                var name = Encoding.Unicode.GetString(directory, at, nameBytes - 2);
                if (string.Equals(name, "Workbook", StringComparison.OrdinalIgnoreCase) && start8 == FreeSector)
                {
                    start8 = U32(directory, at + 0x74);
                    size8 = U32(directory, at + 0x78);
                }
                else if (string.Equals(name, "Book", StringComparison.OrdinalIgnoreCase) && start5 == FreeSector)
                {
                    start5 = U32(directory, at + 0x74);
                    size5 = U32(directory, at + 0x78);
                }
                else if (name == "EncryptedPackage") encryptedPackage = true;
            }
            var start = start8 != FreeSector ? start8 : start5;
            var size = start8 != FreeSector ? size8 : size5;
            if (start == FreeSector) return null;
            if (size > (uint)file.Length) return null;   // ファイルより大きな流れは無い
            if (size >= miniCutoff) return chain(start, size);

            // 小さな流れ: 根の流れの中の 64 バイトの区切りを、別の表（miniFAT）の鎖でたどる
            mini = chain(rootStart, rootSize > (uint)file.Length ? -1L : rootSize);
            miniFatBytes = chain(firstMiniFat, -1);
            if (mini == null || miniFatBytes == null) return null;
            var miniCount = mini.Length / 64;
            var result = new byte[size];
            var filled = 0;
            var current = start;
            for (var guard = 0; guard <= miniCount && filled < result.Length; guard++)
            {
                if (current >= (uint)miniCount || (long)current * 4 + 4 > miniFatBytes.Length) break;
                var take = Math.Min(64, result.Length - filled);
                Buffer.BlockCopy(mini, (int)current * 64, result, filled, take);
                filled += take;
                current = U32(miniFatBytes, (int)current * 4);
            }
            if (filled < result.Length) Array.Resize(ref result, filled);
            return result;
        }

        // ---------------------------------------------------------------
        // ブック（記録の並び）
        // ---------------------------------------------------------------

        private const int RecBof = 0x0809, RecEof = 0x000A, RecFilePass = 0x002F, RecCodePage = 0x0042, RecDateMode = 0x0022, RecFont = 0x0031, RecFont2 = 0x0231,
                          RecFormat = 0x041E, RecXf = 0x00E0, RecPalette = 0x0092, RecBoundSheet = 0x0085, RecSst = 0x00FC, RecContinue = 0x003C,
                          RecRow = 0x0208, RecColInfo = 0x007D, RecDefColWidth = 0x0055, RecDefRowHeight = 0x0225, RecWindow2 = 0x023E, RecMerged = 0x00E5,
                          RecLabelSst = 0x00FD, RecLabel = 0x0204, RecRString = 0x00D6, RecNumber = 0x0203, RecRk = 0x027E, RecMulRk = 0x00BD,
                          RecBlank = 0x0201, RecMulBlank = 0x00BE, RecBoolErr = 0x0205, RecFormula = 0x0006, RecFormula4 = 0x0406, RecString = 0x0207;

        private sealed class Font
        {
            public string Name = string.Empty;
            public double Size = 11;
            public bool Bold, Italic, Underline, Strike;
            public int Color = 0x7FFF;
        }

        private sealed class SheetEntry
        {
            public int Offset;
            public string Name;
            public bool Hidden;
        }

        private sealed class Cell
        {
            public int Column, Style;
            public string Text;
            public bool Numeric;
        }

        private static XlsxBook ReadBook(byte[] data)
        {
            var book = new XlsxBook();
            var fonts = new List<Font>();
            var formats = new Dictionary<int, string>();
            var xfs = new List<byte[]>();
            var entries = new List<SheetEntry>();
            var palette = (string[])XlsxFile.Indexed.Clone();
            var biff8 = true;
            var codePage = 1252;
            var first = true;

            var at = 0;
            while (at + 4 <= data.Length)
            {
                var id = U16(data, at);
                var size = U16(data, at + 2);
                var body = at + 4;
                if (body + size > data.Length) break;
                if (first)
                {
                    if (id != RecBof || size < 4) throw new XlsxProblem("Excel のファイル（.xls）の形ではありません。Excel で開いてください");
                    var version = U16(data, body);
                    if (version != 0x0600 && version != 0x0500) throw new XlsxProblem("古すぎる形の Excel のファイルです。Excel で開いてください");
                    biff8 = version == 0x0600;
                    first = false;
                }
                else if (id == RecEof) break;
                else if (id == RecFilePass) throw new XlsxProblem("暗号の掛かったファイルです（パスワード付きか、ブックの保護付き）。Excel で開いてください");
                else if (id == RecCodePage && size >= 2) codePage = U16(data, body);
                else if (id == RecDateMode && size >= 2) book.Date1904 = U16(data, body) == 1;
                else if ((id == RecFont || id == RecFont2) && size >= 15) fonts.Add(ReadFont(data, body, size, biff8, codePage));
                else if (id == RecFormat && size >= 3)
                {
                    var pos = body + 2;
                    var code = biff8 ? ReadString(data, ref pos, body + size, 2, codePage) : ReadBytes(data, ref pos, body + size, 1, codePage);
                    if (code != null) formats[U16(data, body)] = code;
                }
                else if (id == RecXf && size >= (biff8 ? 20 : 16) && xfs.Count < 65536)
                {
                    var xf = new byte[size];
                    Buffer.BlockCopy(data, body, xf, 0, size);
                    xfs.Add(xf);
                }
                else if (id == RecPalette && size >= 2)
                {
                    var count = Math.Min((int)U16(data, body), (size - 2) / 4);
                    for (var i = 0; i < count && 8 + i < palette.Length; i++)
                        palette[8 + i] = data[body + 2 + i * 4].ToString("X2") + data[body + 3 + i * 4].ToString("X2") + data[body + 4 + i * 4].ToString("X2");
                }
                else if (id == RecBoundSheet && size >= 7)
                {
                    // 種類 0 がワークシート（グラフだけのシート・マクロのシートは飛ばす。セルが無い）
                    if (data[body + 5] == 0 && entries.Count < 10000)
                    {
                        var pos = body + 6;
                        var name = biff8 ? ReadString(data, ref pos, body + size, 1, codePage) : ReadBytes(data, ref pos, body + size, 1, codePage);
                        entries.Add(new SheetEntry { Offset = (int)Math.Min(U32(data, body), int.MaxValue), Name = name ?? string.Empty, Hidden = (data[body + 4] & 3) != 0 });
                    }
                }
                else if (id == RecSst && size >= 8)
                {
                    // 続き（CONTINUE）をまとめて読む
                    var segments = new List<int[]> { new[] { body, body + size } };
                    var follow = body + size;
                    while (follow + 4 <= data.Length && U16(data, follow) == RecContinue && follow + 4 + U16(data, follow + 2) <= data.Length)
                    {
                        segments.Add(new[] { follow + 4, follow + 4 + U16(data, follow + 2) });
                        follow += 4 + U16(data, follow + 2);
                    }
                    ReadShared(data, segments, book.Strings);
                    at = follow;
                    continue;
                }
                at = body + size;
            }
            if (first) throw new XlsxProblem("Excel のファイル（.xls）の形ではありません。Excel で開いてください");
            if (entries.Count == 0) throw new XlsxProblem("シートがありません");

            // 列の幅は、標準の字（初めのフォント）の数字の幅で決まる（xlsx と同じ決め方）
            if (fonts.Count > 0) book.DigitWidth = XlsxFile.DigitWidthOf(fonts[0].Name, fonts[0].Size);
            foreach (var xf in xfs) book.Styles.Add(MakeStyle(xf, biff8, fonts, formats, palette));

            foreach (var entry in entries)
            {
                var sheet = new XlsxSheet { Name = entry.Name, Hidden = entry.Hidden };
                ReadSheet(data, entry.Offset, book, sheet, biff8, codePage);
                book.Sheets.Add(sheet);
                book.SheetParts.Add(null);
                book.Loaded.Add(true);
            }
            return book;
        }

        private static Font ReadFont(byte[] data, int body, int size, bool biff8, int codePage)
        {
            var font = new Font { Size = Math.Max(1, Math.Min(409, U16(data, body) / 20.0)) };
            var flags = U16(data, body + 2);
            font.Italic = (flags & 0x02) != 0;
            font.Strike = (flags & 0x08) != 0;
            font.Color = U16(data, body + 4);
            font.Bold = U16(data, body + 6) >= 600;
            font.Underline = data[body + 10] != 0;
            var pos = body + 14;
            font.Name = (biff8 ? ReadString(data, ref pos, body + size, 1, codePage) : ReadBytes(data, ref pos, body + size, 1, codePage)) ?? string.Empty;
            return font;
        }

        /// <summary>色の番号から「#RRGGBB」。決めていない（自動）なら null。</summary>
        private static string Color(int index, string[] palette)
        {
            if (index >= 0 && index < palette.Length) return "#" + palette[index];
            return null;   // 64（窓の字の色）・65（窓の地の色）・0x7FFF（自動）
        }

        private static XlsxStyle MakeStyle(byte[] xf, bool biff8, List<Font> fonts, Dictionary<int, string> formats, string[] palette)
        {
            var style = new XlsxStyle();
            // フォントの番号は 4 が欠番（0〜3 の次は 5）
            var fontIndex = (int)U16(xf, 0);
            if (fontIndex > 4) fontIndex--;
            if (fontIndex >= 0 && fontIndex < fonts.Count)
            {
                var font = fonts[fontIndex];
                style.Bold = font.Bold;
                style.Italic = font.Italic;
                style.Underline = font.Underline;
                style.Strike = font.Strike;
                style.Size = font.Size;
                style.Color = Color(font.Color, palette);
            }
            style.NumFmt = U16(xf, 2);
            string code;
            style.Format = formats.TryGetValue(style.NumFmt, out code) ? code : XlsxFormat.BuiltIn(style.NumFmt);

            var align = xf[6];
            switch (align & 7)
            {
                case 1: style.Align = 'l'; break;
                case 2: case 6: style.Align = 'c'; break;
                case 3: style.Align = 'r'; break;
            }
            style.Wrap = (align & 0x08) != 0;
            switch ((align >> 4) & 7)
            {
                case 0: style.VAlign = 't'; break;
                case 1: style.VAlign = 'c'; break;
                default: style.VAlign = 'b'; break;
            }

            // 罫線（左・上・右・下）の種類と色、塗りの模様と色
            int[] kinds, colors;
            int pattern, fore;
            if (biff8)
            {
                var border1 = U32(xf, 10);
                var border2 = U32(xf, 14);
                kinds = new[] { (int)(border1 & 15), (int)(border1 >> 8 & 15), (int)(border1 >> 4 & 15), (int)(border1 >> 12 & 15) };
                colors = new[] { (int)(border1 >> 16 & 127), (int)(border2 & 127), (int)(border1 >> 23 & 127), (int)(border2 >> 7 & 127) };
                pattern = (int)(border2 >> 26 & 63);
                fore = U16(xf, 18) & 127;
            }
            else
            {
                var fill = U16(xf, 8);
                var bottom = U16(xf, 10);
                var sides = U16(xf, 12);
                var sideColors = U16(xf, 14);
                kinds = new[] { sides >> 3 & 7, sides & 7, sides >> 6 & 7, bottom >> 6 & 7 };
                colors = new[] { sideColors & 127, sides >> 9 & 127, sideColors >> 7 & 127, bottom >> 9 & 127 };
                pattern = bottom & 63;
                fore = fill & 127;
            }
            for (var i = 0; i < 4; i++)
            {
                if (kinds[i] == 0) continue;
                style.Border[i] = Color(colors[i], palette) ?? "#000000";
                // 中くらい・太い・二重と、その破線
                style.Thick[i] = kinds[i] == 2 || kinds[i] == 5 || kinds[i] == 6 || kinds[i] == 8 || kinds[i] == 10 || kinds[i] == 12;
            }
            // 塗りは、べた塗りだけ（模様は描かない）
            if (pattern == 1) style.Fill = Color(fore, palette);
            return style;
        }

        // ---------------------------------------------------------------
        // 文字
        // ---------------------------------------------------------------

        private static Encoding CodePageOf(int codePage)
        {
            // 1200 は UTF-16、32769 は Windows の西欧（1252）、32768 は Mac
            if (codePage == 32769) codePage = 1252;
            else if (codePage == 32768) codePage = 10000;
            try
            {
                return Encoding.GetEncoding(codePage);
            }
            catch (Exception)
            {
                return Encoding.GetEncoding(1252);
            }
        }

        /// <summary>BIFF5 の字（長さ（lengthBytes バイト）・その数のバイト。コードページで読む）。読めなければ null。</summary>
        private static string ReadBytes(byte[] data, ref int pos, int end, int lengthBytes, int codePage)
        {
            if (pos + lengthBytes > end) return null;
            int count = lengthBytes == 1 ? data[pos] : U16(data, pos);
            pos += lengthBytes;
            count = Math.Min(count, end - pos);
            var text = CodePageOf(codePage).GetString(data, pos, count);
            pos += count;
            return text;
        }

        /// <summary>BIFF8 の字（長さ（lengthBytes バイト）・印・字。飾りとふりがなは飛ばす）。読めなければ null。記録の終わりを越える分は切る。</summary>
        private static string ReadString(byte[] data, ref int pos, int end, int lengthBytes, int codePage)
        {
            if (pos + lengthBytes + 1 > end) return null;
            int count = lengthBytes == 1 ? data[pos] : U16(data, pos);
            pos += lengthBytes;
            var flags = data[pos++];
            var wide = (flags & 0x01) != 0;
            var runs = 0;
            long extra = 0;
            if ((flags & 0x08) != 0)
            {
                if (pos + 2 > end) return null;
                runs = U16(data, pos);
                pos += 2;
            }
            if ((flags & 0x04) != 0)
            {
                if (pos + 4 > end) return null;
                extra = U32(data, pos);
                pos += 4;
            }
            count = Math.Min(count, (end - pos) / (wide ? 2 : 1));
            var text = Chars(data, pos, count, wide);
            pos += count * (wide ? 2 : 1);
            pos = (int)Math.Min(end, pos + runs * 4L + extra);
            return text;
        }

        private static string Chars(byte[] data, int pos, int count, bool wide)
        {
            if (wide) return Encoding.Unicode.GetString(data, pos, count * 2);
            // 1 バイトの字は、UTF-16 の上のバイトが 0 のもの（コードページの字ではない）
            var made = new char[count];
            for (var i = 0; i < count; i++) made[i] = (char)data[pos + i];
            return new string(made);
        }

        /// <summary>
        /// 共有の文字の表（SST と、その続きの CONTINUE）。字が記録の境をまたぐと、続きの頭に 1 バイトの印（幅）が付き直す。
        /// 飾り・ふりがなは、印なしで境をまたぐ。
        /// </summary>
        private static void ReadShared(byte[] data, List<int[]> segments, List<string> strings)
        {
            var segment = 0;
            var pos = segments[0][0] + 8;
            var unique = U32(data, segments[0][0] + 4);

            // 境をまたいで n バイト読む（足りなければ false）
            var buffer = new byte[4];
            Func<int, bool> take = n =>
            {
                for (var i = 0; i < n; i++)
                {
                    while (segment < segments.Count && pos >= segments[segment][1])
                    {
                        segment++;
                        if (segment < segments.Count) pos = segments[segment][0];
                    }
                    if (segment >= segments.Count) return false;
                    buffer[i] = data[pos++];
                }
                return true;
            };
            Func<long, bool> skip = n =>
            {
                while (n > 0)
                {
                    while (segment < segments.Count && pos >= segments[segment][1])
                    {
                        segment++;
                        if (segment < segments.Count) pos = segments[segment][0];
                    }
                    if (segment >= segments.Count) return false;
                    var step = (int)Math.Min(n, segments[segment][1] - pos);
                    pos += step;
                    n -= step;
                }
                return true;
            };

            var text = new StringBuilder();
            for (uint index = 0; index < unique && strings.Count < XlsxFile.MaxCells; index++)
            {
                if (!take(3)) break;
                var count = buffer[0] | buffer[1] << 8;
                var flags = buffer[2];
                var wide = (flags & 0x01) != 0;
                var runs = 0;
                long extra = 0;
                if ((flags & 0x08) != 0)
                {
                    if (!take(2)) break;
                    runs = buffer[0] | buffer[1] << 8;
                }
                if ((flags & 0x04) != 0)
                {
                    if (!take(4)) break;
                    extra = (uint)(buffer[0] | buffer[1] << 8 | buffer[2] << 16 | buffer[3] << 24);
                }
                text.Length = 0;
                var left = count;
                var broken = false;
                while (left > 0)
                {
                    if (segment >= segments.Count)
                    {
                        broken = true;
                        break;
                    }
                    var available = (segments[segment][1] - pos) / (wide ? 2 : 1);
                    if (available <= 0)
                    {
                        // 続きの記録へ。頭の 1 バイトが、続きの字の幅
                        segment++;
                        if (segment >= segments.Count || segments[segment][0] >= segments[segment][1])
                        {
                            broken = true;
                            break;
                        }
                        pos = segments[segment][0];
                        wide = (data[pos++] & 0x01) != 0;
                        continue;
                    }
                    var step = Math.Min(left, available);
                    text.Append(Chars(data, pos, step, wide));
                    pos += step * (wide ? 2 : 1);
                    left -= step;
                }
                strings.Add(text.ToString());
                if (broken || !skip(runs * 4L + extra)) break;
            }
        }

        // ---------------------------------------------------------------
        // シート
        // ---------------------------------------------------------------

        private static readonly Dictionary<int, string> Errors = new Dictionary<int, string>
        {
            { 0x00, "#NULL!" }, { 0x07, "#DIV/0!" }, { 0x0F, "#VALUE!" }, { 0x17, "#REF!" }, { 0x1D, "#NAME?" }, { 0x24, "#NUM!" }, { 0x2A, "#N/A" },
        };

        private static double Rk(uint rk)
        {
            double value;
            if ((rk & 2) != 0) value = (int)rk >> 2;
            else value = BitConverter.Int64BitsToDouble((long)(rk & 0xFFFFFFFC) << 32);
            return (rk & 1) != 0 ? value / 100 : value;
        }

        private static void ReadSheet(byte[] data, int offset, XlsxBook book, XlsxSheet sheet, bool biff8, int codePage)
        {
            sheet.DefaultWidth = Math.Round(8 * book.DigitWidth + 5 + (book.DigitWidth >= 8 ? 3 : 0));
            if (offset < 0 || offset > data.Length - 4 || U16(data, offset) != RecBof) return;   // 場所が合わないシートは空で見せる

            var rows = new Dictionary<int, List<Cell>>();
            long cells = 0;
            var depth = 0;
            const int maxColumns = 256;   // .xls の列は 256 まで
            Cell pending = null;   // 式の答えが文字のとき、次の STRING の記録に字が入る

            Action<int, int, int, string, bool> put = (row, column, style, text, numeric) =>
            {
                pending = null;
                if (column >= maxColumns) return;
                if (text.Length == 0 && style == 0) return;
                if (++cells > XlsxFile.MaxCells) throw new XlsxProblem("シート「" + sheet.Name + "」のセルが多すぎます（" + XlsxFile.MaxCells.ToString("N0", CultureInfo.InvariantCulture) + " 個より多い）。Excel で開いてください");
                List<Cell> list;
                if (!rows.TryGetValue(row, out list)) rows[row] = list = new List<Cell>();
                list.Add(new Cell { Column = column, Style = style, Text = text, Numeric = numeric });
            };
            Func<double, int, string> show = (value, style) => XlsxFormat.Show(value, book.StyleOf(style).Format, book.Date1904);

            var at = offset;
            while (at + 4 <= data.Length)
            {
                var id = U16(data, at);
                var size = U16(data, at + 2);
                var body = at + 4;
                if (body + size > data.Length) break;
                at = body + size;

                // シートの中に埋め込まれたグラフは、入れ子の BOF〜EOF。中は読まない
                if (id == RecBof)
                {
                    depth++;
                    continue;
                }
                if (id == RecEof)
                {
                    if (--depth <= 0) break;
                    continue;
                }
                if (depth != 1) continue;

                switch (id)
                {
                    case RecDefColWidth:
                        if (size >= 2) sheet.DefaultWidth = Math.Round(Math.Min((int)U16(data, body), 255) * book.DigitWidth + 5 + (book.DigitWidth >= 8 ? 3 : 0));
                        break;
                    case RecDefRowHeight:
                        if (size >= 4) sheet.DefaultHeight = Math.Max(1, Math.Round(U16(data, body + 2) / 20.0 * 96 / 72));
                        break;
                    case RecWindow2:
                        if (size >= 2) sheet.GridLines = (U16(data, body) & 0x0002) != 0;
                        break;
                    case RecColInfo:
                        if (size >= 10)
                        {
                            var firstColumn = (int)U16(data, body);
                            var lastColumn = Math.Min((int)U16(data, body + 2), maxColumns - 1);
                            var hidden = (U16(data, body + 8) & 1) != 0;
                            var width = hidden ? 0 : Math.Round(Math.Min(U16(data, body + 4) / 256.0, 255) * book.DigitWidth);
                            for (var column = firstColumn; column <= lastColumn; column++) sheet.Widths[column] = width;
                        }
                        break;
                    case RecRow:
                        if (size >= 16)
                        {
                            var height = U16(data, body + 6);
                            var flags = U32(data, body + 12);
                            if ((flags & 0x20) != 0) sheet.Heights[U16(data, body)] = 0;   // 隠した行
                            else if ((height & 0x8000) == 0) sheet.Heights[U16(data, body)] = Math.Max(0, Math.Round((height & 0x7FFF) / 20.0 * 96 / 72));
                        }
                        break;
                    case RecMerged:
                        if (size >= 2)
                        {
                            var count = Math.Min((int)U16(data, body), (size - 2) / 8);
                            for (var i = 0; i < count && sheet.Merges.Count < 100000; i++)
                            {
                                var p = body + 2 + i * 8;
                                int row = U16(data, p), lastRow = U16(data, p + 2), column = U16(data, p + 4), lastColumn = Math.Min((int)U16(data, p + 6), maxColumns - 1);
                                if (lastRow < row || lastColumn < column) continue;
                                sheet.Merges.Add(new XlsxMerge { Row = row, Column = column, LastRow = lastRow, LastColumn = lastColumn });
                                sheet.Rows = Math.Max(sheet.Rows, Math.Min(lastRow + 1, row + 10000));
                                sheet.Columns = Math.Max(sheet.Columns, Math.Min(lastColumn + 1, column + 1000));
                            }
                        }
                        break;
                    case RecLabelSst:
                        if (size >= 10)
                        {
                            var index = U32(data, body + 6);
                            put(U16(data, body), U16(data, body + 2), U16(data, body + 4), index < (uint)book.Strings.Count ? book.Strings[(int)index] : string.Empty, false);
                        }
                        break;
                    case RecLabel:
                    case RecRString:
                        if (size >= 8)
                        {
                            var pos = body + 6;
                            var text = biff8 ? ReadString(data, ref pos, body + size, 2, codePage) : ReadBytes(data, ref pos, body + size, 2, codePage);
                            put(U16(data, body), U16(data, body + 2), U16(data, body + 4), text ?? string.Empty, false);
                        }
                        break;
                    case RecNumber:
                        if (size >= 14)
                        {
                            var style = (int)U16(data, body + 4);
                            put(U16(data, body), U16(data, body + 2), style, show(BitConverter.ToDouble(data, body + 6), style), true);
                        }
                        break;
                    case RecRk:
                        if (size >= 10)
                        {
                            var style = (int)U16(data, body + 4);
                            put(U16(data, body), U16(data, body + 2), style, show(Rk(U32(data, body + 6)), style), true);
                        }
                        break;
                    case RecMulRk:
                        if (size >= 6)
                        {
                            var row = (int)U16(data, body);
                            var column = (int)U16(data, body + 2);
                            for (var p = body + 4; p + 6 <= body + size - 2; p += 6, column++)
                            {
                                var style = (int)U16(data, p);
                                put(row, column, style, show(Rk(U32(data, p + 2)), style), true);
                            }
                        }
                        break;
                    case RecBlank:
                        if (size >= 6) put(U16(data, body), U16(data, body + 2), U16(data, body + 4), string.Empty, false);
                        break;
                    case RecMulBlank:
                        if (size >= 6)
                        {
                            var row = (int)U16(data, body);
                            var column = (int)U16(data, body + 2);
                            for (var p = body + 4; p + 2 <= body + size - 2; p += 2, column++) put(row, column, U16(data, p), string.Empty, false);
                        }
                        break;
                    case RecBoolErr:
                        if (size >= 8)
                        {
                            string text;
                            if (data[body + 7] == 0) text = data[body + 6] != 0 ? "TRUE" : "FALSE";
                            else if (!Errors.TryGetValue(data[body + 6], out text)) text = "#N/A";
                            put(U16(data, body), U16(data, body + 2), U16(data, body + 4), text, false);
                        }
                        break;
                    case RecFormula:
                    case RecFormula4:
                        if (size >= 20)
                        {
                            int row = U16(data, body), column = U16(data, body + 2), style = U16(data, body + 4);
                            var p = body + 6;
                            if (data[p + 6] == 0xFF && data[p + 7] == 0xFF)
                            {
                                // 答えが数ではない: 0 = 文字（次の STRING に入る）・1 = 真偽・2 = エラー・3 = 空の文字
                                string text;
                                switch (data[p])
                                {
                                    case 1: text = data[p + 2] != 0 ? "TRUE" : "FALSE"; break;
                                    case 2: if (!Errors.TryGetValue(data[p + 2], out text)) text = "#N/A"; break;
                                    default: text = string.Empty; break;
                                }
                                var wait = data[p] == 0;
                                // 空の答えでも、式のあるセルとして残す（STRING が続けば字が入る。書式が無くても捨てない）
                                if (wait && column < maxColumns)
                                {
                                    if (++cells > XlsxFile.MaxCells) throw new XlsxProblem("シート「" + sheet.Name + "」のセルが多すぎます（" + XlsxFile.MaxCells.ToString("N0", CultureInfo.InvariantCulture) + " 個より多い）。Excel で開いてください");
                                    List<Cell> list;
                                    if (!rows.TryGetValue(row, out list)) rows[row] = list = new List<Cell>();
                                    pending = new Cell { Column = column, Style = style, Text = string.Empty };
                                    list.Add(pending);
                                }
                                else put(row, column, style, text, false);
                            }
                            else put(row, column, style, show(BitConverter.ToDouble(data, p), style), true);
                        }
                        break;
                    case RecString:
                        if (pending != null && size >= 3)
                        {
                            var pos = body;
                            pending.Text = (biff8 ? ReadString(data, ref pos, body + size, 2, codePage) : ReadBytes(data, ref pos, body + size, 2, codePage)) ?? string.Empty;
                            pending = null;
                        }
                        break;
                }
            }

            foreach (var pair in rows)
            {
                // 列の小さい順に。同じ列が 2 度あれば、あとのものを取る
                var list = pair.Value;
                var ordered = new SortedDictionary<int, Cell>();
                foreach (var cell in list) ordered[cell.Column] = cell;
                var made = new XlsxRow { Columns = new int[ordered.Count], Texts = new string[ordered.Count], Styles = new int[ordered.Count], Numeric = new bool[ordered.Count] };
                var i = 0;
                foreach (var cell in ordered.Values)
                {
                    made.Columns[i] = cell.Column;
                    made.Texts[i] = cell.Text;
                    made.Styles[i] = cell.Style;
                    made.Numeric[i] = cell.Numeric;
                    i++;
                    var style = book.StyleOf(cell.Style);
                    if (cell.Text.Length > 0 || style.Fill != null || style.Border.Any(each => each != null))
                    {
                        sheet.Rows = Math.Max(sheet.Rows, pair.Key + 1);
                        sheet.Columns = Math.Max(sheet.Columns, cell.Column + 1);
                    }
                }
                sheet.Cells[pair.Key] = made;
            }
        }
    }
}
