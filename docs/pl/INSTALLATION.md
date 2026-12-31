# Instalacja pluginu Filmodex

*English version: [../INSTALLATION.md](../INSTALLATION.md)*

Wszystko robisz w przeglądarce, w Jellyfinie i w portalu. Tak plugin był sprawdzany z Jellyfinem **12.4**.

Potrzebujesz:

- konta administratora w Jellyfinie,
- działającego [portalu Filmodex](https://github.com/0jarek/filmodex-portal),
- adresu portalu i jednorazowego kodu od głównego administratora portalu. Kod działa 24 godziny. Jak go utworzyć, opisuje [instrukcja portalu](https://github.com/0jarek/filmodex-portal/blob/main/docs/pl/ADMINISTRATOR.md#podłączenie-serwera-jellyfin).

To wersja beta. Przed instalacją zrób kopię w **Kokpit → Kopie zapasowe**.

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

Jeśli pluginu nie ma na liście, sprawdź adres repozytorium i to, czy Jellyfin ma dostęp do Internetu. Plugin wymaga Jellyfina 12.4.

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

**Odłącz od portalu** kasuje też sekret połączenia. Wybór bibliotek i pozostałe dane pluginu zostają w Jellyfinie na wypadek ponownej instalacji.
