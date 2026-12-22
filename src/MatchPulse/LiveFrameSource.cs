using System.Buffers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using OpenCvSharp;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Box = Vortice.Mathematics.Box;
using Rect = OpenCvSharp.Rect;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace MatchPulse;

/// <summary>
/// Frame Source that captures one monitor with DXGI Desktop Duplication. Only the Cue regions are copied
/// from the GPU; the rest of each full-size frame stays black, so the Match Detector sees the same frames
/// as from the replay. The caller disposes each frame's image.
/// </summary>
public static class LiveFrameSource
{
    // Every Cue declared in Cue.cs, so a new Cue is captured without changes here.
    static readonly Cue[] Cues = typeof(Cue).GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(f => f.GetValue(null)).OfType<Cue>().ToArray();

    /// <param name="extraRegions">Screen areas (relative) captured in addition to the Cue regions, for diagnostic mode.</param>
    /// <summary>How long the game may be in front without a new, changed, not all-black picture before <see cref="TimeoutException"/>.</summary>
    public static readonly TimeSpan NoPictureAfter = TimeSpan.FromSeconds(10);

    /// <param name="fullFrame">Asked before each check: true captures the whole screen once (a kill picture).</param>
    /// <param name="gameInFront">Asked each check. While true, Windows must deliver a new picture that is not all black and differs from
    /// the last within <see cref="NoPictureAfter"/>, or <see cref="TimeoutException"/> is thrown (the game renders all the time, so the
    /// capture is blind, e.g. in exclusive fullscreen, or sees only the desktop behind the game). While false, a still desktop is normal.</param>
    /// <param name="window">Not 0: capture this window with Windows.Graphics.Capture instead of the monitor with Desktop Duplication.</param>
    /// <param name="onPicture">Called with every image that is a game picture: new, not all black and changed since the last one, as
    /// <see cref="NoPictureAfter"/> measures them. A caller may use it to see that the picture is there again.</param>
    public static IEnumerable<Frame> Read(IntPtr monitor, double checksPerSecond, CancellationToken stop, IReadOnlyList<Rect2d>? extraRegions = null, Func<bool>? fullFrame = null,
        Func<bool>? gameInFront = null, IntPtr window = 0, Action? onPicture = null)
    {
        if (checksPerSecond is < 5 or > 10)
            throw new ArgumentOutOfRangeException(nameof(checksPerSecond), checksPerSecond, "Must be between 5 and 10.");
        var interval = TimeSpan.FromSeconds(1 / checksPerSecond);

        return ReadFrames(() => Capture.Open(monitor, window, extraRegions ?? []), interval, stop, fullFrame, gameInFront, onPicture);
    }

