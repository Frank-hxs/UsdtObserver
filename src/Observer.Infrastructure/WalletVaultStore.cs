using System.Data.Common;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Observer.Core;

namespace Observer.Infrastructure;

/// <summary>Independent password-encrypted storage for ordinary self-owned TRON receiving wallets.</summary>
public sealed partial class WalletVaultStore
{
    private const int ApplicationId = 0x57564C54;
    private const int Version = 1;
    private const int Iterations = 600_000;
    private const int MaxIterations = 1_200_000;
    private const int TagLength = 16;
    private const string HeaderSchema = "CREATE TABLE VaultHeader(Singleton INTEGER PRIMARY KEY CHECK(Singleton=1), VaultId TEXT NOT NULL, Iterations INTEGER NOT NULL, Salt BLOB NOT NULL, CheckNonce BLOB NOT NULL, CheckCipher BLOB NOT NULL, CheckTag BLOB NOT NULL, CreatedUtc INTEGER NOT NULL CHECK(CreatedUtc>0), WalletCount INTEGER NOT NULL CHECK(WalletCount>=0), LastCreatedUtc INTEGER NOT NULL CHECK(LastCreatedUtc>=0))";
    private const string SessionSchema = "CREATE TABLE VaultSessions(SessionId TEXT PRIMARY KEY, Nonce BLOB NOT NULL, Ciphertext BLOB NOT NULL, Tag BLOB NOT NULL, CreatedUtc INTEGER NOT NULL CHECK(CreatedUtc>0))";
    private const string WalletSchema = "CREATE TABLE VaultWallets(Id INTEGER PRIMARY KEY, Chain INTEGER NOT NULL CHECK(Chain=2), Address TEXT NOT NULL UNIQUE, SessionId TEXT NOT NULL REFERENCES VaultSessions(SessionId), Nonce BLOB NOT NULL, Ciphertext BLOB NOT NULL, Tag BLOB NOT NULL, CreatedUtc INTEGER NOT NULL CHECK(CreatedUtc>0), UNIQUE(SessionId,Nonce))";
    private const string SyncSchema = "CREATE TABLE VaultCatalogSync(Singleton INTEGER PRIMARY KEY CHECK(Singleton=1), CatalogId TEXT NOT NULL, LastWalletId INTEGER NOT NULL CHECK(LastWalletId>=0))";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly string[] _protectedPaths;
    public string DatabasePath { get; }
    private string LeasePath => DatabasePath + ".lease";

