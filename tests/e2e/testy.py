"""Testy całości: python3 tests/e2e/testy.py pelny|awarie|duch|edycje|seriale|aktualizacja|nazwy|strona albo nazwa grupy z konta.py. Kod wyjścia 1 oznacza błąd."""
import base64, hashlib, json, os, shutil, stat, sys, time, traceback, urllib.request
from pathlib import Path
import katalog, konta, plik, sumy, ulubione, zatrzymanie, zgody
from srodowisko import AUTH, DEV, PLUGIN_ID, PORTAL, VERSION, Env, check, nfo, sh, video, wait

sys.excepthook = sys.__excepthook__  # błąd ma być w terminalu, a nie w raporcie Ubuntu

# Charakterystyczne nazwy, których nie wolno zobaczyć w portalu ani w logach pluginu.
MARKERS = ["TAJNY-FOLDER", "TAJNY-PLIK", "GRUPA-XYZ", "TAJNA-WERSJA", "TAJNY-TYTUL-SCIEZKI", "TAJNA-OKLADKA", "/media", "/config"]


def pelny(e):
    m = e.media
    main = m / "pl/TAJNY-FOLDER (2021)"
    video(main / "TAJNY-PLIK.2021.GRUPA-XYZ.mkv", 1280, 720, "TAJNY-TYTUL-SCIEZKI")
    nfo(main, "Film główny", 2021, 438631, '<originaltitle>Main Movie</originaltitle><uniqueid type="imdb">tt1160419</uniqueid><plot>Opis po polsku</plot><genre>Komedia</genre><mpaa>PL-12</mpaa>'
        "<director>Reżyser</director><actor><name>Aktor</name><role>Rola</role></actor>")
    # Szum daje PNG większy niż 5 MiB, więc plugin musi go zmniejszyć prawdziwym koderem Jellyfina.
    sh("ffmpeg", "-y", "-v", "error", "-f", "rawvideo", "-pix_fmt", "rgb24", "-s", "1600x2400", "-i", "/dev/urandom", "-frames:v", 1, main / "poster.png")
    check((main / "poster.png").stat().st_size > 5 * 1024 * 1024, "okładka testowa ma ponad 5 MiB")
    for w, size in (("1080p", (1920, 1080)), ("TAJNA-WERSJA", (640, 360))):
        video(m / f"pl/Wersje (2019)/Wersje (2019) - {w}.mkv", *size)
    nfo(m / "pl/Wersje (2019)", "Wersje", 2019, 111)
    video(m / "pl/Nieopisany.Film.2018.1080p.WEB-DL.x264-GRUPA-XYZ.mkv")
    video(m / "en/English (2015)/English (2015).mkv")
    nfo(m / "en/English (2015)", "English", 2015, 222)
    video(m / "niewybrana/Sekretny (2001)/Sekretny (2001).mkv")
    nfo(m / "niewybrana/Sekretny (2001)", "Sekretny", 2001, 333)
    # Wymiary: 52 megapiksele trzeba zmniejszyć, 40 pikseli to za mało, żeby wysłać.
    for name, size in (("Wielka", "10400x5000"), ("Mala", "40x60")):
        folder = m / f"pl/{name} (2010)"
        video(folder / f"{name} (2010).mkv"); nfo(folder, name, 2010, 500 + len(name))
        sh("ffmpeg", "-y", "-v", "error", "-f", "lavfi", "-i", f"color=c=red:s={size}", "-frames:v", 1, folder / "poster.jpg")
    e.start()
    for name, folder, lang in (("Filmy PL", "pl", "pl"), ("Filmy EN", "en", "en"), ("Prywatne", "niewybrana", "pl")):
        e.library(name, folder, lang)
    e.scan()

    print("dostęp")
    plugin = next(p for p in e.api("GET", "/Plugins") if p["Name"] == "Filmodex")
    check((plugin["Status"], plugin["Version"]) == ("Active", VERSION), "plugin aktywny w czystym Jellyfinie 12.4")
    user = e.api("POST", "/Users/New", {"Name": "zwykly", "Password": "zwykly-test"})
    token = e.request(f"http://127.0.0.1:{e.port}", "POST", "/Users/AuthenticateByName", {"Username": "zwykly", "Pw": "zwykly-test"})["AccessToken"]
    for method, path in (("GET", "Status"), ("POST", "Sync"), ("POST", "RotateSecret"), ("POST", "Disconnect"), ("POST", "Refresh"), ("POST", "Check")):
        check((e.code(method, "/Filmodex/" + path, token=""), e.code(method, "/Filmodex/" + path, token=token)) == (401, 403), f"{path} tylko dla administratora")
    check(e.code("GET", f"/Plugins/{PLUGIN_ID}/Configuration") == 404, "standardowa konfiguracja pluginu niczego nie oddaje")

    print("rejestracja i pełna synchronizacja")
    e.portal("set", {"initialStatus": "pending", "fields": ["descriptions", "genres", "people", "ageRating"]})
    check(e.code("POST", "/Filmodex/Connect", {"PortalUrl": "http://portal.example", "Code": "KOD-1", "Name": "x"}) == 400, "HTTP do obcego hosta odrzucone")
    check(e.connect()["State"] == "pending", "instancja czeka na zatwierdzenie")
    check(not any(l["Selected"] for l in e.api("POST", "/Filmodex/Refresh")["Libraries"]), "domyślnie żadna biblioteka")
    e.select("Filmy PL", "Filmy EN")
    time.sleep(6)
    check(not e.sent("/libraries") and not e.sent("/sync/"), "przed zatwierdzeniem nic nie wysłano")
    e.portal("set", {"status": "active"})
    e.api("POST", "/Filmodex/Check")
    wait("pierwsza pełna synchronizacja rusza sama", lambda: e.sent("/complete") and not e.status()["Running"])
    check(e.titles() == ["English", "Film główny", "Mala", "Nieopisany.Film", "Wersje", "Wersje", "Wielka"], "w portalu wybrane filmy, wersje i film bez ID", e.titles())
    items = {i["title"]: i for i in e.items()}
    main_item = items["Film główny"]
    check((main_item["metadataLanguage"], items["English"]["metadataLanguage"]) == ("pl", "en"), "język biblioteki PL i EN")
    check(main_item["providerIds"] == {"imdb": "tt1160419", "tmdb": "438631", "tvdb": None}, "identyfikatory")
    check((main_item["originalTitle"], main_item["year"], main_item["technical"]["width"], main_item["technical"]["audio"]) == ("Main Movie", 2021, 1280, [{"language": "pol", "codec": "aac", "channels": 2}]), "tytuł, rok i dane techniczne", main_item)
    check(main_item["extended"]["overview"] == "Opis po polsku" and {p["role"] for p in main_item["extended"]["people"]} == {"actor", "director"}, "pola rozszerzone")
    check(set(main_item["extended"]) == {"overview", "genres", "people", "ageRating"}, "bez pól, o które portal nie prosił")
    check(items["English"]["coverSha256"] is None, "film bez okładki")
    check(e.status()["WithoutIdCount"] == 1, "strona zna liczbę filmów bez ID")

    print("okładka")
    wait("okładka przyjęta", lambda: main_item["coverSha256"] in e.portal()["covers"])
    cover = e.dir / f"config/data/filmodex/okladki/{main_item['coverSha256']}.jpg"
    data = cover.read_bytes()
    check(hashlib.sha256(data).hexdigest() == main_item["coverSha256"] and len(data) <= 5 * 1024 * 1024 and data[:3] == b"\xff\xd8\xff", "zmniejszona okładka to JPEG ze zgodnym skrótem")

    check(items["Mala"]["coverSha256"] is None, "za mała okładka nie jest wysyłana")
    wait("okładka 10400x5000 zmniejszona i przyjęta", lambda: items["Wielka"]["coverSha256"] in e.portal()["covers"])
    check(all(r["status"] == 204 for r in e.sent("/covers/")), "atrapa nie odrzuciła żadnej okładki")

    print("zmiany przyrostowe")
    key = {i["title"]: i["copyId"] for i in e.items()}
    movie = next(i for i in e.api("GET", "/Items", params={"recursive": "true", "includeItemTypes": "Movie"})["Items"] if i["Name"] == "Nieopisany.Film")
    me = e.api("GET", "/Users/Me")["Id"]
    dto = e.api("GET", f"/Users/{me}/Items/{movie['Id']}")
    dto["ProviderIds"] = {"Imdb": "tt0126029"}
    e.api("POST", f"/Items/{movie['Id']}", dto)
    fixed = wait("film z uzupełnionym ID wysłany ponownie", lambda: next((i for i in e.items() if i["providerIds"]["imdb"] == "tt0126029"), None))
    check(fixed["copyId"] == key["Nieopisany.Film"], "copyId bez zmian")
    (m / "pl/Wersje (2019)/Wersje (2019) - TAJNA-WERSJA.mkv").unlink()
    shutil.rmtree(m / "en/English (2015)"); video(m / "en/Second (2016)/Second (2016).mkv"); nfo(m / "en/Second (2016)", "Second", 2016, 223)
    e.scan()
    wait("usunięta wersja i film, dodany nowy", lambda: e.titles() == ["Film główny", "Mala", "Nieopisany.Film", "Second", "Wersje", "Wielka"])

    print("rotacja sekretu")
    old = e.portal()["secret"]
    e.api("POST", "/Filmodex/RotateSecret")
    new = e.portal()["secret"]
    check(old != new and e.status()["ConnectionError"] is None, "nowy sekret działa")

    print("prywatność")
    data_dir = e.dir / "config/data/filmodex"
    secrets = json.loads((data_dir / "sekrety.json").read_text())
    check(stat.S_IMODE((data_dir / "sekrety.json").stat().st_mode) == 0o600 and stat.S_IMODE(data_dir.stat().st_mode) == 0o700, "sekrety czyta tylko proces Jellyfina")
    requests = e.portal("requests")
    check({"/register", "/libraries", "/status", "/changes", "/batches", "/covers"} <= {"/" + part for r in requests for part in r["path"].split("/")}, "sprawdzamy wszystkie rodzaje żądań")
    everything = "\n".join(r["path"] + r["bodyText"] + json.dumps(r["headers"]) for r in requests)
    native = [i["Id"] for i in e.api("GET", "/Items", params={"recursive": "true"})["Items"]] + [l["ItemId"] for l in e.api("GET", "/Library/VirtualFolders")] + [user["Id"], me]
    native += [n[:8] + "-" + n[8:12] + "-" + n[12:16] + "-" + n[16:20] + "-" + n[20:] for n in native]
    check(not [x for x in MARKERS + native + ["Sekretny", "Prywatne", "admin", "zwykly"] if x.lower() in everything.lower()], "żądania bez nazw plików, ścieżek, natywnych ID i użytkowników")
    logs = e.logs()
    own = [l for l in logs.splitlines() if "Filmodex" in l and "PluginManager" not in l and "ApplicationHost" not in l]
    check(own and not [x for x in MARKERS if any(x in l for l in own)], "logi pluginu bez nazw plików i ścieżek", own[:3])
    hidden = [old, new, secrets["copyIdKey"], secrets["secret"], "KOD-1"]
    check(not [x for x in hidden if x in logs], "cały log Jellyfina bez sekretów i kodu")
    check(not [x for x in hidden if x in json.dumps(e.status())], "strona ustawień nie dostaje sekretów")

    print("odznaczenie i odłączenie")
    e.select("Filmy EN")
    wait("odznaczona biblioteka znika z portalu", lambda: e.titles() == ["Second"] and list(e.portal()["libraries"].values()) == ["Filmy EN"])
    check(e.api("POST", "/Filmodex/Disconnect")["Connected"] is False, "odłączono")
    check(json.loads((data_dir / "sekrety.json").read_text())["secret"] is None and e.portal()["libraries"] == {}, "sekret usunięty, portal nie pokazuje bibliotek")

    print("odinstalowanie")
    e.api("DELETE", f"/Plugins/{PLUGIN_ID}/{VERSION}")
    e.restart()
    check(not [p for p in e.api("GET", "/Plugins") if p["Name"] == "Filmodex"], "plugin odinstalowany")


