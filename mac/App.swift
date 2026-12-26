import AppKit
import AVFoundation
import Carbon.HIToolbox
import SwiftUI
import UserNotifications

extension Color {
    init(_ r: Int, _ g: Int, _ b: Int) { self.init(.sRGB, red: Double(r) / 255, green: Double(g) / 255, blue: Double(b) / 255) }
    static let teal2 = Color(0, 121, 140), deep = Color(0, 78, 100), coral = Color(232, 72, 85), sun = Color(255, 200, 60), ink = Color(22, 45, 56),
        pale = Color(232, 246, 248), mint = Color(30, 150, 100), violet = Color(112, 72, 190), soft = Color(90, 115, 125)
}
func openURL(_ s: String) { if let u = URL(string: s) { NSWorkspace.shared.open(u) } }
func copyText(_ s: String) { NSPasteboard.general.clearContents(); NSPasteboard.general.setString(s, forType: .string) }
func ask(_ title: String, _ text: String, yes: String, no: String? = "ביטול") -> Bool {
    let a = NSAlert(); a.messageText = title; a.informativeText = text; a.addButton(withTitle: yes); if let n = no { a.addButton(withTitle: n) }
    NSApp.activate(ignoringOtherApps: true); return a.runModal() == .alertFirstButtonReturn
}

// הלב של האפליקציה: רץ ברקע ומקשיב לקיצור המקשים
final class Hub: ObservableObject {
    @Published var set = Settings.load()
    @Published var recs: [Rec] = []
    @Published var selected: String?
    @Published var recording = false
    @Published var elapsed = 0.0
    @Published var level = 0
    @Published var busyID: String?
    @Published var busyPercent = 0
    @Published var waiting: [(Rec, String)] = []
    @Published var failed: [String: String] = [:]
    @Published var downloading: Model?
    @Published var setupText = ""
    @Published var setupPercent = 0
    @Published var notice = ""
    @Published var info = ""
    @Published var textVersion = 0
    @Published var sending = false
    @Published var showSettings = false
    @Published var playing = false
    @Published var live: Rec?            // השיחה שמתומללת תוך כדי הקלטה
    @Published var liveText = ""
    private var livePos = 0
    private var liveBusy = false
    let mic = Recorder()
    var icon: () -> Void = {}
    private var timer: Timer?, quietWarned = false, player: AVAudioPlayer?, playTimer: Timer?

    // ---- עדכון עצמי: מוריד ברקע, ומחליף רק כשלא מקליטים, לא מתמללים והחלון סגור ----
    var windowOpen: () -> Bool = { false }
    private var staged: (String, URL)?, checking = false, lastCheck = Date.distantPast
    func updateTick() {
        if let (v, app) = staged {
            guard !mic.active, live == nil, !liveBusy, busyID == nil, downloading == nil, !sending, !playing, !windowOpen() else { return }
            staged = nil
            do { try Updater.swap(app) } catch { warn("גרסה \(v) מוכנה, אבל המק לא הרשה להתקין אותה לבד. הורד אותה מהדף avieotok.github.io/keshev"); set.autoUpdate = false; set.save(); return }
            let c = NSWorkspace.OpenConfiguration(); c.createsNewApplicationInstance = true; c.activates = false; c.arguments = ["--background"]
            NSWorkspace.shared.openApplication(at: Bundle.main.bundleURL, configuration: c) { _, _ in DispatchQueue.main.async { NSApp.terminate(nil) } }
        } else if set.autoUpdate && Date().timeIntervalSince(lastCheck) > 6 * 3600 { checkUpdate(false) }
    }
    func checkUpdate(_ byHand: Bool) {
        guard !checking, staged == nil else { if byHand { warn("העדכון כבר ירד. הוא יותקן כשהחלון סגור.") }; return }
        let p = Bundle.main.bundlePath; guard p.hasPrefix("/Applications/") || p.hasPrefix(NSHomeDirectory() + "/Applications/") else { return }
        checking = true; lastCheck = Date()
        DispatchQueue.global(qos: .utility).async {
            let r = Result { try Updater.fetch() }
            DispatchQueue.main.async {
                self.checking = false
                switch r {
                case .success(let s?): self.staged = s; if byHand { self.warn("גרסה \(s.0) ירדה. היא תותקן לבד כשהחלון סגור.") }; self.updateTick()
                case .success(nil): if byHand { self.warn("יש לך את הגרסה האחרונה (\(Updater.mine)).") }
                case .failure(let e): if byHand { self.warn("לא ניתן לבדוק עדכונים: " + e.localizedDescription) }
                }
            }
        }
    }

    func refresh() {
        recs = Rec.all().filter { $0 != mic.current || $0 == live }
        if selected == nil || !recs.contains(where: { $0.id == selected }) { selected = recs.first?.id }
    }
    var current: Rec? { recs.first { $0.id == selected } }

