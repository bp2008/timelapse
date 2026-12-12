# Video export

Visitors whose address is on the **Video export** allow list (admin console, Site tab) get an **Export video** button in the camera viewer (key `E`). The list is empty by default, so no one can export until the admin adds addresses or ranges. Everyone is `0.0.0.0/0` and `::/0`.

The visitor's browser downloads every image in the chosen range and encodes the MP4 file itself. The server does no video work at all.

## Why the browser does the encoding

- **No ffmpeg, x264 or other native encoder on the server.** Native media code is a large memory-unsafe attack surface, and keeping it out is one of the main reasons for this rewrite.
- **The server keeps doing what it already does:** it lists frames and serves stored JPEG bytes. An export costs the server about as much as playing the same images in the viewer: bandwidth and disk reads, but no CPU-heavy work. That cost is still why export is opt-in by address.

## What the visitor chooses

- **Start and end:** date and time fields, each with an "Image on screen" button that copies the time of the image the viewer shows.
- **Images:**
  - every image;
  - one per hour, the nearest to the start's minutes and seconds past the hour;
  - one per day, the nearest to a chosen time of day.
  These are the same rules as the viewer's hourly and daily playback. They are implemented in `FrameSelection` (C#) and `viewer.js`.
- **Format:** H.264 or H.265. H.265 is offered only if the browser can encode it.
- **Size:** the camera's own size, or a smaller standard height.
- **Frame rate:** 1 to 120 fps, default 30.
- **Bit rate:** the default scales with size and frame rate, and can be changed.

Before starting, the panel shows the number of images, the video's length, the estimated file size and how much image data will be downloaded.

## How it works

1. **List the frames.**
   - `GET /api/cameras/{id}/frames?from=yyyyMMddHHmmss&to=yyyyMMddHHmmss&step=all|hour|day&at=HHmmss` returns the timestamps to export and their approximate total size in bytes.
   - Long ranges come in pages: pass `next` as the next `from`.
   - A page holds at least one day, then stops before 400 days or 20,000 frames.
   - The endpoint answers 404 to clients that are not on the export allow list, or that cannot see the camera.
2. **Fetch and decode.**
   - Images come from the same `/img/` URLs as the viewer.
   - A bounded number of images are fetched ahead and decoded with `createImageBitmap`. That number depends on the image size, with about 400 MB of decoded images at most.
   - When exporting every image, the browser asks the server to read each day ahead (`/day/…?warm=`), as playback does.
   - Images that no longer exist repeat the previous image.
   - A failed download is retried 4 times, then the export stops with an error and can be resumed.
3. **Encode.**
   - WebCodecs `VideoEncoder` (hardware where the browser offers it), with H.264 High/Main/Baseline or H.265 Main. The level is chosen from the size and frame rate.
   - Images of a different size are scaled to fit, with black bars, on an `OffscreenCanvas`.
   - There is no throttling: the export runs as fast as downloading, decoding and encoding allow. The panel shows the encoding rate in frames per second, the percentage done and the time left.
4. **Save as it goes.**
   - A key frame is forced every 2 seconds of video.
   - Each run of samples from one key frame to the next is stored in IndexedDB as a *segment* (a Blob plus its sample sizes, key flags and frame numbers). The job's progress is saved in the same transaction.
   - Pausing flushes the encoder and saves everything. Closing or reloading the page loses at most the samples since the last key frame.
   - Resuming starts a new encoder at the first unsaved frame, with a key frame.
   - A Web Lock per job keeps two tabs from running the same export.
5. **Write the MP4.**
   - `mp4.js` builds `ftyp` and `moov` (sample tables, with `co64` and a 64-bit `mdat` beyond 4 GB) from the stored segment metadata.
   - The file is a Blob of that header followed by the stored segment Blobs, so even very long videos are assembled without being read into memory.
   - Each segment is one MP4 chunk.
   - If a resumed encoder produces different codec parameters (e.g. hardware vs. software encoder), the file gets one sample description per variant.
   - The download starts when the export finishes, and can be repeated from the list.

## Managing saved exports

The panel lists every saved export of every camera:

- its range, images, format and status (running, paused, interrupted, running in another tab, failed, done);
- **Resume**, **Pause**, **Download** and **Delete** buttons;
- the storage the exports use, with the site's total browser storage use and quota;
- **Delete all saved exports**, which stops a running export and asks for confirmation first.

A dot on the export button means that an export is unfinished.

## Requirements

- A secure context (HTTPS, or `localhost`). Browsers only offer WebCodecs to secure pages, so over plain HTTP the panel explains that HTTPS is needed.
- A browser with WebCodecs `VideoEncoder`: current Chrome, Edge, Firefox or Safari. H.265 encoding depends on the browser and hardware.

## Content Security Policy

- No changes were needed: the export scripts are same-origin modules loaded on demand.
- Encoding runs on the main thread (WebCodecs encodes asynchronously, off that thread), so no `worker-src` is needed.
- Blob URLs are only used for the download link.
