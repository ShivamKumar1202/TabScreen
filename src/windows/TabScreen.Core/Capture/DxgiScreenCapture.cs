using System.Diagnostics;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace TabScreen.Core.Capture;

/// <summary>
/// Captures a monitor via DXGI Desktop Duplication. This is the low-latency path
/// when the machine supports it. Desktop Duplication can report
/// DXGI_ERROR_UNSUPPORTED on hybrid-GPU laptops (e.g. a game running on the
/// discrete GPU while the desktop output is owned by the iGPU), so callers must
/// always <see cref="Probe"/> and fall back to <see cref="GdiScreenCapture"/>.
/// </summary>
public sealed class DxgiScreenCapture : IScreenCapture
{
    private readonly MonitorInfo _monitor;
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly IDXGIOutputDuplication _duplication;
    private readonly ID3D11Texture2D _staging;
    private readonly int _stride;
    private bool _disposed;

    private DxgiScreenCapture(MonitorInfo monitor, ID3D11Device device, ID3D11DeviceContext context,
        IDXGIOutputDuplication duplication, ID3D11Texture2D staging, int stride)
    {
        _monitor = monitor;
        _device = device;
        _context = context;
        _duplication = duplication;
        _staging = staging;
        _stride = stride;
        Width = monitor.Width;
        Height = monitor.Height;
    }

    public string Name => "DXGI Desktop Duplication";

    public int Width { get; }

    public int Height { get; }

    /// <summary>
    /// Attempts to create a duplication backend for the monitor whose device name
    /// matches <paramref name="monitor"/>. Returns null with a reason if unsupported.
    /// </summary>
    public static DxgiScreenCapture? TryCreate(MonitorInfo monitor, out string reason)
    {
        reason = string.Empty;
        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint a = 0; factory.EnumAdapters1(a, out var adapter).Success; a++)
            {
                using (adapter)
                {
                    for (uint o = 0; adapter.EnumOutputs(o, out var output).Success; o++)
                    {
                        using (output)
                        {
                            var desc = output.Description;
                            if (!string.Equals(desc.DeviceName, monitor.DeviceName, StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            var result = Vortice.Direct3D11.D3D11.D3D11CreateDevice(
                                adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport, featureLevels: null!,
                                out var device, out _, out var context);
                            if (result.Failure || device is null || context is null)
                            {
                                reason = $"D3D11CreateDevice failed ({result.Description}).";
                                return null;
                            }

                            try
                            {
                                using var output1 = output.QueryInterface<IDXGIOutput1>();
                                var duplication = output1.DuplicateOutput(device);
                                var textureDesc = new Texture2DDescription
                                {
                                    Width = (uint)monitor.Width,
                                    Height = (uint)monitor.Height,
                                    MipLevels = 1,
                                    ArraySize = 1,
                                    Format = Format.B8G8R8A8_UNorm,
                                    SampleDescription = new SampleDescription(1, 0),
                                    Usage = ResourceUsage.Staging,
                                    BindFlags = BindFlags.None,
                                    CPUAccessFlags = CpuAccessFlags.Read,
                                    MiscFlags = ResourceOptionFlags.None,
                                };
                                var staging = device.CreateTexture2D(textureDesc);
                                return new DxgiScreenCapture(monitor, device, context, duplication, staging, monitor.Width * 4);
                            }
                            catch (Exception ex)
                            {
                                reason = ex.Message;
                                device.Dispose();
                                context.Dispose();
                                return null;
                            }
                        }
                    }
                }
            }
            reason = "No DXGI output matched the selected monitor.";
            return null;
        }
        catch (Exception ex)
        {
            reason = ex.Message;
            return null;
        }
    }

    public CaptureProbeResult Probe()
    {
        try
        {
            var buffer = new byte[_stride * Height];
            // Give the compositor a moment, then attempt a real grab.
            for (int attempt = 0; attempt < 5; attempt++)
            {
                if (TryCapture(buffer, _stride, out _))
                {
                    return CaptureProbeResult.Ok($"{Width}×{Height}");
                }
                Thread.Sleep(30);
            }
            return CaptureProbeResult.Fail("DuplicateOutput produced no frames within 150 ms.");
        }
        catch (Exception ex)
        {
            return CaptureProbeResult.Fail(ex.Message);
        }
    }

    public bool TryCapture(byte[] destination, int stride, out long timestampTicks)
    {
        timestampTicks = 0;
        if (_disposed) return false;
        if (stride != _stride || destination.Length < _stride * Height)
        {
            throw new ArgumentException($"Destination must be {_stride * Height} bytes with stride {_stride}.", nameof(destination));
        }

        var result = _duplication.AcquireNextFrame(0, out _, out var resource);
        if (result.Code == Vortice.DXGI.ResultCode.WaitTimeout.Code)
        {
            return false; // no new frame yet; normal
        }

        if (result.Failure || resource is null)
        {
            // AccessLost etc. — surface as a thrown error so the session can rebuild.
            ThrowIfError(result);
            return false;
        }

        try
        {
            using (resource)
            {
                using var texture = resource.QueryInterface<ID3D11Texture2D>();
                _context.CopyResource(_staging, texture);
            }
            _duplication.ReleaseFrame();

            var map = _context.Map(_staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                for (int y = 0; y < Height; y++)
                {
                    var src = IntPtr.Add(map.DataPointer, y * (int)map.RowPitch);
                    System.Runtime.InteropServices.Marshal.Copy(src, destination, y * _stride, _stride);
                }
            }
            finally
            {
                _context.Unmap(_staging, 0);
            }

            timestampTicks = Stopwatch.GetTimestamp();
            return true;
        }
        catch
        {
            try { _duplication.ReleaseFrame(); } catch { /* already released */ }
            throw;
        }
    }

    private static void ThrowIfError(SharpGen.Runtime.Result result)
    {
        if (result.Failure)
        {
            throw new InvalidOperationException($"AcquireNextFrame failed: {result.Description}");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _staging?.Dispose();
        _duplication?.Dispose();
        _context?.Dispose();
        _device?.Dispose();
    }
}
