namespace MidiDeck.App;

public sealed record CatalogItem(string Id, string Label);

/// <summary>Что реально доступно в каждый момент: стрипы/шины VM, источники и сцены OBS, сущности HA.</summary>
public sealed class Catalog
{
    public List<CatalogItem> Strips { get; set; } = new();
    public List<CatalogItem> Buses { get; set; } = new();
    public List<CatalogItem> ObsInputs { get; set; } = new();
    public List<CatalogItem> ObsScenes { get; set; } = new();
    public List<CatalogItem> HaEntities { get; set; } = new();
    public bool ObsConnected { get; set; }
    public bool HaConnected { get; set; }
    public string CurrentScene { get; set; } = "";
    public DateTime UpdatedAt { get; set; } = DateTime.Now;
}
