# Rozwój

*English version: [../DEVELOPMENT.md](../DEVELOPMENT.md)*

Komentarze w kodzie, nazwy testów i ich wyniki są po polsku. Do dziennika Jellyfina plugin pisze po angielsku.

## Budowanie

Potrzebny jest .NET 10 SDK. W głównym folderze:

```bash
dotnet build src/Jellyfin.Plugin.Filmodex -c Release -o .dev/release
```

Wynik to jeden plik: `.dev/release/Jellyfin.Plugin.Filmodex.dll`.

## Nowe wydanie

1. Zmień `Version` i `AssemblyVersion` w `src/Jellyfin.Plugin.Filmodex/Jellyfin.Plugin.Filmodex.csproj`.
2. Dopisz część do `CHANGELOG.md`, np. `## 0.10.0-beta`, po angielsku. Jellyfin pokazuje jej tekst przy wersji.
3. Zbuduj ZIP i zaktualizuj `manifest.json`:

```bash
python3 tools/release.py
```

4. Popraw wersję w obu plikach README.
5. Opublikuj `artifacts/filmodex-<wersja>.zip` w wydaniu na GitHubie. Skrypt podaje tag. **Zrób to przed wysłaniem `manifest.json`**, bo Jellyfin pobiera plik spod adresu, który tam jest.

Nie pakuj pliku ponownie: Jellyfin porównuje jego MD5 z tym w `manifest.json`. Ten sam kod i to samo SDK dają ten sam ZIP, w dowolnym folderze. Ta komenda to sprawdza i niczego nie zmienia:

```bash
python3 tools/release.py --check
```

Wersje 0.10.0 i 0.10.1 powstały z SDK 10.0.116. Inne SDK może dać inny plik.

## Testy

Potrzebne są też Docker, Python 3, Node.js 22, ffmpeg i dostęp do Internetu, bo jedna grupa sprawdza TMDB. Wszystko jednym poleceniem:

```bash
python3 tests/uruchom.py
```

Trwa to około dziesięciu minut. Kod wyjścia 1 oznacza błąd, a szczegóły są w `.dev/e2e/<grupa>.log`. Grupy działają równolegle, każda z własnym Jellyfinem i własnym mockiem portalu. Można uruchomić wybrane:

```bash
python3 tests/uruchom.py jednostkowe strona
```

| Grupa | Co sprawdza |
|---|---|
| `jednostkowe` | Testy jednostkowe: podpis, mapowanie pól, kolejkę, błędy portalu, okładki |
| `pelny` | Instalację, rejestrację, synchronizację, okładkę ponad 5 MiB, prywatność, odinstalowanie |
| `katalog` | Dodanie repozytorium i instalację na stronie Jellyfina, a potem samoczynną aktualizację. Wymaga ZIP-a z `tools/release.py`. |
| `awarie` | Odłączony i nieczytelny dysk, celowo pustą bibliotekę, powrót portalu po nieudanych próbach |
| `duch` | Błąd Jellyfina po usunięciu pliku, restart w trakcie wysyłania, niedostępny portal |
| `edycje` | Zmianę opisu, gatunku, obsady i okładki w Jellyfinie oraz ponowne wysłanie na prośbę portalu |
| `seriale` | Dane seriali i odcinków, zmiany, usuwanie, nieczytelne foldery, prywatność tytułów |
| `porownanie` | Porównanie checksumów: zgodne, różnice, odłączony dysk, przerwanie, prośbę o pełną listę, stronę ustawień |
| `zatrzymanie` | Zatrzymanie zadania w Jellyfinie: brak nowego przebiegu, także po restarcie, potem następny termin, przycisk i prośbę portalu |
| `import` | Pierwszy import: co czeka, zmiany i restart w trakcie, komunikaty na stronie |
| `import-niepelny` | Pierwszy import z odłączonym dyskiem: koniec importu, ostrzeżenie, powrót dysku |
| `nazwy` | Filmy rozpoznawane po nazwie pliku, z TMDB i bez |
| `strona` | Stronę ustawień w przeglądarce, po polsku i angielsku |
| `zgody` | Zgody na `http://` i na nieznany certyfikat, ich cofnięcie, zmianę adresu, log. Wymaga `openssl`. |
| `historia` | Odtwarzanie, ręczne oznaczanie, wersje, zniknięcia plików, awarię portalu, usunięte konto, prywatność |
| `konta` | Stronę łączenia na komputerze i telefonie, Szybkie połączenie, odmowy, powiązania w ustawieniach |
| `kopia` | Odtworzenie Jellyfina z kopii, ponowne łączenie, nowy Jellyfin ze starym folderem pluginu, podścieżkę za reverse proxy |
| `ulubione` | Ulubione w obie strony, konflikty, brak dostępu, zniknięcie pliku, czas zatrzymania Jellyfina |
| `ulubione-wyscig` | 400 zmian ulubionych dokładnie w trakcie zapisywania pozycji oglądania |
| `aktualizacja`, `aktualizacja-020` … `aktualizacja-092` | Przejście z wersji starszych niż pierwsze publiczne wydanie. Grupa jest pomijana, gdy w `artifacts/` nie ma starego ZIP-a. |
| `aktualizacja-0100` | Przejście z 0.10.0 z katalogu: harmonogram zostaje, a nazwy zależą od języka serwera. Wymaga `artifacts/filmodex-0.10.0.zip` ze strony wydań. |
| `historia-duzo` | Pierwsze pobranie 5500 pozycji. Tylko na życzenie. |
| `portal` | Plugin z prawdziwym portalem, w osobnej kopii z własną bazą. Tylko na życzenie. Wymaga ZIP-a wersji 0.6.0, obrazów Dockera z portalem i zmiennej `FILMODEX_PORTAL_DIR` z folderem źródeł portalu. |

