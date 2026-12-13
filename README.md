# Overseer

Overseer is a self-hosted dashboard for monitoring and controlling multiple 3D printers from one
web interface. It runs as a Docker container and stores its database, installed plugins, and plugin
settings in a persistent volume.

## What it does

- Shows live machine status, temperatures, print progress, and time estimates.
- Provides printer controls such as pausing, resuming, or cancelling a job.
- Displays supported printer webcam feeds.
- Supports user accounts, including read-only access.
- Sends notifications about print and machine events.
- Can use the optional Print Guard plugin to detect potential print failures from a camera feed.

Machine integrations and optional features are installed as plugins from the Overseer interface.
Plugins run in separate processes so a plugin failure does not bring down the server.

## Supported machine integrations

| Machine software or printer | Machine documentation | Overseer plugin |
| --- | --- | --- |
| OctoPrint | [OctoPrint documentation](https://docs.octoprint.org/en/master/) | [overseer.octoprint](https://github.com/OverseerApp/overseer.octoprint) |
| RepRapFirmware | [Duet documentation](https://docs.duet3d.com/) | [overseer.reprapfirmware](https://github.com/OverseerApp/overseer.reprapfirmware) |
| ELEGOO Centauri | [Centauri documentation](https://wiki.elegoo.com/en/Centauri-carbon) | [overseer.elegoo](https://github.com/OverseerApp/overseer.elegoo) |
| Moonraker | [Moonraker documentation](https://moonraker.readthedocs.io/en/latest/) | [overseer.moonraker](https://github.com/OverseerApp/overseer.moonraker) |
| Bambu Lab | [X1 documentation](https://wiki.bambulab.com/en/x1) | [overseer.bambu-lab](https://github.com/OverseerApp/overseer.bambu-lab) |

Compatibility can vary by printer and firmware. The ELEGOO integration is currently known to work
with Centauri printers. The Bambu Lab integration requires LAN Mode or Developer Mode and has been
tested with the X1 series. See each plugin repository for setup details and known limitations.

The optional [Print Guard plugin](https://github.com/OverseerApp/overseer.print-guard) provides
camera-based print failure detection.

## Getting started

Docker is the supported hosting mechanism. Start Overseer with a persistent data volume:

```sh
docker run -d --name overseer -p 9000:9000 -v overseer-data:/data --restart unless-stopped ghcr.io/overseerapp/overseer:latest
```

Then open [http://localhost:9000](http://localhost:9000), create an administrator account, and add
a machine. See the [installation guide](docs/installation.md) for Docker Compose, configuration,
updates, and troubleshooting.

Overseer can control connected printers. Keep it on a trusted network and do not expose it directly
to the public internet.
