using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Remote;

internal sealed class Database
{
    private readonly string _connectionString;

    public Database(string path)
    {
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Cache = SqliteCacheMode.Shared }.ToString();
        Exec("""
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS users (
                email TEXT PRIMARY KEY,
                salt TEXT NOT NULL,
                hash TEXT NOT NULL,
                created_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS sessions (
                token_hash TEXT PRIMARY KEY,
                email TEXT NOT NULL,
                created_at TEXT NOT NULL,
                expires_at TEXT NOT NULL,
                last_seen TEXT NOT NULL,
                ip TEXT,
                user_agent TEXT
            );
            CREATE TABLE IF NOT EXISTS login_log (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                time TEXT NOT NULL,
                ip TEXT,
                email TEXT,
                success INTEGER NOT NULL,
                user_agent TEXT
            );
            CREATE INDEX IF NOT EXISTS ix_login_log_time ON login_log(time);
            CREATE TABLE IF NOT EXISTS connection_log (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                email TEXT,
                ip TEXT,
                user_agent TEXT,
                started_at TEXT NOT NULL,
                ended_at TEXT,
                seconds INTEGER
            );
            CREATE INDEX IF NOT EXISTS ix_connection_log_started ON connection_log(started_at);
            CREATE TABLE IF NOT EXISTS block_log (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                time TEXT NOT NULL,
                ip TEXT,
                reason TEXT,
                path TEXT,
                user_agent TEXT
            );
            CREATE TABLE IF NOT EXISTS shares (
                id TEXT PRIMARY KEY,
                token_hash TEXT NOT NULL UNIQUE,
                pc TEXT NOT NULL,
                created_by TEXT NOT NULL,
                created_at TEXT NOT NULL,
                expires_at TEXT NOT NULL,
                joins INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE IF NOT EXISTS settings (
                key TEXT PRIMARY KEY,
                value TEXT
            );
            """);
        Migrate();
    }

    public void CloseOrphans() => Exec("UPDATE connection_log SET ended_at = started_at, seconds = 0, reason = COALESCE(reason, '갑자기 꺼져 시간을 알 수 없음') WHERE ended_at IS NULL");

    private void Migrate()
    {
        HashSet<string> cols = new();
        bool hasReason = false;
        Query("PRAGMA table_info(connection_log)", r => hasReason |= r.GetString(1) == "reason");
        if (!hasReason)
            Exec("ALTER TABLE connection_log ADD COLUMN reason TEXT");
        Query("PRAGMA table_info(users)", r => cols.Add(r.GetString(1)));
        if (!cols.Contains("totp_secret"))
            Exec("ALTER TABLE users ADD COLUMN totp_secret TEXT");
        if (!cols.Contains("totp_last_step"))
            Exec("ALTER TABLE users ADD COLUMN totp_last_step INTEGER NOT NULL DEFAULT 0");
        if (!cols.Contains("role"))
            Exec("""
                BEGIN IMMEDIATE;
                ALTER TABLE users ADD COLUMN role TEXT NOT NULL DEFAULT 'view';
                ALTER TABLE users ADD COLUMN pcs TEXT NOT NULL DEFAULT '[]';
                UPDATE users SET role = 'admin', pcs = '*';
                COMMIT;
                """);
    }

    public Access GetAccess(string email)
    {
        Access access = null;
        if (Access.IsGuest(email))
            Query("SELECT pc FROM shares WHERE id = $i AND expires_at > $n", r => access = new Access("guest", new[] { r.GetString(0) }),
                ("$i", email[Access.GuestPrefix.Length..]), ("$n", Now()));
        else
            Query("SELECT role, pcs FROM users WHERE email = $e", r => access = new Access(r.GetString(0), ParsePcs(r.GetString(1))), ("$e", Normalize(email)));
        return access;
    }

    private static string[] ParsePcs(string text)
    {
        if (text == "*")
            return null;
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<string[]>(text) ?? Array.Empty<string>();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    public bool SetAccess(string email, Access access) =>
        Exec("UPDATE users SET role = $r, pcs = $p WHERE email = $e", ("$r", access.Role),
            ("$p", access.Admin || access.Pcs == null ? "*" : System.Text.Json.JsonSerializer.Serialize(access.Pcs)), ("$e", Normalize(email))) > 0;

    public (string Id, string Token) CreateShare(string pc, string by, DateTime expires)
    {
        string id = Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();
        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        Exec("INSERT INTO shares (id, token_hash, pc, created_by, created_at, expires_at) VALUES ($i, $h, $p, $b, $n, $x)",
            ("$i", id), ("$h", HashToken(token)), ("$p", pc), ("$b", Normalize(by)), ("$n", Now()), ("$x", Stamp(expires)));
        return (id, token);
    }

    public (string Id, DateTime Expires)? FindShare(string token)
    {
        (string, DateTime)? found = null;
        Query("SELECT id, expires_at FROM shares WHERE token_hash = $h AND expires_at > $n",
            r => found = (r.GetString(0), DateTime.Parse(r.GetString(1)).ToUniversalTime()), ("$h", HashToken(token)), ("$n", Now()));
        return found;
    }

    public DateTime? ShareExpiry(string email) =>
        Scalar("SELECT expires_at FROM shares WHERE id = $i", ("$i", email[Access.GuestPrefix.Length..])) is string s ? DateTime.Parse(s).ToUniversalTime() : null;

    public void CountShareJoin(string id) => Exec("UPDATE shares SET joins = joins + 1 WHERE id = $i", ("$i", id));

    public List<(string Id, string Pc, string By, string Expires, long Joins)> ListShares()
    {
        List<(string, string, string, string, long)> list = new();
        Query("SELECT id, pc, created_by, expires_at, joins FROM shares WHERE expires_at > $n ORDER BY created_at DESC",
            r => list.Add((r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(4))), ("$n", Now()));
        return list;
    }

    public bool DeleteShare(string id) => Exec("DELETE FROM shares WHERE id = $i", ("$i", id ?? "")) > 0;

    public (string Secret, long LastStep) GetTotp(string email)
    {
        string secret = null;
        long last = 0;
        Query("SELECT totp_secret, totp_last_step FROM users WHERE email = $e", r =>
        {
            secret = r.IsDBNull(0) ? null : r.GetString(0);
            last = r.GetInt64(1);
        }, ("$e", Normalize(email)));
        return (secret, last);
    }

    public bool HasTotp(string email) => GetTotp(email).Secret != null;

    public void SetTotp(string email, string protectedSecret, long lastStep) =>
        Exec("UPDATE users SET totp_secret = $s, totp_last_step = $l WHERE email = $e",
            ("$s", protectedSecret), ("$l", lastStep), ("$e", Normalize(email)));

    public bool UseTotpStep(string email, long step) =>
        Exec("UPDATE users SET totp_last_step = $l WHERE email = $e AND totp_last_step < $l", ("$l", step), ("$e", Normalize(email))) > 0;

    public static string FilePath => Path.Combine(AppContext.BaseDirectory, "remote.db");

    public int CountUsers() => Convert.ToInt32(Scalar("SELECT COUNT(*) FROM users"));

    public List<string> UserEmails()
    {
        List<string> list = new();
        Query("SELECT email FROM users ORDER BY email", r => list.Add(r.GetString(0)));
        return list;
    }

    public List<string> AdminEmails()
    {
        List<string> list = new();
        Query("SELECT email FROM users WHERE role = 'admin' ORDER BY email", r => list.Add(r.GetString(0)));
        return list;
    }

    public string GetSetting(string key) => Scalar("SELECT value FROM settings WHERE key = $k", ("$k", key)) as string;

    public void SetSetting(string key, string value) =>
        Exec("INSERT INTO settings (key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value", ("$k", key), ("$v", value));

    public bool UserExists(string email) => Scalar("SELECT 1 FROM users WHERE email = $e", ("$e", Normalize(email))) != null;

    public List<object> ListUsers()
    {
        List<object> list = new();
        Query("SELECT email, created_at, totp_secret IS NOT NULL, role, pcs FROM users ORDER BY created_at",
            r => list.Add(new { email = r.GetString(0), created = r.GetString(1), totp = r.GetInt64(2) == 1, role = r.GetString(3), pcs = ParsePcs(r.GetString(4)) }));
        return list;
    }

    public void SetUser(string email, string password)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        SetUserHash(email, Convert.ToBase64String(salt), HashPassword(password, salt));
    }

    public void SetUserHash(string email, string salt, string hash) =>
        Exec("""
            INSERT INTO users (email, salt, hash, created_at) VALUES ($e, $s, $h, $t)
            ON CONFLICT(email) DO UPDATE SET salt = excluded.salt, hash = excluded.hash
            """, ("$e", Normalize(email)), ("$s", salt), ("$h", hash), ("$t", Now()));

    public bool DeleteUser(string email)
    {
        email = Normalize(email);
        Exec("DELETE FROM sessions WHERE email = $e", ("$e", email));
        return Exec("DELETE FROM users WHERE email = $e", ("$e", email)) > 0;
    }

    public bool Verify(string email, string password)
    {
        string salt = null, hash = null;
        Query("SELECT salt, hash FROM users WHERE email = $e", r => { salt = r.GetString(0); hash = r.GetString(1); }, ("$e", Normalize(email)));
        byte[] saltBytes = salt != null ? Convert.FromBase64String(salt) : new byte[16];
        int split = hash?.IndexOf('$') ?? -1;
        int rounds = hash == null ? Rounds : split > 0 ? int.Parse(hash[..split]) : 200_000;
        byte[] actual = Derive(password ?? "", saltBytes, rounds);
        byte[] expected = hash != null ? Convert.FromBase64String(hash[(split + 1)..]) : new byte[actual.Length];
        if (!CryptographicOperations.FixedTimeEquals(actual, expected) || hash == null)
            return false;
        if (rounds < Rounds)
            Exec("UPDATE users SET hash = $n WHERE email = $e AND hash = $o", ("$n", HashPassword(password, saltBytes)), ("$e", Normalize(email)), ("$o", hash));
        return true;
    }

    public string CreateSession(string email, TimeSpan lifetime, string ip, string userAgent)
    {
        string token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        string now = Now();
        Exec("""
            INSERT INTO sessions (token_hash, email, created_at, expires_at, last_seen, ip, user_agent)
            VALUES ($k, $e, $n, $x, $n, $ip, $ua)
            """, ("$k", HashToken(token)), ("$e", Normalize(email)), ("$n", now),
            ("$x", Stamp(DateTime.UtcNow + lifetime)), ("$ip", ip), ("$ua", Trim(userAgent)));
        return token;
    }

    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromMinutes(60);

    public void TouchSession(string tokenHash) =>
        Exec("UPDATE sessions SET last_seen = $n WHERE token_hash = $k", ("$n", Now()), ("$k", tokenHash ?? ""));

    public DateTime? SessionExpiry(string tokenHash) =>
        Scalar("SELECT expires_at FROM sessions WHERE token_hash = $k", ("$k", tokenHash ?? "")) is string s ? DateTime.Parse(s).ToUniversalTime() : null;

    public bool KnownLoginIp(string email, string ip) =>
        Scalar("SELECT 1 FROM login_log WHERE email = $e AND ip = $ip AND success = 1 LIMIT 1", ("$e", Normalize(email)), ("$ip", ip)) != null;

    public string GetSessionUser(string token, out string tokenHash)
    {
        tokenHash = HashToken(token);
        string email = null, expires = null, lastSeen = null;
        Query("SELECT email, expires_at, last_seen FROM sessions WHERE token_hash = $k",
            r => { email = r.GetString(0); expires = r.GetString(1); lastSeen = r.GetString(2); }, ("$k", tokenHash));
        if (email == null)
            return null;
        if (string.CompareOrdinal(expires, Now()) < 0
            || (IdleTimeout > TimeSpan.Zero && DateTime.UtcNow - DateTime.Parse(lastSeen).ToUniversalTime() > IdleTimeout))
        {
            Exec("DELETE FROM sessions WHERE token_hash = $k", ("$k", tokenHash));
            return null;
        }
        if (DateTime.UtcNow - DateTime.Parse(lastSeen).ToUniversalTime() > TimeSpan.FromMinutes(1))
            Exec("UPDATE sessions SET last_seen = $n WHERE token_hash = $k", ("$n", Now()), ("$k", tokenHash));
        return email;
    }

    public void DeleteSession(string token) => Exec("DELETE FROM sessions WHERE token_hash = $k", ("$k", HashToken(token)));

    public bool DeleteSessionById(string email, string id) =>
        Exec("DELETE FROM sessions WHERE email = $e AND substr(token_hash, 1, 16) = $id", ("$e", Normalize(email)), ("$id", id)) > 0;

    public int DeleteOtherSessions(string email, string keepTokenHash) =>
        Exec("DELETE FROM sessions WHERE email = $e AND token_hash <> $k", ("$e", Normalize(email)), ("$k", keepTokenHash ?? ""));

    public List<object> ListSessions(string email, string currentTokenHash)
    {
        List<object> list = new();
        Query("SELECT token_hash, created_at, last_seen, ip, user_agent FROM sessions WHERE email = $e AND expires_at > $n ORDER BY last_seen DESC",
            r => list.Add(new
            {
                id = r.GetString(0)[..16],
                current = r.GetString(0) == currentTokenHash,
                created = r.GetString(1),
                lastSeen = r.GetString(2),
                ip = r.IsDBNull(3) ? null : r.GetString(3),
                userAgent = r.IsDBNull(4) ? null : r.GetString(4),
            }), ("$e", Normalize(email)), ("$n", Now()));
        return list;
    }

    public void AddLoginLog(string ip, string email, bool success, string userAgent) =>
        Exec("INSERT INTO login_log (time, ip, email, success, user_agent) VALUES ($t, $ip, $e, $s, $ua)",
            ("$t", Now()), ("$ip", ip), ("$e", Normalize(email) is { Length: > 0 } n ? Trim(n) : null), ("$s", success ? 1 : 0), ("$ua", Trim(userAgent)));

    public List<(string Email, string Ip, string LastSeen, string UserAgent)> AllSessions()
    {
        List<(string, string, string, string)> list = new();
        Query("SELECT email, ip, last_seen, user_agent FROM sessions WHERE expires_at > $n ORDER BY last_seen DESC",
            r => list.Add((r.GetString(0), r.IsDBNull(1) ? "-" : r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3))), ("$n", Now()));
        return list;
    }

    public bool RenameUser(string oldEmail, string newEmail)
    {
        oldEmail = Normalize(oldEmail);
        newEmail = Normalize(newEmail);
        using SqliteConnection c = Open();
        using SqliteTransaction tx = c.BeginTransaction();
        using (SqliteCommand check = Command(c, "SELECT 1 FROM users WHERE email = $n", new (string, object)[] { ("$n", newEmail) }))
        {
            check.Transaction = tx;
            if (check.ExecuteScalar() != null)
                return false;
        }
        int changed;
        using (SqliteCommand u = Command(c, "UPDATE users SET email = $n WHERE email = $o", new (string, object)[] { ("$n", newEmail), ("$o", oldEmail) }))
        {
            u.Transaction = tx;
            changed = u.ExecuteNonQuery();
        }
        if (changed != 1)
            return false;
        using (SqliteCommand ss = Command(c, "UPDATE sessions SET email = $n WHERE email = $o", new (string, object)[] { ("$n", newEmail), ("$o", oldEmail) }))
        {
            ss.Transaction = tx;
            ss.ExecuteNonQuery();
        }
        using (SqliteCommand sh = Command(c, "UPDATE shares SET created_by = $n WHERE created_by = $o", new (string, object)[] { ("$n", newEmail), ("$o", oldEmail) }))
        {
            sh.Transaction = tx;
            sh.ExecuteNonQuery();
        }
        foreach (string table in new[] { "login_log", "connection_log" })
        {
            using SqliteCommand logs = Command(c, $"UPDATE {table} SET email = $n WHERE email = $o", new (string, object)[] { ("$n", newEmail), ("$o", oldEmail) });
            logs.Transaction = tx;
            logs.ExecuteNonQuery();
        }
        tx.Commit();
        return true;
    }

    public int DeleteUserSessions(string email) => Exec("DELETE FROM sessions WHERE email = $e", ("$e", Normalize(email)));

    private const int MaxBlocks = 5000;

    public void AddBlock(string ip, string reason, string path, string userAgent)
    {
        Exec("INSERT INTO block_log (time, ip, reason, path, user_agent) VALUES ($t, $ip, $r, $p, $ua)",
            ("$t", Now()), ("$ip", ip), ("$r", reason), ("$p", Trim(path)), ("$ua", Trim(userAgent)));
        Exec("DELETE FROM block_log WHERE id <= (SELECT MAX(id) FROM block_log) - $m", ("$m", MaxBlocks));
    }

    public List<object> RecentBlocks(int limit)
    {
        List<object> list = new();
        Query("SELECT time, ip, reason, path, user_agent FROM block_log ORDER BY id DESC LIMIT $l",
            r => list.Add(new
            {
                time = r.GetString(0),
                ip = r.IsDBNull(1) ? null : r.GetString(1),
                reason = r.IsDBNull(2) ? null : r.GetString(2),
                path = r.IsDBNull(3) ? null : r.GetString(3),
                userAgent = r.IsDBNull(4) ? null : r.GetString(4),
            }), ("$l", limit));
        return list;
    }

    public List<object> RecentLogins(int limit)
    {
        List<object> list = new();
        Query("SELECT time, ip, email, success, user_agent FROM login_log ORDER BY id DESC LIMIT $l",
            r => list.Add(new
            {
                time = r.GetString(0),
                ip = r.IsDBNull(1) ? null : r.GetString(1),
                email = r.IsDBNull(2) ? null : r.GetString(2),
                success = r.GetInt32(3) == 1,
                userAgent = r.IsDBNull(4) ? null : r.GetString(4),
            }), ("$l", limit));
        return list;
    }

    public long StartConnection(string email, string ip, string userAgent)
    {
        using SqliteConnection c = Open();
        using SqliteCommand cmd = Command(c, "INSERT INTO connection_log (email, ip, user_agent, started_at) VALUES ($e, $ip, $ua, $t); SELECT last_insert_rowid();",
            new (string, object)[] { ("$e", email), ("$ip", ip), ("$ua", Trim(userAgent)), ("$t", Now()) });
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private const string AppendReason = "reason = CASE WHEN $r IS NULL THEN reason WHEN reason IS NULL THEN $r ELSE reason || ' / ' || $r END";

    public void EndConnection(long id, TimeSpan duration, string reason) =>
        Exec($"UPDATE connection_log SET ended_at = $t, seconds = $s, {AppendReason} WHERE id = $id", ("$t", Now()), ("$s", (long)duration.TotalSeconds), ("$r", Trim(reason)), ("$id", id));

    public void NoteConnection(long id, string reason) =>
        Exec($"UPDATE connection_log SET {AppendReason} WHERE id = $id", ("$r", Trim(reason)), ("$id", id));

    public void NoteConnection(string email, long before, string reason) =>
        Exec($"UPDATE connection_log SET {AppendReason} WHERE id = (SELECT MAX(id) FROM connection_log WHERE email = $e AND id < $id)", ("$r", Trim(reason)), ("$e", email), ("$id", before));

    public List<object> RecentConnections(int limit)
    {
        List<object> list = new();
        Query("SELECT email, ip, user_agent, started_at, ended_at, seconds, reason FROM connection_log ORDER BY id DESC LIMIT $l",
            r => list.Add(new
            {
                email = r.IsDBNull(0) ? null : r.GetString(0),
                ip = r.IsDBNull(1) ? null : r.GetString(1),
                userAgent = r.IsDBNull(2) ? null : r.GetString(2),
                started = r.GetString(3),
                ended = r.IsDBNull(4) ? null : r.GetString(4),
                seconds = r.IsDBNull(5) ? (long?)null : r.GetInt64(5),
                reason = r.IsDBNull(6) ? null : r.GetString(6),
            }), ("$l", limit));
        return list;
    }

    public void Cleanup()
    {
        Exec("DELETE FROM sessions WHERE expires_at < $n", ("$n", Now()));
        Exec("DELETE FROM shares WHERE expires_at < $n", ("$n", Now()));
        Exec("DELETE FROM login_log WHERE time < $t", ("$t", Stamp(DateTime.UtcNow.AddDays(-90))));
        Exec("DELETE FROM block_log WHERE time < $t", ("$t", Stamp(DateTime.UtcNow.AddDays(-90))));
        Exec("DELETE FROM connection_log WHERE started_at < $t", ("$t", Stamp(DateTime.UtcNow.AddDays(-90))));
    }

    public static string Normalize(string email) => (email ?? "").Trim().ToLowerInvariant();

    private static string Trim(string s) => s == null ? null : s.Length > 300 ? s[..300] : s;

    private static string Now() => Stamp(DateTime.UtcNow);

    private static string Stamp(DateTime t) => t.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ");

    private static string HashToken(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token ?? "")));

    private const int Rounds = 600_000;

    private static string HashPassword(string password, byte[] salt) => $"{Rounds}${Convert.ToBase64String(Derive(password, salt, Rounds))}";

    private static byte[] Derive(string password, byte[] salt, int rounds) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, rounds, HashAlgorithmName.SHA256, 32);

    private SqliteConnection Open()
    {
        SqliteConnection c = new(_connectionString);
        c.Open();
        using SqliteCommand pragma = c.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout = 5000;";
        pragma.ExecuteNonQuery();
        return c;
    }

    private static SqliteCommand Command(SqliteConnection c, string sql, (string, object)[] args)
    {
        SqliteCommand cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach ((string name, object value) in args)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    private int Exec(string sql, params (string, object)[] args)
    {
        using SqliteConnection c = Open();
        using SqliteCommand cmd = Command(c, sql, args);
        return cmd.ExecuteNonQuery();
    }

    private object Scalar(string sql, params (string, object)[] args)
    {
        using SqliteConnection c = Open();
        using SqliteCommand cmd = Command(c, sql, args);
        return cmd.ExecuteScalar();
    }

    private void Query(string sql, Action<SqliteDataReader> row, params (string, object)[] args)
    {
        using SqliteConnection c = Open();
        using SqliteCommand cmd = Command(c, sql, args);
        using SqliteDataReader r = cmd.ExecuteReader();
        while (r.Read())
            row(r);
    }
}
