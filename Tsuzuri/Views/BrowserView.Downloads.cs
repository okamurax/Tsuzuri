using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;

namespace Tsuzuri.Views
{
    // BrowserView の一部: ダウンロードと、閲覧データを消す（2026-12-09。利用者の希望: ダウンロードを開けないと困る。履歴・キャッシュなどを消したい）。
    // ・ダウンロード: WebView2 の小さな一覧は出さず（e.Handled）、ツールバーの ⬇ を押すと出る一覧に並べる（名前・進み具合・開く・フォルダで表示・取り消し）。
    //   置き場所は WebView2 の決まり（利用者のダウンロードのフォルダ）。一覧はこの起動の間だけ（ファイルは消さない）。動くファイル（.exe など）を開く前は尋ねる。
    //   Claude には開かせない（開く口を作らない）。Claude の操作でダウンロードが始まったら、その答えで知らせる
    // ・閲覧データを消す: ⋮ から。期間と種類（閲覧履歴・ダウンロードの履歴・キャッシュ・Cookie とサイトのデータ・パスワード・入力の候補）を選んで消す
    public sealed partial class BrowserView
    {
        private sealed class DownloadEntry
        {
            public int Serial;
            public CoreWebView2DownloadOperation Operation;
            public string Name;
            public string Path;
            public TextBlock Status;
        }

        private readonly List<DownloadEntry> _downloads = new List<DownloadEntry>();

        /// <summary>ダウンロードが始まった回数（Claude の操作のあとに、始まったかを見る。一覧から消しても減らさない）。</summary>
        private int _downloadsStarted;
        private Button _downloadButton;
        private Popup _downloadPopup;
        private StackPanel _downloadList;

