"""Instalacja i aktualizacja z repozytorium wtyczek Jellyfina: ten sam manifest.json, podmieniony jest tylko adres ZIP-a."""
import hashlib, json, re, shutil, subprocess, sys, tempfile
from pathlib import Path
from konta import pages
from srodowisko import PLUGIN_ID, ROOT, VERSION, check, nfo, sh, video, wait

sys.excepthook = sys.__excepthook__  # błąd ma być w terminalu, a nie w raporcie Ubuntu

REPO = "http://127.0.0.1:9200/manifest.json"
PROJECT = "src/Jellyfin.Plugin.Filmodex"


class Repository:
    """Serwer plików w sieci kontenera Jellyfina."""

    def __init__(self, e):
        self.e, self.dir, self.name = e, e.dir / "repozytorium", f"filmodex-e2e-{e.group}-repozytorium"
        self.dir.mkdir(); self.close()
        self.manifest = json.loads((ROOT / "manifest.json").read_text())

    def publish(self, entry, data):
        """Dopisuje wersję na początku i zostawia wszystko inne tak, jak w prawdziwym pliku."""
        name = entry["sourceUrl"].split("/")[-1]
        (self.dir / name).write_bytes(data)
        versions = [v for v in self.manifest[0]["versions"] if v["version"] != entry["version"]]
        self.manifest[0]["versions"] = [entry | {"sourceUrl": f"http://127.0.0.1:9200/{name}"}] + versions
        (self.dir / "manifest.json").write_text(json.dumps(self.manifest))

    def open(self):
        sh("docker", "run", "-d", "--name", self.name, "--network", f"container:{self.e.fake}", "-v", f"{self.dir}:/repo:ro", "python:3.13-alpine", "python3", "-m", "http.server", "9200", "--bind", "127.0.0.1", "--directory", "/repo")

    def close(self):
        subprocess.run(["docker", "rm", "-f", self.name], capture_output=True)


def released():
    """Wpis i plik z ostatniego wydania. Suma z manifestu musi pasować do ZIP-a."""
    entry = json.loads((ROOT / "manifest.json").read_text())[0]["versions"][0]
    data = (ROOT / "artifacts" / entry["sourceUrl"].split("/")[-1]).read_bytes()
    check(entry["version"] == VERSION and hashlib.md5(data).hexdigest() == entry["checksum"], "manifest.json opisuje zbudowany ZIP")
    return entry, data


def following(entry):
    """Ten sam kod z wyższym numerem, tylko do próby aktualizacji."""
    first, second, third = VERSION.split(".")[:3]
    version = f"{first}.{second}.{int(third) + 1}"
    with tempfile.TemporaryDirectory() as folder:
        shutil.copytree(ROOT / PROJECT, Path(folder) / "src", ignore=shutil.ignore_patterns("bin", "obj"))
        sh("dotnet", "build", Path(folder) / "src", "-c", "Release", "-o", Path(folder) / "out", "--nologo", f"-p:Version={version}", f"-p:AssemblyVersion={version}.0")
        archive = Path(shutil.make_archive(str(Path(folder) / "nowa"), "zip", Path(folder) / "out", "Jellyfin.Plugin.Filmodex.dll"))
        data = archive.read_bytes()
    return entry | {"version": version + ".0", "checksum": hashlib.md5(data).hexdigest(), "sourceUrl": f"https://example.com/filmodex-{version}.zip"}, data


def installed(e):
    return sorted((p["Version"], p["Status"]) for p in e.api("GET", "/Plugins") if p["Id"].replace("-", "") == PLUGIN_ID.replace("-", ""))


def library(e):
    for n in (1, 2):
        video(e.media / f"f/Film {n} (2020)/Film {n} (2020).mkv"); nfo(e.media / f"f/Film {n} (2020)", f"Film {n}", 2020, n)
    e.library("Filmy", "f"); e.scan()


def update_task(e):
    """Zadanie Jellyfina, które samo instaluje nowsze wersje."""
    find = lambda: next(t for t in e.api("GET", "/ScheduledTasks") if t["Key"] == "PluginUpdates")
    before = (find().get("LastExecutionResult") or {}).get("StartTimeUtc")
    print("  terminy zadania aktualizacji:", [(t["Type"], t.get("IntervalTicks")) for t in find()["Triggers"]], flush=True)
    e.api("POST", f"/ScheduledTasks/Running/{find()['Id']}")
    wait("zadanie aktualizacji wtyczek skończone", lambda: find()["State"] == "Idle" and (find().get("LastExecutionResult") or {}).get("StartTimeUtc") != before)