    func toggle() {
        if mic.active { finish(nil); return }
        switch AVCaptureDevice.authorizationStatus(for: .audio) {
        case .authorized: begin()
        case .notDetermined: AVCaptureDevice.requestAccess(for: .audio) { ok in DispatchQueue.main.async { if ok { self.begin() } else { self.micDenied() } } }
        default: micDenied()
        }
    }
    func micDenied() { warn("אין הרשאה למיקרופון. פתח הגדרות מערכת > פרטיות ואבטחה > מיקרופון, והפעל את Keshev.") }
    private func begin() {
        stopPlay(); notice = ""; quietWarned = false
        do { try mic.start() } catch { warn(error.localizedDescription); return }
        recording = true; elapsed = 0; icon()
        if !set.onlyRecord, Model.of(set.language).ready, let r = mic.current {
            live = r; liveText = ""; livePos = 0; refresh(); selected = r.id
        }
        timer = Timer.scheduledTimer(withTimeInterval: 0.2, repeats: true) { [weak self] _ in self?.tick() }
        RunLoop.main.add(timer!, forMode: .common)
    }
    private func tick() {
        elapsed = Date().timeIntervalSince(mic.started); level = mic.level; pumpLive()
        if Date().timeIntervalSince(mic.lastData) > 5 { finish("המיקרופון התנתק. מה שהוקלט עד עכשיו נשמר."); return }
        if elapsed >= Double(set.maxMinutes * 60) { finish(nil); return }
        if !quietWarned && elapsed > 4 && mic.peak < 8 { quietWarned = true; warn("ההקלטה פועלת אבל לא נשמע כלום. בדוק שהמיקרופון מחובר ולא מושתק.") }
    }
    func finish(_ err: String?) {
        timer?.invalidate(); timer = nil
        let r = mic.stop(); recording = false; icon()
        if let e = err { warn(e) }
        guard let r = r else { return }
        if r.length < 1 { live = nil; r.delete(); refresh(); pump(); return } // לחיצה כפולה בטעות
        if set.onlyRecord { r.setOnly(true) }
        refresh(); selected = r.id
        if live == r { pumpLive() } else if !set.onlyRecord { enqueue(r, set.language) }
    }
    func warn(_ t: String) {
        notice = t; icon()
        let c = UNMutableNotificationContent(); c.title = "קשב"; c.body = t
        UNUserNotificationCenter.current().add(UNNotificationRequest(identifier: UUID().uuidString, content: c, trigger: nil))
    }

    // ---- תמלול חי: כל פעם לוקח את כל מה שהוקלט מאז הקטע הקודם, כך שגם מחשב איטי לא נתקע ----
    func pumpLive() {
        guard let r = live, !liveBusy, busyID == nil else { return }
        let total = recording ? mic.recorded : Int(r.length * 16000), from = livePos, done = !recording
        if !done && total - from < 16000 * (from == 0 ? 6 : 10) { return }
        if done && total - from < 8000 { endLive(r); return }
        liveBusy = true; let m = Model.of(set.language)
        DispatchQueue.global(qos: .userInitiated).async {
            let res = Result { () throws -> (Int, String) in
                let end = done ? total : try Wav.cut(r.wav, from..<total)
                return (end, try Engine.transcribe(r, m, part: from..<end) { _ in })
            }
            DispatchQueue.main.async {
                self.liveBusy = false
                guard self.live == r else { self.pump(); self.pumpLive(); return }
                switch res {
                case .success(let (end, t)):
                    self.livePos = end; if t != "" { self.liveText += (self.liveText == "" ? "" : "\n") + t }
                    self.pumpLive()
                case .failure: // לא הצליח תוך כדי: מתמללים את כל השיחה בסוף
                    self.live = nil; self.refresh(); if !self.recording { self.enqueue(r, self.set.language) }
                }
            }
        }
    }
    private func endLive(_ r: Rec) {
        let t = liveText == "" ? "(לא זוהה דיבור בהקלטה)" : liveText
        live = nil; saved(r, t); refresh(); pump()
    }
    private func saved(_ r: Rec, _ t: String) {
        guard exists(r.wav) else { return }
        do { try r.setText(t); textVersion += 1 } catch { failed[r.id] = error.localizedDescription }
        if set.autoMail && set.gmailReady && set.mailTo != "" { send(r, set.mailTo) }
    }
    // ---- תור תמלול ----
    func enqueue(_ r: Rec, _ lang: String) {
        if busyID == r.id || waiting.contains(where: { $0.0 == r }) { return }
        failed[r.id] = nil; r.setOnly(false); waiting.append((r, lang)); pump()
    }
    func setOnly(_ v: Bool) {
        set.onlyRecord = v; set.save()
        if v { waiting.forEach { $0.0.setOnly(true) }; waiting = []
            if let r = live { live = nil; if !recording { r.setOnly(true) }; refresh() }
        }
    }
    func pump() {
        guard busyID == nil, live == nil, !liveBusy, let i = waiting.firstIndex(where: { Model.of($0.1).ready }) else { return }
        let (r, lang) = waiting.remove(at: i); busyID = r.id; busyPercent = 0
        DispatchQueue.global(qos: .utility).async {
            let res = Result { try Engine.transcribe(r, Model.of(lang)) { p in DispatchQueue.main.async { if self.busyID == r.id { self.busyPercent = p } } } }
            DispatchQueue.main.async {
                self.busyID = nil
                switch res {
                case .failure(let e): self.failed[r.id] = e.localizedDescription; self.warn("התמלול לא הצליח. אפשר לנסות שוב מתוך חלון השיחות.")
                case .success(let t):
                    self.saved(r, t)
                }
                self.pumpLive(); self.pump()
            }
        }
    }
    func status(_ r: Rec) -> (String, Color) {
        if live == r { return (recording ? "מקליט ומתמלל" : "מסיים תמלול...", .violet) }
        if busyID == r.id { return ("מתמלל... \(busyPercent)%", .violet) }
        if waiting.contains(where: { $0.0 == r }) { return ("ממתין לתמלול", .violet) }
        if failed[r.id] != nil { return ("התמלול נכשל", .coral) }
        return r.hasText ? ("תומלל", .mint) : (r.only ? "הקלטה בלבד" : "לא תומלל", .soft)
    }
    var wanted: Model? {
        if let d = downloading { return d }
        if !set.onlyRecord && !Model.of(set.language).ready { return Model.of(set.language) }
        return waiting.contains { !Model.of($0.1).ready } ? waiting.map { Model.of($0.1) }.first { !$0.ready } : nil
    }
    func download(_ m: Model) {
        guard downloading == nil else { return }
        downloading = m; setupText = "מתחבר..."; setupPercent = 0
        m.download({ p, t in DispatchQueue.main.async { self.setupPercent = p; self.setupText = t } }) { e in
            DispatchQueue.main.async { self.downloading = nil; self.setupText = e?.localizedDescription ?? ""; self.pump() }
        }
    }

