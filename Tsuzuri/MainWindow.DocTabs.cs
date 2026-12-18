using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Tsuzuri.Markdown;
using Tsuzuri.Views;

namespace Tsuzuri
{
    // MainWindow の一部: 同じ文書のタブ（2026-12-17。利用者の希望: 1 つのファイルを、いくつかのタブで開いて、別の所を見ながら書きたい）。
    //
    // 画面のタブをダブルクリックすると、同じ文書のタブがもう 1 つ、すぐ右にできる。見た目はほかのタブと同じ（枠で囲むのは試してやめた。2026-12-18）。
    // それぞれのタブは、自分のページの並び（ページの連鎖・カーソル・スクロール・検索欄）を持つ。押したタブが出て、そこで編集できる。
    // ・画面（MainWindow）は増やさない。1 つの画面が、ページの並びをいくつか持ち、出すものを _stack に入れ替える。文書（PageDocument）は同じものを指すので、
    //   どのタブで打った字も、保存の前でも、ほかのタブに出る。state.json と変更の記録を書く画面は 1 つのまま
    // ・編集できるのは、出しているタブのページだけ。出していないタブのページは写し（MarkdownView.IsMirror。読み取り専用で、文書に書かない）にしておき、
    //   出すときに、文書の今の中身に合わせてから打てるようにする（同じページを 2 つのエディタが別々に持って、後から書いたほうが相手の編集を消すことが無いように）
    // ・出していないタブが持つのは、出しているタブと同じファイルのページだけ。別のファイルを開いたら、ほかのタブは閉じる（AfterStackChanged → DropStaleTabs）
    public partial class MainWindow
    {
        /// <summary>出していないタブ 1 つ（ページの並び・フォーカスのあったページ）。出しているタブの並びは _stack。</summary>
        private sealed class DocTab
        {
            public List<MarkdownView> Views = new List<MarkdownView>();
            public MarkdownView Focused;

            /// <summary>しまったときの、この画面の書き換えの数（_editStamp）。出すときに違っていれば、元に戻すの履歴を捨てる。</summary>
            public int Stamp;

            /// <summary>起動のときに戻したタブの、カーソルとスクロールを置く手立て。初めて出したときに 1 度だけ動かす（並べる前だとスクロールが効かない）。</summary>
            public Action Pending;

            /// <summary>
            /// しまったときの、ページの入れ物（帯とページを並べたもの）。隠したまま画面に置いておき、出すときは見せるだけにする
            /// （外して入れ直すと、エディタの並べ直しで 0.1〜0.5 秒かかった。2026-12-18）。まだ並べていない・並びが変わったら null（出すときに並べる）。
            /// </summary>
            public DockPanel Host;
            public List<MarkdownView> Visible;
            public ScrollViewer SpineScroll;
        }

        /// <summary>出しているタブの、ページの入れ物。初めて使うときに作る。</summary>
        private DockPanel _host;

        /// <summary>左に帯（横スクロールの入れ物。ページに幅を残すところまで）、残りにページ（SPEC 6章）。出しているタブの分。</summary>
        private DockPanel StackPanelHost
        {
            get
            {
                if (_host == null)
                {
                    _host = new DockPanel { LastChildFill = true };
                    _host.SizeChanged += StackPanelHost_SizeChanged;
                    StackHosts.Children.Add(_host);
                }
                return _host;
            }
        }

        /// <summary>しまってあるタブの入れ物を捨てる（タブを閉じた・並びが変わったので並べ直す）。</summary>
        private void DropHost(DocTab tab)
        {
            if (tab.Host == null) return;
            foreach (var view in tab.Visible) Detach(view.Frame);
            tab.Host.Children.Clear();
            tab.Host.SizeChanged -= StackPanelHost_SizeChanged;
            StackHosts.Children.Remove(tab.Host);
            tab.Host = null;
            tab.Visible = null;
            tab.SpineScroll = null;
        }

        /// <summary>この画面の、出していないタブ。タブの並びの順（出しているタブを除いて）。</summary>
        private readonly List<DocTab> _otherTabs = new List<DocTab>();

        /// <summary>
        /// その編集面が、しまってあるタブ（同じ文書のタブ）にあれば、そのタブを出す（表エディタの書き戻しの前に。出すときに、文書の今の中身に合わせる）。
        /// 出したら true。この画面のしまってあるタブに無ければ false。
        /// </summary>
        internal bool ShowDocTabHolding(MarkdownView view)
        {
            var tab = _otherTabs.FirstOrDefault(each => each.Views.Contains(view));
            if (tab == null) return false;
            ShowDocTab(tab);
            return true;
        }

        /// <summary>タブの並びの中の、出しているタブの場所（_otherTabs の何番目の前か。0 ならいちばん左）。</summary>
        private int _tabIndex;

