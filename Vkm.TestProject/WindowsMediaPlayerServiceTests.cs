using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Vkm.Device.WindowsMedia;
using Vkm.Kernel;
using Vkm.Library.Interfaces.Service.Player;
using Windows.Media.Control;

namespace Vkm.TestProject
{
    [TestClass]
    public class WindowsMediaPlayerServiceTests
    {
        public TestContext TestContext { get; set; }
        [TestMethod]
        public async Task GetCurrent_MapsMetadataPlaybackAndTimeline()
        {
            var service = new WindowsMediaPlayerService(new FakeWindowsMediaSessionAdapter(
                CreateSnapshot("Track", "Artist", "Album", true, 30, 150, 60, null)));

            using (var result = await service.GetCurrent())
            {
                Assert.IsNotNull(result);
                Assert.AreEqual("Track", result.Title);
                Assert.AreEqual("Artist", result.Artist);
                Assert.AreEqual("Album", result.Album);
                Assert.IsTrue(result.IsPlaying);
                Assert.AreEqual(TimeSpan.FromSeconds(120), result.DurationSpan);
                Assert.IsTrue(result.CurrentPosition >= TimeSpan.FromSeconds(30));
                Assert.IsTrue(result.CurrentPosition < TimeSpan.FromSeconds(31));
            }
        }

        [TestMethod]
        public async Task GetCurrent_ReturnsNullWhenSessionIsUnavailable()
        {
            var service = new WindowsMediaPlayerService(new FakeWindowsMediaSessionAdapter((WindowsMediaSessionSnapshot)null));

            Assert.IsNull(await service.GetCurrent());
        }

        [TestMethod]
        public async Task GetCurrent_ReturnsNullWhenAdapterCannotAccessWindowsSessions()
        {
            var service = new WindowsMediaPlayerService(new FakeWindowsMediaSessionAdapter(
                new InvalidOperationException("Windows media sessions are unavailable.")));

            Assert.IsNull(await service.GetCurrent());
        }

        [TestMethod]
        public async Task GetCurrent_HandlesMissingMetadataArtworkAndUnknownTimeline()
        {
            var service = new WindowsMediaPlayerService(new FakeWindowsMediaSessionAdapter(
                CreateSnapshot(null, null, null, false, 0, 0, 0, null)));

            using (var result = await service.GetCurrent())
            {
                Assert.IsNotNull(result);
                Assert.AreEqual(string.Empty, result.Title);
                Assert.AreEqual(string.Empty, result.Artist);
                Assert.AreEqual(string.Empty, result.Album);
                Assert.IsFalse(result.IsPlaying);
                Assert.IsNull(result.BitmapRepresentation);
                Assert.AreEqual(TimeSpan.Zero, result.DurationSpan);
                Assert.AreEqual(TimeSpan.Zero, result.CurrentPosition);
            }
        }

        [TestMethod]
        public async Task GetCurrent_IgnoresCorruptArtworkAndClampsPositionToDuration()
        {
            var service = new WindowsMediaPlayerService(new FakeWindowsMediaSessionAdapter(
                CreateSnapshot("Track", "Artist", "Album", false, 10, 20, 35, new byte[] { 1, 2, 3 })));

            using (var result = await service.GetCurrent())
            {
                Assert.IsNotNull(result);
                Assert.AreEqual("Track", result.Title);
                Assert.IsNull(result.BitmapRepresentation);
                Assert.AreEqual(TimeSpan.FromSeconds(10), result.DurationSpan);
                Assert.AreEqual(TimeSpan.FromSeconds(10), result.CurrentPosition);
            }
        }

        [TestMethod]
        public async Task GetCurrent_ReturnsIndependentlyOwnedArtworkSnapshots()
        {
            var service = new WindowsMediaPlayerService(new FakeWindowsMediaSessionAdapter(
                CreateSnapshot("Track", "Artist", "Album", true, 0, 60, 10, CreatePngData())));

            var first = await service.GetCurrent();
            var second = await service.GetCurrent();

            Assert.IsNotNull(first?.BitmapRepresentation);
            Assert.IsNotNull(second?.BitmapRepresentation);
            Assert.AreNotSame(first.BitmapRepresentation, second.BitmapRepresentation);

            first.Dispose();
            using (var bitmap = second.BitmapRepresentation.CreateBitmap())
                Assert.AreEqual(2, bitmap.Width);

            second.Dispose();
        }

