using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Valve.VR;
using Vortice.Direct3D11;
using Vortice.DXGI;
using RejoinPass.Localization;
using RejoinPass.Models;
using RejoinPass.Services;

namespace RejoinPass.Overlay;

/// <summary>SteamVR dashboard overlay showing the world list. OpenVR is called on a dedicated thread.</summary>
public sealed class OverlayService : IDisposable
{
    private const string OverlayKey = "rejoinpass.dashboard";

    private readonly Thread _thread;
    private volatile bool _stop;
    private volatile bool _dirty = true;

    private ulong _overlay;
    private ulong _thumbnail;
    private OverlayRenderer? _renderer;

    private IReadOnlyList<WorldVisit> _worlds = [];
    private OverlayHit _hover;
    private OverlayHit _pressed;

    /// <summary>Laser position as a fraction of the overlay (bottom left is 0,0). Null when off the overlay.</summary>
    private (float U, float V)? _pointer;

    private float _scroll;

    /// <summary>Laser movement with the trigger held that turns a click into a drag.</summary>
    private const float DragThreshold = 12;

    /// <summary>Start of a press on the list and the scroll at that moment. Null when it cannot become a drag.</summary>
    private (float Y, float Scroll)? _dragFrom;

    private bool _dragging;

    /// <summary>Recent (time, scroll) samples while dragging, for the flick speed.</summary>
    private readonly Queue<(long Ticks, float Scroll)> _dragSamples = new();

    /// <summary>Length of the end of a drag used for the flick speed.</summary>
    private static readonly long FlickWindowTicks = Stopwatch.Frequency / 10;

    /// <summary>Scroll speed after a flick, in drawing units per second.</summary>
    private float _velocity;

    /// <summary>The list is moving by itself (after a flick, or springing back from past an end).</summary>
    private bool _coasting;

    private long _inertiaTicks;

    /// <summary>Stiffness of the spring past an end (rad/s, critically damped).</summary>
    private const float SpringOmega = 15;

    /// <summary>Share of the laser movement past an end that the list follows.</summary>
    private const float RubberBand = 0.55f;

    /// <summary>Flick slow-down time constant, in seconds.</summary>
    private const float InertiaTimeConstant = 0.33f;

    /// <summary>Minimum flick speed to coast.</summary>
    private const float InertiaStartSpeed = 150;

    private const float InertiaStopSpeed = 20;
    private string? _statusTitle;
    private string? _statusMessage;
    private bool _statusIsError;
    private DateTime _statusExpiresAt;
    private int _menuIndex = -1;
    private OverlayHit _flash;
    private (string Location, Views.InviteState State)? _inviteRow;
    private DateTime _flashUntil;
    private int _mouseHeight;
    private bool _useTexture = true;
    private ID3D11Device? _d3dDevice;
    private ID3D11DeviceContext? _d3dContext;
    private readonly ID3D11Texture2D?[] _sharedTextures = new ID3D11Texture2D?[2];
    private int _sharedIndex;
    private ID3D11Query? _gpuDone;
    private DateTime? _resendAt;
    private DateTime _countsRefreshedAt;

    /// <summary>Work posted to the overlay thread.</summary>
    private readonly ConcurrentQueue<Action> _posted = new();

