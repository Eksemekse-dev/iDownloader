#!/usr/bin/env bash
# Buduje niepodpisany iDownloader.ipa. Wymaga macOS z zainstalowanym Xcode.
set -euo pipefail

if [[ "$(uname)" != "Darwin" ]]; then
  echo "Ten skrypt działa tylko na macOS (potrzebny Xcode)." >&2
  exit 1
fi
if ! command -v xcodebuild >/dev/null; then
  echo "Brak Xcode. Zainstaluj go z App Store i uruchom: sudo xcode-select -s /Applications/Xcode.app" >&2
  exit 1
fi
if ! command -v xcodegen >/dev/null; then
  command -v brew >/dev/null || { echo "Brak Homebrew (https://brew.sh) — potrzebny do instalacji xcodegen." >&2; exit 1; }
  brew install xcodegen
fi

cd "$(dirname "$0")/../ios"
rm -rf build Payload iDownloader.ipa

xcodegen generate

xcodebuild \
  -project iDownloader.xcodeproj \
  -scheme iDownloader \
  -configuration Release \
  -sdk iphoneos \
  -destination 'generic/platform=iOS' \
  -derivedDataPath build \
  CODE_SIGNING_ALLOWED=NO \
  CODE_SIGNING_REQUIRED=NO \
  CODE_SIGN_IDENTITY="" \
  build

mkdir -p Payload
cp -R build/Build/Products/Release-iphoneos/iDownloader.app Payload/
zip -qry iDownloader.ipa Payload
rm -rf Payload

echo
echo "Gotowe: $(pwd)/iDownloader.ipa"
