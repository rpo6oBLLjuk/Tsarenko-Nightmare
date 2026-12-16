using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Animations.Rigging;
using UnityEngine.Serialization;
using Contact = SpiderFootProbe.Contact;

/// <summary>
/// Drives existing Animation Rigging foot targets. Leg groups step together; the
/// spider's transform, Animator and skeleton remain under their existing owners.
/// </summary>
[DisallowMultipleComponent]
[DefaultExecutionOrder(100)]
[AddComponentMenu("Nightmare/Spider Leg Controller")]
public sealed class SpiderLegController : MonoBehaviour
{
    [Serializable]
    public sealed class LegGroup
    {
        [Tooltip("Two Bone IK constraints assigned to this gait group.")]
        public List<TwoBoneIKConstraint> legs = new List<TwoBoneIKConstraint>();
    }

    [Serializable]
    private sealed class LegacyLeg
    {
        public TwoBoneIKConstraint ik = null;
        public int stepGroup = 0;
    }

    [Header("References")]
    [Tooltip("Unanimated SpiderMaster control transform. Its original foot-target layout defines the stance.")]
    [SerializeField] private Transform master;
    [Tooltip("Character root. All its colliders are ignored while searching for footholds.")]
    [SerializeField] private Transform selfCollisionRoot;
    [Tooltip("Each list is a gait group. Its supported legs lift and land together. Put each constraint in one group.")]
    [SerializeField] private List<LegGroup> legGroups = new List<LegGroup>();
    [FormerlySerializedAs("legs")]
    [SerializeField, HideInInspector] private LegacyLeg[] legacyLegs = Array.Empty<LegacyLeg>();

    [Header("Surface probes (world-space units)")]
    [Tooltip("Only colliders on these layers can support a foot. Set these to the same layers used by the surface movement controller.")]
    [SerializeField] private LayerMask groundLayers = Physics.DefaultRaycastLayers;
    [Tooltip("Probe start distance above each desired foot position, measured along Spider Up.")]
    [Min(0.01f)] [SerializeField] private float probeHeight = 1.25f;
    [Tooltip("How far a foot probes below its desired position. Increase for deep gaps, large body offsets or gravity transitions.")]
    [Min(0.01f)] [SerializeField] private float probeDepth = 2f;
    [Tooltip("Sphere-cast radius for finding ledges, narrow surfaces and nearby corners. Zero uses rays and bone sweeps only.")]
    [Min(0f)] [SerializeField] private float footRadius = 0.1f;
    [Tooltip("Distance of the foot target above the contact surface.")]
    [Min(0f)] [SerializeField] private float footOffset = 0.015f;
    [Tooltip("Preferred separation between planted feet and planned landings. A foot keeps its grip if no free spot is reachable.")]
    [Min(0f)] [SerializeField] private float footSpacing = 0.07f;
    [Tooltip("Contact angle relative to SpiderMaster.up. Values above 90 allow gripping the far side of a rim.")]
    [Range(0f, 180f)] [SerializeField] private float maxGroundAngle = 110f;
    [Tooltip("How far beyond a foot's usual stance to look for a nearby wall. Set to zero to disable wall bracing.")]
    [Min(0f)] [SerializeField] private float wallReach = 0.45f;
    [Tooltip("Height above the spider's base at which to brace against an inside corner.")]
    [Min(0f)] [SerializeField] private float wallHeight = 0.55f;
    [Tooltip("How far below an exposed lip to grip its outside face when a foot extends over the edge.")]
    [Min(0f)] [SerializeField] private float edgeGripDepth = 0.22f;
    [Tooltip("Depth of the inward sweeps under the spider for rounded surfaces, steps and narrow ledges.")]
    [Min(0f)] [SerializeField] private float edgeSearchDepth = 0.65f;
    [Tooltip("Additional inward probe samples. Zero is fastest; add samples for sparse surfaces or large gaps.")]
    [Range(0, 8)] [SerializeField] private int edgeSearchSamples = 3;
    [Tooltip("Apply two IK bone-segment obstruction checks before accepting a foothold.")]
    [SerializeField] private bool preventLegsThroughGeometry = true;
    [Tooltip("Maximum fraction of each leg's measured length. Leave a little room for body animation.")]
    [Range(0.5f, 1f)] [SerializeField] private float reachLimit = 0.97f;

