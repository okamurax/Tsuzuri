using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using TsuzuriMcp;

namespace Tsuzuri.Traffic
{
    /// <summary>端末（MeshCentral）での LAN の調べの結果（RemoteLan.Read）。</summary>
    public sealed class RemoteLanResult
    {
        /// <summary>調べられなかったわけ（空なら調べた）。</summary>
        public string Error = string.Empty;
        /// <summary>端末のコンピューター名・アダプタ（端末から届いた外の文）。</summary>
        public string Computer = string.Empty;
        public AdapterInfo Adapter;
        public uint First;
        public int Prefix;
        /// <summary>端末のサブネットの中の範囲（ARP・mDNS などが届く）。</summary>
        public bool OnLink;
        public string GatewayMac = string.Empty;
        public ScanResult Scan = new ScanResult();
        public int Seconds;
    }

    /// <summary>
    /// 端末（MeshCentral のエージェントを入れた Windows）で LAN を調べる（2026-12-12 の 3。第 2 段。利用者のほかのスレッドの提案: 拠点に置いた端末から、その拠点の LAN を調べる）。
    /// 端末には、決まった PowerShell の台本（Script）を毎回送る（MeshCentral の runcommands。端末には何も残さない。送ったものは mesh-log に残る）。
    /// 台本は、ping・ARP の表・名乗りの問い合わせ（NetBIOS・mDNS・SSDP・WS-Discovery・-Snmp なら SNMP）・ポートへのつなぎ・あいさつ・Web の画面の頭を集めて、
    /// 生の答えを Base64 にした JSON の 1 行（「TSUZURI-LAN {…}」）で返す。読むのは Tsuzuri（Read。Scanner と同じ読み方を使い、traffic-check で試す）。
    /// 台本は PowerShell 5.1 だけで書く（Add-Type で端末の上でコンパイルしない。ウイルス対策に止められやすい）。ASCII だけ（MeshClient.PowerShellString が読める形で送る）。
    /// 台本は、ビルドの VM で本物の Windows の上で動かして確かめた（2026-12-12）。
    /// </summary>
    public static class RemoteLan
    {
        /// <summary>答えの行の印。</summary>
        public const string Marker = "TSUZURI-LAN ";

        /// <summary>
        /// 端末に送る台本（頭に値を足す: Build）。subnet が空なら、端末の一番上のアダプタのサブネット（/22 より広ければ、端末のいる /24）。
        /// 範囲がプライベートアドレスでない・/22 より広いときは、端末の側でも調べずに error を返す。
        /// </summary>
        public static string Build(bool auto, uint first, int prefix, IList<int> extraPorts, bool snmp)
        {
            Func<byte[], string> b64 = Convert.ToBase64String;
            var head = new StringBuilder();
            head.Append("$P_auto=").Append(auto ? "1" : "0").Append(";$P_first='").Append(auto ? string.Empty : IpText.Text(first)).Append("';$P_prefix=").Append(auto ? 24 : prefix)
                .Append(";$P_ports='").Append(string.Join(",", Scanner.Ports)).Append("';$P_extra='").Append(string.Join(",", (extraPorts ?? new List<int>()).Where(p => !Scanner.Ports.Contains(p))))
                .Append("';$P_snmp=").Append(snmp ? "1" : "0").Append(";$P_snmpq='").Append(snmp ? b64(Wire.SnmpGet(Scanner.SnmpId, "public", Wire.SnmpOids)) : string.Empty)
                .Append("';$P_nb='").Append(b64(Wire.NetBiosStatusQuery(0x5453)))
                .Append("';$P_mdns='").Append(b64(Wire.DnsQuery(0, Scanner.MdnsServices.Select(s => new KeyValuePair<string, int>(s, Wire.TypePtr)))))
                .Append("';$P_ssdp='").Append(b64(Wire.SsdpSearch()))
                .Append("';$P_wsd='").Append(b64(Wire.WsdProbe(Guid.NewGuid()))).Append("'\n");
            return head + Script;
        }

