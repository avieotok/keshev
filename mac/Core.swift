import AVFoundation
import AudioToolbox
import CryptoKit
import Foundation
import Security

struct Oops: LocalizedError { let msg: String; init(_ m: String) { msg = m }; var errorDescription: String? { msg } }

// ---------- תיקיות ----------
enum Paths {
    static let base = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0].appendingPathComponent("Keshev")
    static var models: URL { base.appendingPathComponent("models") }
    static var recordings: URL { base.appendingPathComponent("recordings") }
    static var temp: URL { base.appendingPathComponent("temp") }
    static var settings: URL { base.appendingPathComponent("settings.json") }
    static var engine: URL {
        if let e = ProcessInfo.processInfo.environment["KESHEV_ENGINE"] { return URL(fileURLWithPath: e) }
        return Bundle.main.resourceURL!.appendingPathComponent("engine")
    }
    static func ensure() { for d in [base, models, recordings, temp] { try? FileManager.default.createDirectory(at: d, withIntermediateDirectories: true) } }
}
func exists(_ u: URL) -> Bool { FileManager.default.fileExists(atPath: u.path) }
func sizeOf(_ u: URL) -> Int64 { ((try? FileManager.default.attributesOfItem(atPath: u.path))?[.size] as? NSNumber)?.int64Value ?? 0 }
func remove(_ u: URL) { try? FileManager.default.removeItem(at: u) }

// ---------- הגדרות ----------
struct HotKey: Codable, Equatable { var code: UInt32; var mods: UInt32; var name: String }
struct Settings: Codable, Equatable {
    var rec = HotKey(code: 109, mods: 512, name: "Shift+F10")
    var open = HotKey(code: 103, mods: 512, name: "Shift+F11")
    var language = "he", maxMinutes = 60, mailTo = "", gmail = ""
    var hasPass = false, attachAudio = true, autoMail = false, atLogin = true
    var recordOnly: Bool?   // רשות, כדי שהגדרות מגרסה קודמת ימשיכו להיטען
    var onlyRecord: Bool { get { recordOnly ?? false } set { recordOnly = newValue } }
    var noUpdate: Bool?
    var autoUpdate: Bool { get { !(noUpdate ?? false) } set { noUpdate = !newValue } }
    var gmailReady: Bool { gmail != "" && hasPass }
    static func load() -> Settings {
        guard let d = try? Data(contentsOf: Paths.settings), let s = try? JSONDecoder().decode(Settings.self, from: d) else { return Settings() }
        return s
    }
    func save() { try? JSONEncoder().encode(self).write(to: Paths.settings, options: .atomic) }
}
// סיסמת האפליקציה נשמרת בצרור המפתחות של המק
enum Secret {
    static let q: [String: Any] = [kSecClass as String: kSecClassGenericPassword, kSecAttrService as String: "Keshev Gmail"]
    static func set(_ v: String) -> Bool {
        SecItemDelete(q as CFDictionary)
        if v == "" { return true }
        var a = q; a[kSecValueData as String] = Data(v.utf8)
        return SecItemAdd(a as CFDictionary, nil) == errSecSuccess
    }
    static func get() -> String {
        var a = q; a[kSecReturnData as String] = true; var r: AnyObject?
        guard SecItemCopyMatching(a as CFDictionary, &r) == errSecSuccess, let d = r as? Data else { return "" }
        return String(decoding: d, as: UTF8.self)
    }
}

