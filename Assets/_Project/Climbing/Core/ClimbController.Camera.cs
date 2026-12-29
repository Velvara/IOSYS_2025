using UnityEngine;
using Unity.Cinemachine;

namespace Game.Climbing
{
    /// <summary>
    /// ClimbController — the climb camera: the peek orbit, the parked jump view and the blend back to
    /// free-look. Nested so it can read the controller's inspector fields (the tuning stays where it was
    /// serialized) while keeping its own state to itself.
    ///
    /// It writes the brain's output camera from CinemachineCore.CameraUpdatedEvent, right AFTER the
    /// brain: a LateUpdate write would be re-damped back toward free-look.
    /// </summary>
    public partial class ClimbController
    {
        private sealed class ClimbCamera
        {
            private enum View { FreeLook, Peek, Parked, Returning }

            private readonly ClimbController _c;
            private readonly RaycastHit[] _hits = new RaycastHit[16];
            private View _view = View.FreeLook;

            // Peek orbit
            private float _angle;               // 0..180 (0/180 = the two peek sides, 90 = down the jump line)
            private float _blend;               // 0 = free-look, 1 = on the orbit
            private Vector3 _center;            // trajectory midpoint (horizontal, y = 0)
            private float _radius, _sideY, _farY;
            private Vector3 _wallDir = Vector3.right, _jumpDir = Vector3.forward, _lookAt;
            private Vector3 _ellipseMid;        // ellipse mode: the swap curve's crossing point

            // Collision: how much the view is currently altered to stay clear
            private float _tight;               // 0 = full radius, 1 = at cameraMinRadius, on the shoulder
            private float _shoulderShift;       // degrees the shoulder spot is swung toward the open side

            // Parked jump view
            private Vector3 _parkPos;
            private Quaternion _parkFromRot = Quaternion.identity;
            private float _parkTurnT = 1f;

            // Return to free-look
            private Vector3 _returnFromPos;
            private Quaternion _returnFromRot = Quaternion.identity;
            private float _returnT;

            public ClimbCamera(ClimbController controller) => _c = controller;

            /// <summary>The climb owns the camera and free-look is frozen (peek or parked jump view).</summary>
            public bool Owned => _view == View.Peek || _view == View.Parked;

            private Vector3 Chest => _c.transform.position + Vector3.up * _c.detectHeightOffset;

            // ------------------------------------------------------------------ control

            /// <summary>Lays the orbit out for the current predicted jump and picks the side to look from: the
            /// <paramref name="preferred"/> one (+1 / −1) unless a wall is in its way and the other has more room.</summary>
            public int PlanPeek(int preferred)
            {
                ComputeOrbit();
                if (!_c.enableCameraCollision) return preferred;
                float lost = RadiusLost(preferred);
                return lost > 0.05f && RadiusLost(-preferred) < lost - 0.05f ? -preferred : preferred;
            }

            private float RadiusLost(int side)
            {
                float angle = SideAngle(side);
                return RadiusLost(OrbitPos(angle), ClearFromChest(OrbitLookAt(angle)), out _);
            }

            private static float SideAngle(int side) => side >= 0 ? 0f : 180f;

            /// <summary>Engage the planned orbit (<see cref="PlanPeek"/> first) on the given side.</summary>
            public void BeginPeek(int side)
            {
                _view = View.Peek;
                _blend = 0f;
                _angle = SideAngle(side);
                _tight = Tightness(_angle);
                _shoulderShift = ShoulderShift(_angle);
                _c._cameraRig?.SetFrozen(true);
            }

