using System.Collections;
using System.Collections.Generic;
using Comfort.Common;
using EFT;
using EFT.Ballistics;
using EFT.PrefabSettings;
using EFT.SynchronizableObjects;
using HarmonyLib;
using UnityEngine;

namespace Claymores.Client
{
    /// <summary>
    /// Lives on a pooled TripwireSynchronizableObject while it carries a claymore: builds the extra
    /// trip lines (wire or laser), runs the deploy animation, arms the claymore after the delay and
    /// expires it after the configured lifetime. Everything it changes on the pooled object is undone
    /// in <see cref="Cleanup"/>, so the object goes back to the pool as a vanilla tripwire.
    /// </summary>
    public class ClaymoreRig : MonoBehaviour
    {
        private static readonly AccessTools.FieldRef<TripwireSynchronizableObject, TripwireVisual> GrenadeVisualRef =
            AccessTools.FieldRefAccess<TripwireSynchronizableObject, TripwireVisual>("_grenadeVisual");
        private static readonly AccessTools.FieldRef<TripwireSynchronizableObject, Transform> SecondPivotRef =
            AccessTools.FieldRefAccess<TripwireSynchronizableObject, Transform>("_secondStakePivot");

        private static Material _laserMaterial;

        /// <summary>Every claymore currently set up in the world, for explosions to find.</summary>
        public static readonly HashSet<ClaymoreRig> All = new HashSet<ClaymoreRig>();

        // The MON-50's body around its centre: width, height, depth (front to back), in metres.
        private static readonly Vector3 BodySize = new Vector3(0.23f, 0.27f, 0.07f);
        private const float BodyCenterHeight = 0.135f;
        private const float InteractionRadius = 0.22f;

        // The placement animation: the mine settles onto its legs, then its trip lines run out.
        private const float SettleSeconds = 0.35f;
        private const float UnspoolSeconds = 0.6f;

        /// <summary>
        /// Seconds from placement until the trip lines are out and the claymore is live: the server's arming
        /// delay, but never shorter than the placement animation.
        /// </summary>
        public static float ArmingSeconds(ClaymoreSettings settings) =>
            Mathf.Max(settings.Trigger.ArmingDelaySeconds, SettleSeconds + UnspoolSeconds);

        public bool Active { get; private set; }
        public float ArmedAt { get; private set; }
        public bool Armed => Active && Time.time >= ArmedAt;
        public Vector3 ClaymorePosition { get; private set; }
        public Vector3 Facing { get; private set; } = Vector3.forward;
        public Vector3 BodyCenter => ClaymorePosition + Vector3.up * BodyCenterHeight;
        public TripwireSynchronizableObject Tripwire => _tripwire;

        // The tripwire's interaction sphere as the pooled prefab had it, restored on cleanup.
        private Transform _interactionTransform;
        private Vector3 _interactionLocalPosition;
        private Vector3 _interactionCenter;
        private float _interactionRadius;

        private TripwireSynchronizableObject _tripwire;
        private readonly List<GameObject> _spawned = new List<GameObject>();
        private readonly List<Renderer> _hiddenRenderers = new List<Renderer>();
        private readonly List<GameObject> _hiddenObjects = new List<GameObject>();
        private readonly List<LineRenderer> _lasers = new List<LineRenderer>();
        private readonly List<(TripwireProceduralMesh line, Transform peg, Vector3 end)> _wires =
            new List<(TripwireProceduralMesh, Transform, Vector3)>();
        private Coroutine _lifetime;
        private Coroutine _cone;
        private Coroutine _lineWatch;
        // Every trip line (wire or beam), end to end, for the host's own crossing check (see WatchLines).
        private readonly List<(Vector3 a, Vector3 b)> _tripSegments = new List<(Vector3, Vector3)>();
        private readonly Dictionary<Player, Vector3> _lastFeet = new Dictionary<Player, Vector3>();
        private CapsuleCollider _lineBallistic;
        private bool _lineBallisticWasEnabled;
        private Coroutine _deploy;
        // The vanilla line's Width, restored on cleanup: the pooled tripwire is shared with vanilla grenades.
        private TripwireProceduralMesh _widenedLine;
        private LineMeshes.Shape _lineShape;

