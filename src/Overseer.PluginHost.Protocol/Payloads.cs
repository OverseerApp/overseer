using System.Text.Json;
using Overseer.Server.Integration;
using Overseer.Server.Integration.Machines;

namespace Overseer.PluginHost.Protocol;

/// <summary>
/// Payloads exchanged between the server and a plugin host process. These are plain DTOs so they
/// serialize without any plugin types being present on the receiving side.
/// </summary>
public sealed record InitializeRequest(
  string PluginId,
  string ContractVersion,
  PluginCapabilities Capabilities,
  string? SettingsDirectory
);

public sealed record InitializeResponse(
  PluginDescriptor Descriptor,
  IReadOnlyList<MachineTypeDescriptor> MachineTypes,
  PluginCapabilities Capabilities
);

public sealed record ConfigureMachineRequest(string MachineType, JsonElement Machine);

public sealed record ConfigureMachineResponse(JsonElement Machine);

public sealed record StartProviderRequest(string ProviderId, string MachineType, JsonElement Machine, int IntervalMs);

public sealed record StopProviderRequest(string ProviderId);

public sealed record ProviderRequest(string ProviderId);

public sealed record StartAnalysisRequest(string AnalyzerId, string Url);

public sealed record StopAnalysisRequest(string AnalyzerId);

public sealed record AnalyzerRequest(string AnalyzerId);

public sealed record ShutdownRequest(string Reason);

public sealed record StatusUpdatedNotification(string ProviderId, MachineStatus Status);

public sealed record LogNotification(string Level, string Message, string? Exception);

public sealed record ProviderFaultedNotification(string ProviderId, string Message);

public sealed record HeartbeatNotification(string PluginId);

public sealed record ReadyNotification(string PluginId, string Nonce);

public sealed record GetSettingsRequest(string Key, JsonElement? DefaultValue);

public sealed record SettingsResponse(JsonElement? Value);

public sealed record SetSettingsRequest(string Key, JsonElement Value);

public sealed record RemoveSettingsRequest(string Key);

public sealed record CertificateExceptionNotification(
  string Subject,
  string Issuer,
  string Thumbprint,
  string ValidFrom,
  string ValidTo
);