    [Header("Gait (world-space units and seconds)")]
    [Tooltip("Number of overlapping groups. One gives a strict sequence. With multiple groups at least one stays planted.")]
    [Min(1)] [SerializeField] private int maxMovingGroups = 2;
    [Tooltip("Distance between the planted point and the next foothold that requests a step.")]
    [Min(0.01f)] [SerializeField] private float stepDistance = 0.34f;
    [Tooltip("Body rotation relative to the support or change of contact normal that requests a step, in degrees.")]
    [Range(1f, 90f)] [SerializeField] private float stepAngle = 20f;
    [Tooltip("Time for a slow step. The gait speeds up with translation, rotation and the number of groups.")]
    [Min(0.01f)] [SerializeField] private float stepDuration = 0.14f;
    [Tooltip("Travel speed between footholds, in meters per second. The arc can use up to 1.5 times this speed to clear obstacles.")]
    [Min(0.1f)] [SerializeField] private float stepSpeed = 17f;
    [Tooltip("Clearance above a step. Feet rise early on ascent and descend late on the way down.")]
    [Min(0f)] [SerializeField] private float stepHeight = 0.18f;
    [Tooltip("Look ahead in seconds using each foot's motion relative to the support, including turns in place.")]
    [Min(0f)] [SerializeField] private float predictionTime = 0.065f;
    [Tooltip("Limit the look-ahead distance in meters. Keep below Step Distance to avoid a second step on stopping.")]
    [Min(0f)] [SerializeField] private float strideLead = 0.28f;
    [Tooltip("Blend the foot frame to the contact normal. Set to zero when foot orientation is animated separately.")]
    [Range(0f, 1f)] [SerializeField] private float footRotationWeight = 1f;

    [Header("Diagnostics")]
    [SerializeField] private bool drawGizmos = true;
    [SerializeField] private bool drawTargetPoints = true;
    [SerializeField] private bool drawRadius;
    [SerializeField] private bool drawDirections = true;

    private sealed class LegState
    {
        public TwoBoneIKConstraint ik;
        public Transform target, hint, hip;
        public Vector3 homeLocal, hintLocal, home;
        public Quaternion restRotation;
        public float originalRotationWeight;
        public float suspendedWeight;
        public SpiderFootProbe.Chain chain;
        public Contact planted, candidate, landing;
        public Quaternion plantedFrame;
        public Vector3 stridePoint, previousStridePoint, previousFoot, lead;
        public Transform previousSupport;
        public float urgency;
    }

    private sealed class GaitGroup
    {
        public LegState[] legs;
        public float progress;
        public bool moving;
    }

    private readonly SpiderFootProbe probe = new SpiderFootProbe();
    private readonly List<Vector3> occupied = new List<Vector3>();
    private LegState[] states;
    private GaitGroup[] groups;
    private Animator animator;
    private PlayerController movement;
    private bool jumpSuspended;
    private Vector3 previousPosition;
    private Quaternion previousRotation;
    private float longestLeg;
    private int nextGroup;
    private bool initializationFailed;

    public bool IsInitialized => states != null;
    public int SteppingLegCount { get; private set; }

    private void Reset() => FindIKLegs();

    private void OnValidate() => MigrateLegacyLegs();

    private void OnEnable()
    {
        initializationFailed = false;
    }

