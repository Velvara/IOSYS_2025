using UnityEngine;

namespace Game.Climbing
{
    /// <summary>
    /// ClimbController — traversal: braced hand-over-hand stepping and free-hang brachiation
    /// (turn via arc-steps, then leapfrog). Which hold a hand takes is decided in ClimbController.HoldSearch.cs.
    /// </summary>
    public partial class ClimbController
    {
        /// <summary>
        /// Move-input traversal: when no hand is mid-move, step the trailing hand toward a hold in the
        /// input direction (in the LOCAL surface plane); the body follows via UpdateBodyPose. Surface-
        /// aware (follows curvature); no feet / no sway yet.
        /// </summary>
        private void HandleTraversal(float dt)
        {
            if (_moveCooldown > 0f) _moveCooldown -= dt;
            if (_input == null) return;

            Vector2 mv = _input.MoveInput;
            UpdateLateralLatch(mv.x);   // every frame, so a quick release between steps is seen
            if (_rig.AnyMoving || _moveCooldown > 0f) return;
            if (mv.sqrMagnitude < minMoveInput * minMoveInput) return;

            // Post-slide dormant hang: the first move input wakes the rig and goes STRAIGHT into
            // traversal — no pre-attach. Each hand leaves the animation only when IT steps (per-limb
            // lazy attach in TryStepHand/TryStepHandArc), moving directly from its animated position
            // to its own traversal hold.
            if (_phase == Phase.Dormant) WakeRigForTraversal();

            // Free hang = brachiation: turn to face the input first, then traverse (separate model).
            if (_freeHang) { HandleFreeHangTraversal(mv); return; }

            // Input on the surface's tangent plane: y = up the surface, x = along it.
            Vector3 avgOut = AvgOutward();
            Vector3 upRef = (alignTorsoToTrunkAxis && IsTrunk) ? TrunkUp() : Vector3.up;   // trunks: toward the tip
            Vector3 xDir = LateralDir(avgOut, upRef);
            Vector3 yDir = Vector3.ProjectOnPlane(upRef, avgOut);
            if (yDir.sqrMagnitude < 1e-4f) yDir = Vector3.Cross(avgOut, xDir);
            Vector3 traverseDir = xDir.normalized * mv.x + yDir.normalized * mv.y;
            if (traverseDir.sqrMagnitude < 1e-4f) return;
            traverseDir.Normalize();

            Vector3 rhPos = _rig.GetCurrentPosition(ClimbEffector.RightHand);
            Vector3 lhPos = _rig.GetCurrentPosition(ClimbEffector.LeftHand);

            // Try the TRAILING hand first (less advanced along traverseDir, measured RELATIVE to the
            // other hand). If it's blocked — anti-cross, caught up, or no reachable hold — try the
            // OTHER hand instead. That turns the deadlock (trailing hand caught up to the lead but
            // can't cross, so the lead never gets its turn) into a natural shuffle gait.
            // Level hands take turns (otherwise the right one would always lead).
            float lead = Vector3.Dot(rhPos - lhPos, traverseDir);
            bool primaryRight = Mathf.Abs(lead) < 0.05f ? !_lastStepRight : lead < 0f;
            if (TryStepHand(primaryRight, rhPos, lhPos, traverseDir) ||
                TryStepHand(!primaryRight, rhPos, lhPos, traverseDir))
                StartBracedTurn();   // begin the per-step rotation tween toward the new facing
            else
                _moveCooldown = traverseRetryInterval;   // stuck — don't search again every frame
        }

        /// <summary>
        /// Decides which way "stick right" goes along the wall, ONCE per push of the stick: whichever
        /// wall direction looks right on screen at that moment. It then stays put until the stick is
        /// released or reversed — re-reading the camera every step flipped the direction as soon as the
        /// climber turned an inner corner and the wall ran along the view.
        /// </summary>
        private void UpdateLateralLatch(float x)
        {
            float side = Mathf.Abs(x) < 0.15f ? 0f : Mathf.Sign(x);
            if (side == _latchedStick) return;
            _latchedStick = side;
            _lateralSign = 0f;   // resolved on the next step, against the wall faced then
        }