    public WalletVaultStore(string vaultPath, string monitoringDatabasePath, string catalogPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(vaultPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(monitoringDatabasePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(catalogPath);
        DatabasePath = Path.GetFullPath(vaultPath);
        _protectedPaths = [Path.GetFullPath(monitoringDatabasePath), Path.GetFullPath(catalogPath)];
        foreach (var path in _protectedPaths)
            if (RelatedPaths(DatabasePath).Intersect(RelatedPaths(path), StringComparer.OrdinalIgnoreCase).Any())
                throw new ArgumentException("钱包密钥库必须与监控数据库和公开地址目录使用不同文件", nameof(vaultPath));
    }

    public async Task CreateAsync(byte[] passwordUtf8, CancellationToken token = default)
    {
        if (StorageRegistry.IsMySql(DatabasePath)) { await CreateMySqlAsync(passwordUtf8, token).ConfigureAwait(false); return; }
        var password = CopyPassword(passwordUtf8);
        try
        {
            await RunAsync(() =>
            {
                token.ThrowIfCancellationRequested();
                if (File.Exists(DatabasePath)) throw new InvalidOperationException("钱包密钥库已存在，请解锁现有文件");
                Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
                using var lease = AcquireLease();
                if (File.Exists(DatabasePath)) throw new InvalidOperationException("钱包密钥库已存在，请解锁现有文件");
                var staging = DatabasePath + ".creating-" + Guid.NewGuid().ToString("N");
                byte[]? kek = null;
                try
                {
                    var id = Guid.NewGuid().ToString("N"); var created = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    var salt = RandomNumberGenerator.GetBytes(32);
                    kek = Derive(password, salt, Iterations); token.ThrowIfCancellationRequested();
                    var check = RandomNumberGenerator.GetBytes(32);
                    Encrypted verifier;
                    try { verifier = Encrypt(kek, check, HeaderAad(id, salt, Iterations, created)); }
                    finally { CryptographicOperations.ZeroMemory(check); }
                    using (new FileStream(staging, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None)) { }
                    using (var c = Open(SqliteOpenMode.ReadWrite, staging))
                    {
                        using var budget = new QueryBudget(c, token, enforceReadLimit: false);
                        using var cmd = c.CreateCommand(); cmd.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON"; cmd.ExecuteNonQuery();
                        using var tx = c.BeginTransaction(); cmd.Transaction = tx;
                        cmd.CommandText = HeaderSchema + ";" + SessionSchema + ";" + WalletSchema + ";" + SyncSchema + "; PRAGMA application_id=" + ApplicationId + "; PRAGMA user_version=" + Version;
                        cmd.ExecuteNonQuery();
                        cmd.CommandText = "INSERT INTO VaultHeader VALUES(1,$id,$iterations,$salt,$nonce,$cipher,$tag,$created,0,0)";
                        cmd.Parameters.AddWithValue("$id", id); cmd.Parameters.AddWithValue("$iterations", Iterations); cmd.Parameters.AddWithValue("$salt", salt);
                        AddEncrypted(cmd, verifier); cmd.Parameters.AddWithValue("$created", created); cmd.ExecuteNonQuery();
                        token.ThrowIfCancellationRequested(); tx.Commit();
                    }
                    token.ThrowIfCancellationRequested(); File.Move(staging, DatabasePath);
                }
                finally { if (kek != null) CryptographicOperations.ZeroMemory(kek); DeleteStaging(staging); }
            }, token).ConfigureAwait(false);
        }
        finally { CryptographicOperations.ZeroMemory(password); }
    }

    public async Task<WalletVaultSession> UnlockAsync(byte[] passwordUtf8, CancellationToken token = default)
    {
        var password = CopyPassword(passwordUtf8);
        try
        {
            return await RunAsync(() =>
            {
                EnsureExists(); token.ThrowIfCancellationRequested();
                IDisposable? lease = AcquireLease(); byte[]? kek = null; byte[]? dek = null;
                try
                {
                    using var c = Open(SqliteOpenMode.ReadWrite);
                    using var budget = new QueryBudget(c, token, enforceReadLimit: false);
                    var header = ReadHeader(c);
                    kek = Derive(password, header.Salt, header.Iterations); token.ThrowIfCancellationRequested();
                    var check = new byte[32];
                    try { Decrypt(kek, header.Check, HeaderAad(header.VaultId, header.Salt, header.Iterations, header.CreatedUtc), check); }
                    catch (CryptographicException) { throw new CryptographicException("密码错误或钱包密钥库认证失败"); }
                    finally { CryptographicOperations.ZeroMemory(check); }
                    var sessionId = Guid.NewGuid().ToString("N"); var created = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    dek = RandomNumberGenerator.GetBytes(32);
                    var wrapped = Encrypt(kek, dek, SessionAad(header.VaultId, sessionId, created));
                    using var cmd = c.CreateCommand();
                    if (!RelationalConnection.IsMySqlConnection(c)) { cmd.CommandText = "PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON"; cmd.ExecuteNonQuery(); }
                    using var tx = c.BeginTransaction(); cmd.Transaction = tx;
                    cmd.CommandText = "INSERT INTO VaultSessions VALUES($id,$nonce,$cipher,$tag,$created)";
                    cmd.Parameters.AddWithValue("$id", sessionId); cmd.Parameters.AddWithValue("$created", created); AddEncrypted(cmd, wrapped); cmd.ExecuteNonQuery();
                    token.ThrowIfCancellationRequested();
                    if (lease is StorageBackend.IVerifiedLease verifiedLease) verifiedLease.VerifyHeld();
                    tx.Commit();
                    var session = new WalletVaultSession(this, header.VaultId, sessionId, lease, kek, dek);
                    lease = null; kek = null; dek = null; return session;
                }
                finally
                {
                    lease?.Dispose(); if (kek != null) CryptographicOperations.ZeroMemory(kek); if (dek != null) CryptographicOperations.ZeroMemory(dek);
                }
            }, token).ConfigureAwait(false);
        }
        finally { CryptographicOperations.ZeroMemory(password); }
    }

    public Task<WalletVaultSummary> SummaryAsync(CancellationToken token = default) => RunAsync(() =>
    {
        using var c = OpenExisting(); using var budget = new QueryBudget(c, token);
        var header = ReadHeader(c); return new WalletVaultSummary(header.VaultId, header.Count, header.LastCreatedUtc, Version);
    }, token);

    /// <summary>Public metadata only. Use the unlocked session's page API for authenticated recovery/reconciliation.</summary>
    public Task<WalletVaultPage> ReadPageAsync(long? afterId = null, int pageSize = 50, CancellationToken token = default)
    {
        ValidatePage(afterId, pageSize);
        return RunAsync(() =>
        {
            using var c = OpenExisting(); using var budget = new QueryBudget(c, token); _ = ReadHeader(c);
            return ReadPage(c, afterId, pageSize);
        }, token);
    }

    /// <summary>Encrypted online backup with exclusive vault lease. An unlocked generation session must be disposed first.</summary>
    public Task BackupAsync(string targetPath, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath); var target = Path.GetFullPath(targetPath);
        foreach (var path in _protectedPaths.Append(DatabasePath))
            if (RelatedPaths(target).Intersect(RelatedPaths(path), StringComparer.OrdinalIgnoreCase).Any())
                throw new ArgumentException("备份目标必须是新的独立文件", nameof(targetPath));
        if (StorageRegistry.IsMySql(DatabasePath)) return BackupMySqlAsync(target, token);
        return RunAsync(() =>
        {
            EnsureExists(); using var lease = AcquireLease();
            if (File.Exists(target)) throw new IOException("备份目标已存在，禁止覆盖");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!); var staging = target + ".backup-" + Guid.NewGuid().ToString("N");
            try
            {
                using (var source = OpenExisting())
                {
                    _ = ReadHeader(source);
                    using (new FileStream(staging, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None)) { }
                    using var destination = Open(SqliteOpenMode.ReadWrite, staging);
                    var backup = SQLitePCL.raw.sqlite3_backup_init(((SqliteConnection)destination).Handle, "main", ((SqliteConnection)source).Handle, "main");
                    if (backup == null || backup.IsInvalid) throw new IOException("无法启动加密钱包库备份");
                    try
                    {
                        var retries = 0;
                        while (true)
                        {
                            token.ThrowIfCancellationRequested(); var code = SQLitePCL.raw.sqlite3_backup_step(backup, 128);
                            if (code == SQLitePCL.raw.SQLITE_DONE) break;
                            if (code == SQLitePCL.raw.SQLITE_OK) { retries = 0; continue; }
                            if (code is SQLitePCL.raw.SQLITE_BUSY or SQLitePCL.raw.SQLITE_LOCKED && ++retries <= 100)
                            { token.WaitHandle.WaitOne(10); continue; }
                            throw new IOException("加密钱包库备份未完成");
                        }
                    }
                    finally { if (SQLitePCL.raw.sqlite3_backup_finish(backup) != SQLitePCL.raw.SQLITE_OK) throw new IOException("加密钱包库备份未能完成提交"); }
                }
                token.ThrowIfCancellationRequested(); File.Move(staging, target);
            }
            finally { DeleteStaging(staging); }
        }, token);
    }

