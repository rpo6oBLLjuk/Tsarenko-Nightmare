using System.Collections.Generic;
using UnityEngine;

/// <summary>Surface queries shared by all legs of one spider. Distances are in world units.</summary>
internal sealed class SpiderFootProbe
{
    internal struct Contact
    {
        public Collider surface;
        private Vector3 localPoint;
        private Vector3 localNormal;

        public Contact(RaycastHit hit)
        {
            surface = hit.collider;
            var frame = surface.transform;
            localPoint = frame.InverseTransformPoint(hit.point);
            localNormal = frame.localToWorldMatrix.transpose.MultiplyVector(hit.normal).normalized;
        }

        public bool Valid => surface != null && surface.enabled && !surface.isTrigger && surface.gameObject.activeInHierarchy;
        public Vector3 Normal => surface.transform.worldToLocalMatrix.transpose.MultiplyVector(localNormal).normalized;
        public Vector3 Position(float offset) => surface.transform.TransformPoint(localPoint) + Normal * offset;
    }

    internal struct Chain
    {
        public Vector3 hip, hint;
        public float upper, lower, minReach, maxReach;

        public bool CanReach(Vector3 point)
        {
            float distance = (point - hip).sqrMagnitude;
            return distance >= minReach * minReach && distance <= maxReach * maxReach;
        }

        public Vector3 Clamp(Vector3 point, Vector3 up)
        {
            var delta = point - hip;
            float distance = delta.magnitude;
            if (distance < 0.0001f) return hip - up * minReach;
            return hip + delta * (Mathf.Clamp(distance, minReach, maxReach) / distance);
        }

        // Same bend plane as TwoBoneIKConstraint with full hint weight.
        public Vector3 Knee(Vector3 point)
        {
            var axis = point - hip;
            float distance = Mathf.Max(0.0001f, axis.magnitude);
            axis /= distance;
            float along = (upper * upper - lower * lower + distance * distance) / (2f * distance);
            float bend = Mathf.Sqrt(Mathf.Max(0f, upper * upper - along * along));
            return hip + axis * along + Vector3.ProjectOnPlane(hint - hip, axis).normalized * bend;
        }
    }

    private RaycastHit[] hits = new RaycastHit[16];
    private Transform self;
    private int mask;
    private bool checkBones;
    private Vector3 up, right, center;
    private float height, depth, radius, offset, minDot, wrapDepth;
    private float wallReach, wallHeight, gripDepth;
    private int samples;

    public void Configure(Transform body, Transform ignore, int layers, float above, float below,
        float footRadius, float footOffset, float maxAngle, float wrap, int inwardSamples, bool preventClipping)
    {
        self = ignore;
        mask = layers;
        up = body.up;
        right = body.right;
        center = ignore.position;
        checkBones = preventClipping;
        height = above;
        depth = below;
        radius = footRadius;
        offset = footOffset;
        minDot = Mathf.Cos(maxAngle * Mathf.Deg2Rad) - 0.0001f;
        wrapDepth = Mathf.Min(wrap, depth);
        samples = inwardSamples;
    }

    public void ConfigureCorners(float reach, float rise, float drop)
    {
        wallReach = reach;
        wallHeight = rise;
        gripDepth = Mathf.Min(drop, wrapDepth);
    }

    private Chain chain;
    private Vector3 desired;
    private float bestScore;
    private Contact best;

    public bool CanKeep(Chain leg, Contact contact)
    {
        if (!contact.Valid || (mask & (1 << contact.surface.gameObject.layer)) == 0) return false;
        var point = contact.Position(offset);
        return leg.CanReach(point) && Vector3.Dot(contact.Normal, up) >= minDot && Clear(leg, point, contact.Normal);
    }

    public bool IsWallBrace(Contact contact)
    {
        return wallReach > 0f && contact.Valid && Mathf.Abs(Vector3.Dot(contact.Normal, up)) <= 0.4f &&
            Vector3.Dot(contact.Position(0f) - center, up) > wallHeight * 0.5f;
    }

