using System;
using System.Linq;
using Tsuzuri;

// 共通ターミナルの、文字だけで決まる判断（Tsuzuri/TerminalText.cs。2026-12-08）の確かめ。
// ・画面の最後の行が、プロンプトだけか・問いか・それ以外か（プロンプトだけのときにしか、Claude の行を Enter 付きで送らない）
// ・利用者が打ったキーの並びの意味（止める・Enter・字を打った・入力欄に字が残る）
// ・Claude に渡す画面の、秘密の値を伏せる
// 間違えると、機器に意図しない行を実行させる・秘密を渡すので、見つかった場面はここに足してから直す。
internal static class Program
{
    private static int _failed;

    private static int Main()
    {
        // ---- 最後の行: プロンプトだけ
        Kind("PowerShell", @"PS C:\Users\me>", TerminalText.LineKind.Prompt);
        Kind("PowerShell（後ろに空白）", @"PS C:\Users\me> ", TerminalText.LineKind.Prompt);
        Kind("RTX の利用者", "RTX1210>", TerminalText.LineKind.Prompt);
        Kind("RTX の管理者", "RTX1210# ", TerminalText.LineKind.Prompt);
        Kind("bash", "user@host:~$ ", TerminalText.LineKind.Prompt);
        Kind("root", "[root@host ~]# ", TerminalText.LineKind.Prompt);
        Kind("zsh", "host% ", TerminalText.LineKind.Prompt);
        Kind("続きの行", ">> ", TerminalText.LineKind.Prompt);
        Kind("名前に password を含むホスト", "[admin@password-server ~]$ ", TerminalText.LineKind.Prompt);

        Kind("starship などの矢印", "~/work ❯ ", TerminalText.LineKind.Prompt);

        // ---- 最後の行: 進み具合（終わりが % でも、前が数字ならプロンプトではない。2026-12-08 のレビュー）
        Kind("apt の進み具合", "Reading package lists... 45%", TerminalText.LineKind.Busy);
        Kind("100%", "100%", TerminalText.LineKind.Busy);
        Kind("進み具合（空白あり）", "Progress: 50 %", TerminalText.LineKind.Busy);

        // ---- 伏せたあとの行で判定しない（2026-12-08 のレビュー。判定には伏せる前の行を使う。伏せると、プロンプトが問いに・問いが「それ以外」に化ける）
        Check("伏せると判定が変わる例がある（だから伏せる前の行で判定する）: ホスト名",
            TerminalText.KindOf("[admin@password-server ~]$ ") == TerminalText.LineKind.Prompt
            && TerminalText.KindOf(TerminalText.MaskSecrets("[admin@password-server ~]$ ")) != TerminalText.LineKind.Prompt);
        Kind("token を含む問い（伏せる前）", "Reset API token? [y/N] ", TerminalText.LineKind.Question);

        // ---- 出力の途中の行で、たまたま終わりが > # $ % のもの（2026-12-08 のレビュー）
        Kind("HTML の終わり", "</html>", TerminalText.LineKind.Busy);
        Kind("山かっこの出力", "<done>", TerminalText.LineKind.Busy);
        Kind("# の並び", "##########", TerminalText.LineKind.Busy);
        Kind("矢印の進み具合", "=====>", TerminalText.LineKind.Busy);
        Kind("矢印", "---->", TerminalText.LineKind.Busy);
        Kind("Python", ">>>", TerminalText.LineKind.Prompt);
        Kind("プロンプトの形の問い", "Enter password>", TerminalText.LineKind.Question);
        Kind("山かっこの (y/n)", "Overwrite? <y/n>", TerminalText.LineKind.Question);
        Kind("山かっこの (yes/no)", "Proceed? <yes/no>", TerminalText.LineKind.Question);
        foreach (var line in new[] { "Are you sure? [confirm]", "--More--", "Username: ", "Enter choice [1-3]:" })
            Check("Prompt にしない: " + line, TerminalText.KindOf(line) != TerminalText.LineKind.Prompt);

        // ---- プロンプトの頭（つなぎ先が変わった・切れたのを見分ける。2026-12-08 のレビュー）
        Head("PowerShell", @"PS C:\Users\me> ", "PS");
        Head("PowerShell（フォルダを移った）", @"PS C:\work> ", "PS");
        Head("RTX の利用者", "RTX1210> ", "RTX1210");
        Head("RTX の管理者", "RTX1210# ", "RTX1210");
        Head("Cisco の設定モード", "Router(config)# ", "Router");
        Head("bash", "user@host:~$ ", "user@host");
        Head("bash（フォルダを移った）", "user@host:/etc/nginx$ ", "user@host");
        Head("root", "[root@host ~]# ", "root@host");
        Head("続きの行", ">> ", "");
        Check("プロンプトの頭: ssh が切れて PowerShell に戻ると変わる", TerminalText.PromptHead("RTX1210# ") != TerminalText.PromptHead(@"PS C:\Users\me> "));
        Check("プロンプトの頭: 管理者に入っても変わらない", TerminalText.PromptHead("RTX1210> ") == TerminalText.PromptHead("RTX1210# "));

        // ---- つなぎ先が変わったか（続けて送っている途中。2026-12-08 の再レビュー）
        Changed("RTX → 手元の PowerShell（切れた）", "RTX1210# ", @"PS C:\Users\me> ", true);
        Changed("頭の無い機器 → 手元の PowerShell（切れた）", "# ", @"PS C:\Users\me> ", true);
        Changed("頭の無い bash → 手元の PowerShell", "$ ", @"PS C:\Users\me> ", true);
        Changed("手元の PowerShell → ssh の先", @"PS C:\Users\me> ", "user@host:~$ ", true);
        Changed("手元の PowerShell → 頭の無い機器", @"PS C:\Users\me> ", "> ", true);
        Changed("PowerShell のまま（フォルダを移った）", @"PS C:\Users\me> ", @"PS C:\work> ", false);
        Changed("PowerShell の続きの行", @"PS C:\Users\me> ", ">> ", false);
        Changed("RTX の管理者に入った", "RTX1210> ", "RTX1210# ", false);
        Changed("RTX の pp を選んだ", "RTX1210# ", "RTX1210pp1# ", false);
        Changed("RTX の pp から戻った", "RTX1210pp1# ", "RTX1210# ", false);
        Changed("Cisco の設定モード", "Router# ", "Router(config)# ", false);
        Changed("bash でフォルダを移った", "user@host:~$ ", "user@host:/etc$ ", false);
        Changed("別のホストへ", "user@host1:~$ ", "user@host2:~$ ", true);
        Changed("頭の無いどうし", "# ", "> ", false);

        // ---- 送った行のエコーか（送った行が % や # で終わると、エコーの行がプロンプトに見える）
        Check("エコー: プロンプト＋送った行", TerminalText.IsEcho("RTX1210# echo 100%", "echo 100%"));
        Check("エコー: 送った行が # だけでも、プロンプトそのものはエコーにしない", !TerminalText.IsEcho("RTX1210#", "#"));
        Check("エコー: 違う行", !TerminalText.IsEcho("RTX1210# ", "show config"));
        Check("エコー: 空の行は見ない", !TerminalText.IsEcho("RTX1210# ", ""));

        // ---- 最後の行: 入力欄に字が残っている・まだ動いている（プロンプトだけではない）
        Kind("履歴から呼び出したコマンド", @"PS C:\Users\me> Remove-Item .\x -Recurse", TerminalText.LineKind.Busy);
        Kind("打ちかけ", "RTX1210# ip route default gateway", TerminalText.LineKind.Busy);
        Kind("出力の途中", "64 bytes from 192.0.2.1: icmp_seq=3 ttl=64 time=1.2 ms", TerminalText.LineKind.Busy);
        Kind("空", "", TerminalText.LineKind.Busy);
        Kind("null", null, TerminalText.LineKind.Busy);
        Kind("more の途中", "---つづく---", TerminalText.LineKind.Busy);
        Kind("プロンプトのあとに打った password の行", "RTX1210# login password", TerminalText.LineKind.Question);   // Prompt でなければよい（送らない）

        // ---- 最後の行: 問い
        Kind("Password:", "Password: ", TerminalText.LineKind.Question);
        Kind("password（小文字・コロンなし）", "password", TerminalText.LineKind.Question);
        Kind("sudo", "[sudo] password for user: ", TerminalText.LineKind.Question);
        Kind("ssh の鍵", "Enter passphrase for key '/home/user/.ssh/id_ed25519': ", TerminalText.LineKind.Question);
        Kind("ssh のパスワード", "user@192.0.2.10's password: ", TerminalText.LineKind.Question);
        Kind("日本語", "パスワード: ", TerminalText.LineKind.Question);
        Kind("RTX の保存", "Save new configuration ? (Y/N)", TerminalText.LineKind.Question);
        Kind("RTX の再起動", "Do you want to restart ? (Y/N)", TerminalText.LineKind.Question);
        Kind("[y/N]", "Proceed with installation? [y/N] ", TerminalText.LineKind.Question);
        Kind("[Y/n]", "Do you want to continue? [Y/n] ", TerminalText.LineKind.Question);
        Kind("ssh の初めての相手", "Are you sure you want to continue connecting (yes/no/[fingerprint])? ", TerminalText.LineKind.Question);
        Kind("PowerShell の確かめ", "[Y] Yes  [A] Yes to All  [N] No  [L] No to All  [S] Suspend  [?] Help (default is \"Y\"): ", TerminalText.LineKind.Busy);   // Prompt でなければよい

        // Prompt と見なすのは、上の「プロンプトだけ」に挙げた形だけ（ほかは全部、送らない側）
        foreach (var line in new[] { "Password: ", "Save new configuration ? (Y/N)", "RTX1210# show config", "abc", "100%完了 ", "Progress: 50% done", "12%", "Username:", "---つづく---", "login: " })
            Check("Prompt にしない: " + line, TerminalText.KindOf(line) != TerminalText.LineKind.Prompt);

        // ---- 打ったキー
        Input("Esc だけ", "\x1b", cancel: true);
        Input("Ctrl+C", "\x03", cancel: true, ctrlC: true);
        Input("Enter だけ", "\r", enterOnly: true);
        Input("字", "a", typed: true, leaves: true);
        Input("Backspace", "\b", typed: true, leaves: true);
        Input("DEL", "\x7f", typed: true, leaves: true);
        Input("←", "\x1b[D");
        Input("→", "\x1b[C");
        Input("↑（履歴）", "\x1b[A", typed: true, leaves: true);
        Input("↓（履歴）", "\x1b[B", typed: true, leaves: true);
        Input("↑（アプリのモード）", "\x1bOA", typed: true, leaves: true);
        Input("印の付いた貼り付け（複数行）", "\x1b[200~ip route a\rip route b\r\x1b[201~", typed: true, leaves: true);
        Input("印の無い貼り付け（改行で終わる）", "show config\r", typed: true, leaves: false);
        Input("印の無い貼り付け（改行のあとに字）", "show config\rshow status", typed: true, leaves: true);
        Input("空白だけ＋Enter", " \r", enterOnly: true);
        // 字でないキー（2026-12-08 のレビュー。続けて送っている最中は、ESC で始まる並び（矢印・フォーカスの知らせ）のほかは、どのキーでも止める）
        Input("Tab（補完で入力欄に字が入る）", "\t", typed: true, leaves: true);
        Check("打ったキー: Ctrl+Z は「キーを押した」", TerminalText.ReadInput("\x1a").Key);
        Check("打ったキー: Ctrl+D は「キーを押した」", TerminalText.ReadInput("\x04").Key);
        Check("打ったキー: Enter は「キーを押した」", TerminalText.ReadInput("\r").Key);
        Check("打ったキー: 字は「キーを押した」", TerminalText.ReadInput("a").Key);
        Check("打ったキー: ← は「キーを押した」にしない", !TerminalText.ReadInput("\x1b[D").Key);
        Check("打ったキー: フォーカスの知らせは「キーを押した」にしない", !TerminalText.ReadInput("\x1b[I").Key && !TerminalText.ReadInput("\x1b[O").Key);

        // ---- 伏せる
        Mask("password の行", "login password secret123", "login password ***");
        Mask("= の形", "password=hunter2", "password=***");
        Mask("前に字の付いた名前", "DB_PASSWORD=hunter2", "DB_PASSWORD=***");
        Mask("AWS", "AWS_SECRET_ACCESS_KEY=abcdEFGH", "AWS_SECRET_ACCESS_KEY=***");
        Mask("export", "export API_KEY=abc123", "export API_KEY=***");
        Mask("JSON", "  \"password\": \"hunter2\",", "  \"password\": ***");
        Mask("JSON のトークン", "{\"access_token\":\"eyJabc\"}", "{\"access_token\":***");
        Mask("Authorization", "Authorization: Bearer eyJabc.def", "Authorization: ***");
        Mask("RTX の事前共有鍵", "ipsec ike pre-shared-key 1 text mykey", "ipsec ike pre-shared-key ***");
        Mask("RTX の pp auth", "pp auth myname user01 pass01", "pp auth myname ***");
        Mask("RTX の auth user", "auth user 1 user01 pass01", "auth user ***");
        Mask("RTX の l2tp", "l2tp tunnel auth on tunnelkey", "l2tp tunnel auth on ***");
        Mask("SNMP", "snmp community read-only public", "snmp community ***");
        // 「auth=password」の password から後ろを伏せる（伏せすぎる側。パスワードの値が渡らなければよい）
        Check("伏せる: ssh の config.txt", !TerminalText.MaskSecrets("srv | 192.0.2.1:22 | auth=password | user=u | passwd=hunter2").Contains("hunter2"));
        Mask("passwd= の形", "user=u | passwd=hunter2", "user=u | passwd=***");
        Mask("問いの行は変えない", "Password: ", "Password: ");
        Mask("関係ない行は変えない", "ip route default gateway 192.0.2.1", "ip route default gateway 192.0.2.1");
        Mask("プロンプトは変えない", @"PS C:\Users\me> ", @"PS C:\Users\me> ");

        var key = new[] { "$ cat id_rsa", "-----BEGIN OPENSSH PRIVATE KEY-----", "b3BlbnNzaC1rZXktdjEAAAAA", "AAAAB3NzaC1yc2EAAAADAQAB", "-----END OPENSSH PRIVATE KEY-----", "$ " };
        var maskedKey = TerminalText.MaskLines(key).ToArray();
        Check("秘密鍵の塊: 行の数は変えない", maskedKey.Length == key.Length);
        Check("秘密鍵の塊: 前の行は残す", maskedKey[0] == key[0]);
        Check("秘密鍵の塊: 中身を渡さない", !string.Join("\n", maskedKey).Contains("b3Blbn") && !string.Join("\n", maskedKey).Contains("AAAAB3"));
        Check("秘密鍵の塊: あとの行は残す", maskedKey[5] == key[5]);
        var open = TerminalText.MaskLines(new[] { "-----BEGIN RSA PRIVATE KEY-----", "MIIEpAIBAAKCAQEA", "more" }).ToArray();
        Check("秘密鍵の塊: END が無くても終わりまで伏せる", !string.Join("\n", open).Contains("MIIE") && !string.Join("\n", open).Contains("more"));

        // 窓が鍵の途中から始まる（今の状態の「最後の 20 行」に BEGIN が入らない。2026-12-08 の再レビュー）
        var tail = new[] { "b3BlbnNzaC1rZXktdjEAAAAABG5vbmUAAAAEbm9uZQAAAAAAAAABAAABlwAAAAdzc2gtcn", "NhAAAAAwEAAQAAAYEAu1x2y3z4A5B6C7D8E9F0G1H2I3J4K5L6M7N8O9P0Q1R2S3T4U5V6W7", "AAAAB3NzaC1yc2EAAAADAQABAAABgQC7XHbLfPgDkHoLsPwT0X8bUfYjcni0rkvozs3w8=", "-----END OPENSSH PRIVATE KEY-----", "$ " };
        var maskedTail = string.Join("\n", TerminalText.MaskLines(tail));
        Check("秘密鍵の塊: BEGIN が無くても END までを伏せる", !maskedTail.Contains("b3Blbn") && !maskedTail.Contains("NhAAAA") && !maskedTail.Contains("AAAAB3"));
        var middle = new[] { "b3BlbnNzaC1rZXktdjEAAAAABG5vbmUAAAAEbm9uZQAAAAAAAAABAAABlwAAAAdzc2gtcn", "NhAAAAAwEAAQAAAYEAu1x2y3z4A5B6C7D8E9F0G1H2I3J4K5L6M7N8O9P0Q1R2S3T4U5V6W7" };
        Check("秘密鍵の塊: BEGIN も END も無い途中（Base64 だけの長い行の並び）も伏せる", !string.Join("\n", TerminalText.MaskLines(middle)).Contains("b3Blbn"));
        var pgp = string.Join("\n", TerminalText.MaskLines(new[] { "-----BEGIN PGP PRIVATE KEY BLOCK-----", "lQOYBGabcdEFGHijklMNOP", "-----END PGP PRIVATE KEY BLOCK-----" }));
        Check("秘密鍵の塊: PGP", !pgp.Contains("lQOYB"));
        Check("伏せない: 1行だけの長い英数字（コミットの番号など）", TerminalText.MaskLines(new[] { "3f2a9c1e5b7d4f6a8c0e2b4d6f8a0c2e4b6d8f0a" }).First() == "3f2a9c1e5b7d4f6a8c0e2b4d6f8a0c2e4b6d8f0a");
        Mask("WireGuard", "PrivateKey = abcDEF123456=", "PrivateKey = ***");
        Mask("WireGuard の事前共有鍵", "PresharedKey = abcDEF123456=", "PresharedKey = ***");
        Mask("psk", "wpa-psk mysecretphrase", "wpa-psk ***");
        Mask("URL の中のパスワード", "git clone https://user:ghp_abc123@example.com/repo.git", "git clone https://user:***@example.com/repo.git");

        // 端末が自分で返す答え（色の問い合わせなど）は、キーを押したことにしない（続けて送っている列を止めない）
        Check("打ったキー: OSC の答えは「キーを押した」にしない", !TerminalText.ReadInput("\x1b]10;rgb:ffff/ffff/ffff\x07").Key);
        Check("打ったキー: OSC の答え（ST で終わる）", !TerminalText.ReadInput("\x1b]11;rgb:0000/0000/0000\x1b\\").Key);
        Check("打ったキー: ↑ は画面を動かす（Activity）", TerminalText.ReadInput("\x1b[A").Activity);
        Check("打ったキー: 字は画面を動かす（Activity）", TerminalText.ReadInput("a").Activity);
        Check("打ったキー: フォーカスの知らせは画面を動かさない", !TerminalText.ReadInput("\x1b[I").Activity);

        Flow();
        Console.WriteLine(_failed == 0 ? "全部 OK" : "NG が " + _failed + " 件");
        return _failed == 0 ? 0 : 1;
    }