    internal Task<IReadOnlyList<WalletVaultEntry>> SaveAsync(WalletVaultSession session, IReadOnlyList<WalletVaultKey> keys, CancellationToken token) => RunAsync<IReadOnlyList<WalletVaultEntry>>(() =>
    {
        using var c = Open(SqliteOpenMode.ReadWrite); using var budget = new QueryBudget(c, token, enforceReadLimit: false);
        var header = ReadHeader(c); CheckVault(session, header);
        using var cmd = c.CreateCommand();
        if (!RelationalConnection.IsMySqlConnection(c)) { cmd.CommandText = "PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON"; cmd.ExecuteNonQuery(); }
        using var tx = c.BeginTransaction(); cmd.Transaction = tx; List<WalletVaultEntry> saved = [];
        foreach (var key in keys)
        {
            token.ThrowIfCancellationRequested();
            if (TronWalletGenerator.DeriveAddress(key.PrivateKey) != key.Address) throw new CryptographicException("钱包地址与密钥不一致");
            var id = checked(header.Count + saved.Count + 1); var created = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var entry = new WalletVaultEntry(id, Chain.Tron, key.Address, created, session.SessionId);
            var encrypted = Encrypt(session.DataKey, key.PrivateKey, WalletAad(session.VaultId, session.SessionId, entry), session.NextNonce());
            cmd.CommandText = "INSERT INTO VaultWallets VALUES($id,$chain,$address,$session,$nonce,$cipher,$tag,$created)"; cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("$id", id); cmd.Parameters.AddWithValue("$chain", (int)Chain.Tron); cmd.Parameters.AddWithValue("$address", key.Address);
            cmd.Parameters.AddWithValue("$session", session.SessionId); cmd.Parameters.AddWithValue("$created", created); AddEncrypted(cmd, encrypted); cmd.ExecuteNonQuery(); saved.Add(entry);
        }
        cmd.Parameters.Clear(); cmd.CommandText = "UPDATE VaultHeader SET WalletCount=$count,LastCreatedUtc=MAX(LastCreatedUtc,$created) WHERE Singleton=1";
        cmd.Parameters.AddWithValue("$count", checked(header.Count + saved.Count)); cmd.Parameters.AddWithValue("$created", saved.Max(entry => entry.CreatedUtc)); cmd.ExecuteNonQuery();
        token.ThrowIfCancellationRequested(); session.VerifyLeaseHeld(); tx.Commit(); return saved;
    }, token);

