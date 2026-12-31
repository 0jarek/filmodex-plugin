"""Pomiar na 500 serialach i 25 000 odcinków: python3 tests/e2e/duzo.py przygotuj|mierz [wersja z artifacts/]|porownaj wersja|sumy wersja|sprzataj.

Plugin i mock portalu muszą być zbudowane: robi to tests/uruchom.py.
„przygotuj” trwa ok. 40 minut (pierwszy skan Jellyfina) i zostawia dane w .dev/e2e/duzo.
„mierz” wymienia plugin na świeżo zbudowany (.dev/wydanie) i mierzy synchronizację. Można powtarzać.
„sumy” mierzy codzienne zadanie: starą wersję z całą listą i nową z porównaniem sum, bez zmian i z 10 różnicami."""
import json, os, shutil, sys, threading, time
from srodowisko import Env, nfo, sh, video, wait

sys.excepthook = sys.__excepthook__  # błąd ma być w terminalu, a nie w raporcie Ubuntu

SERIES, SEASONS, EPISODES = 500, 2, 25
results = {}
OLD = sys.argv[2] if len(sys.argv) > 2 else ""


def note(name, **data):
    results[name] = data
    print(name, json.dumps(data, ensure_ascii=False), flush=True)


def rss(e):
    text = sh("docker", "exec", e.jf, "cat", "/proc/1/status")
    return round(int(text.split("VmRSS:")[1].split()[0]) / 1024)


def measured(e, name, start, done, limit=900):
    """Czas od start() do done(), procesor i najwyższa pamięć procesu Jellyfina."""
    cpu = lambda: sum(int(x) for x in sh("docker", "exec", e.jf, "cat", "/proc/1/stat").rsplit(")", 1)[1].split()[11:13]) / os.sysconf("SC_CLK_TCK")
    before, peak, stop, c0 = rss(e), [0], threading.Event(), cpu()

    def watch():
        while not stop.wait(0.3):
            peak[0] = max(peak[0], rss(e))
    thread = threading.Thread(target=watch); thread.start()
    t = time.time()
    try:
        start()
        end = t + limit
        while not done():
            if time.time() > end:
                raise AssertionError("nie doczekano: " + name)
            time.sleep(0.1)
        elapsed = time.time() - t
    finally:
        stop.set(); thread.join()
    note(name, sekundy=round(elapsed, 1), procesor_s=round(cpu() - c0, 1), pamiec_przed_MB=before, pamiec_szczyt_MB=max(peak[0], before))


def limit(e):
    sh("docker", "update", "--cpus", "4", "--memory", "3g", "--memory-swap", "3g", e.jf)


def przygotuj():
    e = Env("duzo", 18138)
    sample, image = e.dir / "wzor.mkv", e.dir / "wzor.jpg"
    video(sample, 1920, 1080)
    sh("ffmpeg", "-y", "-v", "error", "-f", "lavfi", "-i", "color=c=red:s=600x900", "-frames:v", 1, image)
    people = "".join(f"<actor><name>Aktor {i}</name><role>Rola {i}</role></actor>" for i in range(15))
    for i in range(SERIES):
        folder = e.media / f"seriale/Masowy {i:03} (2020)"
        nfo(folder, f"Masowy {i:03}", 2020, 900000 + i, f"<status>Ended</status><genre>Dramat</genre><plot>{'Opis serialu testowego. ' * 25}</plot>{people}", "tvshow.nfo", "tvshow")
        # Każdy serial ma inną okładkę, jak w prawdziwej bibliotece.
        (folder / "poster.jpg").write_bytes(image.read_bytes() + i.to_bytes(4, "big"))
        for s in range(1, SEASONS + 1):
            for n in range(1, EPISODES + 1):
                name = f"Season {s:02}/Masowy {i:03} S{s:02}E{n:02}"
                nfo(folder, f"Tytuł odcinka {s}-{n}", 2020, 10_000_000 + i * 1000 + s * 100 + n, f"<season>{s}</season><episode>{n}</episode><aired>2020-0{s}-{n:02}</aired>", name + ".nfo", "episodedetails")
                os.link(sample, folder / (name + ".mkv"))
    video(e.media / "filmy/Film (2020)/Film (2020).mkv"); nfo(e.media / "filmy/Film (2020)", "Film", 2020, 1)
    e.start(); limit(e)
    e.library("Filmy", "filmy"); e.library("Seriale", "seriale", kind="tvshows")
    t = time.time(); e.scan(3600); note("pierwszy_skan_Jellyfina", sekundy=round(time.time() - t))
    e.stop()