// ---------- הקלטה אחת ----------
func clock(_ t: Double) -> String {
    let s = Int(t); return s >= 3600 ? String(format: "%d:%02d:%02d", s / 3600, s / 60 % 60, s % 60) : String(format: "%02d:%02d", s / 60, s % 60)
}
struct Rec: Identifiable, Hashable {
    let id: String
    static func fmt(_ f: String) -> DateFormatter { let d = DateFormatter(); d.locale = Locale(identifier: "en_US_POSIX"); d.calendar = Calendar(identifier: .gregorian); d.dateFormat = f; return d }
    static func new(_ d: Date) -> Rec { Rec(id: fmt("yyyy-MM-dd_HH-mm-ss").string(from: d)) }
    func file(_ ext: String) -> URL { Paths.recordings.appendingPathComponent(id + "." + ext) }
    var wav: URL { file("wav") }
    var when: Date { Rec.fmt("yyyy-MM-dd_HH-mm-ss").date(from: id) ?? Date() }
    var day: String { Rec.fmt("dd/MM/yyyy HH:mm").string(from: when) }
    var short: String { Rec.fmt("dd/MM HH:mm").string(from: when) }
    var name: String { (try? String(contentsOf: file("name"), encoding: .utf8)) ?? "" }
    var title: String { name == "" ? "שיחה " + short : name }
    func setName(_ v: String) { if v == "" { remove(file("name")) } else { try? v.write(to: file("name"), atomically: true, encoding: .utf8) } }
    var hasText: Bool { exists(file("txt")) }
    var text: String { (try? String(contentsOf: file("txt"), encoding: .utf8)) ?? "" }
    func setText(_ v: String) throws { try v.write(to: file("txt"), atomically: true, encoding: .utf8) }
    // סימון "הקלטה בלבד": לא מתמללים לבד, גם אחרי הפעלה מחדש
    var only: Bool { exists(file("only")) }
    func setOnly(_ v: Bool) { if v { try? Data().write(to: file("only")) } else { remove(file("only")) } }
    var length: Double { Double(max(0, sizeOf(wav) - 44)) / 32000 }
    func delete() { for e in ["wav", "txt", "name", "only"] { remove(file(e)) } }
    static func all() -> [Rec] {
        ((try? FileManager.default.contentsOfDirectory(atPath: Paths.recordings.path)) ?? []).filter { $0.hasSuffix(".wav") }.map { Rec(id: String($0.dropLast(4))) }.sorted { $0.id > $1.id }
    }
}

// ---------- קול ----------
enum Wav {
    static func header(_ n: Int) -> Data {
        var d = Data()
        func s(_ x: String) { d.append(contentsOf: x.utf8) }
        func u32(_ x: Int) { withUnsafeBytes(of: UInt32(truncatingIfNeeded: x).littleEndian) { d.append(contentsOf: $0) } }
        func u16(_ x: Int) { withUnsafeBytes(of: UInt16(x).littleEndian) { d.append(contentsOf: $0) } }
        s("RIFF"); u32(36 + n); s("WAVEfmt "); u32(16); u16(1); u16(1); u32(16000); u32(32000); u16(2); u16(16); s("data"); u32(n)
        return d
    }
    // דגימות מתוך ההקלטה, גם בזמן שהיא עוד נכתבת. הטווח נמדד בדגימות
    static func samples(_ src: URL, _ r: Range<Int>) throws -> [Int16] {
        let h = try FileHandle(forReadingFrom: src); defer { try? h.close() }
        try h.seek(toOffset: UInt64(44 + r.lowerBound * 2))
        let d = try (r.upperBound == Int.max ? h.readToEnd() : h.read(upToCount: r.count * 2)) ?? Data()
        var p = [Int16](repeating: 0, count: d.count / 2)
        _ = p.withUnsafeMutableBytes { d.copyBytes(to: $0, from: 0..<(d.count / 2 * 2)) }
        return p
    }
    // מוצא רגע שקט לחתוך בו, כדי לא לחתוך באמצע מילה
    static func cut(_ src: URL, _ r: Range<Int>) throws -> Int {
        let p = try samples(src, r), f = 1600, n = p.count / f
        guard n > 20 else { return r.upperBound }
        let e = (0..<n).map { i in p[(i * f)..<((i + 1) * f)].reduce(0.0) { $0 + abs(Double($1)) } }
        var best = n - 2, low = Double.infinity
        for i in (n / 2)..<(n - 2) { let v = e[i - 1] + e[i] + e[i + 1]; if v <= low { low = v; best = i } }
        return r.lowerBound + best * f + f / 2
    }
    // עותק מוגבר לתמלול: עוזר כשהדובר רחוק מהמיקרופון
    static func boost(_ src: URL, _ dst: URL, _ part: Range<Int>? = nil) throws {
        var pcm = try samples(src, part ?? 0..<Int.max)
        guard pcm.count > 1 else { throw Oops("ההקלטה ריקה.") }
        let n = pcm.count
        var hist = [Int](repeating: 0, count: 32769)
        for v in pcm { hist[abs(Int(v))] += 1 }
        var peak = 32768, over = 0
        while peak > 1 && over < n / 2000 { over += hist[peak]; peak -= 1 }
        let gain = min(12, max(1, 26000 / Float(peak)))
        for i in 0..<n { pcm[i] = Int16(max(-32768, min(32767, Float(pcm[i]) * gain))) }
        var out = header(n * 2); pcm.withUnsafeBytes { out.append(contentsOf: $0) }
        try out.write(to: dst)
    }
}

