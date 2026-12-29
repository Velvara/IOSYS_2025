using UnityEngine;

namespace Game.Climbing
{
    /// <summary>
    /// ClimbController — the climb's state machine. Exactly ONE <see cref="Phase"/> is active; every
    /// change goes through <see cref="SetPhase"/>, whose exit step releases whatever that phase owned
    /// (prompts, particles, the camera, the announced stamina cost), so no exit path can forget to.
    ///
    ///   Free ─ grab ─► Climbing ─ Jump ─► BracedReady ─ Jump ─► JumpWindup ─► JumpAirborne ─► Free / grab
    ///        └ falling grab ─► Sliding ─► Dormant ─ input ─► Climbing
    ///   Climbing ─ failed grip roll ─► Slipping ─► Dormant / Free
    ///   Climbing ─ top ─► Mantling ─► GettingUp ─► Free          (any) ─ let go ─► Releasing ─► Free
    /// </summary>
    public partial class ClimbController
    {
        private enum Phase
        {
            /// <summary>Not climbing — locomotion (or another system) owns the body.</summary>
            Free,
            /// <summary>After a jump-off: the MOTOR flies the body; pose + camera are held until land / catch / fall.</summary>
            JumpAirborne,
            /// <summary>On the wall with traversal live (hands on, or stepping onto, holds).</summary>
            Climbing,
            /// <summary>Peek: one hand loosened, movement locked, the arc camera engaged.</summary>
            BracedReady,
            /// <summary>Jump pressed: squaring up with the hands still pinned, awaiting the leave-wall event.</summary>
            JumpWindup,
            /// <summary>Entry slide after a falling grab.</summary>
            Sliding,
            /// <summary>Failed grip roll: sliding down while the Use-QTE runs.</summary>
            Slipping,
            /// <summary>Slide stopped: body pinned, IK asleep, holds remembered but untouched until input.</summary>
            Dormant,
            /// <summary>Scripted top-out move.</summary>
            Mantling,
            /// <summary>Post-mantle fade to standing (control still locked).</summary>
            GettingUp,
            /// <summary>Letting go: IK fading out, then <see cref="Free"/>.</summary>
            Releasing
        }

        private Phase _phase = Phase.Free;

        /// <summary>True while climbing owns the body (every phase except free movement and the
        /// post-jump flight, which the motor drives).</summary>
        public bool IsClimbing => _phase != Phase.Free && _phase != Phase.JumpAirborne;

        /// <summary>Hands are the player's to command: traversal phases, not a scripted or falling one.</summary>
        private bool OnHolds => _phase == Phase.Climbing || _phase == Phase.Dormant || _phase == Phase.BracedReady;

        private void SetPhase(Phase next)
        {
            Phase prev = _phase;
            if (prev == next) return;
            _phase = next;

            switch (prev)
            {
                case Phase.Sliding:
                    _slideBraking = false;
                    HidePrompt();
                    StopSlideParticles();
                    break;

                case Phase.Slipping:
                    HideSlipPrompt();
                    StopSlideParticles();
                    break;

                case Phase.BracedReady:
                    _readyReturning = false;
                    _pendingSwap = false;
                    if (next == Phase.JumpWindup) break;      // the jump keeps the camera and pays the cost itself
                    _camera.Restore();
                    _stamina?.SetPendingStaminaCost(0f);      // backed out — the announced cost is never paid
                    if (next == Phase.Climbing) _pendulumFrozen = false;
                    break;

                case Phase.JumpWindup:
                    if (next != Phase.JumpAirborne) _camera.Restore();
                    break;

                case Phase.JumpAirborne:
                    _jumpReattachBlocked = false;
                    _jumpTurnT = 1f;
                    _camera.Restore();                        // no-op if a long fall already handed it back
                    break;
            }
        }
    }
}
