// Tsuzuri の「Claude が画面を見る・録画する」の Mac 側の受け口（2026-12-03。2026-12-10 から、撮って送るだけ。SPEC 19章）。
//
// Tsuzuri は Parallels の Windows で動くので、Mac のアプリの画面を撮れない。これを Mac で常駐させ、Tsuzuri から頼まれたウィンドウを撮って、
// 絵をそのまま（メモリのまま。ファイルに書かない）送り返す。比べる・変わった所を切り出す・見張る（録画）は、全部 Tsuzuri の C# でする
// （Capture/FrameDiff.cs・LocalWatch.cs。利用者の考え: 撮って渡すエンジンは Tsuzuri の 1 つにして、そこを改善していく）。
// マウスとキーボードの入力は送らない（2026-12-10。利用者の判断: Claude に操作させるのはやめる）。
//
// つなぎ方: Parallels の VM とだけつながる網（bridge で始まる名前の、Mac の側のアドレス。共有ネットワークなら 10.211.55.2 など）と、
//   Mac の LAN のアドレス（en で始まる名前。Wi-Fi・有線）で TCP を待ち受ける（2026-12-16。Parallels の「Mac をこのネットワークに接続」を外すと、VM の網に Mac のアドレスが無く、
//   VM から Mac へ届くのは LAN のアドレスだけになる。そのとき VM からの接続は、Mac 自身のアドレスから来る）。LAN の待ち受けは、相手が Mac 自身のアドレスのときだけ受ける
//   （LAN のほかの機器は、何も読まずに切る）。LAN のアドレスは場所や回線で変わるので、3 秒ごとに見直して待ち受けを張り直し、link.txt を書き直す。
//   受け口のフォルダ（引数1。無ければ ~/Library/Application Support/TsuzuriCapture）に link.txt を置く（Tsuzuri は Parallels の共有フォルダで読む）:
//     1 行目「tsuzuri-capture 1」・2 行目 待ち受けの番号（ポート）・3 行目 合言葉（起動のたびに替わる）・4 行目 待ち受けのアドレス（タブで区切る。届きやすい順。待ち受けが無ければ空）
//   頼みは 1 行（UTF-8。欄はタブで区切る）、答えは 1 行と、そのあとに中身（バイト）:
//     hello\t1\t<合言葉>       初めに必ず。→ ok（合言葉が違えば error のあと切る）
//     list                     → list\t<バイト数> と、1 行 1 つ「番号\tアプリ\t題\t幅\t高さ\t画面に出ているか(0/1)」（前にあるものから）
//     allow\t<番号>[\t<番号>…] 「利用者がこれらの画面を見ることを許している」（Tsuzuri が許している間、5 秒ごとに送り直す）→ ok
//                              送った並びが、そのつながりの許しの全部になる（前に送って今回入れなかった番号は切れる）。2026-12-15 から、いくつでも（会話ごとに別の画面を見られるように。16 個まで）
//     disallow                 許しを切る → ok
//     shot\t<番号>\t<長い辺>    そのウィンドウだけを撮る → frame\t<幅>\t<高さ> と、幅×高さ×4 バイト（左上から、1 画素 B・G・R・A）
//   断るときは error\t<わけの種類>\t<わけ（日本語の 1 行）>。種類: denied（許していない）・gone（ウィンドウが無い）・hidden（しまってある・ほかの操作スペース）・
//   access（「画面収録」の許可が無い）・fail（撮れなかった）・badkey・bad（知らない頼み）
//
// 許しは、それを送ってきたつながりだけのもの。つながりが切れる・15 秒より長く送り直されない・disallow で切れる。撮るのは、許されている番号のウィンドウだけ（いくつか許されていれば、そのどれか）
// （Claude が始めるので、利用者が選んでいない画面を撮らない。アプリを起動し直して番号が替わったら撮らない。利用者に選び直してもらう）。
// 許している間は、そのウィンドウの周りに赤い枠を出す（下の「枠」。いくつか許していれば、それぞれに）。
// 撮るのは ScreenCaptureKit（ほかの画面の裏にあっても、そのウィンドウだけ。カーソルと影は写さない。Dock にしまった・隠した・ほかの操作スペースの画面は撮れない）。
// 初めて撮るとき、システム設定の「画面収録」でこのアプリを許可する。
//
// 試験（tools/capture-check）: 環境変数 TSUZURI_CAPTURE_FAKE にフォルダを渡すと、本物の画面の代わりに、その中の screen.png を
// 「Fake — Screen」（番号 1）という 1 つの画面として撮る（画面収録の許可も見ない）。TSUZURI_CAPTURE_LISTEN で待ち受けのアドレス（127.0.0.1 など。カンマで区切る）、
// TSUZURI_CAPTURE_PORT で番号（0 なら空いている番号）、TSUZURI_CAPTURE_ALLOW_LIFE で許しの長さ（秒）を替えられる。
import AppKit
import CoreGraphics
import Foundation
import ImageIO
import QuartzCore
import ScreenCaptureKit
import Security

