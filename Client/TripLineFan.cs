using System.Collections.Generic;
using UnityEngine;

namespace Claymores.Client
{
    /// <summary>
    /// Geometry of a claymore's trip lines. The vanilla tripwire object carries one line
    /// (FromPosition = anchor, ToPosition = claymore); the others are rebuilt from the
    /// claymore position, its facing and the server config, so every client derives the
    /// same lines from the synced pair of points.
    /// </summary>
    public static class TripLineFan
    {
        public const float MinLineLength = 0.8f;
        public const float MaxHeightDifference = 0.2f;
        private const float CastHeight = 0.18f;
        private const float WallClearance = 0.12f;

        /// <summary>Laser mode always fans exactly this many beams, whatever TripLineCount says.</summary>
        public const int LaserCount = 2;
        /// <summary>Beams leave the centre of the claymore's front face: this high above its feet (the body spans 0.135–0.26 m, the legs are below)...</summary>
        public const float LaserHeight = 0.195f;
        /// <summary>...and this far in front of its centre (half the body's depth, plus a hair).</summary>
        public const float LaserFrontOffset = 0.04f;

        /// <summary>Number of trip lines: TripLineCount for wire, always <see cref="LaserCount"/> for lasers.</summary>
        public static int LineCount(ClaymoreSettings settings) =>
            settings.Trigger.IsLaser ? LaserCount : settings.Trigger.TripLineCount;

        /// <summary>Where every laser starts: the centre of the claymore's front face.</summary>
        public static Vector3 LaserOrigin(Vector3 claymore, Vector3 facing) =>
            claymore + Vector3.up * LaserHeight + facing * LaserFrontOffset;

        /// <summary>Where a laser ends: above its anchor at the same height it left the claymore, so it runs level.</summary>
        public static Vector3 LaserEnd(Vector3 anchor) => anchor + Vector3.up * LaserHeight;

        // Wire mode: how far a wire's end goes into the ground or a wall, so it looks driven in, not resting on it.
        private const float GroundSink = 0.03f;
        private const float WallSink = 0.01f;
        // A wall counts as the line's end when the wire meets it within the line's range plus this (lines stop
        // WallClearance short of walls, and the fuse sits a little behind the claymore's centre).
        private const float WallReachMargin = 0.1f;

        /// <summary>
        /// Wire mode: where a wire from the fuse towards its anchor ends. Tied into the first wall the wire meets within
        /// the trip range (where it meets it, at the fuse's height), otherwise driven into the ground at the anchor.
        /// The wall is looked for at the wire's own height and over the whole range: the anchor stops short of the
        /// first thing found lower down (a skirting board, a pillar's base plate), which may stand in front of it.
        /// </summary>
        public static Vector3 WireEnd(Vector3 fuse, Vector3 anchor, float range)
        {
            Vector3 toAnchor = anchor - fuse;
            Vector3 flat = new Vector3(toAnchor.x, 0f, toAnchor.z);
            float flatDistance = flat.magnitude;
            Vector3 groundEnd = anchor + Vector3.down * GroundSink;
            if (flatDistance < 0.05f) return groundEnd;

            Vector3 direction = flat / flatDistance;
            float reach = Mathf.Max(flatDistance, range) + WallClearance + WallReachMargin;
            if (Physics.Raycast(fuse, direction, out RaycastHit wall, reach, LayersMaskController.TripwireCheckLayerMaskNoPlayer,
                    QueryTriggerInteraction.Ignore) && Mathf.Abs(wall.normal.y) < 0.5f)
            {
                return wall.point + direction * WallSink;
            }

            return groundEnd;
        }

        public struct Line
        {
            public float Angle;
            public Vector3 Anchor;
            public bool IsMain => Mathf.Approximately(Angle, 0f);
        }

        public static Vector3 Horizontal(Vector3 v, Vector3 fallback)
        {
            v.y = 0f;
            return v.sqrMagnitude > 1e-6f ? v.normalized : fallback;
        }

