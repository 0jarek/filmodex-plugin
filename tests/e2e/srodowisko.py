"""Czysty Jellyfin 12.4 z zainstalowanym pluginem i atrapą portalu. Dane tylko w plugin/.dev/e2e/<grupa>/."""
import json, os, re, shutil, subprocess, time, urllib.error, urllib.parse, urllib.request
from pathlib import Path
import sys

sys.excepthook = sys.__excepthook__  # błąd ma być w terminalu, a nie w raporcie Ubuntu

ROOT = Path(__file__).resolve().parents[2]
DEV = ROOT / ".dev"
BUILD = DEV / "wydanie"
FAKE = DEV / "atrapa"
VERSION = re.search(r"<AssemblyVersion>(.+?)<", (ROOT / "src/Jellyfin.Plugin.Filmodex/Jellyfin.Plugin.Filmodex.csproj").read_text())[1]
PLUGIN_ID = "0c1de8a4-6f3b-4d5e-9b7a-2f64c08e51d7"
PORTAL = "http://127.0.0.1:9099"  # adres atrapy widziany z kontenera Jellyfina
AUTH = 'MediaBrowser Client="filmodex-e2e", Device="test", DeviceId="filmodex-e2e", Version="1"'


def sh(*args, **kw):
    r = subprocess.run([str(a) for a in args], capture_output=True, text=True, **kw)
    if r.returncode:
        raise RuntimeError(f"{args[:4]}: {r.stdout[-3000:]}{r.stderr[-4000:]}")
    return r.stdout


def check(condition, text, details=""):
    if not condition:
        raise AssertionError(f"{text} {details}")
    print("  ok:", text, flush=True)


def wait(what, probe, limit=70, step=0.5, seen=None):
    """Czeka, aż probe() zwróci coś prawdziwego. Inaczej test się nie udaje i pokazuje wynik seen()."""
    end, last = time.time() + limit, None
    while time.time() < end:
        try:
            last = probe()
            if last:
                print("  ok:", what, flush=True)
                return last
        except (OSError, ValueError, KeyError):
            pass
        time.sleep(step)
    raise AssertionError(f"nie doczekano: {what} (ostatnio: {str(last)[:300]}{", w portalu: " + str(seen())[:600] if seen else ""})")


def video(path, w=320, h=180, title="x"):
    path.parent.mkdir(parents=True, exist_ok=True)
    sh("ffmpeg", "-y", "-v", "error", "-threads", 1, "-f", "lavfi", "-i", f"color=c=blue:s={w}x{h}:r=5:d=1", "-f", "lavfi", "-t", 1, "-i", "anullsrc=r=48000:cl=stereo",
       "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", "-metadata:s:a:0", "language=pol", "-metadata:s:a:0", f"title={title}", "-metadata", f"title={title}", path)


def nfo(folder, title, year=2020, tmdb=None, extra="", name="movie.nfo", tag="movie"):
    ids = f'<uniqueid type="tmdb">{tmdb}</uniqueid>' if tmdb else ""
    path = folder / name
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(f'<?xml version="1.0" encoding="utf-8"?>\n<{tag}><title>{title}</title><year>{year}</year>{ids}{extra}</{tag}>\n', encoding="utf-8")
    # Jellyfin pomija NFO młodsze niż minuta od ostatniego zapisu filmu, stąd data z przyszłości.
    os.utime(path, (time.time() + 600,) * 2)


