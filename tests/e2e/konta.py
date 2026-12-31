"""Grupy o łączeniu kont i historii oglądania. Konta są zmyślone."""
import json, os, re, shutil, subprocess, time, urllib.error, urllib.request
from pathlib import Path
from srodowisko import VERSION, check, nfo, sh, video, wait
import sys

sys.excepthook = sys.__excepthook__  # błąd ma być w terminalu, a nie w raporcie Ubuntu

MIN = 60 * 10_000_000
ANNA, JAN = "a0000000-0000-4000-8000-000000000001", "a0000000-0000-4000-8000-000000000002"


def film(path, minutes=20):
    """Długi film o rozmiarze kilkudziesięciu KB: Jellyfin zapisuje pozycję dopiero od 5 minut długości."""
    path.parent.mkdir(parents=True, exist_ok=True)
    sh("ffmpeg", "-y", "-v", "error", "-threads", 1, "-f", "lavfi", "-i", f"color=c=blue:s=64x36:r=1:d={minutes * 60}", "-c:v", "libx264", "-preset", "ultrafast", path)


class People:
    """Zwykli użytkownicy: każdy z własną sesją i urządzeniem."""
    def __init__(self, e):
        self.e, self.ids, self.tokens = e, {}, {}

    def add(self, name):
        self.ids[name] = self.e.api("POST", "/Users/New", {"Name": name, "Password": name + "-haslo"})["Id"]
        self.login(name)

    def login(self, name):
        self.tokens[name] = self.call(None, "POST", "/Users/AuthenticateByName", {"Username": name, "Pw": name + "-haslo"}, device=name)["AccessToken"]

    def call(self, name, method, path, body=None, device=None):
        device = device or name
        auth = f'MediaBrowser Client="proba", Device="Salon {device}", DeviceId="{device}", Version="1"' + (f', Token="{self.tokens[name]}"' if name else "")
        req = urllib.request.Request(f"http://127.0.0.1:{self.e.port}{path}", method=method, data=None if body is None else json.dumps(body).encode(), headers={"Authorization": auth, "Content-Type": "application/json"})
        with urllib.request.urlopen(req, timeout=60) as r:
            data = r.read()
        return json.loads(data) if data else None

    def play(self, name, item, points, source=None, end=True):
        b = {"ItemId": item, "PlaySessionId": "p" + item[:8], "CanSeek": True, "PlayMethod": "DirectPlay"} | ({"MediaSourceId": source} if source else {})
        self.call(name, "POST", "/Sessions/Playing", b | {"PositionTicks": 0})
        for m in points:
            self.call(name, "POST", "/Sessions/Playing/Progress", b | {"PositionTicks": int(m * MIN), "IsPaused": False})
        if end:
            self.call(name, "POST", "/Sessions/Playing/Stopped", b | {"PositionTicks": int(points[-1] * MIN)})


def ids(e, kind="Movie,Episode"):
    """Nazwa pliku bez rozszerzenia → ID w Jellyfinie."""
    items = e.api("GET", "/Items", params={"IncludeItemTypes": kind, "Recursive": "true", "Fields": "Path"})["Items"]
    return {Path(i["Path"]).stem if kind != "Series,Season" else i["Name"]: i["Id"] for i in items}


def link(e, account=ANNA):
    return next((l for l in e.portal()["links"].values() if l["account"] == account and l["state"] == "active"), {"history": {}})


def seen(e, account=ANNA):
    """Tytuł kopii → (obejrzane, rodzaj daty, postęp)."""
    copies = e.portal()["copies"]
    return {copies[c]["title"] if c in copies else c: (h["watched"], h.get("dateKind"), h.get("progress")) for c, h in link(e, account)["history"].items()}


def history(e):
    return e.sent("/history")


def false_count(e):
    return sum(i.get("watched") is False for r in history(e) for i in json.loads(r["bodyText"])["items"])


def pair(e, people, name, account):
    e.portal("set", {"accounts": {account: "Portal " + name.capitalize()}})
    return e.api("POST", "/Filmodex/Links/Connect", {"UserId": people.ids[name], "AccountRef": account})


def ready(e, *libraries):
    """Połączony serwer z portalem, który zna historię."""
    e.portal("set", {"itemTypes": ["movie", "series", "episode"], "history": True})
    e.connect(); e.select(*libraries); e.full_sync()


