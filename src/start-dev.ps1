#!/usr/bin/env pwsh
# Start Overseer Server and Client in development mode, optionally with a mock plugin server

param(
    [switch]$MockPluginServer,
    [int]$MockPluginServerPort = 9100,
    [switch]$SkipClient,
    [switch]$Reset
)

$ErrorActionPreference = "Stop"

Write-Host "Starting Overseer Development Environment..." -ForegroundColor Green

# Define paths
$srcPath = $PSScriptRoot
$repoPath = Split-Path $srcPath -Parent
$serverPath = Join-Path $srcPath "Overseer.Server"
$clientPath = Join-Path $srcPath "Overseer.Client"
$devPluginServerPath = Join-Path $srcPath "Overseer.DevPluginServer"
$pluginsRootPath = Join-Path (Split-Path $repoPath -Parent) "plugins"
$pluginFeedPath = Join-Path (Join-Path $repoPath ".dev") "plugin-feed"
$mockPluginServerUrl = "http://localhost:$MockPluginServerPort"

# The integration contract is a separate repository. When it is checked out next to this one, its
# local source is packed into a workspace-level feed so every project builds against it.
$workspaceRoot = Split-Path $repoPath -Parent
$integrationProjectPath = Join-Path $workspaceRoot "overseer.integration\src\Overseer.Server.Integration\Overseer.Server.Integration.csproj"
$integrationFeedPath = Join-Path $workspaceRoot ".feed"
$integrationVersionFile = Join-Path $integrationFeedPath "Overseer.Server.Integration.version"
$integrationHashFile = Join-Path $integrationFeedPath "Overseer.Server.Integration.hash"

# Number of local integration packages kept in the workspace feed.
$integrationVersionsToKeep = 5

# Keep in sync with PluginIdentity on the server: ids and versions become directory names and URL segments.
$safeSegment = '^[A-Za-z0-9][A-Za-z0-9._-]{0,99}$'

# Number of packaged versions kept per plugin in the feed.
$feedVersionsToKeep = 3

# Detect PowerShell executable
$psExe = if (Get-Command pwsh -ErrorAction SilentlyContinue) {
    "pwsh"
}
elseif (Get-Command powershell -ErrorAction SilentlyContinue) {
    "powershell"
}
else {
    $PSHOME + "\powershell.exe"
}

Add-Type -AssemblyName System.IO.Compression.FileSystem

# Function to start a process in a new window
function Start-DevProcess {
    param(
        [string]$Title,
        [string]$WorkingDirectory,
        [string]$Command,
        [string[]]$Arguments,
        [hashtable]$Environment = @{}
    )

    # The child runs in its own window, so the only way to hand it configuration is through its own
    # shell command line.
    $envSetup = ($Environment.GetEnumerator() | ForEach-Object { "`$env:$($_.Key)='$($_.Value)'; " }) -join ''

    $argList = @(
        "-NoExit",
        "-Command",
        "Set-Location '$WorkingDirectory'; Write-Host 'Starting $Title...' -ForegroundColor Cyan; ${envSetup}$Command $($Arguments -join ' ')"
    )
    
    return Start-Process $psExe -ArgumentList $argList -WindowStyle Normal -PassThru
}

