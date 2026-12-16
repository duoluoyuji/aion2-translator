using System.Buffers.Binary;
using Microsoft.Win32.SafeHandles;

namespace AionTranslator.Core.Game;

/// <summary>
/// 只读取进程内存。关键点：按内存区域逐段读取 —— 游戏模块由上百个大小不一的区域拼成，
/// “整段跨区域一次读完”会失败，导致明明能读的地方读不到（历史上多次因此误判“找不到特征码”）。
/// </summary>
public sealed class ProcessMemory : IDisposable
{
    private const uint PageNoAccess = 0x01;
    private const uint PageGuard = 0x100;
    private const uint MemCommit = 0x1000;

    private SafeProcessHandle _handle;

    /// <summary>最近一次读取失败的系统错误码（5=拒绝访问，常见于反作弊回收句柄权限）。</summary>
    public int LastError { get; private set; }

    /// <summary>最近一次读取失败的地址与长度（排查“到底哪个地址读不到”）。</summary>
    public ulong LastFailedAddress { get; private set; }
    public int LastFailedLength { get; private set; }

    /// <summary>换一个进程句柄（权限被回收后重新 OpenProcess 用）。</summary>
    /// <summary>换一个进程句柄。旧句柄必须释放，否则长时间运行会泄漏内核句柄（数量一满就全盘失效，只能重启）。</summary>
    public void ReplaceHandle(SafeProcessHandle handle)
    {
        var old = _handle;
        _handle = handle;
        try { old?.Dispose(); } catch { }
    }

    public ProcessMemory(SafeProcessHandle handle) => _handle = handle;

    public bool Alive
    {
        get
        {
            try { return Win32.GetExitCodeProcess(_handle, out var code) && code == 259; }
            catch { return false; }
        }
    }

    private static bool IsAddressValid(ulong address) => address >= 0x10000 && address <= 0x7FFF_FFFF_FFFFUL;

    private bool Query(ulong address, out Win32.MemoryBasicInformation info)
    {
        info = default;
        if (!IsAddressValid(address)) return false;
        var size = (IntPtr)System.Runtime.InteropServices.Marshal.SizeOf<Win32.MemoryBasicInformation>();
        return Win32.VirtualQueryEx(_handle, (IntPtr)(long)address, out info, size) != IntPtr.Zero;
    }

    private static bool IsReadableRegion(in Win32.MemoryBasicInformation info) =>
        (info.State & MemCommit) != 0 &&
        (info.Protect & PageNoAccess) == 0 &&
        (info.Protect & PageGuard) == 0;

    /// <summary>在单个区域内读一段（长度由调用方保证不超过区域剩余长度）。</summary>
    private bool ReadWithinRegion(ulong address, Span<byte> buffer)
    {
        if (buffer.Length == 0) return false;
        var array = new byte[buffer.Length];

        // 先试 Win32 的 ReadProcessMemory
        if (Win32.ReadProcessMemory(_handle, (IntPtr)(long)address, array, array.Length, out var read) &&
            read.ToInt64() == array.Length)
        {
            array.CopyTo(buffer);
            return true;
        }
        LastError = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
        LastFailedAddress = address;
        LastFailedLength = array.Length;

        // 再试 ntdll 的 NtReadVirtualMemory（有的反作弊只挡前者）
        try
        {
            var status = Win32.NtReadVirtualMemory(_handle, (IntPtr)(long)address, array, (IntPtr)array.Length, out var read2);
            if (status == 0 && read2.ToInt64() == array.Length)
            {
                array.CopyTo(buffer);
                LastError = 0;
                return true;
            }
        }
        catch
        {
            // ntdll 调用失败就按原错误返回
        }
        return false;
    }

    /// <summary>直接读（不做区域检查）：有些页 VirtualQueryEx 报的状态和实际可读性不一致，先试再说。</summary>
    private bool TryDirectRead(ulong address, Span<byte> buffer)
    {
        if (!IsAddressValid(address) || buffer.Length == 0) return false;
        return ReadWithinRegion(address, buffer);
    }

