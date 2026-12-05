using Microsoft.Data.Sqlite;
using Observer.Infrastructure;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed class StorageHealthTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ObserverStorageHealth", Guid.NewGuid().ToString("N"));
    [Fact]
    public void ValidDatabasePassesBeforeAndAfterInitialization()
    {
        var store = new ObserverStore(Path.Combine(_root, "healthy.db"));
        store.ValidateIntegrity(); store.Initialize(); store.ValidateIntegrity();
    }
    [Fact]
    public void InvalidFileIsRejectedWithoutBeingRecreated()
    {
        Directory.CreateDirectory(_root); var path = Path.Combine(_root, "corrupt.db");
        var evidence = Enumerable.Repeat((byte)0x5A, 8192).ToArray(); File.WriteAllBytes(path, evidence);
        var store = new ObserverStore(path);
        Assert.Throws<SqliteException>(store.ValidateIntegrity);
        Assert.Equal(evidence, File.ReadAllBytes(path));
    }
    [Fact]
    public void InvalidRelationsAreRejected()
    {
        var path = Path.Combine(_root, "relations.db"); var store = new ObserverStore(path); store.Initialize();
        using (var db = new SqliteConnection($"Data Source={path}"))
        {
            db.Open(); using var cmd = db.CreateCommand();
            cmd.CommandText = "PRAGMA foreign_keys=OFF; INSERT INTO AddressBindings(WatchId,ScopeId) VALUES('missing-watch','missing-scope')"; cmd.ExecuteNonQuery();
        }
        Assert.Throws<InvalidDataException>(store.ValidateIntegrity);
    }
    public void Dispose() { SqliteConnection.ClearAllPools(); if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
