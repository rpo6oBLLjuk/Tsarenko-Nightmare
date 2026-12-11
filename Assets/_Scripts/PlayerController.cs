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
    [Tooltip("Downward acceleration in meters per second squared.")]
    [Min(0f)][SerializeField] private float gravity = 20f;

    [Header("Surface Movement")]
    [Tooltip("Surfaces the spider can cling to. Other solid colliders still block movement.")]
    [SerializeField] private LayerMask surfaceLayers = Physics.DefaultRaycastLayers;
    [Tooltip("Maximum gap to a surface, including the distance to start turning onto a wall.")]
    [Min(0.01f)][SerializeField] private float surfaceProbeDistance = 0.35f;
    [Tooltip("Maximum speed of aligning the body's up axis with the surface normal, in degrees per second.")]
    [Min(1f)][SerializeField] private float surfaceRotationSpeed = 360f;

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
    private CapsuleCollider capsule;
    private Rigidbody body;
    private CharacterController legacyController;
    private bool legacyControllerWasEnabled;
    private bool motorEnabled;
    private InputAction moveAction;
    private InputAction lookAction;
    private Vector3 fallVelocity;
    private bool cursorCaptured;

    public Vector3 Velocity { get; private set; }
    public bool IsGrounded { get; private set; }
    public Vector3 SurfaceUp => transform.up;

    private void Awake()
    {
        // Existing instances have a CharacterController. Preserve its authored capsule
        // without requiring a prefab edit; the motor uses an arbitrarily oriented collider.
        legacyController = GetComponent<CharacterController>();
        capsule = GetComponent<CapsuleCollider>();
        if (capsule == null)
            capsule = gameObject.AddComponent<CapsuleCollider>();
        if (legacyController != null)
        {
            capsule.center = legacyController.center;
            capsule.radius = legacyController.radius;
            capsule.height = Mathf.Max(legacyController.height, capsule.radius * 2f);
        }
        capsule.direction = 1;
        body = GetComponent<Rigidbody>();
        if (body == null)
            body = gameObject.AddComponent<Rigidbody>();
    }

    private void OnEnable()
    {
        // Project-wide actions are already enabled. Their lifecycle belongs to the input system.
        var actions = InputSystem.actions;
        moveAction = actions != null ? actions.FindAction("Player/Move") : null;
        lookAction = actions != null ? actions.FindAction("Player/Look") : null;
        if (moveAction == null || lookAction == null)
        {
            Debug.LogError($"{nameof(PlayerController)}: assign project-wide Input Actions containing Player/Move and Player/Look (Vector2).", this);
            enabled = false;
            return;
        }

        legacyControllerWasEnabled = legacyController != null && legacyController.enabled;
        if (legacyController != null)
            legacyController.enabled = false;
        capsule.enabled = true;
        capsule.isTrigger = false;
        body.isKinematic = true;
        body.useGravity = false;
        body.interpolation = RigidbodyInterpolation.None;
        motorEnabled = true;
        fallVelocity = Vector3.zero;
        IsGrounded = false;
        if (lockCursor && Application.isFocused)
            CaptureCursor();
    }

    private void OnDisable()
    {
        fallVelocity = Vector3.zero;
        IsGrounded = false;
        Velocity = Vector3.zero;
        if (motorEnabled && legacyController != null)
        {
            capsule.enabled = false;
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
        var readInput = UpdateCursor();
        var deltaTime = Time.deltaTime;
        if (deltaTime <= 0f || capsule == null || !capsule.enabled || body == null)
        {
            Velocity = Vector3.zero;
            return;
        }

        var input = Vector2.zero;
        var position = body.position;
        var rotation = body.rotation;
        if (readInput)
        {
            var look = lookAction.ReadValue<Vector2>();
            // Pointer input is displacement per frame; stick input is a rotation rate.
            var yaw = lookAction.activeControl?.device is Pointer
                ? look.x * mouseSensitivity
                : Mathf.Clamp(look.x, -1f, 1f) * turnSpeed * deltaTime;
            rotation = Quaternion.AngleAxis(yaw, rotation * Vector3.up) * rotation;
            input = Vector2.ClampMagnitude(moveAction.ReadValue<Vector2>(), 1f);
        }

        var startPosition = position;
        GetCapsule(position, rotation, out _, out _, out var radius);
        // Sweep every displacement; smaller steps also let surface probes follow corners
        // at high speed instead of skipping from one side of a ledge to the other.
        var travel = (moveSpeed + fallVelocity.magnitude + gravity * deltaTime) * deltaTime;
        var steps = Mathf.Clamp(Mathf.CeilToInt(Mathf.Max(deltaTime * 60f, Mathf.Max(
            travel / Mathf.Max(0.05f, radius * 0.25f), surfaceRotationSpeed * deltaTime / 5f))), 1, 64);
        var stepTime = deltaTime / steps;
        for (var index = 0; index < steps; index++)
            MoveOnSurface(ref position, ref rotation, input, stepTime);

        // These setters update the physics pose immediately, before IK targets are evaluated.
        body.position = position;
        body.rotation = rotation;
        body.PublishTransform();
        Velocity = (position - startPosition) / deltaTime;
    }

    private void MoveOnSurface(ref Vector3 position, ref Quaternion rotation, Vector2 input, float deltaTime)
    {
        ResolveOverlaps(ref position, rotation);
        var up = rotation * Vector3.up;
        var direction = rotation * new Vector3(input.x, 0f, input.y);
        var hasSupport = TryFindSupport(position, rotation, up, out var support, out _);
        var wall = default(RaycastHit);
        var hasWall = direction.sqrMagnitude > 0.0001f &&
            TryCast(position, rotation, direction.normalized, surfaceProbeDistance + moveSpeed * deltaTime, out wall) &&
            IsClimbable(wall.collider) && Vector3.Dot(wall.normal, up) < 0.95f;

        var normal = hasWall ? wall.normal : hasSupport ? support.normal : Vector3.up;
        var alignment = Vector3.Dot(up, normal) < -0.9999f
            ? Quaternion.AngleAxis(180f, rotation * Vector3.forward)
            : Quaternion.FromToRotation(up, normal);
        var targetRotation = alignment * rotation;
        var center = CapsuleCenter(position, rotation);
        // Exponential damping eases into the surface normal at the same rate across
        // frame rates and motor substeps. Player-controlled yaw remains immediate.
        var rotationStep = Mathf.Min(Quaternion.Angle(rotation, targetRotation), Mathf.Max(1f, surfaceRotationSpeed) * deltaTime);
        rotation = Quaternion.RotateTowards(rotation, targetRotation, rotationStep);
        // Rotate about the collider centre, so a centre offset does not drive the capsule
        // through the old surface while the root turns onto the new one.
        position += center - CapsuleCenter(position, rotation);
        ResolveOverlaps(ref position, rotation);
        if (hasWall)
        {
            // Establish contact with the new wall while the floor still supports us.
            // Otherwise slow movement can keep selecting the old floor and undo the turn.
            GetCapsule(position, rotation, out var top, out var bottom, out var radius);
            var wallGap = Mathf.Min(Vector3.Dot(top - wall.point, wall.normal),
                Vector3.Dot(bottom - wall.point, wall.normal)) - radius - SkinWidth;
            if (wallGap > 0f)
                MoveAndSlide(ref position, rotation, -wall.normal * Mathf.Min(wallGap, surfaceProbeDistance));
        }

        IsGrounded = hasSupport || hasWall;
        if (IsGrounded)
            fallVelocity = Vector3.zero;
        else
            fallVelocity = Vector3.ClampMagnitude(fallVelocity + Vector3.down * (gravity * deltaTime), TerminalFallSpeed);

        direction = rotation * new Vector3(input.x, 0f, input.y);
        MoveAndSlide(ref position, rotation, (direction * moveSpeed + fallVelocity) * deltaTime);

        up = rotation * Vector3.up;
        if (TryFindSupport(position, rotation, up, out _, out var gap))
        {
            MoveAndSlide(ref position, rotation, -up * gap);
            IsGrounded = true;
            fallVelocity = Vector3.zero;
        }
        else if (!hasWall)
            IsGrounded = false;
    }

    private bool TryFindSupport(Vector3 position, Quaternion rotation, Vector3 up, out RaycastHit hit, out float gap)
    {
        // Lift the query capsule before casting so an existing contact does not become
        // a zero-distance overlap. Rounded edge normals allow the motor to wrap ledges.
        var lift = surfaceProbeDistance + SkinWidth;
        if (TryCast(position + up * lift, rotation, -up, lift + surfaceProbeDistance, out hit) &&
            IsClimbable(hit.collider))
        {
            gap = hit.distance - lift - SkinWidth;
            return true;
        }
        gap = 0f;
        return false;
    }

    private void MoveAndSlide(ref Vector3 position, Quaternion rotation, Vector3 movement)
    {
        for (var iteration = 0; iteration < 5 && movement.sqrMagnitude > 0.0000001f; iteration++)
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

    private bool TryCast(Vector3 position, Quaternion rotation, Vector3 direction, float distance, out RaycastHit nearestHit)
    {
        GetCapsule(position, rotation, out var top, out var bottom, out var radius);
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
