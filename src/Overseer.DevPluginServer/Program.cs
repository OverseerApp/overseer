// A stand-in for the GitHub plugin registry and releases, used only for local development.
// start-dev.ps1 -MockPluginServer builds the local plugin checkouts into a feed directory and runs
// this server over it, so plugins are installed and updated through the Overseer UI the same way as
// in production.
//
// Feed layout (written by start-dev.ps1):
//   registry.json                       registry entries, same shape as overseer.plugin-registry/plugins.json
//   {id}/latest.json                    { "version": "...", "sha256": "..." }
//   {id}/{version}/package.zip          the plugin package
using System.Text.RegularExpressions;

var builder = WebApplication.CreateBuilder(args);
var feed = Path.GetFullPath(builder.Configuration["feed"] ?? Path.Combine(AppContext.BaseDirectory, "feed"));

var app = builder.Build();
var segment = new Regex("^[A-Za-z0-9][A-Za-z0-9._-]{0,99}$");

app.Logger.LogInformation("Serving plugin feed from {Feed}", feed);

app.MapGet("/health", () => Results.Ok(new { status = "ok", feed }));

app.MapGet("/registry", () => ServeFile(Path.Combine(feed, "registry.json"), "application/json"));

app.MapGet(
  "/plugins/{id}/releases/latest",
  (string id) => segment.IsMatch(id) ? ServeFile(Path.Combine(feed, id, "latest.json"), "application/json") : Results.NotFound()
);

app.MapGet(
  "/plugins/{id}/releases/{version}/package",
  (string id, string version) =>
    segment.IsMatch(id) && segment.IsMatch(version)
      ? ServeFile(Path.Combine(feed, id, version, "package.zip"), "application/zip", $"{id}-{version}.zip")
      : Results.NotFound()
);

app.Run();

// Files are read per request so repackaging the feed is picked up without restarting the server.
static IResult ServeFile(string path, string contentType, string? downloadName = null) =>
  File.Exists(path) ? Results.File(File.ReadAllBytes(path), contentType, downloadName) : Results.NotFound();
