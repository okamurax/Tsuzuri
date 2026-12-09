// Tsuzuri の「Claude が画面を見る・録画する」の Mac 側の受け口（2026-12-03。見張りは 2026-12-09。2026-12-10 から、見る・録画するだけ。SPEC 19章）。
//
// Tsuzuri は Parallels の Windows で動くので、Mac の画面（と Coherence で Mac の画面として出ている Windows の画面）を撮れない。
// これを Mac で常駐させ、Parallels の共有フォルダを通して頼みを受ける。ファイルだけでやり取りする（ネットワークは使わない）。
// マウスとキーボードの入力は送らない（2026-12-10。利用者の判断: Claude に操作させるのはやめる）。
//
//   受け口のフォルダ（引数1。無ければ ~/Library/Application Support/TsuzuriCapture）
//     alive.txt            受け口が動いている印。2 秒ごとに書き直す（Tsuzuri はその新しさで、動いているかを見る）。2 行目は版（「v4」= 許し（screen.allow）を見て、見張る）
//     screen.allow         Tsuzuri が書く、利用者の許し（下の「許し」）
//     <番号>.list.req      画面の一覧の頼み（中身は空）。→ <番号>.list.txt に1行1つ「番号\tアプリ\t題\t幅\t高さ」
//     <番号>.watch.req     見張りの頼み。中身は「番号\tアプリ\t題\t間隔(ミリ秒)\t長さ(秒)\tコマの上限\t小さな変化も拾うか(0/1)」の1行。長さ 0 は 1 枚撮るだけ。
//                          → <番号>.watch.txt（1 行目は撮る画面、2 行目は「幅\t高さ」）と、フォルダ watch-<番号>/
//                            frame-<N>.png        残したコマの全体（1 は初めの画面。あとは、最後に残したコマから変わったもの）
//                            frame-<N>.part.png   変わった所だけ（半分より広く変わった・大きさが変わったときは無い）
//                            frame-<N>.p<K>.png   変わった所が離れていくつかあるときは、固まりごとに分けた絵（part.png の代わり）
//                            log.txt              1 行 1 コマ「N\tミリ秒\tx\ty\t幅\t高さ\t全体の幅\t全体の高さ\tpart があるか(0/1)\t分けた固まり（x,y,幅,高さ;…）」
//                            state.txt            「running か done\tわけ\tミリ秒\t撮った回数\t残したコマの数」（撮るたびに書き直す）
//                          わけ: time（長さになった）・frames（コマの上限）・stopped（止められた）・gone（画面が無くなった・撮れなくなった）・replaced（次の見張りが始まった）
//                          見張りは一度に 1 つ。長さは 300 秒まで、間隔は 200 ミリ秒から（外れた値は寄せる）
//                          撮れなければ <番号>.error.txt にわけ（日本語の1行）
//     <番号>.stop.req      中身は見張りの番号。その見張りを止める。→ <番号>.stop.txt
//   結果は .tmp に書いてから名前を替える（書きかけを Tsuzuri が読まない）。5 分より古い結果・頼み・済んだ見張りは消す。
//
// 見張りは、利用者が許している画面（screen.allow の番号）だけ（Claude が始めるので、利用者が選んでいない画面を撮らない）。
// 撮るのは macOS の screencapture -l（ほかの画面の裏にあっても撮れる。Dock にしまった画面は撮れない）。
// 初めて撮るとき、システム設定の「画面収録」でこのアプリを許可する。
//
// 試験（tools/capture-check）: 環境変数 TSUZURI_CAPTURE_FAKE にフォルダを渡すと、本物の画面の代わりに、その中の screen.png を
// 「Fake — Screen」という 1 つの画面として撮る（見張るを、決まった絵で確かめるため。画面収録の許可も見ない）。
//
// 比べ方: 絵を 16 画素のマスに切り、マスの中に色の違う画素（どれかの色が 16 より大きく違う）があれば、そのマスは変わったとする。
// 変わったマスを囲む四角に 16 画素の余白を付けたものが「変わった所」。見張りでは、変わったマスが 3 つより少なければ変わっていないとする
// （カーソルの点滅など。頼みで小さな変化も拾える）。絵は長い辺を maxEdge に縮めてから比べる（置く絵も同じ大きさ）。
import AppKit
import CoreGraphics
import Foundation
import ImageIO
import QuartzCore