        /// <summary>端末で動かす台本の本体（PowerShell 5.1。ASCII だけ）。</summary>
        public const string Script = @"# Tsuzuri remote LAN scan (sent by Tsuzuri through MeshCentral; read-only: ping, ARP table, name queries, TCP connects, banners, web heads).
# Prints one line ""TSUZURI-LAN <json>"". Raw answers are Base64; Tsuzuri reads them. Nothing is written to disk.
$ErrorActionPreference = 'SilentlyContinue'
$ProgressPreference = 'SilentlyContinue'
$T0 = [DateTime]::UtcNow
$R = [ordered]@{ v = 1; notes = New-Object System.Collections.ArrayList }
function Note([string]$t) { [void]$R.notes.Add($t) }
# ASCII only (\uXXXX for the rest), so the line reads the same whatever code page carries it
function Emit { $j = ConvertTo-Json -InputObject $R -Compress -Depth 5; 'TSUZURI-LAN ' + [regex]::Replace($j, '[^\x00-\x7E]', { param($m) '\u{0:x4}' -f [int][char]$m.Value }) }
function Num([string]$s) { $b = ([Net.IPAddress]::Parse($s)).GetAddressBytes(); [int64]$b[0] * 16777216 + [int64]$b[1] * 65536 + [int64]$b[2] * 256 + [int64]$b[3] }
function Str([int64]$n) { '{0}.{1}.{2}.{3}' -f (($n -shr 24) -band 255), (($n -shr 16) -band 255), (($n -shr 8) -band 255), ($n -band 255) }
function Mask([int]$p) { if ($p -le 0) { return [int64]0 }; [int64]4294967296 - [int64][Math]::Pow(2, 32 - $p) }
function Within([int64]$first, [int]$p, [int64]$n) { (($n -band (Mask $p)) -eq $first) }
function Priv([int64]$n) { (Within (Num '10.0.0.0') 8 $n) -or (Within (Num '172.16.0.0') 12 $n) -or (Within (Num '192.168.0.0') 16 $n) -or (Within (Num '169.254.0.0') 16 $n) }
function B64($bytes, [int]$n) { if ($n -le 0) { return '' }; [Convert]::ToBase64String($bytes, 0, $n) }
function Wait($tasks, [int]$ms) { if (@($tasks).Count -eq 0) { return }; try { [void][Threading.Tasks.Task]::WaitAll([Threading.Tasks.Task[]]@($tasks), $ms) } catch { } }
function Done($t) { $t -ne $null -and $t.Status -eq 'RanToCompletion' }

# ---- this computer and the range
$adapters = @()
$best = $null
try {
    $route = Get-NetRoute -DestinationPrefix '0.0.0.0/0' -ErrorAction Stop | Sort-Object { $_.RouteMetric + $_.InterfaceMetric } | Select-Object -First 1
    if ($route) { $best = [int]$route.ifIndex }
} catch { }
foreach ($nic in [Net.NetworkInformation.NetworkInterface]::GetAllNetworkInterfaces()) {
    if ($nic.OperationalStatus -ne 'Up' -or $nic.NetworkInterfaceType -eq 'Loopback') { continue }
    $ip = $nic.GetIPProperties()
    $index = -1
    try { $index = $ip.GetIPv4Properties().Index } catch { }
    foreach ($ua in $ip.UnicastAddresses) {
        if ($ua.Address.AddressFamily -ne 'InterNetwork' -or $ua.IPv4Mask -eq $null) { continue }
        $local = Num $ua.Address.ToString()
        $m = $ua.IPv4Mask.GetAddressBytes(); $bits = 0
        foreach ($x in $m) { for ($k = 7; $k -ge 0; $k--) { if ($x -band (1 -shl $k)) { $bits++ } } }
        $gw = @($ip.GatewayAddresses | Where-Object { $_.Address.AddressFamily -eq 'InterNetwork' -and $_.Address.ToString() -ne '0.0.0.0' } | ForEach-Object { $_.Address.ToString() }) | Select-Object -First 1
        $dns = @($ip.DnsAddresses | Where-Object { $_.AddressFamily -eq 'InterNetwork' } | ForEach-Object { $_.ToString() })
        $adapters += [pscustomobject]@{ Name = $nic.Name; Local = $local; Prefix = $bits; Gateway = $gw; Dns = $dns; Best = ($index -eq $best) }
    }
}
$adapter = $null
if ($P_auto) {
    $adapter = @($adapters | Sort-Object { -not $_.Best }, { -not $_.Gateway }) | Select-Object -First 1
    if ($adapter -eq $null) { Note 'no-adapter'; $R.error = 'no-adapter' }
    else {
        $p = $adapter.Prefix
        if ([Math]::Pow(2, 32 - $p) -gt 1024) { $p = 24 }
        $P_prefix = $p
        $P_first = Str ($adapter.Local -band (Mask $p))
    }
} else {
    $f = Num $P_first
    $adapter = @($adapters | Where-Object { (Within ($_.Local -band (Mask $_.Prefix)) $_.Prefix $f) -and $P_prefix -ge $_.Prefix }) | Select-Object -First 1
    if ($adapter -eq $null) { $adapter = @($adapters | Sort-Object { -not $_.Best }, { -not $_.Gateway }) | Select-Object -First 1; $onLink = $false } else { $onLink = $true }
}
if ($P_auto) { $onLink = $adapter -ne $null }
$first = Num $P_first
$R.computer = $env:COMPUTERNAME
$R.first = $P_first
$R.prefix = [int]$P_prefix
$R.onLink = [bool]$onLink
if ($adapter) {
    $R.adapter = $adapter.Name; $R.local = Str $adapter.Local; $R.localPrefix = $adapter.Prefix
    $R.gateway = [string]$adapter.Gateway; $R.dns = @($adapter.Dns)
}
if (-not $R.error -and -not (Priv $first)) { $R.error = 'not-private' }
if (-not $R.error -and [Math]::Pow(2, 32 - $P_prefix) -gt 1024) { $R.error = 'too-wide' }
if ($R.error) { Emit; return }
$localNum = if ($adapter) { $adapter.Local } else { 0 }
$localText = if ($adapter) { Str $adapter.Local } else { '0.0.0.0' }

$count = [int64][Math]::Pow(2, 32 - $P_prefix)
$hosts = New-Object System.Collections.ArrayList
for ($i = 0; $i -lt $count; $i++) {
    if ($P_prefix -lt 31 -and ($i -eq 0 -or $i -eq $count - 1)) { continue }
    $n = $first + $i
    if ($n -ne $localNum) { [void]$hosts.Add($n) }
}
$hostSet = @{}
foreach ($h in $hosts) { $hostSet[[int64]$h] = 1 }

# ---- 1. who is there (ping; on the same subnet, Windows also asks ARP)
$alive = @{}
for ($i = 0; $i -lt $hosts.Count; $i += 256) {
    $batch = New-Object System.Collections.ArrayList
    foreach ($h in $hosts[$i..([Math]::Min($i + 255, $hosts.Count - 1))]) {
        $ping = New-Object Net.NetworkInformation.Ping
        [void]$batch.Add(@($h, $ping, $ping.SendPingAsync((Str $h), 800)))
    }
    Wait ($batch | ForEach-Object { $_[2] }) 3000
    foreach ($b in $batch) {
        $t = $b[2]
        if ((Done $t) -and $t.Result.Status -eq 'Success') { $alive[[int64]$b[0]] = $(if ($t.Result.Options) { $t.Result.Options.Ttl } else { 0 }) }
        $b[1].Dispose()
    }
}
$R.ping = @($alive.Keys | ForEach-Object { @{ ip = (Str $_); ttl = $alive[$_] } })
$arp = @{}
if ($onLink) {
    try {
        Get-NetNeighbor -AddressFamily IPv4 -ErrorAction Stop | ForEach-Object {
            if ($_.State -ne 'Unreachable' -and $_.State -ne 'Incomplete' -and $_.LinkLayerAddress -and $_.LinkLayerAddress -notmatch '^(FF-FF-FF-FF-FF-FF|01-00-5E-|00-00-00-00-00-00)') {
                $n = Num $_.IPAddress
                if ($hostSet.ContainsKey($n)) { $arp[$n] = [string]$_.LinkLayerAddress }
            }
        }
    } catch {
        foreach ($line in (arp.exe -a -N $localText)) {
            if ($line -match '^\s*(\d+\.\d+\.\d+\.\d+)\s+([0-9a-fA-F-]{17})\s') {
                $n = Num $Matches[1]
                if ($hostSet.ContainsKey($n) -and $Matches[2] -notmatch '^(ff-ff-ff-ff-ff-ff|01-00-5e-)') { $arp[$n] = $Matches[2] }
            }
        }
    }
    if ($adapter.Gateway) {
        $g = Num $adapter.Gateway
        if (-not $arp.ContainsKey($g)) {
            foreach ($line in (arp.exe -a)) { if ($line -match ('^\s*' + [regex]::Escape($adapter.Gateway) + '\s+([0-9a-fA-F-]{17})\s')) { $R.gatewayMac = $Matches[1] } }
        } else { $R.gatewayMac = $arp[$g] }
    }
}
$R.arp = @($arp.Keys | ForEach-Object { @{ ip = (Str $_); mac = $arp[$_] } })
$found = @{}
foreach ($k in $alive.Keys) { $found[[int64]$k] = 1 }
foreach ($k in $arp.Keys) { $found[[int64]$k] = 1 }
$targets = @($found.Keys | Sort-Object)

# ---- 2. names: reverse DNS, NetBIOS, SNMP (to each), mDNS, SSDP, WS-Discovery (multicast, on the same subnet only)
$rev = @($targets | ForEach-Object { , @($_, [Net.Dns]::GetHostEntryAsync([Net.IPAddress]::Parse((Str $_)))) })
$sockets = @{}
function Udp([bool]$multicast) {
    $s = New-Object Net.Sockets.Socket([Net.Sockets.AddressFamily]::InterNetwork, [Net.Sockets.SocketType]::Dgram, [Net.Sockets.ProtocolType]::Udp)
    $s.Bind((New-Object Net.IPEndPoint([Net.IPAddress]::Parse($localText), 0)))
    if ($multicast) {
        $s.SetSocketOption([Net.Sockets.SocketOptionLevel]::IP, [Net.Sockets.SocketOptionName]::MulticastInterface, [byte[]]([Net.IPAddress]::Parse($localText).GetAddressBytes()))
        $s.SetSocketOption([Net.Sockets.SocketOptionLevel]::IP, [Net.Sockets.SocketOptionName]::MulticastTimeToLive, 4)
    }
    $s
}
function Send($s, [byte[]]$data, [string]$ip, [int]$port) { try { [void]$s.SendTo($data, (New-Object Net.IPEndPoint([Net.IPAddress]::Parse($ip), $port))) } catch { } }
function DnsQ([string[]]$names) {
    $ms = New-Object IO.MemoryStream
    $ms.Write([byte[]](0, 0, 0, 0, 0, $names.Count, 0, 0, 0, 0, 0, 0), 0, 12)
    foreach ($name in $names) {
        foreach ($label in $name.Split('.')) { $b = [Text.Encoding]::ASCII.GetBytes($label); $ms.WriteByte($b.Length); $ms.Write($b, 0, $b.Length) }
        $ms.WriteByte(0); $ms.Write([byte[]](0, 12, 0, 1), 0, 4)
    }
    , $ms.ToArray()
}
try {
    $s = Udp $false; $sockets['nb'] = $s
    $q = [Convert]::FromBase64String($P_nb)
    foreach ($h in $targets) { Send $s $q (Str $h) 137 }
} catch { Note ('netbios: ' + $_.Exception.Message) }
if ($P_snmp) {
    try {
        $s = Udp $false; $sockets['snmp'] = $s
        $q = [Convert]::FromBase64String($P_snmpq)
        foreach ($h in $targets) { Send $s $q (Str $h) 161 }
    } catch { Note ('snmp: ' + $_.Exception.Message) }
}
if ($onLink) {
    try {
        $s = Udp $true; $sockets['mdns'] = $s
        $names = @($targets | ForEach-Object { '{0}.{1}.{2}.{3}.in-addr.arpa' -f ($_ -band 255), (($_ -shr 8) -band 255), (($_ -shr 16) -band 255), (($_ -shr 24) -band 255) })
        for ($i = 0; $i -lt $names.Count; $i += 30) { Send $s (DnsQ $names[$i..([Math]::Min($i + 29, $names.Count - 1))]) '224.0.0.251' 5353 }
        Send $s ([Convert]::FromBase64String($P_mdns)) '224.0.0.251' 5353
    } catch { Note ('mdns: ' + $_.Exception.Message) }
    try {
        $s = Udp $true; $sockets['ssdp'] = $s
        $q = [Convert]::FromBase64String($P_ssdp)
        Send $s $q '239.255.255.250' 1900; Start-Sleep -Milliseconds 300; Send $s $q '239.255.255.250' 1900
    } catch { Note ('ssdp: ' + $_.Exception.Message) }
    try {
        $s = Udp $true; $sockets['wsd'] = $s
        Send $s ([Convert]::FromBase64String($P_wsd)) '239.255.255.250' 3702
    } catch { Note ('wsd: ' + $_.Exception.Message) }
}
$udp = New-Object System.Collections.ArrayList
$kinds = @{}
foreach ($k in $sockets.Keys) { $kinds[$sockets[$k]] = $k }
$buffer = New-Object byte[] 65536
$until = [DateTime]::UtcNow.AddMilliseconds(3500)
$udpBytes = 0
while ([DateTime]::UtcNow -lt $until -and $sockets.Count -gt 0) {
    $ready = New-Object System.Collections.ArrayList
    foreach ($s in $sockets.Values) { [void]$ready.Add($s) }
    try { [Net.Sockets.Socket]::Select($ready, $null, $null, 200000) } catch { break }
    foreach ($s in $ready) {
        [Net.EndPoint]$from = New-Object Net.IPEndPoint([Net.IPAddress]::Any, 0)
        try { $n = $s.ReceiveFrom($buffer, [ref]$from) } catch { continue }
        if ($n -le 0 -or $udpBytes -gt 1500000) { continue }
        $udpBytes += $n
        [void]$udp.Add(@{ k = $kinds[$s]; ip = $from.Address.ToString(); d = (B64 $buffer $n) })
    }
}
foreach ($s in $sockets.Values) { $s.Close() }
$R.udp = $udp
Wait ($rev | ForEach-Object { $_[1] }) 2500
$R.names = @($rev | Where-Object { Done $_[1] } | ForEach-Object { @{ ip = (Str $_[0]); name = $_[1].Result.HostName } })

# UPnP descriptions (the LOCATION of SSDP answers, on the answering device only; 2 per device, 20 in all)
function Fetch([string]$ip, [int]$port, [byte[]]$request, [int]$max, [int]$ms) {
    $c = New-Object Net.Sockets.TcpClient
    $o = @{ c = $c; ip = $ip; port = $port; t = $c.ConnectAsync($ip, $port); req = $request; buf = (New-Object byte[] $max); n = 0; r = $null; done = $false }
    $o
}
function Pump($list, [int]$ms) {
    Wait ($list | ForEach-Object { $_.t }) ([Math]::Min($ms, 1500))
    foreach ($o in $list) {
        if ((Done $o.t) -and $o.c.Connected) {
            try { $st = $o.c.GetStream(); $st.Write($o.req, 0, $o.req.Length); $o.st = $st; $o.r = $st.ReadAsync($o.buf, 0, $o.buf.Length) } catch { $o.done = $true }
        } else { $o.done = $true }
    }
    $end = [DateTime]::UtcNow.AddMilliseconds($ms)
    while ([DateTime]::UtcNow -lt $end) {
        $open = @($list | Where-Object { -not $_.done -and $_.r -ne $null })
        if ($open.Count -eq 0) { break }
        Wait ($open | ForEach-Object { $_.r }) ([Math]::Max(50, [int]($end - [DateTime]::UtcNow).TotalMilliseconds))
        foreach ($o in $open) {
            if (-not $o.r.IsCompleted) { continue }
            if (-not (Done $o.r) -or $o.r.Result -le 0) { $o.done = $true; continue }
            $o.n += $o.r.Result
            if ($o.n -ge $o.buf.Length) { $o.done = $true; continue }
            try { $o.r = $o.st.ReadAsync($o.buf, $o.n, $o.buf.Length - $o.n) } catch { $o.done = $true }
        }
    }
    foreach ($o in $list) { try { $o.c.Close() } catch { } }
}
$locations = @{}
foreach ($u in $udp) {
    if ($u.k -ne 'ssdp') { continue }
    $text = [Text.Encoding]::ASCII.GetString([Convert]::FromBase64String($u.d))
    if ($text -match '(?im)^LOCATION:\s*(http://([0-9.]+)(:(\d+))?(/\S*)?)\s*$' -and $Matches[2] -eq $u.ip) {
        $key = $Matches[1]
        if (-not $locations.ContainsKey($key) -and @($locations.Values | Where-Object { $_.ip -eq $u.ip }).Count -lt 2 -and $locations.Count -lt 20) {
            $port = if ($Matches[4]) { [int]$Matches[4] } else { 80 }
            $path = if ($Matches[5]) { $Matches[5] } else { '/' }
            $locations[$key] = @{ ip = $u.ip; port = $port; path = $path }
        }
    }
}
$fetches = @($locations.Keys | ForEach-Object {
    $l = $locations[$_]
    $o = Fetch $l.ip $l.port ([Text.Encoding]::ASCII.GetBytes('GET ' + $l.path + ' HTTP/1.0' + ""`r`nHost: "" + $l.ip + ':' + $l.port + ""`r`nUser-Agent: Tsuzuri`r`nConnection: close`r`n`r`n"")) 65536 3000
    $o.url = $_; $o
})
if ($fetches.Count -gt 0) { Pump $fetches 3000 }
$R.upnp = @($fetches | Where-Object { $_.n -gt 0 } | ForEach-Object { @{ ip = $_.ip; url = $_.url; d = (B64 $_.buf $_.n) } })

# ---- 3. ports, banners, web pages
$ports = @($P_ports -split ',' | ForEach-Object { [int]$_ })
$extra = @($P_extra -split ',' | Where-Object { $_ -ne '' } | ForEach-Object { [int]$_ })
$open = New-Object System.Collections.ArrayList
$pairs = New-Object System.Collections.ArrayList
foreach ($h in $targets) { foreach ($p in ($ports + $extra | Select-Object -Unique)) { [void]$pairs.Add(@($h, $p)) } }
for ($i = 0; $i -lt $pairs.Count; $i += 512) {
    $batch = @($pairs[$i..([Math]::Min($i + 511, $pairs.Count - 1))] | ForEach-Object { $c = New-Object Net.Sockets.TcpClient; , @($_[0], $_[1], $c, $c.ConnectAsync((Str $_[0]), $_[1])) })
    Wait ($batch | ForEach-Object { $_[3] }) 800
    foreach ($b in $batch) {
        if ((Done $b[3]) -and $b[2].Connected) { [void]$open.Add(@{ ip = (Str $b[0]); port = $b[1] }) }
        try { $b[2].Close() } catch { }
    }
}
$R.open = $open
$bannerPorts = @(21, 22, 23, 25) + $extra
$banners = @($open | Where-Object { $bannerPorts -contains $_.port } | ForEach-Object { Fetch $_.ip $_.port ([byte[]]@()) 2048 2000 })
if ($banners.Count -gt 0) { Pump $banners 2000 }
$R.banners = @($banners | Where-Object { $_.n -gt 0 } | ForEach-Object { @{ ip = $_.ip; port = $_.port; d = (B64 $_.buf $_.n) } })
function Head($o) {
    # the page up to the end of the title (or 6 KB): enough for the status, the headers and the title
    $n = [Math]::Min($o.n, 6144)
    $text = [Text.Encoding]::ASCII.GetString($o.buf, 0, $n)
    $at = $text.IndexOf('</title', [StringComparison]::OrdinalIgnoreCase)
    if ($at -ge 0) { $n = [Math]::Min($n, $at + 8) }
    B64 $o.buf $n
}
$web = New-Object System.Collections.ArrayList
$plain = @{ 80 = 1; 8080 = 1 }
$secure = @{ 443 = 1; 8443 = 1; 10443 = 1 }
$withBanner = @{}
foreach ($b in $R.banners) { $withBanner[$b.ip + ':' + $b.port] = 1 }
$httpList = @($open | Where-Object { $plain.ContainsKey($_.port) -or ($extra -contains $_.port -and -not $withBanner.ContainsKey($_.ip + ':' + $_.port)) } | ForEach-Object {
    $o = Fetch $_.ip $_.port ([Text.Encoding]::ASCII.GetBytes('GET / HTTP/1.0' + ""`r`nHost: "" + $_.ip + ""`r`nUser-Agent: Tsuzuri`r`nAccept: text/html`r`nConnection: close`r`n`r`n"")) 65536 3000
    $o
})
if ($httpList.Count -gt 0) { Pump $httpList 3000 }
$tryTls = New-Object System.Collections.ArrayList
foreach ($o in $httpList) {
    $isHttp = $o.n -ge 5 -and [Text.Encoding]::ASCII.GetString($o.buf, 0, 5) -eq 'HTTP/'
    if ($plain.ContainsKey($o.port) -or $isHttp) { if ($o.n -gt 0) { [void]$web.Add(@{ ip = $o.ip; port = $o.port; s = 0; d = (Head $o) }) } }
    else { [void]$tryTls.Add(@{ ip = $o.ip; port = $o.port; guess = 1 }) }
}
foreach ($o in $open) { if ($secure.ContainsKey($o.port)) { [void]$tryTls.Add(@{ ip = $o.ip; port = $o.port; guess = 0 }) } }
$accept = [Net.Security.RemoteCertificateValidationCallback] { param($a, $b, $c, $d) $true }
function Tls([string]$ip, [int]$port, $protocols) {
    $c = New-Object Net.Sockets.TcpClient
    $res = @{ ok = $false; err = ''; cert = ''; n = 0; buf = (New-Object byte[] 65536) }
    try {
        if (-not $c.ConnectAsync($ip, $port).Wait(1500)) { $res.err = 'connect'; return $res }
        $c.ReceiveTimeout = 3000; $c.SendTimeout = 3000
        $ssl = New-Object Net.Security.SslStream($c.GetStream(), $false, $accept)
        try {
            if ($protocols -eq $null) { $ssl.AuthenticateAsClient($ip) } else { $ssl.AuthenticateAsClient($ip, $null, $protocols, $false) }
        } catch { $res.err = $(if ($_.Exception.InnerException) { $_.Exception.InnerException.Message } else { $_.Exception.Message }); return $res }
        $res.ok = $true
        if ($ssl.RemoteCertificate) { $res.cert = [Convert]::ToBase64String($ssl.RemoteCertificate.GetRawCertData()) }
        $req = [Text.Encoding]::ASCII.GetBytes('GET / HTTP/1.0' + ""`r`nHost: "" + $ip + ""`r`nUser-Agent: Tsuzuri`r`nAccept: text/html`r`nConnection: close`r`n`r`n"")
        $ssl.Write($req, 0, $req.Length)
        $end = [DateTime]::UtcNow.AddMilliseconds(3000)
        while ($res.n -lt 16384 -and [DateTime]::UtcNow -lt $end) {
            try { $k = $ssl.Read($res.buf, $res.n, 16384 - $res.n) } catch { break }
            if ($k -le 0) { break }
            $res.n += $k
        }
    } catch { if (-not $res.err) { $res.err = $_.Exception.Message } }
    finally { try { $c.Close() } catch { } }
    $res
}
$tlsEnd = [DateTime]::UtcNow.AddSeconds(40)
$skipped = 0
foreach ($t in $tryTls) {
    if ([DateTime]::UtcNow -gt $tlsEnd) { $skipped++; continue }
    $tls = Tls $t.ip $t.port $null
    $old = 0
    if (-not $tls.ok -and $tls.err -ne 'connect') {
        $tls2 = Tls $t.ip $t.port ([Security.Authentication.SslProtocols]'Tls, Tls11, Tls12')
        if ($tls2.ok) { $tls = $tls2; $old = 1 }
    }
    if ($tls.ok) { [void]$web.Add(@{ ip = $t.ip; port = $t.port; s = 1; old = $old; cert = $tls.cert; d = (Head $tls) }) }
    elseif ($tls.err -ne 'connect' -and $t.guess -eq 0) { [void]$web.Add(@{ ip = $t.ip; port = $t.port; s = 1; err = [string]$tls.err }) }
}
if ($skipped -gt 0) { Note ('https-skipped ' + $skipped) }
$R.web = $web
$R.seconds = [int]([DateTime]::UtcNow - $T0).TotalSeconds
Emit
";

