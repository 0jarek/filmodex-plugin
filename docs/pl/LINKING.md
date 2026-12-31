# Jak połączyć konto Jellyfin z portalem

*English version: [../LINKING.md](../LINKING.md)*

Po połączeniu portal pokazuje, które filmy i odcinki masz obejrzane, co masz zaczęte i jakie masz ulubione. Zajmuje to około minuty.

Potrzebujesz konta w portalu z dostępem do tego serwera Jellyfin.

1. Otwórz stronę łączenia. To adres Twojego Jellyfina z końcówką `/Filmodex/polacz`, np. `https://jellyfin.example.com/Filmodex/polacz`. Jeśli adres nie działa, zapytaj administratora serwera.
2. Jeśli strona Cię nie rozpozna, wybierz jeden ze sposobów:
   - **Zaloguj się w Jellyfinie**: otworzy się zwykłe logowanie. Potem wróć na stronę łączenia.
   - **Użyj Szybkiego połączenia**: dostaniesz sześć cyfr. Wpisz je w aplikacji Jellyfin, w której już jesteś zalogowany: ustawienia konta, **Szybkie połączenie**.
3. Sprawdź, czy strona pokazuje właściwe konto, i kliknij **Pokaż kod**. Po Szybkim połączeniu kod pojawi się sam.
4. Wpisz kod w portalu, na stronie swojego konta. Kod działa 10 minut i tylko raz.
5. Gdy strona napisze „Konta są połączone”, możesz ją zamknąć. Historia i ulubione pojawią się w portalu w ciągu kilku minut.

## Co zobaczy i co może portal

Portal zobaczy:

- które filmy i odcinki masz obejrzane i kiedy,
- w którym miejscu przerwano oglądanie,
- jakie filmy i seriale masz w ulubionych.

Portal może też **zmieniać Twoje ulubione** w Jellyfinie, gdy zmienisz je w portalu. Nic więcej w Jellyfinie nie zmieni.

Dotyczy to tylko bibliotek, które administrator serwera udostępnił portalowi.

Portal **nie dostaje** Twojego hasła, nazwy konta Jellyfin, ocen, nazw urządzeń ani adresu IP. Strona łączenia nigdy nie prosi o hasło. Nikt nie zaloguje się dzięki połączeniu na Twoje konto Jellyfin.

## Rozłączenie

Rozłącz konta w portalu, na stronie swojego konta, albo poproś administratora serwera Jellyfin. Nowa historia i ulubione przestaną być wysyłane, a portal nie zmieni już Twoich ulubionych. Historia, którą portal już ma, zostaje w portalu.

## Gdy coś nie działa

| Objaw | Co zrobić |
|---|---|
| Łączenie kont nie jest teraz dostępne | Spróbuj później. Jeśli to nie minie, zapytaj administratora serwera. |
| Nie ma przycisku Szybkiego połączenia | Administrator go wyłączył. Zaloguj się w Jellyfinie w tej samej przeglądarce. |
| Kod wygasł | Kliknij **Pokaż nowy kod**. Działa tylko najnowszy. |
| Za dużo kodów | Możesz dostać 5 kodów na godzinę. Poczekaj i spróbuj ponownie. |
| Film oznaczony jako nieobejrzany nadal jest w portalu obejrzany | Plugin mógł być wtedy wyłączony. Popraw to ręcznie w portalu. |
