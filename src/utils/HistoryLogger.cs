using System.Globalization;
using System.IO;
using System.Text;

using CsvHelper;
using Microsoft.Data.Sqlite;

using LiveCaptionsTranslator.models;

namespace LiveCaptionsTranslator.utils;

public static class SQLiteHistoryLogger
{
    public static readonly string CONNECTION_STRING = "Data Source=translation_history.db;";
    private const string SelectCols =
        "SELECT Id, Timestamp, SourceText, TranslatedText, TargetLanguage, ApiUsed, SessionId, SentenceId, Revision FROM TranslationHistory";

    private static string activeConnectionString = CONNECTION_STRING;
    private static SqliteConnection? sharedConnection;
    private static readonly object connLock = new();
    private static readonly SemaphoreSlim dbLock = new(1, 1);
    private static readonly Dictionary<(Guid SessionId, long SentenceId), long> rowIdCache = new();
    private static SqliteCommand? selectIdCmd, insertCmd, updateCmd, countAllCmd, pageAllCmd;

    static SQLiteHistoryLogger() => InitializeDatabase();

    internal static void ConfigureConnectionForTesting(string connectionString)
    {
        dbLock.Wait();
        try
        {
            lock (connLock)
            {
                DisposeCommands();
                sharedConnection?.Dispose();
                sharedConnection = null;
                rowIdCache.Clear();
                SqliteConnection.ClearAllPools();
                activeConnectionString = connectionString;
            }
            InitializeDatabase();
        }
        finally { dbLock.Release(); }
    }

    private static void DisposeCommands()
    {
        selectIdCmd?.Dispose(); selectIdCmd = null;
        insertCmd?.Dispose(); insertCmd = null;
        updateCmd?.Dispose(); updateCmd = null;
        countAllCmd?.Dispose(); countAllCmd = null;
        pageAllCmd?.Dispose(); pageAllCmd = null;
    }

    private static void InitializeDatabase()
    {
        var conn = GetConnection();
        using (var cmd = new SqliteCommand(
            "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA temp_store=MEMORY; PRAGMA cache_size=-16000;" +
            "CREATE TABLE IF NOT EXISTS TranslationHistory (Id INTEGER PRIMARY KEY AUTOINCREMENT, Timestamp TEXT, SourceText TEXT, TranslatedText TEXT, TargetLanguage TEXT, ApiUsed TEXT);", conn))
            cmd.ExecuteNonQuery();

        foreach (var (name, type) in new[] { ("SessionId", "TEXT"), ("SentenceId", "INTEGER"), ("Revision", "INTEGER") })
        {
            try
            {
                using var alter = new SqliteCommand($"ALTER TABLE TranslationHistory ADD COLUMN {name} {type};", conn);
                alter.ExecuteNonQuery();
            }
            catch (SqliteException ex) when (ex.Message.Contains("duplicate column name", StringComparison.OrdinalIgnoreCase)) { }
        }

        using (var idx = new SqliteCommand(
            "CREATE INDEX IF NOT EXISTS idx_history_session_sentence ON TranslationHistory(SessionId, SentenceId);", conn))
            idx.ExecuteNonQuery();

        PrepareCommands(conn);
    }

    private static void PrepareCommands(SqliteConnection conn)
    {
        DisposeCommands();
        selectIdCmd = new SqliteCommand("SELECT Id FROM TranslationHistory WHERE SessionId=@SessionId AND SentenceId=@SentenceId LIMIT 1", conn);
        selectIdCmd.Parameters.Add("@SessionId", SqliteType.Text);
        selectIdCmd.Parameters.Add("@SentenceId", SqliteType.Integer);
        selectIdCmd.Prepare();

        insertCmd = new SqliteCommand(
            "INSERT INTO TranslationHistory (Timestamp, SourceText, TranslatedText, TargetLanguage, ApiUsed, SessionId, SentenceId, Revision) " +
            "VALUES (@Timestamp, @SourceText, @TranslatedText, @TargetLanguage, @ApiUsed, @SessionId, @SentenceId, @Revision); SELECT last_insert_rowid();", conn);
        AddUpsertParams(insertCmd);
        insertCmd.Prepare();

        updateCmd = new SqliteCommand(
            "UPDATE TranslationHistory SET Timestamp=@Timestamp, SourceText=@SourceText, TranslatedText=@TranslatedText, " +
            "TargetLanguage=@TargetLanguage, ApiUsed=@ApiUsed, Revision=@Revision WHERE Id=@Id", conn);
        AddUpsertParams(updateCmd);
        updateCmd.Parameters.Add("@Id", SqliteType.Integer);
        updateCmd.Prepare();

        countAllCmd = new SqliteCommand("SELECT COUNT(*) FROM TranslationHistory", conn);
        countAllCmd.Prepare();

        pageAllCmd = new SqliteCommand($"{SelectCols} ORDER BY Id DESC LIMIT @MaxRow OFFSET @Offset", conn);
        pageAllCmd.Parameters.Add("@MaxRow", SqliteType.Integer);
        pageAllCmd.Parameters.Add("@Offset", SqliteType.Integer);
        pageAllCmd.Prepare();
    }

