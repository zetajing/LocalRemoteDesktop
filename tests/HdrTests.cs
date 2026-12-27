using System;
using System.Diagnostics;
using System.Reflection;
using LocalRemoteDesktop.Capture;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using SharpDX.Mathematics.Interop;
using Device = SharpDX.Direct3D11.Device;

// 使用合成的线性 FP16 纹理，既不采集桌面也不更改 Windows 显示设置。
internal static partial class SessionTests
{
    private static object CreateDisplay()
    {
        var type = typeof(DXGICapture).Assembly.GetType("LocalRemoteDesktop.Capture.DisplayWhiteLevel");
        return Activator.CreateInstance(type);
    }

    private static double Scale(object display)
    {
        return (double)display.GetType().GetProperty("Scale", PRIVATE).GetValue(display, null);
    }

    private static void TestHdr()
    {
        using (var capture = new DXGICapture())
        {
            var info = new OutputDuplicateFrameInformation { LastMouseUpdateTime = 1 };
            Check(!(bool)Call(capture, "ShouldSkipPointerUpdate", info, false, false), "missing desktop");
            Field(capture, "_hasDesktop").SetValue(capture, true);
            Check((bool)Call(capture, "ShouldSkipPointerUpdate", info, false, false), "pointer only");
            Check(!(bool)Call(capture, "ShouldSkipPointerUpdate", info, true, false), "forced refresh");
            Check(!(bool)Call(capture, "ShouldSkipPointerUpdate", info, false, true), "size change");
            Field(capture, "_refreshColor").SetValue(capture, true);
            Check(!(bool)Call(capture, "ShouldSkipPointerUpdate", info, false, false), "white level change");
            Field(capture, "_refreshColor").SetValue(capture, false);
            info.LastPresentTime = 1;
            Check(!(bool)Call(capture, "ShouldSkipPointerUpdate", info, false, false), "desktop update");
            Console.WriteLine("PASS pointer-only filter and full refresh exceptions");
        }
        var display = CreateDisplay();
        Call(display, "Update", true, null);
        Check(Scale(display) == 1, "reference white");
        Call(display, "Update", true, 3.0);
        Check(!(bool)Call(display, "Update", null, null) && Scale(display) == 3, "lost white");
        Check((bool)Call(display, "Update", false, 3.0) && Scale(display) == 1, "WCG");
        Check((bool)Call(display, "Update", true, 2.0) && Scale(display) == 2, "HDR switch");

        // WARP 提供无独显时的 D3D11 参考实现，硬件可用时额外比对真实 GPU。
        TestShader(DriverType.Warp);
        try
        {
            TestShader(DriverType.Hardware);
            CompareTime(true);
            CompareTime(false);
        }
        catch (SharpDX.SharpDXException ex)
        {
            Console.WriteLine("Hardware D3D11 unavailable: " + ex.Message);
        }
    }

    private static DXGICapture CreateCapture(Device device, bool useGpu, int width, int height)
    {
        var capture = new DXGICapture();
        Field(capture, "_device").SetValue(capture, device);
        Field(capture, "_context").SetValue(capture, device.ImmediateContext);
        Field(capture, "_disableGpu").SetValue(capture, !useGpu);
        Field(capture, "_sourceFormat").SetValue(capture, Format.R16G16B16A16_Float);
        Field(capture, "_display").SetValue(capture, CreateDisplay());
        typeof(DXGICapture).GetProperty("Width").SetValue(capture, width, null);
        typeof(DXGICapture).GetProperty("Height").SetValue(capture, height, null);
        return capture;
    }

    private static byte[] ConvertPixels(DXGICapture capture, Texture2D source, RawRectangle area, double scale)
    {
        object display = Field(capture, "_display").GetValue(capture);
        if ((bool)Call(display, "Update", true, scale))
            Field(capture, "_hdrConverter").SetValue(capture, null);
        return (byte[])Call(capture, "ConvertDesktop", source, area.Right == capture.Width, area);
    }

    // 同一硬件设备类型、同样的 FP16 源和读回范围。预热后比较转换及同步读回耗时。
    private static void CompareTime(bool gpu)
    {
        const int width = 1920, height = 1080, frames = 12;
        var device = new Device(DriverType.Hardware, DeviceCreationFlags.BgraSupport);
        using (var capture = CreateCapture(device, gpu, width, height))
        using (var source = new Texture2D(device, new Texture2DDescription
        {
            Width = width, Height = height, MipLevels = 1, ArraySize = 1,
            Format = Format.R16G16B16A16_Float, SampleDescription = new SampleDescription(1, 0)
        }))
        {
            var data = new ushort[width * height * 4];
            for (int i = 0; i < data.Length; i++)
                data[i] = (ushort)(0x3000 + (i % 0x1000));
            device.ImmediateContext.UpdateSubresource(data, source, 0, width * 8, 0);
            var whole = new RawRectangle(0, 0, width, height);
            ConvertPixels(capture, source, whole, 2.5);
            var watch = Stopwatch.StartNew();
            for (int i = 0; i < frames; i++)
                ConvertPixels(capture, source, whole, 2.5);
            watch.Stop();
            Check(!gpu || Field(capture, "_gpu").GetValue(capture) != null, "GPU fallback during timing");
            Console.WriteLine("{0} 1080p conversion + readback {1:F2} ms/frame ({2} frames)",
                gpu ? "GPU" : "CPU", watch.Elapsed.TotalMilliseconds / frames, frames);
        }
    }

