#!/usr/bin/env bash
# opmibar Android APK 构建脚本（不依赖 Gradle，使用 Android SDK build-tools 手工构建）
#
# 依赖：Android SDK（build-tools 34.0.0、platforms/android-34）、JDK 17+、Python 3（用于把 classes.dex 写进 APK）
# 用法：
#   export ANDROID_HOME=~/Android/Sdk   # 或 D:/work/android/sdk
#   export JAVA_HOME=/path/to/jdk
#   bash build_apk.sh
# 输出：build/opmibar.apk
set -euo pipefail

ROOT="$(cd "$(dirname "$0")" && pwd)"
SDK="${ANDROID_HOME:-${ANDROID_SDK_ROOT:-$HOME/Android/Sdk}}"
BT="$SDK/build-tools/34.0.0"
PLATFORM_JAR="$SDK/platforms/android-34/android.jar"
JAVAC="${JAVA_HOME:+$JAVA_HOME/bin/}javac"
KEYTOOL="${JAVA_HOME:+$JAVA_HOME/bin/}keytool"
PYTHON="${PYTHON:-python3}"

[ -f "$PLATFORM_JAR" ] || { echo "找不到 $PLATFORM_JAR，请设置 ANDROID_HOME"; exit 1; }
binof() { if [ -f "$BT/$1" ]; then echo "$BT/$1"; elif [ -f "$BT/$1.exe" ]; then echo "$BT/$1.exe"; else echo "$BT/$1.bat"; fi; }
AAPT2="$(binof aapt2)"; D8="$(binof d8)"; ZIPALIGN="$(binof zipalign)"
[ -f "$AAPT2" ] || { echo "找不到 build-tools/34.0.0/aapt2"; exit 1; }

mkdir -p "$ROOT/assets/www" "$ROOT/build" "$ROOT/gen" "$ROOT/classes"
cp "$ROOT/../web/index.html" "$ROOT/assets/www/index.html"

# 1) 资源编译与链接
"$AAPT2" compile --dir "$ROOT/res" -o "$ROOT/build/res.zip"
rm -rf "$ROOT/gen" && mkdir -p "$ROOT/gen"
"$AAPT2" link -o "$ROOT/build/unsigned.apk" \
  -I "$PLATFORM_JAR" \
  --manifest "$ROOT/AndroidManifest.xml" \
  -R "$ROOT/build/res.zip" \
  --java "$ROOT/gen" \
  -A "$ROOT/assets" \
  --min-sdk-version 21 --target-sdk-version 34 \
  --version-code 1 --version-name 1.5.0

# 2) 编译 Java（--release 8 兼容 Android 旧 API）
rm -rf "$ROOT/classes" && mkdir -p "$ROOT/classes"
"$JAVAC" -encoding UTF-8 --release 8 -cp "$PLATFORM_JAR" \
  -d "$ROOT/classes" \
  $(find "$ROOT/src" "$ROOT/gen" -name '*.java')

# 3) d8 生成 classes.dex
rm -rf "$ROOT/build/dex" && mkdir -p "$ROOT/build/dex"
"$D8" --lib "$PLATFORM_JAR" --min-api 21 --output "$ROOT/build/dex" $(find "$ROOT/classes" -name '*.class')
"$PYTHON" - "$ROOT/build/unsigned.apk" "$ROOT/build/dex/classes.dex" <<'PY'
import sys, zipfile
apk, dex = sys.argv[1], sys.argv[2]
with zipfile.ZipFile(apk, "a", zipfile.ZIP_DEFLATED) as z:
    z.write(dex, "classes.dex")
PY

# 4) 对齐 + 签名
"$ZIPALIGN" -f -p 4 "$ROOT/build/unsigned.apk" "$ROOT/build/aligned.apk"
KS="$ROOT/keystore/opmibar.jks"
if [ ! -f "$KS" ]; then
  mkdir -p "$ROOT/keystore"
  "$KEYTOOL" -genkeypair -keystore "$KS" -storepass opmibar123 -keypass opmibar123 \
    -alias opmibar -keyalg RSA -keysize 2048 -validity 10000 \
    -dname "CN=opmibar, OU=opmibar, O=opmibar, L=Local, S=Local, C=CN" >/dev/null 2>&1
fi
"${JAVA_HOME:+$JAVA_HOME/bin/}java" -jar "$BT/lib/apksigner.jar" sign \
  --ks "$KS" --ks-pass pass:opmibar123 --key-pass pass:opmibar123 --ks-key-alias opmibar \
  --v1-signing-enabled true --v2-signing-enabled true --v3-signing-enabled true \
  --out "$ROOT/build/opmibar.apk" "$ROOT/build/aligned.apk"

echo "构建完成：$ROOT/build/opmibar.apk"