    private static void Kind(string name, string line, TerminalText.LineKind expected)
    {
        var got = TerminalText.KindOf(line);
        Check("最後の行: " + name + "（" + (line ?? "null") + "）→ " + expected, got == expected, "実際は " + got);
    }

    private static void Input(string name, string data, bool cancel = false, bool ctrlC = false, bool enterOnly = false, bool typed = false, bool leaves = false)
    {
        var got = TerminalText.ReadInput(data);
        Check("打ったキー: " + name, got.Cancel == cancel && got.CtrlC == ctrlC && got.EnterOnly == enterOnly && got.Typed == typed && got.LeavesText == leaves,
            "Cancel=" + got.Cancel + " CtrlC=" + got.CtrlC + " EnterOnly=" + got.EnterOnly + " Typed=" + got.Typed + " LeavesText=" + got.LeavesText);
    }

    private static void Head(string name, string line, string expected)
    {
        var got = TerminalText.PromptHead(line);
        Check("プロンプトの頭: " + name + "（" + line + "）→「" + expected + "」", got == expected, "実際は「" + got + "」");
    }

    private static void Changed(string name, string start, string now, bool expected)
    {
        var got = TerminalText.TargetChanged(start, now);
        Check("つなぎ先: " + name + "（" + start + "→ " + now + "）→ " + (expected ? "変わった" : "同じ"), got == expected);
    }

