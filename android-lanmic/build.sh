#!/bin/bash
set -e
TK=/home/user/toolchain
BT=$TK/android-11
PLAT=$TK/platform30/android-11/android.jar
JDK=$TK/jdk-17.0.21.1+2/bin
export PATH=$JDK:$PATH
PROJ=$(cd "$(dirname "$0")" && pwd)
OUT=$PROJ/build
rm -rf "$OUT"
mkdir -p "$OUT/gen" "$OUT/classes" "$OUT/dex"

echo "[1/6] aapt2 compile"
"$BT/aapt2" compile --dir "$PROJ/res" -o "$OUT/res.zip"

echo "[2/6] aapt2 link"
"$BT/aapt2" link -o "$OUT/base.apk" \
  -I "$PLAT" \
  --manifest "$PROJ/AndroidManifest.xml" \
  --java "$OUT/gen" \
  --min-sdk-version 19 --target-sdk-version 19 \
  "$OUT/res.zip"

echo "[3/6] javac"
find "$PROJ/java" "$OUT/gen" -name '*.java' > "$OUT/sources.txt"
javac -source 8 -target 8 -nowarn -bootclasspath "$PLAT" -classpath "$PLAT" \
  -d "$OUT/classes" @"$OUT/sources.txt" 2>&1 | grep -v 'bootstrap class path' || true

echo "[4/6] d8"
"$BT/d8" --min-api 19 --lib "$PLAT" --output "$OUT/dex" \
  $(find "$OUT/classes" -name '*.class')

echo "[5/6] pack dex"
cd "$OUT/dex" && zip -q "$OUT/base.apk" classes.dex

echo "[6/6] zipalign + sign"
KS=$OUT/debug.keystore
if [ ! -f "$KS" ]; then
  keytool -genkeypair -v -keystore "$KS" -storepass android -keypass android \
    -alias lanmic -keyalg RSA -keysize 2048 -validity 10000 \
    -dname "CN=BTMic, OU=Dev, O=BTMic, L=NA, S=NA, C=CN" >/dev/null 2>&1
fi
"$BT/zipalign" -f 4 "$OUT/base.apk" "$OUT/aligned.apk"
"$BT/apksigner" sign --ks "$KS" --ks-pass pass:android --key-pass pass:android \
  --out "$OUT/LanMic.apk" "$OUT/aligned.apk"
"$BT/apksigner" verify --verbose "$OUT/LanMic.apk" | head -5
ls -lh "$OUT/LanMic.apk"
