using System.Text.Json;
using AtlasRoguesServer.Models;

namespace AtlasRoguesServer.Persistence;

public sealed class MissionCatalog
{
    private readonly Dictionary<int, MissionDataDto> _byId = new();

    public IReadOnlyCollection<MissionDataDto> AllMissions => _byId.Values;

    public MissionCatalog()
    {
        LoadFromDisk();
    }

    private void LoadFromDisk()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Data", "missions.json");
        if (!File.Exists(path))
        {
            Console.WriteLine($"[MissionCatalog] Waarschuwing: {path} niet gevonden; gebruik fallback-missielijst.");
            for (int id = 1; id <= 100; id++)
            {
                _byId[id] = CreateFallback(id);
            }
            return;
        }

        try
        {
            string json = File.ReadAllText(path);
            List<MissionJsonEntry>? entries = JsonSerializer.Deserialize<List<MissionJsonEntry>>(json);
            if (entries is not null)
            {
                foreach (MissionJsonEntry e in entries)
                {
                    var dto = new MissionDataDto
                    {
                        MissionId = e.MissionId,
                        RoomName = e.RoomName ?? $"Mission_{e.MissionId}",
                        Encounter = e.Encounter ?? string.Empty,
                        Map = e.Map ?? string.Empty,
                        LocalizedName = e.LocalizedName ?? $"MapNode_{e.RoomName}_Name",
                        ItemLevel = e.ItemLevel > 0 ? e.ItemLevel : 1,
                        PlayerCount = 4,
                        MissionTagRandomCount = e.MissionTagRandomCount?.ToArray() ?? Array.Empty<int>(),
                        MissionTags = e.MissionTags?.Select(t => new MissionTagDto
                        {
                            Tag = t.Tag ?? string.Empty,
                            Weight = t.Weight,
                            TagSet = t.TagSet
                        }).ToList() ?? new List<MissionTagDto>()
                    };

                    // Activate default tags (weight < 0 means always active in Atlas Rogues MissionTag convention)
                    for (int i = 0; i < dto.MissionTags.Count && i < 64; i++)
                    {
                        if (dto.MissionTags[i].Weight < 0)
                        {
                            dto.ActiveMissionTagsMask |= 1UL << i;
                        }
                    }

                    _byId[dto.MissionId] = dto;
                }
            }
            Console.WriteLine($"[MissionCatalog] {_byId.Count} echte missiedefinities geladen uit missions.json.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MissionCatalog] Fout bij laden van missions.json: {ex.Message}");
        }
    }

    public MissionDataDto GetMissionOrFallback(int missionId, int difficulty = 0)
    {
        MissionDataDto clone = _byId.TryGetValue(missionId, out MissionDataDto? found)
            ? found.Clone()
            : CreateFallback(missionId);
        clone.Difficulty = difficulty;
        clone.RandomSeed = Random.Shared.Next(1, int.MaxValue);
        return clone;
    }

    private static MissionDataDto CreateFallback(int id) => new()
    {
        MissionId = id,
        RoomName = $"Mission_{id}",
        LocalizedName = $"Mission_{id}",
        Map = "ReactorCore_Intro_ParentMap",
        Encounter = "ReactorCore_Intro_Encounter",
        PlayerCount = 4,
        ItemLevel = 1
    };

    private sealed class MissionJsonEntry
    {
        public int MissionId { get; set; }
        public string? RoomName { get; set; }
        public string? Encounter { get; set; }
        public string? Map { get; set; }
        public string? LocalizedName { get; set; }
        public int ItemLevel { get; set; }
        public List<MissionTagJsonEntry>? MissionTags { get; set; }
        public List<int>? MissionTagRandomCount { get; set; }
    }

    private sealed class MissionTagJsonEntry
    {
        public string? Tag { get; set; }
        public int Weight { get; set; }
        public int TagSet { get; set; }
    }
}
