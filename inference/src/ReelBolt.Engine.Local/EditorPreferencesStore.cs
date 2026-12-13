namespace ReelBolt.Engine.Local;

/// <summary>The editor preferences stored for this engine: the keymap and the saved layouts as JSON text.</summary>
public sealed record EditorPreferencesRecord(string KeymapJson, string LayoutsJson, DateTimeOffset UpdatedAt);

/// <summary>The single editor preferences row of this engine.</summary>
public sealed class EditorPreferencesStore(LocalStore store)
{
    public EditorPreferencesRecord? Read()
    {
        using var connection = store.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT keymap_json, layouts_json, updated_at FROM editor_preferences WHERE id = 1";
        using var reader = command.ExecuteReader();
        return reader.Read() ? new EditorPreferencesRecord(reader.GetString(0), reader.GetString(1), DateTimeOffset.Parse(reader.GetString(2))) : null;
    }

    public EditorPreferencesRecord Save(string keymapJson, string layoutsJson, DateTimeOffset now)
    {
        using var connection = store.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO editor_preferences (id, keymap_json, layouts_json, updated_at) VALUES (1, $keymap, $layouts, $updated)
            ON CONFLICT (id) DO UPDATE SET keymap_json = $keymap, layouts_json = $layouts, updated_at = $updated
            """;
        command.Parameters.AddWithValue("$keymap", keymapJson);
        command.Parameters.AddWithValue("$layouts", layoutsJson);
        command.Parameters.AddWithValue("$updated", now.ToString("O"));
        command.ExecuteNonQuery();
        return new EditorPreferencesRecord(keymapJson, layoutsJson, now);
    }
}