def private(e, people):
    """Nic o użytkownikach w żądaniach do portalu ani w wierszach logu pisanych przez plugin."""
    sent = json.dumps(e.portal("requests"), ensure_ascii=False).lower()
    own = "\n".join(l for l in e.logs().splitlines() if "Filmodex" in l).lower()
    for name, value in people.ids.items():
        dashed = f"{value[:8]}-{value[8:12]}-{value[12:16]}-{value[16:20]}-{value[20:]}"
        found = [s for s in (value, dashed, f'"{name}"', f"salon {name}", people.tokens[name]) if s in sent or s in own]
        check(not found, f"żadnych danych konta {name} w żądaniach i wierszach logu pluginu", found)


def historia(e):
    m, base = e.media, e.dir / "wzor.mkv"
    film(base)
    def put(path):
        path.parent.mkdir(parents=True, exist_ok=True); shutil.copy(base, path)
    names = ("Caly", "Przerwany", "Poczatek", "Reczny", "Usuniety", "Zmieniony", "Znikajacy", "Restart", "Awaria")
    for i, n in enumerate(names):
        put(m / f"f/{n}/{n}.mkv"); nfo(m / f"f/{n}", n, 2020, 700 + i)
    for v in ("1080p", "720p"):
        put(m / f"f/Wersje (2020)/Wersje (2020) - {v}.mkv")
    nfo(m / "f/Wersje (2020)", "Wersje", 2020, 750)
    put(m / "ukryta/Ukryty/Ukryty.mkv"); nfo(m / "ukryta/Ukryty", "Ukryty", 2020, 760)
    nfo(m / "s/Serial", "Serial", 2020, 800, name="tvshow.nfo", tag="tvshow")
    for n in (1, 2, 3):
        put(m / f"s/Serial/Season 01/Serial S01E0{n}.mkv")
        nfo(m / "s/Serial/Season 01", f"Odcinek {n}", 2020, None, f"<season>1</season><episode>{n}</episode>", f"Serial S01E0{n}.nfo", "episodedetails")
    e.start(); e.library("Filmy", "f"); e.library("Te same", "f"); e.library("Ukryta", "ukryta"); e.library("Seriale", "s", kind="tvshows"); e.scan()
    p = People(e); [p.add(n) for n in ("anna", "jan", "obcy")]
    i = ids(e)
    p.play("anna", i["Zmieniony"], [2, 19])
    ready(e, "Filmy", "Seriale")

    print("połączenie i pierwsze pobranie")
    pair(e, p, "anna", ANNA); pair(e, p, "jan", JAN)
    wait("stan sprzed połączenia dociera jako „unknown”", lambda: seen(e) == {"Zmieniony": (True, "unknown", None)})
    check(seen(e, JAN) == {}, "druga osoba ma własną, pustą historię")

    print("odtwarzanie")
    count = lambda: len(history(e))
    before = count()
    p.play("anna", i["Caly"], [x / 10 for x in range(1, 195)])
    wait("cały film obejrzany, rodzaj „played”", lambda: seen(e).get("Caly") == (True, "played", None))
    time.sleep(15)
    check(count() - before <= 2, f"około 200 zapisów pozycji to {count() - before} żądania historii")
    p.play("anna", i["Przerwany"], [2, 10])
    wait("przerwany w połowie: sam postęp", lambda: seen(e).get("Przerwany") == (False, None, 50))
    p.play("anna", i["Caly"], [0.3])
    p.play("anna", i["Poczatek"], [0.3])
    p.play("anna", i["Ukryty"], [2, 19]); p.play("obcy", i["Reczny"], [2, 19])
    before = count(); time.sleep(16)
    check(count() == before and "Poczatek" not in seen(e), "początek filmu, niewybrana biblioteka i obca osoba nic nie wysyłają")
    main = next(x for x in e.api("GET", "/Items", params={"IncludeItemTypes": "Movie", "Recursive": "true", "Fields": "MediaSources"})["Items"] if x["Name"] == "Wersje")
    other = next(s["Id"] for s in main["MediaSources"] if s["Id"] != main["Id"])
    p.play("anna", main["Id"], [2, 10], source=other)
    versions = lambda: [h for c, h in link(e)["history"].items() if e.portal()["copies"][c]["title"] == "Wersje"]
    wait("wersja poboczna: postęp jednej kopii", lambda: [h.get("progress") for h in versions()] == [50])
    p.play("anna", main["Id"], [2, 19], source=other)
    wait("obejrzana wersja poboczna ma „played”, druga jest oznaczona", lambda: sorted(h.get("dateKind") for h in versions()) == ["marked", "played"])

    print("ręczne oznaczanie")
    p.call("jan", "POST", f"/UserPlayedItems/{i['Reczny']}")
    wait("oznaczony ręcznie u drugiej osoby", lambda: seen(e, JAN) == {"Reczny": (True, "marked", None)})
    p.call("jan", "DELETE", f"/UserPlayedItems/{i['Reczny']}")
    wait("odznaczenie dociera", lambda: seen(e, JAN) == {"Reczny": (False, None, None)})
    show = ids(e, "Series,Season")["Serial"]
    before = count()
    p.call("anna", "POST", f"/UserPlayedItems/{show}")
    wait("cały serial oznaczony", lambda: all(seen(e).get(f"Odcinek {n}") == (True, "marked", None) for n in (1, 2, 3)))
    check(count() == before + 1, "trzy odcinki w jednym żądaniu")
    p.call("anna", "POST", f"/UserFavoriteItems/{i['Poczatek']}"); time.sleep(14)
    check(count() == before + 1, "polubienie nic nie wysyła")

    print("portal nie odpowiada, w tym czasie restart")
    e.portal("set", {"fault": {"method": "POST", "pathContains": "/history", "action": "status", "value": 503, "times": 50}})
    p.play("anna", i["Awaria"], [2, 19]); p.call("anna", "DELETE", f"/UserPlayedItems/{i['Serial S01E01']}")
    p.play("jan", i["Restart"], [8], end=False)
    wait("próba nieudana, strona ustawień to mówi", lambda: e.api("GET", "/Filmodex/Links").get("Error"))
    check(e.code("GET", "/Users") == 200, "Jellyfin działa normalnie")
    e.portal("set", {"clearFaults": True}); e.restart(); e.login()
    wait("po restarcie dochodzi film i odznaczenie", lambda: seen(e).get("Awaria", (0,))[0] is True and seen(e)["Odcinek 1"][0] is False, 90)
    wait("film przerwany restartem ma postęp", lambda: seen(e, JAN).get("Restart") == (False, None, 40))
    unmarked = false_count(e)

    print("zniknięcia")
    for n in ("Usuniety", "Znikajacy"):
        p.call("anna", "POST", f"/UserPlayedItems/{i[n]}")
    wait("oznaczone przed zniknięciem", lambda: seen(e).get("Usuniety") and seen(e).get("Znikajacy"))
    known = lambda: {c for c, h in link(e)["history"].items() if h["watched"]}
    before = known()
    shutil.move(m / "f/Usuniety", e.dir / "schowek"); shutil.move(m / "f/Zmieniony", m / "f/Inaczej"); (m / "f/Inaczej/Zmieniony.mkv").rename(m / "f/Inaczej/Inaczej.mkv")
    e.scan(); wait("nowa nazwa pliku to nowa kopia, a jej stan dochodzi bez zdarzenia", lambda: len(known()) == len(before) + 1, 120)
    shutil.move(e.dir / "schowek", m / "f/Usuniety"); e.scan()
    shutil.move(m / "s", e.dir / "seriale"); e.scan(); shutil.move(e.dir / "seriale", m / "s"); e.scan()
    e.restart(); e.login(); time.sleep(25)
    check(false_count(e) == unmarked and before <= known(), "usunięcie, powrót, odłączony dysk i restart nie cofnęły niczego")
    e.select("Seriale"); wait("kopie filmów znikają z portalu", lambda: "Caly" not in e.titles())
    p.call("anna", "DELETE", f"/UserPlayedItems/{i['Caly']}"); time.sleep(14)
    check(false_count(e) == unmarked, "biblioteka wycofana z wyboru nic już nie wysyła")

    print("konta")
    e.api("DELETE", f"/Users/{p.ids['jan']}")
    wait("usunięte konto kończy powiązanie", lambda: link(e, JAN) == {"history": {}})
    p.add("jan")
    check([l["UserName"] for l in e.api("GET", "/Filmodex/Links")["Links"]] == ["anna"], "nowe konto o tej samej nazwie nie jest połączone")
    e.portal("set", {"status": "blocked"}); e.api("POST", "/Filmodex/Check")
    before = count(); p.call("anna", "POST", f"/UserPlayedItems/{i['Serial S01E01']}"); time.sleep(14)
    check(count() == before and e.api("GET", "/Filmodex/Links")["Enabled"] is False, "zablokowana instancja: nic nie wychodzi, łączenie ukryte")
    e.portal("set", {"status": "active"}); e.api("POST", "/Filmodex/Check")
    wait("po odblokowaniu historia dochodzi bez ponownego łączenia", lambda: seen(e)["Odcinek 1"][0] is True)
    files = [f for f in (e.dir / "config/data/filmodex").rglob("*.json")]
    check(all(f.stat().st_mode & 0o77 == 0 for f in files) and any(f.name == "powiazania.json" for f in files), "pliki stanu tylko dla procesu Jellyfina")
    private(e, p)


