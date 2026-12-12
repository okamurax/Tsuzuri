using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using MimeKit;
using Tsuzuri.Mail;

namespace Tsuzuri.Views
{
    /// <summary>
    /// HTML のメールを見せる欄（2026-11-29。利用者の希望。SPEC 23章）。WebView2 で、下ごしらえ（Mail/MailHtml.cs）した HTML を見せる。
    /// 外から届いた HTML なので: 台本は動かさない・外へは読みに行かない（利用者が「表示する」を押したメールの画像・部品だけ）・リンクは中で開かず、行き先を見せて確かめてからいつものブラウザで開く・
    /// ダウンロードと許可の頼み（カメラ・通知など）は断る・新しい窓は開かない。WebView2 の作業フォルダは端末（TerminalView）とは別（%LOCALAPPDATA%\Tsuzuri\WebView2-mail）。
    /// 一度作った WebView2 は使い回す（メールを替えるたびに作り直さない）。
    /// </summary>
    public sealed class MailHtmlView : Border
    {
        private readonly WebView2 _web = new WebView2();
        private CoreWebView2 _core;
        private bool _initializing;
        private string _html = string.Empty;
        private Dictionary<string, MimePart> _inline = new Dictionary<string, MimePart>(StringComparer.OrdinalIgnoreCase);
        private bool _allowRemote;
        private int _generation;

        /// <summary>WebView2 を使えなかった（実行環境が無い等）。読む欄は文字の本文に戻す。</summary>
        public event Action<string> Failed;

        public MailHtmlView()
        {
            Background = System.Windows.Media.Brushes.White;
            // 読む欄いっぱいに広げず、見出しと同じ左右の余白を取り、下も空けて細い枠で囲む（2026-11-29。利用者の指摘。端まで白い HTML が来て、余白が無く見えた）。
            // 角は丸めない（WebView2 は別の窓なので、WPF の角丸では切り取れない）
            Margin = new Thickness(24, 0, 24, 18);
            BorderBrush = MailListView.Brush("BorderBrushSoft");
            BorderThickness = new Thickness(1);
            Child = _web;
            Loaded += delegate { Initialize(); };
        }

        /// <summary>WebView2 を捨てる（写しを見る画面を閉じたとき。2026-11-29 のレビュー）。</summary>
        public void Release()
        {
            try
            {
                Child = null;
                _core = null;
                _web.Dispose();
            }
            catch (Exception)
            {
            }
        }

        /// <summary>メールを見せる（html は MailHtml.Prepare の前の形。inline は埋め込みの部品）。</summary>
        public void Show(string html, Dictionary<string, MimePart> inline, bool allowRemote)
        {
            _html = MailHtml.Prepare(html, allowRemote);
            _inline = inline ?? new Dictionary<string, MimePart>(StringComparer.OrdinalIgnoreCase);
            _allowRemote = allowRemote;
            _generation++;
            Navigate();
        }

        private void Navigate()
        {
            if (_core == null) return;   // 用意ができたら Initialize が出す
            _core.Navigate(MailHtml.Origin + "message/" + _generation);
        }

        private async void Initialize()
        {
            if (_initializing || _core != null) return;
            _initializing = true;
            try
            {
                var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Tsuzuri", "WebView2-mail");
                var environment = await CoreWebView2Environment.CreateAsync(null, data, TerminalView.NoGpu ? new CoreWebView2EnvironmentOptions("--disable-gpu") : null);   // 設定の softwareRendering なら GPU を使わない（2026-12-11）
                await _web.EnsureCoreWebView2Async(environment);
                var core = _web.CoreWebView2;
                var settings = core.Settings;
                settings.IsScriptEnabled = false;
                settings.IsWebMessageEnabled = false;
                settings.AreDevToolsEnabled = false;
                settings.AreHostObjectsAllowed = false;
                settings.IsGeneralAutofillEnabled = false;
                settings.IsPasswordAutosaveEnabled = false;
                settings.IsStatusBarEnabled = true;   // リンクに載せると左下に本当の行き先が出る（見た目の字と違うリンクを見分けられるように）
                settings.AreBrowserAcceleratorKeysEnabled = false;
                core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
                core.WebResourceRequested += OnResource;
                core.NavigationStarting += OnNavigationStarting;
                core.NewWindowRequested += OnNewWindow;
                core.PermissionRequested += (sender, e) => e.State = CoreWebView2PermissionState.Deny;
                core.DownloadStarting += (sender, e) => e.Cancel = true;
                core.FrameNavigationStarting += (sender, e) => e.Cancel = true;
                _core = core;
                Navigate();
            }
            catch (Exception ex)
            {
                _initializing = false;
                var failed = Failed;
                if (failed != null) failed("HTML を見せる部品（WebView2）を使えないので、文字だけを出しています（" + ex.Message + "）");
            }
        }

