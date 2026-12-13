using LiteDB;
using Overseer.Server.Integration.Machines;
using Overseer.Server.Models;

namespace Overseer.Server.Data;

/// <summary>
/// Forces LiteDB to build the <see cref="EntityMapper"/> for every repository entity before the
/// server starts handling requests.
///
/// LiteDB 5.0.21 publishes an <see cref="EntityMapper"/> into its global cache before populating
/// the mapper's members and reads that cache without synchronization, so two threads that request
/// the same entity type for the first time can hand each other a mapper with no <c>_id</c> member.
/// Warming the mappers up front means the race window is closed before any request can hit it, and
/// <see cref="LiteDataContext"/>'s creation lock keeps it closed afterwards.
/// </summary>
public static class LiteMapperWarmup
{
  /// <summary>
  /// Entity types resolved through <see cref="IDataContext.Repository{T}"/> plus the value store
  /// record. A mapper that is missing its <c>_id</c> member makes the collection fall back to
  /// <see cref="BsonAutoId.ObjectId"/> auto ids, which persists a literal <c>"_id": 0</c> and never
  /// writes the generated id back onto the entity.
  /// </summary>
  public static void WarmUp()
  {
    // Entity<T>() resolves and caches the mapper through LiteDB's public API.
    BsonMapper.Global.Entity<User>();
    BsonMapper.Global.Entity<Machine>();
    BsonMapper.Global.Entity<MachineJob>();
    BsonMapper.Global.Entity<Notification>();
    BsonMapper.Global.Entity<CertificateDetails>();
    BsonMapper.Global.Entity<LiteValueStore.ValueRecord>();
  }
}