        /// <summary>Angles of the lines, symmetric around the facing. The main line (0°) is listed even when the count is even.</summary>
        public static List<float> Angles(ClaymoreSettings settings)
        {
            var angles = new List<float> { 0f };
            int count = LineCount(settings);
            float spread = settings.Trigger.TripLineSpreadDegrees;
            if (count <= 1 || spread <= 0.01f)
            {
                return angles;
            }

            for (int i = 0; i < count; i++)
            {
                float angle = -spread / 2f + spread * i / (count - 1);
                if (Mathf.Abs(angle) > 0.01f)
                {
                    angles.Add(angle);
                }
            }

            return angles;
        }

        /// <summary>True when the main (0°) line is one of the configured lines; with an even count it only carries the sync data.</summary>
        public static bool MainLineVisible(ClaymoreSettings settings)
        {
            int count = LineCount(settings);
            return count <= 1 || count % 2 == 1 || settings.Trigger.TripLineSpreadDegrees <= 0.01f;
        }

        /// <summary>Where a line from the claymore along the given direction ends: shortened at walls, snapped to the ground.</summary>
        public static Vector3 AnchorFor(Vector3 claymore, Vector3 direction, float range)
        {
            LayerMask mask = LayersMaskController.TripwireCheckLayerMaskNoPlayer;
            Vector3 origin = claymore + Vector3.up * CastHeight;
            float length = range;
            if (Physics.Raycast(origin, direction, out RaycastHit hit, range, mask, QueryTriggerInteraction.Ignore))
            {
                length = Mathf.Max(hit.distance - WallClearance, 0.05f);
            }

            Vector3 anchor = claymore + direction * length;
            if (Physics.Raycast(anchor + Vector3.up * 0.5f, Vector3.down, out RaycastHit ground, 1.5f, mask, QueryTriggerInteraction.Ignore))
            {
                anchor.y = ground.point.y;
            }

            return anchor;
        }

        public static List<Line> Compute(Vector3 claymore, Vector3 facing, ClaymoreSettings settings)
        {
            var lines = new List<Line>();
            foreach (float angle in Angles(settings))
            {
                Vector3 direction = Quaternion.AngleAxis(angle, Vector3.up) * facing;
                lines.Add(new Line { Angle = angle, Anchor = AnchorFor(claymore, direction, settings.Trigger.TriggerRange) });
            }

            return lines;
        }

        /// <summary>Same rule the tripwire uses for bots and for other clients' copies: clear line of sight, small height difference.</summary>
        public static bool IsValidLine(Vector3 anchor, Vector3 claymore)
        {
            Vector3 flat = anchor - claymore;
            flat.y = 0f;
            if (flat.magnitude < MinLineLength)
            {
                return false;
            }

            if (Mathf.Abs(anchor.y - claymore.y) > MaxHeightDifference)
            {
                return false;
            }

            return LineBlocker(anchor, claymore) == null;
        }

        private static readonly RaycastHit[] LineHits = new RaycastHit[16];

        /// <summary>
        /// What blocks a trip line, or null when it is clear. Vanilla's bot rule (two sight lines 9 cm either side,
        /// 18 cm up), but only solid world geometry counts: not trigger volumes (a door's interaction box, area
        /// markers), and nothing on a player (on a host, the placing player's copy is crouched over the claymore).
        /// The client's preview, its final check and the host all use this, so they agree.
        /// </summary>
        public static string LineBlocker(Vector3 anchor, Vector3 claymore)
        {
            Vector3 up = EFT.SynchronizableObjects.TripwireSynchronizableObject.VALIDATION_OFFSET;
            foreach (float side in new[] { -0.09f, 0.09f })
            {
                Vector3 start = anchor + up + Vector3.right * side;
                Vector3 delta = claymore + up + Vector3.right * side - start;
                float length = delta.magnitude;
                if (length < 0.001f) continue;

                int count = Physics.RaycastNonAlloc(start, delta / length, LineHits, length,
                    LayersMaskController.TripwireCheckLayerMaskNoPlayer, QueryTriggerInteraction.Ignore);
                for (int i = 0; i < count; i++)
                {
                    Collider hit = LineHits[i].collider;
                    if (hit == null || hit.GetComponentInParent<EFT.Player>() != null) continue;
                    return $"{hit.name} (layer {LayerMask.LayerToName(hit.gameObject.layer)})";
                }
            }

            return null;
        }
    }
}
