using System.Text.Json;
using AtlasRoguesServer.Network;

namespace AtlasRoguesServer.Persistence;

public sealed class GearStatDefinition
{
    public uint TemplateId { get; set; }
    public int InfosCount { get; set; } = 1;
    public float Rating { get; set; } = 24f;
}

public sealed class GearTemplateDefinition
{
    public uint TemplateId { get; set; }
    public string Name { get; set; } = string.Empty;
    public int EquipSlot { get; set; }
    public int Rarity { get; set; }
    public List<string> Tags { get; set; } = new();
    public List<GearStatDefinition> Stats { get; set; } = new();
}

public sealed class GearStatInstanceDto
{
    public uint TemplateId { get; set; }
    public float[] Ratings { get; set; } = Array.Empty<float>();
    public float CommonRating { get; set; }

    public void Write(MirrorBinaryWriter writer)
    {
        writer.Write(TemplateId);
        writer.Write(CommonRating);
        writer.Write(Ratings.Length);
        foreach (float r in Ratings)
        {
            writer.Write(r);
        }
    }
}

public sealed class GearInstanceDto
{
    public int ID { get; set; }
    public uint TemplateId { get; set; }
    public long AccountId { get; set; }
    public GearStatInstanceDto[] DataStats { get; set; } = Array.Empty<GearStatInstanceDto>();
    public int Level { get; set; } = 5;
    public int Rarity { get; set; }
    public short EquippedTo { get; set; }
    public int Slot { get; set; }
    public int EquipSlot { get; set; }

    public static string GetRarityName(int rarity) => rarity switch
    {
        0 => "Common",
        1 => "Uncommon",
        2 => "Rare",
        3 => "Legendary",
        4 => "Exotic",
        5 => "GoldenAge",
        _ => "Common"
    };

    public void Write(MirrorBinaryWriter writer)
    {
        writer.Write(ID);
        writer.Write(TemplateId);
        writer.Write(DataStats.Length);
        foreach (GearStatInstanceDto stat in DataStats)
        {
            stat.Write(writer);
        }
        writer.Write(Level);
        writer.Write((byte)Rarity);
        writer.Write(EquippedTo);
        writer.Write((byte)Slot);
        writer.Write((byte)EquipSlot);
    }
}

public sealed class GearCatalog
{
    private readonly List<GearTemplateDefinition> _templates = new();
    private readonly Dictionary<uint, GearTemplateDefinition> _byTemplateId = new();

    public IReadOnlyList<GearTemplateDefinition> AllTemplates => _templates;
    public int OffenseCount => _templates.Count(t => t.EquipSlot == 0);
    public int DefenseCount => _templates.Count(t => t.EquipSlot == 1);
    public int UtilityCount => _templates.Count(t => t.EquipSlot == 2);
    public int ExoticCount => _templates.Count(t => t.Rarity == 4);

    public GearCatalog()
    {
        LoadFromDisk();
    }

    private void LoadFromDisk()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Data", "gears.json");
        if (!File.Exists(path))
        {
            Console.WriteLine($"[GearCatalog] Warning: {path} not found; gear catalog is empty.");
            return;
        }

        try
        {
            string json = File.ReadAllText(path);
            List<GearTemplateDefinition>? entries = JsonSerializer.Deserialize<List<GearTemplateDefinition>>(json);
            if (entries is not null)
            {
                // Sort nicely: highest rarity first (Exotic -> Rare -> Uncommon -> Common), then by slot & name
                foreach (GearTemplateDefinition entry in entries
                    .Where(e => e.TemplateId != 0 && e.EquipSlot is >= 0 and <= 2 && e.Stats.Count > 0)
                    .OrderByDescending(e => e.Rarity)
                    .ThenBy(e => e.EquipSlot)
                    .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
                {
                    if (_byTemplateId.TryAdd(entry.TemplateId, entry))
                    {
                        _templates.Add(entry);
                    }
                }
            }

            Console.WriteLine($"[GearCatalog] Loaded {_templates.Count} playable gear templates (Offense={OffenseCount}, Defense={DefenseCount}, Utility={UtilityCount}, Exotics={ExoticCount}).");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[GearCatalog] Failed to load gears.json: {ex.Message}");
        }
    }

    public GearTemplateDefinition? GetTemplate(uint templateId) =>
        _byTemplateId.TryGetValue(templateId, out GearTemplateDefinition? def) ? def : null;

    public GearInstanceDto CreateGearInstance(GearTemplateDefinition template, int gearId, long accountId = 0, int itemLevel = 5)
    {
        GearStatInstanceDto[] stats = template.Stats.Select(s =>
        {
            int count = Math.Max(1, s.InfosCount);
            float rating = s.Rating > 0f ? s.Rating : 24f;
            float[] ratings = new float[count];
            Array.Fill(ratings, rating);
            return new GearStatInstanceDto
            {
                TemplateId = s.TemplateId,
                CommonRating = rating,
                Ratings = ratings
            };
        }).ToArray();

        return new GearInstanceDto
        {
            ID = gearId,
            TemplateId = template.TemplateId,
            AccountId = accountId,
            DataStats = stats,
            Level = itemLevel,
            Rarity = template.Rarity,
            EquippedTo = 0, // CharacterType.None
            Slot = 0,
            EquipSlot = template.EquipSlot
        };
    }

    public List<GearInstanceDto> CreateAllPlayableGears(long accountId = 0, int itemLevel = 5, int startId = 0)
    {
        var list = new List<GearInstanceDto>(_templates.Count);
        int nextId = startId;
        foreach (GearTemplateDefinition template in _templates)
        {
            list.Add(CreateGearInstance(template, nextId++, accountId, itemLevel));
        }
        return list;
    }
}
