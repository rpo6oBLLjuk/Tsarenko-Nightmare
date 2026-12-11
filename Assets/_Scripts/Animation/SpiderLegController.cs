using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Animations.Rigging;
using UnityEngine.Serialization;

/// <summary>
/// Moves existing IK targets, not the character or its bones. The master must be
/// an independent control transform, such as IK/SpiderMaster, not an animated bone.
/// </summary>
[DisallowMultipleComponent]
[DefaultExecutionOrder(100)]
[AddComponentMenu("Nightmare/Spider Leg Controller")]
public sealed class SpiderLegController : MonoBehaviour
{
    [Serializable]
    public sealed class LegGroup
    {
        public List<TwoBoneIKConstraint> legs = new List<TwoBoneIKConstraint>();
    }

    // Read the old flat list without exposing numeric group assignments in the Inspector.
    [Serializable]
    private sealed class LegacyLeg
    {
        public TwoBoneIKConstraint ik = null;
        public int stepGroup = 0;
    }

    [Header("References")]
    [Tooltip("Independent head/body control. Its starting pose defines the resting stance.")]
    [SerializeField] private Transform master;
    [Tooltip("Colliders below this transform are ignored by ground probes.")]
    [SerializeField] private Transform selfCollisionRoot;
    [Tooltip("Groups take turns in list order. Legs inside a group step together. Empty groups are ignored.")]
    [SerializeField] private List<LegGroup> legGroups = new List<LegGroup>();
    [FormerlySerializedAs("legs")]
    [SerializeField, HideInInspector] private LegacyLeg[] legacyLegs = Array.Empty<LegacyLeg>();

    [Header("Ground (world-space meters)")]
    [SerializeField] private LayerMask groundLayers = Physics.DefaultRaycastLayers;
    [Min(0.01f)] [SerializeField] private float probeHeight = 1.25f;
    [Min(0.01f)] [SerializeField] private float probeDepth = 2f;
    [Tooltip("Search radius beside a foot in the current surface plane, including ledges. Zero uses only a ray.")]
    [Min(0f)] [SerializeField] private float footRadius = 0.1f;
    [Tooltip("Maximum surface angle relative to the spider's up axis, including during wall transitions.")]
    [Range(0f, 85f)] [SerializeField] private float maxGroundAngle = 65f;
    [Min(0f)] [SerializeField] private float footOffset = 0.015f;

    [Header("Gait")]
    [Tooltip("Distance the body can travel before a planted foot needs a step. Also limits travel during a full group cycle.")]
    [Min(0.01f)] [SerializeField] private float stepDistance = 0.25f;
    [Tooltip("Maximum time for one group's step. Steps automatically speed up with body movement and the number of groups.")]
    [Min(0.01f)] [SerializeField] private float stepDuration = 0.22f;
    [Min(0f)] [SerializeField] private float stepHeight = 0.15f;

    [Header("Evaluation")]
    [Tooltip("Enabled: move IK targets in LateUpdate. Disabled: move them in Update, before normal Animator evaluation.")]
    [SerializeField] private bool useLateUpdate = false;

    [Header("Gizmos")]
    [Tooltip("Show debug gizmos while this controller is selected.")]
    [SerializeField] private bool drawGizmos = true;
    [Tooltip("Show resting positions, current foot targets and landing points.")]
    [SerializeField] private bool drawTargetPoints = true;
    [Tooltip("Show the ground search radius and the distance that triggers a step.")]
    [SerializeField] private bool drawRadius = true;
    [Tooltip("Show arrows for ground probes, steps towards landing points and body movement.")]
    [SerializeField] private bool drawDirections = true;

    private sealed class LegState
    {
        public Transform target;
        public Transform hint;
        public Vector3 homeLocal;
        public Vector3 hintLocal;
        public Vector3 hipLocal;
        public float reach;
        public Vector3 footPosition;
        public Contact planted;
        public Contact landing;
        public Contact candidate;
        public Contact takeoff;
        public Vector3 takeoffPosition;
        public Vector3 previousHomePosition;
        public Vector3 previousSupportPosition;
        public Vector3 velocity;
        public bool hasCandidate;
        public bool stepping;
    }

    // Keep contacts in the collider's local space so planted feet follow platforms.
    private struct Contact
    {
        public Collider collider;
        public Vector3 localPoint;
        public Vector3 localNormal;

