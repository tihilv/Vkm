using System;
using Vkm.Api.Basic;
using Vkm.Library.Interfaces.Service.Player;

namespace Vkm.Device.WindowsMedia
{
    internal static class WindowsMediaSnapshotMapper
    {
        public static PlayingInfo ToPlayingInfo(WindowsMediaSessionSnapshot snapshot)
        {
            if (snapshot == null)
                return null;

            return ToPlayingInfo(snapshot, CreateBitmapRepresentation(snapshot.GetThumbnailData()), DateTimeOffset.UtcNow);
        }

        public static PlayingInfo ToPlayingInfo(
            WindowsMediaSessionSnapshot snapshot,
            BitmapRepresentation bitmapRepresentation,
            DateTimeOffset currentTime)
        {
            if (snapshot == null)
                return null;

            var duration = snapshot.EndTime > snapshot.StartTime
                ? snapshot.EndTime - snapshot.StartTime
                : TimeSpan.Zero;
            var position = duration > TimeSpan.Zero
                ? ClampPosition(GetCurrentPosition(snapshot, currentTime), duration)
                : TimeSpan.Zero;

            return new PlayingInfo(
                snapshot.Title ?? string.Empty,
                snapshot.Artist ?? string.Empty,
                snapshot.Album ?? string.Empty,
                bitmapRepresentation,
                snapshot.IsPlaying,
                duration,
                position);
        }

        private static TimeSpan GetCurrentPosition(WindowsMediaSessionSnapshot snapshot, DateTimeOffset currentTime)
        {
            var position = snapshot.Position - snapshot.StartTime;
            if (!snapshot.IsPlaying || snapshot.LastUpdatedTime == DateTimeOffset.MinValue || currentTime <= snapshot.LastUpdatedTime)
                return position;

            var playbackRate = snapshot.PlaybackRate ?? 1;
            if (playbackRate <= 0 || !double.IsFinite(playbackRate))
                return position;

            var elapsedTicks = (currentTime - snapshot.LastUpdatedTime).Ticks * playbackRate;
            if (elapsedTicks > 0)
            {
                var advancedTicks = position.Ticks + elapsedTicks;
                if (advancedTicks >= snapshot.EndTime.Ticks - snapshot.StartTime.Ticks)
                    return snapshot.EndTime - snapshot.StartTime;

                if (advancedTicks <= 0)
                    return TimeSpan.Zero;

                return TimeSpan.FromTicks((long)advancedTicks);
            }

            return position;
        }

        private static TimeSpan ClampPosition(TimeSpan position, TimeSpan duration)
        {
            if (position < TimeSpan.Zero)
                return TimeSpan.Zero;

            return position > duration ? duration : position;
        }

        public static BitmapRepresentation CreateBitmapRepresentation(byte[] thumbnailData)
        {
            if (thumbnailData == null || thumbnailData.Length == 0)
                return null;

            try
            {
                return new BitmapRepresentation(thumbnailData);
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}