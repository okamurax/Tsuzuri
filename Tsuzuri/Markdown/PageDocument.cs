using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Tsuzuri.Markdown
{
    /// <summary>開いたあとに外でファイルが書き換わっていたので、保存をやめた。</summary>
    public sealed class ExternalChangeException : IOException
    {
        public ExternalChangeException(string message) : base(message)
        {
        }
    }

    /// <summary>閉じていないコードブロックがあって保存をやめた（2026-11-22。PageDocument.UnclosedFence）。別名で書き出すかは尋ねない（閉じれば保存できる）。</summary>
    public sealed class UnclosedFenceException : IOException
    {
        public UnclosedFenceException(string message) : base(message)
        {
        }
    }

    /// <summary>ファイルの中の1ページぶん。Id が空ならルート。</summary>
    public sealed class PageRegion
    {
        public readonly string Id;

        private string _text;

        /// <summary>
        /// 打った画面から今の中身を取り出す手立て（2026-11-04）。中身を読むときに取り出す。
        /// 日本語の確定は1文字ずつの書き換えとして届くので、打つたびに文書全体を文字列にしていると、大きな文書ほど確定が遅れていたため。
        /// </summary>
        private Func<string> _pending;

        public PageRegion(string id, string text)
        {
            Id = id;
            _text = text;
        }

        /// <summary>ページの中身。打った画面があれば、そこから取り出してから返す（読む側は今までどおり、いつでも今の中身を得る）。</summary>
        public string Text
        {
            get
            {
                var pending = _pending;
                if (pending != null)
                {
                    _text = pending();
                    _pending = null;
                }

                return _text;
            }
            set
            {
                _pending = null;
                _text = value;
            }
        }

        /// <summary>中身は画面にある。次に読むときに source から取り出す。</summary>
        internal void SetPending(Func<string> source)
        {
            _pending = source;
        }

        /// <summary>画面にある中身を、今取り出す。</summary>
        internal void Flush()
        {
            _ = Text;
        }
    }

    /// <summary>
    /// ファイル1つぶん。中に複数のページを持つ（SPEC 5章）。
    ///
    /// サブページを別ファイルにしない理由:
    /// 切り出しと戻しを日常的な操作にすると、ファイルの作成と削除が日常的になり、
    /// 名前の付け方・削除の扱い・孤立ファイル・リンク切れ・パス解決が全部ついてくる。
    /// 同じファイルの中の区画にすれば、切り出しは印を1行足すだけ、
    /// 戻すのは1行消すだけになり、その一切が発生しない。
    /// </summary>
    public sealed class PageDocument
    {
        /// <summary>ルートページの Id。</summary>
        public const string RootId = "";

        // 字下げは3つまで。4つ以上やタブは字下げコードの中身なので、印として読まない。
        private static readonly Regex MarkerRe = new Regex(
            @"^ {0,3}<!--page:[ \t]*([A-Za-z0-9_-]+)[ \t]*-->[ \t]*$", RegexOptions.Compiled);

        private static readonly Regex FenceRe = new Regex(
            @"^ {0,3}(`{3,}|~{3,})(.*)$", RegexOptions.Compiled);

        private readonly List<PageRegion> _pages = new List<PageRegion>();

        private string _filePath;
        private string _newLine = "\n";
        private bool _hadBom;

        // テキストファイル（.txt。2026-11-21）。ページに分けず、Markdown として扱わない（印の行も本文）。
        // 文字コードは UTF-8 のほか Shift_JIS も読み、読んだ文字コードのまま書く（_shiftJis）。
        private bool _plain;
        private bool _shiftJis;
        private DateTime _stamp;

        // 開いた（読み直した・保存した）ときのファイルの大きさ。時刻と合わせて「外で変わったか」を見る（2026-10-24）。
        // \\Mac\ 共有は時刻の細かさが粗く、書き換えても時刻が同じに見えることがあるため。
        private long _length;

        // 開いた（読み直した）ときに読んだバイト列・保存したときに書いたバイト列の SHA-256（2026-10-27）。
        // 時刻も大きさも同じまま中身だけ変わる書き換え（同じ秒のうちに同じ長さで書かれた等）を、保存の直前に見分けるため。
        private byte[] _hash;
        private bool _dirty;

        // このセッションで消したページの Id。使い回すと、元に戻したリンクが別のページを指してしまう。
        private readonly HashSet<string> _retired = new HashSet<string>(StringComparer.Ordinal);

        public string FilePath
        {
            get { return _filePath; }
        }

        public bool IsDirty
        {
            get { return _dirty; }
        }

        public IList<PageRegion> Pages
        {
            get { return _pages; }
        }

        /// <summary>テキストファイル（.txt）か（2026-11-21）。ページはルートだけで、Markdown として扱わない。</summary>
        public bool IsPlain
        {
            get { return _plain; }
        }

        /// <summary>テキストファイル（.txt）の場所か（2026-11-21。Attachments.IsPlainText も同じ）。</summary>
        public static bool IsPlainText(string path)
        {
            return !string.IsNullOrEmpty(path) && string.Equals(Path.GetExtension(path), ".txt", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>読んだ文字コードの名前（画面・AI に出す）。</summary>
        public string EncodingName
        {
            get { return _shiftJis ? "Shift_JIS" : _hadBom ? "UTF-8（BOM 付き）" : "UTF-8"; }
        }

        /// <summary>Shift_JIS（コードページ 932）。読めない・書けない文字は置き換えずに投げる（原本を壊さないため）。</summary>
        private static Encoding ShiftJis()
        {
            return Encoding.GetEncoding(932, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        }

        /// <summary>保存するときと同じ形の、ファイル全体の文字（未保存の編集を含む）。</summary>
        public string ComposeText()
        {
            return Serialize();
        }

        // =====================================================================
        // 読み書き
        // =====================================================================

        public static PageDocument Load(string path)
        {
            DateTime stamp;
            long length;
            var bytes = ReadStable(path, out stamp, out length);

            return FromBytes(path, bytes, stamp, length);
        }

        /// <summary>
        /// 読む前と読んだ後で、時刻と大きさが同じで、読んだ量も大きさと同じになるまで読み直す（2026-10-24）。
        /// ほかのアプリ（AI 等）が書いている途中を読むと、切れた中身を最新と思い込み、
        /// その後の書き換えを見逃したうえ、切れた中身で上書き保存しかねないため。
        /// </summary>
        private static byte[] ReadStable(string path, out DateTime stamp, out long length)
        {
            byte[] bytes;
            for (var attempt = 0; ; attempt++)
            {
                Probe(path, out stamp, out length);
                bytes = File.ReadAllBytes(path);

                DateTime after;
                long afterLength;
                Probe(path, out after, out afterLength);

                if (after == stamp && afterLength == length && bytes.LongLength == length) return bytes;
                if (attempt >= 4) throw new IOException("ファイルが書き込みの途中のため、読めませんでした。少し置いてから開き直してください。");

                System.Threading.Thread.Sleep(150);
            }
        }

        /// <summary>
        /// 読み直す前に、ファイルが書き終わって落ち着くのを待つ（2026-10-27）。
        /// 中身を空にしてから書き直すアプリだと、空にした直後・書いている途中でも、読む前後で時刻と大きさが揃うことがあり、
        /// ReadStable だけでは切れた中身を「落ち着いた」と思い込む。最後に書かれてから 1 秒たつまで読まない。
        /// 共有（\\Mac\）の時計がこちらとずれていても待ち続けないよう、ずれているときは、こちらの時計で 1 秒、時刻と大きさが変わらないのを見届ける。
        /// 3 秒たっても落ち着かなければ投げる（呼び出し側は今の中身のまま、次のきっかけで読み直す）。
        /// </summary>
        private static void WaitUntilQuiet(string path)
        {
            var quiet = TimeSpan.FromSeconds(1);

            DateTime stamp;
            long length;
            Probe(path, out stamp, out length);

            var age = DateTime.UtcNow - stamp;
            if (age >= quiet) return;

            var watch = System.Diagnostics.Stopwatch.StartNew();
            var quietSince = TimeSpan.Zero;

            while (watch.Elapsed < TimeSpan.FromSeconds(3))
            {
                System.Threading.Thread.Sleep(200);

                DateTime now;
                long nowLength;
                Probe(path, out now, out nowLength);

                if (now != stamp || nowLength != length)
                {
                    stamp = now;
                    length = nowLength;
                    quietSince = watch.Elapsed;
                    continue;
                }

                if (DateTime.UtcNow - stamp >= quiet || watch.Elapsed - quietSince >= quiet) return;
            }

            throw new IOException("ファイルが書き込みの途中のようなので、読み直しを見送りました。");
        }

        private static PageDocument FromBytes(string path, byte[] bytes, DateTime stamp, long length)
        {
            var bom = HasUtf8Bom(bytes);
            var offset = bom ? 3 : 0;
            var plain = IsPlainText(path);
            var shiftJis = false;

            if (plain && bytes.Length >= 2 && ((bytes[0] == 0xFF && bytes[1] == 0xFE) || (bytes[0] == 0xFE && bytes[1] == 0xFF)))
                throw new IOException("UTF-16 のファイルは開けません。テキストファイルは UTF-8 か Shift_JIS のものだけを扱います。");

            string text;
            if (plain && !bom && !IsUtf8(bytes))
            {
                // テキストファイルは Shift_JIS も読む（2026-11-21）。読み直して同じバイト列に戻るときだけ開く
                // （戻らないなら、保存で原本を変えてしまう。UTF-16 など、ほかの文字コードもここで断る）。
                try
                {
                    text = ShiftJis().GetString(bytes);
                    if (!SameBytes(ShiftJis().GetBytes(text), bytes)) throw new DecoderFallbackException();
                    // .NET の Shift_JIS は、Shift_JIS に無い1バイト（0xA0・0xFD〜0xFF）も私用の文字（U+F8F0〜U+F8F3）として読む。それがあれば Shift_JIS ではない
                    foreach (var c in text)
                    {
                        if (c >= '\uF8F0' && c <= '\uF8F3') throw new DecoderFallbackException();
                    }
                    shiftJis = true;
                }
                catch (Exception ex) when (ex is DecoderFallbackException || ex is EncoderFallbackException)
                {
                    throw new IOException("UTF-8 としても Shift_JIS としても読めませんでした。テキストファイルは UTF-8 か Shift_JIS のものだけを扱います。");
                }
            }
            else try
            {
                // UTF-8 として読めないファイルは開かない。
                // 読めたことにすると不正なバイトが置換文字になり、保存でそれを書き戻して
                // 原本を壊す。元のバイト列は二度と戻せない（SPEC 10章は UTF-8 のみ）。
                text = new UTF8Encoding(false, true).GetString(bytes, offset, bytes.Length - offset);
            }
            catch (DecoderFallbackException)
            {
                throw new IOException(
                    "UTF-8 として読めませんでした。このエディタは UTF-8 のファイルだけを扱います。");
            }

            // テキストファイルに NUL があれば、文字のファイルではない（BOM の無い UTF-16・バイナリ）。開いて直すと壊すので開かない
            if (plain && text.IndexOf('\0') >= 0)
                throw new IOException("文字のファイルではないようです（NUL の文字があります）。UTF-16 やバイナリのファイルは開けません。");

            var document = new PageDocument();
            document._filePath = path;
            document._hadBom = bom;
            document._plain = plain;
            document._shiftJis = shiftJis;
            document._newLine = text.Contains("\r\n") ? "\r\n" : "\n";
            document._stamp = stamp;
            document._length = length;
            document._hash = HashOf(bytes);
            document.Parse(text);

            return document;
        }

        private static bool IsUtf8(byte[] bytes)
        {
            try
            {
                new UTF8Encoding(false, true).GetCharCount(bytes);
                return true;
            }
            catch (DecoderFallbackException)
            {
                return false;
            }
        }

        private static bool SameBytes(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            for (var i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i]) return false;
            }
            return true;
        }

        private static byte[] HashOf(byte[] bytes)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                return sha.ComputeHash(bytes);
            }
        }

        private static bool SameHash(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;

            for (var i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i]) return false;
            }

            return true;
        }

        /// <param name="overwrite">外で書き換わっていても上書きする。利用者が「上書き保存」を選んだときだけ。</param>
        public void Save(bool overwrite = false)
        {
            // 閉じていないコードブロックの後ろに次のページがあると、書いたものを開き直したときにページの区切りを決められない。
            // 前は保存のときに閉じる行を足して書いていた（印のタブで見分けて、開くときに外す）が、手で書いた同じ形の行を消すことがあったので、
            // 足すのはやめ、保存をやめて知らせる（2026-11-22。利用者）。画面の内容は残る。
            var unclosed = UnclosedFence();
            if (unclosed != null) throw new UnclosedFenceException(unclosed);

            // 開いたあとに外で書き換わっていたら、こちらの内容で塗り潰さない。
            // 消された・移されたときも時刻が変わる（無いファイルの時刻は 1601 年）ので、ここで止まる。
            // 止めたら、呼び出し側が上書きするか尋ねる（MainWindow.SaveDocument）。
            // 時刻と大きさが同じでも、中身を読んで比べる（2026-10-27。同じ秒・同じ長さの書き換えを見逃さないため）。
            if (!overwrite && IsContentChangedOnDisk())
                throw new ExternalChangeException("このファイルは開いたあとに外部で変更・移動・削除されています。上書きを中止しました。");

            var text = Serialize();

            // 書いたものを読み直して同じページの並びに戻るか確かめる。
            // 戻らないまま書くと、次に開いたときにページが割れたり混ざったりする。
            if (!_plain && !SamePageIds(ParsePages(text), _pages))
                throw new IOException("ページの区切りを正しく書き出せないため、保存を中止しました。");

            var data = EncodeForSave(text);
            var written = HashOf(data);

            // \\Mac\ 共有は書くのが遅く、その間に外（AI 等）で書き換わることがある。置き換える直前にもう一度確かめる（2026-10-24）。
            // 隙間は狭くなるが、無くはならない。ここは隙間を広げないよう、時刻と大きさだけで見る。
            WriteAtomically(_filePath, data, () =>
            {
                if (!overwrite && IsChangedOnDisk)
                    throw new ExternalChangeException("保存している間に、外部でファイルが変更されました。上書きを中止しました。");
            });

            AdoptWritten(written);
        }

        /// <summary>
        /// 書いたあとの時刻と大きさを、自分の書いたものとして覚える（2026-10-27）。
        /// 前は書いたあとの時刻と大きさをそのまま覚えていたので、置き換えた直後に外（AI 等）が書いていると、
        /// その書き換えを自分のものと思い込み、以後見逃した。読み直して、書いたバイト列と同じときだけ覚える。
        /// 違えば、書いたあとに外で書き換わったので、未保存のままにして投げる（呼び出し側が上書きするか尋ねる。画面の内容は残る）。
        /// 読み直せなければ（共有が一瞬見えない等）、時刻と大きさだけ覚え、中身の比べは次の保存の直前に任せる（書いたバイト列の SHA-256 で比べる）。
        /// </summary>
        private void AdoptWritten(byte[] written)
        {
            DateTime stamp;
            long length;
            byte[] back;

            try
            {
                back = ReadStable(_filePath, out stamp, out length);
            }
            catch (Exception)
            {
                Probe(_filePath, out _stamp, out _length);
                _hash = written;
                _dirty = false;
                return;
            }

            if (!SameHash(HashOf(back), written))
            {
                // 読み直しで必ず「外で変わった」になるよう、ありえない値にしておく。
                _stamp = DateTime.MinValue;
                _length = -2;
                _hash = null;
                _dirty = true;
                throw new ExternalChangeException("保存した直後に、外部でファイルが書き換えられました。");
            }

            _stamp = stamp;
            _length = length;
            _hash = written;
            _dirty = false;
        }

        /// <summary>開いた（読み直した・保存した）あとに、外でファイルが書き換わったか。消された・移されたときも true。時刻と大きさだけで見る（速い）。</summary>
        public bool IsChangedOnDisk
        {
            get
            {
                DateTime stamp;
                long length;
                Probe(_filePath, out stamp, out length);
                return stamp != _stamp || length != _length;
            }
        }

        /// <summary>
        /// IsChangedOnDisk に加えて、時刻と大きさが同じなら中身を読んで SHA-256 を比べる（2026-10-27。保存の直前に使う）。
        /// 読めなければ投げる（保存できなかった扱い。画面の内容は残る）。
        /// </summary>
        public bool IsContentChangedOnDisk()
        {
            if (IsChangedOnDisk) return true;
            if (_hash == null) return true;

            DateTime stamp;
            long length;
            var bytes = ReadStable(_filePath, out stamp, out length);
            return !SameHash(HashOf(bytes), _hash);
        }

        /// <summary>今の画面の内容（全部のページを書き出したもの）の文字数。外部の変更を上書きするか尋ねるときに出す（2026-10-27）。</summary>
        public int TextLength
        {
            get { return Serialize().Length; }
        }

        /// <summary>ディスクにあるファイルの文字数。読めなければ -1（2026-10-27）。</summary>
        public int DiskTextLength()
        {
            try
            {
                var bytes = File.ReadAllBytes(_filePath);
                if (_shiftJis) return Encoding.GetEncoding(932).GetCharCount(bytes);
                var offset = HasUtf8Bom(bytes) ? 3 : 0;
                return new UTF8Encoding(false, false).GetCharCount(bytes, offset, bytes.Length - offset);
            }
            catch (Exception)
            {
                return -1;
            }
        }

        /// <summary>
        /// 書かれたばかり（最後に書かれてから 1 秒たっていない）なら、落ち着くまでの残りの時間。落ち着いていれば・分からなければ 0（2026-12-08 のレビュー）。
        /// Reload は落ち着くまで呼んだスレッドで待つ（WaitUntilQuiet）。画面のスレッドから呼ぶ側は、先にこれを見て、残りがあれば待たずに後で呼び直す
        /// （前は AI が文書を書くたびに、画面が 1 秒ほど止まった）。共有の時計が進んでいる（書いた時刻が先）ときは 0 を返し、今までどおり Reload の中で見届ける。
        /// </summary>
        public TimeSpan SettlingFor()
        {
            try
            {
                DateTime stamp;
                long length;
                Probe(_filePath, out stamp, out length);
                var age = DateTime.UtcNow - stamp;
                var quiet = TimeSpan.FromSeconds(1);
                return age >= TimeSpan.Zero && age < quiet ? quiet - age : TimeSpan.Zero;
            }
            catch (Exception)
            {
                return TimeSpan.Zero;
            }
        }

        /// <summary>ファイルの時刻と大きさ。無ければ 1601 年と -1（開いたときの値と必ず違う）。</summary>
        private static void Probe(string path, out DateTime stamp, out long length)
        {
            var info = new FileInfo(path);
            stamp = info.LastWriteTimeUtc;
            length = info.Exists ? info.Length : -1;
        }

        /// <summary>
        /// ファイルを読み直して、中身をそっくり入れ替える（2026-10-24。AI が外で書き換えたとき）。
        /// 同じ文書を指しているページ（MarkdownView）はそのまま使えるよう、新しい文書は作らない。
        /// 読めなければ投げて、今の中身は変えない（書いている途中を読んだときなど。次のきっかけで読み直す）。
        /// 未保存の編集があるときに呼ぶと、それは消える。呼び出し側で確かめる。
        /// </summary>
        public void Reload()
        {
            // 書き終わって落ち着くまで待ってから読む（2026-10-27。WaitUntilQuiet）。
            WaitUntilQuiet(_filePath);
            var fresh = Load(_filePath);

            // 中身が空になった・半分より小さくなったときは、書いている途中（空にしてから書き直す途中）を読んだのかもしれない。
            // 少し待って、もう一度だけ読み直し、そちらを使う（2026-10-27）。前の中身が小さいとき（200 バイト未満）は見ない。
            if (_length >= 200 && fresh._length < _length / 2)
            {
                System.Threading.Thread.Sleep(1000);
                WaitUntilQuiet(_filePath);
                fresh = Load(_filePath);
            }

            _pages.Clear();
            _pages.AddRange(fresh._pages);
            _hadBom = fresh._hadBom;
            _shiftJis = fresh._shiftJis;
            _plain = fresh._plain;
            _newLine = fresh._newLine;
            _stamp = fresh._stamp;
            _length = fresh._length;
            _hash = fresh._hash;
            _dirty = false;

            // 消したページの Id は覚えたまま。読み直した中に無ければ、使い回さないことに変わりはない。
        }

        /// <summary>
        /// 書き出したときに、このページの1行目がファイルの何行目の手前に来るか（ページの n 行目はファイルの 戻り値+n 行目）。
        /// ルートは 0、それ以外は印の行の行番号。ページが無ければ -1。
        /// </summary>
        public int LinesBefore(string id)
        {
            int first, last;
            bool toEnd;
            return LineRangeOf(id, out first, out last, out toEnd) ? first - 1 : -1;
        }

        /// <summary>
        /// 書き出したときに、このページの中身がファイルの何行目から何行目までか（1 始まり。印の行は含めない。2026-11-01）。
        /// 終わりは次の印の行の手前、最後のページならファイルの末尾。toEnd は最後のページか。ページが無ければ false。
        /// 書き出す形（Serialize）から数える: ページの中身は行の数を変えずに書き、2つ目からのページの前に印の行を1行置く。
        /// 書いた文字から印の形の行を探すと、コードの中の印の形の行・使えない Id の印の形の行（`<!--page: p1.x-->`）でも区切りと見なし、
        /// 範囲が途中で切れた・ほかの行を指した（2026-11-29。tools/page-fuzz の BUG lines。前は書いた文字を頭から見ていた）。
        /// </summary>
        public bool LineRangeOf(string id, out int first, out int last, out bool toEnd)
        {
            first = last = 0;
            toEnd = false;

            var key = id ?? RootId;
            if (_plain)
            {
                // テキストファイルはページに分けない（印の形の行も本文）。全部がルート
                if (!string.IsNullOrEmpty(key) || _pages.Count == 0) return false;
                first = 1;
                last = LineCount(_pages[0].Text);
                toEnd = true;
                return true;
            }

            var before = 0;   // このページより前の行の数（印の行を含む）
            for (var i = 0; i < _pages.Count; i++)
            {
                if (i > 0) before++;   // 印の行
                var count = LineCount(_pages[i].Text);
                if (string.Equals(_pages[i].Id, key, StringComparison.Ordinal))
                {
                    first = before + 1;
                    last = before + count;
                    toEnd = i == _pages.Count - 1;
                    return true;
                }
                before += count;
            }
            return false;
        }

        /// <summary>行の数（CRLF・CR・LF のどれも1つの改行。Serialize と同じ数え方。空でも1行）。</summary>
        private static int LineCount(string text)
        {
            var count = 1;
            if (text == null) return count;
            for (var i = 0; i < text.Length; i++)
            {
                if (text[i] == '\n') count++;
                else if (text[i] == '\r' && (i + 1 >= text.Length || text[i + 1] != '\n')) count++;
            }
            return count;
        }

        // =====================================================================
        // ページの出し入れ
        // =====================================================================

        public bool Contains(string id)
        {
            return Find(id) != null;
        }

        public string TextOf(string id)
        {
            var page = Find(id);
            return page == null ? null : page.Text;
        }

        /// <summary>
        /// 画面で打った（2026-11-04）。中身はすぐには受け取らず、次に読むときに source から取り出す。渡したページを返す。ページが無ければ null。
        /// 中身を読むところ（保存・書き出し・ほかのページの照合…）は、どれも PageRegion.Text を通るので、取り出し忘れは起きない。
        /// source を渡した画面は、別の中身を出す前に、返したページの Text を読んで取り出させること（MarkdownView.Bind）。
        /// ページを消したあとも、元に戻すで同じページが戻ってくるので、文書から外れたページでも取り出させる。
        /// </summary>
        public PageRegion MarkEdited(string id, Func<string> source)
        {
            var page = Find(id);
            if (page == null) return null;

            page.SetPending(source);
            _dirty = true;
            return page;
        }

        /// <summary>ページが無ければ false。呼び出し側は、その編集が行き場を失ったことを知らせる。</summary>
        public bool SetText(string id, string text)
        {
            var page = Find(id);
            if (page == null) return false;
            if (page.Text == text) return true;

            page.Text = text;
            _dirty = true;
            return true;
        }

        /// <summary>末尾に新しいページを足す。並び順に意味は無い。</summary>
        public string AddPage(string text)
        {
            if (_plain) throw new InvalidOperationException("テキストファイル（.txt）にはページを足せません。");
            var id = CreateId();

            _pages.Add(new PageRegion(id, text ?? string.Empty));
            _dirty = true;

            return id;
        }

        public void RemovePage(string id)
        {
            if (string.IsNullOrEmpty(id)) return;   // ルートは消せない

            var page = Find(id);
            if (page == null) return;

            _pages.Remove(page);
            _retired.Add(id);
            _dirty = true;
        }

        /// <summary>RemovePage で消したページを元の位置に戻す。元に戻す（Ctrl+Z）から使う。</summary>
        public void RestorePage(PageRegion page, int index)
        {
            if (page == null || Contains(page.Id)) return;

            _pages.Insert(Math.Max(0, Math.Min(index, _pages.Count)), page);
            _dirty = true;
        }

        /// <summary>ページの並びの中での位置。無ければ -1。</summary>
        public int IndexOf(string id)
        {
            var page = Find(id);
            return page == null ? -1 : _pages.IndexOf(page);
        }

        /// <summary>この Id のページそのもの。元に戻すために取っておく。</summary>
        public PageRegion PageOf(string id)
        {
            return Find(id);
        }

        /// <summary>
        /// この id を指すリンクを探す。見つかれば、そのリンクがあるページと位置を返す。
        /// 「戻す」は子のページで実行するので、親を逆に辿る必要がある。
        /// </summary>
        /// <param name="preferred">
        /// 先に探すページ。スタックで左隣にある、実際にたどってきた親。
        /// </param>
        public bool FindLinkTo(string id, string preferred, out string pageId, out int offset, out int length)
        {
            pageId = null;
            offset = -1;
            length = 0;

            if (string.IsNullOrEmpty(id)) return false;

            var pattern = LinkPattern(id);

            // 自分自身と、自分の中から辿れるページ（子・孫）は親にしない。
            // 自分の中の「↑」のようなリンクを親と取り違えると、本文を自分の中に戻してから自分を消し、
            // 中身が丸ごと失われる。子の「戻る」リンクを取ると、本文が孫に入って孤立する。
            var excluded = Descendants(id);
            // ただし、ルートからこのページまでの連鎖の上のページ（親・祖先）は外さない。子に親へ戻るリンク（[戻る](#親)）があると、
            // 親も「中から辿れるページ」になり、本当の親を外して戻せなかった（2026-11-29。tools/page-fuzz の BUG subpage: second link not found）
            var chain = PathTo(id);
            if (chain != null)
                for (var i = 0; i < chain.Count - 1; i++) excluded.Remove(chain[i]);
            excluded.Add(id);

            // 探す順: スタックの左隣 → ルートからの連鎖の上の親 → ほかのページを並び順に。
            var order = new List<string>();
            if (preferred != null) order.Add(preferred);

            if (chain != null && chain.Count >= 2) order.Add(chain[chain.Count - 2]);

            foreach (var page in _pages) order.Add(page.Id);

            foreach (var candidate in order)
            {
                if (excluded.Contains(candidate)) continue;

                var page = Find(candidate);
                if (page == null) continue;

                var match = pattern.Match(page.Text);
                if (!match.Success) continue;

                // 同じ所で終わる、もっと内側のリンクがあればそちらにする。切り出した範囲の手前が \ で終わっていると、
                // 切り出しが書いた [ が逃がした文字になり、手前の [ からのリンクに見える（`[a\` + `[>>](#p2)`）。
                // 外側を取ると、リンクより前の文字ごと置き換えて消す（2026-11-09）。
                var end = match.Index + match.Length;
                for (var inner = pattern.Match(page.Text, match.Index + 1);
                     inner.Success && inner.Index < end;
                     inner = pattern.Match(page.Text, inner.Index + 1))
                {
                    if (inner.Index + inner.Length == end) match = inner;
                }

                pageId = page.Id;
                offset = match.Index;
                length = match.Length;

                return true;
            }

            return false;
        }

        /// <summary>このページの中から、リンクを辿って行けるページ全部（自分は含まない）。</summary>
        private HashSet<string> Descendants(string id)
        {
            var found = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Queue<PageRegion>();

            var start = Find(id);
            if (start != null) pending.Enqueue(start);

            while (pending.Count > 0)
            {
                var from = pending.Dequeue();

                foreach (var page in _pages)
                {
                    // ルートは誰の子にもならないので辿らない。ルートの Id は空で、ReferencePattern("") は
                    // (#概要) のような日本語の見出しへのリンクにも当たってしまい、ルートと本当の親まで候補から外してしまう。
                    if (page.Id == id || page.Id == RootId || found.Contains(page.Id)) continue;
                    if (!ReferencePattern(page.Id).IsMatch(from.Text)) continue;   // 「戻す」の親の候補から外す子孫は、形だけで見る（Markdig を足すと外す候補が増え、戻せない場面が増えた。2026-11-27）

                    found.Add(page.Id);
                    pending.Enqueue(page);
                }
            }

            return found;
        }

        /// <summary>
        /// ルートページからリンクを辿っても行き着けないサブページ。
        /// 切り出したリンクを消すと生まれる。
        ///
        /// 行き着けないページ同士がリンクし合っていても、両方とも出す。
        /// どちらもファイルを開いたところからは開けないため。
        /// </summary>
        public List<PageRegion> FindUnreferenced()
        {
            var reached = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Queue<PageRegion>();
            var links = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);   // ページの Id → そのページの中のリンクの行き先（Markdig で1回だけ読む）
            var patterns = new Dictionary<string, Regex>(StringComparer.Ordinal);   // ページの Id → そのページを指す緩めの形（1回だけ作る）

            var root = Find(RootId);
            if (root != null)
            {
                reached.Add(root.Id);
                pending.Enqueue(root);
            }

            while (pending.Count > 0)
            {
                var from = pending.Dequeue();

                foreach (var page in _pages)
                {
                    if (reached.Contains(page.Id)) continue;
                    if (!Refers(from, page.Id, links, patterns)) continue;

                    reached.Add(page.Id);
                    pending.Enqueue(page);
                }
            }

            var found = new List<PageRegion>();
            foreach (var page in _pages)
            {
                if (!reached.Contains(page.Id)) found.Add(page);
            }

            return found;
        }

        /// <summary>
        /// ルートからこのページまでのリンクの連鎖（ルートと自身を含む）。辿れなければ null。
        /// スタックは「隣り合うページはリンクでつながった親子」なので、
        /// サブページを直接開くには、この連鎖どおりに積む必要がある。
        /// </summary>
        public List<string> PathTo(string id)
        {
            var target = id ?? RootId;

            var root = Find(RootId);
            if (root == null || Find(target) == null) return null;

            var parents = new Dictionary<string, string>(StringComparer.Ordinal);
            parents[RootId] = null;

            var pending = new Queue<PageRegion>();
            var links = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);   // ページの Id → そのページの中のリンクの行き先（Markdig で1回だけ読む）
            var patterns = new Dictionary<string, Regex>(StringComparer.Ordinal);   // ページの Id → そのページを指す緩めの形（1回だけ作る）
            pending.Enqueue(root);

            while (pending.Count > 0 && !parents.ContainsKey(target))
            {
                var from = pending.Dequeue();

                foreach (var page in _pages)
                {
                    if (parents.ContainsKey(page.Id)) continue;
                    if (!Refers(from, page.Id, links, patterns)) continue;

                    parents[page.Id] = from.Id;
                    pending.Enqueue(page);
                }
            }

            if (!parents.ContainsKey(target)) return null;

            var path = new List<string>();
            for (var at = target; at != null; at = parents[at]) path.Insert(0, at);

            return path;
        }

        /// <summary>
        /// [名](#id) の形のリンク。「戻す」で置き換える範囲を決める。
        /// 名前の中の \] のような逃がした文字と、1段の [ ] の入れ子（[a [b] c]）も受ける。
        /// 逃がしていない [ を名前の中に許すと、同じ行の手前にある閉じていない [ から当たり、
        /// 「戻す」でリンクより前の文字ごと置き換えて消していた（2026-11-09。`メモ [ここ] 続き` の「ここ」を切り出して戻すと [ が消えた）。
        /// </summary>
        private static Regex LinkPattern(string id)
        {
            var target = Regex.Escape(id);
            const string plain = @"(?:\\.|[^\[\]\\\r\n])";

            return new Regex(@"\[(?:" + plain + @"|\[" + plain + @"*\])*\]\([ \t]*(?:<#" + target + @">|#" + target + @")"
                + @"(?:[ \t]+(?:""[^""\r\n]*""|'[^'\r\n]*'))?[ \t]*\)");
        }

        /// <summary>
        /// from のページが id のページを指しているか（辿れるかどうかの判定）。画面と同じ Markdig の解析でリンクと読むもの（行をまたぐリンク・引用やリストの中の参照の定義・
        /// 文字参照や \ で逃がした書き方も）と、下の緩めの形のどちらかに当たれば指している（2026-11-27。前は形だけで見ていて、押せば開けるページを孤立と見なし、削除を勧めていた）。
        /// 緩めの形も残すのは、判定を外して孤立と見なすより、多めに数えて残すほうが安全なため。
        /// </summary>
        private static bool Refers(PageRegion from, string id, Dictionary<string, HashSet<string>> links, Dictionary<string, Regex> patterns)
        {
            HashSet<string> targets;
            if (!links.TryGetValue(from.Id, out targets))
            {
                targets = LinkTargets(from.Text);
                links[from.Id] = targets;
            }
            if (targets.Contains(id)) return true;
            // 同じ id の形は、1回の探索の間は作り直さない（2026-11-29 のレビュー。ページの組ごとに作り直していた）
            Regex pattern;
            if (!patterns.TryGetValue(id, out pattern))
            {
                pattern = ReferencePattern(id);
                patterns[id] = pattern;
            }
            return pattern.IsMatch(from.Text);
        }

        /// <summary>Markdig がリンクと読む、# で始まる行き先（画面で押せば開くもの。画像は除く）。読めなければ空。</summary>
        private static HashSet<string> LinkTargets(string text)
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                var parsed = Markdig.Markdown.Parse(text ?? string.Empty, MarkdownParser.Pipeline);
                foreach (var link in Markdig.Syntax.MarkdownObjectExtensions.Descendants<Markdig.Syntax.Inlines.LinkInline>(parsed))
                    if (!link.IsImage && link.Url != null && link.Url.StartsWith("#", StringComparison.Ordinal)) set.Add(link.Url.Substring(1));
            }
            catch (Exception)
            {
                // 読めなくても、緩めの形で見る
            }
            return set;
        }

        /// <summary>
        /// このページを指していそうなもの全部。辿れるかどうかの判定に使う。
        /// 判定を外すと、リンクされているページを孤立と見なして削除を勧めてしまう。
        /// そのため緩めに取り、題名付き・&lt;&gt; 囲み・参照式のリンクも数える。
        /// </summary>
        private static Regex ReferencePattern(string id)
        {
            return new Regex(@"(?:\]\([ \t]*<?|^[ \t]{0,3}\[[^\]\r\n]+\]:[ \t]*<?)#"
                + Regex.Escape(id) + @"(?![A-Za-z0-9_-])", RegexOptions.Multiline);
        }

        /// <summary>サブページへのリンクの文字（[表示名](#ID)）。サブページ作成で、切り出した場所に残す（MainWindow.Pages.cs。tools/page-fuzz も同じものを使う）。</summary>
        public static string SubpageLink(string label, string id)
        {
            return "[" + label + "](#" + id + ")";
        }

        /// <summary>
        /// サブページ解除（親を開いていないとき）: 親のリンク（offset から length 字。FindLinkTo で探したもの）を、そのページの本文に置き換えて、ページを消す。
        /// 置き換えられなければ、何も消さずに false（置き換えられなかったのにページだけ消すと、本文が失われる）。
        /// 親を編集面で開いているときは、編集面の側で置き換える（元に戻すと一緒にするため。MainWindow.Pages.cs の Inline_Click）。
        /// </summary>
        public bool InlinePage(string id, string parentId, int offset, int length)
        {
            var body = TextOf(id) ?? string.Empty;
            if (!ReplaceIn(parentId, offset, length, body)) return false;
            RemovePage(id);
            return true;
        }

        /// <summary>開いていないページの一部を差し替える。差し替えられなければ false。</summary>
        public bool ReplaceIn(string pageId, int offset, int length, string text)
        {
            var page = Find(pageId);
            if (page == null) return false;
            if (offset < 0 || length < 0 || offset + length > page.Text.Length) return false;

            page.Text = page.Text.Substring(0, offset) + text + page.Text.Substring(offset + length);
            _dirty = true;
            return true;
        }

        private PageRegion Find(string id)
        {
            var key = id ?? RootId;

            foreach (var page in _pages)
            {
                if (string.Equals(page.Id, key, StringComparison.Ordinal)) return page;
            }

            return null;
        }

        /// <summary>
        /// 使われていない一番小さい番号。読めるほうが追いやすい。
        /// どこかの本文に #id がある番号も使わない（2026-11-09）。行き先の無い古いリンク（前に消したページ・コードの中の例）があると、
        /// 開き直したあとそれが新しいページを指し、「戻す」で本文をそちらに戻して、リンクより前の文字を消していた。
        /// </summary>
        private string CreateId()
        {
            for (var n = 1; ; n++)
            {
                var id = "p" + n;
                if (!Contains(id) && !_retired.Contains(id) && !Mentioned(id)) return id;
            }
        }

        /// <summary>どこかのページの本文に #id（後ろが Id の文字で続かない）があるか。</summary>
        private bool Mentioned(string id)
        {
            var pattern = new Regex("#" + Regex.Escape(id) + "(?![A-Za-z0-9_-])");

            foreach (var page in _pages)
            {
                if (pattern.IsMatch(page.Text)) return true;
            }

            return false;
        }

        // =====================================================================
        // ファイルの形（SPEC 5章）
        // =====================================================================

        private void Parse(string text)
        {
            _pages.Clear();
            if (_plain)
            {
                // テキストファイルは全部をルートに（印の形の行も、コードフェンスも見ない）
                _pages.Add(new PageRegion(RootId, text.Replace("\r\n", "\n").Replace("\r", "\n")));
                return;
            }
            _pages.AddRange(ParsePages(text));
        }

        /// <summary>
        /// コードフェンスの中の印の行は本文として扱う。
        /// この形を説明する文書（SPEC や README）を開いたときに、コード例のところで割れないように。
        ///
        /// そのフェンスが後ろで閉じないなら、印か本文か決められないので開かない（例外）。
        /// 以前の版は閉じていないフェンスのあとにもそのまま印を書いていた。手でフェンスを閉じてから開く。
        /// 今の版は閉じていないコードブロックの後ろに印が来る形では保存しない（Save・UnclosedFence）ので、自分で書いたものはここに当たらない。
        /// </summary>
        private static List<PageRegion> ParsePages(string text)
        {
            var lines = text.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');

            var ids = new List<string>();
            var bodies = new List<List<string>>();
            var body = new List<string>();
            var fence = new FenceState();

            ids.Add(RootId);
            bodies.Add(body);

            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                var marker = MarkerRe.Match(line);
                if (marker.Success && fence.IsOpen)
                {
                    if (!fence.ClosesIn(lines, i + 1))
                        throw new IOException((i + 1) + " 行目のページの区切りが、閉じていないコードブロックのあとにあります。" +
                            "コードブロックを閉じてから開いてください。");

                    marker = Match.Empty;
                }

                if (!marker.Success)
                {
                    fence.Feed(line);
                    body.Add(line);
                    continue;
                }

                body = new List<string>();
                ids.Add(marker.Groups[1].Value);
                bodies.Add(body);
                fence = new FenceState();
            }


            // 同じ Id が2つあると、リンクからは前のものしか開けず、書き出しからも黙って抜ける。
            // 後ろのものに空いている Id を付け直し、孤立ページとして見えるようにする。
            var taken = new HashSet<string>(ids, StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var pages = new List<PageRegion>();

            for (var i = 0; i < ids.Count; i++)
            {
                var id = ids[i];

                if (!seen.Add(id))
                {
                    for (var n = 1; ; n++)
                    {
                        id = "p" + n;
                        if (taken.Add(id)) break;
                    }

                    seen.Add(id);
                }

                pages.Add(new PageRegion(id, string.Join("\n", bodies[i].ToArray())));
            }

            return pages;
        }

        /// <param name="closeFences">
        /// 閉じていないコードブロックを、ページの終わりで閉じて書く（UnclosedFence が断る形のときだけ）。回復ファイル（SaveRecoveryCopy）だけで使う。
        /// 保存できないときの逃げ道なので、閉じる行が1行増えても、開き直せてページが分かれたままのほうがよい（2026-11-22。レビューの指摘）。
        /// </param>
        private string Serialize(bool closeFences = false)
        {
            // テキストファイルは、ルートの中身を読んだときの改行で書くだけ（印の行に \ を付けない・フェンスを閉じない）
            if (_plain) return _pages.Count == 0 ? string.Empty : _pages[0].Text.Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", _newLine);

            var builder = new StringBuilder();

            for (var i = 0; i < _pages.Count; i++)
            {
                var page = _pages[i];
                var last = i == _pages.Count - 1;

                if (i > 0)
                {
                    builder.Append("<!--page: ").Append(page.Id).Append("-->").Append(_newLine);
                }

                // 単独の CR も改行にそろえる。読み込みと同じ扱いにしないと、読み直したときに行の区切りがずれる。
                var lines = page.Text.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');
                var fence = new FenceState();
                var markerInFence = false;

                for (var j = 0; j < lines.Length; j++)
                {
                    var line = lines[j];

                    // 本文に印と同じ形の行があると、開き直したときにそこでページが割れる。
                    // 頭に \ を付けて、ただの文字として書く（コードブロックの中は、読むときに本文として読むのでそのまま）。
                    if (MarkerRe.IsMatch(line))
                    {
                        if (fence.IsOpen) markerInFence = true;
                        else line = EscapeMarker(line);
                    }

                    fence.Feed(line);
                    if (!fence.IsOpen) markerInFence = false;

                    builder.Append(line);
                    if (j < lines.Length - 1) builder.Append(_newLine);
                }

                // 閉じていないコードブロックは閉じて書かない（2026-11-22）。保存では UnclosedFence で先に断る。回復ファイルだけ閉じる
                if (closeFences && fence.IsOpen && (!last || markerInFence)) builder.Append(_newLine).Append(fence.Closer);
                if (!last) builder.Append(_newLine);
            }

            return builder.ToString();
        }

        /// <summary>
        /// 保存すると開き直せない・ページの区切りが決まらない、閉じていないコードブロックがあれば、その説明（2026-11-22）。無ければ null。
        /// ・ページの終わりで閉じていないコードブロックがあり、後ろに次のページがある（次の印がコードの中になる）
        /// ・最後のページで、閉じていないコードブロックの中に印の形の行がある（開くときに印か本文か決められない）
        /// テキストファイル（.txt）はページに分けないので、いつも null。
        /// </summary>
        public string UnclosedFence()
        {
            if (_plain) return null;

            for (var i = 0; i < _pages.Count; i++)
            {
                var page = _pages[i];
                var last = i == _pages.Count - 1;
                var lines = page.Text.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');
                var fence = new FenceState();
                var opened = 0;           // 今開いているコードブロックの始まりの行（1 始まり）
                var markerInFence = false;

                for (var j = 0; j < lines.Length; j++)
                {
                    var line = lines[j];
                    var marker = MarkerRe.IsMatch(line);
                    if (marker && !fence.IsOpen) line = EscapeMarker(line);   // Serialize と同じ（書く形で追う）
                    if (marker && fence.IsOpen) markerInFence = true;

                    var wasOpen = fence.IsOpen;
                    fence.Feed(line);
                    if (!wasOpen && fence.IsOpen) opened = j + 1;
                    if (!fence.IsOpen) markerInFence = false;
                }

                if (!fence.IsOpen || (last && !markerInFence)) continue;

                return (string.IsNullOrEmpty(page.Id) ? "ルートのページ" : "ページ「" + PageLabel(lines) + "」（#" + page.Id + "）") + "の " + opened +
                       " 行目から始まるコードブロック（" + fence.Closer + "）が閉じていません。" +
                       (last ? "中にページの区切りと同じ形の行があり、" : "後ろに次のページがあり、") +
                       "このまま保存すると開き直したときにページの区切りが決まらないので、保存をやめました。" +
                       "コードブロックの終わりに " + fence.Closer + " の行を書いてから保存してください（画面の内容はそのまま残っています）。";
            }

            return null;
        }

        /// <summary>
        /// 印と同じ形の本文の行を、印として読まれない形にする。行頭の空白（0〜3 個）は残し、その後ろに \ を入れる
        /// （2026-12-12。前は空白を削ってから \ を付けたので、リストの中の行が字下げを失い、保存すると頭の空白が消えた）。
        /// </summary>
        private static string EscapeMarker(string line)
        {
            var indent = line.Length - line.TrimStart(' ').Length;
            return line.Substring(0, indent) + "\\" + line.Substring(indent);
        }

        /// <summary>知らせに出す、ページの1行目（空行を除く）。見出しの # は外し、長ければ切る。</summary>
        private static string PageLabel(string[] lines)
        {
            foreach (var line in lines)
            {
                var text = line.Trim().TrimStart('#').Trim();
                if (text.Length == 0) continue;
                return text.Length > 30 ? text.Substring(0, 30) + "…" : text;
            }
            return "（空）";
        }

        private static bool SamePageIds(List<PageRegion> a, List<PageRegion> b)
        {
            if (a.Count != b.Count) return false;

            for (var i = 0; i < a.Count; i++)
            {
                if (!string.Equals(a[i].Id, b[i].Id, StringComparison.Ordinal)) return false;
            }

            return true;
        }

        /// <summary>行を順に読んで、コードフェンスの中かどうかを追う（CommonMark の規則の範囲で）。</summary>
        private sealed class FenceState
        {
            private char _mark;
            private int _length;

            public bool IsOpen
            {
                get { return _length > 0; }
            }

            /// <summary>今のフェンスを閉じる行。</summary>
            public string Closer
            {
                get { return new string(_mark, _length); }
            }

            /// <summary>lines[from] 以降に、今のフェンスを閉じる行があるか。</summary>
            public bool ClosesIn(string[] lines, int from)
            {
                for (var i = from; i < lines.Length; i++)
                {
                    if (Closes(lines[i])) return true;
                }

                return false;
            }

            private bool Closes(string line)
            {
                var match = FenceRe.Match(line);
                if (!match.Success) return false;

                var run = match.Groups[1].Value;
                return run[0] == _mark && run.Length >= _length && match.Groups[2].Value.Trim().Length == 0;
            }

            public void Feed(string line)
            {
                var match = FenceRe.Match(line);
                if (!match.Success) return;

                var run = match.Groups[1].Value;
                var rest = match.Groups[2].Value;

                if (IsOpen)
                {
                    if (Closes(line)) _length = 0;
                    return;
                }

                // ` のフェンスは情報文字列に ` を含められない。
                if (run[0] == '`' && rest.IndexOf('`') >= 0) return;

                _mark = run[0];
                _length = run.Length;
            }
        }

        // =====================================================================
        // 小物
        // =====================================================================

        /// <summary>
        /// 保存できないときの逃げ道。同じフォルダに、だめならドキュメントの下に別名で書き出し、そのパスを返す。
        /// 次の起動で消す場所の文書（WordPress の記事。GoneNextStart）は、初めからドキュメントの下に、添付フォルダと一緒に書き出す。
        /// 外部の変更で保存を止めたときも、こちらの編集はここに残る。書けなければ null。
        /// </summary>
        public string SaveRecoveryCopy()
        {
            return WriteRecovery(_filePath, ".recovered-", Encode(Serialize(true), _hadBom));
        }

        /// <summary>
        /// 行き先の無くなったページの画面の内容を、別名で書き出す。書き出した場所を返す。書けなければ null。
        /// 元のファイルの隣に、だめならドキュメントの下に置く。
        /// </summary>
        public static string SaveLostText(string filePath, string text)
        {
            return WriteRecovery(filePath, ".lost-", Encode(text ?? string.Empty, false));
        }

        /// <summary>次の起動で消す場所の文書か（アプリが決める。WordPress の記事の一時フォルダ）。そこの文書の逃げ道は、隣に書かない。</summary>
        public static Func<string, bool> GoneNextStart;

        /// <summary>隣に書けない・書かないときの逃げ道の置き場（null ならドキュメントの下の「Tsuzuri Recovered」。試験が替える）。</summary>
        public static string RecoveryFolder;

        private static string WriteRecovery(string filePath, string tag, byte[] data)
        {
            var name = string.IsNullOrEmpty(filePath) ? "無題" : Path.GetFileNameWithoutExtension(filePath);
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var elsewhere = RecoveryFolder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Tsuzuri Recovered");

            // 次の起動で消す場所の文書（WordPress の記事）は、隣に書くと逃げ道ごと消える（2026-12-08 のレビュー）。
            // 消えない置き場に、その文書だけのフォルダ（名前-日時）を作って書き、添付フォルダ（.名前.md）も同じ名前で一緒に写す（本文の相対のリンクがそのまま開ける）
            var gone = false;
            try
            {
                gone = !string.IsNullOrEmpty(filePath) && GoneNextStart != null && GoneNextStart(filePath);
            }
            catch (Exception)
            {
            }

            var folders = new List<string>();
            if (gone)
            {
                var own = Path.Combine(elsewhere, name + "-" + stamp);
                for (var n = 2; Directory.Exists(own); n++) own = Path.Combine(elsewhere, name + "-" + stamp + "-" + n);
                folders.Add(own);
                // ドキュメントに書けない（共有に移してあって今は見えないなど）ときは、手元の同期の外へ。それもだめなら、次の起動までは残る隣へ（2026-12-08 のレビュー）
                folders.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Tsuzuri", "recovered", name + "-" + stamp));
                folders.Add(Path.GetDirectoryName(filePath));
            }
            else
            {
                if (!string.IsNullOrEmpty(filePath)) folders.Add(Path.GetDirectoryName(filePath));
                folders.Add(elsewhere);
            }

            foreach (var folder in folders)
            {
                try
                {
                    Directory.CreateDirectory(folder);

                    // 拡張子は元のまま（テキストファイルの逃げ道を .md にしない。2026-11-21）。中身はいつも UTF-8
                    var extension = IsPlainText(filePath) ? Path.GetExtension(filePath) : ".md";
                    var path = Path.Combine(folder, name + tag + stamp + extension);
                    for (var n = 2; File.Exists(path); n++)
                        path = Path.Combine(folder, name + tag + stamp + "-" + n + extension);

                    WriteAtomically(path, data);
                    if (gone && !string.Equals(folder, Path.GetDirectoryName(filePath), StringComparison.OrdinalIgnoreCase)) CopyAttachments(filePath, folder);
                    return path;
                }
                catch (Exception)
                {
                    // 次の候補へ。
                }
            }

            return null;
        }

        /// <summary>文書の添付フォルダ（隣の「.ファイル名」。Attachments.FolderOf と同じ決まり）を、同じ名前で folder の下に写す。写せないファイルは飛ばす（本文は書けているので、逃げ道は成り立つ）。</summary>
        private static void CopyAttachments(string filePath, string folder)
        {
            try
            {
                var from = Path.Combine(Path.GetDirectoryName(filePath), "." + Path.GetFileName(filePath));
                if (!Directory.Exists(from)) return;
                var to = Path.Combine(folder, Path.GetFileName(from));
                foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        // 中の .git（履歴など）は写さない（多くて時間がかかる。本文と画像が残ればよい）
                        if (file.IndexOf(Path.DirectorySeparatorChar + ".git" + Path.DirectorySeparatorChar, from.Length - 1, StringComparison.OrdinalIgnoreCase) >= 0) continue;
                        var target = Path.Combine(to, file.Substring(from.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                        Directory.CreateDirectory(Path.GetDirectoryName(target));
                        File.Copy(file, target, false);
                    }
                    catch (Exception)
                    {
                    }
                }
            }
            catch (Exception)
            {
            }
        }

        /// <summary>
        /// 保存する中身のバイト列。読んだ文字コードのまま（Shift_JIS で読んだテキストファイルは Shift_JIS）。
        /// Shift_JIS で書けない文字（絵文字・一部の漢字など）があれば、? に置き換えずに投げる（保存をやめる。画面の内容は残る）。
        /// </summary>
        private byte[] EncodeForSave(string text)
        {
            if (!_shiftJis) return Encode(text, _hadBom);

            try
            {
                return ShiftJis().GetBytes(text);
            }
            catch (EncoderFallbackException ex)
            {
                var bad = ex.CharUnknown != '\0' ? ex.CharUnknown.ToString() : (ex.CharUnknownHigh.ToString() + ex.CharUnknownLow);
                throw new IOException("このファイルは Shift_JIS なので、Shift_JIS で書けない文字「" + bad + "」があるうちは保存できません。その文字を消すか、別の文字にしてください。");
            }
        }

        private static byte[] Encode(string text, bool bom)
        {
            var encoding = new UTF8Encoding(bom);
            var preamble = encoding.GetPreamble();
            var body = encoding.GetBytes(text);

            var data = new byte[preamble.Length + body.Length];
            Buffer.BlockCopy(preamble, 0, data, 0, preamble.Length);
            Buffer.BlockCopy(body, 0, data, preamble.Length, body.Length);

            return data;
        }

        /// <summary>
        /// 一時ファイルに書いてから置き換える（SafeFile。2026-11-28。同期のアプリが握っていれば待ってやり直す。中身が同じなら書かない）。
        /// 直接上書きすると、書き込み中に中断されたときに元の内容も失われる。
        /// 置き換える前にディスクまで書き切る。書き切る前に置き換えると、
        /// 電源が落ちたときに中身の無いファイルが残ることがある。
        /// </summary>
        /// <param name="beforeReplace">一時ファイルを書き終えて、元のファイルを置き換える直前に呼ぶ。投げたら一時ファイルを消して置き換えない。</param>
        internal static void WriteAtomically(string path, byte[] data, Action beforeReplace = null)
        {
            SafeFile.Write(path, stream =>
            {
                stream.Write(data, 0, data.Length);
                var file = stream as FileStream;
                if (file != null) file.Flush(true);
                else stream.Flush();

                // SafeFile は、ここから戻ってから置き換える。投げれば一時ファイルを消して、置き換えない
                if (beforeReplace != null) beforeReplace();
            });
        }

        private static bool HasUtf8Bom(byte[] bytes)
        {
            return bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        }
    }
}