            /// <summary>Sweep toward the DESTINATION side (already the other one while a swap is un-turning, so
            /// the sweep spans the whole un-turn + re-turn) and ease on or off the orbit. The radius changes in
            /// step with the sweep: each frame it covers the same share of what is left as the angle does, so
            /// both arrive together — also when something on the way pushed the camera in.</summary>
            public void TickPeek(int destinationSide, bool leaving, float dt)
            {
                if (_view != View.Peek) return;
                float target = SideAngle(destinationSide);
                float step = dt / Mathf.Max(0.0001f, _c.arcSwapDuration);   // share of a full sweep
                float left = Mathf.Abs(target - _angle);
                _angle = Mathf.MoveTowards(_angle, target, 180f * step);

                float tight = Tightness(target), shift = ShoulderShift(target);
                if (left > 0.01f)
                {
                    float share = Mathf.Clamp01(180f * step / left);
                    _tight = Mathf.Lerp(_tight, tight, share);
                    _shoulderShift = Mathf.Lerp(_shoulderShift, shift, share);
                }
                else   // settled: only something moving in the world can change these now
                {
                    _tight = Mathf.MoveTowards(_tight, tight, step);
                    _shoulderShift = Mathf.MoveTowards(_shoulderShift, shift, 180f * step);
                }
                _blend = Mathf.MoveTowards(_blend, leaving ? 0f : 1f, dt / Mathf.Max(0.0001f, _c.arcBlendDuration));
            }

            /// <summary>Jump: stay exactly where the camera is and turn to follow the character. That spot was
            /// already cleared by the orbit's collision, and it doesn't move, so it stays clear.</summary>
            public void Park()
            {
                Transform cam = _c._cam;
                if (cam == null) return;
                _parkPos = cam.position;
                _parkFromRot = cam.rotation;
                _parkTurnT = 0f;
                _view = View.Parked;
            }

            /// <summary>Hand the camera back, blending to free-look. Safe to call when not owned.</summary>
            public void Restore()
            {
                if (!Owned) return;
                Transform cam = _c._cam;
                if (cam != null) { _returnFromPos = cam.position; _returnFromRot = cam.rotation; }
                _returnT = 0f;
                _view = cam != null ? View.Returning : View.FreeLook;
                _c._cameraRig?.SetFrozen(false);
            }

            // ------------------------------------------------------------------ after-brain write

            public void OnCameraUpdated(CinemachineBrain brain)
            {
                if (_c._cam == null) _c.ResolveCamera();
                Transform cam = _c._cam;
                if (cam == null || brain == null || brain.OutputCamera != _c._mainCam) return;   // only the camera we own

                float dt = Time.deltaTime;
                switch (_view)
                {
                    case View.Peek:
                    {
                        Vector3 pos = CollideOrbit(out Vector3 lookAt);
                        Quaternion rot = LookRotation(lookAt - pos, cam.rotation);
                        cam.SetPositionAndRotation(BlendClear(cam.position, pos, _blend),
                                                   Quaternion.Slerp(cam.rotation, rot, _blend));
                        break;
                    }
                    case View.Parked:
                    {
                        Quaternion look = LookRotation(Chest - _parkPos, cam.rotation);
                        // Ease from the orbit's look-at onto the (moving) character instead of snapping on the press.
                        if (_parkTurnT < 1f)
                        {
                            _parkTurnT = Mathf.Min(1f, _parkTurnT + dt / Mathf.Max(0.0001f, _c.jumpCamTurnDuration));
                            look = Quaternion.Slerp(_parkFromRot, look, Mathf.SmoothStep(0f, 1f, _parkTurnT));
                        }
                        cam.SetPositionAndRotation(_parkPos, look);
                        break;
                    }
                    case View.Returning:
                    {
                        _returnT = Mathf.Min(1f, _returnT + dt / Mathf.Max(0.0001f, _c.camReattachRestoreTime));
                        float t = Mathf.SmoothStep(0f, 1f, _returnT);
                        cam.SetPositionAndRotation(BlendClear(_returnFromPos, cam.position, t),
                                                   Quaternion.Slerp(_returnFromRot, cam.rotation, t));
                        if (_returnT >= 1f) _view = View.FreeLook;
                        break;
                    }
                }
            }

            private static Quaternion LookRotation(Vector3 dir, Quaternion fallback) =>
                dir.sqrMagnitude > 1e-6f ? Quaternion.LookRotation(dir.normalized, Vector3.up) : fallback;

            // ------------------------------------------------------------------ orbit shape