def pages(e, script, base, *args, timeout=200):
    """Scenariusz w przeglądarce. Zwraca, czy doszedł do końca."""
    out = sh("node", Path(__file__).with_name(script), base, f"http://127.0.0.1:{e.port + 200}", e.dir, *args, timeout=timeout)
    print(out.rstrip())
    return out.rstrip().endswith("OK")


def importuj(e):
    """Pierwszy import: zmiany i historia czekają na potwierdzenie portalu, także przez restart Jellyfina."""
    m, base = e.media, e.dir / "wzor.mkv"
    film(base)
    def put(name, tmdb, color=None):
        d = m / f"f/{name}"; d.mkdir(parents=True, exist_ok=True); shutil.copy(base, d / f"{name}.mkv"); nfo(d, name, 2020, tmdb)
        if color:
            sh("ffmpeg", "-y", "-v", "error", "-f", "lavfi", "-i", f"color=c={color}:s=600x900", "-frames:v", 1, d / "poster.jpg")
    for n, (name, color) in enumerate((("Zostaje", "red"), ("Zmieniany", "green"), ("Usuwany", "blue"))):
        put(name, 10 + n, color)
    e.start(); e.library("Filmy", "f"); e.scan()
    p = People(e); p.add("ola")
    e.portal("set", {"itemTypes": ["movie", "series", "episode"], "history": True, "initialization": "importing", "holdImport": True})
    e.connect(); time.sleep(12)
    check(not e.sent("/sync/") and not e.sent("/libraries") and e.status()["Import"]["Stage"] == "libraries", "przed wyborem bibliotek nic nie wychodzi")
    e.select("Filmy")
    wait("przebieg i okładki w portalu", lambda: e.titles() == ["Usuwany", "Zmieniany", "Zostaje"] and len(e.portal()["covers"]) == 3 and e.status()["Import"]["Stage"] == "covers")
    check(e.status()["Import"]["Covers"] == 3 and e.status()["Import"]["Confirms"], "postęp dla strony ustawień")

    print("zmiany w trakcie importu, z restartem w środku")
    i = ids(e); p.call("ola", "POST", f"/UserPlayedItems/{i['Zostaje']}")
    put("Nowy przed restartem", 20); shutil.rmtree(m / "f/Usuwany"); e.scan()
    item = e.api("GET", f"/Users/{e.api('GET', '/Users/Me')['Id']}/Items/{i['Zmieniany']}"); e.api("POST", f"/Items/{i['Zmieniany']}", item | {"Name": "Zmieniony"})
    time.sleep(20)
    e.restart(); e.login(); put("Nowy po restarcie", 21); e.scan(); time.sleep(20)
    check(not e.sent("/sync/changes") and len(e.sent("/complete")) == 1 and e.titles() == ["Usuwany", "Zmieniany", "Zostaje"], "wyszedł tylko jeden pełny przebieg i okładki")
    check(e.api("GET", "/Filmodex/Links")["Enabled"] is False and not e.sent("/links"), "łączenie kont i historia czekają")
    check(pages(e, "import.mjs", "http://127.0.0.1:8096", "trwa"), "strona ustawień w trakcie importu")

    print("portal potwierdza")
    e.portal("set", {"holdImport": False})
    wait("wszystkie zmiany dochodzą same", lambda: e.titles() == ["Nowy po restarcie", "Nowy przed restartem", "Zmieniony", "Zostaje"], 100)
    wait("łączenie kont dostępne", lambda: e.api("GET", "/Filmodex/Links")["Enabled"])
    pair(e, p, "ola", ANNA)
    wait("obejrzenie z czasu importu dochodzi", lambda: seen(e).get("Zostaje", (0,))[0] is True)
    check(e.portal()["tooEarly"] == [] and len(e.sent("/complete")) == 1 and "Import" not in {k for k, v in e.status().items() if v} and e.status()["ImportedAt"], "nic nie wyszło za wcześnie, drugiego przebiegu nie było")
    check(pages(e, "import.mjs", "http://127.0.0.1:8096", "koniec"), "strona ustawień po imporcie")
    private(e, p)


