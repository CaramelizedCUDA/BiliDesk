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
}