let fm = FileManager.default
let env = ProcessInfo.processInfo.environment
let folder: URL = {
    if CommandLine.arguments.count > 1 { return URL(fileURLWithPath: (CommandLine.arguments[1] as NSString).expandingTildeInPath) }
    return fm.homeDirectoryForCurrentUser.appendingPathComponent("Library/Application Support/TsuzuriCapture")
}()
try? fm.createDirectory(at: folder, withIntermediateDirectories: true)

let fake: URL? = env["TSUZURI_CAPTURE_FAKE"].flatMap { $0.isEmpty ? nil : URL(fileURLWithPath: $0) }
let wantedPort: UInt16 = UInt16(env["TSUZURI_CAPTURE_PORT"] ?? "") ?? 47615
let allowLife: TimeInterval = TimeInterval(env["TSUZURI_CAPTURE_ALLOW_LIFE"] ?? "") ?? 15

struct Window {
    let id: Int
    let owner: String
    let title: String
    let width: Int
    let height: Int
    /// 画面の上での場所と大きさ（左上から。点。枠を出すのに使う）
    var x: Double = 0
    var y: Double = 0
    var w: Double = 0
    var h: Double = 0
    /// 今、画面の上に見えているか（Dock にしまった・隠した・ほかの操作スペースなら false）
    var onscreen = true
}

/// 題の中の制御文字（タブ・改行。Coherence の Windows の画面の題は終わりに NUL が付く）を除き、前後の空白を落とす。
func clean(_ text: String) -> String {
    let kept = text.unicodeScalars.map { CharacterSet.controlCharacters.contains($0) ? " " : String($0) }.joined()
    return kept.trimmingCharacters(in: .whitespaces)
}

/// 偽の画面の大きさ（screen.png が無ければ nil）。
func fakeSize() -> (Int, Int)? {
    guard let fake = fake, let source = CGImageSourceCreateWithURL(fake.appendingPathComponent("screen.png") as CFURL, nil),
          let image = CGImageSourceCreateImageAtIndex(source, 0, nil) else { return nil }
    return (image.width, image.height)
}

/// 撮れる画面（ふつうの層で、小さすぎないもの。自分とメニューバーなどは除く）。前にあるものから。
func windows() -> [Window] {
    if fake != nil {
        guard let (width, height) = fakeSize() else { return [] }
        return [Window(id: 1, owner: "Fake", title: "Screen", width: width, height: height, x: 100, y: 50, w: Double(width), h: Double(height))]
    }
    guard let info = CGWindowListCopyWindowInfo([.optionAll, .excludeDesktopElements], kCGNullWindowID) as? [[String: Any]] else { return [] }
    let me = ProcessInfo.processInfo.processIdentifier
    var list: [Window] = []
    for w in info {
        guard (w[kCGWindowLayer as String] as? Int ?? -1) == 0 else { continue }
        let pid = w[kCGWindowOwnerPID as String] as? Int32 ?? 0
        if pid == me { continue }
        let bounds = w[kCGWindowBounds as String] as? [String: Any] ?? [:]
        let width = (bounds["Width"] as? NSNumber)?.intValue ?? 0
        let height = (bounds["Height"] as? NSNumber)?.intValue ?? 0
        if width < 120 || height < 80 { continue }
        let alpha = (w[kCGWindowAlpha as String] as? NSNumber)?.doubleValue ?? 1
        if alpha <= 0 { continue }
        let owner = clean(w[kCGWindowOwnerName as String] as? String ?? "")
        let title = clean(w[kCGWindowName as String] as? String ?? "")
        let onscreen = w[kCGWindowIsOnscreen as String] as? Bool ?? false
        // 題が無く見えてもいない画面は、自動入力・保存のパネルなどの部品（出していない）。Coherence の Windows の机（Program Manager）も除く
        if title.isEmpty && !onscreen { continue }
        if title == "Program Manager" { continue }
        list.append(Window(id: w[kCGWindowNumber as String] as? Int ?? 0, owner: owner, title: title, width: width, height: height,
                           x: (bounds["X"] as? NSNumber)?.doubleValue ?? 0, y: (bounds["Y"] as? NSNumber)?.doubleValue ?? 0,
                           w: (bounds["Width"] as? NSNumber)?.doubleValue ?? 0, h: (bounds["Height"] as? NSNumber)?.doubleValue ?? 0, onscreen: onscreen))
    }
    // 題の無い画面は、メニュー・つまみ・タブの段などの部品のことが多い（題のある画面が同じアプリに1つも無いときだけ残す）
    let titled = Set(list.filter { !$0.title.isEmpty }.map { $0.owner })
    return list.filter { !$0.title.isEmpty || !titled.contains($0.owner) }
}