# Builds every local plugin checkout and publishes it into the mock plugin feed, in the same package
# format as a GitHub release: a zip with plugin.json at its root, plus a SHA-256 the server verifies.
function Publish-PluginFeed {
    Write-Host ""
    Write-Host "=== Packaging Plugins into Mock Feed ===" -ForegroundColor Cyan
    Write-Host "Plugins source: $pluginsRootPath" -ForegroundColor DarkGray
    Write-Host "Plugin feed:    $pluginFeedPath" -ForegroundColor DarkGray

    New-Item -ItemType Directory -Path $pluginFeedPath -Force | Out-Null
    $registry = @()

    if (-not (Test-Path $pluginsRootPath)) {
        Write-Host "Plugins directory not found at $pluginsRootPath. The feed will be empty." -ForegroundColor Yellow
    }
    else {
        # Every package gets a unique prerelease version so the UI offers an update after each repackage.
        $stamp = Get-Date -Format "yyyyMMddHHmmss"
        $stagingRoot = Join-Path $pluginFeedPath ".staging"

        foreach ($pluginDir in Get-ChildItem $pluginsRootPath -Directory) {
            $pluginName = $pluginDir.Name
            $pluginSrcPath = Join-Path $pluginDir.FullName "src"

            if (-not (Test-Path $pluginSrcPath)) {
                Write-Host "  Skipping $pluginName - no src directory found." -ForegroundColor Yellow
                continue
            }

            # Find the solution file (.sln or .slnx)
            $slnFiles = Get-ChildItem $pluginSrcPath -File | Where-Object { $_.Extension -in '.sln', '.slnx' }
            if ($slnFiles.Count -eq 0) {
                Write-Host "  Skipping $pluginName - no solution file found in src." -ForegroundColor Yellow
                continue
            }

            # Find plugin projects (exclude test projects)
            $pluginProjects = @(Get-ChildItem $pluginSrcPath -Filter "*.csproj" -Recurse |
                Where-Object { $_.Name -notmatch 'Tests?' -and $_.Directory.Name -notmatch 'Tests?' })

            if ($pluginProjects.Count -eq 0) {
                Write-Host "  Skipping $pluginName - no plugin project found." -ForegroundColor Yellow
                continue
            }

            # A v2 manifest must name the entry assembly and entry type, which cannot be guessed reliably
            # from here, so a plugin without one is skipped rather than packaged with a manifest the host
            # would reject at load time with a more confusing error.
            $manifestPath = @(
                (Join-Path $pluginDir.FullName "plugin.json"),
                (Join-Path $pluginSrcPath "plugin.json"),
                (Join-Path $pluginProjects[0].DirectoryName "plugin.json")
            ) | Where-Object { Test-Path $_ } | Select-Object -First 1

            if (-not $manifestPath) {
                Write-Host "  Skipping $pluginName - no plugin.json. Add one at $($pluginDir.FullName)\plugin.json with id, version, entry, entryType and contract." -ForegroundColor Red
                continue
            }

            $manifest = Get-Content $manifestPath -Raw | ConvertFrom-Json
            if ($manifest.id -notmatch $safeSegment) {
                Write-Host "  Skipping $pluginName - plugin.json has a missing or invalid id '$($manifest.id)'." -ForegroundColor Red
                continue
            }

            $pluginId = $manifest.id
            $baseVersion = ("$($manifest.version)" -split '[-+]')[0]
            if (-not $baseVersion) { $baseVersion = "0.0.0" }
            $version = "$baseVersion-dev.$stamp"
            $manifest | Add-Member -NotePropertyName version -NotePropertyValue $version -Force

            $stagePath = Join-Path $stagingRoot $pluginId
            if (Test-Path $stagePath) { Remove-Item $stagePath -Recurse -Force }

            $failed = $false
            foreach ($proj in $pluginProjects) {
                Write-Host "  Building plugin: $pluginId ($($proj.Name))..." -ForegroundColor Yellow
                dotnet publish $proj.FullName `
                    --configuration Debug `
                    --output $stagePath `
                    --no-self-contained `
                    --nologo -v q

                if ($LASTEXITCODE -ne 0) {
                    Write-Host "  Plugin build failed: $pluginId" -ForegroundColor Red
                    $failed = $true
                    break
                }
            }
            if ($failed) { continue }

            [System.IO.File]::WriteAllText((Join-Path $stagePath "plugin.json"), ($manifest | ConvertTo-Json -Depth 10))

            $pluginFeedDir = Join-Path $pluginFeedPath $pluginId
            $versionDir = Join-Path $pluginFeedDir $version
            New-Item -ItemType Directory -Path $versionDir -Force | Out-Null
            $packagePath = Join-Path $versionDir "package.zip"
            [System.IO.Compression.ZipFile]::CreateFromDirectory($stagePath, $packagePath)

            $sha256 = (Get-FileHash $packagePath -Algorithm SHA256).Hash.ToLowerInvariant()
            [System.IO.File]::WriteAllText(
                (Join-Path $pluginFeedDir "latest.json"),
                ([ordered]@{ version = $version; sha256 = $sha256 } | ConvertTo-Json)
            )

            Get-ChildItem $pluginFeedDir -Directory |
            Sort-Object LastWriteTime -Descending |
            Select-Object -Skip $feedVersionsToKeep |
            Remove-Item -Recurse -Force

            $contract = "$($manifest.contract.min)"
            if ($manifest.contract.max) { $contract += " - $($manifest.contract.max)" }

            $registry += [ordered]@{
                id               = $pluginId
                name             = $manifest.name
                author           = $manifest.author
                description      = $manifest.description
                license          = $manifest.license
                githubRepository = $manifest.githubRepository
                contract         = $contract
            }

            Write-Host "  Packaged $pluginId $version" -ForegroundColor Green
        }

        if (Test-Path $stagingRoot) { Remove-Item $stagingRoot -Recurse -Force }
    }

    [System.IO.File]::WriteAllText((Join-Path $pluginFeedPath "registry.json"), (ConvertTo-Json -InputObject @($registry) -Depth 5))
    Write-Host "Plugin feed contains $($registry.Count) plugin(s)." -ForegroundColor Cyan
}