        public static ClaymoreRig ActiveOn(TripwireSynchronizableObject tripwire)
        {
            if (tripwire == null) return null;
            var rig = tripwire.GetComponent<ClaymoreRig>();
            return rig != null && rig.Active ? rig : null;
        }

        public void Setup(TripwireSynchronizableObject tripwire)
        {
            Cleanup();
            _tripwire = tripwire;
            Active = true;
            All.Add(this);

            var settings = ClaymoreSettings.Current;
            ClaymorePosition = tripwire.ToPosition;
            Facing = TripLineFan.Horizontal(tripwire.FromPosition - tripwire.ToPosition, Vector3.forward);
            ArmedAt = Time.time + ArmingSeconds(settings);

            bool laser = settings.Trigger.IsLaser;
            bool mainVisible = TripLineFan.MainLineVisible(settings);
            Transform claymorePivot = SecondPivotRef(tripwire) != null ? SecondPivotRef(tripwire) : tripwire._secondStake.transform;

            // Only the wires are drawn: no stake under the claymore, no peg at the far end of a line.
            Stakes.SetHidden(tripwire._firstStake, true);
            Stakes.SetHidden(tripwire._secondStake, true);
            Stakes.SetHidden(tripwire._firstStakeWireEnd, true);

            // The vanilla line is the main (0°) line.
            if (!mainVisible)
            {
                Hide(tripwire._line != null ? tripwire._line.gameObject : null);
                Hide(tripwire._collisionCollider.gameObject);
                HideRenderers(tripwire._firstStake);
            }
            else if (laser)
            {
                HideRenderers(tripwire._firstStake);
                HideRenderers(tripwire._line != null ? tripwire._line.gameObject : null);
                AddLaser(TripLineFan.LaserOrigin(ClaymorePosition, Facing), TripLineFan.LaserEnd(tripwire.FromPosition));
                _tripSegments.Add((TripLineFan.LaserOrigin(ClaymorePosition, Facing), TripLineFan.LaserEnd(tripwire.FromPosition)));
            }
            else if (tripwire._line != null)
            {
                // The wire ends in the ground (or a wall), not at the hidden stake: move its trip collider to match.
                _widenedLine = tripwire._line;
                _lineShape = LineMeshes.Shape.Of(tripwire._line);
                LineMeshes.SetWidth(tripwire._line, LineMeshes.ClaymoreWidthScale);
                Vector3 end = TripLineFan.WireEnd(claymorePivot.position, tripwire.FromPosition, settings.Trigger.TriggerRange);
                _wires.Add((tripwire._line, tripwire._firstStake.transform, end));
                FitCapsule(tripwire._collisionCollider, end, claymorePivot.position);
                _tripSegments.Add((end, claymorePivot.position));
            }

            List<TripLineFan.Line> lines = TripLineFan.Compute(ClaymorePosition, Facing, settings);
            for (int i = 1; i < lines.Count; i++)
            {
                BuildExtraLine(i, lines[i], claymorePivot, laser);
            }

            // Disarm and pick-up both go through the tripwire's interaction sphere (see InteractionPatches).
            if (tripwire._interactionCollider != null)
            {
                if (!settings.Trigger.CanBeDisarmed && !settings.Trigger.CanBePickedUp)
                {
                    Hide(tripwire._interactionCollider.gameObject);
                }
                else
                {
                    CenterInteraction(tripwire._interactionCollider);
                }
            }

            // Shooting a trip line does not set a claymore off (only its body can be shot): the vanilla line's
            // bullet collider is switched off here, and its hit handler is blocked in TripwirePatches.
            if (tripwire._ballisticCapsule != null && tripwire._ballisticCapsule != tripwire._collisionCollider)
            {
                _lineBallistic = tripwire._ballisticCapsule;
                _lineBallisticWasEnabled = _lineBallistic.enabled;
                _lineBallistic.enabled = false;
            }

            if (settings.Trigger.CanBeShot)
            {
                BuildBody();
            }

            // Only the host decides what sets a claymore off: on a Fika client a trigger does nothing.
            if (IsHost())
            {
                if (laser)
                {
                    _cone = StartCoroutine(WatchCone());
                }

                _lineWatch = StartCoroutine(WatchLines());
            }

            // The vanilla timer turns the tripwire back into loot after a while; the claymore uses its own lifetime.
            tripwire.StopInertTimer();
            if (settings.Trigger.LifetimeSeconds > 0f)
            {
                _lifetime = StartCoroutine(Expire(settings.Trigger.LifetimeSeconds));
            }

            _deploy = StartCoroutine(Deploy(claymorePivot));

            if (Plugin.DebugLogging.Value)
            {
                var interaction = tripwire._interactionCollider;
                Plugin.LogDebug($"Claymore {tripwire.ObjectId} set up in {Singleton<GameWorld>.Instance?.GetType().Name}: " +
                                $"placed by {tripwire.PlacerPlayerId}, state {tripwire.TripwireState}, at {ClaymorePosition}, " +
                                $"interaction sphere {(interaction == null ? "missing" : interaction.gameObject.activeInHierarchy && interaction.enabled ? "on" : "off")}");
            }
        }

