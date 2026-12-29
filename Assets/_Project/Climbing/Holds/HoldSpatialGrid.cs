using System.Collections.Generic;
using UnityEngine;
using Game.Core.Climbing;

namespace Game.Climbing
{
    /// <summary>
    /// Uniform spatial hash over ONE surface's holds — the single way anything asks "which holds are
    /// near this point" (traversal, feet, slide, mantle, grab scan, risk overlay, carbine reach).
    /// Owned and cached by <see cref="ClimbableSurface.Grid"/>; never build one per query.
    ///
    /// Holds are stored in the surface's RIGID frame (its position + rotation removed, its scale baked
    /// in), so distances are real metres and a surface that moves or turns needs no rebuild — world
    /// poses are derived from the live transform on read. Only a scale change invalidates it.
    ///
    /// Queries touch just the overlapped cells and fill a caller-owned list, so they never allocate
    /// once that list has grown to its working size. Indices are parallel to the surface's Holds list.
    /// </summary>
    public sealed class HoldSpatialGrid
    {
        private readonly float _cell;
        private readonly Transform _surface;
        private readonly Vector3 _scale;
        private readonly Vector3[] _pos;            // rigid frame
        private readonly Vector3[] _normal;         // rigid frame, TRUE surface normal
        private readonly Quaternion[] _rot;         // rigid frame, grip basis
        private readonly Vector3[] _grip;           // rigid frame, grip forward (= _rot forward, cached)
        private readonly Dictionary<Vector3Int, Vector2Int> _cells;   // cell → (start, count) into _order
        private readonly int[] _order;

        /// <summary>Hold positions in the surface's rigid frame, index-parallel to the hold list.</summary>
        public Vector3[] RigidPositions => _pos;
        /// <summary>True surface normals in the surface's rigid frame, index-parallel to the hold list.</summary>
        public Vector3[] RigidNormals => _normal;
        /// <summary>Horizontalised grab directions in the rigid frame, index-parallel to the hold list.</summary>
        public Vector3[] RigidGrips => _grip;
        public int Count => _pos.Length;

        /// <summary>False once the surface was rescaled (positions have its scale baked in).</summary>
        public bool IsValidFor(Transform surface) => surface == _surface && surface.lossyScale == _scale;

        public HoldSpatialGrid(IReadOnlyList<ClimbHoldData> holds, Transform surface, float cellSize)
        {
            _cell = Mathf.Max(0.05f, cellSize);
            _surface = surface;
            _scale = surface.lossyScale;
            int n = holds.Count;
            _pos = new Vector3[n];
            _normal = new Vector3[n];
            _rot = new Quaternion[n];
            _grip = new Vector3[n];
            _order = new int[n];

            Vector3 origin = surface.position;
            Quaternion inv = Quaternion.Inverse(surface.rotation);
            var cellOf = new Vector3Int[n];
            _cells = new Dictionary<Vector3Int, Vector2Int>(Mathf.Max(16, n / 4));
            for (int i = 0; i < n; i++)
            {
                ClimbHoldData h = holds[i];
                _pos[i] = inv * (surface.TransformPoint(h.LocalPosition) - origin);
                _rot[i] = h.LocalRotation;
                _grip[i] = h.LocalRotation * Vector3.forward;
                // Holds baked before true normals existed (and procedural trunks) carry none — their
                // grip direction is the best answer available.
                _normal[i] = h.LocalNormal.sqrMagnitude > 0.25f ? h.LocalNormal.normalized : _grip[i];

                Vector3Int c = CellOf(_pos[i]);
                cellOf[i] = c;
                _cells.TryGetValue(c, out Vector2Int range);
                range.y++;
                _cells[c] = range;
            }

            // Counting sort into one flat array: cell → contiguous index range.
            var keys = new List<Vector3Int>(_cells.Keys);
            int start = 0;
            foreach (Vector3Int k in keys)
            {
                int count = _cells[k].y;
                _cells[k] = new Vector2Int(start, 0);
                start += count;
            }
            for (int i = 0; i < n; i++)
            {
                Vector2Int range = _cells[cellOf[i]];
                _order[range.x + range.y] = i;
                range.y++;
                _cells[cellOf[i]] = range;
            }
        }

        // ------------------------------------------------------------------ world reads