# Packs the local overseer.integration checkout as a "<version>-dev.<timestamp>" prerelease into the
# workspace feed and records that version. The workspace-level Directory.Build.targets then points
# every Overseer.Server.Integration reference (server, plugin host, tests and plugins) at it, so
# contract changes take effect without publishing to nuget.org. A new version is only produced when
# the source changed, because each new version forces a full restore and rebuild of everything.
function Update-IntegrationPackage {
    Write-Host ""
    Write-Host "=== Updating Integration Package ===" -ForegroundColor Cyan

    if (-not (Test-Path $integrationProjectPath)) {
        Write-Host "overseer.integration is not checked out next to this repository; using the referenced NuGet package." -ForegroundColor Yellow
        return
    }

    Initialize-WorkspaceIntegrationFiles

    $integrationSrc = Split-Path $integrationProjectPath -Parent
    $sourceFiles = Get-ChildItem $integrationSrc -Recurse -File |
    Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' } |
    Sort-Object FullName
    $hashInput = ($sourceFiles | ForEach-Object { "$($_.FullName.Substring($integrationSrc.Length))|$((Get-FileHash $_.FullName -Algorithm SHA256).Hash)" }) -join "`n"
    $sourceHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($hashInput)))

    $currentVersion = if (Test-Path $integrationVersionFile) { (Get-Content $integrationVersionFile -Raw).Trim() } else { $null }
    $currentHash = if (Test-Path $integrationHashFile) { (Get-Content $integrationHashFile -Raw).Trim() } else { $null }
    $currentPackage = if ($currentVersion) { Join-Path $integrationFeedPath "Overseer.Server.Integration.$currentVersion.nupkg" } else { $null }

    if ($currentVersion -and $currentHash -eq $sourceHash -and (Test-Path $currentPackage)) {
        Write-Host "Integration source unchanged; using $currentVersion" -ForegroundColor Green
        return
    }

    $baseVersion = ([regex]::Match((Get-Content $integrationProjectPath -Raw), '<Version>([^<]+)</Version>').Groups[1].Value -split '[-+]')[0]
    if (-not $baseVersion) { $baseVersion = "0.0.0" }
    $version = "$baseVersion-dev.$(Get-Date -Format 'yyyyMMddHHmmss')"

    # Embedded symbols let the debugger step into contract code from the server and plugins.
    dotnet pack $integrationProjectPath `
        --configuration Debug `
        --output $integrationFeedPath `
        -p:Version=$version `
        -p:DebugType=embedded `
        --nologo -v q

    if ($LASTEXITCODE -ne 0) {
        Write-Host "Integration package build failed!" -ForegroundColor Red
        exit 1
    }

    [IO.File]::WriteAllText($integrationVersionFile, $version)
    [IO.File]::WriteAllText($integrationHashFile, $sourceHash)

    Get-ChildItem $integrationFeedPath -Filter "Overseer.Server.Integration.*-dev.*.nupkg" |
    Sort-Object Name -Descending |
    Select-Object -Skip $integrationVersionsToKeep |
    Remove-Item -Force

    Write-Host "Packed Overseer.Server.Integration $version" -ForegroundColor Green
}

# Creates the workspace-level files that wire the local feed into every repository's build. They live
# above the repositories, so they are never committed and a standalone clone is unaffected.
function Initialize-WorkspaceIntegrationFiles {
    New-Item -ItemType Directory -Path $integrationFeedPath -Force | Out-Null

    $nugetConfigPath = Join-Path $workspaceRoot "nuget.config"
    if (-not (Test-Path $nugetConfigPath)) {
        [IO.File]::WriteAllText($nugetConfigPath, @'
<?xml version="1.0" encoding="utf-8"?>
<!-- Local development only (created by overseer/src/start-dev.ps1). Not part of any repository. -->
<configuration>
  <packageSources>
    <add key="overseer-local" value=".feed" />
  </packageSources>
</configuration>
'@)
        Write-Host "Created $nugetConfigPath" -ForegroundColor DarkGray
    }

    $targetsPath = Join-Path $workspaceRoot "Directory.Build.targets"
    if (-not (Test-Path $targetsPath)) {
        [IO.File]::WriteAllText($targetsPath, @'
<Project>
  <!--
    Local development only (created by overseer/src/start-dev.ps1). Not part of any repository.
    Points every Overseer.Server.Integration reference in the workspace at the version start-dev.ps1
    last packed from the local overseer.integration checkout. Delete .feed/Overseer.Server.Integration.version
    to build against the versions the projects reference instead.
  -->
  <PropertyGroup>
    <OverseerIntegrationVersionFile>$(MSBuildThisFileDirectory).feed\Overseer.Server.Integration.version</OverseerIntegrationVersionFile>
    <OverseerIntegrationLocalVersion Condition="Exists('$(OverseerIntegrationVersionFile)')">$([System.IO.File]::ReadAllText('$(OverseerIntegrationVersionFile)').Trim())</OverseerIntegrationLocalVersion>
  </PropertyGroup>
  <ItemGroup Condition="'$(OverseerIntegrationLocalVersion)' != ''">
    <PackageReference Update="Overseer.Server.Integration" Version="$(OverseerIntegrationLocalVersion)" />
  </ItemGroup>
</Project>
'@)
        Write-Host "Created $targetsPath" -ForegroundColor DarkGray
    }
}

# Step 0: Build the integration contract from source so everything below compiles against it.
Update-IntegrationPackage

# Step 1: Build the server
Write-Host ""
Write-Host "=== Building Overseer Server ===" -ForegroundColor Cyan
Push-Location $serverPath
try {
    dotnet build --configuration Debug
    if ($LASTEXITCODE -ne 0) {
        Write-Host "Server build failed!" -ForegroundColor Red
        exit 1
    }
    Write-Host "Server build succeeded." -ForegroundColor Green
}
finally {
    Pop-Location
}

# Determine the server bin output directory (find the net* TFM folder)
$serverBinBase = Join-Path (Join-Path $serverPath "bin") "Debug"
$serverBinPath = Get-ChildItem $serverBinBase -Directory |
Where-Object { $_.Name -match '^net\d' } |
Sort-Object Name -Descending |
Select-Object -First 1 -ExpandProperty FullName

if (-not $serverBinPath) {
    Write-Host "Could not find server bin output directory under $serverBinBase!" -ForegroundColor Red
    exit 1
}
Write-Host "Server output: $serverBinPath" -ForegroundColor DarkGray

# Step 1a: Reset to a first-run state.
#
# Installed plugins live in the server output directory and the database in the user profile, so
# neither `dotnet clean` nor deleting one of them alone brings back a clean setup.
if ($Reset) {
    Write-Host ""
    Write-Host "=== Resetting Development State ===" -ForegroundColor Cyan

    # LiteDB keeps a "-log" journal next to the database.
    $resetTargets = @(
        (Join-Path $serverBinPath "Plugins"),
        (Join-Path $env:USERPROFILE "Overseer.db"),
        (Join-Path $env:USERPROFILE "Overseer-log.db")
    )

    foreach ($target in $resetTargets) {
        if (-not (Test-Path $target)) { continue }
        try {
            Remove-Item $target -Recurse -Force
            Write-Host "  Removed $target" -ForegroundColor Green
        }
        catch {
            Write-Host "  Could not remove $target. Stop any running Overseer server and try again. $($_.Exception.Message)" -ForegroundColor Red
            exit 1
        }
    }
}

# Step 1b: Publish the plugin host next to the server.
#
# Plugins run in their own process, and the supervisor looks for the host executable beside the
# server assembly (or in an Overseer.PluginHost subfolder). Without this step every plugin would fail
# to load with "Could not find Overseer.PluginHost.exe".
Write-Host ""
Write-Host "=== Publishing Plugin Host ===" -ForegroundColor Cyan
$pluginHostPath = Join-Path $srcPath "Overseer.PluginHost"
$pluginHostOutput = Join-Path $serverBinPath "Overseer.PluginHost"

dotnet publish (Join-Path $pluginHostPath "Overseer.PluginHost.csproj") `
    --configuration Debug `
    --output $pluginHostOutput `
    --nologo -v q

