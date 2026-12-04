#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
APP_NAME="LiveCaptionsHistory"
DEST_DIR="/Applications"
OPEN_AFTER=0

while [[ $# -gt 0 ]]; do
    case "$1" in
        --open)
            OPEN_AFTER=1
            shift
            ;;
        --dest)
            DEST_DIR="$2"
            shift 2
            ;;
        -h|--help)
            echo "Usage: $0 [--open] [--dest <dir>]"
            echo "  Builds the latest LiveCaptionsHistory.app, stops any running instance, and installs/replaces it in /Applications (or --dest)."
            exit 0
            ;;
        *)
            echo "Unknown option: $1" >&2
            exit 2
            ;;
    esac
done

"$SCRIPT_DIR/build-mac.sh"

SRC_APP="$SCRIPT_DIR/dist/${APP_NAME}.app"
DEST_APP="${DEST_DIR%/}/${APP_NAME}.app"

echo "==> Checking for running ${APP_NAME}..."
if pgrep -x "$APP_NAME" >/dev/null 2>&1; then
    echo "    Stopping existing ${APP_NAME}..."
    osascript -e "tell application \"${APP_NAME}\" to quit" >/dev/null 2>&1 || true
    for _ in {1..30}; do
        if ! pgrep -x "$APP_NAME" >/dev/null 2>&1; then break; fi
        sleep 0.1
    done
    if pgrep -x "$APP_NAME" >/dev/null 2>&1; then
        pkill -x "$APP_NAME" >/dev/null 2>&1 || true
        sleep 0.2
    fi
fi

echo "==> Installing to $DEST_APP..."
mkdir -p "$DEST_DIR"
STAGE_APP="${DEST_APP}.staging.$$"
rm -rf "$STAGE_APP"
ditto "$SRC_APP" "$STAGE_APP"
rm -rf "$DEST_APP"
mv "$STAGE_APP" "$DEST_APP"

echo "==> Verifying installed $DEST_APP..."
codesign --verify --deep --strict "$DEST_APP"
"$DEST_APP/Contents/MacOS/${APP_NAME}" --self-test

echo "==> Installed successfully: $DEST_APP"
if [[ "$OPEN_AFTER" -eq 1 ]]; then
    echo "==> Launching $DEST_APP..."
    open "$DEST_APP"
fi
