using System;
using System.Text;

namespace Tsuzuri.Remote
{
    /// <summary>
    /// 端末の対話のシェルから届く出力（VT の列。色・カーソルの動き・行の書き直しが混ざる）を、読める文にする（2026-12-15）。
    /// 画面をそのまま再現はしない。行を上から順に並べる: 色などの飾りは捨て、行の頭に戻って書き直したもの（進み具合の表示など）は書き直したあとの形にし、
    /// カーソルを別の行へ動かす指示は改行にする。Windows の ConPTY は空白の並びを「カーソルを右へ」で送るので、それは空白に戻す。
    /// 画面に頼らない（tools/mesh-check で確かめる）。1 つのスレッドから使う。
    /// </summary>
    public sealed class MeshTerminalText
    {
        private readonly StringBuilder _done = new StringBuilder();
        private readonly StringBuilder _line = new StringBuilder();
        private int _column;
        private int _row = -1;
        private int _blank;

        // 読みかけの指示（ESC から終わりの字まで。届いた分の切れ目をまたぐ）
        private int _state;   // 0 = 字・1 = ESC のあと・2 = CSI・3 = OSC・4 = OSC の中の ESC・5 = ESC のあとの 1 字を捨てる
        private readonly StringBuilder _args = new StringBuilder();

        /// <summary>済んだ行（改行で終わる）。Take で取り出すと空になる。</summary>
        public int DoneLength
        {
            get { return _done.Length; }
        }

        /// <summary>書きかけの行（改行がまだ届いていない。プロンプトなど）。終わりの空白は除く。</summary>
        public string Pending
        {
            get { return _line.ToString().TrimEnd(); }
        }

        /// <summary>済んだ行を取り出す（取り出した分は消える）。</summary>
        public string Take()
        {
            var text = _done.ToString();
            _done.Clear();
            return text;
        }

        public void Feed(string text)
        {
            foreach (var c in text ?? string.Empty) Feed(c);
        }

        private void Feed(char c)
        {
            switch (_state)
            {
                case 1:
                    if (c == '[') { _state = 2; _args.Clear(); }
                    else if (c == ']' || c == 'P' || c == '_' || c == '^') _state = 3;
                    else if (c == '(' || c == ')' || c == '#' || c == '%') _state = 5;
                    else _state = 0;   // ESC と 1 字の指示（ESC =・ESC > など）は捨てる
                    return;
                case 2:
                    if (c >= 0x40 && c <= 0x7E) { _state = 0; Csi(c, _args.ToString()); }
                    else if (c == '\u001b') _state = 1;
                    else if (_args.Length < 64) _args.Append(c);
                    return;
                case 3:
                    if (c == '\u0007') _state = 0;
                    else if (c == '\u001b') _state = 4;
                    return;
                case 4:
                    _state = c == '\\' ? 0 : c == '\u001b' ? 4 : 3;
                    return;
                case 5:
                    _state = 0;
                    return;
            }
            switch (c)
            {
                case '\u001b': _state = 1; return;
                case '\r': _column = 0; return;
                case '\n': NewLine(); return;
                case '\b': if (_column > 0) _column--; return;
                case '\t': Put(' '); while (_column % 8 != 0) Put(' '); return;
                case '\u0007': return;
            }
            if (c < 0x20 || c == 0x7F) return;
            Put(c);
        }

        private void Put(char c)
        {
            while (_line.Length < _column) _line.Append(' ');
            if (_column < _line.Length) _line[_column] = c;
            else _line.Append(c);
            _column++;
        }

        private void NewLine()
        {
            var line = _line.ToString().TrimEnd();
            _line.Clear();
            _column = 0;
            if (_row >= 0) _row++;
            // 空の行は 2 つまで（画面の書き直しで空の行が並ぶ）
            if (line.Length == 0)
            {
                if (++_blank > 2) return;
            }
            else _blank = 0;
            _done.Append(line).Append('\n');
        }

        private static int Number(string text, int fallback)
        {
            int value;
            return int.TryParse(text, out value) && value > 0 ? value : fallback;
        }

        private void Csi(char final, string args)
        {
            switch (final)
            {
                case 'C':   // 右へ（ConPTY は空白の並びをこれで送る）
                    _column += Math.Min(Number(args, 1), 500);
                    break;
                case 'D':
                    _column = Math.Max(0, _column - Number(args, 1));
                    break;
                case 'G':
                    _column = Math.Min(Number(args, 1), 500) - 1;
                    break;
                case 'H':
                case 'f':
                {
                    var parts = args.Split(';');
                    var row = Number(parts[0], 1);
                    var column = Math.Min(Number(parts.Length > 1 ? parts[1] : string.Empty, 1), 500);
                    // 別の行へ動いたら、書きかけの行を済ませる（同じ行の中なら、その場の書き直し）
                    if (row != _row && (_line.Length > 0 || _row >= 0 && row > _row)) NewLine();
                    _row = row;
                    _column = column - 1;
                    break;
                }
                case 'd':
                {
                    var row = Number(args, 1);
                    if (row != _row && (_line.Length > 0 || _row >= 0 && row > _row)) NewLine();
                    _row = row;
                    break;
                }
                case 'A':
                case 'B':
                case 'E':
                case 'F':
                    // 上下へ動いたら、書きかけの行を済ませる（上の行の書き直しは、新しい行として並ぶ）
                    if (_line.Length > 0) NewLine();
                    if (_row >= 0) _row += (final == 'A' || final == 'F' ? -1 : 1) * Number(args, 1) - 1;
                    if (final == 'E' || final == 'F') _column = 0;
                    break;
                case 'J':   // 画面を消す
                    if (_line.Length > 0 && args != "0" && args.Length > 0) NewLine();
                    break;
                case 'K':   // 行を消す（カーソルから右。0 か無し）
                    if (args.Length == 0 || args == "0")
                    {
                        if (_column < _line.Length) _line.Length = _column;
                    }
                    else if (args == "2") _line.Clear();
                    break;
                case 'X':   // 何字か消す（空白にする）
                {
                    var count = Math.Min(Number(args, 1), 500);
                    for (var i = 0; i < count && _column + i < _line.Length; i++) _line[_column + i] = ' ';
                    break;
                }
            }
        }
    }
}