    internal Task<byte[]> DecryptAsync(WalletVaultSession session, long id, CancellationToken token, string? expectedSessionId = null) => RunAsync(() =>
    {
        using var c = OpenExisting(); using var budget = new QueryBudget(c, token); CheckVault(session, ReadHeader(c));
        return DecryptRow(c, session, id, expectedSessionId);
    }, token);

    internal Task<long> ReadSyncAsync(WalletVaultSession session, string catalogId, CancellationToken token) => RunAsync(() =>
    {
        ValidateCatalogId(catalogId); using var c = OpenExisting(); using var budget = new QueryBudget(c, token); CheckVault(session, ReadHeader(c));
        using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT LastWalletId FROM VaultCatalogSync WHERE Singleton=1 AND CatalogId=$catalog";
        cmd.Parameters.AddWithValue("$catalog", catalogId); return Convert.ToInt64(cmd.ExecuteScalar() ?? 0, System.Globalization.CultureInfo.InvariantCulture);
    }, token);

    internal Task SaveSyncAsync(WalletVaultSession session, string catalogId, long id, CancellationToken token, bool reset) => RunAsync(() =>
    {
        ValidateCatalogId(catalogId); if (id < 0 || reset && id != 0) throw new ArgumentOutOfRangeException(nameof(id));
        using var c = Open(SqliteOpenMode.ReadWrite); using var budget = new QueryBudget(c, token, enforceReadLimit: false);
        var header = ReadHeader(c); CheckVault(session, header); if (id > header.Count) throw new ArgumentOutOfRangeException(nameof(id), "同步进度不能超过已保存的钱包");
        using var cmd = c.CreateCommand();
        if (!RelationalConnection.IsMySqlConnection(c))
        {
            cmd.CommandText = "PRAGMA synchronous=FULL";
            cmd.ExecuteNonQuery();
        }
        using var tx = c.BeginTransaction(); cmd.Transaction = tx;
        cmd.CommandText = "SELECT LastWalletId FROM VaultCatalogSync WHERE Singleton=1 AND CatalogId=$catalog"; cmd.Parameters.AddWithValue("$catalog", catalogId);
        var existing = Convert.ToInt64(cmd.ExecuteScalar() ?? 0, System.Globalization.CultureInfo.InvariantCulture);
        if (!reset && id < existing) throw new InvalidOperationException("同步进度不能倒退，请显式重置后恢复目录");
        cmd.CommandText = "INSERT INTO VaultCatalogSync VALUES(1,$catalog,$id) ON CONFLICT(Singleton) DO UPDATE SET CatalogId=excluded.CatalogId,LastWalletId=excluded.LastWalletId";
        cmd.Parameters.AddWithValue("$id", id); cmd.ExecuteNonQuery(); token.ThrowIfCancellationRequested(); tx.Commit();
    }, token);

