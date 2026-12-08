// Tsuzuri の「画面を渡す」「画面の見張り」の Mac 側の受け口（2026-12-03。見張りと比べるのは 2026-12-09。SPEC 19章）。
//
// Tsuzuri は Parallels の Windows で動くので、Mac の画面（と Coherence で Mac の画面として出ている Windows の画面）を撮れない。
// これを Mac で常駐させ、Parallels の共有フォルダを通して頼みを受ける。ファイルだけでやり取りする（ネットワークは使わない）。
//
//   受け口のフォルダ（引数1。無ければ ~/Library/Application Support/TsuzuriCapture）
//     alive.txt            受け口が動いている印。2 秒ごとに書き直す（Tsuzuri はその新しさで、動いているかを見る）。2 行目は版（「v2」= 比べる・見張るができる）
//     <番号>.list.req      画面の一覧の頼み（中身は空）。→ <番号>.list.txt に1行1つ「番号\tアプリ\t題\t幅\t高さ」
//     <番号>.shot.req      撮る頼み。中身は「番号\tアプリ\t題\t鍵\twhole」の1行（鍵と whole は無くてもよい）。
//                          → <番号>.png と <番号>.shot.txt（1 行目は撮った画面の「番号\tアプリ\t題」、2 行目は下の「形」）
//                          撮れなければ <番号>.error.txt にわけ（日本語の1行）
//                          鍵があれば、同じ鍵で前に撮った絵（base-<鍵>.png。30 分まで）と比べる。形は
//                            whole\t幅\t高さ               全体を置いた（前の絵が無い・大きさが違う・半分より広く変わった・whole と頼まれた）
//                            same\t幅\t高さ                前と同じ（<番号>.png は置かない）
//                            part\tx\ty\t幅\t高さ\t全体の幅\t全体の高さ   変わった所だけを置いた（x・y は全体の左上から）
//                          比べたあと、今撮った全体を次の「前の絵」にする
//     <番号>.forget.req    中身は鍵。その鍵の「前の絵」を捨てる（付けられなかったとき）。→ <番号>.forget.txt
//     <番号>.watch.req     見張りの頼み。中身は「番号\tアプリ\t題\t間隔(ミリ秒)\t長さ(秒)\tコマの上限\t小さな変化も拾うか(0/1)」の1行。
//                          → <番号>.watch.txt（1 行目は撮る画面、2 行目は「幅\t高さ」）と、フォルダ watch-<番号>/
//                            frame-<N>.png        残したコマの全体（1 は初めの画面。あとは、最後に残したコマから変わったもの）
//                            frame-<N>.part.png   変わった所だけ（半分より広く変わった・大きさが変わったときは無い）
//                            log.txt              1 行 1 コマ「N\tミリ秒\tx\ty\t幅\t高さ\t全体の幅\t全体の高さ\tpart があるか(0/1)」
//                            state.txt            「running か done\tわけ\tミリ秒\t撮った回数\t残したコマの数」（撮るたびに書き直す）
//                          わけ: time（長さになった）・frames（コマの上限）・stopped（止められた）・gone（画面が無くなった・撮れなくなった）・replaced（次の見張りが始まった）
//                          見張りは一度に 1 つ。長さは 300 秒まで、間隔は 200 ミリ秒から（外れた値は寄せる）
//     <番号>.stop.req      中身は見張りの番号。その見張りを止める。→ <番号>.stop.txt
//   結果は .tmp に書いてから名前を替える（書きかけを Tsuzuri が読まない）。5 分より古い結果・頼み・済んだ見張りは消す（前の絵は 30 分）。
//
// 番号の画面が無くなっていたら（アプリを起動し直したなど）、同じアプリで同じ題の画面、無ければそのアプリの一番前の画面を撮る。
// 見張りは、番号か「同じアプリで同じ題」の画面だけ（Claude が始めるので、利用者が選んでいない画面を撮らない）。
// 撮るのは macOS の screencapture -l（ほかの画面の裏にあっても撮れる。Dock にしまった画面は撮れない）。
// 初めて撮るとき、システム設定の「画面収録」でこのアプリを許可する。
//
// 試験（tools/capture-check）: 環境変数 TSUZURI_CAPTURE_FAKE にフォルダを渡すと、本物の画面の代わりに、その中の screen.png を
// 「Fake — Screen」という 1 つの画面として撮る（比べる・見張るを、決まった絵で確かめるため。画面収録の許可も見ない）。
//
// 比べ方: 絵を 16 画素のマスに切り、マスの中に色の違う画素（どれかの色が 16 より大きく違う）があれば、そのマスは変わったとする。
// 変わったマスを囲む四角に 16 画素の余白を付けたものが「変わった所」。見張りでは、変わったマスが 3 つより少なければ変わっていないとする
// （カーソルの点滅など。頼みで小さな変化も拾える）。絵は長い辺を maxEdge に縮めてから比べる（置く絵も同じ大きさ）。
import AppKit
import CoreGraphics
import Foundation
import ImageIO