        public bool IsValid => collider != null && collider.enabled && collider.gameObject.activeInHierarchy;
        public Vector3 Point => collider.transform.TransformPoint(localPoint);
        public Vector3 Normal => collider.transform.TransformDirection(localNormal).normalized;
    }

    private const float GizmoPointRadius = 0.035f;

    private readonly RaycastHit[] hits = new RaycastHit[32];
    private readonly RaycastHit[] sphereHits = new RaycastHit[32];
    private Animator animator;
    private PlayerController movementController;
    private LegState[] states;
    private LegState[][] groups;
    private Vector3 previousMasterPosition;
    private float maxLegReach;
    private int activeGroup = -1;
    private int nextGroupIndex;
    private float stepProgress;
    private bool replantOnNextTick;
    private bool initializationFailed;

    public bool IsInitialized => states != null;
    public int SteppingLegCount { get; private set; }
    private Vector3 SurfaceUp => movementController != null ? movementController.SurfaceUp
        : master != null ? master.up : transform.up;

    private void Reset()
    {
        FindIKLegs();
    }

    private void OnValidate()
    {
        MigrateLegacyLegs();
    }

    private void MigrateLegacyLegs()
    {
        if (legacyLegs == null || legacyLegs.Length == 0)
            return;

        if (legGroups == null || legGroups.Count == 0)
        {
            var migratedGroups = new SortedDictionary<int, LegGroup>();
            foreach (var leg in legacyLegs)
            {
                if (leg == null)
                    continue;
                var groupIndex = Mathf.Max(0, leg.stepGroup);
                if (!migratedGroups.TryGetValue(groupIndex, out var group))
                {
                    group = new LegGroup();
                    migratedGroups.Add(groupIndex, group);
                }
                group.legs.Add(leg.ik);
            }
            legGroups = new List<LegGroup>(migratedGroups.Values);
        }
        legacyLegs = Array.Empty<LegacyLeg>();
    }

    private void OnEnable()
    {
        initializationFailed = false;
        replantOnNextTick = true;
    }

    private void Start()
    {
        // Capture authored offsets before the first movement/animation update.
        EnsureInitialized();
    }

    private void Update()
    {
        if (!useLateUpdate)
            Simulate(FrameDeltaTime());
    }

    private void LateUpdate()
    {
        if (useLateUpdate)
            Simulate(FrameDeltaTime());
    }

    private float FrameDeltaTime()
    {
        return animator != null && animator.updateMode == AnimatorUpdateMode.UnscaledTime
            ? Time.unscaledDeltaTime : Time.deltaTime;
    }

    /// <summary>Finds existing constraints; never reparents or rebuilds the rig.</summary>
    [ContextMenu("Find IK legs")]
    public void FindIKLegs()
    {
        if (Application.isPlaying && IsInitialized)
            return;

        var root = ResolveReferences();

        var constraints = root.GetComponentsInChildren<TwoBoneIKConstraint>(true);
        Array.Sort(constraints, (first, second) => LegIndex(first.name).CompareTo(LegIndex(second.name)));
        legGroups = new List<LegGroup>(constraints.Length);
        for (var index = 0; index < constraints.Length; index++)
            legGroups.Add(new LegGroup { legs = new List<TwoBoneIKConstraint> { constraints[index] } });
        legacyLegs = Array.Empty<LegacyLeg>();
    }

    private Transform ResolveReferences()
    {
        if (movementController == null)
            movementController = GetComponentInParent<PlayerController>();
        if (animator == null)
            animator = GetComponentInParent<Animator>() ?? GetComponentInChildren<Animator>();
        var root = animator != null ? animator.transform : transform;
        if (selfCollisionRoot == null)
            selfCollisionRoot = root;
        if (master == null)
        {
            foreach (var child in root.GetComponentsInChildren<Transform>(true))
                if (child.name == "SpiderMaster")
                {
                    master = child;
                    break;
                }
        }

        return root;
    }

    private static int LegIndex(string name)
    {
        var separator = name.LastIndexOf('_');
        return separator >= 0 && int.TryParse(name.Substring(separator + 1), out var number)
            ? number : int.MaxValue;
    }

