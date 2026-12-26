#!/bin/bash
# התקנה או עדכון של קשב במק: מוריד מ-GitHub, בודק, מחליף את הישן ומפעיל
main() {
  set -u
  local site="https://github.com/avieotok/keshev/releases/latest/download" t; t=$(mktemp -d) || return 1
  fail() { echo; echo "לא הצליח: $1"; echo "צלם את החלון הזה ושלח ל-Claude."; rm -rf "$t"; return 1; }
  echo "1. מוריד את קשב..."
  curl -fsSL "$site/update.txt" -o "$t/update.txt" && curl -fL --progress-bar "$site/Keshev-Mac.zip" -o "$t/k.zip" || { fail "אין חיבור ל-GitHub"; return 1; }
  [ "$(shasum -a 256 "$t/k.zip" | cut -d' ' -f1)" = "$(sed -n 's/^mac=//p' "$t/update.txt")" ] || { fail "הקובץ שירד לא תקין, נסה שוב"; return 1; }
  ditto -x -k "$t/k.zip" "$t/x" && codesign --verify --deep --strict "$t/x/Keshev.app" || { fail "הקובץ פגום"; return 1; }
  echo "2. סוגר עותקים ישנים..."
  pkill -x Keshev; for _ in 1 2 3 4 5 6; do pgrep -x Keshev >/dev/null || break; sleep 1; done; pkill -9 -x Keshev
  echo "3. מתקין..."
  local dst=/Applications/Keshev.app
  rm -rf "$dst" 2>/dev/null
  if [ -e "$dst" ] || ! ditto "$t/x/Keshev.app" "$dst" 2>/dev/null; then
    dst="$HOME/Applications/Keshev.app"; mkdir -p "$HOME/Applications"; rm -rf "$dst"
    ditto "$t/x/Keshev.app" "$dst" || { fail "אין הרשאה להתקין"; return 1; }
  fi
  tccutil reset Microphone il.avidan.keshev >/dev/null 2>&1 # כדי שהמק ישאל על המיקרופון מחדש, נקי
  open "$dst" || { fail "האפליקציה לא נפתחה"; return 1; }
  sleep 3; pgrep -x Keshev >/dev/null || { fail "האפליקציה נסגרה מיד"; return 1; }
  echo; echo "הצליח! קשב גרסה $(sed -n 's/^version=//p' "$t/update.txt") מותקן ופתוח."
  echo "אם המק שואל על המיקרופון, לחץ אפשר. את החלון הזה אפשר לסגור."
  rm -rf "$t"
}
main
