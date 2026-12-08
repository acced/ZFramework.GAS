using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace ZFramework.GAS.Editor
{
    internal sealed class ClipPoseSampler : IAnimationPreviewSampler
    {
        private readonly AnimationClip _clip;
        private readonly GameObject _root;
        private readonly Transform[] _bones;
        private readonly Vector3[] _positions, _scales;
        private readonly Quaternion[] _rotations;
        private readonly (int bone, int posMask, int scaleMask)[] _partial;

        public ClipPoseSampler(GameObject instance, AnimationClip clip)
        {
            _clip = clip;
            var animator = instance.GetComponentInChildren<Animator>(true);
            _root = animator != null ? animator.gameObject : instance;
            _bones = instance.GetComponentsInChildren<Transform>(true);
            _positions = Array.ConvertAll(_bones, bone => bone.localPosition);
            _rotations = Array.ConvertAll(_bones, bone => bone.localRotation);
            _scales = Array.ConvertAll(_bones, bone => bone.localScale);

            // Unity 6's SampleAnimation zeroes unkeyed Vector3 components when only a subset of axes is keyed.
            var masks = new Dictionary<int, (int pos, int scale)>();
            foreach (var b in AnimationUtility.GetCurveBindings(clip))
            {
                if (b.type != typeof(Transform)) continue;
                int axis = b.propertyName.EndsWith(".x", StringComparison.Ordinal) ? 1 :
                    b.propertyName.EndsWith(".y", StringComparison.Ordinal) ? 2 :
                    b.propertyName.EndsWith(".z", StringComparison.Ordinal) ? 4 : 0;
                if (axis == 0) continue;
                bool isPos = b.propertyName.StartsWith("m_LocalPosition.", StringComparison.Ordinal);
                bool isScale = !isPos && b.propertyName.StartsWith("m_LocalScale.", StringComparison.Ordinal);
                if (!isPos && !isScale) continue;
                Transform target = string.IsNullOrEmpty(b.path) ? _root.transform : _root.transform.Find(b.path);
                int idx = Array.IndexOf(_bones, target);
                if (idx < 0) continue;
                masks.TryGetValue(idx, out var m);
                masks[idx] = isPos ? (m.pos | axis, m.scale) : (m.pos, m.scale | axis);
            }
            var partial = new List<(int, int, int)>();
            foreach (var pair in masks)
                if ((pair.Value.pos is > 0 and < 7) || (pair.Value.scale is > 0 and < 7))
                    partial.Add((pair.Key, pair.Value.pos, pair.Value.scale));
            _partial = partial.Count > 0 ? partial.ToArray() : Array.Empty<(int, int, int)>();
        }

        public void Sample(float normalizedTime)
        {
            Restore();
            _clip.SampleAnimation(_root, Mathf.Clamp01(normalizedTime) * _clip.length);
            for (int i = 0; i < _partial.Length; i++)
            {
                var (bone, pm, sm) = _partial[i];
                if (pm is > 0 and < 7)
                {
                    Vector3 cur = _bones[bone].localPosition, orig = _positions[bone];
                    _bones[bone].localPosition = new Vector3((pm & 1) != 0 ? cur.x : orig.x, (pm & 2) != 0 ? cur.y : orig.y, (pm & 4) != 0 ? cur.z : orig.z);
                }
                if (sm is > 0 and < 7)
                {
                    Vector3 cur = _bones[bone].localScale, orig = _scales[bone];
                    _bones[bone].localScale = new Vector3((sm & 1) != 0 ? cur.x : orig.x, (sm & 2) != 0 ? cur.y : orig.y, (sm & 4) != 0 ? cur.z : orig.z);
                }
            }
        }

        private void Restore()
        {
            for (int i = 0; i < _bones.Length; i++)
            {
                _bones[i].localPosition = _positions[i];
                _bones[i].localRotation = _rotations[i];
                _bones[i].localScale = _scales[i];
            }
        }

        public void Dispose() => Restore();
    }
}
