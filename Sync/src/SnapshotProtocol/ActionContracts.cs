using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SnapshotProtocol;

public static class ActionResultLimits
{
    // Keep the complete Firestore action document comfortably below 1 MiB.
    // Measure serialized UTF-8: DataJson is escaped again inside the receipt.
    public const int MaximumOutcomeBytes = 768 * 1024;
    public const int MaximumCompletionBodyBytes = MaximumOutcomeBytes + 8192;
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RpgIntent(Guid ActionId, string Kind, JsonElement Arguments);
public sealed record ActionOutcome(bool? Success, string Code, string Message, string? DataJson = null);
public sealed record ActionEnvelope(string ChannelId, string UserId, Guid SessionId, string StreamId,
    DateTimeOffset ExecuteBefore, RpgIntent Intent, string IntentHash, DateTimeOffset ObservedAt=default);
public sealed record ActionReceipt(Guid ActionId, string State, ActionOutcome? Outcome);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RelayHeartbeat(Guid SessionId, long Sequence, DateTimeOffset SentAt, bool Ready, string CatalogJson);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RelayComplete(Guid SessionId, Guid ActionId, ActionOutcome Outcome);
public sealed record RelayClaim(ActionEnvelope? Envelope,int WaitedMilliseconds);
public sealed record RelaySession(Guid SessionId, DateTimeOffset ExpiresAt);
public sealed record RelayAvailability(bool Available, string Reason, string? CatalogJson, Guid? SessionId=null,bool SelfDeletionEnabled=false,bool LongPolling=false);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SelfDeletionIntent(Guid RequestId,string Confirmation);
public sealed record SelfDeletionJob(string UserId,Guid RequestId,DateTimeOffset RequestedAt,bool Completed=false);

public static class RpgIntents
{
    public static bool IsAdmin(string kind)=>kind is "adminGrantSet" or "adminDashboard" or "adminConfigRead" or "adminConfigSave" or "adminPlayers" or "adminPlayer" or "adminControl" or "adminRoles" or "adminCatalog" or "adminStart" or "adminGrant" or "adminMaterialGrant" or "adminBalance" or "adminHealAll" or "adminDivine" or "adminZoneDebug";
    public static readonly string[] Supported = ["diveSeries","dungeonStatus","partyCombat","partyStatus","party","selectRole","questStatus","startQuest","claimQuest","selectBoss","compareEquipment","selectZone","refineItem","upgradeItem","status","inventory","sets","perks","equip","unequip","buyPerk","dive","fish","craft","eat","preview","minigames","casino","bossStatus","bossAttack","itemlock","favorite","salvagePreview","salvageBatch","salvageConfirm","salvageCancel","community","openShells","learnTalent"];
    public static string Canonical(RpgIntent intent)
    {
        if(intent.ActionId==Guid.Empty || !(Supported.Contains(intent.Kind)||IsAdmin(intent.Kind)) || intent.Arguments.ValueKind!=JsonValueKind.Object)
            throw new ArgumentException("Unsupported RPG intent.");
        string[] required=intent.Kind switch {"selectRole"=>["role"],"startQuest" or "claimQuest"=>["questId"],"selectBoss"=>["bossId"],"compareEquipment"=>["instanceId","slot"],"selectZone"=>["activity","zoneId"],"adminDivine"=>["operation","targetUserId"],"adminZoneDebug"=>["zoneId","operation","enemyIndex","value"],"upgradeItem" or "refineItem"=>["instanceId","expectedLevel"],"learnTalent"=>["talentId","expectedRank","catalogVersion"],"openShells"=>["count"],"equip"=>["instanceId"],"unequip"=>["slot"],"buyPerk"=>["perkId"],"dive" or "fish"=>["stake"],"craft" or "eat"=>["recipeId"],"preview"=>["stake","fishingStake"],"casino"=>["game","stake","choice"],"itemlock" or "favorite"=>["instanceId","enabled"],"salvagePreview"=>["instanceId"],"salvageBatch"=>["selection"],"salvageConfirm" or "salvageCancel"=>["token"],"community"=>["game","operation","eventId","stake","target"],_=>[]};
        if(intent.Kind=="inventory" && intent.Arguments.TryGetProperty("offset",out var offset)){
            if(offset.ValueKind!=JsonValueKind.String || !int.TryParse(offset.GetString(),out var start) || start<0)
                throw new ArgumentException("Invalid inventory offset.");
            required=["offset"];
        }
        if(intent.Kind=="party"){if(!intent.Arguments.TryGetProperty("operation",out var op)||op.ValueKind!=JsonValueKind.String)throw new ArgumentException("Missing party operation.");required=op.GetString() switch{"create" or "leave" or "disband"=>["operation"],"invite" when intent.Arguments.TryGetProperty("targetLogin",out _)=>["operation","targetLogin"],"invite" or "kick" or "transfer"=>["operation","targetUserId"],"accept" or "decline"=>["operation","invitationId"],_=>throw new ArgumentException("Invalid party operation.")};}
        if(intent.Kind=="partyCombat"){
            if(!intent.Arguments.TryGetProperty("operation",out var combatOp)||combatOp.ValueKind!=JsonValueKind.String)throw new ArgumentException("Missing combat operation.");
            required=combatOp.GetString() switch{"startDive"=>["operation","zoneId"],"startDungeon"=>["operation","dungeonId","difficulty"],"heal" or "guard"=>["operation","targetUserId"],"startBoss" or "attack" or "rally" or "interrupt" or "advance" or "abandon" or "recover" or "pauseAutomatic" or "resumeAutomatic"=>["operation"],_=>throw new ArgumentException("Invalid combat operation.")};
        }
        if(intent.Kind=="diveSeries"){if(!intent.Arguments.TryGetProperty("operation",out var seriesOp)||seriesOp.ValueKind!=JsonValueKind.String)throw new ArgumentException("Missing series operation.");required=seriesOp.GetString() switch{"start"=>["operation","count"],"stop"=>["operation"],_=>throw new ArgumentException("Invalid series operation.")};}
        var values=new SortedDictionary<string,string>(StringComparer.Ordinal);
        if(intent.Kind=="adminConfigRead")required=["section","filter","page"];
        if(intent.Kind=="adminConfigSave")required=["section","changes","version"];
        if(intent.Kind=="adminPlayers")required=["query"];
        if(intent.Kind=="adminPlayer")required=["operation","targetUserId","value","instanceId"];
        if(intent.Kind=="adminControl")required=["operation"];
        if(intent.Kind=="adminRoles")required=["targetUserId","enabled"];
        if(intent.Kind=="adminMaterialGrant")required=["targetUserId","materialId","count"];
        if(intent.Kind=="adminBalance")required=["path","value"];
        if(intent.Kind=="adminStart")required=["event","stake"];
        if(intent.Kind=="adminGrant")required=["itemId","targetUserId","count","roll","stats"];
        if(intent.Kind=="adminGrantSet")required=["setId","targetUserId"];
        foreach(var field in intent.Arguments.EnumerateObject())
        {
            if((!required.Contains(field.Name) && !(intent.Kind=="equip" && field.Name=="slot") && !(intent.Kind=="buyPerk" && field.Name=="mode")) ||
                field.Value.ValueKind!=JsonValueKind.String || !values.TryAdd(field.Name,field.Value.GetString()!) ||
                string.IsNullOrWhiteSpace(values[field.Name]) || values[field.Name].Length>(intent.Kind=="adminConfigSave"&&field.Name=="changes"?6000:intent.Kind=="adminGrant"&&field.Name=="stats"?1500:150) || values[field.Name].Any(char.IsControl))
                throw new ArgumentException("Invalid action arguments.");
        }
        if(intent.Kind=="party"&&values.TryGetValue("targetLogin",out var login)&&!System.Text.RegularExpressions.Regex.IsMatch(login,"^@?[a-zA-Z0-9_]{1,25}$"))throw new ArgumentException("Invalid Twitch login.");
        if(intent.Kind=="party"&&values.TryGetValue("targetUserId",out var targetId)&&!PartySnapshot.User(targetId))throw new ArgumentException("Invalid party target.");
        if(intent.Kind=="party"&&values.TryGetValue("invitationId",out var invitation)&&!PartySnapshot.Id(invitation))throw new ArgumentException("Invalid invitation.");
        if(intent.Kind=="selectRole"&&(!values.TryGetValue("role",out var selectedRole)||selectedRole is not ("tank" or "healer" or "damage")))throw new ArgumentException("Invalid combat role.");
        if(intent.Kind=="diveSeries"&&values.TryGetValue("count",out var seriesCount)&&seriesCount is not ("10" or "25" or "50" or "100"))throw new ArgumentException("Invalid dive count.");
        if(required.Any(p=>!values.ContainsKey(p)))throw new ArgumentException("Missing action arguments.");
        if(intent.Kind=="partyCombat"){
            if(values.TryGetValue("targetUserId",out var combatTarget)&&combatTarget!="auto"&&!PartySnapshot.User(combatTarget))throw new ArgumentException("Invalid combat target.");
            if(values.TryGetValue("zoneId",out var combatZone)&&!RpgStatistics.ZoneIds.Contains(combatZone))throw new ArgumentException("Invalid combat zone.");
            if(values.TryGetValue("dungeonId",out var dungeon)&&dungeon is not ("runen_halls" or "coral_labyrinth" or "void_citadel"))throw new ArgumentException("Invalid dungeon.");
            if(values.TryGetValue("difficulty",out var difficulty)&&difficulty is not ("normal" or "heroic" or "mythic"))throw new ArgumentException("Invalid difficulty.");
        }
        if(intent.Kind=="adminConfigRead"&&(!int.TryParse(values["page"],out var configPage)||configPage is <0 or >100000))throw new ArgumentException("Invalid configuration page.");

        if(intent.Kind=="adminRoles"&&(!System.Text.RegularExpressions.Regex.IsMatch(values["targetUserId"],"^[0-9]{1,25}$")||values["enabled"] is not ("true" or "false")))throw new ArgumentException("Invalid moderator role.");
        if(intent.Kind=="adminPlayer"&&(!System.Text.RegularExpressions.Regex.IsMatch(values["targetUserId"],"^[0-9]{1,25}$")||values["operation"] is not ("profile" or "pearls" or "experience" or "removeItem" or "material" or "resetTest")))throw new ArgumentException("Invalid player administration.");
        if(intent.Kind=="adminControl"&&values["operation"] is not ("finishboss" or "cancelboss" or "cancelrace" or "cancelheist" or "finishheist" or "finishrace" or "hotTimeStop" or "reload"))throw new ArgumentException("Invalid live control.");
        if(intent.Kind is "startQuest" or "claimQuest" && !QuestProgressRules.Ids.Contains(values["questId"]))throw new ArgumentException("Unknown quest.");
        if(intent.Kind=="selectZone"&&values["activity"] is not ("dive" or "fish"))throw new ArgumentException("Invalid zone activity.");
        if(intent.Kind=="adminDivine"&&(values["operation"] is not ("grantSet" or "remove" or "list")||!System.Text.RegularExpressions.Regex.IsMatch(values["targetUserId"],"^[0-9]{1,25}$")))throw new ArgumentException("Invalid Divine operation.");
        if(intent.Kind=="adminZoneDebug"&&(values["operation"] is not ("enemy" or "chest" or "mimic" or "simulate" or "eternalNormal" or "eternalElite" or "eternalMimic" or "eternalEndgame" or "chestChance" or "mimicChance" or "enemyChance")||!int.TryParse(values["enemyIndex"],out var index)||index is <0 or >2||!decimal.TryParse(values["value"],System.Globalization.NumberStyles.AllowDecimalPoint,System.Globalization.CultureInfo.InvariantCulture,out var debugValue)||debugValue is <0 or >100))throw new ArgumentException("Invalid zone debug operation.");
        if(intent.Kind=="adminMaterialGrant"&&(!System.Text.RegularExpressions.Regex.IsMatch(values["targetUserId"],"^[0-9]{1,25}$")||!int.TryParse(values["count"],out var matCount)||matCount is <1 or >1000000||matCount.ToString()!=values["count"]))throw new ArgumentException("Invalid material grant.");
        if(intent.Kind=="adminBalance"&&(!decimal.TryParse(values["value"],System.Globalization.NumberStyles.AllowDecimalPoint,System.Globalization.CultureInfo.InvariantCulture,out var balance)||balance is <0 or >1000000000))throw new ArgumentException("Invalid balance value.");
        if(intent.Kind=="adminStart" && values["event"] is not ("boss" or "mimic" or "race" or "heist" or "hotTime"))throw new ArgumentException("Unsupported admin event.");
        if(intent.Kind=="adminGrant")
        {
            if(!System.Text.RegularExpressions.Regex.IsMatch(values["targetUserId"],"^[0-9]{1,25}$") || values["roll"] is not ("random" or "minimum" or "maximum" or "custom") ||
                !int.TryParse(values["count"],out var quantity)||quantity is <1 or >20||quantity.ToString()!=values["count"])throw new ArgumentException("Invalid admin grant.");
            using var stats=JsonDocument.Parse(values["stats"]);
            if(stats.RootElement.ValueKind!=JsonValueKind.Object || stats.RootElement.EnumerateObject().Count()>24 || stats.RootElement.EnumerateObject().Any(p=>p.Value.ValueKind!=JsonValueKind.Number || !p.Value.TryGetDecimal(out var value)||value<0||value>1000000))throw new ArgumentException("Invalid admin stats.");
        }
        if(intent.Kind=="casino" && (values["game"] is not ("gamble" or "coinflip" or "slots" or "roulette") ||
            (values["game"]=="coinflip" && values["choice"] is not ("kopf" or "zahl"))))throw new ArgumentException("Invalid casino selection.");
        if(intent.Kind is "itemlock" or "favorite" && values["enabled"] is not ("true" or "false"))throw new ArgumentException("Invalid desired protection state.");
        if(intent.Kind=="salvageBatch" && values["selection"] is not ("common" or "duplicates"))throw new ArgumentException("Invalid batch selection.");
        if(intent.Kind=="community" && !((values["game"],values["operation"]) is ("heist","join") or ("race","start") or ("race","join") or ("duel","challenge") or ("duel","accept") or ("duel","deny")))throw new ArgumentException("Unsupported community operation.");
        if(intent.Kind=="community" && values["game"]=="duel" && values["operation"]=="challenge" && (values["target"].Length>25 || values["target"].Any(c=>!char.IsAsciiLetterOrDigit(c)&&c!='_')))throw new ArgumentException("Invalid opponent login.");
        if(values.TryGetValue("stake",out var stake) && (!long.TryParse(stake,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out var amount) || amount<0 || amount.ToString(System.Globalization.CultureInfo.InvariantCulture)!=stake))
            throw new ArgumentException("Stake must be a canonical non-negative Int64 string.");
        if(values.TryGetValue("fishingStake",out var fish) && (!long.TryParse(fish,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out var f) || f<0 || f.ToString(System.Globalization.CultureInfo.InvariantCulture)!=fish))throw new ArgumentException("Invalid fishing stake.");
        if(intent.Kind=="openShells" && (!int.TryParse(values["count"],System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out var count)||count is <1 or >100||count.ToString(System.Globalization.CultureInfo.InvariantCulture)!=values["count"]))throw new ArgumentException("Invalid shell count.");
        if(intent.Kind=="learnTalent" && (!int.TryParse(values["expectedRank"],out var rank) || rank is <0 or >5 || rank.ToString()!=values["expectedRank"] || values["catalogVersion"]!="1"))throw new ArgumentException("Invalid talent allocation.");
        if(intent.Kind=="buyPerk" && values.TryGetValue("mode",out var mode) && mode!="max")throw new ArgumentException("Invalid perk purchase mode.");
        if(intent.Kind=="upgradeItem" && (!int.TryParse(values["expectedLevel"],out var level) || level is <0 or >8 || level.ToString()!=values["expectedLevel"]))throw new ArgumentException("Invalid upgrade level.");
        if(intent.Kind=="refineItem" && values["expectedLevel"]!="9")throw new ArgumentException("Invalid refinement level.");
        return JsonSerializer.Serialize(new {intent.Kind,Arguments=values});
    }
    public static string Hash(RpgIntent intent)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Canonical(intent))));
}
