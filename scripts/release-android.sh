#!/usr/bin/env bash
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PROJECT_FILE="$REPO_ROOT/Portal Studenta/Portal Studenta.csproj"
SIGNING_DIR="$HOME/uniavio-signing"
KEYSTORE_PATH="$SIGNING_DIR/uniavio-release.keystore"
KEY_ALIAS="uniavio"
DIST_DIR="$REPO_ROOT/dist"

if [[ ! -f "$PROJECT_FILE" ]]; then
    echo "Błąd: nie znaleziono pliku projektu: $PROJECT_FILE" >&2
    exit 1
fi

if ! command -v dotnet >/dev/null 2>&1; then
    echo "Błąd: nie znaleziono polecenia 'dotnet' w PATH." >&2
    exit 1
fi

# Strażnik bezpieczeństwa: plik keystore nie może leżeć wewnątrz repozytorium Git.
RESOLVED_REPO_ROOT="$(cd "$REPO_ROOT" && pwd -P)"
SIGNING_PARENT="$(dirname "$SIGNING_DIR")"
RESOLVED_SIGNING_PARENT="$(cd "$SIGNING_PARENT" && pwd -P)"
RESOLVED_SIGNING_DIR="$RESOLVED_SIGNING_PARENT/$(basename "$SIGNING_DIR")"
case "$RESOLVED_SIGNING_DIR/" in
    "$RESOLVED_REPO_ROOT/"*)
        echo "Błąd bezpieczeństwa: ścieżka keystore ($KEYSTORE_PATH) znajduje się wewnątrz repozytorium ($RESOLVED_REPO_ROOT)." >&2
        exit 1
        ;;
esac

APP_VERSION="$(sed -n 's:.*<ApplicationDisplayVersion>\(.*\)</ApplicationDisplayVersion>.*:\1:p' "$PROJECT_FILE" | head -n 1 | tr -d '[:space:]')"
if [[ -z "$APP_VERSION" ]]; then
    echo "Błąd: nie udało się odczytać <ApplicationDisplayVersion> z $PROJECT_FILE" >&2
    exit 1
fi

OUTPUT_APK="$DIST_DIR/UniAvio-v${APP_VERSION}-android.apk"

if [[ ! -f "$KEYSTORE_PATH" ]]; then
    echo "Nie znaleziono pliku keystore: $KEYSTORE_PATH"
    echo "Klucz podpisujący zostanie utworzony poza repozytorium Git (katalog $SIGNING_DIR z uprawnieniami 700)."
    read -r -p "Wygenerować nowy keystore teraz przez keytool? [t/N]: " REPLY
    case "$REPLY" in
        t|T|y|Y|tak|TAK|yes|YES)
            if ! command -v keytool >/dev/null 2>&1; then
                echo "Błąd: nie znaleziono polecenia 'keytool' w PATH." >&2
                exit 1
            fi
            mkdir -p "$SIGNING_DIR"
            chmod 700 "$SIGNING_DIR"
            keytool -genkeypair -v \
                -keystore "$KEYSTORE_PATH" \
                -alias "$KEY_ALIAS" \
                -keyalg RSA \
                -keysize 2048 \
                -validity 10000
            chmod 600 "$KEYSTORE_PATH"
            echo "Utworzono keystore: $KEYSTORE_PATH"
            ;;
        *)
            echo "Przerwano. Możesz wygenerować klucz ręcznie poleceniem:"
            echo "  mkdir -p \"$SIGNING_DIR\" && chmod 700 \"$SIGNING_DIR\" && keytool -genkeypair -v -keystore \"$KEYSTORE_PATH\" -alias \"$KEY_ALIAS\" -keyalg RSA -keysize 2048 -validity 10000"
            exit 1
            ;;
    esac
fi

STORE_PASS=""
KEY_PASS=""
cleanup() {
    unset UNIAVIO_KEYSTORE_PASS UNIAVIO_KEY_PASS STORE_PASS KEY_PASS
}
trap cleanup EXIT INT TERM

read -r -s -p "Podaj hasło do keystore ($KEYSTORE_PATH): " STORE_PASS
echo
if [[ -z "$STORE_PASS" ]]; then
    echo "Błąd: hasło do keystore nie może być puste." >&2
    exit 1
fi

read -r -s -p "Podaj hasło do klucza '$KEY_ALIAS' (Enter = takie samo jak do keystore): " KEY_PASS
echo
if [[ -z "$KEY_PASS" ]]; then
    KEY_PASS="$STORE_PASS"
fi

ANDROID_OUT_DIR="$REPO_ROOT/Portal Studenta/bin/Release/net10.0-android"
ANDROID_PUBLISH_DIR="$ANDROID_OUT_DIR/publish"
rm -f "$ANDROID_OUT_DIR/"*-Signed.apk "$ANDROID_PUBLISH_DIR/"*-Signed.apk 2>/dev/null || true

echo "Budowanie podpisanego APK Release dla UniAvio v${APP_VERSION}..."
UNIAVIO_KEYSTORE_PASS="$STORE_PASS" \
UNIAVIO_KEY_PASS="$KEY_PASS" \
dotnet publish "$PROJECT_FILE" \
    -c Release \
    -f net10.0-android \
    -p:AndroidPackageFormat=apk \
    -p:AndroidKeyStore=true \
    -p:AndroidSigningKeyStore="$KEYSTORE_PATH" \
    -p:AndroidSigningKeyAlias="$KEY_ALIAS" \
    -p:AndroidSigningStorePass="env:UNIAVIO_KEYSTORE_PASS" \
    -p:AndroidSigningKeyPass="env:UNIAVIO_KEY_PASS" \
    "$@"

unset UNIAVIO_KEYSTORE_PASS UNIAVIO_KEY_PASS STORE_PASS KEY_PASS

SIGNED_APK="$(find "$ANDROID_PUBLISH_DIR" -maxdepth 1 -type f -name '*-Signed.apk' 2>/dev/null | head -n 1 || true)"
if [[ -z "$SIGNED_APK" ]]; then
    SIGNED_APK="$(find "$ANDROID_OUT_DIR" -maxdepth 1 -type f -name '*-Signed.apk' 2>/dev/null | head -n 1 || true)"
fi

if [[ -z "$SIGNED_APK" || ! -f "$SIGNED_APK" ]]; then
    echo "Błąd: nie znaleziono podpisanego pliku *-Signed.apk po publikacji." >&2
    exit 1
fi

mkdir -p "$DIST_DIR"
cp -f "$SIGNED_APK" "$OUTPUT_APK"

APK_SIZE="$(du -h "$OUTPUT_APK" | awk '{print $1}')"
echo "Gotowe: $OUTPUT_APK ($APK_SIZE)"
