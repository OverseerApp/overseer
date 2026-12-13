# Development Guide

## Running the Application Locally

This guide covers how to run the Overseer application locally for development purposes.

### Prerequisites

- Node.js and npm (for the frontend)
- .NET SDK (for the backend)

### Frontend (Angular Client)

The frontend is an Angular application located in `src/Overseer.Client/`.

#### Initial Setup

Navigate to the client directory and install dependencies:

```bash
cd src/Overseer.Client
npm install
```

#### Running the Development Server

Start the Angular development server:

```bash
npm start
```

The application will be available at `http://localhost:4200/` by default. The dev server will automatically reload when you make changes to the source files.

#### Other Available Scripts

- `npm run build` - Build the project for production
- `npm run test` - Run unit tests
- `npm run lint` - Lint the codebase

### Backend (.NET Server)

The backend is a .NET application located in `src/Overseer.Server/`.

#### Running with Development Configuration

Navigate to the server directory:

```bash
cd src/Overseer.Server
```

Run the application with the development configuration using `dotnet watch`:

```bash
dotnet watch --Environment=Development
```

This will:

- Start the server with the Development configuration
- Use settings from `appsettings.Development.json`
- Automatically rebuild and restart when code changes are detected
- Enable detailed error pages and logging

The API will typically be available at `http://localhost:9000/`.

#### Alternative: Running without Watch Mode

If you don't need automatic rebuilding, you can run directly:

```bash
dotnet run --Environment=Development
```

#### Building the Solution

To build the entire solution:

```bash
dotnet build Overseer.Server.sln
```

#### Publishing for Deployment

To create a production build:

```bash
dotnet publish Overseer.Server.sln --configuration Release
```

### Running Both Frontend and Backend

#### Using the start-dev Script (Recommended)

The `src/start-dev.ps1` PowerShell script builds the server, publishes the plugin host, optionally starts a mock plugin server fed from your local plugin checkouts, then launches the server and client in separate terminal windows. After startup it stays open with an interactive prompt so you can restart processes without leaving the terminal:

```powershell
cd src
./start-dev.ps1 -MockPluginServer
```

**Script parameters:**

| Parameter               | Description                                                                                   |
| ----------------------- | --------------------------------------------------------------------------------------------- |
| `-MockPluginServer`     | Package the local plugins into a feed and serve it; the server installs plugins from it      |
| `-MockPluginServerPort` | Port for the mock plugin server (default `9100`)                                              |
| `-SkipClient`           | Start the server only, without launching the Angular client                                   |
| `-Reset`                | Delete installed plugins and the database (`%USERPROFILE%\Overseer.db`) to start from setup   |

**What the script does:**

