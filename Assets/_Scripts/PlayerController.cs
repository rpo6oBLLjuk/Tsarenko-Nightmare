using UnityEngine;
using UnityEngine.InputSystem;

/// <summary>
/// Moves a kinematic capsule along connected floors, walls and ceilings.
/// Player/Move and Player/Look are evaluated before the procedural legs.
/// </summary>
[DisallowMultipleComponent]
[RequireComponent(typeof(CapsuleCollider), typeof(Rigidbody))]
[DefaultExecutionOrder(-100)]
[AddComponentMenu("Nightmare/Player Controller")]
public sealed class PlayerController : MonoBehaviour
{
    [Header("Movement")]
    [Tooltip("Walking speed in world-space meters per second.")]
    [Min(0f)][SerializeField] private float moveSpeed = 3f;
    [Tooltip("Speed multiplier while Player/Sprint is held.")]
    [Min(1f)][SerializeField] private float sprintMultiplier = 1.6f;
    [Tooltip("Downward acceleration in meters per second squared.")]
    [Min(0f)][SerializeField] private float gravity = 20f;

    [Header("Jump")]
    [Tooltip("Launch speed in meters per second. Jump travels at 45 degrees along local forward/up; Ctrl launches along local up.")]
    [Min(0f)][SerializeField] private float jumpSpeed = 8f;
    [Tooltip("Minimum time before surface attraction can resume after take-off.")]
    [Min(0f)][SerializeField] private float jumpDetachTime = 0.15f;
    [Tooltip("Multiplier for surface detection distance and look-ahead time during ballistic flight. Does not change the landing distance or gravity.")]
    [Min(1f)][SerializeField] private float jumpPredictionMultiplier = 3f;

    [Header("Surface Movement")]
    [Tooltip("Surfaces the spider can cling to. Other solid colliders still block movement.")]
    [SerializeField] private LayerMask surfaceLayers = Physics.DefaultRaycastLayers;
    [Tooltip("Extra surface detection range beyond Hover Height, including the distance to start turning onto a wall.")]
    [Min(0.01f)][SerializeField] private float surfaceProbeDistance = 0.35f;
    [Tooltip("Maximum speed of aligning the body's up axis with the surface normal, in degrees per second.")]
    [Min(1f)][SerializeField] private float surfaceRotationSpeed = 360f;
    [Tooltip("Radius of the support samples around the body, in meters.")]
    [Min(0.01f)][SerializeField] private float stanceRadius = 0.55f;
    [Tooltip("Seconds of movement to sample ahead of the capsule.")]
    [Min(0f)][SerializeField] private float lookAheadTime = 0.07f;
    [Tooltip("Time in seconds to halve the remaining tilt error.")]
    [Min(0.001f)][SerializeField] private float tiltHalfLife = 0.055f;

    [Header("Pushing")]
    [Tooltip("Maximum force in newtons applied to a dynamic obstacle outside Surface Layers. Zero disables pushing.")]
    [Min(0f)][SerializeField] private float pushForce = 65f;

    [Header("Hover")]
    [Tooltip("Desired gap between the capsule and its supporting surface, in world-space meters.")]
    [Min(0f)][SerializeField] private float hoverHeight = 0.15f;
    [Tooltip("Time for the capsule to settle back to its hover height. Larger values soften the response to uneven surfaces.")]
    [Min(0.01f)][SerializeField] private float hoverSmoothTime = 0.2f;

    [Header("Rotation")]
    [Tooltip("Horizontal mouse sensitivity in degrees per pixel.")]
    [Min(0f)][SerializeField] private float mouseSensitivity = 0.15f;
    [Tooltip("Horizontal stick rotation speed in degrees per second.")]
    [Min(0f)][SerializeField] private float turnSpeed = 180f;
    [Tooltip("Capture the cursor for mouse look. Escape releases it; click the Game view to capture it again.")]
    [SerializeField] private bool lockCursor = true;

    private const float SkinWidth = 0.02f;
    private const float TerminalFallSpeed = 50f;

