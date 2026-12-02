#if FRAXINUS_RP && (UNITY_6000_0_OR_NEWER || TUANJIE_1_8_OR_NEWER)
using System;
using System.Collections.Generic;
using UnityEngine;
using Draw = Fraxinus.GPUBatcher.GPUBatcherRenderer.IndirectDraw;

namespace Fraxinus.GPUBatcher.Backends.Indirect
{
    // A view owns this permutation for both its prepass and color pass. The GPU command
    // and visibility buffers retain their original indices, even when raster order changes.
    internal sealed class IndirectDrawOrder : IComparer<int>
    {
        internal int[] permutation { get; private set; }
        private int[] _indices = Array.Empty<int>();
        private Key[] _keys = Array.Empty<Key>();
        private int _count = -1;
        private readonly Dictionary<Material, int> _materialRanks = new();
        private readonly Dictionary<Mesh, int> _meshRanks = new();

        private struct Key
        {
            internal Material material;
            internal Mesh mesh;
            internal int materialRank, meshRank, layer;
            internal uint renderingLayers;

            internal bool Matches(in Draw draw) => ReferenceEquals(material, draw.material) &&
                ReferenceEquals(mesh, draw.mesh) && layer == draw.layer && renderingLayers == draw.renderingLayerMask;

            internal bool SameDomain(in Key other) => layer == other.layer && renderingLayers == other.renderingLayers;
        }

        internal void Prepare(List<Draw> draws, bool enabled)
        {
            if (!enabled || draws.Count < 3)
            {
                if (_count > 0) Array.Clear(_keys, 0, _count);
                permutation = null;
                _count = -1;
                return;
            }

            // Reuse the permutation while the capture has the same ordered resources and domains.
            if (_count == draws.Count)
            {
                int i = 0;
                while (i < _count && _keys[i].Matches(draws[i])) ++i;
                if (i == _count) return;
            }

            permutation = null;
            if (_count > draws.Count) Array.Clear(_keys, draws.Count, _count - draws.Count);
            _count = draws.Count;
            if (_keys.Length < _count)
            {
                int capacity = Mathf.NextPowerOfTwo(_count);
                Array.Resize(ref _keys, capacity);
                Array.Resize(ref _indices, capacity);
            }
            for (int i = 0; i < _count; ++i)
            {
                var draw = draws[i];
                if (!_materialRanks.TryGetValue(draw.material, out int materialRank))
                    _materialRanks.Add(draw.material, materialRank = _materialRanks.Count);
                if (!_meshRanks.TryGetValue(draw.mesh, out int meshRank))
                    _meshRanks.Add(draw.mesh, meshRank = _meshRanks.Count);
                _keys[i] = new Key { material = draw.material, mesh = draw.mesh, materialRank = materialRank,
                    meshRank = meshRank, layer = draw.layer, renderingLayers = draw.renderingLayerMask };
                _indices[i] = i;
            }

            var original = CountTransitions(false);
            bool alreadyGrouped = original.x == _materialRanks.Count - 1 && original.y == _meshRanks.Count - 1;
            _materialRanks.Clear();
            _meshRanks.Clear();
            if (alreadyGrouped) return;
            int start = 0;
            while (start < _count)
            {
                int end = start + 1;
                while (end < _count && _keys[start].SameDomain(_keys[end])) ++end;
                if (end - start >= 3) Array.Sort(_indices, start, end - start, this);
                start = end;
            }

            var candidate = CountTransitions(true);
            if (candidate.x <= original.x && candidate.y <= original.y &&
                (candidate.x < original.x || candidate.y < original.y))
                permutation = _indices;
        }

        // The material rank also fixes the shader and pass in the supported opaque adapter.
        // First occurrence and the source index give identical resources a stable tie break.
        public int Compare(int left, int right)
        {
            var a = _keys[left];
            var b = _keys[right];
            int c = a.materialRank.CompareTo(b.materialRank);
            if (c == 0) c = a.meshRank.CompareTo(b.meshRank);
            return c != 0 ? c : left.CompareTo(right);
        }

        private Vector2Int CountTransitions(bool sorted)
        {
            var counts = Vector2Int.zero;
            var previous = _keys[sorted ? _indices[0] : 0];
            for (int i = 1; i < _count; ++i)
            {
                var current = _keys[sorted ? _indices[i] : i];
                if (current.materialRank != previous.materialRank) ++counts.x;
                if (current.meshRank != previous.meshRank) ++counts.y;
                previous = current;
            }
            return counts;
        }
    }
}
#endif