        /// <summary>
        /// この画面のページの中身が変わった数（どのページでも。OnViewTextChanged）。しまっている間にほかのタブで書き換えたタブは、出すときに元に戻すの履歴を捨てる
        /// （履歴には、ページを消す・戻す操作があり、ほかのタブで書き換えたあとの文書に当てると、本文が壊れうるため。ReloadFromOwner が履歴を捨てるのと同じわけ）。
        /// </summary>
        private int _editStamp;

        /// <summary>タブの並び（左から。出しているタブは null、ほかはそのタブ）。</summary>
        private List<DocTab> TabOrder()
        {
            var order = new List<DocTab>(_otherTabs);
            order.Insert(Math.Max(0, Math.Min(_tabIndex, order.Count)), null);
            return order;
        }

        /// <summary>この画面のページすべて（出していないタブの並びも）。見た目の設定を配る・外での書き換えを入れ直す所で使う。</summary>
        internal IEnumerable<MarkdownView> AllViews
        {
            get { return _stack.Concat(_otherTabs.SelectMany(tab => tab.Views)); }
        }

        /// <summary>
        /// タブをダブルクリックした: 同じ文書のタブをもう 1 つ、すぐ右に作って出す。初めは、今のタブのページの並び・カーソル・スクロールと同じ。
        /// </summary>
        private void AddDocTab()
        {
            if (_stack.Count == 0 || _stack[0].Owner == null || string.IsNullOrEmpty(_stack[0].FilePath))
            {
                Status("文書を開いていないので、タブを増やせません。");
                return;
            }
            if (WordPressLinkOf(_stack[0]) != null)
            {
                Status("WordPress の記事は、もう 1 つのタブで開けません。");
                return;
            }

            // 今の並びのうち、同じ文書のページの続く所まで（先頭はいつもルート）。ファイルから消えたページは写さない
            var root = _stack[0].Owner;
            var copies = new List<MarkdownView>();
            var places = new List<PageState>();
            foreach (var view in _stack)
            {
                if (!ReferenceEquals(view.Owner, root) || view.IsLost || !root.Contains(view.PageId)) break;
                var copy = CreateView();
                copy.SetMirror(true);
                copy.Bind(root, view.PageId);
                copy.SearchText = view.SearchText;
                copies.Add(copy);
                places.Add(new PageState { Line = view.TextArea.Caret.Line, Column = view.TextArea.Caret.Column, Scroll = view.VerticalOffset });
            }
            if (copies.Count == 0) return;

            var tab = new DocTab { Views = copies, Focused = copies[copies.Count - 1], Stamp = _editStamp };
            // カーソルとスクロールは、並べ終わってから置く（RestoreScreen と同じ）
            tab.Pending = delegate
            {
                for (var i = 0; i < copies.Count; i++)
                {
                    if (_stack.Contains(copies[i])) copies[i].RestorePosition(places[i].Line, places[i].Column, places[i].Scroll);
                }
            };
            _otherTabs.Insert(Math.Max(0, Math.Min(_tabIndex, _otherTabs.Count)), tab);   // 今のタブのすぐ右
            if (!ShowDocTab(tab)) _otherTabs.Remove(tab);   // まだ並べていないので、入れ物は無い
        }

        /// <summary>
        /// そのタブを出す（タブを押した）。今のタブはしまって写しにし、出すタブを、文書の今の中身に合わせてから打てるようにする。タブの場所は変わらない。
        /// 今のタブに、同じ文書でないページ（前の形の覚えなど）の未保存の編集があれば、先に保存するか尋ねる（しまうのは、同じ文書のページの続く所まで）。出せたら true。
        /// </summary>
        private bool ShowDocTab(DocTab tab)
        {
            DocTab stowed;
            return ShowDocTab(tab, out stowed);
        }

