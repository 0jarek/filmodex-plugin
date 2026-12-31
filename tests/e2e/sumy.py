"""Porównanie sumami kontrolnymi, wymuszona pełna lista i aktualizacja z 0.7.0 na prawdziwym Jellyfinie."""
import json, os, time, uuid
from pathlib import Path
from srodowisko import VERSION, check, nfo, sh, video, wait
import sys

sys.excepthook = sys.__excepthook__  # błąd ma być w terminalu, a nie w raporcie Ubuntu

ON = {"itemTypes": ["movie", "series", "episode"], "compare": True}


def media(e):
    for n in range(1, 4):
        video(e.media / f"f/Film {n} (2020)/Film {n} (2020).mkv"); nfo(e.media / f"f/Film {n} (2020)", f"Film {n}", 2020, n)
        video(e.media / f"s/Serial/Season 01/Serial S01E0{n}.mkv")
        nfo(e.media / "s/Serial", f"Odcinek {n}", 2020, 100 + n, f"<season>1</season><episode>{n}</episode>", f"Season 01/Serial S01E0{n}.nfo", "episodedetails")
    nfo(e.media / "s/Serial", "Serial", 2020, 5, name="tvshow.nfo", tag="tvshow")
    e.library("Filmy", "f"); e.library("Seriale", "s", kind="tvshows"); e.scan()


def daily(e, finish=True):
    """To samo zadanie, które Jellyfin uruchamia o 4:00."""
    task = next(t for t in e.api("GET", "/ScheduledTasks") if t["Key"] == "FilmodexFullSync")
    before = (task.get("LastExecutionResult") or {}).get("StartTimeUtc")
    e.api("POST", f"/ScheduledTasks/Running/{task['Id']}")
    if finish:
        def done():
            t = e.api("GET", f"/ScheduledTasks/{task['Id']}")
            return t["State"] == "Idle" and (t.get("LastExecutionResult") or {}).get("StartTimeUtc") != before
        wait("codzienne zadanie skończone", done, 120)


def runs(e):
    return len([r for r in e.sent("/sync/runs") if r["path"].endswith("/sync/runs")])


def changes(e):
    sent = [json.loads(r["bodyText"]) for r in e.sent("/sync/changes")]
    return [i for c in sent for i in c["upserts"]], [i for c in sent for i in c["removedCopyIds"]]


def clear(e):
    e.portal("requests?clear")


def page(e, stage):
    out = sh("node", Path(__file__).with_name("sumy.mjs"), "http://127.0.0.1:8096", f"http://127.0.0.1:{e.port + 200}", e.dir, stage, timeout=120)
    print(out.rstrip()); check("SUMY OK" in out, "strona ustawień: " + stage)


