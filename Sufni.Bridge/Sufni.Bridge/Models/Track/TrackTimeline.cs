using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Sufni.Bridge.Models;

public static class TrackTimeline
{
    /// <summary>
    /// Duration of the synthetic linear transition ramp inserted between consecutive source
    /// sessions by <see cref="Telemetry.TelemetryData.CombineSessions"/> (<c>sampleRate / 2</c> samples).
    /// </summary>
    public const double CombinedTransitionSeconds = 0.5;

    /// <summary>
    /// Expands a session into the wall-clock windows its samples actually came from, recursing
    /// through combined sessions until it reaches recordings. A combined session may itself hold
    /// combined sessions, and its own timestamp plus duration then describe one contiguous block
    /// that the recordings never occupied — the runs are minutes apart on the clock. Only the
    /// leaves carry real wall-clock time.
    /// </summary>
    /// <param name="sampleRateFor">
    /// Samples per second for one session, used to turn a leaf's crop into a wall-clock window.
    /// Combining bakes each source's crop into the combined data (see SessionListViewModel.Combine),
    /// so a cropped leaf contributes only its cropped span. Return 0 for a session whose rate is
    /// unknown; its crop is then ignored and the window is the full recording, which is off by the
    /// trimmed seconds. Pass null when no rate is available at all.
    /// </param>
    /// <param name="getSources">
    /// Combined-session sources by id, in session order. A function rather than the database
    /// service so the recursion can be tested without one.
    /// </param>
    public static async Task<List<WallClockSlice>> FlattenAsync(
        Guid sessionId,
        Func<Guid, Task<List<Guid>>> getSources,
        IReadOnlyDictionary<Guid, Session> byId,
        HashSet<Guid> combinedIds,
        double sessionStartSeconds = 0,
        Func<Guid, double>? sampleRateFor = null)
    {
        var sourceIds = await getSources(sessionId);
        if (sourceIds.Count == 0 || !combinedIds.Contains(sessionId))
        {
            if (!byId.TryGetValue(sessionId, out var leaf) || leaf.Timestamp is null)
                return [];

            var startMs = (long)leaf.Timestamp.Value * 1000;
            var durationMs = (long)(leaf.DurationSeconds ?? 0) * 1000;

            var rate = sampleRateFor?.Invoke(sessionId) ?? 0;
            if (rate > 0 &&
                leaf.CropStartSample is { } cropStart &&
                leaf.CropEndSample is { } cropEnd &&
                cropEnd > cropStart)
            {
                startMs += (long)(cropStart / rate * 1000.0);
                durationMs = (long)((cropEnd - cropStart) / rate * 1000.0);
            }

            if (durationMs <= 0) return [];
            return [new WallClockSlice(startMs, durationMs, sessionStartSeconds)];
        }

        var slices = new List<WallClockSlice>();
        var offset = sessionStartSeconds;
        for (var i = 0; i < sourceIds.Count; i++)
        {
            if (i > 0)
                offset += CombinedTransitionSeconds;

            var sourceId = sourceIds[i];
            var nested = await FlattenAsync(sourceId, getSources, byId, combinedIds, offset, sampleRateFor);
            slices.AddRange(nested);

            // Advance past the full stream span covered by this child (including any internal
            // transition ramps inside a nested combined session), matching CombineSessions.
            var childEnd = offset;
            foreach (var slice in nested)
            {
                var end = slice.SessionStartSeconds + slice.DurationMs / 1000.0;
                if (end > childEnd)
                    childEnd = end;
            }

            if (childEnd > offset)
                offset = childEnd;
            else if (byId.TryGetValue(sourceId, out var source))
                offset += source.DurationSeconds ?? 0;
        }

        return slices;
    }
}