    // ---- פעולות ----
    func stopPlay() { player?.stop(); player = nil; playTimer?.invalidate(); playing = false }
    func play(_ r: Rec) {
        if playing { stopPlay(); return }
        guard let p = try? AVAudioPlayer(contentsOf: r.wav), p.play() else { info = "לא ניתן להשמיע את ההקלטה."; return }
        player = p; playing = true
        playTimer = Timer.scheduledTimer(withTimeInterval: 0.3, repeats: true) { [weak self] _ in if self?.player?.isPlaying != true { self?.stopPlay() } }
    }
    func analyze(_ r: Rec) { copyText(Mailer.question(r)); openURL("https://claude.ai/new"); info = "נפתח Claude. לחץ שם ⌘V ואז Enter." }
    func send(_ r: Rec, _ to: String) {
        let s = set
        if s.gmailReady {
            sending = true; info = "שולח..."
            DispatchQueue.global().async {
                let res = Result { try Mailer.gmail(r, s, to: to) }
                DispatchQueue.main.async {
                    self.sending = false
                    switch res { case .success: self.info = "המייל נשלח אל " + to
                    case .failure(let e): self.info = ""; self.warn(e.localizedDescription) }
                }
            }
            return
        }
        let (a, note) = Mailer.audio(r, s); var items: [Any] = [Mailer.body(r, note)]; if let a = a { items.append(a) }
        if let sv = NSSharingService(named: .composeEmail), sv.canPerform(withItems: items) {
            sv.recipients = [to]; sv.subject = Mailer.subject(r); sv.perform(withItems: items); info = "נפתחה טיוטת מייל. לחץ שם על שלח."
        } else {
            if r.hasText { copyText(Mailer.body(r)) } else { NSWorkspace.shared.activateFileViewerSelecting([r.wav]) }
            var c = URLComponents(); c.scheme = "mailto"; c.path = to; c.queryItems = [URLQueryItem(name: "subject", value: Mailer.subject(r))]
            if let u = c.url { NSWorkspace.shared.open(u) }
            info = r.hasText ? "נפתח מייל חדש. לחץ בתוכו ⌘V כדי להדביק את התמלול." : "נפתח מייל חדש. גרור אליו את קובץ ההקלטה המסומן."
        }
    }
    func clear(_ r: Rec, _ busy: Bool) {
        let others = recs.filter { $0 != live }
        let a = NSAlert(); a.messageText = "מה לנקות?"
        a.informativeText = busy ? "השיחה הזאת עדיין מתומללת, ולכן אי אפשר למחוק רק אותה כרגע." : ""
        if !busy { a.addButton(withTitle: "רק את \(r.title)") }
        if !others.isEmpty { a.addButton(withTitle: "את כל השיחות (\(others.count))") }
        a.addButton(withTitle: "ביטול")
        let x = a.runModal().rawValue - NSApplication.ModalResponse.alertFirstButtonReturn.rawValue, all = busy ? 0 : 1
        if !busy && x == 0 { delete(r) }
        else if x == all && !others.isEmpty {
            // ביטול הוא ברירת המחדל, כדי שלא יימחק הכל בלחיצת Enter
            let c = NSAlert(); c.alertStyle = .critical; c.messageText = "למחוק את כל \(others.count) השיחות?"
            c.informativeText = "כל ההקלטות והתמלולים במחשב הזה יימחקו לתמיד, ולא יהיה אפשר לשחזר אותם."
            c.addButton(withTitle: "ביטול"); c.addButton(withTitle: "מחק הכל")
            guard c.runModal() == .alertSecondButtonReturn else { return }
            stopPlay(); waiting = []; failed = [:]; others.forEach { $0.delete() }; selected = nil; refresh()
        }
    }
    func delete(_ r: Rec) {
        guard busyID != r.id, ask("למחוק את \(r.title)?", "ההקלטה והתמלול יימחקו לתמיד.", yes: "מחק") else { return }
        stopPlay(); waiting.removeAll { $0.0 == r }; failed[r.id] = nil; r.delete(); selected = nil; refresh()
    }
}