/// 番号のウィンドウの今の様子（無ければ nil）。一覧から外す小さな部品も含めて、番号だけで探す。
/// 大きさは点（今の大きさ。ScreenCaptureKit の覚えている大きさは、動かす前のことがある）。
func windowInfo(_ id: Int) -> (onscreen: Bool, owner: String, width: Double, height: Double)? {
    if fake != nil { return fakeSize() != nil && id == 1 ? (true, "Fake", 0, 0) : nil }
    // 全部の一覧から探す（.optionIncludingWindow で 1 つだけ聞くと、Coherence の画面などで何も返らないことがある。全部でも数ミリ秒）
    guard let info = CGWindowListCopyWindowInfo([.optionAll, .excludeDesktopElements], kCGNullWindowID) as? [[String: Any]],
          let w = info.first(where: { ($0[kCGWindowNumber as String] as? Int ?? 0) == id }) else { return nil }
    let bounds = w[kCGWindowBounds as String] as? [String: Any] ?? [:]
    return (w[kCGWindowIsOnscreen as String] as? Bool ?? false, clean(w[kCGWindowOwnerName as String] as? String ?? ""),
            (bounds["Width"] as? NSNumber)?.doubleValue ?? 0, (bounds["Height"] as? NSNumber)?.doubleValue ?? 0)
}

// ---------------------------------------------------------------
// 撮る
// ---------------------------------------------------------------

/// 撮った絵（左上から、1 画素 4 バイト B・G・R・A）。
struct Frame {
    let width: Int
    let height: Int
    let pixels: [UInt8]
}

/// 長い辺が longest より大きければ縮めた大きさ（Tsuzuri の FrameDiff.FitSize と同じ丸め方）。
func fit(_ width: Int, _ height: Int, _ longest: Int) -> (Int, Int) {
    let long = max(width, height)
    if longest < 1 || long <= longest { return (width, height) }
    return (max(1, Int((Double(width) * Double(longest) / Double(long)).rounded())), max(1, Int((Double(height) * Double(longest) / Double(long)).rounded())))
}

/// 絵を、決まった大きさの B・G・R・A の画素にする（透けている所は無くす）。
func pixels(_ image: CGImage, _ width: Int, _ height: Int) -> Frame? {
    var bytes = [UInt8](repeating: 0, count: width * height * 4)
    let space = CGColorSpace(name: CGColorSpace.sRGB) ?? CGColorSpaceCreateDeviceRGB()
    let drawn = bytes.withUnsafeMutableBytes { buffer -> Bool in
        guard let context = CGContext(data: buffer.baseAddress, width: width, height: height, bitsPerComponent: 8, bytesPerRow: width * 4, space: space,
                                      bitmapInfo: CGImageAlphaInfo.premultipliedFirst.rawValue | CGBitmapInfo.byteOrder32Little.rawValue) else { return false }
        context.interpolationQuality = .high
        context.draw(image, in: CGRect(x: 0, y: 0, width: width, height: height))
        return true
    }
    if !drawn { return nil }
    var index = 3
    while index < bytes.count { bytes[index] = 255; index += 4 }
    return Frame(width: width, height: height, pixels: bytes)
}

enum Shot {
    case frame(Frame)
    case failed(String, String)   // わけの種類・わけ
}

/// 撮る（一度に 1 つ。つながりのスレッドから）。ScreenCaptureKit の画面の一覧は重いので、番号ごとに覚えておく（撮れなければ聞き直す）。
final class Shooter {
    private let lock = NSLock()
    private var known: [Int: SCWindow] = [:]

    private func lookup(_ id: Int) -> SCWindow? {
        let done = DispatchSemaphore(value: 0)
        var found: SCWindow? = nil
        SCShareableContent.getExcludingDesktopWindows(false, onScreenWindowsOnly: false) { content, _ in
            found = content?.windows.first { Int($0.windowID) == id }
            done.signal()
        }
        if done.wait(timeout: .now() + 5) == .timedOut { return nil }
        known = [:]
        if let found = found { known[id] = found }
        return found
    }