        private void BuildExtraLine(int index, TripLineFan.Line line, Transform claymorePivot, bool laser)
        {
            var tripwire = _tripwire;
            Vector3 direction = Quaternion.AngleAxis(line.Angle, Vector3.up) * Facing;

            GameObject peg = Instantiate(tripwire._firstStake, tripwire._firstStake.transform.parent);
            peg.name = "ClaymorePeg_" + index;
            peg.transform.SetPositionAndRotation(line.Anchor, Quaternion.LookRotation(direction));
            _spawned.Add(peg);
            Stakes.SetHidden(peg, true);
            // Wires run from their peg to the fuse; lasers run level from the claymore's front face.
            Vector3 from = laser ? TripLineFan.LaserEnd(line.Anchor) : TripLineFan.WireEnd(claymorePivot.position, line.Anchor, ClaymoreSettings.Current.Trigger.TriggerRange);
            Vector3 to = laser ? TripLineFan.LaserOrigin(ClaymorePosition, Facing) : claymorePivot.position;

            if (laser)
            {
                foreach (var r in peg.GetComponentsInChildren<Renderer>(true)) r.enabled = false;
                AddLaser(to, from);
            }
            else if (tripwire._line != null)
            {
                GameObject lineObject = Instantiate(tripwire._line.gameObject, tripwire._line.transform.parent);
                lineObject.name = "ClaymoreLine_" + index;
                _spawned.Add(lineObject);
                var mesh = lineObject.GetComponent<TripwireProceduralMesh>();
                LineMeshes.SetWidth(mesh, LineMeshes.ClaymoreWidthScale);
                mesh.Initialize(isVisualPlacer: false);
                LineMeshes.Rebuild(mesh, from, to, forceRotate: true);
                lineObject.SetActive(true);
                _wires.Add((mesh, peg.transform, from));
            }

            // Trip collider and the shootable wire collider, set up exactly like the vanilla line's.
            GameObject collision = Instantiate(tripwire._collisionCollider.gameObject, tripwire._collisionCollider.transform.parent);
            collision.name = "ClaymoreTrip_" + index;
            _spawned.Add(collision);
            var capsule = collision.GetComponent<CapsuleCollider>();
            FitCapsule(capsule, from, to);
            _tripSegments.Add((from, to));
            // Shooting a trip line does nothing: its bullet collider is switched off, so shots pass through.
            foreach (var ballistic in collision.GetComponentsInChildren<BallisticCollider>(true))
            {
                foreach (var shootable in ballistic.GetComponents<Collider>())
                {
                    if (shootable != capsule) shootable.enabled = false;
                }
            }

            collision.SetActive(true);
        }

        /// <summary>Lays a trip capsule along a line, the way the vanilla tripwire lays its own.</summary>
        private static void FitCapsule(CapsuleCollider capsule, Vector3 from, Vector3 to)
        {
            if (capsule == null) return;
            capsule.center = Vector3.zero;
            capsule.height = Vector3.Distance(from, to);
            capsule.transform.SetPositionAndRotation((from + to) / 2f, Quaternion.FromToRotation(Vector3.right, to - from));
        }

