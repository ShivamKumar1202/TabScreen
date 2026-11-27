using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace TabScreen.Core.Encoding;

/// <summary>
/// JPEG encoder that scales the captured frame to the negotiated stream resolution
/// and compresses it. This is the default codec precisely because it needs no GPU:
/// it cannot trigger a hardware-encoder black screen, which is a real failure mode
/// on hybrid AMD laptops.
/// </summary>
public sealed class JpegFrameEncoder : IFrameEncoder
{
    private readonly ImageCodecInfo _jpegCodec;
    private readonly EncoderParameters _encoderParameters;
    private readonly Bitmap _source;
    private readonly Bitmap _scaled;
    private readonly Graphics? _scaleGraphics;
    private readonly byte[] _pinnedCopy;
    private int _quality;
    private bool _disposed;

    public JpegFrameEncoder(int sourceWidth, int sourceHeight, int outputWidth, int outputHeight, int quality = 70)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0) throw new ArgumentOutOfRangeException(nameof(sourceWidth));
        if (outputWidth <= 0 || outputHeight <= 0) throw new ArgumentOutOfRangeException(nameof(outputWidth));

        OutputWidth = outputWidth;
        OutputHeight = outputHeight;
        _quality = Math.Clamp(quality, 10, 95);

        _jpegCodec = GdiPlusBootstrap.JpegCodec;
        _encoderParameters = new EncoderParameters(1);
        _encoderParameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)_quality);

        // Two bitmaps: the captured frame (source size) and the scaled output.
        _source = new Bitmap(sourceWidth, sourceHeight, PixelFormat.Format32bppRgb);
        bool sameSize = sourceWidth == outputWidth && sourceHeight == outputHeight;
        _scaled = sameSize ? _source : new Bitmap(outputWidth, outputHeight, PixelFormat.Format24bppRgb);
        if (!sameSize)
        {
            _scaleGraphics = Graphics.FromImage(_scaled);
            _scaleGraphics.CompositingMode = CompositingMode.SourceCopy;
            _scaleGraphics.InterpolationMode = InterpolationMode.Bilinear;
            _scaleGraphics.PixelOffsetMode = PixelOffsetMode.Half;
        }

        _pinnedCopy = new byte[sourceWidth * sourceHeight * 4];
    }

    public string Name => $"JPEG q{_quality}";

    public int OutputWidth { get; }

    public int OutputHeight { get; }

    /// <summary>Current JPEG quality (10-95). Lowering it cuts bandwidth live.</summary>
    public int Quality => _quality;

    /// <summary>
    /// Adjusts quality at runtime. Used to shed bandwidth when the link cannot
    /// keep up, rather than letting frames queue and arrive late.
    /// </summary>
    public void SetQuality(int quality)
    {
        int clamped = Math.Clamp(quality, 10, 95);
        if (clamped == _quality) return;
        _quality = clamped;
        // Reuse the slot but dispose the old parameter: EncoderParameter wraps a
        // native handle, so replacing it without disposal leaks one per change.
        var old = _encoderParameters.Param[0];
        _encoderParameters.Param[0] = new EncoderParameter(
            System.Drawing.Imaging.Encoder.Quality, (long)_quality);
        try { old?.Dispose(); } catch { }
    }

    public byte[]? Encode(ReadOnlySpan<byte> bgra, int stride, long timestampTicks)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(JpegFrameEncoder));
        int expected = _source.Width * 4 * _source.Height;
        if (bgra.Length < expected) return null;

        // Copy into a contiguous managed buffer once, then to the locked bitmap.
        if (stride == _source.Width * 4)
        {
            bgra[..expected].CopyTo(_pinnedCopy);
        }
        else
        {
            for (int y = 0; y < _source.Height; y++)
            {
                bgra.Slice(y * stride, _source.Width * 4).CopyTo(_pinnedCopy.AsSpan(y * _source.Width * 4));
            }
        }

        var sourceData = _source.LockBits(
            new Rectangle(0, 0, _source.Width, _source.Height),
            ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        try
        {
            Marshal.Copy(_pinnedCopy, 0, sourceData.Scan0, expected);
        }
        finally
        {
            _source.UnlockBits(sourceData);
        }

        Bitmap toEncode;
        if (_scaleGraphics is not null)
        {
            _scaleGraphics.DrawImage(_source, 0, 0, OutputWidth, OutputHeight);
            toEncode = _scaled;
        }
        else
        {
            toEncode = _source;
        }

        using var ms = new MemoryStream(OutputWidth * OutputHeight / 4 + 1024);
        toEncode.Save(ms, _jpegCodec, _encoderParameters);
        return ms.ToArray();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _scaleGraphics?.Dispose();
        if (!ReferenceEquals(_scaled, _source)) _scaled.Dispose();
        _source.Dispose();
        _encoderParameters.Dispose();
    }
}