        /// <summary>読み込みの頼みに答える: 仮の場所はこちらで出し、外へは「表示する」を押したメールの画像・部品だけを通す。</summary>
        private void OnResource(object sender, CoreWebView2WebResourceRequestedEventArgs e)
        {
            var uri = e.Request.Uri ?? string.Empty;
            if (uri.StartsWith(MailHtml.Origin, StringComparison.OrdinalIgnoreCase))
            {
                var path = uri.Substring(MailHtml.Origin.Length);
                if (path.StartsWith("message/", StringComparison.Ordinal))
                {
                    e.Response = Respond(200, "OK", "text/html; charset=utf-8", Encoding.UTF8.GetBytes(_html));
                    return;
                }
                if (path.StartsWith("cid/", StringComparison.Ordinal))
                {
                    MimePart part;
                    var id = Uri.UnescapeDataString(path.Substring(4));
                    var bytes = _inline.TryGetValue(id, out part) ? MailHtml.Bytes(part) : null;
                    if (bytes != null && part.ContentType.MediaType.Equals("image", StringComparison.OrdinalIgnoreCase))
                    {
                        e.Response = Respond(200, "OK", part.ContentType.MimeType, bytes);
                        return;
                    }
                }
                e.Response = Respond(404, "Not Found", "text/plain", new byte[0]);
                return;
            }
            // 外の画像・部品: 「表示する」を押したメールだけ（台本・frame などは CSP と設定で止まっている）
            var external = uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase);
            if (external && _allowRemote && (e.ResourceContext == CoreWebView2WebResourceContext.Image || e.ResourceContext == CoreWebView2WebResourceContext.Stylesheet
                                             || e.ResourceContext == CoreWebView2WebResourceContext.Font)) return;
            e.Response = Respond(403, "Blocked", "text/plain", new byte[0]);
        }

        private CoreWebView2WebResourceResponse Respond(int status, string reason, string type, byte[] bytes)
        {
            return _core.Environment.CreateWebResourceResponse(new MemoryStream(bytes), status, reason, "Content-Type: " + type + "\r\nCache-Control: no-store");
        }

        /// <summary>メールの中のリンク: 中では開かず、行き先を見せて確かめてから、いつものブラウザで開く（http・https だけ）。</summary>
        private void OnNavigationStarting(object sender, CoreWebView2NavigationStartingEventArgs e)
        {
            var uri = e.Uri ?? string.Empty;
            if (uri.StartsWith(MailHtml.Origin + "message/", StringComparison.OrdinalIgnoreCase)) return;
            e.Cancel = true;
            if (e.IsUserInitiated) Dispatcher.BeginInvoke(new Action(() => OpenLink(uri)));
        }

        private void OnNewWindow(object sender, CoreWebView2NewWindowRequestedEventArgs e)
        {
            e.Handled = true;
            if (e.IsUserInitiated)
            {
                var uri = e.Uri;
                Dispatcher.BeginInvoke(new Action(() => OpenLink(uri)));
            }
        }

        private void OpenLink(string uri)
        {
            Uri parsed;
            if (!Uri.TryCreate(uri, UriKind.Absolute, out parsed) || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
            {
                Dialog.Show(Window.GetWindow(this), "このリンクは開きません（ブラウザで開けるのは http・https のリンクだけ）:\n" + uri, "メール", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (Dialog.Show(Window.GetWindow(this), "このリンクをブラウザで開きますか？ 行き先を確かめてください（メールの見た目の字と違うことがあります）。\n\n" + parsed.AbsoluteUri,
                            "メール", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
            try
            {
                Process.Start(new ProcessStartInfo(parsed.AbsoluteUri) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Dialog.Show(Window.GetWindow(this), "開けませんでした: " + ex.Message, "メール", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }
}