    /// points は、ウィンドウの今の大きさ（点）。
    private func capture(_ window: SCWindow, _ points: CGSize, _ longest: Int) -> Frame? {
        let filter = SCContentFilter(desktopIndependentWindow: window)
        let scale = Double(filter.pointPixelScale)
        let size = points.width > 0 && points.height > 0 ? points : filter.contentRect.size
        let (width, height) = fit(max(1, Int((Double(size.width) * scale).rounded())), max(1, Int((Double(size.height) * scale).rounded())), longest)
        let config = SCStreamConfiguration()
        config.width = width
        config.height = height
        config.showsCursor = false
        config.ignoreShadowsSingleWindow = true
        let done = DispatchSemaphore(value: 0)
        var made: CGImage? = nil
        SCScreenshotManager.captureImage(contentFilter: filter, configuration: config) { image, _ in
            made = image
            done.signal()
        }
        if done.wait(timeout: .now() + 5) == .timedOut { return nil }
        guard let image = made else { return nil }
        return pixels(image, width, height)
    }

    func shoot(_ id: Int, _ longest: Int) -> Shot {
        lock.lock()
        defer { lock.unlock() }
        if let fake = fake {
            guard id == 1, let source = CGImageSourceCreateWithURL(fake.appendingPathComponent("screen.png") as CFURL, nil),
                  let image = CGImageSourceCreateImageAtIndex(source, 0, nil) else { return .failed("gone", "選んだウィンドウが見つからない（閉じた・アプリを終えた）。撮っていない") }
            let (width, height) = fit(image.width, image.height, longest)
            if let frame = pixels(image, width, height) { return .frame(frame) }
            return .failed("fail", "撮れなかった")
        }
        if !CGPreflightScreenCaptureAccess() {
            _ = CGRequestScreenCaptureAccess()
            needRestart = true
            return .failed("access", "Mac の「画面収録」の許可が無い（撮っていない）。Mac の システム設定 → プライバシーとセキュリティ → 画面収録 で TsuzuriCapture を許可して、10 秒ほどおいてから、もう一度頼む")
        }
        guard let info = windowInfo(id) else {
            known[id] = nil
            return .failed("gone", "選んだウィンドウが見つからない（閉じた・アプリを終えた。アプリを起動し直したなら、選び直す）。撮っていない")
        }
        // 画面に出ていないウィンドウは、撮っても真っ黒になる（ScreenCaptureKit。2026-12-10 に確かめた）ので、断る
        if !info.onscreen { return .failed("hidden", "「" + info.owner + "」のウィンドウが今は画面に出ていない（Dock にしまった・隠した・ほかの操作スペースにある）。撮っていない。利用者に、そのウィンドウを画面に出してもらう") }
        let points = CGSize(width: info.width, height: info.height)
        if let window = known[id], let frame = capture(window, points, longest) { return .frame(frame) }
        // 覚えていない・覚えたものでは撮れなかった: 聞き直して、もう一度
        if let window = lookup(id), let frame = capture(window, points, longest) { return .frame(frame) }
        return .failed("fail", "「" + info.owner + "」のウィンドウを撮れなかった（少し置いて、もう一度頼む）")
    }
}

let shooter = Shooter()

/// 「画面収録」の許可を求めた（許可は、起動し直すまで効かない）。答えを送ったあとで終わり、launchd（KeepAlive）に起動し直させる。
var needRestart = false

// ---------------------------------------------------------------
// 許し
// ---------------------------------------------------------------

final class Grant {
    private let lock = NSLock()
    private var windows: [Int] = []
    private var owner = 0
    private var beat = Date.distantPast

    /// by のつながりが、これらの画面を許した（並びが、許しの全部になる）。
    func allow(_ ids: [Int], _ by: Int) {
        lock.lock(); defer { lock.unlock() }
        windows = ids
        owner = by
        beat = Date()
    }

    /// by が持っている許しを切る（by が 0 なら、誰のものでも）。
    func drop(_ by: Int) {
        lock.lock(); defer { lock.unlock() }
        if by == 0 || owner == by { windows = [] }
    }

    /// 今生きている許しの番号（by が渡されたら、そのつながりのものだけ）。無ければ空。
    func alive(_ by: Int = 0) -> [Int] {
        lock.lock(); defer { lock.unlock() }
        guard !windows.isEmpty, Date().timeIntervalSince(beat) < allowLife, by == 0 || owner == by else { return [] }
        return windows
    }
}

/// 一度に許せる画面の数（枠の窓を増やしすぎない）。
let maxAllowed = 16

let grant = Grant()

// ---------------------------------------------------------------
// 待ち受け
// ---------------------------------------------------------------