def awarie(e):
    m = e.media
    for folder, title, tmdb in (("dysk/Na dysku (2001)", "Na dysku", 1), ("dysk/Drugi (2002)", "Drugi", 2), ("stale/Staly (2003)", "Staly", 3)):
        video(m / folder / (folder.split("/")[1] + ".mkv")); nfo(m / folder, title, 2001, tmdb)
    e.start()
    for name, folder in (("Dysk", "dysk"), ("Stale", "stale")):
        e.library(name, folder)
    e.scan(); e.connect(); e.select("Dysk", "Stale")
    everything = ["Drugi", "Na dysku", "Staly"]
    wait("wszystko w portalu", lambda: e.titles() == everything and not e.status()["Running"])
    ids = {i["copyId"] for i in e.items()}

    print("pusty folder po odłączeniu dysku")
    disk, off = m / "dysk", e.dir / "odlaczony"
    completes = len(e.sent("/complete"))
    disk.rename(off); disk.mkdir(); shutil.rmtree(m / "stale/Staly (2003)"); (m / "stale/inny").mkdir()
    e.scan()
    wait("usunięcie z czytelnej biblioteki działa", lambda: "Staly" not in e.titles())
    e.full_sync()
    check(e.titles() == everything[:-1] and len(e.sent("/complete")) == completes, "filmy z pustego folderu zostają, bez complete")
    view = e.status()
    lib = next(l for l in view["Libraries"] if l["Name"] == "Dysk")
    check((view["SyncError"]["Code"], lib["BlockedReason"], lib["CanConfirmEmpty"]) == ("folders_blocked", "empty", True), "administrator widzi powód")

    print("brak uprawnień, potem powrót dysku")
    disk.rmdir(); off.rename(disk); disk.chmod(0)
    e.api("POST", "/Filmodex/Refresh")
    lib = next(l for l in e.status()["Libraries"] if l["Name"] == "Dysk")
    check((lib["BlockedReason"], lib["CanConfirmEmpty"]) == ("unreadable", False), "nieczytelnego folderu nie da się potwierdzić jako pustego")
    disk.chmod(0o755)
    # Bez otwierania strony plugin sprawdza folder sam co minutę (test jednostkowy); tu nie czekamy.
    e.api("POST", "/Filmodex/Refresh")
    wait("po powrocie dysku pełna synchronizacja kończy się sama", lambda: len(e.sent("/complete")) > completes and e.status()["SyncError"] is None, 100)
    check({i["copyId"] for i in e.items()} < ids and e.titles() == everything[:-1], "te same copyId")

    print("portal nie odpowiada kilka razy, potem wraca")
    video(m / "stale/Nowy (2004)/Nowy (2004).mkv"); nfo(m / "stale/Nowy (2004)", "Nowy", 2004, 4); e.scan()
    wait("nowy film w portalu", lambda: "Nowy" in e.titles())
    e.portal("set", {"fault": {"method": "GET", "pathContains": "/status", "action": "drop_before", "times": 1000}})
    for _ in range(5):
        e.api("POST", "/Filmodex/Check")
    check(e.status().get("ConnectionError"), "przerwa po pięciu nieudanych próbach trwa co najmniej 6 minut")
    e.portal("set", {"clearFaults": 1}); e.api("POST", "/Filmodex/Check")
    check(not e.status().get("ConnectionError"), "portal znów odpowiada")
    shutil.rmtree(m / "stale/Nowy (2004)"); e.scan()
    wait("usunięcie wychodzi bez czekania na koniec przerwy", lambda: "Nowy" not in e.titles())

    print("celowo pusta biblioteka")
    shutil.rmtree(disk); disk.mkdir()
    e.api("POST", "/Filmodex/Refresh")
    lib = next(l for l in e.status()["Libraries"] if l["Name"] == "Dysk")
    e.api("POST", f"/Filmodex/Libraries/{lib['Id']}/ConfirmEmpty")
    wait("po potwierdzeniu filmy znikają", lambda: "Na dysku" not in e.titles() and "Drugi" not in e.titles())
    before = len(e.sent("/complete")); e.full_sync()
    check(len(e.sent("/complete")) > before, "pełna synchronizacja znów się kończy")


