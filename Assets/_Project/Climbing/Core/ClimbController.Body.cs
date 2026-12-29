using UnityEngine;

namespace Game.Climbing
{
    /// <summary>
    /// ClimbController — floor safety. Climbing writes the transform directly (no CharacterController
    /// sweep), so every downward placement goes through <see cref="ClampToFloor"/>: hang formulas and
    /// wall probes only know about holds and walls, and will happily put the feet underground.
    /// </summary>
    public partial class ClimbController
    {
        private const float FloorSkin = 0.02f;          // rest this far above the floor
        private const float FloorContact = 0.05f;       // feet within this of the floor = touching it
        private const float WalkableNormalY = 0.7f;     // ~45°: flatter counts as floor, steeper as wall (never both)
        private const float SnapStepUp = 0.6f;          // a teleport may land on ground this much higher
        private const float MoveStepUp = 0.05f;         // continuous moves: only floors crossed from above

        private static readonly RaycastHit[] _floorHits = new RaycastHit[16];

        /// <summary>Solid ground layers minus the player's own.</summary>
        private int FloorMask() => mantleSurfaceMask & ~(1 << gameObject.layer);

        /// <summary>
        /// Moves the body to <paramref name="target"/>, stopping on any floor it would pass through on
        /// the way down from <paramref name="previous"/>. Only floors at or below the previous feet
        /// count — a ledge the climber is rising past must not pull the body up onto it.
        /// Returns true when the feet ended up on (or within contact distance of) the floor.
        /// </summary>
        private bool PlaceBody(Vector3 previous, Vector3 target, float stepUp)
        {
            float ceiling = previous.y + stepUp;
            float top = Mathf.Max(ceiling, target.y) + 0.1f;
            Vector3 origin = new Vector3(target.x, top, target.z);
            bool touching = false;
            if (FindFloor(origin, top - target.y + FloorContact, ceiling, out float floorY))
            {
                target.y = Mathf.Max(target.y, floorY + FloorSkin);
                touching = target.y - floorY <= FloorContact;
            }
            transform.position = target;
            return touching;
        }

        /// <summary>Distance from the feet down to the floor, or infinity if none within <paramref name="maxDistance"/>.</summary>
        private float FloorClearance(float maxDistance)
        {
            Vector3 feet = transform.position;
            return FindFloor(feet + Vector3.up * 0.1f, maxDistance + 0.1f, float.MaxValue, out float floorY)
                ? Mathf.Max(0f, feet.y - floorY)
                : float.PositiveInfinity;
        }

        /// <summary>Highest walkable surface under <paramref name="origin"/> no higher than <paramref name="maxY"/>.
        /// Walks every hit (not just the first) so held items and too-high ledges are looked past.</summary>
        private bool FindFloor(Vector3 origin, float distance, float maxY, out float floorY)
        {
            floorY = float.NegativeInfinity;
            int n = Physics.RaycastNonAlloc(origin, Vector3.down, _floorHits, distance, FloorMask(),
                                            QueryTriggerInteraction.Ignore);
            for (int i = 0; i < n; i++)
            {
                RaycastHit h = _floorHits[i];
                if (h.normal.y < WalkableNormalY || h.point.y > maxY || h.point.y <= floorY) continue;
                if (h.collider.transform.IsChildOf(transform)) continue;   // held tools etc.
                floorY = h.point.y;
            }
            return floorY > float.NegativeInfinity;
        }

        /// <summary>
        /// A slide reached the floor. Faster than <see cref="slideRagdollSpeed"/> the body tumbles from
        /// exactly where it is; slower, the climb just ends and locomotion takes over, feet on the ground.
        /// The climb is released FIRST in both cases, as a landing — the ground stopped this fall, so a
        /// tether has nothing to catch.
        /// </summary>
        private void LandFromSlide(float speed)
        {
            bool tumble = speed > slideRagdollSpeed && _ragdoll != null;
            if (logClimbEvents)
                Debug.Log($"[ClimbController] Slide hit the ground at {speed:0.0} m/s → {(tumble ? "ragdoll" : "landing")}.");

            Vector3 along = Vector3.ProjectOnPlane(Vector3.down, _slideWallNormal);
            Vector3 velocity = (along.sqrMagnitude > 1e-4f ? along.normalized : Vector3.down) * speed;

            _motor?.SetVerticalVelocity(0f);
            _useBufferTimer = 0f;
            ParkBaseLayerGrounded();
            FinishRelease(ClimbEndKind.Landed);

            if (!tumble) return;
            // PlayerRagdoll adds the CharacterController's own velocity, which is still the stale
            // pre-grab fall (climbing never called Move) — cancel it so only the slide's speed carries.
            CharacterController cc = _motor?.Controller;
            Vector3 stale = cc != null && cc.enabled ? cc.velocity : Vector3.zero;
            _ragdoll.TriggerRagdoll(velocity - stale);
        }

        /// <summary>Puts the BASE animator layer in grounded idle before the climb layer stops hiding it:
        /// a climb grabbed mid-air froze the locomotion flags in flight (no motor ticks under external
        /// control), so the falling pose would flash until TickGrounded refreshes them.</summary>
        private void ParkBaseLayerGrounded()
        {
            if (_animator == null) return;
            _animator.SetBool(_hBaseGrounded, true);
            _animator.SetBool(_hBaseJump, false);
            _animator.SetBool(_hBaseFreeFall, false);
        }

        /// <summary>
        /// Keeps hands on a surface that moves or turns under them (the holds are re-read from the
        /// surface; the pinned body and facing ride along). Costs two compares on a static surface.
        /// </summary>
        private void TrackSurfaceMotion()
        {
            if (_currentSurface == null) return;
            Transform st = _currentSurface.transform;
            if (st.position == _surfacePos && st.rotation == _surfaceRot) return;

            Quaternion turn = st.rotation * Quaternion.Inverse(_surfaceRot);
            _attachPinPos = st.position + turn * (_attachPinPos - _surfacePos);
            _surfacePos = st.position;
            _surfaceRot = st.rotation;

            HoldSpatialGrid grid = _currentSurface.Grid;
            if (grid == null) return;
            RefreshHand(grid, true);
            RefreshHand(grid, false);

            // Carry the facing by the yaw part of the turn (bodies stay upright).
            Vector3 fwd = Vector3.ProjectOnPlane(turn * Vector3.forward, Vector3.up);
            if (fwd.sqrMagnitude < 1e-4f) return;
            Quaternion yaw = Quaternion.LookRotation(fwd, Vector3.up);
            _bracedBodyRot = yaw * _bracedBodyRot;
            _rotTweenFrom = yaw * _rotTweenFrom;
            _rotTweenTo = yaw * _rotTweenTo;
            _freeHangFacing = yaw * _freeHangFacing;
        }

        private void RefreshHand(HoldSpatialGrid grid, bool right)
        {
            int hold = right ? _rhHold : _lhHold;
            if (hold < 0 || hold >= grid.Count) return;
            SetHandHold(right, hold, grid.WorldRotation(hold));
            if (right ? _rHandAttached : _lHandAttached)
                _rig.UpdateTarget(right ? ClimbEffector.RightHand : ClimbEffector.LeftHand,
                                  grid.WorldPosition(hold), grid.WorldRotation(hold));
        }
    }
}
