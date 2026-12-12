# Timelapse

A small, self-contained web server that archives photos uploaded by IP cameras (typically over FTP) and presents them as a fast, browsable, auto-playing timelapse.

- **Overview page** with the newest image from every listed camera, refreshed automatically.
- **Camera viewer** with a 24-hour timeline, month and whole-year calendars that only offer days with images, auto-play at up to 60 frames per second that crosses day boundaries without stalling, and a live mode that follows new uploads. Auto-play can show every image, or skip ahead with one image per hour or one per day (the nearest to the time of day playback started from), to watch weeks or seasons go by.
- **Zoom and pan** with the mouse wheel, by dragging, by pinching, or by double-tapping. Swipe to step between frames on touch screens. Full keyboard control (press `?` in the viewer).
- **Video export** (opt-in by visitor address): pick a range, every image or one per hour or day, H.264 or H.265, size, frame rate, and a target bit rate or constant quality, and the visitor's browser encodes an MP4 file. Downloaded images are kept in the browser for later exports. Exports are saved in the browser as they are made, so they can be paused and resumed, even after closing the page. The server does no video work. See [docs/VIDEO-EXPORT.md](docs/VIDEO-EXPORT.md).
- **Per-camera IP allow-lists** for sensitive cameras. Other visitors get a 404, exactly as if the camera did not exist.
- **Built-in FTP upload server** (optional): each account uploads for one camera, and every image is checked and archived the moment its upload finishes. FTPS (AUTH TLS), passive mode only, automatic blocking of addresses that keep failing to log in, and daily logs. Uploads placed in folders by any other FTP server still work.
- **Admin console** on its own TLS-only port: status, camera configuration, FTP accounts, blocked addresses and logs, and an importer for the old `Config.cfg`.
- A single executable for Linux (x64 and ARM64) and Windows. Its only dependency is the .NET 10 runtime.

Version 1.0 is a rewrite of the original TimelapseService (.NET Framework). It reads and writes the **same image archive format**, so an existing archive can be used as-is.

## Security design

Timelapse is meant to sit on the public internet, so it keeps its attack surface small:

- **Memory-safe code only.** The app is all managed C#: the BPUtil web server plus the .NET base class library. It has no third-party NuGet packages and no native libraries of its own. BPUtil brings in a few Microsoft `System.*` packages, such as `System.Drawing.Common` and `System.Management`, but Timelapse never calls them. There is no image decoding (JPEGs are stored and served as opaque bytes) and no response compression.
- **The public site is read-only.** It accepts only `GET` and `HEAD` requests, routes only a fixed set of URL shapes, and has no login. Cameras that are hidden or blocked for your address return the same 404 as cameras that don't exist.
- **The admin console is separate.** It runs on its own port, over TLS only (a plain HTTP request to that port only gets a redirect to HTTPS), and by default accepts connections only from loopback and private-network addresses. Proxy headers are never consulted for that check. It uses PBKDF2 password hashing, login throttling, `__Host-` cookies with `SameSite=Strict`, CSRF tokens, and Origin/Fetch-Metadata checks.
- **Strict browser policies.** Both sites use a strict Content-Security-Policy (no inline script or style), `X-Frame-Options: DENY`, `nosniff`, `Cross-Origin-Opener-Policy`, and a minimal `Permissions-Policy`. The web clients are plain JavaScript with no third-party code and are embedded in the executable.
- **Network, TLS and file paths are set only in the settings file.** The web interface cannot change them.
- **The program directory is never written.** Settings, logs and the self-signed certificate go in the data directory, which is owner-only on Linux. On Linux the systemd unit runs as an unprivileged user with an extensive sandbox (`ProtectSystem=strict`, no capabilities, `NoNewPrivileges`, and more).
- **The FTP server only accepts uploads.** It has no downloads, no active mode (so no FTP bounce), no SFTP, and no `SITE` commands. Each account is confined to its own staging folder (paths are resolved virtually, and Windows device names, `..` escapes and links are refused). Data connections are only accepted from the address that opened the control connection. Bytes pipelined after `AUTH TLS` close the connection, which prevents STARTTLS command injection. Accounts can require TLS (refused before the password is sent) and can be limited to certain addresses. Failed logins are slowed down, and repeat offenders are blocked with escalating durations. Passwords use PBKDF2 and are never logged. Files are size- and quota-limited and must be JPEGs to be archived.
- **Spoofed client addresses are not believed.** `X-Forwarded-For` counts only from proxies you list as trusted, and it is read right to left, so clients cannot fake their address.

## Installing on Linux

On Ubuntu 22.04+, RHEL 8+, Fedora or Amazon Linux 2023 with systemd:

```bash
wget -O timelapse_install.sh https://raw.githubusercontent.com/bp2008/timelapse/master/Timelapse/timelapse_install.sh
chmod u+x timelapse_install.sh
./timelapse_install.sh
```

Run the same commands again to upgrade to the latest release. `-O` replaces a previously downloaded script instead of saving the new one as `timelapse_install.sh.1`.