def duch(e):
    m = e.media
    for w, size in (("2160p", (640, 360)), ("1080p", (480, 270)), ("720p", (320, 180))):
        video(m / f"wersje/Duch (2019)/Duch (2019) - {w}.mkv", *size)
    nfo(m / "wersje/Duch (2019)", "Duch", 2019, 4)
    video(m / "stale/Staly (2003)/Staly (2003).mkv"); nfo(m / "stale/Staly (2003)", "Staly", 2003, 3)
    e.start()
    for name, folder in (("Stale", "stale"), ("Wersje", "wersje")):
        e.library(name, folder)
    e.scan(); e.connect(); e.select("Stale", "Wersje")
    wait("trzy wersje w portalu", lambda: e.titles() == ["Duch", "Duch", "Duch", "Staly"] and not e.status()["Running"])

    print("duch z Jellyfina 12.4")
    primary = m / "wersje/Duch (2019)/Duch (2019) - 2160p.mkv"
    primary.unlink(); e.scan()
    wait("w portalu zostają dwie istniejące wersje", lambda: sum(t.startswith("Duch") for t in e.titles()) == 2)
    print("  info: duchy pominięte przez plugin:", e.status()["GhostCount"], "(0 oznaczałoby, że Jellyfin naprawił swój błąd)")

    print("restart w trakcie wysyłania")
    e.portal("set", {"fault": {"method": "POST", "pathContains": "/sync/changes", "action": "drop_before", "times": 1000}})
    video(m / "stale/Nowy (2005)/Nowy (2005).mkv"); nfo(m / "stale/Nowy (2005)", "Nowy", 2005, 5)
    e.scan()
    first = wait("plugin próbuje wysłać zmianę", lambda: [r for r in e.sent("/sync/changes") if "Nowy" in r["bodyText"]])[0]
    e.restart()
    e.portal("set", {"clearFaults": True})
    wait("zmiana dotarła po restarcie", lambda: "Nowy" in e.titles())
    check(any(r["bodyText"] == first["bodyText"] and r["status"] == 202 for r in e.sent("/sync/changes")), "ta sama treść i changeId")

    print("portal niedostępny")
    e.portal("set", {"fault": {"method": "GET", "pathContains": "/status", "action": "drop_before", "times": 1000}})
    e.api("POST", "/Filmodex/Check")
    # Plugin może właśnie ponawiać żądanie, więc błąd pojawia się po serii prób.
    wait("strona pokazuje błąd połączenia", lambda: (e.status()["ConnectionError"] or {}).get("Code") == "unreachable")
    check(e.code("GET", "/System/Info") == 200, "Jellyfin działa normalnie")


