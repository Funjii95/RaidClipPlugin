using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SnapshotProtocol;

public enum SnapshotKind { Upsert, Delete, Restore }
public sealed record SnapshotMessage(int ContractVersion, string ChannelId, string UserId, long Revision,
    Guid SnapshotId, DateTimeOffset CapturedAt, SnapshotKind Kind, string? AccountJson,
    long? ExpectedDeletedRevision = null);

public sealed record ValidatedSnapshot(string ChannelId, string UserId, long Revision, Guid SnapshotId,
    DateTimeOffset CapturedAt, SnapshotKind Kind, string? AccountJson, long? ExpectedDeletedRevision,
    string ContentHash);

public static class SnapshotValidation
{
    public const int RpgProjectionVersion = 16;
    // Includes the escaped account JSON. Leave ample room for Firestore metadata.
    public const int MaxMessageBytes = 768 * 1024;
    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

    // Bound the complete UTF-8 envelope before JSON parsing, including escaped accountJson.
    public static async Task<ValidatedSnapshot> ReadAsync(Stream input, string trustedChannelId,
        CancellationToken ct = default)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        while (true)
        {
            var count = await input.ReadAsync(chunk.AsMemory(0, Math.Min(chunk.Length,
                MaxMessageBytes + 1 - (int)buffer.Length)), ct);
            if (count == 0) break;
            buffer.Write(chunk, 0, count);
            if (buffer.Length > MaxMessageBytes) throw new InvalidDataException("Snapshot envelope too large.");
        }
        using var document = JsonDocument.Parse(buffer.ToArray());
        RejectDuplicateProperties(document.RootElement);
        var message = document.RootElement.Deserialize<SnapshotMessage>(Options)
            ?? throw new InvalidDataException("Missing snapshot message.");
        return Validate(message, trustedChannelId);
    }

    // Trusted local saves include private idempotency journals. Project them before
    // enforcing the wire limit; network ingress must keep using ReadAsync/Validate.
    public static ValidatedSnapshot ValidateLocalSource(SnapshotMessage message, string trustedChannelId)
    {
        if (message.Kind == SnapshotKind.Delete) return Validate(message, trustedChannelId);
        var json = message.AccountJson ?? throw new InvalidDataException("Missing account.");
        // The plugin owns the complete inventory. Only the public view is windowed.
        if (Encoding.UTF8.GetByteCount(json) < MaxMessageBytes)
        {
            var full = message with { AccountJson = Project(json, message.UserId) };
            if (JsonSerializer.SerializeToUtf8Bytes(full).Length <= MaxMessageBytes - 8192)
                return Validate(full, trustedChannelId);
        }
        using var source = JsonDocument.Parse(json);
        RejectDuplicateProperties(source.RootElement);
        var options = new JsonNodeOptions { PropertyNameCaseInsensitive = true };
        var account = JsonNode.Parse(json, options)!.AsObject();
        if (account["Rpg"] is not JsonObject profile || profile["Inventory"] is not JsonArray inventory)
            return Validate(message with { AccountJson = Project(json, message.UserId) }, trustedChannelId);
        var worn = (profile["Equipment"] as JsonObject)?.Select(x => x.Value?.ToString()).ToHashSet() ?? [];
        var pinned = new List<JsonNode>();
        var recent = new Queue<JsonNode>();
        foreach (var item in inventory)
        {
            if (item is not JsonObject obj) throw new InvalidDataException("Invalid inventory item.");
            // Every individual item must fit into a remote inventory response.
            if (JsonSerializer.SerializeToUtf8Bytes(obj.ToJsonString()).Length > ActionResultLimits.MaximumOutcomeBytes - 16384)
                throw new InvalidDataException("Individual inventory item too large.");
            if (worn.Contains(obj["InstanceId"]?.ToString()) || obj["Collector"] != null && obj["Slot"] == null)
                pinned.Add(obj);
            else { recent.Enqueue(obj); if (recent.Count > 100) recent.Dequeue(); }
        }
        while (true)
        {
            profile["Inventory"] = new JsonArray(pinned.Concat(recent).Select(i => i.DeepClone()).ToArray());
            var view = message with { AccountJson = Project(account.ToJsonString(), message.UserId) };
            if (JsonSerializer.SerializeToUtf8Bytes(view).Length <= MaxMessageBytes - 8192 || recent.Count == 0)
                return Validate(view, trustedChannelId);
            for (int n = (recent.Count + 1) / 2; n > 0; n--) recent.Dequeue();
        }
    }

    public static ValidatedSnapshot Validate(SnapshotMessage message, string trustedChannelId)
    {
        if (JsonSerializer.SerializeToUtf8Bytes(message).Length > MaxMessageBytes)
            throw new InvalidDataException("Snapshot envelope too large.");
        if (message.ContractVersion != 1 || !Numeric(message.ChannelId) || message.ChannelId != trustedChannelId ||
            !Numeric(message.UserId) || message.Revision <= 0 || message.SnapshotId == Guid.Empty ||
            message.CapturedAt == default || message.CapturedAt.Offset != TimeSpan.Zero || !Enum.IsDefined(message.Kind))
            throw new InvalidDataException("Invalid snapshot identity, version, revision or UTC timestamp.");
        if (message.Kind == SnapshotKind.Restore
            ? message.ExpectedDeletedRevision is null or <= 0 || message.ExpectedDeletedRevision >= message.Revision
            : message.ExpectedDeletedRevision is not null)
            throw new InvalidDataException("Invalid restore precondition.");
        string? account = null;
        if (message.Kind == SnapshotKind.Delete)
        {
            if (message.AccountJson is not null) throw new InvalidDataException("Delete must not contain an account.");
        }
        else
        {
            account = Project(message.AccountJson ?? throw new InvalidDataException("Missing account."), message.UserId);
        }
        var content = $"{(int)message.Kind}\n{message.ExpectedDeletedRevision}\n{message.CapturedAt:O}\n{account}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
        return new(message.ChannelId, message.UserId, message.Revision, message.SnapshotId,
            message.CapturedAt, message.Kind, account, message.ExpectedDeletedRevision, hash);
    }

    private static string Project(string json, string userId)
    {
        using var document = JsonDocument.Parse(json);
        RejectDuplicateProperties(document.RootElement);
        var root = Clean(document.RootElement, ["UserId", "DisplayName", "Points", "UpdatedAt", "Rpg"]);
        if (root["UserId"]?.GetValue<string>() != userId ||
            root["DisplayName"]?.GetValue<string>() is not { Length: > 0 and <= 256 } ||
            root["Points"] is not JsonValue points || !points.TryGetValue<long>(out var balance) || balance < 0 ||
            root["UpdatedAt"] is not JsonValue date || !date.TryGetValue<DateTimeOffset>(out var updatedAt) ||
            updatedAt == default || root["Rpg"] is not JsonObject)
            throw new InvalidDataException("Invalid account identity, balance, date or RPG object.");
        var rpg = Clean(JsonSerializer.SerializeToElement(root["Rpg"]),
            ["SchemaVersion", "LegacyFishImported", "Inventory", "Equipment", "Perks", "Fish", "Sushi", "Buffs", "Cooldowns",
                "PlayerLevel", "Experience", "Health", "SushiVersion", "Materials", "TalentRanks", "SelectedDivingZone", "SelectedFishingZone", "SelectedBossId", "Quests", "Statistics", "Role", "Party", "CombatRewards", "DiveSeries"]);
        if(rpg.ContainsKey("SelectedBossId")&&rpg["SelectedBossId"]?.GetValue<string>() is not ("boss_korallus" or "boss_thalruun" or "boss_moderklaue" or "boss_luminara" or "boss_vortexion" or "boss_krysalith" or "boss_maledictus" or "boss_aethernos" or "boss_nharzul" or "boss_eonath"))throw new InvalidDataException("Invalid selected boss.");
        foreach(var selected in new[]{"SelectedDivingZone","SelectedFishingZone"})if(rpg.ContainsKey(selected)&&rpg[selected]?.GetValue<string>() is not ("sunny_lagoon" or "sunken_temples" or "shipwreck_graveyard" or "glowing_coral_forest" or "tidal_maelstrom" or "crystal_grotto" or "cursed_depths" or "true_abyss" or "abyss" or "primordial_throne"))throw new InvalidDataException("Invalid selected zone.");
        if (rpg["SchemaVersion"]?.GetValue<int>() != 1) throw new InvalidDataException("Unsupported RPG schema.");
        foreach (var key in new[] { "PlayerLevel", "Experience", "SushiVersion" })
            if (rpg.ContainsKey(key) && (rpg[key] is not JsonValue value ||
                !value.TryGetValue<long>(out var count) || count < (key == "PlayerLevel" ? 1 : 0) ||
                (key != "Experience" && count > int.MaxValue)))
                throw new InvalidDataException("Invalid RPG progression value.");
        if(rpg.ContainsKey("Party")){
            var rawParty=rpg["Party"];
            var rawInstance=(rawParty?["Party"]??rawParty?["party"])?["Instance"]??(rawParty?["Party"]??rawParty?["party"])?["instance"];
            var party=rawParty?.Deserialize<PartySnapshot>(Options)??throw new InvalidDataException("Invalid party.");PartySnapshot.Validate(party,userId);
            var normalized=JsonSerializer.SerializeToNode(party)!;
            // Do not add optional v12 defaults to a v11 sender's projection:
            // that would change its content hash after a successful delivery.
            if(rawInstance is JsonObject original&&normalized["Party"]?["Instance"] is JsonObject instance)
                foreach(var key in new[]{"AutomaticCombat","NextAutomaticAt"})if(!original.Any(p=>p.Key.Equals(key,StringComparison.OrdinalIgnoreCase)))instance.Remove(key);
            rpg["Party"]=normalized;
        }
        if(rpg["DiveSeries"] is not null){var series=rpg["DiveSeries"]!.Deserialize<DiveSeriesState>(Options)??throw new InvalidDataException("Invalid dive series.");DiveSeriesState.Validate(series);rpg["DiveSeries"]=JsonSerializer.SerializeToNode(series);}
        if(rpg.ContainsKey("CombatRewards")){var rewards=rpg["CombatRewards"]?.Deserialize<List<CombatRewardReceipt>>(Options)??throw new InvalidDataException("Invalid rewards.");CombatRewardReceipt.Validate(rewards);rpg["CombatRewards"]=JsonSerializer.SerializeToNode(rewards);}
        if(rpg.ContainsKey("Role")&&(rpg["Role"] is not JsonValue role||!role.TryGetValue<int>(out var selectedRole)||selectedRole is <0 or >3))throw new InvalidDataException("Invalid role.");
        if(rpg.ContainsKey("Statistics")){var stats=rpg["Statistics"]?.Deserialize<RpgStatistics>()??throw new InvalidDataException("Invalid statistics.");RpgStatistics.Validate(stats);rpg["Statistics"]=JsonSerializer.SerializeToNode(stats);}
        if(rpg.ContainsKey("Quests")){var quest=rpg["Quests"]?.Deserialize<QuestProgress>()??throw new InvalidDataException("Invalid quests.");QuestProgressRules.Validate(quest);}
        if(rpg.ContainsKey("TalentRanks"))
        {
            var ranks=rpg["TalentRanks"]?.Deserialize<Dictionary<string,int>>() ?? throw new InvalidDataException("Invalid talents.");
            TalentRules.Validate(rpg["PlayerLevel"]?.GetValue<int>()??1,ranks);
        }
        if (rpg.ContainsKey("Materials"))
        {
            var materials = Clean(JsonSerializer.SerializeToElement(rpg["Materials"]),
                ["DungeonRuneShard", "DungeonCoralHeart", "DungeonVoidSigil", "Shells", "WhitePearls", "BluePearls", "RedPearls", "StoneChips", "PearlDust", "LuminousScale", "RuneShell", "EternalDepthCore", "TrueCoralCore", "CursedSilk", "AbyssShard", "ReinforcementCore"]);
            foreach (var key in new[] {"Shells","WhitePearls","BluePearls","RedPearls","StoneChips"})
                if (materials[key] is not JsonValue value || !value.TryGetValue<int>(out var count) || count < 0)
                    throw new InvalidDataException("Invalid RPG material balance.");
            foreach(var field in materials) if(field.Value is not JsonValue v||!v.TryGetValue<int>(out var n)||n<0)throw new InvalidDataException("Invalid material balance.");
            rpg["Materials"] = materials;
        }
        if (rpg.ContainsKey("Health"))
        {
            var health = Clean(JsonSerializer.SerializeToElement(rpg["Health"]),
                ["TankLoadout", "TankBarrierHp", "TankAvatarHp", "TankHitCount", "CurrentMana", "LastManaRegen", "ManaShieldHp", "ManaShieldSource", "ManaShieldExpires", "CurrentHp", "AppliedMaximumHp", "AppliedBaseMaximumHp", "LastPassiveRegen", "SushiRegenRemainder",
                    "LastChatHeal", "BossId", "Defeated", "BossDamage", "BossRemainingHp", "SetShieldHp", "SetShieldSource"]);
            foreach (var field in health)
            {
                if (field.Value is null) continue;
                if (field.Value is not JsonValue value || (field.Key switch
                {
                    "LastManaRegen" or "ManaShieldExpires" or "LastPassiveRegen" or "LastChatHeal" => !value.TryGetValue<DateTimeOffset>(out _),
                    "TankLoadout" or "ManaShieldSource" or "BossId" or "SetShieldSource" => !value.TryGetValue<string>(out _),
                    "Defeated" => !value.TryGetValue<bool>(out _),
                    "CurrentMana" => !value.TryGetValue<decimal>(out var mana) || mana < 0 || mana > 100,
                    "SushiRegenRemainder" => !value.TryGetValue<decimal>(out var remainder) || remainder < 0,
                    _ => !value.TryGetValue<long>(out var number) || number < 0
                })) throw new InvalidDataException("Invalid RPG health value.");
            }
            rpg["Health"] = health;
        }
        if (rpg.ContainsKey("LegacyFishImported") &&
            (rpg["LegacyFishImported"] is not JsonValue legacy || !legacy.TryGetValue<bool>(out _)))
            throw new InvalidDataException("Invalid legacy import flag.");
        foreach (var key in new[] { "Inventory", "Buffs" })
        {
            if (rpg[key] is null) { rpg[key] = new JsonArray(); continue; }
            if (rpg[key] is not JsonArray array) throw new InvalidDataException("Expected RPG array.");
            for (var i = 0; i < array.Count; i++)
            {
                var item = Clean(JsonSerializer.SerializeToElement(array[i]), key == "Inventory"
                    ? ["MinimumLevel", "UpgradeLevel", "IsRefined", "InstanceId", "ItemId", "DisplayName", "Description", "IconId", "Rarity", "Kind", "ConsumableRecipeId", "Slot", "Attributes", "FoundAt", "DropWeight", "Collector", "CoreStatsVersion", "SalvageValue", "IsLocked", "IsFavorite", "SetId", "DropActivities", "Effects", "Generation"]
                    : ["RecipeId", "AllActivities", "Activity", "RemainingUses", "Attributes", "Category", "EncounterBased", "ActivatedAt", "LastBossId", "ExpiresAt", "PassiveHealing", "ChatHealing", "BossDamageReduction", "BossLifeleech"]);
                if (item["Attributes"] is not null)
                {
                    item["Attributes"] = Clean(JsonSerializer.SerializeToElement(item["Attributes"]),
                        ["BlockChance", "ReceivedHealing", "BarrierPower", "ThreatBonus", "Damage", "CritChance", "CritDamage", "Luck", "BossDamage", "PearlBonus", "FishingLuck", "DiveLuck",
                            "Power", "Stamina", "MaximumHp", "DoubleAttackChance", "TripleAttackChance", "ExtraLootChance",
                            "SushiPreservationChance", "BossDamageReduction", "BossDodgeChance", "CriticalHealing", "RareEquipmentLuck",
                            "Attack","MagicPower","ManaRegeneration","WaterDamage","ElementalDamage","AbyssDamage","LightDamage", "EnemyEncounterChance", "MaterialFind", "AttackPercent", "ExperienceBonus", "DivineDamage", "MovementSpeed", "BossLifeleech", "Armor", "ArmorPercent", "MaximumHpPercent", "AttackSpeed", "HealingPower"]);
                    foreach (var attribute in (JsonObject)item["Attributes"]!)
                        if (attribute.Value is not JsonValue number || !number.TryGetValue<decimal>(out _))
                            throw new InvalidDataException("Invalid decimal RPG attribute.");
                }
                foreach (var field in item.ToArray())
                {
                    if(field.Key=="UpgradeLevel") {if(field.Value is not JsonValue v||!v.TryGetValue<int>(out var level)||level is <0 or >9)throw new InvalidDataException("Invalid upgrade level.");continue;}
                    if(field.Key=="IsRefined") {if(field.Value is not JsonValue v||!v.TryGetValue<bool>(out var refined)||refined&&(item["UpgradeLevel"]?.GetValue<int>()??0)!=9)throw new InvalidDataException("Invalid refinement.");continue;}
                    if (field.Key == "Attributes") continue;
                    if (FullRpgFields.Validate(item, field.Key, field.Value)) continue;
                    if (field.Key == "Slot" && field.Value is null) continue;
                    if (field.Key is "Rarity" or "Kind" or "Slot" or "Activity" or "RemainingUses")
                    {
                        var maximum = field.Key switch { "Rarity" => 10, "Kind" or "Activity" => 2, "Slot" => 10, _ => int.MaxValue };
                        if (field.Value is not JsonValue number || !number.TryGetValue<int>(out var value) || value < 0 || value > maximum)
                            throw new InvalidDataException("Invalid enum or remaining uses.");
                    }
                    else if (field.Value is not JsonValue text || !text.TryGetValue<string>(out _))
                        throw new InvalidDataException("Invalid item text or timestamp.");
                    if (field.Key == "FoundAt" && !DateTimeOffset.TryParse(field.Value!.GetValue<string>(), out _))
                        throw new InvalidDataException("Invalid item timestamp.");
                }
                array[i] = item;
            }
        }
        foreach (var key in new[] { "Equipment", "Perks", "Fish", "Sushi", "Cooldowns" })
        {
            if (rpg[key] is null) rpg[key] = new JsonObject();
            if (rpg[key] is not JsonObject map) throw new InvalidDataException("Expected RPG dictionary.");
            foreach (var entry in map.ToArray())
            {
                if (key == "Fish")
                {
                    var fish = Clean(JsonSerializer.SerializeToElement(entry.Value), ["FishId", "Quantity", "FirstCaughtAt", "LastCaughtAt"]);
                    foreach (var field in fish)
                    {
                        if (field.Value is not JsonValue value || (field.Key == "Quantity"
                            ? !value.TryGetValue<int>(out var count) || count < 0
                            : field.Key == "FishId" ? !value.TryGetValue<string>(out _)
                            : !value.TryGetValue<DateTimeOffset>(out _)))
                            throw new InvalidDataException("Invalid fish stack.");
                    }
                    map[entry.Key] = fish;
                }
                else if (entry.Value is not JsonValue value ||
                    (key is "Perks" or "Sushi" ? !value.TryGetValue<int>(out var count) || count < 0 :
                        key == "Cooldowns" ? !value.TryGetValue<DateTimeOffset>(out _) : !value.TryGetValue<string>(out _)))
                    throw new InvalidDataException("Invalid RPG dictionary value.");
            }
        }
        root["Rpg"] = rpg;
        return Canonical(root).ToJsonString();
    }

    private static JsonObject Clean(JsonElement value, string[] names)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Expected JSON object.");
        var result = new JsonObject();
        foreach (var property in value.EnumerateObject())
        {
            var name = names.FirstOrDefault(n => n.Equals(property.Name, StringComparison.OrdinalIgnoreCase));
            if (name is not null) result[name] = JsonNode.Parse(property.Value.GetRawText());
        }
        return result;
    }
    private static JsonNode Canonical(JsonNode node) => node switch
    {
        JsonObject obj => new JsonObject(obj.OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => KeyValuePair.Create(p.Key, p.Value is null ? null : Canonical(p.Value)))),
        JsonArray array => new JsonArray(array.Select(v => v is null ? null : Canonical(v)).ToArray()),
        _ => node.DeepClone()
    };
    private static void RejectDuplicateProperties(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new InvalidDataException("Duplicate JSON property.");
                RejectDuplicateProperties(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) RejectDuplicateProperties(item);
    }
    private static bool Numeric(string? value) => value is { Length: > 0 and <= 25 } && value.All(c => c is >= '0' and <= '9');
}

