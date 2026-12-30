using System;
using UnityEngine;

namespace Game.HexWorld
{
    public enum HexPlug { None, A, B, C }

    /// <summary>
    /// Stable identity of a base-hexagon vertex, clockwise from the top (+Z) seen from above.
    /// The value is also the index in <see cref="HexWorldLayout.Zones"/>, so never reorder these.
    /// </summary>
    public enum HexVertex { Top, UpperRight, LowerRight, Bottom, LowerLeft, UpperLeft }

    /// <summary>
    /// One of the six hexagons. Sides are numbered clockwise from the top: side n faces n * 60°.
    /// A state is a number of 120° clockwise steps: 0 = 0°, 1 = +120°, 2 = 240° (same as -120°).
    /// </summary>
    [Serializable]
    public class HexZone
    {
        public const int SideCount = 6;
        public const int StateCount = 3;

        public string name;
        public Color color;
        public Transform container;
        [Tooltip("Locks the zone at its current rotation.")]
        public bool isFixed;
        [Tooltip("Plug on each side while the zone is at 0°.")]
        public HexPlug[] sides = new HexPlug[SideCount];
        public int state;

        public HexZone(string name, Color color, params HexPlug[] sides)
        {
            this.name = name;
            this.color = color;
            this.sides = sides;
        }

        /// <summary>Plug that faces the given world side when the zone is in the given state.</summary>
        public HexPlug PlugFacing(int worldSide, int atState) =>
            sides[(worldSide - atState * 2 + SideCount * 2) % SideCount];

        /// <summary>
        /// The lowest state with the same plug arrangement. It differs from the input only when
        /// repeated plugs make two rotations equivalent. A fixed zone only has its own state.
        /// </summary>
        public int CanonicalState(int atState)
        {
            if (isFixed) return atState;
            for (int s = 0; s < atState; s++)
                if (HasSameLayout(s, atState)) return s;
            return atState;
        }

        private bool HasSameLayout(int a, int b)
        {
            for (int side = 0; side < SideCount; side++)
                if (PlugFacing(side, a) != PlugFacing(side, b)) return false;
            return true;
        }
    }
}