        /// <summary>"Right" along the surface for the current stick push (unsigned length).</summary>
        private Vector3 LateralDir(Vector3 avgOut, Vector3 upRef)
        {
            if (_cam == null && Camera.main != null) _cam = Camera.main.transform;
            Vector3 camRight = _cam != null ? _cam.right : transform.right;

            // Trunks keep the plain screen mapping: on a leaning limb "right" may well be along the trunk.
            if (IsTrunk)
            {
                Vector3 onTrunk = Vector3.ProjectOnPlane(camRight, avgOut);
                return onTrunk.sqrMagnitude < 1e-4f ? transform.right : onTrunk;
            }

            Vector3 wallRight = Vector3.Cross(upRef, -avgOut);
            if (wallRight.sqrMagnitude < 1e-4f) wallRight = transform.right;
            if (_lateralSign == 0f) _lateralSign = Vector3.Dot(camRight, wallRight) >= 0f ? 1f : -1f;
            return wallRight * _lateralSign;
        }

        /// <summary>
        /// Attempts to step one hand to a new hold for the current input direction. Handles the
        /// close-the-gap (over-extended) case. Returns true if a hold was found and the move started.
        /// </summary>
        private bool TryStepHand(bool moveRight, Vector3 rhPos, Vector3 lhPos, Vector3 traverseDir)
        {
            StepPlan plan = PlanStep(moveRight, rhPos, lhPos, traverseDir);
            UpdateLanes(traverseDir);
            int hold = FindStepHold(plan, moveRight);
            if (hold < 0) return false;

            // Grip roll against the hold this hand is about to RELEASE (risk paint, Free surfaces only).
            // A failed roll aborts the step — the slip owns the frame (return true: the step "happened").
            if (TrySlipOnStep(moveRight)) return true;

            Vector3 target = _currentSurface.Grid.WorldPosition(hold);
            RecordStep(moveRight, target - plan.From, Vector3.Cross(plan.Normal, plan.Dir));
            StartHandMove(moveRight, hold);
            return true;
        }

        private StepPlan PlanStep(bool moveRight, Vector3 rhPos, Vector3 lhPos, Vector3 traverseDir) => new StepPlan
        {
            From = moveRight ? rhPos : lhPos,
            Other = moveRight ? lhPos : rhPos,
            FromNormal = moveRight ? _rhNormal : _lhNormal,
            Dir = traverseDir,
            Grip = AvgOutward(),
            Normal = AvgSurfaceNormal(),
            BodyRight = transform.right,
            Side = moveRight ? 1f : -1f,
            // Over-extended → bring the trailing hand toward the other one instead of reaching further.
            CloseGap = Vector3.Distance(rhPos, lhPos) > maxHandSeparation
        };

        /// <summary>Sends a hand to a hold: shared tail of every step.</summary>
        private void StartHandMove(bool right, int hold)
        {
            ClimbEffector hand = right ? ClimbEffector.RightHand : ClimbEffector.LeftHand;
            HoldSpatialGrid grid = _currentSurface.Grid;
            Quaternion rot = grid.WorldRotation(hold);
            AttachHandIfLoose(right, hand);              // per-limb lazy attach: depart from the LIVE animated hand
            _rig.SetPoseTarget(hand, grid.WorldPosition(hold), rot, traverseMoveDuration);
            SetHandHold(right, hold, rot);
            _moveCooldown = moveInterval;
            ReleaseAttachOffset(traverseMoveDuration);   // first step after a slide attach un-pins the body
        }

        /// <summary>Per-limb lazy attach (post-slide): a hand that hasn't touched a hold yet still
        /// follows the animation (effector weight 0). The moment it steps, re-seed its effector on the
        /// live bone and weight it in — the hand moves straight from its animated pose to its hold.</summary>
        private void AttachHandIfLoose(bool right, ClimbEffector hand)
        {
            if (right ? _rHandAttached : _lHandAttached) return;
            SeedHandEffector(right);
            _rig.SetEffectorWeight(hand, 1f);
            if (right) _rHandAttached = true; else _lHandAttached = true;
        }