    private static void ValidateCatalogId(string catalogId)
    { if (!Guid.TryParseExact(catalogId, "N", out _)) throw new ArgumentException("公开目录标识格式无效", nameof(catalogId)); }

    internal Task<WalletVaultPage> ReadAuthenticatedPageAsync(WalletVaultSession session, long? afterId, int pageSize, CancellationToken token) => RunAsync(() =>
    {
        ValidatePage(afterId, pageSize); using var c = OpenExisting(); using var budget = new QueryBudget(c, token, enforceReadLimit: false);
        CheckVault(session, ReadHeader(c)); var page = ReadPage(c, afterId, pageSize);
        foreach (var row in page.Rows)
        {
            token.ThrowIfCancellationRequested(); var key = DecryptRow(c, session, row.Id);
            try { if (TronWalletGenerator.DeriveAddress(key) != row.Address) throw new CryptographicException("钱包地址与加密密钥不一致"); }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
        return page;
    }, token);

    private static byte[] DecryptRow(DbConnection c, WalletVaultSession session, long id, string? expectedSessionId = null)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT w.Id,w.Chain,w.Address,w.CreatedUtc,w.SessionId,w.Nonce,w.Ciphertext,w.Tag,s.Nonce,s.Ciphertext,s.Tag,s.CreatedUtc FROM VaultWallets w JOIN VaultSessions s ON s.SessionId=w.SessionId WHERE w.Id=$id";
        cmd.Parameters.AddWithValue("$id", id); using var r = cmd.ExecuteReader();
        if (!r.Read()) throw new KeyNotFoundException("钱包密钥记录不存在");
        var entry = ReadEntry(r); var sessionId = r.GetString(4);
        if (expectedSessionId != null && sessionId != expectedSessionId) throw new CryptographicException("密钥引用属于其他加密会话，禁止返回不同的钱包密钥");
        var sessionKey = new byte[32]; var plaintext = new byte[32];
        try
        {
            Decrypt(session.KeyEncryptionKey, new((byte[])r[8], (byte[])r[9], (byte[])r[10]), SessionAad(session.VaultId, sessionId, r.GetInt64(11)), sessionKey);
            Decrypt(sessionKey, new((byte[])r[5], (byte[])r[6], (byte[])r[7]), WalletAad(session.VaultId, sessionId, entry), plaintext);
            if (entry.Chain != Chain.Tron || TronWalletGenerator.DeriveAddress(plaintext) != entry.Address) throw new CryptographicException("钱包记录认证失败");
            return plaintext;
        }
        catch { CryptographicOperations.ZeroMemory(plaintext); throw; }
        finally { CryptographicOperations.ZeroMemory(sessionKey); }
    }

    private static WalletVaultPage ReadPage(DbConnection c, long? afterId, int pageSize)
    {
        using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT Id,Chain,Address,CreatedUtc,SessionId FROM VaultWallets WHERE Id>$after ORDER BY Id LIMIT $limit";
        cmd.Parameters.AddWithValue("$after", afterId ?? 0); cmd.Parameters.AddWithValue("$limit", pageSize + 1); using var reader = cmd.ExecuteReader();
        List<WalletVaultEntry> rows = []; while (reader.Read()) rows.Add(ReadEntry(reader));
        var more = rows.Count > pageSize; if (more) rows.RemoveAt(rows.Count - 1); return new(rows, more ? rows[^1].Id : null);
    }
    private static WalletVaultEntry ReadEntry(DbDataReader r) => new(r.GetInt64(0), (Chain)r.GetInt32(1), r.GetString(2), r.GetInt64(3), r.GetString(4));
    private static void ValidatePage(long? afterId, int pageSize)
    { if (afterId < 0) throw new ArgumentOutOfRangeException(nameof(afterId)); if (pageSize is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(pageSize)); }
    private static void CheckVault(WalletVaultSession session, Header header)
    { if (session.VaultId != header.VaultId) throw new CryptographicException("钱包密钥库身份已改变"); }

