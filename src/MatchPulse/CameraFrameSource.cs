using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using OpenCvSharp;

namespace MatchPulse;

/// <summary>
/// Frame Source that reads the OBS Virtual Camera (DirectShow). The device is found by the OBS filter's CLSID, never by
/// its index alone, so a physical webcam is never opened. Frames are whole BGR pictures in the size OBS sends.
/// The caller disposes each frame's image.
/// </summary>
public static class CameraFrameSource
{
    // CLSID_OBS_VirtualVideo (obs-studio plugins/win-dshow/virtualcam-module/virtualcam-guid.h).
    static readonly Guid ObsVirtualCamera = new("A3FCE0F5-3493-419F-958A-ABA1250EC20B");

    /// <summary>How long the camera may deliver nothing while BF6 is in front before <see cref="CameraException"/> ("noFrames").</summary>
    public static readonly TimeSpan NoFramesAfter = TimeSpan.FromSeconds(10);

    static string NoPictureMessage =>
        $"OBS Virtual Camera delivered only black or unchanged pictures for {PictureWatch.NoPictureAfter.TotalSeconds} s while BF6 is in front";

    /// <summary>Size asked of the camera when OBS does not tell its output size.</summary>
    public static readonly Size DefaultSize = new(1920, 1080);

    /// <summary>The camera cannot be read. <see cref="State"/>: <c>notFound</c>, <c>busy</c>, <c>noFrames</c>, <c>noPicture</c> or <c>wrongSize</c>.</summary>
    public sealed class CameraException(string state, string message) : Exception(message)
    {
        public string State => state;
    }

    /// <param name="size">Asked of the camera: the OBS output size. Without it DirectShow picks 640x480, too small for the HUD.</param>
    /// <param name="firstPicture">Told the size of the first picture after opening.</param>
    /// <param name="gameInFront">Asked each picture. While BF6 is in front, <see cref="NoFramesAfter"/> without any frame throws
    /// <see cref="CameraException"/> with state <c>noFrames</c>, and <see cref="PictureWatch.NoPictureAfter"/> without a picture that
    /// is not black and differs from the last one throws <see cref="CameraException"/> with state <c>noPicture</c> (OBS runs, but shows no
    /// game). This counts from the last such picture, so it also happens after pictures were good before. While BF6 is in the background,
    /// missing frames and a still picture are normal and neither clock runs: black pictures or missing frames there and a short gap after
    /// the game comes to the front do not count.</param>
    /// <param name="picture">Called with every picture that is not black and differs from the last one.</param>
    /// <param name="watch">The blind clock and the last game picture of this camera. The caller keeps it across reopenings, so a camera
    /// that still shows the same frozen picture after being reopened does not count its first picture as a new one and a notice that is
    /// up stays up until a picture that is there again.</param>
    /// <param name="keepReading">Asked while reading; returning false ends the read cleanly and releases the camera even when no frames arrive while BF6 is in the background.</param>
    public static IEnumerable<Frame> Read(double checksPerSecond, CancellationToken stop, Size size, Action<Size>? firstPicture = null,
        Func<bool>? gameInFront = null, Action? picture = null, PictureWatch? watch = null, Func<bool>? keepReading = null)
    {
        if (checksPerSecond is < 5 or > 10)
            throw new ArgumentOutOfRangeException(nameof(checksPerSecond), checksPerSecond, "Must be between 5 and 10.");
        var interval = TimeSpan.FromSeconds(1 / checksPerSecond);

        var index = FindIndex() ?? throw new CameraException("notFound", "OBS Virtual Camera not found");
        using var camera = new VideoCapture(index, VideoCaptureAPIs.DSHOW);
        // The device list may have changed between finding and opening: only the OBS camera at that index is read.
        if (FindIndex() != index) throw new CameraException("notFound", "OBS Virtual Camera moved while opening");
        if (!camera.IsOpened()) throw new CameraException("busy", "OBS Virtual Camera could not be opened");
        camera.Set(VideoCaptureProperties.FrameWidth, size.Width);
        camera.Set(VideoCaptureProperties.FrameHeight, size.Height);
        camera.Set(VideoCaptureProperties.BufferSize, 1);

        foreach (var frame in ReadFrames(camera.Read, interval, stop, firstPicture, gameInFront, picture, watch, keepReading))
            yield return frame;
    }