def dateless(items):
    """Pozycje bez daty dodania i danych o pliku, których starsze wersje nie wysyłały."""
    items = [{k: v for k, v in i.items() if k != "addedAt"} for i in items]
    return [i | ({"technical": {k: v for k, v in i["technical"].items() if k != "file"}} if i.get("technical") else {}) for i in items]


def first_state(e, version):
    """Do wersji 0.5.0 oznaczenie w chwili pierwszego porównania mogło wyjść jako „unknown”. Tu liczy się samo obejrzenie."""
    wait("historia z " + version, lambda: seen(e) in ({"Film": (True, "marked", None)}, {"Film": (True, "unknown", None)}), seen=lambda: seen(e))


def aktualizacja_030(e):
    """0.3.0 → nowa wersja: serwer i konta zostają połączone, a pierwszy import nie zaczyna się od nowa."""
    film(e.media / "f/Film/Film.mkv", 6); nfo(e.media / "f/Film", "Film", 2020, 1)
    e.start(); e.library("Filmy", "f"); e.scan()
    p = People(e); p.add("ola"); ready(e, "Filmy"); pair(e, p, "ola", ANNA)
    item = ids(e)["Film"]; p.call("ola", "POST", f"/UserPlayedItems/{item}"); first_state(e, "0.3.0")
    state, runs, sent = e.portal(), len(e.sent("/complete")), len(history(e))
    sh("docker", "stop", "-t", 20, e.jf); e.install(); e.portal("set", {"initialization": "complete"}); sh("docker", "start", e.jf); e.wait_up()
    check(next(x for x in e.api("GET", "/Plugins") if x["Name"] == "Filmodex")["Version"] == VERSION, "działa nowa wersja")
    time.sleep(25); after, view = e.portal(), e.status()
    check(all(after[k] == state[k] for k in ("copies", "secret", "links")) and (len(e.sent("/complete")), len(history(e))) == (runs, sent), "te same kopie, sekret i powiązania; ani import, ani historia nie idą drugi raz")
    check(not view.get("Import") and not view.get("ImportedAt"), "strona nie mówi o pierwszym imporcie")
    film(e.media / "f/Drugi/Drugi.mkv", 6); nfo(e.media / "f/Drugi", "Drugi", 2020, 2); e.scan()
    wait("nowy film od razu zwykłą zmianą", lambda: e.titles() == ["Drugi", "Film"])
    p.call("ola", "DELETE", f"/UserPlayedItems/{item}"); wait("historia działa dalej", lambda: seen(e) == {"Film": (False, None, None)})


