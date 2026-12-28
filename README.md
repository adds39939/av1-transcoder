# AV1 transcoder

Shrinks a video library by converting it to AV1, often to less than half the size. It runs in Docker on Windows or Linux, on an Nvidia graphics card or the CPU, and has a web page that shows what it's doing.

- Keeps HDR10, HDR10+ and Dolby Vision, and every audio track, subtitle, chapter and font
- [Checks](#checks) each new file against the original before replacing anything
- Converts what you drop into a folder, and works through the library you already have

> [!IMPORTANT]
> It replaces files in your library. The originals go to a `_done` folder, and **the oldest are deleted once they add up to 150 GB**. Try it on a few files first, and change [`KEEP_ORIGINALS_GB`](#settings) if you want to keep more.

## Install

You need two folders:

- **Your library**, with at least one folder inside it, such as `Movies` or `TV`.
- **A transcode folder** for new files, originals and work in progress. Any empty folder will do, on a drive with plenty of space.

An Nvidia card needs to be an RTX 40 series or newer, because older ones can't encode AV1.

### Windows

Install the latest [Nvidia driver](https://www.nvidia.com/drivers) in Windows. Don't install one inside WSL.

**1. Set up Docker in WSL.** Skip this if `wsl docker compose version` already works in PowerShell. Otherwise, run this in PowerShell and restart if it asks you to:

```powershell
wsl --install
```

Then open Ubuntu from the Start menu and run:

```bash
curl -fsSL https://get.docker.com | sudo sh
sudo usermod -aG docker $USER
```

**2. Keep WSL running.** Windows normally closes WSL shortly after its last window, and Docker with it. Docker Desktop doesn't need this step. In PowerShell:

```powershell
wsl --update
notepad $HOME\.wslconfig
```

Add these lines, save, and run `wsl --shutdown`:

```ini
[general]
instanceIdleTimeout=-1

[wsl2]
vmIdleTimeout=-1
```

**3. Download and start it.** In PowerShell, type `wsl ~` to get a Linux prompt, then paste this:

```bash
curl -L https://github.com/adds39939/av1-transcoder/releases/latest/download/av1-transcoder.tar.gz | tar xz
cd av1-transcoder
cat > .env <<'EOF'
COMPOSE_FILE=docker-compose.yml:docker-compose.windows.yml
MEDIA_DIR=/mnt/d/Media
TRANSCODE_DIR=/mnt/d/Transcode
EOF
nano .env
```

Change the two folders to yours. `D:\Media` is written as `/mnt/d/Media`. Save with Ctrl+O and Enter, close with Ctrl+X, then:

```bash
docker compose up -d
```

After restarting Windows, open WSL once to start it again.

### Linux

Install [Docker](https://docs.docker.com/engine/install/) and the [Nvidia Container Toolkit](https://docs.nvidia.com/datacenter/cloud-native/container-toolkit/latest/install-guide.html), then:

```bash
curl -L https://github.com/adds39939/av1-transcoder/releases/latest/download/av1-transcoder.tar.gz | tar xz
cd av1-transcoder
cat > .env <<EOF
COMPOSE_FILE=docker-compose.yml:docker-compose.nvidia.yml
MEDIA_DIR=/path/to/library
TRANSCODE_DIR=/path/to/transcode
PUID=$(id -u)
PGID=$(id -g)
EOF
nano .env
```

Change the two folders to yours, and start it:

```bash
docker compose up -d
```

### Without an Nvidia card

Leave the `COMPOSE_FILE` line out of `.env`. The CPU gives the same quality, but a film can take hours.

### Check that it works

The first start takes a while, because it builds everything. Then open **http://localhost:8095**, and check which encoder it uses:

```bash
docker compose logs transcoder | grep encoder:
```

It should say `encoder: GPU`. If the card can't be used, it says `CPU`, and the web page shows why.

## Use

### New files

Copy them into the transcode folder, using the same folders as your library. `Transcode\Movies\Film.mkv` ends up as `Media\Movies\Film.mkv`. It starts once a file hasn't changed for a minute. Subtitles and other files are moved along with the videos.

### The library you already have

Create `library.txt` in the transcode folder, with one folder or video from your library per line:

```
TV/My Show
Movies/Some Film (2020).mkv
```

They're converted from top to bottom. Each original stays where it is until the new version has passed its checks. You can change the list at any time.

To add to it from the command line:

```bash
echo "TV/My Show" >> /mnt/d/Transcode/library.txt
```

### The web page

http://localhost:8095 shows progress, the queue, history and errors. **Pause** frees up the graphics card straight away, and **Resume** carries on from the same place. The page can only be opened on the same computer, as it has no login.

### Stop, start and update

Run these in the `av1-transcoder` folder:

| | |
|--|--|
| Stop | `docker compose down` |
| Start | `docker compose up -d` |
| See the log | `docker compose logs -f transcoder` |

To update, run the `curl` command from the install steps again in the folder you ran it in before, then `docker compose up -d`. Your `.env` and history are kept.

## What happens to a file

1. Some videos are left as they are:
   - Already AV1
   - Would shrink by less than 10%, going by three short samples
   - Dolby Vision without an HDR10 fallback, such as profile 5
   - Interlaced, more than one video track, or an unusual pixel format
2. Everything else is converted, one file at a time. The result is always a 10-bit `.mkv`.
3. The result is checked, then swapped in. The original moves to `_done`.

If anything goes wrong, your library isn't touched. The web page shows the reason, and a dropped file moves to `_failed`.

Dropped files replace the library's version if there is one. That's kept in `_done` too, with `(replaced)` in its name.

| In the transcode folder | |
|------|----------|
| `_work` | The file being converted. Emptied on every start. |
| `_done` | Originals. The oldest are deleted after `KEEP_ORIGINALS_GB`. |
| `_failed` | Files that couldn't be converted, with the reason. |
| `_requests` | For other programs, such as a Sonarr or Radarr script. Each text file in it holds the path of one library video to convert, such as `TV/My Show/ep.mkv`. |

### Checks

Before a file replaces anything:

- Its length, frame count, resolution, frame rate and colour details match the original
- Every track is there with the same language, name, flags and timing, and its contents are identical
- It has the same chapters, and the same number of fonts and pictures
- It looks like the original in five places
- It plays from start to finish without errors, with Dolby Vision or HDR10+ on every frame if the original had them
- It's at least 10% smaller

### HDR

| Original | Result |
|----------|--------|
| HDR10, HLG | The same |
| HDR10+ | HDR10+ |
| Dolby Vision 7 and 8 | Dolby Vision 10.1, with HDR10 as the fallback |

Some UHD Blu-rays have a full Dolby Vision enhancement layer, which AV1 has no equivalent for. It's added to the picture before encoding, so its detail isn't lost.

### Damaged files

A file fails if parts of its picture can't be read. The best fix is a better copy. If there isn't one, press **Convert anyway** next to the error. The picture then freezes for a moment where the damage is, and the sound carries on in sync. That isn't possible for files with HDR10+ or a full enhancement layer.

## Settings

Add any of these to `.env`, then run `docker compose up -d`.

| Variable | Default | Description |
|----------|---------|-------------|
| `KEEP_ORIGINALS_GB` | `150` | How much to keep in `_done`. |
| `PAUSE_WHEN_FULL` | `false` | With `true`, it stops when `_done` is full instead of deleting the oldest. Check the results, delete the originals, and it carries on. |
| `CRF_HIGH` | `30` on a graphics card, `20` on the CPU | Quality for 4K, HDR, remuxes and anything over 20 Mbit/s. Lower is better and bigger. |
| `CRF_STANDARD` | `34` on a graphics card, `26` on the CPU | Quality for everything else. |
| `PRESET` | `8` | Speed of the CPU encoder, 0 to 10. Lower is slower and slightly smaller. |
| `MIN_SAVING_PERCENT` | `10` | Leave files alone that would shrink by less than this. |
| `MIN_FREE_GB` | `20` | Wait if less than this would be left on either drive. |
| `SETTLE_SECONDS` | `60` | How long a dropped file has to stay unchanged before it's picked up. |
| `TZ` | `Etc/UTC` | Time zone for the web page, such as `Europe/London`. |
| `UI_PORT` | `8095` | Port of the web page. |
| `PUID`, `PGID` | `1000` | The user to run as. It has to be able to write to both folders. |

The web page also has Prometheus metrics at `/metrics`.

## If something doesn't work

- **It uses the CPU instead of the graphics card.** The web page shows the reason. On Windows, update the Nvidia driver, then run `wsl --update` and `wsl --shutdown` in PowerShell. `COMPOSE_FILE` in `.env` has to match your system.
- **"bind source path does not exist".** One of the folders in `.env` is wrong, or its drive isn't connected.
- **It stops when you close the window on Windows.** See [step 2](#windows).
- **The conversion crashes or WSL runs out of memory.** WSL gets half of the computer's memory. Add `memory=24GB` or similar under `[wsl2]` in `.wslconfig`.

## How it's made

| Folder | |
|--------|--|
| [src/Av1Transcoder](src/Av1Transcoder) | The converter, a .NET 11 worker that drives ffmpeg and other tools. It has no network access. |
| [src/Av1Transcoder.Ui](src/Av1Transcoder.Ui) | The web page, in Blazor. It only sees the converter's status, not your files. |

It uses [ffmpeg](https://ffmpeg.org) from [LinuxServer.io](https://github.com/linuxserver/docker-ffmpeg), [NVEncC](https://github.com/rigaya/NVEnc), [SVT-AV1-HDR](https://github.com/juliobbv-p/svt-av1-hdr), [dovi_tool](https://github.com/quietvoid/dovi_tool), [hdr10plus_tool](https://github.com/quietvoid/hdr10plus_tool) and [MKVToolNix](https://mkvtoolnix.download). They're downloaded when it's built, and have licences of their own. The code in this repository is under the [MIT licence](LICENSE).
