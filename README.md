# Timelapse

A small, self-contained web server that archives the photos your IP cameras upload and presents them as a fast, browsable, auto-playing timelapse.

![The camera overview page](docs/images/overview.jpg)

![The camera viewer](docs/images/viewer.jpg)

## Features

- **Overview page** with the newest image from every camera, refreshed automatically.
- **Camera viewer** with a 24-hour timeline, calendars, smooth auto-play across days (every image, or one per hour or per day), a live mode, zoom and pan, touch gestures and full keyboard control.
- **Video export:** visitors you allow can turn any range into an MP4 file (H.264 or H.265), encoded in their own browser.
- **Built-in upload-only FTP/FTPS server**, or pick up images that another program writes to a folder.
- **Per-camera IP allow-lists** for cameras that shouldn't be public.
- **Admin console** on its own TLS-only port.
- **Built for the public internet:** memory-safe managed code only, a read-only public site, and strict browser security policies. See the [security design](docs/DEVELOPERS.md#security-design).
- **Hard-drive friendly:** each camera-day is one file, read ahead sequentially during playback.
- A single executable for Linux (x64 and ARM64) and Windows. Its only dependency is the .NET 10 runtime.

## Installing

### Linux

On Ubuntu 22.04+, RHEL 8+, Fedora or Amazon Linux 2023 with systemd:

```bash
wget -O timelapse_install.sh https://raw.githubusercontent.com/bp2008/timelapse/master/Timelapse/timelapse_install.sh
chmod u+x timelapse_install.sh
./timelapse_install.sh
```

The script installs the .NET 10 runtime if needed, downloads the latest release and verifies its checksum, and installs a hardened systemd service. Run the same commands again to upgrade. Then get the admin console's address and initial credentials:

```bash
sudo /opt/timelapse/Timelapse admin
```

### Windows

Install the [.NET 10 runtime](https://dotnet.microsoft.com/download/dotnet/10.0), extract `Timelapse-win-x64.zip` from the [latest release](https://github.com/bp2008/timelapse/releases/latest), and run `Timelapse.exe`. Its service manager installs and starts the Windows service, and its **Admin Console** button shows the admin console's address and initial credentials.

### Next steps

Open the admin console (`https://<server>:44458/` by default), add your cameras, and browse to `http://<server>:44456/`. The [user manual](docs/USER-MANUAL.md#first-steps) walks through it.

Upgrading from TimelapseService 0.x? Timelapse 1.x uses the same image archive format, and the admin console can import your old `Config.cfg`. See [Using an existing archive](docs/USER-MANUAL.md#using-an-existing-archive).

## Putting it on the internet

Timelapse can serve HTTPS itself, with a self-signed certificate or a `.pfx` file you provide. For trusted certificates that renew automatically, put a reverse proxy in front of it, such as [WebProxy](https://github.com/bp2008/WebProxy) (which gets Let's Encrypt certificates for you), Caddy, nginx or Cloudflare Tunnel. Then add the proxy to **Trusted proxy addresses** on the admin console's **Site** tab so visitors' real addresses are seen, and keep the admin port off the internet. Details are in [the user manual](docs/USER-MANUAL.md#behind-webproxy-cloudflare-tunnel-or-another-reverse-proxy).

## Documentation

- [User manual](docs/USER-MANUAL.md): installing, viewing, video export, FTP uploads, the admin console, configuration and the command line.
- [Developers](docs/DEVELOPERS.md): security design, storage, building and releasing.
- [Video export design](docs/VIDEO-EXPORT.md).

## License

[GPL-3.0](LICENSE)
