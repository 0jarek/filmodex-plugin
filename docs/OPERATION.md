# Using the Filmodex plugin

*Wersja polska: [pl/OPERATION.md](pl/OPERATION.md)*

The settings are in **Dashboard → Plugins → Filmodex → Settings**. Only a Jellyfin administrator can see them. The button in the top right corner switches between Polish and English.

The commands below use the `CONTAINER` and `CONFIG` values. [INSTALLATION.md](INSTALLATION.md#the-container-name-and-the-configuration-folder) describes how to set them.

## What it does by itself

The same in diagrams: [HOW-IT-WORKS.md](HOW-IT-WORKS.md).

- **Library changes** are usually sent within a minute. During a library scan the plugin waits for the scan to finish.
- **When the portal asks for it**, the plugin sends the requested titles again. It reads them again from Jellyfin, without a library scan. This happens at the next connection check, within 15 minutes. If you do not want to wait, click **Check connection**. The same title is sent on request at most once every 15 minutes.
- **The comparison with the portal** runs every day at 4:00 by the container's clock and sends only the differences. You can change the time in **Dashboard → Scheduled Tasks**, where the task has the Polish name **Filmodex: pełna synchronizacja**. You can also see its progress and stop it there. If you stop it, the plugin waits for the next scheduled time, for a day at most, also after Jellyfin is restarted. It starts earlier when you click **Run full sync now** or when the portal asks for the full list. During the first import the covers wait too. An older portal cannot compare, so it gets the whole list then.
- **When the portal is not working**, the plugin remembers the changes and tries again less and less often, but at least every 30 minutes. The first successful contact ends this wait, so when the portal is back, just click **Check connection**. Only a pause that the portal asks for and a pause after a refusal last longer. Jellyfin works normally during that time.
- **The connection status** is checked every 15 minutes.
- **After the portal is restored from a backup**, the plugin compares the list by itself and sends the differences, or the whole list to an older portal.
- **When the portal asks for the full list**, the plugin sends it once, at most once an hour. It does not start a library scan.
- **Watch history** of people who linked their accounts is usually sent within a few seconds to half a minute after they finish, stop or mark something by hand. Nothing is sent while they are watching. Once a day and after Jellyfin starts, the plugin compares everything.
- **When the portal is an older version that does not accept live changes**, the page tells you. Changes then reach the portal with the daily full sync. The plugin checks again every hour whether the portal accepts changes and covers.

## First import

After you connect the server and select libraries, the plugin sends the whole list and the covers to the portal. The page shows **The first import is in progress** and the progress.

- **Library changes, watch history and favourites wait** until the portal confirms that it has accepted everything. Nothing is lost, even if Jellyfin restarts.
- **The end** is marked by the line **The portal received all data** with a date. The plugin asks the portal about it every minute.
- **When a folder cannot be read**, the import finishes anyway and the portal removes nothing. The page then shows **The portal received the data that could be read** and a warning. The warning stays until the folder is back. The plugin then sends the whole list by itself. An older portal may not support this and may wait for the folder before it finishes the import.
- **When a cover is missing**, the portal waits for it for up to an hour and then finishes without it.
- **Changing the library selection meanwhile** starts sending the list again.
- **An older portal** does not confirm the end. Changes then wait only until the first full sync is over.

The import happens once. Later full syncs do not hold anything back.

## Settings page

| Field or button | Meaning |
|---|---|
| Connection | Whether the portal has approved the server |
| First import | When the portal confirmed that it has accepted all data |
| Copies in the portal | Number of movie and episode files sent. Two versions of a movie are two copies. |
| Series in the portal | Number of series sent. A series without episodes is not sent. |
| Movies without an ID | Movies without an IMDb, TMDB or TVDB number. They are sent too, but the portal passes them to moderation. |
| Rejected by the portal | Items the portal did not accept. The plugin sends them again when they change, when the portal asks for them or during a full sync. |
| Skipped by the portal | Items the portal found invalid during or after the last full sync. The rest was accepted. After the next comparison they move to "Rejected by the portal". |
| Last comparison with the portal | The date and the result. "Matches" means that the portal has exactly the same. "Incomplete" means that some files or folders could not be read and the portal has not confirmed the list. An older portal does not compare, so the field is missing. |
| Entries without a file | Movies and episodes that Jellyfin has in its database although the file is gone. They are not sent. |
| Check connection | Asks the portal for the status right away |
| Run full sync now | Sends the whole list, even when nothing has changed. It replaces the present list of this server in the portal. History, ratings and user lists stay. |
| Save library selection | A library you clear disappears from the portal |
| Send series too | Shown for a mixed library that so far sent only movies |
| Linked accounts | People whose watch history the portal can see. The section appears only when the portal supports linking accounts. |
| Portal address | Changes the address without a new code. The consents to a weaker connection are below the address ([description](#portal-address-and-weaker-connections)). |
| Change secret | Replaces the secret key of the connection. Do this if someone may have seen the plugin's files or their backup. |
| Disconnect from portal | Hides this server's movies and series and removes the connection. Coming back requires a new code. |

## Portal address and weaker connections

Does the portal have a new address? Enter it in the **Portal address** section and click **Save address**. The plugin saves it only once the same portal answers from it. The code, the libraries and the linked accounts stay.

An `https://` address with a trusted certificate is best. Two consents allow less than that. Both are off at first:

| Consent | When it is visible | What you risk |
|---|---|---|
| I understand the risk, use an unencrypted connection (http://) | With an `http://` address other than `localhost` | Anyone with access to the network between Jellyfin and the portal can read everything the plugin sends: the list of movies and series, and the watch history and favorites of linked people. When you connect or change the secret, they can also read the secret and impersonate this server. They can also change the portal's answers, and through them the favorites of linked people. |
| I understand the risk, do not verify the portal's certificate | With an `https://` address | The same, if someone in that network puts themselves in place of the portal. The plugin will not notice. |

- With a self-signed certificate it is safer to [add it to the trusted ones](INSTALLATION.md#a-self-signed-certificate). Then no consent is needed.
- A consent applies only to that address. Another host or port, or a change from `http` to `https`, removes it.
- While a consent is in use, there is a warning at the top of the page and an entry in the log after each start of Jellyfin.
- To withdraw a consent, clear it and save. The plugin stops sending right away, until the address is safe. The libraries and the copies in the portal stay.

**Moving to `https://`:** enter the new address and save it. Then click **Change secret**, because someone may have read the old one. The page reminds you of this.

## Empty or disconnected disk

When a library folder is empty or cannot be read, the plugin **does not remove** its movies and episodes from the portal, because the disk may be disconnected. The page then shows a warning. When the disk is back, the sync finishes by itself.

If the folder is empty on purpose, click **The folder is empty on purpose**. The confirmation is valid until something appears in the folder again.

The same applies when the folder of a single series or season cannot be read. The page then shows the title of the series.

There are three cases the plugin cannot tell apart from files simply being deleted:

- something was left in the folder after the disk was disconnected, for example `lost+found`,
- in a movie library only a subfolder cannot be read, not the whole library folder,
- a series or season folder is empty because a separate disk used to be mounted there.

The items then disappear from the portal and come back when Jellyfin sees them again.

## Series

Keep series in a separate library of the type **Shows**. In a mixed library Jellyfin takes a series without season folders for several separate movies.

Each series has its own folder with season folders inside:

```text
series/
  breaking.bad.(2008).[imdbid-tt0903747]/
    Season 01/
      breaking.bad.S01E01.mkv
      breaking.bad.S01E02-E03.mkv
    Season 00/
      breaking.bad.S00E01.mkv
```

- **Episode number**: write it as `S01E01`. Several episodes in one file are `S01E02-E03`.
- **Special episodes** are season 0, folder `Season 00`.
- **An IMDb number** in the name of the series folder is enough for the portal to recognise the series.
- **A loose episode**, outside a series folder, does not reach the portal. The page shows how many there are.
- **An episode title** is left out when it looks like a file name. The portal then shows only the number. Sometimes a real title is lost this way.
- **The date added** comes from Jellyfin. Usually it is the date of the file, so a newly added movie with an old file date does not look new. To use the moment of adding instead, set **Date added behavior for new content** in **Dashboard → Libraries → Display** to **Use date scanned into the library**. This works only for files added later. New dates reach the portal with the daily comparison.
- **The file data** comes from what Jellyfin has already read; the plugin does not read the movies itself. It leaves the data out when it is not certain: while a file is being copied, for a file Jellyfin cannot read, and for `.strm` files. For DVD and Blu-ray folders it does not give the size, length or bitrate.
- **A series without episodes** disappears from the portal, although Jellyfin still lists it.

With a large library the first sync takes longer. A measurement is in [DEVELOPMENT.md](DEVELOPMENT.md#large-library).

## Linked accounts and watch history

The portal can show who has watched what, but only for people with a linked account. For these people the portal also shows favourites and can change them in Jellyfin. It cannot change anything else in Jellyfin.

**Users link their own accounts** on a page whose address is in the **Linked accounts** section. Send them the address together with the guide [LINKING.md](LINKING.md).

**You can also link someone yourself:**

1. In the **Linked accounts** section choose the Jellyfin account and the portal account. The list contains only people assigned to this server.
2. Click **Link** and check both names in the question. A mistake would show someone another person's history.

Tell that person that the portal will see their history and favourites, and that the favourites can be changed in the portal.

**Unlink** immediately stops sending and stops changes to favourites from the portal. The history the portal already has stays in the portal.

**Link again** marks a link that the portal knows and the plugin does not, for example after a file was lost. Unlink it and link the accounts once more.

Good to know:

- One Jellyfin account is linked to one portal account. People who share an account share its history.
- Deleting the account in Jellyfin ends the link. A new account with the same name has to be linked again.
- Deleting a file, changing a library or a disconnected disk does not erase history in the portal.
- Marking a movie as unwatched reaches the portal only while the plugin is running. If it was off, the user corrects this in the portal.
- Quick Connect on the linking page works when it is turned on in **Dashboard → General**.
- When Jellyfin runs under a subpath, for example `/jellyfin`, the linking page is under it too. The settings section shows the full address.

### Favourites

They work in both directions when the portal supports them. They cover movies and series from the selected libraries, not episodes.

- **From Jellyfin to the portal:** a heart added or removed in Jellyfin arrives within seconds.
- **From the portal to Jellyfin:** the change goes to the favourites of that one linked person, also within seconds.
- **When someone changes the same thing in both places**, the last change wins.
- **Without access to a library** in Jellyfin, the portal cannot change that person's favourites in it.
- **When Jellyfin is off**, a request from the portal waits for up to a day.
- **Deleting a file or a disconnected disk** does not erase favourites in the portal.
- **Several versions of a movie:** adding in the portal marks the main version, and removing works on all of them.

Changing favourites does not touch the place where someone stopped watching or the watched mark.

## Titles and file names

An IMDb number in the name, for example `shrek.(2001).[imdbid-tt0126029].mkv`, is enough for the portal to recognise the movie. Jellyfin reads it even without the Internet.

The title depends on Jellyfin. When a library does not download metadata, the title may be the name of the file or folder, and it reaches the portal in that form. Turning on TMDB in the library settings prevents this.

## Backup

The most important folder is `data/filmodex`. It contains the connection secret, the key from which copy identifiers are made, and the account links with the history and favourites sent to the portal. **Treat the backup like a password.**

```bash
docker stop "$CONTAINER"
(umask 077; tar -czf filmodex-backup.tar.gz -C "$CONFIG/data" filmodex)
docker start "$CONTAINER"
```

Restoring. The current folder is not deleted, only renamed to `filmodex-old`:

```bash
docker stop "$CONTAINER"
mv "$CONFIG/data/filmodex" "$CONFIG/data/filmodex-old"
tar -xzf filmodex-backup.tar.gz -C "$CONFIG/data"
chown -R --reference="$CONFIG" "$CONFIG/data/filmodex"
docker start "$CONTAINER"
```

If the `data/filmodex` folder no longer exists, skip the line with `mv`. When everything works, delete `filmodex-old`, because it also contains the secret.

- **An older backup** does no harm: the plugin brings the list in line with the portal by itself and sends the history and favourites again. People linked after the backup was made appear as "Link again".
- **A new Jellyfin with the old `filmodex` folder** has new accounts, so the old links end and have to be made again.
- **A backup from before the secret was changed** will not connect. Ask the main portal administrator for a **Reconnection code** for the same server.
- **Without a backup** you have to connect the server with the same kind of code and select the libraries again. All identifiers change, and the full sync replaces the old copies with new ones.

## Common problems

| Symptom | What to do |
|---|---|
| The code is invalid, used or expired | Ask for a new one. Each code works once and only for 24 hours. |
| The portal certificate is invalid | Check the portal address and certificate. [Add a self-signed certificate to the trusted ones](INSTALLATION.md#a-self-signed-certificate) or [give your consent](#portal-address-and-weaker-connections). |
| This address is not encrypted | The plugin sends nothing. Enter an `https://` address or [select the consent](#portal-address-and-weaker-connections). |
| The portal redirects to another address | Enter the final address, the one the browser shows after you open the portal. |
| The portal did not recognize the signature, or there is a time difference | Set the correct time on the server. The allowed difference is 5 minutes. |
| "blocked in the portal" or "revoked in the portal" | Contact the main portal administrator. The changes are waiting. |
| "A full sync is waiting to run" for a long time | Check whether a library scan is running and whether the page shows a warning. |
| The portal did not receive complete data | Nothing. The plugin repeats the full sync by itself, at most once an hour. If the message keeps coming back all day, tell the main portal administrator. |
| The portal did not remove missing copies | Run the full sync once more. If that does not help, tell the main portal administrator. |
| A movie is missing | Check that it is visible in Jellyfin and that its library is selected. |
| A series or episodes are missing | The same, and also: whether the page says that the portal does not accept series, whether a mixed library is waiting for consent, and whether the episodes are in a series folder. |
| "The first import is in progress" does not go away | If the page warns about a folder that cannot be read, bring that folder back: an older portal does not finish the import without it. If there are no warnings, wait up to two hours, then tell the main portal administrator. |
| There is no "Linked accounts" section | The portal does not support linking yet, or the server is not active. |
| "Sending history is waiting" or "Sending favorites is waiting" | Usually nothing. The plugin tries again by itself. |
| A movie has a strange title in the portal, for example a folder name | Refresh its metadata in Jellyfin. The correction reaches the portal by itself. |
| No cover | The image is damaged, has a side shorter than 50 pixels or is huge (over 100 MiB or 150 megapixels). Replace it in Jellyfin. |

The plugin's latest messages (in Polish):

```bash
docker logs "$CONTAINER" 2>&1 | grep Filmodex | tail -n 30
```

The plugin's log contains no secrets, titles, file paths or user names, so you can send it to someone.

## What data is sent

**Always:** the server name entered when connecting, the Jellyfin and plugin versions, the names of the selected libraries, and for each movie and series in them:

- title, original title, year and metadata language,
- IMDb, TMDB and TVDB numbers,
- resolution, HDR, codecs, and audio and subtitle languages,
- for a movie, the date the file was added to Jellyfin,
- for a movie, data about the file itself: size, length, file format (for example mkv), overall and video bitrate, frames per second, colour depth and whether it contains a picture,
- the cover, if the portal does not have it. A cover that is too large (a file over 5 MiB, a side over 10,000 pixels or over 40 megapixels) is made smaller first.

For a series also the year it ended, its status (continuing, ended) and the numbering order. For an episode: season and episode number, air date, title, IMDb, TMDB and TVDB numbers, the date the file was added, and the technical data and file data as for a movie, without a description, pictures or cast.

A portal that can compare lists also gets a checksum of the data sent for each item. It says nothing new.

**Only when the portal asks for it:** description, genres, countries, cast and directors, running time, age rating, score.

**Only for people with a linked account:** which movies and episodes from the selected libraries are watched, when, how this is known (playback, marked by hand, unknown) and the percentage at which they stopped, and which movies and series from these libraries are favourites. The portal knows the person by a random link number. The plugin does not read the data of anyone else.

**Never:** file paths, names and numbers of Jellyfin users, user ratings, devices, IP addresses, passwords and API keys, data from libraries that are not selected, Jellyfin's internal numbers.

**Exception:** when a movie or series has no metadata, its title may be the name of the file or folder. Names of episode files are not sent.
