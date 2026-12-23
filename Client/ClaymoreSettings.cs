using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using EFT.InventoryLogic;
using SPTushonka.Common.Http;
using UnityEngine;

namespace Claymores.Client
{
    /// <summary>Mirror of the server's config.json, fetched from /claymores/config.</summary>
    public class ClaymoreSettings
    {
        public TriggerSettings Trigger = new TriggerSettings();
        public ExplosionSettings Explosion = new ExplosionSettings();

        public class TriggerSettings
        {
            public string Mode = "Laser";
            public float TriggerRange = 3.5f;
            public bool HeightCheck;
            public int TripLineCount = 3;
            public float TripLineSpreadDegrees = 50f;
            public float ArmingDelaySeconds;
            public float FuseTimeSeconds = 0.01f;
            public float LifetimeSeconds;
            public float LaserOpacity = 0.03f;
            public string LaserColor = "#FF2A2A";
            public float LaserWidth = 0.003f;
            public float WireWidth = 0.002f;
            public bool CanBeDisarmed = true;
            public bool CanBePickedUp = true;
            public bool CanBeShot = true;
            public float ExplosionTriggerRadius = 3f;
            public bool TripSound;

            [JsonIgnore]
            public bool IsLaser => string.Equals(Mode, "Laser", StringComparison.OrdinalIgnoreCase);
        }

        public class ExplosionSettings
        {
            public float Radius = 12f;
            public float FullDamageRadius = 1.5f;
            public float BlastDamage = 90f;
            public float FrontBlastMultiplier = 1.5f;
            public float RearBlastMultiplier = 0.35f;
            public int ShrapnelCount = 300;
            public float ShrapnelDamage = 45f;
            public int ShrapnelPenetration = 22;
            public float ShrapnelArmorDamage = 35f;
            public float ShrapnelSpeed = 600f;
            public float ShrapnelRange = 50f;
            public float ConeAngleDegrees = 60f;
            public float ConeHeightDegrees = 18f;
            public float BackblastShare = 0f;
            public int MaxSimulatedFragments = 160;
            public bool ShrapnelTracers;
            public float ContusionRadius = 10f;
            public float BlindnessRadius = 2f;
        }

        public static ClaymoreSettings Current { get; private set; } = new ClaymoreSettings();

        // The server writes the config's own property names; the settings here are public fields.
        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            IncludeFields = true,
            PropertyNameCaseInsensitive = true,
            NumberHandling = JsonNumberHandling.AllowReadingFromString,
        };

        public static void Load()
        {
            try
            {
                string json = RequestHandler.GetJson("/claymores/config");
                if (string.IsNullOrEmpty(json))
                {
                    Plugin.Log.LogWarning("Server returned no claymore config; is the Claymores server mod installed? Using defaults.");
                    return;
                }

                Current = JsonSerializer.Deserialize<ClaymoreSettings>(json, JsonOptions) ?? new ClaymoreSettings();
                Current.Sanitize();
                Plugin.LogDebug($"Claymore config: {Current.Trigger.Mode}, range {Current.Trigger.TriggerRange} m, " +
                                   $"{TripLineFan.LineCount(Current)} line(s), fuse {Current.Trigger.FuseTimeSeconds} s, radius {Current.Explosion.Radius} m, " +
                                   $"{Current.Explosion.ShrapnelCount} fragments");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"Could not load the claymore config from the server, using defaults: {ex.Message}");
            }
        }

        private void Sanitize()
        {
            Trigger ??= new TriggerSettings();
            Explosion ??= new ExplosionSettings();
            Trigger.TriggerRange = Mathf.Clamp(Trigger.TriggerRange, 0.5f, 25f);
            Trigger.TripLineCount = Mathf.Clamp(Trigger.TripLineCount, 1, 9);
            Trigger.TripLineSpreadDegrees = Mathf.Clamp(Trigger.TripLineSpreadDegrees, 0f, 170f);
            Trigger.ArmingDelaySeconds = Mathf.Max(0f, Trigger.ArmingDelaySeconds);
            Trigger.FuseTimeSeconds = Mathf.Clamp(Trigger.FuseTimeSeconds, 0f, 60f);
            Trigger.LifetimeSeconds = Mathf.Max(0f, Trigger.LifetimeSeconds);
            Trigger.LaserOpacity = Mathf.Clamp01(Trigger.LaserOpacity);
            Trigger.LaserWidth = Mathf.Clamp(Trigger.LaserWidth, 0.0005f, 0.05f);
            Trigger.WireWidth = Mathf.Clamp(Trigger.WireWidth, 0.0001f, 0.025f);
            Trigger.ExplosionTriggerRadius = Mathf.Clamp(Trigger.ExplosionTriggerRadius, 0f, 30f);
            Explosion.ConeAngleDegrees = Mathf.Clamp(Explosion.ConeAngleDegrees, 1f, 180f);
            Explosion.ConeHeightDegrees = Mathf.Clamp(Explosion.ConeHeightDegrees, 1f, 90f);
            Explosion.BackblastShare = Mathf.Clamp01(Explosion.BackblastShare);
            Explosion.MaxSimulatedFragments = Mathf.Clamp(Explosion.MaxSimulatedFragments, 0, 1000);
            Explosion.RearBlastMultiplier = Mathf.Max(0.01f, Explosion.RearBlastMultiplier);
            Explosion.FrontBlastMultiplier = Mathf.Max(0f, Explosion.FrontBlastMultiplier);
        }

        public Color LaserColor
        {
            get
            {
                if (!ColorUtility.TryParseHtmlString(Trigger.LaserColor ?? "", out Color color))
                {
                    color = new Color(1f, 0.16f, 0.16f);
                }
                color.a = Trigger.LaserOpacity;
                return color;
            }
        }
    }

    /// <summary>Template ids added by the server mod.</summary>
    public static class ClaymoreIds
    {
        public const string Claymore = "675f1c3a9b2e4d7f8a6c0b01";
        public const string Fragment = "675f1c3a9b2e4d7f8a6c0b02";
        public const string MeshName = "claymore_mon50_LOD0";

        public static bool IsClaymore(Item item)
        {
            return item != null && item.TemplateId.ToString() == Claymore;
        }

        public static bool IsClaymoreTemplate(string templateId)
        {
            return templateId == Claymore;
        }
    }
}