    internal static IEnumerable<Frame> ReadFrames(Func<ICapture> openCapture, TimeSpan interval, CancellationToken stop,
        Func<bool>? fullFrame = null, Func<bool>? gameInFront = null, Action? onPicture = null, Func<DateTimeOffset>? clock = null)
    {
        var nowOf = clock ?? (() => DateTimeOffset.Now);
        while (!stop.IsCancellationRequested)
        {
            using var capture = openCapture();
            var lastPicture = nowOf();
            Mat? screen = null; // the last full frame while the picture is missing, for the diagnosis
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    var now = nowOf();
                    var next = now + interval;
                    var missing = now - lastPicture > NoPictureAfter / 2;
                    var image = capture.Next(fullFrame?.Invoke() == true || missing, out var full, out var picture);
                    if (image is null) break; // access lost, e.g. a display mode change: open again
                    if (picture) onPicture?.Invoke();
                    now = nowOf();
                    if (picture || gameInFront?.Invoke() != true)
                    {
                        lastPicture = now;
                        capture.Counts = default;
                    }
                    else if (now - lastPicture > NoPictureAfter)
                    {
                        image.Dispose();
                        var seen = screen;
                        screen = null; // the exception owns it now
                        throw new NoPictureException(capture.Pictures == 0 ? "Windows delivers no picture" : "Windows delivers no new, only unchanged or only black pictures",
                            $"{capture.Counts}, {capture.Mode}", seen);
                    }
                    if (full && missing)
                    {
                        screen?.Dispose();
                        screen = image.Clone();
                    }
                    yield return new Frame(now, image) { Full = full };
                    var wait = next - nowOf();
                    if (wait > TimeSpan.Zero) stop.WaitHandle.WaitOne(wait);
                }
            }
            finally
            {
                screen?.Dispose();
            }
        }
    }

    /// <summary>What the capture got in the last seconds without a picture: new desktop images, mouse pointer updates only,
    /// all-black or unchanged images, and checks where Windows delivered nothing at all.</summary>
    public record struct Counts(int Images, int PointerOnly, int Black, int Unchanged, int Nothing)
    {
        public override readonly string ToString() =>
            $"{Images} new image(s), {PointerOnly} pointer-only, {Black} all black, {Unchanged} unchanged, {Nothing} check(s) with nothing";
    }

    /// <summary>The picture is missing. <see cref="Details"/>: <see cref="Counts"/> and the capture mode.
    /// <see cref="Screen"/>: the whole screen as the capture last saw it (null when no image arrived); the catcher disposes it.</summary>
    public sealed class NoPictureException(string message, string details, Mat? screen) : TimeoutException(message)
    {
        public string Details => details;
        public Mat? Screen => screen;
    }

    internal interface ICapture : IDisposable
    {
        long Pictures { get; }
        Counts Counts { get; set; }
        string Mode { get; }
        Mat? Next(bool wantFull, out bool full, out bool picture);
    }

    internal sealed class PictureTracker
    {
        byte[]? _lastFingerprint;

        public bool Observe(Mat image, IReadOnlyList<Rect> regions, ref Counts counts)
        {
            double sum = 0;
            foreach (var r in regions)
            {
                using var region = image[r];
                var s = Cv2.Sum(region);
                sum += s.Val0 + s.Val1 + s.Val2;
            }
            if (sum == 0)
            {
                counts.Black++;
                return false;
            }

            Span<byte> fingerprint = stackalloc byte[SHA256.HashSizeInBytes];
            var buffer = ArrayPool<byte>.Shared.Rent(65536);
            try
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                foreach (var r in regions)
                {
                    using var region = image[r];
                    PictureWatch.AppendFingerprint(hash, region, buffer);
                }
                hash.TryGetHashAndReset(fingerprint, out _);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            if (_lastFingerprint is null)
            {
                _lastFingerprint = new byte[SHA256.HashSizeInBytes];
                fingerprint.CopyTo(_lastFingerprint);
                return false;
            }
            if (fingerprint.SequenceEqual(_lastFingerprint))
            {
                counts.Unchanged++;
                return false;
            }
            fingerprint.CopyTo(_lastFingerprint);
            return true;
        }
    }

    // The Cue regions, the probes and the staging copy; the subclass delivers the images.
    abstract class Capture : ICapture
    {
        protected readonly ID3D11Device Device;
        protected readonly ID3D11DeviceContext Context;
        readonly ID3D11Texture2D _staging;
        readonly int _width, _height;
        readonly Rect[] _regions;
        readonly PictureTracker _tracker = new();

        protected Capture(ID3D11Device device, ID3D11DeviceContext context, int width, int height, IReadOnlyList<Rect2d> extraRegions)
        {
            Device = device;
            Context = context;
            (_width, _height) = (width, height);
            // Probes: a 4x4 grid of small boxes across the screen, so a menu or end screen with a still HUD but a moving picture counts as changed.
            var probes = from y in Enumerable.Range(0, 4) from x in Enumerable.Range(0, 4)
                         select new Rect((2 * x + 1) * _width / 8 - 16, (2 * y + 1) * _height / 8 - 16, 32, 32);
            _regions = [.. Cues.Select(c => c.Region(new Size(_width, _height))), .. extraRegions.Select(r => Cue.Pixels(r, new Size(_width, _height))), .. probes];
            _staging = device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging, CPUAccessFlags = CpuAccessFlags.Read,
            });
        }

        public static Capture Open(IntPtr monitor, IntPtr window, IReadOnlyList<Rect2d> extraRegions) =>
            window != 0 ? WindowCapture.Open(window, extraRegions) : DesktopCapture.Open(monitor, extraRegions);

        /// <summary>New images received so far.</summary>
        public long Pictures { get; private set; }

        /// <summary>Since the last picture; the reader resets it.</summary>
        public Counts Counts;

        Counts ICapture.Counts { get => Counts; set => Counts = value; }

        public abstract string Mode { get; }

        protected enum Got { Lost, Nothing, PointerOnly, Image }

        /// <summary>Waits briefly for the next image and hands it to <see cref="CopyIn"/>.</summary>
        protected abstract Got Acquire(bool wantFull);

        // The Cue regions into the staging texture, or the whole image. Without a new image the staging texture keeps the last regions.
        protected void CopyIn(ID3D11Texture2D texture, bool full)
        {
            if (full) Context.CopyResource(_staging, texture);
            else
                foreach (var r in _regions)
                    Context.CopySubresourceRegion(_staging, 0, (uint)r.X, (uint)r.Y, 0, texture, 0, new Box(r.X, r.Y, 0, r.Right, r.Bottom, 1));
        }

        /// <summary>The current screen with only the Cue regions filled, or null when access was lost.
        /// With <paramref name="wantFull"/>, the whole screen when an image arrived (<paramref name="full"/>).
        /// <paramref name="picture"/>: a new image arrived, it is not all black and it differs from the last one.</summary>
        public Mat? Next(bool wantFull, out bool full, out bool picture)
        {
            full = picture = false;
            switch (Acquire(wantFull))
            {
                case Got.Lost: return null;
                case Got.Nothing: Counts.Nothing++; break;
                case Got.PointerOnly: full = wantFull; Counts.PointerOnly++; break;
                case Got.Image: full = wantFull; Pictures++; Counts.Images++; picture = true; break;
            }

            var image = new Mat(_height, _width, MatType.CV_8UC3, Scalar.Black);
            var mapped = Context.Map(_staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                using var bgra = Mat.FromPixelData(_height, _width, MatType.CV_8UC4, mapped.DataPointer, (long)mapped.RowPitch);
                if (full) Cv2.CvtColor(bgra, image, ColorConversionCodes.BGRA2BGR);
                else
                    foreach (var r in _regions)
                        using (var target = image[r])
                            Cv2.CvtColor(bgra[r], target, ColorConversionCodes.BGRA2BGR);
            }
            finally
            {
                Context.Unmap(_staging, 0);
            }
            if (picture)
            {
                // Protected or blind captures arrive all black. A game that bypasses the desktop leaves the still desktop behind it:
                // new frames keep arriving (a clock, a pointer), but the Cue regions and probes never change.
                // Over the regions only: a full frame (kill or live picture) is no change by itself.
                picture = _tracker.Observe(image, _regions, ref Counts);
            }
            return image;
        }

        public virtual void Dispose()
        {
            _staging.Dispose();
            Context.Dispose();
            Device.Dispose();
        }
    }

    // DXGI Desktop Duplication of one monitor: the composed desktop, as the player sees it.
    sealed class DesktopCapture : Capture
    {
        readonly IDXGIOutputDuplication _duplication;

        DesktopCapture(ID3D11Device device, ID3D11DeviceContext context, IDXGIOutputDuplication duplication, IReadOnlyList<Rect2d> extraRegions)
            : base(device, context, (int)duplication.Description.ModeDescription.Width, (int)duplication.Description.ModeDescription.Height, extraRegions) =>
            _duplication = duplication;

        public static DesktopCapture Open(IntPtr monitor, IReadOnlyList<Rect2d> extraRegions)
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint a = 0; factory.EnumAdapters1(a, out var adapter).Success; a++)
            using (adapter)
            {
                for (uint o = 0; adapter.EnumOutputs(o, out var output).Success; o++)
                using (output)
                {
                    if (output.Description.Monitor != monitor) continue;
                    D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.None, [FeatureLevel.Level_11_0, FeatureLevel.Level_10_0], out ID3D11Device device, out ID3D11DeviceContext context).CheckError();
                    using var output1 = output.QueryInterface<IDXGIOutput1>();
                    return new DesktopCapture(device, context, output1.DuplicateOutput(device), extraRegions);
                }
            }
            throw new InvalidOperationException($"No DXGI output for monitor {monitor}.");
        }

        public override string Mode
        {
            get
            {
                var d = _duplication.Description;
                return $"capture {d.ModeDescription.Width}x{d.ModeDescription.Height} {d.ModeDescription.Format}, rotation {d.Rotation}, desktop image in system memory {d.DesktopImageInSystemMemory}";
            }
        }

        protected override Got Acquire(bool wantFull)
        {
            var result = _duplication.AcquireNextFrame(100, out var info, out var resource);
            if (result == Vortice.DXGI.ResultCode.AccessLost) return Got.Lost;
            if (result == Vortice.DXGI.ResultCode.WaitTimeout) return Got.Nothing;
            result.CheckError();
            using (resource)
            using (var texture = resource.QueryInterface<ID3D11Texture2D>())
                CopyIn(texture, wantFull);
            _duplication.ReleaseFrame();
            // A frame with only a mouse pointer update carries the old desktop image, not a new picture.
            return info.LastPresentTime != 0 ? Got.Image : Got.PointerOnly;
        }

        public override void Dispose()
        {
            _duplication.Dispose();
            base.Dispose();
        }
    }

    // Windows.Graphics.Capture of the game window: the window's own images, also when the game bypasses the composed desktop
    // (the monitor capture then sees only the desktop behind the game).
    sealed class WindowCapture : Capture
    {
        readonly Direct3D11CaptureFramePool _pool;
        readonly GraphicsCaptureSession _session;
        readonly SizeInt32 _size;

        WindowCapture(ID3D11Device device, ID3D11DeviceContext context, GraphicsCaptureItem item, IReadOnlyList<Rect2d> extraRegions)
            : base(device, context, item.Size.Width, item.Size.Height, extraRegions)
        {
            _size = item.Size;
            using var dxgi = device.QueryInterface<IDXGIDevice>();
            Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi.NativePointer, out var inspectable));
            var winrtDevice = MarshalInterface<IDirect3DDevice>.FromAbi(inspectable);
            Marshal.Release(inspectable);
            _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, _size);
            _session = _pool.CreateCaptureSession(item);
            _session.IsCursorCaptureEnabled = false;
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348)) _session.IsBorderRequired = false; // no yellow frame around the game
            _session.StartCapture();
        }

        public static WindowCapture Open(IntPtr window, IReadOnlyList<Rect2d> extraRegions)
        {
            const string Class = "Windows.Graphics.Capture.GraphicsCaptureItem";
            Marshal.ThrowExceptionForHR(WindowsCreateString(Class, Class.Length, out var name));
            IntPtr factory;
            try { Marshal.ThrowExceptionForHR(RoGetActivationFactory(name, new Guid("00000035-0000-0000-C000-000000000046"), out factory)); }
            finally { WindowsDeleteString(name); }
            IntPtr abi;
            try
            {
                abi = Call<CreateForWindowFn>(factory, new Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), // IGraphicsCaptureItemInterop
                    (f, @this) => { var iid = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760"); /* IGraphicsCaptureItem */ Marshal.ThrowExceptionForHR(f(@this, window, ref iid, out var item)); return item; });
            }
            finally { Marshal.Release(factory); }
            var item = GraphicsCaptureItem.FromAbi(abi);
            Marshal.Release(abi);
            D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport, [FeatureLevel.Level_11_0, FeatureLevel.Level_10_0], out ID3D11Device device, out ID3D11DeviceContext context).CheckError();
            return new WindowCapture(device, context, item, extraRegions);
        }

        public override string Mode => $"window capture {_size.Width}x{_size.Height}";

        protected override Got Acquire(bool wantFull)
        {
            // The newest image; older ones are dropped so the pool has room for the next.
            Direct3D11CaptureFrame? frame = null;
            while (_pool.TryGetNextFrame() is { } newer)
            {
                frame?.Dispose();
                frame = newer;
            }
            if (frame is null) return Got.Nothing;
            using (frame)
            {
                if (frame.ContentSize.Width != _size.Width || frame.ContentSize.Height != _size.Height) return Got.Lost; // resized: open again
                var surface = ((IWinRTObject)frame.Surface).NativeObject.ThisPtr;
                using var texture = new ID3D11Texture2D(Call<GetInterfaceFn>(surface, new Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1"), // IDirect3DDxgiInterfaceAccess
                    (f, @this) => { var iid = typeof(ID3D11Texture2D).GUID; Marshal.ThrowExceptionForHR(f(@this, ref iid, out var p)); return p; }));
                CopyIn(texture, wantFull);
            }
            return Got.Image;
        }

        public override void Dispose()
        {
            _session.Dispose();
            _pool.Dispose();
            base.Dispose();
        }

        // A COM interop interface the WinRT projection does not cover: its first method (after IUnknown) on the object queried for it.
        static IntPtr Call<T>(IntPtr unknown, Guid iid, Func<T, IntPtr, IntPtr> call) where T : Delegate
        {
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(unknown, in iid, out var @interface));
            try { return call(Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(@interface), 3 * IntPtr.Size)), @interface); }
            finally { Marshal.Release(@interface); }
        }

        delegate int CreateForWindowFn(IntPtr @this, IntPtr window, ref Guid iid, out IntPtr item);
        delegate int GetInterfaceFn(IntPtr @this, ref Guid iid, out IntPtr result);

        [DllImport("combase.dll", CharSet = CharSet.Unicode)]
        static extern int WindowsCreateString(string text, int length, out IntPtr hstring);

        [DllImport("combase.dll")]
        static extern int WindowsDeleteString(IntPtr hstring);

        [DllImport("combase.dll")]
        static extern int RoGetActivationFactory(IntPtr classId, in Guid iid, out IntPtr factory);

        [DllImport("d3d11.dll")]
        static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);
    }
}
