"""Wszystkie testy jednym poleceniem: python3 tests/uruchom.py. Kod wyjścia 1 oznacza błąd.

Można podać nazwy wybranych grup: jednostkowe pelny awarie duch edycje seriale aktualizacja aktualizacja-020 aktualizacja-030 aktualizacja-040 aktualizacja-050 aktualizacja-060 aktualizacja-070 porownanie nazwy strona zgody historia konta kopia zatrzymanie import import-niepelny ulubione ulubione-wyscig.
Grupa historia-duzo (5500 pozycji, kilka minut) działa tylko na życzenie.
Grupa portal działa tylko na życzenie: stawia obok własną kopię prawdziwego portalu z gotowych obrazów i usuwa ją na końcu. Folder portalu podaje zmienna FILMODEX_PORTAL_DIR. Inny tag obrazów niż latest podaje zmienna FILMODEX_TAG.
Grupy aktualizacja-* potrzebują starych wydań w artifacts/. Bez nich są pomijane."""
import subprocess, sys, time
from pathlib import Path

sys.excepthook = sys.__excepthook__  # błąd ma być w terminalu, a nie w raporcie Ubuntu

ROOT = Path(__file__).resolve().parents[1]
GROUPS = ["pelny", "awarie", "duch", "edycje", "seriale", "aktualizacja", "aktualizacja-020", "aktualizacja-030", "aktualizacja-040", "aktualizacja-050", "aktualizacja-060", "aktualizacja-070", "aktualizacja-092", "aktualizacja-0100", "katalog", "porownanie", "nazwy", "strona", "zgody", "historia", "konta", "kopia", "zatrzymanie", "import", "import-niepelny", "ulubione", "ulubione-wyscig"]

OLD = {"aktualizacja": "0.1.2", "portal": "0.6.0"} | {g: "0." + ".".join(g[-2:]) for g in GROUPS if g.startswith("aktualizacja-")} | {"aktualizacja-0100": "0.10.0"}


def run(*args):
    if subprocess.run(args, cwd=ROOT).returncode:
        sys.exit("BŁĄD: " + " ".join(args))


start = time.time()
run("dotnet", "build", "src/Jellyfin.Plugin.Filmodex", "-c", "Release", "-o", ".dev/wydanie", "--nologo", "-v", "q")
run("dotnet", "build", "tests/Filmodex.Atrapa", "-c", "Release", "-o", ".dev/atrapa", "--nologo", "-v", "q")
(ROOT / ".dev/e2e").mkdir(parents=True, exist_ok=True)
jobs = {"jednostkowe": ["dotnet", "test", "tests/Jellyfin.Plugin.Filmodex.Tests", "--nologo", "-v", "q"]}
jobs |= {g: [sys.executable, "-u", "tests/e2e/testy.py", g] for g in GROUPS + [g for g in ("historia-duzo", "portal") if g in sys.argv]}
jobs = {k: v for k, v in jobs.items() if not sys.argv[1:] or k in sys.argv[1:]}
if {"katalog", "aktualizacja-092", "aktualizacja-0100"} & jobs.keys():
    run(sys.executable, "tools/release.py", "--check")
for name, version in OLD.items():
    if name in jobs and not (ROOT / f"artifacts/filmodex-{version}.zip").exists():
        print(f"POMINIĘTE {name}: brak artifacts/filmodex-{version}.zip")
        del jobs[name]
running = {}
for name, command in jobs.items():
    log = open(ROOT / f".dev/e2e/{name}.log", "w")
    running[name] = subprocess.Popen(command, cwd=ROOT, stdout=log, stderr=subprocess.STDOUT)
failed = []
while running:
    for name, process in list(running.items()):
        if process.poll() is None:
            continue
        del running[name]
        lines = (ROOT / f".dev/e2e/{name}.log").read_text().strip().splitlines()
        print(f"{'OK  ' if process.returncode == 0 else 'BŁĄD'} {name} ({time.time() - start:.0f} s): {lines[-1] if lines else ''}", flush=True)
        if process.returncode:
            failed.append(name)
    time.sleep(0.5)
print("Logi: .dev/e2e/<nazwa>.log")
sys.exit("NIE PRZESZŁY: " + ", ".join(failed) if failed else 0)