    private readonly RaycastHit[] castHits = new RaycastHit[32];
    private readonly Collider[] overlaps = new Collider[32];
    private readonly RaycastHit[] footprint = new RaycastHit[8];
    private Vector3 driveVelocity;
    private CapsuleCollider capsule;
    private Rigidbody body;
    private CharacterController legacyController;
    private bool legacyControllerWasEnabled;
    private Vector3 previousCapsuleCenter;
    private float previousCapsuleRadius;
    private float previousCapsuleHeight;
    private int previousCapsuleDirection;
    private bool capsuleWasEnabled;
    private bool capsuleWasTrigger;
    private bool bodyWasKinematic;
    private bool bodyUsedGravity;
    private RigidbodyInterpolation previousBodyInterpolation;
    private Transform originalParent;
    private Transform surfaceParent;
    private Collider supportCollider;
    private bool motorEnabled;
    private InputAction moveAction;
    private InputAction lookAction;
    private InputAction jumpAction;
    private InputAction sprintAction;
    private bool sprinting;
    private float WalkingSpeed => moveSpeed * (sprinting ? sprintMultiplier : 1f);
    private bool jumping;
    private float jumpTime;
    private Collider landingSurface;
    private Vector3 landingLocalNormal;
    private Vector3 fallVelocity;
    private Vector3 hoverVelocity;
    private bool cursorCaptured;

    public Vector3 Velocity { get; private set; }
    public bool IsGrounded { get; private set; }
    public bool IsJumping => jumping;
    public bool IsSprinting => sprinting;
    public float MoveSpeed => moveSpeed;
    public Vector3 SurfaceUp => transform.up;
    private float HoverClearance => Mathf.Max(SkinWidth, hoverHeight);

    private void Awake()
    {
        legacyController = GetComponent<CharacterController>();
        capsule = GetComponent<CapsuleCollider>();
        if (capsule == null)
            capsule = gameObject.AddComponent<CapsuleCollider>();
        body = GetComponent<Rigidbody>();
        if (body == null)
            body = gameObject.AddComponent<Rigidbody>();
        originalParent = transform.parent;
    }

    private void OnEnable()
    {
        // Project-wide actions are already enabled. Their lifecycle belongs to the input system.
        var actions = InputSystem.actions;
        moveAction = actions != null ? actions.FindAction("Player/Move") : null;
        lookAction = actions != null ? actions.FindAction("Player/Look") : null;
        jumpAction = actions != null ? actions.FindAction("Player/Jump") : null;
        sprintAction = actions != null ? actions.FindAction("Player/Sprint") : null;
        if (moveAction == null || lookAction == null)
        {
            Debug.LogError($"{nameof(PlayerController)}: assign project-wide Input Actions containing Player/Move and Player/Look (Vector2).", this);
            enabled = false;
            return;
        }

        previousCapsuleCenter = capsule.center;
        previousCapsuleRadius = capsule.radius;
        previousCapsuleHeight = capsule.height;
        previousCapsuleDirection = capsule.direction;
        capsuleWasEnabled = capsule.enabled;
        capsuleWasTrigger = capsule.isTrigger;
        bodyWasKinematic = body.isKinematic;
        bodyUsedGravity = body.useGravity;
        previousBodyInterpolation = body.interpolation;
        legacyControllerWasEnabled = legacyController != null && legacyController.enabled;
        if (legacyController != null)
        {
            // Preserve the legacy capsule while the motor owns the physics settings.
            capsule.center = legacyController.center;
            capsule.radius = legacyController.radius;
            capsule.height = Mathf.Max(legacyController.height, capsule.radius * 2f);
            legacyController.enabled = false;
        }
        capsule.direction = 1;
        capsule.enabled = true;
        capsule.isTrigger = false;
        body.isKinematic = true;
        body.useGravity = false;
        body.interpolation = RigidbodyInterpolation.None;
        motorEnabled = true;
        fallVelocity = Vector3.zero;
        hoverVelocity = Vector3.zero;
        jumping = false;
        landingSurface = null;
        IsGrounded = false;
        supportCollider = null;
        surfaceParent = originalParent;
        if (lockCursor && Application.isFocused)
            CaptureCursor();
    }

    private void OnDisable()
    {
        landingSurface = null;
        sprinting = false;
        jumping = false;
        fallVelocity = Vector3.zero;
        hoverVelocity = Vector3.zero;
        IsGrounded = false;
        Velocity = Vector3.zero;
        if (motorEnabled)
        {
            driveVelocity = Vector3.zero;
            if (gameObject.activeInHierarchy) RestoreOriginalParent();
            if (capsule != null)
            {
                capsule.enabled = false;
                capsule.center = previousCapsuleCenter;
                capsule.radius = previousCapsuleRadius;
                capsule.height = previousCapsuleHeight;
                capsule.direction = previousCapsuleDirection;
                capsule.isTrigger = capsuleWasTrigger;
                capsule.enabled = capsuleWasEnabled;
            }
            if (body != null)
            {
                body.useGravity = bodyUsedGravity;
                body.interpolation = previousBodyInterpolation;
                body.isKinematic = bodyWasKinematic;
            }
            if (legacyController != null)
                legacyController.enabled = legacyControllerWasEnabled;
        }
        motorEnabled = false;
        ReleaseCursor();
    }

