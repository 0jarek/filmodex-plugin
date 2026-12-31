# How the plugin works

*Wersja polska: [pl/HOW-IT-WORKS.md](pl/HOW-IT-WORKS.md)*

In short: the plugin **waits for events from Jellyfin** and sends only what has changed. Once a day, at 4:00, it compares its list with the portal by checksums to be safe and sends only the differences. It never opens the video files itself.

## Who does what

```mermaid
flowchart LR
    files[("Movie and<br/>series files")]
    subgraph jelly["Your Jellyfin server"]
        jf["Jellyfin<br/>scans libraries, reads<br/>resolution, audio, subtitles"]
        pl["Filmodex plugin<br/>picks the changes and sends them"]
    end
    subgraph portal["Filmodex portal"]
        api["Receives data<br/>and matches titles"]
        rate["Decides the quality (4K, 1080p...)<br/>and looks for suspicious files"]
        www["Website for users"]
    end
    net["TMDB, TVDB, ratings"]
    files --> jf --> pl
    pl -- "HTTPS, signed" --> api --> rate --> www
    net --> api
    www -. "favorites of a linked person" .-> pl
```

The plugin always starts the connection, so Jellyfin does not have to be reachable from the Internet. The only thing the portal can change in Jellyfin is the favorites of a person who linked their account.

## What starts sending

```mermaid
flowchart TD
    a["Movie, series or episode<br/>added, changed or removed"] --> b["Waits for 15 s of silence<br/>(5 min at most)"]
    s["Library scan finished"] --> p["Compares everything with<br/>what the portal already has"]
    b --> c{"Is Jellyfin<br/>scanning now?"}
    c -- "yes" --> w["Waits for the scan to end"] --> p
    c -- "no" --> z["Reads these items<br/>from the Jellyfin database"]
    r["Request from the portal:<br/>refresh a title"] --> y["Reads this title again,<br/>even if nothing changed"] --> v
    p --> d{"Any difference?"}
    z --> d
    d -- "no" --> k["Sends nothing"]
    d -- "yes" --> v["Sends only the changes<br/>and new covers"]
    n["Every day at 4:00"] --> f["Compares checksums with<br/>the portal (below)"] --> d
    g["The button or a request<br/>from the portal: full list"] --> h["Sends everything, also<br/>what has not changed"]
    h --> o["The portal replaces the list<br/>and removes what is gone"]
```

When a library folder is empty or unreadable, the plugin does not remove its movies from the portal, because the disk may only be disconnected.

## The daily comparison

Every item has a checksum of everything the plugin sends about it. These checksums make one common checksum. When the common checksum is the same on both sides, the lists are identical.

```mermaid
sequenceDiagram
    participant J as Jellyfin
    participant F as Plugin
    participant S as Portal
    J->>F: the present list and data
    F->>F: counts the checksum of each item and the common one
    F->>S: names of the selected libraries and the common checksum
    alt Same checksum
        S-->>F: matches
        Note over F,S: No item is sent.<br/>The portal saves the date of the confirmation
    else Different checksum
        S-->>F: checksums of 256 groups
        F->>S: asks only about the groups that differ
        S-->>F: checksums of the items in these groups
        F->>S: sends missing and changed items, reports removed ones
        F->>S: compares once more
    end
```

- **An unreadable folder is not a difference.** The plugin then does not remove the movies in that folder, and the portal does not treat the list as confirmed.
- **Movies and series** are read from the Jellyfin database every day. **Episodes** are read only when Jellyfin has saved them since the last time, plus one seventh of all of them every day. This way a missed change is found after seven comparisons at most.
- **An item rejected by the portal** is not sent again every day, only after it changes or when the portal asks for it.
- **A busy portal:** the plugin tries again every 5 minutes, for an hour at most.
- **The full list instead of differences** is sent when there are more than 5000 differences, or when the checksums still differ after the differences were sent. The second case happens once a day at most.
- **An older portal** does not know checksums. It then gets the whole list every day.

## The full list on request

The **Run full sync now** button sends everything, even when the checksums match. This list replaces the present list of the server in the portal. The portal can also ask for the same thing. The plugin carries out each such request once, one per hour at most, and does not start a Jellyfin scan for it.

Old items disappear only after the whole list has arrived, so an interruption does no harm. When a folder cannot be read, nothing disappears, and the request from the portal waits until the folder is back.

## How often

| What | When | Can it be changed |
|---|---|---|
| Library changes | At once, usually within a minute | No need |
| Comparison with the portal | Every day at 4:00 | Yes, in the Jellyfin **Dashboard → Scheduled Tasks**, in the task that still has the Polish name **Filmodex: pełna synchronizacja**: change the hour, add more times or set an interval |
| Full list | The **Run full sync now** button or a request from the portal | - |
| Checking the connection and requests from the portal | Every 15 minutes | No |
| Watch history of linked people | Several seconds after a change, everything once a day | No |
| Favorites | A few seconds, both ways | No |
| Retrying when the portal is down | From 30 seconds, less and less often, every 30 minutes at most | No |

What Jellyfin scans and when is decided by the library settings in Jellyfin. The pace of asking TMDB and other sources is set in the portal, not in the plugin.

## Movie quality

```mermaid
sequenceDiagram
    participant P as File
    participant J as Jellyfin
    participant F as Plugin
    participant S as Portal
    P->>J: new or replaced file (scan)
    J->>P: reads video and audio data once
    J->>F: event: item changed
    F->>J: takes the ready data from the database
    F->>S: resolution, codecs, audio, subtitles, size, length
    S->>S: decides the quality, e.g. 4K HDR
    Note over S: Suspicious files are worked out<br/>when the Files section is opened
```

- **The plugin does not check files all the time.** Jellyfin does it when a file appears or changes. The plugin only passes on the result.
- **Suspicious video**, meaning an odd size or length, is found by the portal from these numbers. Nobody plays or decodes the whole movie, so damage in the middle of a file with a correct size and length goes unnoticed.
- **A file replaced with a better one** shows up as soon as Jellyfin notices it.

## Favorites

They work both ways, only for people who linked their account, and only for movies and series, not episodes.

```mermaid
sequenceDiagram
    actor U as You
    participant J as Jellyfin
    participant F as Plugin
    participant S as Portal
    Note over U,S: Heart clicked in Jellyfin
    U->>J: adds or removes a heart
    J->>F: event
    F->>S: after 2 s: new state of this title
    Note over U,S: Heart clicked in the portal
    F->>S: keeps asking: any requests?
    U->>S: adds or removes a heart
    S-->>F: at once: request for a change
    F->>J: checks access and saves
    F->>J: after 1 s checks that it was kept
    F->>S: result
```

- **Asking for requests** is one quiet connection that the portal holds for up to 45 seconds and answers at once when something appears. This way the portal needs no access to Jellyfin.
- **Changed in both places:** the later change wins.
- **Jellyfin switched off:** a request waits for 24 hours at most.
- **Once a day** the plugin checks everything on its side and sends only the differences.
- **A missing file, a disconnected disk or lost access** do not remove favorites in the portal.

## What the plugin does not send

File paths, passwords, IP addresses, or data of people who have not linked their account. A file or folder name can reach the portal only as a title, when a movie or series has no metadata. The full list of data sent is in [OPERATION.md](OPERATION.md).
