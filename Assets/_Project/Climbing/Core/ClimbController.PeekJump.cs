using UnityEngine;

namespace Game.Climbing
{
    /// <summary>
    /// ClimbController — BracedReady peek + climb jump-off: hand release / torso-head turn, latched
    /// side-swap, the trajectory preview, wind-up → leave-wall launch, the post-launch airborne hold, and
    /// the buffered mid-air wall catch. The camera side lives in ClimbController.Camera.cs.
    /// </summary>
    public partial class ClimbController
    {
        /// <summary>Cancel while braced: release the LOWEST hand (visual only — body pose keeps using BOTH holds),
        /// turn the upper torso/head toward it (gaze ~away from the wall), freeze the pendulum. Movement locks
        /// until Use (return) / Cancel (exit) / Jump (later increment).</summary>
        private void EnterBracedReady()
        {
            // Capture the wall-perpendicular launch direction NOW, while squared (before the peek turn) — the
            // cast is clean here, and the saved value is reused by the jump-off AND the trajectory line.
            _bracedReadyJumpDir = ComputeWallOutward();

            // Preferred side = inverse of the camera look direction (dev preference): looking toward body-right
            // → peek LEFT (release left hand); looking left or straight → peek RIGHT. If a wall would push the
            // camera in on that side and the other one is freer, peek there instead.
            Vector3 lookFwd = _cam != null ? _cam.forward : transform.forward;
            _readySign = _camera.PlanPeek(Vector3.Dot(lookFwd, transform.right) > 0f ? +1 : -1);
            SetPhase(Phase.BracedReady);
            _readyReturning = false;
            _pendingSwap = false;
            _pendulumFrozen = true;
            _pendulum?.Reset(_rig.HandAverage);   // settle the pendulum so the body holds still
            // Announce the jump cost: the stamina bar flashes the chunk that WOULD be spent.
            // Nothing drains here — it's only paid if the jump actually fires (BeginClimbJump).
            _stamina?.SetPendingStaminaCost(_stamina.ClimbJumpStaminaCost);
            if (_cam == null) ResolveCamera();
            _camera.BeginPeek(_readySign);        // freeze free-look + engage the arc camera
            if (logClimbEvents) Debug.Log($"[ClimbController] BracedReady — releasing {(_readySign > 0 ? "LEFT" : "RIGHT")} hand.");
        }

        /// <summary>BracedReady per-frame: ease the turn in/out, fade the released hand's IK pin, keep feet planted.</summary>
        private void TickBracedReady(float dt)
        {
            // Side-swap: once the peek is settled, pushing look PAST the opposite-side threshold un-turns this
            // side then re-peeks the other (latched; ignored mid-transition so a turn can't be interrupted). The
            // camera arc angle follows _readySign automatically (sweeps 0↔180 through 90).
            if (!_readyReturning && _readyT >= 0.999f && _input != null)
            {
                float lx = _input.LookInput.x;
                bool swap = (_readySign > 0 && lx > sideToggleThreshold) || (_readySign < 0 && lx < -sideToggleThreshold);
                if (swap) { _readyReturning = true; _pendingSwap = true; }
            }

            float target = _readyReturning ? 0f : 1f;
            _readyT = Mathf.MoveTowards(_readyT, target, dt / Mathf.Max(0.0001f, bracedReadyTurnDuration));

            // The loosened hand stays IK-driven but eases to an AUTHORED offset from its hold (composed on top
            // of the per-hand grip offset), so you control exactly where the let-go hand sits. HandAverage
            // still reads the un-offset effector targets, so the body pose is unaffected.
            ClimbEffector released = _readySign > 0 ? ClimbEffector.LeftHand : ClimbEffector.RightHand;
            bool isRight = released == ClimbEffector.RightHand;
            // Chiral: the loosened offset + rotation are authored for the LEFT hand; mirror them for the right.
            Vector3 looseOff = isRight ? Vector3.Scale(loosenedHandOffset, loosenedHandOffsetMirror) : loosenedHandOffset;
            Vector3 looseRotEuler = isRight ? Vector3.Scale(loosenedHandRotation, loosenedHandRotationMirror) : loosenedHandRotation;
            Vector3 gripRotEuler = isRight ? rightHandGripRotation : leftHandGripRotation;
            Quaternion loosenedRot = Quaternion.Slerp(Quaternion.identity, Quaternion.Euler(looseRotEuler), _readyT);
            Quaternion rotOff = Quaternion.Euler(gripRotEuler) * loosenedRot;

            if (loosenedHandAnchorHead && headBone != null)
            {
                // Position relative to the HEAD bone (loosenedHandOffset = head-local point), eased from the
                // on-hold pose. WriteEffector does holdPos + finalRot·posOffset, so feed the offset that lands
                // the hand on the head target — keeps HandAverage/cleanup on the same channel. (handHoldOffset
                // un-applied here; the loosened hand is leaving the hold anyway.)
                Quaternion finalRot = _rig.GetCurrentRotation(released) * rotOff;
                Vector3 holdPos = _rig.GetCurrentPosition(released);
                Vector3 onHold = holdPos + finalRot * handHoldOffset;
                Vector3 headTarget = headBone.TransformPoint(looseOff);
                Vector3 worldTarget = Vector3.Lerp(onHold, headTarget, _readyT);
                _rig.SetPositionOffset(released, Quaternion.Inverse(finalRot) * (worldTarget - holdPos));
            }
            else
            {
                // Hold-relative (default): offset in the grip frame, decoupled from the wrist twist via
                // Inverse(loosened)·offset so re-angling the wrist twists in place without sliding the hand.
                Vector3 baseOffset = handHoldOffset + looseOff * _readyT;
                _rig.SetPositionOffset(released, Quaternion.Inverse(loosenedRot) * baseOffset);
            }
            _rig.SetRotationOffset(released, rotOff);

            // While a swap un-turns, the camera already heads for the other side.
            _camera.TickPeek(_pendingSwap ? -_readySign : _readySign, _readyReturning && !_pendingSwap, dt);
            UpdateFeet(dt);             // feet stay planted; legs idle via the legs-only-when-moving logic

            if (_readyReturning && _readyT <= 0f)
            {
                if (_pendingSwap)
                {
                    _readySign = -_readySign;    // squared → flip to the other side, then ease back up
                    _pendingSwap = false;
                    _readyReturning = false;
                }
                else
                    SetPhase(Phase.Climbing);    // leaving the peek hands back the camera + drops the announced cost
            }
        }