    private void OnDisable()
    {
        RestoreJumpWeights();
        if (states == null) return;
        foreach (var leg in states)
        {
            if (leg.ik != null) leg.ik.data.targetRotationWeight = leg.originalRotationWeight;
            if (master == null) continue;
            if (leg.target != null) leg.target.SetPositionAndRotation(master.TransformPoint(leg.homeLocal), master.rotation * leg.restRotation);
            if (leg.hint != null) leg.hint.position = master.TransformPoint(leg.hintLocal);
        }
        states = null;
        groups = null;
        SteppingLegCount = 0;
    }

    private void Start() => EnsureInitialized();

    private void Update()
    {
        // PlayerController publishes the new pose at -100. Normal animation and
        // Animation Rigging consume these targets later in this same frame.
        if (!EnsureInitialized()) return;
        if (movement != null && movement.IsJumping)
        {
            if (!jumpSuspended)
            {
                foreach (var leg in states)
                {
                    leg.suspendedWeight = leg.ik.weight;
                    leg.ik.weight = 0f;
                }
                jumpSuspended = true;
                SteppingLegCount = 0;
            }
            return;
        }
        if (jumpSuspended)
        {
            RestoreJumpWeights();
            ResetFootPlacement();
        }
        float dt = animator != null && animator.updateMode == AnimatorUpdateMode.UnscaledTime
            ? Time.unscaledDeltaTime : Time.deltaTime;
        if (dt > 0f) Simulate(dt);
    }

    private void ResolveReferences()
    {
        if (movement == null) movement = GetComponentInParent<PlayerController>();
        if (animator == null) animator = GetComponentInParent<Animator>() ?? GetComponentInChildren<Animator>();
        var root = selfCollisionRoot != null ? selfCollisionRoot : animator != null ? animator.transform : transform;
        if (selfCollisionRoot == null) selfCollisionRoot = root;
        if (master == null && root != null)
        {
            foreach (var child in root.GetComponentsInChildren<Transform>(true))
                if (child.name == "SpiderMaster")
                {
                    master = child;
                    break;
                }
        }
    }

    private void RestoreJumpWeights()
    {
        if (!jumpSuspended) return;
        if (states != null)
            foreach (var leg in states)
                if (leg.ik != null) leg.ik.weight = leg.suspendedWeight;
        jumpSuspended = false;
    }

    private void MigrateLegacyLegs()
    {
        if (legacyLegs == null || legacyLegs.Length == 0) return;
        if (legGroups == null || legGroups.Count == 0)
        {
            var converted = new SortedDictionary<int, LegGroup>();
            foreach (var legacy in legacyLegs)
            {
                if (legacy == null) continue;
                int index = Mathf.Max(0, legacy.stepGroup);
                if (!converted.TryGetValue(index, out var group))
                    converted.Add(index, group = new LegGroup());
                group.legs.Add(legacy.ik);
            }
            legGroups = new List<LegGroup>(converted.Values);
        }
        legacyLegs = Array.Empty<LegacyLeg>();
    }

    /// <summary>Populates the Inspector with the spider's existing Two Bone IK constraints.</summary>
    [ContextMenu("Find IK legs")]
    public void FindIKLegs()
    {
        if (Application.isPlaying && IsInitialized) return;
        ResolveReferences();
        var root = animator != null ? animator.transform : transform;
        var constraints = root.GetComponentsInChildren<TwoBoneIKConstraint>(true);
        Array.Sort(constraints, (a, b) => CompareLegNames(a.name, b.name));
        legGroups = new List<LegGroup>();
        for (int i = 0; i < constraints.Length; i++)
            legGroups.Add(new LegGroup { legs = new List<TwoBoneIKConstraint> { constraints[i] } });
        legacyLegs = Array.Empty<LegacyLeg>();
    }

    private static int CompareLegNames(string a, string b)
    {
        int first = LegIndex(a), second = LegIndex(b);
        int order = first.CompareTo(second);
        return order != 0 ? order : string.CompareOrdinal(a, b);
    }

    private static int LegIndex(string name)
    {
        int separator = name.LastIndexOf('_');
        return separator >= 0 && int.TryParse(name.Substring(separator + 1), out int number) ? number : int.MaxValue;
    }