def same(e, before):
    wait("plugin po starcie ma kontakt z portalem", lambda: e.status()["State"] == "active")
    view = e.status()
    check(view["Connected"] and view["State"] == "active" and (e.titles(), e.portal()["secret"], len(e.sent("/register"))) == before and [l["Selected"] for l in view["Libraries"]] == [True], "połączenie, sekret i wybór bibliotek zostają", view)


def katalog(e):
    """Nowy użytkownik: repozytorium i instalacja na stronie Jellyfina, potem aktualizacja do następnej wersji."""
    shutil.rmtree(e.dir / "config/plugins"); entry, data = released()
    repo = Repository(e); repo.publish(entry, data)
    try:
        e.start(); repo.open(); library(e)
        check(installed(e) == [], "na początku nie ma pluginu")
        check(pages(e, "katalog.mjs", "http://127.0.0.1:8096", REPO, "en"), "repozytorium i instalacja na stronie Jellyfina")
        wait("plugin pobrany", lambda: installed(e) != []); print("  przed restartem:", installed(e))
        e.restart(); e.login(); check(installed(e) == [(VERSION, "Active")], "po restarcie plugin działa", installed(e))
        package = next(p for p in e.api("GET", "/Packages") if p["name"] == "Filmodex")
        check(package["guid"].replace("-", "") == PLUGIN_ID.replace("-", "") and package["versions"][0]["version"] == VERSION, "katalog pokazuje plugin", package)
        e.connect(); e.select("Filmy"); wait("filmy w portalu", lambda: e.titles() == ["Film 1", "Film 2"] and not e.status()["Running"])
        before = (e.titles(), e.portal()["secret"], 1); check(len(e.sent("/register")) == 1, "jedno połączenie")

        print("aktualizacja do następnej wersji")
        newer, archive = following(entry); repo.publish(newer, archive); update_task(e)
        e.restart(); e.login(); check((newer["version"], "Active") in installed(e) and len([p for p in installed(e) if p[1] == "Active"]) == 1, "działa tylko nowa wersja", installed(e)); same(e, before)
        print("  foldery:", sorted(p.name for p in (e.dir / "config/plugins").glob("Filmodex*")))
        e.full_sync(); check(e.titles() == before[0], "synchronizacja działa po aktualizacji")
    finally:
        repo.close()


def aktualizacja_092(e):
    """0.9.2 spoza katalogu → wydanie z repozytorium. 0.10 jest nowsze niż 0.9, choć jako tekst byłoby starsze."""
    entry, data = released(); repo = Repository(e); repo.publish(entry, data)
    try:
        e.start(); repo.open(); library(e); check(installed(e) == [("0.9.2.0", "Active")], "startuje 0.9.2 spoza katalogu")
        e.connect(); e.select("Filmy"); wait("filmy w portalu", lambda: e.titles() == ["Film 1", "Film 2"] and not e.status()["Running"])
        before = (e.titles(), e.portal()["secret"], len(e.sent("/register")))
        check(pages(e, "katalog.mjs", "http://127.0.0.1:8096", REPO, "pl", VERSION), "repozytorium i aktualizacja na stronie Jellyfina")
        e.restart(); e.login(); check([p for p in installed(e) if p[1] == "Active"] == [(VERSION, "Active")], "działa tylko nowa wersja", installed(e)); same(e, before)
        print("  foldery:", sorted(p.name for p in (e.dir / "config/plugins").glob("Filmodex*")), installed(e))
        e.full_sync(); check(e.titles() == before[0] and e.sent("/status")[-1]["headers"]["X-Plugin-Version"] == VERSION[:-2], "synchronizacja działa po aktualizacji")

        # Pluginu spoza katalogu Jellyfin sam nie aktualizuje. Zainstalowany z repozytorium już tak.
        newer, archive = following(entry); repo.publish(newer, archive); update_task(e)
        e.restart(); e.login(); check([p[0] for p in installed(e) if p[1] == "Active"] == [newer["version"]], "następna wersja instaluje się sama", installed(e)); same(e, before)
    finally:
        repo.close()