let fm = FileManager.default
let folder: URL = {
    if CommandLine.arguments.count > 1 { return URL(fileURLWithPath: (CommandLine.arguments[1] as NSString).expandingTildeInPath) }
    return fm.homeDirectoryForCurrentUser.appendingPathComponent("Library/Application Support/TsuzuriCapture")
}()
try? fm.createDirectory(at: folder, withIntermediateDirectories: true)
let maxEdge = 1600   // 長い辺がこれより大きければ縮める（AI に渡す大きさ。絵のトークンは画素の数で決まる。2026-12-09 に 1920 から。利用者の希望: トークンを無駄にしない）
let cell = 16        // 比べるマスの大きさ
let margin = 16      // 変わった所に付ける余白
let baseLife: TimeInterval = 1800   // 「前の絵」と比べるのは、ここまで（会話のほうが先へ進んでいる）

struct Window {
    let id: Int
    let owner: String
    let title: String
    let width: Int
    let height: Int
}

/// 題の中の制御文字（タブ・改行。Coherence の Windows の画面の題は終わりに NUL が付く）を除き、前後の空白を落とす。
func clean(_ text: String) -> String {
    let kept = text.unicodeScalars.map { CharacterSet.controlCharacters.contains($0) ? " " : String($0) }.joined()
    return kept.trimmingCharacters(in: .whitespaces)
}

/// 撮れる画面（ふつうの層で、小さすぎないもの。自分とメニューバーなどは除く）。前にあるものから。
func windows() -> [Window] {
    if fake != nil { return [Window(id: 1, owner: "Fake", title: "Screen", width: 800, height: 600)] }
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
        // 題の無い画面は、メニュー・つまみ・タブの段などの部品のことが多い（題のある画面が同じアプリに1つも無いときだけ残す）
        list.append(Window(id: w[kCGWindowNumber as String] as? Int ?? 0, owner: owner, title: title, width: width, height: height))
    }
    let titled = Set(list.filter { !$0.title.isEmpty }.map { $0.owner })
    return list.filter { !$0.title.isEmpty || !titled.contains($0.owner) }
}

func write(_ text: String, _ name: String) {
    let tmp = folder.appendingPathComponent(name + ".tmp")
    let url = folder.appendingPathComponent(name)
    try? text.data(using: .utf8)?.write(to: tmp)
    try? fm.removeItem(at: url)
    try? fm.moveItem(at: tmp, to: url)
}

func run(_ path: String, _ args: [String]) -> Int32 {
    let p = Process()
    p.executableURL = URL(fileURLWithPath: path)
    p.arguments = args
    p.standardOutput = FileHandle.nullDevice
    p.standardError = FileHandle.nullDevice
    do { try p.run() } catch { return -1 }
    p.waitUntilExit()
    return p.terminationStatus
}

/// 撮った絵（左上から、1 画素 4 バイト RGBA）。
struct Frame {
    let width: Int
    let height: Int
    let pixels: [UInt8]
}

struct Area {
    let x: Int
    let y: Int
    let width: Int
    let height: Int
}

let fake: URL? = ProcessInfo.processInfo.environment["TSUZURI_CAPTURE_FAKE"].flatMap { $0.isEmpty ? nil : URL(fileURLWithPath: $0) }

let rgb = CGColorSpace(name: CGColorSpace.sRGB) ?? CGColorSpaceCreateDeviceRGB()