1. Packs the local `overseer.integration` checkout into the workspace feed, when it is present (see
   [Working on the integration contract](#working-on-the-integration-contract))
2. Builds the .NET server (`dotnet build --configuration Debug`)
3. Publishes `Overseer.PluginHost` into `bin/Debug/<tfm>/Overseer.PluginHost/` so the server can
   launch plugin processes
4. With `-MockPluginServer`:
   - builds each plugin from the sibling `plugins/` directory and packages it into
     `.dev/plugin-feed/` the same way a GitHub release is packaged (a zip with `plugin.json` at the
     root) and records its SHA-256. Each package gets a `<version>-dev.<timestamp>` version so the
     UI offers an update every time you repackage. A plugin without a manifest is reported and skipped
   - starts `Overseer.DevPluginServer` in its own window to serve that feed
   - starts the server with `Plugins__Source=Dev` and `Plugins__SourceUrl=http://localhost:<port>`
5. Without `-MockPluginServer`, the server uses the public GitHub registry, as in production
6. Opens the server in a new window running `dotnet watch --Environment=Development`
7. Opens the client in a new window running `npm start`
8. Stays open at an `overseer>` interactive prompt for process management

Plugins are not copied into the server any more: install, update and uninstall them from the
Plugins page, exactly as a user would.

**Interactive commands:**

| Command                              | Action                                                            |
| ------------------------------------ | ----------------------------------------------------------------- |
| `rb`, `restart backend`, `server`    | Restart the .NET server window                                    |
| `rf`, `restart frontend`, `client`   | Restart the Angular client window                                 |
| `ra`, `restart all`, `restart`       | Restart the server, client and mock plugin server                 |
| `sb`, `stop backend`, `stop server`  | Stop the .NET server without restarting                           |
| `sf`, `stop frontend`, `stop client` | Stop the Angular client without restarting                        |
| `rp`, `repackage`                    | Rebuild the local plugins into the feed, then update them in the UI |
| `rm`, `restart mock`                 | Restart the mock plugin server                                    |
| `q`, `quit`, `exit`                  | Stop all processes and exit                                       |
| `?`, `help`                          | Show command reference                                            |

#### Working on the integration contract

`Overseer.Server.Integration` lives in its own repository and is consumed as a NuGet package, so a
clone of this repository alone builds against the published package. When `overseer.integration` is
checked out next to this repository, `start-dev.ps1` builds against its source instead:

- it packs the source as `<version>-dev.<timestamp>` into `<workspace>/.feed/` and records that
  version in `.feed/Overseer.Server.Integration.version`. The source is hashed, so an unchanged
  contract reuses the last version instead of forcing a full rebuild
- on first run it creates `<workspace>/nuget.config` (adds `.feed` as a package source) and
  `<workspace>/Directory.Build.targets` (points every `Overseer.Server.Integration` reference at the
  recorded version). They sit above the repositories, so they apply to the server, the plugin host,
  the tests and the plugins without any project changes, and they are never committed

IDE builds use the recorded version too. The contract is only repacked when the script starts, so
after changing it quit (`q`) and rerun the script; this keeps the server, plugin host and plugins on
the same contract. Delete `.feed/Overseer.Server.Integration.version` to build against the versions
the projects reference. Before this repository depends on a contract change, publish it to nuget.org
(for example as `2.0.0-rc.N`) and update the references, or a fresh clone will not restore.

#### Manual Startup

If you prefer to start each process manually:

1. In one terminal, start the backend:

   ```bash
   cd src/Overseer.Server
   dotnet watch --Environment=Development
   ```

2. In another terminal, start the frontend:
   ```bash
   cd src/Overseer.Client
   npm start
   ```

### Plugin Development

#### How plugins run

Each installed plugin is loaded by a separate `Overseer.PluginHost` process that the server launches
and supervises. The server and the host exchange JSON-RPC over a named pipe: providers,
configuration providers and failure detection analyzers become remote adapters on the server side,
and the plugin's statuses, log calls and settings requests travel back the other way. A plugin that
crashes - including a native crash that managed code cannot catch - takes down only its own process,
and the supervisor restarts it with escalating backoff.

To debug a plugin, attach a debugger to its `Overseer.PluginHost` process.

The wire protocol lives in `src/Overseer.PluginHost.Protocol`, and `src/Overseer.PluginHost.Tests`
drives the real host process against a real plugin, so protocol changes are covered end to end.

#### Plugin sources and package verification

The server finds and downloads plugins through an `IPluginSource`
(`src/Overseer.Server/Plugins/Sources`):

- `GitHubPluginSource` (default) reads the curated `overseer.plugin-registry` and installs the latest
  GitHub release of each plugin. The release must have exactly one `.zip` asset; its checksum is the
  SHA-256 digest GitHub records for the asset.
- `HttpPluginSource` reads the feed served by `src/Overseer.DevPluginServer`. It is selected with
  `Plugins:Source=Dev` and `Plugins:SourceUrl`, and only in the Development environment.

Installs are resolved entirely on the server: the client sends only a plugin id, and the server
looks up the release and checksum from the source. A package is refused when its checksum does not
match, when it has no checksum, when it is larger than the size limits, when an entry would extract
outside the plugin directory, or when its `plugin.json` id differs from the registry id. Plugins are
installed into `Plugins/<id>/` and identified by id everywhere (install, uninstall, restart).

Uninstalling a machine plugin also deletes every machine of the types it provides (unless another
running plugin provides the same type). The UI lists those machines and asks for confirmation first.
Each plugin's machine types are recorded under `Plugins/.data/<id>/machine-types.json` when it loads,
so the machines of a faulted plugin are still found.

#### Directory Structure

The start-dev script expects plugins to live in a `plugins/` directory that is a **sibling of the `overseer` repository root**. The optional plugin registry lives in a sibling `overseer.plugin-registry/` directory:

```
<workspace-root>/
├── overseer/                        ← this repository
│   └── src/
│       └── start-dev.ps1
├── plugins/                         ← local plugin checkouts
│   ├── overseer.octoprint/
│   │   └── src/
│   │       ├── Overseer.OctoPrint.slnx
│   │       └── Overseer.OctoPrint/
│   │           └── Overseer.OctoPrint.csproj
│   └── my-plugin/
│       ├── plugin.json              ← optional metadata
│       └── src/
│           ├── Overseer.MyPlugin.slnx
│           └── Overseer.MyPlugin/
│               └── Overseer.MyPlugin.csproj
└── overseer.plugin-registry/        ← optional registry for metadata
    └── plugins.json
```

**Plugin directory rules:**

- Each plugin is a subdirectory of `plugins/` (e.g. `overseer.octoprint`)
- The plugin must have a `src/` subdirectory containing a `.sln` or `.slnx` solution file
- Any `.csproj` inside `src/` whose directory name does **not** match `Test` or `Tests` is treated as the plugin project and published
- With `-MockPluginServer`, the package is written to `.dev/plugin-feed/<id>/<version>/package.zip`, keyed by the manifest `id`

#### Plugin Metadata (`plugin.json`)

Every plugin **must** ship its own `plugin.json`; nothing is generated on its behalf. The script
looks for it in this order and skips the plugin if none is found:

1. `plugin.json` at the plugin repository root (`plugins/<name>/plugin.json`)
2. `plugin.json` inside the `src/` directory
3. `plugin.json` next to the `.csproj` file

The manifest names the entry point and declares the contract range, so the host never has to guess
by globbing assemblies. A minimal `plugin.json`:

```json
{
  "id": "my-plugin",
  "name": "My Plugin",
  "author": "Your Name",
  "description": "What this plugin does.",
  "license": "MIT",
  "githubRepository": "https://github.com/yourorg/my-plugin",
  "version": "1.0.0",
  "entry": "Overseer.MyPlugin.dll",
  "entryType": "Overseer.MyPlugin.MyPluginPlugin",
  "capabilities": "MachineProvider",
  "contract": { "min": "2.0.0", "max": "2" }
}
```

`overseer.plugin-registry/plugins.json` is not consulted by the dev script; the mock feed's registry
is generated from each local `plugin.json`. The public registry lists published plugins, and each
entry's `id` must match the plugin's `plugin.json` id.