class Env:
    def __init__(self, group, port, browser=False, keep=False, tz="", old=""):
        """keep: zostaw dane poprzedniej próby. tz: strefa czasowa Jellyfina. old: wersja z artifacts/ zamiast świeżo zbudowanej."""
        self.group, self.port, self.token, self.tz, self.prefix = group, port, None, tz, ""
        self.dir = DEV / "e2e" / group
        self.media = self.dir / "media"
        self.jf, self.fake, self.browser = (f"filmodex-e2e-{group}-{x}" for x in ("jellyfin", "atrapa", "przegladarka"))
        self.stop()
        self.with_browser = browser
        if keep:
            return
        if self.dir.exists():
            subprocess.run(["chmod", "-R", "u+rwX", self.dir], capture_output=True)
            shutil.rmtree(self.dir)
        for d in ("config", "cache", "media"):
            (self.dir / d).mkdir(parents=True)
        self.install(old)

    def install(self, old=""):
        """Wkłada plugin do Jellyfina przed testem: jeden folder na wersję, stary znika."""
        plugins = self.dir / "config/plugins"
        for folder in plugins.glob("Filmodex_*"):
            shutil.rmtree(folder)
        target = plugins / f"Filmodex_{old + '.0' if old else VERSION}"
        target.mkdir(parents=True)
        if old:
            sh("unzip", "-q", ROOT / f"artifacts/filmodex-{old}.zip", "-d", target)
        else:
            shutil.copy(BUILD / "Jellyfin.Plugin.Filmodex.dll", target)

    def run_containers(self):
        user = f"{os.getuid()}:{os.getgid()}"
        # Atrapa trzyma wspólną sieć, więc Jellyfin widzi ją jako localhost także po swoim restarcie.
        ports = ["-p", f"127.0.0.1:{self.port}:8096", "-p", f"127.0.0.1:{self.port + 100}:9099"] + (["-p", f"127.0.0.1:{self.port + 200}:9222"] if self.with_browser else [])
        sh("docker", "run", "-d", "--name", self.fake, "--user", user, *ports, "-v", f"{FAKE}:/app:ro", "mcr.microsoft.com/dotnet/aspnet:10.0", "dotnet", "/app/Filmodex.Atrapa.dll", "http://0.0.0.0:9099")
        self.run_jellyfin(wait=False)
        if self.with_browser:
            sh("docker", "run", "-d", "--name", self.browser, "--network", f"container:{self.fake}", "chromedp/headless-shell:latest")
        self.wait_up()

    def run_jellyfin(self, wait=True, env=()):
        sh("docker", "run", "-d", "--name", self.jf, "--user", f"{os.getuid()}:{os.getgid()}", "-e", f"TZ={self.tz}", *(x for e in env for x in ("-e", e)), "--network", f"container:{self.fake}", "-v", f"{self.dir/'config'}:/config",
           "-v", f"{self.dir/'cache'}:/cache", "-v", f"{self.media}:/media", "jellyfin/jellyfin:12.4")
        if wait:
            self.wait_up()

    def start(self):
        self.run_containers()
        self.wizard()

    def wizard(self):
        self.api("POST", "/Startup/Configuration", {"ServerName": "test", "UICulture": "pl", "MetadataCountryCode": "PL", "PreferredMetadataLanguage": "pl"})
        self.api("GET", "/Startup/User")
        self.api("POST", "/Startup/User", {"Name": "admin", "Password": "admin-test"})
        self.api("POST", "/Startup/Complete")
        self.login()

    def login(self):
        self.token = self.api("POST", "/Users/AuthenticateByName", {"Username": "admin", "Pw": "admin-test"})["AccessToken"]

    def stop(self):
        subprocess.run(["docker", "rm", "-f", self.browser, self.jf, self.fake], capture_output=True)

    def wait_up(self):
        wait("Jellyfin działa", lambda: self.api("GET", "/health", raw=True) == "Healthy" and self.api("GET", "/System/Info/Public"), 90)

    def restart(self):
        sh("docker", "restart", "-t", 20, self.jf)
        self.wait_up()

    def request(self, base, method, path, body=None, params=None, token=None, raw=False):
        if params:
            path += "?" + urllib.parse.urlencode(params, doseq=True)
        req = urllib.request.Request(base + path, method=method, data=None if body is None else json.dumps(body).encode())
        req.add_header("Authorization", AUTH + (f', Token="{token}"' if token else ""))
        if body is not None:
            req.add_header("Content-Type", "application/json")
        with urllib.request.urlopen(req, timeout=60) as r:
            data = r.read()
        return data.decode() if raw else json.loads(data) if data else None

    def api(self, method, path, body=None, params=None, raw=False, token=None):
        return self.request(f"http://127.0.0.1:{self.port}{self.prefix}", method, path, body, params, token or self.token, raw)

    def code(self, method, path, body=None, token=None):
        """Sam kod HTTP; token="" oznacza niezalogowanego."""
        try:
            self.request(f"http://127.0.0.1:{self.port}{self.prefix}", method, path, body, None, self.token if token is None else token, True)
            return 200
        except urllib.error.HTTPError as e:
            return e.code

    # ---------- atrapa ----------
    def portal(self, action="state", body=None):
        return self.request(f"http://127.0.0.1:{self.port + 100}", "POST" if body else "GET", "/_test/" + action, body)

    def items(self):
        return list(self.portal()["copies"].values())

    def titles(self):
        return sorted(i["title"] for i in self.items())

    def sent(self, part):
        return [r for r in self.portal("requests") if part in r["path"]]

    # ---------- Jellyfin ----------
    def library(self, name, folder, lang="pl", online=False, kind="movies"):
        fetch = ["TheMovieDb"] if online else []
        options = {"PreferredMetadataLanguage": lang, "MetadataCountryCode": "US" if lang == "en" else "PL", "EnableRealtimeMonitor": False, "PathInfos": [{"Path": "/media/" + folder}],
                   "TypeOptions": [{"Type": t, "MetadataFetchers": fetch, "MetadataFetcherOrder": fetch, "ImageFetchers": [], "ImageFetcherOrder": []} for t in ("Movie", "Series", "Season", "Episode")]}
        self.api("POST", "/Library/VirtualFolders", {"LibraryOptions": options}, {"name": name, "refreshLibrary": "false"} | ({"collectionType": kind} if kind else {}))

    def scan(self, limit=150):
        # Świeży Jellyfin sam zaczyna skan po starcie. Prośba złożona w jego trakcie nic by nie dała.
        find = lambda: next(t for t in self.api("GET", "/ScheduledTasks") if t["Key"] == "RefreshLibrary")
        end = time.time() + limit
        while (task := find())["State"] != "Idle" and time.time() < end:
            time.sleep(0.5)
        before = (task.get("LastExecutionResult") or {}).get("StartTimeUtc")
        self.api("POST", f"/ScheduledTasks/Running/{task['Id']}")
        def done():
            t = self.api("GET", f"/ScheduledTasks/{task['Id']}")
            return t["State"] == "Idle" and (t.get("LastExecutionResult") or {}).get("StartTimeUtc") != before
        wait("skan biblioteki", done, limit)

    def status(self):
        # Jellyfin pomija w JSON puste pola.
        return {"ConnectionError": None, "SyncError": None} | self.api("GET", "/Filmodex/Status")

    def connect(self, code="KOD-1"):
        return self.api("POST", "/Filmodex/Connect", {"PortalUrl": PORTAL, "Code": code, "Name": "Serwer testowy"})

    def select(self, *names):
        # Zajęty plugin zwraca po 2 s poprzednią listę, stąd ponawianie.
        found = lambda: [l["Id"] for l in self.api("POST", "/Filmodex/Refresh")["Libraries"] if l["Name"] in names]
        ids = wait(f"plugin widzi biblioteki: {', '.join(names)}", lambda: len(ids := found()) == len(names) and ids, 30)
        return self.api("POST", "/Filmodex/Libraries", {"Selected": ids})

    def full_sync(self):
        before = len(self.sent("/sync/runs"))
        self.api("POST", "/Filmodex/Sync")
        wait("pełna synchronizacja", lambda: len(self.sent("/sync/runs")) > before and not self.status()["Running"])

    def logs(self):
        return "".join(p.read_text(encoding="utf-8") for p in sorted((self.dir / "config/log").glob("log_*.log")))
