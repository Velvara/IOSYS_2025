using UnityEngine;

namespace Game.Climbing
{
    /// <summary>
    /// ClimbController — SLIP: the risk-paint grip roll and its slide-down QTE.
    ///
    /// Every hand step on a FREE-type surface rolls Random.value against the risk of the hold the
    /// hand is RELEASING (its painted ClimbRiskClass → the surface's green/blue/red percentage;
    /// Black resolves through the surface's Black Fallback). A failed roll aborts the step and the
    /// climber slides DOWN the wall (constant slipSpeed, capped at slipMaxDistance, wall-followed by
    /// probe exactly like the entry slide, IK fading out so the limbs ride the climb pose).
    ///
    /// THE QTE: at a random point of the slide (slipPromptRange, scheduled so the whole window fits
    /// before the max distance) the Use-icon prompt appears for slipPromptWindow seconds. Use INSIDE
    /// the window = the slide stops and control returns through the entry slide's pin + deferred
    /// per-limb attach (AttachAfterSlide — same dormant hang, move/Jump wake it). Use BEFORE the
    /// prompt, missing the window, or sliding the full distance = FALL, carrying the slip speed and
    /// arming slipReattachCooldown (longer than the normal regrab cooldown — the exposed "time of
    /// reattach"). Losing the wall or running out of holds falls too; sliding into the ground
    /// lands (or tumbles, above slideRagdollSpeed). Free-hang steps also roll, but with no wall below
    /// the fall is immediate (no QTE).
    /// </summary>
    public partial class ClimbController
    {
        // ------------------------------------------------------------------ the roll

        /// <summary>Called by TryStepHand/TryStepHandArc after a target hold is found, before the
        /// step starts: rolls against the RELEASED hold's risk. True = the roll failed and the slip
        /// (or immediate free-hang fall) has taken over — the caller must not start the step.</summary>
        private bool TrySlipOnStep(bool rightHand)
        {
            if (!enableSlip || _phase != Phase.Climbing) return false;
            if (_currentSurface == null || _currentSurface.Type != ClimbType.Free) return false;
            if (!(rightHand ? _rHandAttached : _lHandAttached)) return false;   // a loose (post-slide) hand isn't ON a hold yet

            float risk = ReleasedHoldRisk(rightHand ? _rhHold : _lhHold);
            if (risk <= 0f || Random.value >= risk) return false;

            if (logClimbEvents)
                Debug.Log($"[ClimbController] Grip roll FAILED on the {(rightHand ? "right" : "left")} hand's hold " +
                          $"(risk {risk:P0}) — slipping.");
            BeginSlip();
            return true;
        }

        /// <summary>Slip chance (0..1) of the hold being left. A hand posed off any hold counts as unpainted.</summary>
        private float ReleasedHoldRisk(int hold) => hold >= 0
            ? _currentSurface.Risk01(hold)
            : ClimbRiskSettings.Instance.Risk01(ClimbRiskClass.Black);

        // ------------------------------------------------------------------ the slide + QTE

        private void BeginSlip()
        {
            SetPhase(Phase.Slipping);
            _slipElapsed = 0f;
            _slipDistSoFar = 0f;
            _slipPromptShown = false;
            _slipResolved = false;
            _slideWallNormal = AvgOutward();   // shared wall-follow normal, re-probed every tick

            // Schedule the prompt so the whole window ALWAYS fits before the slide's max distance.
            float maxDur = slipSpeed > 0f ? slipMaxDistance / slipSpeed : 0f;
            float latest = Mathf.Max(0.05f, maxDur - slipPromptWindow - 0.05f);
            _slipPromptTime = Mathf.Clamp(Random.Range(slipPromptRange.x, slipPromptRange.y) * latest, 0.05f, latest);

            // No wall under the chest (free hang / overhang lip) → nothing to slide on: fall outright.
            Vector3 chest = transform.position + Vector3.up * detectHeightOffset;
            if (!Physics.Raycast(chest + _slideWallNormal * 0.5f, -_slideWallNormal, out RaycastHit hit,
                                 slideWallProbe + 0.5f, SlideProbeMask(), QueryTriggerInteraction.Ignore))
            {
                EndSlipToFall("no wall to slide on");
                return;
            }
            _slideWallNormal = hit.normal;

            // The limbs leave their holds onto the animated climb pose: IK fades out in TickSlip,
            // the pose layer stays up via the floor (same trick as the entry slide's attach).
            _masterWeightTarget = 0f;
            _enterLayerFloor = 1f;
            _attachOffsetHold = false;   // any live slide-attach pin dies — the body is moving again
            _attachOffsetT = 1f;

            StartSlideParticles();
        }