    private static void AddUpsertParams(SqliteCommand cmd)
    {
        cmd.Parameters.Add("@Timestamp", SqliteType.Integer);
        cmd.Parameters.Add("@SourceText", SqliteType.Text);
        cmd.Parameters.Add("@TranslatedText", SqliteType.Text);
        cmd.Parameters.Add("@TargetLanguage", SqliteType.Text);
        cmd.Parameters.Add("@ApiUsed", SqliteType.Text);
        cmd.Parameters.Add("@SessionId", SqliteType.Text);
        cmd.Parameters.Add("@SentenceId", SqliteType.Integer);
        cmd.Parameters.Add("@Revision", SqliteType.Integer);
    }

    private static SqliteConnection GetConnection()
    {
        lock (connLock)
        {
            if (sharedConnection is not { State: System.Data.ConnectionState.Open })
            {
                DisposeCommands();
                sharedConnection?.Dispose();
                sharedConnection = new SqliteConnection(activeConnectionString);
                sharedConnection.Open();
            }
            return sharedConnection;
        }
    }

    private static async Task<T> WithDbLockAsync<T>(Func<SqliteConnection, Task<T>> action, CancellationToken token)
    {
        await dbLock.WaitAsync(token);
        try
        {
            var conn = GetConnection();
            if (insertCmd == null) PrepareCommands(conn);
            return await action(conn);
        }
        finally { dbLock.Release(); }
    }

    public static Task<TranslationHistoryEntry> UpsertTranslation(TranslationRequest req, string translatedText, CancellationToken token = default) =>
        WithDbLockAsync(async _ =>
        {
            var key = (req.SessionId, req.SentenceId);
            long? existingId = rowIdCache.TryGetValue(key, out long cachedId) ? cachedId : null;
            if (!existingId.HasValue)
            {
                selectIdCmd!.Parameters["@SessionId"].Value = req.SessionId.ToString();
                selectIdCmd.Parameters["@SentenceId"].Value = req.SentenceId;
                if (await selectIdCmd.ExecuteScalarAsync(token) is long found)
                    existingId = rowIdCache[key] = found;
            }

            var now = DateTimeOffset.UtcNow;
            var cmd = existingId.HasValue ? updateCmd! : insertCmd!;
            cmd.Parameters["@Timestamp"].Value = now.ToUnixTimeSeconds();
            cmd.Parameters["@SourceText"].Value = req.Text;
            cmd.Parameters["@TranslatedText"].Value = translatedText;
            cmd.Parameters["@TargetLanguage"].Value = req.Settings.TargetLanguage;
            cmd.Parameters["@ApiUsed"].Value = req.Settings.ApiName;
            cmd.Parameters["@SessionId"].Value = req.SessionId.ToString();
            cmd.Parameters["@SentenceId"].Value = req.SentenceId;
            cmd.Parameters["@Revision"].Value = req.Revision;

            long id;
            if (existingId.HasValue)
            {
                cmd.Parameters["@Id"].Value = existingId.Value;
                await cmd.ExecuteNonQueryAsync(token);
                id = existingId.Value;
            }
            else
            {
                id = Convert.ToInt64(await cmd.ExecuteScalarAsync(token), CultureInfo.InvariantCulture);
                if (rowIdCache.Count > 512) rowIdCache.Clear();
                rowIdCache[key] = id;
            }

            return CreateEntry(id, req.SessionId, req.SentenceId, req.Revision, req.Text, translatedText, req.Settings.TargetLanguage, req.Settings.ApiName, now);
        }, token);

