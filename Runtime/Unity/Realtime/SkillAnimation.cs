using GameplayTags;
using System;
using System.Collections.Generic;
using Object = UnityEngine.Object;

namespace ZFramework.GAS.Unity
{
    public readonly struct AnimationMarker
    {
        public readonly float Time;
        public readonly string Key, Id;
        public readonly IReadOnlyList<SkillActionDefinition> Actions;

        public AnimationMarker(float time, string key = null, string id = null, SkillActionDefinition[] actions = null)
        {
            Time = time; Key = key; Id = id;
            Actions = Array.AsReadOnly(actions == null || actions.Length == 0 ? Array.Empty<SkillActionDefinition>() : (SkillActionDefinition[])actions.Clone());
        }
    }

    public readonly struct AnimationCueRegion
    {
        public readonly float Start, End;
        public readonly GameplayTag CueTag;
        public AnimationCueRegion(float start, float end, GameplayTag cueTag) { Start = start; End = end; CueTag = cueTag; }
    }

    internal readonly struct TimelineBoundary
    {
        public const int TagOpen = 0, CueOpen = 1, TrackEnter = 2, Marker = 3, TrackExit = 4, TagClose = 5, CueClose = 6;
        public readonly float Time;
        public readonly int Kind, Index;
        public TimelineBoundary(float time, int kind, int index) { Time = time; Kind = kind; Index = index; }
    }

    public sealed class SkillAnimationDefinition
    {
        private readonly AnimationMarker[] _markers;
        private readonly AnimationCueRegion[] _cues;
        private readonly AnimationTagWindow[] _tags;
        internal readonly TimelineBoundary[] Boundaries;

        public Object Clip { get; }
        public float Duration { get; }
        public bool Loop { get; }
        public float BlendIn { get; }
        public float BlendOut { get; }
        public ReadOnlySpan<AnimationMarker> Markers => _markers;
        public ReadOnlySpan<AnimationCueRegion> CueRegions => _cues;
        public ReadOnlySpan<AnimationTagWindow> TagWindows => _tags;
        public IReadOnlyList<RuntimeTrackDefinition> RuntimeTracks { get; }

        public SkillAnimationDefinition(Object clip, float duration, bool loop = false,
            AnimationMarker[] markers = null, AnimationCueRegion[] cueRegions = null, AnimationTagWindow[] tagWindows = null,
            float blendIn = 0f, float blendOut = 0f, RuntimeTrackDefinition[] runtimeTracks = null)
        {
            if (!float.IsFinite(duration) || duration <= 0f) throw new ArgumentOutOfRangeException(nameof(duration));

            Clip = clip; Duration = duration; Loop = loop; BlendIn = blendIn; BlendOut = blendOut;
            _markers = markers == null || markers.Length == 0 ? Array.Empty<AnimationMarker>() : (AnimationMarker[])markers.Clone();
            _cues = cueRegions == null || cueRegions.Length == 0 ? Array.Empty<AnimationCueRegion>() : (AnimationCueRegion[])cueRegions.Clone();
            _tags = tagWindows == null || tagWindows.Length == 0 ? Array.Empty<AnimationTagWindow>() : (AnimationTagWindow[])tagWindows.Clone();
            Array.Sort(_markers, static (a, b) => a.Time.CompareTo(b.Time));
            Array.Sort(_cues, static (a, b) => a.Start.CompareTo(b.Start));
            Array.Sort(_tags, static (a, b) => a.Start.CompareTo(b.Start));
            var tracks = runtimeTracks == null || runtimeTracks.Length == 0
                ? Array.Empty<RuntimeTrackDefinition>() : (RuntimeTrackDefinition[])runtimeTracks.Clone();
            RuntimeTracks = Array.AsReadOnly(tracks);

            int total = _markers.Length + (_cues.Length + _tags.Length + tracks.Length) * 2;
            Boundaries = total > 0 ? new TimelineBoundary[total] : Array.Empty<TimelineBoundary>();
            int b = 0;
            for (int i = 0; i < _tags.Length; i++)
            {
                Boundaries[b++] = new TimelineBoundary(_tags[i].Start, TimelineBoundary.TagOpen, i);
                Boundaries[b++] = new TimelineBoundary(_tags[i].End < 0f ? duration : _tags[i].End, TimelineBoundary.TagClose, i);
            }
            for (int i = 0; i < _cues.Length; i++)
            {
                Boundaries[b++] = new TimelineBoundary(_cues[i].Start, TimelineBoundary.CueOpen, i);
                Boundaries[b++] = new TimelineBoundary(_cues[i].End < 0f ? duration : _cues[i].End, TimelineBoundary.CueClose, i);
            }
            for (int i = 0; i < tracks.Length; i++)
            {
                Boundaries[b++] = new TimelineBoundary(tracks[i].Start, TimelineBoundary.TrackEnter, i);
                Boundaries[b++] = new TimelineBoundary(tracks[i].End, TimelineBoundary.TrackExit, i);
            }
            for (int i = 0; i < _markers.Length; i++)
                Boundaries[b++] = new TimelineBoundary(_markers[i].Time, TimelineBoundary.Marker, i);
            Array.Sort(Boundaries, static (a, c) =>
            {
                int o = a.Time.CompareTo(c.Time);
                if (o == 0) o = a.Kind.CompareTo(c.Kind);
                return o == 0 ? a.Index.CompareTo(c.Index) : o;
            });
        }
    }
}
