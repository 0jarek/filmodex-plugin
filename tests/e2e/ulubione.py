"""Ulubione w obie strony i pierwszy import z nieczytelnym folderem. Konta są zmyślone."""
import json, random, re, shutil, statistics, threading, time
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime
from srodowisko import VERSION, check, nfo, sh, wait
from konta import ANNA, JAN, MIN, People, film, first_state, ids, link, pages, pair, private, ready, seen
import sys

sys.excepthook = sys.__excepthook__  # błąd ma być w terminalu, a nie w raporcie Ubuntu


def hearts(e, account=ANNA):
    """Tytuł kopii → ulubione, według portalu."""
    copies = e.portal()["copies"]
    return {copies[c]["title"] if c in copies else c: f for c, f in link(e, account).get("favorites", {}).items()}


def copies(e, title):
    return [c for c, i in e.portal()["copies"].items() if i["title"] == title]


def ask(e, copy_ids, value, account=ANNA, age=0):
    """Prośba z portalu. Zwraca wynik i czas od prośby do odpowiedzi."""
    before = set(e.portal("wishes"))
    e.portal("set", {"wish": {"linkId": next(k for k, l in e.portal()["links"].items() if l["account"] == account and l["state"] == "active"), "copyIds": copy_ids, "favorite": value, "age": age}})
    wish = next(k for k in e.portal("wishes") if k not in before)
    end = time.time() + 40
    while time.time() < end:
        w = e.portal("wishes")[wish]
        if w["result"]:
            return w["result"]
        time.sleep(0.05)
    raise AssertionError("prośba bez odpowiedzi")


def heart(p, name, item, on=True):
    p.call(name, "POST" if on else "DELETE", f"/UserFavoriteItems/{item}")


def data(p, name, item):
    return p.call(name, "GET", f"/UserItems/{item}/UserData")


def listed(p, name):
    return sorted(i["Name"] for i in p.call(name, "GET", "/Items?recursive=true&isFavorite=true")["Items"])


def race(e, p, i, people, rounds):
    """Każda osoba bez przerwy zapisuje pozycję filmu, który portal w tej samej chwili dodaje do ulubionych albo z nich usuwa."""
    links = {n: next(k for k, l in e.portal()["links"].items() if l["account"] == a) for n, a in people.items()}
    ident, lost, position, played, results, saves, times = copies(e, "Film")[0], 0, 0, 0, {}, [0], []
    guard = threading.Lock()

    def person(name):
        nonlocal lost, position, played
        item, value = i["Film"], False
        body = {"ItemId": item, "PlaySessionId": name, "CanSeek": True, "PlayMethod": "DirectPlay"}
        p.call(name, "POST", "/Sessions/Playing", body | {"PositionTicks": 0})
        for n in range(rounds):
            value, mark, at = not value, n % 3 == 2, 10 * MIN  # poniżej 5% długości Jellyfin zapisuje zero
            if mark:
                p.call(name, "DELETE", f"/UserPlayedItems/{item}")
            with guard:
                known = set(e.portal("wishes"))
                e.portal("set", {"wish": {"linkId": links[name], "copyIds": [ident], "favorite": value}})
                wish = next(k for k in e.portal("wishes") if k not in known)
            start, stop = time.time(), random.uniform(0.02, 1.2)
            while time.time() - start < stop:
                at += 10_000_000
                p.call(name, "POST", "/Sessions/Playing/Progress", body | {"PositionTicks": at}); saves[0] += 1
            if mark:
                p.call(name, "POST", f"/UserPlayedItems/{item}")
            while not (result := e.portal("wishes")[wish]["result"]) and time.time() - start < 40:
                time.sleep(0.1)
            now = data(p, name, item)
            with guard:
                results[result] = results.get(result, 0) + 1; times.append(time.time() - start)
                lost += now["IsFavorite"] != value
                position += not mark and now["PlaybackPositionTicks"] != at
                played += mark and not now["Played"]

    with ThreadPoolExecutor(len(people)) as pool:
        [f.result() for f in [pool.submit(person, n) for n in people]]
    print(f"  prób: {rounds * len(people)}, zapisów pozycji w tym czasie: {saves[0]}, wyniki: {results}, zgubione ulubione: {lost}, cofnięta pozycja: {position}, cofnięte „obejrzane”: {played}, mediana czasu: {statistics.median(times):.1f} s")
    check(results == {"done": rounds * len(people)} and lost == position == played == 0, "równoczesne odtwarzanie niczego nie cofa ani nie gubi")