Testy używają kontenerów `filmodex-e2e-*` i portów 18110–18145, 18210–18245 i 18310–18345, tylko lokalnie. Kontenery znikają po teście. Dane testowe są w `.dev/`, poza Gitem.

## Duża biblioteka

Pomiar na próbnym Jellyfinie (4 rdzenie, 3 GB pamięci): 500 seriali i 25 000 odcinków. Portal był zastąpiony mockiem. Prawdziwy przetwarza dane dłużej.

| Codzienne zadanie | Wysłane dane | Requesty | Czas | Najwyższa pamięć Jellyfina |
|---|---|---|---|---|
| Cała lista, bez porównywania | 20,4 MB | 265 | 70–106 s | 393–409 MB |
| Nic się nie zmieniło | 269 bajtów | 5 | 16–17 s | 407–422 MB |
| 10 różnic | 8,7 KB, odebrane ok. 120 KB | 9 | 16–17 s | 409–417 MB |
| Pierwsza noc po aktualizacji pluginu | 269 bajtów | 5 | 59 s | 432 MB |

Czas porównania to głównie odczyt z Jellyfina: listy, wszystkich seriali i jednej siódmej odcinków. Pierwszej nocy po aktualizacji plugin odczytuje wszystkie odcinki. Komputer był zajęty też innymi zadaniami, a próby były po dwie, więc czasy są orientacyjne. Odebrane dane są oszacowane z liczby wierszy.

Pomiar można powtórzyć poniższymi komendami. Druga trwa około 40 minut, bo tyle Jellyfin skanuje bibliotekę:

```bash
python3 tests/uruchom.py jednostkowe
python3 tests/e2e/duzo.py przygotuj
python3 tests/e2e/duzo.py mierz
python3 tests/e2e/duzo.py sprzataj
```

## Układ kodu

- `src/Jellyfin.Plugin.Filmodex/`: plugin. `Portal` to połączenie i podpisy, `Storage` pliki stanu, `Catalog` odczyt z Jellyfina, `Sync` synchronizacja, `Links` połączone konta, historia i ulubione, `Web` strony ustawień i łączenia.
- `tests/Filmodex.Atrapa/`: mock portalu.
- `tests/Jellyfin.Plugin.Filmodex.Tests/`: testy jednostkowe. `tests/e2e/`: testy z prawdziwym Jellyfinem.
- `tools/release.py`: buduje wydanie.
- `manifest.json`: repozytorium wtyczek, które czyta Jellyfin.