        /// <summary>Puts the interaction sphere around the claymore's body, so looking at it offers the actions.</summary>
        private void CenterInteraction(SphereCollider sphere)
        {
            _interactionTransform = sphere.transform;
            _interactionLocalPosition = _interactionTransform.localPosition;
            _interactionCenter = sphere.center;
            _interactionRadius = sphere.radius;

            _interactionTransform.position = BodyCenter;
            sphere.center = Vector3.zero;
            Vector3 scale = _interactionTransform.lossyScale;
            float largest = Mathf.Max(Mathf.Abs(scale.x), Mathf.Abs(scale.y), Mathf.Abs(scale.z));
            sphere.radius = InteractionRadius / Mathf.Max(largest, 1e-4f);
        }

        /// <summary>
        /// A shootable box over the claymore's body, with the tripwire's own ballistic settings and network id,
        /// so a hit (or a fragment) sets it off like shooting the wire, and Fika resolves it to the same tripwire.
        /// </summary>
        private void BuildBody()
        {
            BallisticCollider wire = _tripwire._ballisticCollider;
            if (wire == null) return;

            var body = new GameObject("ClaymoreBody");
            body.SetActive(false);
            body.layer = wire.gameObject.layer;
            body.transform.SetParent(_tripwire.transform, true);
            body.transform.SetPositionAndRotation(BodyCenter, Quaternion.LookRotation(Facing, Vector3.up));
            body.transform.localScale = Vector3.one;
            var box = body.AddComponent<BoxCollider>();
            Vector3 scale = body.transform.lossyScale;
            box.size = new Vector3(BodySize.x / Mathf.Abs(scale.x), BodySize.y / Mathf.Abs(scale.y), BodySize.z / Mathf.Abs(scale.z));
            var ballistic = body.AddComponent<BallisticCollider>();
            ballistic.TakeSettingsFrom(wire);
            ballistic.HitType = EFT.NetworkPackets.EHitType.Tripwire;
            ballistic.NetId = wire.NetId;
            ballistic.OnHitAction += OnBodyShot;
            _spawned.Add(body);
            body.SetActive(true);
        }

        private void OnBodyShot(DamageInfo _)
        {
            TryTrigger();
        }

        private const float ConeCheckInterval = 0.1f;
        private const float ConeMinHalfAngle = 2f;
        // How far above or below the claymore's feet a player's feet can be and still count as in the cone.
        private const float ConeBelow = 0.75f;
        private const float ConeAbove = 1.0f;
        // Line of sight is checked from the beams' origin to this high up a player.
        private const float ConeSightHeight = 0.3f;

        /// <summary>
        /// Laser mode: anyone alive who stands in the wedge between the two beams, within range and in plain sight
        /// of the claymore's front face, sets it off. Walking through a beam still trips it as before.
        /// </summary>
        private IEnumerator WatchCone()
        {
            var wait = new WaitForSeconds(ConeCheckInterval);
            while (Active)
            {
                yield return wait;
                if (!Armed || _tripwire == null || _tripwire.TripwireState != ETripwireState.Wait || !Singleton<GameWorld>.Instantiated)
                {
                    continue;
                }

                List<Player> players = Singleton<GameWorld>.Instance.AllAlivePlayersList;
                for (int i = players.Count - 1; i >= 0; i--)
                {
                    Player player = players[i];
                    if (player == null || !player.HealthController.IsAlive || !InCone(player.Position)) continue;

                    if (TryTrigger())
                    {
                        Plugin.LogDebug($"Claymore set off by {player.Profile?.Nickname ?? "a player"} entering its laser cone");
                    }
                    _cone = null;
                    yield break;
                }
            }
            _cone = null;
        }

        private const float LineCheckInterval = 0.05f;
        // How close to a line a player's feet must come, sideways, to count as standing on it.
        private const float LineTouchRadius = 0.2f;
        // A line counts as touched when it runs this far below or above a player's feet.
        private const float LineBelowFeet = 0.3f;
        private const float LineAboveFeet = 1.0f;

        /// <summary>
        /// Whether this game decides what sets claymores off: offline, or a Fika host (a client's trigger does nothing;
        /// the host's state is synced to it).
        /// </summary>
        internal static bool IsHost()
        {
            return Singleton<GameWorld>.Instantiated && Singleton<GameWorld>.Instance.GetType().Name != "FikaClientGameWorld";
        }