final class Recorder {
    private var queue: AudioQueueRef?, fh: FileHandle?
    private let lock = NSLock()
    private var total = 0, sinceHeader = 0, running = false
    private var activity: NSObjectProtocol?
    private(set) var current: Rec?, started = Date(), lastData = Date(), peak = 0, level = 0
    var active: Bool { queue != nil }
    var recorded: Int { lock.lock(); defer { lock.unlock() }; return total / 2 }   // בדגימות

    func start() throws {
        guard queue == nil else { return }
        var f = AudioStreamBasicDescription(mSampleRate: 16000, mFormatID: kAudioFormatLinearPCM,
            mFormatFlags: kLinearPCMFormatFlagIsSignedInteger | kLinearPCMFormatFlagIsPacked,
            mBytesPerPacket: 2, mFramesPerPacket: 1, mBytesPerFrame: 2, mChannelsPerFrame: 1, mBitsPerChannel: 16, mReserved: 0)
        var q: AudioQueueRef?
        let me = Unmanaged.passUnretained(self).toOpaque()
        var r = AudioQueueNewInput(&f, { user, q, buf, _, _, _ in
            Unmanaged<Recorder>.fromOpaque(user!).takeUnretainedValue().got(q, buf)
        }, me, nil, nil, 0, &q)
        guard r == noErr, let q = q else { throw Oops("לא ניתן לפתוח את המיקרופון (קוד \(r)). בדוק שמחובר מיקרופון.") }
        started = Date(); lastData = started; peak = 0; level = 0; total = 0; sinceHeader = 0
        let rec = Rec.new(started)
        do {
            guard FileManager.default.createFile(atPath: rec.wav.path, contents: Wav.header(0)) else { throw Oops("לא ניתן לשמור את ההקלטה בדיסק.") }
            fh = try FileHandle(forWritingTo: rec.wav); try fh!.seekToEnd()
        } catch { AudioQueueDispose(q, true); throw error }
        running = true
        for _ in 0..<10 { var b: AudioQueueBufferRef?; AudioQueueAllocateBuffer(q, 3200, &b); if let b = b { AudioQueueEnqueueBuffer(q, b, 0, nil) } }
        r = AudioQueueStart(q, nil)
        if r != noErr { running = false; AudioQueueDispose(q, true); try? fh?.close(); fh = nil; rec.delete(); throw Oops("המיקרופון לא התחיל להקליט (קוד \(r)).") }
        queue = q; current = rec
        activity = ProcessInfo.processInfo.beginActivity(options: [.userInitiated, .idleSystemSleepDisabled], reason: "הקלטת שיחה")
    }
    private func got(_ q: AudioQueueRef, _ b: AudioQueueBufferRef) {
        lock.lock(); defer { lock.unlock() }
        let n = Int(b.pointee.mAudioDataByteSize)
        if n > 0, let fh = fh {
            let d = Data(bytes: b.pointee.mAudioData, count: n)
            fh.write(d); total += n; sinceHeader += n; lastData = Date()
            var p = 0; d.withUnsafeBytes { for v in $0.bindMemory(to: Int16.self) { p = max(p, abs(Int(v))) } }
            level = p; peak = max(peak, p)
            if sinceHeader > 64000 { sinceHeader = 0; patch(fh) } // נשמר גם אם המחשב נכבה באמצע
        }
        if running { AudioQueueEnqueueBuffer(q, b, 0, nil) }
    }
    private func patch(_ fh: FileHandle) { try? fh.seek(toOffset: 0); fh.write(Wav.header(total)); _ = try? fh.seekToEnd() }
    func stop() -> Rec? {
        guard let q = queue else { return nil }
        Thread.sleep(forTimeInterval: 0.15) // שלא תיחתך המילה האחרונה
        lock.lock(); running = false; lock.unlock()
        AudioQueueStop(q, true); AudioQueueDispose(q, true); queue = nil
        lock.lock(); if let fh = fh { patch(fh); try? fh.close() }; fh = nil; lock.unlock()
        if let a = activity { ProcessInfo.processInfo.endActivity(a) }; activity = nil
        let r = current; current = nil; return r
    }
}