def ulubione(e):
    m, base = e.media, e.dir / "wzor.mkv"
    film(base, 60)
    def put(path):
        path.parent.mkdir(parents=True, exist_ok=True); shutil.copy(base, path)
    for n, name in enumerate(("Film", "Drugi", "Znikajacy", "Wczesniej")):
        put(m / f"f/{name}/{name}.mkv"); nfo(m / f"f/{name}", name, 2020, 10 + n)
    for v in ("1080p", "720p"):
        put(m / f"f/Wersje (2020)/Wersje (2020) - {v}.mkv")
    nfo(m / "f/Wersje (2020)", "Wersje", 2020, 30)
    put(m / "ukryta/Ukryty/Ukryty.mkv"); nfo(m / "ukryta/Ukryty", "Ukryty", 2020, 40)
    nfo(m / "s/Serial", "Serial", 2020, 50, name="tvshow.nfo", tag="tvshow"); put(m / "s/Serial/Season 01/Serial S01E01.mkv")
    e.start(); e.library("Filmy", "f"); e.library("Ukryta", "ukryta"); e.library("Seriale", "s", kind="tvshows"); e.scan()
    p = People(e); [p.add(n) for n in ("anna", "obcy")]
    i, show = ids(e), ids(e, "Series,Season")["Serial"]
    heart(p, "anna", i["Wczesniej"]); heart(p, "obcy", i["Film"])
    ready(e, "Filmy", "Seriale"); pair(e, p, "anna", ANNA)

    print("portal bez favorites")
    heart(p, "anna", i["Drugi"]); time.sleep(8)
    check(not [r for r in e.portal("requests") if "favorites" in r["path"]], "żadnego nowego żądania")
    e.portal("set", {"favorites": True}); e.api("POST", "/Filmodex/Check")
    wait("ulubione sprzed połączenia i bieżące", lambda: hearts(e) == {"Wczesniej": True, "Drugi": True})

    print("z Jellyfina do portalu")
    heart(p, "anna", show); heart(p, "anna", i["Ukryty"]); heart(p, "anna", i["Serial S01E01"]); heart(p, "anna", i["Drugi"], False)
    wait("serial dodany, film usunięty, odcinek i niewybrana biblioteka pominięte", lambda: hearts(e) == {"Wczesniej": True, "Drugi": False, "Serial": True})
    heart(p, "anna", i["Znikajacy"]); wait("dodany przed zniknięciem", lambda: hearts(e).get("Znikajacy"))

    print("z portalu do Jellyfina")
    delays = []
    for n in range(10):
        start = time.time(); e_result = ask(e, copies(e, "Film"), n % 2 == 0); delays.append(time.time() - start)
        assert e_result == "done" and data(p, "anna", i["Film"])["IsFavorite"] == (n % 2 == 0)
    print(f"  10 próśb: mediana {statistics.median(delays):.1f} s, najdłużej {max(delays):.1f} s razem ze sprawdzeniem zapisu")
    check(ask(e, copies(e, "Serial"), False) == "done" and not data(p, "anna", show)["IsFavorite"], "serial usunięty z ulubionych")
    both = copies(e, "Wersje")
    check(len(both) == 2 and all(ask(e, [c], True) == "done" for c in both) and "Wersje" in listed(p, "anna"), "prośba o dowolną wersję: film jest na liście Ulubione")
    check(ask(e, [both[0]], False) == "done" and "Wersje" not in listed(p, "anna"), "usunięcie działa na wszystkie wersje")
    check(data(p, "obcy", i["Film"])["IsFavorite"] is True, "ulubione innych osób nietknięte")
    heart(p, "anna", i["Film"])
    check(ask(e, copies(e, "Film"), False, age=60) == "superseded" and data(p, "anna", i["Film"])["IsFavorite"], "późniejsza zmiana w Jellyfinie wygrywa")
    wait("i dociera do portalu", lambda: hearts(e)["Film"])
    check(ask(e, ["f" * 64], True) == "not_available", "nieznana kopia")

    print("dostęp, zniknięcie i restart")
    policy = e.api("GET", f"/Users/{p.ids['anna']}")["Policy"]
    series = next(f["ItemId"] for f in e.api("GET", "/Library/VirtualFolders") if f["Name"] == "Seriale")
    e.api("POST", f"/Users/{p.ids['anna']}/Policy", policy | {"EnableAllFolders": False, "EnabledFolders": [series]})
    before = hearts(e)
    check(ask(e, copies(e, "Drugi"), True) == "not_available", "bez dostępu do biblioteki nic się nie zmienia")
    e.restart(); e.login(); time.sleep(75)
    check(hearts(e) == before, "utrata dostępu i restart niczego nie cofają", (before, hearts(e)))
    e.api("POST", f"/Users/{p.ids['anna']}/Policy", policy)
    check(not data(p, "anna", i["Drugi"])["IsFavorite"], "film bez dostępu został bez zmian")
    shutil.move(m / "f/Znikajacy", e.dir / "schowek"); e.scan(); shutil.move(e.dir / "schowek", m / "f/Znikajacy"); e.scan(); e.full_sync(); time.sleep(10)
    e.restart(); e.login(); time.sleep(75)
    check(hearts(e).get("Znikajacy") is True, "plik, który zniknął i wrócił, zostaje w ulubionych", hearts(e))
    check(ask(e, copies(e, "Film"), False, age=300) == "superseded", "chwila zmiany pamiętana po restarcie")

    print("zatrzymanie Jellyfina w trakcie czekania")
    asking = lambda: len([r for r in e.portal("requests") if "/favorites/requests" in r["path"]])
    def stop(expected):
        before = asking(); time.sleep(6)
        assert (e.portal()["waiting"] > 0) == expected, "czekające żądanie"
        start = time.time(); sh("docker", "stop", "-t", 60, e.jf)
        # Koniec procesu, a nie komendy: na obciążonej maszynie Docker potrafi sprzątać po nim jeszcze kilkanaście sekund.
        spent = datetime.fromisoformat(sh("docker", "inspect", "-f", "{{.State.FinishedAt}}", e.jf).strip()).timestamp() - start
        sh("docker", "start", e.jf); e.wait_up(); wait("portal znowu zapytany", lambda: asking() > before or not expected); return round(spent, 2)
    waiting = [stop(True) for _ in range(3)]
    e.portal("set", {"favorites": False}); e.api("POST", "/Filmodex/Check"); time.sleep(50); without = [stop(False) for _ in range(3)]
    e.portal("set", {"favorites": True}); e.api("POST", "/Filmodex/Check")
    print(f"  z czekającym żądaniem: {waiting} s, bez niego: {without} s")
    check(max(waiting) < max(without) + 3, "czekające żądanie nie opóźnia zatrzymania")

    print("rozłączenie i prywatność")
    files = list((e.dir / "config/data/filmodex/ulubione").glob("*.json"))
    check(len(files) == 1 and all(f.stat().st_mode & 0o77 == 0 for f in files), "pliki tylko dla procesu Jellyfina")
    e.api("POST", "/Filmodex/Links/Disconnect", {"LinkId": next(l["LinkId"] for l in e.api("GET", "/Filmodex/Links")["Links"] if l["UserName"] == "anna")})
    wait("plik rozłączonej osoby znika", lambda: len(list((e.dir / "config/data/filmodex/ulubione").glob("*.json"))) == 0)
    private(e, p)