            /// <summary>
            /// Center = midpoint between the wall hit and the predicted jump end; radius = half their
            /// horizontal distance (× arcRadiusScale, clamped); axes = jump dir (90°) + wall tangent (0/180°).
            /// </summary>
            private void ComputeOrbit()
            {
                Vector3 start = _c._bracedReadyJumpHit;
                _jumpDir = _c._bracedReadyJumpDir;
                _wallDir = Vector3.Cross(Vector3.up, _jumpDir).normalized;

                int count = _c.FillTrajectory();
                Vector3 end = count > 0 ? _c._trajPoints[count - 1] : start + _jumpDir * 3f;
                Vector3 mid = (start + end) * 0.5f;
                float lookY = _c.orbitAtCharacterHeight ? start.y : mid.y;

                _sideY = start.y + _c.arcHeightOffset;
                _farY = lookY + _c.arcHeightOffset;
                _center = new Vector3(mid.x, 0f, mid.z);
                _lookAt = new Vector3(mid.x, lookY, mid.z);
                float span = Vector3.ProjectOnPlane(end - start, Vector3.up).magnitude;
                _radius = Mathf.Clamp(span * 0.5f * _c.arcRadiusScale, _c.arcRadiusClamp.x, _c.arcRadiusClamp.y);

                // Ellipse mode crosses at the predicted jump END, pulled back toward the character.
                Vector3 pulled = end - _jumpDir * _c.ellipseMidPullback;
                _ellipseMid = new Vector3(pulled.x, _farY, pulled.z);
            }

            /// <summary>Unobstructed camera position at an orbit angle. Ellipse mode keeps the same side
            /// endpoints but sweeps a curve through <see cref="_ellipseMid"/>, so settled peeks frame alike.</summary>
            private Vector3 OrbitPos(float angle)
            {
                if (!_c.cameraPathEllipse) return CirclePos(angle);
                float t = Mathf.Clamp01(angle / 180f), u = 1f - t;
                Vector3 p0 = CirclePos(0f), p2 = CirclePos(180f);
                Vector3 control = 2f * _ellipseMid - 0.5f * (p0 + p2);   // passes THROUGH the crossing point at t = 0.5
                return u * u * p0 + 2f * u * t * control + t * t * p2;
            }

            private Vector3 CirclePos(float angle)
            {
                float a = angle * Mathf.Deg2Rad;
                Vector3 h = _center + _radius * (Mathf.Cos(a) * _wallDir + Mathf.Sin(a) * _jumpDir);
                return new Vector3(h.x, Mathf.Lerp(_sideY, _farY, Mathf.Sin(a)), h.z);
            }

            /// <summary>What the orbit looks at — and what collision pulls the camera toward. Ellipse mode
            /// hands the gaze to the character around the crossing.</summary>
            private Vector3 OrbitLookAt(float angle)
            {
                if (!_c.cameraPathEllipse) return _lookAt;
                float w = Mathf.SmoothStep(0f, 1f, 1f - Mathf.Abs(angle - 90f) / 90f);
                return Vector3.Lerp(_lookAt, Chest, w);
            }

            // ------------------------------------------------------------------ collision

            /// <summary>
            /// Orbit position with collision. The center point is kept and the radius shrinks until the camera
            /// is clear — at once, never a frame inside geometry (TickPeek grows it back). The more radius it loses, the closer the camera also moves to the character's shoulder: at
            /// cameraMinRadius it sits right there, still looking at its usual target.
            /// </summary>
            private Vector3 CollideOrbit(out Vector3 lookAt)
            {
                Vector3 pos = OrbitPos(_angle);
                lookAt = OrbitLookAt(_angle);
                if (!_c.enableCameraCollision) return pos;

                Vector3 center = ClearFromChest(lookAt);
                _tight = Mathf.Max(_tight, Tightness(pos, center, out float full));
                if (_tight <= 0f) return pos;

                float radius = Mathf.Lerp(full, Mathf.Min(full, _c.cameraMinRadius), _tight);
                pos = Vector3.Lerp(center, pos, radius / Mathf.Max(0.01f, full));
                pos = Vector3.Lerp(pos, ShoulderPos(_angle, _shoulderShift), _tight);
                // The spot between the two needs its own check, from the character it is closing in on.
                return Vector3.Lerp(pos, ClearFromChest(pos), Mathf.Clamp01(_tight * 4f));
            }

