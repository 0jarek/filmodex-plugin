# Development

*Wersja polska: [pl/DEVELOPMENT.md](pl/DEVELOPMENT.md)*

Code comments, test names and test output are in Polish. The plugin writes to the Jellyfin log in English.

## Building

You need the .NET 10 SDK. In the main folder:

```bash
dotnet build src/Jellyfin.Plugin.Filmodex -c Release -o .dev/release
```

The result is one file: `.dev/release/Jellyfin.Plugin.Filmodex.dll`.

## Releasing

1. Change `Version` and `AssemblyVersion` in `src/Jellyfin.Plugin.Filmodex/Jellyfin.Plugin.Filmodex.csproj`.
2. Add a section to `CHANGELOG.md`, for example `## 0.10.0-beta`. Jellyfin shows its text next to the version.
3. Build the ZIP and update `manifest.json`:

```bash
python3 tools/release.py
```

4. Correct the version in both README files.
5. Publish `artifacts/filmodex-<version>.zip` in a GitHub release. The script prints the tag. **Do this before you push `manifest.json`**, because Jellyfin downloads the file from the address in it.

Do not pack the file again: Jellyfin compares its MD5 with the one in `manifest.json`. The same source and the same SDK give the same ZIP, in any folder. This command checks it and changes nothing:

```bash
python3 tools/release.py --check
```

Versions 0.10.0 and 0.10.1 were built with SDK 10.0.116. Another SDK may give a different file.

## Tests

You also need Docker, Python 3, Node.js 22, ffmpeg and Internet access, because one group checks TMDB. One command runs everything:

```bash
python3 tests/uruchom.py
```

It takes about ten minutes. Exit code 1 means an error, and the details are in `.dev/e2e/<group>.log`. Groups run in parallel, each with its own Jellyfin and its own mock of the portal. You can run selected groups:

```bash
python3 tests/uruchom.py jednostkowe strona
```

| Group | What it checks |
|---|---|
| `jednostkowe` | Unit tests: signature, field mapping, queue, portal errors, covers |
| `pelny` | Installation, registration, sync, a cover over 5 MiB, privacy, uninstalling |
| `katalog` | Adding the repository and installing on Jellyfin's page, then an automatic update. Needs the ZIP from `tools/release.py`. |
| `awarie` | A disconnected and an unreadable disk, a library that is empty on purpose, the portal coming back after failed attempts |
| `duch` | A Jellyfin error after a file is deleted, a restart while sending, an unavailable portal |
| `edycje` | Editing the description, genre, cast and cover in Jellyfin, and sending again when the portal asks |
| `seriale` | Series and episode data, changes, deleting, unreadable folders, privacy of titles |
| `porownanie` | Comparing checksums: a match, differences, a disconnected disk, an interruption, a request for the full list, the settings page |
| `zatrzymanie` | Stopping the task in Jellyfin: no new run, also after a restart, then the next scheduled time, the button and a portal request |
| `import` | The first import: what waits, changes and a restart during it, messages on the page |
| `import-niepelny` | The first import with a disconnected disk: the end of the import, the warning, the disk coming back |
| `nazwy` | Movies recognised by file name, with TMDB and without |
| `strona` | The settings page in a browser, in Polish and English |
| `zgody` | Consents for `http://` and an unknown certificate, withdrawing them, changing the address, the log. Needs `openssl`. |
| `historia` | Playback, marking by hand, versions, missing files, a portal failure, a deleted account, privacy |
| `konta` | The linking page on a computer and a phone, Quick Connect, refusals, links in the settings |
| `kopia` | Restoring Jellyfin from a backup, linking again, a new Jellyfin with the old plugin folder, a subpath behind a reverse proxy |
| `ulubione` | Favorites both ways, conflicts, no access, a missing file, the time Jellyfin takes to stop |
| `ulubione-wyscig` | 400 changes of favorites exactly while the playback position is being saved |
| `aktualizacja`, `aktualizacja-020` … `aktualizacja-092` | Updating from versions older than the first public release. A group is skipped when `artifacts/` does not have the old ZIP. |
| `aktualizacja-0100` | Updating from 0.10.0 from the catalog: the schedule is kept, and names follow the server language. Needs `artifacts/filmodex-0.10.0.zip` from the releases page. |
| `historia-duzo` | Fetching 5500 items for the first time. Only when named. |
| `portal` | The plugin with a real portal in a separate copy with its own database. Only when named. Needs the ZIP of version 0.6.0, the portal's Docker images and the `FILMODEX_PORTAL_DIR` variable with the folder of the portal's source. |

The tests use containers named `filmodex-e2e-*` and ports 18110–18145, 18210–18245 and 18310–18345, only locally. The containers are removed after the test. Test data is in `.dev/`, outside Git.

## Large library

Measured on a test Jellyfin (4 cores, 3 GB of memory) with 500 series and 25,000 episodes. The portal was replaced with a mock. A real portal takes longer to process the data.

| Daily task | Data sent | Requests | Time | Highest Jellyfin memory |
|---|---|---|---|---|
| The whole list, without comparing | 20.4 MB | 265 | 70–106 s | 393–409 MB |
| Nothing changed | 269 bytes | 5 | 16–17 s | 407–422 MB |
| 10 differences | 8.7 KB, about 120 KB received | 9 | 16–17 s | 409–417 MB |
| The first night after a plugin update | 269 bytes | 5 | 59 s | 432 MB |

Most of the comparison time is reading from Jellyfin: the list, all series and one seventh of the episodes. On the first night after an update the plugin reads all episodes. The computer was also busy with other work and each case was run twice, so the times are approximate. The amount of received data was estimated from the number of rows.

To repeat the measurement, use the commands below. The second one takes about 40 minutes, because this is how long Jellyfin scans the library:

```bash
python3 tests/uruchom.py jednostkowe
python3 tests/e2e/duzo.py przygotuj
python3 tests/e2e/duzo.py mierz
python3 tests/e2e/duzo.py sprzataj
```

## Code layout

- `src/Jellyfin.Plugin.Filmodex/`: the plugin. `Portal` is the connection and signatures, `Storage` the state files, `Catalog` reading from Jellyfin, `Sync` synchronization, `Links` linked accounts, history and favorites, `Web` the settings and linking pages.
- `tests/Filmodex.Atrapa/`: a mock of the portal.
- `tests/Jellyfin.Plugin.Filmodex.Tests/`: unit tests. `tests/e2e/`: tests with a real Jellyfin.
- `tools/release.py`: builds a release.
- `manifest.json`: the plugin repository that Jellyfin reads.