// ---------- מנוע התמלול: רץ על המחשב, ההקלטה לא נשלחת לאינטרנט ----------
enum Engine {
    static var running: Process?
    @discardableResult
    static func exec(_ tool: String, _ args: [String], stdin: String? = nil, line: ((String) -> Void)? = nil) throws -> (Int32, String) {
        let p = Process(); p.executableURL = tool.hasPrefix("/") ? URL(fileURLWithPath: tool) : Paths.engine.appendingPathComponent(tool)
        p.arguments = args; p.currentDirectoryURL = Paths.base; p.qualityOfService = .utility
        let out = Pipe(); p.standardOutput = out; p.standardError = out
        let inp = Pipe(); p.standardInput = inp
        try p.run(); if !tool.hasPrefix("/") { running = p }
        if let s = stdin { inp.fileHandleForWriting.write(Data(s.utf8)) }
        try? inp.fileHandleForWriting.close()
        var log = "", rest = Data()
        while true {
            let d = out.fileHandleForReading.availableData
            if d.isEmpty { break }
            rest.append(d)
            while let i = rest.firstIndex(of: 10) {
                let s = String(decoding: rest[rest.startIndex..<i], as: UTF8.self); rest.removeSubrange(rest.startIndex...i)
                if log.count < 20000 { log += s + "\n" }
                line?(s)
            }
        }
        p.waitUntilExit(); running = nil
        return (p.terminationStatus, log + String(decoding: rest, as: UTF8.self))
    }
    static func transcribe(_ rec: Rec, _ m: Model, part: Range<Int>? = nil, _ progress: @escaping (Int) -> Void) throws -> String {
        let wav = Paths.temp.appendingPathComponent("job.wav"), srt = Paths.temp.appendingPathComponent("job.srt")
        remove(srt); try Wav.boost(rec.wav, wav, part); defer { remove(wav); remove(srt) }
        let threads = max(2, min(8, ProcessInfo.processInfo.activeProcessorCount - 2))
        let (code, log) = try exec("whisper-cli", ["-m", m.path.path, "-f", wav.path, "-l", m.lang, "-t", "\(threads)", "--vad", "--vad-model",
            Paths.engine.appendingPathComponent("vad.bin").path, "-osrt", "-of", Paths.temp.appendingPathComponent("job").path, "-np", "-pp"]) { s in
            if let r = s.range(of: "progress ="), let v = Int(s[r.upperBound...].trimmingCharacters(in: CharacterSet(charactersIn: " %"))) { progress(max(0, min(99, v))) }
        }
        if code != 0 { throw Oops("התמלול נכשל (קוד \(code)). " + log.suffix(300)) }
        let t = parse((try? String(contentsOf: srt, encoding: .utf8)) ?? "", Double(part?.lowerBound ?? 0) / 16000)
        if part != nil { return t }
        return t == "" ? "(לא זוהה דיבור בהקלטה)" : t
    }
    static func parse(_ s: String, _ offset: Double = 0) -> String {
        var out: [String] = [], prev = "", again = 0
        for blk in s.replacingOccurrences(of: "\r", with: "").components(separatedBy: "\n\n") {
            let l = blk.trimmingCharacters(in: .newlines).components(separatedBy: "\n")
            guard l.count >= 3, l[1].count >= 8 else { continue }
            let t = l[2...].joined(separator: " ").trimmingCharacters(in: .whitespaces)
            if t == "" { continue }
            if t == prev { again += 1; if again >= 2 { continue } } else { again = 0 } // חזרות סרק
            prev = t; let c = l[1].prefix(8).split(separator: ":").reduce(0.0) { $0 * 60 + (Double($1) ?? 0) }
            out.append("[" + clock(c + offset) + "] " + t)
        }
        return out.joined(separator: "\n")
    }
}