def konta(e):
    film(e.media / "f/Film/Film.mkv"); nfo(e.media / "f/Film", "Film", 2020, 1)
    e.start(); e.library("Filmy", "f"); e.scan()
    p = People(e); [p.add(n) for n in ("ola", "jan", "ewa", "zablokowany")]
    e.connect(); e.select("Filmy"); e.full_sync()

    print("stary portal")
    check(p.call("ola", "GET", "/Filmodex/polacz/stan")["Available"] is False and e.code("POST", "/Filmodex/polacz/kod", token=p.tokens["ola"]) == 409, "bez pola history nie ma kodów")
    e.portal("set", {"history": True, "accounts": {ANNA: "Portal Ola", JAN: "Portal Jan"}}); e.api("POST", "/Filmodex/Check")

    print("kto dostanie kod")
    key = (e.api("POST", "/Auth/Keys?app=proba"), e.api("GET", "/Auth/Keys")["Items"][0]["AccessToken"])[1]
    blocked = e.api("GET", f"/Users/{p.ids['zablokowany']}")["Policy"] | {"IsDisabled": True}
    e.api("POST", f"/Users/{p.ids['zablokowany']}/Policy", blocked)
    codes = {name: e.code("POST", "/Filmodex/polacz/kod", token=token) for name, token in (("klucz API", key), ("zły token", "x" * 32), ("bez logowania", ""), ("wyłączone konto", p.tokens["zablokowany"]))}
    check(codes["klucz API"] == 403 and all(codes[n] in (401, 403) for n in codes), f"odmowy: {codes}")
    check(e.code("GET", "/Filmodex/polacz/stan", token=key) == 403, "klucz API nie sprawdzi też stanu")
    check([e.code(m, "/Filmodex/Links" + u, b, p.tokens["ola"]) for m, u, b in (("GET", "", None), ("GET", "/Accounts", None), ("POST", "/Connect", {}), ("POST", "/Disconnect", {}))] == [403] * 4, "zwykły użytkownik nie wejdzie do łączenia przez administratora")
    jan = p.ids["jan"]
    made = p.call("ola", "POST", f"/Filmodex/polacz/kod?userId={jan}&UserId={jan}", {"UserId": jan, "userId": jan, "LinkId": ANNA})
    e.portal("set", {"enterCode": {"code": made["Code"], "accountRef": JAN}})
    check(p.call(None, "POST", "/Filmodex/polacz/sprawdz", {"Ticket": made["Ticket"]}, device="x")["State"] in ("active", "waiting"), "kod wpisany")
    wait("powiązana jest osoba z sesji, a nie z parametrów", lambda: [l["UserName"] for l in e.api("GET", "/Filmodex/Links")["Links"]] == ["ola"])
    e.api("POST", "/Filmodex/Links/Disconnect", {"LinkId": e.api("GET", "/Filmodex/Links")["Links"][0]["LinkId"]})

    print("strona")
    with urllib.request.urlopen(f"http://127.0.0.1:{e.port}/Filmodex/polacz") as r:
        page, headers = r.read().decode(), r.headers
    check("password" not in page and not re.search(r'(src|href)="(https?:)?//', page), "bez pola na hasło i bez plików z zewnątrz")
    check("frame-ancestors 'none'" in headers["Content-Security-Policy"] and "unsafe" not in headers["Content-Security-Policy"] and headers["X-Frame-Options"] == "DENY", "zakaz ramek i ścisłe CSP")
    check(pages(e, "konta.mjs", "http://127.0.0.1:8096", f"http://127.0.0.1:{e.port + 100}", ANNA, JAN, timeout=400), "cały scenariusz w przeglądarce")
    devices = lambda: [d for d in e.api("GET", "/Devices")["Items"] if d["Id"].startswith("filmodex-polacz-")]
    check(len(devices()) == 1, "została tylko sesja karty zamkniętej przed zatwierdzeniem", devices())
    wait("porzuconą sesję zamyka plugin", lambda: not devices(), 420, 5)
    links = json.dumps(e.portal("requests"))
    check(made["Code"] not in e.logs() and made["Ticket"] not in e.logs() and made["Code"] not in links, "kodu ani biletu nie ma w logach")
    private(e, p)