// ---------- מסך ----------
struct Pill: View {
    let t: String, c: Color; var w: CGFloat? = nil, h: CGFloat = 36, big = false; let act: () -> Void
    @Environment(\.isEnabled) var on
    var body: some View {
        Button(action: act) {
            Text(t).font(.system(size: big ? 17 : 14, weight: .bold)).foregroundColor(.white).lineLimit(1).fixedSize().padding(.horizontal, 14)
                .frame(width: w, height: h).background(RoundedRectangle(cornerRadius: 10).fill(on ? c : Color(178, 196, 202))).contentShape(Rectangle())
        }.buttonStyle(.plain)
    }
}
struct Logo: View {
    let live: Bool
    var body: some View {
        Image(systemName: "mic.fill").font(.system(size: 30, weight: .bold)).foregroundColor(live ? .white : .deep)
            .frame(width: 56, height: 56).background(RoundedRectangle(cornerRadius: 15).fill(live ? Color.coral : Color.sun))
    }
}
struct MainView: View {
    @ObservedObject var hub: Hub
    @State private var text = ""
    @State private var name = ""
    @State private var shown: String?
    @State private var askMail = false
    @State private var mailTo = ""
    @State private var mailBad = false

    var body: some View {
        VStack(spacing: 0) {
            header
            if hub.notice != "" { bar(hub.notice, Color(255, 225, 222)) { Pill(t: "הבנתי", c: .coral) { hub.notice = ""; hub.icon() } } }
            if let m = hub.wanted {
                bar(hub.setupText != "" ? hub.setupText : m.blurb, Color(255, 243, 205), hub.downloading != nil ? hub.setupPercent : nil) {
                    Pill(t: hub.downloading != nil ? "מוריד..." : hub.setupText != "" ? "נסה שוב" : "הורד עכשיו", c: .mint) { hub.download(m) }.disabled(hub.downloading != nil)
                }
            }
            HStack(spacing: 0) { side; if let r = hub.current { detail(r) } else { empty } }
        }
        .frame(minWidth: 860, minHeight: 500).background(Color.white).foregroundColor(.ink)
        .environment(\.layoutDirection, .rightToLeft).environment(\.colorScheme, .light)
        .onAppear { load() }
        .onChange(of: hub.selected) { _ in save(); hub.stopPlay(); hub.info = ""; load() }
        .onChange(of: hub.textVersion) { _ in if let r = hub.current, r.id == shown { text = r.text } }
        .sheet(isPresented: $hub.showSettings) { SettingsView(hub: hub) }
        .sheet(isPresented: $askMail) { mailSheet }
    }
    var header: some View {
        HStack(spacing: 14) {
            Logo(live: hub.recording)
            VStack(alignment: .leading, spacing: 2) {
                Text("קשב").font(.system(size: 27, weight: .bold)).foregroundColor(.white)
                Text(hub.recording ? (hub.live != nil ? "מקליט ומתמלל  " : "מקליט עכשיו  ") + clock(hub.elapsed) : hub.busyID != nil ? "מתמלל שיחה  \(hub.busyPercent)%" : "מוכן. להתחלה ולעצירה: \(hub.set.rec.name)  או  Ctrl+Shift+R")
                    .font(.system(size: 14)).foregroundColor(hub.recording ? .sun : Color(215, 240, 244))
            }
            Spacer()
            if hub.recording {
                HStack(alignment: .bottom, spacing: 3) {
                    ForEach(0..<12, id: \.self) { i in
                        Rectangle().fill(Double(i) < sqrt(Double(hub.level) / 32768) * 19 ? Color.sun : Color.white.opacity(0.25)).frame(width: 6, height: CGFloat(8 + i * 3))
                    }
                }
            }
            Pill(t: hub.recording ? "עצור הקלטה" : "התחל הקלטה", c: hub.recording ? .mint : .coral, w: 200, h: 50, big: true) { hub.toggle() }
        }.padding(.horizontal, 18).frame(height: 86).background(LinearGradient(colors: [.teal2, .deep], startPoint: .leading, endPoint: .trailing))
    }
    func bar<B: View>(_ t: String, _ c: Color, _ p: Int? = nil, @ViewBuilder _ b: () -> B) -> some View {
        HStack(spacing: 14) {
            VStack(alignment: .leading, spacing: 5) {
                Text(t).font(.system(size: 14, weight: .semibold)).fixedSize(horizontal: false, vertical: true)
                if let p = p { ProgressView(value: Double(p), total: 100) }
            }
            Spacer(); b()
        }.padding(.horizontal, 18).padding(.vertical, 11).background(c)
    }
    var side: some View {
        VStack(spacing: 8) {
            ScrollView {
                VStack(spacing: 7) {
                    ForEach(hub.recs) { r in
                        let sel = r.id == hub.selected, st = hub.status(r)
                        Button { hub.selected = r.id } label: {
                            VStack(alignment: .leading, spacing: 4) {
                                Text(r.title).font(.system(size: 15, weight: .bold)).lineLimit(1)
                                HStack { Text(r.day + "   " + clock(r.length)).foregroundColor(sel ? Color(215, 240, 244) : .soft); Spacer(); Text(st.0).foregroundColor(sel ? .sun : st.1) }.font(.system(size: 12))
                            }.padding(10).frame(maxWidth: .infinity, alignment: .leading).foregroundColor(sel ? .white : .ink)
                                .background(RoundedRectangle(cornerRadius: 9).fill(sel ? Color.teal2 : .white)).contentShape(Rectangle())
                        }.buttonStyle(.plain)
                    }
                }
            }
            Toggle("הקלטה בלבד, בלי תמלול", isOn: Binding(get: { hub.set.onlyRecord }, set: { hub.setOnly($0) })).font(.system(size: 14, weight: .bold)).padding(.vertical, 3)
            HStack { Pill(t: "הגדרות", c: .deep) { save(); hub.showSettings = true }; Pill(t: "תיקיית הקבצים", c: .soft) { NSWorkspace.shared.open(Paths.recordings) } }
        }.padding(9).frame(width: 285).background(Color.pale)
    }
    var empty: some View {
        Text("עדיין אין שיחות.\n\nלחץ \(hub.set.rec.name) או Ctrl+Shift+R\nכדי להתחיל להקליט, ולחץ שוב כדי לעצור.").font(.system(size: 18)).multilineTextAlignment(.center).foregroundColor(.soft).frame(maxWidth: .infinity, maxHeight: .infinity)
    }
    func detail(_ r: Rec) -> some View {
        let has = r.hasText, live = hub.live == r, busy = hub.busyID == r.id || live
        return VStack(alignment: .leading, spacing: 9) {
            HStack { Text("עם מי דיברתי:").font(.system(size: 14, weight: .bold)); TextField("", text: $name).textFieldStyle(.roundedBorder).font(.system(size: 15)).onChange(of: name) { _ in save() } }
            HStack(spacing: 6) {
                Pill(t: "נתח עם Claude", c: .violet) { save(); hub.analyze(r) }.disabled(!has)
                Pill(t: "שלח במייל", c: .teal2) { save(); mailTo = hub.set.mailTo; mailBad = false; askMail = true }.disabled(hub.sending || live)
                Pill(t: hub.playing ? "עצור" : "השמע", c: .mint) { hub.play(r) }.disabled(hub.recording)
                Pill(t: "העתק", c: .deep) { save(); copyText(Mailer.body(r)); hub.info = "הטקסט הועתק." }.disabled(!has)
                Pill(t: has ? "תמלל שוב" : "תמלל", c: .soft) { again(r) }.disabled(busy)
                Pill(t: "נקה", c: .coral) { hub.clear(r, busy) }
            }
            if live {
                ScrollViewReader { sc in
                    ScrollView {
                        VStack(alignment: .leading, spacing: 8) {
                            Text(hub.liveText == "" ? "מקשיב... הטקסט יופיע כאן תוך כדי השיחה." : hub.liveText).font(.system(size: 16)).foregroundColor(hub.liveText == "" ? .soft : .ink).frame(maxWidth: .infinity, alignment: .leading)
                            Color.clear.frame(height: 1).id("end")
                        }.padding(10)
                    }.onChange(of: hub.liveText) { _ in sc.scrollTo("end") }
                }.frame(maxWidth: .infinity, maxHeight: .infinity).overlay(RoundedRectangle(cornerRadius: 6).stroke(Color.violet, lineWidth: 2))
            } else {
              TextEditor(text: $text).font(.system(size: 16)).disabled(!has || busy).padding(5).overlay(RoundedRectangle(cornerRadius: 6).stroke(Color.soft.opacity(0.4)))
                .onChange(of: text) { _ in save() }
            }
            Text(hub.failed[r.id] ?? (hub.info != "" ? hub.info : live ? "התמלול רץ תוך כדי השיחה." : busy ? "מתמלל עכשיו. אפשר להמשיך לעבוד כרגיל." : has ? "" : r.only ? "הקלטה בלבד. אם תרצה תמלול, לחץ על תמלל." : "התמלול יתחיל לבד כשיגיע התור.")).font(.system(size: 13)).foregroundColor(.soft).lineLimit(2)
        }.padding(14).frame(maxWidth: .infinity, maxHeight: .infinity)
    }
    var mailSheet: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text(mailBad ? "הכתובת לא תקינה, נסה שוב" : "לאיזו כתובת לשלוח?").font(.system(size: 17, weight: .bold)).foregroundColor(mailBad ? .coral : .ink)
            TextField("", text: $mailTo).textFieldStyle(.roundedBorder).font(.system(size: 15)).environment(\.layoutDirection, .leftToRight)
            HStack {
                Pill(t: "שלח", c: .teal2, w: 110) {
                    let t = mailTo.trimmingCharacters(in: .whitespaces)
                    if Mailer.valid(t), let r = hub.current { askMail = false; hub.send(r, t) } else { mailBad = true }
                }
                Spacer(); Pill(t: "ביטול", c: .soft) { askMail = false }
            }
        }.padding(20).frame(width: 420).background(Color.white).environment(\.layoutDirection, .rightToLeft).environment(\.colorScheme, .light)
    }
    func again(_ r: Rec) {
        let a = NSAlert(); a.messageText = "באיזו שפה לתמלל?"; if r.hasText { a.informativeText = "התמלול הקיים, כולל תיקונים שעשית, יוחלף בחדש." }
        a.addButton(withTitle: "עברית"); a.addButton(withTitle: "שפה אחרת"); a.addButton(withTitle: "ביטול")
        let x = a.runModal(); if x == .alertFirstButtonReturn { hub.enqueue(r, "he") } else if x == .alertSecondButtonReturn { hub.enqueue(r, "auto") }
    }
    func load() { let r = hub.current; shown = nil; text = r?.text ?? ""; name = r?.name ?? ""; DispatchQueue.main.async { shown = r?.id } }
    func save() {
        guard let id = shown else { return }; let r = Rec(id: id); guard exists(r.wav) else { return }
        let n = name.trimmingCharacters(in: .whitespacesAndNewlines); if n != r.name { r.setName(n); hub.objectWillChange.send() }
        if r.hasText && hub.busyID != id && text != r.text { try? r.setText(text) }
    }
}