    private bool EnsureInitialized()
    {
        if (states != null) return master != null;
        if (initializationFailed) return false;
        ResolveReferences();
        MigrateLegacyLegs();
        if (master == null) return Fail("Assign the unanimated SpiderMaster transform.");
        if (legGroups == null || legGroups.Count == 0) FindIKLegs();

        var targets = new HashSet<Transform>();
        var flat = new List<LegState>();
        var grouped = new List<GaitGroup>();
        longestLeg = 0f;
        for (int groupIndex = 0; groupIndex < legGroups.Count; groupIndex++)
        {
            var group = legGroups[groupIndex];
            if (group == null || group.legs == null || group.legs.Count == 0) continue;
            var groupStates = new List<LegState>();
            for (int legIndex = 0; legIndex < group.legs.Count; legIndex++)
            {
                var ik = group.legs[legIndex];
                string label = $"Group {groupIndex}, leg {legIndex}";
                if (ik == null || !ik.IsValid()) return Fail($"{label}: assign a valid Two Bone IK Root / Mid / Tip / Target chain.");
                var data = ik.data;
                if (!targets.Add(data.target) || data.target.IsChildOf(data.root) || master.IsChildOf(data.target) || master.IsChildOf(data.root))
                    return Fail($"{label}: use a unique target outside the skeleton, and keep SpiderMaster independent of leg bones.");
                if (data.maintainTargetPositionOffset) return Fail($"{label}: turn off Maintain Target Position Offset for surface placement.");

                float upper = Vector3.Distance(data.root.position, data.mid.position);
                float lower = Vector3.Distance(data.mid.position, data.tip.position);
                float reach = upper + lower;
                if (upper < 0.001f || lower < 0.001f || (data.hint != null && data.hint.IsChildOf(data.root)))
                    return Fail($"{label}: check the bone lengths and place the Hint outside the leg skeleton.");

                var state = new LegState
                {
                    ik = ik,
                    target = data.target,
                    hint = data.hint,
                    hip = data.root,
                    homeLocal = master.InverseTransformPoint(data.target.position),
                    restRotation = Quaternion.Inverse(master.rotation) * data.target.rotation,
                    hintLocal = data.hint != null ? master.InverseTransformPoint(data.hint.position) : Vector3.zero,
                    originalRotationWeight = data.targetRotationWeight,
                    chain = new SpiderFootProbe.Chain
                    {
                        upper = upper,
                        lower = lower,
                        minReach = Mathf.Abs(upper - lower) + Mathf.Min(upper, lower) * 0.02f
                    }
                };
                groupStates.Add(state);
                flat.Add(state);
                longestLeg = Mathf.Max(longestLeg, reach);
            }
            if (groupStates.Count > 0) grouped.Add(new GaitGroup { legs = groupStates.ToArray() });
        }

        if (flat.Count == 0) return Fail("Assign at least one valid Two Bone IK constraint to a leg group.");
        states = flat.ToArray();
        groups = grouped.ToArray();
        ResetFootPlacement();
        return true;
    }

    private bool Fail(string message)
    {
        initializationFailed = true;
        Debug.LogError($"{nameof(SpiderLegController)}: {message}", this);
        return false;
    }

    /// <summary>Replants the feet at the current pose, for example after a teleport.</summary>
    [ContextMenu("Reset foot placement (Play Mode)")]
    public void ResetFootPlacement()
    {
        if (!Application.isPlaying || !isActiveAndEnabled) return;
        if (states == null)
        {
            EnsureInitialized();
            return;
        }
        UpdateProbe();
        nextGroup = 0;
        SteppingLegCount = 0;
        foreach (var group in groups) group.moving = false;
        foreach (var leg in states) leg.planted = leg.landing = default;
        foreach (var leg in states)
        {
            UpdateChain(leg);
            leg.lead = Vector3.zero;
            leg.candidate = probe.Find(leg.chain, leg.home);
            Plant(leg, SpaceContact(leg, leg.candidate));
            ApplyTarget(leg, 0f, 0f);
        }
    }

