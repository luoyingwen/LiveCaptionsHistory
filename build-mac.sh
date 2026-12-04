#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
PKG_DIR="$SCRIPT_DIR/macos"
DIST_DIR="$SCRIPT_DIR/dist"
APP_BUNDLE="$DIST_DIR/LiveCaptionsHistory.app"

echo "==> Building LiveCaptionsHistory macOS targets (release)..."
swift build --package-path "$PKG_DIR" -c release

BIN_DIR="$(swift build --package-path "$PKG_DIR" -c release --show-bin-path)"

echo "==> Running unit, lifecycle & real on-device speech E2E tests..."
"$BIN_DIR/LiveCaptionsTests" --host "$BIN_DIR/SpeechBackendHost"

echo "==> Packaging $APP_BUNDLE..."
rm -rf "$APP_BUNDLE"
mkdir -p "$APP_BUNDLE/Contents/MacOS/engine" "$APP_BUNDLE/Contents/Resources"

cp "$BIN_DIR/LiveCaptionsHistoryMac" "$APP_BUNDLE/Contents/MacOS/LiveCaptionsHistory"
cp "$BIN_DIR/SpeechBackendHost" "$APP_BUNDLE/Contents/MacOS/engine/SpeechBackendHost"
chmod +x "$APP_BUNDLE/Contents/MacOS/LiveCaptionsHistory" "$APP_BUNDLE/Contents/MacOS/engine/SpeechBackendHost"

cat > "$APP_BUNDLE/Contents/Info.plist" <<'EOF'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>CFBundleDevelopmentRegion</key>
    <string>zh_CN</string>
    <key>CFBundleDisplayName</key>
    <string>LiveCaptionsHistory</string>
    <key>CFBundleExecutable</key>
    <string>LiveCaptionsHistory</string>
    <key>CFBundleIdentifier</key>
    <string>com.luoyingwen.LiveCaptionsHistory</string>
    <key>CFBundleInfoDictionaryVersion</key>
    <string>6.0</string>
    <key>CFBundleName</key>
    <string>LiveCaptionsHistory</string>
    <key>CFBundlePackageType</key>
    <string>APPL</string>
    <key>CFBundleShortVersionString</key>
    <string>1.0.0</string>
    <key>CFBundleVersion</key>
    <string>1</string>
    <key>LSMinimumSystemVersion</key>
    <string>13.0</string>
    <key>NSHighResolutionCapable</key>
    <true/>
    <key>NSPrincipalClass</key>
    <string>NSApplication</string>
    <key>NSSpeechRecognitionUsageDescription</key>
    <string>LiveCaptionsHistory 使用 macOS 本机离线语音识别模型将电脑播放的声音转写为字幕。</string>
    <key>NSAudioCaptureUsageDescription</key>
    <string>LiveCaptionsHistory 需要采集电脑正在播放的系统音频以生成实时字幕。</string>
    <key>NSScreenCaptureUsageDescription</key>
    <string>LiveCaptionsHistory 通过 ScreenCaptureKit 采集电脑正在播放的系统音频（不录屏、不采集麦克风）。</string>
</dict>
</plist>
EOF

SIGN_ID="${CODESIGN_IDENTITY:--}"
codesign --force --deep --sign "$SIGN_ID" "$APP_BUNDLE"

echo "==> Running LiveCaptionsHistory.app UI self-test..."
"$APP_BUNDLE/Contents/MacOS/LiveCaptionsHistory" --self-test

echo "==> Build & verification succeeded: $APP_BUNDLE"