    public OverlayService()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "SteamVR Overlay" };
        AppCore.DisplayChanged += () => _dirty = true;
        AppCore.UserCountsChanged += () => _dirty = true;
        Localizer.Instance.PropertyChanged += (_, _) => _dirty = true;
    }

    public void Start() => _thread.Start();

    private void Run()
    {
        EVRInitError? lastError = null;
        while (!_stop)
        {
            if (!IsSteamVRRunning())
            {
                lastError = null;
                SleepUnlessStopped(3000);
                continue;
            }

            var error = EVRInitError.None;
            try
            {
                OpenVR.Init(ref error, EVRApplicationType.VRApplication_Overlay);
            }
            catch (Exception ex)
            {
                // openvr_api.dll missing, etc.
                Log.Write($"[Overlay] Could not initialize OpenVR: {ex.Message}");
                SleepUnlessStopped(30000);
                continue;
            }

            if (error != EVRInitError.None)
            {
                // Log a repeated failure once and retry less often
                var repeated = error == lastError;
                if (!repeated) Log.Write($"[Overlay] OpenVR initialization failed: {error}");
                lastError = error;
                SleepUnlessStopped(repeated ? 30000 : 5000);
                continue;
            }

            lastError = null;
            var servers = new HashSet<int>();
            var quitRequested = false;
            try
            {
                servers = Processes.Ids("vrserver");
                if (SetUp()) quitRequested = Loop();
            }
            catch (Exception ex)
            {
                Log.Write($"[Overlay] Overlay error: {ex}");
            }
            finally
            {
                ReleaseTextures();
                _renderer?.Dispose();
                _renderer = null;
                _overlay = 0;
                _thumbnail = 0;
                OpenVR.Shutdown();
            }

            if (quitRequested)
            {
                // Wait up to a minute for the SteamVR that asked to quit to exit
                var giveUpAt = DateTime.UtcNow.AddMinutes(1);
                while (!_stop && DateTime.UtcNow < giveUpAt && Processes.Ids("vrserver").Overlaps(servers)) SleepUnlessStopped(1000);
            }
            else
            {
                SleepUnlessStopped(5000);
            }
        }
    }

    private bool SetUp()
    {
        var overlay = OpenVR.Overlay;
        if (overlay == null) return false;

        var result = overlay.CreateDashboardOverlay(OverlayKey, AppPaths.DisplayName, ref _overlay, ref _thumbnail);
        if (result != EVROverlayError.None)
        {
            Log.Write($"[Overlay] Could not create the dashboard overlay: {result}");
            return false;
        }

        overlay.SetOverlayFromFile(_thumbnail, AppPaths.AppIconPng);
        overlay.SetOverlayWidthInMeters(_overlay, 2.4f);
        overlay.SetOverlayInputMethod(_overlay, VROverlayInputMethod.Mouse);
        overlay.SetOverlayFlag(_overlay, VROverlayFlags.SendVRSmoothScrollEvents, true);

        _mouseHeight = 0;
        _useTexture = true;
        _posted.Clear();
        _renderer = new OverlayRenderer();
        _dirty = true;
        Render();
        Log.Write("[Overlay] Added the overlay to the SteamVR dashboard");
        return true;
    }

    /// <returns>True when SteamVR asked the app to quit.</returns>
    private bool Loop()
    {
        var overlay = OpenVR.Overlay;
        var system = OpenVR.System;
        var ev = new VREvent_t();
        var size = (uint)Marshal.SizeOf<VREvent_t>();
        var serverCheckedAt = DateTime.UtcNow;

        while (!_stop)
        {
            // Check that SteamVR is still running
            if (DateTime.UtcNow - serverCheckedAt > TimeSpan.FromSeconds(3))
            {
                serverCheckedAt = DateTime.UtcNow;
                if (!IsSteamVRRunning())
                {
                    Log.Write("[Overlay] SteamVR is gone without saying so; waiting for it to start again");
                    return false;
                }
            }

            while (system.PollNextEvent(ref ev, size))
            {
                if (ev.eventType == (uint)EVREventType.VREvent_Quit)
                {
                    system.AcknowledgeQuit_Exiting();
                    return true;
                }
            }

            while (overlay.PollNextOverlayEvent(_overlay, ref ev, size))
            {
                HandleOverlayEvent(ev);
            }

            while (_posted.TryDequeue(out var action)) action();

            if (_statusTitle != null && DateTime.UtcNow > _statusExpiresAt)
            {
                _statusTitle = null;
                _inviteRow = null;
                _dirty = true;
            }

            if (_flash != default && DateTime.UtcNow > _flashUntil)
            {
                _flash = default;
                _dirty = true;
            }

            var visible = overlay.IsOverlayVisible(_overlay);
            if (visible) StepInertia();
            if (visible && DateTime.UtcNow - _countsRefreshedAt > InstanceStatusService.DefaultMaxAge)
            {
                // Refresh the user counts once a minute while visible
                _countsRefreshedAt = DateTime.UtcNow;
                AppCore.Instances.Refresh(AppCore.GetDisplayWorlds());
            }

            if (_dirty && visible)
            {
                Render();
            }
            else if (visible && _resendAt is { } resendAt && DateTime.UtcNow >= resendAt)
            {
                // Send the last frame once more after the laser settles
                Render();
                _resendAt = null;
            }

            Thread.Sleep(visible ? 11 : 100);
        }

        return false;
    }

    private void HandleOverlayEvent(VREvent_t ev)
    {
        switch ((EVREventType)ev.eventType)
        {
            case EVREventType.VREvent_OverlayShown:
                _useTexture = true;
                _scroll = 0;
                StopInertia();
                _menuIndex = -1;
                _hover = default;
                _pressed = default;
                _pointer = null;
                EndDrag();
                _countsRefreshedAt = DateTime.UtcNow;
                AppCore.Instances.Refresh(AppCore.GetDisplayWorlds(), TimeSpan.FromSeconds(30));
                _dirty = true;
                break;

            // Clear hover and press when the laser leaves the overlay
            case EVREventType.VREvent_FocusLeave:
                // Continue a flick that left the overlay
                if (_dragging) StartInertia();
                _pointer = null;
                EndDrag();
                if (_hover != default || _pressed != default)
                {
                    _hover = default;
                    _pressed = default;
                    _dirty = true;
                }

                break;

            case EVREventType.VREvent_OverlayHidden:
                StopInertia();
                _menuIndex = -1;
                _hover = default;
                _pointer = null;
                EndDrag();
                _dirty = true;
                break;

            case EVREventType.VREvent_MouseMove:
            {
                var hit = HitTest(ev.data.mouse);
                if (Drag()) hit = default;
                if (hit != _hover)
                {
                    _hover = hit;
                    _dirty = true;
                }

                break;
            }

            case EVREventType.VREvent_MouseButtonDown:
                StopInertia();
                _pressed = HitTest(ev.data.mouse);
                _dragging = false;
                _dragFrom = PointerY is { } y && CanDragFrom(y) ? (y, _scroll) : null;
                _dirty = true;
                break;

            case EVREventType.VREvent_MouseButtonUp:
            {
                var hit = HitTest(ev.data.mouse);
                var pressed = _pressed;
                var dragged = _dragging;
                _pressed = default;
                if (dragged) StartInertia();
                EndDrag();
                _dirty = true;
                if (!dragged && hit == pressed) Execute(hit);
                break;
            }

            case EVREventType.VREvent_ScrollSmooth:
            case EVREventType.VREvent_ScrollDiscrete:
            {
                StopInertia();
                var factor = ev.eventType == (uint)EVREventType.VREvent_ScrollDiscrete ? 108f : 60f;
                var max = _renderer?.MaxScroll ?? 0;
                var next = Math.Clamp(_scroll - ev.data.scroll.ydelta * factor, 0, max);
                if (Math.Abs(next - _scroll) > 0.1f)
                {
                    _scroll = next;
                    _dirty = true;
                }

                break;
            }
        }
    }

    /// <summary>The laser's height on the overlay, in the drawing's units from the top.</summary>
    private float? PointerY => _renderer != null && _pointer is { } pointer ? (1 - pointer.V) * _renderer.Height : null;

    /// <summary>Whether a press at <paramref name="y"/> can drag the list.</summary>
    private bool CanDragFrom(float y) =>
        _renderer is { MaxScroll: > 0 } renderer && _menuIndex < 0 && y >= renderer.ListTop && y <= renderer.ListBottom;

    /// <summary>Scrolls the list with the laser once it has moved past <see cref="DragThreshold"/>.</summary>
    /// <returns>True while dragging.</returns>
    private bool Drag()
    {
        if (_dragFrom is not { } from || PointerY is not { } y || _renderer == null) return false;

        if (!_dragging)
        {
            if (Math.Abs(y - from.Y) < DragThreshold) return false;

            // Start from the current position
            StopInertia();
            _dragging = true;
            _pressed = default;
            _dragFrom = from = (y, Unstretch(_scroll, _renderer.MaxScroll));
            _dirty = true;
            _dragSamples.Clear();
        }

        // Rubber band past an end
        var next = Stretch(from.Scroll + (from.Y - y), _renderer.MaxScroll);
        if (Math.Abs(next - _scroll) > 0.1f)
        {
            _scroll = next;
            _dirty = true;
        }

        AddDragSample();
        return true;
    }

    private void AddDragSample()
    {
        var now = Stopwatch.GetTimestamp();
        _dragSamples.Enqueue((now, _scroll));
        while (_dragSamples.Count > 1 && now - _dragSamples.Peek().Ticks > FlickWindowTicks) _dragSamples.Dequeue();
    }

    private void EndDrag()
    {
        _dragFrom = null;
        _dragging = false;
        _dragSamples.Clear();
    }

    /// <summary>Keeps the list moving at the speed at the end of the drag (a flick).</summary>
    private void StartInertia()
    {
        // The release counts as a sample
        AddDragSample();
        var (firstTicks, firstScroll) = _dragSamples.Peek();
        var seconds = (float)(Stopwatch.GetTimestamp() - firstTicks) / Stopwatch.Frequency;
        if (seconds < 0.01f) return;

        var velocity = seconds < 0.01f ? 0 : (_scroll - firstScroll) / seconds;

        // Past an end: spring back. Otherwise coast only on a real flick
        if (!IsPastEnd(_scroll) && Math.Abs(velocity) < InertiaStartSpeed) return;

        StartCoasting(velocity);
    }

    private void StartCoasting(float velocity)
    {
        _velocity = velocity;
        _coasting = true;
        _inertiaTicks = Stopwatch.GetTimestamp();
    }

    private void StopInertia()
    {
        _velocity = 0;
        _coasting = false;
    }

    private bool IsPastEnd(float scroll) => _renderer != null && (scroll < 0 || scroll > _renderer.MaxScroll);

    /// <summary>Moves a coasting list: friction inside the list, a spring past an end.</summary>
    private void StepInertia()
    {
        if (!_coasting || _dragging || _renderer == null) return;

        var now = Stopwatch.GetTimestamp();
        var dt = Math.Min((float)(now - _inertiaTicks) / Stopwatch.Frequency, 0.05f);
        _inertiaTicks = now;

        var max = _renderer.MaxScroll;
        var position = _scroll;
        var velocity = _velocity;
        var done = false;

        // Fixed small steps
        const float step = 1 / 240f;
        for (var left = dt; left > 0 && !done; left -= step)
        {
            var h = Math.Min(step, left);
            var edge = Math.Clamp(position, 0, max);
            var past = position - edge;
            if (past != 0)
            {
                velocity += (-SpringOmega * SpringOmega * past - 2 * SpringOmega * velocity) * h;
                position += velocity * h;

                // Back at the end: stop on it, unless moving fast enough to coast on
                var nowPast = position - Math.Clamp(position, 0, max);
                var crossed = Math.Sign(nowPast) != Math.Sign(past);
                if (crossed && Math.Abs(velocity) >= InertiaStartSpeed) continue;
                if (crossed || (Math.Abs(nowPast) < 0.5f && Math.Abs(velocity) < InertiaStopSpeed))
                {
                    position = edge;
                    done = true;
                }
            }
            else
            {
                velocity *= MathF.Exp(-h / InertiaTimeConstant);
                position += velocity * h;
                if (Math.Abs(velocity) < InertiaStopSpeed && position >= 0 && position <= max) done = true;
            }
        }

        position = Math.Clamp(position, -OverlayRenderer.MaxOverscroll, max + OverlayRenderer.MaxOverscroll);
        if (done) StopInertia();
        else _velocity = velocity;

        if (Math.Abs(position - _scroll) > 0.01f)
        {
            _scroll = position;
            _dirty = true;
        }
    }

    /// <summary>Rubber-band position for a drag past an end.</summary>
    private static float Stretch(float raw, float max) =>
        raw < 0 ? -Squash(-raw) : raw > max ? max + Squash(raw - max) : raw;

    /// <summary>Reverse of <see cref="Stretch"/>.</summary>
    private static float Unstretch(float scroll, float max) =>
        scroll < 0 ? -Unsquash(-scroll) : scroll > max ? max + Unsquash(scroll - max) : scroll;

    private static float Squash(float distance)
    {
        const float limit = OverlayRenderer.MaxOverscroll;
        return limit * (1 - 1 / (RubberBand * distance / limit + 1));
    }

    private static float Unsquash(float shown)
    {
        const float limit = OverlayRenderer.MaxOverscroll;
        shown = Math.Min(shown, limit - 1);
        return limit * shown / (RubberBand * (limit - shown));
    }

    private OverlayHit HitTest(VREvent_Mouse_t mouse)
    {
        if (_mouseHeight <= 0) return default;

        // Store the pointer as fractions of the mouse scale
        _pointer = (mouse.x / OverlayRenderer.PixelWidth, mouse.y / _mouseHeight);
        return HitTestPointer();
    }

    private OverlayHit HitTestPointer()
    {
        if (_renderer == null || _pointer is not { } pointer) return default;

        // OpenVR mouse coordinates start at the bottom left
        return _renderer.HitTest(pointer.U * OverlayRenderer.Width, (1 - pointer.V) * _renderer.Height);
    }

    private void Execute(OverlayHit hit)
    {
        var world = hit.Index >= 0 && hit.Index < _worlds.Count ? _worlds[hit.Index] : null;
        if (hit.Kind != OverlayHitKind.More) _menuIndex = -1;

        switch (hit.Kind)
        {
            case OverlayHitKind.World when world != null:
                _ = InviteAsync(world);
                break;
            case OverlayHitKind.More when world != null:
                _menuIndex = _menuIndex == hit.Index ? -1 : hit.Index;
                _hover = default;
                break;
            case OverlayHitKind.MenuOpenPage when world != null:
                Views.WorldActions.OpenInstancePage(world);
                ShowOpened(hit, L.Get("Overlay_OpenedInstancePage"), world.DisplayName);
                break;
            case OverlayHitKind.MenuExclude when world != null:
                Views.WorldActions.Exclude(world);
                ShowStatus(L.Get("Overlay_Excluded"), world.DisplayName, isError: false);
                break;
            case OverlayHitKind.MenuRemove when world != null:
                Views.WorldActions.Remove(world);
                ShowStatus(L.Get("Overlay_Removed"), world.DisplayName, isError: false);
                break;
            case OverlayHitKind.SignIn:
                AppCore.RequestOpenApp(AppPage.History);
                ShowOpened(hit, L.Get("Overlay_OpenedLogin"), L.Get("Overlay_CheckScreen"));
                break;
            case OverlayHitKind.Settings:
                AppCore.RequestOpenApp(AppPage.Settings);
                ShowOpened(hit, L.Get("Overlay_OpenedSettings"), L.Get("Overlay_CheckScreen"));
                break;
            case OverlayHitKind.OpenWeb:
                Views.WorldActions.OpenVRChatWeb();
                ShowOpened(hit, L.Get("Overlay_OpenedWeb"), L.Get("Overlay_CheckBrowser"));
                break;
        }
    }

    private async Task InviteAsync(WorldVisit visit)
    {
        if (!AppCore.Api.IsSignedIn)
        {
            ShowStatus(L.Get("Common_SignInRequired_Title"), L.Get("Overlay_SignInRequired_Body"), isError: true);
            return;
        }

        // Highlight the pressed row
        _inviteRow = (visit.Location, Views.InviteState.Sending);
        ShowStatus(Views.WorldActions.InviteStatus(Views.InviteState.Sending, visit), isError: false);
        var result = await AppCore.InviteAsync(visit).ConfigureAwait(false);

        // Show the result on the overlay thread
        _posted.Enqueue(() =>
        {
            var state = result.Succeeded ? Views.InviteState.Sent : Views.InviteState.Failed;
            _inviteRow = (visit.Location, state);
            ShowStatus(Views.WorldActions.InviteStatus(state, visit, result.Error), isError: !result.Succeeded);
        });
    }

    /// <summary>Turns the pressed button into a green check and shows a status.</summary>
    private void ShowOpened(OverlayHit button, string title, string message)
    {
        _flash = button;
        _flashUntil = DateTime.UtcNow.AddSeconds(3);
        ShowStatus(title, message, isError: false);
    }

    private void ShowStatus((string Title, string Message) text, bool isError) => ShowStatus(text.Title, text.Message, isError);

    private void ShowStatus(string title, string message, bool isError)
    {
        _statusTitle = title;
        _statusMessage = message;
        _statusIsError = isError;
        _statusExpiresAt = DateTime.UtcNow.AddSeconds(8);
        _dirty = true;
    }

    private void Render()
    {
        if (_renderer == null || _overlay == 0) return;
        _dirty = false;

        _worlds = AppCore.GetDisplayWorlds();
        if (_menuIndex >= _worlds.Count) _menuIndex = -1;

        var counts = new Dictionary<string, string>();
        foreach (var world in _worlds)
        {
            if (AppCore.Instances.Get(world.Location)?.Text is { } text) counts[world.Location] = text;
        }

        var state = new OverlayViewState(_worlds, counts, AppCore.Api.IsSignedIn, _hover, _pressed, _menuIndex, _scroll,
            _statusTitle, _statusMessage, _statusIsError, DateTime.UtcNow < _flashUntil ? _flash : default,
            _inviteRow?.Location, _inviteRow?.State ?? Views.InviteState.None);
        var target = _renderer.Render(state);

        // Spring back if left past an end
        _scroll = Math.Clamp(_scroll, -OverlayRenderer.MaxOverscroll, _renderer.MaxScroll + OverlayRenderer.MaxOverscroll);
        if (!_dragging && !_coasting && IsPastEnd(_scroll))
        {
            StartCoasting(0);
            _dirty = true;
        }

        // Update the hover when the rows move under the laser
        if (_pointer != null && !_dragging)
        {
            var hover = HitTestPointer();
            if (hover != _hover)
            {
                _hover = hover;
                _dirty = true;
            }
        }

        // Update the mouse scale when the height changes
        var overlay = OpenVR.Overlay;
        if (_mouseHeight != _renderer.PixelHeight)
        {
            _mouseHeight = _renderer.PixelHeight;
            var scale = new HmdVector2_t { v0 = OverlayRenderer.PixelWidth, v1 = _mouseHeight };
            overlay.SetOverlayMouseScale(_overlay, ref scale);
        }

        _resendAt = DateTime.UtcNow.AddMilliseconds(150);
        if (_useTexture && SubmitTexture(overlay, target)) return;

        // Fallback: send pixels
        var pixels = OverlayRenderer.ToRgba(target);
        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            overlay.SetOverlayRaw(_overlay, handle.AddrOfPinnedObject(), (uint)OverlayRenderer.PixelWidth, (uint)_renderer.PixelHeight, 4);
        }
        finally
        {
            handle.Free();
        }
    }

    /// <summary>Copies the drawing into a shared D3D11 texture and hands it to SteamVR.</summary>
    private bool SubmitTexture(CVROverlay overlay, Microsoft.Graphics.Canvas.CanvasRenderTarget target)
    {
        try
        {
            if (_d3dDevice == null)
            {
                var devicePointer = GetDxgiInterface(_renderer!.Device, typeof(ID3D11Device).GUID);
                if (devicePointer == IntPtr.Zero) throw new InvalidOperationException("Could not get the ID3D11Device");
                _d3dDevice = new ID3D11Device(devicePointer);
                _d3dContext = _d3dDevice.ImmediateContext;
            }

            var sourcePointer = GetDxgiInterface(target, typeof(ID3D11Texture2D).GUID);
            if (sourcePointer == IntPtr.Zero) throw new InvalidOperationException("Could not get the ID3D11Texture2D");
            using var source = new ID3D11Texture2D(sourcePointer);
            var description = source.Description;

            _sharedIndex = (_sharedIndex + 1) % _sharedTextures.Length;
            var shared = _sharedTextures[_sharedIndex];
            if (shared == null || shared.Description.Width != description.Width || shared.Description.Height != description.Height)
            {
                shared?.Dispose();
                shared = _sharedTextures[_sharedIndex] = _d3dDevice.CreateTexture2D(new Texture2DDescription
                {
                    Width = description.Width,
                    Height = description.Height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = description.Format,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget,
                    CPUAccessFlags = CpuAccessFlags.None,
                    MiscFlags = ResourceOptionFlags.Shared,
                });
            }

            _d3dContext!.CopyResource(shared, source);
            WaitForGpu();

            var data = new Texture_t { handle = shared.NativePointer, eType = ETextureType.DirectX, eColorSpace = EColorSpace.Auto };
            var error = overlay.SetOverlayTexture(_overlay, ref data);
            if (error == EVROverlayError.None) return true;
            throw new InvalidOperationException(error.ToString());
        }
        catch (Exception ex)
        {
            Log.Write($"[Overlay] Could not hand the texture to the overlay; switching to pixel upload: {ex.Message}");
            _useTexture = false;
            ReleaseTextures();
            return false;
        }
    }

    /// <summary>Waits until the GPU has finished drawing and copying.</summary>
    private unsafe void WaitForGpu()
    {
        _gpuDone ??= _d3dDevice!.CreateQuery(new QueryDescription(QueryType.Event, QueryFlags.None));
        _d3dContext!.End(_gpuDone);
        _d3dContext.Flush();

        // Give up after 100 ms
        var giveUpAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 10;
        int done = 0;
        while (Stopwatch.GetTimestamp() < giveUpAt)
        {
            var result = _d3dContext.GetData(_gpuDone, (IntPtr)(&done), sizeof(int), AsyncGetDataFlags.None);
            if (result.Failure || (result.Code == 0 && done != 0)) return;
            Thread.Yield();
        }
    }

    private void ReleaseTextures()
    {
        for (var i = 0; i < _sharedTextures.Length; i++)
        {
            _sharedTextures[i]?.Dispose();
            _sharedTextures[i] = null;
        }

        _gpuDone?.Dispose();
        _gpuDone = null;
        _d3dContext?.Dispose();
        _d3dContext = null;
        _d3dDevice?.Dispose();
        _d3dDevice = null;
    }

    /// <summary>Gets a D3D11 interface from a Win2D object (IDirect3DDxgiInterfaceAccess::GetInterface).</summary>
    private static unsafe IntPtr GetDxgiInterface(object winrtObject, Guid interfaceId)
    {
        var unknown = ((WinRT.IWinRTObject)winrtObject).NativeObject.ThisPtr;
        var accessId = new Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
        if (Marshal.QueryInterface(unknown, in accessId, out var access) != 0) return IntPtr.Zero;

        try
        {
            IntPtr result;
            var getInterface = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)(*(IntPtr**)access)[3];
            return getInterface(access, &interfaceId, &result) == 0 ? result : IntPtr.Zero;
        }
        finally
        {
            Marshal.Release(access);
        }
    }

    private static bool IsSteamVRRunning() => Processes.IsRunning("vrserver");

    private void SleepUnlessStopped(int milliseconds)
    {
        var until = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (!_stop && DateTime.UtcNow < until) Thread.Sleep(100);
    }

    public void Dispose()
    {
        _stop = true;
        if (_thread.IsAlive) _thread.Join(3000);
    }
}