def edycje(e):
    m = e.media / "f"
    for i, t in enumerate(("Edytowany", "Okladkowy", "Proszony", "Zniknie"), 1):
        video(m / f"{t} (2020)/{t} (2020).mkv"); nfo(m / f"{t} (2020)", t, 2020, i, "<plot>Stary opis</plot><genre>Komedia</genre>")
    picture = lambda path, color: sh("ffmpeg", "-y", "-v", "error", "-f", "lavfi", "-i", f"color=c={color}:s=600x900", "-frames:v", 1, path)
    for t in ("Okladkowy", "Proszony"):
        picture(m / f"{t} (2020)/poster.jpg", "red")
    e.start(); e.library("Filmy", "f"); e.scan()
    e.portal("set", {"fields": ["descriptions", "genres", "people"]})
    e.connect(); e.select("Filmy")
    wait("filmy w portalu", lambda: len(e.titles()) == 4 and not e.status()["Running"])
    wait("okładki w portalu", lambda: len(e.portal()["covers"]) == 1)
    time.sleep(6)
    runs = len(e.sent("/sync/runs"))
    item = lambda title: next(i for i in e.items() if i["title"] == title)
    native = {i["Name"]: i["Id"] for i in e.api("GET", "/Items", params={"recursive": "true", "includeItemTypes": "Movie"})["Items"]}
    me = e.api("GET", "/Users/Me")["Id"]

    def edit(**fields):
        dto = e.api("GET", f"/Users/{me}/Items/{native['Edytowany']}")
        e.api("POST", f"/Items/{native['Edytowany']}", dto | fields)

    print("edycja w panelu Jellyfina, bez pełnej synchronizacji")
    for name, change, probe in (
            ("opis", {"Overview": "Nowy opis"}, lambda x: x["overview"] == "Nowy opis"),
            ("gatunek", {"Genres": ["Dramat"], "GenreItems": [{"Name": "Dramat"}]}, lambda x: x["genres"] == ["Dramat"]),
            ("obsada", {"People": [{"Name": "Nowy Aktor", "Type": "Actor", "Role": "Rola"}]}, lambda x: [p["name"] for p in x["people"]] == ["Nowy Aktor"])):
        edit(**change)
        wait(f"zmieniony {name} w portalu", lambda: probe(item("Edytowany")["extended"]))
    old = item("Okladkowy")["coverSha256"]
    picture(e.dir / "nowa.jpg", "green")
    request = urllib.request.Request(f"http://127.0.0.1:{e.port}/Items/{native['Okladkowy']}/Images/Primary", method="POST", data=base64.b64encode((e.dir / "nowa.jpg").read_bytes()),
                                     headers={"Authorization": AUTH + f', Token="{e.token}"', "Content-Type": "image/jpeg"})
    urllib.request.urlopen(request, timeout=30).close()
    wait("nowa okładka z panelu w portalu", lambda: item("Okladkowy")["coverSha256"] != old and item("Okladkowy")["coverSha256"] in e.portal()["covers"])
    check(len(e.sent("/sync/runs")) == runs, "bez pełnej synchronizacji")

    print("prośba portalu o ponowne przysłanie")
    scans = lambda: next(t for t in e.api("GET", "/ScheduledTasks") if t["Key"] == "RefreshLibrary")["LastExecutionResult"]["StartTimeUtc"]
    scan_before, changes = scans(), len(e.sent("/sync/changes"))
    asked, gone = item("Proszony"), item("Zniknie")
    # Zmiany na dysku, o których Jellyfin nie wie, bo nie było skanu.
    picture(m / "Proszony (2020)/poster.jpg", "blue"); (m / "Zniknie (2020)/Zniknie (2020).mkv").unlink()
    time.sleep(3)
    check(len(e.sent("/sync/changes")) == changes, "bez prośby nic nie wychodzi")
    e.portal("set", {"refreshCopies": [asked["copyId"], gone["copyId"], "f" * 64]})
    e.api("POST", "/Filmodex/Check")
    wait("pozycja wysłana z nową okładką", lambda: item("Proszony")["coverSha256"] != asked["coverSha256"] and item("Proszony")["coverSha256"] in e.portal()["covers"])
    check(item("Proszony") | {"coverSha256": None} == asked | {"coverSha256": None}, "reszta danych bez zmian, tylko pola z zakresu")
    check("Zniknie" not in e.titles(), "plik, którego nie ma, zgłoszony jako usunięty")
    sent = len(e.sent("/sync/changes"))
    for _ in range(3):
        e.api("POST", "/Filmodex/Check"); time.sleep(3)
    check(len(e.sent("/sync/changes")) == sent, "nieznana kopia i kolejne /status niczego nie wysyłają")
    check(scans() == scan_before and len(e.sent("/sync/runs")) == runs, "bez skanu Jellyfina i bez pełnej synchronizacji")


