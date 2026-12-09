#!/usr/bin/env bash
set -euo pipefail

if [[ "$(uname -s)" != "Darwin" ]]; then
    echo "Błąd: budowanie paczki iOS .ipa wymaga systemu macOS." >&2
    exit 1
fi

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PROJECT_FILE="$REPO_ROOT/Portal Studenta/Portal Studenta.csproj"
BUILD_DIR="$REPO_ROOT/Portal Studenta/bin/Release/net10.0-ios/ios-arm64"
DIST_DIR="$REPO_ROOT/dist"

if [[ ! -f "$PROJECT_FILE" ]]; then
    echo "Błąd: nie znaleziono pliku projektu: $PROJECT_FILE" >&2
    exit 1
fi

if ! command -v dotnet >/dev/null 2>&1; then
    echo "Błąd: nie znaleziono polecenia 'dotnet' w PATH." >&2
    exit 1
fi

if ! command -v zip >/dev/null 2>&1; then
    echo "Błąd: nie znaleziono polecenia 'zip' w PATH." >&2
    exit 1
fi

APP_VERSION="$(sed -n 's:.*<ApplicationDisplayVersion>\(.*\)</ApplicationDisplayVersion>.*:\1:p' "$PROJECT_FILE" | head -n 1 | tr -d '[:space:]')"
if [[ -z "$APP_VERSION" ]]; then
    echo "Błąd: nie udało się odczytać <ApplicationDisplayVersion> z $PROJECT_FILE" >&2
    exit 1
fi

OUTPUT_IPA="$DIST_DIR/UniAvio-v${APP_VERSION}-ios-unsigned.ipa"

echo "Budowanie niepodpisanego bundle iOS (Release, ios-arm64) dla UniAvio v${APP_VERSION}..."
dotnet build "$PROJECT_FILE" \
    -c Release \
    -f net10.0-ios \
    -r ios-arm64 \
    -p:EnableCodeSigning=false \
    -p:CodesignRequireProvisioningProfile=false \
    "$@"

APP_BUNDLE=""
if [[ -d "$BUILD_DIR/Portal Studenta.app" && ! -L "$BUILD_DIR/Portal Studenta.app" ]]; then
    APP_BUNDLE="$BUILD_DIR/Portal Studenta.app"
else
    for candidate in "$BUILD_DIR"/*.app; do
        if [[ -d "$candidate" && ! -L "$candidate" ]]; then
            APP_BUNDLE="$candidate"
            break
        fi
    done
fi

if [[ -z "$APP_BUNDLE" || ! -f "$APP_BUNDLE/Info.plist" ]]; then
    echo "Błąd: nie znaleziono prawidłowego bundle .app z plikiem Info.plist w $BUILD_DIR" >&2
    exit 1
fi

STAGING_DIR="$(mktemp -d)"
cleanup() {
    rm -rf "$STAGING_DIR"
}
trap cleanup EXIT INT TERM

APP_BASENAME="$(basename "$APP_BUNDLE")"
mkdir -p "$STAGING_DIR/Payload" "$DIST_DIR"
cp -a "$APP_BUNDLE" "$STAGING_DIR/Payload/$APP_BASENAME"

# Usunięcie ewentualnych pozostałości podpisu/profilu przed spakowaniem do AltStore/Sideloadly.
rm -rf "$STAGING_DIR/Payload/$APP_BASENAME/_CodeSignature" \
       "$STAGING_DIR/Payload/$APP_BASENAME/embedded.mobileprovision"

rm -f "$OUTPUT_IPA"
(cd "$STAGING_DIR" && zip -qry -y "$OUTPUT_IPA" "Payload")

if ! unzip -l "$OUTPUT_IPA" "Payload/$APP_BASENAME/Info.plist" >/dev/null 2>&1; then
    echo "Błąd: archiwum .ipa nie zawiera oczekiwanego wpisu Payload/$APP_BASENAME/Info.plist" >&2
    exit 1
fi

IPA_SIZE="$(du -h "$OUTPUT_IPA" | awk '{print $1}')"
echo "Gotowe: $OUTPUT_IPA ($IPA_SIZE)"