    private sealed record Header(string VaultId, int Iterations, byte[] Salt, Encrypted Check, long CreatedUtc, long Count, long LastCreatedUtc);
    private static Header ReadHeader(DbConnection c)
    {
        using var cmd = c.CreateCommand(); cmd.CommandText = "PRAGMA application_id";
        if (RelationalConnection.IsMySqlConnection(c))
            MySqlSchema.VerifyManagedStructure((MySqlConnector.MySqlConnection)RelationalConnection.Unwrap(c), RelationalStoreRole.Vault);
        else
        {
        if (Convert.ToInt32(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) != ApplicationId) throw new InvalidDataException("文件不是受支持的钱包密钥库");
        cmd.CommandText = "PRAGMA user_version";
        if (Convert.ToInt32(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) != Version) throw new InvalidDataException("钱包密钥库版本不兼容");
        cmd.CommandText = "SELECT name,sql FROM sqlite_schema WHERE name NOT GLOB 'sqlite_*' ORDER BY name";
        using (var r = cmd.ExecuteReader())
        {
            foreach (var expected in new[] { ("VaultCatalogSync", SyncSchema), ("VaultHeader", HeaderSchema), ("VaultSessions", SessionSchema), ("VaultWallets", WalletSchema) })
                if (!r.Read() || r.GetString(0) != expected.Item1 || r.GetString(1) != expected.Item2) throw new InvalidDataException("钱包密钥库结构不兼容");
            if (r.Read()) throw new InvalidDataException("钱包密钥库包含未知结构");
        }
        }
        cmd.CommandText = "SELECT VaultId,Iterations,Salt,CheckNonce,CheckCipher,CheckTag,CreatedUtc,WalletCount,LastCreatedUtc FROM VaultHeader WHERE Singleton=1";
        using var row = cmd.ExecuteReader();
        if (!row.Read()) throw new InvalidDataException("钱包密钥库头部缺失");
        var id = row.GetString(0); var rounds = row.GetInt32(1); var salt = (byte[])row[2];
        var verifier = new Encrypted((byte[])row[3], (byte[])row[4], (byte[])row[5]);
        if (!Guid.TryParseExact(id, "N", out _) || rounds is < Iterations or > MaxIterations || salt.Length != 32 || verifier.Nonce.Length != 12 || verifier.Cipher.Length != 32 || verifier.Tag.Length != TagLength || row.GetInt64(6) <= 0 || row.GetInt64(7) < 0 || row.GetInt64(8) < 0)
            throw new InvalidDataException("钱包密钥库参数无效，已拒绝解锁");
        return new(id, rounds, salt, verifier, row.GetInt64(6), row.GetInt64(7), row.GetInt64(8));
    }