final class Model: NSObject, URLSessionDownloadDelegate {
    let file, url, lang, title, blurb: String, shrink: Bool, need: Int64, minSize: Int64
    init(file: String, url: String, lang: String, title: String, blurb: String, shrink: Bool, need: Int64, minSize: Int64) {
        self.file = file; self.url = url; self.lang = lang; self.title = title; self.blurb = blurb; self.shrink = shrink; self.need = need; self.minSize = minSize
    }
    static let hebrew = Model(file: "hebrew.bin", url: "https://huggingface.co/ivrit-ai/whisper-large-v3-turbo-ggml/resolve/main/ggml-model.bin", lang: "he",
        title: "תמלול בעברית", blurb: "צעד אחרון: הורדת מנוע התמלול בעברית (1.6 ג'יגה, פעם אחת בלבד).", shrink: true, need: 2900 << 20, minSize: 1500 << 20)
    static let any = Model(file: "anylang.bin", url: "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-large-v3-turbo-q8_0.bin", lang: "auto",
        title: "תמלול בשפות אחרות", blurb: "לתמלול בשפות אחרות צריך הורדה נוספת (0.8 ג'יגה, פעם אחת בלבד).", shrink: false, need: 1000 << 20, minSize: 800 << 20)
    static func of(_ lang: String) -> Model { lang == "auto" ? any : hebrew }
    var path: URL { Paths.models.appendingPathComponent(file) }
    var ready: Bool { exists(path) }
    var part: URL { Paths.models.appendingPathComponent(file + ".part") }

    private var progress: ((Int, String) -> Void)?, done: ((Error?) -> Void)?, session: URLSession!, fails = 0, resume: Data?, last = -1
    func download(_ progress: @escaping (Int, String) -> Void, _ done: @escaping (Error?) -> Void) {
        let free = (try? Paths.base.resourceValues(forKeys: [.volumeAvailableCapacityForImportantUsageKey]))?.volumeAvailableCapacityForImportantUsage ?? Int64.max
        if free > 0 && free < need { done(Oops("אין מספיק מקום פנוי בדיסק. צריך כ-\(need >> 30) ג'יגה.")); return }
        self.progress = progress; self.done = done; fails = 0; last = -1
        session = URLSession(configuration: .default, delegate: self, delegateQueue: nil); go()
    }
    private func go() { (resume.map { session.downloadTask(withResumeData: $0) } ?? session.downloadTask(with: URL(string: url)!)).resume(); resume = nil }
    private func end(_ e: Error?) { session.finishTasksAndInvalidate(); done?(e); done = nil }
    func urlSession(_ s: URLSession, downloadTask: URLSessionDownloadTask, didWriteData: Int64, totalBytesWritten w: Int64, totalBytesExpectedToWrite t: Int64) {
        guard t > 0 else { return }; fails = 0
        let p = Int(w * 100 / t); if p != last { last = p; progress?(p, "מוריד: \(title)  \(w >> 20) מתוך \(t >> 20) מגה") }
    }
    func urlSession(_ s: URLSession, downloadTask: URLSessionDownloadTask, didFinishDownloadingTo loc: URL) {
        let code = (downloadTask.response as? HTTPURLResponse)?.statusCode ?? 0
        do {
            guard code == 200 || code == 206 else { throw Oops("ההורדה נחסמה (\(code)). ייתכן שהרשת חוסמת את האתר huggingface.co.") }
            remove(part); try FileManager.default.moveItem(at: loc, to: part)
            let h = try FileHandle(forReadingFrom: part); let magic = h.readData(ofLength: 4); try h.close()
            guard magic == Data([0x6c, 0x6d, 0x67, 0x67]), sizeOf(part) >= minSize else { remove(part); throw Oops("הקובץ שירד פגום, או שהרשת חוסמת את האתר. נסה שוב.") }
            if shrink {
                progress?(100, "מכין גרסה מהירה למחשב שלך, עוד רגע...")
                let small = Paths.models.appendingPathComponent(file + ".q8"); remove(small)
                let r = try? Engine.exec("whisper-quantize", [part.path, small.path, "q8_0"])
                if r?.0 == 0, sizeOf(small) > sizeOf(part) / 3 { remove(part); try FileManager.default.moveItem(at: small, to: path); end(nil); return }
                remove(small)
            }
            try FileManager.default.moveItem(at: part, to: path); end(nil)
        } catch { end(error) }
    }
    func urlSession(_ s: URLSession, task: URLSessionTask, didCompleteWithError e: Error?) {
        guard let e = e as NSError?, done != nil else { return }
        resume = e.userInfo[NSURLSessionDownloadTaskResumeData] as? Data; fails += 1
        if fails > 5 { end(Oops("אין חיבור לאתר ההורדה. בדוק את האינטרנט ולחץ שוב, ההורדה תמשיך מאותו מקום.")); return }
        DispatchQueue.global().asyncAfter(deadline: .now() + 3) { self.go() }
    }
}

