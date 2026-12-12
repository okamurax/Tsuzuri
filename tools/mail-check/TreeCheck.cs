using System.Collections.Generic;
using System.Linq;
using Tsuzuri.Mail;

// フォルダの列の開く・閉じる（Mail/MailFolderTree.cs。2026-12-10）の確かめ。画面（MailListView）は、ここで決めた行を出すだけ。
public static class TreeCheck
{
    private static MailFolderInfo F(string fullName, int depth, string role = null)
    {
        return new MailFolderInfo { FullName = fullName, Name = fullName.Split('/').Last(), Depth = depth, Separator = '/', Selectable = true, Role = role };
    }

    private static string Shown(List<MailFolderTreeRow> rows)
    {
        return string.Join(" ", rows.Select(row => row.Folder.FullName + (row.HasChildren ? row.Open ? "[-]" : "[+]" : "")));
    }

    public static void Run(Checker check)
    {
        // 木の順（親のすぐ下に子）。[Gmail] の中に役のフォルダがある
        var folders = new List<MailFolderInfo>
        {
            F("INBOX", 0, "inbox"),
            F("INBOX/a", 1),
            F("仕事", 0),
            F("仕事/2024", 1),
            F("仕事/2024/1月", 2),
            F("仕事/2025", 1),
            F("[Gmail]", 0),
            F("[Gmail]/Sent", 1, "sent"),
            F("[Gmail]/All", 1),
            F("趣味", 0),
        };
        var open = new HashSet<string>();
        var closed = new HashSet<string>();
        var rows = MailFolderTree.Rows("a", folders, open, closed);
        check("フォルダの木: 初めは一番上の段だけ（中に役のフォルダがある入れ物は開く）", Shown(rows) == "INBOX[+] 仕事[+] [Gmail][-] [Gmail]/Sent [Gmail]/All 趣味", Shown(rows));

        MailFolderTree.Toggle("a", folders, "仕事", open, closed);
        rows = MailFolderTree.Rows("a", folders, open, closed);
        check("フォルダの木: 開くと子だけ（孫は出さない）", Shown(rows) == "INBOX[+] 仕事[-] 仕事/2024[+] 仕事/2025 [Gmail][-] [Gmail]/Sent [Gmail]/All 趣味", Shown(rows));

        MailFolderTree.Toggle("a", folders, "[Gmail]", open, closed);
        rows = MailFolderTree.Rows("a", folders, open, closed);
        check("フォルダの木: 役のフォルダの入れ物も、利用者が閉じれば閉じる", Shown(rows) == "INBOX[+] 仕事[-] 仕事/2024[+] 仕事/2025 [Gmail][+] 趣味", Shown(rows));

        MailFolderTree.Toggle("a", folders, "仕事", open, closed);
        rows = MailFolderTree.Rows("a", folders, open, closed);
        check("フォルダの木: 閉じると中を全部隠す", Shown(rows) == "INBOX[+] 仕事[+] [Gmail][+] 趣味", Shown(rows));

        var changed = MailFolderTree.Reveal("a", folders, "仕事/2024/1月", open, closed);
        rows = MailFolderTree.Rows("a", folders, open, closed);
        check("フォルダの木: 選んだフォルダが見えるように、上を全部開く", changed && Shown(rows) == "INBOX[+] 仕事[-] 仕事/2024[-] 仕事/2024/1月 仕事/2025 [Gmail][+] 趣味", Shown(rows));
        check("フォルダの木: もう見えていれば何も変えない", !MailFolderTree.Reveal("a", folders, "仕事/2024/1月", open, closed) && !MailFolderTree.Reveal("a", folders, "趣味", open, closed) && !MailFolderTree.Reveal("a", folders, "無い", open, closed));

        var other = MailFolderTree.Rows("b", folders, open, closed);
        check("フォルダの木: 開き方はアカウントごと", Shown(other) == "INBOX[+] 仕事[+] [Gmail][-] [Gmail]/Sent [Gmail]/All 趣味", Shown(other));

        // アカウント（一番上の段）ごと畳む（2026-12-12。利用者の希望: PST や IMAP を足していくと、全部広がっていると邪魔）
        check("アカウントの畳み: 初めは開いている", MailFolderTree.AccountOpen("a", closed));
        MailFolderTree.ToggleAccount("a", open, closed);
        rows = MailFolderTree.Rows("a", folders, open, closed);
        check("アカウントの畳み: 畳むとフォルダを1つも出さない", !MailFolderTree.AccountOpen("a", closed) && rows.Count == 0, Shown(rows));
        other = MailFolderTree.Rows("b", folders, open, closed);
        check("アカウントの畳み: ほかのアカウントは畳まない", other.Count > 0 && MailFolderTree.AccountOpen("b", closed), Shown(other));
        MailFolderTree.ToggleAccount("a", open, closed);
        rows = MailFolderTree.Rows("a", folders, open, closed);
        check("アカウントの畳み: 広げると、中のフォルダの開き方は畳む前のまま", Shown(rows) == "INBOX[+] 仕事[-] 仕事/2024[-] 仕事/2024/1月 仕事/2025 [Gmail][+] 趣味", Shown(rows));
        MailFolderTree.ToggleAccount("a", open, closed);
        changed = MailFolderTree.Reveal("a", folders, "趣味", open, closed);
        rows = MailFolderTree.Rows("a", folders, open, closed);
        check("アカウントの畳み: 畳んだアカウントのフォルダを選んだら（AI・探した結果から）、広げる", changed && MailFolderTree.AccountOpen("a", closed) && rows.Count > 0, Shown(rows));
        check("アカウントの畳み: アカウントの印はフォルダの印と重ならない（名前の空のフォルダは無い）", !open.Contains(MailFolderTree.Key("a", "")) && MailFolderTree.Key("a", "") != MailFolderTree.Key("a", "INBOX"));

        var single = MailFolderTree.Rows("a", new List<MailFolderInfo> { F("x", 0), F("y", 0) }, open, closed);
        check("フォルダの木: 子が無ければ印を出さない", Shown(single) == "x y", Shown(single));
    }
}
