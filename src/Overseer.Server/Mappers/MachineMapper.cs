using System.Text.Json;
using LiteDB;
using Overseer.Server.Integration.Machines;

namespace Overseer.Server.Mappers;

/// <summary>
/// LiteDB serialization for <see cref="Machine"/>.
///
/// Machines are stored as a flat document plus a JSON property bag. The concrete CLR subtype is not
/// persisted anymore: machine type is the discriminator and property metadata comes from the plugin,
/// so a machine saved by one plugin version still loads when the plugin is updated or replaced.
/// </summary>
public static class MachineMapper
{
  public static void Map()
  {
    BsonMapper.Global.RegisterType<Machine>(
      serialize: machine =>
      {
        var doc = new BsonDocument
        {
          // Always present: LiteDB only writes a generated id back to the entity when it removes an
          // empty _id from the document, so omitting it for new machines leaves Id at 0.
          ["_id"] = machine.Id,
          ["Name"] = machine.Name,
          ["Disabled"] = machine.Disabled,
          ["WebcamUrl"] = machine.WebcamUrl,
          ["WebcamOrientation"] = machine.WebcamOrientation?.ToString(),
          ["Tools"] = new BsonArray(machine.Tools.Select(tool => BsonMapper.Global.Serialize(tool))),
          ["SortIndex"] = machine.SortIndex,
          ["MachineType"] = machine.MachineType,
          ["Properties"] = new BsonDocument(machine.Properties.ToDictionary(kvp => kvp.Key, kvp => (BsonValue)kvp.Value.GetRawText())),
        };

        return doc;
      },
      deserialize: doc =>
      {
        var machine = new Machine();

        if (doc["_id"].IsInt32)
          machine.Id = doc["_id"].AsInt32;

        machine.Name = doc["Name"].AsString;
        machine.Disabled = doc["Disabled"].AsBoolean;
        machine.WebcamUrl = doc["WebcamUrl"].AsString;
        machine.WebcamOrientation = Enum.TryParse<MachineWebcamOrientation>(doc["WebcamOrientation"].AsString, out var orientation)
          ? orientation
          : null;
        machine.Tools = [.. doc["Tools"].AsArray.Select(toolDoc => BsonMapper.Global.Deserialize<MachineTool>(toolDoc))];
        machine.SortIndex = doc["SortIndex"].AsInt32;
        machine.MachineType = doc["MachineType"].AsString;

        foreach (var kvp in doc["Properties"].AsDocument)
        {
          // Values are stored as JSON text. Anything written by the 1.x mapper is a bare BsonValue,
          // so fall back to re-serializing whatever is there rather than dropping the property.
          var raw = kvp.Value.IsString ? kvp.Value.AsString : kvp.Value.ToString();
          if (string.IsNullOrWhiteSpace(raw))
            continue;

          try
          {
            using var parsed = JsonDocument.Parse(raw);
            machine.Properties[kvp.Key] = parsed.RootElement.Clone();
          }
          catch (JsonException)
          {
            machine.Properties[kvp.Key] = global::System.Text.Json.JsonSerializer.SerializeToElement(raw);
          }
        }

        return machine;
      }
    );
  }
}
