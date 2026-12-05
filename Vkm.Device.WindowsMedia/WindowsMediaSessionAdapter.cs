using System;
using System.Threading.Tasks;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace Vkm.Device.WindowsMedia
{
    internal sealed class WindowsMediaSessionAdapter : IWindowsMediaSessionAdapter
    {
        private const int MinimumWindowsBuild = 17763;
        private const ulong MaximumThumbnailSize = 16 * 1024 * 1024;

        private readonly object _sync = new object();
        private Task<GlobalSystemMediaTransportControlsSessionManager> _managerTask;
        private GlobalSystemMediaTransportControlsSessionManager _manager;
        private GlobalSystemMediaTransportControlsSession _currentSession;
        private bool _listening;
        private bool _managerEventsAttached;

        public event EventHandler Changed;

        public async Task<WindowsMediaSessionSnapshot> GetCurrentAsync()
        {
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, MinimumWindowsBuild))
                return null;

            try
            {
                var manager = await GetManagerAsync();
                var session = manager?.GetCurrentSession();
                if (session == null)
                    return null;

                GlobalSystemMediaTransportControlsSessionMediaProperties mediaProperties = null;
                GlobalSystemMediaTransportControlsSessionPlaybackInfo playbackInfo = null;
                GlobalSystemMediaTransportControlsSessionTimelineProperties timeline = null;
                try
                {
                    mediaProperties = await session.TryGetMediaPropertiesAsync();
                }
                catch (Exception)
                {
                }

                try
                {
                    playbackInfo = session.GetPlaybackInfo();
                }
                catch (Exception)
                {
                }

                try
                {
                    timeline = session.GetTimelineProperties();
                }
                catch (Exception)
                {
                }

                var thumbnailData = await GetThumbnailData(mediaProperties?.Thumbnail);

                return new WindowsMediaSessionSnapshot(
                    mediaProperties?.Title,
                    mediaProperties?.Artist,
                    mediaProperties?.AlbumTitle,
                    playbackInfo?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
                    timeline?.StartTime ?? TimeSpan.Zero,
                    timeline?.EndTime ?? TimeSpan.Zero,
                    timeline?.Position ?? TimeSpan.Zero,
                    timeline?.LastUpdatedTime ?? DateTimeOffset.MinValue,
                    playbackInfo?.PlaybackRate,
                    thumbnailData);
            }
            catch (Exception)
            {
                return null;
            }
        }

        public void Start()
        {
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, MinimumWindowsBuild))
                return;

            lock (_sync)
            {
                if (_listening)
                    return;

                _listening = true;
            }

            _ = StartListeningAsync();
        }

        public void Stop()
        {
            lock (_sync)
            {
                if (!_listening)
                    return;

                _listening = false;
                if (_managerEventsAttached)
                {
                    _manager.CurrentSessionChanged -= OnCurrentSessionChanged;
                    _manager.SessionsChanged -= OnSessionsChanged;
                    _managerEventsAttached = false;
                }

                SetCurrentSessionUnsafe(null);
            }
        }

        private async Task<GlobalSystemMediaTransportControlsSessionManager> GetManagerAsync()
        {
            Task<GlobalSystemMediaTransportControlsSessionManager> managerTask;
            lock (_sync)
            {
                _managerTask ??= RequestManagerAsync();
                managerTask = _managerTask;
            }

            var manager = await managerTask;
            lock (_sync)
            {
                if (manager != null)
                {
                    _manager = manager;
                }
                else if (ReferenceEquals(_managerTask, managerTask))
                {
                    _managerTask = null;
                }
            }

            return manager;
        }

        private static async Task<GlobalSystemMediaTransportControlsSessionManager> RequestManagerAsync()
        {
            try
            {
                return await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            }
            catch (Exception)
            {
                return null;
            }
        }

        private async Task StartListeningAsync()
        {
            var manager = await GetManagerAsync();
            if (manager == null)
            {
                RaiseChanged();
                return;
            }

            lock (_sync)
            {
                if (!_listening)
                    return;

                manager.CurrentSessionChanged += OnCurrentSessionChanged;
                manager.SessionsChanged += OnSessionsChanged;
                _managerEventsAttached = true;
            }

            UpdateCurrentSession(manager, true);
        }

        private void OnCurrentSessionChanged(
            GlobalSystemMediaTransportControlsSessionManager sender,
            CurrentSessionChangedEventArgs args)
        {
            UpdateCurrentSession(sender, true);
        }

        private void OnSessionsChanged(
            GlobalSystemMediaTransportControlsSessionManager sender,
            SessionsChangedEventArgs args)
        {
            UpdateCurrentSession(sender, false);
        }

        private void UpdateCurrentSession(GlobalSystemMediaTransportControlsSessionManager manager, bool alwaysNotify)
        {
            GlobalSystemMediaTransportControlsSession session;
            try
            {
                session = manager.GetCurrentSession();
            }
            catch (Exception)
            {
                session = null;
            }

            bool changed;
            lock (_sync)
            {
                if (!_listening || !ReferenceEquals(_manager, manager))
                    return;

                changed = SetCurrentSessionUnsafe(session);
            }

            if (changed || alwaysNotify)
                RaiseChanged();
        }

        private bool SetCurrentSessionUnsafe(GlobalSystemMediaTransportControlsSession session)
        {
            if (ReferenceEquals(_currentSession, session))
                return false;

            if (_currentSession != null)
            {
                _currentSession.MediaPropertiesChanged -= OnMediaPropertiesChanged;
                _currentSession.PlaybackInfoChanged -= OnPlaybackInfoChanged;
                _currentSession.TimelinePropertiesChanged -= OnTimelinePropertiesChanged;
            }

            _currentSession = session;
            if (_currentSession != null)
            {
                _currentSession.MediaPropertiesChanged += OnMediaPropertiesChanged;
                _currentSession.PlaybackInfoChanged += OnPlaybackInfoChanged;
                _currentSession.TimelinePropertiesChanged += OnTimelinePropertiesChanged;
            }

            return true;
        }

        private void OnMediaPropertiesChanged(
            GlobalSystemMediaTransportControlsSession sender,
            MediaPropertiesChangedEventArgs args)
        {
            RaiseChanged();
        }

        private void OnPlaybackInfoChanged(
            GlobalSystemMediaTransportControlsSession sender,
            PlaybackInfoChangedEventArgs args)
        {
            RaiseChanged();
        }

        private void OnTimelinePropertiesChanged(
            GlobalSystemMediaTransportControlsSession sender,
            TimelinePropertiesChangedEventArgs args)
        {
            RaiseChanged();
        }

        private void RaiseChanged()
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }

        private static async Task<byte[]> GetThumbnailData(IRandomAccessStreamReference thumbnail)
        {
            try
            {
                if (thumbnail == null)
                    return null;

                using (var stream = await thumbnail.OpenReadAsync())
                {
                    if (stream.Size == 0 || stream.Size > MaximumThumbnailSize)
                        return null;

                    var thumbnailData = new byte[checked((int)stream.Size)];
                    using (var reader = new DataReader(stream.GetInputStreamAt(0)))
                    {
                        await reader.LoadAsync(checked((uint)thumbnailData.Length));
                        reader.ReadBytes(thumbnailData);
                    }

                    return thumbnailData;
                }
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}