// ---------- עדכון עצמי מ-GitHub ----------
enum Updater {
    static let site = "https://github.com/avieotok/keshev/releases/latest/download/"
    static var mine: String { Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String ?? "0" }
    static func newer(_ a: String, than b: String) -> Bool { a.compare(b, options: .numeric) == .orderedDescending }
    static func get(_ name: String) throws -> Data {
        var rq = URLRequest(url: URL(string: site + name)!, cachePolicy: .reloadIgnoringLocalAndRemoteCacheData, timeoutInterval: 60); rq.setValue("Keshev", forHTTPHeaderField: "User-Agent")
        var out: Result<Data, Error> = .failure(Oops("אין תשובה")); let sem = DispatchSemaphore(value: 0)
        URLSession.shared.dataTask(with: rq) { d, r, e in
            if let d = d, (r as? HTTPURLResponse)?.statusCode == 200 { out = .success(d) } else { out = .failure(e ?? Oops("הקובץ \(name) לא נמצא")) }
            sem.signal()
        }.resume(); sem.wait(); return try out.get()
    }
    // מוריד ובודק גרסה חדשה. מחזיר nil אם אין חדשה. לא נוגע עדיין באפליקציה המותקנת
    static func fetch() throws -> (String, URL)? {
        var kv: [String: String] = [:]
        for l in String(decoding: try get("update.txt"), as: UTF8.self).split(separator: "\n") { let p = l.split(separator: "=", maxSplits: 1); if p.count == 2 { kv[String(p[0])] = p[1].trimmingCharacters(in: .whitespaces) } }
        guard let v = kv["version"], let sha = kv["mac"], newer(v, than: mine) else { return nil }
        let zip = try get("Keshev-Mac.zip")
        guard SHA256.hash(data: zip).map({ String(format: "%02x", $0) }).joined() == sha else { throw Oops("קובץ העדכון לא תקין") }
        let z = Paths.temp.appendingPathComponent("update.zip"), dir = Paths.temp.appendingPathComponent("update"); remove(z); remove(dir); defer { remove(z) }
        try zip.write(to: z)
        guard try Engine.exec("/usr/bin/ditto", ["-x", "-k", z.path, dir.path]).0 == 0 else { throw Oops("קובץ העדכון לא נפתח") }
        let app = dir.appendingPathComponent("Keshev.app")
        let info = NSDictionary(contentsOf: app.appendingPathComponent("Contents/Info.plist"))
        guard info?["CFBundleIdentifier"] as? String == "il.avidan.keshev", info?["CFBundleShortVersionString"] as? String == v,
              try Engine.exec("/usr/bin/codesign", ["--verify", "--deep", "--strict", app.path]).0 == 0 else { throw Oops("קובץ העדכון פגום") }
        return (v, app)
    }
    // מחליף את האפליקציה. אם משהו נכשל, הגרסה הקודמת חוזרת למקומה
    static func swap(_ new: URL) throws {
        let fm = FileManager.default, cur = Bundle.main.bundleURL, old = Paths.temp.appendingPathComponent("old.app"); remove(old)
        try fm.moveItem(at: cur, to: old)
        do { try fm.moveItem(at: new, to: cur) } catch { try? fm.moveItem(at: old, to: cur); throw error }
    }
}