        [TestMethod]
        public async Task GetCurrent_AdvancesPlayingPositionByPlaybackRateButKeepsPausedPosition()
        {
            var lastUpdatedTime = DateTimeOffset.UtcNow.AddSeconds(-2);
            var adapter = new FakeWindowsMediaSessionAdapter(CreateSnapshot(
                "Track", "Artist", "Album", true, 0, 60, 10, null, lastUpdatedTime, 1.5));
            var service = new WindowsMediaPlayerService(adapter);

            using (var playing = await service.GetCurrent())
            {
                Assert.IsTrue(playing.CurrentPosition >= TimeSpan.FromSeconds(12));
                Assert.IsTrue(playing.CurrentPosition < TimeSpan.FromSeconds(14));
            }

            adapter.Snapshot = CreateSnapshot("Track", "Artist", "Album", false, 0, 60, 10, null, lastUpdatedTime, 1.5);
            using (var paused = await service.GetCurrent())
                Assert.AreEqual(TimeSpan.FromSeconds(10), paused.CurrentPosition);
        }

        [TestMethod]
        public async Task PlayingInfoChanged_PublishesSessionChangesAndLoss()
        {
            var adapter = new FakeWindowsMediaSessionAdapter(CreateSnapshot("First", "Artist", "Album", false, 0, 60, 0, null));
            var service = new WindowsMediaPlayerService(adapter);
            var firstTrack = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondTrack = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var sessionLost = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler<PlayingEventArgs> handler = (sender, args) =>
            {
                if (args.PlayingInfo == null)
                    sessionLost.TrySetResult(true);
                else if (args.PlayingInfo.Title == "First")
                    firstTrack.TrySetResult(args.PlayingInfo.Title);
                else if (args.PlayingInfo.Title == "Second")
                    secondTrack.TrySetResult(args.PlayingInfo.Title);
            };

            service.PlayingInfoChanged += handler;
            Assert.AreEqual("First", await firstTrack.Task.WaitAsync(TimeSpan.FromSeconds(5)));

            adapter.Snapshot = CreateSnapshot("Second", "Artist", "Album", false, 0, 60, 0, null);
            adapter.RaiseChanged();
            Assert.AreEqual("Second", await secondTrack.Task.WaitAsync(TimeSpan.FromSeconds(5)));

            adapter.Snapshot = null;
            adapter.RaiseChanged();
            Assert.IsTrue(await sessionLost.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            service.PlayingInfoChanged -= handler;
        }

        [TestMethod]
        public async Task PlayingInfoChanged_UsesIndependentArtworkForEachCallback()
        {
            var artwork = CreatePngData();
            var adapter = new FakeWindowsMediaSessionAdapter(CreateSnapshot("First", "Artist", "Album", false, 0, 60, 0, artwork));
            var service = new WindowsMediaPlayerService(adapter);
            var firstArtwork = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondArtwork = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var callbackBitmaps = new System.Collections.Concurrent.ConcurrentQueue<Vkm.Api.Basic.BitmapRepresentation>();
            var callbackImageWidths = new System.Collections.Concurrent.ConcurrentQueue<int>();
            EventHandler<PlayingEventArgs> handler = (sender, args) =>
            {
                if (args.PlayingInfo?.BitmapRepresentation == null)
                    return;

                var bitmapRepresentation = args.PlayingInfo.BitmapRepresentation;
                using (var bitmap = bitmapRepresentation.CreateBitmap())
                    callbackImageWidths.Enqueue(bitmap.Width);
                callbackBitmaps.Enqueue(bitmapRepresentation);

                if (callbackBitmaps.Count == 1)
                    firstArtwork.TrySetResult(true);
                else
                    secondArtwork.TrySetResult(true);
            };

            service.PlayingInfoChanged += handler;
            Assert.IsTrue(await firstArtwork.Task.WaitAsync(TimeSpan.FromSeconds(5)));

            adapter.Snapshot = CreateSnapshot("Second", "Artist", "Album", false, 0, 60, 0, artwork);
            adapter.RaiseChanged();
            Assert.IsTrue(await secondArtwork.Task.WaitAsync(TimeSpan.FromSeconds(5)));

            Assert.AreEqual(2, callbackBitmaps.Count);
            Assert.AreNotSame(callbackBitmaps.ToArray()[0], callbackBitmaps.ToArray()[1]);
            CollectionAssert.AreEqual(new[] { 2, 2 }, callbackImageWidths.ToArray());
            service.PlayingInfoChanged -= handler;
        }

        [TestMethod]
        public void PlayingInfoChanged_AttachesAndDetachesAdapterWithSubscriberLifetime()
        {
            var adapter = new FakeWindowsMediaSessionAdapter((WindowsMediaSessionSnapshot)null);
            var service = new WindowsMediaPlayerService(adapter);
            EventHandler<PlayingEventArgs> firstHandler = (sender, args) => { };
            EventHandler<PlayingEventArgs> secondHandler = (sender, args) => { };

            service.PlayingInfoChanged += firstHandler;
            service.PlayingInfoChanged += secondHandler;
            Assert.AreEqual(1, adapter.StartCount);

            service.PlayingInfoChanged -= firstHandler;
            Assert.AreEqual(0, adapter.StopCount);

            service.PlayingInfoChanged -= secondHandler;
            Assert.AreEqual(1, adapter.StopCount);
        }

        [TestMethod]
        public async Task PlayingInfoChanged_DiscardsRefreshFromSupersededSession()
        {
            var firstRequestStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstRequest = new TaskCompletionSource<WindowsMediaSessionSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            var adapter = new FakeWindowsMediaSessionAdapter(CreateSnapshot("New", "Artist", "Album", false, 0, 60, 0, null));
            adapter.GetCurrentAsyncOverride = call =>
            {
                if (call == 1)
                {
                    firstRequestStarted.TrySetResult(true);
                    return firstRequest.Task;
                }

                return Task.FromResult(adapter.Snapshot);
            };

            var service = new WindowsMediaPlayerService(adapter);
            var newTrack = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var publishedTitles = new System.Collections.Concurrent.ConcurrentQueue<string>();
            EventHandler<PlayingEventArgs> handler = (sender, args) =>
            {
                if (args.PlayingInfo == null)
                    return;

                publishedTitles.Enqueue(args.PlayingInfo.Title);
                if (args.PlayingInfo.Title == "New")
                    newTrack.TrySetResult(args.PlayingInfo.Title);
            };

            service.PlayingInfoChanged += handler;
            await firstRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            adapter.RaiseChanged();
            firstRequest.SetResult(CreateSnapshot("Old", "Artist", "Album", false, 0, 60, 0, null));

            Assert.AreEqual("New", await newTrack.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            CollectionAssert.DoesNotContain(publishedTitles.ToArray(), "Old");
            service.PlayingInfoChanged -= handler;
        }

        [TestMethod]
        public async Task PlayingInfoChanged_RefreshesPositionOnlyWhilePlaying()
        {
            var adapter = new FakeWindowsMediaSessionAdapter(CreateSnapshot("Track", "Artist", "Album", true, 0, 60, 10, null));
            var service = new WindowsMediaPlayerService(adapter);
            var playingEvent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pausedEvent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var advancedPosition = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler<PlayingEventArgs> handler = (sender, args) =>
            {
                if (args.PlayingInfo == null)
                    return;

                if (args.PlayingInfo.IsPlaying)
                {
                    playingEvent.TrySetResult(true);
                    if (args.PlayingInfo.CurrentPosition > TimeSpan.FromSeconds(30.5))
                        advancedPosition.TrySetResult(args.PlayingInfo.CurrentPosition);
                }
                else
                {
                    pausedEvent.TrySetResult(true);
                }
            };

            service.PlayingInfoChanged += handler;
            await playingEvent.Task.WaitAsync(TimeSpan.FromSeconds(5));

            adapter.Snapshot = CreateSnapshot("Track", "Artist", "Album", false, 0, 60, 20, null);
            adapter.RaiseChanged();
            await pausedEvent.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var callsAfterPause = adapter.GetCurrentCallCount;
            await Task.Delay(TimeSpan.FromMilliseconds(1200));
            Assert.AreEqual(callsAfterPause, adapter.GetCurrentCallCount);

            playingEvent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            adapter.Snapshot = CreateSnapshot("Track", "Artist", "Album", true, 0, 60, 30, null);
            adapter.RaiseChanged();
            await advancedPosition.Task.WaitAsync(TimeSpan.FromSeconds(5));
            service.PlayingInfoChanged -= handler;
        }

        [TestMethod]
        public void WindowsMediaPlugin_IsDiscoveredFromHostExtensionDirectory()
        {
            var repositoryRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
            var configuration = Directory.GetParent(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)).Name;
            var extensionDirectory = Path.Combine(repositoryRoot, "bin", configuration);

            Assert.IsTrue(File.Exists(Path.Combine(extensionDirectory, "Vkm.Device.WindowsMedia.vkmext.dll")));
            Assert.IsTrue(File.Exists(Path.Combine(extensionDirectory, "Microsoft.Windows.SDK.NET.dll")));

            var modulesService = new ModulesService(extensionDirectory);
            Assert.IsTrue(modulesService.GetModules<IPlayerService>().Any(module => module is WindowsMediaPlayerService));
        }

        [TestMethod]
        public async Task WindowsMediaRuntimeSmokeTest()
        {
            GlobalSystemMediaTransportControlsSessionManager manager;
            try
            {
                manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            }
            catch (Exception exception)
            {
                TestContext.WriteLine($"Windows media session access unavailable: {exception.GetType().Name}");
                using (var current = await new WindowsMediaPlayerService().GetCurrent())
                    TestContext.WriteLine(current == null ? "Service returned no session." : $"Service snapshot: {current.Title}");
                return;
            }

            GlobalSystemMediaTransportControlsSession session;
            try
            {
                session = manager?.GetCurrentSession();
            }
            catch (Exception exception)
            {
                TestContext.WriteLine($"Current session lookup unavailable: {exception.GetType().Name}");
                using (var current = await new WindowsMediaPlayerService().GetCurrent())
                    TestContext.WriteLine(current == null ? "Service returned no session." : $"Service snapshot: {current.Title}");
                return;
            }

            if (session == null)
            {
                TestContext.WriteLine("Windows media session manager is available, but no app currently publishes a session.");
                using (var current = await new WindowsMediaPlayerService().GetCurrent())
                    TestContext.WriteLine(current == null ? "Service returned no session." : $"Service snapshot: {current.Title}");
                return;
            }

            string title;
            try
            {
                title = (await session.TryGetMediaPropertiesAsync())?.Title ?? string.Empty;
            }
            catch (Exception exception)
            {
                title = string.Empty;
                TestContext.WriteLine($"Session metadata unavailable: {exception.GetType().Name}");
            }

            using (var current = await new WindowsMediaPlayerService().GetCurrent())
            {
                TestContext.WriteLine($"Current session: {session.SourceAppUserModelId}; title: {title}");
                if (current != null)
                {
                    Assert.IsNotNull(current.Title);
                    Assert.IsNotNull(current.Artist);
                    Assert.IsNotNull(current.Album);
                    TestContext.WriteLine($"Service snapshot: {current.Title} — {current.Artist}");
                }
                else
                {
                    TestContext.WriteLine("The session changed or could not be queried before the service snapshot was taken.");
                }
            }
        }

        private static WindowsMediaSessionSnapshot CreateSnapshot(
            string title,
            string artist,
            string album,
            bool isPlaying,
            int startSeconds,
            int endSeconds,
            int positionSeconds,
            byte[] thumbnailData,
            DateTimeOffset? lastUpdatedTime = null,
            double? playbackRate = null)
        {
            return new WindowsMediaSessionSnapshot(
                title,
                artist,
                album,
                isPlaying,
                TimeSpan.FromSeconds(startSeconds),
                TimeSpan.FromSeconds(endSeconds),
                TimeSpan.FromSeconds(positionSeconds),
                lastUpdatedTime ?? DateTimeOffset.UtcNow,
                playbackRate ?? (isPlaying ? 1 : 0),
                thumbnailData);
        }

        private static byte[] CreatePngData()
        {
            using (var bitmap = new Bitmap(2, 2))
            using (var stream = new MemoryStream())
            {
                bitmap.Save(stream, ImageFormat.Png);
                return stream.ToArray();
            }
        }

        private sealed class FakeWindowsMediaSessionAdapter : IWindowsMediaSessionAdapter
        {
            private WindowsMediaSessionSnapshot _snapshot;
            private readonly Exception _exception;
            private int _startCount;
            private int _stopCount;
            private int _getCurrentCallCount;

            public event EventHandler Changed;

            public Func<int, Task<WindowsMediaSessionSnapshot>> GetCurrentAsyncOverride { get; set; }
            public int StartCount => _startCount;
            public int StopCount => _stopCount;
            public int GetCurrentCallCount => _getCurrentCallCount;
            public WindowsMediaSessionSnapshot Snapshot
            {
                get => _snapshot;
                set => _snapshot = value;
            }

            public FakeWindowsMediaSessionAdapter(WindowsMediaSessionSnapshot snapshot)
            {
                _snapshot = snapshot;
            }

            public FakeWindowsMediaSessionAdapter(Exception exception)
            {
                _exception = exception;
            }

            public Task<WindowsMediaSessionSnapshot> GetCurrentAsync()
            {
                var call = Interlocked.Increment(ref _getCurrentCallCount);
                if (_exception != null)
                    throw _exception;

                return GetCurrentAsyncOverride == null
                    ? Task.FromResult(_snapshot)
                    : GetCurrentAsyncOverride(call);
            }

            public void Start()
            {
                Interlocked.Increment(ref _startCount);
            }

            public void Stop()
            {
                Interlocked.Increment(ref _stopCount);
            }

            public void RaiseChanged()
            {
                Changed?.Invoke(this, EventArgs.Empty);
            }
        }
    }
}