        /// <summary>Per-frame slip: IK fade-out, QTE timeline, wall-follow descent, hold/ground checks.</summary>
        private void TickSlip(float dt)
        {
            // Hands blend off the holds onto the climb pose (fast fade, not a pop).
            _rig.SetMasterWeight(Mathf.MoveTowards(_rig.MasterWeight, 0f, dt / 0.12f));
            _rig.Tick(dt);
            if (_animator != null && _climbLayerIndex >= 0)
                _animator.SetLayerWeight(_climbLayerIndex, 1f);

            _slipElapsed += dt;

            // QTE timeline. (Use presses arrive via OnUseInput → OnSlipUsePressed.)
            if (!_slipPromptShown && _slipElapsed >= _slipPromptTime)
            {
                _slipPromptShown = true;
                ShowSlipPrompt();
            }
            if (_slipPromptShown && !_slipResolved && _slipElapsed > _slipPromptTime + slipPromptWindow)
            {
                EndSlipToFall("recovery window missed");
                return;
            }
            if (_slipPrompt != null && _slipPrompt.gameObject.activeSelf) BillboardSlipPrompt();

            // Descend along the wall plane, then re-stick by probe (the entry slide's follow).
            float delta = Mathf.Min(slipSpeed * dt, slipMaxDistance - _slipDistSoFar);
            Vector3 slideDir = Vector3.ProjectOnPlane(Vector3.down, _slideWallNormal);
            slideDir = slideDir.sqrMagnitude > 1e-4f ? slideDir.normalized : Vector3.down;
            Vector3 previous = transform.position;
            Vector3 pos = previous + slideDir * delta;

            if (FollowSlideWall(ref pos) == WallProbe.Lost)
            {
                EndSlipToFall("wall lost");   // slid past the surface's lower edge / an overhang lip
                return;
            }

            _slipDistSoFar += delta;
            if (PlaceBody(previous, pos, MoveStepUp))
            {
                LandFromSlide(slipSpeed);     // same ground rule as the entry slide
                return;
            }
            FaceSlideWall();

            if (!AnyHoldWithin(transform.position + Vector3.up * detectHeightOffset, slideHoldRadius))
            {
                EndSlipToFall("holds ran out");
                return;
            }

            if (_slipDistSoFar >= slipMaxDistance)
                EndSlipToFall("slid the full distance");   // safety — the window check normally fires first
        }

        /// <summary>Use pressed while slipping (a performed callback is always a fresh press —
        /// a button still held from before the slip never re-fires).</summary>
        private void OnSlipUsePressed()
        {
            if (_slipResolved) return;
            if (!_slipPromptShown)
            {
                _slipResolved = true;
                EndSlipToFall("Use pressed before the prompt");
                return;
            }
            // Prompt visible and inside the window (the window-expiry fall runs in TickSlip).
            _slipResolved = true;
            RecoverFromSlip();
        }

        /// <summary>QTE hit: stop where we are and re-enter control through the entry slide's
        /// pin + deferred per-limb attach (dormant hang; move/Jump wake it — dev-verified feel).</summary>
        private void RecoverFromSlip()
        {
            if (logClimbEvents)
                Debug.Log($"[ClimbController] Slip recovery at {_slipDistSoFar:0.00} m — back in control.");
            _slideDistSoFar = _slipDistSoFar;   // the shared attach/fall paths read the slide fields
            _slideSpeed = slipSpeed;            // carried by EndSlideToFall if the attach finds no hold
            AttachAfterSlide();
            if (!IsClimbing)                   // the stop point had no hold — that recovery IS a slip fall
                _regrabCooldownTimer = slipReattachCooldown;
        }

        /// <summary>Slip failure exit: fall carrying the slip speed, with the slip's own (longer)
        /// reattach cooldown armed.</summary>
        private void EndSlipToFall(string reason)
        {
            if (logClimbEvents) Debug.Log($"[ClimbController] Slip → fall ({reason}).");
            _motor?.SetVerticalVelocity(-slipSpeed);
            FinishRelease(ClimbEndKind.Fell);   // the grip failed — a tether catches this

            _regrabCooldownTimer = slipReattachCooldown;   // after FinishRelease — nothing may shorten it
        }

        // ------------------------------------------------------------------ prompt

        private void ShowSlipPrompt()
        {
            if (_slipPrompt == null)
            {
                GameObject go;
                if (slipPromptPrefab != null)
                {
                    go = Instantiate(slipPromptPrefab);
                }
                else
                {
                    // Placeholder: plain white unlit square (same as the attach prompt's placeholder).
                    go = GameObject.CreatePrimitive(PrimitiveType.Quad);
                    Destroy(go.GetComponent<Collider>());
                    var mr = go.GetComponent<MeshRenderer>();
                    Shader unlit = Shader.Find("Universal Render Pipeline/Unlit");
                    if (unlit != null) mr.material = new Material(unlit) { color = Color.white };
                    mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    mr.receiveShadows = false;
                }
                go.name = "ClimbSlipPrompt";
                _slipPrompt = go.transform;
            }
            _slipPrompt.SetParent(transform, false);
            _slipPrompt.localPosition = slipPromptOffset;
            _slipPrompt.localScale = Vector3.one * slipPromptSize;
            _slipPrompt.gameObject.SetActive(true);
            BillboardSlipPrompt();
        }

        private void BillboardSlipPrompt()
        {
            if (_slipPrompt == null || _cam == null) return;
            Vector3 to = _slipPrompt.position - _cam.position;
            if (to.sqrMagnitude > 1e-6f)
                _slipPrompt.rotation = Quaternion.LookRotation(to);   // quad front (−Z) faces the camera
        }

        private void HideSlipPrompt()
        {
            if (_slipPrompt == null) return;
            _slipPrompt.SetParent(null, true);
            _slipPrompt.gameObject.SetActive(false);
        }
    }
}