func randomKey() -> String {
    var bytes = [UInt8](repeating: 0, count: 24)
    if SecRandomCopyBytes(kSecRandomDefault, bytes.count, &bytes) != errSecSuccess {
        for index in 0..<bytes.count { bytes[index] = UInt8.random(in: 0...255) }
    }
    return bytes.map { String(format: "%02x", $0) }.joined()
}

let key = randomKey()

/// この Mac が今持っている IPv4 のアドレス（インターフェースの名前と組で。動いていないインターフェースは入れない）。
func ownAddresses() -> [(name: String, address: String)] {
    var found: [(name: String, address: String)] = []
    var list: UnsafeMutablePointer<ifaddrs>? = nil
    guard getifaddrs(&list) == 0 else { return [] }
    defer { freeifaddrs(list) }
    var at = list
    while let item = at {
        let name = String(cString: item.pointee.ifa_name)
        if (item.pointee.ifa_flags & UInt32(IFF_UP)) != 0, let address = item.pointee.ifa_addr, address.pointee.sa_family == UInt8(AF_INET) {
            var text = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
            var inet = address.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { $0.pointee.sin_addr }
            if inet_ntop(AF_INET, &inet, &text, socklen_t(INET_ADDRSTRLEN)) != nil { found.append((name, String(cString: text))) }
        }
        at = item.pointee.ifa_next
    }
    return found
}

/// 待ち受けるアドレスと、それが Parallels の VM とだけつながる網（bridge で始まる名前）のものか。並びは、VM の網が先、次に LAN（en で始まる名前。Wi-Fi・有線）。
/// LAN のアドレスは場所や回線で変わり、つながっていなければ無い。主なループが 3 秒ごとに見直す。VPN などほかの網では待ち受けない（VM から届かない）。
func listenAddresses() -> [(address: String, bridge: Bool)] {
    if let wanted = env["TSUZURI_CAPTURE_LISTEN"], !wanted.isEmpty {
        return wanted.components(separatedBy: ",").map { ($0.trimmingCharacters(in: .whitespaces), false) }
    }
    let own = ownAddresses().filter { !$0.address.hasPrefix("127.") && !$0.address.hasPrefix("169.254.") }
    let bridges = own.filter { $0.name.hasPrefix("bridge") }.map { $0.address }.sorted()
    let lans = own.filter { $0.name.hasPrefix("en") }.map { $0.address }.sorted()
    var found: [(address: String, bridge: Bool)] = []
    for address in bridges where !found.contains(where: { $0.address == address }) { found.append((address, true)) }
    for address in lans where !found.contains(where: { $0.address == address }) { found.append((address, false)) }
    return found
}

/// 待ち受け 1 つ。stop を立てると、受けるスレッドが自分で閉じて終わる（ほかのスレッドから閉じると、待っている accept が起きないことがある）。
final class Listener {
    let fd: Int32
    let address: String
    let bridge: Bool
    private let lock = NSLock()
    private var stopped = false
    init(fd: Int32, address: String, bridge: Bool) { self.fd = fd; self.address = address; self.bridge = bridge }
    var stop: Bool {
        get { lock.lock(); defer { lock.unlock() }; return stopped }
        set { lock.lock(); stopped = newValue; lock.unlock() }
    }
}

var listening: [String: Listener] = [:]
var port: UInt16 = wantedPort
var linkText = ""

/// 待ち受けを今のアドレスに合わせる（無くなったアドレスのものは閉じ、新しいアドレスで開く）。変われば link.txt を書き直す。
/// アドレスが 1 つも無いとき（Mac がどこにもつながっていない）も、空の並びで書き直す（Tsuzuri が、無くなったアドレスへつなぎに行って待たないように）。
func listenAll() {
    let wanted = listenAddresses()
    for (address, listener) in listening where !wanted.contains(where: { $0.address == address }) {
        listener.stop = true
        listening[address] = nil
    }
    for (address, bridge) in wanted where listening[address] == nil {
        let fd = socket(AF_INET, SOCK_STREAM, 0)
        if fd < 0 { continue }
        var yes: Int32 = 1
        setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &yes, socklen_t(MemoryLayout<Int32>.size))
        var where_ = sockaddr_in()
        where_.sin_family = sa_family_t(AF_INET)
        where_.sin_port = port.bigEndian
        inet_pton(AF_INET, address, &where_.sin_addr)
        let bound = withUnsafePointer(to: &where_) { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { bind(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size)) } }
        if bound != 0 || listen(fd, 8) != 0 { close(fd); continue }
        if port == 0 {
            // 空いている番号をもらった: ほかのアドレスも同じ番号で開く
            var got = sockaddr_in()
            var size = socklen_t(MemoryLayout<sockaddr_in>.size)
            _ = withUnsafeMutablePointer(to: &got) { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { getsockname(fd, $0, &size) } }
            port = UInt16(bigEndian: got.sin_port)
        }
        let listener = Listener(fd: fd, address: address, bridge: bridge)
        listening[address] = listener
        Thread { acceptLoop(listener) }.start()
    }
    // 並びは、届きやすい順（VM の網・LAN）のまま書く（Tsuzuri は左から試す）
    let open = wanted.map { $0.address }.filter { listening[$0] != nil }
    let text = "tsuzuri-capture 1\n\(port)\n\(key)\n" + open.joined(separator: "\t") + "\n"
    if text != linkText {
        let tmp = folder.appendingPathComponent("link.txt.tmp")
        let url = folder.appendingPathComponent("link.txt")
        fm.createFile(atPath: tmp.path, contents: text.data(using: .utf8), attributes: [.posixPermissions: 0o600])
        try? fm.removeItem(at: url)
        if (try? fm.moveItem(at: tmp, to: url)) != nil { linkText = text }
    }
}

