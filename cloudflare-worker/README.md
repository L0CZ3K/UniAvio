# UniAvio Auth Proxy (Cloudflare Worker)

Bezserwerowy mikro-backend na Cloudflare Workers (zero ciężkich zależności, czyste Web Crypto API), pełniący dwie funkcje dla aplikacji **UniAvio (Portal Studenta)**:

1. **Proxy OAuth 1.0a dla USOS API** — podpisuje zapytania po stronie serwera, dzięki czemu `ConsumerKey` oraz `ConsumerSecret` nie znajdują się w kodzie aplikacji klienckiej.
2. **Wystawca tokenów Firebase Custom Token (RS256 JWT)** — po weryfikacji tokenu OAuth 1.0a w USOS (`GET /services/users/user?fields=id|student_number`) wystawia podpisany token JWT dla Firebase Authentication przypisany do zsanityzowanego numeru albumu (`uid`).

---

## Wymagania wstępne

- Zainstalowany **Node.js** (np. `brew install node` na macOS) wraz z `npm` / `npx`.
- Darmowe konto w [Cloudflare Dashboard](https://dash.cloudflare.com/).
- Klucze aplikacji USOS (`ConsumerKey`, `ConsumerSecret`) dla Politechniki Śląskiej.
- Plik JSON konta serwisowego Firebase (Service Account).

---

## 1. Logowanie do Cloudflare Wrangler

Uruchom w katalogu `cloudflare-worker/`:

```bash
cd cloudflare-worker
npx wrangler login
```

Przeglądarka poprosi o autoryzację CLI `wrangler`.

---

## 2. Pobranie danych konta serwisowego Firebase

1. Otwórz [Firebase Console](https://console.firebase.google.com/) i wybierz projekt UniAvio.
2. Wejdź w **Project settings** (ikona koła zębatego) → zakładka **Service accounts**.
3. Kliknij **Generate new private key** i pobierz plik `.json`.
4. **Nie zapisuj ani nie commituj tego pliku JSON w repozytorium.** Po ustawieniu sekretów usuń go lub przenieś poza repozytorium.
5. Z pobranego pliku JSON skopiuj dwa pola:
   - `client_email` (np. `firebase-adminsdk-xxxxx@twoj-projekt.iam.gserviceaccount.com`),
   - `private_key` (ciąg zaczynający się od `-----BEGIN PRIVATE KEY-----\n...` wraz z `\n` i `-----END PRIVATE KEY-----\n`).

---

## 3. Ustawienie sekretów (`wrangler secret put`)

Ustaw każdy z czterech wymaganych sekretów w środowisku Cloudflare:

```bash
cd cloudflare-worker

npx wrangler secret put USOS_POLSL_KEY
npx wrangler secret put USOS_POLSL_SECRET
npx wrangler secret put FIREBASE_CLIENT_EMAIL
npx wrangler secret put FIREBASE_PRIVATE_KEY
```

### Jak poprawnie wkleić `FIREBASE_PRIVATE_KEY`?

Gdy `npx wrangler secret put FIREBASE_PRIVATE_KEY` poprosi o wartość sekretu:
- Wklej wartość pola `"private_key"` z pliku JSON **bez otaczających cudzysłowów** — Worker automatycznie obsłuży zarówno dosłowne sekwencje `\n`, jak i wieloliniowy klucz PEM.
- Alternatywnie możesz wkleić wieloliniowy blok PEM bezpośrednio z pliku lub wczytać go z JSON bez kopiowania ręcznego (przy użyciu `jq` lub `node`):
  ```bash
  jq -r '.private_key' /sciezka/do/service-account.json | npx wrangler secret put FIREBASE_PRIVATE_KEY
  ```

---

## 4. Testy jednostkowe i lokalne uruchomienie

### Testy w Node.js (bez zależności zewnętrznych)

```bash
cd cloudflare-worker
node --test test/oauth1.test.mjs
```

### Lokalne uruchomienie Workera (`wrangler dev`)

Utwórz niecommitowany plik `cloudflare-worker/.dev.vars` (zabezpieczony w `.gitignore`):

```ini
USOS_POLSL_KEY=twoj_consumer_key
USOS_POLSL_SECRET=twoj_consumer_secret
FIREBASE_CLIENT_EMAIL=firebase-adminsdk-xxxxx@twoj-projekt.iam.gserviceaccount.com
FIREBASE_PRIVATE_KEY="-----BEGIN PRIVATE KEY-----\n...\n-----END PRIVATE KEY-----\n"
```

Następnie uruchom lokalny serwer:

```bash
npx wrangler dev
```

---

## 5. Wdrożenie i weryfikacja (`/health`)

Wdróż Workera na darmowy plan `workers.dev`:

```bash
cd cloudflare-worker
npx wrangler deploy
```

Po wdrożeniu `wrangler` wypisze adres URL (np. `https://uniavio-auth-proxy.<subdomena>.workers.dev`). Sprawdź działanie endpointu `/health`:

```bash
curl https://uniavio-auth-proxy.<subdomena>.workers.dev/health
```

Oczekiwana odpowiedź (`200 OK`):

```json
{"status":"ok"}
```

---

## Dostępne endpointy

| Metoda i ścieżka | Opis |
| :--- | :--- |
| `GET /health` | Prosty health-check (`{"status":"ok"}`) |
| `POST /oauth/request-token` | Pobiera USOS `request_token` i zwraca `authorize_url` (waliduje `uni` i schemat `uniavio://`) |
| `POST /oauth/access-token` | Wymienia `oauthVerifier` na docelowy `access_token` w USOS |
| `POST /usos/proxy` | Podpisuje `GET` dla dozwolonych prefiksów USOS API (ochrona przed SSRF) |
| `POST /firebase/token` | Weryfikuje token w USOS `/services/users/user` i wystawia Firebase Custom Token RS256 |
