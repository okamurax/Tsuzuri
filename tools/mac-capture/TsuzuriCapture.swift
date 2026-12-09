// Tsuzuri の「画面を渡す」「画面の見張り」の Mac 側の受け口（2026-12-03。見張りと比べるのは 2026-12-09。SPEC 19章）。
//
// Tsuzuri は Parallels の Windows で動くので、Mac の画面（と Coherence で Mac の画面として出ている Windows の画面）を撮れない。
// これを Mac で常駐させ、Parallels の共有フォルダを通して頼みを受ける。ファイルだけでやり取りする（ネットワークは使わない）。
//
//   受け口のフォルダ（引数1。無ければ ~/Library/Application Support/TsuzuriCapture）
//     alive.txt            受け口が動いている印。2 秒ごとに書き直す（Tsuzuri はその新しさで、動いているかを見る）。2 行目は版（「v2」= 比べる・見張るができる。「v3」= 操作もできる）
//     <番号>.act.req       操作の頼み（下の「操作」）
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
let baseLife: TimeInterval = 1800   // 「前の絵」と比べるのは、ここまで（会話のほうが先へ進んでいる）

struct Window {
    let id: Int
    let owner: String
    let title: String
    let width: Int
    let height: Int
    /// 持ち主のプロセスと、画面の上での場所と大きさ（左上から。点。操作で使う）
    var pid: Int32 = 0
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
    if fake != nil { return [Window(id: 1, owner: "Fake", title: "Screen", width: 800, height: 600, pid: 0, x: 100, y: 50, w: 800, h: 600)] }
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
        list.append(Window(id: w[kCGWindowNumber as String] as? Int ?? 0, owner: owner, title: title, width: width, height: height, pid: pid,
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
    write("Mac の「画面収録」の許可が無い（撮っていない・何も操作していない）。Mac の システム設定 → プライバシーとセキュリティ → 画面収録 で TsuzuriCapture を許可して、10 秒ほどおいてから、もう一度（「キャプチャ画像を添付」を押し直す・頼み直す）\n", token + ".error.txt")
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
        write("「" + wantedOwner + "」の画面が見つからない（閉じた・アプリを終えた）。「ウィンドウを選ぶ」で選び直す\n", token + ".error.txt")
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
    /// 範囲で選んだ許しなら、撮る範囲（無ければ、ウィンドウそのものを撮る）。
    var rect: CGRect? = nil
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

    func shoot() -> Frame? {
        let tmp = directory.appendingPathComponent("shot.tmp")
        if let rect = rect { return captureRegion(rect, tmp) }
        return capture(window.id, tmp)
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
        write("「" + wantedOwner + "」の画面が見つからない（閉じた・アプリを終えた・題が変わった）。「ウィンドウを選ぶ」で選び直す\n", token + ".error.txt")
        return
    }
    endWatch("replaced")
    let directory = folder.appendingPathComponent("watch-" + token)
    try? fm.createDirectory(at: directory, withIntermediateDirectories: true)
    // 範囲で選んだ許しが生きていて、その画面のものなら、範囲を撮る（そこに今見えているもの）
    // 許しのファイルを読み直してから見る（選んだ直後に、まだ読んでいない許しでウィンドウだけを撮らないように。2026-12-09 の見直し）
    let allowed = allowedWindow()
    // 許しが届いていない（知らせが途切れた・受け口が起動し直した直後）なら、範囲かウィンドウか分からないので撮らない（黙ってウィンドウだけを撮らないように。2026-12-09 の見直し）
    guard allowed != nil else {
        try? fm.removeItem(at: directory)
        write("Tsuzuri が今、この画面の録画を許していない（受け口の側の確かめ。利用者が「停止」を押した・Tsuzuri が止まっている・選んだばかりでまだ届いていない）。撮っていない。許されているはずなら、数秒おいて 1 度だけ頼み直す\n", token + ".error.txt")
        return
    }
    syncTarget()
    var rect: CGRect? = nil
    if allowed == window.id, allowRanged() {
        guard let fixed = region, fixed.id == window.id else {
            write("範囲が決まっていない（利用者が「ウィンドウ範囲を選ぶ」で選んだとき、その画面が見える所に無かった・小さすぎた）。撮っていない。利用者に、その画面を見える所に出してから、「ウィンドウ範囲を選ぶ」で選び直してもらう\n", token + ".error.txt")
            return
        }
        rect = fixed.rect
    }
    let shot = directory.appendingPathComponent("shot.tmp")
    guard let first = rect != nil ? captureRegion(rect!, shot) : capture(window.id, shot), saveFrame(first, nil, directory.appendingPathComponent("frame-1.png")) else {
        try? fm.removeItem(at: directory)
        write("「" + window.owner + "」の画面を撮れなかった（Dock にしまっている・画面収録の許可が無いなど）\n", token + ".error.txt")
        return
    }
    let w = Watch(token: token, window: window, interval: Double(interval) / 1000, seconds: Double(seconds), maxFrames: maxFrames, minCells: small ? 1 : 3, directory: directory, first: first)
    w.rect = rect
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
    // 範囲を撮る見張りは、選んだ画面を閉じても撮れてしまう（そこに見えている別のものが写る）。画面が無くなったら、撮れなかったのと同じに数える
    let alive = w.rect == nil || fake != nil || windows().contains(where: { $0.id == w.window.id })
    if alive, let frame = w.shoot() {
        w.misses = 0
        w.samples += 1
        if let area = changed(w.last, frame, w.minCells) {
            w.frames += 1
            let resized = frame.width != w.last.width || frame.height != w.last.height
            // 変わった所は、固まりごとに分けて置く（操作の答えと同じ。離れた所が変わっても、囲む大きな四角 1 枚にしない）。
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
// 操作（2026-12-09。利用者の考え: Claude が画面を自分で見て、マウスとキーボードで操作する。ブラウザに限らず、どのソフトの画面でも）
//
//   <番号>.act.req   1 行目「番号\tアプリ\t題\t待つ時間(ミリ秒)\t全体の幅\t全体の高さ\twhole」、2 行目が操作:
//                      look                                見るだけ（操作しない。全体を置く）
//                      click\tx\ty\tleft か right\t回数(1〜3)\t修飾キー
//                      move\tx\ty
//                      drag\tx\ty\tx2\ty2
//                      scroll\tx\ty\t横(行)\t縦(行。正は下へ)
//                      type\t文字の Base64
//                      key\tキーの名前\t修飾キー（cmd・shift・alt・ctrl を + でつなぐ。無ければ空）
//                    x・y は、渡した絵（全体。長い辺を maxEdge に縮めたもの）の左上からの画素。全体の幅・高さは、Claude が見た絵の大きさ
//                    （今の画面の絵と大きさが違えば、位置がずれるので断る）。
//                    x・y の「全体」は、操作する範囲（下）を撮った絵。
//                    → <番号>.act.txt（1 行目は画面、2 行目は「形」= その会話に最後に渡した絵と比べた whole・same・part・parts（固まりごとに分けた絵 <番号>.png・<番号>.2.png…）。3 行目は stale）と <番号>.png
//                    断るときは <番号>.error.txt
//                    1 行目の 8 つ目は会話の印（その会話に最後に渡した絵を覚えておき、次の答えはそれと比べる）。
//                    押す所の辺りが、その会話に最後に渡した絵から変わっていたら、押さずに今の全体を置く（3 行目に stale）。
//   act.allow        Tsuzuri が「操作許可」の間、数秒ごとに書き直す（1 行目「選んだ画面の番号\t数\t許しの印」、2 行目からは Tsuzuri の今出ている窓の題）。外したら消す。
//                    中身が変わるのを 15 秒より長く見ていなければ、操作も、見るだけもしない（Tsuzuri が落ちた・止めたあとに、残った頼みを実行しない）
//   歯止め（Tsuzuri の側の許可・回数とは別に、ここでも見る）:
//     ・操作するのは「範囲」（利用者の指示。2026-12-09: 見張りはウィンドウの単位、操作は画面の単位）: 許しごとに、初めての頼みで、act.allow に書かれた番号の画面
//       （題が同じ別の画面を代わりにしない）を前に出し、場所が落ち着いたら、そのときの四角を範囲に決める。そのあとは動かさず、範囲に今見えているものを撮り、押す。
//       （上は、act.allow の 4 つ目が range の許し。利用者が「ウィンドウ範囲を選ぶ」で選んだ瞬間 = 許しの印が替わったときに、前に出さずに決める。
//        4 つ目が window の許しは、選んだウィンドウそのもの: 撮るのはそのウィンドウだけ（-l）、押す前に前に出し、押す所の一番上がそのウィンドウでなければ押さない）
//       範囲は、許しの印が変わる・act.allow が途絶える・この受け口が動き直す、で決め直す。許しの印が替わると、会話に渡した絵も捨てる（見直すまで操作しない）
//     ・押す所にあるもの（ふつうの層の一番上の画面と、アクセシビリティの当たりの判定）が、Tsuzuri 自身かもしれない画面・設定・VM の全体・Dock・通知・
//       Mac が許可やパスワードを尋ねる画面などなら押さない。何があるか確かめられないときも押さない。ディスプレイの外の点は押さない
//     ・キーと文字は、一番前の画面が、この受け口が最後に押した（か、範囲を決めるときに前に出した）画面で、範囲に掛かっていて、キーボードを持つアプリが操作させないものでないときだけ。
//       長い文字は、かたまりごとに確かめ直し、外れたら途中で止める
//     ・利用者がマウスやキーボードを触っている間（最後の入力から 0.7 秒）と、ボタンや修飾キーを押している間は操作しない（手が止まるのを 4 秒まで待ち、それでも触っていれば断る）
//     ・画面をロックしている間は操作しない
//     ・ほかのアプリへ切り替える・終える・ログアウトする・メニューバーや Dock へ移るキーは押さない
//   操作には、システム設定の「アクセシビリティ」でこのアプリを許可する。
// ---------------------------------------------------------------

let quietTime: TimeInterval = 0.7   // 利用者の最後の入力から、これだけたつまで操作しない
let busyWait: TimeInterval = 4      // 利用者の手が止まるのを、ここまで待つ（それでも触っていれば断る）
let allowLife: TimeInterval = 15    // act.allow の中身が変わるのを、これより長く見ていなければ、許されていない
let staleMargin = 48                // 押す所からこの画素の内が、最後に渡した絵から変わっていたら押さない

/// その会話に最後に渡した画面（会話の印 → 画面の番号と絵）。次の答えはこれと比べる（Claude が見ていない変化を、見たことにしない）。
var seen: [String: (id: Int, frame: Frame)] = [:]

/// act.allow の今の中身と、それが変わるのを最後に見た時刻（時計の違いに頼らないよう、ファイルの日時は見ない）。
var allowText: String? = nil
var allowChanged = Date.distantPast
let allowFile = folder.appendingPathComponent("act.allow")

var allowLast: String? = nil          // 最後に読めた、空でない中身（Tsuzuri は書くたびに数を替えるので、同じ中身は「変わっていない」）
var allowEmptySince: Date? = nil

func pollAllow() {
    let text = (try? String(contentsOf: allowFile, encoding: .utf8)) ?? ""
    let first = allowText == nil
    allowText = text
    let now = Date()
    if text.isEmpty {
        // 書き直しの一瞬は無いことがある。続けて無ければ、許しが外れた: 覚えていた絵も捨てる
        if let since = allowEmptySince { if now.timeIntervalSince(since) > 2 { seen.removeAll(); region = nil } } else { allowEmptySince = now }
    } else {
        allowEmptySince = nil
        // 起動して最初に読んだ中身は、前から残っていたものかもしれないので、数えない
        if !first && text != allowLast { allowChanged = now }
        allowLast = text
    }
    if !seen.isEmpty && now.timeIntervalSince(allowChanged) > allowLife { seen.removeAll() }
    if region != nil && now.timeIntervalSince(allowChanged) > allowLife { region = nil }
}

/// act.allow が今あるか（Tsuzuri の書き直しの一瞬は無いことがあるので、無ければ少し置いて見直す）。
func allowStill() -> Bool {
    if fm.fileExists(atPath: allowFile.path) { return true }
    Thread.sleep(forTimeInterval: 0.2)
    return fm.fileExists(atPath: allowFile.path)
}

/// act.allow の 2 行目からは、Tsuzuri の今出ている窓の題（操作させない）。
func ownTitles() -> [String] {
    return (allowText ?? "").components(separatedBy: "\n").dropFirst().map { clean($0).lowercased() }.filter { !$0.isEmpty }
}

/// act.allow の 1 行目の 3 つ目: 許しの印（利用者が許すたびに替わる。操作する範囲は、許しごとに決め直す）。
func allowGrant() -> String {
    let head = ((allowText ?? "").components(separatedBy: "\n").first ?? "").components(separatedBy: "\t")
    return head.count > 2 ? head[2].trimmingCharacters(in: .whitespacesAndNewlines) : ""
}

/// Tsuzuri が今、操作を許している画面の番号（許していなければ nil）。
/// 対象の持ち方（act.allow の 1 行目の 4 つ目。利用者が押したボタンで決まる）: range は、選んだときにその画面があった、画面の上の範囲。
/// それ以外（window）は、選んだウィンドウそのもの（動いても・裏に隠れても、そのウィンドウ）。
func allowRanged() -> Bool {
    let head = ((allowText ?? "").components(separatedBy: "\n").first ?? "").components(separatedBy: "\t")
    return head.count > 3 && head[3].trimmingCharacters(in: .whitespacesAndNewlines) == "range"
}

/// 許しが今生きていれば、選んだ画面の番号（待たない。主なループと枠から）。
func allowAlive() -> Int? {
    guard let text = allowText, !text.isEmpty, Date().timeIntervalSince(allowChanged) < allowLife else { return nil }
    return Int((text.components(separatedBy: "\n").first ?? "").components(separatedBy: "\t").first?.trimmingCharacters(in: .whitespacesAndNewlines) ?? "")
}

func allowedWindow() -> Int? {
    pollAllow()
    if (allowText ?? "").isEmpty {
        Thread.sleep(forTimeInterval: 0.2)
        pollAllow()
    }
    guard let text = allowText, !text.isEmpty, Date().timeIntervalSince(allowChanged) < allowLife else { return nil }
    return Int((text.components(separatedBy: "\n").first ?? "").components(separatedBy: "\t").first?.trimmingCharacters(in: .whitespacesAndNewlines) ?? "")
}

/// 押す所（絵の画素）から staleMargin の内で、2 枚の間で変わったマスの数。
func changedNear(_ before: Frame, _ after: Frame, _ px: Int, _ py: Int) -> Int {
    let width = after.width, height = after.height
    if before.width != width || before.height != height { return Int.max }
    let c0 = max(0, (px - staleMargin) / cell), c1 = min((width - 1) / cell, (px + staleMargin) / cell)
    let r0 = max(0, (py - staleMargin) / cell), r1 = min((height - 1) / cell, (py + staleMargin) / cell)
    if c0 > c1 || r0 > r1 { return 0 }
    var count = 0
    before.pixels.withUnsafeBufferPointer { a in
        after.pixels.withUnsafeBufferPointer { b in
            for row in r0...r1 {
                for column in c0...c1 {
                    let x0 = column * cell, x1 = min(width, x0 + cell)
                    var differs = false
                    var y = row * cell
                    let y1 = min(height, y + cell)
                    while y < y1 && !differs {
                        var i = (y * width + x0) * 4
                        let end = (y * width + x1) * 4
                        while i < end {
                            if abs(Int(a[i]) - Int(b[i])) > 16 { differs = true; break }
                            i += 1
                        }
                        y += 1
                    }
                    if differs { count += 1 }
                }
            }
        }
    }
    return count
}

/// 操作させないもの（Tsuzuri 自身・設定・この受け口・VM やほかの機器の画面の全体。Tsuzuri の側の ScreenAct.Forbidden と同じ見方）。アプリの名前と題で見る。
func forbiddenName(_ ownerName: String, _ titleText: String) -> String? {
    let owner = ownerName.lowercased()
    let title = clean(titleText).lowercased()
    if (owner + " " + title).contains("tsuzuri") { return "アプリの名前か題に「Tsuzuri」を含む画面は、操作できない（Tsuzuri 自身の画面かもしれない）" }
    if !title.isEmpty && ownTitles().contains(title) { return "Tsuzuri の今出ているウィンドウと同じ題の画面は、操作できない（Tsuzuri 自身の画面かもしれない）" }
    for name in ["システム設定", "システム環境設定", "system settings", "system preferences", "設定", "settings"] where owner == name {
        return "Mac・Windows の設定の画面は、操作できない"
    }
    for name in ["parallels desktop", "画面共有", "screen sharing"] where owner == name {
        return "VM やほかの機器の画面の全体を写す画面は、操作できない（その中に Tsuzuri 自身が写りうる）"
    }
    return nil
}

func forbiddenWindow(_ window: Window) -> String? {
    return forbiddenName(window.owner, window.title)
}

/// 操作する範囲（2026-12-09。利用者の考え: 見張りはウィンドウの単位だが、操作は画面の単位。操作でウィンドウが動く・後ろに隠れる・
/// メニューやダイアログが出る、があるので、初めに操作を頼んだときにそのウィンドウがあった、画面の上の範囲を撮って操作する。人が見るのと同じものを見る）。
/// 許し（grant）ごとに、初めの頼みで決めて、そのあとは動かさない。
struct Region {
    let grant: String
    let id: Int
    let rect: CGRect
}
var region: Region? = nil

/// この許しで、選んだ画面を前に出したか（許しの印）。最初の頼みのときに 1 度だけ前に出す。
var raisedGrant = ""
var seenGrant = ""

/// 範囲で選んだ許しなら、範囲を決める（利用者が「ウィンドウ範囲を選ぶ」で選んだとき = 許しの印が替わったとき。主なループから回るたびと、頼みの初めに）。
/// 範囲は、そのとき選んだ画面があった、画面の上の四角。あとは動かさない。その画面が見える所に無ければ、決めない（見える所に出たら決める）。
func syncTarget() {
    guard let id = allowAlive() else { return }
    let grant = allowGrant()
    // 利用者が選び直した（許しの印が替わった）: 前の許しで会話に渡した絵は、もう「見た」に数えない
    if grant != seenGrant {
        seenGrant = grant
        seen.removeAll()
    }
    if !allowRanged() { region = nil; return }
    if let fixed = region, fixed.grant == grant, fixed.id == id { return }
    region = nil
    guard let window = windows().first(where: { $0.id == id }), window.onscreen else { return }
    var rect = CGRect(x: window.x, y: window.y, width: window.w, height: window.h)
    if fake == nil {
        // ディスプレイからはみ出した所は、範囲に入れない（外の点へ送ると、端に寄せられて別のものを押す）
        var count: UInt32 = 0
        var displays = [CGDirectDisplayID](repeating: 0, count: 8)
        CGGetDisplaysWithPoint(CGPoint(x: rect.midX, y: rect.midY), 8, &displays, &count)
        if count == 0 { return }
        rect = rect.intersection(CGDisplayBounds(displays[0])).integral
    }
    if rect.width < 120 || rect.height < 80 { return }
    region = Region(grant: grant, id: id, rect: rect)
    keyFront = id
    seen.removeAll()
}

/// 画面の上の範囲を撮る（そこに今見えているもの全部。メニュー・ダイアログ・重なったほかの画面も）。
func captureRegion(_ rect: CGRect, _ tmp: URL) -> Frame? {
    if let fake = fake { return loadFrame(fake.appendingPathComponent("screen.png")) }
    try? fm.removeItem(at: tmp)
    let area = "\(Int(rect.minX.rounded())),\(Int(rect.minY.rounded())),\(Int(rect.width.rounded())),\(Int(rect.height.rounded()))"
    let status = run("/usr/sbin/screencapture", ["-x", "-t", "png", "-R", area, tmp.path])
    defer { try? fm.removeItem(at: tmp) }
    let size = (try? fm.attributesOfItem(atPath: tmp.path)[.size] as? NSNumber)?.intValue ?? 0
    if status != 0 || size == 0 { return nil }
    return loadFrame(tmp)
}

/// その点にある、ふつうの層の一番上の画面（アプリの名前と題）。
func normalWindowAt(_ point: CGPoint) -> (owner: String, title: String, id: Int)? {
    guard let info = CGWindowListCopyWindowInfo([.optionOnScreenOnly, .excludeDesktopElements], kCGNullWindowID) as? [[String: Any]] else { return nil }
    for w in info {
        guard (w[kCGWindowLayer as String] as? Int ?? -1) == 0 else { continue }
        let alpha = (w[kCGWindowAlpha as String] as? NSNumber)?.doubleValue ?? 1
        if alpha <= 0 { continue }
        guard let bounds = w[kCGWindowBounds as String] as? [String: Any] else { continue }
        let rect = CGRect(x: (bounds["X"] as? NSNumber)?.doubleValue ?? 0, y: (bounds["Y"] as? NSNumber)?.doubleValue ?? 0,
                          width: (bounds["Width"] as? NSNumber)?.doubleValue ?? 0, height: (bounds["Height"] as? NSNumber)?.doubleValue ?? 0)
        if rect.contains(point) { return (clean(w[kCGWindowOwnerName as String] as? String ?? ""), clean(w[kCGWindowName as String] as? String ?? ""), w[kCGWindowNumber as String] as? Int ?? 0) }
    }
    return nil
}

/// その点を押すと、操作させないものに届くか（届くなら、わけ）。画面の一覧（ふつうの層の一番上）と、アクセシビリティの当たりの判定の両方で見る
/// （メニューや通知は、ふつうの層でないので一覧では見分けにくい。通知センターや Dock は、透明な膜を常に張っている）。
/// そのプロセスが、操作させないシステムのもの（設定・Dock・通知・許可やパスワードを尋ねるダイアログなど）なら、わけ。
func forbiddenProcess(_ pid: pid_t) -> String? {
    if pid == ProcessInfo.processInfo.processIdentifier { return "この受け口の画面は、操作できない" }
    let bundle = (NSRunningApplication(processIdentifier: pid)?.bundleIdentifier ?? "").lowercased()
    if bundle == "com.apple.systempreferences" { return "Mac の設定の画面は、操作できない" }
    for (id, what) in [("com.apple.dock", "Dock"), ("com.apple.notificationcenterui", "通知"), ("com.apple.controlcenter", "メニューバーのコントロールセンター"), ("com.apple.loginwindow", "ログインの画面"), ("com.apple.spotlight", "Spotlight")] where bundle == id {
        return what + " は、操作できない"
    }
    for (id, what) in [("com.apple.securityagent", "Mac がパスワードや許可を尋ねる画面"), ("com.apple.usernotificationcenter", "Mac が許可を尋ねる画面"), ("com.apple.coreservicesuiagent", "Mac が確かめを尋ねる画面"),
                       ("com.apple.localauthentication.uiagent", "Mac が Touch ID やパスワードを尋ねる画面"), ("com.apple.accessibility.universalaccessauthwarn", "Mac が許可を尋ねる画面"),
                       ("com.apple.keychainaccess", "鍵束の画面"), ("com.apple.passwords", "パスワードの画面"), ("com.apple.tccd", "Mac が許可を尋ねる画面")] where bundle == id {
        return what + "は、操作できない（利用者が自分で答える）"
    }
    return nil
}

let axSystem: AXUIElement = {
    let system = AXUIElementCreateSystemWide()
    // 応えないアプリの上で、長く止まらない
    AXUIElementSetMessagingTimeout(system, 1.0)
    return system
}()

func forbiddenAt(_ point: CGPoint) -> String? {
    if let top = normalWindowAt(point), let why = forbiddenName(top.owner, top.title) { return why }
    var element: AXUIElement?
    var found = AXUIElementCopyElementAtPosition(axSystem, Float(point.x), Float(point.y), &element)
    if found != .success || element == nil {
        Thread.sleep(forTimeInterval: 0.15)
        found = AXUIElementCopyElementAtPosition(axSystem, Float(point.x), Float(point.y), &element)
    }
    // 押す所に何があるか確かめられないときは、押さない（ふつうの層でないもの: 許可のダイアログ・Dock・通知は、この判定でしか見分けられない）
    guard found == .success, let hit = element else { return "押す所に何があるかを、Mac に確かめられなかった（応えないアプリの上など）" }
    var pid: pid_t = 0
    AXUIElementGetPid(hit, &pid)
    if let why = forbiddenProcess(pid) { return why }
    let app = NSRunningApplication(processIdentifier: pid)
    let name = clean(app?.localizedName ?? "")
    var title = ""
    var value: CFTypeRef?
    if AXUIElementCopyAttributeValue(hit, kAXWindowAttribute as CFString, &value) == .success, let holder = value, CFGetTypeID(holder) == AXUIElementGetTypeID() {
        var text: CFTypeRef?
        if AXUIElementCopyAttributeValue(holder as! AXUIElement, kAXTitleAttribute as CFString, &text) == .success, let got = text as? String { title = got }
    }
    return forbiddenName(name, title)
}

/// 画面をロックしているか。
/// その部品が、メニューの中のものか（親を 12 段までたどる）。
func inMenu(_ element: AXUIElement) -> Bool {
    var current: AXUIElement? = element
    for _ in 0..<12 {
        guard let at = current else { break }
        var role: CFTypeRef?
        if AXUIElementCopyAttributeValue(at, kAXRoleAttribute as CFString, &role) == .success, let name = role as? String,
           name == "AXMenu" || name == "AXMenuItem" || name == "AXMenuBar" || name == "AXMenuBarItem" { return true }
        var parent: CFTypeRef?
        guard AXUIElementCopyAttributeValue(at, kAXParentAttribute as CFString, &parent) == .success, let up = parent, CFGetTypeID(up) == AXUIElementGetTypeID() else { break }
        current = (up as! AXUIElement)
    }
    return false
}

/// ウィンドウで選んだ許し: その点を押すと届くものが、選んだウィンドウの中のものでなければ、わけ（アクセシビリティの当たりの判定）。
/// メニュー・プルダウン・モーダルのダイアログは、ふつうの層でないので、画面の一覧（normalWindowAt）では見分けられない。撮った絵にも写っていない。
func outsideWindow(_ point: CGPoint, _ window: Window) -> String? {
    var element: AXUIElement?
    guard AXUIElementCopyElementAtPosition(axSystem, Float(point.x), Float(point.y), &element) == .success, let hit = element else { return "何があるかを、Mac に確かめられなかった" }
    var pid: pid_t = 0
    AXUIElementGetPid(hit, &pid)
    if pid != window.pid { return "ほかのアプリのもの" }
    if inMenu(hit) { return "メニューの中のもの" }
    var role: CFTypeRef?
    if AXUIElementCopyAttributeValue(hit, kAXRoleAttribute as CFString, &role) == .success, let name = role as? String, name == "AXWindow" || name == "AXSheet" {
        return axMatches(hit, window) ? nil : "別の画面（ダイアログなど）"
    }
    var owner: CFTypeRef?
    if AXUIElementCopyAttributeValue(hit, kAXWindowAttribute as CFString, &owner) == .success, let got = owner, CFGetTypeID(got) == AXUIElementGetTypeID(),
       !axMatches(got as! AXUIElement, window) { return "別の画面（ダイアログなど）の中のもの" }
    return nil
}

/// ウィンドウで選んだ許し: キーボードを持つのが、選んだウィンドウでなければ、わけ。esc だけは、開いたメニューを閉じるために通す（closing）。
func keysOutsideWindow(_ window: Window, _ closing: Bool) -> String? {
    var value: CFTypeRef?
    guard AXUIElementCopyAttributeValue(axSystem, kAXFocusedApplicationAttribute as CFString, &value) == .success, let got = value, CFGetTypeID(got) == AXUIElementGetTypeID() else {
        return "キーボードを持つアプリを、Mac に確かめられなかった"
    }
    let app = got as! AXUIElement
    var pid: pid_t = 0
    AXUIElementGetPid(app, &pid)
    if pid != window.pid { return "キーボードを持つのが、選んだウィンドウでない（ほかのアプリ）" }
    var focused: CFTypeRef?
    if AXUIElementCopyAttributeValue(app, kAXFocusedWindowAttribute as CFString, &focused) == .success, let at = focused, CFGetTypeID(at) == AXUIElementGetTypeID(),
       !axMatches(at as! AXUIElement, window) { return "キーボードを持つのが、選んだウィンドウでない（そこから出たダイアログなど）" }
    if closing { return nil }
    var part: CFTypeRef?
    if AXUIElementCopyAttributeValue(app, kAXFocusedUIElementAttribute as CFString, &part) == .success, let at = part, CFGetTypeID(at) == AXUIElementGetTypeID(),
       inMenu(at as! AXUIElement) { return "キーボードを持つのが、選んだウィンドウでない（開いているメニュー）" }
    return nil
}

func screenLocked() -> Bool {
    guard let info = CGSessionCopyCurrentDictionary() as? [String: Any] else { return false }
    return (info["CGSSessionScreenIsLocked"] as? Bool) ?? ((info["CGSSessionScreenIsLocked"] as? NSNumber)?.boolValue ?? false)
}

/// 一番前にある、ふつうの画面（小さな部品は数えない）。キーボードの入力は、ここへ行く。
func frontWindow() -> (id: Int, pid: Int32, owner: String, title: String, rect: CGRect)? {
    guard let info = CGWindowListCopyWindowInfo([.optionOnScreenOnly, .excludeDesktopElements], kCGNullWindowID) as? [[String: Any]] else { return nil }
    for w in info {
        guard (w[kCGWindowLayer as String] as? Int ?? -1) == 0 else { continue }
        let alpha = (w[kCGWindowAlpha as String] as? NSNumber)?.doubleValue ?? 1
        if alpha <= 0 { continue }
        let bounds = w[kCGWindowBounds as String] as? [String: Any] ?? [:]
        let rect = CGRect(x: (bounds["X"] as? NSNumber)?.doubleValue ?? 0, y: (bounds["Y"] as? NSNumber)?.doubleValue ?? 0,
                          width: (bounds["Width"] as? NSNumber)?.doubleValue ?? 0, height: (bounds["Height"] as? NSNumber)?.doubleValue ?? 0)
        if rect.width < 120 || rect.height < 80 { continue }
        return (w[kCGWindowNumber as String] as? Int ?? 0, w[kCGWindowOwnerPID as String] as? Int32 ?? 0,
                clean(w[kCGWindowOwnerName as String] as? String ?? ""), clean(w[kCGWindowName as String] as? String ?? ""), rect)
    }
    return nil
}

/// キーボードの入力を送ってよいか（だめなら、わけ）: 一番前の画面が、操作する範囲に掛かっていて、操作させないものでない。
/// expected は、この受け口が最後に押した（か、範囲を決めるときに前に出した）画面の番号。一番前がそれでなければ、利用者がほかの画面を前に出している。
func keyboardProblem(_ area: CGRect, _ expected: Int) -> String? {
    guard let front = frontWindow() else { return "キーボードの入力が行く先（一番前の画面）が分からない" }
    if let why = forbiddenName(front.owner, front.title) { return "キーボードの入力が行く先（一番前の画面）が、操作させないもの: " + why }
    if !front.rect.intersects(area) { return "キーボードの入力が行く先（一番前の画面「" + front.owner + "」）が、操作できる範囲の外にある" }
    if front.id != expected { return "キーボードの入力が行く先（一番前の画面「" + front.owner + "」）が、最後に操作した画面でない（利用者がほかの画面を前に出した・別の画面が開いた）" }
    // キーボードを持つアプリ（ふつうの層でない、許可やパスワードのダイアログは、一番前の画面には数えられない）
    var value: CFTypeRef?
    guard AXUIElementCopyAttributeValue(axSystem, kAXFocusedApplicationAttribute as CFString, &value) == .success, let got = value, CFGetTypeID(got) == AXUIElementGetTypeID() else {
        return "キーボードの入力が行く先（キーボードを持つアプリ）を、Mac に確かめられなかった"
    }
    var pid: pid_t = 0
    AXUIElementGetPid(got as! AXUIElement, &pid)
    if let why = forbiddenProcess(pid) { return "キーボードの入力が行く先が、操作させないもの: " + why }
    let name = clean(NSRunningApplication(processIdentifier: pid)?.localizedName ?? "")
    if let why = forbiddenName(name, "") { return "キーボードの入力が行く先が、操作させないもの: " + why }
    return nil
}

/// キーと文字を送ってよい、一番前の画面の番号（範囲を決めたときに前に出した画面。そのあとは、自分の操作（クリック・ドラッグ・キー・文字）のあとの一番前の画面）。
var keyFront = 0

/// その点が、どれかのディスプレイの中にあるか（外の点へ送ると、端に寄せられて別のものを押す）。
func onDisplay(_ point: CGPoint) -> Bool {
    var count: UInt32 = 0
    return CGGetDisplaysWithPoint(point, 0, nil, &count) == .success && count > 0
}
var lastPost = Date.distantPast     // 自分が最後に入力を送った時刻（自分の入力を、利用者のものと取り違えない）
let eventSource = CGEventSource(stateID: .hidSystemState)

/// 偽の画面のときは、送る代わりに acts.log に書く（試験）。
func record(_ line: String) {
    guard let fake = fake else { return }
    let url = fake.appendingPathComponent("acts.log")
    let old = (try? String(contentsOf: url, encoding: .utf8)) ?? ""
    try? (old + line + "\n").data(using: .utf8)?.write(to: url)
}

func modifierFlags(_ text: String) -> CGEventFlags? {
    var flags: CGEventFlags = []
    for name in text.lowercased().split(separator: "+").map({ String($0) }) where !name.isEmpty {
        switch name {
        case "cmd", "command": flags.insert(.maskCommand)
        case "shift": flags.insert(.maskShift)
        case "alt", "option", "opt": flags.insert(.maskAlternate)
        case "ctrl", "control": flags.insert(.maskControl)
        default: return nil
        }
    }
    return flags
}

let keyCodes: [String: CGKeyCode] = [
    "enter": 36, "return": 36, "tab": 48, "space": 49, "backspace": 51, "escape": 53, "esc": 53, "delete": 117,
    "left": 123, "right": 124, "down": 125, "up": 126, "home": 115, "end": 119, "pageup": 116, "pagedown": 121,
    "f1": 122, "f2": 120, "f3": 99, "f4": 118, "f5": 96, "f6": 97, "f7": 98, "f8": 100, "f9": 101, "f10": 109, "f11": 103, "f12": 111,
    "a": 0, "s": 1, "d": 2, "f": 3, "h": 4, "g": 5, "z": 6, "x": 7, "c": 8, "v": 9, "b": 11, "q": 12, "w": 13, "e": 14, "r": 15, "y": 16, "t": 17,
    "1": 18, "2": 19, "3": 20, "4": 21, "6": 22, "5": 23, "=": 24, "9": 25, "7": 26, "-": 27, "8": 28, "0": 29, "]": 30, "o": 31, "u": 32, "[": 33,
    "i": 34, "p": 35, "l": 37, "j": 38, "'": 39, "k": 40, ";": 41, "\\": 42, ",": 43, "/": 44, "n": 45, "m": 46, ".": 47, "`": 50,
]

/// 押さないキー（ほかのアプリへ切り替える・アプリを終える・ログアウトする・画面を閉じる側のもの）。
func forbiddenKey(_ name: String, _ flags: CGEventFlags) -> Bool {
    let cmd = flags.contains(.maskCommand)
    let ctrl = flags.contains(.maskControl)
    let alt = flags.contains(.maskAlternate)
    let shift = flags.contains(.maskShift)
    let escape = name == "esc" || name == "escape"
    if cmd && (name == "tab" || name == "space" || name == "q" || name == "`" || name == "h" || name == "m") { return true }
    if cmd && alt && escape { return true }
    if cmd && shift && name == "/" { return true }   // ヘルプのメニュー（そこからメニューバーをキーで動ける）
    if cmd && alt && shift && (name == "backspace" || name == "delete") { return true }   // 確かめなしでゴミ箱を空にする
    if ctrl && (name == "left" || name == "right" || name == "up" || name == "down") { return true }   // 操作スペースの切り替え・Mission Control
    if ctrl && name.hasPrefix("f") && name.count > 1 && Int(name.dropFirst()) != nil { return true }   // ctrl+f2 メニューバーへ・ctrl+f3 Dock へ・ctrl+f4 ほかの画面へ など
    if ctrl && (name == "space" || escape) { return true }   // 入力の切り替え・Windows のスタート
    if alt && (name == "f4" || name == "tab" || name == "space" || escape) { return true }   // Windows: 画面を閉じる・切り替える・画面のメニュー
    if ctrl && alt && name == "delete" { return true }
    if name == "f11" { return true }   // デスクトップを出す
    return false
}

func postMouse(_ type: CGEventType, _ point: CGPoint, _ button: CGMouseButton, _ clicks: Int64, _ flags: CGEventFlags) {
    guard let event = CGEvent(mouseEventSource: eventSource, mouseType: type, mouseCursorPosition: point, mouseButton: button) else { return }
    event.setIntegerValueField(.mouseEventClickState, value: clicks)
    event.flags = flags
    event.post(tap: .cghidEventTap)
    lastPost = Date()
}

func postKey(_ code: CGKeyCode, _ flags: CGEventFlags) {
    for down in [true, false] {
        guard let event = CGEvent(keyboardEventSource: eventSource, virtualKey: code, keyDown: down) else { continue }
        event.flags = flags
        event.post(tap: .cghidEventTap)
        lastPost = Date()
        Thread.sleep(forTimeInterval: 0.012)
    }
}

/// 文字をそのまま送る（キーボードの配列に頼らない）。改行は Return、タブは Tab のキーで。
/// かたまりごとに still を確かめ、だめになったら、そこで止める。打った字の数を返す（全部打てば、字の数と同じ）。
func postText(_ text: String, _ still: () -> Bool) -> Int {
    var buffer: [UniChar] = []
    var sent = 0
    var held = 0
    var stopped = false
    func flush() {
        if buffer.isEmpty || stopped { return }
        if !still() { stopped = true; return }
        sent += held
        held = 0
        for down in [true, false] {
            guard let event = CGEvent(keyboardEventSource: eventSource, virtualKey: 0, keyDown: down) else { continue }
            event.flags = []
            event.keyboardSetUnicodeString(stringLength: buffer.count, unicodeString: buffer)
            event.post(tap: .cghidEventTap)
            lastPost = Date()
            Thread.sleep(forTimeInterval: 0.012)
        }
        buffer = []
    }
    for character in text.replacingOccurrences(of: "\r\n", with: "\n") {
        if stopped { break }
        if character == "\n" || character == "\r" || character == "\t" {
            flush()
            if stopped || !still() { stopped = true; break }
            postKey(character == "\t" ? 48 : 36, [])
            sent += 1
        } else {
            let units = Array(String(character).utf16)
            // 1 つの字（サロゲートの組・合成の字）を、2 つの送りに分けない
            if buffer.count + units.count > 16 { flush() }
            buffer.append(contentsOf: units)
            held += 1
        }
    }
    flush()
    return sent
}

/// 利用者が今マウスやキーボードを触っているか（自分が送った入力の分は、少し待ってから見る）。
/// quiet は、最後の入力からこれだけたっていれば触っていないとする時間。ボタンや修飾キーを押したままの間（ドラッグの途中など）も、触っている。
func userBusy(_ quiet: TimeInterval = quietTime) -> Bool {
    if fake != nil { return fm.fileExists(atPath: fake!.appendingPathComponent("busy").path) }
    let mine = Date().timeIntervalSince(lastPost)
    if mine < quietTime { Thread.sleep(forTimeInterval: quietTime - mine + 0.05) }
    if CGEventSource.buttonState(.hidSystemState, button: .left) || CGEventSource.buttonState(.hidSystemState, button: .right) { return true }
    // 修飾キーそのもののキー（左右の cmd・shift・alt・ctrl）を見る。自分が送った「修飾キー付き」の入力は、これらのキーを押さない
    for code: CGKeyCode in [54, 55, 56, 58, 59, 60, 61, 62] where CGEventSource.keyState(.hidSystemState, key: code) { return true }
    guard let any = CGEventType(rawValue: ~0) else { return false }
    // 最後の入力が、自分が最後に送ったものより後なら、利用者の入力。そうでなければ、最後の入力は自分のもの
    let idle = CGEventSource.secondsSinceLastEventType(.hidSystemState, eventType: any)
    if idle >= Date().timeIntervalSince(lastPost) - 0.05 { return false }
    return idle < quiet
}

func axPoint(_ element: AXUIElement, _ attribute: String) -> CGPoint? {
    var value: CFTypeRef?
    guard AXUIElementCopyAttributeValue(element, attribute as CFString, &value) == .success, let got = value, CFGetTypeID(got) == AXValueGetTypeID() else { return nil }
    var point = CGPoint.zero
    return AXValueGetValue(got as! AXValue, .cgPoint, &point) ? point : nil
}

func axSize(_ element: AXUIElement, _ attribute: String) -> CGSize? {
    var value: CFTypeRef?
    guard AXUIElementCopyAttributeValue(element, attribute as CFString, &value) == .success, let got = value, CFGetTypeID(got) == AXValueGetTypeID() else { return nil }
    var size = CGSize.zero
    return AXValueGetValue(got as! AXValue, .cgSize, &size) ? size : nil
}

/// その画面と同じ場所・大きさの、アクセシビリティの側の画面か。
func axMatches(_ element: AXUIElement, _ window: Window) -> Bool {
    guard let point = axPoint(element, kAXPositionAttribute), let size = axSize(element, kAXSizeAttribute) else { return false }
    return abs(point.x - window.x) < 3 && abs(point.y - window.y) < 3 && abs(size.width - window.w) < 3 && abs(size.height - window.h) < 3
}

/// その画面を前に出す（アプリを前に出し、その中でその画面を一番前にする）。
func raise(_ window: Window) {
    NSRunningApplication(processIdentifier: window.pid)?.activate(options: [])
    let app = AXUIElementCreateApplication(window.pid)
    // 新しい macOS では、裏のアプリからの activate が効かないことがある。アクセシビリティの側からも前に出す
    AXUIElementSetAttributeValue(app, kAXFrontmostAttribute as CFString, kCFBooleanTrue)
    var value: CFTypeRef?
    guard AXUIElementCopyAttributeValue(app, kAXWindowsAttribute as CFString, &value) == .success, let list = value as? [AXUIElement] else { return }
    for element in list where axMatches(element, window) {
        AXUIElementPerformAction(element, kAXRaiseAction as CFString)
        AXUIElementSetAttributeValue(element, kAXMainAttribute as CFString, kCFBooleanTrue)
        break
    }
}

func serveAct(_ token: String, _ request: String) {
    func refuse(_ why: String) { write(why + "\n", token + ".error.txt") }
    let lines = request.replacingOccurrences(of: "\r\n", with: "\n").components(separatedBy: "\n")
    let head = (lines.first ?? "").components(separatedBy: "\t")
    let action = (lines.count > 1 ? lines[1] : "").components(separatedBy: "\t")
    let kind = action.first ?? ""
    let wantedOwner = head.count > 1 ? head[1] : ""
    let settle = Double(min(5000, max(0, head.count > 3 ? Int(head[3]) ?? 500 : 500))) / 1000
    let seenWidth = head.count > 4 ? Int(head[4]) ?? 0 : 0
    let seenHeight = head.count > 5 ? Int(head[5]) ?? 0 : 0
    let wantWhole = head.count > 6 && head[6] == "whole"
    let key = head.count > 7 ? safeKey(head[7]) : ""
    let wantedId = Int(head.first ?? "") ?? 0
    func number(_ index: Int) -> Double? { return action.count > index ? Double(action[index]) : nil }

    needAccess(token)
    guard let allowed = allowedWindow(), allowed == wantedId, wantedId != 0 else {
        refuse("Tsuzuri が今、この画面の操作を許していない（受け口の側の確かめ。利用者が「停止」を押した・Tsuzuri が止まっている・選んだばかりでまだ届いていない）。何も操作していない・撮っていない。許されているはずなら、数秒おいて 1 度だけ頼み直す")
        return
    }
    // 選んだ画面が、まだあること（番号の同じ画面だけ。閉じたあとの、同じ題の別の画面を代わりにしない）
    guard let window = find(head, exact: true), window.id == wantedId else {
        refuse("「" + wantedOwner + "」の画面が見つからない（閉じた・アプリを終えた）。何も操作していない")
        return
    }
    if let why = forbiddenWindow(window) {
        refuse("選んだ画面は、操作できない: " + why + "。何も操作していない・撮っていない")
        return
    }
    if fake == nil && screenLocked() {
        refuse("Mac の画面をロックしている間は、操作しない。何も操作していない・撮っていない")
        return
    }
    if fake == nil && !AXIsProcessTrusted() {
        _ = AXIsProcessTrustedWithOptions([kAXTrustedCheckOptionPrompt.takeUnretainedValue() as String: true] as CFDictionary)
        refuse("Mac の「アクセシビリティ」の許可が無い。システム設定 → プライバシーとセキュリティ → アクセシビリティ で TsuzuriCapture を許可して、もう一度頼む（許可してあるのに断られるときは、受け口が許可の前から動いたままなので、Mac のターミナルで bash tools/mac-capture/install.sh を動かし直す。許可は消えない）。何も操作していない・撮っていない")
        return
    }
    // 利用者が触っている間は操作しない。すぐには断らず、手が止まるのを少し待つ
    // （利用者が Claude に頼みを打って Enter を押した直後は、その Enter が「最後の入力」になる。待たずに断ると、頼むたびに 1 回目が断られた。実機で。2026-12-09）
    func handsBusy() -> Bool {
        var waited = 0.0
        while userBusy() && waited < busyWait {
            Thread.sleep(forTimeInterval: 0.25)
            waited += 0.25
        }
        return userBusy()
    }
    let busyText = "利用者が今マウスかキーボードを使っているので、操作しなかった（何も操作していない。手が止まるのを \(Int(busyWait)) 秒待った）。少し置いてから頼み直す"

    // 対象: 範囲で選んだ許しなら、選んだときにその画面があった範囲（動かさない。そこに今見えているものを撮り、押す）。
    // ウィンドウで選んだ許しなら、そのウィンドウそのもの（今ある所。撮るのはそのウィンドウだけで、裏に隠れていても撮れる。押す前に前に出す）
    syncTarget()
    let grant = allowGrant()
    let ranged = allowRanged()
    // この許しで最初の頼みのとき、選んだ画面を 1 度前に出す（利用者は、頼みを打つために Tsuzuri を前に出している）
    if fake == nil && raisedGrant != grant {
        if handsBusy() { refuse(busyText); return }
        raise(window)
        for _ in 0..<12 {
            Thread.sleep(forTimeInterval: 0.15)
            if frontWindow()?.id == window.id { break }
        }
        raisedGrant = grant
        if frontWindow()?.id == window.id { keyFront = window.id }
    }
    var area = CGRect(x: window.x, y: window.y, width: window.w, height: window.h)
    if ranged {
        guard let fixed = region, fixed.grant == grant, fixed.id == window.id else {
            refuse("範囲が決まっていない（利用者が「ウィンドウ範囲を選ぶ」で選んだとき、その画面が見える所に無かった・小さすぎた）。何も操作していない・撮っていない。利用者に、その画面を見える所に出してから、「ウィンドウ範囲を選ぶ」で選び直してもらう")
            return
        }
        area = fixed.rect
        // ディスプレイの並びが変わって、範囲がどのディスプレイにも入らなくなった: 範囲を捨てる（選んだ画面の今の場所で決め直す）
        if fake == nil && !onDisplay(CGPoint(x: area.midX, y: area.midY)) {
            region = nil
            refuse("ディスプレイの並びが変わって、範囲が画面の外になった。何も操作していない。もう一度 -Look で頼むと、選んだ画面の今の場所で範囲を決め直す")
            return
        }
    } else if fake == nil {
        guard let now = windows().first(where: { $0.id == window.id }), now.onscreen else {
            refuse("「" + window.owner + "」のウィンドウが、今見える所に無い（Dock にしまっている・ほかの操作スペースにある）。何も操作していない・撮っていない。利用者に、見える所に出してもらう")
            return
        }
        area = CGRect(x: now.x, y: now.y, width: now.w, height: now.h)
    }
    /// 対象を撮る（範囲なら、そこに今見えているもの。ウィンドウなら、そのウィンドウだけ）。
    func shoot(_ name: String) -> Frame? {
        let tmp = folder.appendingPathComponent(token + name)
        return ranged ? captureRegion(area, tmp) : capture(window.id, tmp)
    }
    guard let before = shoot(".before.tmp") else {
        refuse("画面を撮れなかった（Mac の「画面収録」の許可が無いなど）。何も操作していない")
        return
    }
    func answer(_ after: Frame, _ shape: String, _ area: Area?, _ acted: Bool = true) {
        if !saveFrame(after, area, folder.appendingPathComponent(token + ".png")) {
            refuse(acted ? "操作はしたが、そのあとの絵を置けなかった" : "撮った絵を置けなかった。何も操作していない")
            return
        }
        if !key.isEmpty { seen[key] = (window.id, after) }
        // 題は、操作のあとのもの（操作で題が変わって、操作させない画面になったら、Tsuzuri がこの答えの絵を渡さずに許しを切る）
        let now = windows().first(where: { $0.id == window.id }) ?? window
        write("\(now.id)\t\(now.owner)\t\(now.title)\n" + shape + "\n", token + ".act.txt")
    }
    if kind == "look" {
        answer(before, "whole\t\(before.width)\t\(before.height)", nil, false)
        return
    }
    // その会話に最後に渡した絵（同じ画面・同じ大きさのもの）
    var base: Frame? = nil
    if let last = seen[key], last.id == window.id, last.frame.width == before.width, last.frame.height == before.height { base = last.frame }

    // 位置は、Claude が見た絵の画素。今の絵と大きさが違えば、ずれるので断る
    let positional = kind == "click" || kind == "move" || kind == "drag" || kind == "scroll"
    if positional && (seenWidth != before.width || seenHeight != before.height) {
        refuse("画面の大きさが、見たときと違う（今は \(before.width)×\(before.height)、頼みは \(seenWidth)×\(seenHeight)）。位置がずれるので、何も操作していない。見直してから頼み直す")
        return
    }
    if key.isEmpty {
        refuse("どの会話の頼みか分からない（会話の印が無い）。何も操作していない。Tsuzuri のセッションの切り替えの会話の中から、operate.ps1 で頼む")
        return
    }
    // 位置の無い操作（キー・文字）も、見たあとだけ（ほかの会話が範囲を決めたあと、見ていない会話の初めての Enter を、そのまま押さない）
    if base == nil {
        refuse("この会話は、対象の今の様子をまだ見ていない（見たあとで、利用者が選び直した・受け口が起動し直した場合も）。見ていない画面は操作しないので、何も操作していない。-Look で見てから頼み直す")
        return
    }
    func point(_ xIndex: Int) -> CGPoint? {
        guard let x = number(xIndex), let y = number(xIndex + 1), x >= 0, y >= 0, x < Double(before.width), y < Double(before.height) else { return nil }
        return CGPoint(x: area.minX + (x + 0.5) * area.width / Double(before.width), y: area.minY + (y + 0.5) * area.height / Double(before.height))
    }
    var first: CGPoint? = nil
    var second: CGPoint? = nil
    if positional {
        first = point(1)
        if first == nil {
            refuse("位置が画像（範囲）の外（x は 0〜\(before.width - 1)、y は 0〜\(before.height - 1)）。何も操作していない")
            return
        }
        if kind == "drag" {
            second = point(3)
            if second == nil {
                refuse("動かす先が画像（範囲）の外（x は 0〜\(before.width - 1)、y は 0〜\(before.height - 1)）。何も操作していない")
                return
            }
        }
        // 押す所の辺りが、最後に渡した絵から変わっていたら（読み込みが済んで並びが動いた、など）、古い絵の位置で押さない。今の全体を渡す
        // （見るのは押す所の辺りだけ。離れた所で動き続けるもの（時計・回る印）では止めない。3 マスより少ない変化は、カーソルの点滅として見逃す）
        if let old = base {
            var near = false
            for index in (kind == "drag" ? [1, 3] : [1]) where changedNear(old, before, Int(number(index) ?? 0), Int(number(index + 1) ?? 0)) >= 3 { near = true }
            if near {
                answer(before, "whole\t\(before.width)\t\(before.height)\nstale", nil, false)
                return
            }
        }
    }

    // 頼みを確かめる（送る前に）
    var flags: CGEventFlags = []
    var button = CGMouseButton.left
    var clicks = 1
    var keyCode: CGKeyCode = 0
    var keyName = ""
    var text = ""
    var scrollX = 0, scrollY = 0
    switch kind {
    case "click":
        if action.count > 3 && action[3] == "right" { button = .right }
        clicks = min(3, max(1, action.count > 4 ? Int(action[4]) ?? 1 : 1))
        guard let parsed = modifierFlags(action.count > 5 ? action[5] : "") else { refuse("知らない修飾キー。何も操作していない"); return }
        flags = parsed
    case "move", "drag":
        break
    case "scroll":
        scrollX = min(50, max(-50, action.count > 3 ? Int(action[3]) ?? 0 : 0))
        scrollY = min(50, max(-50, action.count > 4 ? Int(action[4]) ?? 0 : 0))
        if scrollX == 0 && scrollY == 0 { refuse("スクロールの量が 0。何も操作していない"); return }
    case "type":
        guard action.count > 1, let data = Data(base64Encoded: action[1]), let decoded = String(data: data, encoding: .utf8), !decoded.isEmpty else { refuse("打つ文字が無い・読めない。何も操作していない"); return }
        if decoded.count > 2000 { refuse("打つ文字が長すぎる（2000 字まで）。何も操作していない"); return }
        text = decoded
    case "key":
        keyName = (action.count > 1 ? action[1] : "").lowercased()
        guard let code = keyCodes[keyName] else { refuse("知らないキー「" + keyName + "」。何も操作していない"); return }
        guard let parsed = modifierFlags(action.count > 2 ? action[2] : "") else { refuse("知らない修飾キー。何も操作していない"); return }
        keyCode = code
        flags = parsed
        if forbiddenKey(keyName, flags) { refuse("そのキーは押さない（ほかのアプリや画面へ切り替わる・アプリを終える・隠す・メニューバーや Dock へ移る・Mac の画面の並びを動かすキー: cmd+tab・cmd+space・cmd+q・cmd+`・cmd+h・cmd+m・cmd+alt+esc・cmd+shift+/・cmd+alt+shift+backspace・ctrl+矢印・ctrl+f1〜f12・ctrl+space・ctrl+esc・alt+f4・alt+tab・alt+space・alt+esc・ctrl+alt+delete・f11）。何も操作していない。同じ働きを、ほかの押し方で通さない"); return }
    default:
        refuse("知らない操作「" + kind + "」。何も操作していない")
        return
    }

    var frontAtStart = 0
    if fake == nil {
        for target in [first, second].compactMap({ $0 }) where !onDisplay(target) {
            refuse("押す所が、ディスプレイの外。何も操作していない")
            return
        }
        if handsBusy() { refuse(busyText); return }
        // ウィンドウで選んだ許し: そのウィンドウを前に出してから。押す所の一番上がそのウィンドウでなければ押さない
        // （撮るのはそのウィンドウだけなので、重なったほかの画面・そこから出たメニューやダイアログは、Claude には見えていない）
        if !ranged {
            if frontWindow()?.id != window.id {
                raise(window)
                for _ in 0..<8 {
                    Thread.sleep(forTimeInterval: 0.15)
                    if frontWindow()?.id == window.id { break }
                }
            }
            for target in [first, second].compactMap({ $0 }) {
                if let top = normalWindowAt(target), top.id != window.id {
                    refuse("押す所に、ほかの画面（" + top.owner + "）が重なっている（選んだウィンドウから出たメニューやダイアログも、別の画面）。ウィンドウで選んでいる間は、そのウィンドウそのものしか見えず、押せない。何も操作していない。重なりは利用者にどけてもらう。メニューやダイアログを操作するなら、利用者に「ウィンドウ範囲を選ぶ」で選び直してもらう")
                    return
                }
                if let why = outsideWindow(target, window) {
                    refuse("押す所にあるのは、選んだウィンドウの中のものでない（" + why + "。撮った絵には写っていない）。ウィンドウで選んでいる間は、そのウィンドウそのものしか見えず、押せない。何も操作していない。開いたメニューは -Key esc で閉じられる。メニューやダイアログを操作するなら、利用者に「ウィンドウ範囲を選ぶ」で選び直してもらう")
                    return
                }
            }
        }
        // 押す所にあるのが、操作させないもの（Tsuzuri 自身・設定・Dock・通知など）なら押さない。範囲の中のほかのもの（メニュー・ダイアログ・重なった画面）は押せる
        for target in [first, second].compactMap({ $0 }) {
            if let why = forbiddenAt(target) {
                refuse("押す所にあるものは、操作できない: " + why + "。何も操作していない")
                return
            }
        }
        if kind == "type" || kind == "key" {
            if !ranged {
                let closing = kind == "key" && keyName == "esc" && flags.isEmpty
                if let why = keysOutsideWindow(window, closing) {
                    refuse(why + "。ウィンドウで選んでいる間は、そのウィンドウそのものにしか打たない（開いているメニューやダイアログは、撮った絵に写っていない）。何も操作していない。開いたメニューは -Key esc で閉じられる。ダイアログは利用者に見てもらうか、利用者に「ウィンドウ範囲を選ぶ」で選び直してもらう")
                    return
                }
            }
            if let why = keyboardProblem(area, ranged ? keyFront : window.id) {
                refuse(why + "。何も操作していない。" + (ranged ? "先に、操作できる範囲の中の、打つ所をクリックする（クリックしても同じ断りなら、範囲の外に出た画面や、Mac が何かを尋ねる画面がキーボードを持っている。利用者に見てもらう）" : "選んだウィンドウを前に出したのに、一番前がそのウィンドウでない（そこから出たダイアログなどが前にある。撮った絵には写っていない）。クリックで通そうとせず、利用者に見てもらう"))
                return
            }
            frontAtStart = frontWindow()?.id ?? 0
        }
        if userBusy() { refuse(busyText); return }
    } else if userBusy() {
        refuse(busyText)
        return
    }

    switch kind {
    case "click":
        let p = first!
        record("click \(Int(p.x)) \(Int(p.y)) \(button == .right ? "right" : "left") \(clicks) \(flags.rawValue)")
        if fake == nil {
            postMouse(.mouseMoved, p, .left, 0, [])
            Thread.sleep(forTimeInterval: 0.06)
            for n in 1...clicks {
                // 2 回目からは、1 回目で出てきたものが操作させないものでないかを見直す
                if n > 1 && forbiddenAt(p) != nil { break }
                postMouse(button == .right ? .rightMouseDown : .leftMouseDown, p, button, Int64(n), flags)
                Thread.sleep(forTimeInterval: 0.03)
                postMouse(button == .right ? .rightMouseUp : .leftMouseUp, p, button, Int64(n), flags)
                Thread.sleep(forTimeInterval: 0.06)
            }
        }
    case "move":
        let p = first!
        record("move \(Int(p.x)) \(Int(p.y))")
        if fake == nil { postMouse(.mouseMoved, p, .left, 0, []) }
    case "drag":
        let a = first!, b = second!
        record("drag \(Int(a.x)) \(Int(a.y)) \(Int(b.x)) \(Int(b.y))")
        if fake == nil {
            postMouse(.mouseMoved, a, .left, 0, [])
            Thread.sleep(forTimeInterval: 0.06)
            postMouse(.leftMouseDown, a, .left, 1, [])
            for step in 1...12 {
                Thread.sleep(forTimeInterval: 0.02)
                let t = Double(step) / 12
                postMouse(.leftMouseDragged, CGPoint(x: a.x + (b.x - a.x) * t, y: a.y + (b.y - a.y) * t), .left, 1, [])
            }
            Thread.sleep(forTimeInterval: 0.05)
            postMouse(.leftMouseUp, b, .left, 1, [])
        }
    case "scroll":
        let p = first!
        record("scroll \(Int(p.x)) \(Int(p.y)) \(scrollX) \(scrollY)")
        if fake == nil {
            postMouse(.mouseMoved, p, .left, 0, [])
            Thread.sleep(forTimeInterval: 0.06)
            // 縦の正は下へ（内容が上へ動く）。CGEvent の車輪は、正が上へ
            if let event = CGEvent(scrollWheelEvent2Source: eventSource, units: .line, wheelCount: 2, wheel1: Int32(-scrollY), wheel2: Int32(-scrollX), wheel3: 0) {
                event.flags = []   // 利用者が Ctrl や Cmd を押していても、拡大にしない
                event.post(tap: .cghidEventTap)
                lastPost = Date()
            }
        }
    case "type":
        record("type " + text.replacingOccurrences(of: "\n", with: "\\n").replacingOccurrences(of: "\t", with: "\\t"))
        if fake == nil {
            // かたまりごとに、キーボードの行き先と、Tsuzuri の許し（外すと act.allow が消える）を確かめ直す
            let sent = postText(text) { allowStill() && frontWindow()?.id == frontAtStart }
            if sent < text.count {
                seen[key] = nil
                refuse("文字を打っている途中で止めた（\(text.count) 字のうち、初めの \(sent) 字まで打った。残りは打っていない）。一番前の画面が替わった（キーボードの行き先が変わった）か、利用者が操作を止めた。-Look で画面を見て、どこまで入ったかを確かめる。頼まれずに続きを打たない")
                return
            }
        }
    case "key":
        record("key \(keyName) \(flags.rawValue)")
        if fake == nil { postKey(keyCode, flags) }
    default:
        break
    }

    Thread.sleep(forTimeInterval: settle)
    // 自分の操作のあとの一番前の画面が、次のキーと文字の行き先（クリックで前に出た画面・キーで開いた保存や検索の画面）。
    // 頼みと頼みの間に利用者がほかの画面を前に出したら、次のキーと文字は断る
    if fake == nil && kind != "look" && kind != "move" && kind != "scroll", let front = frontWindow() { keyFront = front.id }
    guard let after = shoot(".after.tmp") else {
        refuse("操作はしたが、そのあとの画面を撮れなかった")
        return
    }
    // 比べる相手は、その会話に最後に渡した絵（無ければ、操作の直前）。操作と関係なく変わった所も、Claude はまだ見ていない
    // 最後に渡した絵が無い（位置の無い操作から始めた・大きさが変わった）ときは、全体を渡す
    let compared = base ?? before
    if !wantWhole, base != nil, after.width == compared.width, after.height == compared.height {
        let pieces = changedPieces(compared, after)
        // 分けた切り出しの合わせた広さが、全体の半分より広ければ、全体を渡す
        if !pieces.isEmpty {
            if pieces.reduce(0, { $0 + $1.width * $1.height }) * 2 <= after.width * after.height {
                if pieces.count == 1 {
                    let found = pieces[0]
                    answer(after, "part\t\(found.x)\t\(found.y)\t\(found.width)\t\(found.height)\t\(after.width)\t\(after.height)", found)
                    return
                }
                // いくつかに分けて置く: 1 つ目は <番号>.png、2 つ目からは <番号>.2.png…。形は「parts 全体の幅 全体の高さ x,y,幅,高さ …」
                var placed = true
                for (index, piece) in pieces.enumerated() where index > 0 {
                    if !saveFrame(after, piece, folder.appendingPathComponent(token + ".\(index + 1).png")) { placed = false }
                }
                if placed {
                    answer(after, "parts\t\(after.width)\t\(after.height)\t" + pieces.map { "\($0.x),\($0.y),\($0.width),\($0.height)" }.joined(separator: "\t"), pieces[0])
                    return
                }
            }
        } else {
            if !key.isEmpty { seen[key] = (window.id, after) }
            write("\(window.id)\t\(window.owner)\t\(window.title)\nsame\t\(after.width)\t\(after.height)\n", token + ".act.txt")
            return
        }
    }
    answer(after, "whole\t\(after.width)\t\(after.height)", nil)
}

// ---------------------------------------------------------------
// 枠（2026-12-09。利用者の希望: 録画・操作のとき、「今ここが対象」と分かる線を出しておく）
//
//   利用者が「ウィンドウを選ぶ」「ウィンドウ範囲を選ぶ」で選んでから「停止」を押すまで（許しが生きている間）、対象の周りに赤い枠。
//   範囲で選んだときは、その範囲（動かない）。ウィンドウで選んだときは、そのウィンドウの今の場所（動けば、ついていく。裏に隠れていても、一番上に出す）。
//   名札は付けない（利用者の指示）。
//   枠は、細い窓 4 本（上・下・左・右）。対象のすぐ外側に置く（内側に置くと、範囲を撮った絵に写り、押す所の確かめにも掛かる）。
//   外側がディスプレイの外になる辺（画面の端いっぱいの範囲）だけ、内側に置く。マウスは素通し。画面を撮る仕組みには写さないよう頼む（sharingType。新しい macOS では写ることがある）。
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
    if allowRanged() {
        if let fixed = region, fixed.id == id { targetOutline.show(fixed.rect) } else { targetOutline.hide() }
        return
    }
    // ウィンドウで選んだ: 今の場所（動けば、ついていく。しまった・ほかの操作スペースへ行った間は消す）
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
    for name in names where name != "alive.txt" && name != "act.allow" {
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
// 枠の窓を出せるようにする（Dock にもメニューバーにも出ない。前にも出ない）
if fake == nil { NSApplication.shared.setActivationPolicy(.accessory) }
while true {
    autoreleasepool {
        let now = Date()
        if now.timeIntervalSince(lastAlive) >= 2 {
            // 3 行目は、Mac の許可の今の様子（許可したのに断られるとき、受け口の側からどう見えているかを確かめるため。Tsuzuri は読まない）
            let granted = fake != nil ? "" : "ax=\(AXIsProcessTrusted() ? 1 : 0) screen=\(CGPreflightScreenCaptureAccess() ? 1 : 0)\n"
            write(ISO8601DateFormatter().string(from: now) + "\nv3\n" + granted, "alive.txt")
            lastAlive = now
        }
        pollAllow()
        syncTarget()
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
            } else if name.hasSuffix(".unsee.req") {
                // Tsuzuri が、操作の答えの絵を Claude に渡せなかった: その会話が見たことにしない
                seen[safeKey(request.trimmingCharacters(in: .whitespacesAndNewlines))] = nil
            } else if name.hasSuffix(".act.req") {
                serveAct(String(name.dropLast(".act.req".count)), request)
            } else if name.hasSuffix(".stop.req") {
                serveStop(String(name.dropLast(".stop.req".count)), request)
            }
        }
        stepWatch()
        syncOutlines()
    }
    Thread.sleep(forTimeInterval: watch != nil ? 0.05 : 0.2)
}
