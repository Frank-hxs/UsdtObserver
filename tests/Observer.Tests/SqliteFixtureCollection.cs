namespace Observer.Tests;

// Fixtures intentionally clear process-wide SQLite pools before deleting their temporary databases.
// Keep their cleanup isolated; concurrency exercised explicitly inside individual tests is unchanged.
[CollectionDefinition("SQLite fixtures", DisableParallelization = true)]
public sealed class SqliteFixtureCollection;