def wyscig(e):
    film(e.media / "f/Film/Film.mkv", 60); nfo(e.media / "f/Film", "Film", 2020, 1)
    e.start(); e.library("Filmy", "f"); e.scan()
    people = {f"widz{n}": f"b0000000-0000-4000-8000-{n:012}" for n in range(8)}
    p = People(e); [p.add(n) for n in people]
    e.portal("set", {"favorites": True}); ready(e, "Filmy"); [pair(e, p, n, a) for n, a in people.items()]
    race(e, p, ids(e), people, 50)


def import_niepelny(e):
    """Pierwszy import kończy się mimo odłączonego dysku, a ostrzeżenie trwa do jego powrotu."""
    for folder, name, n in (("f", "Widoczny", 1), ("dysk", "Z dysku", 2)):
        film(e.media / f"{folder}/{name}/{name}.mkv", 6); nfo(e.media / f"{folder}/{name}", name, 2020, n)
    e.start(); e.library("Filmy", "f"); e.library("Dysk", "dysk")
    shutil.move(e.media / "dysk", e.dir / "odlaczony"); e.scan()  # Jellyfin nie zdążył poznać filmów z dysku
    p = People(e); p.add("ola")
    e.portal("set", {"itemTypes": ["movie", "series", "episode"], "history": True, "favorites": True, "initialization": "importing"})
    e.connect(); e.select("Filmy", "Dysk")
    wait("import skończony mimo braku dysku", lambda: e.status()["ImportedAt"] and not e.status().get("Import"))
    ends = lambda: [json.loads(r["bodyText"]).get("partial") for r in e.sent("/complete")]
    warned = lambda: (e.status()["SyncError"] or {}).get("Code") == "folders_blocked"
    check(ends() == [True] and e.titles() == ["Widoczny"] and warned(), "przebieg niepełny i ostrzeżenie", (ends(), e.titles(), e.status()["SyncError"]))
    check(pages(e, "import.mjs", "http://127.0.0.1:8096", "niepelny"), "strona ustawień mówi o obu")
    pair(e, p, "ola", ANNA); i = ids(e); p.call("ola", "POST", f"/UserPlayedItems/{i['Widoczny']}"); heart(p, "ola", i["Widoczny"])
    wait("historia i ulubione już działają", lambda: seen(e).get("Widoczny") and hearts(e) == {"Widoczny": True})
    e.restart(); e.login(); time.sleep(25)
    check(warned() and ends() == [True], "po restarcie ostrzeżenie trwa, a nowy przebieg nie rusza")
    shutil.move(e.dir / "odlaczony", e.media / "dysk"); e.scan()
    wait("po powrocie dysku zwykły pełny przebieg", lambda: ends()[:2] == [True, None] and e.titles() == ["Widoczny", "Z dysku"], 420, 2)
    wait("ostrzeżenie znika", lambda: not e.status()["SyncError"] and e.status()["LastFullSync"])
    check(e.portal()["tooEarly"] == [], "nic nie wyszło za wcześnie")
    private(e, p)


