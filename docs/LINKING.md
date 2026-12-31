# How to link your Jellyfin account to the portal

*Wersja polska: [pl/LINKING.md](pl/LINKING.md)*

After linking, the portal shows which movies and episodes you have watched, what you have started and what your favourites are. It takes about a minute.

You need a portal account with access to this Jellyfin server.

1. Open the linking page. It is the address of your Jellyfin followed by `/Filmodex/polacz`, for example `https://jellyfin.example.com/Filmodex/polacz`. If the address does not work, ask the server administrator. You can switch the page to English in the top right corner.
2. If the page does not recognise you, choose one of these:
   - **Sign in to Jellyfin**: the usual sign-in page opens. Then come back to the linking page.
   - **Use Quick Connect**: you get six digits. Enter them in a Jellyfin app where you are already signed in: account settings, **Quick Connect**.
3. Check that the page shows the right account and click **Show the code**. After Quick Connect the code appears by itself.
4. Enter the code in the portal, on your account page. The code works for 10 minutes and only once.
5. When the page says "The accounts are linked", you can close it. Your history and favourites appear in the portal within a few minutes.

## What the portal will see and do

The portal will see:

- which movies and episodes you have watched and when,
- where you stopped watching,
- your favourite movies and series.

The portal can also **change your favourites** in Jellyfin when you change them in the portal. It cannot change anything else in Jellyfin.

This applies only to the libraries that the server administrator shares with the portal.

The portal **does not get** your password, Jellyfin account name, ratings, device names or IP address. The linking page never asks for a password. Linking does not let anyone sign in to your Jellyfin account.

## Unlinking

Unlink the accounts in the portal, on your account page, or ask the Jellyfin server administrator. New history and favourites are no longer sent, and the portal can no longer change your favourites. The history the portal already has stays in the portal.

## When something does not work

| Symptom | What to do |
|---|---|
| Account linking is not available right now | Try again later. If this does not change, ask the server administrator. |
| There is no Quick Connect button | The administrator turned it off. Sign in to Jellyfin in the same browser. |
| The code has expired | Click **Show a new code**. Only the newest one works. |
| Too many codes | You can get 5 codes an hour. Wait and try again. |
| A movie marked as unwatched is still watched in the portal | The plugin may have been off at that moment. Correct it by hand in the portal. |
