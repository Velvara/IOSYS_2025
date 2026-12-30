using System;
using System.Collections.Generic;

namespace Game.HexWorld
{
    /// <summary>
    /// One arrangement of all six zones. The six states are packed into one base-3 number
    /// (digit n = zone n) to keep prefab overrides small: the list can hold up to 729 entries.
    /// </summary>
    [Serializable]
    public class HexCombination
    {
        public string name = "";
        public int code;

        public static int StateOf(int code, int zone)
        {
            for (int i = 0; i < zone; i++) code /= HexZone.StateCount;
            return code % HexZone.StateCount;
        }

        /// <summary>Code of the zones' current states, ignoring rotations that change no plugs.</summary>
        public static int CurrentCode(IReadOnlyList<HexZone> zones)
        {
            int code = 0;
            for (int i = zones.Count - 1; i >= 0; i--)
                code = code * HexZone.StateCount + zones[i].CanonicalState(zones[i].state);
            return code;
        }

        /// <summary>
        /// Every distinct plug arrangement the zones can reach. Fixed zones contribute only their
        /// current state, so n free zones with three different plugs each give 3^n codes.
        /// </summary>
        public static List<int> Enumerate(IReadOnlyList<HexZone> zones)
        {
            var codes = new List<int> { 0 };
            int weight = 1;
            foreach (HexZone zone in zones)
            {
                var next = new List<int>(codes.Count * HexZone.StateCount);
                for (int s = 0; s < HexZone.StateCount; s++)
                {
                    if (zone.isFixed ? s != zone.state : zone.CanonicalState(s) != s) continue;
                    foreach (int code in codes) next.Add(code + s * weight);
                }
                codes = next;
                weight *= HexZone.StateCount;
            }
            return codes;
        }
    }
}