def aktualizacja_040(e):
    """0.4.0 → nowa wersja: połączenia i historia zostają. Portal bez favorites nie widzi różnicy."""
    film(e.media / "f/Film/Film.mkv", 6); nfo(e.media / "f/Film", "Film", 2020, 1)
    e.start(); e.library("Filmy", "f"); e.scan()
    p = People(e); p.add("ola"); e.portal("set", {"initialization": "complete"}); ready(e, "Filmy"); pair(e, p, "ola", ANNA)
    item = ids(e)["Film"]; p.call("ola", "POST", f"/UserPlayedItems/{item}"); heart(p, "ola", item)
    first_state(e, "0.4.0")
    shape = lambda: sorted({(r["method"], re.sub(r"[0-9a-f]{8}-[0-9a-f-]{27}|[0-9a-f]{64}", "*", r["path"])) for r in e.portal("requests")})
    e.full_sync(); state, before, runs, sent = e.portal(), shape(), len(e.sent("/complete")), len(e.sent("/history"))
    sh("docker", "stop", "-t", 20, e.jf); e.install(); sh("docker", "start", e.jf); e.wait_up()
    check(next(x for x in e.api("GET", "/Plugins") if x["Name"] == "Filmodex")["Version"] == VERSION, "działa nowa wersja")
    time.sleep(25); after = e.portal()
    check(all(after[k] == state[k] for k in ("copies", "secret", "links")) and (len(e.sent("/complete")), len(e.sent("/history"))) == (runs, sent), "te same kopie, sekret i powiązania; nic nie idzie drugi raz")
    check(shape() == before and not e.status().get("ImportedAt"), "te same rodzaje żądań co w 0.4.0")
    e.portal("set", {"favorites": True}); e.api("POST", "/Filmodex/Check")
    wait("po aktualizacji portalu ulubione dochodzą bez ponownego łączenia", lambda: hearts(e) == {"Film": True})
    check(ask(e, copies(e, "Film"), False) == "done" and not data(p, "ola", item)["IsFavorite"], "prośba z portalu działa")
    p.call("ola", "DELETE", f"/UserPlayedItems/{item}"); wait("historia działa dalej", lambda: seen(e) == {"Film": (False, None, None)})