struct KeyField: View {
    @Binding var key: HotKey
    @State private var mon: Any?
    @State private var hint = ""
    var body: some View {
        Button(mon != nil ? (hint != "" ? hint : "לחץ עכשיו על המקשים...") : key.name) {
            if mon != nil { end(); return }
            hint = ""
            mon = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { e in
                if e.keyCode == 53 { end(); return nil }
                let f = e.modifierFlags; var m: UInt32 = 0, n = ""
                if f.contains(.control) { m |= UInt32(controlKey); n += "Ctrl+" }; if f.contains(.option) { m |= UInt32(optionKey); n += "Option+" }
                if f.contains(.shift) { m |= UInt32(shiftKey); n += "Shift+" }; if f.contains(.command) { m |= UInt32(cmdKey); n += "Cmd+" }
                let fn: [UInt16: String] = [122: "F1", 120: "F2", 99: "F3", 118: "F4", 96: "F5", 97: "F6", 98: "F7", 100: "F8", 101: "F9", 109: "F10", 103: "F11", 111: "F12", 105: "F13", 107: "F14", 113: "F15"]
                if fn[e.keyCode] == nil && m & ~UInt32(shiftKey) == 0 { hint = "הוסף גם Ctrl או Option"; return nil }
                key = HotKey(code: UInt32(e.keyCode), mods: m, name: n + (fn[e.keyCode] ?? (e.keyCode == 49 ? "Space" : (e.characters(byApplyingModifiers: []) ?? "?").uppercased())))
                end(); return nil
            }
        }.frame(width: 230).onDisappear { end() }
    }
    func end() { if let m = mon { NSEvent.removeMonitor(m) }; mon = nil }
}
struct SettingsView: View {
    @ObservedObject var hub: Hub
    @State private var s = Settings()
    @State private var pass = ""
    @State private var err = ""
    func title(_ t: String) -> some View { Text(t).font(.system(size: 15, weight: .bold)).foregroundColor(.teal2).padding(.top, 5) }
    func row<V: View>(_ t: String, @ViewBuilder _ v: () -> V) -> some View { HStack { Text(t); Spacer(); v() } }
    var body: some View {
        VStack(alignment: .leading, spacing: 9) {
            title("קיצורי מקשים (לחץ על הכפתור ואז על המקשים)")
            row("התחלה ועצירה של הקלטה") { KeyField(key: $s.rec) }
            row("פתיחת חלון השיחות") { KeyField(key: $s.open) }
            Text("תמיד עובדים גם: Ctrl+Shift+R להקלטה, Ctrl+Shift+E לחלון.").font(.system(size: 12)).foregroundColor(.soft)
            title("הקלטה ותמלול")
            row("שפת השיחות") { Picker("", selection: $s.language) { Text("עברית").tag("he"); Text("שפה אחרת (זיהוי אוטומטי)").tag("auto") }.labelsHidden().frame(width: 230) }
            row("עצירה אוטומטית אם שכחתי") { Picker("", selection: $s.maxMinutes) { ForEach([15, 30, 60, 120, 180], id: \.self) { Text("\($0) דקות").tag($0) } }.labelsHidden().frame(width: 230) }
            Toggle("הפעל לבד כשהמחשב נדלק", isOn: $s.atLogin)
            Toggle("עדכן את קשב לבד (גרסה \(Updater.mine))", isOn: $s.autoUpdate)
            title("מייל")
            Group {
                row("שלח תמיד אל") { TextField("", text: $s.mailTo).frame(width: 260) }
                Toggle("צרף גם את קובץ הקול", isOn: $s.attachAudio)
                row("ה-Gmail שלי") { TextField("", text: $s.gmail).frame(width: 260) }
                row("סיסמת אפליקציה של Gmail") { SecureField(s.hasPass ? "שמורה" : "", text: $pass).frame(width: 260) }
                Button("איפה משיגים סיסמת אפליקציה? לחץ כאן") { openURL("https://myaccount.google.com/apppasswords") }.buttonStyle(.link)
                Toggle("שלח מייל לבד בסוף כל תמלול", isOn: $s.autoMail)
            }
            if err != "" { Text(err).foregroundColor(.coral).font(.system(size: 13, weight: .bold)) }
            HStack { Pill(t: "שמור", c: .mint, w: 120) { save() }; Spacer(); Pill(t: "ביטול", c: .soft) { hub.showSettings = false } }.padding(.top, 6)
        }.textFieldStyle(.roundedBorder).font(.system(size: 14)).padding(20).frame(width: 540).background(Color.white).foregroundColor(.ink)
            .environment(\.layoutDirection, .rightToLeft).environment(\.colorScheme, .light).onAppear { s = hub.set; Keys.suspend() }.onDisappear { Keys.bind(hub) }
    }
    func save() {
        s.mailTo = s.mailTo.trimmingCharacters(in: .whitespaces); s.gmail = s.gmail.trimmingCharacters(in: .whitespaces)
        if s.mailTo != "" && !Mailer.valid(s.mailTo) || s.gmail != "" && !Mailer.valid(s.gmail) { err = "אחת מכתובות המייל לא תקינה."; return }
        if s.rec.code == s.open.code && s.rec.mods == s.open.mods { err = "שני הקיצורים זהים. בחר קיצור שונה לכל פעולה."; return }
        if pass != "" { if Secret.set(pass.replacingOccurrences(of: " ", with: "")) { s.hasPass = true } else { err = "לא ניתן לשמור את הסיסמה במק."; return } }
        if s.gmail == "" && s.hasPass { _ = Secret.set(""); s.hasPass = false }
        if s.autoMail && (s.mailTo == "" || !s.gmailReady) { err = "לשליחה אוטומטית צריך כתובת לשליחה, Gmail וסיסמת אפליקציה."; return }
        hub.set = s; s.save(); Login.apply(s.atLogin); hub.showSettings = false
    }
}

