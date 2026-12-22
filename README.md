# UniAvio — Portal Studenta 🎓

[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![Platform](https://img.shields.io/badge/Platform-.NET%20MAUI%20Blazor%20Hybrid-blue)](https://learn.microsoft.com/dotnet/maui/)
[![Targets](https://img.shields.io/badge/Targets-macOS%20%7C%20iOS%20%7C%20Android%20%7C%20Windows-lightgrey)](https://dotnet.microsoft.com/en-us/apps/maui)
[![Tests](https://img.shields.io/badge/Tests-704%20Passed-brightgreen?logo=xunit)](https://xunit.net/)
[![License: All Rights Reserved](https://img.shields.io/badge/License-Showcase%20%7C%20All%20Rights%20Reserved-critical.svg)](LICENSE)

> [!IMPORTANT]
> **Przejrzystość i audyt bezpieczeństwa (Transparency & Security Audit):**  
> Kod źródłowy projektu został udostępniony publicznie, aby każdy student, pracownik naukowy oraz administrator uczelni mógł samodzielnie zweryfikować sposób działania aplikacji.  
> **Na żadnym zewnętrznym serwerze nie są przechowywane hasła uczelniane, tokeny dostępowe USOS, numery PESEL, oceny ani imiona i nazwiska studentów.**
>
> *Uwaga prawna:* Upublicznienie kodu w celach wglądu i audytu nie jest udzieleniem licencji open-source. Wszelkie prawa zastrzeżone (**All Rights Reserved**) — szczegóły w pliku [LICENSE](LICENSE).

> [!NOTE]
> **Nieoficjalny projekt studencki (Affiliation Disclaimer):**  
> **UniAvio (Portal Studenta)** to niezależna, nieoficjalna aplikacja tworzona przez studentów. Projekt **nie jest powiązany, wspierany ani oficjalnie zatwierdzony** przez Politechnikę Śląską ani przez Międzyuniwersyteckie Centrum Informatyzacji (MUCI — twórców systemu USOS). Wszystkie nazwy uczelni, systemów i znaki towarowe należą do ich prawowitych właścicieli i zostały użyte wyłącznie w celach informacyjnych.
>
> *English:* UniAvio is an independent, unofficial student project and is not affiliated with, endorsed by, or officially connected to the Silesian University of Technology or MUCI (the creators of USOS). All trademarks belong to their respective owners.

**UniAvio** to wieloplatformowa aplikacja studencka zbudowana w technologii **.NET 10 MAUI Blazor Hybrid**. Łączy dostęp do danych z uczelnianego systemu USOS z organizacją planu zajęć, powiadomieniami, funkcjami dla rocznika oraz rozbudowanym modułem notatek i eksportu PDF.

---

## Pobieranie (wersje testowe Beta)

Gotowe paczki instalacyjne (**Android `.apk`**, **iOS `.ipa`** do sideloadingu, **macOS `.zip`** oraz **Windows `.zip`**) udostępniane są w zakładce [**Releases**](https://github.com/L0CZ3K/UniAvio/releases).

---

## Główne funkcje

### 1. Integracja z systemem USOS i synchronizacja w tle
* Pobieranie i synchronizacja planu zajęć, grup oraz podstawowych informacji o profilu studenta z serwerów USOS z wykorzystaniem protokołu **OAuth 1.0a** (`HMAC-SHA1`).
* Architektura **Offline-First** z 60-minutowym oknem pamięci podręcznej (`ScheduleService.IsCacheFresh`) i atomowym zapisem plików cache, ograniczająca obciążenie serwerów uczelnianych i zapewniająca dostęp do planu bez połączenia z siecią.
* Centralna synchronizacja w tle (`BackgroundSyncService` + `BackgroundSyncScheduler`) oparta na `PeriodicTimer`, z wykrywaniem stanu offline (`NetworkStatusHelper`) i ochroną przed nadmiernym odpytywaniem po wznowieniu aplikacji.
* *W przygotowaniu:* przepływ autoryzacji OAuth obejmuje już zakresy `grades` oraz `cards` (z odpowiednimi prefiksami w białej liście proxy), przygotowane pod kolejne moduły ocen i legitymacji studenckiej.

### 2. Plan zajęć (Timetable) i powiadomienia
* **Widoki planu:** siatka godzinowa, lista oraz podgląd dnia i tygodnia.
* **Parzystość tygodni:** obsługa tygodni parzystych i nieparzystych (A/B) zgodnie z kalendarzem akademickim.
* **Modyfikacje na żywo:** automatyczne nakładanie zmian wprowadzanych przez starostę (odwołane zajęcia, zmiany sal, dodatkowe terminy i kolokwia).
* **Wieloplatformowe powiadomienia i przypomnienia:** konfigurowalne alerty przed zajęciami (5/10/15/30/60 min, horyzont 14 dni, deduplikacja SHA-256) oraz powiadomienia o zmianach w planie, ogłoszeniach i ankietach:
  * *Android:* dedykowane kanały powiadomień oraz `AlarmManager` z automatycznym przywracaniem alarmów po restarcie telefonu, aktualizacji aplikacji lub zmianie strefy czasowej (`BootCompletedReceiver`).
  * *Windows (unpackaged):* natywne powiadomienia Windows App SDK (`WindowsNotificationHelper`) z automatycznym fallbackiem na baner w aplikacji oraz harmonogramem `InProcessReminderScheduler`.
  * *iOS / macOS:* integracja z `UNUserNotificationCenter` z limitem 48 zaplanowanych powiadomień i głębokim routingiem po kliknięciu.
* **Eksport do kalendarza:** generowanie plików `.ics` (RFC 5545) współpracujących z Apple Calendar, Google Calendar oraz Microsoft Outlook.

### 3. Notatki akademickie, zdalny aparat i skrypty PDF
* **Drzewo przedmiotowe z USOS:** automatyczna hierarchia folderów (*Przedmiot → Typ zajęć (WYK/LAB/CW/PROJ) → Grupa*) budowana na podstawie planu zajęć.
* **Edytor WYSIWYG:** formatowanie tekstu, nagłówki, checklisty, zakreślacz oraz bloki kodu z kolorowaniem składni (C#, Python, SQL, JS, HTML, C++).
* **Bezprzewodowy transfer zdjęć tablicy (P2P Wi-Fi + Cloud Fallback):** przesyłanie zdjęć z aparatu telefonu do edytowanej notatki na komputerze (macOS / Windows) przez lokalną sieć Wi-Fi (wbudowany serwer TCP/HTTP) z automatycznym przełączeniem na chmurę przy pracy w różnych podsieciach.
* **Optymalizacja zdjęć (`WhiteboardImageOptimizer`):** skalowanie do `1800px` (JPEG `0.78`), generowanie miniatur `280px` (JPEG `0.70`), limit wejścia 20 MB oraz weryfikacja nagłówków plików (*magic bytes*: JPEG, PNG, GIF, BMP, WebP, HEIC/HEIF).
* **Eksport PDF (`PdfExportService`):** eksport pojedynczej notatki albo kompilacja wszystkich notatek z danego przedmiotu w jeden zbiorczy skrypt PDF z okładką, spisem treści i zdjęciami tablicy.
* **Trzy poziomy prywatności notatek i Delta Sync:**
  * *Tylko na urządzeniu (`LocalOnly`)* — notatka pozostaje wyłącznie w lokalnej bazie SQLite.
  * *Moje urządzenia (`BetweenDevices`)* — synchronizacja pomiędzy własnym telefonem i komputerem.
  * *Udostępnione grupie (`SharedWithAll`)* — współdzielenie z rocznikiem z opcjonalną ochroną (*Tylko do odczytu dla grupy*).
* **Kosz 7-dniowy (Soft-Delete):** usunięte notatki można przywrócić w ciągu 7 dni przed ich trwałym skasowaniem.

### 4. Globalna wyszukiwarka (`⌘K` / `Ctrl+K`)
* Okno szybkiego wyszukiwania (`GlobalSearchModal`) przeszukujące jednocześnie tytuły i treść notatek, zajęcia w planie (w tym prowadzących i sale) oraz ogłoszenia grupowe.

### 5. Panel starosty i rocznika
* Wprowadzanie zmian w planie rocznika w czasie rzeczywistym (odwołania, zastępstwa, zmiany sal).
* Tablica ogłoszeń z priorytetami (*Ważne*, *Kolokwium*, *Egzamin*, *Zwykłe*).
* Ankiety grupowe z weryfikacją unikalności głosu.

### 6. Wieloplatformowość i UX
* Jedna baza kodu dla **macOS (MacCatalyst)**, **iOS**, **Androida** oraz **Windowsa (WinUI 3 / WebView2)**.
* Interfejs inspirowany **Apple Human Interface Guidelines (HIG)**: motyw ciemny (OLED) i jasny, akcenty kolorystyczne, układ responsywny oraz wersje językowe **PL / EN**.

---

## Architektura i struktura projektu

Logika biznesowa, warstwa sieciowa i lokalna baza SQLite są współdzielone w C# (.NET 10), a warstwa prezentacji korzysta z komponentów Blazor WebView z natywnymi integracjami platformowymi.

```text
PortalStudenta/
├── Portal Studenta/                     # Główny projekt (.NET 10 MAUI Blazor Hybrid)
│   ├── Components/
│   │   ├── Pages/                       # Główne widoki (Home, Schedule, Notes, Starosta,
│   │   │                                # Announcements, Profile, Login, NotFound)
│   │   ├── Layout/                      # MainLayout, EmptyLayout, GlobalSearchModal
│   │   ├── Home/                        # Widżety dashboardu, nadchodzących zajęć i changeloga
│   │   ├── Notes/                       # Drzewo folderów, lista notatek, lightbox, modale aparatu
│   │   ├── Profile/                     # Modale zarządzania grupą, rolą Starosty i uczelnią
│   │   ├── Schedule/                    # Modale szczegółów, edycji, przesunięć i eksportu planu
│   │   └── Starosta/                    # Zakładki panelu Starosty (plan, komunikaty, ankiety, grupa)
│   ├── Services/
│   │   ├── Firebase/                    # FirebaseService (Core, Events, Groups, Notes, Polls, Camera)
│   │   ├── Notes/                       # NoteService (Core, Crud, Folders, Attachments, CloudSync)
│   │   │                                # oraz NoteHtmlSanitizer.cs
│   │   ├── Schedule/                    # ScheduleService (Core, Cache, CloudSync, Modifications, UsosSync)
│   │   ├── UsosApiService.cs            # Klient HTTP USOS API (OAuth 1.0a)
│   │   ├── UsosAuthService.cs           # Przepływ OAuth 1.0a + SecureStorage / AES-256-GCM
│   │   ├── UsosSecrets.cs               # Konfiguracja proxy OAuth oraz fallback kluczy XOR + ZeroMemory
│   │   ├── FirebaseAuthService.cs       # Wymiana sesji USOS na Firebase Custom Token (RS256)
│   │   ├── NotificationService.cs       # Planowanie i obsługa powiadomień (z Logic i Schedulerem)
│   │   ├── BackgroundSyncService.cs     # Centralna pętla synchronizacji w tle i wykrywanie sieci
│   │   ├── PdfExportService.cs          # Eksport pojedynczych notatek i zbiorczych skryptów PDF
│   │   ├── WhiteboardImageOptimizer.cs  # Skalowanie, kompresja i weryfikacja magic bytes zdjęć
│   │   ├── LocalNetworkCameraServer.cs  # Lokalny serwer P2P Wi-Fi (token 256-bit, X-Auth-Token)
│   │   ├── CalendarExportService.cs     # Generator kalendarza iCalendar (.ics, RFC 5545)
│   │   └── WebViewPermissionHelper.cs   # Walidacja originu BlazorWebView dla uprawnień multimediów
│   ├── Platforms/                       # Natywny kod platformowy (Android, iOS, MacCatalyst, Windows)
│   └── wwwroot/                         # Style CSS oraz obsługa edytora (notes-editor.js)
├── PortalStudenta.Tests/                # 38 plików testowych — 704 testy jednostkowe i bezpieczeństwa (xUnit)
├── cloudflare-worker/                   # Bezstanowe proxy OAuth 1.0a i generator tokenów Firebase (RS256)
├── scripts/                             # Skrypty lokalnego budowania paczek Release (Android / iOS)
└── .github/workflows/                   # Automatyzacja CI (ci.yml) oraz wydań wieloplatformowych (release.yml)
```

---

## Bezpieczeństwo i prywatność

### Architektura danych i uwierzytelniania
* **Oficjalne logowanie CAS / USOS:** hasło uczelniane wpisywane jest wyłącznie na stronie logowania uczelni — aplikacja nigdy go nie odczytuje ani nie przechowuje.
* **Bezstanowe proxy podpisujące OAuth i autoryzacja Firebase (`cloudflare-worker`):** w wydaniach produkcyjnych żądania OAuth 1.0a do USOS podpisywane są przez bezstanowy worker w Cloudflare Workers (`OAuthProxyBaseUrl`) z białą listą dozwolonych prefiksów endpointów USOS (ochrona przed SSRF). Dzięki temu klucze konsumenta USOS nie są zaszyte w binariach aplikacji. Po pomyślnym uwierzytelnieniu USOS worker wystawia krótkotrwały, podpisany **Firebase Custom Token (RS256 JWT)** obsługiwany przez `FirebaseAuthService`, a sam nie zapisuje haseł, tokenów, ocen ani danych osobowych.
* **Lokalne przechowywanie tokenów (`SecureStorage`):** tokeny dostępowe USOS zapisywane są wyłącznie na urządzeniu użytkownika — w **Apple Keychain** (iOS/macOS), **Android Keystore** (Android) lub zaszyfrowanym magazynie **AES-256-GCM** (Windows). Na Androidzie dodatkowo wyłączono kopie zapasowe i ekstrakcję danych aplikacji (`allowBackup="false"`, `fullBackupContent="false"`). Dostęp można w każdej chwili cofnąć w ustawieniach konta USOS.
* **Zakres danych w Firebase Realtime Database:**
  * *Dane pozostające wyłącznie lokalnie:* dane profilu z USOS (imię, nazwisko, kierunek), tokeny OAuth oraz lokalna baza notatek SQLite (`LocalOnly`).
  * *Dane przechowywane w Firebase:* konfiguracja połączenia (`app_config`), treści grupowe (`groups`: ogłoszenia z etykietą roli np. `Starosta`, ankiety, modyfikacje planu), komunikaty systemowe (`system_announcements`) oraz węzeł użytkownika indeksowany technicznym identyfikatorem USOS (`users/{id}`): kod grupy i rola (`membership`), znaczniki czasu i identyfikatory usuniętych notatek do Delta Sync (`notes_meta`, `deleted_notes`), opcjonalnie zsynchronizowane przez użytkownika notatki (`BetweenDevices` / `SharedWithAll`) oraz tymczasowa sesja parowania zdalnego aparatu (`camera_sessions`).
* **Fallback kluczy w buildach lokalnych (`UsosSecrets`):** przy ręcznym budowaniu bez proxy klucze lokalne mogą być zaciemnione tablicą bajtów XOR i dekodowane na stosie (`stackalloc byte`) z czyszczeniem pamięci przez `CryptographicOperations.ZeroMemory`.
* **Zabezpieczenie transferu P2P Wi-Fi (`LocalNetworkCameraServer`):** serwer nasłuchuje wyłącznie na prywatnych adresach IPv4 (RFC 1918), wymaga jednorazowego **256-bitowego** tokenu sesyjnego w nagłówku `X-Auth-Token` (weryfikowanego przez `SHA256` + `CryptographicOperations.FixedTimeEquals` przed odczytem treści), ogranicza liczbę jednoczesnych połączeń (maks. 4), wielkość nagłówków (64 KB) i pliku (25 MB) oraz waliduje typ MIME (`image/jpeg`, `image/png`, `image/webp`) i docelowy URL (ochrona przed SSRF).

### Zabezpieczenia i jakość kodu
* **Trójwarstwowa ochrona przed XSS (Defense-in-Depth):**
  1. Warstwa C# (`NoteService.StripHeavyDataUris` → `NoteHtmlSanitizer.Sanitize`) — sanitizacja oparta o bibliotekę **`HtmlSanitizer`** (`Ganss.Xss` / parser HTML5 **`AngleSharp`**) ze ścisłą białą listą dozwolonych tagów, atrybutów, klas CSS oraz schematów URI (`https`, `http`, bezpieczne `data:image/*` bez SVG).
  2. Warstwa JS (`notesEditor.sanitizeHtml`) — czyszczenie HTML przez izolowany `DOMParser` ze ścisłą białą listą tagów (`ALLOWED_TAGS`), atrybutów (`ALLOWED_ATTRS`) i bezpiecznych obrazów Base64.
  3. Warstwa eksportu (`PdfExportService.SanitizeNoteHtml`) — oczyszczanie treści przez `NoteHtmlSanitizer`, nagłówek CSP (`DocumentCspContent`), kodowanie metadanych (`WebUtility.HtmlEncode`) oraz walidacja ścieżek załączników (`ResolveVerifiedAttachmentPath`).
* **Ochrona przed Path Traversal i SSRF:** walidacja identyfikatorów załączników, biała lista rozszerzeń (`.jpg`, `.jpeg`, `.png`, `.webp`, `.heic`, `.pdf`), walidacja originu w `WebViewPermissionHelper` oraz ukrycie szczegółów wyjątków w `ErrorBoundary` dla wydań Release.
* **Szyfrowanie transportu (HTTPS/TLS):** ruch zewnętrzny wymusza HTTPS oraz TLS 1.2/1.3 z pełną weryfikacją certyfikatu (`SslPolicyErrors.None`). Na iOS domyślny Apple ATS blokuje nieszyfrowany ruch zewnętrzny przy włączonym `NSAllowsLocalNetworking = true` dla lokalnego Wi-Fi P2P; na Androidzie `usesCleartextTraffic="false"` i `network_security_config.xml` blokują zewnętrzny ruch HTTP.
* **Pokrycie testami:** **704 testy jednostkowe i bezpieczeństwa xUnit** (w tym fuzzing XSS/NoSQL, kontrola dostępu, współbieżność, sygnatury OAuth, parser planu i cache, powiadomienia, SQLite, GitHub Releases changelog oraz eksport `.ics`) oraz testy jednostkowe Workera (`node:test`).

---

## Weryfikacja i budowanie (dla audytorów)

1. **Opcjonalna konfiguracja lokalnych kluczy USOS API (tylko do budowania bez proxy):**  
   Skopiuj `Portal Studenta/Services/UsosSecrets.Local.cs.example` jako `Portal Studenta/Services/UsosSecrets.Local.cs` (plik ignorowany przez Git).

2. **Kompilacja dla wybranych platform:**
   ```bash
   dotnet build "Portal Studenta/Portal Studenta.csproj" -f net10.0-maccatalyst
   dotnet build "Portal Studenta/Portal Studenta.csproj" -f net10.0-android
   dotnet build "Portal Studenta/Portal Studenta.csproj" -f net10.0-ios -r ios-arm64 -p:EnableCodeSigning=false -p:CodesignRequireProvisioningProfile=false
   ```

3. **Uruchomienie testów jednostkowych i bezpieczeństwa:**
   ```bash
   dotnet test PortalStudenta.Tests/PortalStudenta.Tests.csproj
   ```

---

## Licencja i zastrzeżenia prawne

Wszelkie prawa zastrzeżone (**All Rights Reserved**). Kod źródłowy udostępniono w serwisie GitHub wyłącznie w celach wglądu i audytu bezpieczeństwa — kopiowanie, modyfikowanie, redystrybucja oraz wykorzystywanie kodu w celach komercyjnych lub produkcyjnych bez uprzedniej pisemnej zgody autora są zabronione. Szczegółowe warunki znajdują się w pliku [LICENSE](LICENSE).

Aplikacja jest nieoficjalnym projektem studenckim i udostępniana jest w stanie „tak, jak jest” (**AS-IS**), bez jakichkolwiek gwarancji ciągłości działania ani pełnej aktualności danych pobieranych z systemów uczelnianych.
