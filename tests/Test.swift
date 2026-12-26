import Foundation
@main enum T {
    static func main() throws {
        Paths.ensure()
        assert(Engine.parse("1\n00:00:01,000 --> x\n שלום\n\n2\n01:02:03,000 --> x\nכן\n") == "[00:01] שלום\n[01:02:03] כן")
        let r = Rec(id: "2026-12-26_18-40-05"), src = URL(fileURLWithPath: CommandLine.arguments[1])
        remove(r.wav); try FileManager.default.copyItem(at: src, to: r.wav); r.setName("משה מהלוגיסטיקה")
        let sem = DispatchSemaphore(value: 0); var err: Error?
        let m = Model.hebrew
        if !m.ready { m.download({ p, t in if p % 25 == 0 { print(t) } }) { e in err = e; sem.signal() }; sem.wait() }
        if let e = err { print("DOWNLOAD FAIL", e.localizedDescription); exit(1) }
        print("model size", sizeOf(m.path))
        let t0 = Date(); let txt = try Engine.transcribe(r, m) { _ in }
        print("RESULT", txt, "len", r.length, "took", Date().timeIntervalSince(t0)); try r.setText(txt)
        guard txt.contains("ארגזים") || txt.contains("שלישי") else { print("BAD TEXT"); exit(1) }
        var s = Settings(); s.gmail = "me@example.com"
        try Mailer.gmail(r, s, to: "you@example.com", server: "smtp://127.0.0.1:2525", pass: "abcd efgh"); print("MAIL OK")
    }
}
