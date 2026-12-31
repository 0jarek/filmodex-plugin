# Jak działa plugin

*English version: [../HOW-IT-WORKS.md](../HOW-IT-WORKS.md)*

W skrócie: plugin **czeka na zdarzenia z Jellyfina** i wysyła tylko to, co się zmieniło. Raz na dobę, o 4:00, porównuje dla pewności swoją listę z portalem za pomocą checksumów i wysyła tylko różnice. Sam nie otwiera plików wideo.

## Kto co robi

```mermaid
flowchart LR
    pliki[("Pliki filmów<br/>i seriali")]
    subgraph jelly["Twój serwer z Jellyfinem"]
        jf["Jellyfin<br/>skanuje biblioteki, odczytuje<br/>rozdzielczość, dźwięk, napisy"]
        pl["Plugin Filmodex<br/>wybiera zmiany i je wysyła"]
    end
    subgraph portal["Portal Filmodex"]
        api["Przyjmuje dane<br/>i dopasowuje tytuły"]
        ocena["Ustala jakość (4K, 1080p...)<br/>i szuka podejrzanych plików"]
        www["Strona dla użytkowników"]
    end
    net["TMDB, TVDB, oceny"]
    pliki --> jf --> pl
    pl -- "HTTPS, podpisane" --> api --> ocena --> www
    net --> api
    www -. "ulubione połączonej osoby" .-> pl
```

Połączenie zawsze zaczyna plugin, więc Jellyfin nie musi być dostępny z Internetu. Jedyne, co portal może zmienić w Jellyfinie, to ulubione osoby, która połączyła konto.

## Co uruchamia wysyłanie

```mermaid
flowchart TD
    a["Dodany, zmieniony lub usunięty<br/>film, serial albo odcinek"] --> b["Czeka 15 s ciszy<br/>(najwyżej 5 min)"]
    s["Koniec skanu biblioteki"] --> p["Porównuje całość z tym,<br/>co portal już ma"]
    b --> c{"Jellyfin<br/>właśnie skanuje?"}
    c -- "tak" --> w["Czeka na koniec skanu"] --> p
    c -- "nie" --> z["Odczytuje te pozycje<br/>z bazy Jellyfina"]
    r["Prośba z portalu:<br/>odśwież tytuł"] --> y["Odczytuje ten tytuł od nowa,<br/>nawet jeśli nic się nie zmieniło"] --> v
    p --> d{"Coś się różni?"}
    z --> d
    d -- "nie" --> k["Nic nie wysyła"]
    d -- "tak" --> v["Wysyła tylko zmiany<br/>i nowe okładki"]
    n["Codziennie o 4:00"] --> f["Porównuje checksumy z portalem<br/>(niżej)"] --> d
    g["Przycisk albo prośba portalu:<br/>pełna lista"] --> h["Wysyła wszystko, także<br/>to, co się nie zmieniło"]
    h --> o["Portal zastępuje listę<br/>i usuwa to, czego już nie ma"]
```

Gdy folder biblioteki jest pusty lub nieczytelny, plugin nie usuwa z portalu jego filmów, bo dysk może być tylko odłączony.

## Codzienne porównanie

Każda pozycja ma checksum wszystkiego, co plugin o niej wysyła. Z nich powstaje jeden wspólny. Gdy wspólny checksum jest taki sam po obu stronach, listy są identyczne.

```mermaid
sequenceDiagram
    participant J as Jellyfin
    participant F as Plugin
    participant S as Portal
    J->>F: aktualna lista i dane
    F->>F: liczy checksum każdej pozycji i wspólny
    F->>S: nazwy wybranych bibliotek i wspólny checksum
    alt Checksum taki sam
        S-->>F: zgodne
        Note over F,S: Żadna pozycja nie jest wysyłana.<br/>Portal zapisuje datę potwierdzenia
    else Checksum inny
        S-->>F: checksumy 256 grup
        F->>S: pyta tylko o grupy, które się różnią
        S-->>F: checksumy pozycji z tych grup
        F->>S: wysyła brakujące i zmienione, zgłasza usunięte
        F->>S: porównuje jeszcze raz
    end
```

- **Nieczytelny folder to nie różnica.** Plugin nie usuwa wtedy filmów z tego folderu, a portal nie uznaje listy za potwierdzoną.
- **Filmy i seriale** plugin odczytuje z bazy Jellyfina codziennie. **Odcinki** tylko wtedy, gdy Jellyfin zapisał je od ostatniego razu, a dodatkowo codziennie jedną siódmą wszystkich. Dzięki temu przeoczona zmiana wyjdzie najpóźniej po siedmiu porównaniach.
- **Pozycja odrzucona przez portal** nie jest wysyłana codziennie od nowa, tylko po zmianie albo na prośbę portalu.
- **Zajęty portal:** plugin próbuje ponownie co 5 minut, najwyżej przez godzinę.
- **Pełna lista zamiast różnic** wychodzi, gdy różnic jest ponad 5000 albo gdy po ich wysłaniu checksumy nadal się nie zgadzają. To drugie najwyżej raz na dobę.
- **Starszy portal** nie zna checksumów. Dostaje wtedy codziennie całą listę.