ALL_TYPES = ["movie", "series", "episode"]


def serial(folder, title, tmdb, extra="", episodes=()):
    """Serial z NFO. Odcinki: (nazwa pliku bez rozszerzenia, treść NFO albo None)."""
    nfo(folder, title, 2020, tmdb, extra, "tvshow.nfo", "tvshow")
    for name, data in episodes:
        video(folder / (name + ".mkv"))
        if data:
            nfo(folder, *data, name=name + ".nfo", tag="episodedetails")


def plain(title, number, season=1):
    return title, 2020, None, f"<season>{season}</season><episode>{number}</episode>"


def seriale(e):
    """Jellyfin w polskiej strefie czasowej, bo daty z nazw plików zapisuje jako północ lokalną."""
    m = e.media / "s"
    first = m / "Kompletny (2020)"
    serial(first, "Kompletny", 1396, "<originaltitle>Complete</originaltitle><status>Ended</status><enddate>2022-03-04</enddate><displayorder>dvd</displayorder><plot>Opis serialu</plot><genre>Dramat</genre>"
           "<actor><name>Aktor</name><role>Rola</role></actor>", [
               ("Season 01/Kompletny S01E01", ("Pilot", 2020, 62085, "<season>1</season><episode>1</episode><aired>2020-01-02</aired><plot>TAJNY-OPIS-ODCINKA</plot><actor><name>TAJNY-AKTOR</name></actor>")),
               ("Season 01/Kompletny S01E02-E03", ("Podwójny", 2020, None, "<season>1</season><episode>2</episode>")),
               ("Season 00/Kompletny S00E01", plain("Specjalny", 1, 0))])
    sh("ffmpeg", "-y", "-v", "error", "-f", "lavfi", "-i", "color=c=red:s=600x900", "-frames:v", 1, first / "poster.jpg")
    # Bez metadanych: Jellyfin robi tytuł z nazwy pliku.
    for name in ("Season 01/Bez.Opisu.S01E01.TAJNY-PLIK.1080p.GRUPA-XYZ", "Season 01/Bez opisu S01E02 - TAJNA-WERSJA", "Season 01/TAJNY-PLIK bez numeru", "Bez.Opisu.2021.03.04.GRUPA-XYZ"):
        video(m / f"Bez opisu (2021)/{name}.mkv", title="TAJNY-TYTUL-SCIEZKI")
    for w in ("1080p.TAJNA-WERSJA", "720p.GRUPA-XYZ"):
        video(m / f"Wersje (2020)/Season 01/Wersje S01E01 - {w}.mkv")
    serial(m / "Usuwany (2020)", "Usuwany", 600, "", [(f"Season 01/Usuwany S01E0{i}", plain(f"Tytuł {i}", i)) for i in (1, 2)])
    serial(m / "Dysk (2020)", "Dysk", 601, "", [(f"Season 0{s}/Dysk S0{s}E01", plain(f"Sezon {s}", 1, s)) for s in (1, 2)])
    video(m / "Luzem.TAJNY-PLIK.S01E01.mkv")
    # Przykład z instrukcji: numer IMDb w nazwie folderu, bez NFO i bez internetu.
    video(m / "breaking.bad.(2008).[imdbid-tt0903747]/Season 01/breaking.bad.S01E01.mkv")
    mixed = e.media / "mix"
    video(mixed / "Film (2017)/Film (2017).mkv"); nfo(mixed / "Film (2017)", "Film", 2017, 1396)
    serial(mixed / "Mieszany (2018)", "Mieszany", 602, "", [("Season 01/Mieszany S01E01", plain("Odcinek mieszany", 1))])
    e.start(); e.library("Seriale", "s", kind="tvshows"); e.library("Mieszana", "mix", kind=None); e.scan()
    e.portal("set", {"fields": ["descriptions", "genres", "people", "runtime"], "itemTypes": ALL_TYPES})
    e.connect()
    libs = {l["Name"]: l for l in e.api("POST", "/Filmodex/Refresh")["Libraries"]}
    check([(l["Kind"], l["Selected"]) for l in libs.values()] == [("Mixed", False), ("Shows", False)], "biblioteki seriali na liście, niezaznaczone, z rodzajem", libs)
    count = lambda name: {k: v for k, v in libs[name]["Stats"].items() if v}
    check(count("Seriale") == {"Series": 6, "Episodes": 14, "Loose": 1, "SeriesWithoutId": 2}, "liczby w bibliotece seriali", libs["Seriale"])
    check(count("Mieszana") == {"Movies": 1, "Series": 1, "Episodes": 1}, "liczby w bibliotece mieszanej", libs["Mieszana"])
    e.select("Seriale", "Mieszana")
    kind = lambda t: [i for i in e.items() if i["type"] == t]
    wait("wszystko w portalu", lambda: (len(kind("series")), len(kind("episode")), len(kind("movie"))) == (7, 15, 1) and not e.status()["Running"])
    check(e.portal()["waitingForSeries"] == 0, "żaden odcinek nie wyprzedził serialu")

    print("dane serialu i odcinków")
    show = lambda title: next((i for i in kind("series") if i["title"] == title), None)
    eps = lambda title: sorted((i for i in kind("episode") if i["seriesCopyId"] == show(title)["copyId"]), key=lambda i: str((i["seasonNumber"], i["episodeNumber"], i["airDate"])))
    s = show("Kompletny")
    check((s["originalTitle"], s["year"], s["endYear"], s["status"], s["displayOrder"], s["providerIds"]["tmdb"], s["metadataLanguage"]) == ("Complete", 2020, 2022, "ended", "dvd", "1396", "pl"), "pola serialu", s)
    check(set(s["extended"]) == {"overview", "genres", "people"} and "technical" not in s, "serial bez czasu trwania i danych technicznych", s)
    wait("okładka serialu przyjęta", lambda: s["coverSha256"] in e.portal()["covers"])
    got = [(i["seasonNumber"], i["episodeNumber"], i["episodeNumberEnd"], i["title"], i["airDate"]) for i in eps("Kompletny")]
    check(got == [(0, 1, None, "Specjalny", None), (1, 1, None, "Pilot", "2020-01-02"), (1, 2, 3, "Podwójny", None)], "numery, tytuły i data odcinków", got)
    check(set(eps("Kompletny")[1]["extended"]) == {"runtimeMinutes"} and eps("Kompletny")[1]["technical"]["audio"] == [{"language": "pol", "codec": "aac", "channels": 2}], "odcinek ma dane techniczne, bez opisu i obsady")
    check(len(eps("Wersje")) == 2 and len({(i["seasonNumber"], i["episodeNumber"]) for i in eps("Wersje")}) == 1, "dwie wersje odcinka z tym samym numerem")
    check("2021-03-04" in [i["airDate"] for i in eps("Bez opisu")], "data z nazwy pliku nie cofa się o dzień", eps("Bez opisu"))
    check([i["title"] for i in eps("Bez opisu") + eps("Wersje")] == [None] * 6, "tytuły z nazw plików to null")

    check([i["type"] for i in e.items() if i["providerIds"]["imdb"] == "tt0903747"] == ["series"], "numer IMDb serialu z nazwy folderu")

    print("zmiany bez pełnej synchronizacji")
    runs = len(e.sent("/sync/runs"))
    me = e.api("GET", "/Users/Me")["Id"]
    items = e.api("GET", "/Items", params={"recursive": "true", "includeItemTypes": "Series,Episode"})["Items"]
    native = {i["Name"]: i["Id"] for i in items}

    def edit(name, **fields):
        e.api("POST", f"/Items/{native[name]}", e.api("GET", f"/Users/{me}/Items/{native[name]}") | fields)
    before = len(e.sent("/sync/changes"))
    edit("Pilot", Name="Pilot 2")
    wait("nowy tytuł odcinka", lambda: "Pilot 2" in [i["title"] for i in eps("Kompletny")])
    sent = [i for r in e.sent("/sync/changes")[before:] for i in json.loads(r["bodyText"])["upserts"]]
    check([i["title"] for i in sent] == ["Pilot 2"], "wysłano tylko ten odcinek", sent)
    edit("Kompletny", Overview="Nowy opis")
    wait("nowy opis serialu", lambda: show("Kompletny")["extended"]["overview"] == "Nowy opis")
    old = s["coverSha256"]
    sh("ffmpeg", "-y", "-v", "error", "-f", "lavfi", "-i", "color=c=green:s=600x900", "-frames:v", 1, first / "poster.jpg")
    video(first / "Season 01/Kompletny S01E01.mkv", 1280, 720); video(first / "Season 02/Kompletny S02E01.mkv")
    ids = {i["copyId"] for i in eps("Kompletny")}
    e.scan()
    wait("okładka podmieniona na dysku, wykryta po skanie", lambda: show("Kompletny")["coverSha256"] not in (old, None) and show("Kompletny")["coverSha256"] in e.portal()["covers"])
    wait("nowy odcinek i nowa rozdzielczość podmienionego pliku", lambda: len(eps("Kompletny")) == 4 and 1280 in [i["technical"]["width"] for i in eps("Kompletny")])
    check(ids < {i["copyId"] for i in eps("Kompletny")}, "copyId pozostałych bez zmian")
    e.portal("set", {"refreshCopies": [eps("Kompletny")[0]["copyId"]]}); before = len(e.sent("/sync/changes"))
    e.api("POST", "/Filmodex/Check")
    wait("prośba o odcinek: serial i odcinek", lambda: [[i["type"] for i in json.loads(r["bodyText"])["upserts"]] for r in e.sent("/sync/changes")[before:]] == [["series", "episode"]])

    print("usuwanie i nieczytelne foldery")
    season = m / "Dysk (2020)/Season 01"
    season.chmod(0); (m / "Usuwany (2020)/Season 01/Usuwany S01E01.mkv").unlink(); e.scan()
    wait("skasowany odcinek znika", lambda: len(eps("Usuwany")) == 1)
    wait("nieczytelny sezon: strona podaje serial", lambda: e.status()["BlockedSeries"] == ["Dysk"])
    e.full_sync()
    check(len(eps("Dysk")) == 2 and e.status()["SyncError"]["Code"] == "folders_blocked", "odcinki nieczytelnego sezonu zostają, bez complete")
    season.chmod(0o755); (m / "Usuwany (2020)/Season 01/Usuwany S01E02.mkv").unlink(); e.scan()
    wait("ostatni odcinek znika razem z serialem", lambda: show("Usuwany") is None)
    e.api("POST", "/Filmodex/Refresh")
    wait("po powrocie folderu wstrzymanie mija samo", lambda: e.status()["BlockedSeries"] == [] and e.status()["SyncError"] is None and not e.status()["FullSyncNeeded"], 130)
    check(len(eps("Dysk")) == 2, "oba sezony na miejscu")
    shutil.rmtree(m / "Dysk (2020)"); e.scan()
    wait("skasowany folder serialu znika z portalu", lambda: show("Dysk") is None and len(kind("series")) == 5)
    check(len(e.sent("/sync/runs")) > runs, "pełny przebieg był tylko przez wstrzymanie i na życzenie")

    print("prywatność")
    e.api("POST", "/Filmodex/RotateSecret"); e.full_sync()
    everything = "\n".join(r["path"] + r["bodyText"] + json.dumps(r["headers"]) for r in e.portal("requests"))
    ids = [i["Id"] for i in items] + [me]
    ids += [n[:8] + "-" + n[8:12] + "-" + n[12:16] + "-" + n[16:20] + "-" + n[20:] for n in ids]
    check(not [x for x in MARKERS + ["TAJNY-OPIS", "TAJNY-AKTOR", "Luzem", ".mkv", "Season 0"] + ids if x.lower() in everything.lower()], "żądania bez nazw plików, opisów odcinków i natywnych ID")
    own = [l for l in e.logs().splitlines() if "Filmodex" in l and "PluginManager" not in l and "ApplicationHost" not in l]
    check(own and not [l for l in own if any(x in l for x in MARKERS + ["Kompletny", "Dysk (", "Usuwany"])], "logi pluginu bez nazw plików i tytułów")
    status = e.sent("/status")[-1]["headers"]
    check((status["X-Plugin-Version"], status["X-Jellyfin-Version"]) == (VERSION[:-2], e.api("GET", "/System/Info")["Version"]), "wersje w nagłówkach /status")