    internal static IEnumerable<Frame> ReadFrames(Func<Mat, bool> readFrame, TimeSpan interval, CancellationToken stop,
        Action<Size>? firstPicture = null, Func<bool>? gameInFront = null, Action? picture = null, PictureWatch? watch = null,
        Func<bool>? keepReading = null, Func<DateTimeOffset>? clock = null)
    {
        var nowOf = clock ?? (() => DateTimeOffset.Now);
        var lastPicture = nowOf();
        watch ??= new PictureWatch(lastPicture); // opened now: the first moment without a game picture counts from here
        var first = true;
        while (!stop.IsCancellationRequested && keepReading?.Invoke() != false)
        {
            var next = nowOf() + interval;
            var image = new Mat();
            var got = readFrame(image) && !image.Empty();
            if (stop.IsCancellationRequested || keepReading?.Invoke() == false)
            {
                image.Dispose();
                yield break;
            }
            if (!got)
            {
                image.Dispose();
                var now = nowOf();
                var inFront = gameInFront?.Invoke();
                if (CountAsNoFrames(ref lastPicture, inFront != false, now))
                    throw new CameraException("noFrames", $"OBS Virtual Camera delivered no picture for {NoFramesAfter.TotalSeconds} s");
                // No frame at all counts from the last game picture, as a black or unchanged one does.
                if (CountAsBlind(watch, inFront == true, now))
                    throw new CameraException("noPicture", NoPictureMessage);
            }
            else
            {
                var now = nowOf();
                lastPicture = now;
                if (first)
                {
                    first = false;
                    firstPicture?.Invoke(image.Size());
                    if (!Usable(image.Size()))
                    {
                        var gotSize = image.Size();
                        image.Dispose();
                        throw new CameraException("wrongSize", $"OBS Virtual Camera delivers {gotSize.Width}x{gotSize.Height}; the HUD needs 16:9 at 1280x720 or more");
                    }
                }
                if (watch.Usable(image, now)) picture?.Invoke();
                // The frames go on: a still or black picture is no game event, but the detector keeps its frames.
                // After good pictures before it counts the same: OBS can hide, stop or freeze its game source at any time.
                else if (CountAsBlind(watch, gameInFront?.Invoke() == true, now))
                {
                    image.Dispose();
                    throw new CameraException("noPicture", NoPictureMessage);
                }
                yield return new Frame(now, image) { Full = true };
            }
            var wait = next - nowOf();
            if (wait > TimeSpan.Zero) stop.WaitHandle.WaitOne(wait);
        }
    }

    /// <summary>16:9 and at least 1280x720: the Cue regions and templates fit.</summary>
    public static bool Usable(Size size) => size.Width >= 1280 && size.Height >= 720 && Math.Abs((double)size.Width / size.Height - 16.0 / 9) < 0.02;

    /// <summary>A check where the camera delivered no frame: while BF6 is in front, returns true once
    /// <see cref="NoFramesAfter"/> has passed since <paramref name="lastFrame"/>; while BF6 is in the background,
    /// <paramref name="lastFrame"/> moves to <paramref name="now"/> so missing frames there and a brief gap after
    /// returning to BF6 do not trigger <c>noFrames</c> before <see cref="NoFramesAfter"/>.</summary>
    internal static bool CountAsNoFrames(ref DateTimeOffset lastFrame, bool gameInFront, DateTimeOffset now)
    {
        if (gameInFront) return now - lastFrame > NoFramesAfter;
        lastFrame = now;
        return false;
    }

    /// <summary>A moment without a game picture (the camera delivered nothing, black or unchanged): while BF6 is in front the blind
    /// clock counts and the result says whether <see cref="PictureWatch.NoPictureAfter"/> has passed; while BF6 is in the background the
    /// clock starts again at this moment, so black pictures there and a short blackout after the game comes to the front do not count.</summary>
    internal static bool CountAsBlind(PictureWatch watch, bool gameInFront, DateTimeOffset now)
    {
        if (gameInFront) return watch.Blind(now);
        watch.Background(now);
        return false;
    }