// ---------- מייל ----------
enum Mailer {
    static func subject(_ r: Rec) -> String { (r.hasText ? "תמלול שיחה" : "הקלטת שיחה") + (r.name == "" ? "" : " - " + r.name) + " " + r.day }
    static func body(_ r: Rec, _ note: String = "") -> String {
        "שיחה מתאריך \(r.day), אורך \(clock(r.length))\n" + (r.name == "" ? "" : "עם: \(r.name)\n") + note + "\n" + (r.hasText ? r.text : "(הקלטה בלבד, ללא תמלול)")
    }
    static func audio(_ r: Rec, _ s: Settings) -> (URL?, String) {
        guard s.attachAudio || !r.hasText else { return (nil, "") }
        let f = Paths.temp.appendingPathComponent(r.id + ".m4a"); remove(f)
        let x = try? Engine.exec("/usr/bin/afconvert", ["-f", "m4af", "-d", "aac", "-b", "32000", r.wav.path, f.path])
        if x?.0 == 0, exists(f), sizeOf(f) < 17 << 20 { return (f, "") }
        remove(f); return (nil, "(קובץ הקול לא צורף, והוא שמור במחשב)\n")
    }
    static func b64(_ d: Data) -> String { d.base64EncodedString(options: [.lineLength76Characters, .endLineWithCarriageReturn, .endLineWithLineFeed]) }
    static func mime(_ r: Rec, from: String, to: String, audio: URL?, note: String) throws -> Data {
        let esc = body(r, note).replacingOccurrences(of: "&", with: "&amp;").replacingOccurrences(of: "<", with: "&lt;").replacingOccurrences(of: ">", with: "&gt;")
        let html = "<div dir=\"rtl\" style=\"font:16px Arial;white-space:pre-wrap\">\(esc)</div>"
        // כותרת ארוכה בעברית מפוצלת לחלקים, לפי תקן המייל
        var words: [String] = [], cur = ""
        for ch in subject(r).filter({ !$0.isNewline }) { if (cur + String(ch)).utf8.count > 42 { words.append(cur); cur = "" }; cur.append(ch) }
        words.append(cur)
        let sub = words.map { "=?UTF-8?B?" + Data($0.utf8).base64EncodedString() + "?=" }.joined(separator: "\r\n ")
        let bd = "keshev-" + UUID().uuidString
        var m = "From: <\(from)>\r\nTo: <\(to)>\r\nSubject: \(sub)\r\nDate: \(Rec.fmt("EEE, dd MMM yyyy HH:mm:ss Z").string(from: Date()))\r\nMessage-ID: <\(UUID().uuidString)@keshev>\r\nMIME-Version: 1.0\r\n"
        m += "Content-Type: multipart/mixed; boundary=\"\(bd)\"\r\n\r\n--\(bd)\r\nContent-Type: text/html; charset=utf-8\r\nContent-Transfer-Encoding: base64\r\n\r\n\(b64(Data(html.utf8)))\r\n"
        if let a = audio { m += "--\(bd)\r\nContent-Type: audio/mp4; name=\"\(a.lastPathComponent)\"\r\nContent-Disposition: attachment; filename=\"\(a.lastPathComponent)\"\r\nContent-Transfer-Encoding: base64\r\n\r\n\(b64(try Data(contentsOf: a)))\r\n" }
        return Data((m + "--\(bd)--\r\n").utf8)
    }
    static func gmail(_ r: Rec, _ s: Settings, to: String, server: String = "smtps://smtp.gmail.com:465", pass: String? = nil) throws {
        let (a, note) = audio(r, s), eml = Paths.temp.appendingPathComponent("mail.eml"); defer { if let a = a { remove(a) }; remove(eml) }
        try mime(r, from: s.gmail, to: to, audio: a, note: note).write(to: eml)
        let pw = (pass ?? Secret.get()).filter { $0.isLetter || $0.isNumber }
        // הסיסמה עוברת בערוץ פנימי ולא מופיעה ברשימת התהליכים
        let (code, log) = try Engine.exec("/usr/bin/curl", ["-sS", "--max-time", "240", "-K", "-", "--url", server, "--mail-from", s.gmail, "--mail-rcpt", to, "--upload-file", eml.path], stdin: "user = \"\(s.gmail):\(pw)\"\n")
        if code == 67 { throw Oops("Gmail לא קיבל את הסיסמה. בהגדרות צריך סיסמת אפליקציה (16 אותיות), לא הסיסמה הרגילה.") }
        if code != 0 { throw Oops("המייל לא נשלח: " + log.suffix(200)) }
    }
    static func valid(_ a: String) -> Bool { a.range(of: "^[A-Za-z0-9._%+-]+@[A-Za-z0-9-]+(\\.[A-Za-z0-9-]+)+$", options: .regularExpression) != nil }
    static func question(_ r: Rec) -> String {
        """
        לפניך תמלול אוטומטי של שיחה שהייתה לי במשרד. לא הבנתי את כל מה שנאמר, וייתכן שיש טעויות תמלול.
        ענה בעברית פשוטה וקצרה:
        1. על מה הייתה השיחה, בשתי שורות
        2. מה האדם ביקש ממני או רצה
        3. מה סוכם, כולל תאריכים, כמויות, שמות ומספרים
        4. מה אני צריך לעשות עכשיו
        5. מה לא ברור בתמלול ומה כדאי לברר איתו. אל תנחש: ציין מה לא בטוח.
        אם יש חלקים בשפה אחרת, תרגם אותם לעברית.

        --- תחילת התמלול ---
        \(body(r))
        --- סוף התמלול ---
        """
    }
}