        /// <summary>Fills _trajPoints with the predicted jump arc (motor integration), truncated at the first
        /// collision; returns the point count (endpoint = _trajPoints[count-1]).</summary>
        private int FillTrajectory()
        {
            if (_motor == null) return 0;
            int n = Mathf.Max(2, trajectoryPoints);
            if (_trajPoints == null || _trajPoints.Length != n) _trajPoints = new Vector3[n];
            Vector3 start = transform.position + Vector3.up * detectHeightOffset;   // ~chest launch origin
            _motor.PredictLaunchArc(start, _bracedReadyJumpDir * climbJumpOutward, climbJumpDecay, climbJumpUp,
                                    trajectoryTimeStep, _trajPoints);
            int count = _trajPoints.Length;
            for (int i = 1; i < _trajPoints.Length; i++)
                if (Physics.Linecast(_trajPoints[i - 1], _trajPoints[i], out RaycastHit hit,
                                     trajectoryCollisionMask, QueryTriggerInteraction.Ignore))
                { _trajPoints[i] = hit.point; count = i + 1; break; }
            return count;
        }

        /// <summary>Draws the predicted jump arc into the LineRenderer (matches the real jump via the motor sim).</summary>
        private void UpdateTrajectory()
        {
            if (peekTrajectoryLine == null) return;
            int count = FillTrajectory();
            if (count < 1) { HideTrajectory(); return; }
            peekTrajectoryLine.positionCount = count;
            for (int i = 0; i < count; i++) peekTrajectoryLine.SetPosition(i, _trajPoints[i]);
            if (!peekTrajectoryLine.enabled) peekTrajectoryLine.enabled = true;
        }

        private void HideTrajectory()
        {
            if (peekTrajectoryLine != null && peekTrajectoryLine.enabled) peekTrajectoryLine.enabled = false;
        }

        /// <summary>The flattened, wall-PERPENDICULAR "straight back" direction: raycast the chest into the wall
        /// (along −AvgOutward) and use the real surface normal — independent of hold-normal asymmetry. Falls back
        /// to the hold-normal average on a miss. Captured squared at BracedReady enter so the peek turn can't
        /// incline it; reused by the jump-off and the trajectory line.</summary>
        private Vector3 ComputeWallOutward()
        {
            Vector3 outward = Vector3.ProjectOnPlane(AvgOutward(), Vector3.up);
            outward = outward.sqrMagnitude > 1e-4f
                ? outward.normalized
                : Vector3.ProjectOnPlane(-transform.forward, Vector3.up).normalized;
            Vector3 chest = transform.position + Vector3.up * detectHeightOffset;
            if (Physics.Raycast(chest, -outward, out RaycastHit wallHit, maxReach, climbableLayers, QueryTriggerInteraction.Ignore))
            {
                Vector3 n = Vector3.ProjectOnPlane(wallHit.normal, Vector3.up);
                if (n.sqrMagnitude > 1e-4f) outward = n.normalized;
                _bracedReadyJumpHit = wallHit.point;   // arc "initial point"
            }
            else _bracedReadyJumpHit = chest;          // fallback
            return outward;
        }