    private void OnApplicationFocus(bool hasFocus)
    {
        if (!hasFocus)
            ReleaseCursor();
    }

    private void Update()
    {
        var readCursorInput = UpdateCursor();
        var deltaTime = Time.deltaTime;
        if (deltaTime <= 0f || capsule == null || !capsule.enabled || body == null)
        {
            Velocity = Vector3.zero;
            return;
        }

        var input = Vector2.zero;
        // A parent can move the player between frames, so read the world pose from
        // the transform instead of the body pose cached by the motor.
        var position = transform.position;
        var rotation = transform.rotation;
        if (CanReadInput(lookAction, readCursorInput))
        {
            var look = lookAction.ReadValue<Vector2>();
            // Pointer input is displacement per frame; stick input is a rotation rate.
            var yaw = lookAction.activeControl?.device is Pointer
                ? look.x * mouseSensitivity
                : Mathf.Clamp(look.x, -1f, 1f) * turnSpeed * deltaTime;
            rotation = Quaternion.AngleAxis(yaw, rotation * Vector3.up) * rotation;
        }
        if (CanReadInput(moveAction, readCursorInput))
            input = Vector2.ClampMagnitude(moveAction.ReadValue<Vector2>(), 1f);
        sprinting = sprintAction != null && CanReadInput(sprintAction, readCursorInput) && sprintAction.IsPressed();

        if (jumpAction != null && CanReadInput(jumpAction, readCursorInput) && jumpAction.WasPressedThisFrame())
        {
            var keyboard = Keyboard.current;
            bool vertical = keyboard != null && (keyboard.leftCtrlKey.isPressed || keyboard.rightCtrlKey.isPressed);
            BeginJump(rotation, vertical);
        }

        var startPosition = position;
        GetCapsule(position, rotation, out _, out _, out var radius);
        // Sweep every displacement; smaller steps also let surface probes follow corners
        // at high speed instead of skipping from one side of a ledge to the other.
        var travel = (WalkingSpeed + fallVelocity.magnitude + hoverVelocity.magnitude + gravity * deltaTime) * deltaTime;
        var steps = Mathf.Clamp(Mathf.CeilToInt(Mathf.Max(deltaTime * 60f, Mathf.Max(
            travel / Mathf.Max(0.05f, radius * 0.25f), surfaceRotationSpeed * deltaTime / 5f))), 1, 64);
        var stepTime = deltaTime / steps;
        for (var index = 0; index < steps; index++)
            MoveOnSurface(ref position, ref rotation, input, stepTime);

        // These setters update the physics pose immediately, before IK targets are evaluated.
        body.position = position;
        body.rotation = rotation;
        body.PublishTransform();
        ApplySurfaceParent();
        Velocity = (position - startPosition) / deltaTime;
    }