        /// <summary>
        /// 台本の出力を読む（印の行の JSON。生の答えは Scanner・Wire と同じ読み方で）。印の行が無い・読めなければ Error。
        /// 届いた文は、どれも外から届いたもの（端末と、その先の機器が出したもの）なので、名前・名乗りは Wire.Clean と Wire.Outside を通す。
        /// </summary>
        public static RemoteLanResult Read(string output, Lookup lookup)
        {
            var result = new RemoteLanResult();
            var text = (output ?? string.Empty).Replace("\r\n", "\n");
            var at = text.LastIndexOf(Marker, StringComparison.Ordinal);
            if (at < 0 || (at > 0 && text[at - 1] != '\n'))
            {
                result.Error = "答えの行が無かった";
                return result;
            }
            var end = text.IndexOf('\n', at);
            var json = end < 0 ? text.Substring(at + Marker.Length) : text.Substring(at + Marker.Length, end - at - Marker.Length);
            Dictionary<string, object> root;
            try
            {
                root = Json.Parse(json) as Dictionary<string, object>;
            }
            catch (FormatException)
            {
                root = null;
            }
            if (root == null)
            {
                result.Error = "答えの行を読めなかった";
                return result;
            }
            result.Computer = Wire.Outside(Wire.Clean(Str(root, "computer"), 60));
            var error = Str(root, "error");
            if (error.Length > 0)
            {
                result.Error = error == "no-adapter" ? "端末に、つながっている IPv4 のアダプタが無かった"
                    : error == "not-private" ? "端末のサブネットが、プライベートアドレス（10.x・172.16〜31.x・192.168.x）かリンクローカル（169.254.x）ではなかった"
                    : error == "too-wide" ? "範囲が /22（1024 アドレス）より広かった"
                    : "端末で調べられなかった（" + Wire.Clean(error, 40) + "）";
                return result;
            }
            uint first;
            if (!IpText.Strict(Str(root, "first"), out first))
            {
                result.Error = "答えの範囲を読めなかった";
                return result;
            }
            var prefix = Int(root, "prefix");
            if (prefix < 22 || prefix > 32 || IpText.Size(prefix) > IpText.ScanMax || (first & IpText.Mask(prefix)) != first || !IpText.RangeIsPrivate(first, prefix))
            {
                result.Error = "答えの範囲が、調べてよい範囲（プライベートアドレスの /22 まで）ではなかった";
                return result;
            }
            result.First = first;
            result.Prefix = prefix;
            result.OnLink = Bool(root, "onLink");
            result.Seconds = Int(root, "seconds");
            uint local, gateway;
            var adapter = new AdapterInfo { Name = Wire.Outside(Wire.Clean(Str(root, "adapter"), 60)), Prefix = Math.Max(0, Math.Min(32, Int(root, "localPrefix"))) };
            if (IpText.Strict(Str(root, "local"), out local)) adapter.Local = IpText.FromNumber(local);
            if (IpText.Strict(Str(root, "gateway"), out gateway)) adapter.Gateway = gateway;
            foreach (var dns in List(root, "dns").OfType<string>().Take(8))
            {
                uint number;
                if (IpText.Strict(dns, out number)) adapter.Dns.Add(IpText.Text(number));
            }
            result.Adapter = adapter;
            result.GatewayMac = result.OnLink ? IpText.NormalizeMac(Str(root, "gatewayMac")) : string.Empty;

            var devices = new ConcurrentDictionary<uint, Device>();
            Func<uint, Device> device = address => devices.GetOrAdd(address, a => new Device { Ip = IpText.Text(a) });
            Func<uint, bool> inside = number => IpText.Contains(first, prefix, number);
            Func<IPAddress, bool> inRange = address =>
            {
                uint number;
                return IpText.ToNumber(address, out number) && inside(number);
            };
            Func<Dictionary<string, object>, uint> ipOf = item =>
            {
                uint number;
                return IpText.Strict(Str(item, "ip"), out number) && inside(number) ? number : 0;
            };
            foreach (var item in Items(root, "ping"))
            {
                var ip = ipOf(item);
                if (ip == 0) continue;
                var found = device(ip);
                found.Found.Add("ping");
                var ttl = Int(item, "ttl");
                if (ttl > 0 && ttl < 256) found.Ttl = ttl;
            }
            if (result.OnLink)
                foreach (var item in Items(root, "arp"))
                {
                    var ip = ipOf(item);
                    var mac = IpText.NormalizeMac(Str(item, "mac"));
                    if (ip == 0 || mac.Length == 0 || mac == "ff:ff:ff:ff:ff:ff" || mac.StartsWith("01:00:5e", StringComparison.Ordinal)) continue;
                    var found = device(ip);
                    found.Mac = mac;
                    found.Found.Add("ARP の表");
                }
            foreach (var item in Items(root, "names"))
            {
                var ip = ipOf(item);
                var name = Wire.Clean(Str(item, "name"), 120);
                if (ip == 0 || name.Length == 0 || name == IpText.Text(ip)) continue;
                device(ip).AddName("DNS " + name);
            }
            var mdns = new Scanner.MdnsReader(inRange, device);
            foreach (var item in Items(root, "udp"))
            {
                IPAddress from;
                if (!IPAddress.TryParse(Str(item, "ip"), out from)) continue;
                var data = Bytes(item, "d");
                if (data.Length == 0) continue;
                var sender = new IPEndPoint(from, 0);
                try
                {
                    switch (Str(item, "k"))
                    {
                        case "nb":
                            if (inRange(from)) Scanner.ReadNetBios(data, data.Length, sender, device);
                            break;
                        case "snmp":
                            if (inRange(from)) Scanner.ReadSnmp(data, data.Length, sender, Scanner.SnmpId, device);
                            break;
                        case "mdns":
                            mdns.Read(data, data.Length, sender);
                            break;
                        case "ssdp":
                            Scanner.ReadSsdp(data, data.Length, sender, inRange, device, null);
                            break;
                        case "wsd":
                            Scanner.ReadWsd(data, data.Length, sender, inRange, device);
                            break;
                    }
                }
                catch (Exception)
                {
                    // 読めない答えは飛ばす（Scanner と同じ）
                }
            }
            mdns.Finish();
            foreach (var item in Items(root, "upnp"))
            {
                var ip = ipOf(item);
                var data = Bytes(item, "d");
                if (ip == 0 || data.Length == 0 || !devices.ContainsKey(ip)) continue;
                var upnp = Scanner.UpnpText(data, data.Length);
                if (upnp.Length > 0) device(ip).AddModel("UPnP " + upnp);
            }
            foreach (var item in Items(root, "open"))
            {
                var ip = ipOf(item);
                var port = Int(item, "port");
                if (ip == 0 || port < 1 || port > 65535) continue;
                device(ip).OpenPorts.Add(port);
            }
            foreach (var item in Items(root, "banners"))
            {
                var ip = ipOf(item);
                var port = Int(item, "port");
                var data = Bytes(item, "d");
                if (ip == 0 || port < 1 || port > 65535) continue;
                var banner = Wire.Banner(data, data.Length);
                if (banner.Length > 0) device(ip).Banners.Add(port.ToString(CultureInfo.InvariantCulture) + ": " + Wire.Outside(banner));
            }
            foreach (var item in Items(root, "web"))
            {
                var ip = ipOf(item);
                var port = Int(item, "port");
                if (ip == 0 || port < 1 || port > 65535) continue;
                var secure = Int(item, "s") == 1;
                var err = Str(item, "err");
                string line;
                if (err.Length > 0)
                    line = port.ToString(CultureInfo.InvariantCulture) + "(HTTPS) TLS でつなげなかった（古い TLS か、Windows が受け付けない暗号の機器かもしれない。" + Wire.Clean(err, 80) + "）";
                else
                {
                    var cert = string.Empty;
                    var raw = Bytes(item, "cert");
                    if (raw.Length > 0)
                    {
                        try
                        {
                            cert = Scanner.CertText(new System.Security.Cryptography.X509Certificates.X509Certificate2(raw));
                        }
                        catch (Exception)
                        {
                            cert = string.Empty;
                        }
                    }
                    var data = Bytes(item, "d");
                    line = Scanner.WebLine(port, secure, data, data.Length, cert);
                    if (line.Length > 0 && Int(item, "old") == 1) line += "（古い TLS でつないだ）";
                }
                if (line.Length > 0) device(ip).Web.Add(Wire.Outside(line));
            }
            if (adapter.Local != null && inside(local))
            {
                var self = device(local);
                self.Self = true;
                self.Found.Add("この端末");
            }
            if (adapter.Gateway != 0 && devices.ContainsKey(adapter.Gateway)) devices[adapter.Gateway].Gateway = true;
            result.Scan.Devices = Scanner.Finish(devices.Values, lookup);
            foreach (var note in List(root, "notes").OfType<string>().Take(10))
            {
                if (note.StartsWith("https-skipped ", StringComparison.Ordinal))
                    result.Scan.Notes.Add("https の画面は 40 秒で打ち切った（見ていないもの " + Wire.Clean(note.Substring(14), 10) + " か所）");
                else
                {
                    var colon = note.IndexOf(':');
                    var what = colon > 0 ? note.Substring(0, colon) : note;
                    var names = new Dictionary<string, string> { { "netbios", "NetBIOS" }, { "snmp", "SNMP" }, { "mdns", "mDNS" }, { "ssdp", "SSDP" }, { "wsd", "WS-Discovery" } };
                    string label;
                    if (names.TryGetValue(what, out label)) result.Scan.Notes.Add(label + " で尋ねられなかった（端末で: " + Wire.Clean(colon > 0 ? note.Substring(colon + 1) : string.Empty, 100) + "）");
                }
            }
            return result;
        }

