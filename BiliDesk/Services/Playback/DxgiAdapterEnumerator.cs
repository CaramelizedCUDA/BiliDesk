using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace BiliDesk.Services.Playback;

/// <summary>DXGI 枚举到的一块适配器(纯数据, 供选择规则单测/诊断)。</summary>
public readonly record struct GpuAdapterCandidate(
    string Name, uint VendorId, ulong DedicatedVideoMemory, bool IsSoftware);

/// <summary>
/// 通过 DXGI 1.1(CreateDXGIFactory1 → EnumAdapters1 → IDXGIAdapter1.GetDesc1)枚举本机图形适配器。
/// 不依赖第三方包; 非 Windows/无 dxgi/COM 异常等任何失败都返回空表, 上层据此保持系统默认适配器。
/// 仅用于选择 d3d11-adapter 的名称(硬件信息, 不涉及用户数据)。
/// </summary>
public static class DxgiAdapterEnumerator
{
    public const uint MicrosoftVendorId = 0x1414;
    public const uint DxgiAdapterFlagSoftware = 0x2;
    private const int MaxAdapters = 32;

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DxgiAdapterDesc1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public UIntPtr DedicatedVideoMemory;
        public UIntPtr DedicatedSystemMemory;
        public UIntPtr SharedSystemMemory;
        public Luid AdapterLuid;
        public uint Flags;
    }

    // 注意: ComImport 接口的方法按 vtable 槽位顺序声明(含继承来的占位方法); 占位方法不调用,
    // 只需各占一个槽位, 保证 EnumAdapters1(槽 13) / GetDesc1(槽 10) 的槽位对齐。
    [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDxgiFactory1
    {
        // IDXGIObject
        [PreserveSig] int SetPrivateData();
        [PreserveSig] int SetPrivateDataInterface();
        [PreserveSig] int GetPrivateData();
        [PreserveSig] int GetParent();
        // IDXGIFactory
        [PreserveSig] int EnumAdapters();
        [PreserveSig] int MakeWindowAssociation();
        [PreserveSig] int GetWindowAssociation();
        [PreserveSig] int CreateSwapChain();
        [PreserveSig] int CreateSoftwareAdapter();
        // IDXGIFactory1
        [PreserveSig] int EnumAdapters1(uint adapter, [MarshalAs(UnmanagedType.Interface)] out IDxgiAdapter1? ppAdapter);
        [PreserveSig] int IsCurrent();
    }

    [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDxgiAdapter1
    {
        // IDXGIObject
        [PreserveSig] int SetPrivateData();
        [PreserveSig] int SetPrivateDataInterface();
        [PreserveSig] int GetPrivateData();
        [PreserveSig] int GetParent();
        // IDXGIAdapter
        [PreserveSig] int EnumOutputs();
        [PreserveSig] int GetDesc();
        [PreserveSig] int CheckInterfaceSupport();
        // IDXGIAdapter1
        [PreserveSig] int GetDesc1(out DxgiAdapterDesc1 desc);
    }

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory1(ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IDxgiFactory1? factory);

    /// <summary>枚举本机 DXGI 适配器; 失败返回空表(绝不抛)。</summary>
    public static IReadOnlyList<GpuAdapterCandidate> TryEnumerate()
    {
        var result = new List<GpuAdapterCandidate>();
        if (!OperatingSystem.IsWindows()) return result;
        IDxgiFactory1? factory = null;
        try
        {
            var iid = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
            var hr = CreateDXGIFactory1(ref iid, out factory);
            if (hr < 0 || factory == null) return result;
            for (uint i = 0; i < MaxAdapters; i++)
            {
                IDxgiAdapter1? adapter = null;
                try
                {
                    var rc = factory.EnumAdapters1(i, out adapter);
                    if (rc < 0 || adapter == null) break;
                    if (adapter.GetDesc1(out var desc) < 0) continue;
                    var name = (desc.Description ?? "").TrimEnd('\0', ' ');
                    var memory = (ulong)desc.DedicatedVideoMemory.ToUInt64();
                    result.Add(new GpuAdapterCandidate(
                        name, desc.VendorId, memory, (desc.Flags & DxgiAdapterFlagSoftware) != 0));
                }
                catch
                {
                    break;
                }
                finally
                {
                    if (adapter != null) { try { Marshal.ReleaseComObject(adapter); } catch { } }
                }
            }
        }
        catch
        {
            // 枚举失败 → 空表 → 上层保持系统默认适配器
        }
        finally
        {
            if (factory != null) { try { Marshal.ReleaseComObject(factory); } catch { } }
        }
        return result;
    }
}