/// 絵を読む（長い辺が maxEdge より大きければ縮める）。
func loadFrame(_ url: URL) -> Frame? {
    guard let source = CGImageSourceCreateWithURL(url as CFURL, nil), let image = CGImageSourceCreateImageAtIndex(source, 0, nil) else { return nil }
    var width = image.width
    var height = image.height
    let long = max(width, height)
    if long > maxEdge {
        width = max(1, Int((Double(width) * Double(maxEdge) / Double(long)).rounded()))
        height = max(1, Int((Double(height) * Double(maxEdge) / Double(long)).rounded()))
    }
    if width < 1 || height < 1 { return nil }
    var pixels = [UInt8](repeating: 0, count: width * height * 4)
    let drawn = pixels.withUnsafeMutableBytes { buffer -> Bool in
        guard let context = CGContext(data: buffer.baseAddress, width: width, height: height, bitsPerComponent: 8, bytesPerRow: width * 4, space: rgb, bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue) else { return false }
        context.interpolationQuality = .high
        context.draw(image, in: CGRect(x: 0, y: 0, width: width, height: height))
        return true
    }
    return drawn ? Frame(width: width, height: height, pixels: pixels) : nil
}

/// 絵（area があればその所だけ）を PNG で置く。.tmp に書いてから名前を替える。
@discardableResult
func saveFrame(_ frame: Frame, _ area: Area?, _ url: URL) -> Bool {
    var pixels = frame.pixels
    let made = pixels.withUnsafeMutableBytes { buffer -> CGImage? in
        guard let context = CGContext(data: buffer.baseAddress, width: frame.width, height: frame.height, bitsPerComponent: 8, bytesPerRow: frame.width * 4, space: rgb, bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue) else { return nil }
        return context.makeImage()
    }
    guard var image = made else { return false }
    if let area = area {
        guard let cut = image.cropping(to: CGRect(x: area.x, y: area.y, width: area.width, height: area.height)) else { return false }
        image = cut
    }
    let tmp = url.appendingPathExtension("tmp")
    try? fm.removeItem(at: tmp)
    guard let destination = CGImageDestinationCreateWithURL(tmp as CFURL, "public.png" as CFString, 1, nil) else { return false }
    CGImageDestinationAddImage(destination, image, nil)
    if !CGImageDestinationFinalize(destination) {
        try? fm.removeItem(at: tmp)
        return false
    }
    try? fm.removeItem(at: url)
    do { try fm.moveItem(at: tmp, to: url) } catch { return false }
    return true
}

/// 2 枚を比べて、変わったマスの数と、変わった所（余白つき）を返す。同じ大きさのものだけ。変わったマスが minCells より少なければ nil。
func changed(_ before: Frame, _ after: Frame, _ minCells: Int) -> Area? {
    let width = after.width
    let height = after.height
    if before.width != width || before.height != height { return Area(x: 0, y: 0, width: width, height: height) }
    if before.pixels == after.pixels { return nil }
    let columns = (width + cell - 1) / cell
    let rows = (height + cell - 1) / cell
    var count = 0
    var left = columns, right = -1, top = rows, bottom = -1
    before.pixels.withUnsafeBufferPointer { a in
        after.pixels.withUnsafeBufferPointer { b in
            for row in 0..<rows {
                let y0 = row * cell
                let y1 = min(height, y0 + cell)
                for column in 0..<columns {
                    let x0 = column * cell
                    let x1 = min(width, x0 + cell)
                    var differs = false
                    var y = y0
                    while y < y1 && !differs {
                        var i = (y * width + x0) * 4
                        let end = (y * width + x1) * 4
                        while i < end {
                            if abs(Int(a[i]) - Int(b[i])) > 16 { differs = true; break }
                            i += 1
                        }
                        y += 1
                    }
                    if differs {
                        count += 1
                        if column < left { left = column }
                        if column > right { right = column }
                        if row < top { top = row }
                        if row > bottom { bottom = row }
                    }
                }
            }
        }
    }
    if count < max(1, minCells) { return nil }
    let x = max(0, left * cell - margin)
    let y = max(0, top * cell - margin)
    let x2 = min(width, (right + 1) * cell + margin)
    let y2 = min(height, (bottom + 1) * cell + margin)
    return Area(x: x, y: y, width: x2 - x, height: y2 - y)
}

/// 変わった所が全体の半分より広い（切り出しても得が小さく、周りが無いと読み違える）。
func wide(_ area: Area, _ frame: Frame) -> Bool {
    return area.width * area.height * 2 > frame.width * frame.height
}

