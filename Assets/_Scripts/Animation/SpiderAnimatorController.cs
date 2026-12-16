using UnityEngine;

/// <summary>Publishes motor state before Animator and Animation Rigging evaluation.</summary>
[DisallowMultipleComponent]
[RequireComponent(typeof(Animator), typeof(PlayerController))]
[DefaultExecutionOrder(-50)]
public sealed class SpiderAnimatorController : MonoBehaviour
{
    private static readonly int Speed = Animator.StringToHash("Speed");
    private static readonly int Jumping = Animator.StringToHash("Jumping");
    private static readonly int Grounded = Animator.StringToHash("Grounded");
    private Animator animator;
    private PlayerController motor;

    private void Awake()
    {
        animator = GetComponent<Animator>();
        motor = GetComponent<PlayerController>();
    }

    private void Update()
    {
        // Velocity excludes platform transport. Only travel in the surface plane
        // drives the gait; settling to hover height should not start a walk.
        float speed = Vector3.ProjectOnPlane(motor.Velocity, motor.SurfaceUp).magnitude;
        float normalized = motor.MoveSpeed > 0f ? speed / motor.MoveSpeed : 0f;
        float gait = speed < 0.05f ? 0f : Mathf.Min(motor.IsSprinting ? 2f : 1f, normalized);
        if (motor.IsSprinting && speed >= 0.05f) gait = Mathf.Min(2f, normalized * 1.25f);
        animator.SetFloat(Speed, gait, 0.08f, Time.deltaTime);
        animator.SetBool(Jumping, motor.IsJumping);
        animator.SetBool(Grounded, motor.IsGrounded);
    }
}