        /// <param name="stowed">しまった、今まで出していたタブ。</param>
        private bool ShowDocTab(DocTab tab, out DocTab stowed)
        {
            stowed = null;
            if (!_otherTabs.Contains(tab) || _stack.Count == 0) return false;

            var root = _stack[0].Owner;
            var keep = _stack.TakeWhile(view => ReferenceEquals(view.Owner, root) && !view.IsLost).ToList();
            if (root == null || keep.Count == 0) return false;
            if (!ConfirmLeaving(keep, null)) return false;

            StoreHeadingBookmarks();
            RememberFileStates();

            // 今のタブ: 写しにする（打った中身は、文書へ渡してから）
            foreach (var view in keep) view.SetMirror(true);
            var old = new DocTab { Views = keep, Focused = keep.Contains(_focused) ? _focused : keep[keep.Count - 1], Stamp = _editStamp };
            stowed = old;

            // 今の入れ物は、隠したまましまう（並びをそのまましまえるときだけ。同じ文書でないページが右に続いていたら、出すときに並べ直す）
            if (_host != null && keep.Count == _stack.Count)
            {
                old.Host = _host;
                old.Visible = new List<MarkdownView>(_visible);
                old.SpineScroll = _spineScroll;
                _host.Visibility = Visibility.Hidden;
                _host = null;
                _visible.Clear();
                _spineScroll = null;
            }

            // タブの場所はそのまま: 今のタブのあった場所にしまったタブ、押したタブのあった場所が出しているタブ
            var order = TabOrder();
            var shownAt = order.IndexOf(null);
            var tabAt = order.IndexOf(tab);
            order[shownAt] = old;
            order[tabAt] = null;
            _tabIndex = tabAt;
            _otherTabs.Clear();
            _otherTabs.AddRange(order.Where(each => each != null));

            // 出すタブ: 無くなったページから右は外し、文書の今の中身に合わせてから、打てるようにする
            var views = tab.Views;
            for (var i = 0; i < views.Count; i++)
            {
                var pageId = views[i].PageId ?? PageDocument.RootId;
                if (!ReferenceEquals(views[i].Owner, root) && root.Contains(pageId)) views[i].Bind(root, pageId);   // 文書を開き直していた: 同じ文書を指し直す
                if (ReferenceEquals(views[i].Owner, root) && root.Contains(pageId)) continue;
                views.RemoveRange(i, views.Count - i);
                DropHost(tab);   // 並びが変わった: 並べ直す
                break;
            }
            if (views.Count > 1) DropHost(tab);   // 帯のあるタブは並べ直す（帯の題は作ったときのもの。しまっている間に、ほかのタブで親のページの題が変わっていることがある）
            if (views.Count == 0)
            {
                var again = CreateView();   // ルートはいつもあるので起きないはずだが、空の並びを出さない
                again.SetMirror(true);
                again.Bind(root, PageDocument.RootId);
                views.Add(again);
            }
            var edited = tab.Stamp != _editStamp;   // しまっている間に、ほかのタブで書き換えた（下の入れ直しで数が進む前に見る）
            foreach (var view in views)
            {
                view.SetMirror(false);
                if (edited) view.Document.UndoStack.ClearAll();
                view.RecheckImages();   // しまっている間に描き直された図・画像を確かめ直す
            }
            old.Stamp = _editStamp;   // しまったタブの数は、出すタブの入れ直しが済んでから（入れ直しは文書を変えないので、しまったタブの履歴を捨てるわけにしない。2026-12-17 のレビュー）

            _stack.Clear();
            _stack.AddRange(views);
            _focused = tab.Focused != null && _stack.Contains(tab.Focused) ? tab.Focused : _stack[_stack.Count - 1];

            if (tab.Host != null)
            {
                // しまってあった入れ物を見せるだけ。今の入れ物（しまえなかった分）は RebuildStack と同じに外して捨てる
                foreach (var shown in _visible)
                {
                    shown.CaptureViewState();
                    Detach(shown.Frame);
                }
                _visible.Clear();
                if (_host != null)
                {
                    _host.Children.Clear();
                    _host.SizeChanged -= StackPanelHost_SizeChanged;
                    StackHosts.Children.Remove(_host);
                }
                _host = tab.Host;
                _visible.AddRange(tab.Visible);
                _spineScroll = tab.SpineScroll;
                tab.Host = null;
                tab.Visible = null;
                tab.SpineScroll = null;
                _host.Visibility = Visibility.Visible;
                FitSpines();
            }
            else
            {
                RebuildStack(false);
            }
            AfterStackChanged();

            if (tab.Pending != null)
            {
                var place = tab.Pending;
                tab.Pending = null;
                Dispatcher.BeginInvoke(place, DispatcherPriority.Loaded);
            }

            // 出したタブのエディタにフォーカスを置く。前のタブのエディタは画面から外れたので、置かないとキーがどこにも届かず、
            // Ctrl+PageUp・PageDown で回る途中、同じ文書のタブのある所で止まる（2026-12-18）。ほかのウィンドウ（表エディタなど）を使っている間は取らず、
            // この画面が前に出たときに置く（隣の画面から回ってきたときは、タブを出してから画面を前に出すので、まだ前に出ていない）
            NoteUi("画面 " + _windowNumber + " の同じ文書のタブ " + (_tabIndex + 1) + "/" + (_otherTabs.Count + 1) + " を出す");
            var target = _focused;
            Action focus = delegate
            {
                if (!ReferenceEquals(_focused, target) || !_stack.Contains(target)) return;

                // フォーカスが見えている部品（アウトライン・検索欄など）にあれば、そのまま。しまったタブのエディタにあった・どこにも無いときだけ置く
                var held = System.Windows.Input.FocusManager.GetFocusedElement(this) as UIElement;
                if (held == null || !held.IsVisible) target.Focus();
            };
            Dispatcher.BeginInvoke(new Action(delegate
            {
                if (IsActive)
                {
                    focus();
                    return;
                }
                EventHandler activated = null;
                activated = delegate
                {
                    Activated -= activated;
                    focus();
                };
                Activated += activated;
            }), DispatcherPriority.Loaded);
            return true;
        }