    private void MoveOnSurface(ref Vector3 position, ref Quaternion rotation, Vector2 input, float deltaTime)
    {
        ResolveOverlaps(ref position, rotation);
        if (jumping)
        {
            jumpTime += deltaTime;
            // Landing probes follow flight and world gravity, independently of
            // the take-off orientation. A wall-facing capsule can hit the floor
            // with its head before its local support probes ever see that floor.
            if (jumpTime >= jumpDetachTime && TryFindLanding(position, rotation, deltaTime, out var landing))
            {
                landingSurface = landing.collider;
                landingLocalNormal = landingSurface.transform.localToWorldMatrix.transpose.MultiplyVector(landing.normal).normalized;
                jumping = false;
                fallVelocity = Vector3.zero;
                hoverVelocity = Vector3.zero;
                supportCollider = landing.collider;
            }
            else
            {
                supportCollider = null;
                driveVelocity = Vector3.zero;
                if (jumpTime >= jumpDetachTime && TryPredictJumpSurface(position, rotation, out var predicted))
                {
                    var flightCenter = CapsuleCenter(position, rotation);
                    var flightUp = rotation * Vector3.up;
                    var turn = Vector3.Dot(flightUp, predicted.normal) < -0.9999f
                        ? Quaternion.AngleAxis(180f, rotation * Vector3.forward)
                        : Quaternion.FromToRotation(flightUp, predicted.normal);
                    float flightBlend = 1f - Mathf.Pow(0.5f, deltaTime / Mathf.Max(0.001f, tiltHalfLife));
                    var target = turn * rotation;
                    rotation = Quaternion.RotateTowards(rotation, target,
                        Mathf.Min(Quaternion.Angle(rotation, target) * flightBlend, surfaceRotationSpeed * deltaTime));
                    position += flightCenter - CapsuleCenter(position, rotation);
                    ResolveOverlaps(ref position, rotation);
                }
                var acceleration = Vector3.down * gravity;
                MoveAndSlide(ref position, rotation, fallVelocity * deltaTime + acceleration * (0.5f * deltaTime * deltaTime));
                fallVelocity = Vector3.ClampMagnitude(fallVelocity + acceleration * deltaTime, TerminalFallSpeed);
                return;
            }
        }
        var up = rotation * Vector3.up;
        var direction = rotation * new Vector3(input.x, 0f, input.y);
        var probeRotation = rotation;
        var probePosition = position;
        if (landingSurface != null)
        {
            var landingUp = landingSurface.transform.worldToLocalMatrix.transpose.MultiplyVector(landingLocalNormal).normalized;
            if (!landingSurface.enabled || !landingSurface.gameObject.activeInHierarchy ||
                Vector3.Dot(up, landingUp) > 0.995f)
                landingSurface = null;
            else
            {
                // Sample the new support frame while the visible body catches up.
                // The normal motor still fits the footprint and limits rotation;
                // local-down probes must not point back at the take-off wall.
                var probeAlignment = Vector3.Dot(up, landingUp) < -0.9999f
                    ? Quaternion.AngleAxis(180f, rotation * Vector3.forward)
                    : Quaternion.FromToRotation(up, landingUp);
                probeRotation = probeAlignment * rotation;
                probePosition += CapsuleCenter(position, rotation) - CapsuleCenter(position, probeRotation);
            }
        }
        var probeDirection = probeRotation * new Vector3(input.x, 0f, input.y);
        var hasSupport = SampleSupport(probePosition, probeRotation, probeDirection, out var normal, out var gap);
        if (!hasSupport) landingSurface = null;
        if (!hasSupport) normal = Vector3.up;
        var alignment = Vector3.Dot(up, normal) < -0.9999f
            ? Quaternion.AngleAxis(180f, rotation * Vector3.forward)
            : Quaternion.FromToRotation(up, normal);
        var targetRotation = alignment * rotation;
        var center = CapsuleCenter(position, rotation);
        // Exponential damping eases into the surface normal at the same rate across
        // frame rates and motor substeps. Player-controlled yaw remains immediate.
        var blend = 1f - Mathf.Pow(0.5f, deltaTime / tiltHalfLife);
        var rotationStep = Mathf.Min(Quaternion.Angle(rotation, targetRotation) * blend, surfaceRotationSpeed * deltaTime);
        rotation = Quaternion.RotateTowards(rotation, targetRotation, rotationStep);
        // Rotate about the collider centre, so a centre offset does not drive the capsule
        // through the old surface while the root turns onto the new one.
        position += center - CapsuleCenter(position, rotation);
        ResolveOverlaps(ref position, rotation);

        var wasGrounded = IsGrounded;
        IsGrounded = hasSupport;
        if (IsGrounded)
        {
            if (!wasGrounded)
                hoverVelocity = fallVelocity;
            fallVelocity = Vector3.zero;
        }
        else
        {
            if (wasGrounded)
                fallVelocity = hoverVelocity;
            hoverVelocity = Vector3.zero;
            fallVelocity = Vector3.ClampMagnitude(fallVelocity + Vector3.down * (gravity * deltaTime), TerminalFallSpeed);
        }

        // During landing, walk along the sampled surface rather than driving the
        // still-tilted body into the floor while its orientation settles.
        direction = landingSurface != null ? probeDirection : rotation * new Vector3(input.x, 0f, input.y);
        driveVelocity = direction * WalkingSpeed;
        MoveAndSlide(ref position, rotation, (driveVelocity + fallVelocity) * deltaTime);
        if (hasSupport)
            ApplyHover(ref position, rotation, normal, gap + Vector3.Dot(CapsuleCenter(position, rotation) - center, normal), deltaTime);
    }

