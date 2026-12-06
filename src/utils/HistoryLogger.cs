using System.Globalization;
using System.IO;
using System.Text;

using CsvHelper;
using Microsoft.Data.Sqlite;

using LiveCaptionsTranslator.models;

namespace LiveCaptionsTranslator.utils
{
    public static class SQLiteHistoryLogger
    {
        public static readonly string CONNECTION_STRING = "Data Source=translation_history.db;";
        private const string SelectColumns =
            "SELECT Id, Timestamp, SourceText, TranslatedText, TargetLanguage, ApiUsed, SessionId, SentenceId, Revision FROM TranslationHistory";

        private static string activeConnectionString = CONNECTION_STRING;
        private static SqliteConnection? sharedConnection;
        private static readonly object connectionLock = new();
        private static readonly SemaphoreSlim dbLock = new(1, 1);

        static SQLiteHistoryLogger() => InitializeDatabase();

        internal static void ConfigureConnectionForTesting(string connectionString)
        {
            dbLock.Wait();
            try
            {
                lock (connectionLock)
                {
                    sharedConnection?.Dispose();
                    sharedConnection = null;
                    SqliteConnection.ClearAllPools();
                    activeConnectionString = connectionString;
                }
                InitializeDatabase();
            }
            finally { dbLock.Release(); }
        }

        private static void InitializeDatabase()
        {
            var conn = GetConnection();
            using var cmd = new SqliteCommand(
                "CREATE TABLE IF NOT EXISTS TranslationHistory (Id INTEGER PRIMARY KEY AUTOINCREMENT, Timestamp TEXT, SourceText TEXT, TranslatedText TEXT, TargetLanguage TEXT, ApiUsed TEXT);",
                conn);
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
        }