    /// <summary>读任意长度：先直接读；失败再按区域逐段读；都失败才算失败（带重试）。</summary>
    public bool Read(ulong address, Span<byte> buffer)
    {
        if (buffer.Length == 0) return false;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (TryDirectRead(address, buffer)) return true;
            if (ReadByRegions(address, buffer)) return true;
            if (attempt < 1) Thread.Sleep(2);
        }
        return false;
    }

    /// <summary>按 4KB 小块读取（每次失败重试 2 次）：反作弊常整段拒绝、小块能读。</summary>
    public bool ReadInPieces(ulong address, Span<byte> buffer)
    {
        foreach (var size in new[] { 4096, 512, 64, 8 })
        {
            if (ReadInPiecesWithSize(address, buffer, size)) return true;
        }
        return false;
    }

    private bool ReadInPiecesWithSize(ulong address, Span<byte> buffer, int piece)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var want = Math.Min(piece, buffer.Length - offset);
            var ok = false;
            for (var attempt = 0; attempt < 3 && !ok; attempt++)
            {
                ok = ReadWithinRegion(address + (ulong)offset, buffer.Slice(offset, want));
                if (!ok) Thread.Sleep(3);
            }
            if (!ok) return false;
            offset += want;
        }
        return true;
    }

    /// <summary>
    /// 快速读取：只尝试一次、不做分块与重试。
    /// 扫描时用它——否则每次失败的读都要走 4 种分块 × 3 次重试（约 150ms），
    /// 2 秒预算只能探测十几次，根本扫不完。
    /// </summary>
    public bool FastRead(ulong address, Span<byte> buffer)
    {
        LastFailedAddress = 0;
        LastFailedLength = 0;
        return TryDirectRead(address, buffer);
    }

    private bool ReadByRegions(ulong address, Span<byte> buffer)
    {
        var offset = 0;
        var cursor = address;
        while (offset < buffer.Length)
        {
            if (!Query(cursor, out var info)) return false;
            if (!IsReadableRegion(info)) return false;
            var regionEnd = (ulong)info.BaseAddress.ToInt64() + (ulong)info.RegionSize.ToInt64();
            if (cursor >= regionEnd) return false;
            var want = (int)Math.Min((ulong)(buffer.Length - offset), regionEnd - cursor);
            if (!ReadWithinRegion(cursor, buffer.Slice(offset, want))) return false;
            offset += want;
            cursor += (ulong)want;
        }
        return true;
    }

    public bool Read(ulong address, byte[] buffer) => Read(address, buffer.AsSpan());

    public bool ReadU64(ulong address, out ulong value)
    {
        Span<byte> buffer = stackalloc byte[8];
        value = 0;
        if (!Read(address, buffer)) return false;
        value = BinaryPrimitives.ReadUInt64LittleEndian(buffer);
        return true;
    }

    public bool ReadI32(ulong address, out int value)
    {
        Span<byte> buffer = stackalloc byte[4];
        value = 0;
        if (!Read(address, buffer)) return false;
        value = BinaryPrimitives.ReadInt32LittleEndian(buffer);
        return true;
    }

    public bool IsPointer(ulong value) => value >= 0x10000 && value < 0x7FFF_FFFF_FFFFUL && (value & 7) == 0;

    /// <summary>按字节模式（支持 ?? 通配）搜索，返回绝对地址。逐区域扫描，某段读失败只跳过该段。</summary>
    public ulong? FindPattern(ulong start, ulong end, byte[] pattern, byte[] mask, int maxBytes = 512 * 1024 * 1024)
    {
        if (pattern.Length == 0) return null;
        const int chunkSize = 2 * 1024 * 1024;
        var overlap = pattern.Length - 1;
        var buffer = new byte[chunkSize + overlap];
        long scanned = 0;
        var address = start;

        while (address < end && scanned < maxBytes)
        {
            if (!Query(address, out var info)) break;
            var regionStart = (ulong)info.BaseAddress.ToInt64();
            var regionSize = (ulong)info.RegionSize.ToInt64();
            if (regionSize == 0) break;
            var regionEnd = regionStart + regionSize;

            if (IsReadableRegion(info))
            {
                var cursor = Math.Max(address, regionStart);
                while (cursor < regionEnd && scanned < maxBytes)
                {
                    var size = (int)Math.Min((ulong)chunkSize, regionEnd - cursor);
                    if (size <= 0) break;
                    if (size < pattern.Length) break;
                    var span = buffer.AsSpan(0, size);
                    if (!TryDirectRead(cursor, span) && !ReadWithinRegion(cursor, span))
                    {
                        cursor += (ulong)size;   // 这一段读失败：跳过，继续后面，别整轮放弃
                        continue;
                    }
                    for (var i = 0; i + pattern.Length <= size; i++)
                    {
                        var hit = true;
                        for (var j = 0; j < pattern.Length; j++)
                        {
                            if (mask[j] == 0) continue;
                            if (buffer[i + j] != pattern[j]) { hit = false; break; }
                        }
                        if (hit) return cursor + (ulong)i;
                    }
                    scanned += size;
                    cursor += (ulong)size;
                }
            }

            address = regionEnd;
        }
        return null;
    }

    public void Dispose() => _handle.Dispose();
}