        /// <summary>Jump from BracedReady: wind-up (square up + ClimbJump clip, hands still IK-pinned) until the
        /// clip's "leave wall" animation event (OnClimbJumpLeaveWall) — or the safety timeout — fires the launch.</summary>
        private void BeginClimbJump()
        {
            SetPhase(Phase.JumpWindup);
            _jumpTimer = 0f;
            // Pay the announced jump cost (clamped at zero — an empty bar still jumps, but lands
            // fatigued) and stop the HUD preview flash.
            if (_stamina != null)
            {
                _stamina.SpendStamina(_stamina.ClimbJumpStaminaCost);
                _stamina.SetPendingStaminaCost(0f);
            }
            // Use the wall-perpendicular direction captured (squared, pre-turn) at BracedReady enter — so the
            // body's peek turn never inclines the launch. Recompute only if it's somehow unset.
            _jumpOutwardDir = _bracedReadyJumpDir.sqrMagnitude > 1e-4f ? _bracedReadyJumpDir : ComputeWallOutward();
            _camera.Park();   // stays put through the jump, turning to track the character
            if (_animator != null && _climbLayerIndex >= 0)
            {
                if (_animator.HasState(_climbLayerIndex, _hClimbJump))
                    _animator.CrossFade(_hClimbJump, 0.1f, _climbLayerIndex, 0f);
                else
                    Debug.LogWarning("[ClimbController] No 'ClimbJump' state on ClimbingLayer — jump uses the timed fallback only.");
            }
            if (logClimbEvents) Debug.Log("[ClimbController] Climb jump-off — wind-up.");
        }

        /// <summary>Jump wind-up: square the body + camera back up (peek → neutral) while the ClimbJump clip plays
        /// and the hands stay pinned. The launch fires from OnClimbJumpLeaveWall (or the safety timeout).</summary>
        private void TickClimbJump(float dt)
        {
            _jumpTimer += dt;
            _readyT = Mathf.MoveTowards(_readyT, 0f, dt / Mathf.Max(0.0001f, bracedReadyTurnDuration));  // square the body up
            UpdateFeet(dt);
            if (_jumpTimer >= climbJumpSafetyTimeout) FinishClimbJump();
        }

        /// <summary>Animation event on the ClimbJump clip — the frame the character leaves the wall.</summary>
        public void OnClimbJumpLeaveWall()
        {
            if (_phase == Phase.JumpWindup) FinishClimbJump();
        }

        /// <summary>Leaves the wall: apply the launch, hand control to the motor (airborne), and enter the airborne
        /// HOLD — the ClimbJump last frame + the camera viewpoint stay held until the character lands, reattaches,
        /// or falls past jumpRagdollFallHeight. Re-grab is blocked until the post-jump 180° turn completes.</summary>
        private void FinishClimbJump()
        {
            _jumpStartY = transform.position.y;
            _motor?.AddLaunchVelocity(_jumpOutwardDir * climbJumpOutward, climbJumpDecay);
            _motor?.SetVerticalVelocity(climbJumpUp);
            _motor?.SuppressAirControl(climbJumpNoAirControlTime);   // clean arc — no input steering/bending
            Physics.SyncTransforms();                 // the CharacterController must sweep from HERE, not its pre-climb spot
            _controlLock?.ReleaseExternalControl();   // motor flies the body from here (airborne)
            SetPhase(Phase.JumpAirborne);             // hold the pose + camera until land / catch / fall; grabs re-enable
            _stamina?.SetClimbState(false, false);
            _stamina?.HoldStaminaUntilGrounded();   // no regen mid-arc — resumes on landing or reattach
            // Turn 180° to face the jump direction over jumpTurnDuration; reattach is blocked until it completes.
            _jumpTurnFrom = transform.rotation;
            _jumpTurnTo = _jumpOutwardDir.sqrMagnitude > 1e-4f
                ? Quaternion.LookRotation(_jumpOutwardDir, Vector3.up)
                : transform.rotation;
            _jumpTurnT = 0f;
            _jumpReattachBlocked = true;
            if (logClimbEvents) Debug.Log("[ClimbController] Climb jump-off — launched (airborne hold).");
        }