    /// <summary>The OBS Virtual Camera's position among the DirectShow video inputs, in the order OpenCV's DSHOW backend numbers them; null when missing.</summary>
    public static int? FindIndex()
    {
        var devices = (ICreateDevEnum)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("62BE5D10-60EB-11D0-BD3B-00A0C911CE86"))!)!; // CLSID_SystemDeviceEnum
        try
        {
            var category = new Guid("860BB310-5D01-11D0-BD3B-00A0C911CE86"); // CLSID_VideoInputDeviceCategory
            if (devices.CreateClassEnumerator(category, out var monikers, 0) != 0 || monikers is null) return null;
            try
            {
                var one = new IMoniker[1];
                for (var i = 0; monikers.Next(1, one, 0) == 0; i++)
                {
                    try
                    {
                        var iid = typeof(IPropertyBag).GUID;
                        object bag;
                        try { one[0].BindToStorage(null!, null!, ref iid, out bag); }
                        catch (COMException) { continue; } // still counted: OpenCV numbers every device
                        try
                        {
                            object? clsid = null;
                            if (((IPropertyBag)bag).Read("CLSID", ref clsid, 0) == 0 && Guid.TryParse(clsid as string, out var id) && id == ObsVirtualCamera)
                                return i;
                        }
                        finally { Marshal.ReleaseComObject(bag); }
                    }
                    finally { Marshal.ReleaseComObject(one[0]); }
                }
                return null;
            }
            finally { Marshal.ReleaseComObject(monikers); }
        }
        finally { Marshal.ReleaseComObject(devices); }
    }

    [ComImport, Guid("29840822-5B84-11D0-BD3B-00A0C911CE86"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ICreateDevEnum
    {
        [PreserveSig] int CreateClassEnumerator(in Guid category, out IEnumMoniker? enumerator, int flags);
    }

    [ComImport, Guid("55272A00-42CB-11CE-8135-00AA004BB851"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyBag
    {
        [PreserveSig] int Read([MarshalAs(UnmanagedType.LPWStr)] string name, ref object? value, nint errorLog);
        [PreserveSig] int Write([MarshalAs(UnmanagedType.LPWStr)] string name, ref object value);
    }
}

/// <summary>
/// Whether a camera picture is a game picture: not black (within <see cref="BlackTolerance"/>) and changed since the last
/// usable one. The same rule and the same <see cref="NoPictureAfter"/> as <see cref="LiveFrameSource.NoPictureAfter"/>, because
/// OBS keeps running while its game source is hidden, stopped or shows a still placeholder.
/// </summary>
public sealed class PictureWatch
{
    public static readonly TimeSpan NoPictureAfter = LiveFrameSource.NoPictureAfter;

    /// <summary>Mean value over all pixels and channels that still counts as black (0-255). A camera picture is rarely exactly 0.</summary>
    public const double BlackTolerance = 8;

    DateTimeOffset _lastUsable;
    byte[]? _lastFingerprint;

    /// <param name="start">When the camera was opened, or when the caller keeps this watch across reopenings: the first moment
    /// without a usable picture counts from here.</param>
    public PictureWatch(DateTimeOffset start) => _lastUsable = start;

    /// <summary>The picture's mean value over all pixels and channels, 0 for an empty image.</summary>
    public static double Brightness(Mat image) => image.Empty() ? 0 : Sum(image) / (3.0 * image.Rows * image.Cols);

    static double Sum(Mat image)
    {
        var s = Cv2.Sum(image);
        return s.Val0 + s.Val1 + s.Val2;
    }

    internal static void AppendFingerprint(IncrementalHash hash, Mat image, byte[] buffer)
    {
        var rows = image.Rows;
        var cols = image.Cols;
        Span<byte> header = stackalloc byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(header[0..4], rows);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..8], cols);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..12], image.Type().Value);
        hash.AppendData(header);

        var rowBytes = checked(cols * image.ElemSize());
        if (rowBytes == 0 || rows == 0) return;

        if (image.IsContinuous())
        {
            var remaining = checked((long)rows * rowBytes);
            var ptr = image.Data;
            while (remaining > 0)
            {
                var chunk = (int)Math.Min(remaining, buffer.Length);
                Marshal.Copy(ptr, buffer, 0, chunk);
                hash.AppendData(buffer, 0, chunk);
                ptr += chunk;
                remaining -= chunk;
            }
            return;
        }

        for (var y = 0; y < rows; y++)
        {
            var remaining = rowBytes;
            var ptr = image.Ptr(y);
            while (remaining > 0)
            {
                var chunk = (int)Math.Min(remaining, buffer.Length);
                Marshal.Copy(ptr, buffer, 0, chunk);
                hash.AppendData(buffer, 0, chunk);
                ptr += chunk;
                remaining -= chunk;
            }
        }
    }

    static void ComputeFingerprint(Mat image, Span<byte> destination)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            AppendFingerprint(hash, image, buffer);
            hash.TryGetHashAndReset(destination, out _);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>true when the picture counts as game picture and is then remembered; a black or unchanged picture is not and changes nothing.</summary>
    public bool Usable(Mat image, DateTimeOffset now)
    {
        if (image.Empty()) return false;
        if (Brightness(image) <= BlackTolerance) return false;
        Span<byte> fingerprint = stackalloc byte[SHA256.HashSizeInBytes];
        ComputeFingerprint(image, fingerprint);
        if (_lastFingerprint is not null && fingerprint.SequenceEqual(_lastFingerprint)) return false;
        _lastFingerprint ??= new byte[SHA256.HashSizeInBytes];
        fingerprint.CopyTo(_lastFingerprint);
        _lastUsable = now;
        return true;
    }

    /// <summary>true when no picture counted for <see cref="NoPictureAfter"/> since the camera was opened.</summary>
    public bool Blind(DateTimeOffset now) => now - _lastUsable > NoPictureAfter;

    /// <summary>A moment checked while BF6 is not in front: a still or black picture is normal then, so the clock of
    /// <see cref="Blind"/> starts again at this moment.</summary>
    public void Background(DateTimeOffset now) => _lastUsable = now;

    /// <summary>Capture was paused and starts again now: the blind clock of <see cref="Blind"/> starts again at
    /// <paramref name="now"/>, while the last seen picture is kept so a still-frozen camera does not count its first frame as new.</summary>
    public void Restart(DateTimeOffset now) => _lastUsable = now;
}
