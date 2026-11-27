# Fast Free Video Converter

A free, local video compressor for Windows. Drop in a batch of videos, pick a quality and let it work: everything runs on your own machine, with no uploads, no accounts, no ads and no telemetry.

Built with WPF on .NET 8 and driven by FFmpeg.

## Why this one

Most "video compressor" apps either upload your files to a server, watermark the result, or run one conversion at a time. This one is a small Windows desktop tool that:

- **uses all of your CPU** — several videos are converted in parallel with the cores split between them, and a single video gets every core;
- **uses your GPU when it can** — NVIDIA NVENC, Intel Quick Sync and AMD AMF are detected with a real test encode at startup, with automatic fallback to the CPU (`libx264`);
- **tells you what happened** — each file shows `2.5 MB → 1.3 MB (−46%)` when it finishes, and you can refuse results that would end up bigger than the original;
- **never destroys anything** — output files are always new files (`<name>_compactado.mp4`, numbered if needed), partial files are removed on failure or cancel.

## Features

- **Parallel batch conversion** with per-file progress, live speed and ETA.
- **GPU acceleration** (NVENC / QSV / AMF) with automatic detection and CPU fallback.
- **HDR → SDR tone mapping** using `zscale` + `tonemap` (Hable), also when downscaling.
- **Quick presets** — WhatsApp (720p, 16 MB), Email (8 MB), Archive (CRF 22) and High quality (CRF 18); picking one fills quality, speed and the MB limit, and any manual change goes back to *Custom*.
- **Quality control** by CRF (18 / 22 / 26 / 30) plus speed presets (fast, balanced, best quality), with a **per-file quality** choice that overrides the queue value.
- **Light and dark theme** — pick *Automatic*, *Light* or *Dark* in the header; by default it follows the Windows app theme, title bar included, and switches live while the app is open.
- **Target file size** in MB — computes the video bitrate so the result fits the limit.
- **Before/after comparison** per file and a total for the run; optional *keep the original if the result would be bigger*.
- **Drag & drop** files or whole folders; thumbnails are generated for every item in the queue, and the queue comes back on the next launch.
- **Localized UI in 11 languages**, following the Windows display language, with right-to-left layout for Arabic and Urdu.
- **Version on screen** — the header shows the running build (`v0.0.1`); the full version, including the commit it was built from, is in the tooltip.
- **Remembers your settings** (folder, quality, speed, target size, GPU, keep-original, theme and queue) in `%APPDATA%\FastFreeVideoConverter\settings.json`.
- **Taskbar progress** while converting, flashing taskbar button when the batch ends.
- **Disk space check** before starting, based on the size of the selected files.
- **Clear failure messages** — the last lines of FFmpeg's stderr are shown instead of a bare exit code.
- **Open the result** — finished items get *Open* and *Folder* links (the folder opens with the file selected).
- **Audio** — only the first audio track is kept; when it is already AAC it is copied, not re-encoded.

## How it works

1. **Probe.** Each selected file is inspected with FFmpeg (`-i`) to read duration, resolution, size, color metadata (HDR) and the audio codec. Files without a video stream are reported and skipped.
2. **Plan.** The queue is split between a number of workers equal to `min(cores / 4, 8)`, capped by the number of files; each worker gets `cores / workers` threads, so a single file uses every core.
3. **Convert.** Each worker runs one FFmpeg process at a time with `-progress pipe:1`, so the UI can show percentage, speed (`3.8×`) and a time estimate. Cancelling kills the process tree and deletes the partial file.
4. **Report.** The output is measured and compared with the source; if it would be bigger and the option is on, the new file is removed and the original is kept.

## Requirements

- Windows 10 or 11, x64
- [.NET 8 SDK](https://dotnet.microsoft.com/download) (to build from source)
- **FFmpeg** at `tools\ffmpeg\bin\ffmpeg.exe`, next to the executable

### About the FFmpeg binary

FFmpeg is **not** committed here: the Windows binary is about 158 MB, over GitHub's 100 MB per-file limit. Get a build from [BtbN/FFmpeg-Builds](https://github.com/BtbN/FFmpeg-Builds/releases) (`ffmpeg-master-latest-win64-gpl.zip`) and place it like this:

```
Fast Free Video Converter/
├── VideoCompressor.exe
└── tools/
    └── ffmpeg/
        └── bin/
            └── ffmpeg.exe
```

Without the folder the app still opens and shows the exact path it expects.

The [releases page](https://github.com/fiassink/Fast-Free-Video-Converter/releases) also has `ffmpeg-tools.zip` with this exact layout: extract it into the folder that contains `VideoCompressor.exe` and the `tools` folder appears ready to use.

## Build and run

```bash
git clone https://github.com/fiassink/Fast-Free-Video-Converter.git
cd Fast-Free-Video-Converter
dotnet run --project VideoCompressor/VideoCompressor.csproj
```

## Publish the single executable

```bash
dotnet publish VideoCompressor/VideoCompressor.csproj -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:DebugType=None -p:EnableCompressionInSingleFile=true -o .pub
```

Copy `.pub\VideoCompressor.exe` to the project root and keep the `tools` folder next to it. The result is one ~72 MB self-contained file: no .NET installation needed on the target machine.

## Languages

The UI follows the Windows display language. Supported: **English, Português (Brasil), Español, 中文（简体）, हिन्दी, العربية, Français, বাংলা, Русский, Bahasa Indonesia, اردو** — Arabic and Urdu are rendered right-to-left. Any other system language falls back to **English**.

Translations live in `VideoCompressor/Localization.cs`; every UI string is referenced by a key (`{loc:T AddVideos}` in XAML, `Loc.Get("AddVideos")` in code).

## Output rules

- File name: `<original name>_compactado.mp4`, then `_compactado (2).mp4`, `(3)`… if it exists.
- Existing files are **never** overwritten.
- The output container is always MP4 (H.264 + AAC), which plays on Windows, Android, iOS, smart TVs and browsers.
- Progress goes to 100% only on success; failures and cancellations reset the bar and remove the partial file.

## Project structure

```
VideoCompressor/
├── App.xaml               # theme: colors, cards, buttons, text fields, combo boxes, checkboxes, scroll bars
├── App.xaml.cs            # global exception handler
├── MainWindow.xaml        # layout and the queue item template
├── MainWindow.xaml.cs     # probing, queue, parallel workers, FFmpeg arguments, settings
├── Localization.cs        # 11 language tables + the {loc:T} markup extension
├── Theme.cs               # light/dark palettes applied at runtime
└── Assets/app-icon.ico    # multi-resolution icon (16–256 px)
```

## Troubleshooting

| Symptom | Cause / fix |
| --- | --- |
| "FFmpeg not found" | The `tools` folder is not next to the executable, or the exe was copied alone. |
| "No compatible GPU found" | No NVENC/QSV/AMF device, outdated driver, or the GPU is busy — the app then uses the CPU. |
| A file is skipped when added | No video stream, unreadable duration, or the file is still being written by another program. |
| Result is bigger than the original | The source was already heavily compressed; use a higher CRF (30) or the MB limit, or keep the "keep the original" option on. |
| Windows SmartScreen warning | The executable is not code-signed. Choose "More info → Run anyway". |

## License

The application source is provided as-is for personal and educational use.

The bundled FFmpeg is a **GPLv3** build: if you redistribute an executable together with FFmpeg, that distribution has to comply with the GPL.