/// 画面の番号の画面を撮る（撮れなければ nil）。
func capture(_ id: Int, _ tmp: URL) -> Frame? {
    if let fake = fake { return loadFrame(fake.appendingPathComponent("screen.png")) }
    try? fm.removeItem(at: tmp)
    // -x 音を出さない・-o 影を付けない・-l 画面の番号・-t png
    let status = run("/usr/sbin/screencapture", ["-x", "-o", "-t", "png", "-l", String(id), tmp.path])
    defer { try? fm.removeItem(at: tmp) }
    let size = (try? fm.attributesOfItem(atPath: tmp.path)[.size] as? NSNumber)?.intValue ?? 0
    if status != 0 || size == 0 { return nil }
    return loadFrame(tmp)
}

/// 頼まれた画面を探す（番号 → 同じアプリで同じ題 → そのアプリの一番前の題のある画面）。
/// exact なら、最後の「そのアプリの一番前の画面」では探さない（見張りは Claude が始めるので、利用者が選んでいない画面を撮らない）。
func find(_ parts: [String], exact: Bool = false) -> Window? {
    let wantedId = Int(parts.first ?? "") ?? 0
    let wantedOwner = parts.count > 1 ? parts[1] : ""
    let wantedTitle = parts.count > 2 ? clean(parts[2]) : ""
    let list = windows()
    return list.first { $0.id == wantedId }
        ?? list.first { $0.owner == wantedOwner && $0.title == wantedTitle }
        ?? (exact ? nil : list.first { $0.owner == wantedOwner && !$0.title.isEmpty })
}

/// 「画面収録」の許可が無ければ、わけを書いて終わる（許可はプロセスが起動したときのものが残り、許可したあとも起動し直すまで効かない。終われば launchd（KeepAlive）が起動し直す。2026-12-03）。
func needAccess(_ token: String) {
    if fake != nil || CGPreflightScreenCaptureAccess() { return }
    _ = CGRequestScreenCaptureAccess()
    write("Mac の「画面収録」の許可が無い。システム設定 → プライバシーとセキュリティ → 画面収録 で TsuzuriCapture を許可して、10 秒ほどおいてもう一度押す\n", token + ".error.txt")
    exit(0)
}

/// 鍵をファイルの名前に使える字だけにする。
func safeKey(_ text: String) -> String {
    return String(text.unicodeScalars.filter { ($0.value >= 48 && $0.value <= 57) || ($0.value >= 65 && $0.value <= 90) || ($0.value >= 97 && $0.value <= 122) || $0 == "-" || $0 == "_" }.prefix(64).map { Character($0) })
}

func serveList(_ token: String) {
    if fake == nil && !CGPreflightScreenCaptureAccess() {
        _ = CGRequestScreenCaptureAccess()
    }
    let lines = windows().map { "\($0.id)\t\($0.owner)\t\($0.title)\t\($0.width)\t\($0.height)" }
    write(lines.joined(separator: "\n") + "\n", token + ".list.txt")
}

func serveShot(_ token: String, _ request: String) {
    let parts = request.trimmingCharacters(in: .newlines).components(separatedBy: "\t")
    let wantedOwner = parts.count > 1 ? parts[1] : ""
    let key = parts.count > 3 ? safeKey(parts[3]) : ""
    let whole = parts.count > 4 && parts[4] == "whole"
    needAccess(token)
    guard let window = find(parts) else {
        write("「" + wantedOwner + "」の画面が見つからない（閉じた・アプリを終えた）。「選ぶ」で選び直す\n", token + ".error.txt")
        return
    }
    guard let frame = capture(window.id, folder.appendingPathComponent(token + ".png.tmp")) else {
        write("「" + window.owner + "」の画面を撮れなかった（Dock にしまっている・画面収録の許可が無いなど）\n", token + ".error.txt")
        return
    }
    var shape = "whole\t\(frame.width)\t\(frame.height)"
    var area: Area? = nil
    var same = false
    let base = folder.appendingPathComponent("base-" + key + ".png")
    if !key.isEmpty && !whole,
       let date = (try? fm.attributesOfItem(atPath: base.path))?[.modificationDate] as? Date, Date().timeIntervalSince(date) < baseLife,
       let before = loadFrame(base), before.width == frame.width, before.height == frame.height {
        if let found = changed(before, frame, 1) {
            if !wide(found, frame) {
                area = found
                shape = "part\t\(found.x)\t\(found.y)\t\(found.width)\t\(found.height)\t\(frame.width)\t\(frame.height)"
            }
        } else {
            same = true
            shape = "same\t\(frame.width)\t\(frame.height)"
        }
    }
    if !same {
        if !saveFrame(frame, area, folder.appendingPathComponent(token + ".png")) {
            write("撮った絵を置けなかった\n", token + ".error.txt")
            return
        }
        if !key.isEmpty { saveFrame(frame, nil, base) }
    }
    write("\(window.id)\t\(window.owner)\t\(window.title)\n" + shape + "\n", token + ".shot.txt")
}

