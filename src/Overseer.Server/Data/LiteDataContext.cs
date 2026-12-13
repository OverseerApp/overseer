using System.Collections.Concurrent;
using System.Reflection.PortableExecutable;
using LiteDB;
using log4net;

namespace Overseer.Server.Data;

public class LiteDataContext : IDataContext
{
  static readonly ILog Log = LogManager.GetLogger(typeof(LiteDataContext));

  private const string DatabasePath = "Overseer.db";

  readonly ConcurrentDictionary<Type, object> _repositoryCache = new();

  /// <summary>
  /// Serializes creation of the first repository/value store for any type.
  ///
  /// LiteDB 5.0.21 caches entity mappers in a plain <c>Dictionary</c> and publishes a new
  /// <see cref="EntityMapper"/> into that cache *before* its <c>Members</c> list is populated
  /// (see <c>BsonMapper.BuildAddEntityMapper</c>). <c>GetEntityMapper</c> then reads the cache
  /// outside its lock, so a concurrent caller can observe a half built mapper with no <c>_id</c>
  /// member. <see cref="LiteCollection{T}"/> captures that member once, in its constructor, and
  /// silently falls back to <c>ObjectId</c> auto ids - which makes inserts persist a literal
  /// <c>"_id": 0</c> and never write the generated id back onto the entity.
  ///
  /// Building repositories under a lock guarantees the mapper for a given entity type is only ever
  /// built by one thread, so a collection can never capture a partially built mapper.
  /// </summary>
  readonly Lock _creationSync = new();

  public LiteDatabase Database { get; }

  public LiteDataContext()
    : this(DatabasePath) { }

  public LiteDataContext(string connectionString)
  {
    Database = new LiteDatabase($"Filename={GetDefaultPath(connectionString)}; Connection=Shared");
  }

  public string GetDefaultPath(string connectionString = DatabasePath)
  {
    var userDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    var dbPath = Path.Combine(userDirectory, connectionString);

    // if there is no database in the user directory, but there is one
    // locally move it to the user directory. This moves the db file
    // out of the app directory to avoid potentially being deleted during an update.
    if (!File.Exists(dbPath) && File.Exists(connectionString))
    {
      try
      {
        Log.Info($"Moving {connectionString} to {dbPath}...");
        File.Move(connectionString, dbPath);
        Log.Info($"Successfully moved {connectionString} to {dbPath}!");
      }
      catch (Exception ex)
      {
        Log.Error($"Failed to move {connectionString} to {dbPath}.", ex);
      }
    }

    return dbPath;
  }

  public string GetBackupPath()
  {
    return $"{GetDefaultPath()}.bak";
  }

  public IRepository<T> Repository<T>()
    where T : class
  {
    // GetOrAdd may run the factory on several threads at once, so the actual construction is locked.
    if (_repositoryCache.TryGetValue(typeof(T), out var cached))
    {
      return (IRepository<T>)cached;
    }

    lock (_creationSync)
    {
      var repository = (IRepository<T>)
        _repositoryCache.GetOrAdd(
          typeof(T),
          type =>
          {
            if (typeof(T).GetProperty("Id") == null)
            {
              throw new InvalidOperationException($"Type {typeof(T).Name} does not have an 'Id' property and cannot be used as a repository entity.");
            }

            return new LiteRepository<T>(Database);
          }
        );

      return repository;
    }
  }

  public IValueStore ValueStore()
  {
    // Not cached, so every call builds a LiteCollection<ValueRecord> and may build its mapper.
    lock (_creationSync)
    {
      return new LiteValueStore(Database);
    }
  }

  public void Dispose()
  {
    Database.Dispose();
  }
}
