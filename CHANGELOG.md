# Changelog

## 0.10.1-beta

- The plugin description and the scheduled task are now in English. On a Jellyfin server set to Polish they are in Polish. The task is now called "Filmodex: full sync", and your schedule is kept.
- Messages in the Jellyfin log are in English.

## 0.10.0-beta

First public release. This is a beta: back up Jellyfin before you install it and start with one small library.

- Sends movies and series from selected libraries to your Filmodex portal: titles, covers, resolution, audio and subtitle languages, file size and length.
- Keeps the portal up to date. Changes usually arrive within a minute, and a daily comparison sends only the differences.
- Never removes movies from the portal just because a disk is disconnected or a folder cannot be read.
- Optional account linking: watch history goes to the portal, and favorites work both ways.
- The first import can be stopped in Jellyfin's scheduled tasks and resumed later.
- Can be installed and updated from the Jellyfin plugin catalog. Requires Jellyfin 12.4.
