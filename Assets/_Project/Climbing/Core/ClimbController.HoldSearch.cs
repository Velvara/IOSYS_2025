using System.Collections.Generic;
using UnityEngine;

namespace Game.Climbing
{
    /// <summary>
    /// ClimbController — choosing holds. All searches go through the surface's spatial grid.
    ///
    /// A hand step works in two parts. RULES (<see cref="CheckStep"/>) say which holds are allowed:
    /// reach band, hand spacing, no crossing, same face — or the other wall of an INNER corner — and
    /// progress along the input. SCORING then picks one: nearest to the ideal step point, plus a hand
    /// variety term that keeps a hand from marching up a grid in a straight line (penalises repeating
    /// its recent directions, pulls it back toward its lane, adds a little noise).
    ///
    /// Variety never costs the player safety: it may only pick holds whose slip risk is no higher
    /// than the hold plain nearest-scoring would have taken.
    /// </summary>
    public partial class ClimbController
    {
        private const int StepMemory = 3;   // recent directions remembered per hand

        /// <summary>One hand step being planned — everything the rules and the score need.</summary>
        private struct StepPlan
        {
            public Vector3 From, Other;            // moving hand, other hand
            public Vector3 FromNormal;             // true normal of the hold being left
            public Vector3 Dir;                    // input direction on the climber's face
            public Vector3 Grip, Normal;           // climber's average grip direction / true normal
            public Vector3 BodyRight;
            public float Side;                     // +1 right hand, −1 left
            public bool CloseGap;                  // over-extended: head for the other hand, any direction
        }

        private struct StepCandidate
        {
            public int Hold;
            public float Plain, Varied;
            public bool NeedsSight;                // corner step: sight line not verified yet
        }

        private readonly List<int> _nearby = new List<int>(256);                          // grid query buffer
        private readonly List<StepCandidate> _candidates = new List<StepCandidate>(64);
        private readonly Vector3[] _stepHistory = new Vector3[2 * StepMemory];            // [hand × memory], newest first
        private readonly float[] _laneDrift = new float[2];                               // sideways drift from each hand's lane (m)
        private Vector3 _laneTravel;                                                      // direction those lanes belong to

        /// <summary>How sharp an inner corner may be stepped across (see HoldSpatialGrid.IsInnerCorner).
        /// Shared with hold-graph tools so the carbine's reach follows the same corners as the hands.</summary>
        public float InnerCornerMinDot => allowInnerCorners ? innerCornerMinDot : 2f;   // 2 = never

        // ------------------------------------------------------------------ hand steps

        /// <summary>Best hold for a planned step, or −1.</summary>
        private int FindStepHold(in StepPlan plan, bool right)
        {
            HoldSpatialGrid grid = _currentSurface != null ? _currentSurface.Grid : null;
            if (grid == null) return -1;
            grid.Query(plan.From, maxStepReach, _nearby);
            if (_nearby.Count == 0) return -1;

            // Scores are measured in HOLD SPACINGS (from how many holds share the reach disc), so the
            // variety weights work alike on coarse and fine grids. Floored at half a step: on very dense
            // grids a visibly different direction is several holds away, and would never be worth it.
            float spacing = Mathf.Max(maxStepReach * Mathf.Sqrt(Mathf.PI / _nearby.Count), traverseStep * 0.5f);
            bool vary = enableHandVariety && !plan.CloseGap;
            Vector3 laneAxis = Vector3.Cross(plan.Normal, plan.Dir);
            int hand = right ? 0 : 1;

            _candidates.Clear();
            for (int k = 0; k < _nearby.Count; k++)
            {
                int i = _nearby[k];
                if (!CheckStep(plan, grid, i, out Vector3 stepDir, out bool corner)) continue;

                Vector3 move = grid.WorldPosition(i) - plan.From;
                Vector3 ideal = plan.CloseGap ? plan.Other - plan.From : stepDir * traverseStep;
                float plain = (move - ideal).magnitude / spacing;
                float varied = plain;
                if (vary)
                {
                    varied += handRepeatPenalty * Repetition(hand, move.normalized)
                            + handLanePull * Mathf.Abs(_laneDrift[hand] + Vector3.Dot(move, laneAxis)) / spacing
                            + handRandomness * Random.value;
                }
                _candidates.Add(new StepCandidate { Hold = i, Plain = plain, Varied = varied, NeedsSight = corner });
            }

            int best = TakeBest(plan, grid, varied: false, maxRisk: 1f);
            if (best < 0 || !vary) return best;
            return TakeBest(plan, grid, varied: true, maxRisk: _currentSurface.Risk01(best));
        }