    private sealed record Encrypted(byte[] Nonce, byte[] Cipher, byte[] Tag);
    private static Encrypted Encrypt(byte[] key, byte[] plaintext, byte[] aad, byte[]? nonce = null)
    {
        nonce ??= RandomNumberGenerator.GetBytes(12); var cipher = new byte[plaintext.Length]; var tag = new byte[TagLength];
        using var aes = new AesGcm(key, TagLength); aes.Encrypt(nonce, plaintext, cipher, tag, aad); return new(nonce, cipher, tag);
    }
    private static void Decrypt(byte[] key, Encrypted encrypted, byte[] aad, byte[] destination)
    {
        if (encrypted.Nonce.Length != 12 || encrypted.Tag.Length != TagLength || encrypted.Cipher.Length != destination.Length) throw new CryptographicException("钱包记录加密参数无效");
        using var aes = new AesGcm(key, TagLength); aes.Decrypt(encrypted.Nonce, encrypted.Cipher, encrypted.Tag, destination, aad);
    }
    private static void AddEncrypted(DbCommand cmd, Encrypted value)
    { cmd.Parameters.AddWithValue("$nonce", value.Nonce); cmd.Parameters.AddWithValue("$cipher", value.Cipher); cmd.Parameters.AddWithValue("$tag", value.Tag); }
    private static byte[] HeaderAad(string id, byte[] salt, int rounds, long created) => Aad("header-v1", id, Convert.ToHexString(salt), rounds.ToString(System.Globalization.CultureInfo.InvariantCulture), created.ToString(System.Globalization.CultureInfo.InvariantCulture));
    private static byte[] SessionAad(string vaultId, string sessionId, long created) => Aad("session-v1", vaultId, sessionId, created.ToString(System.Globalization.CultureInfo.InvariantCulture));
    private static byte[] WalletAad(string vaultId, string sessionId, WalletVaultEntry entry) => Aad("wallet-v1", vaultId, sessionId, entry.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), ((int)entry.Chain).ToString(System.Globalization.CultureInfo.InvariantCulture), entry.Address, entry.CreatedUtc.ToString(System.Globalization.CultureInfo.InvariantCulture));
    private static byte[] Aad(params string[] fields)
    {
        using var stream = new MemoryStream(); using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true)) foreach (var field in fields) writer.Write(field);
        return stream.ToArray();
    }
    private static byte[] Derive(byte[] password, byte[] salt, int rounds) => Rfc2898DeriveBytes.Pbkdf2(password, salt, rounds, HashAlgorithmName.SHA256, 32);
    private static byte[] CopyPassword(byte[] value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length is < 12 or > 1024) throw new ArgumentException("密码 UTF-8 长度应为 12 至 1024 字节", nameof(value));
        var copy = value.ToArray();
        try { _ = StrictUtf8.GetCharCount(copy); return copy; }
        catch (DecoderFallbackException) { CryptographicOperations.ZeroMemory(copy); throw new ArgumentException("密码必须使用有效 UTF-8 编码", nameof(value)); }
    }
    private IDisposable AcquireLease()
    {
        if (StorageRegistry.IsMySql(DatabasePath)) return StorageBackend.AcquireVaultLease(DatabasePath);
        try { return new FileStream(LeasePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { throw new InvalidOperationException("钱包密钥库正在使用，请先停止并关闭当前钱包任务"); }
    }
    private void EnsureExists() { if (!StorageBackend.HasData(DatabasePath)) throw new InvalidOperationException("钱包密钥库尚未创建"); }
    private DbConnection OpenExisting() { EnsureExists(); return Open(SqliteOpenMode.ReadOnly); }
    private DbConnection Open(SqliteOpenMode mode, string? path = null)
    {
        if (path == null && StorageRegistry.IsMySql(DatabasePath))
            return RelationalConnection.Open(DatabasePath, new SqliteConnectionStringBuilder { DataSource = DatabasePath, Mode = mode, Pooling = false, DefaultTimeout = 1 }.ToString());
        var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path ?? DatabasePath, Mode = mode, Pooling = false, DefaultTimeout = 1 }.ToString());
        try { c.Open(); return c; } catch { c.Dispose(); throw; }
    }
    private static IEnumerable<string> RelatedPaths(string path) => [path, path + "-wal", path + "-shm", path + "-journal", path + ".lease"];
    private static void DeleteStaging(string path) { foreach (var file in RelatedPaths(path)) if (File.Exists(file)) File.Delete(file); }
    private static async Task RunAsync(Action work, CancellationToken token)
    { await RunAsync(() => { work(); return true; }, token).ConfigureAwait(false); }
    private static async Task<T> RunAsync<T>(Func<T> work, CancellationToken token)
    {
        try { return await Task.Run(() => { token.ThrowIfCancellationRequested(); return work(); }, token).ConfigureAwait(false); }
        catch (DbException ex) when (token.IsCancellationRequested) { throw new OperationCanceledException("钱包操作已取消，请重新核对已提交进度", ex, token); }
    }
}

/// <summary>One exclusive unlock session, with a new record encryption key for every unlock, including restored backups.</summary>
public sealed class WalletVaultSession : IDisposable, IAsyncDisposable
{
    private readonly WalletVaultStore _store;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IDisposable? _lease;
    private bool _disposed;
    private uint _nonceCounter;
    internal byte[] KeyEncryptionKey { get; }
    internal byte[] DataKey { get; }
    public string VaultId { get; }
    public string SessionId { get; }
    internal WalletVaultSession(WalletVaultStore store, string vaultId, string sessionId, IDisposable lease, byte[] kek, byte[] dek)
    { _store = store; VaultId = vaultId; SessionId = sessionId; _lease = lease; KeyEncryptionKey = kek; DataKey = dek; }

