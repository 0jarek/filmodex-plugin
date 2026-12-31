"""Zatrzymanie zadania „Filmodex: pełna synchronizacja” w prawdziwym Jellyfinie: trzyma do następnego terminu albo ręcznego startu."""
import sys, time, uuid
from srodowisko import check, nfo, video, wait
from sumy import runs

sys.excepthook = sys.__excepthook__  # błąd ma być w terminalu, a nie w raporcie Ubuntu

QUIET = 25  # pętla pluginu robi krok co 5 sekund


def task(e):
    return next(t for t in e.api("GET", "/ScheduledTasks") if t["Key"] == "FilmodexFullSync")


def slow(e):
    e.portal("set", {"fault": {"method": "POST", "pathContains": "/batches", "action": "delay_ms", "value": 3000, "times": 1000}})


def stop(e, before, text):
    """Zatrzymuje zadanie w trakcie wysyłania i sprawdza, że nic nowego nie rusza."""
    wait(text + ": przebieg trwa", lambda: runs(e) == before + 1 and task(e)["State"] == "Running", step=0.1)
    e.api("DELETE", f"/ScheduledTasks/Running/{task(e)['Id']}")
    wait("zadanie zatrzymane", lambda: task(e)["State"] == "Idle", step=0.1)
    time.sleep(QUIET)
    check(runs(e) == before + 1 and task(e)["State"] == "Idle" and e.status()["Stopped"], "nic nie rusza samo", (runs(e), task(e)["State"]))


def zatrzymanie(e):
    for n in range(1, 4):
        video(e.media / f"f/Film {n} (2020)/Film {n} (2020).mkv"); nfo(e.media / f"f/Film {n} (2020)", f"Film {n}", 2020, n)
    titles = ["Film 1", "Film 2", "Film 3"]
    e.start(); e.library("Filmy", "f"); e.scan()
    e.portal("set", {"compare": True, "initialization": "importing"}); slow(e); e.connect(); e.select("Filmy")

    print("pierwszy import")
    stop(e, 0, "samoczynny start")
    check(e.status()["Import"]["Stage"] == "stopped", "strona ustawień wie o zatrzymaniu")
    for n in range(1, 5):
        e.api("POST", f"/ScheduledTasks/Running/{task(e)['Id']}"); stop(e, n, f"start ręczny {n}")
    e.restart(); e.login(); time.sleep(QUIET + 10)
    check(runs(e) == 5 and not e.sent("/complete") and e.status()["Stopped"], "po restarcie Jellyfina dalej nic nie rusza")

    print("następny termin")
    e.portal("set", {"clearFaults": 1})
    minute = (time.time() // 60 + 2) * 60
    e.api("POST", f"/ScheduledTasks/{task(e)['Id']}/Triggers", [{"Type": "DailyTrigger", "TimeOfDayTicks": int(minute % 86400) * 10_000_000}])
    wait("harmonogram Jellyfina kończy import", lambda: e.titles() == titles and len(e.sent("/complete")) == 1, 180)
    check(time.time() >= minute - 1 and runs(e) == 6, "dopiero o swojej porze, jednym przebiegiem")
    wait("pierwszy import skończony", lambda: not e.status().get("Import") and task(e)["State"] == "Idle"); check(not e.status()["Stopped"], "zatrzymanie zdjęte")

    print("po pierwszym imporcie")
    slow(e); e.api("POST", "/Filmodex/Sync"); stop(e, 6, "przycisk")
    e.portal("set", {"clearFaults": 1}); e.api("POST", "/Filmodex/Sync")
    wait("przycisk działa po zatrzymaniu", lambda: len(e.sent("/complete")) == 2 and task(e)["State"] == "Idle"); check(runs(e) == 8, "jednym przebiegiem")
    slow(e); e.api("POST", "/Filmodex/Sync"); stop(e, 8, "przycisk")
    e.portal("set", {"clearFaults": 1, "fullSync": str(uuid.uuid4())}); e.api("POST", "/Filmodex/Check")
    wait("prośba portalu działa po zatrzymaniu", lambda: len(e.sent("/complete")) == 3 and not e.portal().get("fullSync")); time.sleep(QUIET)
    check(runs(e) == 10 and e.titles() == titles, "jednym przebiegiem")
    check(not [l for l in e.logs().split("\n") if "Filmodex" in l and "[ERR]" in l and "Cancel" not in l], "bez błędów pluginu w logu")


GROUPS = {"zatrzymanie": (zatrzymanie, 18142)}
