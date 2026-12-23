using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Helpers.Server;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Spt.Mod;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Services.Modding.Custom;
using SPTarkov.Server.Core.Utils;

namespace Claymores.Server;

public record ModMetadata : IModMetadata
{
    public string ModGuid { get; init; } = "com.hazeofdream.claymores";
    public string Name { get; init; } = "Claymores";
    public string Author { get; init; } = "Haze_of_dream";
    public List<string>? Contributors { get; init; }
    public SemanticVersioning.Version Version { get; init; } = new("1.0.7");
    public SemanticVersioning.Range SptVersion { get; init; } = new("~5.0.0");
    public List<string>? Incompatibilities { get; init; }
    public Dictionary<string, SemanticVersioning.Range>? ModDependencies { get; init; }
    public string? Url { get; init; }
    public bool HasPrepatcher { get; init; } = false;
    public string License { get; init; } = "MIT";
}

/// <summary>Template ids this mod adds. The client plugin uses the same values.</summary>
public static class ClaymoreIds
{
    public static readonly MongoId Claymore = new("675f1c3a9b2e4d7f8a6c0b01");
    public static readonly MongoId Fragment = new("675f1c3a9b2e4d7f8a6c0b02");
    public static readonly MongoId TraderOffer = new("675f1c3a9b2e4d7f8a6c0b03");

    public static readonly MongoId F1Grenade = new("5710c24ad2720bc3458b45a3");
    public static readonly MongoId ThrowWeapParent = new("543be6564bdc2df4348b4568");
    public static readonly MongoId RgdFragment = new("5996f6cb86f774678763a6ca");
    public static readonly MongoId AmmoParent = new("5485a8684bdc2da71d8b4567");
    public static readonly MongoId Roubles = new("5449016a4bdc2d6f028b456f");
    public const string ThrowablesHandbook = "5b5f7a2386f774093f2ed3c4";

    public const string BundlePath = "claymores/claymore_mon50_container.bundle";
}

/// <summary>Holds the loaded config so the router can serve it.</summary>
[Injectable(InjectionType.Singleton)]
public class ClaymoreConfigStore
{
    public ClaymoreConfig Config { get; set; } = new();
}

