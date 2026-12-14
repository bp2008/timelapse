# Timelapse user manual

- [Installing](#installing)
- [First steps](#first-steps)
- [Viewing cameras](#viewing-cameras)
- [Video export](#video-export)
- [FTP uploads](#ftp-uploads)
- [Admin console](#admin-console)
- [Configuration](#configuration)
- [Command line](#command-line)

## Installing

### Linux

On Ubuntu 22.04+, RHEL 8+, Fedora or Amazon Linux 2023 with systemd:

```bash
wget -O timelapse_install.sh https://raw.githubusercontent.com/bp2008/timelapse/master/Timelapse/timelapse_install.sh
chmod u+x timelapse_install.sh
./timelapse_install.sh
```

The script does the following:

1. Installs the .NET 10 runtime from your distribution's packages if needed.
2. Downloads the latest release for your CPU and verifies its SHA-256 checksum.
3. Runs `Timelapse install`, which copies the program to `/opt/timelapse/`, creates the `timelapse` system user and a hardened systemd service, and starts it.

Data lives in `/var/lib/timelapse/`.

- **Upgrade:** run the same commands again. `-O` replaces a previously downloaded script instead of saving the new one as `timelapse_install.sh.1`. `./timelapse_install.sh -i` installs or upgrades without the menu.
- **Uninstall:** `./timelapse_install.sh -u` removes the service but keeps your data.
- **By hand, on other systems:** install the .NET 10 runtime, extract `Timelapse-linux-x64.tar.gz` (or `-arm64`), and run `sudo ./Timelapse install`.

### Windows

Extract `Timelapse-win-x64.zip` and run `Timelapse.exe`. It needs the .NET 10 runtime. It opens BPUtil's service manager, where you can install, start and stop the Windows service. The **Admin Console** button there shows the admin address and initial credentials. Data lives in `%ProgramData%\Timelapse\`.

## First steps

1. Open the admin console at `https://<server>:44458/`. The certificate is self-signed by default, so your browser will warn you once. Log in with the credentials from `sudo /opt/timelapse/Timelapse admin` (on Windows, the service manager's **Admin Console** button; they are also stored in `initial-admin-password.txt` in the data directory). Then change the password on the **Account** tab.
2. Add cameras on the **Cameras** tab, or import a 0.x configuration with **Import old Config.cfg…** (or `Timelapse importlegacy /path/to/Config.cfg`). The importer never imports user accounts or passwords.
3. Get the images in, in either of two ways:
   - **Built-in FTP server:** on the **FTP** tab, turn the server on and add an account for each camera (see [FTP uploads](#ftp-uploads)).
   - **Another FTP server, or any program that writes files:** set the camera's **Upload folder**, then have the camera upload to `<ImageDumpRoot>/<upload folder>`. New files are filed into the archive every 15 seconds, and deleted once they are in it. While the archive can't be written, they stay where they are.
4. Browse to `http://<server>:44456/`.

### Using an existing archive

Timelapse 1.x reads and writes the same image archive format as 0.x. Set `Storage.ImageArchivePath` in `settings.json` to the old `ImageArchive` folder (the one containing a folder per camera ID), then restart. Camera IDs must match the existing folder names, which the importer preserves (lowercased).

On Linux, make sure the `timelapse` user can read and write the archive and upload folders. When either one lies outside `/var/lib/timelapse`, `Timelapse install` adds it to the service's `ReadWritePaths`. Re-run `install` after changing those paths.

## Viewing cameras

The **overview page** shows the newest image from every listed camera, refreshed automatically. Click a camera to open the viewer.

The **camera viewer**:

- **Timeline:** the bar at the bottom covers the day shown. Click or drag it to move through the day.
- **Calendars:** the date button opens a month calendar, and the year button in it (or `Y`) shows the whole year. Only days with images can be picked, and the month arrows skip months without images.
- **Live:** the **Live** button jumps to the newest image, and new uploads then appear as they arrive.
- **Auto-play** runs at 0.5 to 60 images per second and carries on across midnight without stalling. The selector next to the speed chooses which images are shown:
  - **All images**;
  - **Hourly:** one image per hour, the nearest to the minutes and seconds past the hour of the image playback started from;
  - **Daily:** one image per day, the nearest to the time of day of the image playback started from.
- **Zoom and pan** with the mouse wheel, by dragging, by pinching, or by double-tapping. Swipe to step between images on touch screens.
- **Download** saves the image on screen, and **Full screen** fills the screen.

### Keyboard shortcuts

Press `?` in the viewer to see these.

| Key | Action |
|---|---|
| Space | Play / pause |
| ← → | Previous / next image (Shift: 10 images) |
| ↑ ↓ | Previous / next day, same time |
| Home / End | First / last image of the day |
| L | Newest image |
| [ ] | Slower / faster |
| S | Play all images / hourly / daily |
| C | Calendar |
| Y | Whole-year calendar |
| + − 0 | Zoom in / out / reset |
| F | Full screen |
| E | Export video (where allowed) |

## Video export

Visitors can make an MP4 timelapse video from a range of images. Their browser downloads the images and encodes the video itself; the server does no video work.

### Turning it on

Export is off until you list who may use it: on the admin console's **Site** tab, add addresses or ranges under **Video export** (for example `192.168.0.0/16` for your LAN; `0.0.0.0/0` and `::/0` mean everyone). Only those visitors see the **Export video** button, and only for cameras they can see.

An export costs the server about as much as playing the same images in the viewer: bandwidth and disk reads, but no heavy processing. On a public site, that's the reason to keep the list short.

Browsers only offer video encoding on secure pages, so export needs the site over **HTTPS** (or `localhost`). Over plain HTTP the panel says so.

### Making an export

Press **Export video** (`E`) in the viewer. The panel stays open beside the image, so you can browse to the images you want.

- **Start** and **End:** type a date and time, or press **Image on screen** to use the image the viewer shows.
- **Images:** every image, one per hour, or one per day at a time of day you choose (the same rules as hourly and daily playback).
- **Format:** H.264, or H.265 where the browser can encode it. H.265 makes smaller files for the same quality, but some older devices can't play it.
- **Size:** the size of the start image, or a smaller standard height with the same shape, or **Custom** to type a width and height (even numbers, 16 to 8192). A camera's image size can change over the years: if the end image's size differs from the start image's, its sizes are offered too. Images whose size differs from the video's are scaled to fit with a high-quality (Lanczos) filter, keeping their shape, and centered, with black bars where the shapes differ.
- **Frame rate:** 1 to 120 frames per second (default 30).
- **Rate control:**
  - **Target bit rate:** the encoder aims for this average bit rate (Mbit/s), so the file size is known in advance. The default follows the size and frame rate.
  - **Constant quality:** every image gets the same quality, a number from 0 to 51 (default 26). Lower numbers mean better quality and bigger files; 6 lower makes the file about twice as big, and 20 is very high quality. The file size isn't known in advance. It is offered where the browser's encoder supports it (usually when it uses the graphics hardware).

Before you start, the panel shows the number of images, the video's length, the file size (for a target bit rate) and how much image data will be downloaded. Counting the images of a long range can take a while; you can press **Start export** before the count is done, and the export starts as soon as it is (press **Cancel queued export** to change your mind, or change the range, which cancels it too). While it encodes, it shows the encoding speed in frames per second, the percentage done, the time left and the expected file size. The file downloads automatically when the export is done.

### Saved exports

Exports are saved in the browser as they are made, so you can **Pause** and **Resume** them, or close the page and resume later; at most the last 2 seconds of video are redone. The **Saved exports** list shows every export of every camera:

- **Download** saves a finished export's file again.
- **Use settings** fills in the form with that export's settings, so you can change something and export again. It works for exports of the camera you're viewing.
- **Delete** removes the export and its video. Its settings stay under **Deleted exports** (the 50 most recent), where **Use settings** works too.
- A dot on the export button means that an export is unfinished.

The list also shows the browser storage the exports use. **Delete all saved exports** stops and deletes them all.

**Kept images:** downloaded images are kept in the browser, so exporting the same images again (in another format, size or frame rate) doesn't download them again; the estimate says how many are kept. The checkbox under **Saved exports** turns this off, and **Delete kept images** frees the space. Images stop being kept once the site uses 70% of its browser storage.

### Browsers

Current Chrome and Edge are tested. Firefox and Safari have the same video encoding interface but are untested. Which formats, sizes and frame rates the hardware encoder accepts depends on the browser and graphics hardware; when an option isn't available, the panel says so.

## FTP uploads

The built-in server is off by default. Turn it on and configure it on the admin console's **FTP** tab.

- **Ports.** The control port defaults to 2121. Each passive port (default range 50000–50009) carries one transfer at a time per client address, so the size of the range is also the number of simultaneous transfers one address can make. Forward the control port and the whole passive range through your router. On Linux the service cannot use ports below 1024 unless you re-run `install` (see [Configuration](#configuration)), so if a camera insists on port 21, you can also forward 21 to 2121 on the router. The passive range must not overlap any other port Timelapse uses; the console refuses to save settings where it does.
- **Behind NAT,** set **Passive address** to your public DNS name or IPv4 address, because PASV replies must contain an address the client can reach. A DNS name is looked up again every minute, so a changing public IP is followed automatically. Clients on the LAN or a VPN (private, loopback and 100.64.0.0/10 addresses) are given the local address instead. `EPSV` replies carry no address and need none of this.
- **Accounts** each upload for one camera. A `.jpg`/`.jpeg` file is checked (JPEG signature, size, timestamp rules) and archived as soon as its upload completes, or as soon as it is renamed to an image name. That supports clients that upload to a temporary name first (Blue Iris's "Use temporary files"). Archived files stay visible in listings for 10 minutes so clients that verify their uploads are satisfied, but nothing can be downloaded. Other files are kept, within a per-account quota, until they are renamed or deleted, and are cleaned up after 24 hours.
- **Uploads are not lost when the archive is unavailable.** If the image archive can't be written (for example a network share that is offline), the upload is still accepted and kept on the local disk, in `PendingUploads/` in the data directory, and archived automatically once the archive works again. The Status tab shows how many images are waiting. Timelapse creates a missing archive folder outside the data directory only if the folder it goes in is not empty, so images can't end up on the local disk under an unmounted share's mount point. If Timelapse stops while an upload is being archived, the image is archived within a few minutes of the next start. Waiting images are deleted only when the disk holding them has less than 1 GB free, oldest first. The same goes for images in upload folders.
- **Blue Iris:** server type *FTP* or *FTPS (auth TLS)*, passive mode, the port above, base folder `/`. SFTP is not supported.
- **Blocking.** By default an address is blocked for an hour after 5 failed logins within 15 minutes, and each repeat within 24 hours doubles the block (up to a week). IPv6 clients are tracked per /64. Blocks survive restarts (`ftp-bans.json`). The **FTP** tab lists blocked addresses and recent failures, and can block or unblock an address by hand. Add your own networks to **Never block** if you like.
- **Logs** go to `Logs/ftp/ftp-yyyy-MM-dd.log` in the data directory, one file per day. Logins, uploads, refusals and blocks are always logged; every command and reply is logged too unless you turn that off. Passwords are never written. When the folder exceeds the size limit (100 MiB by default) the oldest files are deleted, but never the newest two. A single day cannot grow past the limit either: further lines that day are dropped and counted. The **FTP** tab can search and download the logs.

## Admin console

The admin console runs on its own port over HTTPS only, and by default accepts connections only from loopback and private-network addresses.

- **Status:** each camera's newest image and upload health, server information, and **Clear caches**. Click Clear caches after deleting, moving or editing files in the image archive yourself: the memory caches are emptied and every camera's folder is rescanned in the background. If the image archive is offline (for example a network share whose server is down), the Status tab says so; Timelapse then keeps its day lists as they are and rescans once the archive is back, so there is no need to clear caches afterwards.
- **Cameras:** add, edit and remove cameras, and import a 0.x `Config.cfg`. Per camera:
  - **Visible** and **Listed:** whether the camera can be viewed at all, and whether it appears on the overview page.
  - **Stale after:** how many hours without a new image before the camera is shown as offline.
  - **Allowed client addresses:** if not empty, only these addresses can see the camera. Everyone else gets a 404, exactly as if the camera did not exist.
  - **Upload folder:** for uploads written by another program.
- **FTP:** the built-in FTP server, its accounts, blocked addresses and logs.
- **Site:** the site's title, trusted proxies, and the video export allow list.
- **Account:** the admin password.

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

Add the proxy's address (often `127.0.0.1`) to **Trusted proxy addresses** on the admin console's **Site** tab. Without this, every visitor appears to come from the proxy, and IP-restricted cameras and video export will not work as intended. With Cloudflare in front, also enable **Use the CF-Connecting-IP header**. To check the setup, open `/testip` on the public site through the proxy: it shows the address Timelapse sees for you, which should be your own, not the proxy's. Do not expose the admin port through the proxy.

Timelapse deliberately sends no HSTS header and does not compress responses. Leave both to the proxy or to Cloudflare.

## Command line

On Linux, run these with `sudo /opt/timelapse/Timelapse`; on Windows, with `Timelapse.exe`.

| Command | |
|---|---|
| `admin` | Shows the admin console's address and the initial credentials. |
| `resetpassword` | Sets a new random admin password. |
| `cmd` | Interactive menu: status, start, stop, restart, and more. |
| `install` | Installs or updates the service (Linux). |
| `importlegacy <Config.cfg>` | Imports cameras from a 0.x configuration. |
| `run` | Runs the server in the foreground. |
| `help` | Lists all commands. |