        /// <summary>出していないタブを閉じる。文書は、出しているタブが開いたままなので、何も尋ねない。</summary>
        private void CloseDocTab(DocTab tab)
        {
            var at = _otherTabs.IndexOf(tab);
            if (at < 0) return;
            if (at < _tabIndex) _tabIndex--;
            DropHost(tab);
            _otherTabs.RemoveAt(at);
            DropOutlineStashesOf(tab.Views);
            _windowListSignature = null;
            RefreshWindowLists();
            ScheduleRememberScreens();
        }

        /// <summary>
        /// 出しているタブの × : 同じ文書のほかのタブがあれば、このタブだけを閉じて隣のタブ（右、無ければ左）を出す（文書は開いたまま）。閉じたら true。
        /// ほかのタブが無ければ false（呼び出し側が、今までどおり画面を閉じる）。
        /// </summary>
        private bool CloseShownDocTab()
        {
            if (_otherTabs.Count == 0) return false;
            var next = _otherTabs[Math.Min(_tabIndex, _otherTabs.Count - 1)];
            DocTab stowed;
            if (ShowDocTab(next, out stowed)) CloseDocTab(stowed);   // 取りやめたら、何も閉じない
            return true;
        }

        /// <summary>
        /// 別のファイルを開いた・何も開いていない: ほかのタブは同じファイルのページしか持たないので、閉じる（AfterStackChanged から）。
        /// </summary>
        private void DropStaleTabs()
        {
            if (_otherTabs.Count == 0) return;
            var path = _stack.Count > 0 ? _stack[0].FilePath : null;
            foreach (var tab in _otherTabs.ToList())
            {
                if (tab.Views.Count > 0 && path != null && SamePath(tab.Views[0].FilePath, path)) continue;
                DropHost(tab);
                _otherTabs.Remove(tab);
            }
            _tabIndex = Math.Max(0, Math.Min(_tabIndex, _otherTabs.Count));
        }

        /// <summary>出していないタブの状態（次の起動で戻す。ページの並び・カーソル・スクロール）。無ければ null。</summary>
        private List<ScreenState> CaptureDocTabs()
        {
            return _otherTabs.Count == 0 ? null : _otherTabs.Select(tab => CaptureScreen(tab.Views, tab.Focused)).ToList();
        }

        /// <summary>
        /// 起動のとき、覚えていたほかのタブを戻す（今のタブを戻したあとで）。同じファイルのページだけを、あるところまで戻す。
        /// </summary>
        private void RestoreDocTabs(ScreenState screen)
        {
            if (screen == null || screen.Subs == null || _stack.Count == 0 || _otherTabs.Count > 0) return;
            var root = _stack[0].Owner;
            if (root == null || WordPressLinkOf(_stack[0]) != null) return;

            foreach (var saved in screen.Subs)
            {
                if (saved == null || saved.Pages == null) continue;
                var views = new List<MarkdownView>();
                var places = new List<PageState>();
                foreach (var page in saved.Pages)
                {
                    if (page == null || string.IsNullOrEmpty(page.File) || !SamePath(ShellActions.CanonicalPath(page.File), root.FilePath)) break;
                    var pageId = page.Page ?? PageDocument.RootId;
                    if (views.Count == 0 && pageId != PageDocument.RootId) break;   // 先頭はいつもルート
                    if (!root.Contains(pageId)) break;
                    var view = CreateView();
                    view.SetMirror(true);
                    view.Bind(root, pageId);
                    view.SearchText = page.Search;
                    views.Add(view);
                    places.Add(page);
                }
                if (views.Count == 0) continue;

                var tab = new DocTab { Views = views, Focused = views[Math.Max(0, Math.Min(saved.Focus, views.Count - 1))], Stamp = _editStamp };
                tab.Pending = delegate
                {
                    for (var i = 0; i < views.Count; i++)
                    {
                        if (_stack.Contains(views[i])) views[i].RestorePosition(places[i].Line, places[i].Column, places[i].Scroll);
                    }
                };
                _otherTabs.Add(tab);
            }

            _tabIndex = Math.Max(0, Math.Min(screen.MainTab, _otherTabs.Count));
            _windowListSignature = null;
            RefreshWindowLists();
        }

    }
}
