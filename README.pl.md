# Plugin Filmodex dla Jellyfina

*English version: [README.md](README.md)*

Pokazuje filmy i seriale z Twojego Jellyfina w Twoim własnym **portalu Filmodex**. To prywatna strona, na której kilka osób może przeglądać, co jest dostępne na jednym lub kilku serwerach Jellyfin.

> **Beta (0.10.1).** Przed instalacją zrób kopię zapasową Jellyfina i zacznij od jednej małej biblioteki.

Bez portalu plugin nic nie robi. Portal uruchamiasz samodzielnie: [jak go zainstalować](https://github.com/0jarek/filmodex-portal/blob/main/README.pl.md#instalacja).

## Co robi

- Wysyła listę filmów i seriali z wybranych bibliotek, z okładkami, rozdzielczością oraz językami dźwięku i napisów.
- Wysyła zmiany, zwykle w ciągu minuty, a raz dziennie porównuje całą listę z portalem.
- Zostawia filmy w portalu, gdy dysk jest odłączony albo folder jest nieczytelny.
- Na życzenie łączy konto Jellyfina z kontem w portalu. Portal pokazuje wtedy też historię oglądania i ulubione.

Plugin nie zmienia plików, bibliotek, kont ani ustawień Jellyfina. Jedyny wyjątek to ulubione połączonej osoby, które portal może dodać i usunąć. Awaria portalu nie zatrzymuje Jellyfina.

## Wymagania

- Jellyfin **12.4**
- działający portal Filmodex, do którego Jellyfin ma dostęp, najlepiej przez `https://`
- jednorazowy kod od głównego administratora portalu

## Instalacja

1. W Jellyfinie otwórz **Kokpit → Wtyczki → Zarządzaj repozytoriami** i kliknij **Nowe repozytorium**.
2. W polu **Nazwa repozytorium** wpisz `Filmodex`. W polu **Adres URL repozytorium** wklej poniższy adres i kliknij **Dodaj**.

```
https://raw.githubusercontent.com/0jarek/filmodex-plugin/main/manifest.json
```

3. Wróć do **Kokpit → Wtyczki**, wybierz **Dostępne**, otwórz **Filmodex** i kliknij **Instalacja**.
4. Otwórz **Kokpit** i kliknij **Ponowne uruchomienie**.
5. Otwórz **Kokpit → Wtyczki → Filmodex → Ustawienia**, wpisz adres portalu i kod, a potem wybierz biblioteki.

Szczegóły opisuje [instrukcja instalacji](docs/pl/INSTALLATION.md).

## Dane i prywatność

Plugin wysyła dane tylko do portalu, którego adres wpiszesz.

| Kiedy | Co jest wysyłane |
|---|---|
| Zawsze | Wpisana nazwa serwera, wersje Jellyfina i pluginu, nazwy wybranych bibliotek, a dla każdej pozycji: tytuły, rok, numery IMDb, TMDB i TVDB, dane o pliku (rozmiar, długość, kodeki, języki), data dodania i okładka |
| Gdy portal o to poprosi | Opis, gatunki, kraje, obsada, reżyserzy, czas trwania, kategoria wiekowa, ocena |
| Tylko dla połączonych kont | Obejrzane i zaczęte filmy i odcinki oraz ulubione |
| Nigdy | Ścieżki plików, nazwy użytkowników Jellyfina, hasła, klucze API, adresy IP, urządzenia, dane z niewybranych bibliotek |

Gdy film lub serial nie ma metadanych, jego tytułem może być nazwa pliku lub folderu. [Pełna lista](docs/pl/OPERATION.md#jakie-dane-są-wysyłane) jest w instrukcji obsługi.

## Aktualizacja

Jellyfin sam pobiera nowe wersje. Działają po następnym ponownym uruchomieniu. Połączenie i ustawienia zostają. [Jak zaktualizować od razu](docs/pl/INSTALLATION.md#aktualizacja).

Co się zmieniło: [CHANGELOG.md](CHANGELOG.md) (po angielsku).

## Odinstalowanie

W ustawieniach pluginu kliknij **Odłącz od portalu**, potem **Odinstaluj** w **Kokpit → Wtyczki → Filmodex** i uruchom Jellyfina ponownie.

## Dokumentacja

| Dokument | Co zawiera |
|---|---|
| [Instalacja](docs/pl/INSTALLATION.md) | Instalacja, połączenie, aktualizacja, odinstalowanie |
| [Obsługa](docs/pl/OPERATION.md) | Ustawienia, kopia zapasowa, typowe problemy, wysyłane dane |
| [Jak działa](docs/pl/HOW-IT-WORKS.md) | Co i kiedy robi plugin, z diagramami |
| [Łączenie konta](docs/pl/LINKING.md) | Dla osób, które korzystają z portalu |
| [Rozwój](docs/pl/DEVELOPMENT.md) | Budowanie, testy, wydania |

## Budowanie

Potrzebne są .NET 10 SDK i Python 3:

```bash
python3 tools/release.py --check
dotnet build src/Jellyfin.Plugin.Filmodex -c Release -o .dev/release
```

Pierwsza komenda sprawdza, czy z Twojego kodu powstaje dokładnie wydany plik. Więcej w [DEVELOPMENT.md](docs/pl/DEVELOPMENT.md).

## Licencja

[AGPL-3.0](LICENSE)