    private bool EnsureInitialized()
    {
        if (states != null)
            return master != null;
        if (initializationFailed)
            return false;
        ResolveReferences();
        MigrateLegacyLegs();
        if (legGroups == null || legGroups.Count == 0)
            FindIKLegs();
        if (master == null)
            return FailInitialization("Assign SpiderMaster.");

        var targets = new HashSet<Transform>();
        var result = new List<LegState>();
        var groupedResult = new List<LegState[]>();
        for (var groupIndex = 0; groupIndex < legGroups.Count; groupIndex++)
        {
            var group = legGroups[groupIndex];
            if (group == null || group.legs == null || group.legs.Count == 0)
                continue;

            var groupStates = new LegState[group.legs.Count];
            for (var legIndex = 0; legIndex < group.legs.Count; legIndex++)
            {
                var ik = group.legs[legIndex];
                var label = $"Group {groupIndex}, leg {legIndex}";
                if (ik == null || !ik.IsValid())
                    return FailInitialization($"{label}: assign a valid Root / Mid / Tip / Target chain.");
                var data = ik.data;
                if (!targets.Add(data.target) || data.target.IsChildOf(data.root) || data.target.IsChildOf(master) || master.IsChildOf(data.root))
                    return FailInitialization($"{label}: targets must be unique and outside the leg skeleton; master must be independent.");
                var reach = Vector3.Distance(data.root.position, data.mid.position) + Vector3.Distance(data.mid.position, data.tip.position);
                if (reach < 0.001f || (data.hint != null && data.hint.IsChildOf(data.root)))
                    return FailInitialization($"{label}: zero-length chain or Hint inside the leg skeleton.");
                var state = new LegState
                {
                    target = data.target,
                    hint = data.hint,
                    homeLocal = master.InverseTransformPoint(data.target.position),
                    hintLocal = data.hint != null ? master.InverseTransformPoint(data.hint.position) : Vector3.zero,
                    hipLocal = master.InverseTransformPoint(data.root.position),
                    reach = reach,
                    footPosition = data.target.position
                };
                groupStates[legIndex] = state;
                result.Add(state);
            }
            groupedResult.Add(groupStates);
        }
        if (result.Count == 0)
            return FailInitialization("Assign at least one IK leg inside a group (Find IK legs).");

        states = result.ToArray();
        groups = groupedResult.ToArray();
        foreach (var state in states)
            maxLegReach = Mathf.Max(maxLegReach, state.reach);
        ResetFootPlacement();
        return true;
    }

    private bool FailInitialization(string message)
    {
        initializationFailed = true;
        Debug.LogError($"{nameof(SpiderLegController)}: {message}", this);
        return false;
    }

    /// <summary>Replants using the original stance, including after a teleport. Does not recapture offsets.</summary>
    [ContextMenu("Reset foot placement (Play Mode)")]
    public void ResetFootPlacement()
    {
        if (states == null)
        {
            initializationFailed = false;
            EnsureInitialized();
            return;
        }
        if (master == null)
            return;

        foreach (var state in states)
        {
            var home = master.TransformPoint(state.homeLocal);
            state.planted = TryFindGround(home, state, out var contact) ? contact : default;
            state.footPosition = state.planted.IsValid ? FootPoint(state.planted) : home;
            state.stepping = false;
            state.hasCandidate = false;
            state.velocity = Vector3.zero;
            RecordMotionReference(state);
            ApplyTargets(state);
        }
        previousMasterPosition = master.position;
        activeGroup = -1;
        nextGroupIndex = 0;
        stepProgress = 0f;
        SteppingLegCount = 0;
        replantOnNextTick = false;
    }