        /// <summary>The rules: may this hand step to hold <paramref name="i"/>? <paramref name="stepDir"/> is the direction the step should head — the
        /// input direction, bent halfway around the corner when the hold is on the other wall.</summary>
        private bool CheckStep(in StepPlan plan, HoldSpatialGrid grid, int i, out Vector3 stepDir, out bool corner)
        {
            stepDir = plan.Dir;
            corner = false;

            Vector3 wp = grid.WorldPosition(i);
            Vector3 move = wp - plan.From;
            float moveSqr = move.sqrMagnitude;
            if (moveSqr < minStepDistance * minStepDistance) return false;
            if (moveSqr > maxStepReach * maxStepReach) return false;

            Vector3 toOther = wp - plan.Other;
            float otherSqr = toOther.sqrMagnitude;
            if (otherSqr < handClearance * handClearance) return false;
            if (otherSqr > maxHandSeparation * maxHandSeparation) return false;
            if (Vector3.Dot(toOther, plan.BodyRight) * plan.Side < -crossMargin) return false;

            if (_reachConstraint != null && !_reachConstraint(_currentSurface, i)) return false;

            Vector3 normal = grid.WorldNormal(i);
            if (!SameFace(grid.WorldGrip(i), normal, plan.Grip, plan.Normal))
            {
                // The foot of a wall is an inner corner too — but the ground is not something to climb onto.
                if ((normal.y > WalkableNormalY && !IsTrunk) ||
                    !HoldSpatialGrid.IsInnerCorner(plan.From, plan.FromNormal, wp, normal, InnerCornerMinDot))
                    return false;
                corner = true;
                // Carry the input around the corner onto the hold's wall, then head for the midpoint of
                // the two: along this wall into the crease, and out along the next one.
                Vector3 bent = plan.Dir + Quaternion.FromToRotation(plan.Normal, normal) * plan.Dir;
                if (bent.sqrMagnitude > 1e-4f) stepDir = bent.normalized;
            }

            if (!plan.CloseGap && Vector3.Dot(move.normalized, stepDir) < progressDot) return false;
            return true;
        }

        /// <summary>Same side of the surface? Either measure will do: the grip direction ignores bumps in
        /// a wall's pitch, the true normal is the only one that means anything on a ceiling.</summary>
        private bool SameFace(Vector3 gripA, Vector3 normalA, Vector3 gripB, Vector3 normalB) =>
            Vector3.Dot(gripA, gripB) >= facingCoherence || Vector3.Dot(normalA, normalB) >= facingCoherence;

        /// <summary>Lowest-scoring candidate within the risk cap. Corner steps must also have a clear
        /// line between the holds; that ray is only cast for would-be winners.</summary>
        private int TakeBest(in StepPlan plan, HoldSpatialGrid grid, bool varied, float maxRisk)
        {
            while (true)
            {
                int best = -1;
                float bestScore = float.MaxValue;
                for (int c = 0; c < _candidates.Count; c++)
                {
                    float score = varied ? _candidates[c].Varied : _candidates[c].Plain;
                    if (score >= bestScore) continue;
                    if (varied && _currentSurface.Risk01(_candidates[c].Hold) > maxRisk) continue;
                    bestScore = score;
                    best = c;
                }
                if (best < 0) return -1;

                StepCandidate pick = _candidates[best];
                if (!pick.NeedsSight) return pick.Hold;

                Vector3 a = plan.From + plan.FromNormal * cornerSightOffset;
                Vector3 b = grid.WorldPosition(pick.Hold) + grid.WorldNormal(pick.Hold) * cornerSightOffset;
                if (Physics.Linecast(a, b, SlideProbeMask(), QueryTriggerInteraction.Ignore))
                {
                    _candidates.RemoveAt(best);   // rock in between — next best
                    continue;
                }
                pick.NeedsSight = false;
                _candidates[best] = pick;
                return pick.Hold;
            }
        }

        // ------------------------------------------------------------------ hand variety

        /// <summary>0..1: how much this direction repeats the hand's recent ones (newest counts most).
        /// Within ~18° is a full repeat, past ~45° is none.</summary>
        private float Repetition(int hand, Vector3 dir)
        {
            float sum = 0f, total = 0f, weight = 1f;
            for (int k = 0; k < StepMemory; k++)
            {
                sum += weight * Mathf.InverseLerp(0.7f, 0.95f, Vector3.Dot(dir, _stepHistory[hand * StepMemory + k]));
                total += weight;
                weight *= 0.6f;
            }
            return sum / total;
        }

