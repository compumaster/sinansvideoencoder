# Sinan’s Video Encoder

A Windows desktop app for batch video resizing and stabilization. Drop files from Explorer onto a preset to queue them. Edit the existing drop zones or add your own with 4K, 1440p, 1080p, or 720p, High, Medium-high, or Medium quality, and optional two-pass stabilization.

The app saves verified 10-bit HEVC copies next to their sources without overwriting existing files. It retains aspect ratio and does not upscale smaller inputs. It uses NVIDIA NVENC when available and falls back to CPU encoding. The queue survives restarts; you can pause it, cancel jobs, or retry them.

**Delete original** starts off every time the app opens. Turning it on requires confirmation and permanently deletes eligible originals only after verification. If the app can't preserve required tracks or verify the replacement, it keeps the original. Some container-specific tracks, such as Apple's timed metadata, may not be included in the exported copy. Queue state and logs are stored locally under `data/` and can contain source paths.

## Build and run

On Windows x64, install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). Run the following from the repository root in PowerShell:

```powershell
.\build.ps1
.\dist\win-x64\SinansVideoEncoder.exe
```

The script downloads a pinned, SHA-256-verified FFmpeg archive and builds a self-contained app under `dist\win-x64`. Copy the whole output folder to move the app. No separate .NET runtime or FFmpeg installation is required to run it. To build again without replacing an existing folder, use `-OutputDirectory` with a new path.

## Third-party software

The build script fetches the [Gyan FFmpeg 8.1.1 Essentials build](https://github.com/GyanD/codexffmpeg/releases/tag/8.1.1), licensed under GPLv3. It includes FFmpeg and ffprobe as separate executables, along with the upstream license and build information under `tools/ffmpeg/`. The repository does not redistribute those binaries. If you redistribute a portable package, comply with [FFmpeg’s licensing terms](https://ffmpeg.org/legal.html), including the applicable corresponding-source requirements for the exact build you ship.