    // Only probe the neighbourhood on a conflict. On a rail the direction
    // perpendicular to the reach of the foot usually runs along the rail.
    public Contact Separate(Chain leg, Contact contact, Vector3 goal, List<Vector3> occupied, float spacing)
    {
        var point = contact.Position(offset);
        if (!Occupied(point, occupied, spacing)) return contact;

        chain = leg;
        desired = goal;
        best = default;
        bestScore = float.PositiveInfinity;
        var normal = contact.Normal;
        var tangent = Vector3.Cross(normal, goal - point).normalized;
        if (tangent == Vector3.zero) tangent = Vector3.Cross(normal, up).normalized;
        if (tangent == Vector3.zero) tangent = right;
        var start = point + normal * spacing;
        var turn = Quaternion.AngleAxis(45f, normal);
        for (int i = 0; i < 8; i++)
        {
            var origin = start + tangent * (spacing * 1.1f);
            tangent = turn * tangent;
            if (!Cast(origin, -normal, 2f * spacing + offset, 0f, out var hit) || hit.collider != contact.surface) continue;
            if (!Occupied(hit.point + hit.normal * offset, occupied, spacing)) Consider(hit);
        }
        return best.Valid ? best : contact;
    }

    private static bool Occupied(Vector3 point, List<Vector3> occupied, float spacing)
    {
        foreach (var other in occupied)
            if ((point - other).sqrMagnitude < spacing * spacing) return true;
        return false;
    }

    // When a turning shin grazes a riser, first try a small correction on the
    // current tread. Jumping directly to the next tread skips the entire swing.
    public Contact Recover(Chain leg, Contact previous, Contact fallback)
    {
        if (!previous.Valid || radius <= 0f) return fallback;
        var normal = previous.Normal;
        if (Vector3.Dot(normal, up) < minDot) return fallback;
        chain = leg;
        desired = previous.Position(offset);
        bestScore = fallback.Valid ? (fallback.Position(offset) - desired).sqrMagnitude : float.PositiveInfinity;
        if (bestScore <= radius * radius) return fallback;
        best = default;

        var towardHip = Vector3.ProjectOnPlane(leg.hip - desired, normal).normalized;
        if (towardHip.sqrMagnitude < 0.001f) towardHip = Vector3.ProjectOnPlane(right, normal).normalized;
        var across = Vector3.Cross(normal, towardHip);
        var start = desired + normal * radius;
        float distance = radius * 2f + offset;
        for (int i = 1; i <= 2 && !best.Valid; i++)
        {
            float shift = i * radius;
            Sample(start + towardHip * shift, -normal, distance);
            Sample(start - towardHip * shift, -normal, distance);
            Sample(start + across * shift, -normal, distance);
            Sample(start - across * shift, -normal, distance);
        }
        // Search around a lip along the surface as well as across it. On stairs
        // this finds the riser or its top edge before skipping a whole tread.
        if (!best.Valid)
        {
            var knee = leg.Knee(leg.Clamp(desired, up));
            Sweep(knee, desired - knee);
            var above = desired + up * (3f * radius);
            Sample(above, -up, 5f * radius, radius);
            for (int i = 1; i <= 3; i++)
            {
                var rim = desired + normal * (i * radius);
                Sweep(rim, towardHip * (3f * radius));
                Sample(rim + towardHip * radius, -normal, (i + 1) * radius);
            }
        }
        return best.Valid ? best : fallback;
    }