def mierz():
    e = Env("duzo", 18138, keep=True)
    shutil.rmtree(e.dir / "config/data/filmodex", ignore_errors=True)
    e.install(OLD); e.run_containers(); limit(e); e.login()
    e.portal("set", {"fields": ["descriptions", "genres", "people", "runtime"], "itemTypes": ["movie", "series", "episode"]})
    e.connect()
    note("po starcie", pamiec_MB=rss(e))
    t = time.time(); view = e.api("POST", "/Filmodex/Refresh"); note("otwarcie strony ustawień", sekundy=round(time.time() - t, 2), liczby=[l["Stats"] for l in view["Libraries"]])
    total = SERIES * SEASONS * EPISODES
    idle = lambda: not e.status()["Running"]
    measured(e, "pierwsza synchronizacja", lambda: e.select("Filmy", "Seriale"), lambda: len(e.sent("/complete")) == 1 and idle() and e.status()["CopyCount"] == total + 1)
    batches = e.sent("/batches")
    sizes = [len(b["bodyText"].encode()) for b in batches]
    note("dane", partie=len(batches), najwieksza_partia_KB=round(max(sizes) / 1024), najwiecej_pozycji=max(len(json.loads(b["bodyText"])["items"]) for b in batches), MB=round(sum(len(b["bodyText"].encode()) for b in batches) / 1e6, 1), pozycje=len(e.items()), czekajace_na_serial=e.portal()["waitingForSeries"])
    wait("okładki", lambda: len(e.portal()["covers"]) == SERIES, 300)
    note("plik stanu", MB=round((e.dir / "config/data/filmodex/stan.json").stat().st_size / 1e6, 1))
    time.sleep(20)
    measured(e, "codzienna pełna synchronizacja", lambda: e.api("POST", "/Filmodex/Sync"), lambda: len(e.sent("/complete")) == 2 and idle())
    time.sleep(20)
    me = e.api("GET", "/Users/Me")["Id"]
    series = e.api("GET", "/Items", params={"recursive": "true", "includeItemTypes": "Series", "limit": 1})["Items"][0]["Id"]
    episode = e.api("GET", "/Items", params={"recursive": "true", "includeItemTypes": "Episode", "parentId": series, "limit": 1})["Items"][0]["Id"]
    before = len(e.sent("/sync/changes"))

    name = f"Zmieniony ręcznie {time.time():.0f}"

    def edit():
        dto = e.api("GET", f"/Users/{me}/Items/{episode}")
        e.api("POST", f"/Items/{episode}", dto | {"Name": name})
    # Z tego 15 s to celowe czekanie na koniec serii zmian.
    measured(e, "zmiana jednego odcinka (w tym 15 s celowego czekania)", edit, lambda: any(name in r["bodyText"] for r in e.sent("/sync/changes")[before:]))
    note("zmiana jednego odcinka: wysłane pozycje", upserts=sum(len(json.loads(r["bodyText"])["upserts"]) for r in e.sent("/sync/changes")[before:]))
    time.sleep(10); before = len(e.sent("/sync/changes"))
    t = time.time(); e.scan(1200); scan = time.time() - t
    # Porównanie po skanie widać po procesorze: porównujemy z 60 sekundami spokoju.
    measured(e, "60 s po skanie bez zmian, z porównaniem całości", lambda: None, lambda t0=time.time(): time.time() - t0 > 60)
    measured(e, "60 s spokoju", lambda: None, lambda t0=time.time(): time.time() - t0 > 60)
    note("skan bez zmian", sekundy=round(scan), nowe_zmiany_do_portalu=len(e.sent("/sync/changes")) - before)
    e.restart()
    measured(e, "60 s po restarcie, z porównaniem całości", lambda: None, lambda t0=time.time(): time.time() - t0 > 60)
    (e.dir / f"wyniki-{OLD or 'nowa'}.json").write_text(json.dumps(results, ensure_ascii=False, indent=1))
    e.stop()