def porownanie(e):
    e.start(); media(e); e.portal("set", ON); e.connect(); e.select("Filmy", "Seriale"); e.full_sync()
    copies = lambda: e.portal()["copies"]
    id_of = lambda title: next(k for k, v in copies().items() if v["title"] == title)
    check(len(copies()) == 7 and all(e.portal()["checks"].values()), "pierwsza lista ma sumę przy każdej pozycji")
    time.sleep(20); clear(e)

    daily(e)
    check(runs(e) == 0 and changes(e) == ([], []) and e.portal()["confirmed"] == 1, "zgodna lista: żadnej pozycji, portal ma potwierdzenie")
    print("  żądania:", [(r["method"], r["path"][14:], len(r["bodyText"])) for r in e.portal("requests")], flush=True)
    page(e, "zgodne")

    e.portal("set", {"checks": {id_of("Film 1"): None, id_of("Odcinek 2"): "zepsuta"}}); clear(e); daily(e)
    check(sorted(i["title"] for i in changes(e)[0]) == ["Film 1", "Odcinek 2"] and runs(e) == 0, "zła i pusta suma: wychodzą tylko te dwie pozycje")
    page(e, "roznice")

    # Sama data dodania nie wysyła nic od razu, a porównanie ją wyrównuje.
    clear(e); me = e.api("GET", "/Users/Me")["Id"]
    film = e.api("GET", "/Items", params={"recursive": "true", "includeItemTypes": "Movie", "searchTerm": "Film 2"})["Items"][0]["Id"]
    e.api("POST", f"/Items/{film}", e.api("GET", f"/Users/{me}/Items/{film}") | {"DateCreated": "2021-03-04T05:06:07.0000000Z"}); time.sleep(30)
    check(changes(e) == ([], []), "zmiana daty dodania nie wychodzi od razu")
    daily(e)
    check([(i["title"], i["addedAt"][:10]) for i in changes(e)[0]] == [("Film 2", "2021-03-04")], "zmiana daty dodania wychodzi przy porównaniu", changes(e))

    # Odłączony dysk.
    clear(e); confirmed = e.portal()["confirmed"]
    os.rename(e.media / "f", e.media / "dysk"); (e.media / "f").mkdir(); daily(e)
    check(changes(e) == ([], []) and len(copies()) == 7 and e.portal()["confirmed"] == confirmed, "pusty folder: nic nie znika i portal nie dostaje potwierdzenia")
    page(e, "niepelne")
    clear(e); e.portal("set", {"fullSync": str(uuid.uuid4())}); e.api("POST", "/Filmodex/Check")
    wait("prośba portalu przy pustym folderze kończy się jako niepełna", lambda: [json.loads(r["bodyText"]).get("partial") for r in e.sent("/complete")] == [True])
    time.sleep(20)
    check(runs(e) == 1 and len(copies()) == 7 and e.portal()["fullSync"], "jeden przebieg, nic nie znika, prośba dalej czeka")
    (e.media / "f").rmdir(); os.rename(e.media / "dysk", e.media / "f")
    wait("po powrocie folderu wychodzi pełna lista na prośbę portalu", lambda: runs(e) == 2 and not e.portal().get("fullSync"), 150)
    time.sleep(5); e.restart(); time.sleep(25)
    check(runs(e) == 2, "po restarcie prośba nie wykonuje się drugi raz")

    # Restart Jellyfina, gdy różnica jest już zapisana do wysłania, a portal nie odpowiada.
    clear(e); e.portal("set", {"checks": {id_of("Film 3"): None}, "fault": {"method": "POST", "pathContains": "/sync/changes", "action": "drop_after", "times": 50}})
    daily(e, finish=False); wait("wysyłanie różnicy zerwane", lambda: len(e.sent("/sync/changes")) >= 2)
    first = {r["bodyText"] for r in e.sent("/sync/changes")}
    sh("docker", "kill", e.jf); e.portal("set", {"clearFaults": 1}); clear(e); sh("docker", "start", e.jf); e.wait_up()
    wait("po restarcie wychodzi dokładnie ta sama treść", lambda: {r["bodyText"] for r in e.sent("/sync/changes")} == first and len(first) == 1)
    wait("porównanie kończy się samo", lambda: e.portal()["confirmed"] > confirmed and e.status()["LastCompare"], 150)
    check(all(e.portal()["checks"].values()) and runs(e) == 0, "wszystkie sumy są zgodne, bez pełnego przebiegu")

    clear(e); e.full_sync(); check(runs(e) == 1 and not e.sent("/sync/compare"), "przycisk wysyła całą listę mimo zgodnych sum")
    check(not [l for l in e.logs().split("\n") if "Filmodex" in l and "[ERR]" in l], "bez błędów pluginu w logu")


def aktualizacja_070(e):
    """0.7.0 → nowa wersja: najpierw ze starym portalem, potem z portalem, który porównuje."""
    e.start(); media(e); e.portal("set", ON | {"compare": False}); e.connect(); e.select("Filmy", "Seriale"); e.full_sync(); time.sleep(20)
    copies = e.portal()["copies"]; check(len(copies) == 7, "0.7.0 wysłało wszystko")
    sh("docker", "stop", "-t", 20, e.jf); e.install(); clear(e); sh("docker", "start", e.jf); e.wait_up()
    check(next(x for x in e.api("GET", "/Plugins") if x["Name"] == "Filmodex")["Version"] == VERSION, "działa nowa wersja")
    e.scan(); time.sleep(30)
    check(e.portal()["copies"] == copies and not e.sent("/sync/"), "po aktualizacji i skanie nic nie wychodzi")
    daily(e); check(runs(e) == 1 and not e.sent("/sync/compare") and '"check"' not in json.dumps([r["bodyText"] for r in e.portal("requests")]), "stary portal dostaje codziennie pełną listę, bez sum")
    check(e.portal()["copies"] == copies, "treść pozycji jest taka sama jak z 0.7.0")

    # Aktualizacja portalu po tym, jak plugin policzył już sumy, a potem stan prosto z 0.7.0.
    e.portal("set", {"compare": True}); clear(e); daily(e)
    check(len(changes(e)[0]) == 7 and runs(e) == 0, "portal zaczyna porównywać: każda pozycja wychodzi raz, bo portal nie ma sum")
    clear(e); daily(e); check(changes(e) == ([], []) and e.portal()["confirmed"] == 2, "następnego dnia zgodne")
    state = e.dir / "config/data/filmodex/stan.json"
    sh("docker", "stop", "-t", 20, e.jf); data = json.loads(state.read_text())
    for copy in data["copies"].values():
        copy.pop("check", None)
    data.pop("checkVersion"); state.write_text(json.dumps(data)); clear(e); sh("docker", "start", e.jf); e.wait_up(); time.sleep(25)
    check(not e.sent("/sync/"), "stan bez sum: po starcie nic nie wychodzi")
    daily(e); check(runs(e) == 1, "pierwsza noc: jeden pełny przebieg, jak co noc w 0.7.0")
    clear(e); daily(e); check(runs(e) == 0 and changes(e) == ([], []) and e.portal()["confirmed"] == 3, "druga noc: samo porównanie")


GROUPS = {"porownanie": (porownanie, 18136), "aktualizacja-070": (aktualizacja_070, 18137)}
