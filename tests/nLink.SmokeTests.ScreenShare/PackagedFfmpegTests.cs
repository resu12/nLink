using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using NLink.App.Services.ScreenCapture;
using NLink.Core.ScreenShare;
using Xunit.Abstractions;

namespace NLink.SmokeTests;

[Collection(AvaloniaHeadlessUiCollection.Name)]
[Trait("Area", "ScreenShare")]
public sealed class PackagedFfmpegTests(ITestOutputHelper output)
{
    // The usual no-op headless renderer does not retain the pixels written by the decoder.
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<global::NLink.App.App>()
        .UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });

    [PackagedFfmpegFact]
    public async Task PackagedDecoder_ReplaysHelperPixelsAfterReset()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(PackagedFfmpegTests));
        await session.Dispatch(() =>
        {
            using var decoder = FfmpegH264BitmapDecoder.TryCreate("helper_remote");
            Assert.NotNull(decoder);
            var root = Path.Combine(AppContext.BaseDirectory, "Fixtures", "HelperRemoteH264Decode");
            decoder.ConfigureStream(new ScreenShareVideoStreamConfigV1
            {
                SessionId = "packaged-replay",
                StreamEpoch = 1,
                Encoding = "h264",
                CodecProfile = "main",
                DecoderConfigData = File.ReadAllBytes(Path.Combine(root, "decoder-config.bin")),
            });

            var packets = Directory.GetFiles(root, "frame-*.bin").Order(StringComparer.Ordinal).ToArray();
            Assert.Equal(7, packets.Length);
            var before = Replay(decoder, packets);
            decoder.Reset();
            Assert.Equal(before, Replay(decoder, packets));
            output.WriteLine($"BGRA SHA256 in packet order: {string.Join(",", before)}");

            var expected = Path.Combine(AppContext.BaseDirectory, "ffmpeg");
            Assert.Equal(expected, FfmpegH264BitmapDecoder.DebugNativeLibrariesPath, ignoreCase: true);
            Assert.NotEqual(0u, FFmpeg.AutoGen.ffmpeg.swresample_version());
            using var process = Process.GetCurrentProcess();
            foreach (var name in new[] { "avcodec-61.dll", "avutil-59.dll", "swscale-8.dll", "swresample-5.dll" })
            {
                var module = Assert.Single(process.Modules.Cast<ProcessModule>(),
                    m => name.Equals(m.ModuleName, StringComparison.OrdinalIgnoreCase));
                Assert.Equal(Path.Combine(expected, name), module.FileName, ignoreCase: true);
            }

            return true;
        }, default);
    }

    private static string[] Replay(IWindowsH264BitmapDecoder decoder, string[] packets)
    {
        var result = new List<string>();
        var pixels = new byte[1280 * 720 * 4];
        foreach (var path in packets)
        {
            using var image = decoder.Decode(new EncodedFrameDecodeRequest("h264", File.ReadAllBytes(path), true, 1));
            Assert.Equal(new Avalonia.PixelSize(1280, 720), image.PixelSize);
            using var buffer = Assert.IsType<WriteableBitmap>(image).Lock();
            for (var y = 0; y < 720; y++)
            {
                Marshal.Copy(buffer.Address + y * buffer.RowBytes, pixels, y * 1280 * 4, 1280 * 4);
            }

            result.Add(Convert.ToHexString(SHA256.HashData(pixels)));
        }

        Assert.True(result.Distinct().Count() > 1, "The replay must produce changing pixels.");
        return result.ToArray();
    }

    private sealed class PackagedFfmpegFactAttribute : FactAttribute
    {
        public PackagedFfmpegFactAttribute()
        {
            if (!OperatingSystem.IsWindows() || !Directory.Exists(Path.Combine(AppContext.BaseDirectory, "ffmpeg")))
            {
                Skip = "Stage the Windows package's ffmpeg directory beside the test assembly.";
            }
        }
    }
}
