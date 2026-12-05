using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Vkm.Api.Basic;
using Vkm.Api.Data;
using Vkm.Api.Identification;
using Vkm.Library.Interfaces.Service.Player;

namespace Vkm.Device.WindowsMedia
{
    public class WindowsMediaPlayerService : IPlayerService, IInitializable
    {
        public static readonly Identifier Identifier = new Identifier("Vkm.WindowsMediaPlayerService");

        private IAlbumCoverService _albumCoverService;
        private readonly IWindowsMediaSessionAdapter _sessionAdapter;
        private readonly object _subscriberSync = new object();
        private readonly SemaphoreSlim _refreshLock = new SemaphoreSlim(1, 1);
        private EventHandler<PlayingEventArgs> _playingInfoChanged;
        private CancellationTokenSource _positionRefreshCancellation;
        private byte[] _cachedArtworkData;
        private BitmapRepresentation _cachedArtwork;
        private long _refreshVersion;

        public Identifier Id => Identifier;
        public string Name => "Windows Media Session Service";

        public event EventHandler<PlayingEventArgs> PlayingInfoChanged
        {
            add
            {
                if (value == null)
                    return;

                var startListening = false;
                lock (_subscriberSync)
                {
                    startListening = _playingInfoChanged == null;
                    _playingInfoChanged += value;
                    if (startListening)
                    {
                        _sessionAdapter.Changed += SessionAdapterOnChanged;
                        _sessionAdapter.Start();
                    }
                }

                if (startListening)
                    ScheduleRefresh();
            }
            remove
            {
                lock (_subscriberSync)
                {
                    if (_playingInfoChanged == null)
                        return;

                    _playingInfoChanged -= value;
                    if (_playingInfoChanged == null)
                    {
                        _sessionAdapter.Changed -= SessionAdapterOnChanged;
                        Interlocked.Increment(ref _refreshVersion);
                        StopPositionRefreshUnsafe();
                        _sessionAdapter.Stop();
                    }
                }
            }
        }

        public WindowsMediaPlayerService() : this(new WindowsMediaSessionAdapter())
        {
        }

        internal WindowsMediaPlayerService(IWindowsMediaSessionAdapter sessionAdapter)
        {
            _sessionAdapter = sessionAdapter ?? throw new ArgumentNullException(nameof(sessionAdapter));
        }

        public void InitContext(GlobalContext context)
        {
            _albumCoverService = context.GetServices<IAlbumCoverService>().FirstOrDefault();
        }

        public void Init()
        {
        }

        public async Task<PlayingInfo> GetCurrent()
        {
            await _refreshLock.WaitAsync();
            try
            {
                return await CreatePlayingInfoAsync(await _sessionAdapter.GetCurrentAsync());
            }
            catch (Exception)
            {
                return null;
            }
            finally
            {
                _refreshLock.Release();
            }
        }

        private void SessionAdapterOnChanged(object sender, EventArgs e)
        {
            ScheduleRefresh();
        }

        private void ScheduleRefresh()
        {
            long version;
            lock (_subscriberSync)
            {
                if (_playingInfoChanged == null)
                    return;

                version = Interlocked.Increment(ref _refreshVersion);
            }

            _ = RefreshAndPublishAsync(version);
        }

        private async Task RefreshAndPublishAsync(long version)
        {
            var lockTaken = false;
            try
            {
                await _refreshLock.WaitAsync();
                lockTaken = true;
                if (version != Volatile.Read(ref _refreshVersion))
                    return;

                var snapshot = await _sessionAdapter.GetCurrentAsync();
                if (version != Volatile.Read(ref _refreshVersion))
                    return;

                var playingInfo = await CreatePlayingInfoAsync(snapshot);
                UpdatePositionRefresh(snapshot?.IsPlaying == true);
                Publish(playingInfo);
            }
            catch (Exception)
            {
                if (version == Volatile.Read(ref _refreshVersion))
                {
                    ClearCachedArtwork();
                    UpdatePositionRefresh(false);
                    Publish(null);
                }
            }
            finally
            {
                if (lockTaken)
                    _refreshLock.Release();
            }
        }

        private async Task<PlayingInfo> CreatePlayingInfoAsync(WindowsMediaSessionSnapshot snapshot)
        {
            if (snapshot == null)
            {
                ClearCachedArtwork();
                return null;
            }

            var thumbnailData = snapshot.GetThumbnailData();
            if (thumbnailData == null)
            {
                var album = !string.IsNullOrEmpty(snapshot.Album) ? snapshot.Album : snapshot.Title;
                var cad = Encoding.UTF8.GetBytes(snapshot.Artist + " " + album);
                if (!AreEqual(_cachedArtworkData, cad))
                {
                    _cachedArtwork = await _albumCoverService.GetCover(snapshot.Artist, album);
                    _cachedArtworkData = cad;
                }
            }
            else if (!AreEqual(_cachedArtworkData, thumbnailData))
            {
                _cachedArtwork?.Dispose();
                _cachedArtworkData = thumbnailData;
                _cachedArtwork = WindowsMediaSnapshotMapper.CreateBitmapRepresentation(thumbnailData);
            }

            return WindowsMediaSnapshotMapper.ToPlayingInfo(
                snapshot,
                _cachedArtwork?.Clone(),
                DateTimeOffset.UtcNow);
        }

        private void ClearCachedArtwork()
        {
            _cachedArtwork?.Dispose();
            _cachedArtwork = null;
            _cachedArtworkData = null;
        }

        private static bool AreEqual(byte[] left, byte[] right)
        {
            if (ReferenceEquals(left, right))
                return true;

            if (left == null || right == null || left.Length != right.Length)
                return false;

            for (var i = 0; i < left.Length; i++)
                if (left[i] != right[i])
                    return false;

            return true;
        }

        private void Publish(PlayingInfo playingInfo)
        {
            EventHandler<PlayingEventArgs> handlers;
            lock (_subscriberSync)
                handlers = _playingInfoChanged;

            if (handlers == null)
            {
                playingInfo?.Dispose();
                return;
            }

            try
            {
                var eventArgs = new PlayingEventArgs(playingInfo);
                foreach (EventHandler<PlayingEventArgs> handler in handlers.GetInvocationList())
                {
                    try
                    {
                        handler(this, eventArgs);
                    }
                    catch (Exception)
                    {
                    }
                }
            }
            finally
            {
                playingInfo?.Dispose();
            }
        }

        private void UpdatePositionRefresh(bool isPlaying)
        {
            lock (_subscriberSync)
            {
                if (_playingInfoChanged == null)
                    isPlaying = false;

                if (isPlaying)
                {
                    if (_positionRefreshCancellation != null)
                        return;

                    _positionRefreshCancellation = new CancellationTokenSource();
                    _ = PositionRefreshLoopAsync(_positionRefreshCancellation.Token);
                }
                else
                {
                    StopPositionRefreshUnsafe();
                }
            }
        }

        private async Task PositionRefreshLoopAsync(CancellationToken cancellationToken)
        {
            try
            {
                while (true)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
                    ScheduleRefresh();
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        private void StopPositionRefreshUnsafe()
        {
            if (_positionRefreshCancellation == null)
                return;

            _positionRefreshCancellation.Cancel();
            _positionRefreshCancellation.Dispose();
            _positionRefreshCancellation = null;
        }
    }
}