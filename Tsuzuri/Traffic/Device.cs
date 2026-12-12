using System;
using System.Collections.Generic;

namespace Tsuzuri.Traffic
{
    /// <summary>LAN の調べで見つけた機器 1 台。</summary>
    public sealed class Device
    {
        public string Ip = string.Empty;
        public string Mac = string.Empty;
        public string Vendor = string.Empty;
        /// <summary>見つけた手がかり（ARP・ping・mDNS・SSDP など）。</summary>
        public SortedSet<string> Found = new SortedSet<string>(StringComparer.Ordinal);
        /// <summary>名前（「DNS name」「mDNS name.local」「NetBIOS …」のように、どこで分かったかを前に付ける）。</summary>
        public List<string> Names = new List<string>();
        /// <summary>機器が名乗った種類・機種（UPnP・WS-Discovery・mDNS の TXT・SNMP）。</summary>
        public List<string> Models = new List<string>();
        /// <summary>mDNS で名乗ったサービス（_ipp._tcp など）。</summary>
        public SortedSet<string> Services = new SortedSet<string>(StringComparer.Ordinal);
        public SortedSet<int> OpenPorts = new SortedSet<int>();
        /// <summary>Web の画面（ポートごとの状態・題・サーバ名・証明書）。</summary>
        public List<string> Web = new List<string>();
        /// <summary>つないだときに機器が先に送ってきた文字（SSH・Telnet・FTP など。「22: SSH-2.0-…」）。</summary>
        public List<string> Banners = new List<string>();
        /// <summary>ping の答えの TTL（0 は分からない）。</summary>
        public int Ttl;
        /// <summary>種類の見当（Scanner.GuessOf。根拠つき）。</summary>
        public string Guess = string.Empty;
        public bool Self;
        public bool Gateway;

        public void AddName(string name)
        {
            name = Wire.Outside(name);
            if (!string.IsNullOrEmpty(name) && !Names.Contains(name)) Names.Add(name);
        }

        public void AddModel(string model)
        {
            model = Wire.Outside(model);
            if (!string.IsNullOrEmpty(model) && !Models.Contains(model)) Models.Add(model);
        }
    }
}