The script does the following:

1. Installs the .NET 10 runtime from your distribution's packages if needed.
2. Downloads the latest release for your CPU and verifies its SHA-256 checksum.
3. Runs `Timelapse install`, which copies the program to `/opt/timelapse/`, creates the `timelapse` system user and a hardened systemd service, and starts it.

Data lives in `/var/lib/timelapse/`. To install by hand on other systems, install the .NET 10 runtime, extract `Timelapse-linux-x64.tar.gz` (or `-arm64`), and run `sudo ./Timelapse install`.

```bash
sudo /opt/timelapse/Timelapse admin           # admin console address and initial credentials
sudo /opt/timelapse/Timelapse resetpassword   # new random admin password
sudo /opt/timelapse/Timelapse cmd             # interactive menu: status/start/stop/restart/...
sudo /opt/timelapse/Timelapse help            # all commands
```

To update, run the install script again. Uninstalling (`./timelapse_install.sh -u`) removes the service but keeps your data.

## Running on Windows

Extract `Timelapse-win-x64.zip` and run `Timelapse.exe`. It opens BPUtil's service manager, where you can install, start and stop the Windows service. The **Admin Console** button there shows the admin address and initial credentials. Data lives in `%ProgramData%\Timelapse\`.

From a command prompt, `Timelapse.exe run` runs the server in the foreground, which is useful for development. `Timelapse.exe help` lists the other commands.

## First steps