        public Vector3 WorldPosition(int i) => _surface.position + _surface.rotation * _pos[i];
        /// <summary>Grip basis: forward = (horizontalised) grab direction out of the wall, up = hold up.</summary>
        public Quaternion WorldRotation(int i) => _surface.rotation * _rot[i];
        /// <summary>Grab direction out of the wall (the forward of <see cref="WorldRotation"/>).</summary>
        public Vector3 WorldGrip(int i) => _surface.rotation * _grip[i];
        /// <summary>The geometry's real outward normal — tilts with overhangs, unlike the grip basis.</summary>
        public Vector3 WorldNormal(int i) => _surface.rotation * _normal[i];

        // ------------------------------------------------------------------ queries

        /// <summary>Fills <paramref name="result"/> (cleared first) with all holds within
        /// <paramref name="radius"/> of a WORLD point.</summary>
        public void Query(Vector3 worldCenter, float radius, List<int> result)
            => QueryRigid(ToRigid(worldCenter), radius, result);

        /// <summary><see cref="Query"/> with the center already in the surface's rigid frame.</summary>
        public void QueryRigid(Vector3 center, float radius, List<int> result)
        {
            result.Clear();
            float r2 = radius * radius;
            Vector3 ext = new Vector3(radius, radius, radius);
            Vector3Int lo = CellOf(center - ext), hi = CellOf(center + ext);
            for (int x = lo.x; x <= hi.x; x++)
                for (int y = lo.y; y <= hi.y; y++)
                    for (int z = lo.z; z <= hi.z; z++)
                    {
                        if (!_cells.TryGetValue(new Vector3Int(x, y, z), out Vector2Int range)) continue;
                        for (int k = range.x, end = range.x + range.y; k < end; k++)
                        {
                            int idx = _order[k];
                            if ((_pos[idx] - center).sqrMagnitude <= r2) result.Add(idx);
                        }
                    }
        }

        /// <summary>True when any hold lies within <paramref name="radius"/> of a world point.</summary>
        public bool AnyWithin(Vector3 worldCenter, float radius) => Nearest(worldCenter, radius) >= 0;

        /// <summary>Index of the hold nearest a world point within <paramref name="radius"/>, or −1.</summary>
        public int Nearest(Vector3 worldPoint, float radius)
        {
            Vector3 center = ToRigid(worldPoint);
            Vector3 ext = new Vector3(radius, radius, radius);
            Vector3Int lo = CellOf(center - ext), hi = CellOf(center + ext);
            float best = radius * radius;
            int index = -1;
            for (int x = lo.x; x <= hi.x; x++)
                for (int y = lo.y; y <= hi.y; y++)
                    for (int z = lo.z; z <= hi.z; z++)
                    {
                        if (!_cells.TryGetValue(new Vector3Int(x, y, z), out Vector2Int range)) continue;
                        for (int k = range.x, end = range.x + range.y; k < end; k++)
                        {
                            int idx = _order[k];
                            float d = (_pos[idx] - center).sqrMagnitude;
                            if (d <= best) { best = d; index = idx; }
                        }
                    }
            return index;
        }

        private Vector3 ToRigid(Vector3 world) => Quaternion.Inverse(_surface.rotation) * (world - _surface.position);

        private Vector3Int CellOf(Vector3 p) => new Vector3Int(
            Mathf.FloorToInt(p.x / _cell), Mathf.FloorToInt(p.y / _cell), Mathf.FloorToInt(p.z / _cell));

        // ------------------------------------------------------------------ hold topology

        /// <summary>
        /// Do two holds sit on the two walls of an INNER corner (walls folding toward the climber)?
        /// True when each hold lies in FRONT of the other's surface — on an outer corner, or on the far
        /// side of a thin wall, at least one lies behind. That is what makes it safe to step or link
        /// across a facing change the same-face filter would refuse. Any consistent frame works.
        /// </summary>
        /// <param name="minNormalDot">Rejects near-opposite walls (chimneys): the normals' dot must be at least this.</param>
        public static bool IsInnerCorner(Vector3 posA, Vector3 normalA, Vector3 posB, Vector3 normalB, float minNormalDot)
        {
            if (Vector3.Dot(normalA, normalB) < minNormalDot) return false;
            Vector3 d = posB - posA;
            float bInFrontOfA = Vector3.Dot(d, normalA);
            float aInFrontOfB = -Vector3.Dot(d, normalB);
            // A hand right at the crease is ~0 in front of the other wall, so only ONE side needs real
            // clearance; the other just must not be behind (small slack for bumpy geometry).
            return Mathf.Max(bInFrontOfA, aInFrontOfB) > 0.05f && Mathf.Min(bInFrontOfA, aInFrontOfB) > -0.03f;
        }
    }
}
