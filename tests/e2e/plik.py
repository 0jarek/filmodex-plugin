"""Dane o pliku (technical.file) i aktualizacja z 0.6.0, z atrapą oraz z własną kopią prawdziwego portalu."""
import base64, json, os, shutil, subprocess, threading, time, urllib.request
from pathlib import Path
from srodowisko import DEV, ROOT, VERSION, check, nfo, sh, video, wait
from sumy import daily
import sys

sys.excepthook = sys.__excepthook__  # błąd ma być w terminalu, a nie w raporcie Ubuntu

PORTAL_DIR = Path(os.environ.get("FILMODEX_PORTAL_DIR", ROOT.parent / "portal")).resolve()


def long(path, seconds):
    path.parent.mkdir(parents=True, exist_ok=True)
    sh("ffmpeg", "-y", "-v", "error", "-threads", 1, "-f", "lavfi", "-i", f"testsrc2=s=640x360:r=24000/1001:d={seconds}", "-f", "lavfi", "-t", seconds, "-i", "sine=r=48000", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", path)


def real(path):
    """Prawda o pliku według ffprobe i dysku, bez udziału Jellyfina."""
    data = json.loads(sh("ffprobe", "-v", "error", "-show_format", "-of", "json", path))["format"]
    return path.stat().st_size, round(float(data["duration"])), int(data["bit_rate"])


def sent_files(e):
    return {(i["type"], i["technical"]["file"]["sizeBytes"]): i["technical"]["file"] for i in e.items() if i.get("technical")}


def replace(source, target):
    shutil.copy(source, target.with_suffix(".tmp")); os.replace(target.with_suffix(".tmp"), target)


def media(e):
    main, side, episode = e.media / "f/Film (2020)/Film (2020) - 1080p.mkv", e.media / "f/Film (2020)/Film (2020) - 720p.mkv", e.media / "s/Serial/Season 01/Serial S01E01.mkv"
    long(main, 20); long(side, 12); long(episode, 16)
    nfo(e.media / "f/Film (2020)", "Film", 2020, 603, "<runtime>111</runtime>"); nfo(e.media / "s/Serial", "Serial", 2020, 5, name="tvshow.nfo", tag="tvshow")
    for folder in ("f/Film (2020)", "s/Serial"):
        sh("ffmpeg", "-y", "-v", "error", "-f", "lavfi", "-i", "color=c=red:s=400x600", "-frames:v", 1, e.media / folder / "poster.jpg")
    return main, side, episode


def aktualizacja_060(e):
    """0.6.0 → 0.7.0 bez dodatkowej fali, a potem podmiana, uszkodzenie i kopiowanie pliku."""
    main, side, episode = files = media(e)
    e.start(); e.library("Filmy", "f"); e.library("Seriale", "s", kind="tvshows"); e.scan()
    e.portal("set", {"itemTypes": ["movie", "series", "episode"]}); e.connect(); e.select("Filmy", "Seriale"); e.full_sync()
    wait("okładki z 0.6.0", lambda: len(e.portal()["covers"]) >= 1); time.sleep(5)
    check(not any("file" in (i.get("technical") or {}) for i in e.items()), "0.6.0 nie wysyła danych o pliku")
    copies = e.portal()["copies"]
    sh("docker", "stop", "-t", 20, e.jf); e.install(); e.portal("requests?clear"); sh("docker", "start", e.jf); e.wait_up()
    check(next(x for x in e.api("GET", "/Plugins") if x["Name"] == "Filmodex")["Version"] == VERSION, "działa nowa wersja")
    e.scan(); time.sleep(30)
    check(e.portal()["copies"] == copies and not e.sent("/sync/"), "po aktualizacji i skanie nic nie wychodzi")
    e.full_sync(); time.sleep(3)
    check(not e.sent("/covers/"), "pełna synchronizacja nie wysyła okładek od nowa")
    got = {(f["sizeBytes"], f["durationSeconds"], f["bitrate"]) for f in sent_files(e).values()}
    check(got == {real(f) for f in files}, f"rozmiar, czas i przepływność każdej wersji i odcinka jak w pliku, mimo 111 minut w NFO: {got}")
    check(all((f["container"], f["frameRate"], f["bitDepth"], f["hasVideo"]) == ("mkv", 23.976, 8, True) and 0 < f["videoBitrate"] < f["bitrate"] for f in sent_files(e).values()), "pozostałe pola")

    def changes(action):
        before = len(e.sent("/sync/changes")); action(); e.scan(); time.sleep(25)
        return [i["technical"]["file"] for r in e.sent("/sync/changes")[before:] for i in json.loads(r["bodyText"])["upserts"] if i["type"] != "series"]
    long(e.dir / "nowy.mkv", 30)
    new = changes(lambda: (replace(e.dir / "nowy.mkv", main), replace(e.dir / "nowy.mkv", episode)))
    check([(f["sizeBytes"], f["durationSeconds"]) for f in new] == [real(main)[:2]] * 2, "podmieniony film i odcinek wychodzą raz, z nowymi danymi", new)
    broken = changes(lambda: main.write_bytes(os.urandom(150_000)))
    check(broken == [dict.fromkeys(new[0]) | {"sizeBytes": 150_000}], "uszkodzony plik: tylko rozmiar, bez czasu poprzedniego pliku", broken)
    os.symlink("/media/f/Film (2020)/Film (2020) - 720p.mkv", e.media / "f/Film (2020)/Film (2020) - link.mkv")
    linked = changes(lambda: None)
    check([f["sizeBytes"] for f in linked] == [side.stat().st_size], "dowiązanie ma rozmiar prawdziwego pliku", linked)

    # Kopiowanie trwa ponad minutę, a Jellyfin skanuje w tym czasie trzy razy.
    long(e.dir / "duzy.mkv", 60); data, target, busy = (e.dir / "duzy.mkv").read_bytes(), e.media / "f/Kopiowany (2021)/Kopiowany (2021).mkv", threading.Event()
    target.parent.mkdir()

    def copy():
        with open(target, "wb") as f:
            for n in range(200):
                f.write(data[len(data) * n // 200: len(data) * (n + 1) // 200]); f.flush()
                if n == 20:
                    busy.set()
                time.sleep(0.5)
    thread = threading.Thread(target=copy); thread.start(); busy.wait()
    early = [changes(lambda: None) for _ in range(3)]
    check(thread.is_alive() and sum(map(len, early)) == 1 and early[0][0]["sizeBytes"] is None, "w trakcie kopiowania jedna wysyłka, bez danych o pliku", early)
    thread.join(); done = changes(lambda: None)
    check([(f["sizeBytes"], f["durationSeconds"]) for f in done] == [real(target)[:2]], "po skopiowaniu jedna wysyłka z pełnymi danymi", done)
    check(changes(lambda: None) == [], "kolejny skan niczego nie wysyła")


def porownanie_z_portalem(e, sql, call, compose, instance, full):
    """Sumy kontrolne i pełna lista na żądanie. Co naprawdę wyszło, mówi rewizja kopii w bazie portalu."""
    rows = lambda: {r[0]: r[1:] for r in json.loads(sql("SELECT json_agg(json_build_array(copy_id, type, source_title, item_check, revision) ORDER BY copy_id) FROM availability.copies WHERE removed_at IS NULL"))}
    one = lambda kind: next(k for k, v in rows().items() if v[0] == kind)
    moved = lambda old: {k for k, v in rows().items() if k not in old or v[3] != old[k][3]}
    count = lambda table, where="true": int(sql(f"SELECT count(*) FROM availability.{table} WHERE {where}"))
    counts = lambda: (count("sync_runs"), count("sync_jobs", "kind = 'changes'"))
    dates = lambda: sql("SELECT compared_at, last_sync_at FROM availability.instances")
    server = lambda: next(i for i in call("GET", "/api/admin/instances")[0] if i.get("instanceId", i.get("id")) == instance)
    request = lambda: call("GET", f"/api/admin/instances/{instance}/libraries")[0]["fullSync"]
    result = lambda: e.status()["LastCompare"]["Result"]

    daily(e); old, sent, was = rows(), counts(), dates()
    check(len(old) == 4 and all(v[2] for v in old.values()), "portal ma sumę przy każdej pozycji", old)
    daily(e)
    check(not moved(old) and counts() == sent and dates() != was and result() == "same", "zgodna lista: nic nie wychodzi, a portal ma nowe potwierdzenie", e.status()["LastCompare"])

    for text, value in (("pusta suma", "NULL"), ("zła suma", "repeat('0', 32)")):
        target, old, sent = one("episode"), rows(), counts()
        sql(f"UPDATE availability.copies SET item_check = {value} WHERE copy_id = '{target}'"); daily(e)
        check(moved(old) == {target} and counts() == (sent[0], sent[1] + 1) and rows()[target][2] == old[target][2] and result() == "sent", f"{text}: wychodzi tylko ta pozycja", (old, rows(), counts()))

    # Treść psuje się w kolejce portalu, więc pomija ją prawdziwy worker.
    series, old, sent = one("series"), rows(), counts()
    compose("stop", "worker")
    nfo(e.media / "s/Serial", "Serial po zmianie", 2020, 5, name="tvshow.nfo", tag="tvshow"); e.scan()
    job = wait("zmiana czeka w kolejce portalu", lambda: sql("SELECT job_id FROM availability.sync_jobs WHERE kind = 'changes' AND status = 'queued'"), 120)
    body = json.loads(base64.b64decode(sql(f"SELECT encode(body, 'base64') FROM availability.sync_jobs WHERE job_id = '{job}'")))
    check([(i["copyId"], i["title"]) for i in body["upserts"]] == [(series, "Serial po zmianie")], "w zmianie jest tylko ten serial", body)
    body["upserts"][0]["title"] = None; text = base64.b64encode(json.dumps(body).encode()).decode()
    sql(f"UPDATE availability.sync_jobs SET body = decode('{text}', 'base64') WHERE job_id = '{job}'"); compose("start", "worker")
    skipped = wait("portal przetworzył zmianę", lambda: sql(f"SELECT result FROM availability.sync_jobs WHERE job_id = '{job}' AND status = 'done'"), 90)
    check("missing_title" in skipped and rows()[series][1:3] == ["Serial", None], "portal pominął serial: ma stary tytuł i pustą sumę", (skipped, rows()[series]))
    daily(e)
    check(moved(old) == {series} and rows()[series][1] == "Serial po zmianie" and rows()[series][2] and counts() == (sent[0], sent[1] + 2) and result() == "sent", "następne porównanie wysyła pominięty serial jeszcze raz", (rows(), counts()))

    # Odłączony dysk.
    old, sent, was = rows(), counts(), dates()
    os.rename(e.media / "f", e.media / "dysk"); (e.media / "f").mkdir(); daily(e)
    check(rows() == old and counts() == sent and dates() == was and server()["partialAt"] and result() == "partial", "pusty folder: nic nie wychodzi i nie znika, portal wie, że lista jest niepełna", (rows(), server()))
    call("POST", f"/api/admin/instances/{instance}/full-sync", {}); e.api("POST", "/Filmodex/Check")
    wait("prośba portalu kończy się jako niepełna", lambda: request()["state"] == "partial", 180)
    check(set(rows()) == set(old) and dates() == was, "nic nie znika, portal nie ma potwierdzenia")

    # Psujemy dane, a sumy zostawiamy: tego porównanie nie zobaczy, a pełna lista ma to naprawić.
    spoil = lambda: sql("UPDATE availability.copies SET source_title = 'Zepsuty' WHERE type <> 'episode'")
    names = lambda: sorted((v[0], v[1]) for v in rows().values() if v[0] != "episode")
    good = names(); spoil(); (e.media / "f").rmdir(); os.rename(e.media / "dysk", e.media / "f")
    done = wait("po powrocie folderu pełna lista na prośbę portalu", lambda: (r := request())["state"] == "done" and r, 300)
    check(done["received"] == 4 and done["removed"] == 0 and moved(old) == set(old) and names() == good and not server()["partialAt"], "cała lista zapisana od nowa, ostrzeżenie znika", (done, rows()))

    old, sent = rows(), counts(); spoil(); daily(e)
    check(not moved(old) and counts() == sent, "zgodne sumy: porównanie nie wysyła listy")
    full()
    check(moved(old) == set(old) and names() == good and counts()[0] == sent[0] + 1, "przycisk w pluginie wysyła całą listę mimo zgodnych sum", rows())
    check(not [l for l in e.logs().split("\n") if "Filmodex" in l and "[ERR]" in l], "bez błędów pluginu w logu")


def prawdziwy_portal(e):
    """0.6.0 → nowa wersja z prawdziwym portalem, a potem porównanie sumami. Osobny projekt, sekrety, sieci i baza."""
    secrets, login, password = e.dir / "sekrety", "proba@example.org", "proba-haslo-pluginu"
    env = os.environ | {"COMPOSE_PROJECT_NAME": "filmodex-plugin-portal", "COMPOSE_PROFILES": "", "FILMODEX_SECRETS_DIR": str(secrets), "FILMODEX_PORT": "18334", "FILMODEX_FRONT_PREFIX": "172.30.87", "FILMODEX_EDGE_PREFIX": "172.30.93",
                        "FILMODEX_TAG": os.environ.get("FILMODEX_TAG", "latest"), "FILMODEX_PUBLIC_URL": "", "FILMODEX_TEST_ADMIN": "1", "FILMODEX_BACKUP_DIR": str(e.dir / "kopie"), "FILMODEX_API_OFFLINE": "true"}
    compose = lambda *a: sh("docker", "compose", "-f", PORTAL_DIR / "compose.yaml", "--env-file", "/dev/null", *a, env=env)
    bridge = "filmodex-e2e-portal-most"
    headers = {}

    def call(method, path, body=None):
        request = urllib.request.Request("http://127.0.0.1:18334" + path, None if body is None else json.dumps(body).encode(), {"Content-Type": "application/json", **headers}, method=method)
        with urllib.request.urlopen(request, timeout=30) as r:
            data = r.read()
            return (json.loads(data) if data else None), r.headers
    sql = lambda q: compose("exec", "-T", "db", "psql", "-U", "postgres", "-d", "filmodex", "-tAc", q).strip()
    media(e); (e.dir / "kopie").mkdir()
    try:
        sh("sh", PORTAL_DIR / "scripts/init-secrets.sh", env=env); (secrets / "test_admin").write_text(f"{login}\n{password}\n")
        compose("up", "-d", "--no-build", "--pull", "never", "--wait", "--wait-timeout", "120")
        e.start(); sh("docker", "network", "connect", "filmodex-plugin-portal_front", e.fake)
        conf = e.dir / "most.conf"; conf.write_text("server { listen 127.0.0.1:8090; client_max_body_size 6m; location / { proxy_pass http://172.30.87.250:8080; proxy_set_header Host $http_host; } }")
        sh("docker", "run", "-d", "--name", bridge, "--network", f"container:{e.fake}", "-v", f"{conf}:/etc/nginx/conf.d/default.conf:ro", "nginxinc/nginx-unprivileged:stable-alpine")
        e.library("Filmy", "f"); e.library("Seriale", "s", kind="tvshows"); e.scan()
        session, reply = call("POST", "/api/session", {"email": login, "password": password})
        headers.update({"Cookie": reply["Set-Cookie"].split(";")[0], "X-CSRF-Token": session["csrfToken"]})
        code = call("POST", "/api/admin/registration-codes", {"instanceId": None})[0]["code"]
        view = e.api("POST", "/Filmodex/Connect", {"PortalUrl": "http://localhost:8090", "Code": code, "Name": "Próba pluginu"})
        call("POST", f"/api/admin/instances/{view['InstanceId']}/status", {"status": "active"})
        me = next(u for u in call("GET", f"/api/admin/instances/{view['InstanceId']}/users")[0] if u["email"] == login)
        call("PUT", f"/api/admin/instances/{view['InstanceId']}/users/{me['userId']}")
        e.api("POST", "/Filmodex/Check"); e.select("Filmy", "Seriale")

        def full():
            before = e.status().get("LastFullSync"); time.sleep(1.5); e.api("POST", "/Filmodex/Sync")
            wait("portal przyjął pełną synchronizację", lambda: (s := e.status()).get("LastFullSync") not in (None, before) and not s["Running"] and s, 120)
        tables = [t for t in sql("SELECT table_schema || '.' || table_name FROM information_schema.columns WHERE column_name = 'copy_id' ORDER BY 1").split("\n") if "copies" in t]
        print("  tabele kopii:", tables, flush=True)
        state = lambda: {t: sql(f"SELECT count(*) FROM {t}") for t in tables}
        full(); before, view = state(), e.status(); print("  0.6.0:", before, {k: view.get(k) for k in ("CopyCount", "SkippedCount", "SyncError")}, flush=True)
        sh("docker", "stop", "-t", 20, e.jf); e.install(); sh("docker", "start", e.jf); e.wait_up()
        check(next(x for x in e.api("GET", "/Plugins") if x["Name"] == "Filmodex")["Version"] == VERSION, "działa nowa wersja")
        full(); after, view = state(), e.status()
        check(after == before and not view.get("SyncError") and not view.get("SkippedCount"), f"prawdziwy portal przyjął wszystkie pozycje z nowym polem: {after}", view)
        check(call("GET", "/api/movies?lang=pl&available=true")[0]["total"] == 1, "film jest dalej w katalogu portalu")
        if sql("SELECT count(*) FROM information_schema.columns WHERE table_schema = 'availability' AND column_name = 'item_check'") == "0":
            print("  portal sprzed porównania sumami, dalszych kroków nie ma", flush=True)
            return
        porownanie_z_portalem(e, sql, call, compose, view["InstanceId"], full)
    finally:
        subprocess.run(["docker", "rm", "-f", bridge, e.fake, e.jf], capture_output=True)
        compose("down", "-v", "--timeout", "5")


GROUPS = {"aktualizacja-060": (aktualizacja_060, 18134), "portal": (prawdziwy_portal, 18135)}
