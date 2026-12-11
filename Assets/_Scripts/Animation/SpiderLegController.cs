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
    [Tooltip("Legs inside a group step together. The group needing correction most steps first; ties use list order. Empty groups are ignored.")]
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
    [Tooltip("Body travel along a planted foot's surface before a step is needed. Height changes alone do not trigger steps.")]
    [Min(0.01f)] [SerializeField] private float stepDistance = 0.25f;
    [Tooltip("Body turn along a foot's surface that triggers a step. Body pitch and roll do not count as turns.")]
    [Range(1f, 90f)] [SerializeField] private float stepAngle = 25f;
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
        public TwoBoneIKConstraint ik;
        public Transform target;
        public Transform hint;
        public Transform hip;
        public Vector3 homeLocal;
        public Vector3 hintLocal;
        public Quaternion rotationOffset;
        public float originalRotationWeight;
        public float reach;
        public Vector3 footPosition;
        public Vector3 plantedHomeLocal;
        public Contact planted;
        public Contact landing;
        public Contact candidate;
        public Contact takeoff;
        public Vector3 takeoffPosition;
        public Vector3 previousHomePosition;
        public Vector3 previousSupportPosition;
        public Quaternion previousBodyRotation;
        public Quaternion plantedBodyRotation;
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
        SetFootRotationWeights(true);
    }

    private void OnDisable()
    {
        SetFootRotationWeights(false);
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
                    ik = ik,
                    target = data.target,
                    hint = data.hint,
                    hip = data.root,
                    homeLocal = master.InverseTransformPoint(data.target.position),
                    hintLocal = data.hint != null ? master.InverseTransformPoint(data.hint.position) : Vector3.zero,
                    // A disabled rotation channel may have a target whose axes differ
                    // from the tip. Calibrate from the visible foot before enabling it.
                    rotationOffset = Quaternion.Inverse(SurfaceFrame(SurfaceUp)) *
                        (data.targetRotationWeight > 0f || data.maintainTargetRotationOffset
                            ? data.target.rotation : data.tip.rotation),
                    originalRotationWeight = data.targetRotationWeight,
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
        SetFootRotationWeights(true);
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
            state.hasCandidate = TryFindFoothold(home, Vector3.zero, state, out state.candidate);
            if (state.hasCandidate)
                PlantFoot(state, state.candidate);
            else if (TryFindCloserContact(state, state.planted, out var contact))
                PlantFoot(state, contact);
            else if (state.planted.IsValid)
                state.footPosition = FootPoint(state.planted);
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
        var maxAngularSpeed = 0f;
        foreach (var state in states)
        {
            if (state.target == null)
                continue;

            var home = master.TransformPoint(state.homeLocal);
            var support = state.stepping ? state.takeoff : state.planted;
            var supportMovement = support.IsValid ? FootPoint(support) - state.previousSupportPosition : Vector3.zero;
            // Body bounce on uneven ground must not accelerate the gait.
            var motion = (home - state.previousHomePosition - supportMovement) / deltaTime;
            state.velocity = Vector3.ProjectOnPlane(motion, SurfaceUp);
            maxSpeed = Mathf.Max(maxSpeed, state.velocity.magnitude);
            maxAngularSpeed = Mathf.Max(maxAngularSpeed,
                Quaternion.Angle(state.previousBodyRotation, BodyRotationOnSupport(support)) / deltaTime);
            if (!state.stepping && state.planted.IsValid)
                state.footPosition = FootPoint(state.planted);
        }

        var stride = Mathf.Max(0.01f, stepDistance);
        var duration = Mathf.Max(0.01f, stepDuration);
        if (maxSpeed > 0f)
            duration = Mathf.Min(duration, stride / maxSpeed / groups.Length);
        if (maxAngularSpeed > 0f)
            duration = Mathf.Min(duration, Mathf.Max(1f, stepAngle) / maxAngularSpeed / groups.Length);

        // Place feet ahead by half a cycle's travel, using the same distance budget as the cadence.
        var leadTime = duration * groups.Length * 0.5f;
        foreach (var state in states)
        {
            state.hasCandidate = false;
            if (state.target == null)
                continue;

            var home = master.TransformPoint(state.homeLocal);
            var lead = Vector3.ClampMagnitude(state.velocity * leadTime, stride * 0.5f);
            state.hasCandidate = TryFindFoothold(home, lead, state, out state.candidate);
            if (state.stepping)
            {
                // Hold the chosen surface through the swing. New probe hits on a stair
                // must not pull a foot between different landing points every frame.
                if (!IsReachableContact(state.landing, state))
                {
                    if (state.hasCandidate)
                        state.landing = state.candidate;
                    else if (TryFindCloserContact(state, state.landing, out var landing))
                        state.landing = landing;
                }
                continue;
            }

            // A planted foot stays at its actual contact regardless of body tilt or
            // missing candidates. Only an unreachable contact needs immediate correction.
            if (!IsReachableContact(state.planted, state) &&
                TryFindCloserContact(state, state.planted, out var replacement))
                PlantFoot(state, replacement);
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
        var urgency = 1f;
        for (var offset = 0; offset < groups.Length; offset++)
        {
            var index = (nextGroupIndex + offset) % groups.Length;
            var groupUrgency = GroupStepUrgency(index, stride);
            if (groupUrgency < urgency || (group >= 0 && groupUrgency == urgency))
                continue;

            group = index;
            urgency = groupUrgency;
        }
        if (group < 0)
            return false;

        SteppingLegCount = 0;
        stepProgress = 0f;
        foreach (var state in groups[group])
        {
            if (!CanStartStep(state, stride))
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

    private float GroupStepUrgency(int group, float stride)
    {
        var urgency = 0f;
        foreach (var state in groups[group])
            if (CanStartStep(state, stride))
                urgency = Mathf.Max(urgency, StepUrgency(state, stride));
        return urgency;
    }

    private bool CanStartStep(LegState state, float stride)
    {
        if (state.target == null || !state.hasCandidate || !IsReachableContact(state.candidate, state))
            return false;
        if (!state.planted.IsValid)
            return true;

        // Other legs in the group may already be well placed. Avoid lifting them for
        // an insignificant correction when only one member actually needs a step.
        var minCorrection = Mathf.Max(0.005f, Mathf.Min(stride * 0.25f, footRadius * 0.5f));
        return (FootPoint(state.candidate) - state.footPosition).sqrMagnitude > minCorrection * minCorrection;
    }

    private float StepUrgency(LegState state, float stride)
    {
        if (!state.planted.IsValid)
            return 2f;

        var home = master.TransformPoint(state.homeLocal);
        var destination = state.hasCandidate ? FootPoint(state.candidate) : home;
        var hip = state.hip.position;
        // Leave extension reserve. If terrain requires a longer resting stance, allow it
        // without endlessly stepping back onto the very same point.
        var comfortableReach = Mathf.Min(state.reach * 0.99f,
            Mathf.Max(state.reach * 0.9f, Vector3.Distance(hip, destination) + state.reach * 0.02f));
        // Measure movement of the stance, not movement of raycast hits. A candidate
        // jumping between a high and low tread cannot trigger a new step on its own.
        var plantedHome = state.planted.collider.transform.TransformPoint(state.plantedHomeLocal);
        var distance = Vector3.ProjectOnPlane(home - plantedHome, state.planted.Normal).magnitude / stride;
        var hipDistance = Vector3.Distance(state.footPosition, hip);
        var extension = hipDistance > Vector3.Distance(hip, destination) + state.reach * 0.01f
            ? hipDistance / comfortableReach : 0f;
        var rotation = Quaternion.Angle(state.plantedBodyRotation, BodyRotationOnSupport(state.planted)) / Mathf.Max(1f, stepAngle);
        return Mathf.Max(Mathf.Max(distance, extension), rotation);
    }

    private void AdvanceGroup()
    {
        SteppingLegCount = 0;
        foreach (var state in groups[activeGroup])
        {
            if (!state.stepping)
                continue;
            if (state.target == null)
            {
                state.stepping = false;
                continue;
            }
            if (!IsReachableContact(state.landing, state))
            {
                if (IsReachableContact(state.takeoff, state))
                    state.landing = state.takeoff;
                else
                {
                    // Do not finish at an invented point in space. Keep the last real
                    // contact and retry the surface search on the next simulation tick.
                    if (state.planted.IsValid)
                        state.footPosition = FootPoint(state.planted);
                    state.stepping = false;
                    continue;
                }
            }
            var destination = FootPoint(state.landing);
            var t = stepProgress;
            var start = state.takeoff.IsValid ? FootPoint(state.takeoff) : state.takeoffPosition;
            state.footPosition = Vector3.Lerp(start, destination, t * t * (3f - 2f * t))
                + SurfaceUp * (4f * stepHeight * t * (1f - t));
            if (t >= 1f)
                PlantFoot(state, state.landing);
            else
            {
                // Only the airborne part of a normal step may be constrained in space.
                // Planted positions and landing points always remain on their colliders.
                state.footPosition = ClampToReach(state.footPosition, state);
                SteppingLegCount++;
            }
        }
    }

    private void RecordMotionReference(LegState state)
    {
        state.previousHomePosition = master.TransformPoint(state.homeLocal);
        var support = state.stepping ? state.takeoff : state.planted;
        state.previousSupportPosition = support.IsValid ? FootPoint(support) : Vector3.zero;
        state.previousBodyRotation = BodyRotationOnSupport(support);
    }

    private Quaternion BodyRotationOnSupport(Contact support)
    {
        // The frame's up axis is fixed to the contact. Only a change of heading along
        // that surface counts towards Step Angle, rather than every body tilt.
        var rotation = SurfaceFrame(support.IsValid ? support.Normal : SurfaceUp);
        return support.IsValid ? Quaternion.Inverse(support.collider.transform.rotation) * rotation : rotation;
    }

    private Vector3 ClampToReach(Vector3 point, LegState state)
    {
        var hip = state.hip.position;
        return hip + Vector3.ClampMagnitude(point - hip, state.reach * 0.99f);
    }

    private void PlantFoot(LegState state, Contact contact)
    {
        state.planted = contact;
        state.footPosition = FootPoint(contact);
        state.plantedHomeLocal = contact.collider.transform.InverseTransformPoint(master.TransformPoint(state.homeLocal));
        state.plantedBodyRotation = BodyRotationOnSupport(contact);
        state.stepping = false;
    }

    private bool IsReachableContact(Contact contact, LegState state)
    {
        var reach = state.reach * 0.99f;
        return contact.IsValid &&
            (FootPoint(contact) - state.hip.position).sqrMagnitude <= reach * reach;
    }

    private void ApplyTargets(LegState state)
    {
        if (state.target != null)
        {
            var normal = state.planted.IsValid ? state.planted.Normal : SurfaceUp;
            if (state.stepping && state.landing.IsValid)
            {
                var startNormal = state.takeoff.IsValid ? state.takeoff.Normal : normal;
                var t = stepProgress * stepProgress * (3f - 2f * stepProgress);
                normal = Vector3.Slerp(startNormal, state.landing.Normal, t).normalized;
            }
            state.target.SetPositionAndRotation(state.footPosition, SurfaceFrame(normal) * state.rotationOffset);
        }
        if (state.hint != null)
            state.hint.position = master.TransformPoint(state.hintLocal);
    }

    private Quaternion SurfaceFrame(Vector3 normal)
    {
        var up = SurfaceUp;
        var forward = Vector3.ProjectOnPlane(master.forward, up);
        if (forward.sqrMagnitude < 0.0001f)
            forward = Vector3.Cross(master.right, up);
        forward.Normalize();
        // Removing the body's tilt before applying the contact normal preserves heading
        // and the authored axes of each foot on floors, walls and ceilings alike.
        var alignment = Vector3.Dot(up, normal) < -0.9999f
            ? Quaternion.AngleAxis(180f, forward)
            : Quaternion.FromToRotation(up, normal);
        return alignment * Quaternion.LookRotation(forward, up);
    }

    private void SetFootRotationWeights(bool active)
    {
        if (states == null)
            return;
        foreach (var state in states)
        {
            if (state.ik == null)
                continue;
            var data = state.ik.data;
            data.targetRotationWeight = active ? 1f : state.originalRotationWeight;
            state.ik.data = data;
        }
    }

    private Vector3 FootPoint(Contact contact)
    {
        return contact.Point + contact.Normal * footOffset;
    }

    private bool TryFindFoothold(Vector3 home, Vector3 lead, LegState state, out Contact contact)
    {
        if (TryFindGround(home + lead, state, out contact) ||
            (lead.sqrMagnitude > 0f && TryFindGround(home, state, out contact)))
            return true;

        // At a tread or wall corner, the authored stance may be over empty space
        // or blocked by an unreachable surface. Search towards the hip before giving up.
        var stance = Vector3.ProjectOnPlane(home - state.hip.position, SurfaceUp);
        for (var index = 1; index <= 4; index++)
            if (TryFindGround(home - stance * (index * 0.25f), state, out contact))
                return true;
        return false;
    }

    private bool TryFindCloserContact(LegState state, Contact previous, out Contact contact)
    {
        var preferred = previous.IsValid ? FootPoint(previous) : state.footPosition;
        contact = state.hasCandidate && IsReachableContact(state.candidate, state) ? state.candidate : default;
        var nearest = contact.IsValid ? (FootPoint(contact) - preferred).sqrMagnitude : float.PositiveInfinity;
        // Check the old surface's plane as well as the new body frame. During a floor /
        // wall transition the old surface can still provide the closest reachable support.
        if (previous.IsValid)
            SearchReachableSurface(state, preferred, previous.Normal, ref nearest, ref contact);
        if (!previous.IsValid || Vector3.Dot(previous.Normal, SurfaceUp) < 0.999f)
            SearchReachableSurface(state, preferred, SurfaceUp, ref nearest, ref contact);
        return contact.IsValid;
    }

    private void SearchReachableSurface(LegState state, Vector3 preferred, Vector3 up,
        ref float nearest, ref Contact contact)
    {
        var hip = state.hip.position;
        var reach = state.reach * 0.99f;
        var height = Vector3.Dot(hip - preferred, up);
        var lateralReach = Mathf.Sqrt(Mathf.Max(0f, reach * reach - height * height));
        // Project only the search location, then probe the real geometry. Never use a
        // point clamped to the reach sphere itself as a planted target.
        var lateral = Vector3.ClampMagnitude(Vector3.ProjectOnPlane(preferred - hip, up), lateralReach * 0.995f);
        for (var index = 0; index <= 4; index++)
            FindReachableSurfaceAt(hip + lateral * (1f - index * 0.25f), up, preferred, state, ref nearest, ref contact);

        var right = Vector3.Cross(up, Mathf.Abs(up.y) < 0.99f ? Vector3.up : Vector3.forward).normalized;
        var forward = Vector3.Cross(right, up);
        // Search the whole reachable footprint for separate stair treads and ledges.
        // Compare all hits with the old foot position so the smallest correction wins.
        for (var ring = 1; ring <= 3; ring++)
            for (var index = 0; index < 8; index++)
            {
                var angle = index * (Mathf.PI * 0.25f);
                var sample = hip + (right * Mathf.Cos(angle) + forward * Mathf.Sin(angle)) * (reach * ring * 0.3f);
                FindReachableSurfaceAt(sample, up, preferred, state, ref nearest, ref contact);
            }
    }

    private void FindReachableSurfaceAt(Vector3 sample, Vector3 up, Vector3 preferred, LegState state,
        ref float nearest, ref Contact contact)
    {
        var reach = state.reach * 0.99f;
        if (!TryFindGround(sample, up, reach + footOffset, reach + footOffset, state, out var candidate))
            return;
        var distance = (FootPoint(candidate) - preferred).sqrMagnitude;
        if (distance >= nearest)
            return;
        nearest = distance;
        contact = candidate;
    }

    private bool TryFindGround(Vector3 home, LegState state, out Contact contact)
    {
        return TryFindGround(home, SurfaceUp, probeHeight, probeDepth, state, out contact);
    }

    private bool TryFindGround(Vector3 home, Vector3 up, float height, float depth, LegState state, out Contact contact)
    {
        var radius = Mathf.Max(0f, footRadius);
        var nearest = float.PositiveInfinity;
        var nearestHit = default(RaycastHit);
        FindGroundAt(home, home, radius, up, height, depth, state, ref nearest, ref nearestHit);

        if (radius > 0f)
        {
            // Start above the probe range so the sphere does not already overlap the ground.
            var origin = home + up * (height + radius);
            var distance = height + depth + radius;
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
                FindGroundAt(sample, home, radius, up, height, depth, state, ref nearest, ref nearestHit);

                // Sphere casts report a rounded normal at edges. Probe just inside the edge
                // to recover the actual surface normal and keep a wall from becoming a foothold.
                var inward = Vector3.ProjectOnPlane(-hit.normal, up).normalized;
                if (inward.sqrMagnitude > 0f)
                {
                    sample += inward * Mathf.Min(0.002f, radius * 0.02f);
                    FindGroundAt(sample, home, radius, up, height, depth, state, ref nearest, ref nearestHit);
                }
            }
        }

        contact = default;
        if (nearestHit.collider == null)
            return false;
        contact = ContactFromHit(nearestHit);
        return true;
    }

    private static Contact ContactFromHit(RaycastHit hit)
    {
        return new Contact
        {
            collider = hit.collider,
            localPoint = hit.collider.transform.InverseTransformPoint(hit.point),
            localNormal = hit.collider.transform.InverseTransformDirection(hit.normal)
        };
    }

    private void FindGroundAt(Vector3 sample, Vector3 home, float radius, Vector3 up, float height, float depth, LegState state,
        ref float nearest, ref RaycastHit nearestHit)
    {
        if (Vector3.ProjectOnPlane(sample - home, up).sqrMagnitude > radius * radius ||
            !TryProbeSurface(new Ray(sample + up * height, -up), height + depth, out var hit))
            return;

        // Check the first surface along each ray; never look through a steep or unreachable obstacle.
        var point = hit.point + hit.normal * footOffset;
        var distance = (point - home).sqrMagnitude;
        var reach = state.reach * 0.99f;
        if (distance >= nearest ||
            Vector3.Dot(hit.normal, up) < Mathf.Cos(maxGroundAngle * Mathf.Deg2Rad) ||
            (point - state.hip.position).sqrMagnitude > reach * reach)
            return;

        nearest = distance;
        nearestHit = hit;
    }

    private bool TryProbeSurface(Ray ray, float distance, out RaycastHit nearestHit)
    {
        var count = Physics.RaycastNonAlloc(ray, hits, distance, groundLayers, QueryTriggerInteraction.Ignore);
        // A crowded character/level must not hide the nearest valid ground behind a full buffer.
        var results = count == hits.Length
            ? Physics.RaycastAll(ray, distance, groundLayers, QueryTriggerInteraction.Ignore) : hits;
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

                var landing = state.stepping && IsReachableContact(state.landing, state) ? state.landing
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
