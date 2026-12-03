// Tsuzuri の「画面を渡す」の Mac 側の受け口（2026-12-03。SPEC 19章）。
//
// Tsuzuri は Parallels の Windows で動くので、Mac の画面（と Coherence で Mac の画面として出ている Windows の画面）を撮れない。
// これを Mac で常駐させ、Parallels の共有フォルダを通して頼みを受ける。ファイルだけでやり取りする（ネットワークは使わない）。
//
//   受け口のフォルダ（引数1。無ければ ~/Library/Application Support/TsuzuriCapture）
//     alive.txt            受け口が動いている印。2 秒ごとに書き直す（Tsuzuri はその新しさで、動いているかを見る）
//     <番号>.list.req      画面の一覧の頼み（中身は空）。→ <番号>.list.txt に1行1つ「番号\tアプリ\t題\t幅\t高さ」
//     <番号>.shot.req      撮る頼み。中身は「番号\tアプリ\t題」の1行。→ <番号>.png と <番号>.shot.txt（撮った画面の「番号\tアプリ\t題」）
//                          撮れなければ <番号>.error.txt にわけ（日本語の1行）
//   結果は .tmp に書いてから名前を替える（書きかけを Tsuzuri が読まない）。5 分より古い結果・頼みは消す。
//
// 番号の画面が無くなっていたら（アプリを起動し直したなど）、同じアプリで同じ題の画面、無ければそのアプリの一番前の画面を撮る。
// 撮るのは macOS の screencapture -l（ほかの画面の裏にあっても撮れる。Dock にしまった画面は撮れない）。
// 初めて撮るとき、システム設定の「画面収録」でこのアプリを許可する。
import AppKit
import CoreGraphics
import Foundation

let fm = FileManager.default
let folder: URL = {
    if CommandLine.arguments.count > 1 { return URL(fileURLWithPath: (CommandLine.arguments[1] as NSString).expandingTildeInPath) }
    return fm.homeDirectoryForCurrentUser.appendingPathComponent("Library/Application Support/TsuzuriCapture")
}()
try? fm.createDirectory(at: folder, withIntermediateDirectories: true)
let maxEdge = 1920   // 長い辺がこれより大きければ縮める（AI に渡す大きさ。網膜の 2 倍の絵は重い）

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

func serveList(_ token: String) {
    if !CGPreflightScreenCaptureAccess() {
        _ = CGRequestScreenCaptureAccess()
    }
    let lines = windows().map { "\($0.id)\t\($0.owner)\t\($0.title)\t\($0.width)\t\($0.height)" }
    write(lines.joined(separator: "\n") + "\n", token + ".list.txt")
}

func serveShot(_ token: String, _ request: String) {
    let parts = request.trimmingCharacters(in: .newlines).components(separatedBy: "\t")
    let wantedId = Int(parts.first ?? "") ?? 0
    let wantedOwner = parts.count > 1 ? parts[1] : ""
    let wantedTitle = parts.count > 2 ? clean(parts[2]) : ""
    if !CGPreflightScreenCaptureAccess() {
        _ = CGRequestScreenCaptureAccess()
        write("Mac の「画面収録」の許可が無い。システム設定 → プライバシーとセキュリティ → 画面収録 で TsuzuriCapture を許可して、10 秒ほどおいてもう一度押す\n", token + ".error.txt")
        // 許可はプロセスが起動したときのものが残り、許可したあとも起動し直すまで効かない。終われば launchd（KeepAlive）が起動し直す（2026-12-03）
        exit(0)
    }
    let list = windows()
    let found = list.first { $0.id == wantedId }
        ?? list.first { $0.owner == wantedOwner && $0.title == wantedTitle }
        ?? list.first { $0.owner == wantedOwner && !$0.title.isEmpty }
    guard let window = found else {
        write("「" + wantedOwner + "」の画面が見つからない（閉じた・アプリを終えた）。「選ぶ」で選び直す\n", token + ".error.txt")
        return
    }
    let tmp = folder.appendingPathComponent(token + ".png.tmp")
    try? fm.removeItem(at: tmp)
    // -x 音を出さない・-o 影を付けない・-l 画面の番号・-t png
    let status = run("/usr/sbin/screencapture", ["-x", "-o", "-t", "png", "-l", String(window.id), tmp.path])
    let size = (try? fm.attributesOfItem(atPath: tmp.path)[.size] as? NSNumber)?.intValue ?? 0
    if status != 0 || size == 0 {
        try? fm.removeItem(at: tmp)
        write("「" + window.owner + "」の画面を撮れなかった（Dock にしまっている・画面収録の許可が無いなど）\n", token + ".error.txt")
        return
    }
    if let image = NSImage(contentsOf: tmp), let rep = image.representations.first, max(rep.pixelsWide, rep.pixelsHigh) > maxEdge {
        _ = run("/usr/bin/sips", ["-Z", String(maxEdge), tmp.path])
    }
    let url = folder.appendingPathComponent(token + ".png")
    try? fm.removeItem(at: url)
    try? fm.moveItem(at: tmp, to: url)
    write("\(window.id)\t\(window.owner)\t\(window.title)\n", token + ".shot.txt")
}

func sweep() {
    guard let names = try? fm.contentsOfDirectory(atPath: folder.path) else { return }
    let old = Date().addingTimeInterval(-300)
    for name in names where name != "alive.txt" {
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
            write(ISO8601DateFormatter().string(from: now) + "\n", "alive.txt")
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
            }
        }
    }
    Thread.sleep(forTimeInterval: 0.2)
}
