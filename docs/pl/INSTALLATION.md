# Instalacja pluginu Filmodex

*English version: [../INSTALLATION.md](../INSTALLATION.md)*

Plugin instalujesz w przeglądarce, z katalogu wtyczek Jellyfina. Tak był sprawdzany z Jellyfinem **12.4** w Dockerze na Linuksie.

Potrzebujesz:

- konta administratora w Jellyfinie,
- działającego [portalu Filmodex](https://github.com/0jarek/filmodex-portal),
- adresu portalu i jednorazowego kodu od głównego administratora portalu. Kod działa 24 godziny. Jak go utworzyć, opisuje [instrukcja portalu](https://github.com/0jarek/filmodex-portal/blob/main/docs/pl/ADMINISTRATOR.md#podłączenie-serwera-jellyfin).

To wersja beta. Przed instalacją zrób kopię zapasową folderu konfiguracji Jellyfina.

## 1. Dodaj repozytorium

1. W Jellyfinie otwórz **Kokpit → Wtyczki** i kliknij **Zarządzaj repozytoriami**.
2. Kliknij **Nowe repozytorium**.
3. W polu **Nazwa repozytorium** wpisz `Filmodex`. W polu **Adres URL repozytorium** wklej:

```
https://raw.githubusercontent.com/0jarek/filmodex-plugin/main/manifest.json
```

4. Kliknij **Dodaj**.

## 2. Zainstaluj plugin

1. Wróć do **Kokpit → Wtyczki**, wybierz **Dostępne** i otwórz **Filmodex**.
2. Kliknij **Instalacja**. Jellyfin ostrzega przed wtyczkami spoza projektu. Kliknij **Instalacja** jeszcze raz.
3. Otwórz **Kokpit** i kliknij **Ponowne uruchomienie**. Jellyfin będzie przez chwilę niedostępny.

W **Kokpit → Wtyczki → Zainstalowano** powinien być teraz Filmodex.

Jeśli pluginu nie ma na liście, sprawdź adres repozytorium i to, czy Jellyfin ma dostęp do Internetu.

## 3. Połącz z portalem

1. W Jellyfinie otwórz **Kokpit → Wtyczki → Filmodex → Ustawienia**.
2. Wpisz adres portalu, najlepiej zaczynający się od `https://`, kod i nazwę serwera. Tę nazwę zobaczą użytkownicy portalu.
3. Kliknij **Połącz**.
4. Poproś głównego administratora portalu o zatwierdzenie serwera. Do tego czasu stan to „czeka na zatwierdzenie w portalu” i nic nie jest wysyłane.

Plugin łączy się bez pytania z adresem `https://`, który ma zaufany certyfikat, i z `http://localhost`. Adres `http://` i nieznany certyfikat, np. wystawiony samemu sobie, wymagają zaznaczenia zgody pod adresem. Co wtedy ryzykujesz, opisuje [OPERATION.md](OPERATION.md#adres-portalu-i-słabsze-połączenie).

## 4. Wybierz biblioteki

Na początku żadna biblioteka nie jest zaznaczona. Zaznacz te, które mają być widoczne w portalu, i kliknij **Zapisz wybór bibliotek**. Przy nazwie widać rodzaj biblioteki (filmy, seriale albo jedno i drugie) i liczbę pozycji.

Seriale trafiają do portalu tylko wtedy, gdy portal je przyjmuje. Jeśli jeszcze nie, strona o tym informuje, a plugin wyśle je sam, gdy będzie można. Jak ułożyć pliki seriali, opisuje [OPERATION.md](OPERATION.md#seriale).

Po zatwierdzeniu serwera pierwsza synchronizacja rusza sama, najpóźniej w ciągu 15 minut. Żeby nie czekać, kliknij **Sprawdź połączenie**. Strona pokazuje wtedy **Trwa pierwszy import** z postępem. Gdy zmieni się to na **Portal przyjął wszystkie dane** z datą, wszystko jest gotowe. Starszy portal tego nie potwierdza i wtedy wystarczy data ostatniej pełnej synchronizacji. To, że film lub serial jest na tym serwerze, zobaczą w portalu tylko osoby przypisane do serwera przez administratora portalu.

## Aktualizacja

Połączenie, wybór bibliotek i połączone konta zostają.

Jellyfin szuka nowych wersji przy starcie i raz dziennie, i sam je pobiera. Nowa wersja działa po następnym ponownym uruchomieniu Jellyfina.

Żeby zaktualizować od razu, otwórz **Kokpit → Harmonogram zadań**, uruchom zadanie **Aktualizuj wtyczki** (albo **Update Plugins**), a potem uruchom Jellyfina ponownie.

## Odinstalowanie

1. W ustawieniach pluginu kliknij **Odłącz od portalu**. Portal przestanie pokazywać filmy i seriale z tego serwera. Jeśli portal wtedy nie działa, poproś głównego administratora o cofnięcie serwera.
2. W **Kokpit → Wtyczki → Filmodex** kliknij **Odinstaluj**.
3. Uruchom Jellyfina ponownie.

Dane połączenia zostają w Jellyfinie na wypadek ponownej instalacji.

## Nazwa kontenera i folder konfiguracji

Są potrzebne tylko do komend w terminalu: przy kopii zapasowej, czytaniu dziennika i własnym certyfikacie. Jeśli pojawi się „Permission denied”, poprzedź komendę słowem `sudo`.

Lista kontenerów:

```bash
docker ps --format '{{.Names}}  {{.Image}}'
```

Wpisz nazwę swojego kontenera zamiast `jellyfin`:

```bash
KONTENER=jellyfin
docker inspect "$KONTENER" --format '{{range .Mounts}}{{.Source}} -> {{.Destination}}{{println}}{{end}}'
```

Znajdź wiersz kończący się na `-> /config`. Ścieżka po lewej to folder konfiguracji. Wpisz ją tutaj:

```bash
KONFIG=/srv/jellyfin/config
```

Terminal pamięta obie wartości tylko do zamknięcia. W nowym oknie wpisz je ponownie.

## Certyfikat wystawiony samemu sobie

Zamiast wyłączać sprawdzanie certyfikatu, dodaj go do zaufanych w Jellyfinie. To bezpieczniejsze: plugin dalej sprawdza, czy rozmawia z Twoim portalem, i nie potrzebuje żadnej zgody.

1. Weź od administratora portalu plik certyfikatu, np. `portal.crt`. To plik tekstowy, który zaczyna się od `-----BEGIN CERTIFICATE-----`. **Nie bierz klucza prywatnego.**
2. Ustaw `KONFIG` tak, jak opisano [wyżej](#nazwa-kontenera-i-folder-konfiguracji). W folderze z certyfikatem wpisz:

```bash
mkdir -p "$KONFIG/zaufane"
cp portal.crt "$KONFIG/zaufane/portal.crt"
chown -R --reference="$KONFIG" "$KONFIG/zaufane"
```

3. Dodaj kontenerowi Jellyfina zmienną środowiskową. W pliku Compose, przy Jellyfinie:

```yaml
    environment:
      SSL_CERT_DIR: /etc/ssl/certs:/config/zaufane
```

4. Zapisz plik i w jego folderze wpisz `docker compose up -d`. Sam restart kontenera nie wystarczy.
5. W ustawieniach pluginu wpisz adres `https://` bez zaznaczania zgody. Jeśli była zaznaczona, odznacz ją, kliknij **Zapisz adres**, a potem **Zmień sekret**.

- Adres w pluginie musi być wpisany w certyfikacie, a certyfikat nie może być przeterminowany.
- Po wymianie certyfikatu portalu podmień też ten plik i uruchom Jellyfina ponownie.
- `/etc/ssl/certs` musi zostać w tej zmiennej. Bez niego Jellyfin może stracić połączenie z innymi stronami, np. z TMDB.
- Temu certyfikatowi zaufa cały Jellyfin, nie tylko plugin.
