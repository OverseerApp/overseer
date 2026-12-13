# Overseer Installation Guide

Overseer runs as a single container. The server serves the web interface and the API on port 9000,
and spawns one child process per installed plugin inside the same container. There is nothing else
to install: no .NET runtime, no nginx, no systemd unit.

## Table of Contents

- [Requirements](#requirements)
- [Running Overseer](#running-overseer)
  - [Docker](#docker)
  - [Docker Compose](#docker-compose)
  - [Podman](#podman)
  - [Custom port](#custom-port)
  - [Accessing a printer network](#accessing-a-printer-network)
- [Configuration](#configuration)
- [Plugins](#plugins)
- [Updating](#updating)
- [Troubleshooting](#troubleshooting)

---

## Requirements

- Docker (or Podman) on Linux, Windows, or macOS
- 1GB RAM minimum, 2GB recommended for AI monitoring features
- 500MB disk space, plus room for the database and plugins in the data volume
- Network access from the container to your 3D printers

---

## Running Overseer

### Docker

```bash
docker run -d \
  --name overseer \
  -p 9000:9000 \
  -v overseer-data:/data \
  --restart unless-stopped \
  ghcr.io/overseerapp/overseer:latest
```

The `/data` volume holds everything the app persists: the LiteDB database, the installed plugins,
and each plugin's settings. Losing it means losing your printers and accounts.

### Docker Compose

```yaml
services:
  overseer:
    image: ghcr.io/overseerapp/overseer:latest
    container_name: overseer
    ports:
      - '9000:9000'
    volumes:
      - overseer-data:/data
    restart: unless-stopped

volumes:
  overseer-data:
```

```bash
docker compose up -d
```

### Podman

```bash
podman run -d \
  --name overseer \
  -p 9000:9000 \
  -v overseer-data:/data \
  --restart unless-stopped \
  ghcr.io/overseerapp/overseer:latest
```

### Custom port

The server always listens on 9000 inside the container; publish it wherever you like:

```bash
docker run -d --name overseer -p 8080:9000 -v overseer-data:/data ghcr.io/overseerapp/overseer:latest
```

To change the port inside the container, set `ASPNETCORE_URLS`:

```bash
docker run -d --name overseer -e ASPNETCORE_URLS=http://0.0.0.0:8080 -p 8080:8080 -v overseer-data:/data ghcr.io/overseerapp/overseer:latest
```

### Accessing a printer network

Printers are usually on the LAN, which the default bridge network reaches fine. If a printer is only
reachable from the host (for example a mDNS-only host name), use host networking:

```bash
docker run -d --name overseer --network host -v overseer-data:/data ghcr.io/overseerapp/overseer:latest
```

---

## Configuration

### Environment variables

| Variable | Default | Purpose |
| --- | --- | --- |
| `ASPNETCORE_URLS` | `http://0.0.0.0:9000` | Address the server binds to |
| `OVERSEER_PLUGINS_PATH` | `/data/Plugins` | Where plugins are installed |
| `HOME` | `/data` | Where the LiteDB database is created |
| `ASPNETCORE_ENVIRONMENT` | `Production` | Set to `Development` for Swagger |

### First-time setup

1. Open `http://localhost:9000`
2. Create an administrator account
3. Add your first printer from the Machines page

### Reverse proxy

Overseer serves plain HTTP and WebSockets on one port. If you want TLS, terminate it in your own
proxy:

```nginx
server {
    listen 443 ssl;
    server_name overseer.local;

    location / {
        proxy_pass http://overseer:9000;
        proxy_http_version 1.1;
        proxy_set_header Upgrade $http_upgrade;
        proxy_set_header Connection "upgrade";
        proxy_set_header X-Forwarded-Proto $scheme;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_set_header Host $host;
    }
}
```

---

## Plugins

Machine providers and failure detection analyzers are plugins, installed from the web interface.
Each plugin runs in its own process inside the container, so a plugin that crashes takes itself down
and is restarted automatically rather than taking Overseer with it.

- Plugin state, including whether a plugin has been parked after repeated crashes, is visible from
  the plugins page or `GET /api/plugins/{id}/health`.
- Plugin binaries and their settings live under `/data/Plugins` in the volume.

---

## Updating

```bash
docker pull ghcr.io/overseerapp/overseer:latest
docker stop overseer && docker rm overseer
docker run -d --name overseer -p 9000:9000 -v overseer-data:/data --restart unless-stopped ghcr.io/overseerapp/overseer:latest
```

With compose, `docker compose pull && docker compose up -d` is enough.

Your printers, accounts, and plugins all live in the `overseer-data` volume, so recreating the
container from a newer image keeps them. The database is migrated automatically on first start of the
new version.

The in-app **Settings > About** page reports when a newer release exists and shows the commands to
run, but it cannot install anything: an image cannot replace itself from the inside. There is no
in-app restart either — recreating the container is what applies an update, and the container runtime
does that for you.

---

## Troubleshooting

### Application won't start

```bash
docker logs overseer
docker inspect --format '{{.State.Status}} {{.State.ExitCode}}' overseer
```

### Can't connect to printers

1. Check name resolution from inside the container:

   ```bash
   docker exec overseer getent hosts <printer-ip>
   ```

2. If the printer is only reachable from the host, see [Accessing a printer network](#accessing-a-printer-network).

### A plugin keeps crashing

```bash
docker logs overseer 2>&1 | grep -i plugin
curl -s http://localhost:9000/api/plugins/<id>/health
```

A plugin that fails five times in a row is parked and will not restart on its own. Restart it from
the plugins page once the underlying problem is fixed.

### Database issues

The database is `/data/Overseer.db` inside the volume. To start over:

```bash
docker stop overseer
docker volume rm overseer-data
docker run -d --name overseer -p 9000:9000 -v overseer-data:/data ghcr.io/overseerapp/overseer:latest
```

---

## Support

- **Issues**: [GitHub Issues](https://github.com/overseerapp/overseer/issues)
- **Documentation**: [docs/](https://github.com/overseerapp/overseer/tree/main/docs)