    private void Simulate(float deltaTime)
    {
        if (!float.IsFinite(deltaTime) || deltaTime <= 0f || !EnsureInitialized())
            return;
        // A displacement larger than the legs can span is a teleport, not a stride.
        if (replantOnNextTick || (master.position - previousMasterPosition).sqrMagnitude > maxLegReach * maxLegReach * 4f)
            ResetFootPlacement();

        previousMasterPosition = master.position;
        var maxSpeed = 0f;
        foreach (var state in states)
        {
            if (state.target == null)
                continue;

            var home = master.TransformPoint(state.homeLocal);
            var support = state.stepping ? state.takeoff : state.planted;
            var supportMovement = support.IsValid ? FootPoint(support) - state.previousSupportPosition : Vector3.zero;
            // Home motion includes turns. Riding a platform alone must not trigger walking.
            state.velocity = Vector3.ProjectOnPlane(home - state.previousHomePosition - supportMovement, SurfaceUp) / deltaTime;
            maxSpeed = Mathf.Max(maxSpeed, state.velocity.magnitude);
            if (!state.stepping && state.planted.IsValid)
                state.footPosition = FootPoint(state.planted);
        }

        var stride = Mathf.Max(0.01f, stepDistance);
        var duration = Mathf.Max(0.01f, stepDuration);
        if (maxSpeed > 0f)
            duration = Mathf.Min(duration, stride / maxSpeed / groups.Length);

        // Place feet ahead by half a cycle's travel, using the same distance budget as the cadence.
        var leadTime = duration * groups.Length * 0.5f;
        foreach (var state in states)
        {
            state.hasCandidate = false;
            if (state.target == null)
                continue;

            var home = master.TransformPoint(state.homeLocal);
            var lead = Vector3.ClampMagnitude(state.velocity * leadTime, stride * 0.5f);
            state.hasCandidate = TryFindGround(home + lead, state, out state.candidate) ||
                (lead.sqrMagnitude > 0f && TryFindGround(home, state, out state.candidate));
            if (state.stepping && state.hasCandidate)
                state.landing = state.candidate;
        }

        // Carry unused frame time into the next group, even when a whole cycle fits in one frame.
        var remainingTime = deltaTime;
        for (var iteration = 0; iteration <= groups.Length && remainingTime > 0f; iteration++)
        {
            if (activeGroup < 0 && !TryStartGroup(stride))
                break;

            var timeToFinish = (1f - stepProgress) * duration;
            var time = Mathf.Min(remainingTime, timeToFinish);
            stepProgress = remainingTime >= timeToFinish ? 1f : stepProgress + time / duration;
            AdvanceGroup();
            remainingTime = Mathf.Max(0f, remainingTime - time);
            if (SteppingLegCount > 0)
                break;

            nextGroupIndex = (activeGroup + 1) % groups.Length;
            activeGroup = -1;
        }

        // World positions are rewritten even if an ancestor of LegTargets moves.
        // Hints follow the body, while planted foot targets stay on the ground.
        foreach (var state in states)
        {
            ApplyTargets(state);
            RecordMotionReference(state);
        }
    }

    private bool TryStartGroup(float stride)
    {
        var group = -1;
        for (var offset = 0; offset < groups.Length; offset++)
        {
            var index = (nextGroupIndex + offset) % groups.Length;
            if (!GroupNeedsStep(index, stride))
                continue;

            group = index;
            break;
        }
        if (group < 0)
            return false;

        SteppingLegCount = 0;
        stepProgress = 0f;
        foreach (var state in groups[group])
        {
            if (state.target == null || !state.hasCandidate)
                continue;
            state.takeoff = state.planted;
            state.takeoffPosition = state.footPosition;
            state.landing = state.candidate;
            state.stepping = true;
            SteppingLegCount++;
        }
        activeGroup = group;
        return true;
    }

    private bool GroupNeedsStep(int group, float stride)
    {
        foreach (var state in groups[group])
        {
            if (state.target == null || !state.hasCandidate)
                continue;
            var reach = state.reach * 0.99f;
            if (!state.planted.IsValid ||
                (state.footPosition - FootPoint(state.candidate)).sqrMagnitude > stride * stride ||
                Vector3.Dot(state.planted.Normal, SurfaceUp) < Mathf.Cos(maxGroundAngle * Mathf.Deg2Rad) ||
                (state.footPosition - master.TransformPoint(state.hipLocal)).sqrMagnitude > reach * reach)
                return true;
        }
        return false;
    }

    private void AdvanceGroup()
    {
        SteppingLegCount = 0;
        foreach (var state in groups[activeGroup])
        {
            if (!state.stepping)
                continue;
            // Never finish a step on a collider that disappeared during the swing.
            if (state.target == null || !state.landing.IsValid)
            {
                state.planted = state.takeoff;
                state.footPosition = state.planted.IsValid ? FootPoint(state.planted) : state.takeoffPosition;
                state.stepping = false;
                continue;
            }
            var t = stepProgress;
            var start = state.takeoff.IsValid ? FootPoint(state.takeoff) : state.takeoffPosition;
            state.footPosition = Vector3.Lerp(start, FootPoint(state.landing), t * t * (3f - 2f * t))
                + SurfaceUp * (4f * stepHeight * t * (1f - t));
            if (t >= 1f)
            {
                state.planted = state.landing;
                state.stepping = false;
            }
            else
                SteppingLegCount++;
        }
    }

    private void RecordMotionReference(LegState state)
    {
        state.previousHomePosition = master.TransformPoint(state.homeLocal);
        var support = state.stepping ? state.takeoff : state.planted;
        state.previousSupportPosition = support.IsValid ? FootPoint(support) : Vector3.zero;
    }