[Injectable(TypePriority = OnLoadOrder.Preload + 20)]
public class ClaymoresMod(
    CustomItemService customItemService,
    TemplateTable templateTable,
    TradersTable tradersTable,
    ModHelper modHelper,
    ClaymoreConfigStore configStore,
    ISptLogger<ClaymoresMod> logger) : IOnLoad
{
    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        var config = LoadConfig(Assembly.GetExecutingAssembly());
        configStore.Config = config;

        CreateFragment(config.Explosion);
        CreateClaymore(config);
        AddToTrader(config.Item);

        if (config.Debug)
        {
            logger.Info($"[Claymores] MON-50 claymore ready: trigger {config.Trigger.TriggerRange} m ({config.Trigger.Mode}), " +
                        $"fuse {config.Trigger.FuseTimeSeconds} s, radius {config.Explosion.Radius} m, {config.Explosion.ShrapnelCount} fragments");
        }
        return Task.CompletedTask;
    }

    private const string ConfigFileName = "config.json";
    private static readonly JsonSerializerOptions ConfigWriteOptions = new() { WriteIndented = true };

    /// <summary>
    /// Reads config.json from the mod folder. The mod does not ship one, so an update never replaces the user's:
    /// it is written from the defaults in <see cref="ClaymoreConfig"/> the first time the server starts. Settings
    /// added by later versions are added to the existing file with their defaults; values already in it are
    /// never changed.
    /// </summary>
    private ClaymoreConfig LoadConfig(Assembly assembly)
    {
        var modPath = modHelper.GetAbsolutePathToModFolder(assembly);
        var configPath = System.IO.Path.Combine(modPath, ConfigFileName);
        try
        {
            if (!File.Exists(configPath))
            {
                var defaults = new ClaymoreConfig();
                File.WriteAllText(configPath, JsonSerializer.Serialize(defaults, ConfigWriteOptions));
                logger.Info($"[Claymores] Created {ConfigFileName} with the default settings");
                return defaults;
            }

            AddMissingSettings(configPath);
            return modHelper.GetJsonDataFromFile<ClaymoreConfig>(modPath, ConfigFileName) ?? new ClaymoreConfig();
        }
        catch (Exception ex)
        {
            logger.Warning($"[Claymores] Could not read config.json, using defaults: {ex.Message}");
            return new ClaymoreConfig();
        }
    }

    /// <summary>
    /// Adds the settings the user's config.json does not have yet (added by a later version) with their default
    /// values, keeping everything already in the file as it is.
    /// </summary>
    private void AddMissingSettings(string configPath)
    {
        try
        {
            var user = JsonNode.Parse(File.ReadAllText(configPath)) as JsonObject;
            var defaults = JsonSerializer.SerializeToNode(new ClaymoreConfig()) as JsonObject;
            if (user == null || defaults == null) return;

            var added = new List<string>();
            foreach (var (key, value) in defaults)
            {
                var existing = FindKey(user, key);
                if (existing == null)
                {
                    user[key] = value?.DeepClone();
                    added.Add(value is JsonObject ? $"{key} (section)" : $"{key} = {value?.ToJsonString() ?? "null"}");
                    continue;
                }

                if (value is not JsonObject section || existing is not JsonObject userSection) continue;
                foreach (var (setting, settingDefault) in section)
                {
                    if (FindKey(userSection, setting) != null) continue;
                    userSection[setting] = settingDefault?.DeepClone();
                    added.Add($"{key}.{setting} = {settingDefault?.ToJsonString() ?? "null"}");
                }
            }

            if (added.Count == 0) return;
            File.WriteAllText(configPath, user.ToJsonString(ConfigWriteOptions));
            logger.Info($"[Claymores] Added new settings to {ConfigFileName} with their defaults: {string.Join(", ", added)}");
        }
        catch (Exception ex)
        {
            logger.Warning($"[Claymores] Could not add new settings to {ConfigFileName}: {ex.Message}");
        }
    }

    private static JsonNode? FindKey(JsonObject node, string key)
    {
        foreach (var (name, value) in node)
        {
            if (string.Equals(name, key, StringComparison.OrdinalIgnoreCase)) return value ?? JsonValue.Create(0);
        }
        return null;
    }

    private void CreateFragment(ExplosionSettings explosion)
    {
        var speed = Math.Max(1.0, explosion.ShrapnelSpeed);
        var result = customItemService.CreateItemFromClone(new NewItemFromCloneDetails
        {
            ItemTplToClone = ClaymoreIds.RgdFragment,
            ParentId = ClaymoreIds.AmmoParent,
            NewId = ClaymoreIds.Fragment,
            NewItemName = "shrapnel_claymore_mon50",
            OverrideProperties = new TemplateItemProperties
            {
                Damage = explosion.ShrapnelDamage,
                PenetrationPower = explosion.ShrapnelPenetration,
                ArmorDamage = explosion.ShrapnelArmorDamage,
                InitialSpeed = speed,
                // Steel balls are heavier and keep their speed better than grenade splinters.
                BulletMassGram = 0.7,
                BallisticCoeficient = 0.04,
                AmmoLifeTimeSec = Math.Clamp(explosion.ShrapnelRange / speed * 2.5, 0.05, 5.0),
                Tracer = explosion.ShrapnelTracers,
            },
            Locales = new Dictionary<string, LocaleDetails>
            {
                ["en"] = new()
                {
                    Name = "MON-50 steel ball",
                    ShortName = "MON-50",
                    Description = "Steel ball fragment of a MON-50 directional mine."
                }
            },
            AddToHandbook = false,
            AddToFleaPriceDb = false,
        });
        Report("fragment", result);
    }

    private void CreateClaymore(ClaymoreConfig config)
    {
        var explosion = config.Explosion;
        var item = config.Item;
        var radius = Math.Max(0.5, explosion.Radius);
        var full = Math.Clamp(explosion.FullDamageRadius, 0, radius);

        var result = customItemService.CreateItemFromClone(new NewItemFromCloneDetails
        {
            ItemTplToClone = ClaymoreIds.F1Grenade,
            ParentId = ClaymoreIds.ThrowWeapParent,
            NewId = ClaymoreIds.Claymore,
            NewItemName = "weapon_claymore_mon50",
            OverrideProperties = new TemplateItemProperties
            {
                Width = 1,
                Height = 2,
                Weight = item.Weight,
                Prefab = new Prefab { Path = ClaymoreIds.BundlePath, Rcid = "" },
                BackgroundColor = "red",
                ExaminedByDefault = true,
                CanPlantOnGround = true,
                CanBeHiddenDuringThrow = true,
                PlayFuzeSound = false,
                // The game's items carry two fuse fields; EFT 1.3.5 reads the lowercase one.
                ExplDelay = Math.Clamp(config.Trigger.FuseTimeSeconds, 0.0, 60.0),
                explDelay = Math.Clamp(config.Trigger.FuseTimeSeconds, 0.0, 60.0),
                MinExplosionDistance = full,
                MaxExplosionDistance = radius,
                FragmentsCount = Math.Max(0, explosion.ShrapnelCount),
                FragmentType = ClaymoreIds.Fragment.ToString(),
                Strength = Math.Max(0.0, explosion.BlastDamage),
                ExplosionEffectType = "Grenade_new",
                ThrowDamMax = Math.Max(0.0, explosion.BlastDamage),
                Contusion = new Vector3(1.5f, (float)explosion.ContusionRadius, 15f),
                Blindness = new Vector3(1f, (float)explosion.BlindnessRadius, 10f),
                // Armor takes blast damage only up close.
                ArmorDistanceDistanceDamage = new Vector3(1f, (float)Math.Max(1.0, full * 2), 25f),
            },
            Locales = new Dictionary<string, LocaleDetails>
            {
                ["en"] = new()
                {
                    Name = "MON-50 directional anti-personnel mine",
                    ShortName = "MON-50",
                    Description = "A Soviet MON-50 directional fragmentation mine, the Russian counterpart of the M18A1 Claymore. " +
                                  "It throws a fan of steel balls forward when its trip line is disturbed. " +
                                  "Take it in hand and use the fire button to place it, aim to set the direction of the trip line, " +
                                  "then confirm. Front toward enemy."
                },
                ["ru"] = new()
                {
                    Name = "Мина направленного действия МОН-50",
                    ShortName = "МОН-50",
                    Description = "Противопехотная осколочная мина направленного поражения МОН-50. " +
                                  "При обрыве растяжки выбрасывает сноп стальных шариков вперёд. " +
                                  "Возьмите в руки и нажмите огонь, чтобы установить, наведите, чтобы задать направление растяжки, " +
                                  "и подтвердите."
                }
            },
            HandbookParentId = ClaymoreIds.ThrowablesHandbook,
            HandbookPriceRoubles = item.HandbookPriceRoubles,
            AddToHandbook = true,
            AddToFleaPriceDb = item.SellOnFlea,
            FleaPriceRoubles = item.SellOnFlea ? Math.Max(1, item.FleaPriceRoubles) : null,
        });
        Report("claymore", result);

        if (!item.SellOnFlea && templateTable.Items.TryGetValue(ClaymoreIds.Claymore, out var template) && template.Properties is not null)
        {
            template.Properties.CanSellOnRagfair = false;
        }
    }

    private void AddToTrader(ItemSettings item)
    {
        if (string.IsNullOrWhiteSpace(item.TraderId))
        {
            return;
        }

        if (!MongoId.IsValidMongoId(item.TraderId) || !tradersTable.TryGetValue(new MongoId(item.TraderId), out var trader) || trader.Assort is null)
        {
            logger.Warning($"[Claymores] Trader {item.TraderId} not found; the claymore will not be sold by a trader");
            return;
        }

        var assort = trader.Assort;
        assort.Items ??= [];
        assort.BarterScheme ??= new();
        assort.LoyalLevelItems ??= new();
        if (assort.Items.Any(i => i.Id == ClaymoreIds.TraderOffer))
        {
            return;
        }

        var upd = new Upd { UnlimitedCount = true, StackObjectsCount = 9999999 };
        if (item.TraderBuyLimit > 0)
        {
            upd.BuyRestrictionMax = item.TraderBuyLimit;
            upd.BuyRestrictionCurrent = 0;
        }

        assort.Items.Add(new Item
        {
            Id = ClaymoreIds.TraderOffer,
            Template = ClaymoreIds.Claymore,
            ParentId = "hideout",
            SlotId = "hideout",
            Upd = upd,
        });
        assort.BarterScheme[ClaymoreIds.TraderOffer] =
        [
            [new BarterScheme { Count = Math.Max(1, item.TraderPriceRoubles), Template = ClaymoreIds.Roubles }]
        ];
        assort.LoyalLevelItems[ClaymoreIds.TraderOffer] = Math.Clamp(item.TraderLoyaltyLevel, 1, 4);
    }

    private void Report(string what, CreateItemResult result)
    {
        if (!result.Success)
        {
            logger.Error($"[Claymores] Could not create the {what} item: {string.Join("; ", result.Errors ?? [])}");
        }
    }
}

/// <summary>Serves config.json to the client plugin.</summary>
[Injectable]
public class ClaymoreRouter(JsonUtil jsonUtil, ClaymoreConfigStore store) : StaticRouter(jsonUtil,
[
    new RouteAction<EmptyRequestData>(ConfigRoute,
        (_, _, _, _, _) => new ValueTask<string>(jsonUtil.Serialize(store.Config, false) ?? "{}"))
])
{
    public const string ConfigRoute = "/claymores/config";
}