    private void Simulate(float dt)
    {
        if ((master.position - previousPosition).sqrMagnitude > longestLeg * longestLeg ||
            Quaternion.Angle(previousRotation, master.rotation) > 70f)
        {
            ResetFootPlacement();
            return;
        }

        UpdateProbe();
        float speed = 0f;
        foreach (var leg in states)
        {
            UpdateChain(leg);
            // Measure travel in support space, including each leg's share of a turn.
            // Sample at body height so tilting around the capsule centre as we climb
            // a riser does not look like a sudden burst of forward speed.
            var previous = leg.previousSupport != null
                ? leg.previousSupport.TransformPoint(leg.previousStridePoint) : leg.previousStridePoint;
            var velocity = Vector3.ProjectOnPlane(leg.stridePoint - previous, master.up) / dt;
            speed = Mathf.Max(speed, velocity.magnitude);
            leg.lead = Vector3.ClampMagnitude(velocity * predictionTime, strideLead);
            var support = leg.landing.Valid ? leg.landing : leg.planted;
            leg.candidate = probe.Find(leg.chain, leg.home + leg.lead, support);
            if (!leg.candidate.Valid && leg.lead.sqrMagnitude > 0.0001f)
                leg.candidate = probe.Find(leg.chain, leg.home, support);

            if (leg.landing.Valid) continue;
            // A missing support or an obstructed shin must not wait for its turn.
            bool displaced = !probe.CanKeep(leg.chain, leg.planted);
            if (displaced)
                Plant(leg, SpaceContact(leg, probe.Recover(leg.chain, leg.planted, leg.candidate)));
            leg.urgency = StepUrgency(leg);
            // An emergency correction close to an edge buys time for a real step.
            if (displaced && leg.urgency >= 1f) leg.urgency += 2f;
        }

        int slots = Mathf.Clamp(maxMovingGroups, 1, Mathf.Max(1, groups.Length - 1));
        // Budget the entire gait cycle in distance, including the fastest turning foot.
        float stride = stepDistance + Mathf.Min(speed * predictionTime, strideLead);
        float duration = Mathf.Min(stepDuration, stride * slots / (groups.Length * Mathf.Max(speed, 0.001f)));
        float advance = dt / Mathf.Max(duration, 0.001f);
        ScheduleGroups(slots, advance);

        SteppingLegCount = 0;
        float maxTravel = 1.5f * stepSpeed * dt;
        foreach (var group in groups)
        {
            if (group.moving) AdvanceGroup(group, duration, dt, maxTravel);
            foreach (var leg in group.legs) ApplyTarget(leg, group.progress, maxTravel);
        }
    }

    private void UpdateProbe()
    {
        previousPosition = master.position;
        previousRotation = master.rotation;
        probe.Configure(master, selfCollisionRoot, groundLayers.value, probeHeight, probeDepth,
            footRadius, footOffset, maxGroundAngle, edgeSearchDepth, edgeSearchSamples, preventLegsThroughGeometry);
        probe.ConfigureCorners(wallReach, wallHeight, edgeGripDepth);
    }

    private void UpdateChain(LegState leg)
    {
        leg.home = master.TransformPoint(leg.homeLocal);
        leg.stridePoint = master.position + Vector3.ProjectOnPlane(leg.home - master.position, master.up);
        leg.chain.hip = leg.hip.position;
        leg.chain.hint = leg.hint != null ? master.TransformPoint(leg.hintLocal) : leg.ik.data.mid.position;
        leg.chain.maxReach = Mathf.Max(leg.chain.minReach, (leg.chain.upper + leg.chain.lower) * reachLimit);
        if (leg.hint != null) leg.hint.position = leg.chain.hint;
        leg.ik.data.targetRotationWeight = footRotationWeight;
    }

