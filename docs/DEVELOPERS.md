# Timelapse for developers and administrators

How Timelapse is built and why: its security design, its storage format, and how to build and release it. For installing and using it, see the [user manual](USER-MANUAL.md).

- [Security design](#security-design)
- [Storage and performance](#storage-and-performance)
- [Video export](#video-export)
- [Building from source](#building-from-source)
- [Releasing](#releasing)
- [Source layout](#source-layout)

Timelapse 1.x is a rewrite of the original TimelapseService (.NET Framework, versions 0.x). It reads and writes the same image archive format.

## Security design

Timelapse is meant to sit on the public internet, so it keeps its attack surface small:

- **Memory-safe code only.** The app is all managed C#: the BPUtil web server plus the .NET base class library. It has no third-party NuGet packages and no native libraries of its own. BPUtil brings in a few Microsoft `System.*` packages, such as `System.Drawing.Common` and `System.Management`, but Timelapse never calls them. There is no image decoding (JPEGs are stored and served as opaque bytes) and no response compression. Video export is encoded in the visitor's browser, so the server has no video code either.
- **The public site is read-only.** It accepts only `GET` and `HEAD` requests, routes only a fixed set of URL shapes, and has no login. Cameras that are hidden or blocked for your address return the same 404 as cameras that don't exist.
- **The admin console is separate.** It runs on its own port, over TLS only (a plain HTTP request to that port only gets a redirect to HTTPS), and by default accepts connections only from loopback and private-network addresses. Proxy headers are never consulted for that check. It uses PBKDF2 password hashing, login throttling, `__Host-` cookies with `SameSite=Strict`, CSRF tokens, and Origin/Fetch-Metadata checks.
- **Strict browser policies.** Both sites use a strict Content-Security-Policy (no inline script or style), `X-Frame-Options: DENY`, `nosniff`, `Cross-Origin-Opener-Policy`, and a minimal `Permissions-Policy`. The web clients are plain JavaScript with no third-party code and are embedded in the executable.
- **Network, TLS and file paths are set only in the settings file.** The web interface cannot change them.
- **The program directory is never written.** Settings, logs and the self-signed certificate go in the data directory, which is owner-only on Linux. On Linux the systemd unit runs as an unprivileged user with an extensive sandbox (`ProtectSystem=strict`, no capabilities beyond `CAP_NET_BIND_SERVICE` when a port below 1024 needs it, `NoNewPrivileges`, and more).
- **The FTP server only accepts uploads.** It has no downloads, no active mode (so no FTP bounce), no SFTP, and no `SITE` commands. Each account is confined to its own staging folder (paths are resolved virtually, and Windows device names, `..` escapes and links are refused). Data connections are only accepted from the address that opened the control connection. Bytes pipelined after `AUTH TLS` close the connection, which prevents STARTTLS command injection. Accounts can require TLS (refused before the password is sent) and can be limited to certain addresses. Failed logins are slowed down, and repeat offenders are blocked with escalating durations. Passwords use PBKDF2 and are never logged. Files are size- and quota-limited and must be JPEGs to be archived.
- **Spoofed client addresses are not believed.** `X-Forwarded-For` counts only from proxies you list as trusted, and it is read right to left, so clients cannot fake their address.
- **No HSTS and no compression.** Both are left to a reverse proxy in front, if there is one.

## Storage and performance

Each camera-day is a single bundle file (`{camera}/{yyyy}/{MM}/{dd}.bdl`), so a day of images can be read sequentially instead of seeking to thousands of small files. When playback starts, the server reads ahead through the day in large sequential chunks, staying ahead of the playback position. While auto-play approaches midnight, the browser asks the server to start reading the next day. Bundle indexes and recently used images are kept in memory, and images are served with long-lived immutable caching, so revisiting a day costs nothing.

Each camera's list of days with images is saved in `cache/days/` in the data directory, so a restart doesn't walk the whole archive. Background rescans every 10 minutes only list the recent months, and uploaded images are added as they arrive. **Clear caches** on the admin console's Status tab empties the memory caches and rescans every camera's folder. A day whose bundle has disappeared is dropped from the list the first time it is requested.

When the image archive is on a network share or a separate disk that goes offline, every bundle looks deleted, and an unmounted share leaves an empty mount point. So the archive folder must exist and list at least one entry before any day is dropped. While it can't be read, rescans are skipped (a skipped full rescan runs once it is back), no day is forgotten, the overview keeps showing the newest images it knew, and images that can't be read get a 503. The Status tab says so, and the log records when the outage started and ended.

No upload is deleted before it is safely in the archive (written and flushed). Folder uploads stay in their upload folder until then. An FTP upload that can't be archived goes to `PendingUploads/{camera}/` in the data directory, under its archive key as the file name, and the ingest loop archives it once the archive can be written. If even that fails, it stays in the FTP staging folder, where housekeeping (every 2 minutes, and 30 seconds after startup) hands any image older than 2 minutes to the ingestor again; this also covers a restart in the middle of archiving. An image whose timestamp is already in the bundle is reported as a duplicate and its source deleted. The only time an unarchived image is deleted is when the disk holding it has less than 1 GiB free (`Ingest/FreeSpace.cs`): the oldest go first. A missing archive folder outside the data directory is created only if its parent is not empty, because an unmounted share leaves an empty mount point.

Bundles repair themselves. An append overwrites the old index with the new items and a new index, so a crash midway leaves an index that doesn't parse. The bundle is then scanned item by item. Bytes that aren't an item (the old index, or damage) are skipped by searching for the next well-formed image item. A last image whose JPEG end marker is missing was cut short, so it is left out of the index, and a good copy can be archived again under the same key. The repair writes a new index at the end of the file, never truncating or overwriting anything. It runs in the background as soon as a damaged bundle is read, or as part of the next append to it, and it is logged.

## Video export

The browser encodes exports with WebCodecs and writes the MP4 file itself; the server only lists frames and serves stored images. The design (frame selection, encoder settings, resumable storage in IndexedDB, the MP4 writer) is described in [VIDEO-EXPORT.md](VIDEO-EXPORT.md).

## Building from source

Requirements: the .NET 10 SDK, and [BPUtil](https://github.com/bp2008/BPUtil) checked out next to this repository (`../BPUtil`). Node.js is not needed. The web clients are plain ES modules embedded as resources.

Open `Timelapse.slnx` in Visual Studio. To build from the command line, use the project files: BPUtil's .NET Framework target can only be built by Visual Studio's MSBuild.

```powershell
dotnet build Timelapse/Timelapse.csproj
dotnet test Timelapse.Tests/Timelapse.Tests.csproj
```

`Timelapse.exe run` runs the server in the foreground. Set `TIMELAPSE_DATA_DIR` to use a test data directory instead of `%ProgramData%\Timelapse`. The web assets are embedded, so a running server must be stopped before rebuilding.

## Releasing

1. Set `<Version>`, `<FileVersion>` and `<AssemblyVersion>` in `Timelapse/Timelapse.csproj`.
2. Run `./publish.ps1`. It runs the tests and writes the release packages (`Timelapse-linux-x64.tar.gz`, `Timelapse-linux-arm64.tar.gz`, `Timelapse-win-x64.zip`) plus `SHA256SUMS` to `Releases/<version>/`.
3. Upload all of them to a GitHub release. The Linux install script downloads `Timelapse-linux-<arch>.tar.gz` and `SHA256SUMS` from the latest release (pre-releases are skipped).

## Source layout

- `Timelapse/`: the application.
  - `Config/`: settings, validation, the 0.x `Config.cfg` importer.
  - `Storage/`: the bundle archive and its caches.
  - `Ingest/`: archiving images from upload folders.
  - `Ftp/`: the upload-only FTP server.
  - `Web/`: the public and admin web servers, admin sessions, certificates.
  - `Security/`: password hashing, client addresses and IP ranges.
  - `wwwroot/`: the public web client. `adminroot/`: the admin web client.
- `Timelapse.Tests/`: unit tests.
- `TimelapseService/`: the previous .NET Framework version, kept for reference.
- `docs/`: the user manual, this document, and design notes.