def aktualizacja(e):
    """0.1.2 ze starym portalem → nowa wersja bez ponownego łączenia → portal zaczyna przyjmować seriale."""
    m = e.media
    for folder, title, tmdb in (("f/Film (2001)", "Film", 1), ("mix/Mieszany film (2002)", "Mieszany film", 2)):
        video(m / folder / (folder.split("/")[1] + ".mkv")); nfo(m / folder, title, 2001, tmdb)
    serial(m / "mix/Mieszany (2018)", "Mieszany", 602, "", [("Season 01/Mieszany S01E01", plain("Raz", 1))])
    serial(m / "s/Serial (2020)", "Serial", 603, "", [(f"Season 01/Serial S01E0{i}", plain(f"Tytuł {i}", i)) for i in (1, 2)])
    e.start(); e.library("Filmy", "f"); e.library("Mieszana", "mix", kind=None); e.library("Seriale", "s", kind="tvshows"); e.scan()
    check(next(p for p in e.api("GET", "/Plugins") if p["Name"] == "Filmodex")["Version"] == "0.1.2.0", "startuje 0.1.2")
    e.connect(); e.select("Filmy", "Mieszana")
    wait("filmy w portalu", lambda: e.titles() == ["Film", "Mieszany film"] and not e.status()["Running"])
    movies = lambda: {i["copyId"]: i["title"] for i in e.items() if i["type"] == "movie"}
    before, secret = movies(), e.portal()["secret"]

    print("nowa wersja, stary portal")
    sh("docker", "stop", "-t", 20, e.jf); e.install(); sh("docker", "start", e.jf); e.wait_up()
    check(next(p for p in e.api("GET", "/Plugins") if p["Name"] == "Filmodex")["Version"] == VERSION, "działa nowa wersja")
    e.full_sync()
    view = e.status()
    check(view["Connected"] and (movies(), len(e.items()), e.portal()["secret"], len(e.sent("/register"))) == (before, 2, secret, 1), "bez ponownego łączenia, te same copyId filmów")
    libs = {l["Name"]: l for l in view["Libraries"]}
    check([libs[n]["Selected"] for n in ("Filmy", "Mieszana", "Seriale")] == [True, True, False] and libs["Mieszana"]["NeedsSeriesConfirm"], "wybór zachowany, mieszana czeka na zgodę")
    e.select("Filmy", "Mieszana", "Seriale"); e.full_sync()
    check(e.status()["PortalSeries"] is False and movies() == before and len(e.items()) == 2 and "Seriale" not in e.portal()["libraries"].values(), "stary portal nie dostaje niczego o serialach")
    check(not [r for r in e.portal("requests") if r["status"] >= 400], "stary portal niczego nie odrzucił")

    print("portal zaczyna przyjmować seriale")
    e.portal("set", {"itemTypes": ALL_TYPES}); e.api("POST", "/Filmodex/Check")
    wait("pełna synchronizacja rusza sama i dosyła seriale", lambda: e.titles() == ["Film", "Mieszany film", "Serial", "Tytuł 1", "Tytuł 2"] and not e.status()["Running"])
    mixed = next(l for l in e.status()["Libraries"] if l["Name"] == "Mieszana")
    check(mixed["NeedsSeriesConfirm"], "biblioteka mieszana nadal czeka na zgodę")
    e.api("POST", f"/Filmodex/Libraries/{mixed['Id']}/ConfirmSeries")
    wait("po zgodzie seriale z biblioteki mieszanej", lambda: {"Mieszany", "Raz"} <= set(e.titles()))
    check(movies() == before, "copyId filmów wciąż te same")