    public Contact Find(Chain leg, Vector3 goal, Contact support = default)
    {
        chain = leg;
        desired = goal;
        best = default;
        bestScore = float.PositiveInfinity;

        // At an inside corner a perfect floor hit is still possible. Look along
        // this leg's footprint before accepting that hit, even while standing still.
        var outward = Vector3.ProjectOnPlane(goal - center, up);
        var rim = center + outward;
        if (wallReach > 0f && TryGrip(center + up * wallHeight, outward, wallReach, support))
            return best;

        var origin = goal + up * height;
        Sample(origin, -up, height + depth);
        if (bestScore < 0.04f && Vector3.Dot(best.Normal, up) > 0.995f)
            return best;

        // On an outside corner the foot is already beyond the lip. Cast back
        // towards the body from below it so the side wins over the rim itself.
        if (!best.Valid && gripDepth > 0f && TryGrip(rim - up * gripDepth, -outward, 0f, support))
            return best;

        if (radius > 0f) Sample(origin, -up, height + depth, radius);
        var inward = -outward;
        var lateral = Vector3.Project(inward, right);
        var forward = inward - lateral;
        var below = goal - up * wrapDepth;

        // Find a rim even when the vertical column misses it entirely. Axis sweeps keep
        // the feet spread along a narrow beam instead of converging at the body centre.
        // The first side hit also tells us the cross-section of a rail. Approach
        // perpendicular to it, even when neither spider axis follows the rail.
        if (inward.sqrMagnitude > 0.0001f && Cast(rim, inward.normalized, inward.magnitude + radius, radius, out var edge))
        {
            Consider(edge);
            var across = Vector3.Project(inward, Vector3.ProjectOnPlane(edge.normal, up));
            if (across.sqrMagnitude > 0.0001f)
            {
                Sweep(rim, across, radius);
                Sample(origin + across, -up, height + depth);
            }
        }
        Sweep(rim, lateral, radius);
        Sweep(rim, forward, radius);
        Sweep(rim + up * radius, inward - up * (wrapDepth + radius));
        Sweep(leg.hip, below - leg.hip);
        Sweep(leg.hip, Vector3.ProjectOnPlane(goal - leg.hip, up));

        var side = Vector3.Cross(up, inward).normalized * radius;
        // Test the centre lines independently. These still catch a blade-thin beam
        // if a wider sweep starts overlapped or only grazes the end of the beam.
        Sample(origin + lateral, -up, height + depth);
        Sample(origin + forward, -up, height + depth);
        for (int i = 1; i <= samples; i++)
        {
            float t = (float)i / samples;
            var sample = origin + inward * t;
            Sample(sample, -up, height + depth);
            Sweep(rim - up * (wrapDepth * t), inward);
            if (i == 1 && radius > 0f)
            {
                Sample(origin + side, -up, height + depth);
                Sample(origin - side, -up, height + depth);
            }
        }
        // A probe beyond the outside of a staircase can see a long vertical
        // flank. Check just inside its lip before committing to a deep grip.
        if (best.Valid && radius > 0f && Vector3.Dot(best.Normal, up) < 0.25f)
        {
            var edgePoint = best.Position(0f);
            var inside = Vector3.ProjectOnPlane(-best.Normal, up).normalized;
            var above = origin + Vector3.ProjectOnPlane(edgePoint - goal, up);
            Sample(above + inside * (radius * 0.25f), -up, height + depth);
            Sample(above + inside * radius, -up, height + depth);
        }
        return best;
    }

    private bool TryGrip(Vector3 origin, Vector3 direction, float extraReach, Contact support)
    {
        float distance = direction.magnitude;
        if (distance < 0.001f) return false;
        var ray = direction / distance;
        // Measure reach perpendicular to the wall. An oblique leg needs a longer
        // discovery ray, then a second cast to keep its place along the wall.
        const float minFacing = 0.5f;
        float margin = Mathf.Min(extraReach * 0.25f, 0.08f);
        if (!Cast(origin, ray, distance + (extraReach + margin) / minFacing, 0f, out var hit))
            return false;

        if (Mathf.Abs(Vector3.Dot(hit.normal, up)) > 0.4f) return false;
        var across = Vector3.ProjectOnPlane(-hit.normal, up).normalized;
        if (Vector3.Dot(across, ray) < minFacing) return false;
        if (support.Valid && support.surface == hit.collider && Vector3.Dot(support.Normal, hit.normal) > 0.95f)
            extraReach += margin;
        if (Vector3.Dot(hit.point - origin - direction, across) > extraReach) return false;

        var start = origin + (extraReach > 0f ? Vector3.ProjectOnPlane(direction, across) : Vector3.zero);
        if (Cast(start, across, Vector3.Dot(direction, across) + extraReach + 0.001f, 0f, out var projected) &&
            Vector3.Dot(projected.normal, hit.normal) > 0.95f)
            Consider(projected);
        if (!best.Valid) Consider(hit);
        return best.Valid;
    }

