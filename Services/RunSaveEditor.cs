using System.Text.Json;
using System.Text.Json.Nodes;
using AtlasRoguesServer.Persistence;

namespace AtlasRoguesServer.Services;

public sealed record RunGearInjectionResult(
    string FilePath,
    int AddedCount,
    int TotalCount,
    int OffenseCount,
    int DefenseCount,
    int UtilityCount,
    string? Error = null);

/// <summary>
/// Safely injects all playable Gear items from <see cref="GearCatalog"/> into local Atlas Rogues `.run` save files.
/// Atlas Rogues reads the Gear screen (`UICharacterSelectGearScreen`) directly from `RunManager.Inventory.Gears`.
/// </summary>
public sealed class RunSaveEditor
{
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true
    };

    private readonly GearCatalog _gearCatalog;

    public RunSaveEditor(GearCatalog gearCatalog)
    {
        _gearCatalog = gearCatalog;
    }

    public static List<string> GetCandidateSaveRoots(string? customRoot = null)
    {
        var roots = new List<string>();
        if (!string.IsNullOrWhiteSpace(customRoot))
        {
            roots.Add(customRoot);
            return roots;
        }

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsWindows())
        {
            roots.Add(Path.Combine(userProfile, "AppData", "LocalLow", "gamigo Publishing", "Atlas Rogues"));
            return roots;
        }

        // Linux / macOS: check native Unity path, default Wine prefix, and Steam Proton compatdata prefixes
        roots.Add(Path.Combine(userProfile, ".config", "unity3d", "gamigo Publishing", "Atlas Rogues"));

        string wineUsers = Path.Combine(userProfile, ".wine", "drive_c", "users");
        if (Directory.Exists(wineUsers))
        {
            foreach (string uDir in Directory.EnumerateDirectories(wineUsers))
            {
                roots.Add(Path.Combine(uDir, "AppData", "LocalLow", "gamigo Publishing", "Atlas Rogues"));
            }
        }

        string steamCompat = Path.Combine(userProfile, ".local", "share", "Steam", "steamapps", "compatdata");
        if (Directory.Exists(steamCompat))
        {
            foreach (string appDir in Directory.EnumerateDirectories(steamCompat))
            {
                string candidate = Path.Combine(appDir, "pfx", "drive_c", "users", "steamuser", "AppData", "LocalLow", "gamigo Publishing", "Atlas Rogues");
                if (Directory.Exists(candidate))
                {
                    roots.Add(candidate);
                }
            }
        }

        return roots;
    }

    public static string GetAtlasRoguesSaveRoot() =>
        GetCandidateSaveRoots().FirstOrDefault(Directory.Exists)
        ?? GetCandidateSaveRoots().First();

    public static List<string> FindRunSaveFiles(long? accountIdFilter = null, string? customRoot = null)
    {
        var results = new List<string>();
        foreach (string root in GetCandidateSaveRoots(customRoot))
        {
            if (!Directory.Exists(root))
            {
                continue;
            }

            // Support passing either the Atlas Rogues root folder OR a direct Runs folder
            if (Directory.EnumerateFiles(root, "*.run").Any())
            {
                results.AddRange(Directory.EnumerateFiles(root, "*.run"));
            }

            foreach (string accountDir in Directory.EnumerateDirectories(root))
            {
                if (accountIdFilter.HasValue)
                {
                    string dirName = Path.GetFileName(accountDir);
                    if (!string.Equals(dirName, accountIdFilter.Value.ToString(), StringComparison.Ordinal))
                    {
                        continue;
                    }
                }

                string runsDir = Path.Combine(accountDir, "Runs");
                if (!Directory.Exists(runsDir))
                {
                    continue;
                }

                foreach (string runFile in Directory.EnumerateFiles(runsDir, "*.run"))
                {
                    results.Add(runFile);
                }
            }
        }

        return results.Distinct(StringComparer.Ordinal).ToList();
    }

    public List<RunGearInjectionResult> PopulateAllRunSaves(long? accountIdFilter = null, bool replaceExisting = false, int itemLevel = 5, string? customRoot = null)
    {
        var results = new List<RunGearInjectionResult>();
        foreach (string path in FindRunSaveFiles(accountIdFilter, customRoot))
        {
            results.Add(PopulateRunSaveFile(path, replaceExisting, itemLevel));
        }
        return results;
    }

    public List<RunGearInjectionResult> ClearInjectedGearFromAllRunSaves(long? accountIdFilter = null, bool clearAll = false, string? customRoot = null)
    {
        var results = new List<RunGearInjectionResult>();
        foreach (string path in FindRunSaveFiles(accountIdFilter, customRoot))
        {
            results.Add(ClearInjectedGearFromRunSave(path, clearAll));
        }
        return results;
    }

    public RunGearInjectionResult ClearInjectedGearFromRunSave(string filePath, bool clearAll = false)
    {
        if (!File.Exists(filePath))
        {
            return new RunGearInjectionResult(filePath, 0, 0, 0, 0, 0, "File not found");
        }

        try
        {
            string rawJson = File.ReadAllText(filePath);
            JsonNode? rootNode = JsonNode.Parse(rawJson);
            if (rootNode is not JsonObject rootObj || rootObj["Inventory"] is not JsonObject invObj || invObj["Gears"] is not JsonObject gearsObj)
            {
                return new RunGearInjectionResult(filePath, 0, 0, 0, 0, 0);
            }

            var keysToRemove = new List<string>();
            foreach (KeyValuePair<string, JsonNode?> kvp in gearsObj)
            {
                if (clearAll)
                {
                    keysToRemove.Add(kvp.Key);
                    continue;
                }

                // Only remove the 224 cheat-injected items (IDs 0..223, Level 5) and keep legitimately earned gear!
                if (int.TryParse(kvp.Key, out int id) && id is >= 0 and < 224
                    && kvp.Value is JsonObject gObj
                    && (gObj["Level"]?.GetValue<int>() ?? 0) == 5)
                {
                    keysToRemove.Add(kvp.Key);
                }
            }

            foreach (string key in keysToRemove)
            {
                gearsObj.Remove(key);
            }

            if (invObj["newGearIDs"] is JsonArray newIds)
            {
                var kept = new JsonArray();
                foreach (JsonNode? n in newIds)
                {
                    if (n is not null && !keysToRemove.Contains(n.GetValue<int>().ToString()))
                    {
                        kept.Add(n.GetValue<int>());
                    }
                }
                invObj["newGearIDs"] = kept;
            }

            int offense = 0, defense = 0, utility = 0;
            foreach (KeyValuePair<string, JsonNode?> kvp in gearsObj)
            {
                if (kvp.Value is JsonObject gObj && gObj["EquipSlot"] is JsonNode slotNode)
                {
                    switch (slotNode.GetValue<int>())
                    {
                        case 0: offense++; break;
                        case 1: defense++; break;
                        case 2: utility++; break;
                    }
                }
            }

            if (keysToRemove.Count > 0)
            {
                File.WriteAllText(filePath, rootObj.ToJsonString(WriteOptions));
            }

            return new RunGearInjectionResult(filePath, -keysToRemove.Count, gearsObj.Count, offense, defense, utility);
        }
        catch (Exception ex)
        {
            return new RunGearInjectionResult(filePath, 0, 0, 0, 0, 0, ex.Message);
        }
    }

    public RunGearInjectionResult PopulateRunSaveFile(string filePath, bool replaceExisting = false, int itemLevel = 5)
    {
        if (!File.Exists(filePath))
        {
            return new RunGearInjectionResult(filePath, 0, 0, 0, 0, 0, "File not found");
        }

        if (_gearCatalog.AllTemplates.Count == 0)
        {
            return new RunGearInjectionResult(filePath, 0, 0, 0, 0, 0, "GearCatalog is empty");
        }

        try
        {
            string rawJson = File.ReadAllText(filePath);
            JsonNode? rootNode = JsonNode.Parse(rawJson);
            if (rootNode is not JsonObject rootObj)
            {
                return new RunGearInjectionResult(filePath, 0, 0, 0, 0, 0, "Root JSON is not an object");
            }

            // Create a one-time backup before first modification
            string backupPath = filePath + ".bak";
            if (!File.Exists(backupPath))
            {
                File.Copy(filePath, backupPath, overwrite: false);
            }

            JsonObject inventoryObj;
            if (rootObj["Inventory"] is JsonObject existingInv)
            {
                inventoryObj = existingInv;
            }
            else
            {
                inventoryObj = new JsonObject();
                rootObj["Inventory"] = inventoryObj;
            }

            if (inventoryObj["newGearIDs"] is not JsonArray)
            {
                inventoryObj["newGearIDs"] = new JsonArray();
            }

            JsonObject gearsObj;
            if (!replaceExisting && inventoryObj["Gears"] is JsonObject existingGears)
            {
                gearsObj = existingGears;
            }
            else
            {
                gearsObj = new JsonObject();
                inventoryObj["Gears"] = gearsObj;
                inventoryObj["NextGearId"] = 0;
                inventoryObj["newGearIDs"] = new JsonArray();
            }

            var existingTemplateIds = new HashSet<uint>();
            int nextGearId = inventoryObj["NextGearId"]?.GetValue<int>() ?? 0;

            foreach (KeyValuePair<string, JsonNode?> kvp in gearsObj)
            {
                if (int.TryParse(kvp.Key, out int keyId) && keyId >= nextGearId)
                {
                    nextGearId = keyId + 1;
                }

                if (kvp.Value is JsonObject gObj)
                {
                    if (gObj["ID"] is JsonNode idNode && idNode.GetValue<int>() >= nextGearId)
                    {
                        nextGearId = idNode.GetValue<int>() + 1;
                    }

                    if (gObj["TemplateId"] is JsonNode tidNode)
                    {
                        existingTemplateIds.Add(tidNode.GetValue<uint>());
                    }
                }
            }

            int addedCount = 0;
            foreach (GearTemplateDefinition template in _gearCatalog.AllTemplates)
            {
                if (existingTemplateIds.Contains(template.TemplateId))
                {
                    continue;
                }

                int gearId = nextGearId++;
                // AccountId = 0 makes gear accessible to the player in both solo and co-op (per GearHelper.cs)
                GearInstanceDto dto = _gearCatalog.CreateGearInstance(template, gearId, accountId: 0L, itemLevel: itemLevel);
                gearsObj[gearId.ToString()] = BuildGearJsonObject(dto);
                existingTemplateIds.Add(template.TemplateId);
                addedCount++;
            }

            inventoryObj["NextGearId"] = nextGearId;

            int offense = 0, defense = 0, utility = 0;
            foreach (KeyValuePair<string, JsonNode?> kvp in gearsObj)
            {
                if (kvp.Value is JsonObject gObj && gObj["EquipSlot"] is JsonNode slotNode)
                {
                    switch (slotNode.GetValue<int>())
                    {
                        case 0: offense++; break;
                        case 1: defense++; break;
                        case 2: utility++; break;
                    }
                }
            }

            string updatedJson = rootObj.ToJsonString(WriteOptions);
            File.WriteAllText(filePath, updatedJson);

            return new RunGearInjectionResult(
                filePath,
                addedCount,
                gearsObj.Count,
                offense,
                defense,
                utility);
        }
        catch (Exception ex)
        {
            return new RunGearInjectionResult(filePath, 0, 0, 0, 0, 0, ex.Message);
        }
    }

    private static JsonObject BuildGearJsonObject(GearInstanceDto gear)
    {
        var statsArray = new JsonArray();
        foreach (GearStatInstanceDto stat in gear.DataStats)
        {
            var ratingsArray = new JsonArray();
            foreach (float rating in stat.Ratings)
            {
                ratingsArray.Add(rating);
            }

            statsArray.Add(new JsonObject
            {
                ["TemplateId"] = stat.TemplateId,
                ["Ratings"] = ratingsArray,
                ["CommonRating"] = stat.CommonRating
            });
        }

        return new JsonObject
        {
            ["ID"] = gear.ID,
            ["TemplateId"] = gear.TemplateId,
            ["AccountId"] = gear.AccountId,
            ["DataStats"] = statsArray,
            ["Level"] = gear.Level,
            ["Rarity"] = GearInstanceDto.GetRarityName(gear.Rarity),
            ["EquippedTo"] = "None",
            ["Slot"] = gear.Slot,
            ["EquipSlot"] = gear.EquipSlot
        };
    }
}
