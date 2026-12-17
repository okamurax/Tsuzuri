using System.Collections.Generic;
using System.Runtime.Serialization;

namespace Tsuzuri.Markdown
{
    /// <summary>
    /// 画面の状態（SPEC 4章・7章。2026-10-25）。終了したとき（app.json）とブックマークを登録したとき（state.json）に覚え、
    /// 起動したとき・ブックマークを開いたときに、そのとおりに戻す。
    /// 開いていたページの並びと、それぞれのカーソル・スクロール・検索欄、フォーカス、ランチャー、つまみで出していたもの。
    /// </summary>
    [DataContract]
    public sealed class ScreenState : IExtensibleDataObject
    {
        /// <summary>この版が知らない項目。読んだまま書き戻す（AppSettings と同じ）。</summary>
        ExtensionDataObject IExtensibleDataObject.ExtensionData { get; set; }

        /// <summary>開いていたページ。左から。先頭はファイルのルート。</summary>
        [DataMember(Name = "pages")]
        public List<PageState> Pages { get; set; }

        /// <summary>フォーカスのあったページ（Pages の何番目か）。</summary>
        [DataMember(Name = "focus")]
        public int Focus { get; set; }

        /// <summary>ランチャー（とファイラー）を開いていたか。</summary>
        [DataMember(Name = "launcher", EmitDefaultValue = false)]
        public bool Launcher { get; set; }

        /// <summary>
        /// 本文の左下のつまみで出していたもの（2026-12-01。利用者の希望: 起動し直しても、つまみのオンオフを戻す）。"calendar"・"mail"・"com"。ランチャーは Launcher。無ければ null。
        /// 起動したときだけ戻す（ブックマークを開いたときは戻さない。ブックマークでメーラーが開け閉めされないように）。
        /// </summary>
        [DataMember(Name = "sideTab", EmitDefaultValue = false)]
        public string SideTab { get; set; }

        /// <summary>
        /// WordPress の記事を開いていたら、そのサイトの URL と記事の番号（2026-10-31）。一時ファイルは閉じたら消すので、Pages は空にして、
        /// 起動したときに WordPress から読み込み直す。新しい記事（まだ WordPress に作っていない）は覚えない。
        /// </summary>
        [DataMember(Name = "wordpressSite", EmitDefaultValue = false)]
        public string WordPressSite { get; set; }

        [DataMember(Name = "wordpressPost", EmitDefaultValue = false)]
        public int WordPressPost { get; set; }

        /// <summary>
        /// 同じ文書の、出していないタブ（2026-12-17。それぞれのページの並び。タブの並びの順。MainWindow.DocTabs.cs）。終了したときの画面にだけ覚える（ブックマークには覚えない）。無ければ null。
        /// </summary>
        [DataMember(Name = "subs", EmitDefaultValue = false)]
        public List<ScreenState> Subs { get; set; }

        /// <summary>タブの並びの中の、出していたタブの場所（Subs の何番目の前か。0 ならいちばん左）。</summary>
        [DataMember(Name = "mainTab", EmitDefaultValue = false)]
        public int MainTab { get; set; }
    }

    /// <summary>開いていた1ページぶん。</summary>
    [DataContract]
    public sealed class PageState : IExtensibleDataObject
    {
        /// <summary>この版が知らない項目。読んだまま書き戻す（AppSettings と同じ）。</summary>
        ExtensionDataObject IExtensibleDataObject.ExtensionData { get; set; }

        [DataMember(Name = "file")]
        public string File { get; set; }

        /// <summary>ファイルの中のページ。空ならルート。</summary>
        [DataMember(Name = "page")]
        public string Page { get; set; }

        /// <summary>カーソルの行と桁（1 始まり）。</summary>
        [DataMember(Name = "line")]
        public int Line { get; set; }

        [DataMember(Name = "column")]
        public int Column { get; set; }

        /// <summary>縦のスクロールの位置。</summary>
        [DataMember(Name = "scroll")]
        public double Scroll { get; set; }

        /// <summary>そのページの検索欄に入れていた文字。</summary>
        [DataMember(Name = "search", EmitDefaultValue = false)]
        public string Search { get; set; }
    }
}