        private static SqliteConnection GetConnection()
        {
            lock (connectionLock)
            {
                if (sharedConnection is not { State: System.Data.ConnectionState.Open })
                {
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
            try { return await action(GetConnection()); }
            finally { dbLock.Release(); }
        }

        public static Task<TranslationHistoryEntry> UpsertTranslation(
            TranslationRequest request, string translatedText, CancellationToken token = default) =>
            WithDbLockAsync(async conn =>
            {
                long? existingId = null;
                using (var select = new SqliteCommand(
                    "SELECT Id FROM TranslationHistory WHERE SessionId = @SessionId AND SentenceId = @SentenceId LIMIT 1", conn))
                {
                    select.Parameters.AddWithValue("@SessionId", request.SessionId.ToString());
                    select.Parameters.AddWithValue("@SentenceId", request.SentenceId);
                    if (await select.ExecuteScalarAsync(token) is { } val && val != DBNull.Value)
                        existingId = Convert.ToInt64(val, CultureInfo.InvariantCulture);
                }

                string sql = existingId.HasValue
                    ? "UPDATE TranslationHistory SET Timestamp=@Timestamp, SourceText=@SourceText, TranslatedText=@TranslatedText, TargetLanguage=@TargetLanguage, ApiUsed=@ApiUsed, Revision=@Revision WHERE Id=@Id"
                    : "INSERT INTO TranslationHistory (Timestamp, SourceText, TranslatedText, TargetLanguage, ApiUsed, SessionId, SentenceId, Revision) VALUES (@Timestamp, @SourceText, @TranslatedText, @TargetLanguage, @ApiUsed, @SessionId, @SentenceId, @Revision); SELECT last_insert_rowid();";

                using var cmd = new SqliteCommand(sql, conn);
                cmd.Parameters.AddWithValue("@Timestamp", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                cmd.Parameters.AddWithValue("@SourceText", request.Text);
                cmd.Parameters.AddWithValue("@TranslatedText", translatedText);
                cmd.Parameters.AddWithValue("@TargetLanguage", request.Settings.TargetLanguage);
                cmd.Parameters.AddWithValue("@ApiUsed", request.Settings.ApiName);
                cmd.Parameters.AddWithValue("@SessionId", request.SessionId.ToString());
                cmd.Parameters.AddWithValue("@SentenceId", request.SentenceId);
                cmd.Parameters.AddWithValue("@Revision", request.Revision);
                if (existingId.HasValue)
                    cmd.Parameters.AddWithValue("@Id", existingId.Value);

                long id = existingId ?? Convert.ToInt64(await cmd.ExecuteScalarAsync(token), CultureInfo.InvariantCulture);
                if (existingId.HasValue)
                    await cmd.ExecuteNonQueryAsync(token);

                return CreateEntry(id, request.SessionId, request.SentenceId, request.Revision,
                    request.Text, translatedText, request.Settings.TargetLanguage, request.Settings.ApiName, DateTimeOffset.UtcNow);
            }, token);

        public static Task<(List<TranslationHistoryEntry>, int)> LoadHistoryAsync(
            int page, int maxRow, string searchText, CancellationToken token = default) =>
            WithDbLockAsync(async conn =>
            {
                int total;
                using (var count = new SqliteCommand(
                    "SELECT COUNT(*) FROM TranslationHistory WHERE SourceText LIKE @Search OR TranslatedText LIKE @Search", conn))
                {
                    count.Parameters.AddWithValue("@Search", $"%{searchText}%");
                    total = Convert.ToInt32(await count.ExecuteScalarAsync(token), CultureInfo.InvariantCulture);
                }

                int maxPage = Math.Max(1, (int)Math.Ceiling(total / (double)maxRow));
                using var cmd = new SqliteCommand(
                    $"{SelectColumns} WHERE SourceText LIKE @Search OR TranslatedText LIKE @Search ORDER BY Id DESC LIMIT @MaxRow OFFSET @Offset", conn);
                cmd.Parameters.AddWithValue("@Search", $"%{searchText}%");
                cmd.Parameters.AddWithValue("@MaxRow", maxRow);
                cmd.Parameters.AddWithValue("@Offset", Math.Max(0, (page - 1) * maxRow));

                return (await ReadEntriesAsync(cmd, token), maxPage);
            }, token);

        public static Task ClearHistory(CancellationToken token = default) =>
            WithDbLockAsync<int>(async conn =>
            {
                using var cmd = new SqliteCommand(
                    "DELETE FROM TranslationHistory; DELETE FROM sqlite_sequence WHERE NAME='TranslationHistory'", conn);
                return await cmd.ExecuteNonQueryAsync(token);
            }, token);

        public static async Task ExportToCSV(string filePath, CancellationToken token = default)
        {
            var history = await WithDbLockAsync(async conn =>
            {
                using var cmd = new SqliteCommand($"{SelectColumns} ORDER BY Id DESC", conn);
                return await ReadEntriesAsync(cmd, token);
            }, token);

            using var writer = new StreamWriter(filePath, false, new UTF8Encoding(true));
            using var csvWriter = new CsvWriter(writer, CultureInfo.InvariantCulture);
            await csvWriter.WriteRecordsAsync(history, token);
        }

        private static async Task<List<TranslationHistoryEntry>> ReadEntriesAsync(SqliteCommand cmd, CancellationToken token)
        {
            var list = new List<TranslationHistoryEntry>();
            using var reader = await cmd.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                string? rawTs = reader["Timestamp"]?.ToString();
                DateTimeOffset ts = long.TryParse(rawTs, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unix)
                    ? DateTimeOffset.FromUnixTimeSeconds(unix)
                    : DateTimeOffset.TryParse(rawTs, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
                        ? parsed
                        : DateTimeOffset.UtcNow;

                Guid? sessionId = Guid.TryParse(reader["SessionId"]?.ToString(), out var g) ? g : null;
                list.Add(CreateEntry(
                    Convert.ToInt64(reader["Id"], CultureInfo.InvariantCulture),
                    sessionId,
                    Convert.ToInt64(reader["SentenceId"] == DBNull.Value ? 0 : reader["SentenceId"], CultureInfo.InvariantCulture),
                    Convert.ToInt32(reader["Revision"] == DBNull.Value ? 0 : reader["Revision"], CultureInfo.InvariantCulture),
                    reader["SourceText"]?.ToString() ?? "",
                    reader["TranslatedText"]?.ToString() ?? "",
                    reader["TargetLanguage"]?.ToString() ?? "",
                    reader["ApiUsed"]?.ToString() ?? "",
                    ts));
            }
            return list;
        }

        private static TranslationHistoryEntry CreateEntry(
            long id, Guid? sessionId, long sentenceId, int revision,
            string sourceText, string translatedText, string targetLanguage, string apiUsed, DateTimeOffset timestamp)
        {
            var local = timestamp.LocalDateTime;
            return new TranslationHistoryEntry
            {
                Id = id,
                SessionId = sessionId,
                SentenceId = sentenceId,
                Revision = revision,
                Timestamp = local.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                TimestampFull = local.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                SourceText = sourceText,
                TranslatedText = translatedText,
                TargetLanguage = targetLanguage,
                ApiUsed = apiUsed
            };
        }
    }
}
