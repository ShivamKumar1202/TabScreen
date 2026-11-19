using System.Drawing.Imaging;

namespace TabScreen.Core.Encoding;

/// <summary>
/// GDI+ performs lazy, non-thread-safe initialization the first time its image
/// codecs are enumerated. Calling that from a capture/encode worker thread can
/// crash the process with an access violation (observed on this AMD laptop).
/// We therefore enumerate once on the thread that starts the session and cache
/// the JPEG codec for all later use.
/// </summary>
public static class GdiPlusBootstrap
{
    private static readonly object Gate = new();
    private static ImageCodecInfo? _jpegCodec;
    private static bool _initialized;

    /// <summary>Idempotent. Safe to call from any thread; does the work once.</summary>
    public static void EnsureInitialized()
    {
        lock (Gate)
        {
            if (_initialized && _jpegCodec is not null) return;

            // Force full GDI+ startup before touching codec enumeration. On builds
            // that also load Vortice/Windows.Win32 interop, calling
            // GetImageEncoders as the *first* GDI+ call faults inside
            // GdipGetImageEncodersSize. Creating a Bitmap first initialises the
            // runtime cleanly, after which enumeration is safe.
            using (var warmup = new System.Drawing.Bitmap(4, 4))
            using (var warmMs = new System.IO.MemoryStream())
            {
                warmup.Save(warmMs, ImageFormat.Bmp);
            }

            foreach (var codec in ImageCodecInfo.GetImageEncoders())
            {
                if (codec.FormatID == ImageFormat.Jpeg.Guid)
                {
                    _jpegCodec = codec;
                    break;
                }
            }

            if (_jpegCodec is null)
            {
                throw new InvalidOperationException("No JPEG encoder is registered with GDI+.");
            }

            _initialized = true;
        }
    }

    public static ImageCodecInfo JpegCodec
    {
        get
        {
            EnsureInitialized();
            return _jpegCodec!;
        }
    }
}
