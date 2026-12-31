# Obsługa pluginu Filmodex

*English version: [../OPERATION.md](../OPERATION.md)*

Ustawienia są w **Kokpit → Wtyczki → Filmodex → Ustawienia**. Widzi je tylko administrator Jellyfina. Przycisk w prawym górnym rogu przełącza język polski i angielski.

Komendy poniżej używają wartości `KONTENER` i `KONFIG`. Jak je ustawić, opisuje [INSTALLATION.md](INSTALLATION.md#nazwa-kontenera-i-folder-konfiguracji).

## Co robi sam

To samo na diagramach: [HOW-IT-WORKS.md](HOW-IT-WORKS.md).

- **Zmiany w bibliotece** wysyła zwykle w ciągu minuty. Podczas skanu biblioteki czeka na jego koniec.
- **Na prośbę portalu** wysyła wskazane tytuły jeszcze raz. Odczytuje je od nowa z Jellyfina, bez skanu biblioteki. Dzieje się to przy najbliższym sprawdzeniu połączenia, czyli w ciągu 15 minut. Żeby nie czekać, kliknij **Sprawdź połączenie**. Ten sam tytuł wysyła na prośbę nie częściej niż co 15 minut.
- **Porównanie z portalem** wykonuje codziennie o 4:00 według zegara kontenera i wysyła tylko różnice. Godzinę zmienisz w **Kokpit → Harmonogram zadań**, w zadaniu **Filmodex: pełna synchronizacja**. Tam też widać postęp i można je przerwać. Po przerwaniu plugin czeka do następnego terminu, najdłużej dobę, także po ponownym uruchomieniu Jellyfina. Wcześniej ruszy, gdy klikniesz **Pełna synchronizacja teraz** albo gdy portal poprosi o pełną listę. W trakcie pierwszego importu czekają też okładki. Starszy portal nie umie porównywać, więc dostaje wtedy całą listę.
- **Gdy portal nie działa**, zapamiętuje zmiany i ponawia wysyłkę coraz rzadziej, najwyżej co 30 minut. Pierwszy udany kontakt kończy to czekanie, więc po powrocie portalu wystarczy kliknąć **Sprawdź połączenie**. Dłużej trwa tylko przerwa, o którą prosi portal, i przerwa po odmowie. Jellyfin działa wtedy normalnie.
- **Stan połączenia** sprawdza co 15 minut.
- **Po odtworzeniu portalu z kopii zapasowej** sam porównuje listę i wysyła różnice, a do starszego portalu całą listę.
- **Gdy portal poprosi o pełną listę**, wysyła ją raz, najwyżej raz na godzinę. Nie uruchamia skanu biblioteki.
- **Historię oglądania** osób, które połączyły konta, wysyła zwykle w kilkanaście sekund po obejrzeniu, przerwaniu lub ręcznym oznaczeniu. W trakcie oglądania nic nie wysyła. Raz dziennie i po starcie Jellyfina porównuje całość.
- **Gdy portal jest w starszej wersji i nie przyjmuje zmian na bieżąco**, strona o tym informuje. Zmiany trafiają wtedy do portalu w codziennej pełnej synchronizacji. Obsługę zmian i okładek plugin sprawdza ponownie co godzinę.

## Pierwszy import

Po połączeniu serwera i wybraniu bibliotek plugin wysyła do portalu całą listę i okładki. Strona pokazuje **Trwa pierwszy import** i postęp.

- **Zmiany w bibliotece, historia oglądania i ulubione czekają**, aż portal potwierdzi, że przyjął wszystko. Nic nie ginie, także po ponownym uruchomieniu Jellyfina.
- **Koniec** oznacza wiersz **Portal przyjął wszystkie dane** z datą. Plugin pyta o to portal co minutę.
- **Gdy jakiś folder jest nieczytelny**, import i tak się kończy, a portal niczego nie usuwa. Strona pokazuje wtedy **Portal przyjął dane, które udało się odczytać** i ostrzeżenie. Ostrzeżenie zostaje, dopóki folder nie wróci. Wtedy plugin sam wyśle całą listę. Starszy portal może tego nie obsłużyć i czekać z końcem importu na folder.
- **Gdy brakuje jakiejś okładki**, portal czeka na nią do godziny, a potem kończy bez niej.
- **Zmiana wyboru bibliotek w trakcie** zaczyna wysyłanie listy od nowa.
- **Starszy portal** nie potwierdza końca. Zmiany czekają wtedy tylko do końca pierwszej pełnej synchronizacji.

Import odbywa się raz. Późniejsze pełne synchronizacje niczego nie wstrzymują.

## Strona ustawień

| Pole lub przycisk | Znaczenie |
|---|---|
| Połączenie | Czy portal zatwierdził serwer |
| Pierwszy import | Kiedy portal potwierdził, że przyjął wszystkie dane |
| Kopie w portalu | Liczba wysłanych plików filmów i odcinków. Dwie wersje filmu to dwie kopie. |
| Seriale w portalu | Liczba wysłanych seriali. Serial bez odcinków nie jest wysyłany. |
| Filmy bez ID | Filmy bez numeru IMDb, TMDB lub TVDB. Też są wysyłane, ale portal kieruje je do moderacji. |
| Odrzucone przez portal | Pozycje, których portal nie przyjął. Plugin wyśle je ponownie po ich zmianie, na prośbę portalu lub w pełnej synchronizacji. |
| Pominięte przez portal | Pozycje, które portal uznał za błędne w ostatniej pełnej synchronizacji lub po niej. Reszta została przyjęta. Po najbliższym porównaniu przechodzą do „Odrzucone przez portal”. |
| Ostatnie porównanie z portalem | Data i wynik. „Zgodne” oznacza, że portal ma dokładnie to samo. „Niepełne” oznacza, że części plików lub folderów nie dało się odczytać i portal nie potwierdził listy. Starszy portal nie porównuje, więc pola nie ma. |
| Wpisy bez pliku | Filmy i odcinki, które Jellyfin ma w bazie, choć pliku już nie ma. Nie są wysyłane. |
| Sprawdź połączenie | Od razu pyta portal o stan |
| Pełna synchronizacja teraz | Wysyła całą listę, także gdy nic się nie zmieniło. Zastąpi ona obecną listę tego serwera w portalu. Historia, oceny i listy użytkowników zostają. |
| Zapisz wybór bibliotek | Odznaczona biblioteka znika z portalu |
| Wysyłaj też seriale | Widoczne przy bibliotece mieszanej, która dotąd wysyłała same filmy |
| Połączone konta | Osoby, których historię oglądania widzi portal. Sekcja jest widoczna tylko wtedy, gdy portal obsługuje łączenie kont. |
| Adres portalu | Zmienia adres bez nowego kodu. Pod adresem są zgody na słabsze połączenie ([opis](#adres-portalu-i-słabsze-połączenie)). |
| Zmień sekret | Wymienia tajny klucz połączenia. Zrób to, jeśli ktoś mógł zobaczyć pliki pluginu lub ich kopię. |
| Odłącz od portalu | Ukrywa filmy i seriale tego serwera i usuwa połączenie. Powrót wymaga nowego kodu. |

## Adres portalu i słabsze połączenie

Portal ma nowy adres? Wpisz go w części **Adres portalu** i kliknij **Zapisz adres**. Plugin zapisze go dopiero, gdy odpowie z niego ten sam portal. Kod, biblioteki i połączone konta zostają.

Najlepszy jest adres `https://` z zaufanym certyfikatem. Dwie zgody pozwalają na mniej. Obie są na początku odznaczone:

| Zgoda | Kiedy ją widać | Co ryzykujesz |
|---|---|---|
| Znam ryzyko, używaj nieszyfrowanego połączenia (http://) | Przy adresie `http://` innym niż `localhost` | Kto ma dostęp do sieci między Jellyfinem a portalem, odczyta wszystko, co wysyła plugin: listę filmów i seriali, historię oglądania i ulubione połączonych osób. Przy łączeniu i zmianie sekretu odczyta też sekret i może podszyć się pod ten serwer. Może też zmieniać odpowiedzi portalu, a przez nie ulubione połączonych osób. |
| Znam ryzyko, nie sprawdzaj certyfikatu portalu | Przy adresie `https://` | To samo, jeśli ktoś w tej sieci podstawi się w miejsce portalu. Plugin tego nie zauważy. |

- Przy certyfikacie wystawionym samemu sobie bezpieczniej [dodać go do zaufanych](INSTALLATION.md#certyfikat-wystawiony-samemu-sobie). Zgoda nie jest wtedy potrzebna.
- Zgoda dotyczy tylko tego adresu. Inny host, port albo zmiana `http` na `https` ją kasuje.
- Dopóki zgoda działa, na górze strony jest ostrzeżenie, a w logu wpis po każdym starcie Jellyfina.
- Odznacz zgodę i zapisz, żeby ją cofnąć. Plugin od razu przestaje wysyłać, dopóki adres nie jest bezpieczny. Biblioteki i kopie w portalu zostają.

**Przejście na `https://`:** wpisz nowy adres i zapisz. Potem kliknij **Zmień sekret**, bo stary mógł zostać odczytany. Strona o tym przypomina.

## Pusty lub odłączony dysk

Gdy folder biblioteki jest pusty albo nieczytelny, plugin **nie usuwa** jej filmów i odcinków z portalu, bo to może być odłączony dysk. Na stronie widać wtedy ostrzeżenie. Po powrocie dysku synchronizacja dokończy się sama.

Jeśli folder jest pusty celowo, kliknij **Folder jest celowo pusty**. Potwierdzenie działa do chwili, gdy w folderze znów coś się pojawi.

Tak samo działa nieczytelny folder pojedynczego serialu lub sezonu. Strona podaje wtedy tytuł serialu.

Są trzy przypadki, których plugin nie odróżni od zwykłego usunięcia plików:

- po odłączeniu dysku w folderze coś zostało, np. `lost+found`,
- w bibliotece filmów nieczytelny jest tylko podfolder, a nie cały folder biblioteki,
- folder serialu lub sezonu jest pusty, bo podłączano w nim osobny dysk.

Pozycje znikną wtedy z portalu i wrócą, gdy Jellyfin znów je zobaczy.

## Seriale

Trzymaj seriale w osobnej bibliotece typu **Seriale**. W bibliotece mieszanej Jellyfin bierze serial bez folderów sezonów za kilka osobnych filmów.

Każdy serial ma własny folder, a w nim foldery sezonów:

```text
seriale/
  breaking.bad.(2008).[imdbid-tt0903747]/
    Season 01/
      breaking.bad.S01E01.mkv
      breaking.bad.S01E02-E03.mkv
    Season 00/
      breaking.bad.S00E01.mkv
```

- **Numer odcinka** zapisuj jako `S01E01`. Kilka odcinków w jednym pliku to `S01E02-E03`.
- **Odcinki specjalne** to sezon 0, folder `Season 00`.
- **Numer IMDb** w nazwie folderu serialu wystarcza, żeby portal rozpoznał serial.
- **Odcinek leżący luzem**, poza folderem serialu, nie trafia do portalu. Strona pokazuje liczbę takich odcinków.
- **Tytuł odcinka** plugin pomija, gdy wygląda na nazwę pliku. Portal pokazuje wtedy sam numer. Czasem przepadnie przez to prawdziwy tytuł.
- **Data dodania** pochodzi z Jellyfina. Zwykle jest to data pliku, więc świeżo dodany film ze starą datą pliku nie wygląda na nowy. Żeby liczyła się chwila dodania, w **Kokpit → Biblioteki → Wyświetlanie** ustaw **Data dodania dla nowej zawartości** na **Używaj daty dodania do biblioteki**. Działa to tylko dla plików dodanych później. Nowe daty trafiają do portalu przy codziennym porównaniu.
- **Dane o pliku** plugin bierze z tego, co Jellyfin już odczytał, i sam nie czyta filmów. Pomija je, gdy nie są pewne: w trakcie kopiowania, dla pliku, którego Jellyfin nie umie odczytać, i dla plików `.strm`. Dla folderów DVD i Blu-ray nie podaje rozmiaru, długości ani przepływności.
- **Serial bez odcinków** znika z portalu, choć w Jellyfinie jego wpis jeszcze jest.

Przy dużej bibliotece pierwsza synchronizacja trwa dłużej. Pomiar jest w [DEVELOPMENT.md](DEVELOPMENT.md#duża-biblioteka).

## Połączone konta i historia oglądania

Portal może pokazywać, co kto obejrzał, ale tylko u osób, które mają połączone konto. Dla tych osób portal pokazuje też ulubione i może je zmieniać w Jellyfinie. Nic więcej w Jellyfinie nie zmieni.

**Użytkownik łączy się sam** na stronie, której adres jest w sekcji **Połączone konta**. Wyślij mu ten adres razem z instrukcją [LINKING.md](LINKING.md).

**Możesz też połączyć kogoś Ty:**

1. W sekcji **Połączone konta** wybierz konto Jellyfin i konto w portalu. Na liście są tylko osoby, którym przypisano ten serwer.
2. Kliknij **Połącz** i sprawdź obie nazwy w pytaniu. Pomyłka pokazałaby komuś cudzą historię.

Powiedz tej osobie, że portal zobaczy jej historię i ulubione oraz że ulubione można będzie zmieniać w portalu.

**Rozłącz** od razu zatrzymuje wysyłanie i zmiany ulubionych z portalu. Historia, którą portal już ma, zostaje w portalu.

**Połącz ponownie** oznacza powiązanie, które portal zna, a plugin nie, np. po utracie pliku. Rozłącz je i połącz konta jeszcze raz.

Warto wiedzieć:

- Jedno konto Jellyfin łączy się z jednym kontem portalu. Kto ogląda na wspólnym koncie, ma wspólną historię.
- Usunięcie konta w Jellyfinie kończy powiązanie. Nowe konto o tej samej nazwie trzeba połączyć od nowa.
- Usunięcie pliku, zmiana biblioteki lub odłączony dysk nie kasują historii w portalu.
- Oznaczenie filmu jako nieobejrzany dociera do portalu tylko wtedy, gdy plugin działa. Jeśli był wyłączony, użytkownik poprawia to w portalu.
- Szybkie połączenie na stronie łączenia działa, gdy jest włączone w **Kokpit → Ogólne**.
- Gdy Jellyfin działa pod podścieżką, np. `/jellyfin`, strona łączenia też jest pod nią. Sekcja ustawień podaje pełny adres.

### Ulubione

Działają w obie strony, gdy portal je obsługuje. Dotyczą filmów i seriali z wybranych bibliotek, bez odcinków.

- **Z Jellyfina do portalu:** serce dodane lub usunięte w Jellyfinie dociera w kilka sekund.
- **Z portalu do Jellyfina:** zmiana trafia do ulubionych tej jednej połączonej osoby, też w kilka sekund.
- **Gdy ktoś zmieni to samo w obu miejscach**, wygrywa ostatnia zmiana.
- **Bez dostępu do biblioteki** w Jellyfinie portal nie zmieni w niej ulubionych tej osoby.
- **Gdy Jellyfin jest wyłączony**, prośba z portalu czeka najwyżej dobę.
- **Usunięcie pliku lub odłączony dysk** nie kasują ulubionych w portalu.
- **Kilka wersji filmu:** dodanie w portalu oznacza główną wersję, a usunięcie działa na wszystkie.

Zmiana ulubionych nie rusza miejsca, w którym przerwano oglądanie, ani oznaczenia „obejrzane”.

## Tytuły i nazwy plików

Numer IMDb w nazwie, np. `shrek.(2001).[imdbid-tt0126029].mkv`, wystarcza, żeby portal rozpoznał film. Jellyfin odczytuje go także bez internetu.

Tytuł zależy od Jellyfina. Gdy biblioteka nie pobiera metadanych, tytułem bywa nazwa pliku lub folderu i w tej postaci trafia do portalu. Zapobiega temu włączenie TMDB w ustawieniach biblioteki.

## Kopia zapasowa

Najważniejszy jest folder `data/filmodex`. Zawiera sekret połączenia, klucz, z którego powstają identyfikatory kopii, oraz powiązania kont z historią i ulubionymi wysłanymi do portalu. **Traktuj kopię jak hasło.**

```bash
docker stop "$KONTENER"
(umask 077; tar -czf filmodex-kopia.tar.gz -C "$KONFIG/data" filmodex)
docker start "$KONTENER"
```

Odtworzenie. Obecny folder nie jest kasowany, tylko dostaje nazwę `filmodex-stary`:

```bash
docker stop "$KONTENER"
mv "$KONFIG/data/filmodex" "$KONFIG/data/filmodex-stary"
tar -xzf filmodex-kopia.tar.gz -C "$KONFIG/data"
chown -R --reference="$KONFIG" "$KONFIG/data/filmodex"
docker start "$KONTENER"
```

Jeśli folderu `data/filmodex` już nie ma, pomiń wiersz z `mv`. Gdy wszystko działa, usuń `filmodex-stary`, bo też zawiera sekret.

- **Starsza kopia** nie szkodzi: plugin sam wyrówna listę z portalem i wyśle historię oraz ulubione jeszcze raz. Osoby połączone po zrobieniu kopii zobaczysz jako „Połącz ponownie”.
- **Nowy Jellyfin ze starym folderem `filmodex`** ma nowe konta, więc stare powiązania się kończą i trzeba połączyć je od nowa.
- **Kopia sprzed zmiany sekretu** nie połączy się. Poproś głównego administratora portalu o **Kod ponownego podłączenia** dla tego samego serwera.
- **Bez kopii** trzeba połączyć serwer takim samym kodem i wybrać biblioteki od nowa. Zmienią się wszystkie identyfikatory, a pełna synchronizacja zastąpi stare kopie nowymi.

## Typowe problemy

| Objaw | Co zrobić |
|---|---|
| Kod jest nieprawidłowy, zużyty albo wygasł | Poproś o nowy. Każdy działa raz i tylko 24 godziny. |
| Certyfikat portalu jest nieprawidłowy | Sprawdź adres i certyfikat portalu. Certyfikat wystawiony samemu sobie [dodaj do zaufanych](INSTALLATION.md#certyfikat-wystawiony-samemu-sobie) albo [zaznacz zgodę](#adres-portalu-i-słabsze-połączenie). |
| Ten adres nie jest szyfrowany | Plugin niczego nie wysyła. Wpisz adres `https://` albo [zaznacz zgodę](#adres-portalu-i-słabsze-połączenie). |
| Portal przekierowuje pod inny adres | Wpisz docelowy adres, ten widoczny w przeglądarce po wejściu na portal. |
| Portal nie rozpoznał podpisu, różnica czasu | Ustaw właściwy czas na serwerze. Dopuszczalna różnica to 5 minut. |
| „zablokowane w portalu” lub „cofnięte w portalu” | Skontaktuj się z głównym administratorem portalu. Zmiany czekają. |
| Pełna synchronizacja długo „czeka na wykonanie” | Sprawdź, czy nie trwa skan biblioteki i czy na stronie nie ma ostrzeżenia. |
| Portal nie otrzymał kompletu danych | Nic. Plugin sam powtórzy pełną synchronizację, najwyżej raz na godzinę. Jeśli komunikat wraca przez cały dzień, zgłoś to głównemu administratorowi portalu. |
| Portal nie usunął brakujących kopii | Uruchom pełną synchronizację jeszcze raz. Jeśli to nie pomoże, zgłoś to głównemu administratorowi portalu. |
| Brakuje filmu | Sprawdź, czy jest widoczny w Jellyfinie i czy jego biblioteka jest zaznaczona. |
| Brakuje serialu lub odcinków | To samo, a także: czy strona nie mówi, że portal nie przyjmuje seriali, czy biblioteka mieszana nie czeka na zgodę i czy odcinki leżą w folderze serialu. |
| „Trwa pierwszy import” nie znika | Jeśli na stronie jest ostrzeżenie o nieczytelnym folderze, przywróć ten folder: starszy portal nie zakończy bez niego importu. Bez ostrzeżeń poczekaj do dwóch godzin, a potem zgłoś to głównemu administratorowi portalu. |
| Nie ma sekcji „Połączone konta” | Portal jeszcze nie obsługuje łączenia albo serwer nie jest aktywny. |
| „Wysyłanie historii czeka” lub „Wysyłanie ulubionych czeka” | Zwykle nic. Plugin ponawia próby sam. |
| Film ma w portalu dziwny tytuł, np. nazwę folderu | W Jellyfinie odśwież jego metadane. Poprawka trafi do portalu sama. |
| Brak okładki | Obraz jest uszkodzony, ma bok krótszy niż 50 pikseli albo jest ogromny (ponad 100 MiB lub 150 megapikseli). Wymień go w Jellyfinie. |

Ostatnie komunikaty pluginu:

```bash
docker logs "$KONTENER" 2>&1 | grep Filmodex | tail -n 30
```

Log pluginu nie zawiera sekretów, tytułów, ścieżek plików ani nazw użytkowników, więc możesz go komuś wysłać.

## Jakie dane są wysyłane

**Zawsze:** nazwa serwera wpisana przy łączeniu, wersje Jellyfina i pluginu, nazwy wybranych bibliotek, a dla każdego filmu i serialu z nich:

- tytuł, tytuł oryginalny, rok i język metadanych,
- numery IMDb, TMDB i TVDB,
- rozdzielczość, HDR, kodeki oraz języki dźwięku i napisów,
- dla filmu data dodania pliku do Jellyfina,
- dla filmu dane o samym pliku: rozmiar, długość, format pliku (np. mkv), przepływność całości i obrazu, liczba klatek na sekundę, głębia kolorów i to, czy jest w nim obraz,
- okładka, jeśli portal jej nie ma. Zbyt duża (plik ponad 5 MiB, bok ponad 10 000 pikseli lub ponad 40 megapikseli) jest wcześniej zmniejszana.

Dla serialu dodatkowo rok zakończenia, stan (trwa, zakończony) i sposób numerowania. Dla odcinka: numer sezonu i odcinka, data emisji, tytuł, numery IMDb, TMDB i TVDB, data dodania pliku oraz dane techniczne i dane o pliku jak dla filmu, bez opisu, zdjęć i obsady.

Do każdej pozycji portal, który umie porównywać listy, dostaje też checksum wysłanych danych. Nic nowego z niego nie wynika.

**Tylko gdy portal o to poprosi:** opis, gatunki, kraje, obsada i reżyseria, czas trwania, klasyfikacja wiekowa, ocena.

**Tylko dla osób z połączonym kontem:** które filmy i odcinki z wybranych bibliotek są obejrzane, kiedy, skąd to wiadomo (odtworzenie, ręczne oznaczenie, nieznane) i procent, na którym przerwano, a także które filmy i seriale z tych bibliotek są ulubione. Portal zna tę osobę pod losowym numerem powiązania. Danych pozostałych osób plugin nie czyta.

**Nigdy:** ścieżki plików, nazwy i numery użytkowników Jellyfina, oceny użytkowników, urządzenia, adresy IP, hasła i klucze API, dane z niezaznaczonych bibliotek, wewnętrzne numery Jellyfina.

**Wyjątek:** gdy film lub serial nie ma metadanych, jego tytułem może być nazwa pliku lub folderu. Nazwy plików odcinków nie są wysyłane.