    private float StepUrgency(LegState leg)
    {
        if (!leg.planted.Valid || !leg.candidate.Valid) return 0f;
        var planted = leg.planted.Position(footOffset);
        var destination = leg.candidate.Position(footOffset);
        float distance = Vector3.Distance(planted, destination);
        // On a rail the closest available point can stay far from the authored
        // stance. Do not keep lifting a foot onto the same spot.
        if (distance < Mathf.Min(0.025f, stepDistance * 0.25f)) return 0f;
        var frame = leg.planted.surface.transform.rotation * leg.plantedFrame;
        float turn = Quaternion.Angle(frame, master.rotation);
        float slope = Vector3.Angle(leg.planted.Normal, leg.candidate.Normal);
        // Changing faces at a sharp edge can request a step after only a few mm
        // of travel. Do not let the large normal change starve the trailing legs.
        float angular = Mathf.Max(turn, slope) / stepAngle;
        float urgency = Mathf.Max(distance / stepDistance, Mathf.Min(1.5f, angular));
        float length = Vector3.Distance(planted, leg.chain.hip);
        if (Vector3.Distance(leg.chain.hip, destination) + footRadius < length)
        {
            float reserve = leg.chain.maxReach - length;
            if (reserve < stepDistance)
                urgency += 3f * (1f - reserve / stepDistance);
        }
        return urgency;
    }

    // In a corner keep the least displaced brace planted until another foot can
    // take its place. Bound the hold so a lone leg can still walk along a wall.
    private LegState WallAnchor()
    {
        LegState anchor = null;
        foreach (var leg in states)
        {
            if (leg.landing.Valid || !probe.IsWallBrace(leg.planted)) continue;
            if (anchor == null || leg.urgency < anchor.urgency) anchor = leg;
        }
        if (anchor == null) return null;
        var normal = anchor.planted.Normal;
        foreach (var leg in states)
        {
            var next = leg.landing.Valid ? leg.landing : leg.candidate;
            if (!probe.IsWallBrace(next) || Vector3.Dot(next.Normal, normal) < 0.95f) continue;
            if (leg != anchor || Vector3.Distance(next.Position(footOffset), anchor.planted.Position(footOffset)) < stepDistance + strideLead)
                return anchor;
        }
        return null;
    }

    private void ScheduleGroups(int slots, float advance)
    {
        int moving = 0;
        float youngest = 1f;
        foreach (var group in groups)
        {
            if (!group.moving) continue;
            moving++;
            youngest = Mathf.Min(youngest, group.progress);
        }
        var anchor = moving < slots ? WallAnchor() : null;
        while (moving < slots)
        {
            int chosen = -1;
            float priority = 0f;
            for (int i = 0; i < groups.Length; i++)
            {
                int index = (nextGroup + i) % groups.Length;
                if (groups[index].moving) continue;
                foreach (var leg in groups[index].legs)
                {
                    if (leg == anchor || leg.urgency < 1f || leg.urgency <= priority + 0.001f) continue;
                    priority = leg.urgency;
                    chosen = index;
                }
            }
            if (chosen < 0) break;
            // Stagger lifts when there is time. Large corrections take priority.
            if (youngest + advance * 0.5f < 1f / slots && priority < 1.6f) break;
            var group = groups[chosen];
            group.progress = 0f;
            group.moving = true;
            foreach (var leg in group.legs)
                if (leg != anchor) leg.landing = leg.candidate;
            nextGroup = (chosen + 1) % groups.Length;
            youngest = 0f;
            moving++;
        }
    }

