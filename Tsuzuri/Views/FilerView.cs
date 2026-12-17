using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Tsuzuri.Markdown;

namespace Tsuzuri.Views
{
    /// <summary>
    /// 添付を本文へドラッグするための、ファイラー（SPEC 9章）。
    ///
    /// ランチャーと1つの画面に並べ、その右側に置く（MainWindow の LauncherHost の FilerHost）。その画面は本文の左下のランチャーのつまみ（2026-11-24）で
    /// 本文の場所いっぱいに重ねて出し入れする（2026-11-20。前は上半分、その前は右のサイドパネルに常に置いていた）。
    /// フォルダの木でも、作業フォルダの登録でもない（SPEC 1章。フォルダの登録はランチャー）。
    /// できるのは探すこと、ドラッグ、開くこと（Markdown はこのエディタで、ほかは既定のアプリで）と、
    /// 右クリックでの作成・名前の変更・削除（2026-10-12）。
    /// 2026-12-16 から、ランチャーのウィンドウに左右 2 つ並べる（2 列のファイラー。利用者の頼み）。クリックは選ぶ（Ctrl・Shift でいくつも）、
    /// ダブルクリックで開く・中へ。並べ替え（名前・日付）と、一覧・サムネイルの切り替えを持ち、下の段のボタンで、選んだものを相手の列へコピー・移動する
    /// （運ぶ中身は FileTransfer。相手の列は知らず、TransferRequested で親に頼む。MainWindow.Overlays.cs）。
    /// 見ているフォルダが git の管理の中なら、行の右端に git の状態の印を付ける（2026-11-24。FilerGit）。
    /// </summary>
    public sealed class FilerView : DockPanel
    {
        /// <summary>検索で並べる件数の上限。</summary>
        private const int MaxResults = 300;

        /// <summary>検索で潜るフォルダの深さと数の上限。共有ドライブの深い木で固まらないように。</summary>
        private const int MaxDepth = 8;
        private const int MaxFolders = 5000;

        private sealed class Found
        {
            public string Path;
            public bool IsFolder;
        }

        private sealed class SearchResult
        {
            public readonly List<Found> Items = new List<Found>();
            public bool Truncated;
        }

        private readonly Action<string> _status;
        private readonly Action<string> _openDocument;
        private readonly Func<string, bool> _createDocument;
        private readonly Func<string, bool> _isInUse;
        private readonly Func<string, string, bool, string> _renamed;

        /// <summary>右の列か（下の段のボタンの並びと矢印の向きが変わる）。</summary>
        private readonly bool _right;

        /// <summary>一覧の 1 つ（行かサムネイル）。</summary>
        private sealed class Entry
        {
            public string Path;
            public bool IsFolder;
            public Border Row;
            public TextBlock Label;
        }

        /// <summary>今の一覧に出しているもの（並びの順）。</summary>
        private readonly List<Entry> _entries = new List<Entry>();

        /// <summary>選んでいるもの（パス）。フォルダを移ると空にし、読み直しでは同じものに付け直す。</summary>
        private readonly HashSet<string> _selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Shift で範囲を選ぶときの起点。</summary>
        private string _anchor;

        /// <summary>いくつも選んでいるうちの 1 つを押した（動かさずに離したら、それだけを選ぶ。動かしたら全部をドラッグする）。</summary>
        private string _collapse;

        /// <summary>行を押した（何も無い所を押したのと見分ける）。</summary>
        private bool _rowPressed;

        // 並べ替え（2026-12-16）。日付は更新日時。どちらでもフォルダが先
        private bool _byDate;
        private bool _descending;
        private bool _thumbnails;
        private readonly Button _sortName;
        private readonly Button _sortDate;
        private readonly Button _viewToggle;

        /// <summary>サムネイルを作る回の番号（一覧を作り直したら進める。古い回の絵は捨てる）。</summary>
        private volatile int _thumbRun;

        // 下の段（相手の移し先の表示と、ボタン）
        private readonly TextBlock _targetText = new TextBlock();
        private readonly Button _renameButton;
        private readonly Button _deleteButton;
        private readonly Button _copyButton;
        private readonly Button _moveButton;
        private readonly Border _addressArea = new Border();
        private string _busy;
        private string _target;

        // 名前を打っている欄（新しく作る・名前を変える）。打っていなければ null。
        private FrameworkElement _naming;


        private readonly TextBox _searchBox = new TextBox();
        private readonly TextBox _address = new TextBox();
        private readonly StackPanel _list = new StackPanel();
        private readonly ScrollViewer _scroll = new ScrollViewer();
        private readonly DispatcherTimer _searchDelay = new DispatcherTimer();

        private string _folder;
        private CancellationTokenSource _searching;

        // ドラッグの始まりを見分けるため。押しただけでは始めない。
        private Point _dragStart;
        private string _dragPath;

