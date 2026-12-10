using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TsuzuriMcp
{
    /// <summary>
    /// Tsuzuri の MCP の受け口（2026-12-10。試し）。Claude Code が会話ごとに起動し（Tsuzuri が --mcp-config で渡す）、標準入出力で MCP（JSON-RPC を 1 行ずつ）を話す。
    /// 中身は McpServer。ここは、標準入出力と、Tsuzuri へのパイプ（watch.ps1 と同じ）だけ。
    ///   TsuzuriMcp.exe --pipe パイプの名前 --tab 会話の印
    /// </summary>
    internal static class Program
    {
        private static readonly object WriteGate = new object();

        private static int Main(string[] args)
        {
            string pipe = null, tab = null;
            for (var i = 0; i + 1 < args.Length; i += 2)
            {
                if (args[i] == "--pipe") pipe = args[i + 1];
                else if (args[i] == "--tab") tab = args[i + 1];
            }
            if (string.IsNullOrEmpty(pipe))
            {
                Console.Error.WriteLine("--pipe が無い（Tsuzuri の会話の claude から起動する）");
                return 2;
            }

            var utf8 = new UTF8Encoding(false);
            var input = new StreamReader(Console.OpenStandardInput(), utf8);
            var output = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true, NewLine = "\n" };
            var server = new McpServer(tab, line => Ask(pipe, line), File.ReadAllBytes, Thread.Sleep, () => DateTime.UtcNow);

            var pending = new System.Collections.Generic.List<Task>();
            string request;
            while ((request = input.ReadLine()) != null)
            {
                if (request.Trim().Length == 0) continue;
                var line = request;
                // 見張りを待つ頼み（watch_start）が、ほかの頼み（ping など）を止めないよう、1 つずつ別に捌く
                pending.Add(Task.Run(() =>
                {
                    string reply;
                    try
                    {
                        reply = server.Handle(line);
                    }
                    catch (Exception ex)
                    {
                        reply = null;
                        Console.Error.WriteLine("頼みを扱えなかった: " + ex.GetType().Name + " " + ex.Message);
                    }
                    if (reply == null) return;
                    lock (WriteGate) output.WriteLine(reply);
                }));
                pending.RemoveAll(task => task.IsCompleted);
            }
            // 標準入力が閉じても、捌いている頼みの答えは書いてから終わる
            Task.WaitAll(pending.ToArray());
            return 0;
        }

        /// <summary>Tsuzuri に 1 行の頼みを送り、答えの 1 行を読む（watch.ps1 の Ask と同じ）。</summary>
        private static Answer Ask(string pipe, string line)
        {
            try
            {
                using (var client = new NamedPipeClientStream(".", pipe, PipeDirection.InOut))
                {
                    client.Connect(5000);
                    var writer = new StreamWriter(client, new UTF8Encoding(false));
                    writer.WriteLine(line);
                    writer.Flush();
                    var reader = new StreamReader(client, Encoding.UTF8);
                    return Answer.FromLine(reader.ReadLine());
                }
            }
            catch (Exception ex)
            {
                return new Answer { Kind = "error", Text = "Tsuzuri に届かなかった（Tsuzuri が止まっている・この会話を閉じた）: " + ex.Message };
            }
        }
    }
}
