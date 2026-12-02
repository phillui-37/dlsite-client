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
            );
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
        using var tx = Conn.BeginTransaction();
        foreach (var w in works)
        {
            using var cmd = Conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                """
                INSERT INTO works (
                  workno, work_name, maker_name, work_type, site_id, contents_file_size, point,
                  regist_date, sales_date, update_date, thumb_url, main_image_url, tags_json,
                  is_favorite, is_hidden, is_downloaded, install_path, selected_exe, use_japan_locale,
                  local_update_date, parent_workno, is_dlc)
                VALUES (
                  $workno, $work_name, $maker_name, $work_type, $site_id, $size, $point,
                  $regist, $sales, $update, $thumb, $main, $tags,
                  $fav, $hidden, $dl, $install, $exe, $jp,
                  $local_update, $parent, $dlc)
                ON CONFLICT(workno) DO UPDATE SET
                  work_name=excluded.work_name,
                  maker_name=excluded.maker_name,
                  work_type=excluded.work_type,
                  site_id=excluded.site_id,
                  contents_file_size=excluded.contents_file_size,
                  point=excluded.point,
                  regist_date=excluded.regist_date,
                  sales_date=excluded.sales_date,
                  update_date=excluded.update_date,
                  thumb_url=excluded.thumb_url,
                  main_image_url=excluded.main_image_url,
                  tags_json=CASE WHEN excluded.tags_json='[]' THEN works.tags_json ELSE excluded.tags_json END,
                  parent_workno=COALESCE(excluded.parent_workno, works.parent_workno),
                  is_dlc=CASE WHEN excluded.is_dlc=1 THEN 1 ELSE works.is_dlc END;
                """;
            BindWork(cmd, w);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public IReadOnlyList<WorkItem> GetAllWorks() => ReadLibrarySnapshot().Works;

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
        foreach (var work in works)
            if (memberships.TryGetValue(work.Workno, out var ids))
                work.CollectionIds = ids;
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
        if (work is not null) work.CollectionIds = ReadWorkCollectionIds(command);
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
        using var cmd = Conn.CreateCommand();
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

    public void SetSelectedExe(string workno, string? exe, bool useJapanLocale)
    {
        using var cmd = Conn.CreateCommand();
        cmd.CommandText = "UPDATE works SET selected_exe=$e, use_japan_locale=$j WHERE workno=$w";
        cmd.Parameters.AddWithValue("$e", (object?)exe ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$j", useJapanLocale ? 1 : 0);
        cmd.Parameters.AddWithValue("$w", workno);
        cmd.ExecuteNonQuery();
    }

    public void SetDlc(string workno, bool isDlc, string? parent)
    {
        using var cmd = Conn.CreateCommand();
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
        using var cmd = Conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM settings WHERE key=$k";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }

    public void SaveDownloadJobs(IEnumerable<DownloadJob> jobs)
    {
        using var tx = Conn.BeginTransaction();
        using (var clear = Conn.CreateCommand())
        {
            clear.Transaction = tx;
            clear.CommandText = "DELETE FROM download_jobs";
            clear.ExecuteNonQuery();
        }
        foreach (var j in jobs)
        {
            using var cmd = Conn.CreateCommand();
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
        using var cmd = Conn.CreateCommand();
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
        using var cmd = Conn.CreateCommand();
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
