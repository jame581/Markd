# Privacy policy

Last updated: 2027-01-01

This policy covers Markd (listed in the Microsoft Store as Markd Day Counter) on Windows and
Android. The part about cloud sync applies to Markd 1.1 and later.

Markd stores the occasions, milestones, categories, notes and settings you enter on your own device.
If you turn on sync, an encrypted copy also goes to your own Google Drive, OneDrive or Dropbox, and
nowhere else.

## What is collected

Nothing by the developer. Markd has no Markd account and no server of its own. It does not collect,
transmit or share personal information, usage analytics or crash reports with the developer, and it
contains no advertising and no third-party tracking.

## What leaves your device

Only what you choose: an export you make yourself, and the encrypted sync file if you turn sync on.

Export writes a backup file wherever you choose to save or share it, and you decide where that
goes. A backup contains your occasions, milestones, categories and settings, plus the name of the
device it was made on, so you can tell backups apart. A backup can be protected with a password, in
which case it is encrypted on your device before it is written.

On Android, if you have backup turned on in your device settings, Android can include Markd's
database in your device backup to your own Google account, and restore it when you set up a new
phone. Markd does not send it anywhere itself, and it has no access to that backup. Turn off
backup in your device settings to keep it out. The database also holds the email address and
account id described under Cloud sync, so they are covered by the same backup.

## Cloud sync (Markd 1.1 and later)

Sync is optional and off by default. Markd works fully without it.

**What it stores.** When you turn sync on and sign in with Google, Microsoft or Dropbox, Markd keeps
one file in a folder that belongs only to Markd: in your own Google Drive (the hidden app data
folder, scope `drive.appdata`), your own OneDrive (the `Apps/Markd` app folder, permission
`Files.ReadWrite.AppFolder`) or, in Markd 1.3 and later, your own Dropbox (the
`Apps/Markd Day Counter` app folder, permissions `files.metadata.read`, `files.content.read` and
`files.content.write`). Markd cannot see, list or change any of your other files in these services.

**Encryption.** The file is encrypted on your device with your sync passphrase before it is
uploaded. Nobody, including the developer, can read it without that passphrase. If you lose the
passphrase, the cloud copy can no longer be read. Your data on your devices is never affected.

**Account details.** Markd reads the email address and account id of the account you sign in with
(for Google through the openid and email scopes, for Microsoft through the User.Read
permission, for Dropbox through the account_info.read permission).
They are used only to show which account is connected and to recognise it again. They are kept on
your device, in Markd's database and with the sign-in data described below, and are not sent
anywhere else. On Android, the database (but not the sign-in data) can be part of your device
backup, as described above.

**Sign-in data.** On Windows, Markd keeps the Google refresh token (with the Google account id and
email address), the Dropbox refresh token (with the Dropbox account id and email address) and the
Microsoft sign-in cache (which includes the Microsoft account id and email address) in files that
are encrypted for your Windows user (DPAPI) in Markd's data folder. On Android, Google sign-in is
handled by Google Play services on your phone, and Markd keeps the Google account id and email
address in its private app settings. The Microsoft sign-in cache, which includes the account id and
email address, is kept by the Microsoft sign-in library inside Markd's private app storage. The
Dropbox refresh token, account id and email address are kept encrypted in Android's secure storage.
None of these is part of the Android device backup. None of this is sent to the developer. There is
no Markd server.

**Network.** Sync talks only to the servers of the service you chose: Google's, Microsoft's or
Dropbox's. On Android, Markd uses the network state permission to notice when the device is back
online, so it can sync then, and to tell a lost connection apart from other sign-in errors.

**Disconnecting.** Disconnecting removes the sign-in from that device and offers to delete the cloud
file. A device that is still connected uploads its data again when it finds the cloud file gone, so
to remove the cloud copy for good, disconnect your other devices first. To remove Markd's access for
all your devices, use your account settings: in your Google Account under Security and third-party
access, in your Microsoft account under Privacy and apps and services, or in your Dropbox settings
under Connected apps. Your cloud service may keep deleted files and earlier versions for a while, still
encrypted. Dropbox keeps them for 30 days or longer, depending on your plan.

**Google user data.** Markd's use and transfer of information received from Google APIs adheres to
the [Google API Services User Data Policy](https://developers.google.com/terms/api-services-user-data-policy),
including the Limited Use requirements.

- Accessed: the Markd file in your Drive app data folder, and your email address and account id.
- Used: only to sync your occasions between your own devices and to show which account is connected.
- Stored: the file stays in your Drive, encrypted with your passphrase. The email address and
  account id stay on your device, in Markd's database and with its Google sign-in data (Markd's
  private app settings on Android, an encrypted file on Windows).
- Shared: not shared with anyone and not sold. Not used for advertising, profiling or for training
  AI models. No human at the developer reads it.

## Notifications

Markd schedules milestone notifications locally on your device. No notification content is sent
to any server.

## Deleting your data

Erase all occasions in Settings removes every occasion and milestone from the device. On a device
that does not sync, anything you delete on its own is removed for good the next time Markd starts.
On a device that syncs, a deleted occasion, milestone or category is kept, content included, for up
to a year, so the delete can reach your other devices. It is kept on the device and in the encrypted
sync file, then removed. A device that was disconnected but kept the cloud file keeps its last
synced copy, deleted records included, until it connects again or you erase it. Erase all on a
synced device removes every occasion, milestone and category from that device at once (settings
stay) and turns sync off there, while the cloud file and your other devices keep their data.
Uninstalling Markd from the Microsoft Store or from Android removes all of its data on that device,
including categories and settings. The portable Windows zip keeps its data in a
`Jan Mesarč\21441Mesarc.MarkdDayCounter` folder under `%LOCALAPPDATA%`; delete that folder to
remove it. If you used sync, disconnect all your devices and choose to delete the cloud file on the
last one, or delete the Markd app folder data from Google Drive, OneDrive or Dropbox yourself. Backup
files you exported stay wherever you saved them until you delete them.

## Changes

If this policy changes, the new version is published at this address with a new date.

## Contact

Questions about this policy: https://github.com/jame581/Markd/issues