def kopia(e):
    """Odtworzenie Jellyfina z kopii, nowy Jellyfin ze starym folderem pluginu i podścieżka za serwerem pośredniczącym."""
    names = ("Przed", "Po", "Cofniety")
    for n, name in enumerate(names):
        film(e.media / f"f/{name}/{name}.mkv"); nfo(e.media / f"f/{name}", name, 2020, 10 + n)
    e.start(); e.library("Filmy", "f"); e.scan()
    p = People(e); [p.add(n) for n in ("ola", "jan")]
    i = ids(e); ready(e, "Filmy"); pair(e, p, "ola", ANNA)
    for n in ("Przed", "Cofniety"):
        p.call("ola", "POST", f"/UserPlayedItems/{i[n]}")
    wait("stan przed kopią w portalu", lambda: set(seen(e)) == {"Przed", "Cofniety"})

    print("kopia, dalsze oglądanie, odtworzenie")
    config, backup = e.dir / "config", e.dir / "kopia"
    sh("docker", "stop", "-t", 20, e.jf); shutil.copytree(config, backup, symlinks=True); sh("docker", "start", e.jf); e.wait_up()
    p.call("ola", "POST", f"/UserPlayedItems/{i['Po']}"); p.call("ola", "DELETE", f"/UserPlayedItems/{i['Cofniety']}")
    wait("zmiany po kopii w portalu", lambda: seen(e).get("Po", (0,))[0] is True and seen(e)["Cofniety"][0] is False)
    revision, falses = link(e)["lastRevision"], false_count(e)
    sh("docker", "stop", "-t", 20, e.jf); shutil.rmtree(config); shutil.move(backup, config); sh("docker", "start", e.jf); e.wait_up()
    wait("po odtworzeniu cały stan idzie od nowa z wyższą rewizją", lambda: link(e)["lastRevision"] > revision and seen(e)["Cofniety"][0] is True, 90)
    check(seen(e)["Po"][0] is True and seen(e)["Przed"][0] is True and false_count(e) == falses, "brak wpisu w kopii nie cofnął obejrzenia w portalu")
    p.call("ola", "DELETE", f"/UserPlayedItems/{i['Przed']}")
    wait("dalej działa bez ponownego łączenia", lambda: seen(e)["Przed"][0] is False)

    print("„Połącz ponownie” po utracie pliku powiązań")
    sh("docker", "stop", "-t", 20, e.jf); (config / "data/filmodex/powiazania.json").unlink(); sh("docker", "start", e.jf); e.wait_up(); e.api("POST", "/Filmodex/Check")
    orphans = wait("powiązanie znane tylko portalowi czeka na decyzję", lambda: e.api("GET", "/Filmodex/Links")["Orphans"])
    before = len(history(e)); p.call("ola", "POST", f"/UserPlayedItems/{i['Przed']}"); time.sleep(14)
    check(len(history(e)) == before and len(orphans) == 1, "do tego czasu nic nie wychodzi")
    e.api("POST", "/Filmodex/Links/Disconnect", {"LinkId": orphans[0]["LinkId"]}); pair(e, p, "ola", ANNA)
    wait("po ponownym połączeniu cała historia", lambda: seen(e).get("Przed", (0,))[0] is True and e.api("GET", "/Filmodex/Links")["Orphans"] == [])

    print("podścieżka /jellyfin za serwerem pośredniczącym")
    network = e.api("GET", "/System/Configuration/network"); e.api("POST", "/System/Configuration/network", network | {"BaseUrl": "/jellyfin"})
    conf = e.dir / "proxy.conf"
    conf.write_text("server { listen 8099; location /jellyfin/ { proxy_pass http://127.0.0.1:8096; proxy_set_header Host $http_host; proxy_set_header X-Forwarded-For $remote_addr; proxy_set_header X-Forwarded-Proto $scheme; proxy_http_version 1.1; proxy_set_header Upgrade $http_upgrade; proxy_set_header Connection upgrade; } }\n")
    proxy = f"filmodex-e2e-{e.group}-proxy"
    subprocess.run(["docker", "rm", "-f", proxy], capture_output=True)
    sh("docker", "restart", "-t", 20, e.jf)
    try:
        sh("docker", "run", "-d", "--name", proxy, "--network", f"container:{e.fake}", "-v", f"{conf}:/etc/nginx/conf.d/default.conf:ro", "nginxinc/nginx-unprivileged:stable-alpine")
        e.prefix = "/jellyfin"; e.wait_up()
        e.portal("set", {"accounts": {JAN: "Portal Jan"}})
        check(pages(e, "konta.mjs", "http://127.0.0.1:8099/jellyfin", f"http://127.0.0.1:{e.port + 100}", JAN, "podsciezka"), "łączenie i strona ustawień pod podścieżką")
        wait("powiązanie czynne", lambda: sorted(l["UserName"] for l in e.api("GET", "/Filmodex/Links")["Links"]) == ["jan", "ola"])
    finally:
        subprocess.run(["docker", "rm", "-f", proxy], capture_output=True)

    print("nowy Jellyfin, zachowany tylko folder pluginu")
    e.prefix = ""
    old = e.dir / "stary"; sh("docker", "rm", "-f", e.jf); shutil.move(config, old)
    (config / "data").mkdir(parents=True); shutil.copytree(old / "data/filmodex", config / "data/filmodex"); shutil.copytree(old / "plugins", config / "plugins")
    before = len(history(e))
    e.token = None; e.run_jellyfin(); e.wizard(); e.library("Filmy", "f"); e.scan()
    q = People(e); [q.add(n) for n in ("ola", "jan")]
    q.call("ola", "POST", f"/UserPlayedItems/{ids(e)['Po']}")
    wait("stare powiązania zakończone", lambda: all(l["state"] == "ended" for l in e.portal()["links"].values()), 90)
    time.sleep(12)
    check(len(history(e)) == before and e.api("GET", "/Filmodex/Links")["Links"] == [], "konta o tych samych nazwach nie zostały połączone i nic nie wyszło")