if ($LASTEXITCODE -ne 0) {
    Write-Host "Plugin host build failed!" -ForegroundColor Red
    exit 1
}

Write-Host "Plugin host output: $pluginHostOutput" -ForegroundColor DarkGray

# Step 2: Package plugins and build the mock plugin server
if ($MockPluginServer) {
    Publish-PluginFeed

    Write-Host ""
    Write-Host "=== Building Mock Plugin Server ===" -ForegroundColor Cyan
    dotnet build (Join-Path $devPluginServerPath "Overseer.DevPluginServer.csproj") --configuration Debug --nologo -v q
    if ($LASTEXITCODE -ne 0) {
        Write-Host "Mock plugin server build failed!" -ForegroundColor Red
        exit 1
    }
}
else {
    Write-Host ""
    Write-Host "Mock plugin server not enabled: plugins are installed from the public GitHub registry." -ForegroundColor Yellow
}

# Step 3: Start applications
Write-Host ""
Write-Host "=== Starting Applications ===" -ForegroundColor Cyan

$serverProcess = $null
$clientProcess = $null
$mockServerProcess = $null

function Start-MockPluginServer {
    if (-not $MockPluginServer) { return }

    Write-Host "Starting Mock Plugin Server..." -ForegroundColor Yellow
    $script:mockServerProcess = Start-DevProcess -Title "Overseer Mock Plugin Server" `
        -WorkingDirectory $devPluginServerPath `
        -Command "dotnet" `
        -Arguments @("run", "--no-build", "--", "--feed", "'$pluginFeedPath'", "--urls", $mockPluginServerUrl)

    $deadline = (Get-Date).AddSeconds(30)
    while ((Get-Date) -lt $deadline) {
        try {
            Invoke-WebRequest "$mockPluginServerUrl/health" -UseBasicParsing -TimeoutSec 2 | Out-Null
            Write-Host "Mock plugin server is up at $mockPluginServerUrl" -ForegroundColor Green
            return
        }
        catch {
            Start-Sleep -Milliseconds 500
        }
    }

    Write-Host "Mock plugin server did not respond at $mockPluginServerUrl/health; check its window." -ForegroundColor Red
}

function Start-Server {
    Write-Host "Starting Server..." -ForegroundColor Yellow

    # The server only honours the Dev source in the Development environment.
    $serverEnv = if ($MockPluginServer) {
        @{ Plugins__Source = "Dev"; Plugins__SourceUrl = $mockPluginServerUrl }
    }
    else {
        @{}
    }

    $script:serverProcess = Start-DevProcess -Title "Overseer Server" `
        -WorkingDirectory $serverPath `
        -Command "dotnet" `
        -Arguments @("watch", "--Environment=Development") `
        -Environment $serverEnv
}

function Start-Client {
    if (-not $SkipClient) {
        Write-Host "Starting Client..." -ForegroundColor Yellow
        $script:clientProcess = Start-DevProcess -Title "Overseer Client" `
            -WorkingDirectory $clientPath `
            -Command "npm" `
            -Arguments @("start")
    }
}