        /// <summary>Remembers a step that is actually starting.</summary>
        private void RecordStep(bool right, Vector3 move, Vector3 laneAxis)
        {
            int hand = right ? 0 : 1, at = hand * StepMemory;
            for (int k = StepMemory - 1; k > 0; k--) _stepHistory[at + k] = _stepHistory[at + k - 1];
            _stepHistory[at] = move.normalized;
            _laneDrift[hand] += Vector3.Dot(move, laneAxis);
            _lastStepRight = right;
        }

        /// <summary>A hand's lane only means something while travelling one way — a new heading starts new lanes.</summary>
        private void UpdateLanes(Vector3 travel)
        {
            if (Vector3.Dot(travel, _laneTravel) > 0.85f) return;
            _laneTravel = travel;
            _laneDrift[0] = _laneDrift[1] = 0f;
        }

        private void ResetHandVariety()
        {
            System.Array.Clear(_stepHistory, 0, _stepHistory.Length);
            _laneTravel = Vector3.zero;
            _laneDrift[0] = _laneDrift[1] = 0f;
        }

        // ------------------------------------------------------------------ other searches

        /// <summary>
        /// Nearest hold to <paramref name="ideal"/> for a free-hang TURN step: in the moving hand's reach
        /// band, clear of and within max separation of the pivot hand, same face. No crossing or progress
        /// rules — the body is turning, not travelling. −1 if none.
        /// </summary>
        private int FindArcHold(Vector3 ideal, Vector3 fromPos, Vector3 pivotPos)
        {
            HoldSpatialGrid grid = _currentSurface != null ? _currentSurface.Grid : null;
            if (grid == null) return -1;
            grid.Query(fromPos, maxStepReach, _nearby);

            Vector3 grip = AvgOutward(), normal = AvgSurfaceNormal();
            float best = float.MaxValue;
            int found = -1;
            for (int k = 0; k < _nearby.Count; k++)
            {
                int i = _nearby[k];
                Vector3 wp = grid.WorldPosition(i);
                float d = (wp - ideal).sqrMagnitude;
                if (d >= best) continue;
                if ((wp - fromPos).sqrMagnitude < minStepDistance * minStepDistance) continue;
                float pivotSqr = (wp - pivotPos).sqrMagnitude;
                if (pivotSqr < handClearance * handClearance || pivotSqr > maxHandSeparation * maxHandSeparation) continue;
                if (_reachConstraint != null && !_reachConstraint(_currentSurface, i)) continue;
                if (!SameFace(grid.WorldGrip(i), grid.WorldNormal(i), grip, normal)) continue;
                best = d;
                found = i;
            }
            return found;
        }

        /// <summary>Nearest hold to <paramref name="target"/> within <paramref name="radius"/>, skipping any
        /// closer than <paramref name="clearance"/> to <paramref name="exclude"/>. −1 if none.</summary>
        private int FindHoldNear(Vector3 target, float radius, Vector3 exclude, float clearance)
        {
            HoldSpatialGrid grid = _currentSurface != null ? _currentSurface.Grid : null;
            if (grid == null) return -1;
            grid.Query(target, radius, _nearby);
            float best = float.MaxValue;
            int found = -1;
            for (int k = 0; k < _nearby.Count; k++)
            {
                Vector3 wp = grid.WorldPosition(_nearby[k]);
                if ((wp - exclude).sqrMagnitude < clearance * clearance) continue;
                float d = (wp - target).sqrMagnitude;
                if (d < best) { best = d; found = _nearby[k]; }
            }
            return found;
        }

        /// <summary>Records which hold a hand is on (−1 = none, just a pose) and its orientation.</summary>
        private void SetHandHold(bool right, int hold, Quaternion rot)
        {
            Vector3 outward = rot * Vector3.forward, up = rot * Vector3.up;
            HoldSpatialGrid grid = hold >= 0 && _currentSurface != null ? _currentSurface.Grid : null;
            Vector3 normal = grid != null ? grid.WorldNormal(hold) : outward;
            if (right) { _rhHold = hold; _rhOutward = outward; _rhUp = up; _rhNormal = normal; }
            else { _lhHold = hold; _lhOutward = outward; _lhUp = up; _lhNormal = normal; }
        }
    }
}
