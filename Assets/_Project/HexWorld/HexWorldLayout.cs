using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace Game.HexWorld
{
    /// <summary>
    /// Root of P_HexWorld. Places six zone containers on the vertices of a base hexagon, rotates
    /// them in 120° steps, and keeps a named list of every plug combination they can form.
    /// Authoring goes through the custom inspector (HexWorldLayoutEditor).
    /// </summary>
    [DisallowMultipleComponent]
    public class HexWorldLayout : MonoBehaviour
    {
        public const int ZoneCount = 6;
        public const float MinZoneSize = 0.01f;
        private const float ReferenceZoneSize = 2f; // the zone size at which containers are scaled x1

        [Tooltip("Corner-to-corner size of one zone, in metres. 2 m = x1 container scale.")]
        [SerializeField, Min(MinZoneSize)] private float zoneSize = ReferenceZoneSize;
        [SerializeField] private HexZone[] zones = CreateDefaultZones();
        [SerializeField] private List<HexCombination> combinations = new List<HexCombination>();

        // Named combinations that a later setup can no longer reach (e.g. a zone became fixed).
        // Kept so that their names return when the combination does.
        [SerializeField, HideInInspector] private List<HexCombination> retiredNames = new List<HexCombination>();
        [SerializeField, HideInInspector] private string calculatedSetup = "";

        public IReadOnlyList<HexZone> Zones => zones;
        public IReadOnlyList<HexCombination> Combinations => combinations;

        /// <summary>Center-to-vertex distance of the base hexagon. Zones this far apart touch exactly.</summary>
        public float BaseRadius => zoneSize * Mathf.Sqrt(3f) * 0.5f;
        public float ContainerScale => zoneSize / ReferenceZoneSize;

        /// <summary>True when size, plugs or fixed zones changed after the last <see cref="Calculate"/>.</summary>
        public bool NeedsCalculate => calculatedSetup != DescribeSetup();

        /// <summary>Index of the active combination, or -1 when the list doesn't contain it.</summary>
        public int CurrentCombination
        {
            get
            {
                int code = HexCombination.CurrentCode(zones);
                for (int i = 0; i < combinations.Count; i++)
                    if (combinations[i].code == code) return i;
                return -1;
            }
        }

        /// <summary>Local position of a base-hexagon vertex.</summary>
        public Vector3 VertexPosition(HexVertex vertex) =>
            Quaternion.Euler(0f, (int)vertex * 60f, 0f) * Vector3.forward * BaseRadius;

        /// <summary>A container must be a direct child, used by one zone only.</summary>
        public bool HasValidContainer(int zone)
        {
            Transform container = zones[zone].container;
            if (container == null || container.parent != transform) return false;
            for (int i = 0; i < zones.Length; i++)
                if (i != zone && zones[i].container == container) return false;
            return true;
        }

        /// <summary>Places, scales and rotates the containers, then rebuilds the combination list.</summary>
        public void Calculate()
        {
            for (int i = 0; i < zones.Length; i++)
            {
                if (!HasValidContainer(i)) continue;
                zones[i].container.localPosition = VertexPosition((HexVertex)i);
                zones[i].container.localScale = Vector3.one * ContainerScale;
                ApplyRotation(i);
            }
            RebuildCombinations();
            calculatedSetup = DescribeSetup();
        }

        /// <summary>Rotates one zone. Returns false if the zone is fixed.</summary>
        public bool SetZoneState(HexVertex vertex, int state)
        {
            HexZone zone = zones[(int)vertex];
            if (zone.isFixed || state < 0 || state >= HexZone.StateCount) return false;
            zone.state = state;
            ApplyRotation((int)vertex);
            return true;
        }

        /// <summary>
        /// Rotates every zone to a combination from the list. Changes nothing and returns false if
        /// a fixed zone would have to move.
        /// </summary>
        public bool ApplyCombination(int index)
        {
            if (index < 0 || index >= combinations.Count) return false;
            int code = combinations[index].code;

            for (int i = 0; i < zones.Length; i++)
                if (zones[i].isFixed && zones[i].state != HexCombination.StateOf(code, i)) return false;

            for (int i = 0; i < zones.Length; i++)
                SetZoneState((HexVertex)i, HexCombination.StateOf(code, i));
            return true;
        }

        private void ApplyRotation(int zone)
        {
            if (HasValidContainer(zone))
                zones[zone].container.localRotation = Quaternion.Euler(0f, zones[zone].state * 120f, 0f);
        }

        private void RebuildCombinations()
        {
            var names = new Dictionary<int, string>();
            foreach (HexCombination c in retiredNames) names[c.code] = c.name;
            foreach (HexCombination c in combinations) names[c.code] = c.name;

            combinations.Clear();
            foreach (int code in HexCombination.Enumerate(zones))
            {
                names.TryGetValue(code, out string known);
                names.Remove(code);
                combinations.Add(new HexCombination { name = known ?? "", code = code });
            }

            retiredNames.Clear();
            foreach (KeyValuePair<int, string> left in names)
                if (!string.IsNullOrEmpty(left.Value))
                    retiredNames.Add(new HexCombination { name = left.Value, code = left.Key });
        }

        private string DescribeSetup()
        {
            var text = new StringBuilder();
            text.Append(zoneSize.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
            foreach (HexZone zone in zones)
            {
                text.Append('|');
                foreach (HexPlug plug in zone.sides) text.Append((int)plug);
                if (zone.isFixed) text.Append('F').Append(zone.state);
            }
            return text.ToString();
        }

        // Plugs as drawn in _HexworldBrief/worldhexB.png; sides run clockwise from the top.
        private static HexZone[] CreateDefaultZones()
        {
            const HexPlug o = HexPlug.None, a = HexPlug.A, b = HexPlug.B, c = HexPlug.C;
            return new[]
            {
                new HexZone("Red", new Color(1f, 0f, 0f), c, o, b, o, a, o),
                new HexZone("Green", new Color(0.02f, 0.75f, 0.17f), o, c, o, b, o, a),
                new HexZone("Cyan", new Color(0f, 1f, 1f), a, o, c, o, b, o),
                new HexZone("Magenta", new Color(1f, 0f, 1f), o, a, o, c, o, b),
                new HexZone("Blue", new Color(0f, 0f, 1f), b, o, a, o, c, o),
                new HexZone("Yellow", new Color(0.88f, 0.86f, 0f), o, b, o, a, o, c),
            };
        }
    }
}