def historia_duzo(e):
    """Pierwsze pobranie 5500 pozycji u jednej osoby."""
    base = e.dir / "wzor.mkv"; film(base, 6)
    for n in range(500):
        d = e.media / f"f/Film {n:04}"; d.mkdir(parents=True); os.link(base, d / f"Film {n:04}.mkv"); nfo(d, f"Film {n:04}", 2000, 1000 + n)
    for s in range(100):
        d = e.media / f"s/Serial {s:03}/Season 01"; d.mkdir(parents=True); nfo(d.parent, f"Serial {s:03}", 2000, 5000 + s, name="tvshow.nfo", tag="tvshow")
        for n in range(1, 51):
            os.link(base, d / f"Serial {s:03} S01E{n:02}.mkv")
    e.start(); e.library("Filmy", "f"); e.library("Seriale", "s", kind="tvshows"); e.scan(1500)
    p = People(e); p.add("ola")
    for item in e.api("GET", "/Items", params={"IncludeItemTypes": "Movie,Series", "Recursive": "true"})["Items"]:
        p.call("ola", "POST", f"/UserPlayedItems/{item['Id']}")
    e.portal("set", {"itemTypes": ["movie", "series", "episode"], "history": True}); e.connect(); e.select("Filmy", "Seriale")
    wait("cała biblioteka w portalu", lambda: len(e.portal()["copies"]) == 5600 and not e.status()["Running"], 400, 2)
    start = time.time(); pair(e, p, "ola", ANNA)
    wait("5500 pozycji w portalu", lambda: len(link(e)["history"]) == 5500, 120)
    requests = history(e)
    print(f"  czas: {time.time() - start:.1f} s, żądań: {len(requests)}, największe: {max(len(r['bodyText']) for r in requests) // 1024} KB")
    check(len(requests) == 6, "sześć partii po najwyżej 1000")
    e.restart(); e.login(); time.sleep(25)
    check(len(history(e)) == 6, "po restarcie nic nie idzie drugi raz")


