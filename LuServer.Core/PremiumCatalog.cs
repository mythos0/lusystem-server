using System.Text.Json;

namespace LuServer.Core;

/// <summary>
/// Premium content library: PremiumLibrary/&lt;itemId&gt;/{meta.json, item.obj, icon.png}
/// meta.json fields: id, name, type (board_theme|token_skin|dice_skin|effect_pack|sound_pack),
/// version (int), hotApply (bool), desc (string).
/// </summary>
public sealed class PremiumCatalog
{
    public sealed class Item
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Type { get; set; } = "board_theme";
        public int Version { get; set; } = 1;
        public bool HotApply { get; set; } = true;
        public string Desc { get; set; } = "";
        public string DirPath { get; set; } = "";
        public long SizeBytes { get; set; }
    }

    public string RootDir { get; }
    public Log Log { get; }
    private readonly List<Item> _items = new();
    private readonly object _lock = new();

    public PremiumCatalog(string rootDir, Log log)
    {
        RootDir = rootDir;
        Log = log;
        Refresh();
    }

    public void Refresh()
    {
        lock (_lock)
        {
            _items.Clear();
            try
            {
                if (!Directory.Exists(RootDir)) Directory.CreateDirectory(RootDir);
                foreach (var dir in Directory.GetDirectories(RootDir))
                {
                    try
                    {
                        var metaPath = Path.Combine(dir, "meta.json");
                        var objPath = Path.Combine(dir, "item.obj");
                        if (!File.Exists(metaPath) || !File.Exists(objPath)) continue;
                        using var doc = JsonDocument.Parse(File.ReadAllText(metaPath));
                        var r = doc.RootElement;
                        var item = new Item
                        {
                            Id = r.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : Path.GetFileName(dir),
                            Name = r.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : Path.GetFileName(dir),
                            Type = r.TryGetProperty("type", out var tEl) ? tEl.GetString() ?? "board_theme" : "board_theme",
                            Version = r.TryGetProperty("version", out var vEl) && vEl.ValueKind == JsonValueKind.Number ? vEl.GetInt32() : 1,
                            HotApply = !r.TryGetProperty("hotApply", out var hEl) || (hEl.ValueKind == JsonValueKind.True || (hEl.ValueKind == JsonValueKind.False && hEl.GetBoolean())),
                            Desc = r.TryGetProperty("desc", out var dEl) ? dEl.GetString() ?? "" : "",
                            DirPath = dir
                        };
                        if (string.IsNullOrWhiteSpace(item.Id)) item.Id = Path.GetFileName(dir);
                        var files = new[] { objPath, Path.Combine(dir, "icon.png") };
                        item.SizeBytes = files.Where(File.Exists).Sum(f => new FileInfo(f).Length);
                        _items.Add(item);
                    }
                    catch (Exception ex)
                    {
                        Log.Warn($"catalog: skipping malformed item dir {dir}: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error($"catalog refresh failed: {ex.Message}");
            }
        }
        Log.Info($"catalog: {_items.Count} premium item(s) in {Path.GetFullPath(RootDir)}");
    }

    public List<Item> Items
    {
        get { lock (_lock) { return new List<Item>(_items); } }
    }

    public Item? ById(string itemId)
    {
        lock (_lock) { return _items.FirstOrDefault(i => i.Id == itemId); }
    }

    /// <summary>Client catalog rows: {itemId, name, type, version, desc, hotApply, owned, requested}.</summary>
    public string BuildCatalogJson(DeviceRegistry registry, string deviceId, ISet<string> requestedItemIds)
    {
        var ja = new Ja();
        foreach (var it in Items)
        {
            var delivered = registry.MaxDelivered(deviceId, it.Id);
            ja.AddObj(o => o
                .Put("itemId", it.Id)
                .Put("name", it.Name)
                .Put("type", it.Type)
                .Put("version", it.Version)
                .Put("desc", it.Desc)
                .Put("hotApply", it.HotApply)
                .Put("owned", delivered >= it.Version)
                .Put("requested", requestedItemIds.Contains(it.Id)));
        }
        return Jb.New().PutRaw("items", ja.ToString()).ToString();
    }
}