        /// <summary>
        /// On a host, other players' copies are moved by their network updates, not by a character controller, so
        /// walking through a trip line's collider never reaches the vanilla trigger (a headless host has nobody
        /// else). Check them here instead: a player whose feet cross a line, or stand on one, sets it off. The
        /// host's own player and bots still trip lines through the vanilla collider.
        /// </summary>
        private IEnumerator WatchLines()
        {
            var wait = new WaitForSeconds(LineCheckInterval);
            while (Active)
            {
                yield return wait;
                if (_tripwire == null || _tripwire.TripwireState != ETripwireState.Wait || !Singleton<GameWorld>.Instantiated)
                {
                    continue;
                }

                List<Player> players = Singleton<GameWorld>.Instance.AllAlivePlayersList;
                for (int i = players.Count - 1; i >= 0; i--)
                {
                    Player player = players[i];
                    if (player == null || player.IsYourPlayer || player.IsAI || !player.HealthController.IsAlive) continue;

                    Vector3 feet = player.Position;
                    Vector3 last = _lastFeet.TryGetValue(player, out Vector3 previous) ? previous : feet;
                    _lastFeet[player] = feet;
                    if (!Armed) continue;

                    foreach (var segment in _tripSegments)
                    {
                        if (!Crosses(segment.a, segment.b, last, feet)) continue;
                        if (TryTrigger())
                        {
                            Plugin.LogDebug($"Claymore set off by {player.Profile?.Nickname ?? "a player"} walking into a trip line");
                        }
                        _lineWatch = null;
                        yield break;
                    }
                }
            }
            _lineWatch = null;
        }

        /// <summary>Whether feet moving from <paramref name="from"/> to <paramref name="to"/> crossed or now stand on line a-b.</summary>
        private static bool Crosses(Vector3 a, Vector3 b, Vector3 from, Vector3 to)
        {
            Vector2 a2 = new Vector2(a.x, a.z), b2 = new Vector2(b.x, b.z);
            Vector2 p2 = new Vector2(from.x, from.z), q2 = new Vector2(to.x, to.z);

            // Stepped across it since the last check.
            Vector2 line = b2 - a2, step = q2 - p2;
            float denominator = line.x * step.y - line.y * step.x;
            if (Mathf.Abs(denominator) > 1e-6f)
            {
                Vector2 offset = p2 - a2;
                float t = (offset.x * step.y - offset.y * step.x) / denominator;
                float s = (offset.x * line.y - offset.y * line.x) / denominator;
                if (t >= 0f && t <= 1f && s >= 0f && s <= 1f &&
                    HeightTouches(Mathf.Lerp(a.y, b.y, t), Mathf.Lerp(from.y, to.y, s)))
                {
                    return true;
                }
            }

            // Standing on it now.
            float along = line.sqrMagnitude > 1e-6f ? Mathf.Clamp01(Vector2.Dot(q2 - a2, line) / line.sqrMagnitude) : 0f;
            Vector2 nearest = a2 + line * along;
            return (q2 - nearest).magnitude <= LineTouchRadius && HeightTouches(Mathf.Lerp(a.y, b.y, along), to.y);
        }

        private static bool HeightTouches(float lineY, float feetY)
        {
            float above = lineY - feetY;
            return above >= -LineBelowFeet && above <= LineAboveFeet;
        }

        public bool InCone(Vector3 feet)
        {
            var trigger = ClaymoreSettings.Current.Trigger;
            float height = feet.y - ClaymorePosition.y;
            if (height < -ConeBelow || height > ConeAbove) return false;

            Vector3 flat = feet - ClaymorePosition;
            flat.y = 0f;
            float distance = flat.magnitude;
            if (distance < 0.05f || distance > trigger.TriggerRange) return false;
            if (Vector3.Angle(Facing, flat) > Mathf.Max(trigger.TripLineSpreadDegrees / 2f, ConeMinHalfAngle)) return false;

            Vector3 origin = TripLineFan.LaserOrigin(ClaymorePosition, Facing);
            return !Physics.Linecast(origin, feet + Vector3.up * ConeSightHeight,
                LayersMaskController.TripwireCheckLayerMaskNoPlayer, QueryTriggerInteraction.Ignore);
        }

        /// <summary>Sets the claymore off (a shot line or body, a nearby explosion) if it is armed and waiting.</summary>
        public bool TryTrigger()
        {
            if (!Armed || _tripwire == null || _tripwire.TripwireState != ETripwireState.Wait) return false;
            Singleton<GameWorld>.Instance.TriggerTripwire(_tripwire);
            return true;
        }

