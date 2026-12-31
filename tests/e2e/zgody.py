"""Zgody na http:// i na niesprawdzony certyfikat: portal w osobnym kontenerze, w zwykłej sieci Dockera."""
import json, os, subprocess, sys, urllib.request
from pathlib import Path

from srodowisko import FAKE, check, nfo, sh, video, wait

sys.excepthook = sys.__excepthook__  # błąd ma być w terminalu, a nie w raporcie Ubuntu


def zgody(e):
    name = "filmodex-e2e-zgody-portal"
    subprocess.run(["docker", "rm", "-f", name], capture_output=True)
    keys = e.dir / "certyfikat"
    keys.mkdir()
    video(e.media / "f/Film (2020)/Film (2020).mkv"); nfo(e.media / "f/Film (2020)", "Film", 2020, 1)
    # Adres kontenera jest znany dopiero po starcie, a certyfikat musi go zawierać, więc atrapa na niego czeka.
    sh("docker", "run", "-d", "--name", name, "--user", f"{os.getuid()}:{os.getgid()}", "-v", f"{FAKE}:/app:ro", "-v", f"{keys}:/cert:ro", "mcr.microsoft.com/dotnet/aspnet:10.0",
       "sh", "-c", "until [ -f /cert/portal.pfx ]; do sleep 0.1; done; exec dotnet /app/Filmodex.Atrapa.dll http://0.0.0.0:9099 /cert/portal.pfx")
    try:
        ip = sh("docker", "inspect", "-f", "{{.NetworkSettings.Networks.bridge.IPAddress}}", name).strip()
        sh("openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "2", "-subj", "/CN=portal", "-addext", f"subjectAltName=IP:{ip}", "-keyout", keys / "klucz.pem", "-out", keys / "portal.crt")
        sh("openssl", "pkcs12", "-export", "-passout", "pass:", "-inkey", keys / "klucz.pem", "-in", keys / "portal.crt", "-out", keys / "nowy.pfx")
        (keys / "nowy.pfx").rename(keys / "portal.pfx")
        ask = lambda action: json.loads(urllib.request.urlopen(f"http://{ip}:9099/_test/{action}", timeout=10).read())
        wait("portal w osobnym kontenerze", lambda: ask("requests") == [])
        e.start(); e.library("Filmy", "f"); e.scan()
        http, https = f"http://{ip}:9099", f"https://{ip}:9443"
        print(sh("node", Path(__file__).with_name("zgody.mjs"), "http://127.0.0.1:8096", f"http://127.0.0.1:{e.port + 200}", http, https, e.dir, timeout=240).rstrip())
        check(len([r for r in ask("requests") if r["path"].endswith("/register")]) == 1, "jedna rejestracja mimo dwóch zmian adresu")
        check(e.status()["SkipCertificate"] and e.status()["SecretExposed"], "zgoda na certyfikat działa, sekret czeka na wymianę")

        print("restart: jeden wpis w logu")
        line = "The portal certificate is not checked, with the administrator's consent"
        before = e.logs().count(line)
        e.restart(); wait("plugin po restarcie", lambda: e.status()["State"] == "active")
        check(e.logs().count(line) == before + 1, "ostrzeżenie w logu raz na start")

        print("certyfikat dodany do zaufanych w kontenerze Jellyfina")
        (e.dir / "config/zaufane").mkdir()
        (e.dir / "config/zaufane/portal.crt").write_bytes((keys / "portal.crt").read_bytes())
        sh("docker", "rm", "-f", e.jf); e.run_jellyfin(env=["SSL_CERT_DIR=/etc/ssl/certs:/config/zaufane"])
        view = e.api("POST", "/Filmodex/Address", {"PortalUrl": https, "AllowHttp": False, "SkipCertificate": False})
        check(view["State"] == "active" and not view.get("ConnectionError") and not view["SkipCertificate"] and view["SecretExposed"], "ważny certyfikat działa bez zgody i bez rejestracji")
        secret = ask("state")["secret"]
        check(not e.api("POST", "/Filmodex/RotateSecret")["SecretExposed"] and ask("state")["secret"] != secret, "po wymianie sekretu ostrzeżenie znika")
        logs = e.logs()
        check(secret not in logs and ask("state")["secret"] not in logs, "sekretu nie ma w logu")
    finally:
        subprocess.run(["docker", "rm", "-f", name], capture_output=True)
