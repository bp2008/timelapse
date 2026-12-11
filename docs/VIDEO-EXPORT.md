# Video export: notes for a future version

The old TimelapseService had a local-only `/TimelapseAPI/MP4` endpoint that rendered a range of archived frames into an MP4 file. It was rarely used and is **not implemented** in version 1.0. These notes record the intended direction so that the feature can be added without weakening the server's security.

## Goals

- **Admin console only.** The public site stays read-only and cheap to serve, so a visitor cannot make the server do expensive work.
- **No ffmpeg, x264 or other native encoder on the server.** Native media code is a large memory-unsafe attack surface, and keeping it out is one of the main reasons for this rewrite.
- **The server keeps doing what it already does:** stream stored JPEG bytes. Decoding and encoding happen in the admin's browser.

## Proposed design: encode in the browser with WebCodecs

1. **Choose a range.** In the admin console, pick a camera, a start and end time (reusing the public viewer's calendar and timeline), an output frame rate, and optionally every Nth frame or a crop or scale.
2. **Fetch the frames.** The browser loads frames through the admin server's existing `/img/{camera}/{timestamp}.jpg` route. The server's bundle read-ahead already makes this sequential on hard drives. A new admin route, e.g. `GET /api/frames/{camera}?from=…&to=…`, would return the list of timestamps (the same data as the public `/day/` listing, across several days).
3. **Decode.** `createImageBitmap(blob)` or WebCodecs `ImageDecoder` decodes each JPEG in the browser. A bounded queue limits memory use: fetch ahead about 30 frames, and stop fetching while the encoder's `encodeQueueSize` is high.
4. **Encode.** WebCodecs `VideoEncoder` with H.264 (`avc1.640028` or similar; check with `VideoEncoder.isConfigSupported`), falling back to VP9 or AV1. Hardware encoding is used automatically where the browser offers it. Each frame is a `new VideoFrame(bitmap, { timestamp: i * 1e6 / fps })`, with a keyframe every few seconds.
5. **Mux.** WebCodecs produces raw encoded chunks, which then need an MP4 (or WebM) container. Options:
   - A small vendored, dependency-free muxer such as *mp4-muxer* or *webm-muxer* (MIT licensed, about 30 KB, no native code). It would be checked into `adminroot/` and pinned, not loaded from a CDN, because the strict CSP forbids remote scripts.
   - Or a minimal fragmented-MP4 writer of our own (`ftyp`/`moov`/`moof`/`mdat`), roughly 300 lines.
6. **Save.** Write the result with `showSaveFilePicker()` streaming where available (Chromium), so long videos never sit fully in memory. Otherwise build a `Blob` and download it through an object URL.
7. **Progress and cancel.** Show frames done out of total, an estimated time remaining, and a Cancel button that aborts outstanding fetches and closes the encoder.

### Optional overlays

Overlays such as a timestamp or temperature can be drawn onto an `OffscreenCanvas` before the `VideoFrame` is created. This is the same place where crop and scale would happen.

### Server changes needed

- One admin-only route that lists the frames in a time range, capped (e.g. at 100,000 frames) and paged.
- Optionally, a bulk route that streams many frames in one response, to cut down on request overhead. Plain `/img/` requests over keep-alive are probably fast enough.
- No new dependencies.

### CSP note

The admin CSP (`script-src 'self'`) already allows a vendored muxer module. WebCodecs needs no CSP changes. If the encoder ever moves into a Worker, add `worker-src 'self'`.

## Rejected alternatives

- **Server-side ffmpeg.** This is what the old version effectively did through x264net. It is a native code attack surface, and it is also a heavy CPU load on the server.
- **MJPEG-in-AVI written on the server.** It needs no encoder, but the files are huge and many players handle them poorly.
- **A managed H.264 encoder.** None of production quality exists, and writing one is far outside this project's scope.