        private void AddLaser(Vector3 from, Vector3 to)
        {
            var settings = ClaymoreSettings.Current;
            var go = new GameObject("ClaymoreLaser");
            go.transform.SetParent(_tripwire.transform, false);
            _spawned.Add(go);
            var laser = go.AddComponent<LineRenderer>();
            laser.useWorldSpace = true;
            laser.positionCount = 2;
            laser.SetPosition(0, from);
            laser.SetPosition(1, to);
            laser.startWidth = settings.Trigger.LaserWidth;
            laser.endWidth = settings.Trigger.LaserWidth * 0.7f;
            laser.numCapVertices = 2;
            laser.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            laser.receiveShadows = false;
            laser.sharedMaterial = LaserMaterial(_tripwire._line != null ? _tripwire._line.GetComponent<Renderer>() : null);
            Color color = settings.LaserColor;
            laser.startColor = color;
            laser.endColor = new Color(color.r, color.g, color.b, color.a * 0.6f);
            _lasers.Add(laser);
        }

        private static Material LaserMaterial(Renderer wireRenderer)
        {
            if (_laserMaterial != null) return _laserMaterial;
            Shader shader = null;
            foreach (string name in new[] { "Sprites/Default", "Legacy Shaders/Particles/Alpha Blended", "Unlit/Transparent", "UI/Default" })
            {
                shader = Shader.Find(name);
                if (shader != null) break;
            }

            if (shader != null)
            {
                _laserMaterial = new Material(shader) { name = "ClaymoreLaser", renderQueue = 3100 };
            }
            else if (wireRenderer != null && wireRenderer.sharedMaterial != null)
            {
                // No unlit shader in this build: fall back to the wire's own material.
                _laserMaterial = new Material(wireRenderer.sharedMaterial) { name = "ClaymoreLaser" };
                Plugin.Log.LogWarning("No transparent shader found for the claymore lasers; using the wire material.");
            }

            return _laserMaterial;
        }

        /// <summary>
        /// The placement animation in the world: the mine settles onto its legs, then, once the arming delay has
        /// nearly passed, the trip lines run out from the fuse to their ends (or the lasers fade in), reaching
        /// them just as the claymore arms.
        /// </summary>
        private IEnumerator Deploy(Transform claymorePivot)
        {
            TripwireVisual visual = GrenadeVisualRef(_tripwire);
            Transform body = visual != null ? visual.transform : null;
            Vector3 restLocal = body != null ? body.localPosition : Vector3.zero;
            Quaternion restRotation = body != null ? body.localRotation : Quaternion.identity;
            Color[] laserColors = new Color[_lasers.Count];
            for (int i = 0; i < _lasers.Count; i++)
            {
                laserColors[i] = _lasers[i].startColor;
                _lasers[i].enabled = false;
            }

            foreach (var wire in _wires)
            {
                wire.line.gameObject.SetActive(false);
            }

            const float settle = SettleSeconds;
            for (float t = 0f; t < settle && body != null; t += Time.deltaTime)
            {
                float k = t / settle;
                float drop = (1f - k) * (1f - k) * 0.06f;
                float rock = Mathf.Sin(k * Mathf.PI * 2.5f) * (1f - k) * 6f;
                body.localPosition = restLocal + Vector3.up * drop;
                body.localRotation = restRotation * Quaternion.Euler(rock, 0f, 0f);
                yield return null;
            }

            if (body != null)
            {
                body.localPosition = restLocal;
                body.localRotation = restRotation;
            }

            const float unspool = UnspoolSeconds;
            while (Time.time < ArmedAt - unspool)
            {
                yield return null;
            }

            Vector3 fuse = claymorePivot.position;
            foreach (var wire in _wires) wire.line.gameObject.SetActive(true);
            foreach (var laser in _lasers) laser.enabled = true;
            for (float t = 0f; t < unspool; t += Time.deltaTime)
            {
                float k = Mathf.SmoothStep(0f, 1f, t / unspool);
                foreach (var wire in _wires)
                {
                    LineMeshes.Rebuild(wire.line, fuse, Vector3.Lerp(fuse, wire.end, Mathf.Max(k, 0.02f)), forceRotate: true);
                }

                for (int i = 0; i < _lasers.Count; i++)
                {
                    Color c = laserColors[i];
                    _lasers[i].startColor = new Color(c.r, c.g, c.b, c.a * k);
                    _lasers[i].endColor = new Color(c.r, c.g, c.b, c.a * 0.6f * k);
                }

                yield return null;
            }

            for (int i = 0; i < _wires.Count; i++)
            {
                var wire = _wires[i];
                LineMeshes.Rebuild(wire.line, wire.end, fuse, forceRotate: true);
            }

            for (int i = 0; i < _lasers.Count; i++)
            {
                _lasers[i].startColor = laserColors[i];
                _lasers[i].endColor = new Color(laserColors[i].r, laserColors[i].g, laserColors[i].b, laserColors[i].a * 0.6f);
            }

            _deploy = null;
        }