def aktualizacja_020(e):
    """0.2.0 → nowa wersja bez ponownego łączenia. Stary portal nie widzi żadnej różnicy, potem zaczyna obsługiwać historię."""
    film(e.media / "f/Film/Film.mkv"); nfo(e.media / "f/Film", "Film", 2020, 1)
    e.start(); e.library("Filmy", "f"); e.scan()
    p = People(e); p.add("ola")
    e.portal("set", {"itemTypes": ["movie", "series", "episode"]}); e.connect(); e.select("Filmy"); e.full_sync()
    shape = lambda: sorted({(r["method"], re.sub(r"[0-9a-f]{8}-[0-9a-f-]{27}|[0-9a-f]{64}", "*", r["path"])) for r in e.portal("requests")})
    before, state, body = shape(), e.portal(), e.sent("/batches")[-1]["bodyText"]
    sh("docker", "stop", "-t", 20, e.jf); e.install(); e.portal("requests?clear"); sh("docker", "start", e.jf); e.wait_up()
    check(next(x for x in e.api("GET", "/Plugins") if x["Name"] == "Filmodex")["Version"] == VERSION, "działa nowa wersja")
    p.call("ola", "POST", f"/UserPlayedItems/{ids(e)['Film']}"); e.full_sync(); time.sleep(12)
    after = e.portal()
    check((dateless(after["copies"].values()), after["secret"]) == (dateless(state["copies"].values()), state["secret"]) and set(shape()) <= set(before), f"ten sam sekret, kopie i rodzaje żądań: {shape()}")
    check(dateless(json.loads(e.sent("/batches")[-1]["bodyText"])["items"]) == dateless(json.loads(body)["items"]), "treść pozycji bez zmian poza datą dodania")
    e.portal("set", {"history": True}); e.api("POST", "/Filmodex/Check"); pair(e, p, "ola", ANNA)
    wait("po aktualizacji portalu historia działa", lambda: seen(e) == {"Film": (True, "unknown", None)})


GROUPS = {"historia": (historia, 18119), "konta": (konta, 18120), "kopia": (kopia, 18128), "historia-duzo": (historia_duzo, 18124), "aktualizacja-020": (aktualizacja_020, 18125), "import": (importuj, 18126), "aktualizacja-030": (aktualizacja_030, 18127)}