    private void FixedUpdate()
    {
        // Sweeps stop short of contact, so PhysX never sees a moving kinematic
        // collider. Transfer only the closing speed at the actual blocking face.
        if (!motorEnabled || pushForce <= 0f || driveVelocity.sqrMagnitude < 0.0001f) return;
        if (!TryCast(transform.position, transform.rotation, driveVelocity.normalized,
            SkinWidth + 0.005f, out var hit) || IsClimbable(hit.collider)) return;
        var obstacle = hit.rigidbody;
        if (obstacle == null || obstacle.isKinematic) return;

        var push = Vector3.ProjectOnPlane(-hit.normal, transform.up).normalized;
        float closingSpeed = Vector3.Dot(driveVelocity - obstacle.GetPointVelocity(hit.point), push);
        if (closingSpeed <= 0f || Vector3.Dot(driveVelocity, push) <= 0f) return;
        float impulse = Mathf.Min(pushForce * Time.fixedDeltaTime, obstacle.mass * closingSpeed);
        obstacle.AddForceAtPosition(push * impulse, hit.point, ForceMode.Impulse);
    }

    private void BeginJump(Quaternion rotation, bool vertical)
    {
        if (!IsGrounded || jumping || jumpSpeed <= 0f) return;
        var jumpUp = rotation * Vector3.up;
        var direction = vertical ? jumpUp : (jumpUp + rotation * Vector3.forward).normalized;
        fallVelocity = direction * jumpSpeed;
        hoverVelocity = driveVelocity = Vector3.zero;
        jumping = true;
        landingSurface = null;
        jumpTime = 0f;
        IsGrounded = false;
        supportCollider = null;
        RestoreOriginalParent();
    }

    private bool TryFindLanding(Vector3 position, Quaternion rotation, float dt, out RaycastHit landing)
    {
        var motion = fallVelocity * dt + Vector3.down * (0.5f * gravity * dt * dt);
        // Use all solid layers for occlusion; a non-walkable obstacle must not
        // allow a landing on a climbable surface behind it.
        if (motion.sqrMagnitude > 0.0000001f &&
            TryCast(position, rotation, motion.normalized, motion.magnitude + SkinWidth * 2f, out landing) &&
            IsClimbable(landing.collider) && Vector3.Dot(motion, landing.normal) < -0.00001f)
            return true;

        // MoveAndSlide can remove the downward velocity on contact. Retain a
        // short world-down probe so that resting against a floor ends the jump.
        if (fallVelocity.y <= 0f &&
            TryCast(position, rotation, Vector3.down, SkinWidth * 3f, out landing) &&
            IsClimbable(landing.collider) && landing.normal.y > 0.1f)
            return true;

        landing = default;
        return false;
    }

    private bool TryPredictJumpSurface(Vector3 position, Quaternion rotation, out RaycastHit surface)
    {
        float multiplier = Mathf.Max(1f, jumpPredictionMultiplier);
        float distance = (HoverClearance + surfaceProbeDistance) * multiplier;
        float horizon = Mathf.Max(lookAheadTime * multiplier,
            distance / Mathf.Max(1f, fallVelocity.magnitude));
        // Subdivide the ballistic arc rather than casting along the body's forward
        // axis: orientation may already be changing to meet a different surface.
        const int segments = 12;
        var start = Vector3.zero;
        for (int i = 1; i <= segments; i++)
        {
            float time = horizon * i / segments;
            var end = fallVelocity * time + Vector3.down * (0.5f * gravity * time * time);
            var delta = end - start;
            float length = delta.magnitude;
            if (length > 0.0001f && TryCast(position + start, rotation, delta / length, length + SkinWidth, out surface))
            {
                // The first solid obstacle occludes anything behind it, including
                // non-walkable objects which must not become magnetic supports.
                return IsClimbable(surface.collider) && Vector3.Dot(delta, surface.normal) < -0.00001f;
            }
            start = end;
        }
        surface = default;
        return false;
    }

    private void ApplySurfaceParent()
    {
        // Support colliders that belong to the player are never used as a parent.
        var target = originalParent;
        if (supportCollider != null)
        {
            var support = supportCollider.transform;
            if (support != transform && !support.IsChildOf(transform))
                target = support;
        }

        if (target == surfaceParent)
            return;

        // Keep the world pose, so the hierarchy change never moves the capsule.
        transform.SetParent(target, true);
        surfaceParent = target;
        body.position = transform.position;
        body.rotation = transform.rotation;
    }

    private void RestoreOriginalParent()
    {
        if (body == null || transform.parent == originalParent)
            return;

        transform.SetParent(originalParent, true);
        surfaceParent = originalParent;
        body.position = transform.position;
        body.rotation = transform.rotation;
    }

