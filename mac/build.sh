#!/bin/bash
# בונה את Keshev.app למק: גם למעבדי Apple וגם ל-Intel
set -euo pipefail
cd "$(dirname "$0")"; B=$PWD/build; rm -rf "$B"; mkdir -p "$B"; TAG=v1.9.2; MIN=12.0
for A in arm64 x86_64; do
  swiftc -O -target $A-apple-macos$MIN Core.swift App.swift -o "$B/Keshev-$A"
done
git clone -q --depth 1 -b $TAG https://github.com/ggml-org/whisper.cpp "$B/w"
for A in arm64 x86_64; do
  X="-DGGML_METAL=ON -DGGML_METAL_EMBED_LIBRARY=ON"; [ $A = x86_64 ] && X="-DGGML_METAL=OFF -DGGML_AVX=ON -DGGML_AVX2=ON -DGGML_FMA=ON -DGGML_F16C=ON -DGGML_BMI2=ON"
  cmake -S "$B/w" -B "$B/$A" -DCMAKE_BUILD_TYPE=Release -DBUILD_SHARED_LIBS=OFF -DGGML_NATIVE=OFF -DGGML_OPENMP=OFF -DWHISPER_BUILD_TESTS=OFF -DWHISPER_SDL2=OFF \
    -DCMAKE_SYSTEM_NAME=Darwin -DCMAKE_SYSTEM_PROCESSOR=$A -DCMAKE_OSX_ARCHITECTURES=$A -DCMAKE_OSX_DEPLOYMENT_TARGET=$MIN $X >"$B/$A.log" 2>&1 || { tail -30 "$B/$A.log"; exit 1; }
  cmake --build "$B/$A" -j4 --target whisper-cli whisper-quantize >>"$B/$A.log" 2>&1 || { grep -E "error|Error" "$B/$A.log" | head -20; tail -10 "$B/$A.log"; exit 1; }
done
APP=$B/Keshev.app/Contents; mkdir -p "$APP/MacOS" "$APP/Resources/engine"
lipo -create "$B/Keshev-arm64" "$B/Keshev-x86_64" -output "$APP/MacOS/Keshev"
for T in whisper-cli whisper-quantize; do lipo -create "$B/arm64/bin/$T" "$B/x86_64/bin/$T" -output "$APP/Resources/engine/$T"; done
cp vad.bin LICENSE-whisper.txt "$APP/Resources/engine/"; cp Info.plist "$APP/"
mkdir "$B/Keshev.iconset"; for S in 16 32 128 256 512; do sips -z $S $S icon.png --out "$B/Keshev.iconset/icon_${S}x$S.png" >/dev/null; D=$((S*2)); sips -z $D $D icon.png --out "$B/Keshev.iconset/icon_${S}x$S@2x.png" >/dev/null; done
iconutil -c icns "$B/Keshev.iconset" -o "$APP/Resources/Keshev.icns"
for T in "$APP/Resources/engine/whisper-cli" "$APP/Resources/engine/whisper-quantize"; do codesign -f -s - "$T"; done
# זהות קבועה בין גרסאות, כדי שהמק לא יבקש שוב אישור מיקרופון אחרי כל עדכון
codesign -f -s - -i il.avidan.keshev -r='designated => identifier "il.avidan.keshev"' "$B/Keshev.app"
codesign --verify --deep --strict "$B/Keshev.app"; lipo -info "$APP/MacOS/Keshev"; otool -L "$APP/Resources/engine/whisper-cli"; du -sh "$B/Keshev.app"