1. Open the admin console at `https://<server>:44458/`. The certificate is self-signed by default, so your browser will warn you once. Log in with the credentials from `Timelapse admin` (they are also stored in `initial-admin-password.txt` in the data directory), then change the password on the **Account** tab.
2. Add cameras on the **Cameras** tab, or import the old configuration with **Import old Config.cfg…**. You can also run `Timelapse importlegacy /path/to/Config.cfg`. The importer never imports user accounts or passwords.
3. Get the images in, in either of two ways:
   - **Built-in FTP server:** on the **FTP** tab, turn the server on and add an account for each camera (see [FTP uploads](#ftp-uploads)).
   - **Another FTP server, or any program that writes files:** set the camera's **Upload folder**, then have the camera upload to `<ImageDumpRoot>/<upload folder>`. New files are filed into the archive every 15 seconds, and then deleted.
4. Browse to `http://<server>:44456/`.

### Using an existing archive

Set `Storage.ImageArchivePath` in `settings.json` to the old `ImageArchive` folder (the one containing a folder per camera ID), then restart. Camera IDs must match the existing folder names, which the importer preserves (lowercased).

On Linux, make sure the `timelapse` user can read and write the archive and upload folders. When either one lies outside `/var/lib/timelapse`, `Timelapse install` adds it to the service's `ReadWritePaths`. Re-run `install` after changing those paths.

## FTP uploads

The built-in server is off by default. Turn it on and configure it on the admin console's **FTP** tab.

- **Ports.** The control port defaults to 2121. Each passive port (default range 50000–50009) carries one transfer at a time per client address, so the size of the range is also the number of simultaneous transfers one address can make. Forward the control port and the whole passive range through your router. On Linux the service cannot use ports below 1024, so if a camera insists on port 21, forward 21 to 2121 on the router. The passive range must not overlap any other port Timelapse uses; the console refuses to save settings where it does.
- **Behind NAT,** set **Passive address** to your public DNS name or IPv4 address, because PASV replies must contain an address the client can reach. A DNS name is looked up again every minute, so a changing public IP is followed automatically. Clients on the LAN or a VPN (private, loopback and 100.64.0.0/10 addresses) are given the local address instead. `EPSV` replies carry no address and need none of this.
- **Accounts** each upload for one camera. A `.jpg`/`.jpeg` file is checked (JPEG signature, size, timestamp rules) and archived as soon as its upload completes, or as soon as it is renamed to an image name. That supports clients that upload to a temporary name first (Blue Iris's "Use temporary files"). Archived files stay visible in listings for 10 minutes so clients that verify their uploads are satisfied, but nothing can be downloaded. Other files are kept, within a per-account quota, until they are renamed or deleted, and are cleaned up after 24 hours.
- **Blue Iris:** server type *FTP* or *FTPS (auth TLS)*, passive mode, the port above, base folder `/`. SFTP is not supported.
- **Blocking.** By default an address is blocked for an hour after 5 failed logins within 15 minutes, and each repeat within 24 hours doubles the block (up to a week). IPv6 clients are tracked per /64. Blocks survive restarts (`ftp-bans.json`). The **FTP** tab lists blocked addresses and recent failures, and can block or unblock an address by hand. Add your own networks to **Never block** if you like.
- **Logs** go to `Logs/ftp/ftp-yyyy-MM-dd.log` in the data directory, one file per day. Logins, uploads, refusals and blocks are always logged; every command and reply is logged too unless you turn that off. Passwords are never written. When the folder exceeds the size limit (100 MiB by default) the oldest files are deleted, but never the newest two. A single day cannot grow past the limit either: further lines that day are dropped and counted. The **FTP** tab can search and download the logs.

## Configuration

Everything is in `settings.json` in the data directory. The **Site**, **Cameras** and **FTP** sections can be edited in the admin console. **Server** and **Storage** can only be edited in the file, followed by a service restart.

| Setting | Default | |
|---|---|---|
| `Server.HttpPort` | `44456` | Public site over HTTP. `-1` disables it. |
| `Server.HttpsPort` | `44457` | Public site over HTTPS. `-1` disables it. |
| `Server.AdminHttpsPort` | `44458` | Admin console (HTTPS only). `-1` disables it. |
| `Server.PublicBindAddresses`, `AdminBindAddresses` | all | Interfaces to listen on, e.g. `["127.0.0.1"]` when a local reverse proxy is the only client. |
| `Server.AdminAllowedIpRanges` | loopback + private ranges | Who may connect to the admin console. |
| `Server.CertificatePath`, `CertificatePassword` | empty | A `.pfx` certificate for both HTTPS ports. Empty means a self-signed certificate is generated in `tls/`. The file is reloaded automatically when it changes. |
| `Storage.ImageArchivePath` | `<data>/ImageArchive` | Root of the image archive. |
| `Storage.ImageDumpRoot` | `<data>/ImageDump` | Upload folders (for uploads written by other programs) must be inside this. |
| `Storage.ImageCacheMegabytes` | `512` | Memory for cached images and read-ahead. |

**Ports below 1024 on Linux** (for example 80 and 443): after changing the ports in `settings.json`, run `sudo /opt/timelapse/Timelapse install` again (or the install script). The service runs as an unprivileged user, and the installer then grants it the one permission it needs to listen on such ports (`CAP_NET_BIND_SERVICE`) and nothing else. The same applies if you move the FTP port below 1024 in the admin console. If the permission is missing, the log says so.

The data directory is `/var/lib/timelapse` on Linux and `%ProgramData%\Timelapse` on Windows. Set the `TIMELAPSE_DATA_DIR` environment variable to use a different one.

### Behind WebProxy, Cloudflare Tunnel or another reverse proxy

Add the proxy's address (often `127.0.0.1`) to **Trusted proxy addresses** on the admin console's **Site** tab. Without this, every visitor appears to come from the proxy, and IP-restricted cameras will not work as intended. With Cloudflare in front, also enable **Use the CF-Connecting-IP header**. To check the setup, open `/testip` on the public site through the proxy: it shows the address Timelapse sees for you, which should be your own, not the proxy's. Do not expose the admin port through the proxy.

Timelapse deliberately sends no HSTS header and does not compress responses. Leave both to the proxy or to Cloudflare.

## Performance on hard drives

Each camera-day is a single bundle file (`{camera}/{yyyy}/{MM}/{dd}.bdl`), so a day of images can be read sequentially instead of seeking to thousands of small files. When playback starts, the server reads ahead through the day in large sequential chunks, staying ahead of the playback position. While auto-play approaches midnight, the browser asks the server to start reading the next day. Bundle indexes and recently used images are kept in memory, and images are served with long-lived immutable caching, so revisiting a day costs nothing.

Each camera's list of days with images is saved in `cache/days/` in the data directory, so a restart doesn't walk the whole archive. Background rescans every 10 minutes only list the recent months, and uploaded images are added as they arrive. If you delete, move or edit files in the image archive yourself, click **Clear caches** on the admin console's **Status** tab: the memory caches are emptied and every camera's folder is rescanned in the background. A day whose bundle has disappeared is also dropped from the list the first time it is requested.

## Building from source

Requirements: the .NET 10 SDK, and [BPUtil](https://github.com/bp2008/BPUtil) checked out next to this repository (`../BPUtil`). Node.js is not needed. The web clients are plain ES modules embedded as resources.

- Open `Timelapse.slnx` in Visual Studio. To build from the command line, use the project files: BPUtil's .NET Framework target can only be built by Visual Studio's MSBuild.

  ```powershell
  dotnet build Timelapse/Timelapse.csproj
  dotnet test Timelapse.Tests/Timelapse.Tests.csproj
  ```

- `./publish.ps1` runs the tests and writes the release packages plus `SHA256SUMS` to `Releases/<version>/`. Upload all of them to a GitHub release: the Linux install script downloads `Timelapse-linux-<arch>.tar.gz` and `SHA256SUMS` from the latest release.

Source layout: `Timelapse/` holds the application: `Config/`, `Storage/` (bundle archive), `Ingest/`, `Web/` (servers), `Security/`, `wwwroot/` (public client) and `adminroot/` (admin client). `Timelapse.Tests/` holds the unit tests. `TimelapseService/` is the previous .NET Framework version, kept for reference.

Video export is described in [docs/VIDEO-EXPORT.md](docs/VIDEO-EXPORT.md).