var connections = 0
let connectionsLock = NSLock()

/// つないできた相手を受けてよいか。VM の網（bridge）の待ち受けは、その網の相手（VM）を受ける。
/// LAN の待ち受けは、相手のアドレスがこの Mac 自身のもののときだけ受ける（2026-12-16。Parallels の共有ネットワークは、VM からの接続を Mac 自身のアドレスから出す。
/// LAN のほかの機器（外出先の Wi-Fi の人も）は、合言葉を送る前にここで切る）。
func acceptable(_ listener: Listener, _ peer: sockaddr_in) -> Bool {
    if listener.bridge { return true }
    var text = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
    var inet = peer.sin_addr
    guard inet_ntop(AF_INET, &inet, &text, socklen_t(INET_ADDRSTRLEN)) != nil else { return false }
    let from = String(cString: text)
    return ownAddresses().contains { $0.address == from }
}

func acceptLoop(_ listener: Listener) {
    while true {
        // 1 秒ごとに、やめる合図（アドレスが無くなった）を見る
        var waiting = pollfd(fd: listener.fd, events: Int16(POLLIN), revents: 0)
        let ready = poll(&waiting, 1, 1000)
        if listener.stop {
            close(listener.fd)
            return
        }
        if ready <= 0 { continue }
        var peer = sockaddr_in()
        var size = socklen_t(MemoryLayout<sockaddr_in>.size)
        let client = withUnsafeMutablePointer(to: &peer) { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { accept(listener.fd, $0, &size) } }
        if client < 0 { continue }
        if peer.sin_family != sa_family_t(AF_INET) || !acceptable(listener, peer) {
            close(client)
            continue
        }
        connectionsLock.lock()
        connections += 1
        let number = connections
        connectionsLock.unlock()
        Thread { serve(client, number) }.start()
    }
}

/// つながり 1 つ（1 行ずつ読んで答える）。
final class Connection {
    let fd: Int32
    private var buffer = [UInt8]()

    init(_ fd: Int32) {
        self.fd = fd
        var yes: Int32 = 1
        setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &yes, socklen_t(MemoryLayout<Int32>.size))
        setsockopt(fd, IPPROTO_TCP, TCP_NODELAY, &yes, socklen_t(MemoryLayout<Int32>.size))
        // 許している間、Tsuzuri は 5 秒ごとに送ってくる。60 秒何も来なければ切る
        var wait = timeval(tv_sec: 60, tv_usec: 0)
        setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &wait, socklen_t(MemoryLayout<timeval>.size))
    }

    /// 1 行（改行は除く）。切れた・長すぎれば nil。
    func line() -> String? {
        while true {
            if let end = buffer.firstIndex(of: 10) {
                let text = String(decoding: buffer[0..<end], as: UTF8.self)
                buffer.removeSubrange(0...end)
                return text.hasSuffix("\r") ? String(text.dropLast()) : text
            }
            if buffer.count > 65536 { return nil }
            var chunk = [UInt8](repeating: 0, count: 4096)
            let got = recv(fd, &chunk, chunk.count, 0)
            if got <= 0 { return nil }
            buffer.append(contentsOf: chunk[0..<got])
        }
    }

    @discardableResult
    func send(_ bytes: [UInt8]) -> Bool {
        var sent = 0
        while sent < bytes.count {
            let wrote = bytes.withUnsafeBytes { Darwin.send(fd, $0.baseAddress! + sent, bytes.count - sent, 0) }
            if wrote <= 0 { return false }
            sent += wrote
        }
        return true
    }

    @discardableResult
    func say(_ text: String) -> Bool {
        return send(Array((text + "\n").utf8))
    }

    func refuse(_ kind: String, _ why: String) {
        say("error\t" + kind + "\t" + clean(why))
    }
}