def aktualizacja_050(e):
    """0.5.0 → 0.6.0: daty dodania dochodzą dopiero z pełną synchronizacją, bez dodatkowej fali."""
    film(e.media / "f/Film/Film.mkv", 6); nfo(e.media / "f/Film", "Film", 2020, 1)
    film(e.media / "s/Serial/Season 01/Serial S01E01.mkv", 6); nfo(e.media / "s/Serial", "Serial", 2020, 5, name="tvshow.nfo", tag="tvshow")
    e.start(); e.library("Filmy", "f"); e.library("Seriale", "s", kind="tvshows"); e.scan()
    p = People(e); p.add("ola"); e.portal("set", {"initialization": "complete", "favorites": True}); ready(e, "Filmy", "Seriale"); pair(e, p, "ola", ANNA)
    item = ids(e)["Film"]; p.call("ola", "POST", f"/UserPlayedItems/{item}"); heart(p, "ola", item)
    wait("historia i ulubione z 0.5.0", lambda: "Film" in seen(e) and hearts(e) == {"Film": True}, seen=lambda: (seen(e), hearts(e)))
    state, runs = e.portal(), len(e.sent("/complete"))
    check(not any("addedAt" in i for i in e.items()), "0.5.0 nie wysyła dat")
    sh("docker", "stop", "-t", 20, e.jf); e.install(); e.portal("requests?clear"); sh("docker", "start", e.jf); e.wait_up()
    check(next(x for x in e.api("GET", "/Plugins") if x["Name"] == "Filmodex")["Version"] == VERSION, "działa nowa wersja")
    e.scan(); time.sleep(30); after = e.portal()
    check(all(after[k] == state[k] for k in ("copies", "secret")) and link(e) == next(l for l in state["links"].values() if l["account"] == ANNA), "te same kopie, sekret, powiązania i historia")
    check(not e.sent("/sync/") and not e.sent("/history"), "po aktualizacji i skanie nic nie wychodzi", [r["path"] for r in e.portal("requests")])
    e.full_sync()
    dates = lambda: {i["type"]: i.get("addedAt") for i in e.items()}
    real = {i["Type"].lower(): i["DateCreated"][:19] + "+00:00" for i in e.api("GET", "/Items", params={"IncludeItemTypes": "Movie,Episode", "Recursive": "true", "Fields": "DateCreated"})["Items"]}
    check(dates() == real | {"series": None}, f"pełna synchronizacja niesie daty z Jellyfina: {dates()}", real)


GROUPS = {"aktualizacja-050": (aktualizacja_050, 18133), "ulubione": (ulubione, 18129), "import-niepelny": (import_niepelny, 18130), "aktualizacja-040": (aktualizacja_040, 18131), "ulubione-wyscig": (wyscig, 18132)}
