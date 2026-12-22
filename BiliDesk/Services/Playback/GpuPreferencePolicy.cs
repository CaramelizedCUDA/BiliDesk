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
/// 两条路径（都不修改系统/用户设置）：
///   A) mpv 适配器覆盖（默认 = 自动优选独显）：未设/空/auto/discrete 时，枚举 DXGI 适配器，
///      过滤纯软件/微软基础渲染(vendor=0x1414)/显存为 0，排除单 GPU/无独显后选
///      DedicatedVideoMemory 最大者作为 d3d11-adapter；枚举失败/无独显/单 GPU 返回 null 保持默认。
///      BILIDESK_MPV_ADAPTER=default|off|0 强制系统默认(本机 Intel UHD，用于 A/B 对照)；
///      其它非空值按显式适配器名生效。引擎在 ExtraOptions 里加 gpu-api=d3d11 / gpu-context=d3d11 /
///      d3d11-adapter=<名>；本机 libmpv 0.42 实测三个选项均 rc=0 且可读回；若某些驱动/构建拒绝
///      其中任一项(OptionFailures 命中)，EnsureMpvEngine 会自动去掉覆盖重建一次（失败回退默认适配器）。
///   B) 整个应用(含 WPF)偏好高性能 GPU：Windows 的 HKCU\Software\Microsoft\DirectX\UserGpuPreferences，
///      值名 = BiliDesk.exe 完整路径，数据 = "GpuPreference=2;"（2=高性能，1=节能）。
///      这是每用户、按 exe 的持久设置，不由本类自动写入；用 docs/gpu-preference.md 的可逆命令/脚本显式设置。
/// </summary>
public static class GpuPreferencePolicy
{
    public const string AdapterEnv = "BILIDESK_MPV_ADAPTER";
    public const string AutoToken = "auto";
    public const string DiscreteToken = "discrete";
    public const string ForceDefaultToken = "default";
    public const string UserGpuPreferencesRegistryPath = @"Software\Microsoft\DirectX\UserGpuPreferences";
    public const int GpuPreferencePowerSaving = 1;
    public const int GpuPreferenceHighPerformance = 2;

    /// <summary>
    /// 解析当前进程要用的 mpv 适配器覆盖(默认自动优选独显):
    ///   · 未设/空/auto/discrete → SelectAutoAdapter(DXGI 枚举结果)；
    ///   · default/off/0 → null(强制系统默认，本机即 Intel UHD)；
    ///   · 其它值 → 显式适配器名原样生效。
    /// 仅在需要自动选择时才枚举 DXGI；枚举失败/异常返回空表 → null 保持默认。
    /// </summary>
    public static string? ReadAdapterOverride()
    {
        var raw = Environment.GetEnvironmentVariable(AdapterEnv);
        IReadOnlyList<GpuAdapterCandidate>? adapters = null;
        if (string.IsNullOrWhiteSpace(raw) || IsAutoToken(raw))
        {
            try { adapters = DxgiAdapterEnumerator.TryEnumerate(); }
            catch { adapters = null; }
        }
        return ResolveAdapterOverride(raw, adapters);
    }

    public static bool IsForceDefaultToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return false;
        var v = token!.Trim();
        return v == "0"
            || string.Equals(v, ForceDefaultToken, StringComparison.OrdinalIgnoreCase)
            || string.Equals(v, "off", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsAutoToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return true;
        var v = token!.Trim();
        return string.Equals(v, AutoToken, StringComparison.OrdinalIgnoreCase)
            || string.Equals(v, DiscreteToken, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 纯决策: 环境变量原文 + 已枚举适配器 → mpv 适配器覆盖(null=保持系统默认)。
    /// 显式名称不需要枚举结果; auto/default 路径的枚举结果可为 null(视为枚举失败)。
    /// </summary>
    public static string? ResolveAdapterOverride(string? envValue, IEnumerable<GpuAdapterCandidate>? adapters)
    {
        if (string.IsNullOrWhiteSpace(envValue)) return SelectAutoAdapter(adapters);
        var v = envValue!.Trim();
        if (IsForceDefaultToken(v)) return null;
        if (string.Equals(v, AutoToken, StringComparison.OrdinalIgnoreCase)
            || string.Equals(v, DiscreteToken, StringComparison.OrdinalIgnoreCase))
            return SelectAutoAdapter(adapters);
        return v;
    }

    /// <summary>
    /// 纯选择规则: 过滤纯软件(DXGI flags Software)/微软基础渲染(vendor 0x1414)/显存为 0/无名项；
    /// 过滤后不足 2 块硬件适配器(单 GPU 或无独显)返回 null 保持默认；否则选 DedicatedVideoMemory 最大者，
    /// 显存相同按名称(Ordinal)再按 VendorId 升序保证结果确定。
    /// </summary>
    public static string? SelectAutoAdapter(IEnumerable<GpuAdapterCandidate>? adapters)
    {
        if (adapters == null) return null;
        var hardware = new List<GpuAdapterCandidate>();
        foreach (var a in adapters)
        {
            if (string.IsNullOrWhiteSpace(a.Name)) continue;
            if (a.IsSoftware) continue;
            if (a.VendorId == DxgiAdapterEnumerator.MicrosoftVendorId) continue;
            if (a.DedicatedVideoMemory == 0) continue;
            hardware.Add(a);
        }
        // 单 GPU / 无独显(过滤后不足两块硬件适配器): 返回 null 保持系统默认。
        if (hardware.Count < 2) return null;
        hardware.Sort((x, y) =>
        {
            var c = y.DedicatedVideoMemory.CompareTo(x.DedicatedVideoMemory);
            if (c != 0) return c;
            c = string.CompareOrdinal(x.Name, y.Name);
            if (c != 0) return c;
            return x.VendorId.CompareTo(y.VendorId);
        });
        return hardware[0].Name;
    }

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
