using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Animations.Rigging;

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
    public sealed class Leg
    {
        public TwoBoneIKConstraint ik;
        [Tooltip("Legs with the same number step together. Distinct groups take turns in ascending order; gaps are allowed.")]
        [Min(0)] public int stepGroup;
    }

    [Header("References")]
    [Tooltip("Independent head/body control. Its starting pose defines the resting stance.")]
    [SerializeField] private Transform master;
    [Tooltip("Colliders below this transform are ignored by ground probes.")]
    [SerializeField] private Transform selfCollisionRoot;
    [SerializeField] private Leg[] legs = Array.Empty<Leg>();

    [Header("Ground (world-space meters)")]
    [SerializeField] private LayerMask groundLayers = Physics.DefaultRaycastLayers;
    [Min(0.01f)] [SerializeField] private float probeHeight = 1.25f;
    [Min(0.01f)] [SerializeField] private float probeDepth = 2f;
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

    private sealed class LegState
    {
        public Leg settings;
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

    private readonly RaycastHit[] hits = new RaycastHit[32];
    private readonly List<int> stepGroups = new List<int>();
    private Animator animator;
    private LegState[] states;
    private Vector3 previousMasterPosition;
    private float maxLegReach;
    private int activeGroup = -1;
    private int nextGroupIndex;
    private float stepProgress;
    private bool replantOnNextTick;
    private bool initializationFailed;

    public bool IsInitialized => states != null;
    public int SteppingLegCount { get; private set; }

    private void Reset()
    {
        FindIKLegs();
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
        legs = new Leg[constraints.Length];
        for (var index = 0; index < constraints.Length; index++)
            legs[index] = new Leg { ik = constraints[index], stepGroup = index };
    }

    private Transform ResolveReferences()
    {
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
        if (legs == null || legs.Length == 0)
            FindIKLegs();
        if (master == null || legs == null || legs.Length == 0)
            return FailInitialization("Assign SpiderMaster and at least one IK leg (Find IK legs).");

        var targets = new HashSet<Transform>();
        var result = new LegState[legs.Length];
        for (var index = 0; index < legs.Length; index++)
        {
            var leg = legs[index];
            if (leg == null || leg.ik == null || !leg.ik.IsValid())
                return FailInitialization($"Leg {index}: assign a valid Root / Mid / Tip / Target chain.");
            var data = leg.ik.data;
            if (!targets.Add(data.target) || data.target.IsChildOf(data.root) || data.target.IsChildOf(master) || master.IsChildOf(data.root))
                return FailInitialization($"Leg {index}: targets must be unique and outside the leg skeleton; master must be independent.");
            var reach = Vector3.Distance(data.root.position, data.mid.position) + Vector3.Distance(data.mid.position, data.tip.position);
            if (reach < 0.001f || (data.hint != null && data.hint.IsChildOf(data.root)))
                return FailInitialization($"Leg {index}: zero-length chain or Hint inside the leg skeleton.");
            result[index] = new LegState
            {
                settings = leg,
                target = data.target,
                hint = data.hint,
                homeLocal = master.InverseTransformPoint(data.target.position),
                hintLocal = data.hint != null ? master.InverseTransformPoint(data.hint.position) : Vector3.zero,
                hipLocal = master.InverseTransformPoint(data.root.position),
                reach = reach,
                footPosition = data.target.position
            };
        }

        states = result;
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
        RefreshStepGroups();
        var maxSpeed = 0f;
        foreach (var state in states)
        {
            if (state.target == null)
                continue;

            var home = master.TransformPoint(state.homeLocal);
            var support = state.stepping ? state.takeoff : state.planted;
            var supportMovement = support.IsValid ? FootPoint(support) - state.previousSupportPosition : Vector3.zero;
            // Home motion includes turns. Riding a platform alone must not trigger walking.
            state.velocity = Vector3.ProjectOnPlane(home - state.previousHomePosition - supportMovement, Vector3.up) / deltaTime;
            maxSpeed = Mathf.Max(maxSpeed, state.velocity.magnitude);
            if (!state.stepping && state.planted.IsValid)
                state.footPosition = FootPoint(state.planted);
        }

        var stride = Mathf.Max(0.01f, stepDistance);
        var duration = Mathf.Max(0.01f, stepDuration);
        if (maxSpeed > 0f)
            duration = Mathf.Min(duration, stride / maxSpeed / stepGroups.Count);

        // Place feet ahead by half a cycle's travel, using the same distance budget as the cadence.
        var leadTime = duration * stepGroups.Count * 0.5f;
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
        for (var iteration = 0; iteration <= stepGroups.Count && remainingTime > 0f; iteration++)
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

            nextGroupIndex = (stepGroups.IndexOf(activeGroup) + 1) % stepGroups.Count;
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

    private void RefreshStepGroups()
    {
        stepGroups.Clear();
        foreach (var state in states)
        {
            var group = Mathf.Max(0, state.settings.stepGroup);
            if (!stepGroups.Contains(group))
                stepGroups.Add(group);
        }
        stepGroups.Sort();
        nextGroupIndex %= stepGroups.Count;
    }

    private bool TryStartGroup(float stride)
    {
        var group = -1;
        for (var offset = 0; offset < stepGroups.Count; offset++)
        {
            var index = (nextGroupIndex + offset) % stepGroups.Count;
            if (!GroupNeedsStep(stepGroups[index], stride))
                continue;

            group = stepGroups[index];
            break;
        }
        if (group < 0)
            return false;

        SteppingLegCount = 0;
        stepProgress = 0f;
        foreach (var state in states)
        {
            if (state.target == null || Mathf.Max(0, state.settings.stepGroup) != group || !state.hasCandidate)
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
        foreach (var state in states)
            if (state.target != null && Mathf.Max(0, state.settings.stepGroup) == group && state.hasCandidate &&
                (!state.planted.IsValid || (state.footPosition - FootPoint(state.candidate)).sqrMagnitude > stride * stride))
                return true;
        return false;
    }

    private void AdvanceGroup()
    {
        SteppingLegCount = 0;
        foreach (var state in states)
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
                + Vector3.up * (4f * stepHeight * t * (1f - t));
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
        var ray = new Ray(home + Vector3.up * probeHeight, Vector3.down);
        var count = Physics.RaycastNonAlloc(ray, hits, probeHeight + probeDepth, groundLayers, QueryTriggerInteraction.Ignore);
        // A crowded character/level must not hide the nearest valid ground behind a full buffer.
        var results = count == hits.Length
            ? Physics.RaycastAll(ray, probeHeight + probeDepth, groundLayers, QueryTriggerInteraction.Ignore) : hits;
        if (results != hits)
            count = results.Length;
        var nearest = float.PositiveInfinity;
        var nearestHit = default(RaycastHit);
        contact = default;
        for (var index = 0; index < count; index++)
        {
            var hit = results[index];
            if (hit.distance >= nearest ||
                (selfCollisionRoot != null && hit.collider.transform.IsChildOf(selfCollisionRoot)))
                continue;
            nearest = hit.distance;
            nearestHit = hit;
        }
        // Do not probe through an unsuitable obstacle to an apparently safe floor below it.
        if (nearestHit.collider == null ||
            Vector3.Dot(nearestHit.normal, Vector3.up) < Mathf.Cos(maxGroundAngle * Mathf.Deg2Rad) ||
            Vector3.Distance(master.TransformPoint(state.hipLocal), nearestHit.point + nearestHit.normal * footOffset) > state.reach * 0.99f)
            return false;
        contact = new Contact
        {
            collider = nearestHit.collider,
            localPoint = nearestHit.collider.transform.InverseTransformPoint(nearestHit.point),
            localNormal = nearestHit.collider.transform.InverseTransformDirection(nearestHit.normal)
        };
        return true;
    }

    private void OnDrawGizmosSelected()
    {
        if (states == null || master == null)
            return;
        foreach (var state in states)
        {
            var home = master.TransformPoint(state.homeLocal);
            Gizmos.color = Color.yellow;
            Gizmos.DrawLine(home + Vector3.up * probeHeight, home - Vector3.up * probeDepth);
            Gizmos.DrawWireSphere(home, stepDistance);
            Gizmos.color = state.stepping ? Color.cyan : state.planted.IsValid ? Color.green : Color.red;
            Gizmos.DrawSphere(state.footPosition, 0.035f);
            if (state.hasCandidate)
                Gizmos.DrawLine(state.footPosition, FootPoint(state.candidate));
        }
    }
}
