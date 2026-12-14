# Video export design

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
- **Size:** the size of the first image to export, and smaller standard heights with the same shape; also those of the last image if its size differs (a camera's size can change over the years); or a custom width and height (even, 16 to 8192). Only the first and last images are read to find their sizes: the frame list is made from bundle indexes alone, and reading every image's header would cost a disk read per frame. They are read once the count reaches them, from the images kept in the browser or the server (the export reads them again from the HTTP cache).
- **Frame rate:** 1 to 120 fps, default 30.
- **Rate control:**
  - **Target bit rate:** the default scales with size and frame rate, and can be changed. The file size is known in advance.
  - **Constant quality:** a quantizer from 0 to 51 (default 26) given with every frame, the nearest thing WebCodecs has to x264's CRF. Lower is better quality and a bigger file: 6 lower makes the file about twice as big. The file size isn't known in advance. It is offered only where the encoder supports it: hardware encoders usually do, Chrome's software H.264 encoder doesn't.

Before starting, the panel shows the number of images, the video's length, the estimated file size (for a target bit rate) and how much image data will be downloaded, less the images already kept in the browser. Pressing Start export while the images are still being counted queues the export: it starts when the count completes. The button becomes "Cancel queued export" meanwhile, and changing the range also cancels it. While encoding, it also shows the projected file size.

## How it works

1. **List the frames.**
   - `GET /api/cameras/{id}/frames?from=yyyyMMddHHmmss&to=yyyyMMddHHmmss&step=all|hour|day&at=HHmmss` returns the timestamps to export and their approximate total size in bytes.
   - Long ranges come in pages: pass `next` as the next `from`.
   - A page holds at least one day, then stops before 400 days or 20,000 frames.
   - The endpoint answers 404 to clients that are not on the export allow list, or that cannot see the camera.
2. **Fetch and decode.**
   - Images come from the same `/img/` URLs as the viewer, unless they are kept in the browser (see below).
   - A bounded number of images are fetched ahead and decoded with `createImageBitmap`. That number depends on the image size, with about 400 MB of decoded images at most.
   - When exporting every image, the browser asks the server to read each day ahead (`/day/…?warm=`), as playback does.
   - Images that no longer exist repeat the previous image.
   - A failed download is retried 4 times, then the export stops with an error and can be resumed.
3. **Encode.**
   - WebCodecs `VideoEncoder` (hardware where the browser offers it), with H.264 High/Main/Baseline or H.265 Main.
   - The encoder is told at most 30 fps, with the bit rate scaled so each frame gets the same bits. Encoding isn't real time, so the frame rate only feeds the encoder's rate control, and the MP4 file sets the real frame rate. Hardware encoders often refuse large pictures at high frame rates: one tested took 1440p and 4K only up to 30 fps, which left 4K at 120 fps with no H.265 encoder at all. Chrome's software H.264 encoder overshot the bit rate by 75% at 120 fps but hit it within 1% at 30 fps.
   - Because of that, the level the encoder writes fits its 30 fps. When the MP4 is written, the level in the avcC / hvcC record and in its parameter sets (SPS, and VPS for H.265) is raised to what the size and real frame rate need.
   - There are no encoder presets: WebCodecs offers no speed/quality preset, only `latencyMode` (`quality` is used) and a hardware/software preference.
   - Images of a different size are scaled to fit, keeping their shape, centered, with black bars (`FitScaler`). The scaling is a Lanczos-3 filter in a WebGL2 shader, in two passes (rows into a 16-bit float texture, then columns onto the canvas). When reducing, the kernel is widened by the reduction factor, so every source pixel counts; the browser's own "high" smoothing doesn't do that between 50% and 100%, so fine detail aliased and shimmered from frame to frame. It takes about 2–3 ms a frame. Reductions beyond 40 times are halved first, to keep the shader within 257 taps. Without WebGL2 the image is halved (each step averages 2 × 2 pixels) while it is at least twice the target size, and the rest is drawn with the browser's high-quality smoothing.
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
- **Use settings**, which fills in the new-export form with that export's settings (range, images, format, size, frame rate, rate control), to change them and export again. It works for exports of the camera being viewed;
- **Deleted exports:** deleting an export (or all of them) keeps a small record of its settings, without the video, in IndexedDB (`history`). A collapsed list shows these records with **Use settings** and **Forget**, plus **Forget all**. The 50 most recently deleted are kept, and deleting an export whose settings are already listed replaces the older record;
- the storage the exports and kept images use, with the site's total browser storage use and quota;
- **Delete kept images**;
- **Delete all saved exports** (and kept images), which stops a running export and asks for confirmation first.

## Kept images

The browser's own HTTP cache is usually much smaller than an export's images (1.6 GB for 1,709 4K images is common), so exporting the same range twice would download everything again. Instead, downloaded images are kept in IndexedDB (`images`, keyed by camera and timestamp, with running totals in `meta`) and used by later exports.

- On by default; a checkbox in the panel turns it off (stored in `localStorage` as `tl.exportKeepImages`).
- Images stop being kept once the site uses 70% of its storage quota, so they can't crowd out the exports themselves.
- Images are immutable once archived (the same assumption as their `immutable` HTTP caching), so kept copies never need checking.

A dot on the export button means that an export is unfinished.

## Requirements

- A secure context (HTTPS, or `localhost`). Browsers only offer WebCodecs to secure pages, so over plain HTTP the panel explains that HTTPS is needed.
- A browser with WebCodecs `VideoEncoder`: current Chrome, Edge, Firefox or Safari. H.265 encoding depends on the browser and hardware.

## Content Security Policy

- No changes were needed: the export scripts are same-origin modules loaded on demand.
- Encoding runs on the main thread (WebCodecs encodes asynchronously, off that thread), so no `worker-src` is needed.
- Blob URLs are only used for the download link.
