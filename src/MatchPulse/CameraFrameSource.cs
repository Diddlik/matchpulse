using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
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

    /// <summary>How long the camera may deliver nothing before <see cref="CameraException"/> ("noFrames").</summary>
    public static readonly TimeSpan NoFramesAfter = TimeSpan.FromSeconds(10);

    /// <summary>Size asked of the camera when OBS does not tell its output size.</summary>
    public static readonly Size DefaultSize = new(1920, 1080);

    /// <summary>The camera cannot be read. <see cref="State"/>: <c>notFound</c>, <c>busy</c>, <c>noFrames</c> or <c>wrongSize</c>.</summary>
    public sealed class CameraException(string state, string message) : Exception(message)
    {
        public string State => state;
    }

    /// <param name="size">Asked of the camera: the OBS output size. Without it DirectShow picks 640x480, too small for the HUD.</param>
    /// <param name="firstPicture">Told the size of the first picture after opening.</param>
    public static IEnumerable<Frame> Read(double checksPerSecond, CancellationToken stop, Size size, Action<Size>? firstPicture = null)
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

        var lastPicture = DateTimeOffset.Now;
        var first = true;
        while (!stop.IsCancellationRequested)
        {
            var next = DateTimeOffset.Now + interval;
            var image = new Mat();
            if (!camera.Read(image) || image.Empty())
            {
                image.Dispose();
                if (DateTimeOffset.Now - lastPicture > NoFramesAfter)
                    throw new CameraException("noFrames", $"OBS Virtual Camera delivered no picture for {NoFramesAfter.TotalSeconds} s");
            }
            else
            {
                lastPicture = DateTimeOffset.Now;
                if (first)
                {
                    first = false;
                    firstPicture?.Invoke(image.Size());
                    if (!Usable(image.Size()))
                    {
                        var got = image.Size();
                        image.Dispose();
                        throw new CameraException("wrongSize", $"OBS Virtual Camera delivers {got.Width}x{got.Height}; the HUD needs 16:9 at 1280x720 or more");
                    }
                }
                yield return new Frame(lastPicture, image) { Full = true };
            }
            var wait = next - DateTimeOffset.Now;
            if (wait > TimeSpan.Zero) stop.WaitHandle.WaitOne(wait);
        }
    }

    /// <summary>16:9 and at least 1280x720: the Cue regions and templates fit.</summary>
    public static bool Usable(Size size) => size.Width >= 1280 && size.Height >= 720 && Math.Abs((double)size.Width / size.Height - 16.0 / 9) < 0.02;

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