        private IEnumerator Expire(float seconds)
        {
            yield return new WaitForSeconds(seconds);
            _lifetime = null;
            if (_tripwire != null && _tripwire.TripwireState == ETripwireState.Wait)
            {
                Singleton<GameWorld>.Instance.DeActivateTripwire(_tripwire);
            }
        }

        private static int StableHash(string text)
        {
            unchecked
            {
                int hash = (int)2166136261;
                foreach (char c in text) hash = (hash ^ c) * 16777619;
                return hash;
            }
        }

        /// <summary>Hides the extra lines once the claymore fires or is disarmed (the vanilla parts hide themselves).</summary>
        public void HideExtras()
        {
            if (_cone != null)
            {
                StopCoroutine(_cone);
                _cone = null;
            }

            if (_lineWatch != null)
            {
                StopCoroutine(_lineWatch);
                _lineWatch = null;
            }

            if (_deploy != null)
            {
                StopCoroutine(_deploy);
                _deploy = null;
            }

            foreach (var go in _spawned)
            {
                if (go != null) go.SetActive(false);
            }
        }

        public void Cleanup()
        {
            if (_deploy != null) StopCoroutine(_deploy);
            if (_lifetime != null) StopCoroutine(_lifetime);
            if (_cone != null) StopCoroutine(_cone);
            _cone = null;
            if (_lineWatch != null) StopCoroutine(_lineWatch);
            _lineWatch = null;
            if (_lineBallistic != null)
            {
                _lineBallistic.enabled = _lineBallisticWasEnabled;
                _lineBallistic = null;
            }
            if (_tripwire != null)
            {
                LineMeshes.Invalidate(_tripwire._line);
                Stakes.SetHidden(_tripwire._firstStake, false);
                Stakes.SetHidden(_tripwire._secondStake, false);
                Stakes.SetHidden(_tripwire._firstStakeWireEnd, false);
            }
            _deploy = null;
            _lifetime = null;
            All.Remove(this);
            if (_interactionTransform != null)
            {
                _interactionTransform.localPosition = _interactionLocalPosition;
                var sphere = _interactionTransform.GetComponent<SphereCollider>();
                if (sphere != null)
                {
                    sphere.center = _interactionCenter;
                    sphere.radius = _interactionRadius;
                }
                _interactionTransform = null;
            }
            foreach (var go in _spawned)
            {
                if (go != null) Destroy(go);
            }

            foreach (var r in _hiddenRenderers)
            {
                if (r != null) r.enabled = true;
            }

            foreach (var go in _hiddenObjects)
            {
                if (go != null) go.SetActive(true);
            }

            if (_widenedLine != null)
            {
                _lineShape.Restore(_widenedLine);
                _widenedLine = null;
            }

            _spawned.Clear();
            _hiddenRenderers.Clear();
            _hiddenObjects.Clear();
            _lasers.Clear();
            _wires.Clear();
            _tripSegments.Clear();
            _lastFeet.Clear();
            Active = false;
            _tripwire = null;
        }

        private void OnDestroy()
        {
            All.Remove(this);
        }

        private void Hide(GameObject go)
        {
            if (go == null || !go.activeSelf) return;
            go.SetActive(false);
            _hiddenObjects.Add(go);
        }

        private void HideRenderers(GameObject root)
        {
            if (root == null) return;
            foreach (var r in root.GetComponentsInChildren<Renderer>(true))
            {
                if (!r.enabled) continue;
                r.enabled = false;
                _hiddenRenderers.Add(r);
            }
        }
    }
}