    public async Task<IReadOnlyList<WalletVaultEntry>> SaveBatchAsync(IReadOnlyList<WalletVaultKey> keys, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(keys); if (keys.Count is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(keys));
        List<WalletVaultKey> copies = [];
        try
        {
            foreach (var key in keys)
            {
                token.ThrowIfCancellationRequested(); ArgumentNullException.ThrowIfNull(key); ArgumentNullException.ThrowIfNull(key.PrivateKey);
                if (key.PrivateKey.Length != 32) throw new ArgumentException("钱包密钥长度必须为 32 字节", nameof(keys));
                var copy = key.PrivateKey.ToArray(); copies.Add(new(key.Address, copy));
            }
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try { ThrowIfDisposed(); return await _store.SaveAsync(this, copies, token).ConfigureAwait(false); }
            finally { _gate.Release(); }
        }
        finally { foreach (var key in copies) CryptographicOperations.ZeroMemory(key.PrivateKey); }
    }
    public async Task<byte[]> DecryptKeyAsync(long id, CancellationToken token = default)
    {
        if (id <= 0) throw new ArgumentOutOfRangeException(nameof(id)); await _gate.WaitAsync(token).ConfigureAwait(false);
        try { ThrowIfDisposed(); return await _store.DecryptAsync(this, id, token).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }
    /// <summary>Resolve a complete vault/session/key reference; fails closed when an older backup reused a numeric row ID.</summary>
    public async Task<byte[]> DecryptKeyAsync(long id, string expectedSessionId, CancellationToken token = default)
    {
        if (id <= 0) throw new ArgumentOutOfRangeException(nameof(id));
        if (!Guid.TryParseExact(expectedSessionId, "N", out _)) throw new ArgumentException("加密会话标识格式无效", nameof(expectedSessionId));
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try { ThrowIfDisposed(); return await _store.DecryptAsync(this, id, token, expectedSessionId).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }
    public async Task<WalletVaultSummary> SummaryAsync(CancellationToken token = default)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try { ThrowIfDisposed(); var summary = await _store.SummaryAsync(token).ConfigureAwait(false); if (summary.VaultId != VaultId) throw new CryptographicException("钱包库身份已改变"); return summary; }
        finally { _gate.Release(); }
    }
    public async Task<WalletVaultPage> ReadPageAsync(long? afterId = null, int pageSize = 50, CancellationToken token = default)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try { ThrowIfDisposed(); return await _store.ReadAuthenticatedPageAsync(this, afterId, pageSize, token).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }
    public async Task<long> ReadCatalogSyncAsync(string catalogId, CancellationToken token = default)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try { ThrowIfDisposed(); return await _store.ReadSyncAsync(this, catalogId, token).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }
    public async Task SaveCatalogSyncAsync(string catalogId, long id, CancellationToken token = default, bool reset = false)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try { ThrowIfDisposed(); await _store.SaveSyncAsync(this, catalogId, id, token, reset).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }
    internal byte[] NextNonce()
    {
        if (_nonceCounter == uint.MaxValue) throw new InvalidOperationException("当前加密会话已达容量上限，请停止并重新解锁");
        var nonce = new byte[12]; BinaryPrimitives.WriteUInt64BigEndian(nonce.AsSpan(4), ++_nonceCounter); return nonce;
    }
    internal void VerifyLeaseHeld() { if (_lease is StorageBackend.IVerifiedLease lease) lease.VerifyHeld(); }
    private void ThrowIfDisposed() { ObjectDisposedException.ThrowIf(_disposed, this); VerifyLeaseHeld(); }
    private void ReleaseResources()
    {
        if (_disposed) return; _disposed = true; CryptographicOperations.ZeroMemory(KeyEncryptionKey); CryptographicOperations.ZeroMemory(DataKey);
        _lease?.Dispose(); _lease = null;
    }
    public void Dispose()
    { _gate.Wait(); try { ReleaseResources(); } finally { _gate.Release(); } GC.SuppressFinalize(this); }
    public async ValueTask DisposeAsync()
    { await _gate.WaitAsync().ConfigureAwait(false); try { ReleaseResources(); } finally { _gate.Release(); } GC.SuppressFinalize(this); }
    ~WalletVaultSession() { ReleaseResources(); }
}