            /// <summary>Share (0..1) of the radius the camera may give up that collision takes at an orbit angle.</summary>
            private float Tightness(float angle) =>
                _c.enableCameraCollision ? Tightness(OrbitPos(angle), ClearFromChest(OrbitLookAt(angle)), out _) : 0f;

            private float Tightness(Vector3 pos, Vector3 center, out float full)
            {
                float lost = RadiusLost(pos, center, out full);
                return Mathf.Clamp01(lost / Mathf.Max(0.01f, full - _c.cameraMinRadius));
            }

            /// <summary>Metres of radius collision takes off a camera at <paramref name="pos"/>.</summary>
            private float RadiusLost(Vector3 pos, Vector3 center, out float full)
            {
                Vector3 offset = pos - center;
                full = offset.magnitude;
                return full < 1e-3f ? 0f : full - ClearDistance(center, offset / full, full);
            }

            /// <summary>The over-the-shoulder spot on the camera's current side. During a side swap it sweeps
            /// around the FRONT of the character with the orbit, never through the body.</summary>
            private Vector3 ShoulderPos(float angle, float shift)
            {
                float a = Mathf.MoveTowards(angle, 90f, shift) * Mathf.Deg2Rad;
                Vector3 dir = Mathf.Cos(a) * _wallDir + Mathf.Sin(a) * _jumpDir;
                return Chest + dir * _c.cameraShoulderDistance + Vector3.up * _c.cameraShoulderHeight;
            }

            /// <summary>Smallest swing (deg) toward the open side that puts the shoulder spot in the clear — in
            /// an inner corner the wall can be closer than the shoulder distance itself.</summary>
            private float ShoulderShift(float angle)
            {
                float room = Mathf.Abs(angle - 90f);
                for (float shift = 0f; shift < room; shift += 15f)
                {
                    Vector3 spot = ShoulderPos(angle, shift);
                    if ((ClearFromChest(spot) - spot).sqrMagnitude < 1e-4f) return shift;
                }
                return room;
            }

            /// <summary>Brings a point back to where it is clear along the line from the climber's chest,
            /// which is always in the open. (The orbit center can sit inside geometry: a jump at a nearby wall.)</summary>
            private Vector3 ClearFromChest(Vector3 center)
            {
                Vector3 chest = Chest, d = center - chest;
                float full = d.magnitude;
                return full < 1e-3f ? center : chest + d * (ClearDistance(chest, d / full, full) / full);
            }

            /// <summary>Lerp between two clear camera spots, steering the MIDDLE of the move around geometry.
            /// The ends are left alone so neither one pops.</summary>
            private Vector3 BlendClear(Vector3 from, Vector3 to, float t)
            {
                Vector3 pos = Vector3.Lerp(from, to, t);
                float mid = Mathf.Clamp01(Mathf.Min(t, 1f - t) * 8f);
                if (!_c.enableCameraCollision || mid <= 0f) return pos;
                return Vector3.Lerp(pos, ClearFromChest(pos), mid);
            }

            /// <summary>How far a camera-sized sphere travels before touching anything but the player.</summary>
            private float ClearDistance(Vector3 from, Vector3 dir, float distance)
            {
                int mask = _c.cameraCollisionMask & ~(1 << _c.gameObject.layer);
                int n = Physics.SphereCastNonAlloc(from, _c.cameraCollisionRadius, dir, _hits, distance, mask,
                                                   QueryTriggerInteraction.Ignore);
                float clear = distance;
                for (int i = 0; i < n; i++)
                {
                    // distance 0 = already touching at the start (the wall the climber hugs): that says nothing
                    // about the path, so test the bare line against it instead.
                    float d = _hits[i].distance;
                    Collider col = _hits[i].collider;
                    if (d >= clear || col.transform.IsChildOf(_c.transform)) continue;
                    if (d <= 0f)
                    {
                        if (!col.Raycast(new Ray(from, dir), out RaycastHit line, distance)) continue;
                        d = Mathf.Max(0f, line.distance - _c.cameraCollisionRadius);
                        if (d >= clear) continue;
                    }
                    clear = d;
                }
                return clear;
            }
        }
    }
}