    private void ApplyHover(ref Vector3 position, Quaternion rotation, Vector3 normal, float gap, float deltaTime)
    {
        // Retain only velocity along this support's normal. Changing from a floor to
        // a wall must not turn the previous vertical response into sideways drift.
        var speed = Vector3.Dot(hoverVelocity, normal);
        var nextGap = Mathf.SmoothDamp(gap, HoverClearance, ref speed,
            Mathf.Max(0.01f, hoverSmoothTime), Mathf.Infinity, deltaTime);
        var correction = nextGap - gap;
        var start = position;
        MoveAndSlide(ref position, rotation, normal * correction);

        // Discard spring velocity that was blocked by solid geometry, rather than
        // accumulating it and releasing a jerk when the obstruction disappears.
        var actualCorrection = Vector3.Dot(position - start, normal);
        hoverVelocity = Mathf.Abs(actualCorrection - correction) > 0.001f
            ? Vector3.zero : normal * speed;
    }

    private bool SampleSupport(Vector3 position, Quaternion rotation, Vector3 direction, out Vector3 normal, out float gap)
    {
        var up = rotation * Vector3.up;
        GetCapsule(position, rotation, out _, out var bottom, out var radius);
        float range = radius + HoverClearance + surfaceProbeDistance;
        var lead = Vector3.ClampMagnitude(direction * (WalkingSpeed * lookAheadTime), stanceRadius);
        var forward = direction.sqrMagnitude > 0.0001f ? direction.normalized : rotation * Vector3.forward;
        var right = Vector3.Cross(up, forward);
        var previous = supportCollider;
        supportCollider = null;
        float strongest = 0f;
        float total = 0f;
        normal = Vector3.zero;
        gap = 0f;

        float ahead = 0f, behind = 0f;

        var slope = Vector3.zero;
        int pairs = 0;
        int half = footprint.Length / 2;
        for (int i = 0; i < footprint.Length; i++)
        {
            footprint[i] = default;
            float angle = i * (Mathf.PI / half);
            // Keep the rear samples behind the body even at full speed.
            float longitudinal = Mathf.Cos(angle);
            var offset = (forward * longitudinal + right * Mathf.Sin(angle)) * stanceRadius +
                lead * Mathf.Max(0f, longitudinal);
            if (!Physics.Raycast(bottom + offset, -up, out var hit, range, surfaceLayers, QueryTriggerInteraction.Ignore) ||
                !IsObstacle(hit.collider)) continue;
            float alignment = Vector3.Dot(hit.normal, up);
            if (alignment <= 0.1f) continue;
            footprint[i] = hit;
            // Opposite samples span separate treads even when all individual
            // normals point straight up. Fit their average rise over run.
            if (i >= half && footprint[i - half].collider != null)
            {
                var span = hit.point - footprint[i - half].point;
                var run = Vector3.ProjectOnPlane(span, up);
                slope += run * (Vector3.Dot(span, up) / Mathf.Max(0.0001f, run.sqrMagnitude));
                pairs++;
            }

            // Project each local tangent plane back to the capsule. A slope
            // sampled ahead should not raise the body by the look-ahead distance.
            float clearance = Vector3.Dot(bottom - hit.point, hit.normal) - radius;
            float weight = alignment * Mathf.Clamp01((range - hit.distance) / surfaceProbeDistance);
            if (longitudinal > 0.5f) ahead += weight;
            if (longitudinal < -0.5f) behind += weight;
            normal += hit.normal * weight;
            gap += Mathf.Max(0f, clearance) * weight;
            total += weight;
            float priority = weight * (hit.collider == previous ? 1.2f : 1f);
            if (priority > strongest)
            {
                strongest = priority;
                supportCollider = hit.collider;
            }
        }

        // A capsule touching the lip of a hole reports a radial edge normal.
        // Fade its influence when the footprint already spans both sides.
        if (TryFindSupport(position, rotation, up, out var support, out var centerGap))
        {
            float weight = 2f * (1f - Mathf.Clamp01(Mathf.Min(ahead, behind)));
            // At an exposed edge only the rear feet still see the old face.
            // Let the capsule turn around the lip before it loses contact.
            if (direction.sqrMagnitude > 0.0001f && ahead == 0f &&
                Vector3.Dot(support.normal, forward) > 0.01f)
            {
                total = gap = 0f;
                normal = Vector3.zero;
                pairs = 0;
            }
            normal += support.normal * weight;
            gap += centerGap * weight;
            total += weight;
            supportCollider = support.collider;
        }

        if (total > 0f)
        {
            normal.Normalize();
            if (pairs >= 2)
            {
                var spanNormal = (up - slope * (2f / pairs)).normalized;
                normal = Vector3.Lerp(normal, spanNormal, 0.5f * pairs / half).normalized;
            }
            gap /= total;
        }

        // Blend into an approaching face as the clearance closes. At rest a
        // nearby wall alone must not steer the spider away from its floor.
        float reach = HoverClearance + surfaceProbeDistance;
        if (direction.sqrMagnitude > 0.0001f && TryCast(position, rotation, forward, reach, out var wall) &&
            IsClimbable(wall.collider) && Vector3.Dot(wall.normal, up) < 0.95f)
        {
            float blend = total > 0f ? Mathf.SmoothStep(0f, 1f, (reach - wall.distance) / (reach - HoverClearance)) : 1f;
            normal = total > 0f ? Vector3.Slerp(normal, wall.normal, blend).normalized : wall.normal;
            float wallGap = Vector3.Dot(bottom - wall.point, wall.normal) - radius;
            gap = Mathf.Lerp(gap, Mathf.Max(0f, wallGap), blend);
            if (blend > 0.5f) supportCollider = wall.collider;
        }
        return supportCollider != null;
    }

