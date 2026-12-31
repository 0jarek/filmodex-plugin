# Installing the Filmodex plugin

*Wersja polska: [pl/INSTALLATION.md](pl/INSTALLATION.md)*

You do everything in the browser, in Jellyfin and in the portal. This was tested with Jellyfin **12.4**.

You need:

- an administrator account in Jellyfin,
- a running [Filmodex portal](https://github.com/0jarek/filmodex-portal),
- the portal address and a one-time code from the main portal administrator. The code works for 24 hours. [This portal guide](https://github.com/0jarek/filmodex-portal/blob/main/docs/ADMINISTRATOR.md#connecting-a-jellyfin-server) describes how to create it.

This is a beta. Make a backup in **Dashboard → Backups** before you start.

## 1. Add the repository

1. In Jellyfin open **Dashboard → Plugins** and click **Manage Repositories**.
2. Click **New Repository**.
3. In **Repository Name** type `Filmodex`. In **Repository URL** paste:

```
https://raw.githubusercontent.com/0jarek/filmodex-plugin/main/manifest.json
```

4. Click **Add**.

## 2. Install the plugin

1. Go back to **Dashboard → Plugins**, select **Available** and open **Filmodex**.
2. Click **Install**. Jellyfin warns about third-party plugins. Click **Install** again.
3. Open **Dashboard** and click **Restart**. Jellyfin is unavailable for a moment.

**Dashboard → Plugins → Installed** should now show Filmodex as **Active**.

If the plugin is not on the list, check the repository address and that Jellyfin has Internet access. The plugin needs Jellyfin 12.4.

## 3. Connect to the portal

1. In Jellyfin open **Dashboard → Plugins → Filmodex → Settings**. If the page is in Polish, click **English** in the top right corner.
2. Enter the portal address, preferably starting with `https://`, the registration code and the name of this server. Portal users will see this name.
3. Click **Connect**.
4. Ask the main portal administrator to approve the server. Until then the status is "waiting for approval in the portal" and nothing is sent.

The plugin connects without asking to an `https://` address with a trusted certificate and to `http://localhost`. An `http://` address or an unknown certificate, for example a self-signed one, requires a consent below the address. [OPERATION.md](OPERATION.md#portal-address-and-weaker-connections) describes what you risk.

## 4. Select libraries

At first no library is selected. Select the ones that should be visible in the portal and click **Save library selection**. Next to each name you see the kind of library (movies, series, or both) and the number of items.

Series reach the portal only when the portal accepts them. If it does not yet, the page tells you, and the plugin sends them by itself once it can. [OPERATION.md](OPERATION.md#series) describes how to arrange series files.

Once the server is approved, the first sync starts by itself within 15 minutes. If you do not want to wait, click **Check connection**. The page then shows **The first import is in progress** with its progress. When this changes to **The portal received all data** with a date, everything is ready. An older portal does not confirm this, and then the date of the last full sync is enough. In the portal, only people assigned to this server by the portal administrator will see that a movie or series is on it.

## Updating

The connection, the library selection and the linked accounts are kept.

Jellyfin looks for new versions when it starts and once a day, and downloads them by itself. A new version works after the next restart of Jellyfin.

To update at once, open **Dashboard → Scheduled Tasks**, run **Update Plugins**, and then restart Jellyfin.

## Uninstalling

1. In the plugin settings click **Disconnect from portal**. The portal stops showing movies and series from this server. If the portal is not working at that moment, ask the main administrator to revoke the server.
2. In **Dashboard → Plugins → Filmodex** click **Uninstall**.
3. Restart Jellyfin.

**Disconnect from portal** also deletes the connection secret. Your library selection and other plugin data stay in Jellyfin in case you install the plugin again.