func serve(_ fd: Int32, _ number: Int) {
    let c = Connection(fd)
    defer {
        grant.drop(number)   // つながりが切れたら、そのつながりの許しも切る
        close(fd)
    }
    // 初めに合言葉
    guard let hello = c.line() else { return }
    let parts = hello.components(separatedBy: "\t")
    guard parts.count == 3, parts[0] == "hello", parts[1] == "1", same(parts[2], key) else {
        c.refuse("badkey", "合言葉が違う（受け口が起動し直した。link.txt を読み直す）")
        return
    }
    c.say("ok")
    while let request = c.line() {
        let fields = request.components(separatedBy: "\t")
        switch fields[0] {
        case "list":
            let text = windows().map { "\($0.id)\t\($0.owner)\t\($0.title)\t\($0.width)\t\($0.height)\t\($0.onscreen ? 1 : 0)" }.joined(separator: "\n") + "\n"
            let bytes = Array(text.utf8)
            if !c.say("list\t\(bytes.count)") || !c.send(bytes) { return }
        case "allow":
            let ids = fields.dropFirst().compactMap { Int($0) }
            guard fields.count >= 2, ids.count == fields.count - 1 else { c.refuse("bad", "番号が無い"); continue }
            guard ids.count <= maxAllowed else { c.refuse("bad", "一度に許せる画面は \(maxAllowed) 個まで"); continue }
            grant.allow(ids, number)
            c.say("ok")
        case "disallow":
            grant.drop(number)
            c.say("ok")
        case "shot":
            guard fields.count == 3, let id = Int(fields[1]), let longest = Int(fields[2]) else { c.refuse("bad", "番号か長い辺が無い"); continue }
            // 許されているのは、このつながりが許した、その番号のウィンドウだけ
            guard grant.alive(number).contains(id) else {
                c.refuse("denied", "Tsuzuri が今、この画面を見ることを許していない（受け口の側の確かめ。利用者が「停止」を押した・ほかの画面を選び直した・その画面のアプリを起動し直した・Tsuzuri が止まっている・選んだばかりでまだ届いていない）。撮っていない。許されているはずなら、数秒おいて 1 度だけ頼み直す。2 度断られたら、利用者に、この会話の「画面」の行の「ウィンドウを選ぶ」で選び直してもらう")
                continue
            }
            switch shooter.shoot(id, longest) {
            case .frame(let frame):
                if !c.say("frame\t\(frame.width)\t\(frame.height)") || !c.send(frame.pixels) { return }
            case .failed(let kind, let why):
                c.refuse(kind, why)
                if needRestart { exit(0) }
            }
        default:
            c.refuse("bad", "知らない頼み（" + fields[0] + "）")
        }
    }
}

/// 合言葉を比べる（長さが同じなら、どこで違っても同じ時間で）。
func same(_ a: String, _ b: String) -> Bool {
    let x = Array(a.utf8), y = Array(b.utf8)
    if x.count != y.count { return false }
    var diff: UInt8 = 0
    for index in 0..<x.count { diff |= x[index] ^ y[index] }
    return diff == 0
}

// ---------------------------------------------------------------
// 枠（2026-12-09。利用者の希望: Claude が見られる間、「今ここが対象」と分かる線を出しておく）
//
//   許しが生きている間、許されたウィンドウの今の場所の周りに赤い枠（動けば、ついていく。裏に隠れていても、一番上に出す）。名札は付けない（利用者の指示）。
//   枠は、細い窓 4 本（上・下・左・右）。対象のすぐ外側に置く。外側がディスプレイの外になる辺（画面の端いっぱいのウィンドウ）だけ、内側に置く。マウスは素通し。
//   画面を撮る仕組みには写さないよう頼む（sharingType。撮るのはウィンドウ 1 つだけなので、もともと写らない）。
// ---------------------------------------------------------------

let outlineWidth: CGFloat = 3

final class Outline {
    let color: NSColor
    var strips: [NSWindow] = []
    var shown: CGRect? = nil

    init(_ color: NSColor) {
        self.color = color
    }

    private func make(_ frame: NSRect) -> NSWindow {
        let window = NSWindow(contentRect: frame, styleMask: .borderless, backing: .buffered, defer: false)
        window.isReleasedWhenClosed = false
        window.isOpaque = false
        window.hasShadow = false
        window.backgroundColor = color
        window.ignoresMouseEvents = true
        window.level = .statusBar
        window.collectionBehavior = [.canJoinAllSpaces, .stationary, .ignoresCycle, .fullScreenAuxiliary]
        window.sharingType = .none
        return window
    }

