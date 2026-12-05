using System;

namespace Vkm.Device.WindowsMedia
{
    internal sealed class WindowsMediaSessionSnapshot
    {
        private readonly byte[] _thumbnailData;

        public string Title { get; }
        public string Artist { get; }
        public string Album { get; }
        public bool IsPlaying { get; }
        public TimeSpan StartTime { get; }
        public TimeSpan EndTime { get; }
        public TimeSpan Position { get; }
        public DateTimeOffset LastUpdatedTime { get; }
        public double? PlaybackRate { get; }

        public WindowsMediaSessionSnapshot(
            string title,
            string artist,
            string album,
            bool isPlaying,
            TimeSpan startTime,
            TimeSpan endTime,
            TimeSpan position,
            DateTimeOffset lastUpdatedTime,
            double? playbackRate,
            byte[] thumbnailData)
        {
            Title = title;
            Artist = artist;
            Album = album;
            IsPlaying = isPlaying;
            StartTime = startTime;
            EndTime = endTime;
            Position = position;
            LastUpdatedTime = lastUpdatedTime;
            PlaybackRate = playbackRate;
            _thumbnailData = thumbnailData == null ? null : (byte[])thumbnailData.Clone();
        }

        public byte[] GetThumbnailData()
        {
            return _thumbnailData == null ? null : (byte[])_thumbnailData.Clone();
        }
    }
}