// ---------- קיצורי מקשים ----------
enum Keys {
    static var refs: [EventHotKeyRef] = [], handler: EventHandlerRef?, act: ((UInt32) -> Void)?
    static func suspend() { refs.forEach { UnregisterEventHotKey($0) }; refs = [] }
    static func bind(_ hub: Hub) {
        suspend()
        if handler == nil {
            var t = EventTypeSpec(eventClass: OSType(kEventClassKeyboard), eventKind: UInt32(kEventHotKeyPressed))
            InstallEventHandler(GetApplicationEventTarget(), { _, e, _ in
                var id = EventHotKeyID(); GetEventParameter(e, EventParamName(kEventParamDirectObject), EventParamType(typeEventHotKeyID), nil, MemoryLayout<EventHotKeyID>.size, nil, &id)
                Keys.act?(id.id); return noErr
            }, 1, &t, nil, &handler)
        }
        let cs = UInt32(controlKey | shiftKey)
        var seen: [HotKey] = []
        for (id, k) in [(1, hub.set.rec), (2, hub.set.open), (1, HotKey(code: UInt32(kVK_ANSI_R), mods: cs, name: "Ctrl+Shift+R")), (2, HotKey(code: UInt32(kVK_ANSI_E), mods: cs, name: "Ctrl+Shift+E"))] {
            if seen.contains(where: { $0.code == k.code && $0.mods == k.mods }) { continue }; seen.append(k)
            var r: EventHotKeyRef?
            if RegisterEventHotKey(k.code, k.mods, EventHotKeyID(signature: 0x4B534856, id: UInt32(id)), GetApplicationEventTarget(), 0, &r) == noErr, let r = r { refs.append(r) }
            else { hub.warn("הקיצור \(k.name) תפוס על ידי תוכנה אחרת. בחר קיצור אחר בהגדרות.") }
        }
    }
}
enum Login {
    static func apply(_ on: Bool) {
        let dir = FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent("Library/LaunchAgents"), f = dir.appendingPathComponent("il.avidan.keshev.plist")
        guard on else { remove(f); return }
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        let d: [String: Any] = ["Label": "il.avidan.keshev", "ProgramArguments": [Bundle.main.executablePath!, "--background"], "RunAtLoad": true, "ProcessType": "Interactive"]
        if let x = try? PropertyListSerialization.data(fromPropertyList: d, format: .xml, options: 0) { try? x.write(to: f) }
    }
}

