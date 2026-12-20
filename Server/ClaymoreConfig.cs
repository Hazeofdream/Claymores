namespace Claymores.Server;

/// <summary>
/// Contents of config.json. The same object is served to the client plugin at
/// <see cref="ClaymoreRouter.ConfigRoute"/>, so both sides always agree on the numbers.
/// </summary>
public record ClaymoreConfig
{
    /// <summary>Log a summary of the settings when the server starts.</summary>
    public bool Debug { get; init; } = false;

    public TriggerSettings Trigger { get; init; } = new();
    public ExplosionSettings Explosion { get; init; } = new();
    public ItemSettings Item { get; init; } = new();
}

public record TriggerSettings
{
    /// <summary>"Wire" uses the tripwire kit's wire; "Laser" draws two nearly translucent beams instead, and anyone standing in the wedge between them (within TriggerRange, in sight of the claymore) sets it off too.</summary>
    public string Mode { get; init; } = "Wire";

    /// <summary>Prong range: length of every trip line (prong) from the claymore, in metres (0.5 to 25).</summary>
    public double TriggerRange { get; init; } = 3.5;

    /// <summary>Refuse a placement whose main trip line ends more than 0.2 m higher or lower than the claymore (the vanilla tripwire rule). Off: any height, as long as the lines are clear.</summary>
    public bool HeightCheck { get; init; } = false;

    /// <summary>Wire mode: number of trip lines fanned out in front of the claymore (1 = a single straight line). Laser mode always uses two.</summary>
    public int TripLineCount { get; init; } = 3;

    /// <summary>Prong spread: angle between the outermost trip lines, in degrees (0 to 170). Ignored when TripLineCount is 1.</summary>
    public double TripLineSpreadDegrees { get; init; } = 50;

    /// <summary>Arming time: seconds after placement before the trip lines (wires or lasers) run out and the claymore can be tripped. They finish running out as it arms. Values under about 1 second (including 0) use the placement animation's length.</summary>
    public double ArmingDelaySeconds { get; init; } = 1;

    /// <summary>Fuse time: seconds between the line being tripped and the detonation (0 to 60).</summary>
    public double FuseTimeSeconds { get; init; } = 0.01;

    /// <summary>Seconds the claymore stays armed. 0 keeps it armed until the raid ends.</summary>
    public double LifetimeSeconds { get; init; }

    /// <summary>Laser mode only: beam opacity, 0 (invisible) to 1 (solid).</summary>
    public double LaserOpacity { get; init; } = 0.03;

    /// <summary>Laser mode only: beam colour as #RRGGBB.</summary>
    public string LaserColor { get; init; } = "#FF2A2A";

    /// <summary>Laser mode only: beam width in metres.</summary>
    public double LaserWidth { get; init; } = 0.003;

    /// <summary>Wire mode only: wire thickness in metres (0.0001 to 0.025; the tripwire kit's wire is 0.005). The wire is drawn opaque, so it looks thicker than a laser of the same width.</summary>
    public double WireWidth { get; init; } = 0.002;

    /// <summary>Whether anyone can disarm a planted claymore (it drops as loot, like a disarmed tripwire).</summary>
    public bool CanBeDisarmed { get; init; } = true;

    /// <summary>Whether the player who planted a claymore can pick it straight back into their inventory (instant).</summary>
    public bool CanBePickedUp { get; init; } = true;

    /// <summary>Whether shooting the claymore's body sets it off (shooting a trip line never does).</summary>
    public bool CanBeShot { get; init; } = true;

    /// <summary>Explosions (grenades, other claymores) within this many metres set an armed claymore off. 0 disables.</summary>
    public double ExplosionTriggerRadius { get; init; } = 3;

    /// <summary>Whether a tripped claymore makes the grenade's arming noise (pin pull and fuse) before it goes off.</summary>
    public bool TripSound { get; init; } = false;
}

public record ExplosionSettings
{
    /// <summary>Blast radius in metres: blast damage reaches zero here and shrapnel stops being aimed at players.</summary>
    public double Radius { get; init; } = 12;

    /// <summary>Within this distance the blast deals its full damage.</summary>
    public double FullDamageRadius { get; init; } = 1.5;

    /// <summary>Peak blast damage per body part (the grenade "strength").</summary>
    public double BlastDamage { get; init; } = 90;

    /// <summary>Blast damage multiplier for targets inside the front cone.</summary>
    public double FrontBlastMultiplier { get; init; } = 1.5;

    /// <summary>Blast damage multiplier for targets outside the front cone (behind and beside the claymore).</summary>
    public double RearBlastMultiplier { get; init; } = 0.35;

    /// <summary>Number of steel balls fired.</summary>
    public int ShrapnelCount { get; init; } = 300;

    /// <summary>Damage of each steel ball.</summary>
    public double ShrapnelDamage { get; init; } = 45;

    /// <summary>Penetration power of each steel ball.</summary>
    public int ShrapnelPenetration { get; init; } = 22;

    /// <summary>Armor damage percentage of each steel ball.</summary>
    public double ShrapnelArmorDamage { get; init; } = 35;

    /// <summary>Muzzle speed of each steel ball, in m/s.</summary>
    public double ShrapnelSpeed { get; init; } = 600;

    /// <summary>How far the steel balls fly before they are discarded, in metres.</summary>
    public double ShrapnelRange { get; init; } = 50;

    /// <summary>Horizontal width of the shrapnel cone, in degrees (the M18A1/MON-50 throw about 60°).</summary>
    public double ConeAngleDegrees { get; init; } = 60;

    /// <summary>Vertical height of the shrapnel cone, in degrees.</summary>
    public double ConeHeightDegrees { get; init; } = 18;

    /// <summary>Share of the shrapnel that sprays backwards, 0 to 1.</summary>
    public double BackblastShare { get; init; } = 0;

    /// <summary>Most fragments simulated as physical projectiles; the rest are resolved as aimed hits on players in the cone.</summary>
    public int MaxSimulatedFragments { get; init; } = 160;

    /// <summary>Whether the steel balls leave tracer streaks.</summary>
    public bool ShrapnelTracers { get; init; }

    /// <summary>Contusion (concussion) radius in metres.</summary>
    public double ContusionRadius { get; init; } = 10;

    /// <summary>Flash-blindness radius in metres.</summary>
    public double BlindnessRadius { get; init; } = 2;
}

public record ItemSettings
{
    /// <summary>Trader that sells the claymore (Prapor by default). Empty to not sell it.</summary>
    public string TraderId { get; init; } = "54cb50c76803fa8b248b4571";

    public int TraderLoyaltyLevel { get; init; } = 2;

    public int TraderPriceRoubles { get; init; } = 32000;

    /// <summary>Per-restock purchase limit at the trader. 0 for no limit.</summary>
    public int TraderBuyLimit { get; init; } = 0;

    public bool SellOnFlea { get; init; } = true;

    public int FleaPriceRoubles { get; init; } = 38000;

    public int HandbookPriceRoubles { get; init; } = 32000;

    public double Weight { get; init; } = 2.0;
}
