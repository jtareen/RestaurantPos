# RestaurantPos installer

Produces one file, `RestaurantPos-Setup-<version>.exe`, that installs RestaurantPos on the
restaurant's counter PC and later updates it in place.

## What ends up on the client PC

```
C:\Program Files\Quetech\RestaurantPos\        replaced completely on every update
    app\          the published app (RestaurantPos.Web.exe)
    pgsql\        PostgreSQL 18 server and tools
    setup\        the scripts below, kept for updates, uninstall and emergencies

C:\ProgramData\Quetech\RestaurantPos\          never touched by updates or uninstall
    pgdata\       the database cluster
    config\       appsettings.Production.json (connection string, port, paths)
    media\        menu and logo images
    keys\         login cookie keys
    backups\      pre-update\ holds the dump taken before each update
    backup-work\  scratch space for the Backup page
    logs\         installer.log, lan-addresses.txt
```

The data folder is readable by SYSTEM and Administrators only.

Two Windows services, both automatic:

| Service | Runs as | Listens on |
|---|---|---|
| RestaurantPos Database (`RestaurantPos-DB`) | NetworkService | localhost:5433 only |
| RestaurantPos Server (`RestaurantPos`) | LocalSystem | 0.0.0.0:5080 (LAN), starts after the database |

## One-time setup on your development PC

1. **Install Inno Setup 6** (6.3 or newer) from https://jrsoftware.org/isdl.php.
2. **Copy this `installer` folder** into the repo root, next to `RestaurantPos.slnx`.
3. **Apply the app changes** from `app-changes\`: replace `Program.cs`,
   `Services\Backup\AppRestarter.cs` and `RestaurantPos.Web.csproj` with those versions (or
   merge the diffs if you have changed them since). Then run the app from Visual Studio once to
   confirm development still works exactly as before.
4. **Download PostgreSQL and the VC++ runtime:**
   ```powershell
   cd installer
   .\prepare-vendor.ps1
   ```
   This bundles PostgreSQL 18.6, the newest 18.x build EDB offers. Your 18.4 dev server is fully
   compatible: minor versions share the same data format. Consider updating your dev machine to
   18.6 too, so you test what you ship.

## Building a setup

```powershell
cd installer
.\build.ps1 -Version 1.0.0
```

The script runs the tests, publishes a self-contained win-x64 build, and compiles
`output\RestaurantPos-Setup-1.0.0.exe`. Use a new version number for every build that leaves
your machine.

## Installing at the restaurant

1. Run the setup as an administrator.
2. **Program folder:** keep the default.
3. **Data folder:** keep the default.
4. **Restaurant and owner:** enter the restaurant name, owner username and password. This is the
   owner's login for the app.
5. **Database password:** choose one and record it in Quetech's records for this client. The
   app never uses it; you need it only for maintenance with psql or pgAdmin.
6. **Tasks:** keep "stop this PC from sleeping" ticked.
7. The finish page lists the address waiters use, for example `http://192.168.1.20:5080`.
8. **On the router:** reserve that IP for this PC (DHCP reservation), so waiter bookmarks never
   break.
9. **In the app:** open Printer Settings and assign the real kitchen and bill printers. Until
   you do, tickets are written as files to `ProgramData\...\tickets` and `bills`.
10. **On each waiter device:** open the address and add it to the home screen.

If the client already has data from a trial install, take a backup from the Backup page on the
old setup first, install, then restore that `.rpbak` from the Backup page.

## Updating a restaurant

Build a new version and run its setup on the client PC. No questions are asked. It then:

1. Stops the app and takes a `pg_dump` into `backups\pre-update\`, keeping the last 5. **If this
   fails, setup stops and nothing changes.**
2. Stops the database, replaces the program files and starts the database.
3. Runs the migrations with `--MigrateOnly=true`. **If they fail, the app is left stopped and
   setup says so**, rather than a service silently failing.
4. Starts the app and checks that it answers.

**Keep every setup exe you ship.** Rolling back needs the previous one.

### If an update goes wrong

1. Run the **previous** version's setup exe.
2. Restore the dump that was taken just before the bad update, from an elevated PowerShell:
   ```powershell
   & "C:\Program Files\Quetech\RestaurantPos\setup\restore-dump.ps1" `
     -DumpFile "C:\ProgramData\Quetech\RestaurantPos\backups\pre-update\pre-update-<date>-to-<version>.dump"
   ```

Do step 1 first, then step 2. Doing it the other way round lets the old setup's migration step
run against the newer schema.

### Rules that keep updates safe

- **Stay on PostgreSQL 18.** Minor bumps (18.6 to 18.7: rerun `prepare-vendor.ps1 -PostgresVersion <new>`)
  are drop-in. A major version (19) changes the on-disk format and needs a planned
  dump-and-restore. The installer does not do that for you.
- **Never change `AppId`** in `RestaurantPos.iss`. It is how a new setup recognises an existing
  install and upgrades it.
- **Keep migrations additive where possible.** Every update runs them on real restaurant data.

## Uninstalling

Uninstalling removes the services, firewall rule and program files, then asks twice before
deleting the data folder. The default is to keep it. Reinstalling onto a kept data folder picks
up where it left off, with no questions and no passwords.

## Troubleshooting

| Where | What |
|---|---|
| `ProgramData\...\logs\installer.log` | everything every setup script did, with tool output |
| Event Viewer > Windows Logs > Application | app warnings and errors, source `RestaurantPos` |
| `ProgramData\...\pgdata\log\` | PostgreSQL's own logs, one per weekday |
| `services.msc` | both services' status; right-click > Restart |

## Test on a clean PC before the first client install

Use a Windows 10 virtual machine (Hyper-V or VirtualBox) with a snapshot you can roll back to.

- [ ] Fresh install completes and the finish page shows a LAN address
- [ ] The owner can sign in with the password from the wizard
- [ ] A phone on the same network opens the LAN address and a waiter can take an order
- [ ] **Reboot and don't sign in to Windows.** The phone can still use the app (both services start at boot)
- [ ] Printing works: USB printer and network printer
- [ ] Backup page: a manual backup works, including to a USB stick
- [ ] **Backup page: a restore works and the app comes back by itself.** This tests the service restart
- [ ] Build `1.0.1` with one trivial migration and run its setup over `1.0.0`: data is intact, the migration applied, and there is a new dump in `backups\pre-update`
- [ ] `restore-dump.ps1` restores that dump
- [ ] Uninstall keeping data, reinstall: it picks up the existing data without asking for passwords
- [ ] Uninstall deleting data leaves nothing behind
