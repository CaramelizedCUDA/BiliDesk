using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.Win32;

namespace BiliDesk.Services.Playback;

/// <summary>
/// 高性能 GPU 选择策略（高刷新率专项，纯逻辑 + 只读诊断，可单测）。
///
/// 背景：本机实测 mpv gpu-next 默认落到 Intel UHD，和 WPF/DWM 共用同一 iGPU 的渲染/拷贝管线，
/// 960×540 30fps 就能让该进程 3D 引擎占用 ~33%；切到 RTX 5060 后降到 ~1.5–3%。
///
/// 两条可选路径（默认都不改变系统/用户设置）：
///   A) mpv 适配器覆盖：环境变量 BILIDESK_MPV_ADAPTER=适配器名(如 "NVIDIA GeForce RTX 5060 Laptop GPU")。
///      引擎在 ExtraOptions 里加 gpu-api=d3d11 / gpu-context=d3d11 / d3d11-adapter=<名>；
///      本机 libmpv 0.42 实测(独立 headless 探针)三个选项均 rc=0 且 d3d11-adapter 可读回；
///      若某些驱动/构建拒绝其中任一项(OptionFailures 命中)，EnsureMpvEngine 会自动去掉覆盖重建一次（失败回退默认适配器）。
///   B) 整个应用(含 WPF)偏好高性能 GPU：Windows 的 HKCU\Software\Microsoft\DirectX\UserGpuPreferences，
///      值名 = BiliDesk.exe 完整路径，数据 = "GpuPreference=2;"（2=高性能，1=节能）。
///      这是每用户、按 exe 的持久设置，不由本类自动写入；用 docs/gpu-preference.md 的可逆命令/脚本显式设置。
/// </summary>
public static class GpuPreferencePolicy
{
    public const string AdapterEnv = "BILIDESK_MPV_ADAPTER";
    public const string UserGpuPreferencesRegistryPath = @"Software\Microsoft\DirectX\UserGpuPreferences";
    public const int GpuPreferencePowerSaving = 1;
    public const int GpuPreferenceHighPerformance = 2;

    /// <summary>读环境变量里的适配器覆盖(空/空白视为未设置)。</summary>
    public static string? ReadAdapterOverride()
        => NormalizeAdapter(Environment.GetEnvironmentVariable(AdapterEnv));

    public static string? NormalizeAdapter(string? adapter)
    {
        if (string.IsNullOrWhiteSpace(adapter)) return null;
        var v = adapter!.Trim();
        return v.Length == 0 ? null : v;
    }

    /// <summary>
    /// 构造传给 MpvEngineConfig.ExtraOptions 的字典：不修改入参；无覆盖时原样复制。
    /// 有覆盖时强制 d3d11 输出上下文并指定 d3d11-adapter（mpv 0.42 gpu-next 在 Windows 的 D3D11 路径）。
    /// </summary>
    public static Dictionary<string, string> ApplyMpvAdapterOptions(IDictionary<string, string>? options, string? adapter)
    {
        var result = options != null
            ? new Dictionary<string, string>(options, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);
        var name = NormalizeAdapter(adapter);
        if (name == null) return result;
        result["gpu-api"] = "d3d11";
        result["gpu-context"] = "d3d11";
        result["d3d11-adapter"] = name;
        return result;
    }

    /// <summary>
    /// 适配器覆盖的选项被 mpv 拒绝时是否要"去掉覆盖、用默认适配器重建一次":
    /// 只看与覆盖相关的三个键(d3d11-adapter / gpu-api / gpu-context)，其它选项失败不触发回退。
    /// </summary>
    public static bool ShouldRetryWithoutAdapter(IEnumerable<string>? optionFailures)
    {
        if (optionFailures == null) return false;
        foreach (var f in optionFailures)
        {
            if (string.IsNullOrEmpty(f)) continue;
            if (f.StartsWith("d3d11-adapter", StringComparison.OrdinalIgnoreCase)
                || f.StartsWith("gpu-api", StringComparison.OrdinalIgnoreCase)
                || f.StartsWith("gpu-context", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>从 UserGpuPreferences 的数据串解析 GpuPreference 整数(1=节能, 2=高性能)；缺失返回 null。</summary>
    public static int? ParseGpuPreferenceValue(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        const string token = "GpuPreference=";
        var idx = value!.IndexOf(token, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return null;
        var p = idx + token.Length;
        var start = p;
        while (p < value.Length && value[p] >= '0' && value[p] <= '9') p++;
        if (p == start) return null;
        return int.TryParse(value.AsSpan(start, p - start), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
    }

    public static string BuildGpuPreferenceValue(int preference)
        => "GpuPreference=" + preference.ToString(CultureInfo.InvariantCulture) + ";";

    /// <summary>只读查询某个 exe 当前的 UserGpuPreferences 值；没有/读取失败返回 null。</summary>
    public static int? ReadExeGpuPreference(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return null;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(UserGpuPreferencesRegistryPath, writable: false);
            if (key == null) return null;
            return ParseGpuPreferenceValue(key.GetValue(exePath!) as string);
        }
        catch { return null; }
    }

    /// <summary>安全诊断串(只含适配器名/exe 路径/偏好数字，不含其它用户数据)。</summary>
    public static string Describe(string? exePath, string? adapterOverride, int? exeGpuPreference)
    {
        var adapter = NormalizeAdapter(adapterOverride);
        var pref = exeGpuPreference switch
        {
            1 => "节能(1)",
            2 => "高性能(2)",
            null => "未设置",
            var n => "其它(" + n.GetValueOrDefault().ToString(CultureInfo.InvariantCulture) + ")",
        };
        return $"mpv适配器覆盖={(adapter ?? "(无, 用系统默认)")} | UserGpuPreferences={pref}"
            + (string.IsNullOrEmpty(exePath) ? "" : " | exe=" + exePath);
    }

    /// <summary>启动时把当前 GPU 偏好/适配器覆盖写入 DiagnosticsState（只读，不改任何设置）。</summary>
    public static void RecordDiagnostics()
    {
        try
        {
            var exe = Environment.ProcessPath;
            DiagnosticsState.Set("GPU 偏好", Describe(exe, ReadAdapterOverride(), ReadExeGpuPreference(exe)));
        }
        catch { /* 诊断失败不影响启动 */ }
    }
}