    private bool TryFindSupport(Vector3 position, Quaternion rotation, Vector3 up, out RaycastHit hit, out float gap)
    {
        // Inset the query instead of lifting it into nearby ceilings or overhangs.
        GetCapsule(position, rotation, out var top, out var bottom, out var radius);
        var inset = Mathf.Min(SkinWidth, radius * 0.5f);
        gap = 0f;
        if (!TryCast(position, rotation, -up, HoverClearance + surfaceProbeDistance + inset, out hit, inset) ||
            !IsClimbable(hit.collider))
            return false;

        var axis = top - bottom;
        var previousNormal = Vector3.zero;
        for (var iteration = 0; iteration < 4; iteration++)
        {
            var t = axis.sqrMagnitude > 0f
                ? Mathf.Clamp01(Vector3.Dot(hit.point - bottom, axis) / axis.sqrMagnitude) : 0f;
            var separation = bottom + axis * t - hit.point;
            var distance = separation.magnitude;
            gap = Mathf.Max(0f, distance - radius);
            if (distance <= 0.0001f)
                break;

            // Measure from the current capsule to the surface point, then refine it.
            // At an edge, the future contact's tangent plane understates this gap.
            var normal = separation / distance;
            if (iteration == 3 || Vector3.Dot(normal, hit.normal) >= 0.99999f)
            {
                hit.normal = normal;
                break;
            }

            // A stable face normal gives the shortest query on a flat/sloped face.
            // Changing normals at rounded features use the current separation instead.
            var probeNormal = Vector3.Dot(previousNormal, hit.normal) >= 0.99999f ? hit.normal : normal;
            previousNormal = hit.normal;
            if (!TryCast(position, rotation, -probeNormal, gap + inset + SkinWidth, out var refinedHit, inset))
            {
                hit.normal = normal;
                break;
            }
            if (!IsClimbable(refinedHit.collider) || Vector3.Dot(refinedHit.normal, up) <= 0.001f)
                return false;
            hit = refinedHit;
        }
        return true;
    }

    private void MoveAndSlide(ref Vector3 position, Quaternion rotation, Vector3 movement)
    {
        for (var iteration = 0; iteration < 5 && movement.sqrMagnitude > 0.0000000001f; iteration++)
        {
            var distance = movement.magnitude;
            var direction = movement / distance;
            if (!TryCast(position, rotation, direction, distance + SkinWidth, out var hit))
            {
                position += movement;
                break;
            }

            var travel = Mathf.Min(distance, Mathf.Max(0f, hit.distance - SkinWidth));
            position += direction * travel;
            movement = Vector3.ProjectOnPlane(movement - direction * travel, hit.normal);
            if (fallVelocity.sqrMagnitude > 0f && Vector3.Dot(fallVelocity, hit.normal) < 0f)
                fallVelocity = Vector3.ProjectOnPlane(fallVelocity, hit.normal);
        }
        ResolveOverlaps(ref position, rotation);
    }