func serveForget(_ token: String, _ request: String) {
    let key = safeKey(request.trimmingCharacters(in: .whitespacesAndNewlines))
    if !key.isEmpty { try? fm.removeItem(at: folder.appendingPathComponent("base-" + key + ".png")) }
    write("ok\n", token + ".forget.txt")
}

/// 見張り（一度に 1 つ）。
final class Watch {
    let token: String
    let window: Window
    let interval: TimeInterval
    let seconds: TimeInterval
    let maxFrames: Int
    let minCells: Int
    let directory: URL
    let started = Date()
    var next = Date()
    var last: Frame
    var frames = 1
    var samples = 1
    var misses = 0
    var log = ""

    init(token: String, window: Window, interval: TimeInterval, seconds: TimeInterval, maxFrames: Int, minCells: Int, directory: URL, first: Frame) {
        self.token = token
        self.window = window
        self.interval = interval
        self.seconds = seconds
        self.maxFrames = maxFrames
        self.minCells = minCells
        self.directory = directory
        self.last = first
        self.next = started.addingTimeInterval(interval)
    }

    var elapsed: Int { return Int(Date().timeIntervalSince(started) * 1000) }

    func put(_ text: String, _ name: String) {
        let tmp = directory.appendingPathComponent(name + ".tmp")
        let url = directory.appendingPathComponent(name)
        try? text.data(using: .utf8)?.write(to: tmp)
        try? fm.removeItem(at: url)
        try? fm.moveItem(at: tmp, to: url)
    }

    func state(_ done: String?) {
        put((done == nil ? "running\t" : "done\t" + done!) + "\t\(elapsed)\t\(samples)\t\(frames)\n", "state.txt")
    }
}

var watch: Watch? = nil

func endWatch(_ reason: String) {
    guard let w = watch else { return }
    w.state(reason)
    watch = nil
}

func serveWatch(_ token: String, _ request: String) {
    let parts = request.trimmingCharacters(in: .newlines).components(separatedBy: "\t")
    let wantedOwner = parts.count > 1 ? parts[1] : ""
    let interval = min(60000, max(200, parts.count > 3 ? Int(parts[3]) ?? 1000 : 1000))
    let seconds = min(300, max(0, parts.count > 4 ? Int(parts[4]) ?? 30 : 30))
    let maxFrames = min(200, max(1, parts.count > 5 ? Int(parts[5]) ?? 40 : 40))
    let small = parts.count > 6 && parts[6] == "1"
    needAccess(token)
    guard let window = find(parts, exact: true) else {
        write("「" + wantedOwner + "」の画面が見つからない（閉じた・アプリを終えた・題が変わった）。「選ぶ」で選び直す\n", token + ".error.txt")
        return
    }
    endWatch("replaced")
    let directory = folder.appendingPathComponent("watch-" + token)
    try? fm.createDirectory(at: directory, withIntermediateDirectories: true)
    guard let first = capture(window.id, directory.appendingPathComponent("shot.tmp")), saveFrame(first, nil, directory.appendingPathComponent("frame-1.png")) else {
        try? fm.removeItem(at: directory)
        write("「" + window.owner + "」の画面を撮れなかった（Dock にしまっている・画面収録の許可が無いなど）\n", token + ".error.txt")
        return
    }
    let w = Watch(token: token, window: window, interval: Double(interval) / 1000, seconds: Double(seconds), maxFrames: maxFrames, minCells: small ? 1 : 3, directory: directory, first: first)
    w.log = "1\t0\t0\t0\t\(first.width)\t\(first.height)\t\(first.width)\t\(first.height)\t0\n"
    w.put(w.log, "log.txt")
    watch = w
    w.state(nil)
    if seconds == 0 || maxFrames == 1 { endWatch(seconds == 0 ? "time" : "frames") }
    write("\(window.id)\t\(window.owner)\t\(window.title)\n\(first.width)\t\(first.height)\n", token + ".watch.txt")
}

