using BiliDesk.Services.Playback;

namespace BiliDesk.Tests;

public class GpuPreferencePolicyTests
{
    [Fact]
    public void ApplyMpvAdapterOptions_NoAdapter_LeavesOptionsUntouched()
    {
        var input = new Dictionary<string, string> { ["vo"] = "gpu-next" };
        var o = GpuPreferencePolicy.ApplyMpvAdapterOptions(input, "   ");
        Assert.Equal("gpu-next", o["vo"]);
        Assert.False(o.ContainsKey("d3d11-adapter"));
        Assert.Single(o);
        Assert.Single(input);
    }

    [Fact]
    public void ApplyMpvAdapterOptions_WithAdapter_ForcesD3d11AndPreservesBase()
    {
        var input = new Dictionary<string, string> { ["vo"] = "gpu-next" };
        var o = GpuPreferencePolicy.ApplyMpvAdapterOptions(input, " NVIDIA GeForce RTX 5060 Laptop GPU ");
        Assert.Equal("gpu-next", o["vo"]);
        Assert.Equal("d3d11", o["gpu-api"]);
        Assert.Equal("d3d11", o["gpu-context"]);
        Assert.Equal("NVIDIA GeForce RTX 5060 Laptop GPU", o["d3d11-adapter"]);
        // 不修改调用方传入的字典
        Assert.False(input.ContainsKey("d3d11-adapter"));
    }

    [Theory]
    [InlineData("d3d11-adapter=NVIDIA: error", true)]
    [InlineData("gpu-api=d3d11: error", true)]
    [InlineData("gpu-context=d3d11: error", true)]
    [InlineData("hwdec=auto-safe: error", false)]
    [InlineData("", false)]
    public void ShouldRetryWithoutAdapter_OnlyWhenOverrideRelatedOptionFails(string failure, bool expected)
    {
        Assert.Equal(expected, GpuPreferencePolicy.ShouldRetryWithoutAdapter(new[] { failure }));
        Assert.False(GpuPreferencePolicy.ShouldRetryWithoutAdapter(null));
    }