        /// <summary>
        /// Free-hang traversal = brachiation. The body first TURNS to face the (camera-relative) input
        /// direction, then travels. The turn is realised through hand-steps — one hand pivots on the
        /// other and swings around an arc, rotating the hand pair (and the body facing) a little each
        /// step — so a full re-face takes several holds. No forward progress until the body faces within
        /// freeHangMoveAngle of the input; then the hands leapfrog forward in the facing direction.
        /// </summary>
        private void HandleFreeHangTraversal(Vector2 mv)
        {
            if (_cam == null && Camera.main != null) _cam = Camera.main.transform;
            Vector3 camF = Vector3.ProjectOnPlane(_cam != null ? _cam.forward : transform.forward, Vector3.up);
            Vector3 camR = Vector3.ProjectOnPlane(_cam != null ? _cam.right : transform.right, Vector3.up);
            if (camF.sqrMagnitude < 1e-4f) camF = Vector3.ProjectOnPlane(transform.forward, Vector3.up);
            if (camR.sqrMagnitude < 1e-4f) camR = Vector3.ProjectOnPlane(transform.right, Vector3.up);
            if (camF.sqrMagnitude < 1e-4f || camR.sqrMagnitude < 1e-4f) return;

            Vector3 wish = camR.normalized * mv.x + camF.normalized * mv.y;
            if (wish.sqrMagnitude < 1e-4f) return;
            wish.Normalize();

            if (_freeHangFacing.sqrMagnitude < 1e-4f) _freeHangFacing = wish;

            float angleErr = Vector3.SignedAngle(_freeHangFacing, wish, Vector3.up);

            if (Mathf.Abs(angleErr) > freeHangMoveAngle)
            {
                // TURN: rotate the hand pair toward the input — one hand-step at a time, no net travel.
                // Commit the facing rotation only when a hand actually steps, so the turn is paced by holds.
                float stepDeg = Mathf.Clamp(angleErr, -freeHangTurnPerStep, freeHangTurnPerStep);
                bool stepRight = stepDeg < 0f;   // turning clockwise (right) → reach the right hand around first
                if (TryStepHandArc(stepRight, stepDeg) || TryStepHandArc(!stepRight, stepDeg))
                    _freeHangFacing = (Quaternion.AngleAxis(stepDeg, Vector3.up) * _freeHangFacing).normalized;
                else
                    _moveCooldown = traverseRetryInterval;   // no hold to arc to — pause the search
            }
            else
            {
                // Facing the input (within tolerance) → finish the last few degrees and leapfrog forward.
                _freeHangFacing = Vector3.RotateTowards(_freeHangFacing, wish, Mathf.Deg2Rad * freeHangTurnPerStep, 0f);
                Vector3 rhPos = _rig.GetCurrentPosition(ClimbEffector.RightHand);
                Vector3 lhPos = _rig.GetCurrentPosition(ClimbEffector.LeftHand);
                bool primaryRight = Vector3.Dot(rhPos - lhPos, wish) <= 0f;
                if (!TryStepHand(primaryRight, rhPos, lhPos, wish) &&
                    !TryStepHand(!primaryRight, rhPos, lhPos, wish))
                    _moveCooldown = traverseRetryInterval;   // stuck — pause the search
            }
        }

        /// <summary>
        /// Steps one hand along an arc around the OTHER (pivot) hand by <paramref name="stepDeg"/> about
        /// world up, walking the hand pair around to rotate the body's facing. Returns true if a hold was found.
        /// </summary>
        private bool TryStepHandArc(bool moveRight, float stepDeg)
        {
            ClimbEffector hand = moveRight ? ClimbEffector.RightHand : ClimbEffector.LeftHand;
            ClimbEffector pivotE = moveRight ? ClimbEffector.LeftHand : ClimbEffector.RightHand;
            Vector3 fromPos = _rig.GetCurrentPosition(hand);
            Vector3 pivot = _rig.GetCurrentPosition(pivotE);
            Vector3 ideal = pivot + Quaternion.AngleAxis(stepDeg, Vector3.up) * (fromPos - pivot);

            int hold = FindArcHold(ideal, fromPos, pivot);
            if (hold < 0) return false;

            // Grip roll on the released hold (free hang has no wall below — a failed roll falls outright).
            if (TrySlipOnStep(moveRight)) return true;

            StartHandMove(moveRight, hold);
            _lastStepRight = moveRight;
            return true;
        }
    }
}
