namespace Tsuzuri
{
    /// <summary>
    /// 会話（AI ターミナルのタブ）の、機能の側（MeshCentral・COM・Outlook など）で要る分だけ（印と名前）。会話そのもの（MainWindow の AiTab）は、機能の側からは触らない
    /// （2026-12-18。初めは MeshHost の中の AiTalk だった。ほかの機能も同じ形で受け取るので、外に出した）。
    /// </summary>
    internal sealed class AiTalk
    {
        public readonly string Id;
        public readonly string Name;

        public AiTalk(string id, string name)
        {
            Id = id;
            Name = name;
        }

        /// <summary>同じ会話か（印は会話ごとに 1 つ）。どちらかが無ければ false。</summary>
        public static bool Same(AiTalk one, AiTalk other)
        {
            return one != null && other != null && one.Id == other.Id;
        }
    }
}