        /// <param name="status">ステータスバーへの知らせ。</param>
        /// <param name="openDocument">Markdown ファイルをこのエディタで開く。</param>
        /// <param name="createDocument">そのパスに Markdown ファイル（# 名前 の1行）を作って開く。作れたら true。</param>
        /// <param name="isInUse">
        /// そのファイル（フォルダならその中のどれか）をエディタで開いているか。開いていれば名前の変更・削除をさせない
        /// （外で変えると、エディタが保存先を失うため）。
        /// </param>
        /// <param name="renamed">
        /// 名前を変えたあとに呼ぶ（変える前のパス・変えたあとのパス・フォルダか）。エディタが覚えているパス（ランチャー・前回のファイル・画面の覚え）を直す。
        /// 知らせに足す文を返す（無ければ null）。
        /// </param>
        /// <param name="right">右の列なら true（下の段のボタンの並びと矢印が左向きになる）。</param>
        public FilerView(Action<string> status, Action<string> openDocument, Func<string, bool> createDocument,
            Func<string, bool> isInUse, Func<string, string, bool, string> renamed, bool right)
        {
            _right = right;
            _status = status;
            _openDocument = openDocument;
            _createDocument = createDocument;
            _isInUse = isInUse;
            _renamed = renamed;

            LastChildFill = true;
            Background = Theme.Background;
            System.Windows.Documents.TextElement.SetForeground(this, Theme.Text);

            // フォルダの登録はランチャーで行う（SPEC 4章）。ここには持たない。
            // ファイルの作成・名前の変更・削除は、右クリックのメニューで行う（2026-10-12。SPEC 9章）。

            // --- アドレス。直接打って Enter で移る。↑ で親へ ---
            // 矢印は Windows のアイコン用フォント（上 E74A）。文字の ↑ は小さく描くと潰れて見えた（2026-10-16）。
            var up = CreateIconButton("\uE74A", "親のフォルダへ");
            up.Click += delegate { GoUp(); };
            DockPanel.SetDock(up, Dock.Left);

            // ここで足りないことはエクスプローラーで行う（SPEC 9章）。
            // エクスプローラーで開いて作業し、戻ったら「更新」で読み直す。アドレスの欄を狭めないよう、文字でなくアイコンにする。
            // 字は「新しいウィンドウで開く」（四角から矢印が出る形）。エクスプローラーの絵（EC50）は細かく、小さいとつぶれたため。
            var explorer = CreateIconButton("\uE8A7", "このフォルダをエクスプローラーで開く");
            explorer.Click += delegate { OpenInExplorer(); };
            DockPanel.SetDock(explorer, Dock.Right);

            var reload = CreateIconButton("\uE72C", "最新の状態に読み直す");
            reload.Click += delegate { Reload(); };
            DockPanel.SetDock(reload, Dock.Right);

            _address.BorderThickness = new Thickness(0);
            _address.Background = Brushes.Transparent;
            _address.Foreground = Theme.Text;
            _address.CaretBrush = Theme.Text;
            _address.SelectionBrush = Theme.Selection;
            _address.FontSize = 12;
            _address.VerticalContentAlignment = VerticalAlignment.Center;
            _address.Margin = new Thickness(6, 0, 0, 0);
            _address.ToolTip = "フォルダのパスを打って Enter で移る（ファイルのパスならそのフォルダへ）";
            _address.PreviewKeyDown += OnAddressKeyDown;

            // 移らずにほかへ行ったら、今のフォルダの表示に戻す。打ちかけのまま残すと、今どこにいるか分からなくなる。
            _address.LostKeyboardFocus += delegate
            {
                _address.Text = _folder ?? string.Empty;
                ShowAddressEnd();
            };
            _address.SizeChanged += delegate { if (!_address.IsKeyboardFocused) ShowAddressEnd(); };

            // 行は段の高さいっぱいに置く（検索の行と同じ。前は行を縦の中央に置いていて、欄の字の下が切れた。2026-12-16 利用者の指摘）
            var addressRow = new DockPanel();
            addressRow.Margin = new Thickness(8, 0, 8, 0);
            up.VerticalAlignment = explorer.VerticalAlignment = reload.VerticalAlignment = VerticalAlignment.Center;
            _address.Padding = new Thickness(0);
            addressRow.Children.Add(up);
            addressRow.Children.Add(explorer);   // DockPanel は先に足したものが右端に付く
            addressRow.Children.Add(reload);
            addressRow.Children.Add(_address);

            // エディタの上端の段（検索欄）と同じ高さ。隣り合う段の下の線を一直線にそろえる（SPEC 16章）。
            var addressArea = _addressArea;
            addressArea.Height = 32;
            addressArea.BorderBrush = Theme.Divider;
            addressArea.BorderThickness = new Thickness(0, 0, 0, 1);
            addressArea.Child = addressRow;
            DockPanel.SetDock(addressArea, Dock.Top);
            Children.Add(addressArea);

            // --- 検索欄。今のフォルダとその下を、名前で探す ---
            // エディタの検索欄（MarkdownView）と同じ作り（2026-10-14）。高さ 32px の段の左に薄い「検索」、その右に枠の無い入力欄、
            // 下に区切り線。前は角の丸い枠に虫眼鏡と薄い案内を出していたが、エディタと見た目がそろわなかった。
            var searchLabel = new TextBlock();
            searchLabel.Text = "検索";
            searchLabel.FontSize = 12;
            searchLabel.Foreground = Theme.Muted;
            searchLabel.VerticalAlignment = VerticalAlignment.Center;
            searchLabel.Margin = new Thickness(4, 0, 10, 0);
            DockPanel.SetDock(searchLabel, Dock.Left);

            _searchBox.BorderThickness = new Thickness(0);
            _searchBox.Background = Brushes.Transparent;
            _searchBox.Foreground = Theme.Text;
            _searchBox.CaretBrush = Theme.Text;
            _searchBox.SelectionBrush = Theme.Selection;
            _searchBox.FontSize = 13;
            _searchBox.Padding = new Thickness(0);
            _searchBox.VerticalContentAlignment = VerticalAlignment.Center;
            _searchBox.ToolTip = "今のフォルダとその下を、ファイル名で探す（空白で区切ると全部を含むもの）";
            _searchBox.TextChanged += delegate
            {
                _searchDelay.Stop();
                _searchDelay.Start();
            };

            // 並べ替え（名前・日付）と、一覧・サムネイルの切り替え（2026-12-16）。アドレスの欄を狭めないよう、検索の行の右に置く。
            // 今の並びのほうだけ明るく、矢印を付ける。今の並びを押すと昇順・降順を入れ替え、もう一方を押すと切り替える（名前は昇順、日付は新しい順から）
            _sortName = CreateButton("名前", "名前の順に並べる（もう一度押すと逆順）");
            _sortName.Click += delegate { SetSort(false); };
            _sortDate = CreateButton("日付", "更新日時の順に並べる（新しい順から。もう一度押すと逆順）");
            _sortDate.Click += delegate { SetSort(true); };
            _viewToggle = CreateIconButton("\uF0E2", "サムネイルで並べる");
            _viewToggle.Click += delegate
            {
                _thumbnails = !_thumbnails;
                PaintSort();
                Reload();
                var changed = ViewChanged;
                if (changed != null) changed();
            };
            DockPanel.SetDock(_viewToggle, Dock.Right);
            DockPanel.SetDock(_sortDate, Dock.Right);
            DockPanel.SetDock(_sortName, Dock.Right);
            _sortName.VerticalAlignment = _sortDate.VerticalAlignment = _viewToggle.VerticalAlignment = VerticalAlignment.Center;

            var searchRow = new DockPanel();
            searchRow.Margin = new Thickness(8, 0, 8, 0);
            searchRow.Children.Add(searchLabel);
            searchRow.Children.Add(_viewToggle);   // DockPanel は先に足したものが右端に付く
            searchRow.Children.Add(_sortDate);
            searchRow.Children.Add(_sortName);
            searchRow.Children.Add(_searchBox);
            PaintSort();

            var searchArea = new Border();
            searchArea.Height = 32;
            searchArea.BorderBrush = Theme.Divider;
            searchArea.BorderThickness = new Thickness(0, 0, 0, 1);
            searchArea.Child = searchRow;
            searchArea.Background = Brushes.Transparent;
            searchArea.Cursor = Cursors.IBeam;
            searchArea.MouseLeftButtonDown += delegate { _searchBox.Focus(); };   // 「検索」の文字や余白を押しても打てるように

            DockPanel.SetDock(searchArea, Dock.Top);
            Children.Add(searchArea);

            _searchDelay.Interval = TimeSpan.FromMilliseconds(200);
            _searchDelay.Tick += delegate
            {
                _searchDelay.Stop();
                Refresh();
            };

            // --- 下の段（2026-12-16）。上の行に相手の列の移し先、下の行にボタン ---
            // 送るボタン（コピー・移動）は相手の列の側の端に寄せ、矢印も相手へ向ける。対象は、この列で選んでいるもの
            _renameButton = CreateButton("名前を変更", "選んでいる 1 つの名前を変える");
            _renameButton.Click += delegate { RenameSelected(); };
            _deleteButton = CreateButton("削除", "選んでいるものを削除する（確かめてから、ごみ箱へ）");
            _deleteButton.Click += delegate { DeleteSelected(); };
            _copyButton = CreateButton(null, "選んでいるものを、相手の列の移し先へコピーする（同じ名前があっても上書きしない）");
            _copyButton.Content = WithArrow("コピー", _right ? ArrowLeft : ArrowRight, _right);
            _copyButton.Click += delegate { RequestTransfer(false); };
            _moveButton = CreateButton(null, "選んでいるものを、相手の列の移し先へ移す（同じ名前があっても上書きしない）");
            _moveButton.Content = WithArrow("移動", _right ? ArrowLeft : ArrowRight, _right);
            _moveButton.Click += delegate { RequestTransfer(true); };

            var own = new StackPanel { Orientation = Orientation.Horizontal };
            own.Children.Add(_renameButton);
            own.Children.Add(_deleteButton);
            var send = new StackPanel { Orientation = Orientation.Horizontal };
            send.Children.Add(_copyButton);
            send.Children.Add(_moveButton);
            foreach (var button in new[] { _renameButton, _deleteButton, _copyButton, _moveButton }) button.Margin = new Thickness(2, 0, 2, 0);
            DockPanel.SetDock(own, _right ? Dock.Right : Dock.Left);
            DockPanel.SetDock(send, _right ? Dock.Left : Dock.Right);
            var buttons = new DockPanel { LastChildFill = false, Margin = new Thickness(6, 2, 6, 5) };
            buttons.Children.Add(own);
            buttons.Children.Add(send);

            _targetText.FontSize = 11;
            _targetText.Foreground = Theme.Muted;
            _targetText.TextTrimming = TextTrimming.CharacterEllipsis;
            _targetText.Margin = new Thickness(10, 4, 10, 1);
            _targetText.HorizontalAlignment = _right ? HorizontalAlignment.Left : HorizontalAlignment.Right;

            var bottom = new StackPanel();
            bottom.Children.Add(_targetText);
            bottom.Children.Add(buttons);
            var bottomArea = new Border();
            bottomArea.BorderBrush = Theme.Divider;
            bottomArea.BorderThickness = new Thickness(0, 1, 0, 0);
            bottomArea.Child = bottom;
            DockPanel.SetDock(bottomArea, Dock.Bottom);
            Children.Add(bottomArea);
            PaintButtons();

            // この列を触ったら知らせる（親が「最後に触った列」を覚える。ランチャーのフォルダはその列で開く）
            PreviewMouseDown += delegate
            {
                var touched = Touched;
                if (touched != null) touched();
            };

            // --- 一覧 ---
            _scroll.Content = _list;

            // 何も無いところを押したら、選択を外す
            _scroll.MouseLeftButtonDown += delegate
            {
                if (_rowPressed)
                {
                    _rowPressed = false;
                    return;
                }
                Select(null);
            };

            // 何も無いところの右クリックで、作るメニューを出す（行の右クリックは行のメニュー）。
            _scroll.Background = Brushes.Transparent;
            _scroll.MouseRightButtonUp += (sender, e) =>
            {
                if (e.Handled) return;
                e.Handled = true;
                ShowMenu(null, false, null);
            };
            _scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            _scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            Children.Add(_scroll);
        }

        /// <summary>見ているフォルダが変わった（2026-11-05。アプリで1つの「最後に見たフォルダ」として、すぐ app.json に覚える）。</summary>
        public event Action<string> FolderChanged;

        /// <summary>この列を触った（押した）。</summary>
        public event Action Touched;

        /// <summary>選んでいるもの・見ているフォルダが変わった（相手の列の「移し先」の表示を書き直すため）。</summary>
        public event Action SelectionChanged;

        /// <summary>選んでいるものを相手の列へ運んでほしい（移動なら true、コピーなら false）。</summary>
        public event Action<bool> TransferRequested;

        /// <summary>並べ替え・表示の形（一覧・サムネイル）を変えた（覚えるため）。</summary>
        public event Action ViewChanged;

        /// <summary>この列でファイルを作った・名前を変えた・消した（相手の列が同じ所を見ていれば読み直すため）。</summary>
        public event Action FilesChanged;

        /// <summary>今表示しているフォルダ。</summary>
        public string Folder
        {
            get { return _folder; }
        }

        /// <summary>選んでいるもの（一覧の並びの順）。</summary>
        public List<string> SelectedPaths
        {
            get { return _entries.Where(entry => _selected.Contains(entry.Path)).Select(entry => entry.Path).ToList(); }
        }

        /// <summary>
        /// この列が受けるときの移し先。フォルダを 1 つだけ選んでいればそのフォルダ、それ以外は今見ているフォルダ。
        /// </summary>
        public string TargetFolder
        {
            get
            {
                if (_selected.Count == 1)
                {
                    var only = _entries.FirstOrDefault(entry => _selected.Contains(entry.Path));
                    if (only != null && only.IsFolder) return only.Path;
                }
                return _folder;
            }
        }

        /// <summary>並べ替え（"name"・"name-desc"・"date"（新しい順）・"date-asc"）。app.json に覚える形。</summary>
        public string Sort
        {
            get { return _byDate ? (_descending ? "date" : "date-asc") : (_descending ? "name-desc" : "name"); }
            set
            {
                _byDate = value != null && value.StartsWith("date", StringComparison.Ordinal);
                _descending = value == "date" || value == "name-desc";
                PaintSort();
            }
        }

        /// <summary>サムネイルで並べるか。</summary>
        public bool Thumbnails
        {
            get { return _thumbnails; }
            set
            {
                _thumbnails = value;
                PaintSort();
            }
        }

        /// <summary>最後に触った列か（アドレスの段の下の線を青くする）。</summary>
        public void SetActive(bool active)
        {
            _addressArea.BorderBrush = active ? ResourceBrush("AccentBrush") : Theme.Divider;
        }

        /// <summary>相手の列の移し先を、下の段に出す（左の列は「右: 名前 →」、右の列は「← 左: 名前」）。</summary>
        public void SetTarget(string folder)
        {
            _target = folder;
            PaintTarget();
        }

        /// <summary>コピー・移動の最中（「コピー中…」など。ボタンは押せない）。終わったら null。</summary>
        public void SetBusy(string busy)
        {
            _busy = busy;
            PaintTarget();
            PaintButtons();
        }