# Zmyślony zestaw w częstym formacie nazw: kropki, rok w nawiasie, ID w nawiasie kwadratowym.
OWN_NAMES = [("shrek.(2001).[imdbid-tt0126029]", "Shrek"), ("toy.story.2.(1999).[imdbid-tt0120363]", "Toy Story 2"), ("le.fabuleux.destin.damelie.poulain.(2001).[imdbid-tt0211915]", "Amelia")]


def nazwy(e):
    """Filmy rozpoznawane po numerze IMDb w nazwie pliku albo folderu."""
    names = [n for n, _ in OWN_NAMES]
    sample = e.dir / "wzor.mkv"
    video(sample)
    for mode in ("bez", "tmdb"):
        for n in names:
            (e.media / f"{mode}-folder/{n}").mkdir(parents=True); (e.media / f"{mode}-plik").mkdir(exist_ok=True)
            os.link(sample, e.media / f"{mode}-folder/{n}/{n}.mkv"); os.link(sample, e.media / f"{mode}-plik/{n}.mkv")
    e.start()
    libs = {f"{mode}-{layout}": mode == "tmdb" for mode in ("bez", "tmdb") for layout in ("folder", "plik")}
    for name, online in libs.items():
        e.library(name, name, "pl", online)
    e.scan(); e.connect(); e.select(*libs)
    wait("wszystkie pliki w portalu", lambda: len(e.items()) == 4 * len(names) and not e.status()["Running"], 90)
    by_lib = {name: id for id, name in e.portal()["libraries"].items()}
    rows = []
    for lib in libs:
        items = [i for i in e.items() if i["libraryId"] == by_lib[lib]]
        jellyfin = {}
        folder = next(l["ItemId"] for l in e.api("GET", "/Library/VirtualFolders") if l["Name"] == lib)
        for i in e.api("GET", "/Items", params={"recursive": "true", "includeItemTypes": "Movie", "parentId": folder, "fields": "Path,ProviderIds,OriginalTitle"})["Items"]:
            jellyfin[Path(i["Path"]).stem] = i
        for n in names:
            imdb = n.split("imdbid-")[1].rstrip("]")
            i, j = next((x for x in items if x["providerIds"]["imdb"] == imdb), None), jellyfin.get(n)
            rows.append({"uklad": lib, "nazwa": n, "portal": i and {"title": i["title"], "originalTitle": i["originalTitle"], "year": i["year"], "tmdb": i["providerIds"]["tmdb"]},
                         "zgodne_z_jellyfinem": bool(i and j and i["title"] == j["Name"] and i["year"] == j.get("ProductionYear"))})
    (e.dir / "raport.json").write_text(json.dumps(rows, ensure_ascii=False, indent=1))
    for r in rows:
        print("  ", r["uklad"], "|", r["nazwa"].split(".(")[0], "|", r["portal"], "" if r["zgodne_z_jellyfinem"] else "!!! INNE NIŻ W JELLYFINIE")
    check(all(r["portal"] for r in rows), "ID IMDb odczytane z nazwy w każdym układzie, także bez dostawców metadanych")
    check(all(r["zgodne_z_jellyfinem"] for r in rows), "tytuł i rok w portalu takie jak w Jellyfinie")
    check(all(str(r["portal"]["year"]) in r["nazwa"] for r in rows), "rok zgodny z nazwą")
    expected = dict(OWN_NAMES)
    check(all(r["portal"]["title"] == expected[r["nazwa"]] and r["portal"]["tmdb"] for r in rows if r["uklad"].startswith("tmdb")), "TMDB rozpoznaje film po ID z nazwy")