        private UIElement BuildDownloadButton()
        {
            _downloadButton = IconButton("", "ダウンロード");
            _downloadButton.Margin = new Thickness(4, 0, 0, 0);
            _downloadButton.Visibility = Visibility.Collapsed;   // 初めてダウンロードしたら出す（Chrome と同じ）
            _downloadList = new StackPanel();
            var scroll = new ScrollViewer { Content = _downloadList, MaxHeight = 440, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            var folder = new Button { Content = "ダウンロードのフォルダを開く", FontSize = 12, Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(12, 8, 12, 10), HorizontalAlignment = HorizontalAlignment.Left, Focusable = false };
            var style = Application.Current != null ? Application.Current.TryFindResource("ToolButton") as Style : null;
            if (style != null) folder.Style = style;
            folder.Click += delegate { OpenDownloadFolder(); };
            var body = new DockPanel { LastChildFill = true };
            var head = new TextBlock { Text = "最近のダウンロード", FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = DarkUi.Res("TextPrimary"), Margin = new Thickness(14, 12, 14, 6) };
            DockPanel.SetDock(head, Dock.Top);
            DockPanel.SetDock(folder, Dock.Bottom);
            body.Children.Add(head);
            body.Children.Add(folder);
            body.Children.Add(scroll);
            _downloadPopup = new Popup
            {
                PlacementTarget = _downloadButton,
                Placement = PlacementMode.Bottom,
                StaysOpen = false,
                AllowsTransparency = true,
                Child = new Border { Width = 380, Background = DarkUi.Res("SidebarBackground"), BorderBrush = DarkUi.Res("BorderBrushSoft"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Child = body },
            };
            _downloadButton.Click += delegate { ShowDownloads(); };
            return _downloadButton;
        }

        private void ShowDownloads()
        {
            _downloadButton.Visibility = Visibility.Visible;
            RebuildDownloads();
            _downloadPopup.IsOpen = true;
        }

        private void OnDownloadStarting(CoreWebView2DownloadStartingEventArgs e)
        {
            e.Handled = true;   // WebView2 の小さな一覧は出さない（こちらの一覧に並べる）
            var operation = e.DownloadOperation;
            var entry = new DownloadEntry { Serial = ++_downloadsStarted, Operation = operation, Path = e.ResultFilePath, Name = System.IO.Path.GetFileName(e.ResultFilePath) };
            _downloads.Add(entry);
            operation.BytesReceivedChanged += delegate { UpdateDownload(entry); };
            operation.StateChanged += delegate
            {
                if (operation.State != CoreWebView2DownloadState.InProgress)
                {
                    // 名前は、同じ名前があると落としてから「(1)」などに変わる
                    try
                    {
                        entry.Path = operation.ResultFilePath;
                        entry.Name = System.IO.Path.GetFileName(entry.Path);
                    }
                    catch (Exception)
                    {
                    }
                    if (_downloadPopup.IsOpen) RebuildDownloads();
                }
                UpdateDownload(entry);
                UpdateDownloadButton();
            };
            UpdateDownloadButton();
            ShowDownloads();
        }

        private void UpdateDownloadButton()
        {
            var running = _downloads.Count(item => State(item) == CoreWebView2DownloadState.InProgress);
            SetGlyph(_downloadButton, "", running > 0 ? DarkUi.Res("AccentText") : null);
            _downloadButton.ToolTip = running > 0 ? "ダウンロード（" + running + " 件を落としている）" : "ダウンロード";
        }

        private static CoreWebView2DownloadState State(DownloadEntry entry)
        {
            try
            {
                return entry.Operation.State;
            }
            catch (Exception)
            {
                return CoreWebView2DownloadState.Interrupted;
            }
        }

        private void RebuildDownloads()
        {
            _downloadList.Children.Clear();
            if (_downloads.Count == 0)
            {
                _downloadList.Children.Add(new TextBlock { Text = "（この起動の間のダウンロードは、まだ無い）", FontSize = 12, Foreground = DarkUi.Res("TextMuted"), Margin = new Thickness(14, 4, 14, 8) });
                return;
            }
            for (var index = _downloads.Count - 1; index >= 0; index--) _downloadList.Children.Add(DownloadRow(_downloads[index]));
        }

        private UIElement DownloadRow(DownloadEntry entry)
        {
            var state = State(entry);
            var name = new TextBlock { Text = entry.Name, FontSize = 13, Foreground = state == CoreWebView2DownloadState.Interrupted ? DarkUi.Res("TextMuted") : DarkUi.Res("TextPrimary"), TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = entry.Path };
            entry.Status = new TextBlock { FontSize = 11, Foreground = DarkUi.Res("TextMuted"), Margin = new Thickness(0, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
            UpdateDownload(entry);
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
            if (state == CoreWebView2DownloadState.Completed)
            {
                actions.Children.Add(LinkButton("開く", delegate { OpenDownload(entry); }));
                actions.Children.Add(LinkButton("フォルダで表示", delegate { RevealDownload(entry); }));
            }
            else if (state == CoreWebView2DownloadState.InProgress)
            {
                actions.Children.Add(LinkButton("取り消す", delegate
                {
                    try
                    {
                        entry.Operation.Cancel();
                    }
                    catch (Exception)
                    {
                    }
                }));
            }
            var row = new StackPanel { Margin = new Thickness(14, 6, 14, 6) };
            row.Children.Add(name);
            row.Children.Add(entry.Status);
            row.Children.Add(actions);
            var frame = new Border { Child = row, Background = Brushes.Transparent };
            frame.MouseEnter += delegate { frame.Background = DarkUi.Res("HoverFill"); };
            frame.MouseLeave += delegate { frame.Background = Brushes.Transparent; };
            if (state == CoreWebView2DownloadState.Completed) frame.MouseLeftButtonUp += (sender, e) => { if (!(e.OriginalSource is TextBlock && ((TextBlock)e.OriginalSource).Parent is Button)) OpenDownload(entry); };
            return frame;
        }

        private static Button LinkButton(string text, RoutedEventHandler click)
        {
            var button = new Button { Style = RoundStyle, Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(0, 0, 4, 0), Content = new TextBlock { Text = text, FontSize = 12, Foreground = DarkUi.Res("AccentText") } };
            button.Click += click;
            return button;
        }

        private void UpdateDownload(DownloadEntry entry)
        {
            if (entry.Status == null) return;
            try
            {
                var operation = entry.Operation;
                var received = (double)operation.BytesReceived;
                var totalValue = operation.TotalBytesToReceive;
                var total = totalValue.HasValue ? (double)totalValue.Value : 0;
                switch (operation.State)
                {
                    case CoreWebView2DownloadState.InProgress:
                        entry.Status.Text = SizeText(received) + (total > 0 ? " / " + SizeText(total) + "（" + Math.Floor(received * 100 / total).ToString(CultureInfo.InvariantCulture) + "%）" : string.Empty) + "　落としています";
                        break;
                    case CoreWebView2DownloadState.Completed:
                        entry.Status.Text = "済んだ　" + SizeText(total > 0 ? total : received) + "　" + SiteOf(operation.Uri);
                        break;
                    default:
                        entry.Status.Text = operation.InterruptReason == CoreWebView2DownloadInterruptReason.UserCanceled ? "取り消した" : "失敗した（" + operation.InterruptReason + "）";
                        break;
                }
            }
            catch (Exception)
            {
                entry.Status.Text = "（様子を読めない）";
            }
        }

        private static string SiteOf(string url)
        {
            Uri parsed;
            return Uri.TryCreate(url ?? string.Empty, UriKind.Absolute, out parsed) ? parsed.Host : string.Empty;
        }

        /// <summary>開くと、プログラムとして動くファイル（開く前に尋ねる）。</summary>
        private static readonly Regex Runnable = new Regex("\\.(exe|msi|msix|msixbundle|appx|appxbundle|bat|cmd|com|ps1|psm1|vbs|vbe|js|jse|wsf|wsh|hta|scr|pif|lnk|url|reg|jar|cpl|msc|application|appref-ms)$", RegexOptions.IgnoreCase);

        private void OpenDownload(DownloadEntry entry)
        {
            _downloadPopup.IsOpen = false;
            var owner = Window.GetWindow(this);
            if (!File.Exists(entry.Path))
            {
                Dialog.Show(owner, "ファイルが見つかりません（動かした・消したかもしれません）。" + System.Environment.NewLine + entry.Path, "ブラウザ");
                return;
            }
            if (Runnable.IsMatch(entry.Path)
                && Dialog.Show(owner, "「" + entry.Name + "」は、開くとプログラムとして動くファイルです（" + SiteOf(entry.Operation.Uri) + " から落としたもの）。信頼できる所のものだけ開いてください。開きますか？", "ブラウザ", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
            try
            {
                Process.Start(new ProcessStartInfo(entry.Path) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Dialog.Show(owner, "開けませんでした: " + ex.Message, "ブラウザ");
            }
        }

        private void RevealDownload(DownloadEntry entry)
        {
            _downloadPopup.IsOpen = false;
            try
            {
                if (File.Exists(entry.Path)) Process.Start("explorer.exe", "/select,\"" + entry.Path + "\"");
                else OpenDownloadFolder();
            }
            catch (Exception ex)
            {
                Dialog.Show(Window.GetWindow(this), "フォルダを開けませんでした: " + ex.Message, "ブラウザ");
            }
        }

        private void OpenDownloadFolder()
        {
            _downloadPopup.IsOpen = false;
            try
            {
                var folder = _core != null ? _core.Profile.DefaultDownloadFolderPath : null;
                if (string.IsNullOrEmpty(folder)) folder = System.IO.Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), "Downloads");
                Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Dialog.Show(Window.GetWindow(this), "フォルダを開けませんでした: " + ex.Message, "ブラウザ");
            }
        }

        // ---- 閲覧データを消す

        private async void ClearBrowsingData()
        {
            if (_core == null) return;
            var owner = Window.GetWindow(this);
            var choices = new[]
            {
                Tuple.Create("閲覧履歴", CoreWebView2BrowsingDataKinds.BrowsingHistory, true),
                Tuple.Create("ダウンロードの履歴（ファイルは消さない）", CoreWebView2BrowsingDataKinds.DownloadHistory, true),
                Tuple.Create("キャッシュした画像とファイル", CoreWebView2BrowsingDataKinds.DiskCache, true),
                Tuple.Create("Cookie と、ほかのサイトのデータ（ほとんどのサイトでログインが切れる）", CoreWebView2BrowsingDataKinds.AllSite, false),
                Tuple.Create("保存したパスワード", CoreWebView2BrowsingDataKinds.PasswordAutosave, false),
                Tuple.Create("保存した入力の候補（住所・名前など）", CoreWebView2BrowsingDataKinds.GeneralAutofill, false),
            };
            var ranges = new[]
            {
                Tuple.Create("過去 1 時間", TimeSpan.FromHours(1)),
                Tuple.Create("過去 24 時間", TimeSpan.FromDays(1)),
                Tuple.Create("過去 7 日間", TimeSpan.FromDays(7)),
                Tuple.Create("過去 4 週間", TimeSpan.FromDays(28)),
                Tuple.Create("全期間", TimeSpan.Zero),
            };
            var range = new ComboBox { Margin = new Thickness(0, 4, 0, 12), MinWidth = 160, HorizontalAlignment = HorizontalAlignment.Left };
            foreach (var item in ranges) range.Items.Add(item.Item1);
            range.SelectedIndex = ranges.Length - 1;
            var boxes = choices.Select(item => new CheckBox { Content = item.Item1, IsChecked = item.Item3, Foreground = DarkUi.Res("TextPrimary"), Margin = new Thickness(0, 4, 0, 4) }).ToList();
            var ok = new Button { Content = "消す", IsDefault = true, Padding = new Thickness(18, 4, 18, 4), Margin = new Thickness(0, 0, 8, 0) };
            var cancel = new Button { Content = "キャンセル", IsCancel = true, Padding = new Thickness(12, 4, 12, 4) };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
            buttons.Children.Add(ok);
            buttons.Children.Add(cancel);
            var body = new StackPanel { Margin = new Thickness(18), MinWidth = 420 };
            body.Children.Add(new TextBlock { Text = "期間", Foreground = DarkUi.Res("TextPrimary") });
            body.Children.Add(range);
            foreach (var box in boxes) body.Children.Add(box);
            body.Children.Add(new TextBlock { Text = "このブラウザ（Tsuzuri）のものだけを消します。Edge・Chrome のものには触れません。元に戻せません。", FontSize = 11, Foreground = DarkUi.Res("TextMuted"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0), MaxWidth = 420, HorizontalAlignment = HorizontalAlignment.Left });
            body.Children.Add(buttons);
            var window = new Window { Title = "閲覧データを消す — ブラウザ", Content = body, SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = owner, ShowInTaskbar = false, Background = DarkUi.Res("PageBackground") };
            DarkUi.Prepare(window);
            ok.Click += delegate { window.DialogResult = true; };
            if (window.ShowDialog() != true) return;
            CoreWebView2BrowsingDataKinds kinds = 0;
            for (var index = 0; index < choices.Length; index++) if (boxes[index].IsChecked == true) kinds |= choices[index].Item2;
            if (kinds == 0) return;
            var span = ranges[Math.Max(0, range.SelectedIndex)].Item2;
            try
            {
                var profile = _core.Profile;
                if (span == TimeSpan.Zero) await profile.ClearBrowsingDataAsync(kinds);
                else await profile.ClearBrowsingDataAsync(kinds, DateTime.Now - span, DateTime.Now);
                if ((kinds & CoreWebView2BrowsingDataKinds.DownloadHistory) != 0)
                {
                    _downloads.RemoveAll(item => State(item) != CoreWebView2DownloadState.InProgress);
                    if (_downloads.Count == 0) _downloadButton.Visibility = Visibility.Collapsed;
                }
                Dialog.Show(owner, "消しました。", "ブラウザ");
            }
            catch (Exception ex)
            {
                Dialog.Show(owner, "消せませんでした: " + ex.Message, "ブラウザ");
            }
        }
    }
}
