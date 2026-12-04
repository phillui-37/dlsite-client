using System.Globalization;
using DlsiteClient.Core.Models;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace DlsiteClient.Core.Storage;

public sealed class LibraryDatabase : IDisposable
{
    private readonly string _dbPath;
    private readonly ILogger<LibraryDatabase> _logger;
    private SqliteConnection? _conn;

    public LibraryDatabase(string dbPath, ILogger<LibraryDatabase> logger)
    {
        _dbPath = dbPath;
        _logger = logger;
    }

    public void Initialize()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_dbPath)!);
        var connection = OpenConnection();
        try
        {
            InitializeSchema(connection);
            _conn?.Dispose();
            _conn = connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static void InitializeSchema(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText =
            """
            CREATE TABLE IF NOT EXISTS works (
              workno TEXT PRIMARY KEY,
              work_name TEXT NOT NULL,
              maker_name TEXT NOT NULL,
              work_type TEXT NOT NULL,
              site_id TEXT NOT NULL,
              contents_file_size INTEGER NOT NULL,
              point INTEGER NOT NULL,
              regist_date TEXT,
              sales_date TEXT,
              update_date TEXT,
              thumb_url TEXT,
              main_image_url TEXT,
              tags_json TEXT NOT NULL DEFAULT '[]',
              is_favorite INTEGER NOT NULL DEFAULT 0,
              is_hidden INTEGER NOT NULL DEFAULT 0,
              is_downloaded INTEGER NOT NULL DEFAULT 0,
              install_path TEXT,
              selected_exe TEXT,
              use_japan_locale INTEGER NOT NULL DEFAULT 0,
              local_update_date TEXT,
              parent_workno TEXT,
              is_dlc INTEGER NOT NULL DEFAULT 0,
              proton_path TEXT,
              launch_args TEXT,
              launch_env TEXT,
              use_locale_emulator INTEGER NOT NULL DEFAULT 0 CHECK (use_locale_emulator IN (0, 1)),
              play_seconds INTEGER NOT NULL DEFAULT 0 CHECK (play_seconds >= 0),
              last_played_at TEXT,
              play_status TEXT NOT NULL DEFAULT 'none' CHECK (play_status IN ('none', 'playing', 'completed', 'on_hold')),
              notes TEXT
              ,source_kind TEXT NOT NULL DEFAULT 'nest' CHECK (source_kind IN ('nest', 'local'))
            );
            CREATE TABLE IF NOT EXISTS accounts (
              account_id TEXT PRIMARY KEY, display_name TEXT NOT NULL, login_id TEXT,
              is_active INTEGER NOT NULL DEFAULT 0 CHECK (is_active IN (0, 1)),
              needs_relogin INTEGER NOT NULL DEFAULT 0 CHECK (needs_relogin IN (0, 1)),
              added_at TEXT NOT NULL, last_synced_at TEXT
            );
            CREATE UNIQUE INDEX IF NOT EXISTS ux_accounts_login_id ON accounts(login_id) WHERE login_id IS NOT NULL;
            CREATE UNIQUE INDEX IF NOT EXISTS ux_accounts_single_active ON accounts(is_active) WHERE is_active = 1;
            CREATE TABLE IF NOT EXISTS work_accounts (
              workno TEXT NOT NULL REFERENCES works(workno) ON DELETE CASCADE,
              account_id TEXT NOT NULL REFERENCES accounts(account_id) ON DELETE CASCADE,
              regist_date TEXT, PRIMARY KEY (workno, account_id)
            );
            CREATE INDEX IF NOT EXISTS ix_work_accounts_account ON work_accounts(account_id, workno);
            CREATE TABLE IF NOT EXISTS collections (
              id INTEGER PRIMARY KEY AUTOINCREMENT,
              name TEXT NOT NULL COLLATE NOCASE UNIQUE
            );
            CREATE TABLE IF NOT EXISTS work_collections (
              workno TEXT NOT NULL REFERENCES works(workno) ON DELETE CASCADE,
              collection_id INTEGER NOT NULL REFERENCES collections(id) ON DELETE CASCADE,
              PRIMARY KEY (workno, collection_id)
            );
            CREATE INDEX IF NOT EXISTS ix_work_collections_collection
              ON work_collections(collection_id, workno);
            CREATE TABLE IF NOT EXISTS settings (
              key TEXT PRIMARY KEY,
              value TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS download_jobs (
              workno TEXT PRIMARY KEY,
              work_name TEXT NOT NULL,
              thumb_url TEXT,
              state TEXT NOT NULL,
              progress REAL NOT NULL,
              bytes_downloaded INTEGER NOT NULL,
              bytes_total INTEGER NOT NULL,
              current_file TEXT,
              error TEXT,
              queue_order INTEGER NOT NULL,
              is_update INTEGER NOT NULL,
              completed_at TEXT
            );
            """;
        cmd.ExecuteNonQuery();

        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        cmd.CommandText = "PRAGMA table_info(works)";
        using (var reader = cmd.ExecuteReader())
            while (reader.Read())
                columns.Add(reader.GetString(1));

        (string Column, string Sql)[] migrations =
        [
            ("proton_path", "ALTER TABLE works ADD COLUMN proton_path TEXT"),
            ("launch_args", "ALTER TABLE works ADD COLUMN launch_args TEXT"),
            ("launch_env", "ALTER TABLE works ADD COLUMN launch_env TEXT"),
            ("use_locale_emulator", "ALTER TABLE works ADD COLUMN use_locale_emulator INTEGER NOT NULL DEFAULT 0 CHECK (use_locale_emulator IN (0, 1))"),
            ("play_seconds", "ALTER TABLE works ADD COLUMN play_seconds INTEGER NOT NULL DEFAULT 0 CHECK (play_seconds >= 0)"),
            ("last_played_at", "ALTER TABLE works ADD COLUMN last_played_at TEXT"),
            ("play_status", "ALTER TABLE works ADD COLUMN play_status TEXT NOT NULL DEFAULT 'none' CHECK (play_status IN ('none', 'playing', 'completed', 'on_hold'))"),
            ("notes", "ALTER TABLE works ADD COLUMN notes TEXT")
        ];
        foreach (var (column, sql) in migrations)
        {
            if (columns.Contains(column)) continue;
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }
        if (!columns.Contains("source_kind"))
        {
            cmd.CommandText = "ALTER TABLE works ADD COLUMN source_kind TEXT NOT NULL DEFAULT 'nest' CHECK (source_kind IN ('nest', 'local'))";
            cmd.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    private SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            ForeignKeys = true
        }.ToString());
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private SqliteConnection Conn => _conn ?? throw new InvalidOperationException("DB not initialized");

    public void UpsertWorks(IEnumerable<WorkItem> works)
    {
        using var connection = OpenConnection();
        using var tx = connection.BeginTransaction();
        foreach (var w in works)
        {
            UpsertWorkCommand(connection, tx, w);
        }
        tx.Commit();
    }

    public IReadOnlyList<WorkItem> GetAllWorks() => ReadLibrarySnapshot().Works;

    public IReadOnlyList<AccountInfo> GetAllAccounts()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM accounts ORDER BY is_active DESC, added_at ASC, account_id ASC";
        using var reader = command.ExecuteReader();
        var accounts = new List<AccountInfo>();
        while (reader.Read()) accounts.Add(ReadAccount(reader));
        return accounts;
    }

    public AccountInfo? GetAccount(string accountId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM accounts WHERE account_id=$id";
        command.Parameters.AddWithValue("$id", accountId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadAccount(reader) : null;
    }

    public AccountInfo? GetAccountByLoginId(string loginId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM accounts WHERE login_id=$login";
        command.Parameters.AddWithValue("$login", loginId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadAccount(reader) : null;
    }

    public void UpsertAccount(AccountInfo account, string? migrationMarkerKey = null, bool adoptOwnerlessNestWorks = false)
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        if (account.IsActive)
        {
            command.CommandText = "UPDATE accounts SET is_active=0 WHERE account_id<>$id";
            command.Parameters.AddWithValue("$id", account.AccountId);
            command.ExecuteNonQuery();
            command.Parameters.Clear();
        }
        command.CommandText = """
            INSERT INTO accounts(account_id, display_name, login_id, is_active, needs_relogin, added_at, last_synced_at)
            VALUES($id, $name, $login, $active, $relogin, $added, $synced)
            ON CONFLICT(account_id) DO UPDATE SET
              display_name=excluded.display_name,
              login_id=COALESCE(excluded.login_id, accounts.login_id),
              is_active=excluded.is_active,
              needs_relogin=excluded.needs_relogin,
              last_synced_at=COALESCE(excluded.last_synced_at, accounts.last_synced_at)
            """;
        command.Parameters.AddWithValue("$id", account.AccountId);
        command.Parameters.AddWithValue("$name", account.DisplayName);
        command.Parameters.AddWithValue("$login", (object?)account.LoginId ?? DBNull.Value);
        command.Parameters.AddWithValue("$active", account.IsActive ? 1 : 0);
        command.Parameters.AddWithValue("$relogin", account.NeedsRelogin ? 1 : 0);
        command.Parameters.AddWithValue("$added", FormatTimestamp(account.AddedAtUtc));
        command.Parameters.AddWithValue("$synced", account.LastSyncedAtUtc is { } synced ? FormatTimestamp(synced) : DBNull.Value);
        command.ExecuteNonQuery();
        if (adoptOwnerlessNestWorks)
        {
            command.Parameters.Clear();
            command.CommandText = """
                INSERT OR IGNORE INTO work_accounts(workno, account_id, regist_date)
                SELECT workno, $id, regist_date FROM works
                WHERE source_kind='nest'
                  AND NOT EXISTS(SELECT 1 FROM work_accounts wa WHERE wa.workno = works.workno)
                """;
            command.Parameters.AddWithValue("$id", account.AccountId);
            command.ExecuteNonQuery();
        }
        if (!string.IsNullOrEmpty(migrationMarkerKey))
        {
            command.Parameters.Clear();
            command.CommandText =
                "INSERT INTO settings(key,value) VALUES($k,'1') ON CONFLICT(key) DO UPDATE SET value='1'";
            command.Parameters.AddWithValue("$k", migrationMarkerKey);
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public bool SetActiveAccount(string accountId)
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT 1 FROM accounts WHERE account_id=$id";
        command.Parameters.AddWithValue("$id", accountId);
        if (command.ExecuteScalar() is null) { transaction.Rollback(); return false; }
        command.CommandText = "UPDATE accounts SET is_active=0 WHERE is_active=1";
        command.Parameters.Clear();
        command.ExecuteNonQuery();
        command.CommandText = "UPDATE accounts SET is_active=1 WHERE account_id=$id";
        command.Parameters.AddWithValue("$id", accountId);
        command.ExecuteNonQuery();
        transaction.Commit();
        return true;
    }

    public void SetAccountNeedsRelogin(string accountId, bool needsRelogin) =>
        UpdateAccount(accountId, "UPDATE accounts SET needs_relogin=$v WHERE account_id=$id", needsRelogin ? 1 : 0);

    public void SetAccountLastSynced(string accountId, DateTimeOffset syncedAtUtc) =>
        UpdateAccount(accountId, "UPDATE accounts SET last_synced_at=$v WHERE account_id=$id", FormatTimestamp(syncedAtUtc));

    public void RenameAccount(string accountId, string displayName)
    {
        displayName = displayName.Trim();
        if (displayName.Length == 0) throw new WorkMetadataException("accounts.emptyName");
        if (displayName.Contains('\0')) throw new WorkMetadataException("accounts.invalidName");
        UpdateAccount(accountId, "UPDATE accounts SET display_name=$v WHERE account_id=$id", displayName);
    }

    private void UpdateAccount(string accountId, string sql, object value)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$v", value);
        command.Parameters.AddWithValue("$id", accountId);
        command.ExecuteNonQuery();
    }

    private static string FormatTimestamp(DateTimeOffset value) =>
        value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    private static AccountInfo ReadAccount(SqliteDataReader reader) => new(
        reader.GetString(reader.GetOrdinal("account_id")),
        reader.GetString(reader.GetOrdinal("display_name")),
        ReadOptionalText(reader, "login_id"),
        reader.GetInt32(reader.GetOrdinal("is_active")) == 1,
        reader.GetInt32(reader.GetOrdinal("needs_relogin")) == 1,
        DateTimeOffset.Parse(reader.GetString(reader.GetOrdinal("added_at")), CultureInfo.InvariantCulture),
        ReadOptionalText(reader, "last_synced_at") is { } timestamp
            ? DateTimeOffset.Parse(timestamp, CultureInfo.InvariantCulture) : null);

    private static IReadOnlyDictionary<string, IReadOnlyList<string>> ReadAccountMemberships(SqliteCommand command)
    {
        command.CommandText = "SELECT workno, account_id FROM work_accounts ORDER BY workno, account_id";
        var values = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var key = reader.GetString(0);
            if (!values.TryGetValue(key, out var ids)) values.Add(key, ids = []);
            ids.Add(reader.GetString(1));
        }
        return values.ToDictionary(x => x.Key, x => (IReadOnlyList<string>)x.Value, StringComparer.Ordinal);
    }

    private static IReadOnlyList<string> ReadWorkAccountIds(SqliteCommand command, string workno)
    {
        command.Parameters.Clear();
        command.CommandText = "SELECT account_id FROM work_accounts WHERE workno=$w ORDER BY account_id";
        command.Parameters.AddWithValue("$w", workno);
        using var reader = command.ExecuteReader();
        var ids = new List<string>();
        while (reader.Read()) ids.Add(reader.GetString(0));
        return ids;
    }

    public void RemoveAccountAndReconcileWorks(string accountId)
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT workno FROM work_accounts WHERE account_id=$id";
        command.Parameters.AddWithValue("$id", accountId);
        var worknos = new List<string>();
        using (var reader = command.ExecuteReader())
            while (reader.Read()) worknos.Add(reader.GetString(0));
        command.CommandText = "DELETE FROM accounts WHERE account_id=$id";
        command.ExecuteNonQuery();
        foreach (var workno in worknos)
        {
            command.Parameters.Clear();
            command.CommandText = "SELECT EXISTS(SELECT 1 FROM work_accounts WHERE workno=$w)";
            command.Parameters.AddWithValue("$w", workno);
            if (Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) != 0) continue;
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$w", workno);
            command.CommandText = $"SELECT {ShouldRetainOrphanedWorkSql} FROM works WHERE workno=$w";
            if (Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) != 0)
                command.CommandText = "UPDATE works SET source_kind='local' WHERE workno=$w";
            else
                command.CommandText = "DELETE FROM works WHERE workno=$w";
            command.ExecuteNonQuery();
        }
        command.Parameters.Clear();
        command.CommandText = "SELECT COUNT(*) FROM accounts WHERE is_active=1";
        if (Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
        {
            command.CommandText = "SELECT account_id FROM accounts ORDER BY needs_relogin ASC, added_at ASC, account_id ASC LIMIT 1";
            var next = command.ExecuteScalar() as string;
            if (next is not null)
            {
                command.CommandText = "UPDATE accounts SET is_active=1 WHERE account_id=$id";
                command.Parameters.AddWithValue("$id", next);
                command.ExecuteNonQuery();
            }
        }
        transaction.Commit();
    }

    private const string ShouldRetainOrphanedWorkSql = """
        is_downloaded=1 OR is_favorite=1 OR is_hidden=1 OR play_seconds>0 OR last_played_at IS NOT NULL
        OR play_status<>'none' OR notes IS NOT NULL OR proton_path IS NOT NULL OR launch_args IS NOT NULL
        OR launch_env IS NOT NULL OR use_locale_emulator=1 OR use_japan_locale=1 OR selected_exe IS NOT NULL
        OR EXISTS(SELECT 1 FROM work_collections wc WHERE wc.workno=works.workno)
        OR EXISTS(SELECT 1 FROM download_jobs dj WHERE dj.workno=works.workno AND dj.state IN ('Downloading','Extracting'))
        """;

    public bool CommitAccountPurchases(string accountId, IEnumerable<WorkItem> works,
        IReadOnlyDictionary<string, string?> purchaseRegistDates, DateTimeOffset syncedAtUtc)
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT 1 FROM accounts WHERE account_id=$id AND needs_relogin=0";
        command.Parameters.AddWithValue("$id", accountId);
        if (command.ExecuteScalar() is null) { transaction.Rollback(); return false; }
        command.Parameters.Clear();
        command.CommandText = "SELECT workno FROM work_accounts WHERE account_id=$id";
        command.Parameters.AddWithValue("$id", accountId);
        var previousWorknos = new List<string>();
        using (var reader = command.ExecuteReader())
            while (reader.Read()) previousWorknos.Add(reader.GetString(0));
        foreach (var work in works)
        {
            work.SourceKind = WorkSourceKind.Nest;
            UpsertWorkCommand(connection, transaction, work);
        }
        command.Parameters.Clear();
        command.CommandText = "DELETE FROM work_accounts WHERE account_id=$id";
        command.Parameters.AddWithValue("$id", accountId);
        command.ExecuteNonQuery();
        foreach (var pair in purchaseRegistDates)
        {
            command.Parameters.Clear();
            command.CommandText = "INSERT OR REPLACE INTO work_accounts(workno, account_id, regist_date) VALUES($w, $a, $r)";
            command.Parameters.AddWithValue("$w", pair.Key);
            command.Parameters.AddWithValue("$a", accountId);
            command.Parameters.AddWithValue("$r", (object?)pair.Value ?? DBNull.Value);
            command.ExecuteNonQuery();
        }
        foreach (var workno in previousWorknos.Where(workno => !purchaseRegistDates.ContainsKey(workno)))
        {
            command.Parameters.Clear();
            command.CommandText = "SELECT EXISTS(SELECT 1 FROM work_accounts WHERE workno=$w)";
            command.Parameters.AddWithValue("$w", workno);
            if (Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) != 0) continue;
            command.Parameters.Clear();
            command.CommandText = $"SELECT {ShouldRetainOrphanedWorkSql} FROM works WHERE workno=$w";
            command.Parameters.AddWithValue("$w", workno);
            var retain = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) != 0;
            command.Parameters.Clear();
            command.CommandText = retain ? "UPDATE works SET source_kind='local' WHERE workno=$w" : "DELETE FROM works WHERE workno=$w";
            command.Parameters.AddWithValue("$w", workno);
            command.ExecuteNonQuery();
        }
        command.Parameters.Clear();
        command.CommandText = "UPDATE accounts SET last_synced_at=$ts, needs_relogin=0 WHERE account_id=$id";
        command.Parameters.AddWithValue("$ts", FormatTimestamp(syncedAtUtc));
        command.Parameters.AddWithValue("$id", accountId);
        command.ExecuteNonQuery();
        transaction.Commit();
        return true;
    }

    public bool InsertOrLinkLocalWork(WorkItem localWork, out bool wasExisting, out bool linkedInstall)
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT is_downloaded, install_path FROM works WHERE workno=$w";
        command.Parameters.AddWithValue("$w", localWork.Workno);
        using var reader = command.ExecuteReader();
        if (reader.Read())
        {
            var downloaded = reader.GetInt32(0) == 1;
            var path = reader.IsDBNull(1) ? null : reader.GetString(1);
            reader.Close();
            wasExisting = true;
            var existingDirValid = !string.IsNullOrWhiteSpace(path) && Directory.Exists(path);
            if (existingDirValid)
            {
                if (!downloaded)
                {
                    command.Parameters.Clear();
                    command.CommandText = "UPDATE works SET is_downloaded=1 WHERE workno=$w";
                    command.Parameters.AddWithValue("$w", localWork.Workno);
                    command.ExecuteNonQuery();
                    linkedInstall = true;
                }
                else linkedInstall = false;
            }
            else
            {
                command.Parameters.Clear();
                command.CommandText = "UPDATE works SET is_downloaded=1, install_path=$p, local_update_date=$u WHERE workno=$w";
                command.Parameters.AddWithValue("$p", localWork.InstallPath!);
                command.Parameters.AddWithValue("$u", (object?)localWork.LocalUpdateDate ?? DBNull.Value);
                command.Parameters.AddWithValue("$w", localWork.Workno);
                command.ExecuteNonQuery();
                linkedInstall = true;
            }
            transaction.Commit();
            return linkedInstall;
        }
        reader.Close();
        wasExisting = false;
        linkedInstall = false;
        localWork.SourceKind = WorkSourceKind.Local;
        localWork.IsDownloaded = true;
        UpsertWorkCommand(connection, transaction, localWork);
        transaction.Commit();
        return true;
    }

    public bool UpdateLocalWorkMetadata(WorkItem hydrated)
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE works SET work_name=$name, maker_name=$maker, work_type=$type, site_id=$site,
              contents_file_size=$size, point=$point, sales_date=COALESCE($sales, sales_date),
              thumb_url=COALESCE($thumb, thumb_url), main_image_url=COALESCE($main, main_image_url),
              tags_json=CASE WHEN $tags='[]' THEN tags_json ELSE $tags END
              WHERE workno=$w AND source_kind='local'
                AND NOT EXISTS (SELECT 1 FROM work_accounts WHERE workno=$w)
            """;
        BindMetadata(command, hydrated);
        var changed = command.ExecuteNonQuery() > 0;
        transaction.Commit();
        return changed;
    }

    public bool DeleteUnmanagedWork(string workno)
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM works WHERE workno=$w AND source_kind='local' AND NOT EXISTS (SELECT 1 FROM work_accounts WHERE workno=$w)";
        command.Parameters.AddWithValue("$w", workno);
        var removed = command.ExecuteNonQuery() > 0;
        transaction.Commit();
        return removed;
    }

    private static void UpsertWorkCommand(SqliteConnection connection, SqliteTransaction transaction, WorkItem work)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO works (
              workno, work_name, maker_name, work_type, site_id, contents_file_size, point,
              regist_date, sales_date, update_date, thumb_url, main_image_url, tags_json,
              is_favorite, is_hidden, is_downloaded, install_path, selected_exe, use_japan_locale,
              local_update_date, parent_workno, is_dlc, proton_path, launch_args, launch_env,
              use_locale_emulator, play_seconds, last_played_at, play_status, notes, source_kind)
            VALUES (
              $workno, $work_name, $maker_name, $work_type, $site_id, $size, $point,
              $regist, $sales, $update, $thumb, $main, $tags,
              $fav, $hidden, $dl, $install, $exe, $jp,
              $local_update, $parent, $dlc, $proton, $launch_args, $launch_env,
              $locale_emulator, $play_seconds, $last_played, $play_status, $notes, $source_kind)
            ON CONFLICT(workno) DO UPDATE SET
              work_name=excluded.work_name, maker_name=excluded.maker_name,
              work_type=excluded.work_type, site_id=excluded.site_id,
              contents_file_size=excluded.contents_file_size, point=excluded.point,
              regist_date=excluded.regist_date, sales_date=excluded.sales_date,
              update_date=excluded.update_date, thumb_url=excluded.thumb_url,
              main_image_url=excluded.main_image_url,
              tags_json=CASE WHEN excluded.tags_json='[]' THEN works.tags_json ELSE excluded.tags_json END,
              parent_workno=COALESCE(excluded.parent_workno, works.parent_workno),
              is_dlc=CASE WHEN excluded.is_dlc=1 THEN 1 ELSE works.is_dlc END,
              source_kind=CASE WHEN excluded.source_kind='nest' THEN 'nest' ELSE works.source_kind END
            """;
        BindWork(command, work);
        command.Parameters.AddWithValue("$proton", (object?)work.ProtonPath ?? DBNull.Value);
        command.Parameters.AddWithValue("$launch_args", (object?)work.LaunchArgs ?? DBNull.Value);
        command.Parameters.AddWithValue("$launch_env", (object?)work.LaunchEnv ?? DBNull.Value);
        command.Parameters.AddWithValue("$locale_emulator", work.UseLocaleEmulator ? 1 : 0);
        command.Parameters.AddWithValue("$play_seconds", work.PlaySeconds);
        command.Parameters.AddWithValue("$last_played", work.LastPlayedAt is { } played ? FormatTimestamp(played) : DBNull.Value);
        command.Parameters.AddWithValue("$play_status", work.PlayStatus switch
        {
            PlayStatus.None => "none", PlayStatus.Playing => "playing",
            PlayStatus.Completed => "completed", PlayStatus.OnHold => "on_hold",
            _ => throw new ArgumentOutOfRangeException(nameof(work))
        });
        command.Parameters.AddWithValue("$notes", (object?)work.Notes ?? DBNull.Value);
        command.Parameters.AddWithValue("$source_kind", work.SourceKind == WorkSourceKind.Local ? "local" : "nest");
        command.ExecuteNonQuery();
    }

    private static void BindMetadata(SqliteCommand command, WorkItem work)
    {
        command.Parameters.AddWithValue("$name", work.WorkName);
        command.Parameters.AddWithValue("$maker", work.MakerName);
        command.Parameters.AddWithValue("$type", work.WorkType);
        command.Parameters.AddWithValue("$site", work.SiteId);
        command.Parameters.AddWithValue("$size", work.ContentsFileSize);
        command.Parameters.AddWithValue("$point", work.Point);
        command.Parameters.AddWithValue("$sales", (object?)work.SalesDate ?? DBNull.Value);
        command.Parameters.AddWithValue("$thumb", (object?)work.ThumbUrl ?? DBNull.Value);
        command.Parameters.AddWithValue("$main", (object?)work.MainImageUrl ?? DBNull.Value);
        command.Parameters.AddWithValue("$tags", work.TagsJson);
        command.Parameters.AddWithValue("$w", work.Workno);
    }

    internal (List<WorkItem> Works, IReadOnlyList<CollectionItem> Collections) ReadLibrarySnapshot()
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT * FROM works ORDER BY regist_date DESC";
        var works = new List<WorkItem>();
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                works.Add(ReadWork(reader));

        var collections = ReadCollections(command);
        var memberships = ReadMemberships(command);
        var accountMemberships = ReadAccountMemberships(command);
        foreach (var work in works)
        {
            if (memberships.TryGetValue(work.Workno, out var ids))
                work.CollectionIds = ids;
            if (accountMemberships.TryGetValue(work.Workno, out var accountIds))
                work.AccountIds = accountIds;
        }
        transaction.Commit();
        return (works, collections);
    }

    public WorkItem? GetWork(string workno)
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT * FROM works WHERE workno=$w";
        command.Parameters.AddWithValue("$w", workno);
        WorkItem? work;
        using (var reader = command.ExecuteReader())
            work = reader.Read() ? ReadWork(reader) : null;
        if (work is not null)
        {
            work.CollectionIds = ReadWorkCollectionIds(command);
            work.AccountIds = ReadWorkAccountIds(command, workno);
        }
        transaction.Commit();
        return work;
    }

    public void RecordPlayStart(string workno, DateTimeOffset startedUtc)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE works SET last_played_at=$ts
            WHERE workno=$w AND (last_played_at IS NULL OR last_played_at < $ts)
            """;
        command.Parameters.AddWithValue("$ts", startedUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$w", workno);
        command.ExecuteNonQuery();
    }

    public void AddPlayDuration(string workno, long elapsedSeconds)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(elapsedSeconds);
        UpdateLocalField(workno, "UPDATE works SET play_seconds=play_seconds+$v WHERE workno=$w", elapsedSeconds);
    }

    public void SetPlayStatus(string workno, PlayStatus status) =>
        UpdateLocalField(workno, "UPDATE works SET play_status=$v WHERE workno=$w", status switch
        {
            PlayStatus.None => "none",
            PlayStatus.Playing => "playing",
            PlayStatus.Completed => "completed",
            PlayStatus.OnHold => "on_hold",
            _ => throw new ArgumentOutOfRangeException(nameof(status))
        });

    public const int NotesMaxLength = 10_000;

    public void SetNotes(string workno, string? notes)
    {
        notes = notes?.Replace("\0", "", StringComparison.Ordinal);
        if (notes?.Length > NotesMaxLength)
            throw new WorkMetadataException("detail.notesTooLong");
        UpdateLocalField(workno, "UPDATE works SET notes=$v WHERE workno=$w", string.IsNullOrEmpty(notes) ? null : notes);
    }

    public IReadOnlyList<CollectionItem> GetAllCollections()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        return ReadCollections(command);
    }

    private static IReadOnlyList<CollectionItem> ReadCollections(SqliteCommand command)
    {
        command.CommandText = "SELECT id, name FROM collections ORDER BY name COLLATE NOCASE, id";
        var collections = new List<CollectionItem>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            collections.Add(new(reader.GetInt64(0), reader.GetString(1)));
        return collections;
    }

    public IReadOnlyDictionary<string, IReadOnlyList<long>> GetAllWorkCollectionMemberships()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        return ReadMemberships(command);
    }

    private static IReadOnlyDictionary<string, IReadOnlyList<long>> ReadMemberships(SqliteCommand command)
    {
        command.CommandText = "SELECT workno, collection_id FROM work_collections ORDER BY workno, collection_id";
        var memberships = new Dictionary<string, List<long>>(StringComparer.Ordinal);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var workno = reader.GetString(0);
            if (!memberships.TryGetValue(workno, out var ids))
                memberships.Add(workno, ids = []);
            ids.Add(reader.GetInt64(1));
        }
        return memberships.ToDictionary(entry => entry.Key, entry => (IReadOnlyList<long>)entry.Value, StringComparer.Ordinal);
    }

    public IReadOnlyList<long> GetWorkCollectionIds(string workno)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.Parameters.AddWithValue("$w", workno);
        return ReadWorkCollectionIds(command);
    }

    private static IReadOnlyList<long> ReadWorkCollectionIds(SqliteCommand command)
    {
        command.CommandText = "SELECT collection_id FROM work_collections WHERE workno=$w ORDER BY collection_id";
        var ids = new List<long>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) ids.Add(reader.GetInt64(0));
        return ids;
    }

    public long CreateCollection(string name) => CreateCollectionCore(name, null);

    public long CreateCollectionAndAssign(string name, string workno) => CreateCollectionCore(name, workno);

    private long CreateCollectionCore(string name, string? workno)
    {
        name = NormalizeCollectionName(name);
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO collections(name) VALUES($name) RETURNING id";
        command.Parameters.AddWithValue("$name", name);
        long id;
        try { id = (long)command.ExecuteScalar()!; }
        catch (SqliteException ex) when (ex.SqliteExtendedErrorCode == 2067)
        {
            throw new WorkMetadataException("collections.duplicateName");
        }

        if (workno is not null) WriteMembership(command, workno, id, true);
        transaction.Commit();
        return id;
    }

    public void RenameCollection(long id, string newName)
    {
        newName = NormalizeCollectionName(newName);
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE collections SET name=$name WHERE id=$id";
        command.Parameters.AddWithValue("$name", newName);
        command.Parameters.AddWithValue("$id", id);
        try { command.ExecuteNonQuery(); }
        catch (SqliteException ex) when (ex.SqliteExtendedErrorCode == 2067)
        {
            throw new WorkMetadataException("collections.duplicateName");
        }
    }

    private static string NormalizeCollectionName(string name)
    {
        name = name.Trim();
        if (name.Length == 0) throw new WorkMetadataException("collections.emptyName");
        if (name.Contains('\0')) throw new WorkMetadataException("collections.invalidName");
        return name;
    }

    public void DeleteCollection(long id)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM collections WHERE id=$id";
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }

    public void SetWorkCollection(string workno, long collectionId, bool assigned)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        if (!assigned)
        {
            WriteMembership(command, workno, collectionId, false);
            return;
        }

        using var transaction = connection.BeginTransaction();
        command.Transaction = transaction;
        command.CommandText = "SELECT 1 FROM collections WHERE id=$id";
        command.Parameters.AddWithValue("$id", collectionId);
        if (command.ExecuteScalar() is null)
            throw new CollectionNotFoundException(collectionId);

        WriteMembership(command, workno, collectionId, true);
        transaction.Commit();
    }

    private static void WriteMembership(SqliteCommand command, string workno, long collectionId, bool assigned)
    {
        command.Parameters.Clear();
        command.CommandText = assigned
            ? "INSERT OR IGNORE INTO work_collections(workno, collection_id) VALUES($w, $id)"
            : "DELETE FROM work_collections WHERE workno=$w AND collection_id=$id";
        command.Parameters.AddWithValue("$w", workno);
        command.Parameters.AddWithValue("$id", collectionId);
        command.ExecuteNonQuery();
    }

    public void SetFavorite(string workno, bool value) =>
        ExecFlag(workno, "is_favorite", value);

    public void SetHidden(string workno, bool value) =>
        ExecFlag(workno, "is_hidden", value);

    public void SetProtonPath(string workno, string? value) =>
        UpdateLocalField(workno, "UPDATE works SET proton_path=$v WHERE workno=$w", value);

    public void SetLaunchArgs(string workno, string? value) =>
        UpdateLocalField(workno, "UPDATE works SET launch_args=$v WHERE workno=$w", value);

    public void SetLaunchEnv(string workno, string? value) =>
        UpdateLocalField(workno, "UPDATE works SET launch_env=$v WHERE workno=$w", value);

    public void SetUseLocaleEmulator(string workno, bool value) =>
        UpdateLocalField(workno, "UPDATE works SET use_locale_emulator=$v WHERE workno=$w", value ? 1 : 0);

    private void UpdateLocalField(string workno, string sql, object? value)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$w", workno);
        command.Parameters.AddWithValue("$v", value ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    public void SetTags(string workno, string tagsJson)
    {
        // Metadata fetches run in the background. Do not share the UI connection
        // or upsert a stale WorkItem over newer install/download state.
        using var connection = OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "UPDATE works SET tags_json=$tags WHERE workno=$w";
        cmd.Parameters.AddWithValue("$tags", tagsJson);
        cmd.Parameters.AddWithValue("$w", workno);
        cmd.ExecuteNonQuery();
    }

    public void SetDownloaded(string workno, bool downloaded, string? installPath, string? localUpdateDate)
    {
        using var connection = OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            UPDATE works SET is_downloaded=$d, install_path=$p, local_update_date=$u WHERE workno=$w
            """;
        cmd.Parameters.AddWithValue("$d", downloaded ? 1 : 0);
        cmd.Parameters.AddWithValue("$p", (object?)installPath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$u", (object?)localUpdateDate ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$w", workno);
        cmd.ExecuteNonQuery();
    }

    public bool SetDownloadedIfUnchanged(
        string workno,
        WorkSourceKind expectedSourceKind,
        bool expectedDownloaded,
        string? expectedInstallPath,
        string? expectedLocalUpdateDate,
        bool downloaded,
        string? installPath,
        string? localUpdateDate)
    {
        using var connection = OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            UPDATE works SET is_downloaded=$d, install_path=$p, local_update_date=$u
            WHERE workno=$w
              AND source_kind=$es
              AND is_downloaded=$ed
              AND COALESCE(install_path,'')=COALESCE($ep,'')
              AND COALESCE(local_update_date,'')=COALESCE($eu,'')
            """;
        cmd.Parameters.AddWithValue("$d", downloaded ? 1 : 0);
        cmd.Parameters.AddWithValue("$p", (object?)installPath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$u", (object?)localUpdateDate ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$w", workno);
        cmd.Parameters.AddWithValue("$es", expectedSourceKind == WorkSourceKind.Local ? "local" : "nest");
        cmd.Parameters.AddWithValue("$ed", expectedDownloaded ? 1 : 0);
        cmd.Parameters.AddWithValue("$ep", (object?)expectedInstallPath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$eu", (object?)expectedLocalUpdateDate ?? DBNull.Value);
        return cmd.ExecuteNonQuery() > 0;
    }

    public void SetSelectedExe(string workno, string? exe, bool useJapanLocale)
    {
        using var connection = OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "UPDATE works SET selected_exe=$e, use_japan_locale=$j WHERE workno=$w";
        cmd.Parameters.AddWithValue("$e", (object?)exe ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$j", useJapanLocale ? 1 : 0);
        cmd.Parameters.AddWithValue("$w", workno);
        cmd.ExecuteNonQuery();
    }

    public void SetDlc(string workno, bool isDlc, string? parent)
    {
        using var connection = OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "UPDATE works SET is_dlc=$d, parent_workno=$p WHERE workno=$w";
        cmd.Parameters.AddWithValue("$d", isDlc ? 1 : 0);
        cmd.Parameters.AddWithValue("$p", (object?)parent ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$w", workno);
        cmd.ExecuteNonQuery();
    }

    public void SetSetting(string key, string value)
    {
        // Settings writes run on a background worker while the main connection remains in use.
        try
        {
            using var connection = OpenConnection();
            using var cmd = connection.CreateCommand();
            cmd.CommandText =
                "INSERT INTO settings(key,value) VALUES($k,$v) ON CONFLICT(key) DO UPDATE SET value=excluded.value";
            cmd.Parameters.AddWithValue("$k", key);
            cmd.Parameters.AddWithValue("$v", value);
            cmd.ExecuteNonQuery();
        }
        catch (SqliteException ex)
        {
            _logger.LogError(ex, "Could not persist setting {Key}", key);
            throw;
        }
    }

    public string? GetSetting(string key)
    {
        using var connection = OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT value FROM settings WHERE key=$k";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }

    public void SaveDownloadJobs(IEnumerable<DownloadJob> jobs)
    {
        using var connection = OpenConnection();
        using var tx = connection.BeginTransaction();
        using (var clear = connection.CreateCommand())
        {
            clear.Transaction = tx;
            clear.CommandText = "DELETE FROM download_jobs";
            clear.ExecuteNonQuery();
        }
        foreach (var j in jobs)
        {
            using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                """
                INSERT INTO download_jobs VALUES (
                  $w,$n,$t,$s,$p,$bd,$bt,$cf,$e,$o,$u,$c)
                """;
            cmd.Parameters.AddWithValue("$w", j.Workno);
            cmd.Parameters.AddWithValue("$n", j.WorkName);
            cmd.Parameters.AddWithValue("$t", (object?)j.ThumbUrl ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$s", j.State.ToString());
            cmd.Parameters.AddWithValue("$p", j.ProgressPercent);
            cmd.Parameters.AddWithValue("$bd", j.BytesDownloaded);
            cmd.Parameters.AddWithValue("$bt", j.BytesTotal);
            cmd.Parameters.AddWithValue("$cf", (object?)j.CurrentFileName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$e", (object?)j.ErrorMessage ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$o", j.QueueOrder);
            cmd.Parameters.AddWithValue("$u", j.IsUpdate ? 1 : 0);
            cmd.Parameters.AddWithValue("$c", (object?)j.CompletedAt?.ToString("O") ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public IReadOnlyList<DownloadJob> LoadDownloadJobs()
    {
        using var connection = OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT * FROM download_jobs ORDER BY queue_order";
        using var r = cmd.ExecuteReader();
        var list = new List<DownloadJob>();
        while (r.Read())
        {
            list.Add(new DownloadJob
            {
                Workno = r.GetString(0),
                WorkName = r.GetString(1),
                ThumbUrl = r.IsDBNull(2) ? null : r.GetString(2),
                State = Enum.Parse<DownloadJobState>(r.GetString(3)),
                ProgressPercent = r.GetDouble(4),
                BytesDownloaded = r.GetInt64(5),
                BytesTotal = r.GetInt64(6),
                CurrentFileName = r.IsDBNull(7) ? null : r.GetString(7),
                ErrorMessage = r.IsDBNull(8) ? null : r.GetString(8),
                QueueOrder = r.GetInt32(9),
                IsUpdate = r.GetInt32(10) == 1,
                CompletedAt = r.IsDBNull(11) ? null : DateTimeOffset.Parse(r.GetString(11))
            });
        }
        return list;
    }

    private void ExecFlag(string workno, string col, bool value)
    {
        using var connection = OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"UPDATE works SET {col}=$v WHERE workno=$w";
        cmd.Parameters.AddWithValue("$v", value ? 1 : 0);
        cmd.Parameters.AddWithValue("$w", workno);
        cmd.ExecuteNonQuery();
    }

    private static void BindWork(SqliteCommand cmd, WorkItem w)
    {
        cmd.Parameters.AddWithValue("$workno", w.Workno);
        cmd.Parameters.AddWithValue("$work_name", w.WorkName);
        cmd.Parameters.AddWithValue("$maker_name", w.MakerName);
        cmd.Parameters.AddWithValue("$work_type", w.WorkType);
        cmd.Parameters.AddWithValue("$site_id", w.SiteId);
        cmd.Parameters.AddWithValue("$size", w.ContentsFileSize);
        cmd.Parameters.AddWithValue("$point", w.Point);
        cmd.Parameters.AddWithValue("$regist", (object?)w.RegistDate ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$sales", (object?)w.SalesDate ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$update", (object?)w.UpdateDate ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$thumb", (object?)w.ThumbUrl ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$main", (object?)w.MainImageUrl ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$tags", w.TagsJson);
        cmd.Parameters.AddWithValue("$fav", w.IsFavorite ? 1 : 0);
        cmd.Parameters.AddWithValue("$hidden", w.IsHidden ? 1 : 0);
        cmd.Parameters.AddWithValue("$dl", w.IsDownloaded ? 1 : 0);
        cmd.Parameters.AddWithValue("$install", (object?)w.InstallPath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$exe", (object?)w.SelectedExe ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$jp", w.UseJapanLocale ? 1 : 0);
        cmd.Parameters.AddWithValue("$local_update", (object?)w.LocalUpdateDate ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$parent", (object?)w.ParentWorkno ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$dlc", w.IsDlc ? 1 : 0);
    }

    private static WorkItem ReadWork(SqliteDataReader r) => new()
    {
        Workno = r.GetString(r.GetOrdinal("workno")),
        SourceKind = r.GetString(r.GetOrdinal("source_kind")) == "local" ? WorkSourceKind.Local : WorkSourceKind.Nest,
        WorkName = r.GetString(r.GetOrdinal("work_name")),
        MakerName = r.GetString(r.GetOrdinal("maker_name")),
        WorkType = r.GetString(r.GetOrdinal("work_type")),
        SiteId = r.GetString(r.GetOrdinal("site_id")),
        ContentsFileSize = r.GetInt64(r.GetOrdinal("contents_file_size")),
        Point = r.GetInt32(r.GetOrdinal("point")),
        RegistDate = ReadOptionalText(r, "regist_date"),
        SalesDate = ReadOptionalText(r, "sales_date"),
        UpdateDate = ReadOptionalText(r, "update_date"),
        ThumbUrl = ReadOptionalText(r, "thumb_url"),
        MainImageUrl = ReadOptionalText(r, "main_image_url"),
        TagsJson = r.GetString(r.GetOrdinal("tags_json")),
        IsFavorite = r.GetInt32(r.GetOrdinal("is_favorite")) == 1,
        IsHidden = r.GetInt32(r.GetOrdinal("is_hidden")) == 1,
        IsDownloaded = r.GetInt32(r.GetOrdinal("is_downloaded")) == 1,
        InstallPath = ReadOptionalText(r, "install_path"),
        SelectedExe = ReadOptionalText(r, "selected_exe"),
        UseJapanLocale = r.GetInt32(r.GetOrdinal("use_japan_locale")) == 1,
        LocalUpdateDate = ReadOptionalText(r, "local_update_date"),
        ParentWorkno = ReadOptionalText(r, "parent_workno"),
        IsDlc = r.GetInt32(r.GetOrdinal("is_dlc")) == 1,
        ProtonPath = ReadOptionalText(r, "proton_path"),
        LaunchArgs = ReadOptionalText(r, "launch_args"),
        LaunchEnv = ReadOptionalText(r, "launch_env"),
        UseLocaleEmulator = r.GetInt32(r.GetOrdinal("use_locale_emulator")) == 1,
        PlaySeconds = r.GetInt64(r.GetOrdinal("play_seconds")),
        LastPlayedAt = ReadOptionalText(r, "last_played_at") is { } timestamp
            ? DateTimeOffset.Parse(timestamp, CultureInfo.InvariantCulture).ToUniversalTime() : null,
        PlayStatus = r.GetString(r.GetOrdinal("play_status")) switch
        {
            "none" => PlayStatus.None,
            "playing" => PlayStatus.Playing,
            "completed" => PlayStatus.Completed,
            "on_hold" => PlayStatus.OnHold,
            var token => throw new InvalidDataException($"Unknown play status: {token}")
        },
        Notes = ReadOptionalText(r, "notes")
    };

    private static string? ReadOptionalText(SqliteDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }

    public void Dispose() => _conn?.Dispose();
}