def strona(e):
    video(e.media / "pl/Film (2020)/Film (2020).mkv"); nfo(e.media / "pl/Film (2020)", "Film", 2020, 1)
    (e.media / "pusta").mkdir()
    e.start(); e.library("Filmy PL", "pl"); e.library("Pusta", "pusta")
    serial(e.media / "s/Serial (2020)", "Serial", 603, "", [("Season 01/Serial S01E01", plain("Raz", 1))]); video(e.media / "s/Luzem S01E01.mkv")
    e.library("Seriale", "s", kind="tvshows"); e.scan()
    out = sh("node", Path(__file__).with_name("strona.mjs"), "http://127.0.0.1:8096", f"http://127.0.0.1:{e.port + 200}", PORTAL, e.dir, timeout=180, env=os.environ | {"ATRAPA": f"http://127.0.0.1:{e.port + 100}"})
    print(out.rstrip())
    check("STRONA OK" in out, "cały scenariusz w przeglądarce")
    check(e.sent("/register")[-1]["status"] == 201 and e.titles() == [], "po odłączeniu portal nie pokazuje kopii")


GROUPS = {"zgody": (zgody.zgody, 18139), "pelny": (pelny, 18110), "awarie": (awarie, 18111), "nazwy": (nazwy, 18112), "strona": (strona, 18113), "duch": (duch, 18114), "edycje": (edycje, 18116), "seriale": (seriale, 18117), "aktualizacja": (aktualizacja, 18118)} | konta.GROUPS | ulubione.GROUPS | plik.GROUPS | sumy.GROUPS | zatrzymanie.GROUPS | katalog.GROUPS
OLD = {"aktualizacja": "0.1.2", "aktualizacja-020": "0.2.0", "aktualizacja-030": "0.3.0", "aktualizacja-040": "0.4.0", "aktualizacja-050": "0.5.0", "aktualizacja-060": "0.6.0", "aktualizacja-070": "0.7.0", "aktualizacja-092": "0.9.2", "portal": "0.6.0"}

if __name__ == "__main__":
    name = sys.argv[1]
    test, port = GROUPS[name]
    env = Env(name, port, browser=name in ("strona", "zgody", "konta", "kopia", "import", "import-niepelny", "porownanie", "katalog", "aktualizacja-092"), tz="Europe/Warsaw" if name == "seriale" else "", old=OLD.get(name, ""))
    try:
        test(env)
        env.stop()
        print("SUKCES", name)
    except Exception:
        traceback.print_exc(file=sys.stdout)
        (env.dir / "blad.log").write_text(sh("sh", "-c", f"docker logs {env.jf} 2>&1 | tail -n 200"))
        env.stop()
        print("BŁĄD", name, "- log Jellyfina:", env.dir / "blad.log")
        sys.exit(1)
