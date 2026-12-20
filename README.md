# iDownloader

Wysyłanie dużych plików i **całych folderów** (z podfolderami) z Windows 11 na iPhone'a **kablem USB (Lightning)**.
Dane są dzielone na kawałki 4 MB, wysyłane równolegle kilkoma strumieniami
i (opcjonalnie) kompresowane, a iPhone rozpakowuje je i zapisuje w aplikacji Pliki.

Każda wysyłka (dowolna liczba folderów i plików naraz) ląduje na iPhonie w nowym folderze
nazwanym datą i godziną, np. `2026-12-20 16-04-12`, z zachowaną strukturą katalogów.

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
3. Na Windowsie dodaj foldery (**Dodaj foldery…**, można zaznaczyć wiele naraz) lub pliki
   albo przeciągnij je na okno. Program policzy pliki i rozmiar razem z podfolderami.
4. Kliknij **Wyślij na iPhone'a**.
5. Wszystko pojawi się w **Pliki → Na moim iPhonie → iDownloader → *data i godzina***.

Uwagi:
- Foldery o tej samej nazwie (np. dwa „Zdjęcia” z różnych miejsc) dostaną numer: `Zdjęcia`, `Zdjęcia (2)`.
- Puste foldery nie są przenoszone, tylko pliki (także puste).
- Pliki, których nie da się odczytać (brak dostępu, otwarte w innym programie), są pomijane i wypisane w logu.
- Po anulowaniu lub błędzie na iPhonie zostają tylko pliki odebrane w całości.

## Struktura

- `windows/iDownloader` — aplikacja WPF (.NET 8); `Scanner.cs` zbiera pliki z folderów, `Sender.cs` wysyła
- `ios/` — aplikacja SwiftUI (projekt generowany przez XcodeGen z `project.yml`)
- `.github/workflows/build.yml` — budowanie obu aplikacji

## Protokół

Opis ramek jest w komentarzu na górze `windows/iDownloader/Protocol.cs`.