    private void AdvanceGroup(GaitGroup group, float duration, float dt, float maxTravel)
    {
        // Give the whole group enough time for the longest stride.
        foreach (var leg in group.legs)
        {
            if (!leg.planted.Valid || !leg.landing.Valid) continue;
            float distance = Vector3.Distance(leg.planted.Position(footOffset), leg.landing.Position(footOffset));
            duration = Mathf.Max(duration, distance / stepSpeed);
        }
        group.progress += dt / duration;
        bool arrived = group.progress >= 1f;
        foreach (var leg in group.legs)
        {
            if (!leg.landing.Valid) continue;
            UpdateLanding(leg, group.progress);
            // A late change of foothold may require extra travel. Bound this extension
            // so an obstacle or a fast platform cannot stall the rest of the gait.
            if (arrived && group.progress < 1.5f && leg.landing.Valid &&
                Vector3.Distance(PreviousFoot(leg), leg.landing.Position(footOffset)) > maxTravel)
                arrived = false;
        }
        if (!arrived) return;
        foreach (var leg in group.legs)
            if (leg.landing.Valid) Plant(leg, leg.landing);
        group.moving = false;
    }

    private void UpdateLanding(LegState leg, float progress)
    {
        // Allow small course corrections on the ascent. Switching to a different
        // stair halfway through the swing would move the foot an entire riser at once.
        if (!probe.CanKeep(leg.chain, leg.landing))
            leg.landing = probe.Recover(leg.chain, leg.landing, leg.candidate);
        else if (progress < 0.65f && leg.candidate.Valid &&
            Vector3.Distance(leg.landing.Position(footOffset), leg.candidate.Position(footOffset)) < stepDistance)
            leg.landing = leg.candidate;
        leg.landing = SpaceContact(leg, leg.landing);
        if (leg.landing.Valid && !leg.planted.Valid)
            Plant(leg, leg.landing);
        else if (!leg.landing.Valid && !probe.CanKeep(leg.chain, leg.planted))
            Plant(leg, default);
    }

    private Contact SpaceContact(LegState leg, Contact contact)
    {
        if (footSpacing <= 0f || !contact.Valid) return contact;
        occupied.Clear();
        foreach (var other in states)
        {
            if (other == leg) continue;
            var reserved = other.landing.Valid ? other.landing : other.planted;
            if (reserved.Valid) occupied.Add(reserved.Position(footOffset));
        }
        return probe.Separate(leg.chain, contact, leg.home + leg.lead, occupied, footSpacing);
    }

    private void Plant(LegState leg, Contact contact)
    {
        leg.planted = contact;
        leg.landing = default;
        if (contact.Valid) leg.plantedFrame = Quaternion.Inverse(contact.surface.transform.rotation) * master.rotation;
    }

    private static Vector3 PreviousFoot(LegState leg)
    {
        return leg.previousSupport != null ? leg.previousSupport.TransformPoint(leg.previousFoot) : leg.previousFoot;
    }

    private void ApplyTarget(LegState leg, float progress, float maxTravel)
    {
        var point = leg.home;
        var frame = master.rotation;
        Transform support = null;
        if (leg.planted.Valid)
        {
            support = leg.planted.surface.transform;
            point = leg.planted.Position(footOffset);
            var normal = leg.planted.Normal;
            frame = support.rotation * leg.plantedFrame;
            frame = Quaternion.FromToRotation(frame * Vector3.up, normal) * frame;
            if (leg.landing.Valid)
            {
                SteppingLegCount++;
                var end = leg.landing.Position(footOffset);
                var endNormal = leg.landing.Normal;
                point = Swing(leg, point, end, normal, endNormal, Mathf.Min(1f, progress), maxTravel);
                var endFrame = Quaternion.FromToRotation(master.up, endNormal) * master.rotation;
                frame = Quaternion.Slerp(frame, endFrame, Mathf.SmoothStep(0f, 1f, progress));
            }
        }

        point = leg.chain.Clamp(point, master.up);
        leg.target.SetPositionAndRotation(point, frame * leg.restRotation);
        leg.previousSupport = support;
        leg.previousFoot = support != null ? support.InverseTransformPoint(point) : point;
        leg.previousStridePoint = support != null ? support.InverseTransformPoint(leg.stridePoint) : leg.stridePoint;
    }