let fm = FileManager.default
let folder: URL = {
    if CommandLine.arguments.count > 1 { return URL(fileURLWithPath: (CommandLine.arguments[1] as NSString).expandingTildeInPath) }
    return fm.homeDirectoryForCurrentUser.appendingPathComponent("Library/Application Support/TsuzuriCapture")
}()
try? fm.createDirectory(at: folder, withIntermediateDirectories: true)
let maxEdge = 1568   // 長い辺がこれより大きければ縮める（AI に渡す大きさ。絵のトークンは画素の数で決まる。2026-12-09 に 1920 から。利用者の希望: トークンを無駄にしない。1568 は、モデルに渡るときにもう一度縮められない大きさ: 縮められると、Claude が絵の上で言う位置がずれる。Tsuzuri の指示の {max-edge} と合わせる）
let cell = 16        // 比べるマスの大きさ
let margin = 16      // 変わった所に付ける余白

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

/// 撮れる画面（ふつうの層で、小さすぎないもの。自分とメニューバーなどは除く）。前にあるものから。
func windows() -> [Window] {
    if fake != nil { return [Window(id: 1, owner: "Fake", title: "Screen", width: 800, height: 600, x: 100, y: 50, w: 800, h: 600)] }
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
        list.append(Window(id: w[kCGWindowNumber as String] as? Int ?? 0, owner: owner, title: title, width: width, height: height,
                           x: (bounds["X"] as? NSNumber)?.doubleValue ?? 0, y: (bounds["Y"] as? NSNumber)?.doubleValue ?? 0,
                           w: (bounds["Width"] as? NSNumber)?.doubleValue ?? 0, h: (bounds["Height"] as? NSNumber)?.doubleValue ?? 0, onscreen: onscreen))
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

// 変わった所を分けて渡すときの、まとめる・まとめないの境（マスの数）。数の上限は無い（利用者の考え。2026-12-09: いくつあっても、場所と画像を別々に渡す）。
// ただし、画像を 1 枚増やすと、答えの行（場所とファイルの名前）と読む手間で 140 トークンほどかかる。2 つをまとめて増える広さがそれより小さければ（400 マス = 約 10 万画素 = 約 137 トークン）、まとめたほうが軽い。
let joinGain = 400

/// 2 枚を比べて、変わった所を、固まりごとの四角（余白つき）で返す（2026-12-09。利用者の考え: 離れた所が変わったとき、全部を囲む大きな四角 1 枚より、
/// 小さく分けて渡すほうが、画素（トークン）が減り、関係のない所が入らない）。同じ大きさのものだけ。変わっていなければ空。
/// マスは 16 画素。2 マスより離れていない変わったマスは、同じ固まり。四角どうしが重なる・触れるものと、まとめて増える広さが joinGain より小さい組は、まとめる（数の上限は無い）。
func changedPieces(_ before: Frame, _ after: Frame) -> [Area] {
    let width = after.width, height = after.height
    if before.width != width || before.height != height { return [Area(x: 0, y: 0, width: width, height: height)] }
    if before.pixels == after.pixels { return [] }
    let columns = (width + cell - 1) / cell, rows = (height + cell - 1) / cell
    var grid = [Bool](repeating: false, count: columns * rows)
    var any = false
    before.pixels.withUnsafeBufferPointer { a in
        after.pixels.withUnsafeBufferPointer { b in
            for row in 0..<rows {
                let y0 = row * cell, y1 = min(height, y0 + cell)
                for column in 0..<columns {
                    let x0 = column * cell, x1 = min(width, x0 + cell)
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
                    if differs { grid[row * columns + column] = true; any = true }
                }
            }
        }
    }
    if !any { return [] }
    // 固まりに分ける（マスの四角: 左・上・右・下）
    var boxes: [(l: Int, t: Int, r: Int, b: Int)] = []
    var done = [Bool](repeating: false, count: grid.count)
    for start in 0..<grid.count where grid[start] && !done[start] {
        var box = (l: start % columns, t: start / columns, r: start % columns, b: start / columns)
        var stack = [start]
        done[start] = true
        while let at = stack.popLast() {
            let c = at % columns, r = at / columns
            box = (min(box.l, c), min(box.t, r), max(box.r, c), max(box.b, r))
            for dr in -2...2 {
                for dc in -2...2 {
                    let nc = c + dc, nr = r + dr
                    if nc < 0 || nr < 0 || nc >= columns || nr >= rows { continue }
                    let next = nr * columns + nc
                    if grid[next] && !done[next] { done[next] = true; stack.append(next) }
                }
            }
        }
        boxes.append(box)
    }
    // 固まりが多すぎる（文字の多い画面が細かく変わった）ときは、まとめる手間をかけずに全体にする
    if boxes.count > 300 { return [Area(x: 0, y: 0, width: width, height: height)] }
    func area(_ box: (l: Int, t: Int, r: Int, b: Int)) -> Int { return (box.r - box.l + 1) * (box.b - box.t + 1) }
    func join(_ a: (l: Int, t: Int, r: Int, b: Int), _ b: (l: Int, t: Int, r: Int, b: Int)) -> (l: Int, t: Int, r: Int, b: Int) { return (min(a.l, b.l), min(a.t, b.t), max(a.r, b.r), max(a.b, b.b)) }
    // 余白（1 マス）を付けると重なる・触れるものは、まとめる。そのあと、まとめたほうが軽い組（増える広さが小さい組）を、小さいものからまとめる
    while boxes.count > 1 {
        var best = (i: -1, j: -1, cost: Int.max)
        for i in 0..<boxes.count {
            for j in (i + 1)..<boxes.count {
                let a = boxes[i], b = boxes[j]
                let touches = a.l - 2 <= b.r && b.l - 2 <= a.r && a.t - 2 <= b.b && b.t - 2 <= a.b
                let cost = touches ? -1 : area(join(a, b)) - area(a) - area(b)
                if cost < best.cost { best = (i, j, cost) }
            }
        }
        if best.cost >= joinGain { break }
        let joined = join(boxes[best.i], boxes[best.j])
        boxes.remove(at: best.j)
        boxes[best.i] = joined
    }
    return boxes.sorted { ($0.t, $0.l) < ($1.t, $1.l) }.map { box in
        let x = max(0, box.l * cell - margin), y = max(0, box.t * cell - margin)
        let x2 = min(width, (box.r + 1) * cell + margin), y2 = min(height, (box.b + 1) * cell + margin)
        return Area(x: x, y: y, width: x2 - x, height: y2 - y)
    }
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

/// 頼まれた画面を探す（番号 → 同じアプリで同じ題）。
func find(_ parts: [String]) -> Window? {
    let wantedId = Int(parts.first ?? "") ?? 0
    let wantedOwner = parts.count > 1 ? parts[1] : ""
    let wantedTitle = parts.count > 2 ? clean(parts[2]) : ""
    let list = windows()
    return list.first { $0.id == wantedId }
        ?? list.first { $0.owner == wantedOwner && $0.title == wantedTitle }
}

/// 「画面収録」の許可が無ければ、わけを書いて終わる（許可はプロセスが起動したときのものが残り、許可したあとも起動し直すまで効かない。終われば launchd（KeepAlive）が起動し直す。2026-12-03）。
func needAccess(_ token: String) {
    if fake != nil || CGPreflightScreenCaptureAccess() { return }
    _ = CGRequestScreenCaptureAccess()
    write("Mac の「画面収録」の許可が無い（撮っていない）。Mac の システム設定 → プライバシーとセキュリティ → 画面収録 で TsuzuriCapture を許可して、10 秒ほどおいてから、もう一度頼む\n", token + ".error.txt")
    exit(0)
}

func serveList(_ token: String) {
    if fake == nil && !CGPreflightScreenCaptureAccess() {
        _ = CGRequestScreenCaptureAccess()
    }
    let lines = windows().map { "\($0.id)\t\($0.owner)\t\($0.title)\t\($0.width)\t\($0.height)" }
    write(lines.joined(separator: "\n") + "\n", token + ".list.txt")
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
    var unallowed: Date? = nil   // 許しが見えなくなった時刻（Tsuzuri の書き直しの一瞬は無いことがあるので、少し続いてから止める）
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

    func shoot() -> Frame? {
        return capture(window.id, directory.appendingPathComponent("shot.tmp"))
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
    guard let window = find(parts) else {
        write("「" + wantedOwner + "」の画面が見つからない（閉じた・アプリを終えた・題が変わった）。撮っていない\n", token + ".error.txt")
        return
    }
    // 許しのファイルを読み直してから見る（選んだ直後・止めた直後に、古い許しで撮らないように）。許されているのは、番号の同じ画面だけ
    // （アプリを起動し直して番号が替わった、同じ題の別の画面は撮らない。利用者に選び直してもらう）
    guard let allowed = allowedWindow(), allowed == window.id else {
        write("Tsuzuri が今、この画面を見ることを許していない（受け口の側の確かめ。利用者が「停止」を押した・ほかの画面を選び直した・その画面のアプリを起動し直した・Tsuzuri が止まっている・選んだばかりでまだ届いていない）。撮っていない。許されているはずなら、数秒おいて 1 度だけ頼み直す。2 度断られたら、利用者に「画面」の行の「ウィンドウを選ぶ」で選び直してもらう（ブラウザの「AI に任せる」で付いた対象なら、ブラウザの「停止」→「AI に任せる」）\n", token + ".error.txt")
        return
    }
    endWatch("replaced")
    let directory = folder.appendingPathComponent("watch-" + token)
    try? fm.createDirectory(at: directory, withIntermediateDirectories: true)
    let shot = directory.appendingPathComponent("shot.tmp")
    guard let first = capture(window.id, shot), saveFrame(first, nil, directory.appendingPathComponent("frame-1.png")) else {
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
    // 見張りの途中でも、許しが切れた（利用者が「停止」を押した・ほかの画面を選び直した・Tsuzuri が止まった）なら、受け口の側でも止める
    if allowAlive() == w.window.id {
        w.unallowed = nil
    } else if let since = w.unallowed {
        if now.timeIntervalSince(since) >= 2 {
            endWatch("disallowed")
            return
        }
    } else {
        w.unallowed = now
    }
    let over = now.timeIntervalSince(w.started) >= w.seconds
    if let frame = w.shoot() {
        w.misses = 0
        w.samples += 1
        if let area = changed(w.last, frame, w.minCells) {
            w.frames += 1
            let resized = frame.width != w.last.width || frame.height != w.last.height
            // 変わった所は、固まりごとに分けて置く（離れた所が変わっても、囲む大きな四角 1 枚にしない）。
            // 分けた絵は frame-N.p1.png・p2…。記録の行の 10 個目に「x,y,幅,高さ;…」。1 つだけなら、今までどおり frame-N.part.png
            let pieces = resized ? [] : changedPieces(w.last, frame)
            let part = !resized && !pieces.isEmpty && pieces.reduce(0, { $0 + $1.width * $1.height }) * 2 <= frame.width * frame.height
            saveFrame(frame, nil, w.directory.appendingPathComponent("frame-\(w.frames).png"))
            var listed = ""
            if part && pieces.count > 1 {
                for (index, piece) in pieces.enumerated() { saveFrame(frame, piece, w.directory.appendingPathComponent("frame-\(w.frames).p\(index + 1).png")) }
                listed = pieces.map { "\($0.x),\($0.y),\($0.width),\($0.height)" }.joined(separator: ";")
            } else if part {
                saveFrame(frame, pieces[0], w.directory.appendingPathComponent("frame-\(w.frames).part.png"))
            }
            let box = part && pieces.count == 1 ? pieces[0] : area
            w.log += "\(w.frames)\t\(w.elapsed)\t\(box.x)\t\(box.y)\t\(box.width)\t\(box.height)\t\(frame.width)\t\(frame.height)\t\(part ? 1 : 0)\t\(listed)\n"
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


// ---------------------------------------------------------------
// 許し（2026-12-09。2026-12-10 から、見る・録画するだけ。利用者の判断: Claude にマウスとキーボードを操作させるのはやめる）
//
//   screen.allow   Tsuzuri が利用者の許しを受けている間、数秒ごとに書き直す（1 行「選んだ画面の番号\t数\t許しの印」）。止めたら消す。
//                  中身が変わるのを 15 秒より長く見ていなければ、許されていない（Tsuzuri が落ちた・止めたあとに、残った頼みで撮らない。時計の違いに頼らない）。
//                  見張り（1 枚撮るだけも）は、許されている画面（番号が同じもの）だけ。
// ---------------------------------------------------------------

let allowLife: TimeInterval = 15    // screen.allow の中身が変わるのを、これより長く見ていなければ、許されていない

/// screen.allow の今の中身と、それが変わるのを最後に見た時刻（時計の違いに頼らないよう、ファイルの日時は見ない）。
var allowText: String? = nil
var allowChanged = Date.distantPast
let allowFile = folder.appendingPathComponent("screen.allow")
var allowLast: String? = nil          // 最後に読めた、空でない中身（Tsuzuri は書くたびに数を替えるので、同じ中身は「変わっていない」）

func pollAllow() {
    let text = (try? String(contentsOf: allowFile, encoding: .utf8)) ?? ""
    let first = allowText == nil
    allowText = text
    if !text.isEmpty {
        // 起動して最初に読んだ中身は、前から残っていたものかもしれないので、数えない
        if !first && text != allowLast { allowChanged = Date() }
        allowLast = text
    }
}

/// 許しが今生きていれば、選んだ画面の番号（待たない。主なループと枠から）。
func allowAlive() -> Int? {
    guard let text = allowText, !text.isEmpty, Date().timeIntervalSince(allowChanged) < allowLife else { return nil }
    return Int((text.components(separatedBy: "\n").first ?? "").components(separatedBy: "\t").first?.trimmingCharacters(in: .whitespacesAndNewlines) ?? "")
}

/// 読み直してから、許しが生きていれば選んだ画面の番号（Tsuzuri の書き直しの一瞬は無いことがあるので、無ければ少し置いて見直す）。
func allowedWindow() -> Int? {
    pollAllow()
    if (allowText ?? "").isEmpty {
        Thread.sleep(forTimeInterval: 0.2)
        pollAllow()
    }
    return allowAlive()
}

// ---------------------------------------------------------------
// 枠（2026-12-09。利用者の希望: Claude が見られる間、「今ここが対象」と分かる線を出しておく）
//
//   利用者が「ウィンドウを選ぶ」で選んでから「停止」を押すまで（許しが生きている間）、選んだウィンドウの今の場所の周りに赤い枠
//   （動けば、ついていく。裏に隠れていても、一番上に出す）。名札は付けない（利用者の指示）。
//   枠は、細い窓 4 本（上・下・左・右）。対象のすぐ外側に置く。外側がディスプレイの外になる辺（画面の端いっぱいのウィンドウ）だけ、内側に置く。マウスは素通し。画面を撮る仕組みには写さないよう頼む（sharingType。新しい macOS では写ることがある）。
//   この受け口は、窓の出来事を回すループを持たない（ファイルを見に行くループだけ）ので、置いたあと、その場で描かせる。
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

let targetOutline = Outline(NSColor.systemRed)
var outlineLooked = Date.distantPast

/// 枠を、今の様子に合わせる（主なループから、回るたびに）。
func syncOutlines() {
    if fake != nil { return }
    guard let id = allowAlive() else { targetOutline.hide(); return }
    // 今の場所（動けば、ついていく。しまった・ほかの操作スペースへ行った間は消す）
    let now = Date()
    if now.timeIntervalSince(outlineLooked) < 0.1 { return }
    outlineLooked = now
    if let at = windows().first(where: { $0.id == id }), at.onscreen {
        targetOutline.show(CGRect(x: at.x, y: at.y, width: at.w, height: at.h).integral)
    } else {
        targetOutline.hide()
    }
}

func sweep() {
    guard let names = try? fm.contentsOfDirectory(atPath: folder.path) else { return }
    for name in names where name != "alive.txt" && name != "screen.allow" {
        if let w = watch, name == "watch-" + w.token { continue }
        let old = Date().addingTimeInterval(-300)
        let url = folder.appendingPathComponent(name)
        if let date = (try? fm.attributesOfItem(atPath: url.path))?[.modificationDate] as? Date, date < old {
            try? fm.removeItem(at: url)
        }
    }
}

var lastAlive = Date.distantPast
var lastSweep = Date.distantPast
// 枠の窓を出せるようにする（Dock にもメニューバーにも出ない。前にも出ない）
if fake == nil { NSApplication.shared.setActivationPolicy(.accessory) }
while true {
    autoreleasepool {
        let now = Date()
        if now.timeIntervalSince(lastAlive) >= 2 {
            // 3 行目は、Mac の許可の今の様子（許可したのに断られるとき、受け口の側からどう見えているかを確かめるため。Tsuzuri は読まない）
            let granted = fake != nil ? "" : "screen=\(CGPreflightScreenCaptureAccess() ? 1 : 0)\n"
            write(ISO8601DateFormatter().string(from: now) + "\nv4\n" + granted, "alive.txt")
            lastAlive = now
        }
        pollAllow()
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
            } else if name.hasSuffix(".watch.req") {
                serveWatch(String(name.dropLast(".watch.req".count)), request)
            } else if name.hasSuffix(".stop.req") {
                serveStop(String(name.dropLast(".stop.req".count)), request)
            }
        }
        stepWatch()
        syncOutlines()
    }
    Thread.sleep(forTimeInterval: watch != nil ? 0.05 : 0.2)
}
