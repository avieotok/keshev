import Foundation
@main enum T {
    static func main() throws {
        Paths.ensure()
        // הגדרות מגרסה קודמת חייבות להיטען
        let old = #"{"rec":{"code":1,"mods":2,"name":"X"},"open":{"code":3,"mods":4,"name":"Y"},"language":"he","maxMinutes":30,"mailTo":"a@b.co","gmail":"","hasPass":false,"attachAudio":true,"autoMail":false,"atLogin":true}"#
        try old.write(to: Paths.settings, atomically: true, encoding: .utf8)
        guard Settings.load().mailTo == "a@b.co", !Settings.load().onlyRecord else { print("BAD settings"); exit(1) }
        var ns = Settings(); ns.onlyRecord = true; ns.save(); guard Settings.load().onlyRecord else { print("BAD only"); exit(1) }; remove(Paths.settings); print("SETTINGS OK")
        assert(Engine.parse("1\n00:00:01,000 --> x\n שלום\n\n2\n01:02:03,000 --> x\nכן\n") == "[00:01] שלום\n[1:02:03] כן")
        guard Engine.parse("1\n00:00:01,000 --> x\nהי\n", 65) == "[01:06] הי" else { print("BAD offset"); exit(1) }
        let r = Rec(id: "2026-12-26_18-40-05"), src = URL(fileURLWithPath: CommandLine.arguments[1])
        remove(r.wav); try FileManager.default.copyItem(at: src, to: r.wav); r.setName("משה מהלוגיסטיקה")
        let sem = DispatchSemaphore(value: 0); var err: Error?
        let m = Model.hebrew
        if !m.ready { m.download({ p, t in if p % 25 == 0 { print(t) } }) { e in err = e; sem.signal() }; sem.wait() }
        if let e = err { print("DOWNLOAD FAIL", e.localizedDescription); exit(1) }
        print("model size", sizeOf(m.path))
        guard Mailer.body(r).contains("ללא תמלול"), Mailer.audio(r, Settings()).0 != nil else { print("BAD only mail"); exit(1) }
        let t0 = Date(); let txt = try Engine.transcribe(r, m) { _ in }
        print("RESULT", txt, "len", r.length, "took", Date().timeIntervalSince(t0)); try r.setText(txt)
        guard txt.contains("ארגזים") || txt.contains("שלישי") else { print("BAD TEXT"); exit(1) }
        let n = Int(r.length * 16000), c = try Wav.cut(r.wav, 0..<n)
        let a = try Engine.transcribe(r, m, part: 0..<c) { _ in }, b = try Engine.transcribe(r, m, part: c..<n) { _ in }
        print("LIVE cut \(Double(c) / 16000)\n" + a + "\n" + b); guard (a + b).contains("ארגזים") else { exit(1) }
        var s = Settings(); s.gmail = "me@example.com"
        try Mailer.gmail(r, s, to: "you@example.com", server: "smtp://127.0.0.1:2525", pass: "abcd efgh"); print("MAIL OK")
    }
}