function Stop-DevProcess {
    param([System.Diagnostics.Process]$Process, [string]$Name)
    if ($Process -and -not $Process.HasExited) {
        Write-Host "Stopping $Name..." -ForegroundColor Yellow
        # Use taskkill /T to kill the entire process tree (shell + child dotnet/node processes)
        taskkill /T /F /PID $Process.Id 2>$null | Out-Null
        $Process.WaitForExit(5000) | Out-Null
    }
}

Start-MockPluginServer
Start-Server
Start-Sleep -Seconds 2
Start-Client

Write-Host ""
Write-Host "Development environment started." -ForegroundColor Green
Write-Host "  Server: dotnet watch (port 9000)" -ForegroundColor Cyan
if (-not $SkipClient) {
    Write-Host "  Client: npm start (port 4200)" -ForegroundColor Cyan
}
if ($MockPluginServer) {
    Write-Host "  Plugin source: mock plugin server at $mockPluginServerUrl" -ForegroundColor Cyan
    Write-Host "  Plugin feed: $pluginFeedPath" -ForegroundColor Cyan
}
else {
    Write-Host "  Plugin source: GitHub (public registry)" -ForegroundColor Cyan
}
Write-Host "  Installed plugins: $serverBinPath\Plugins (manage them from the Plugins page)" -ForegroundColor Cyan
Write-Host ""
Write-Host "Commands: [rb] restart backend  [rf] restart frontend  [ra] restart all  [sb] stop backend  [sf] stop frontend  [rp] repackage plugins  [rm] restart mock plugin server  [q] quit  [?] help" -ForegroundColor DarkCyan
Write-Host ""

