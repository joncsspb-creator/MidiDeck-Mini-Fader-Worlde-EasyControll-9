using System.IO;
using System.Text.Json;

namespace MidiDeck.App;

/// <summary>Позиции фейдеров/крутилок и состояния переключателей, переживающие перезапуск.</summary>
public sealed class StateStore
{
    public Dictionary<string, int> Controls { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, bool> Toggles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public DateTime SavedAt { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool Dirty { get; private set; }

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true
    };

    public static StateStore Load()
    {
        try
        {
            if (File.Exists(Paths.StateFile))
            {
                var json = File.ReadAllText(Paths.StateFile);
                var state = JsonSerializer.Deserialize<StateStore>(json, Options);
                if (state is not null)
                {
                    state.Controls ??= new(StringComparer.OrdinalIgnoreCase);
                    state.Toggles ??= new(StringComparer.OrdinalIgnoreCase);
                    return state;
                }
            }
        }
        catch (Exception ex)
        {
            Paths.Log($"state load failed: {ex.Message}");
        }
        return new StateStore();
    }

    public void SetControl(string key, int value)
    {
        if (Controls.TryGetValue(key, out var existing) && existing == value) return;
        Controls[key] = value;
        Dirty = true;
    }

    public void SetToggle(string key, bool value)
    {
        if (Toggles.TryGetValue(key, out var existing) && existing == value) return;
        Toggles[key] = value;
        Dirty = true;
    }

    public void Save()
    {
        try
        {
            Paths.Ensure();
            SavedAt = DateTime.Now;
            File.WriteAllText(Paths.StateFile,
                JsonSerializer.Serialize(this, Options),
                new System.Text.UTF8Encoding(false));
            Dirty = false;
        }
        catch (Exception ex)
        {
            Paths.Log($"state save failed: {ex.Message}");
        }
    }
}
