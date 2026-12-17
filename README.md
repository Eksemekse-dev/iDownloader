# iDownloader

Wysyłanie dużych plików z Windows 11 na iPhone'a **kablem USB (Lightning)**.
Plik jest dzielony na kawałki 4 MB, wysyłany równolegle kilkoma strumieniami
i (opcjonalnie) kompresowany, a iPhone rozpakowuje go i zapisuje w aplikacji Pliki.

## Jak to działa

- Windows łączy się z iPhone'em przez usługę **Apple Mobile Device Service** (usbmuxd),
  która udostępnia tunel TCP przez kabel. Nie jest potrzebne Wi‑Fi ani Bluetooth.
- Aplikacja na iPhone'ie nasłuchuje na porcie `52001`; aplikacja na Windows otwiera do niego kilka połączeń.
- Kompresja: raw deflate, liczona równolegle na komputerze. Jeśli dane się nie kompresują
  (wideo, zip, jpg…), program sam to wykrywa i wysyła je bez kompresji.

## Wymagania

- Windows 11 z zainstalowaną aplikacją **Urządzenia Apple** (Sklep Microsoft) lub iTunes.
- iPhone z iOS 16+ i kabel USB.

## Szybkość — realistycznie

Lightning to USB 2.0 (480 Mb/s teoretycznie). W praktyce da to ok. **25–35 MB/s**,
czyli 11 GB zajmie około **5–7 minut** dla danych nieściśliwych. Kompresja może to przyspieszyć
tylko dla plików, które się dobrze kompresują. iPhone'y z USB‑C (15 Pro i nowsze) mają USB 3 i mogą być wielokrotnie szybsze.

## Instalacja

Zbudowane pliki są w zakładce **Actions → ostatni przebieg → Artifacts**:

- `iDownloader-windows-x64` — `iDownloader.exe` (jeden plik, nie wymaga instalacji .NET).
- `iDownloader-ios-unsigned` — `iDownloader.ipa` **bez podpisu**. Trzeba go zainstalować przez
  Sideloadly, AltStore albo własnym certyfikatem (darmowy Apple ID działa 7 dni).

## Użycie

1. Podłącz iPhone'a, odblokuj, zaufaj komputerowi.
2. Uruchom iDownloader na iPhonie i zostaw na pierwszym planie (ekran się nie wyłączy).
3. Na Windowsie wybierz plik, kliknij **Wyślij na iPhone'a**.
4. Plik pojawi się w **Pliki → Na moim iPhonie → iDownloader**.

## Struktura

- `windows/iDownloader` — aplikacja WPF (.NET 8)
- `ios/` — aplikacja SwiftUI (projekt generowany przez XcodeGen z `project.yml`)
- `.github/workflows/build.yml` — budowanie obu aplikacji

## Protokół

Opis ramek jest w komentarzu na górze `windows/iDownloader/Protocol.cs`.
