using Microsoft.Data.Sqlite;
using System.IO;

namespace ClipboardManager;

public sealed class ClipboardStore
{
    private readonly string _connectionString;

    public ClipboardStore(string databasePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString();
        Initialize();
    }

    public IReadOnlyList<ClipboardEntry> LoadEntries()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT kind, content, image_path, created_at, is_favorite, is_in_history,
                   favorite_at, ocr_text
            FROM clipboard_entries
            WHERE is_favorite = 1 OR is_in_history = 1
            ORDER BY created_at DESC;
            """;

        using var reader = command.ExecuteReader();
        var entries = new List<ClipboardEntry>();
        while (reader.Read())
        {
            var kind = (ClipboardEntryKind)reader.GetInt32(0);
            var content = reader.GetString(1);
            var imagePath = reader.IsDBNull(2) ? null : reader.GetString(2);
            if (kind == ClipboardEntryKind.Image
                && (string.IsNullOrEmpty(imagePath) || !File.Exists(imagePath)))
            {
                continue;
            }

            entries.Add(new ClipboardEntry(
                content,
                reader.GetInt32(4) != 0,
                reader.GetInt32(5) != 0,
                kind,
                imagePath,
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(3)).LocalDateTime,
                reader.IsDBNull(6)
                    ? null
                    : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(6)).LocalDateTime,
                reader.IsDBNull(7) ? null : reader.GetString(7)));
        }

        return entries;
    }

    public void SaveEntry(ClipboardEntry entry)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO clipboard_entries
                (entry_key, kind, content, image_path, created_at, is_favorite, is_in_history,
                 favorite_at, ocr_text)
            VALUES
                ($key, $kind, $content, $imagePath, $createdAt, $isFavorite, $isInHistory,
                 $favoriteAt, $ocrText)
            ON CONFLICT(entry_key) DO UPDATE SET
                kind = excluded.kind,
                content = excluded.content,
                image_path = excluded.image_path,
                created_at = excluded.created_at,
                is_favorite = excluded.is_favorite,
                is_in_history = excluded.is_in_history,
                favorite_at = excluded.favorite_at,
                ocr_text = excluded.ocr_text;
            """;
        command.Parameters.AddWithValue("$key", entry.EntryKey);
        command.Parameters.AddWithValue("$kind", (int)entry.Kind);
        command.Parameters.AddWithValue("$content", entry.Content);
        command.Parameters.AddWithValue("$imagePath", (object?)entry.ImagePath ?? DBNull.Value);
        command.Parameters.AddWithValue(
            "$createdAt",
            new DateTimeOffset(entry.CreatedAt).ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$isFavorite", entry.IsFavorite ? 1 : 0);
        command.Parameters.AddWithValue("$isInHistory", entry.IsInHistory ? 1 : 0);
        command.Parameters.AddWithValue(
            "$favoriteAt",
            entry.FavoriteAt is null
                ? DBNull.Value
                : new DateTimeOffset(entry.FavoriteAt.Value).ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$ocrText", (object?)entry.OcrText ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    public int GetRetentionDays()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT value FROM app_settings WHERE key = 'retention_days' LIMIT 1;";
        var value = command.ExecuteScalar() as string;
        return int.TryParse(value, out var days) ? Math.Clamp(days, 1, 10) : 7;
    }

    public void SetRetentionDays(int days)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO app_settings(key, value) VALUES('retention_days', $value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """;
        command.Parameters.AddWithValue("$value", Math.Clamp(days, 1, 10).ToString());
        command.ExecuteNonQuery();
    }

    public void DeleteEntry(ClipboardEntry entry)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM clipboard_entries WHERE entry_key = $key;";
        command.Parameters.AddWithValue("$key", entry.EntryKey);
        command.ExecuteNonQuery();
    }

    private void Initialize()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            CREATE TABLE IF NOT EXISTS clipboard_entries (
                entry_key TEXT PRIMARY KEY,
                kind INTEGER NOT NULL,
                content TEXT NOT NULL,
                image_path TEXT NULL,
                created_at INTEGER NOT NULL,
                is_favorite INTEGER NOT NULL,
                is_in_history INTEGER NOT NULL,
                favorite_at INTEGER NULL,
                ocr_text TEXT NULL
            );
            CREATE TABLE IF NOT EXISTS app_settings (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_clipboard_entries_created_at
                ON clipboard_entries(created_at DESC);
            """;
        command.ExecuteNonQuery();
        EnsureColumn(connection, "favorite_at", "INTEGER NULL");
        EnsureColumn(connection, "ocr_text", "TEXT NULL");

        using var migrateFavorites = connection.CreateCommand();
        migrateFavorites.CommandText =
            """
            UPDATE clipboard_entries
            SET favorite_at = created_at
            WHERE is_favorite = 1 AND favorite_at IS NULL;
            """;
        migrateFavorites.ExecuteNonQuery();
    }

    private static void EnsureColumn(
        SqliteConnection connection,
        string columnName,
        string definition)
    {
        using var check = connection.CreateCommand();
        check.CommandText = "PRAGMA table_info(clipboard_entries);";
        using var reader = check.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        reader.Close();
        using var alter = connection.CreateCommand();
        alter.CommandText = $"ALTER TABLE clipboard_entries ADD COLUMN {columnName} {definition};";
        alter.ExecuteNonQuery();
    }

    private SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }
}