:mainLoop while ($true) {
    $cmd = Read-Host "overseer"
    switch ($cmd.Trim().ToLower()) {
        { $_ -in 'rb', 'restart backend', 'restart server', 'backend', 'server' } {
            Stop-DevProcess -Process $serverProcess -Name "Server"
            Start-Server
            Write-Host "Server restarted." -ForegroundColor Green
        }
        { $_ -in 'rf', 'restart frontend', 'restart client', 'frontend', 'client' } {
            if ($SkipClient) {
                Write-Host "Client was skipped on startup (-SkipClient)." -ForegroundColor Yellow
            }
            else {
                Stop-DevProcess -Process $clientProcess -Name "Client"
                Start-Client
                Write-Host "Client restarted." -ForegroundColor Green
            }
        }
        { $_ -in 'sb', 'stop backend', 'stop server' } {
            Stop-DevProcess -Process $serverProcess -Name "Server"
            $script:serverProcess = $null
            Write-Host "Server stopped." -ForegroundColor Green
        }
        { $_ -in 'sf', 'stop frontend', 'stop client' } {
            if ($SkipClient) {
                Write-Host "Client was skipped on startup (-SkipClient)." -ForegroundColor Yellow
            }
            else {
                Stop-DevProcess -Process $clientProcess -Name "Client"
                $script:clientProcess = $null
                Write-Host "Client stopped." -ForegroundColor Green
            }
        }
        { $_ -in 'rp', 'repackage', 'repackage plugins' } {
            if (-not $MockPluginServer) {
                Write-Host "Repackaging needs the mock plugin server (-MockPluginServer)." -ForegroundColor Yellow
            }
            else {
                # The mock server reads the feed per request, so no restart is needed.
                Publish-PluginFeed
                Write-Host "Plugins repackaged. Refresh the Plugins page and update them from the UI." -ForegroundColor Green
            }
        }
        { $_ -in 'rm', 'restart mock', 'restart mock server' } {
            if (-not $MockPluginServer) {
                Write-Host "The mock plugin server is not enabled (-MockPluginServer)." -ForegroundColor Yellow
            }
            else {
                Stop-DevProcess -Process $mockServerProcess -Name "Mock Plugin Server"
                Start-MockPluginServer
            }
        }
        { $_ -in 'ra', 'restart all', 'restart' } {
            Stop-DevProcess -Process $serverProcess -Name "Server"
            Stop-DevProcess -Process $clientProcess -Name "Client"
            Stop-DevProcess -Process $mockServerProcess -Name "Mock Plugin Server"
            Start-MockPluginServer
            Start-Server
            Start-Sleep -Seconds 2
            Start-Client
            Write-Host "All processes restarted." -ForegroundColor Green
        }
        { $_ -in 'q', 'quit', 'exit' } {
            Write-Host "Stopping all processes..." -ForegroundColor Yellow
            Stop-DevProcess -Process $serverProcess -Name "Server"
            Stop-DevProcess -Process $clientProcess -Name "Client"
            Stop-DevProcess -Process $mockServerProcess -Name "Mock Plugin Server"
            Write-Host "Goodbye!" -ForegroundColor Green
            break mainLoop
        }
        { $_ -in '?', 'help', 'h' } {
            Write-Host ""
            Write-Host "Available commands:" -ForegroundColor Cyan
            Write-Host "  rb, restart backend   - Restart the .NET server" -ForegroundColor White
            Write-Host "  rf, restart frontend  - Restart the Angular client" -ForegroundColor White
            Write-Host "  ra, restart all       - Restart the server, client and mock plugin server" -ForegroundColor White
            Write-Host "  sb, stop backend      - Stop the .NET server" -ForegroundColor White
            Write-Host "  sf, stop frontend     - Stop the Angular client" -ForegroundColor White
            Write-Host "  rp, repackage         - Rebuild local plugins into the mock feed (-MockPluginServer)" -ForegroundColor White
            Write-Host "  rm, restart mock      - Restart the mock plugin server (-MockPluginServer)" -ForegroundColor White
            Write-Host "  q, quit, exit         - Stop all processes and exit" -ForegroundColor White
            Write-Host "  ?, help               - Show this help" -ForegroundColor White
            Write-Host ""
        }
        '' { }
        default {
            Write-Host "Unknown command '$cmd'. Type '?' for help." -ForegroundColor Yellow
        }
    }
}