def porownaj():
    """Codzienna pełna synchronizacja starej i nowej wersji na przemian, żeby inny ruch na maszynie nie zafałszował wyniku."""
    e = Env("duzo", 18138, keep=True)
    shutil.rmtree(e.dir / "config/data/filmodex", ignore_errors=True)
    for n, version in enumerate([OLD, "", OLD, "", OLD, ""]):
        e.stop(); e.install(version); e.run_containers(); limit(e); e.login()
        e.portal("set", {"fields": ["descriptions", "genres", "people", "runtime"], "itemTypes": ["movie", "series", "episode"]})
        shutil.rmtree(e.dir / "config/data/filmodex", ignore_errors=True); e.restart(); e.login()
        e.connect(); e.select("Filmy", "Seriale")
        wait("pierwsza synchronizacja", lambda: len(e.sent("/complete")) == 1 and not e.status()["Running"], 300)
        time.sleep(15)
        for k in (2, 3):
            measured(e, f"{version or 'nowa'}, próba {n // 2 + 1}.{k - 1}", lambda: e.api("POST", "/Filmodex/Sync"), lambda: len(e.sent("/complete")) == k and not e.status()["Running"])
            time.sleep(5)
    e.stop()


def sumy():
    e = Env("duzo", 18138, keep=True)
    key = lambda: next(t for t in e.api("GET", "/ScheduledTasks") if t["Key"] == "FilmodexFullSync")

    def daily(name):
        e.portal("requests?clear"); before = (key().get("LastExecutionResult") or {}).get("StartTimeUtc")
        done = lambda: (t := key())["State"] == "Idle" and (t.get("LastExecutionResult") or {}).get("StartTimeUtc") != before
        measured(e, name, lambda: e.api("POST", f"/ScheduledTasks/Running/{key()['Id']}"), done)
        sent = e.portal("requests")
        size = lambda part: sum(len(r["bodyText"].encode()) for r in sent if part in r["path"])
        rows = sum(len(json.loads(r["bodyText"])["groups"]) for r in sent if r["path"].endswith("/items")) * (SERIES * SEASONS * EPISODES + SERIES + 1) / 256
        note(name + ": ruch", zadania=len(sent), wyslane_bajty=size(""), w_tym_pozycje=size("/batches") + size("/sync/changes"), pozycje=sum(len(json.loads(r["bodyText"]).get("items") or json.loads(r["bodyText"]).get("upserts") or []) for r in sent if "/batches" in r["path"] or "/sync/changes" in r["path"]),
             odebrane_wiersze_ok=round(rows))
        time.sleep(15)

    for version in (OLD, ""):
        e.stop(); shutil.rmtree(e.dir / "config/data/filmodex", ignore_errors=True)
        e.install(version); e.run_containers(); limit(e); e.login()
        e.portal("set", {"fields": ["descriptions", "genres", "people", "runtime"], "itemTypes": ["movie", "series", "episode"], "compare": True})
        e.connect(); e.select("Filmy", "Seriale")
        wait("pierwsza synchronizacja", lambda: len(e.sent("/complete")) == 1 and not e.status()["Running"], 300)
        wait("okładki", lambda: len(e.portal()["covers"]) == SERIES, 300)
        time.sleep(20); label = version or "nowa"
        note(label + ": plik stanu", MB=round((e.dir / "config/data/filmodex/stan.json").stat().st_size / 1e6, 1))
        if version:
            daily(f"{label}: codzienna pełna synchronizacja 1"); daily(f"{label}: codzienna pełna synchronizacja 2")
            continue
        for n in (1, 2):
            daily(f"{label}: bez zmian {n}")
        for n in (1, 2):
            ids = [k for k, v in e.portal()["copies"].items() if v["type"] == "episode"][n * 1000:n * 1000 + 10]
            e.portal("set", {"checks": dict.fromkeys(ids)}); daily(f"{label}: 10 różnic {n}")
        # Jedna siódma odcinków przychodzi co noc, a po aktualizacji pluginu raz wszystkie.
        state = e.dir / "config/data/filmodex/stan.json"
        sh("docker", "stop", "-t", 20, e.jf); state.write_text(json.dumps(json.loads(state.read_text()) | {"checkVersion": "0.0.1"})); sh("docker", "start", e.jf); e.wait_up(); time.sleep(40)
        daily(f"{label}: bez zmian, pierwsza noc po aktualizacji pluginu")
        check_all = e.status()["LastCompare"]; note("ostatni wynik", **check_all)
    (e.dir / "wyniki-sumy.json").write_text(json.dumps(results, ensure_ascii=False, indent=1))
    e.stop()


def sprzataj():
    Env("duzo", 18138, keep=True)
    shutil.rmtree(Env("duzo", 18138, keep=True).dir)


{"przygotuj": przygotuj, "mierz": mierz, "porownaj": porownaj, "sumy": sumy, "sprzataj": sprzataj}[sys.argv[1]]()
