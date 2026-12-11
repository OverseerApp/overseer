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

The `src/start-dev.ps1` PowerShell script handles building the server, building and publishing any local plugins, then launching the server and client in separate terminal windows. After startup it stays open with an interactive prompt so you can restart processes without leaving the terminal:

```powershell
cd src
./start-dev.ps1
```

**Script parameters:**

| Parameter      | Description                                                                        |
| -------------- | ---------------------------------------------------------------------------------- |
| `-SkipPlugins` | Skip the plugin build/publish step                                                 |
| `-SkipClient`  | Start the server only, without launching the Angular client                        |
| `-InProcess`   | Load plugins into the server process instead of one process per plugin (debugging) |

**What the script does:**

1. Builds the .NET server (`dotnet build --configuration Debug`)
2. Publishes `Overseer.PluginHost` into `bin/Debug/<tfm>/Overseer.PluginHost/` so the server can
   launch plugin processes (skipped with `-InProcess`)
3. Discovers and publishes each plugin from the sibling `plugins/` directory into `bin/Debug/<tfm>/Plugins/`
4. Copies each plugin's `plugin.json` manifest next to the published assembly. A plugin without a
   manifest is reported and skipped - the manifest must name the entry assembly and entry type, so
   it cannot be generated from `.csproj` metadata
5. Opens the server in a new window running `dotnet watch --Environment=Development`
6. Opens the client in a new window running `npm start`
7. Stays open at an `overseer>` interactive prompt for process management

**Debugging a plugin:** run `./start-dev.ps1 -InProcess`. Plugins then load into the server process,
so breakpoints and profilers attach normally. You lose crash isolation, which is the point of the
default mode, so use it for debugging rather than as your everyday setup. Attaching a debugger to
the out-of-process `Overseer.PluginHost` process also works if you need the real topology.

**Interactive commands:**

| Command                              | Action                                     |
| ------------------------------------ | ------------------------------------------ | --- | ----------------------------------- | --------------------------------------- |
| `rb`, `restart backend`, `server`    | Restart the .NET server window             |
| `rf`, `restart frontend`, `client`   | Restart the Angular client window          |
| `ra`, `restart all`, `restart`       | Restart both server and client             |     | `sb`, `stop backend`, `stop server` | Stop the .NET server without restarting |
| `sf`, `stop frontend`, `stop client` | Stop the Angular client without restarting |     | `q`, `quit`, `exit`                 | Stop all processes and exit             |
| `?`, `help`                          | Show command reference                     |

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

To debug a plugin inside the server process instead, set `OVERSEER_PLUGIN_HOST=in-process` before
starting the server. The plugin then runs in an assembly load context in the server itself, which
makes breakpoints and profilers straightforward at the cost of isolation.

The wire protocol lives in `src/Overseer.PluginHost.Protocol`, and `src/Overseer.PluginHost.Tests`
drives the real host process against a real plugin, so protocol changes are covered end to end.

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

- Each plugin is a subdirectory of `plugins/` named after the plugin (e.g. `overseer.octoprint`)
- The plugin must have a `src/` subdirectory containing a `.sln` or `.slnx` solution file
- Any `.csproj` inside `src/` whose directory name does **not** match `Test` or `Tests` is treated as the plugin project and published
- Built output is written to `<server-bin>/Plugins/<plugin-name>/`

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

`overseer.plugin-registry/plugins.json` is no longer consulted by the dev script; it exists so the
application can list and install published plugins.
