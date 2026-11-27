using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace TabScreen.Core.Audio;

/// <summary>
/// Captures everything the PC is playing using WASAPI loopback on the default
/// render device, and hands out interleaved 16-bit PCM. The loopback mix format
/// is usually 32-bit float, so the conversion happens here once; the client only
/// ever sees a simple 16-bit PCM stream it can feed straight to AudioTrack.
///
/// Loopback needs no virtual cable and no driver: it taps the same audio the
/// speakers already receive.
/// </summary>
public sealed class SystemAudioCapture : IDisposable
{
    public const int BitsPerSample = 16;

    private WasapiLoopbackCapture? _capture;
    private int _sampleRate;
    private int _channels;

    /// <summary>Raised with (pcm16Bytes, byteCount) on the capture thread.</summary>
    public event Action<byte[], int>? DataAvailable;

    public int SampleRate => _sampleRate;
    public int Channels => _channels;
    public bool IsCapturing => _capture is not null;

    /// <summary>Starts loopback capture. Throws if no render device is available.</summary>
    public void Start()
    {
        if (_capture is not null) return;

        _capture = new WasapiLoopbackCapture();
        var fmt = _capture.WaveFormat;
        _sampleRate = fmt.SampleRate;
        _channels = fmt.Channels;

        _capture.DataAvailable += OnData;
        _capture.StartRecording();
    }

    private void OnData(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded == 0) return;

        var fmt = _capture?.WaveFormat;
        if (fmt is null) return;

        byte[] pcm16 = ConvertToPcm16(e.Buffer, e.BytesRecorded, fmt);
        if (pcm16.Length > 0) DataAvailable?.Invoke(pcm16, pcm16.Length);
    }

    private static byte[] ConvertToPcm16(byte[] buffer, int bytes, WaveFormat fmt)
    {
        switch (fmt.Encoding)
        {
            case WaveFormatEncoding.IeeeFloat when fmt.BitsPerSample == 32:
            {
                int samples = bytes / 4;
                var outBytes = new byte[samples * 2];
                for (int i = 0; i < samples; i++)
                {
                    float f = BitConverter.ToSingle(buffer, i * 4);
                    int v = (int)Math.Round(Math.Clamp(f, -1f, 1f) * short.MaxValue);
                    outBytes[i * 2] = (byte)v;
                    outBytes[i * 2 + 1] = (byte)(v >> 8);
                }
                return outBytes;
            }

            case WaveFormatEncoding.Pcm when fmt.BitsPerSample == 16:
            {
                var outBytes = new byte[bytes];
                Array.Copy(buffer, outBytes, bytes);
                return outBytes;
            }

            case WaveFormatEncoding.Pcm when fmt.BitsPerSample == 32:
            {
                int samples = bytes / 4;
                var outBytes = new byte[samples * 2];
                for (int i = 0; i < samples; i++)
                {
                    int v = BitConverter.ToInt32(buffer, i * 4) >> 16;
                    outBytes[i * 2] = (byte)v;
                    outBytes[i * 2 + 1] = (byte)(v >> 8);
                }
                return outBytes;
            }

            case WaveFormatEncoding.Pcm when fmt.BitsPerSample == 24:
            {
                int samples = bytes / 3;
                var outBytes = new byte[samples * 2];
                for (int i = 0; i < samples; i++)
                {
                    // Top two bytes of the 24-bit little-endian sample.
                    outBytes[i * 2] = buffer[i * 3 + 1];
                    outBytes[i * 2 + 1] = buffer[i * 3 + 2];
                }
                return outBytes;
            }

            default:
                // Unknown format: emit silence rather than guessing, so the
                // client's playback clock keeps advancing.
                return new byte[(bytes / Math.Max(1, fmt.BlockAlign)) * 2 * Math.Max(1, fmt.Channels)];
        }
    }

    public void Dispose()
    {
        var capture = _capture;
        _capture = null;
        if (capture is null) return;
        try { capture.DataAvailable -= OnData; } catch { }
        try { capture.StopRecording(); } catch { }
        try { capture.Dispose(); } catch { }
    }
}