        /// <summary>Airborne hold (motor flies the body): fade the FBBIK out (hands lerp off the holds onto the clip)
        /// but keep the climb layer FULL so the ClimbJump pose (held last frame) shows — not the locomotion fall —
        /// and hold the camera viewpoint. Ends on land, on a fall past jumpRagdollFallHeight, or when
        /// PlayerRagdoll's hard-fall monitor ragdolls the body (RagdollStarting → OnRagdollStarting).
        /// Reattaching is the separate buffered-Use grab path (Update), which resets this hold.</summary>
        private void TickJumpAirborne(float dt)
        {
            // Turn the body 180° to face the jump direction (cosmetic — the launch is world-space). Air control
            // is suppressed during this, so the motor won't fight the rotation. Unblocks reattach when done.
            if (_jumpTurnT < 1f)
            {
                _jumpTurnT = Mathf.Min(1f, _jumpTurnT + dt / Mathf.Max(0.0001f, jumpTurnDuration));
                transform.rotation = Quaternion.Slerp(_jumpTurnFrom, _jumpTurnTo, Mathf.SmoothStep(0f, 1f, _jumpTurnT));
                if (_jumpTurnT >= 1f) _jumpReattachBlocked = false;
            }

            if (_rig != null)
            {
                _rig.SetMasterWeight(Mathf.MoveTowards(_rig.MasterWeight, 0f, climbJumpIkFade > 0f ? dt / climbJumpIkFade : 1f));
                _rig.Tick(dt);
            }
            if (_animator != null && _climbLayerIndex >= 0) _animator.SetLayerWeight(_climbLayerIndex, 1f);

            // Release the parked viewpoint early on a real fall — the camera eases back to normal
            // free-look while the ClimbJump pose hold continues (land / reattach / ragdoll height
            // still end the hold itself).
            if (_jumpStartY - transform.position.y > jumpCamFallRelease) _camera.Restore();

            CharacterController cc = _motor?.Controller;
            // Land only once descending, so the launch frame's stale isGrounded doesn't end the hold instantly.
            bool landed = cc != null && cc.isGrounded && _motor.VerticalVelocity <= 0f;
            bool fellTooFar = (_jumpStartY - transform.position.y) > jumpRagdollFallHeight;
            if (landed || fellTooFar)
            {
                // Hard falls ragdoll via PlayerRagdoll's own apex monitor (its RagdollStarting event
                // ends this hold too) — this branch is the fallback that drops the pose/camera hold
                // when the ragdoll system is absent, disabled, or tuned to a greater height.
                EndJumpAirborne();
                if (landed) ClimbJumpLanded?.Invoke();   // feet-down after a jump — tethered tools drop off here
            }
        }

        /// <summary>Ends the airborne hold — drop the ClimbJump pose + camera back to locomotion.</summary>
        private void EndJumpAirborne()
        {
            SetPhase(Phase.Free);   // hands the camera back too
            _readyT = 0f;
            _rig?.SetMasterWeight(0f);
            if (_animator != null)
            {
                _animator.SetBool(_hIsClimbing, false);
                if (_climbLayerIndex >= 0) _animator.SetLayerWeight(_climbLayerIndex, 0f);
                if (_climbLegsLayerIndex >= 0) _animator.SetLayerWeight(_climbLegsLayerIndex, 0f);
            }
            if (ik != null) ik.enabled = false;   // solver back to sleep (no reattach happened)
            if (logClimbEvents) Debug.Log("[ClimbController] Jump airborne hold ended (land / fall).");
        }

        /// <summary>Post-solve head turn: the body ROOT already yawed by the torso angle (grip-preserving, in
        /// UpdateBodyPose); add the EXTRA head yaw here so the gaze lands ~away from the wall. The head isn't
        /// IK-driven, so rotating it post-solve drags no hand. Scaled by the eased <see cref="_readyT"/>.</summary>
        private void ApplyBracedReadyTurn()
        {
            if (_phase == Phase.Free || _rig == null || headBone == null) return;
            float w = _readyT * _rig.MasterWeight;
            if (w <= 0.001f) return;
            float sign = bracedReadyTurnInvert ? -_readySign : _readySign;
            headBone.rotation = Quaternion.AngleAxis(bracedReadyHeadAngle * w * sign, transform.up) * headBone.rotation;
        }

    }
}
