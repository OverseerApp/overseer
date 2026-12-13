using System.CommandLine;
using System.Text.Json.Serialization;
using LiteDB;
using log4net.Config;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.FileProviders;
using Overseer.Server;
using Overseer.Server.Api;
using Overseer.Server.Data;
using Overseer.Server.Hubs;
using Overseer.Server.Infrastructure;
using Overseer.Server.Machines;
using Overseer.Server.Mappers;
using Overseer.Server.Models;
using Overseer.Server.Updates;

if (!UpdateManager.Update())
{
  throw new Exception("The Overseer database update process failed. Please check the service logs for more details.");
}

Mappers.RegisterMappers();

using var context = new LiteDataContext();
// LiteDB builds entity mappers lazily and is not safe to do so concurrently, so build them all now
// while the process is still single threaded.
LiteMapperWarmup.WarmUp();
var values = context.ValueStore();
var settings = values.GetOrPut(() => new ApplicationSettings());
var portOption = new Option<int?>("--port") { Description = "The local port Overseer will listen on." };
var intervalOption = new Option<int?>("--interval") { Description = "How often Overseer will poll for updates." };
var command = new RootCommand("Overseer CLI Options...");
var parseResults = command.Parse(args);
settings.LocalPort = parseResults.GetValue(portOption) ?? ApplicationSettings.DefaultPort;
settings.Interval = parseResults.GetValue(intervalOption) ?? ApplicationSettings.DefaultInterval;

var builder = WebApplication.CreateBuilder(args);

// Configure logging to output to console for Docker
builder.Logging.ClearProviders();
builder.Logging.AddConsole();
builder.Services.AddOutputCache(options =>
{
  options.AddPolicy(
    "RefreshCache",
    policy =>
    {
      policy.AddPolicy<RefreshCachePolicy>();
      policy.Expire(TimeSpan.FromHours(1));
      policy.Tag(PluginsApi.CacheTag);
    }
  );

  options.AddPolicy(
    "ColdCache",
    policy =>
    {
      policy.Expire(TimeSpan.FromDays(30));
    }
  );
});

builder.Services.AddHttpContextAccessor();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

// The client models enums as string unions, so every enum leaves the server by name. Registering the
// converter here covers enums that carry no [JsonConverter] attribute, including those defined in
// the integration package. Numbers are still accepted on input.
builder.Services.Configure<JsonOptions>(options =>
{  
  options.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
  options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
  options.SerializerOptions.WriteIndented = false;
});
builder.Services.AddSignalR().AddJsonProtocol(options =>
  {
    options.PayloadSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
    options.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter());
    options.PayloadSerializerOptions.WriteIndented = false;
  });

var isDev = builder.Environment.IsDevelopment();
if (isDev)
{
  builder.Services.AddCors(options =>
  {
    options.AddPolicy(
      "DevCorsPolicy",
      policy =>
      {
        policy.WithOrigins("http://localhost:4200").AllowAnyHeader().AllowAnyMethod().AllowCredentials();
      }
    );
  });
}

builder.Services.AddOverseerDependencies(context);
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).UseOverseerAuthentication(isDev);

builder
  .Services.AddAuthorizationBuilder()
  .AddPolicy(
    AccessLevel.Readonly.ToString(),
    policy => policy.RequireRole(AccessLevel.Readonly.ToString(), AccessLevel.User.ToString(), AccessLevel.Administrator.ToString())
  )
  .AddPolicy(AccessLevel.User.ToString(), policy => policy.RequireRole(AccessLevel.User.ToString(), AccessLevel.Administrator.ToString()))
  .AddPolicy(AccessLevel.Administrator.ToString(), policy => policy.RequireRole(AccessLevel.Administrator.ToString()));
var app = builder.Build();

XmlConfigurator.Configure(new FileInfo(Path.Combine(app.Environment.ContentRootPath, "log4net.config")));

app.UseWebSockets();

if (isDev)
{
  app.UseCors("DevCorsPolicy");
  app.UseSwagger();
  app.UseSwaggerUI();
}

app.HandleOverseerExceptions();
app.UseAuthentication();
app.UseAuthorization();
app.UseOutputCache();
app.MapOverseerApi();
app.MapHub<StatusHub>("/push/status").RequireAuthorization();
app.MapHub<NotificationHub>("/push/notifications").RequireAuthorization();

// ASPNETCORE_URLS wins when it is set (that is how the container chooses its port); otherwise the
// configured local port is used.
var url = $"http://*:{settings.LocalPort}";
var bindExplicitly = string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_URLS"));

if (!isDev)
{
  app.UseStaticFiles(new StaticFileOptions { FileProvider = new PhysicalFileProvider(Path.Combine(app.Environment.ContentRootPath, "browser")) });

  app.UseSpa(spa =>
  {
    spa.Options.SourcePath = "/browser";
    spa.Options.DefaultPageStaticFileOptions = new StaticFileOptions
    {
      FileProvider = new PhysicalFileProvider(Path.Combine(app.Environment.ContentRootPath, "browser")),
    };
  });
}

// Monitoring is started by PluginInitializationService once plugins are loaded.
if (bindExplicitly)
  await app.RunAsync(url);
else
  await app.RunAsync();