    private void ApplyTargets(LegState state)
    {
        if (state.target != null)
            state.target.position = state.footPosition;
        if (state.hint != null)
            state.hint.position = master.TransformPoint(state.hintLocal);
    }

    private Vector3 FootPoint(Contact contact)
    {
        return contact.Point + contact.Normal * footOffset;
    }

    private bool TryFindGround(Vector3 home, LegState state, out Contact contact)
    {
        var radius = Mathf.Max(0f, footRadius);
        var nearest = float.PositiveInfinity;
        var nearestHit = default(RaycastHit);
        FindGroundAt(home, home, radius, state, ref nearest, ref nearestHit);

        if (radius > 0f)
        {
            var up = SurfaceUp;
            // Start above the probe range so the sphere does not already overlap the ground.
            var origin = home + up * (probeHeight + radius);
            var distance = probeHeight + probeDepth + radius;
            var count = Physics.SphereCastNonAlloc(origin, radius, -up, sphereHits, distance,
                groundLayers, QueryTriggerInteraction.Ignore);
            var results = count == sphereHits.Length
                ? Physics.SphereCastAll(origin, radius, -up, distance, groundLayers, QueryTriggerInteraction.Ignore)
                : sphereHits;
            if (results != sphereHits)
                count = results.Length;

            for (var index = 0; index < count; index++)
            {
                var hit = results[index];
                if (hit.collider == null || hit.distance <= 0f || IsSelfCollider(hit.collider))
                    continue;

                var sample = home + Vector3.ProjectOnPlane(hit.point - home, up);
                FindGroundAt(sample, home, radius, state, ref nearest, ref nearestHit);

                // Sphere casts report a rounded normal at edges. Probe just inside the edge
                // to recover the actual surface normal and keep a wall from becoming a foothold.
                var inward = Vector3.ProjectOnPlane(-hit.normal, up).normalized;
                if (inward.sqrMagnitude > 0f)
                {
                    sample += inward * Mathf.Min(0.002f, radius * 0.02f);
                    FindGroundAt(sample, home, radius, state, ref nearest, ref nearestHit);
                }
            }
        }

        contact = default;
        if (nearestHit.collider == null)
            return false;
        contact = new Contact
        {
            collider = nearestHit.collider,
            localPoint = nearestHit.collider.transform.InverseTransformPoint(nearestHit.point),
            localNormal = nearestHit.collider.transform.InverseTransformDirection(nearestHit.normal)
        };
        return true;
    }

    private void FindGroundAt(Vector3 sample, Vector3 home, float radius, LegState state,
        ref float nearest, ref RaycastHit nearestHit)
    {
        var up = SurfaceUp;
        if (Vector3.ProjectOnPlane(sample - home, up).sqrMagnitude > radius * radius ||
            !TryProbeGround(sample, out var hit))
            return;

        // Check the first surface along each ray; never look through a steep or unreachable obstacle.
        var point = hit.point + hit.normal * footOffset;
        var distance = (point - home).sqrMagnitude;
        var reach = state.reach * 0.99f;
        if (distance >= nearest ||
            Vector3.Dot(hit.normal, up) < Mathf.Cos(maxGroundAngle * Mathf.Deg2Rad) ||
            (point - master.TransformPoint(state.hipLocal)).sqrMagnitude > reach * reach)
            return;

        nearest = distance;
        nearestHit = hit;
    }

    private bool TryProbeGround(Vector3 home, out RaycastHit nearestHit)
    {
        var up = SurfaceUp;
        var ray = new Ray(home + up * probeHeight, -up);
        var count = Physics.RaycastNonAlloc(ray, hits, probeHeight + probeDepth, groundLayers, QueryTriggerInteraction.Ignore);
        // A crowded character/level must not hide the nearest valid ground behind a full buffer.
        var results = count == hits.Length
            ? Physics.RaycastAll(ray, probeHeight + probeDepth, groundLayers, QueryTriggerInteraction.Ignore) : hits;
        if (results != hits)
            count = results.Length;
        var nearest = float.PositiveInfinity;
        nearestHit = default;
        for (var index = 0; index < count; index++)
        {
            var hit = results[index];
            if (hit.collider == null || hit.distance >= nearest || IsSelfCollider(hit.collider))
                continue;
            nearest = hit.distance;
            nearestHit = hit;
        }
        return nearestHit.collider != null;
    }