    private static void TestRecoveryAndRelease(DXGICapture gpu, Texture2D source,
        RawRectangle whole, RawRectangle patch)
    {
        // 只注入异常及时间边界，不操作真实驱动，不等待两轮 30 秒。
        Call(gpu, "SwitchToCpu", new TimeoutException("simulated"));
        ConvertPixels(gpu, source, whole, 2.5);
        Check(Field(gpu, "_gpu").GetValue(gpu) == null, "GPU retried too early");
        var retry = Field(gpu, "_gpuRetryAt");
        Check((long)retry.GetValue(gpu) > Stopwatch.GetTimestamp(), "missing GPU retry");
        retry.SetValue(gpu, 1L);
        for (int i = 0; i < 20; i++)
        {
            if (i > 0)
            {
                Call(gpu, "SwitchToCpu", new TimeoutException("simulated"));
                ConvertPixels(gpu, source, whole, 2.5);
                retry.SetValue(gpu, 1L);
            }
            object[] args = { source, false, patch };
            Call(gpu, "ConvertDesktop", args);
            Check((bool)args[1] && Field(gpu, "_gpu").GetValue(gpu) != null, "recovery must redraw full desktop");
        }

        Console.WriteLine("GPU memory: " + Call(gpu, "DescribeGpuMemory"));
        Call(gpu, "SwitchToCpu", new DllNotFoundException("simulated"));
        Check((long)retry.GetValue(gpu) == 0, "compiler failure should not loop");
        Call(gpu, "ResetFallbacks");
        ConvertPixels(gpu, source, whole, 2.5);
        Check(Field(gpu, "_gpu").GetValue(gpu) != null, "device change did not reset fallback");

        using (var runner = new LocalRemoteDesktop.ServerRunner())
        {
            var capture = new ScreenCapture();
            Field(capture, "_dxgiCapture").SetValue(capture, gpu);
            Field(runner, "_capture").SetValue(runner, capture);
            Field(runner, "_server").SetValue(runner, new LocalRemoteDesktop.Network.RemoteServer());
            object pool = Field(runner, "_buffers").GetValue(runner);
            var rented = (System.IO.MemoryStream)Call(pool, "Rent");
            Call(pool, "Return", rented);
            long now = Stopwatch.GetTimestamp();
            Check(!(bool)Call(runner, "ReleaseIfIdle", now - 29 * Stopwatch.Frequency), "early idle release");
            Check((bool)Call(runner, "ReleaseIfIdle", now - 31 * Stopwatch.Frequency), "late idle release");
            Check(!rented.CanWrite && Field(gpu, "_device").GetValue(gpu) == null &&
                Field(gpu, "_pixelBuffer").GetValue(gpu) == null &&
                Field(capture, "_dxgiCapture").GetValue(capture) == null, "resources still held");
            Check((bool)Field(capture, "_firstFrame").GetValue(capture), "next session needs full frame");
        }
        Console.WriteLine("PASS 20 GPU recoveries, permanent failure, device reset and idle boundary");
    }

    private static void TestShader(DriverType driver)
    {
        const int width = 257, height = 128;
        var desc = new Texture2DDescription
        {
            Width = width, Height = height, MipLevels = 1, ArraySize = 1,
            Format = Format.R16G16B16A16_Float, SampleDescription = new SampleDescription(1, 0)
        };
        var device = new Device(driver, DeviceCreationFlags.BgraSupport);
        using (var gpu = CreateCapture(device, true, width, height))
        using (var cpu = CreateCapture(new Device(driver, DeviceCreationFlags.BgraSupport), false, width, height))
        using (var source = new Texture2D(device, desc))
        using (var reference = new Texture2D((Device)Field(cpu, "_device").GetValue(cpu), desc))
        {
            var values = new ushort[width * height * 4];
            for (int i = 0; i < values.Length; i++)
                values[i] = (ushort)(i * 31);
            device.ImmediateContext.UpdateSubresource(values, source, 0, width * 8, 0);
            var cpuContext = (DeviceContext)Field(cpu, "_context").GetValue(cpu);
            cpuContext.UpdateSubresource(values, reference, 0, width * 8, 0);

            var whole = new RawRectangle(0, 0, width, height);
            int difference = 0;
            foreach (double scale in new double[] { 1.0, 2.5, 4.0 })
            {
                var actual = ConvertPixels(gpu, scale == 1 ? source : null, whole, scale);
                var expected = ConvertPixels(cpu, scale == 1 ? reference : null, whole, scale);
                Check(Field(gpu, "_gpu").GetValue(gpu) != null, "shader bypassed, see frames.log");
                for (int i = 0; i < actual.Length; i++)
                    difference = Math.Max(difference, Math.Abs(actual[i] - expected[i]));
                Check(difference <= 1, "CPU GPU mismatch: " + difference);
            }

            var before = (byte[])((byte[])Field(gpu, "_pixelBuffer").GetValue(gpu)).Clone();
            Array.Clear(values, 0, values.Length);
            device.ImmediateContext.UpdateSubresource(values, source, 0, width * 8, 0);
            var patch = new RawRectangle(3, 7, 40, 30);
            var after = ConvertPixels(gpu, source, patch, 4.0);
            for (int i = 0; i < after.Length; i++)
            {
                int x = i / 4 % width, y = i / 4 / width;
                if (x >= 3 && x < 40 && y >= 7 && y < 30)
                    Check(after[i] == (i % 4 == 3 ? 255 : 0), "partial update");
                else
                    Check(after[i] == before[i], "outside partial update");
            }
            TestRecoveryAndRelease(gpu, source, whole, patch);
            Console.WriteLine("PASS {0} HDR full, idle white change, partial update, max error={1}", driver, difference);
        }
    }
}