    /// rect は、画面の左上からの場所（CoreGraphics の向き）。
    func show(_ rect: CGRect) {
        if shown == rect { return }
        shown = rect
        if strips.isEmpty {
            strips = (0..<4).map { _ in make(NSRect(x: 0, y: 0, width: 1, height: 1)) }
        }
        // その範囲のあるディスプレイ（外側に置けるかを見る）
        var display = CGMainDisplayID()
        var count: UInt32 = 0
        var found = [CGDirectDisplayID](repeating: 0, count: 1)
        if CGGetDisplaysWithPoint(CGPoint(x: rect.midX, y: rect.midY), 1, &found, &count) == .success, count > 0 { display = found[0] }
        let bounds = CGDisplayBounds(display)
        let t = outlineWidth
        let left = rect.minX - t >= bounds.minX ? rect.minX - t : rect.minX
        let right = rect.maxX + t <= bounds.maxX ? rect.maxX : rect.maxX - t
        let top = rect.minY - t >= bounds.minY ? rect.minY - t : rect.minY
        let bottom = rect.maxY + t <= bounds.maxY ? rect.maxY : rect.maxY - t
        let boxes = [CGRect(x: left, y: top, width: right + t - left, height: t), CGRect(x: left, y: bottom, width: right + t - left, height: t),
                     CGRect(x: left, y: top, width: t, height: bottom + t - top), CGRect(x: right, y: top, width: t, height: bottom + t - top)]
        // Cocoa の向き（主のディスプレイの左下から、上向き）に直す
        let height = CGDisplayBounds(CGMainDisplayID()).height
        func place(_ window: NSWindow, _ box: CGRect) {
            window.setFrame(NSRect(x: box.minX, y: height - box.maxY, width: box.width, height: box.height), display: true)
            window.orderFrontRegardless()
        }
        for (index, box) in boxes.enumerated() { place(strips[index], box) }
        flushOutlines()
    }

    func hide() {
        if shown == nil { return }
        shown = nil
        for window in strips { window.orderOut(nil) }
        flushOutlines()
    }
}

/// 置いた・消した窓を、その場で画面に出す（出来事を回すループが無いので）。
func flushOutlines() {
    while let event = NSApp.nextEvent(matching: .any, until: nil, inMode: .default, dequeue: true) { NSApp.sendEvent(event) }
    CATransaction.flush()
}

/// 許している画面ごとの枠（番号 → 枠）。許しから外れた番号の枠は消して捨てる。
var targetOutlines: [Int: Outline] = [:]
var outlineLooked = Date.distantPast

/// 枠を、今の様子に合わせる（主なループから、回るたびに）。
func syncOutlines() {
    if fake != nil { return }
    let ids = grant.alive()
    if ids.isEmpty {
        if targetOutlines.isEmpty { return }
        for outline in targetOutlines.values { outline.hide() }
        targetOutlines.removeAll()
        return
    }
    // 今の場所（動けば、ついていく。しまった・ほかの操作スペースへ行った間は消す）
    let now = Date()
    if now.timeIntervalSince(outlineLooked) < 0.1 { return }
    outlineLooked = now
    for gone in targetOutlines.keys.filter({ !ids.contains($0) }) {
        targetOutlines[gone]?.hide()
        targetOutlines.removeValue(forKey: gone)
    }
    let all = windows()
    for id in ids {
        let outline = targetOutlines[id] ?? Outline(NSColor.systemRed)
        targetOutlines[id] = outline
        if let at = all.first(where: { $0.id == id }), at.onscreen {
            outline.show(CGRect(x: at.x, y: at.y, width: at.w, height: at.h).integral)
        } else {
            outline.hide()
        }
    }
}

// ---------------------------------------------------------------
// 主なループ: 枠を合わせ、3 秒ごとに待ち受けを見直す（VM を後から起動すると、網が後からできる。LAN のアドレスは場所や回線で変わる）
// ---------------------------------------------------------------

signal(SIGPIPE, SIG_IGN)
// 枠の窓を出せるようにする（Dock にもメニューバーにも出ない。前にも出ない）
if fake == nil { NSApplication.shared.setActivationPolicy(.accessory) }
var lastListen = Date.distantPast
while true {
    autoreleasepool {
        let now = Date()
        if now.timeIntervalSince(lastListen) >= 3 {
            listenAll()
            lastListen = now
        }
        syncOutlines()
    }
    // 主のスレッドの頼み（ScreenCaptureKit の答えなど）も回す
    RunLoop.current.run(until: Date().addingTimeInterval(0.05))
}