    private Vector3 Swing(LegState leg, Vector3 from, Vector3 to, Vector3 normal, Vector3 endNormal, float t, float maxTravel)
    {
        var chain = leg.chain;
        var previous = PreviousFoot(leg);
        var up = master.up;
        // Adjacent treads share a normal even while the body is pitching. Use it
        // to rise before crossing the edge, and reverse the path on descent.
        var sharedNormal = (normal + endNormal).normalized;
        float alignment = Mathf.InverseLerp(0.5f, 0.95f, Vector3.Dot(normal, endNormal)) *
            Mathf.InverseLerp(0.2f, 0.6f, Vector3.Dot(sharedNormal, up));
        var axis = Vector3.Lerp(up, sharedNormal, alignment).normalized;
        var delta = to - from;
        float rise = Vector3.Dot(delta, axis);
        float bias = Mathf.Clamp(rise / Mathf.Max(delta.magnitude * 0.5f, 0.01f), -1f, 1f);
        float horizontal = t - bias * t * (1f - t);
        float vertical = t + bias * t * (1f - t);
        var lift = (up + Vector3.Slerp(normal, endNormal, t) * 0.6f).normalized;
        var point = from + delta * horizontal + axis * (rise * (vertical - horizontal)) +
            lift * (stepHeight * Mathf.Sin(t * Mathf.PI));

        var sample = chain.Clamp(Vector3.MoveTowards(previous, point, maxTravel), up);
        if (probe.SwingClear(chain, sample)) return sample;

        // Round the corner starting from the actual foot. On ascent, gain height
        // before advancing. On descent, move past the lip before lowering the foot.
        var remaining = to - previous;
        var verticalTravel = Vector3.Project(remaining, axis);
        var around = Vector3.Dot(remaining, axis) > 0f ? verticalTravel : remaining - verticalTravel;
        if (around.sqrMagnitude > 0.0001f)
        {
            var corner = previous + around + axis * stepHeight;
            sample = chain.Clamp(Vector3.MoveTowards(previous, corner, maxTravel), up);
            if (probe.SwingClear(chain, sample)) return sample;
        }
        float clearance = Mathf.Max(footRadius, Mathf.Max(stepHeight * 0.5f, 0.05f));
        for (int i = 1; i <= 6; i++)
        {
            sample = chain.Clamp(Vector3.MoveTowards(previous, point + up * (i * clearance), maxTravel), up);
            if (probe.SwingClear(chain, sample)) return sample;
        }
        return to;
    }

    private void OnDrawGizmosSelected()
    {
        if (!drawGizmos || master == null) return;
        if (Application.isPlaying && states != null)
        {
            foreach (var leg in states)
            {
                DrawProbe(leg.home + leg.lead);
                if (leg.target == null) continue;
                Gizmos.color = leg.landing.Valid ? Color.yellow : leg.planted.Valid ? Color.green : Color.red;
                if (drawTargetPoints) Gizmos.DrawSphere(leg.target.position, 0.035f);
                var next = leg.landing.Valid ? leg.landing : leg.candidate;
                if (!next.Valid) continue;
                var point = next.Position(footOffset);
                Gizmos.color = Color.cyan;
                if (drawTargetPoints) Gizmos.DrawWireSphere(point, 0.04f);
                if (!drawDirections) continue;
                Gizmos.DrawLine(leg.target.position, point);
                Gizmos.DrawRay(point, next.Normal * 0.2f);
            }
            return;
        }

        if (legGroups == null) return;
        foreach (var group in legGroups)
        {
            if (group == null || group.legs == null) continue;
            foreach (var ik in group.legs)
            {
                if (ik == null || !ik.IsValid()) continue;
                DrawProbe(ik.data.target.position);
            }
        }
    }

    private void DrawProbe(Vector3 home)
    {
        Gizmos.color = Color.gray;
        if (drawTargetPoints) Gizmos.DrawWireSphere(home, 0.035f);
        if (drawRadius) Gizmos.DrawWireSphere(home, footRadius);
        if (drawDirections) Gizmos.DrawLine(home + master.up * probeHeight, home - master.up * probeDepth);
    }
}