        private void PaintTarget()
        {
            if (_busy != null)
            {
                _targetText.Text = _busy;
                _targetText.ToolTip = null;
                return;
            }
            var name = string.IsNullOrEmpty(_target) ? "—" : Path.GetFileName(_target.TrimEnd('\\', '/'));
            if (string.IsNullOrEmpty(name)) name = _target;   // ドライブの根
            // 矢印はアイコン用フォントで（左の列は「右: 名前 →」、右の列は「← 左: 名前」）
            _targetText.Inlines.Clear();
            var arrow = new System.Windows.Documents.Run(_right ? ArrowLeft : ArrowRight) { FontFamily = IconFont, FontSize = 9 };
            if (_right)
            {
                _targetText.Inlines.Add(arrow);
                _targetText.Inlines.Add(new System.Windows.Documents.Run("  左: " + name));
            }
            else
            {
                _targetText.Inlines.Add(new System.Windows.Documents.Run("右: " + name + "  "));
                _targetText.Inlines.Add(arrow);
            }
            _targetText.ToolTip = string.IsNullOrEmpty(_target) ? null
                : "コピー・移動の先（相手の列でフォルダを 1 つだけ選んでいればそのフォルダ、それ以外は相手の列で見ているフォルダ）" + Environment.NewLine + _target;
        }

        /// <summary>選んでいる数に合わせて、下の段のボタンを押せる・押せないにする。</summary>
        private void PaintButtons()
        {
            var count = _selected.Count;
            var free = _busy == null;
            _renameButton.IsEnabled = free && count == 1;
            _deleteButton.IsEnabled = free && count > 0;
            _copyButton.IsEnabled = free && count > 0;
            _moveButton.IsEnabled = free && count > 0;
        }

        private void RequestTransfer(bool move)
        {
            if (_selected.Count == 0) return;
            CancelRename();
            var requested = TransferRequested;
            if (requested != null) requested(move);
        }

        // =====================================================================
        // 並べ替えと表示の形（2026-12-16）
        // =====================================================================

        /// <summary>並べ替えのボタンを押した。今の並びなら昇順・降順を入れ替え、もう一方なら切り替える（名前は昇順、日付は新しい順から）。</summary>
        private void SetSort(bool byDate)
        {
            if (_byDate == byDate) _descending = !_descending;
            else
            {
                _byDate = byDate;
                _descending = byDate;
            }
            PaintSort();
            Reload();
            var changed = ViewChanged;
            if (changed != null) changed();
        }

        private void PaintSort()
        {
            if (_sortName == null) return;
            var arrow = _descending ? ArrowDown : ArrowUp;
            _sortName.Content = WithArrow("名前", _byDate ? null : arrow, false);
            _sortDate.Content = WithArrow("日付", _byDate ? arrow : null, false);
            _sortName.Foreground = _byDate ? Theme.Muted : Theme.Text;
            _sortDate.Foreground = _byDate ? Theme.Text : Theme.Muted;
            _sortName.FontWeight = _byDate ? FontWeights.Normal : FontWeights.SemiBold;
            _sortDate.FontWeight = _byDate ? FontWeights.SemiBold : FontWeights.Normal;
            // 押すと切り替わる先の絵を出す（一覧のときはマス目、サムネイルのときは行）
            _viewToggle.Content = _thumbnails ? "\uEA37" : "\uF0E2";
            _viewToggle.ToolTip = _thumbnails ? "一覧で並べる" : "サムネイルで並べる";
        }

