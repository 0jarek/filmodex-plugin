# Filmodex plugin for Jellyfin

*Wersja polska: [README.pl.md](README.pl.md)*

Shows the movies and series from your Jellyfin server in your own **Filmodex portal**: a private website where several people can browse what is available on one or more Jellyfin servers.

> **Beta (0.10.1).** Back up Jellyfin before you install the plugin, and start with one small library.

The plugin does nothing without a portal. You run the portal yourself: [how to install it](https://github.com/0jarek/filmodex-portal#installation).

## What it does

- Sends the list of movies and series from the libraries you select, with covers, resolution, audio and subtitle languages.
- Sends changes, usually within a minute, and compares the whole list with the portal once a day.
- Keeps movies in the portal when a disk is disconnected or a folder cannot be read.
- Optionally links a Jellyfin account with a portal account. The portal then also shows watch history and favorites.

The plugin does not change your files, libraries, accounts or Jellyfin settings. The only exception is the favorites of a linked person, which the portal can add and remove. If the portal fails, Jellyfin keeps working.

## Requirements

- Jellyfin **12.4**
- a running Filmodex portal that Jellyfin can reach, preferably over `https://`
- a one-time code from the main portal administrator

## Installation

1. In Jellyfin open **Dashboard → Plugins → Manage Repositories** and click **New Repository**.
2. In **Repository Name** type `Filmodex`. In **Repository URL** paste the address below and click **Add**.

```
https://raw.githubusercontent.com/0jarek/filmodex-plugin/main/manifest.json
```

3. Go back to **Dashboard → Plugins**, select **Available**, open **Filmodex** and click **Install**.
4. Open **Dashboard** and click **Restart**.
5. Open **Dashboard → Plugins → Filmodex → Settings**, enter the portal address and the code, and select libraries.

[The installation guide](docs/INSTALLATION.md) has all the details.

## Data and privacy

The plugin sends data only to the portal whose address you enter.

| When | What is sent |
|---|---|
| Always | The server name you enter, the Jellyfin and plugin versions, the names of the selected libraries, and for each item: titles, year, IMDb, TMDB and TVDB numbers, file data (size, length, codecs, languages), the date added and the cover |
| When the portal asks | Description, genres, countries, cast, directors, running time, age rating, score |
| Only for linked accounts | Watched and started movies and episodes, and favorites |
| Never | File paths, Jellyfin user names, passwords, API keys, IP addresses, devices, data from libraries you did not select |

If a movie or series has no metadata, its title may be the name of the file or folder. [The full list](docs/OPERATION.md#what-data-is-sent) is in the operation guide.

## Updating

Jellyfin downloads new versions by itself. They work after the next restart. The connection and your settings are kept. [How to update at once](docs/INSTALLATION.md#updating).

What changed: [CHANGELOG.md](CHANGELOG.md).

## Uninstalling

Click **Disconnect from portal** in the plugin settings, then **Uninstall** in **Dashboard → Plugins → Filmodex**, and restart Jellyfin.

## Documentation

| Document | What is in it |
|---|---|
| [Installation](docs/INSTALLATION.md) | Installation, connection, updating, uninstalling |
| [Operation](docs/OPERATION.md) | Settings, backup, common problems, the data that is sent |
| [How it works](docs/HOW-IT-WORKS.md) | What the plugin does and when, with diagrams |
| [Linking an account](docs/LINKING.md) | For the people who use the portal |
| [Development](docs/DEVELOPMENT.md) | Building, tests, releases |

## Building

You need the .NET 10 SDK and Python 3:

```bash
python3 tools/release.py --check
dotnet build src/Jellyfin.Plugin.Filmodex -c Release -o .dev/release
```

The first command checks that your source gives exactly the released file. More in [DEVELOPMENT.md](docs/DEVELOPMENT.md).

## License

[AGPL-3.0](LICENSE)