def names(e):
    """To, co administrator widzi w Jellyfinie: opis pluginu oraz nazwa, opis i kategoria zadania."""
    task = next(t for t in e.api("GET", "/ScheduledTasks") if t["Key"] == "FilmodexFullSync")
    plugin = next(p for p in e.api("GET", "/Plugins") if p["Name"] == "Filmodex" and p["Status"] == "Active")
    return task, (task["Name"], task["Description"].split()[0], task["Category"], plugin["Description"].split()[0])


def language(e, culture):
    e.api("POST", "/System/Configuration", e.api("GET", "/System/Configuration") | {"UICulture": culture})


def aktualizacja_0100(e):
    """0.10.0 z repozytorium → nowe wydanie: harmonogram zostaje, a nazwy i dziennik zależą od języka."""
    shutil.rmtree(e.dir / "config/plugins"); entry, data = released(); repo = Repository(e)
    old = next(v for v in repo.manifest[0]["versions"] if v["version"] == "0.10.0.0"); archive = (ROOT / "artifacts/filmodex-0.10.0.zip").read_bytes()
    check(hashlib.md5(archive).hexdigest() == old["checksum"], "wpis 0.10.0 w manifeście pasuje do wydanego pliku")
    repo.manifest[0]["versions"] = []; repo.publish(old, archive)
    try:
        e.start(); repo.open(); library(e); e.api("POST", "/Repositories", [{"Name": "Filmodex", "Url": REPO, "Enabled": True}])
        e.api("POST", "/Packages/Installed/Filmodex"); wait("0.10.0 pobrane", lambda: installed(e) != []); e.restart(); e.login()
        check(installed(e) == [("0.10.0.0", "Active")], "działa 0.10.0", installed(e))
        e.connect(); e.select("Filmy"); wait("filmy w portalu", lambda: e.titles() == ["Film 1", "Film 2"] and not e.status()["Running"])
        before = (e.titles(), e.portal()["secret"], len(e.sent("/register")))
        task = names(e)[0]; times = [{"Type": "DailyTrigger", "TimeOfDayTicks": 95_400_000_000}, {"Type": "IntervalTrigger", "IntervalTicks": 432_000_000_000}]
        e.api("POST", f"/ScheduledTasks/{task['Id']}/Triggers", times); schedule = names(e)[0]["Triggers"]
        check(len(schedule) == 2, "administrator ustawił własny harmonogram", schedule)

        repo.publish(entry, data); update_task(e); e.restart(); e.login()
        check([p for p in installed(e) if p[1] == "Active"] == [(VERSION, "Active")], "działa nowa wersja", installed(e)); same(e, before)
        polish, english = ("Filmodex: pełna synchronizacja", "Porównuje", "Filmodex", "Wysyła"), ("Filmodex: full sync", "Compares", "Filmodex", "Sends")
        check(names(e)[1] == polish, "serwer po polsku", names(e)[1])
        for culture in ("en-US", "de", ""):
            language(e, culture); check(names(e)[1] == english, f"język serwera {culture or 'pusty'}: po angielsku, od razu", names(e)[1])
        language(e, "en-US"); e.restart(); e.login(); now, shown = names(e)
        check(shown == english and (now["Id"], now["Triggers"]) == (task["Id"], schedule), "po restarcie po angielsku, to samo zadanie i ten sam harmonogram", (shown, now))
        wait("kontakt z portalem", lambda: e.status()["State"] == "active")
        runs = len(e.sent("/sync/runs")); e.api("POST", f"/ScheduledTasks/Running/{now['Id']}")
        wait("zadanie pod nową nazwą wykonuje synchronizację", lambda: len(e.sent("/sync/runs")) > runs and names(e)[0]["State"] == "Idle")
        language(e, "pl"); check(names(e)[1] == polish, "powrót do polskiego", names(e)[1])

        lines = e.logs().splitlines(); start = next(i for i, l in enumerate(lines) if "Loaded plugin" in l and "Filmodex" in l and VERSION in l)
        own = [l for l in lines[start:] if "Jellyfin.Plugin.Filmodex" in l and "PluginManager" not in l]
        check(own and not [l for l in own if re.search("[ąćęłńóśźż]", l, re.I)], "wpisy pluginu w dzienniku po angielsku", own)
        print("\n".join("  " + l[:170] for l in own[:6]))
    finally:
        repo.close()


GROUPS = {"aktualizacja-0100": (aktualizacja_0100, 18145), "katalog": (katalog, 18143), "aktualizacja-092": (aktualizacja_092, 18144)}