    private bool IsSelfCollider(Collider collider)
    {
        return selfCollisionRoot != null && collider.transform.IsChildOf(selfCollisionRoot);
    }

    private void OnDrawGizmosSelected()
    {
        if (!drawGizmos)
            return;

        var previousColor = Gizmos.color;
        if (states != null && master != null)
        {
            foreach (var state in states)
            {
                if (state.target == null)
                    continue;

                var home = master.TransformPoint(state.homeLocal);
                var color = state.stepping ? Color.cyan : state.planted.IsValid ? Color.green : Color.red;
                DrawLegGizmos(home, state.footPosition, color);

                var landing = state.stepping && state.landing.IsValid ? state.landing
                    : state.hasCandidate ? state.candidate : default;
                if (landing.IsValid)
                {
                    var point = FootPoint(landing);
                    Gizmos.color = Color.magenta;
                    if (drawTargetPoints)
                        Gizmos.DrawWireSphere(point, GizmoPointRadius);
                    if (drawDirections)
                        DrawGizmoArrow(state.footPosition, point);
                }
                if (drawDirections)
                {
                    Gizmos.color = Color.blue;
                    DrawGizmoArrow(home, home + Vector3.ClampMagnitude(state.velocity * Mathf.Max(0.01f, stepDuration),
                        Mathf.Max(0.01f, stepDistance)));
                }
            }
        }
        else if (legGroups != null)
        {
            // Preview authored targets without initializing the gait or moving any transforms.
            foreach (var group in legGroups)
            {
                if (group == null || group.legs == null)
                    continue;
                foreach (var ik in group.legs)
                    if (ik != null && ik.data.target != null)
                        DrawLegGizmos(ik.data.target.position, ik.data.target.position, Color.green);
            }
        }
        Gizmos.color = previousColor;
    }

    private void DrawLegGizmos(Vector3 home, Vector3 footPosition, Color footColor)
    {
        if (drawTargetPoints)
        {
            Gizmos.color = Color.yellow;
            Gizmos.DrawWireSphere(home, GizmoPointRadius);
            Gizmos.color = footColor;
            Gizmos.DrawSphere(footPosition, GizmoPointRadius);
        }

        var up = SurfaceUp;
        var right = Vector3.Cross(up, Mathf.Abs(up.y) < 0.99f ? Vector3.up : Vector3.forward).normalized;
        var forward = Vector3.Cross(right, up);
        var top = home + up * probeHeight;
        var bottom = home - up * probeDepth;
        if (drawRadius)
        {
            Gizmos.color = Color.yellow;
            Gizmos.DrawWireSphere(home, Mathf.Max(0f, stepDistance));
            if (footRadius > 0f)
            {
                // The probe cylinder follows the spider's surface frame.
                const int segments = 24;
                var previous = right * footRadius;
                for (var index = 1; index <= segments; index++)
                {
                    var angle = index * (Mathf.PI * 2f / segments);
                    var offset = (right * Mathf.Cos(angle) + forward * Mathf.Sin(angle)) * footRadius;
                    Gizmos.DrawLine(top + previous, top + offset);
                    Gizmos.DrawLine(bottom + previous, bottom + offset);
                    if (index % (segments / 4) == 0)
                        Gizmos.DrawLine(top + offset, bottom + offset);
                    previous = offset;
                }
                Gizmos.color = footColor;
                Gizmos.DrawWireSphere(footPosition, footRadius);
            }
        }
        if (drawDirections)
        {
            Gizmos.color = Color.yellow;
            DrawGizmoArrow(top, bottom);
        }
    }

    private static void DrawGizmoArrow(Vector3 start, Vector3 end)
    {
        var direction = end - start;
        var length = direction.magnitude;
        if (length <= 0.0001f)
            return;

        direction /= length;
        var side = Vector3.Cross(direction, Vector3.up);
        if (side.sqrMagnitude < 0.001f)
            side = Vector3.Cross(direction, Vector3.right);
        side.Normalize();
        var up = Vector3.Cross(direction, side);
        var headLength = Mathf.Min(length * 0.25f, GizmoPointRadius * 2f);
        var headBase = end - direction * headLength;
        var headWidth = headLength * 0.5f;
        Gizmos.DrawLine(start, end);
        Gizmos.DrawLine(end, headBase + side * headWidth);
        Gizmos.DrawLine(end, headBase - side * headWidth);
        Gizmos.DrawLine(end, headBase + up * headWidth);
        Gizmos.DrawLine(end, headBase - up * headWidth);
    }
}