    private void Sweep(Vector3 start, Vector3 delta, float sweepRadius = 0f)
    {
        float distance = delta.magnitude;
        if (distance > 0.001f)
            Sample(start, delta / distance, distance + radius, sweepRadius);
    }

    private void Sample(Vector3 start, Vector3 direction, float distance, float sweepRadius = 0f)
    {
        if (Cast(start, direction, distance, sweepRadius, out var hit)) Consider(hit);
    }

    private void Consider(RaycastHit hit)
    {
        float alignment = Vector3.Dot(hit.normal, up);
        if (alignment < minDot) return;

        var point = hit.point + hit.normal * offset;
        var delta = point - desired;
        float vertical = Vector3.Dot(delta, up);
        if (vertical > height + offset || vertical < -depth - offset) return;
        if (!chain.CanReach(point)) return;

        // Prefer the original footprint, with a penalty for straightening the knee
        // and for vertical faces when a nearby stair tread is available.
        float extension = Mathf.Max(0f, Vector3.Distance(point, chain.hip) - chain.maxReach * 0.85f);
        float score = delta.sqrMagnitude - 0.45f * Mathf.Clamp01(alignment) * vertical * vertical +
            2f * extension * extension + 0.055f * (1f - alignment);
        if (score >= bestScore || !Clear(chain, point, hit.normal)) return;
        best = new Contact(hit);
        bestScore = score;
    }

    private bool Clear(Chain leg, Vector3 point, Vector3 normal)
    {
        if (!checkBones) return true;
        var knee = leg.Knee(point);
        return Vector3.Dot(knee - point, normal) > -offset &&
            !Blocked(leg.hip, knee) && !Blocked(knee, point);
    }

    public bool SwingClear(Chain leg, Vector3 point)
    {
        if (!checkBones) return true;
        var knee = leg.Knee(point);
        return !Blocked(leg.hip, knee) && !Blocked(knee, point);
    }

    private bool Blocked(Vector3 from, Vector3 to)
    {
        var delta = to - from;
        float distance = delta.magnitude;
        return distance > 0.005f && Cast(from, delta / distance, distance - 0.004f, 0f, out _);
    }

    private bool Cast(Vector3 from, Vector3 direction, float distance, float sweepRadius, out RaycastHit nearest)
    {
        const QueryTriggerInteraction triggers = QueryTriggerInteraction.Ignore;
        int count;
        // A full NonAlloc buffer can contain an arbitrary subset of the hits.
        while (true)
        {
            count = sweepRadius > 0f
                ? Physics.SphereCastNonAlloc(from, sweepRadius, direction, hits, distance, mask, triggers)
                : Physics.RaycastNonAlloc(from, direction, hits, distance, mask, triggers);
            if (count < hits.Length) break;
            hits = new RaycastHit[hits.Length * 2];
        }
        nearest = default;
        float closest = float.PositiveInfinity;
        for (int i = 0; i < count; i++)
        {
            var hit = hits[i];
            if (hit.distance <= 0f || hit.distance >= closest || hit.collider.transform.IsChildOf(self)) continue;
            nearest = hit;
            closest = hit.distance;
        }
        return closest < float.PositiveInfinity;
    }
}