    private bool TryCast(Vector3 position, Quaternion rotation, Vector3 direction, float distance, out RaycastHit nearestHit,
        float radiusInset = 0f)
    {
        GetCapsule(position, rotation, out var top, out var bottom, out var radius);
        radius -= radiusInset;
        var count = Physics.CapsuleCastNonAlloc(top, bottom, radius, direction, castHits, distance,
            Physics.AllLayers, QueryTriggerInteraction.Ignore);
        var results = count == castHits.Length
            ? Physics.CapsuleCastAll(top, bottom, radius, direction, distance, Physics.AllLayers, QueryTriggerInteraction.Ignore)
            : castHits;
        if (results != castHits)
            count = results.Length;

        var nearest = float.PositiveInfinity;
        nearestHit = default;
        for (var index = 0; index < count; index++)
        {
            var hit = results[index];
            if (hit.distance <= 0f || hit.distance >= nearest || !IsObstacle(hit.collider) ||
                Vector3.Dot(hit.normal, direction) >= -0.001f)
                continue;
            nearest = hit.distance;
            nearestHit = hit;
        }
        return nearestHit.collider != null;
    }

    private void ResolveOverlaps(ref Vector3 position, Quaternion rotation)
    {
        for (var iteration = 0; iteration < 4; iteration++)
        {
            GetCapsule(position, rotation, out var top, out var bottom, out var radius);
            var count = Physics.OverlapCapsuleNonAlloc(top, bottom, radius, overlaps, Physics.AllLayers, QueryTriggerInteraction.Ignore);
            var results = count == overlaps.Length
                ? Physics.OverlapCapsule(top, bottom, radius, Physics.AllLayers, QueryTriggerInteraction.Ignore)
                : overlaps;
            if (results != overlaps)
                count = results.Length;

            var corrected = false;
            for (var index = 0; index < count; index++)
            {
                var obstacle = results[index];
                if (!IsObstacle(obstacle) || !Physics.ComputePenetration(capsule, position, rotation,
                    obstacle, obstacle.transform.position, obstacle.transform.rotation, out var direction, out var distance))
                    continue;
                position += direction * (distance + SkinWidth);
                corrected = true;
            }
            if (!corrected)
                break;
        }
    }

    private Vector3 CapsuleCenter(Vector3 position, Quaternion rotation)
    {
        return position + rotation * Vector3.Scale(capsule.center, transform.lossyScale);
    }

    private void GetCapsule(Vector3 position, Quaternion rotation, out Vector3 top, out Vector3 bottom, out float radius)
    {
        var scale = transform.lossyScale;
        radius = Mathf.Max(0.001f, capsule.radius * Mathf.Max(Mathf.Abs(scale.x), Mathf.Abs(scale.z)));
        var halfSegment = Mathf.Max(0f, capsule.height * Mathf.Abs(scale.y) * 0.5f - radius);
        var center = CapsuleCenter(position, rotation);
        var axis = rotation * Vector3.up * halfSegment;
        top = center + axis;
        bottom = center - axis;
    }

    private bool IsObstacle(Collider obstacle)
    {
        return obstacle != null && !obstacle.transform.IsChildOf(transform) &&
            !Physics.GetIgnoreLayerCollision(gameObject.layer, obstacle.gameObject.layer) &&
            !Physics.GetIgnoreCollision(capsule, obstacle);
    }

    private bool IsClimbable(Collider surface)
    {
        return surface != null && (surfaceLayers.value & (1 << surface.gameObject.layer)) != 0;
    }

    private bool UpdateCursor()
    {
        if (!Application.isFocused)
            return false;
        if (!lockCursor)
        {
            ReleaseCursor();
            return true;
        }

        if (Keyboard.current != null && Keyboard.current.escapeKey.wasPressedThisFrame)
            ReleaseCursor();
        else if (Cursor.lockState != CursorLockMode.Locked && Mouse.current != null && Mouse.current.leftButton.wasPressedThisFrame)
        {
            CaptureCursor();
            // Ignore the cursor displacement caused by capturing it this frame.
            return false;
        }
        return Cursor.lockState == CursorLockMode.Locked;
    }

    private bool CanReadInput(InputAction action, bool readCursorInput)
    {
        return Application.isFocused && (readCursorInput ||
            action.activeControl?.device is Gamepad || action.activeControl?.device is Joystick);
    }

    private void CaptureCursor()
    {
        Cursor.lockState = CursorLockMode.Locked;
        Cursor.visible = false;
        cursorCaptured = true;
    }

    private void ReleaseCursor()
    {
        if (!cursorCaptured)
            return;
        Cursor.lockState = CursorLockMode.None;
        Cursor.visible = true;
        cursorCaptured = false;
    }
}