    private static void Mask(string name, string line, string expected)
    {
        var got = TerminalText.MaskSecrets(line);
        Check("伏せる: " + name, got == expected, "実際は「" + got + "」");
    }

    /// <summary>端末に渡す出力の流れの制御（Tsuzuri/TerminalFlow.cs。2026-12-15）。</summary>
    private static void Flow()
    {
        var flow = new TerminalFlow();
        Check("流れ: 初めは上限まで渡せる", !flow.Holding && flow.Room(true) == TerminalFlow.High);
        flow.Posted(30000);
        Check("流れ: 渡した分だけ残りが減る", !flow.Holding && flow.Room(true) == TerminalFlow.High - 30000 && flow.Unacked == 30000);
        flow.Posted(TerminalFlow.High - 30000);
        Check("流れ: 上限に届いたら渡すのをやめる", flow.Holding && flow.Room(true) == 0);
        Check("流れ: やめている間も、制御しない端末には渡せる", flow.Room(false) == int.MaxValue);
        Check("流れ: 少し描き終えただけでは、まだ渡さない", !flow.Acked(50000) && flow.Holding && flow.Room(true) == 0);
        Check("流れ: 下限のすぐ上でも、まだ渡さない", !flow.Acked(TerminalFlow.High - 50000 - TerminalFlow.Low - 1) && flow.Holding && flow.Unacked == TerminalFlow.Low + 1);
        Check("流れ: 下限まで減ったら、また渡す（1 回だけ知らせる）", flow.Acked(1) && !flow.Holding && flow.Room(true) == TerminalFlow.High - TerminalFlow.Low);
        Check("流れ: 渡しているときの知らせは、渡し直しを起こさない", !flow.Acked(1000) && flow.Unacked == TerminalFlow.Low - 1000);
        Check("流れ: 知らせが多すぎても 0 より下にしない", !flow.Acked(int.MaxValue) && flow.Unacked == 0 && flow.Room(true) == TerminalFlow.High);
        Check("流れ: 0・負の知らせは無視する", !flow.Acked(0) && !flow.Acked(-5) && flow.Unacked == 0);
        flow.Posted(0);
        flow.Posted(-3);
        Check("流れ: 0・負の「渡した」は数えない", flow.Unacked == 0);

        // 見えていない間に、制御なしで大きく渡した: 見えたら、描き終えるまで渡さない
        flow.Posted(3 * TerminalFlow.High);
        Check("流れ: 制御なしで上限を超えて渡したあとは、渡すのをやめている", flow.Holding && flow.Room(true) == 0 && flow.Unacked == 3 * TerminalFlow.High);
        Check("流れ: 上限まで減っただけでは渡さない", !flow.Acked(2 * TerminalFlow.High) && flow.Holding);
        Check("流れ: 下限まで減ったら渡す", flow.Acked(TerminalFlow.High - TerminalFlow.Low) && !flow.Holding);

        // 数え直し
        flow.Posted(TerminalFlow.High);
        Check("流れ: 数え直すと、やめていたことを知らせて 0 から", flow.Holding && flow.Reset() && !flow.Holding && flow.Unacked == 0 && flow.Room(true) == TerminalFlow.High);
        Check("流れ: やめていないときの数え直しは false", !flow.Reset());

        // 上限ちょうどの手前（残り 1 字）でも、1 字は渡せる
        flow.Posted(TerminalFlow.High - 1);
        Check("流れ: 残り 1 字", !flow.Holding && flow.Room(true) == 1);

        // でたらめな順で、数が合うか・止まったままにならないか
        var random = new Random(20261215);
        for (var round = 0; round < 200; round++)
        {
            var each = new TerminalFlow();
            long posted = 0, acked = 0;
            for (var step = 0; step < 400; step++)
            {
                if (random.Next(2) == 0)
                {
                    var room = each.Room(true);
                    if (room > 0)
                    {
                        var count = Math.Min(room, 1 + random.Next(40000));
                        each.Posted(count);
                        posted += count;
                    }
                }
                else if (posted > acked)
                {
                    var count = (int)Math.Min(posted - acked, 1 + random.Next(30000));
                    each.Acked(count);
                    acked += count;
                }
                if (each.Unacked != posted - acked || each.Unacked > TerminalFlow.High || (each.Holding && each.Unacked <= TerminalFlow.Low) || (!each.Holding && each.Unacked >= TerminalFlow.High))
                {
                    Check("流れ（でたらめ）: 数が合い、上限を超えず、やめる・渡すの切り替えが正しい", false, "回 " + round + " 手 " + step + " 残 " + each.Unacked + " やめ " + each.Holding);
                    return;
                }
            }
            // 全部描き終えたら、必ず渡せる
            if (posted > acked) each.Acked((int)(posted - acked));
            if (each.Holding || each.Room(true) != TerminalFlow.High)
            {
                Check("流れ（でたらめ）: 全部描き終えたら渡せる", false, "回 " + round);
                return;
            }
        }
        Check("流れ（でたらめ）: 200 回", true);
    }

    private static void Check(string name, bool ok, string detail = null)
    {
        if (!ok) _failed++;
        Console.WriteLine((ok ? "OK  " : "NG  ") + name + (ok || detail == null ? string.Empty : "（" + detail + "）"));
    }
}