final class AppDelegate: NSObject, NSApplicationDelegate, NSWindowDelegate, NSMenuDelegate, UNUserNotificationCenterDelegate {
    let hub = Hub(); var item: NSStatusItem!, win: NSWindow?
    let testing = ProcessInfo.processInfo.environment["KESHEV_TEST"] != nil

    func applicationDidFinishLaunching(_ n: Notification) {
        if installSelf() { return }
        Paths.ensure(); editMenu()
        item = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
        let m = NSMenu(); m.delegate = self; m.userInterfaceLayoutDirection = .rightToLeft; item.menu = m
        hub.icon = { [weak self] in self?.icon() }; icon()
        Keys.act = { [weak self] id in id == 1 ? self?.hub.toggle() : self?.show() }
        Keys.bind(hub); hub.set.save(); if !testing { Login.apply(hub.set.atLogin) }
        hub.refresh(); for r in hub.recs where !r.hasText && !r.only { hub.enqueue(r, hub.set.language) }
        UNUserNotificationCenter.current().delegate = self
        if !testing {
            UNUserNotificationCenter.current().requestAuthorization(options: [.alert]) { _, _ in }
            if AVCaptureDevice.authorizationStatus(for: .audio) == .notDetermined { AVCaptureDevice.requestAccess(for: .audio) { _ in } }
        }
        if !CommandLine.arguments.contains("--background") { show() }
        if !testing {
            remove(Paths.temp.appendingPathComponent("old.app"))
            hub.windowOpen = { [weak self] in self?.win?.isVisible ?? false }
            let t = Timer.scheduledTimer(withTimeInterval: 20, repeats: true) { [weak self] _ in self?.hub.updateTick() }
            RunLoop.main.add(t, forMode: .common)
        }
        if ProcessInfo.processInfo.environment["KESHEV_TEST"] == "settings" { DispatchQueue.main.asyncAfter(deadline: .now() + 1) { self.prefs() } }
    }
    // מעביר את עצמו לתיקיית היישומים, אחרת ההפעלה האוטומטית לא תעבוד
    func installSelf() -> Bool {
        let me = Bundle.main.bundlePath, dst = "/Applications/Keshev.app"
        if testing || me.hasPrefix("/Applications/") || me.hasPrefix(NSHomeDirectory() + "/Applications/") { return false }
        guard ask("להתקין את קשב?", "האפליקציה תועתק לתיקיית היישומים ותיפתח משם.", yes: "התקן", no: "לא עכשיו") else { return false }
        for a in NSRunningApplication.runningApplications(withBundleIdentifier: "il.avidan.keshev") where a != .current { a.terminate(); Thread.sleep(forTimeInterval: 1) }
        let fm = FileManager.default, tmp = dst + ".new"
        do {
            try? fm.removeItem(atPath: tmp); try fm.copyItem(atPath: me, toPath: tmp)
            if fm.fileExists(atPath: dst) { try fm.removeItem(atPath: dst) }
            try fm.moveItem(atPath: tmp, toPath: dst)
        } catch { _ = ask("ההתקנה לא הצליחה", "גרור את Keshev בעצמך לתיקיית היישומים (Applications).", yes: "הבנתי", no: nil); return false }
        let c = NSWorkspace.OpenConfiguration(); c.createsNewApplicationInstance = true
        NSWorkspace.shared.openApplication(at: URL(fileURLWithPath: dst), configuration: c) { _, _ in DispatchQueue.main.async { NSApp.terminate(nil) } }
        return true
    }
    func icon() {
        let live = hub.recording, bad = hub.notice != ""
        let img = NSImage(size: NSSize(width: 18, height: 18), flipped: false) { r in
            (live ? NSColor(red: 0.91, green: 0.28, blue: 0.33, alpha: 1) : bad ? .orange : NSColor(red: 1, green: 0.78, blue: 0.24, alpha: 1)).setFill()
            NSBezierPath(roundedRect: r, xRadius: 5, yRadius: 5).fill()
            let cfg = NSImage.SymbolConfiguration(pointSize: 11, weight: .bold).applying(.init(paletteColors: [live ? .white : NSColor(red: 0, green: 0.3, blue: 0.39, alpha: 1)]))
            if let s = NSImage(systemSymbolName: bad && !live ? "exclamationmark" : "mic.fill", accessibilityDescription: nil)?.withSymbolConfiguration(cfg) {
                s.draw(in: NSRect(x: (18 - s.size.width) / 2, y: (18 - s.size.height) / 2, width: s.size.width, height: s.size.height))
            }
            return true
        }
        item.button?.image = img; item.button?.toolTip = live ? "קשב - מקליט" : "קשב - מוכן"
    }
    func menuNeedsUpdate(_ m: NSMenu) {
        m.removeAllItems()
        for (t, s) in [(hub.recording ? "עצור הקלטה" : "התחל הקלטה", #selector(toggle)), ("השיחות שלי", #selector(show)), ("הגדרות", #selector(prefs)), ("בדוק אם יש עדכון", #selector(update)), ("יציאה", #selector(quit))] {
            let i = NSMenuItem(title: t, action: s, keyEquivalent: ""); i.target = self; m.addItem(i)
        }
    }
    @objc func update() { hub.checkUpdate(true) }
    @objc func toggle() { hub.toggle() }
    @objc func prefs() { show(); hub.showSettings = true }
    @objc func quit() { if hub.recording && !ask("יש הקלטה פעילה", "לעצור, לשמור ולצאת?", yes: "צא") { return }; NSApp.terminate(nil) }
    @objc func show() {
        hub.refresh()
        if win == nil {
            let w = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 980, height: 620), styleMask: [.titled, .closable, .miniaturizable, .resizable], backing: .buffered, defer: false)
            w.title = "קשב - השיחות שלי"; w.contentView = NSHostingView(rootView: MainView(hub: hub)); w.isReleasedWhenClosed = false; w.delegate = self; w.center(); win = w
        }
        NSApp.activate(ignoringOtherApps: true); win?.makeKeyAndOrderFront(nil)
    }
    func windowShouldClose(_ w: NSWindow) -> Bool { hub.stopPlay(); w.orderOut(nil); return false } // ממשיך לעבוד ברקע
    func applicationShouldHandleReopen(_ a: NSApplication, hasVisibleWindows: Bool) -> Bool { show(); return true }
    func applicationWillTerminate(_ n: Notification) { if hub.mic.active { _ = hub.mic.stop() }; Engine.running?.terminate() }
    func userNotificationCenter(_ c: UNUserNotificationCenter, willPresent n: UNNotification, withCompletionHandler h: @escaping (UNNotificationPresentationOptions) -> Void) { h([.banner]) }
    func editMenu() { // בלי זה העתק-הדבק לא עובד במק
        let main = NSMenu(), app = NSMenuItem(), ed = NSMenuItem(), am = NSMenu(), em = NSMenu(title: "עריכה")
        am.addItem(withTitle: "סגור חלון", action: #selector(NSWindow.performClose(_:)), keyEquivalent: "w")
        let q = NSMenuItem(title: "יציאה", action: #selector(quit), keyEquivalent: "q"); q.target = self; am.addItem(q)
        for (t, s, k) in [("בטל", "undo:", "z"), ("גזור", "cut:", "x"), ("העתק", "copy:", "c"), ("הדבק", "paste:", "v"), ("בחר הכל", "selectAll:", "a")] { em.addItem(withTitle: t, action: Selector((s)), keyEquivalent: k) }
        app.submenu = am; ed.submenu = em; main.addItem(app); main.addItem(ed); NSApp.mainMenu = main
    }
}

@main enum Main {
    static let d = AppDelegate()
    static func main() { let a = NSApplication.shared; a.delegate = d; a.setActivationPolicy(.accessory); a.run() }
}
