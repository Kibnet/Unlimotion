using Unlimotion.Domain;

namespace Unlimotion.Storage;

// The inventory is shared with the ordinary migration. Checkpoint production adds a
// conservative status check before it can record that migration is unnecessary.
internal static class TaskStatusFileContract
{
    internal static bool HasModernTaskStatusJson(byte[] content)
    {
        var bytes = content.AsSpan();
        if (bytes.Length >= 3 && bytes[0] == 0xef && bytes[1] == 0xbb && bytes[2] == 0xbf)
        {
            bytes = bytes[3..];
        }

        try
        {
            var reader = new System.Text.Json.Utf8JsonReader(bytes, new System.Text.Json.JsonReaderOptions
            {
                CommentHandling = System.Text.Json.JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            });
            if (!reader.Read() || reader.TokenType != System.Text.Json.JsonTokenType.StartObject)
            {
                return false;
            }

            var hasStatus = false;
            var hasHistory = false;
            string? selectedHistoryName = null;
            while (reader.Read())
            {
                if (reader.TokenType == System.Text.Json.JsonTokenType.EndObject && reader.CurrentDepth == 0)
                {
                    // Validate the entire document, including unknown values and its tail.
                    return !reader.Read() && hasStatus && hasHistory;
                }

                if (reader.TokenType != System.Text.Json.JsonTokenType.PropertyName || reader.CurrentDepth != 1)
                {
                    return false;
                }

                string propertyName;
                try
                {
                    propertyName = reader.GetString()!;
                }
                catch (InvalidOperationException)
                {
                    // Newtonsoft accepts some invalid UTF8/surrogate property names.
                    // A decoding failure cannot justify skipping their legacy migration.
                    return false;
                }

                if (string.Equals(propertyName, nameof(TaskItem.IsCompleted), StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(propertyName, nameof(TaskItem.CompletedDateTime), StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(propertyName, nameof(TaskItem.ArchiveDateTime), StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                hasStatus |= string.Equals(propertyName, nameof(TaskItem.Status), StringComparison.OrdinalIgnoreCase);
                if (!reader.Read())
                {
                    return false;
                }

                if (string.Equals(propertyName, nameof(TaskItem.StatusHistory), StringComparison.OrdinalIgnoreCase) &&
                    (selectedHistoryName == null || string.Equals(propertyName, selectedHistoryName, StringComparison.Ordinal)))
                {
                    // JObject replaces exact duplicate keys, but keeps differently cased
                    // names; the migration predicate selects the first matching name.
                    selectedHistoryName = propertyName;
                    hasHistory = false;
                    if (reader.TokenType == System.Text.Json.JsonTokenType.StartArray)
                    {
                        var peek = reader;
                        hasHistory = peek.Read() && peek.TokenType != System.Text.Json.JsonTokenType.EndArray;
                    }
                }

                if (!ConsumeStatusJsonValue(ref reader))
                {
                    return false;
                }
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // Unsupported syntax/encoding or damaged JSON needs the historical parser.
        }

        return false;
    }

    private static bool ConsumeStatusJsonValue(ref System.Text.Json.Utf8JsonReader reader)
    {
        // Newtonsoft rejects integers longer than 380 characters during materialization.
        // Syntax-only Skip would accept them, including in unknown nested properties.
        // Conservatively fall back for any long numeric token, even an allowed float.
        if (reader.TokenType == System.Text.Json.JsonTokenType.Number && reader.ValueSpan.Length > 380)
        {
            return false;
        }

        if (reader.TokenType is not (System.Text.Json.JsonTokenType.StartObject or System.Text.Json.JsonTokenType.StartArray))
        {
            return true;
        }

        var depth = reader.CurrentDepth;
        while (reader.Read())
        {
            if (reader.TokenType == System.Text.Json.JsonTokenType.Number && reader.ValueSpan.Length > 380)
            {
                return false;
            }

            if (reader.CurrentDepth == depth &&
                reader.TokenType is System.Text.Json.JsonTokenType.EndObject or System.Text.Json.JsonTokenType.EndArray)
            {
                return true;
            }
        }

        return false;
    }

    internal static IEnumerable<string> EnumerateTaskFilePaths(string tasksPath)
    {
        foreach (var filePath in Directory.EnumerateFiles(tasksPath))
        {
            var fileName = Path.GetFileName(filePath);
            if (fileName == "migration.report" ||
                fileName == "availability.migration.report" ||
                fileName == "status-model.migration.report" ||
                fileName.EndsWith(".migration.report", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var extension = Path.GetExtension(filePath);
            if (!string.IsNullOrEmpty(extension) &&
                !string.Equals(extension, ".json", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            yield return filePath;
        }
    }
}
