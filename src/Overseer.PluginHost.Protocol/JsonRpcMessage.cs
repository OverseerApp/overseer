using System.Text.Json;
using System.Text.Json.Serialization;

namespace Overseer.PluginHost.Protocol;

/// <summary>
/// JSON-RPC 2.0 envelope shared by requests, responses and notifications.
/// </summary>
public sealed class JsonRpcMessage
{
  [JsonPropertyName("jsonrpc")]
  public string JsonRpc { get; set; } = "2.0";

  /// <summary>
  /// Present on requests and their responses; absent on notifications.
  /// </summary>
  [JsonPropertyName("id")]
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public string? Id { get; set; }

  [JsonPropertyName("method")]
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public string? Method { get; set; }

  [JsonPropertyName("params")]
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public JsonElement? Params { get; set; }

  [JsonPropertyName("result")]
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public JsonElement? Result { get; set; }

  [JsonPropertyName("error")]
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public JsonRpcError? Error { get; set; }

  public bool IsRequest => Id is not null && Method is not null;

  public bool IsNotification => Id is null && Method is not null;

  public bool IsResponse => Id is not null && Method is null;
}

public sealed class JsonRpcError
{
  [JsonPropertyName("code")]
  public int Code { get; set; }

  [JsonPropertyName("message")]
  public string Message { get; set; } = string.Empty;

  /// <summary>
  /// Machine readable detail, e.g. an OverseerException message key.
  /// </summary>
  [JsonPropertyName("data")]
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public JsonElement? Data { get; set; }
}

/// <summary>
/// Names of the methods on the wire. Kept in one place so the host and the server cannot drift.
/// </summary>
public static class RpcMethods
{
  // server -> host
  public const string Initialize = "initialize";
  public const string GetMachineTypes = "getMachineTypes";
  public const string ConfigureMachine = "configureMachine";
  public const string StartProvider = "startProvider";
  public const string StopProvider = "stopProvider";
  public const string PauseJob = "pauseJob";
  public const string ResumeJob = "resumeJob";
  public const string CancelJob = "cancelJob";
  public const string StartAnalysis = "startAnalysis";
  public const string StopAnalysis = "stopAnalysis";
  public const string AnalyzeFrame = "analyzeFrame";
  public const string Shutdown = "shutdown";

  // host -> server
  public const string Ready = "ready";
  public const string StatusUpdated = "statusUpdated";
  public const string Log = "log";
  public const string ProviderFaulted = "providerFaulted";
  public const string Heartbeat = "heartbeat";
  public const string GetSettings = "getSettings";
  public const string SetSettings = "setSettings";
  public const string RemoveSettings = "removeSettings";
  public const string CertificateException = "certificateException";
}

public static class RpcErrorCodes
{
  public const int InternalError = -32603;
  public const int MethodNotFound = -32601;
  public const int InvalidParams = -32602;
  public const int PluginFaulted = -32000;
}

/// <summary>
/// JSON options used for every payload on the wire. Enum members are written as strings so the
/// payloads stay readable and stable across enum reordering.
/// </summary>
public static class RpcJson
{
  public static readonly JsonSerializerOptions Options = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    Converters = { new JsonStringEnumConverter() },
  };
}