        /// <summary>エクスプローラーと同じ名前の比べ方（数字は数として。大文字小文字を区別しない）。</summary>
        [System.Runtime.InteropServices.DllImport("shlwapi.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern int StrCmpLogicalW(string a, string b);

        private int Compare(FileSystemInfo a, FileSystemInfo b)
        {
            var result = 0;
            if (_byDate) result = a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc);
            if (result == 0) return _byDate ? StrCmpLogicalW(a.Name, b.Name) : (_descending ? -1 : 1) * StrCmpLogicalW(a.Name, b.Name);   // 日付が同じなら名前の順
            return _descending ? -result : result;
        }

        // =====================================================================
        // 選ぶ（2026-12-16）
        // =====================================================================

        /// <summary>それだけを選ぶ（null なら何も選ばない）。</summary>
        private void Select(string path)
        {
            if (path == null && _selected.Count == 0) return;
            _selected.Clear();
            if (path != null) _selected.Add(path);
            _anchor = path;
            SelectionMoved();
        }

        /// <summary>起点からそこまでを選ぶ（Shift）。</summary>
        private void SelectRange(string from, string to)
        {
            var start = _entries.FindIndex(entry => string.Equals(entry.Path, from, StringComparison.OrdinalIgnoreCase));
            var end = _entries.FindIndex(entry => string.Equals(entry.Path, to, StringComparison.OrdinalIgnoreCase));
            if (start < 0 || end < 0)
            {
                Select(to);
                return;
            }
            _selected.Clear();
            for (var index = Math.Min(start, end); index <= Math.Max(start, end); index++) _selected.Add(_entries[index].Path);
            SelectionMoved();
        }

        /// <summary>選択が変わった。行を塗り直し、ボタンを直し、親に知らせる。</summary>
        private void SelectionMoved()
        {
            foreach (var entry in _entries) Paint(entry);
            PaintButtons();
            var changed = SelectionChanged;
            if (changed != null) changed();
        }

        private void Paint(Entry entry)
        {
            entry.Row.Background = _selected.Contains(entry.Path) ? ResourceBrush("SelectionFill")
                : entry.Row.IsMouseOver ? ResourceBrush("HoverFill") : Brushes.Transparent;
        }

        /// <summary>一覧を空にする（行の覚えも）。</summary>
        private void ClearList()
        {
            _thumbRun++;
            _list.Children.Clear();
            _entries.Clear();
        }

        /// <summary>一覧を作り直したあと。無くなったものの選択を外す（残っているものは選んだまま）。</summary>
        private void KeepSelection()
        {
            var before = _selected.Count;
            var shown = new HashSet<string>(_entries.Select(entry => entry.Path), StringComparer.OrdinalIgnoreCase);
            _selected.RemoveWhere(path => !shown.Contains(path));
            foreach (var entry in _entries) Paint(entry);
            PaintButtons();
            if (before == _selected.Count) return;
            var changed = SelectionChanged;
            if (changed != null) changed();
        }

        /// <summary>そのフォルダへ移る。検索欄は空にする。</summary>
        public void Navigate(string folder)
        {
            if (string.IsNullOrEmpty(folder)) return;

            if (!Directory.Exists(folder))
            {
                Notify("フォルダが見つかりません: " + folder);
                return;
            }

            _folder = folder;
            _address.Text = folder;
            ShowAddressEnd();
            _selected.Clear();
            _anchor = null;

            _searchBox.Text = string.Empty;
            _searchDelay.Stop();   // 空にしたことによる検索のやり直しは要らない

            Refresh();
            PaintButtons();

            var changed = FolderChanged;
            if (changed != null) changed(folder);
            var selection = SelectionChanged;   // 相手の列の「移し先」は、この列のフォルダで変わる
            if (selection != null) selection();
        }

        /// <summary>
        /// アドレスの欄に入り切らない長いパスは、終わりのほう（今いるフォルダの名前）を見せる（2026-12-16。利用者の指摘: 頭だけ見えて、どこにいるか分からなかった）。
        /// </summary>
        private void ShowAddressEnd()
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_address.IsKeyboardFocused) return;
                _address.CaretIndex = _address.Text.Length;
                _address.ScrollToHorizontalOffset(double.MaxValue);
            }), DispatcherPriority.Loaded);
        }

        /// <summary>
        /// 字と矢印を並べたボタンの中身。矢印は Windows のアイコン用フォントで描く（文字の ↑ → は小さいと潰れる。2026-12-16 利用者の指摘）。
        /// </summary>
        private static StackPanel WithArrow(string text, string glyph, bool arrowFirst)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            var label = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center };
            if (glyph == null)
            {
                panel.Children.Add(label);
                return panel;
            }
            var arrow = new TextBlock
            {
                Text = glyph,
                FontFamily = IconFont,
                FontSize = 10,
                FontWeight = FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = arrowFirst ? new Thickness(0, 1, 5, 0) : new Thickness(5, 1, 0, 0),
            };
            if (arrowFirst) panel.Children.Add(arrow);
            panel.Children.Add(label);
            if (!arrowFirst) panel.Children.Add(arrow);
            return panel;
        }

        private static readonly FontFamily IconFont = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");

        // アイコン用フォントの矢印（上・下・右・左）
        private const string ArrowUp = "\uE74A";
        private const string ArrowDown = "\uE74B";
        private const string ArrowRight = "\uE72A";
        private const string ArrowLeft = "\uE72B";

        /// <summary>動いている検索を止める。アプリを終えるときに呼ぶ。</summary>
        public void Stop()
        {
            _searchDelay.Stop();
            CancelSearch();
            _thumbRun++;
        }

        // =====================================================================
        // アドレス
        // =====================================================================

        /// <summary>
        /// Enter で、打ったパスへ移る。入力欄そのものの振る舞いなので、
        /// アプリ全体のショートカットとは別（SPEC 11章。検索欄の Enter と同じ扱い）。
        /// </summary>
        private void OnAddressKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;

            e.Handled = true;
            GoTo(_address.Text);
        }

        /// <summary>
        /// 打ったパスへ移る。前後の空白と引用符は取り、%USERPROFILE% などは展開する
        /// （エクスプローラーの「パスのコピー」は "…" で囲まれるため）。
        /// ファイルのパスなら、そのファイルがあるフォルダへ移る。見つからなければ打った文字は残す。
        /// </summary>
        private void GoTo(string typed)
        {
            var path = (typed ?? string.Empty).Trim().Trim('"').Trim();
            if (path.Length == 0) return;

            try
            {
                path = Environment.ExpandEnvironmentVariables(path);

                if (Directory.Exists(path))
                {
                    Navigate(Path.GetFullPath(path));
                    return;
                }

                if (File.Exists(path))
                {
                    Navigate(Path.GetDirectoryName(Path.GetFullPath(path)));
                    return;
                }
            }
            catch (Exception)
            {
                // パスとして読めない文字。下で見つからないと知らせる。
            }

            // 共有フォルダ（2026-12-16。利用者の指摘: IP アドレスで共有フォルダに入れなかった）:
            // サーバーだけ（\\server・\\192.168.0.10）なら、そのサーバーの共有を並べて選ばせる。共有の名前まであって入れなければ、つないでから（資格情報が要れば Windows が尋ねる）移る
            string server, root, rest;
            if (NetDriveRules.ServerOnly(path, out server)) ShowShares(server);
            else if (NetDriveRules.Split(path, out root, out rest)) ConnectThenGo(root, path);
            else Notify("フォルダが見つかりません: " + path);
        }

        /// <summary>共有フォルダの頼みの番号（裏で調べている間に、ほかの所へ移った・打ち直したら、古い答えを捨てる）。</summary>
        private int _shareRun;

        private IntPtr OwnerHandle()
        {
            var window = Window.GetWindow(this);
            return window == null ? IntPtr.Zero : new System.Windows.Interop.WindowInteropHelper(window).Handle;
        }

        /// <summary>
        /// サーバーの共有を、アドレスの欄の下に並べる。選ぶと、その共有へ移る。資格情報が要るサーバーなら、Windows の窓で尋ねてから並べる。
        /// 裏で調べる（つながらないサーバーは時間がかかる）。
        /// </summary>
        private void ShowShares(string server)
        {
            var run = ++_shareRun;
            var owner = OwnerHandle();
            var folder = _folder;
            Notify("共有を調べています: \\\\" + server + " …");
            Task.Run(() =>
            {
                int error;
                var shares = NetShare.Shares(server, out error);
                if (shares == null && (error == NetShare.AccessDenied || error == NetShare.LogonFailure))
                {
                    // 今の利用者のままでは並べられない: つないで（要れば尋ねて）から、もう一度
                    var connected = NetShare.Connect(owner, "\\\\" + server + "\\IPC$");
                    if (connected == 0) shares = NetShare.Shares(server, out error);
                    else error = connected;
                }
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (run != _shareRun || !string.Equals(folder, _folder, StringComparison.Ordinal)) return;
                    if (shares == null)
                    {
                        Notify("共有を並べられませんでした（\\\\" + server + "）: " + NetShare.Message(error) + "。共有の名前まで打てば、入れることがあります（\\\\" + server + "\\共有の名前）");
                        return;
                    }
                    if (shares.Count == 0)
                    {
                        Notify("\\\\" + server + " に、見える共有はありません（名前の終わりが $ の隠した共有は、名前まで打ってください）");
                        return;
                    }
                    Notify("\\\\" + server + " の共有 " + shares.Count + " 個");
                    var menu = new ContextMenu { PlacementTarget = _address, Placement = PlacementMode.Bottom, MaxHeight = 520 };
                    foreach (var share in shares)
                    {
                        var target = "\\\\" + server + "\\" + share;
                        var item = new MenuItem { Header = share.Replace("_", "__") };
                        item.Click += delegate { GoTo(target); };
                        menu.Items.Add(item);
                    }
                    menu.IsOpen = true;
                }));
            });
        }

        /// <summary>入れなかった共有につないで（資格情報が要れば Windows が尋ねる）から、打った場所へ移る。裏でつなぐ。</summary>
        private void ConnectThenGo(string root, string path)
        {
            var run = ++_shareRun;
            var owner = OwnerHandle();
            var folder = _folder;
            Notify("つないでいます: " + root + " …");
            Task.Run(() =>
            {
                var error = NetShare.Connect(owner, root);
                var isFolder = false;
                var isFile = false;
                if (error == 0)
                {
                    try
                    {
                        isFolder = Directory.Exists(path);
                        isFile = !isFolder && File.Exists(path);
                    }
                    catch (Exception)
                    {
                    }
                }
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (run != _shareRun || !string.Equals(folder, _folder, StringComparison.Ordinal)) return;
                    if (error != 0) Notify("共有に入れませんでした（" + root + "）: " + NetShare.Message(error));
                    else if (isFolder) Navigate(Path.GetFullPath(path));
                    else if (isFile) Navigate(Path.GetDirectoryName(Path.GetFullPath(path)));
                    else Notify("フォルダが見つかりません: " + path);
                }));
            });
        }

        // =====================================================================
        // 一覧
        // =====================================================================

        private void GoUp()
        {
            if (string.IsNullOrEmpty(_folder)) return;

            try
            {
                var parent = Directory.GetParent(_folder);
                if (parent == null)
                {
                    // 共有の根より上は、そのサーバーの共有の一覧（選ぶと、その共有へ移る）
                    string root, rest;
                    if (NetDriveRules.Split(_folder, out root, out rest) && rest.Trim('\\', '/').Length == 0) ShowShares(root.Substring(2, root.IndexOf('\\', 2) - 2));
                    return;
                }
                var from = _folder;
                Navigate(parent.FullName);

                // 上がった先で、出てきたフォルダを選んでそこまで送る（どこから来たか分かるように）
                var came = _entries.FirstOrDefault(entry => string.Equals(entry.Path.TrimEnd('\\'), from.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
                if (came == null) return;
                Select(came.Path);
                _scroll.UpdateLayout();
                came.Row.BringIntoView();
            }
            catch (Exception ex)
            {
                Notify("親のフォルダへ移れません: " + ex.Message);
            }
        }

        /// <summary>
        /// 「更新」。今のフォルダ（検索中なら検索）を読み直す。フォルダの一覧ならスクロール位置を残す
        /// （エクスプローラーでファイルを作って戻ったとき、見ていた場所が先頭に飛ばないように）。
        /// </summary>
        // =====================================================================
        // git の状態（2026-11-24。FilerGit）
        // =====================================================================

        private sealed class GitRow
        {
            public TextBlock Name;
            public TextBlock Mark;
            public bool IsFolder;
        }

        /// <summary>今の一覧の行（名前ごと）。印を付けるため。</summary>
        private readonly Dictionary<string, GitRow> _gitRows = new Dictionary<string, GitRow>(StringComparer.OrdinalIgnoreCase);
        private bool _gitRunning;
        private bool _gitPending;

        /// <summary>今のフォルダの git の状態を裏で読み、来たら行に印を付ける。読んでいる最中なら、終わってからもう1回読む。</summary>
        private void RefreshGit()
        {
            if (string.IsNullOrEmpty(_folder)) return;
            if (_gitRunning)
            {
                _gitPending = true;
                return;
            }

            _gitRunning = true;
            _gitPending = false;
            var folder = _folder;
            Task.Run(() => FilerGit.Status(folder)).ContinueWith(task =>
            {
                _gitRunning = false;
                var marks = task.IsFaulted ? null : task.Result;
                if (_gitPending || !string.Equals(folder, _folder, StringComparison.OrdinalIgnoreCase) || _searchBox.Text.Trim().Length > 0)
                {
                    if (_gitPending || !string.Equals(folder, _folder, StringComparison.OrdinalIgnoreCase)) RefreshGit();
                    return;
                }
                ApplyGit(marks);
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        /// <summary>行に印と名前の色を付ける（無いものは消す）。</summary>
        private void ApplyGit(Dictionary<string, GitMark> marks)
        {
            var whole = FilerGit.Whole(marks);
            foreach (var pair in _gitRows)
            {
                GitMark mark;
                if (marks == null || !marks.TryGetValue(pair.Key, out mark)) mark = whole;
                var row = pair.Value;
                var letter = FilerGit.Letter(mark, row.IsFolder);
                var brush = FilerGit.BrushOf(mark);

                if (brush != null) row.Name.Foreground = brush;
                else row.Name.ClearValue(TextBlock.ForegroundProperty);
                row.Mark.Text = letter ?? string.Empty;
                row.Mark.Foreground = brush;
                row.Mark.FontSize = row.IsFolder ? 9 : 12;
                row.Mark.ToolTip = FilerGit.Describe(mark, row.IsFolder);
                row.Mark.Visibility = letter != null ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        /// <summary>一覧に出しているフォルダの中身の名前（フォルダとファイル。出すものだけ）。読めなければ null。</summary>
        private string _shownListing;

        private static string ListingOf(string folder)
        {
            try
            {
                var info = new DirectoryInfo(folder);
                return ListingOf(info.EnumerateDirectories().Where(IsListed).Select(entry => entry.Name), info.EnumerateFiles().Where(IsListed).Select(entry => entry.Name));
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>フォルダの名前とファイルの名前から、比べるための形を作る。</summary>
        private static string ListingOf(IEnumerable<string> folders, IEnumerable<string> files)
        {
            var names = folders.Select(name => "d:" + name).Concat(files.Select(name => "f:" + name)).OrderBy(name => name, StringComparer.OrdinalIgnoreCase);
            return string.Join("\n", names);
        }

        /// <summary>
        /// フォルダの中身（名前）が一覧と変わっていれば読み直す（2026-11-24。Claude がファイルを作る・消す・名前を変えることがあるので、
        /// ランチャーを出している間は、Claude が書き換えるたび・話しかけるたび・窓に戻るたびに呼ぶ。MainWindow の ReloadChangedDocuments）。
        /// 変わっていなければ何もしない（ちらつかせない）。検索中・名前を打っている途中は読み直さない（検索はやり直すと重い。打ちかけを消さない）。
        /// </summary>
        public void ReloadIfChanged()
        {
            if (string.IsNullOrEmpty(_folder) || _cancelRename != null || _searchBox.Text.Trim().Length > 0) return;
            if (!Directory.Exists(_folder))
            {
                // 消えた・名前が変わったなら、古い一覧を残さず「開けませんでした」を出す（2026-11-29 のレビュー）。
                // 共有フォルダがつながっていないだけ（根も見えない）なら、つながるまで今の一覧のまま待つ
                if (_shownListing == null || !RootReachable(_folder)) return;
                Reload();
                return;
            }
            if (ListingOf(_folder) == _shownListing)
            {
                RefreshGit();   // 名前が同じでも、中身が変わって git の状態は変わりうる（Claude がファイルを書き換えたとき）
                return;
            }
            Reload();
        }

        /// <summary>そのフォルダのドライブ・共有の根が見えるか。</summary>
        private static bool RootReachable(string folder)
        {
            try
            {
                var root = Path.GetPathRoot(folder);
                return !string.IsNullOrEmpty(root) && Directory.Exists(root);
            }
            catch (Exception)
            {
                return false;
            }
        }

        public void Reload()
        {
            if (string.IsNullOrEmpty(_folder)) return;

            var offset = _scroll.VerticalOffset;
            var listing = _searchBox.Text.Trim().Length == 0;

            Refresh();

            if (listing)
            {
                _scroll.UpdateLayout();
                _scroll.ScrollToVerticalOffset(offset);
            }
        }

        /// <summary>
        /// 今のフォルダを Windows のエクスプローラーで開く。関連付けを通さずに explorer.exe を名指しで起動する
        /// （通すと Directory Opus の「エクスプローラーの置き換え」に横取りされるため。ランチャーと同じ）。
        /// </summary>
        private void OpenInExplorer()
        {
            if (string.IsNullOrEmpty(_folder) || !Directory.Exists(_folder))
            {
                Notify("フォルダが見つかりません: " + _folder);
                return;
            }

            try
            {
                var exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                var start = new ProcessStartInfo(exe, "\"" + _folder + "\"");
                start.UseShellExecute = false;
                Process.Start(start);
            }
            catch (Exception ex)
            {
                Notify("エクスプローラーで開けませんでした: " + ex.Message);
            }
        }

        /// <summary>検索欄が空ならフォルダの中身を、何か入っていれば検索の結果を出す。</summary>
        private void Refresh()
        {
            if (string.IsNullOrEmpty(_folder)) return;

            var words = _searchBox.Text.Split(new[] { ' ', '　' }, StringSplitOptions.RemoveEmptyEntries);

            if (words.Length == 0) ShowFolder();
            else StartSearch(words);
        }

        /// <summary>フォルダを先に、それぞれ今の並べ替え（名前か更新日時）で並べる。隠しファイルは出さない。</summary>
        private void ShowFolder()
        {
            CancelSearch();
            CancelRename();   // 名前を打っている途中なら、打ちかけで決めずにやめる
            ClearList();

            List<DirectoryInfo> folders;
            List<FileInfo> files;

            try
            {
                var info = new DirectoryInfo(_folder);
                folders = info.EnumerateDirectories().Where(IsListed).ToList();
                files = info.EnumerateFiles().Where(IsListed).ToList();
                folders.Sort(Compare);
                files.Sort(Compare);
            }
            catch (Exception ex)
            {
                AddNote("開けませんでした: " + ex.Message);
                _shownListing = null;   // また開けるようになったら、見張りで読み直す
                KeepSelection();
                return;
            }

            _gitRows.Clear();
            if (_thumbnails)
            {
                // サムネイル（2026-12-16）。まず小さなアイコンで並べ、絵は裏で作って来たら差し替える（LoadThumbnails）
                var tiles = new WrapPanel { Margin = new Thickness(6, 4, 6, 4) };
                var wanted = new List<KeyValuePair<string, Image>>();
                foreach (var folder in folders) tiles.Children.Add(CreateTile(folder.FullName, true, folder.Name, wanted));
                foreach (var file in files) tiles.Children.Add(CreateTile(file.FullName, false, file.Name, wanted));
                _list.Children.Add(tiles);
                LoadThumbnails(wanted);
            }
            else
            {
                foreach (var folder in folders) _list.Children.Add(CreateRow(folder.FullName, true, folder.Name, null, true));
                foreach (var file in files) _list.Children.Add(CreateRow(file.FullName, false, file.Name, null, true));
            }
            KeepSelection();
            // 比べるための形は、行を作ったのと同じ読みから作る（2026-12-08 のレビュー。前はここでフォルダをもう一度読んでいて、共有フォルダでは余分に時間がかかり、
            // その読みで初めて現れたファイルは、一覧には出ないのに「出した」ことになって、その後も気づけなかった）
            _shownListing = ListingOf(folders.Select(folder => folder.Name), files.Select(file => file.Name));
            RefreshGit();

            if (folders.Count == 0 && files.Count == 0) AddNote("（空のフォルダ）");

            _scroll.ScrollToTop();
        }

        /// <summary>
        /// 下のフォルダまで潜って探す。時間がかかることがあるので別のスレッドで行い、
        /// 打ち直したら前の検索は止める。
        /// </summary>
        private void StartSearch(string[] words)
        {
            CancelSearch();

            CancelRename();   // 名前を打っている途中なら、打ちかけで決めずにやめる
            ClearList();
            KeepSelection();
            AddNote("検索中…");

            var root = _folder;
            var cancel = new CancellationTokenSource();
            _searching = cancel;

            var token = cancel.Token;

            Task.Run(() => Find(root, words, token), token).ContinueWith(task =>
            {
                if (token.IsCancellationRequested || task.Status != TaskStatus.RanToCompletion) return;
                ShowResults(task.Result, root);
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        private void CancelSearch()
        {
            if (_searching == null) return;

            _searching.Cancel();
            _searching = null;
        }

        private static SearchResult Find(string root, string[] words, CancellationToken token)
        {
            var result = new SearchResult();

            var pending = new Queue<KeyValuePair<string, int>>();
            pending.Enqueue(new KeyValuePair<string, int>(root, 0));

            var visited = 0;

            while (pending.Count > 0)
            {
                if (token.IsCancellationRequested) return result;

                if (++visited > MaxFolders)
                {
                    result.Truncated = true;
                    break;
                }

                var entry = pending.Dequeue();

                try
                {
                    var info = new DirectoryInfo(entry.Key);

                    foreach (var folder in info.EnumerateDirectories())
                    {
                        if (!IsListed(folder)) continue;

                        if (Matches(folder.Name, words)) Add(result, folder.FullName, true);

                        // リンクで作られたフォルダは潜らない。輪になっていると終わらない。
                        var linked = (folder.Attributes & FileAttributes.ReparsePoint) != 0;
                        if (!linked && !NoSearchInside.Contains(folder.Name) && entry.Value + 1 < MaxDepth)
                            pending.Enqueue(new KeyValuePair<string, int>(folder.FullName, entry.Value + 1));
                    }

                    foreach (var file in info.EnumerateFiles())
                    {
                        if (IsListed(file) && Matches(file.Name, words)) Add(result, file.FullName, false);
                    }
                }
                catch (Exception)
                {
                    // 読めないフォルダ（権限・切れた共有）は飛ばす。
                }

                if (result.Items.Count >= MaxResults)
                {
                    result.Truncated = true;
                    break;
                }
            }

            return result;
        }

        private static void Add(SearchResult result, string path, bool isFolder)
        {
            if (result.Items.Count >= MaxResults) return;

            var found = new Found();
            found.Path = path;
            found.IsFolder = isFolder;
            result.Items.Add(found);
        }

        /// <summary>空白で区切った語を全部含むか。大文字小文字は区別しない。</summary>
        private static bool Matches(string name, string[] words)
        {
            foreach (var word in words)
            {
                if (name.IndexOf(word, StringComparison.OrdinalIgnoreCase) < 0) return false;
            }

            return true;
        }

        private void ShowResults(SearchResult result, string root)
        {
            CancelRename();   // 名前を打っている途中なら、打ちかけで決めずにやめる
            ClearList();

            foreach (var found in result.Items)
            {
                // どのフォルダにあるかを薄く添える。
                var parent = Path.GetDirectoryName(found.Path) ?? string.Empty;
                var where = parent.Length > root.Length ? parent.Substring(root.Length).TrimStart('\\', '/') : null;

                _list.Children.Add(CreateRow(found.Path, found.IsFolder, Path.GetFileName(found.Path), where));
            }

            if (result.Items.Count == 0) AddNote("見つかりません");
            if (result.Truncated) AddNote("多いため途中までです。検索語を足して絞り込んでください。");

            _scroll.ScrollToTop();
        }

        /// <summary>
        /// 行の頭のアイコン。エクスプローラーと同じ Windows のアイコン（16px）。取れなければ自作の線のアイコン。
        /// 拡張子ごとに一度だけ Windows に尋ねる（ShellIcons）ので、ファイルの多いフォルダでも重くならない。
        /// </summary>
        private static FrameworkElement RowIcon(string path, bool isFolder)
        {
            var source = ShellIcons.ForListing(path, isFolder);
            if (source == null) return FileIcon.Create(path, isFolder);

            var image = new Image();
            image.Source = source;
            image.Width = 16;
            image.Height = 16;
            image.VerticalAlignment = VerticalAlignment.Center;
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
            return image;
        }

        /// <summary>
        /// 一覧の1行。クリックで選ぶ（Ctrl・Shift でいくつも）。ダブルクリックで、フォルダは中へ、ファイルは開く
        /// （Markdown はこのエディタで、スクリプトは別の窓で、ほかは既定のアプリで。Open）。ドラッグで本文へ（2026-12-16 から。前はクリック 1 回で開いていた）。
        /// </summary>
        private Border CreateRow(string path, bool isFolder, string name, string where, bool listing = false)
        {
            var glyph = RowIcon(path, isFolder);
            glyph.Margin = new Thickness(0, 0, 8, 0);
            DockPanel.SetDock(glyph, Dock.Left);

            var text = new TextBlock();
            text.TextTrimming = TextTrimming.CharacterEllipsis;
            text.VerticalAlignment = VerticalAlignment.Center;
            text.Inlines.Add(new System.Windows.Documents.Run(name));

            if (!string.IsNullOrEmpty(where))
            {
                var detail = new System.Windows.Documents.Run("   " + where);
                detail.Foreground = Theme.Muted;
                detail.FontSize = 12;
                text.Inlines.Add(detail);
            }

            var content = new DockPanel();
            content.Children.Add(glyph);

            // git の状態の印（右端。フォルダの一覧のときだけ。印が来るまでは隠しておく。RefreshGit・ApplyGit）
            if (listing)
            {
                var mark = new TextBlock
                {
                    Visibility = Visibility.Collapsed,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextAlignment = TextAlignment.Center,
                    MinWidth = 18,
                    Margin = new Thickness(6, 0, 0, 0),
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                };
                DockPanel.SetDock(mark, Dock.Right);
                content.Children.Add(mark);
                _gitRows[name] = new GitRow { Name = text, Mark = mark, IsFolder = isFolder };
            }

            content.Children.Add(text);

            var row = new Border();
            row.Child = content;
            row.Padding = new Thickness(12, 3, 8, 3);
            return Attach(row, text, path, isFolder);
        }

        /// <summary>サムネイルの 1 つ（上に絵、下に名前を 2 行まで）。絵は wanted に入れて、裏で作らせる。</summary>
        private Border CreateTile(string path, bool isFolder, string name, List<KeyValuePair<string, Image>> wanted)
        {
            var image = new Image { Width = 48, Height = 48, Stretch = Stretch.Uniform, Margin = new Thickness(0, 2, 0, 3) };
            image.Source = ShellIcons.ForListing(path, isFolder);   // 絵が来るまでは小さなアイコン
            image.StretchDirection = StretchDirection.DownOnly;
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
            DockPanel.SetDock(image, Dock.Top);
            wanted.Add(new KeyValuePair<string, Image>(path, image));

            var text = new TextBlock
            {
                Text = name,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextAlignment = TextAlignment.Center,
                MaxHeight = 30,
                VerticalAlignment = VerticalAlignment.Top,
            };

            var content = new DockPanel();
            content.Children.Add(image);
            content.Children.Add(text);
            // git の印はサムネイルには出さない（名前の色だけ付ける）。印の部品は置かずに持つだけ
            _gitRows[name] = new GitRow { Name = text, Mark = new TextBlock(), IsFolder = isFolder };

            var tile = new Border { Child = content, Width = 86, Height = 92, Padding = new Thickness(3), Margin = new Thickness(1), CornerRadius = new CornerRadius(3) };
            return Attach(tile, text, path, isFolder);
        }

        /// <summary>
        /// サムネイルの絵を裏で作り、来たら差し替える。Windows のサムネイル（無い種類はアイコン）。一覧を作り直したら、古い回の絵は捨てる。
        /// </summary>
        private void LoadThumbnails(List<KeyValuePair<string, Image>> wanted)
        {
            if (wanted.Count == 0) return;
            var run = _thumbRun;
            var dispatcher = Dispatcher;
            var worker = new Thread(() =>
            {
                foreach (var pair in wanted)
                {
                    if (run != _thumbRun) return;
                    var source = ShellThumbs.Load(pair.Key, 96);
                    if (source == null) continue;
                    var image = pair.Value;
                    dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (run != _thumbRun) return;
                        image.StretchDirection = StretchDirection.Both;
                        image.Source = source;
                    }), DispatcherPriority.Background);
                }
            });
            worker.IsBackground = true;
            worker.SetApartmentState(ApartmentState.STA);   // シェルの部品（サムネイルの作り手）は STA で呼ぶ
            worker.Start();
        }

        /// <summary>行・サムネイルに、選ぶ・開く・ドラッグ・右クリックを付ける。</summary>
        private Border Attach(Border row, TextBlock text, string path, bool isFolder)
        {
            var entry = new Entry { Path = path, IsFolder = isFolder, Row = row, Label = text };
            _entries.Add(entry);

            row.Background = Brushes.Transparent;
            row.ToolTip = isFolder ? path + Environment.NewLine + "ダブルクリックで中へ／ランチャーへドラッグで登録"
                : path + Environment.NewLine + (IsMarkdown(path) || Attachments.IsPlainText(path)
                    ? "ダブルクリックでこのエディタで開く／本文へドラッグでリンクを入れる"
                    : "ダブルクリックで開く／本文へドラッグでリンクを入れる");

            row.MouseEnter += delegate { Paint(entry); };
            row.MouseLeave += delegate { Paint(entry); };

            // 押したら選ぶ。Ctrl で足す・外す、Shift で起点からそこまで。ダブルクリックで開く（フォルダなら中へ）。
            // フォルダもドラッグできる。ランチャーへ落として登録するため（SPEC 4章）。本文へ落としても何も入らない。
            row.MouseLeftButtonDown += (sender, e) =>
            {
                _rowPressed = true;
                _dragPath = null;
                _collapse = null;

                if (e.ClickCount >= 2)
                {
                    if (e.ClickCount > 2) return;   // 3 回目からは無視する（2 回開かない）
                    if (isFolder) Navigate(path);
                    else Open(path);
                    return;
                }

                var keys = Keyboard.Modifiers;
                if ((keys & ModifierKeys.Control) != 0)
                {
                    if (!_selected.Remove(path)) _selected.Add(path);
                    _anchor = path;
                    SelectionMoved();
                    return;
                }
                if ((keys & ModifierKeys.Shift) != 0 && _anchor != null)
                {
                    SelectRange(_anchor, path);
                    return;
                }

                // いくつも選んでいるうちの 1 つなら、まだ絞らない（そのまま動かせば全部をドラッグする。動かさずに離したら、それだけにする）
                if (_selected.Contains(path) && _selected.Count > 1) _collapse = path;
                else if (!_selected.Contains(path) || _selected.Count != 1) Select(path);
                _anchor = path;
                _dragStart = e.GetPosition(this);
                _dragPath = path;
            };

            row.MouseMove += (sender, e) =>
            {
                if (_dragPath != path || e.LeftButton != MouseButtonState.Pressed) return;

                var now = e.GetPosition(this);
                if (Math.Abs(now.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
                    Math.Abs(now.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
                    return;

                _dragPath = null;
                _collapse = null;

                // エクスプローラーからのドラッグと同じ形で渡す。本文側はいつものドロップとして受ける。選んでいるものを全部渡す
                var paths = _selected.Contains(path) ? SelectedPaths.ToArray() : new[] { path };
                var data = new DataObject(DataFormats.FileDrop, paths);
                DragDrop.DoDragDrop(row, data, DragDropEffects.Copy);
            };

            row.MouseLeftButtonUp += delegate
            {
                var collapse = _collapse == path && _dragPath == path;   // ドラッグを始めていれば null になっている
                _dragPath = null;
                _collapse = null;
                if (collapse) Select(path);
            };

            row.MouseRightButtonUp += (sender, e) =>
            {
                e.Handled = true;
                if (!_selected.Contains(path)) Select(path);   // 選んでいないものの上なら、それを選ぶ（どれのメニューか分かるように）
                ShowMenu(path, isFolder, text);
            };

            return row;
        }

        /// <summary>
        /// Markdown はこのエディタで、スクリプト（.bat・.cmd・.ps1）は別の窓で動かし（既定のアプリに任せると .ps1 はメモ帳が開く）、
        /// ほかは既定のアプリで開く。Markdown とスクリプトは _openDocument（MainWindow.OpenInApp）に渡す。
        /// </summary>
        private void Open(string path)
        {
            if ((IsMarkdown(path) || Attachments.IsPlainText(path) || IsScript(path) || string.Equals(Path.GetExtension(path), ".pdf", StringComparison.OrdinalIgnoreCase) || Tsuzuri.Office.XlsxFile.IsSheetFile(path)) && _openDocument != null)   // PDF は PDF ビューワーで（2026-12-16）   // .txt もこのエディタで（2026-11-21）
            {
                _openDocument(path);
                return;
            }

            try
            {
                Process.Start(path);
            }
            catch (Exception ex)
            {
                Notify("開けませんでした: " + ex.Message);
            }
        }

        // =====================================================================
        // 作成・名前の変更・削除（右クリック。2026-10-12）
        //
        // エディタで開いているファイル（と、それが入っているフォルダ）は、名前を変えさせず、消させない。
        // Markdown の名前を変えたら、添付フォルダ（.ファイル名）も一緒に変える（2026-11-03。前は利用者が手で揃えていた。Rename）。
        // =====================================================================

        /// <summary>右クリックのメニュー。path が null なら何も無いところ（作るメニューだけ）。右クリックした行は、選んでいる（Attach）。</summary>
        private void ShowMenu(string path, bool isFolder, TextBlock label)
        {
            if (string.IsNullOrEmpty(_folder)) return;
            if (Busy()) return;

            // 並びと名前はランチャーの右クリックとそろえる（SPEC 4章・9章）。
            // 開く（メモ帳・場所）→ 名前の変更 → 削除 → 作成
            var menu = new ContextMenu();

            if (path != null)
            {
                if (!isFolder && ShellActions.CanOpenInNotepad(path))
                {
                    var notepad = new MenuItem { Header = "メモ帳で開く" };
                    notepad.Click += delegate { ShellActions.OpenInNotepad(path, false, Notify); };
                    menu.Items.Add(notepad);

                    var elevated = new MenuItem { Header = "メモ帳で開く（管理者）" };
                    elevated.Click += delegate { ShellActions.OpenInNotepad(path, true, Notify); };
                    menu.Items.Add(elevated);
                }

                var reveal = new MenuItem { Header = "エクスプローラーで場所を開く" };
                reveal.Click += delegate { ShellActions.RevealInExplorer(path, Notify); };
                menu.Items.Add(reveal);

                menu.Items.Add(new Separator());

                var rename = new MenuItem { Header = "名前を変更…" };
                rename.Click += delegate { BeginRename(path, isFolder, label); };
                menu.Items.Add(rename);

                menu.Items.Add(new Separator());

                // ファイルを本当に消す（ランチャーの「ランチャーから外す」とは違う）。必ず確かめる。いくつも選んでいれば、選んでいるもの全部
                var delete = new MenuItem { Header = _selected.Count > 1 ? "削除…（選んでいる " + _selected.Count + " 個）" : "削除…" };
                delete.Click += delegate { DeleteSelected(); };
                menu.Items.Add(delete);

                menu.Items.Add(new Separator());
            }

            // 作る（ランチャーの「〜を追加…」は登録で、こちらは新しく作る）。
            var newFile = new MenuItem { Header = "新しいファイルを作成…" };
            newFile.Click += delegate { BeginCreate(false); };
            menu.Items.Add(newFile);

            var newFolder = new MenuItem { Header = "新しいフォルダを作成…" };
            newFolder.Click += delegate { BeginCreate(true); };
            menu.Items.Add(newFolder);

            // どの行のメニューか分かるように、その行は選んだ地の色になっていて（右クリックで選ぶ）、
            // メニューの先頭にはその名前を押せない見出しとして出す（SPEC 9章）。
            if (path != null)
            {
                menu.Items.Insert(0, MenuTitle(Path.GetFileName(path.TrimEnd('\\', '/'))));
                menu.Items.Insert(1, new Separator());
            }

            menu.IsOpen = true;
        }

        // 名前を変えている途中なら、やめる処理。一覧を作り直すとき（更新・↑・フォルダの移動）に呼ぶ。
        // 作り直すと欄が外れてフォーカスを失い、「外を押したら決める」で打ちかけの名前に変わってしまうため。
        private Action _cancelRename;

        private void CancelRename()
        {
            var cancel = _cancelRename;
            _cancelRename = null;
            if (cancel != null) cancel();
        }

        /// <summary>メニューの先頭に出す、押せない見出し（対象の名前）。ランチャーと同じ形。</summary>
        internal static MenuItem MenuTitle(string name)
        {
            var title = new MenuItem();
            title.Header = (name ?? string.Empty).Replace("\r", " ").Replace("\n", " ");
            title.IsEnabled = false;
            title.FontWeight = FontWeights.SemiBold;
            return title;
        }

        /// <summary>
        /// 一覧の先頭に名前の欄を出して、今のフォルダに作る。Enter で作り、Esc か欄の外を押すとやめる。
        /// ファイルで拡張子を省くと .md を付ける。.md は「# 名前」の1行を入れて作り、エディタで開く。
        /// 検索中なら検索をやめて、作る先のフォルダの一覧に戻す。どこに作られるかが見えるように。
        /// </summary>
        private void BeginCreate(bool folder)
        {
            if (string.IsNullOrEmpty(_folder)) return;
            if (Busy()) return;

            if (_searchBox.Text.Length > 0) Navigate(_folder);
            EndNaming();

            var initial = folder ? "新しいフォルダー" : "無題.md";
            var glyph = RowIcon(initial, folder);
            glyph.Margin = new Thickness(0, 0, 8, 0);
            DockPanel.SetDock(glyph, Dock.Left);

            var box = CreateNameBox(initial, folder ? "フォルダの名前を打って Enter で作る。Esc でやめる"
                : "ファイル名を打って Enter で作る（拡張子を省くと .md）。Esc でやめる");

            var content = new DockPanel();
            content.Children.Add(glyph);
            content.Children.Add(box);

            // 角の丸い青い枠で「打っている途中」と分かるようにする（検索欄と同じ）。
            var row = new Border();
            row.Child = content;
            row.Margin = new Thickness(8, 4, 8, 4);
            row.Padding = new Thickness(4, 3, 4, 3);
            row.CornerRadius = new CornerRadius(4);
            row.BorderBrush = ResourceBrush("AccentBrush");
            row.BorderThickness = new Thickness(2);

            box.PreviewKeyDown += (sender, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    e.Handled = true;
                    if (Create(box.Text, folder)) EndNaming();
                }
                else if (e.Key == Key.Escape)
                {
                    e.Handled = true;
                    EndNaming();
                }
            };
            box.LostKeyboardFocus += delegate { if (_naming == row) EndNaming(); };

            _naming = row;
            _list.Children.Insert(0, row);
            _scroll.ScrollToTop();

            box.Focus();
            box.Select(0, folder ? box.Text.Length : Path.GetFileNameWithoutExtension(box.Text).Length);   // 拡張子の前だけ選ぶ
        }

        /// <summary>作る。名前が使えなければ知らせて false（欄は残す）。作った・やめたなら true。</summary>
        private bool Create(string typed, bool folder)
        {
            var name = (typed ?? string.Empty).Trim();
            if (name.Length == 0) return true;   // 空ならやめる

            if (!ValidName(name)) return false;
            if (!folder && Path.GetExtension(name).Length == 0) name += ".md";

            var path = Path.Combine(_folder, name);
            if (File.Exists(path) || Directory.Exists(path))
            {
                Notify("同じ名前のものがあります: " + name);
                return false;
            }

            // 作るとエディタへフォーカスが移り、欄の LostKeyboardFocus でも閉じようとする。先に外しておく。
            EndNaming();

            try
            {
                if (folder)
                {
                    Directory.CreateDirectory(path);
                }
                else if (IsMarkdown(path))
                {
                    if (!_createDocument(path)) return true;   // 理由は向こうで出している
                }
                else
                {
                    // 空のファイル。同じ名前が先にできていたら作らない（上書きしない名前替えで置く。2026-12-08 のレビュー: 前は、確かめたあとに届いたファイルを空にできた）
                    if (!SafeFile.CreateNew(path, new byte[0])) throw new IOException(Path.GetFileName(path) + " がもうあります。");
                }
            }
            catch (Exception ex)
            {
                Notify("作成できませんでした: " + ex.Message);
                return true;
            }

            Reload();
            Notify("作成しました: " + name);
            RaiseFilesChanged();
            return true;
        }

        /// <summary>
        /// その行の名前をその場で書き換える。Enter か外を押すと決め、Esc でやめる。
        /// エディタで開いているもの（フォルダならその中に開いているものがあるとき）は変えさせない。
        /// </summary>
        private void BeginRename(string path, bool isFolder, TextBlock label)
        {
            if (Busy()) return;
            if (_isInUse != null && _isInUse(path))
            {
                Notify(isFolder ? "中のファイルをエディタで開いているため、名前を変えられません。閉じてからにしてください。"
                    : "エディタで開いているため、名前を変えられません。閉じてからにしてください。");
                return;
            }

            if (label == null) return;
            var content = label.Parent as DockPanel;
            if (content == null) return;

            EndNaming();

            var oldName = Path.GetFileName(path.TrimEnd('\\', '/'));
            var box = CreateNameBox(oldName, "新しい名前を打って Enter か外を押すと決める。Esc でやめる");

            var done = false;
            Action<bool> finish = null;
            finish = commit =>
            {
                if (done) return;
                done = true;
                _cancelRename = null;
                if (_naming == box) _naming = null;

                if (commit && Rename(path, isFolder, box.Text)) return;   // 変えたら一覧を読み直している

                content.Children.Remove(box);
                content.Children.Add(label);
            };

            box.PreviewKeyDown += (sender, e) =>
            {
                if (e.Key == Key.Enter) { e.Handled = true; finish(true); }
                else if (e.Key == Key.Escape) { e.Handled = true; finish(false); }
            };
            box.LostKeyboardFocus += delegate { finish(true); };

            content.Children.Remove(label);
            content.Children.Add(box);
            _naming = box;
            _cancelRename = () => finish(false);

            box.Focus();
            box.Select(0, isFolder ? oldName.Length : Path.GetFileNameWithoutExtension(oldName).Length);
        }

        /// <summary>名前を変える。変えたら true（一覧を読み直す）。変えなかった・変えられなかったら false。</summary>
        private bool Rename(string path, bool isFolder, string typed)
        {
            var name = (typed ?? string.Empty).Trim();
            var oldName = Path.GetFileName(path.TrimEnd('\\', '/'));
            if (name.Length == 0 || name == oldName) return false;
            if (!ValidName(name)) return false;

            // 選んでから決めるまでの間に開いたかもしれないので、もう一度確かめる。
            if (_isInUse != null && _isInUse(path))
            {
                Notify("エディタで開いているため、名前を変えられません。");
                return false;
            }

            var parent = Path.GetDirectoryName(path.TrimEnd('\\', '/'));
            var target = Path.Combine(parent, name);
            var caseOnly = string.Equals(name, oldName, StringComparison.OrdinalIgnoreCase);

            if (!caseOnly && (File.Exists(target) || Directory.Exists(target)))
            {
                Notify("同じ名前のものがあります: " + name);
                return false;
            }

            // Markdown の名前を変えたら、添付フォルダ（.ファイル名）も一緒に変える（2026-11-03。前は手で揃えてもらっていた）。
            // 新しい名前の添付フォルダがすでにあれば、どちらも変えない（別の文書の添付と混ざるため）。
            // 拡張子が .md でなくなる名前なら、添付フォルダは変えない（もう文書ではない）。
            var attachments = !isFolder && IsMarkdown(path) && IsMarkdown(target) ? Attachments.FolderOf(path) : null;
            if (attachments != null && !Directory.Exists(attachments)) attachments = null;
            var newAttachments = attachments != null ? Attachments.FolderOf(target) : null;
            var attachmentsCaseOnly = attachments != null && string.Equals(attachments, newAttachments, StringComparison.OrdinalIgnoreCase);
            if (attachments != null && !attachmentsCaseOnly && (Directory.Exists(newAttachments) || File.Exists(newAttachments)))
            {
                Notify("新しい名前の添付フォルダ（" + Path.GetFileName(newAttachments) + "）がすでにあるため、名前を変えませんでした。");
                return false;
            }

            try
            {
                if (caseOnly) MoveCaseOnly(path, target, parent, isFolder);
                else Move(path, target, isFolder);
            }
            catch (Exception ex)
            {
                Notify("名前を変えられませんでした: " + ex.Message);
                Reload();   // 途中まで動いていたら、一覧を今の姿に合わせる
                return false;
            }

            if (attachments != null)
            {
                try
                {
                    if (attachmentsCaseOnly) MoveCaseOnly(attachments, newAttachments, parent, true);
                    else Move(attachments, newAttachments, true);
                }
                catch (Exception ex)
                {
                    // 添付フォルダを変えられなければ、文書の名前も戻す（文書と添付が離れないように）。
                    string back = null;
                    try
                    {
                        if (caseOnly) MoveCaseOnly(target, path, parent, false);
                        else Move(target, path, false);
                    }
                    catch (Exception)
                    {
                        back = "（文書の名前も戻せませんでした。いまは「" + name + "」です。添付フォルダの名前を手で揃えてください）";
                    }

                    Notify("添付フォルダの名前を変えられなかったため、" + (back == null ? "文書の名前も元に戻しました" : "名前を変えませんでした" + back) + ": " + ex.Message);
                    Reload();
                    return false;
                }
            }

            // 選んでいたものの名前を変えたなら、新しい名前を選び直す
            if (_selected.Remove(path)) _selected.Add(target);
            if (string.Equals(_anchor, path, StringComparison.OrdinalIgnoreCase)) _anchor = target;
            Reload();
            RaiseFilesChanged();
            var selection = SelectionChanged;   // 選んでいるフォルダの名前が変わった（相手の列の「移し先」の表示を直す）
            if (selection != null) selection();

            var more = _renamed != null ? _renamed(path, target, isFolder) : null;
            Notify("名前を変えました: " + name
                   + (attachments != null ? "（添付フォルダも " + Path.GetFileName(newAttachments) + " に変えました）" : string.Empty)
                   + (string.IsNullOrEmpty(more) ? string.Empty : "。" + more));
            return true;
        }

        /// <summary>
        /// 大文字小文字だけの変更。Windows では同じ名前とみなされて動かせないので、一度別の名前（.で始まる一時名）を経る。
        /// 2回目で失敗したら元の名前に戻す。戻せなければ、どこにあるか分かるよう一時名を知らせる
        /// （.で始まる名前は Mac の Finder で隠れるので、黙っていると消えたように見える）。
        /// </summary>
        private void MoveCaseOnly(string path, string target, string parent, bool isFolder)
        {
            var step = Path.Combine(parent, "." + Guid.NewGuid().ToString("N"));
            Move(path, step, isFolder);

            try
            {
                Move(step, target, isFolder);
            }
            catch (Exception)
            {
                try
                {
                    Move(step, path, isFolder);
                }
                catch (Exception)
                {
                    throw new IOException("途中で失敗し、元の名前にも戻せませんでした。いまは「" + Path.GetFileName(step) +
                        "」という名前になっています。エクスプローラーで名前を直してください。");
                }

                throw;
            }
        }

        private static void Move(string from, string to, bool isFolder)
        {
            if (isFolder) SafeFile.Retry(() => Directory.Move(from, to));   // 同期のアプリが握っていたら待ってやり直す
            else SafeFile.Move(from, to);
        }

        /// <summary>
        /// コピー・移動の最中か。最中なら知らせて true（作る・名前を変える・消すは、終わるまでさせない。運んでいる最中のものを変えると、途中で失敗する。
        /// 2026-12-16 のレビュー: 下の段のボタンだけ止めていて、右クリックからはできた）。フォルダを移る・開くのは止めない。
        /// </summary>
        private bool Busy()
        {
            if (_busy == null) return false;
            Notify("コピー・移動の最中です。終わってからにしてください");
            return true;
        }

        private void RaiseFilesChanged()
        {
            var changed = FilesChanged;
            if (changed != null) changed();
        }

        /// <summary>下の段の「名前を変更」。選んでいる 1 つの名前を、その場で書き換える。</summary>
        private void RenameSelected()
        {
            if (_selected.Count != 1) return;
            var entry = _entries.FirstOrDefault(item => _selected.Contains(item.Path));
            if (entry == null) return;
            entry.Row.BringIntoView();
            BeginRename(entry.Path, entry.IsFolder, entry.Label);
        }

        /// <summary>
        /// 選んでいるものを消す。必ず確かめる（既定は「いいえ」。いくつあっても 1 回）。ごみ箱に送る。
        /// ネットワーク上の場所（\\Mac\ など）はごみ箱に入らず完全に消えるので、確かめるときにそう伝える。
        /// エディタで開いているもの（フォルダならその中に開いているものがあるとき）があれば、どれも消さない。
        /// </summary>
        private void DeleteSelected()
        {
            var targets = _entries.Where(entry => _selected.Contains(entry.Path)).ToList();
            if (targets.Count == 0) return;
            if (Busy()) return;
            CancelRename();

            var used = _isInUse != null ? targets.FirstOrDefault(entry => _isInUse(entry.Path)) : null;
            if (used != null)
            {
                Notify((used.IsFolder ? "中のファイルをエディタで開いているため、削除できません。閉じてからにしてください: "
                    : "エディタで開いているため、削除できません。閉じてからにしてください: ") + Path.GetFileName(used.Path.TrimEnd('\\', '/')));
                return;
            }

            var permanent = targets.Any(entry => IsNetworkPath(entry.Path));
            string message;
            if (targets.Count == 1)
            {
                message = "「" + Path.GetFileName(targets[0].Path.TrimEnd('\\', '/')) + "」を削除しますか？" + (targets[0].IsFolder ? "（フォルダの中身ごと）" : string.Empty);
            }
            else
            {
                message = targets.Count + " 個を削除しますか？" + (targets.Any(entry => entry.IsFolder) ? "（フォルダは中身ごと）" : string.Empty)
                    + Environment.NewLine + Environment.NewLine
                    + string.Join(Environment.NewLine, targets.Take(8).Select(entry => "・" + Path.GetFileName(entry.Path.TrimEnd('\\', '/'))))
                    + (targets.Count > 8 ? Environment.NewLine + "…ほか " + (targets.Count - 8) + " 個" : string.Empty);
            }
            message += Environment.NewLine + Environment.NewLine +
                (permanent
                    ? "ネットワーク上の場所のため、ごみ箱に入らず完全に消えます。元に戻せません。"
                    : "ごみ箱に送ります。");

            var answer = Tsuzuri.Views.Dialog.Show(Window.GetWindow(this), message, "削除",
                MessageBoxButton.YesNo, permanent ? MessageBoxImage.Warning : MessageBoxImage.Question, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes) return;

            var done = 0;
            string failed = null;
            foreach (var entry in targets)
            {
                try
                {
                    var recycle = Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin;
                    var ui = Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs;

                    if (entry.IsFolder) Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(entry.Path, ui, recycle);
                    else Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(entry.Path, ui, recycle);
                    done++;
                }
                catch (OperationCanceledException)
                {
                    break;   // Windows の確認でやめた。残りも消さない
                }
                catch (Exception ex)
                {
                    failed = Path.GetFileName(entry.Path.TrimEnd('\\', '/')) + ": " + ex.Message;
                    break;   // 1 つ消せなければ、残りは消さずに知らせる
                }
            }

            Reload();
            RaiseFilesChanged();
            if (failed != null) Notify("削除できませんでした（" + done + " 個は削除しました）: " + failed);
            else if (done > 0) Notify(done == 1 ? "削除しました: " + Path.GetFileName(targets[0].Path.TrimEnd('\\', '/')) : done + " 個を削除しました");
        }

        /// <summary>ネットワーク上の場所か（\\サーバー\… か、ネットワークドライブ）。ごみ箱が使えない。</summary>
        internal static bool IsNetworkPath(string path)
        {
            try
            {
                // 本当のパスで見る。C: の上のリンクを通してネットワーク上の場所を指していることもあるため。
                var real = ShellActions.CanonicalPath(path);
                if (path.StartsWith(@"\\", StringComparison.Ordinal) || real.StartsWith(@"\\", StringComparison.Ordinal)) return true;

                var root = Path.GetPathRoot(real);
                return !string.IsNullOrEmpty(root) && new DriveInfo(root).DriveType == DriveType.Network;
            }
            catch (Exception)
            {
                return true;   // 分からなければ、元に戻せない側として扱う（強く確かめる）
            }
        }

        /// <summary>ファイル名に使えない文字を含んでいれば知らせて false。</summary>
        private bool ValidName(string name)
        {
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                Notify("名前に使えない文字があります（\\ / : * ? \" < > |）。");
                return false;
            }

            if (name == "." || name == "..")
            {
                Notify("その名前は使えません。");
                return false;
            }

            return true;
        }

        private static TextBox CreateNameBox(string text, string tip)
        {
            var box = new TextBox();
            box.Text = text;
            box.FontSize = 13;
            box.Foreground = Theme.Text;
            box.CaretBrush = Theme.Text;
            box.SelectionBrush = Theme.Selection;
            box.Background = Brushes.Transparent;
            box.BorderThickness = new Thickness(0);
            box.VerticalContentAlignment = VerticalAlignment.Center;
            box.ToolTip = tip;
            return box;
        }

        /// <summary>新しく作る欄を出していれば閉じる（名前を変える欄は、それぞれの finish が戻す）。</summary>
        private void EndNaming()
        {
            var naming = _naming as Border;
            if (naming == null) return;

            _naming = null;
            _list.Children.Remove(naming);
        }

        /// <summary>エディタが動かすスクリプトか（.bat・.cmd・.ps1。SPEC 4章）。ランチャーも同じ決め方を使う。</summary>
        internal static bool IsScript(string path)
        {
            var extension = Path.GetExtension(path);

            return string.Equals(extension, ".bat", StringComparison.OrdinalIgnoreCase)
                || string.Equals(extension, ".cmd", StringComparison.OrdinalIgnoreCase)
                || string.Equals(extension, ".ps1", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsMarkdown(string path)
        {
            var extension = Path.GetExtension(path);

            return string.Equals(extension, ".md", StringComparison.OrdinalIgnoreCase)
                || string.Equals(extension, ".markdown", StringComparison.OrdinalIgnoreCase);
        }

        private void AddNote(string message)
        {
            var note = new TextBlock();
            note.Text = message;
            note.Foreground = Theme.Muted;
            note.FontSize = 12;
            note.TextWrapping = TextWrapping.Wrap;
            note.Margin = new Thickness(16, 4, 8, 4);
            _list.Children.Add(note);
        }

        // =====================================================================
        // 小物
        // =====================================================================

        private void Notify(string message)
        {
            if (_status != null) _status(message);
        }

        /// <summary>
        /// 一覧に出すか。隠し・システムの属性が付いたものは出さない。
        /// ただし「.」で始まる名前は、隠しの属性が付いていても出す（添付フォルダ .ファイル名 を見せるため。SPEC 9章）。
        /// \\Mac\ の共有では、Mac の決まりで「.」で始まる名前に隠しの属性が付いて見える。
        /// Mac が勝手に作る管理用のもの（.DS_Store、._ で始まるもの等）は出さない。
        /// </summary>
        private static bool IsListed(FileSystemInfo entry)
        {
            var name = entry.Name;

            if (name.StartsWith("._", StringComparison.Ordinal) || MacJunk.Contains(name)) return false;
            if ((entry.Attributes & FileAttributes.System) != 0) return false;
            if (name.StartsWith(".", StringComparison.Ordinal)) return true;

            return (entry.Attributes & FileAttributes.Hidden) == 0;
        }

        private static readonly HashSet<string> MacJunk = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".DS_Store", ".localized", ".Spotlight-V100", ".Trashes", ".fseventsd", ".TemporaryItems", ".DocumentRevisions-V100",
            ".dropbox", ".dropbox.cache", ".dropbox.attr",   // Dropbox の管理用。消すと同期がおかしくなる
        };

        /// <summary>検索で中へ潜らないフォルダ。一覧には出す。中身が多い管理用のもので、潜ると検索が遅くなるため。</summary>
        private static readonly HashSet<string> NoSearchInside = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".git", ".svn", ".hg", ".vs", ".idea",
        };

        /// <summary>アイコンだけの小さなボタン。字は Windows 標準のアイコン用フォント（検索欄の虫眼鏡と同じ）。</summary>
        private static Button CreateIconButton(string glyph, string tip)
        {
            var button = CreateButton(glyph, tip);
            button.FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
            button.FontSize = 12;
            button.Padding = new Thickness(6, 2, 6, 2);
            button.Margin = new Thickness(2, 0, 0, 0);
            return button;
        }

        /// <param name="styleKey">App.xaml のスタイル。ボタンは全部 ToolButton にそろえている。</param>
        private static Button CreateButton(string content, string tip, string styleKey = "ToolButton")
        {
            var button = new Button();
            button.Content = content;
            button.ToolTip = tip;
            button.FontSize = 12;
            button.Padding = new Thickness(6, 1, 6, 1);
            button.Focusable = false;

            var style = Application.Current != null
                ? Application.Current.Resources[styleKey] as Style
                : null;
            if (style != null) button.Style = style;

            return button;
        }

        private static Brush ResourceBrush(string key)
        {
            var brush = Application.Current != null ? Application.Current.TryFindResource(key) as Brush : null;
            return brush ?? Brushes.Transparent;
        }
    }
}