/// 見張りの 1 回分（時間になっていれば撮って比べる）。
func stepWatch() {
    guard let w = watch else { return }
    let now = Date()
    if now < w.next { return }
    w.next = max(w.next.addingTimeInterval(w.interval), now.addingTimeInterval(w.interval / 2))
    let over = now.timeIntervalSince(w.started) >= w.seconds
    if let frame = capture(w.window.id, w.directory.appendingPathComponent("shot.tmp")) {
        w.misses = 0
        w.samples += 1
        if let area = changed(w.last, frame, w.minCells) {
            w.frames += 1
            let resized = frame.width != w.last.width || frame.height != w.last.height
            let part = !resized && !wide(area, frame)
            saveFrame(frame, nil, w.directory.appendingPathComponent("frame-\(w.frames).png"))
            if part { saveFrame(frame, area, w.directory.appendingPathComponent("frame-\(w.frames).part.png")) }
            w.log += "\(w.frames)\t\(w.elapsed)\t\(area.x)\t\(area.y)\t\(area.width)\t\(area.height)\t\(frame.width)\t\(frame.height)\t\(part ? 1 : 0)\n"
            w.put(w.log, "log.txt")
            w.last = frame
        }
    } else {
        // 一度撮れないだけでは止めない（画面を動かしている最中など）。続けて 3 回なら、画面が無くなった
        w.misses += 1
        if w.misses >= 3 {
            endWatch("gone")
            return
        }
    }
    if w.frames >= w.maxFrames {
        endWatch("frames")
    } else if over {
        endWatch("time")
    } else {
        w.state(nil)
    }
}

func serveStop(_ token: String, _ request: String) {
    let wanted = request.trimmingCharacters(in: .whitespacesAndNewlines)
    if let w = watch, w.token == wanted { endWatch("stopped") }
    write("ok\n", token + ".stop.txt")
}

func sweep() {
    guard let names = try? fm.contentsOfDirectory(atPath: folder.path) else { return }
    for name in names where name != "alive.txt" {
        if let w = watch, name == "watch-" + w.token { continue }
        let old = Date().addingTimeInterval(name.hasPrefix("base-") ? -baseLife : -300)
        let url = folder.appendingPathComponent(name)
        if let date = (try? fm.attributesOfItem(atPath: url.path))?[.modificationDate] as? Date, date < old {
            try? fm.removeItem(at: url)
        }
    }
}

var lastAlive = Date.distantPast
var lastSweep = Date.distantPast
while true {
    autoreleasepool {
        let now = Date()
        if now.timeIntervalSince(lastAlive) >= 2 {
            write(ISO8601DateFormatter().string(from: now) + "\nv2\n", "alive.txt")
            lastAlive = now
        }
        if now.timeIntervalSince(lastSweep) >= 60 {
            sweep()
            lastSweep = now
        }
        // 共有フォルダは Windows 側からの書き込みの知らせが届かないことがあるので、見に行く
        let names = (try? fm.contentsOfDirectory(atPath: folder.path)) ?? []
        for name in names.sorted() where name.hasSuffix(".req") {
            let url = folder.appendingPathComponent(name)
            let request = (try? String(contentsOf: url, encoding: .utf8)) ?? ""
            try? fm.removeItem(at: url)
            if name.hasSuffix(".list.req") {
                serveList(String(name.dropLast(".list.req".count)))
            } else if name.hasSuffix(".shot.req") {
                serveShot(String(name.dropLast(".shot.req".count)), request)
            } else if name.hasSuffix(".forget.req") {
                serveForget(String(name.dropLast(".forget.req".count)), request)
            } else if name.hasSuffix(".watch.req") {
                serveWatch(String(name.dropLast(".watch.req".count)), request)
            } else if name.hasSuffix(".stop.req") {
                serveStop(String(name.dropLast(".stop.req".count)), request)
            }
        }
        stepWatch()
    }
    Thread.sleep(forTimeInterval: watch != nil ? 0.05 : 0.2)
}