## Pełna lista na żądanie

Przycisk **Pełna synchronizacja teraz** wysyła wszystko, także gdy checksumy się zgadzają. Ta lista zastępuje obecną listę serwera w portalu. O to samo może raz poprosić portal. Plugin wykonuje każdą taką prośbę jeden raz, najwyżej jedną na godzinę, i nie uruchamia przy tym skanu Jellyfina.

Stare pozycje znikają dopiero po odebraniu całej listy, więc przerwanie niczego nie psuje. Przy nieczytelnym folderze nic nie znika, a prośba portalu czeka na powrót folderu.

## Jak często

| Co | Kiedy | Czy można zmienić |
|---|---|---|
| Zmiany w bibliotece | Od razu, zwykle w ciągu minuty | Nie trzeba |
| Porównanie z portalem | Codziennie o 4:00 | Tak, w zadaniu, które nazywa się nadal „pełna synchronizacja”: **Kokpit → Harmonogram zadań → Filmodex: pełna synchronizacja**. Można zmienić godzinę, dodać kolejne terminy albo ustawić odstęp |
| Pełna lista | Przycisk **Pełna synchronizacja teraz** albo prośba portalu | - |
| Sprawdzenie połączenia i próśb z portalu | Co 15 minut | Nie |
| Historia oglądania połączonych osób | Kilkanaście sekund po zmianie, a całość raz dziennie | Nie |
| Ulubione | Kilka sekund, w obie strony | Nie |
| Ponowienie, gdy portal nie działa | Od 30 sekund, coraz rzadziej, najwyżej co 30 minut | Nie |

O tym, co i kiedy Jellyfin skanuje, decydują ustawienia bibliotek w samym Jellyfinie. Tempo pytania TMDB i innych źródeł ustawia się w portalu, a nie w pluginie.

## Jakość filmów

```mermaid
sequenceDiagram
    participant P as Plik
    participant J as Jellyfin
    participant F as Plugin
    participant S as Portal
    P->>J: nowy lub podmieniony plik (skan)
    J->>P: jednorazowy odczyt danych o wideo i dźwięku
    J->>F: zdarzenie: pozycja zmieniona
    F->>J: pobiera gotowe dane z bazy
    F->>S: rozdzielczość, kodeki, dźwięk, napisy, rozmiar, długość
    S->>S: ustala jakość, np. 4K HDR
    Note over S: Podejrzane pliki portal liczy<br/>przy otwarciu działu Pliki
```

- **Plugin nie sprawdza plików bez przerwy.** Robi to Jellyfin, gdy plik się pojawi albo zmieni. Plugin tylko przekazuje wynik.
- **Podejrzane wideo**, czyli dziwny rozmiar lub długość, wykrywa portal na podstawie tych liczb. Nikt nie ogląda ani nie dekoduje całego filmu, więc uszkodzenia w środku pliku z poprawnym rozmiarem i długością portal nie zauważy.
- **Podmiana pliku na lepszy** jest widoczna, gdy tylko zauważy ją Jellyfin.

## Ulubione

Działają w obie strony, tylko dla osób, które połączyły konto, i tylko dla filmów i seriali, bez odcinków.

```mermaid
sequenceDiagram
    actor U as Ty
    participant J as Jellyfin
    participant F as Plugin
    participant S as Portal
    Note over U,S: Serce kliknięte w Jellyfinie
    U->>J: dodaje lub usuwa serce
    J->>F: zdarzenie
    F->>S: po 2 s: nowy stan tego tytułu
    Note over U,S: Serce kliknięte w portalu
    F->>S: stale pyta: są jakieś prośby?
    U->>S: dodaje lub usuwa serce
    S-->>F: od razu: prośba o zmianę
    F->>J: sprawdza dostęp i zapisuje
    F->>J: po 1 s sprawdza, czy zapis przetrwał
    F->>S: wynik
```

- **Pytanie o prośby** to jedno spokojne połączenie, które portal trzyma do 45 sekund i odpowiada od razu, gdy coś się pojawi. Dzięki temu portal nie musi mieć dostępu do Jellyfina.
- **Zmiana w obu miejscach:** wygrywa późniejsza.
- **Wyłączony Jellyfin:** prośba czeka najwyżej 24 godziny.
- **Raz dziennie** plugin sprawdza całość u siebie i wysyła tylko różnice.
- **Zniknięcie pliku, odłączony dysk lub utrata dostępu** nie kasują ulubionych w portalu.

## Czego plugin nie wysyła

Ścieżek plików, haseł, adresów IP ani danych osób, które nie połączyły konta. Nazwa pliku lub folderu może trafić do portalu tylko jako tytuł, gdy film lub serial nie ma metadanych. Pełną listę wysyłanych danych opisuje [OPERATION.md](OPERATION.md).