    public static Task<(List<TranslationHistoryEntry>, int)> LoadHistoryAsync(int page, int maxRow, string searchText, CancellationToken token = default) =>
        WithDbLockAsync(async conn =>
        {
            int offset = Math.Max(0, (page - 1) * maxRow);
            if (string.IsNullOrEmpty(searchText))
            {
                int total = Convert.ToInt32(await countAllCmd!.ExecuteScalarAsync(token), CultureInfo.InvariantCulture);
                pageAllCmd!.Parameters["@MaxRow"].Value = maxRow;
                pageAllCmd.Parameters["@Offset"].Value = offset;
                return (await ReadEntriesAsync(pageAllCmd, maxRow, token), Math.Max(1, (int)Math.Ceiling(total / (double)maxRow)));
            }

            string pattern = $"%{searchText}%";
            int filtered;
            using (var count = new SqliteCommand("SELECT COUNT(*) FROM TranslationHistory WHERE SourceText LIKE @Search OR TranslatedText LIKE @Search", conn))
            {
                count.Parameters.AddWithValue("@Search", pattern);
                filtered = Convert.ToInt32(await count.ExecuteScalarAsync(token), CultureInfo.InvariantCulture);
            }
            using var cmd = new SqliteCommand($"{SelectCols} WHERE SourceText LIKE @Search OR TranslatedText LIKE @Search ORDER BY Id DESC LIMIT @MaxRow OFFSET @Offset", conn);
            cmd.Parameters.AddWithValue("@Search", pattern);
            cmd.Parameters.AddWithValue("@MaxRow", maxRow);
            cmd.Parameters.AddWithValue("@Offset", offset);
            return (await ReadEntriesAsync(cmd, maxRow, token), Math.Max(1, (int)Math.Ceiling(filtered / (double)maxRow)));
        }, token);

    public static Task ClearHistory(CancellationToken token = default) =>
        WithDbLockAsync<int>(async conn =>
        {
            rowIdCache.Clear();
            using var cmd = new SqliteCommand("DELETE FROM TranslationHistory; DELETE FROM sqlite_sequence WHERE NAME='TranslationHistory'", conn);
            return await cmd.ExecuteNonQueryAsync(token);
        }, token);

    public static async Task ExportToCSV(string filePath, CancellationToken token = default)
    {
        var history = await WithDbLockAsync(async conn =>
        {
            using var cmd = new SqliteCommand($"{SelectCols} ORDER BY Id DESC", conn);
            return await ReadEntriesAsync(cmd, 256, token);
        }, token);
        using var writer = new StreamWriter(filePath, false, new UTF8Encoding(true));
        using var csv = new CsvWriter(writer, CultureInfo.InvariantCulture);
        await csv.WriteRecordsAsync(history, token);
    }

    private static async Task<List<TranslationHistoryEntry>> ReadEntriesAsync(SqliteCommand cmd, int capacity, CancellationToken token)
    {
        var list = new List<TranslationHistoryEntry>(capacity);
        using var r = await cmd.ExecuteReaderAsync(token);
        while (await r.ReadAsync(token))
        {
            string? rawTs = r.IsDBNull(1) ? null : r.GetString(1);
            DateTimeOffset ts = long.TryParse(rawTs, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unix)
                ? DateTimeOffset.FromUnixTimeSeconds(unix)
                : DateTimeOffset.TryParse(rawTs, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : DateTimeOffset.UtcNow;

            list.Add(CreateEntry(
                r.GetInt64(0),
                !r.IsDBNull(6) && Guid.TryParse(r.GetString(6), out var g) ? g : null,
                r.IsDBNull(7) ? 0 : r.GetInt64(7),
                r.IsDBNull(8) ? 0 : r.GetInt32(8),
                r.IsDBNull(2) ? "" : r.GetString(2),
                r.IsDBNull(3) ? "" : r.GetString(3),
                r.IsDBNull(4) ? "" : r.GetString(4),
                r.IsDBNull(5) ? "" : r.GetString(5),
                ts));
        }
        return list;
    }

    private static TranslationHistoryEntry CreateEntry(
        long id, Guid? sessionId, long sentenceId, int revision,
        string sourceText, string translatedText, string targetLanguage, string apiUsed, DateTimeOffset ts) => new()
        {
            Id = id,
            SessionId = sessionId,
            SentenceId = sentenceId,
            Revision = revision,
            Timestamp = ts.LocalDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
            TimestampFull = ts.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            SourceText = sourceText,
            TranslatedText = translatedText,
            TargetLanguage = targetLanguage,
            ApiUsed = apiUsed
        };
}