    [Theory]
    [InlineData("GpuPreference=2;", 2)]
    [InlineData("GpuPreference=1;", 1)]
    [InlineData("gpupreference=2", 2)]
    [InlineData("GpuPreference=2; junk", 2)]
    [InlineData("GpuPreference=;", null)]
    [InlineData("Something=1;", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ParseGpuPreferenceValue_ReadsPreferredInteger(string? raw, int? expected)
        => Assert.Equal(expected, GpuPreferencePolicy.ParseGpuPreferenceValue(raw));

    [Fact]
    public void BuildGpuPreferenceValue_RoundTrips()
    {
        Assert.Equal("GpuPreference=2;", GpuPreferencePolicy.BuildGpuPreferenceValue(2));
        Assert.Equal("GpuPreference=1;", GpuPreferencePolicy.BuildGpuPreferenceValue(1));
        Assert.Equal(2, GpuPreferencePolicy.ParseGpuPreferenceValue(GpuPreferencePolicy.BuildGpuPreferenceValue(2)));
    }

    [Fact]
    public void Describe_MentionsOverrideAndUnsetState()
    {
        var s = GpuPreferencePolicy.Describe("C:\\Apps\\BiliDesk.exe", "NVIDIA GeForce RTX 5060 Laptop GPU", 2);
        Assert.Contains("NVIDIA GeForce RTX 5060 Laptop GPU", s);
        Assert.Contains("高性能", s);
        var none = GpuPreferencePolicy.Describe(null, null, null);
        Assert.Contains("(无", none);
        Assert.Contains("未设置", none);
    }

    private static readonly GpuAdapterCandidate Nvidia =
        new("NVIDIA GeForce RTX 5060 Laptop GPU", 0x10DE, 7899UL * 1024 * 1024, false);
    private static readonly GpuAdapterCandidate Intel =
        new("Intel(R) UHD Graphics", 0x8086, 128UL * 1024 * 1024, false);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("auto")]
    [InlineData("AUTO")]
    [InlineData("discrete")]
    [InlineData(" Discrete ")]
    public void ResolveAdapterOverride_AutoTokens_SelectLargestDiscrete(string? raw)
    {
        var list = new[] { Intel, Nvidia, new GpuAdapterCandidate("Microsoft Basic Render Driver", 0x1414, 0, true) };
        Assert.Equal(Nvidia.Name, GpuPreferencePolicy.ResolveAdapterOverride(raw, list));
    }

    [Theory]
    [InlineData("default")]
    [InlineData("DEFAULT")]
    [InlineData(" off ")]
    [InlineData("0")]
    public void ResolveAdapterOverride_ForceDefaultTokens_ReturnNullEvenWithDiscrete(string raw)
    {
        Assert.Null(GpuPreferencePolicy.ResolveAdapterOverride(raw, new[] { Intel, Nvidia }));
    }

    [Fact]
    public void ResolveAdapterOverride_ExplicitNameWins_EvenWhenEnumerationEmpty()
    {
        Assert.Equal("Intel(R) UHD Graphics", GpuPreferencePolicy.ResolveAdapterOverride(" Intel(R) UHD Graphics ", new[] { Intel, Nvidia }));
        Assert.Equal("Custom Adapter", GpuPreferencePolicy.ResolveAdapterOverride("Custom Adapter", Array.Empty<GpuAdapterCandidate>()));
        Assert.Equal("Custom Adapter", GpuPreferencePolicy.ResolveAdapterOverride("Custom Adapter", null));
    }

    [Fact]
    public void ResolveAdapterOverride_AutoWithoutAdapters_ReturnsNull()
    {
        Assert.Null(GpuPreferencePolicy.ResolveAdapterOverride(null, null));
        Assert.Null(GpuPreferencePolicy.ResolveAdapterOverride("auto", Array.Empty<GpuAdapterCandidate>()));
        Assert.Null(GpuPreferencePolicy.ResolveAdapterOverride("discrete", null));
    }

    [Fact]
    public void SelectAutoAdapter_SingleHardwareGpu_ReturnsNull()
    {
        var onlyIntel = new[] { Intel, new GpuAdapterCandidate("Microsoft Basic Render Driver", 0x1414, 0, true) };
        Assert.Null(GpuPreferencePolicy.SelectAutoAdapter(onlyIntel));
        Assert.Null(GpuPreferencePolicy.SelectAutoAdapter(new[] { Nvidia }));
        Assert.Null(GpuPreferencePolicy.SelectAutoAdapter(null));
    }

    [Fact]
    public void SelectAutoAdapter_FiltersSoftwareMicrosoftVendorZeroMemoryAndBlankNames()
    {
        var list = new[]
        {
            new GpuAdapterCandidate("Software RTX", 0x10DE, 64UL * 1024 * 1024 * 1024, true),
            new GpuAdapterCandidate("Microsoft Basic Render Driver", 0x1414, 64UL * 1024 * 1024 * 1024, false),
            new GpuAdapterCandidate("Zero-memory GPU", 0x10DE, 0, false),
            new GpuAdapterCandidate("", 0x10DE, 32UL * 1024 * 1024 * 1024, false),
            Intel, Nvidia,
        };
        Assert.Equal(Nvidia.Name, GpuPreferencePolicy.SelectAutoAdapter(list));
    }

    [Fact]
    public void SelectAutoAdapter_TieBreaksDeterministicallyByName()
    {
        var a = new GpuAdapterCandidate("Adapter B", 0x1002, 8UL * 1024 * 1024 * 1024, false);
        var b = new GpuAdapterCandidate("Adapter A", 0x10DE, 8UL * 1024 * 1024 * 1024, false);
        var igpu = new GpuAdapterCandidate("iGPU", 0x8086, 128UL, false);
        Assert.Equal("Adapter A", GpuPreferencePolicy.SelectAutoAdapter(new[] { igpu, a, b }));
        Assert.Equal("Adapter A", GpuPreferencePolicy.SelectAutoAdapter(new[] { igpu, b, a }));
    }

    [Fact]
    public void SelectAutoAdapter_ZeroMemorySecondCandidate_LeavesSingleHardware_ReturnsNull()
    {
        var list = new[] { Nvidia, new GpuAdapterCandidate("Virtual Display", 0x1234, 0, false) };
        Assert.Null(GpuPreferencePolicy.SelectAutoAdapter(list));
    }
}