        private static string Str(Dictionary<string, object> item, string key)
        {
            object value;
            return item != null && item.TryGetValue(key, out value) && value is string ? (string)value : string.Empty;
        }

        private static int Int(Dictionary<string, object> item, string key)
        {
            object value;
            if (item == null || !item.TryGetValue(key, out value) || !(value is double)) return 0;
            var number = (double)value;
            return number >= int.MinValue && number <= int.MaxValue ? (int)number : 0;
        }

        private static bool Bool(Dictionary<string, object> item, string key)
        {
            object value;
            return item != null && item.TryGetValue(key, out value) && value is bool && (bool)value;
        }

        private static List<object> List(Dictionary<string, object> item, string key)
        {
            object value;
            if (item == null || !item.TryGetValue(key, out value)) return new List<object>();
            // ConvertTo-Json は、1 つだけの配列を配列にしないことがある
            if (value is List<object>) return (List<object>)value;
            return value == null ? new List<object>() : new List<object> { value };
        }

        /// <summary>配列の中のオブジェクト（多すぎるものは 5000 まで）。</summary>
        private static IEnumerable<Dictionary<string, object>> Items(Dictionary<string, object> root, string key)
        {
            return List(root, key).OfType<Dictionary<string, object>>().Take(5000);
        }

        private static byte[] Bytes(Dictionary<string, object> item, string key)
        {
            var text = Str(item, key);
            if (text.Length == 0 || text.Length > 400000) return new byte[0];
            try
            {
                return Convert.FromBase64String(text);
            }
            catch (FormatException)
            {
                return new byte[0];
            }
        }
    }
}
