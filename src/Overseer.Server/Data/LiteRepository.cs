using System.Linq.Expressions;
using LiteDB;

namespace Overseer.Server.Data;

public class LiteRepository<T>(LiteDatabase database) : IRepository<T>
  where T : class
{
  static readonly bool UsesIntId = typeof(T).GetProperty("Id")?.PropertyType == typeof(int) || typeof(T).GetProperty("Id")?.PropertyType == typeof(int?);

  ILiteCollection<T> _collection = ResolveCollection(database);

  /// <summary>
  /// Builds the collection, retrying once if LiteDB handed us a mapper without an id member.
  ///
  /// <see cref="LiteCollection{T}"/> captures the id member and the resulting auto id type in its
  /// constructor. If that happens while another thread is still building the entity mapper, the
  /// collection silently falls back to ObjectId auto ids, and inserts then persist a literal
  /// <c>"_id": 0</c> instead of a generated id. By the time we get here the mapper is complete, so
  /// resolving the collection again is enough.
  /// </summary>
  static ILiteCollection<T> ResolveCollection(LiteDatabase database)
  {
    var collection = database.GetCollection<T>(typeof(T).Name);

    if (UsesIntId && collection.AutoId != BsonAutoId.Int32)
    {
      collection = database.GetCollection<T>(typeof(T).Name);
    }

    if (UsesIntId && collection.AutoId != BsonAutoId.Int32)
    {
      throw new InvalidOperationException(
        $"LiteDB mapped {typeof(T).Name} without an id member (auto id type {collection.AutoId}). Inserts would be stored with an unusable _id."
      );
    }

    return collection;
  }

  public IReadOnlyList<T> GetAll()
  {
    return [.. _collection.FindAll()];
  }

  public IReadOnlyList<T> Filter(Expression<Func<T, bool>> predicate)
  {
    return [.. _collection.Find(predicate)];
  }

  public T GetById(int id)
  {
    return _collection.FindById(id);
  }

  public T Get(Expression<Func<T, bool>> predicate)
  {
    return _collection.FindOne(predicate);
  }

  public void Create(T entity)
  {
    var insertedId = _collection.Insert(entity);

    // For entities with an int id, LiteDB must hand back a generated positive id. If it doesn't,
    // the document was stored with a literal default _id and the resulting entity would be unusable
    // to clients, so fail loudly rather than corrupt the database silently.
    if (UsesIntId && (!insertedId.IsInt32 || insertedId.AsInt32 <= 0))
    {
      throw new InvalidOperationException(
        $"Failed to assign a valid id to {typeof(T).Name} during insert (LiteDB returned {insertedId}). The document was stored with an unusable _id."
      );
    }
  }

  public void Update(T entity)
  {
    _collection.Update(entity);
  }

  public void Update(IEnumerable<T> entities)
  {
    _collection.Update(entities);
  }

  public void Delete(int id)
  {
    _collection.Delete(id);
  }

  public bool Exist(Expression<Func<T, bool>> predicate)
  {
    return _collection.FindOne(predicate) != null;
  }

  public int Count()
  {
    return _collection.Count();
  }

  public int Count(Expression<Func<T, bool>> predicate)
  {
    return _collection.Count(predicate);
  }

  public void Delete(Expression<Func<T, bool>> predicate)
  {
    _collection.DeleteMany(predicate);
  }

  public void DeleteAll()
  {
    _collection.DeleteAll();
  }
}
