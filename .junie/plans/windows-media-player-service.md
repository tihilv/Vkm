---
sessionId: session-261205-005515-kz2n
---

# Requirements

### Outcome
Add an independent `IPlayerService` for compatible Windows media-session players, including Amazon Music when its installed version publishes a session. Report Windows’ current session: title, artist, album, artwork, play/pause state, duration and position.

- Update existing media views when the current session, metadata, playback state or position changes; clear the display when the session disappears.
- Return an unavailable state safely when Windows media sessions are unsupported, inaccessible or absent. Missing metadata and artwork must not prevent other information from displaying.
- Keep existing AMIP and Google player services and keyboard media controls unchanged. Do not add an Amazon-specific API, playback commands, authentication or shared player arbitration.
- Windows 10 version 1809 or later and an app exposing a system media session are required; Amazon Music compatibility must be verified against the installed version. Existing services are enabled by default and can overwrite one another’s updates; users may disable overlapping services through `GlobalOptions.DiabledServices`.

# Technical Design

### Existing integration
`GlobalContext.GetServices<T>()` discovers and initializes services through `ModulesService`, which loads parameterless modules from `*.vkmext.dll`. `IPlayerService` exposes `GetCurrent()` and `PlayingInfoChanged`; `MediaElement` and `MediaLayout` subscribe directly to every service. `PlayingInfo` owns a disposable `BitmapRepresentation`.

### Approach
Use a separate, Windows-version-targeted plugin containing a public, parameterless `WindowsMediaPlayerService : IPlayerService`. Implement an internal, injectable Windows session adapter around `GlobalSystemMediaTransportControlsSessionManager`: select `GetCurrentSession()`, listen for manager/session changes, and convert session metadata, playback status and timeline into a service-owned immutable snapshot. Guard API access for older Windows and handle access failures without disrupting other services. The Windows API requires `globalMediaControl` where applicable; verify access in the existing unpackaged host.

Publish a fresh disposable `PlayingInfo` for each `GetCurrent()` call. For events, provide a separate snapshot valid for the duration of synchronous notification, then dispose it; never expose or reuse a disposed cached bitmap. Convert the thumbnail stream to `BitmapRepresentation`, tolerate missing/invalid images, and avoid re-decoding unchanged artwork. Serialize asynchronous refreshes and discard results from superseded sessions so late metadata cannot overwrite a newer track. Unsubscribe from old sessions when switching; attach manager/session listeners and a bounded position refresh only while there are event subscribers, and tear them down after the last unsubscribe. Compute elapsed position from the latest timeline timestamp and playback rate when playing, clamp it to a valid known duration, and avoid progress ticks when paused or no session exists.

Handle `null` event data and zero/unknown duration in `MediaLayout`: clear stale artwork/text, reset the play button, and omit the progress bar when duration is unknown. Ensure initial empty state also clears the layout. No arbitration or changes to the existing keyboard controls are introduced.

### Contracts
- `Task<PlayingInfo> GetCurrent()` returns a caller-owned snapshot, or `null` when no session is available.
- `PlayingInfoChanged` sends an event-scoped snapshot, or `null` on session loss; consumers must not retain its bitmap after the callback.
- Map non-playing Windows states to `IsPlaying = false`; map unavailable strings/artwork to empty or null values and unknown duration/position to zero. Report position relative to the timeline start and duration as end minus start when valid.

### File structure
- Add `Vkm.Device.WindowsMedia/Vkm.Device.WindowsMedia.csproj` and `Vkm.Device.WindowsMedia/WindowsMediaPlayerService.cs` plus internal adapter/snapshot files; target `net8.0-windows10.0.17763.0`, reference `Vkm.Library.Interfaces.Core`, output `Vkm.Device.WindowsMedia.vkmext.dll` and required WinRT dependencies to the shared Debug/Release directories.
- Update `Vkm.sln` and the `Vkm.Manager` solution build dependencies so the extension is built with the host without introducing a higher-TFM project reference into unversioned projects.
- Update `Vkm.Library.Core/Media/MediaLayout.cs` for safe empty and unknown-duration rendering.
- Add MSTest coverage under `Vkm.TestProject`; update its project to reference the plugin and use a compatible Windows-versioned target.

```mermaid
graph LR
W[Windows media sessions] --> A[Windows session adapter]
A --> S[Windows player service]
S --> E[MediaElement]
S --> L[MediaLayout]
O[Existing player services] --> E
O --> L
```

### Risks
Plugin dependency resolution and WinRT activation in the unpackaged host must be verified, not assumed. Disable overlapping services if their independent events compete; the scope deliberately does not choose a winner.

# Testing

### Automated validation
- Add MSTest tests using a fake session adapter: initial snapshot, metadata/playback changes, position updates and pause, session switches/loss, and stale asynchronous completion.
- Check unavailable API, missing or corrupt artwork, unknown/zero duration, clamped timelines, and subscriber attach/detach. Verify returned and event bitmaps have independent lifetimes and are disposed safely.
- Exercise `MediaLayout` empty-state and zero-duration rendering, and confirm the existing player interface and keyboard controls still work.
- Build the solution and run `dotnet test` for `Vkm.TestProject`; verify the plugin and WinRT dependencies land in the host output and are discoverable by `ModulesService`.

### Runtime smoke test
On a supported Windows desktop session, verify initial display, track changes, pause/resume, position, artwork, session removal, and service discovery with an available compatible player. Test Amazon Music if installed and exposing a session; explicitly report if it or an interactive desktop is unavailable.

# Delivery Steps

### ✓ Step 1: Create the Windows session plugin and snapshot mapping
The solution builds a discoverable Windows media plugin that can query the current session.

- Add the version-targeted `Vkm.Device.WindowsMedia` extension, solution entry, host build dependency, and compatible test-project reference.
- Implement the parameterless `WindowsMediaPlayerService` and injectable Windows session adapter.
- Map current metadata, playback state, timeline and thumbnail into independently owned `PlayingInfo` snapshots; handle unsupported Windows and missing data.
- Add MSTest coverage for mapping, unavailable sessions, artwork handling and snapshot ownership.

### ✓ Step 2: Publish session changes and position updates
The new service updates subscribers as Windows changes the active session or playback.

- Attach manager and current-session change handlers when subscribed; switch subscriptions safely and release them when unused.
- Serialize refreshes, reject stale asynchronous results and publish a null snapshot on session loss.
- Refresh advancing position only while playing, with safe clamping and event-scoped bitmap lifetime.
- Test session changes, pause/resume, stale results, notification lifetimes and subscription teardown.

### ✓ Step 3: Handle empty media display and validate host integration
Existing media views safely render the Windows player’s empty and unknown-duration states.

- Update `MediaLayout` to clear stale content and reset controls on null, and skip progress drawing for invalid duration.
- Add focused regression tests for empty and zero-duration playback while preserving independent player-service behavior.
- Build and run tests, verify extension discovery and dependencies in host output, and smoke-test a compatible player when an interactive Windows session is available.