using System.Buffers.Binary;

namespace AionTranslator.Core.Game;

/// <summary>
/// 聊天结构定位：不依赖任何写死的偏移，靠“频道表结构”在 owner 附近搜索聊天对象。
/// 目的：换登录渠道、例行维护改了偏移时，也能自己找对位置。
/// </summary>
public static class ChatStructureLocator
{
    /// <summary>找到的聊天对象与它内部的频道表偏移。</summary>
    public sealed record Location(ulong Chat, int OwnerOffset, int TableOffset, int Score, string Note);

    private const int OwnerScanFrom = 512;
    private const int OwnerScanTo = 4096;
    private const int TableScanFrom = 24;
    private const int TableScanTo = 256;
    private const int MinScore = 40;

    /// <summary>单次扫描的探测次数上限与时间上限：读不到时不能一直硬扫，否则界面会卡死。</summary>
    private const int MaxProbes = 20000;
    private static readonly TimeSpan ScanBudget = TimeSpan.FromSeconds(15);

    /// <summary>在 owner 对象附近扫描“像频道表”的数据块，返回得分最高的候选。</summary>
    /// <summary>最近一次扫描里得分最高的几个候选（诊断用）。</summary>
    public static string TopCandidates { get; private set; } = "";
    /// <summary>最近一次探测看到的频道表前 48 字节（诊断用）。</summary>
    public static string LastTableHex { get; private set; } = "";

    public static Location? Find(ProcessMemory memory, ulong owner, IReadOnlyList<int>? tableOffsetHints = null)
    {
        var found = new List<(int Score, int OwnerOff, int TableOff, string Note)>();
        var probes = 0;
        var deadline = DateTime.UtcNow + ScanBudget;

        string Summarize() => found.Count == 0
            ? "扫描预算用尽（读取受限），已探测 " + probes + " 次"
            : string.Join(" | ", found.OrderByDescending(x => x.Score).Take(5)
                .Select(x => "score=" + x.Score + " owner+" + x.OwnerOff + " table+" + x.TableOff + " [" + x.Note + "]"));
        // 先试“已知/上次命中”的偏移（快，命中就直接返回，不扫全表）
        // 已实测过的偏移对：先试这些（含 2026-12 客户端实测的 owner+1240）
        foreach (var (ownerOff, tableOff) in new[] { (1240, 48), (1208, 48), (1224, 48) })
        {
            var hit = QuickProbe(memory, owner, ownerOff, tableOff);
            if (hit is not null) return hit;
        }

        Location? best = null;
        var table = new byte[80];

        var tableOffsets = tableOffsetHints is { Count: > 0 }
            ? tableOffsetHints.ToList()
            : Enumerable.Range(TableScanFrom / 4, (TableScanTo - TableScanFrom) / 4 + 1).Select(x => x * 4).ToList();

        // 先扫“最可能”的窄窗口（已实测偏移附近），再退回宽范围；每段都受预算限制
        foreach (var (from, to) in new[] { (1100, 1420), (OwnerScanFrom, OwnerScanTo) })
        for (var ownerOffset = from; ownerOffset <= to; ownerOffset += 8)
        {
            probes++;
            if (probes > MaxProbes || DateTime.UtcNow > deadline)
            {
                TopCandidates = Summarize();
                return null;
            }
            Span<byte> ptrBuf = stackalloc byte[8];
            if (!memory.ReadU64(owner + (ulong)ownerOffset, out var chat)) continue;
            if (!memory.IsPointer(chat) || (chat & 7) != 0) continue;

            foreach (var tableOffset in tableOffsets)
            {
                if (!memory.Read(chat + (ulong)tableOffset, table)) continue;
                var score = ScoreTable(memory, table, out var note);
                if (score <= 0) continue;
                found.Add((score, ownerOffset, tableOffset, note));
                if (best is null || score > best.Score)
                    best = new Location(chat, ownerOffset, tableOffset, score, note);
            }
        }

        TopCandidates = Summarize();
        if (best is not null && best.Score >= MinScore) return best;      // 强候选
        if (best is not null && best.Score >= 25) return best;            // 弱候选（表头正常、条目读不到）
        return null;
    }

    /// <summary>直接检验一对已知偏移（owner+ownerOffset 取指针，chat+tableOffset 当频道表）。</summary>
    /// <summary>
    /// 轻量探测：只对 3 组已知偏移各读一次，绝不扫描。
    /// 依据：实测这份客户端上“少量读”能成功，“成百上千次的突发扫描”会触发限制，导致之后全部读失败。
    /// </summary>
    public static Location? LightProbe(ProcessMemory memory, ulong owner)
    {
        var found = new List<string>();
        foreach (var (ownerOff, tableOff) in new[] { (1240, 48), (1224, 48), (1256, 48), (1208, 48), (1272, 48), (1192, 48), (1288, 48), (1304, 48) })
        {
            if (!memory.ReadU64(owner + (ulong)ownerOff, out var chat))
            {
                found.Add("+" + ownerOff + " 读指针失败(err=" + memory.LastError + ")");
                continue;
            }
            if (!memory.IsPointer(chat)) { found.Add("+" + ownerOff + " 非指针"); continue; }
            var table = new byte[80];
            if (!memory.Read(chat + (ulong)tableOff, table))
            {
                found.Add("+" + ownerOff + " 表读取失败(err=" + memory.LastError + ")");
                continue;
            }
            var score = ScoreTable(memory, table, out var why);
            if (score >= 20)
            {
                LastTableHex = Convert.ToHexString(table.AsSpan(0, 48));
                return new Location(chat, ownerOff, tableOff, score, why);
            }
            if (found.Count == 0) LastTableHex = Convert.ToHexString(table.AsSpan(0, 48));
            found.Add("+" + ownerOff + " score=" + score + " " + why);
        }
        TopCandidates = string.Join(" | ", found);
        return null;
    }

    /// <summary>对外的单点探测（供“耐心重试已知偏移”使用）。</summary>
    public static Location? QuickProbeFor(ProcessMemory memory, ulong owner, int ownerOffset, int tableOffset)
        => QuickProbe(memory, owner, ownerOffset, tableOffset);

    /// <summary>
    /// 耐心重试几组“已实测偏移”：反作弊会间歇拒绝读取，单次失败不代表偏移不对。
    /// 每次用快速读取（单次尝试），共 attempts 轮；命中即返回。
    /// </summary>
    public static Location? TryHintPairs(ProcessMemory memory, ulong owner, int attempts = 200, int delayMs = 10)
    {
        var pairs = new[] { (1240, 48), (1208, 48), (1224, 48), (1256, 48), (1272, 48) };
        for (var round = 0; round < attempts; round++)
        {
            foreach (var (ownerOff, tableOff) in pairs)
            {
                if (memory.Read(owner + (ulong)ownerOff, stackalloc byte[8]))
                {
                    // 指针读到了，再用普通读取复核一次
                    var hit = QuickProbe(memory, owner, ownerOff, tableOff);
                    if (hit is not null) return hit;
                }
            }
            Thread.Sleep(delayMs);
        }
        return null;
    }

    private static Location? QuickProbe(ProcessMemory memory, ulong owner, int ownerOffset, int tableOffset)
    {
        if (!memory.ReadU64(owner + (ulong)ownerOffset, out var chat)) return null;
        if (!memory.IsPointer(chat) || (chat & 7) != 0) return null;
        var table = new byte[80];
        if (!memory.Read(chat + (ulong)tableOffset, table)) return null;
        var score = ScoreTable(memory, table, out var note);
        if (score <= 0 || score < MinScore) return null;
        return new Location(chat, ownerOffset, tableOffset, score, note);
    }

    public readonly record struct ChannelEntry(byte Code, ulong Address, int Used, int Capacity);

    /// <summary>
    /// 解析频道表：逐个尝试条目布局（每条 24/32/40 字节、字段位置若干种），
    /// 取“解出的频道最合法”的一种。条目数/removed/标签页等字段不作为硬条件。
    /// </summary>
    public static bool TryParseChannels(ProcessMemory memory, byte[] table, out List<ChannelEntry> channels, out string note)
    {
        channels = new List<ChannelEntry>();
        note = "";
        var entriesPtr = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(table);
        var maskPtr = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(table.AsSpan(32));
        var used = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(table.AsSpan(8));
        var capacity = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(table.AsSpan(12));

        if (used < 1 || used > 128) { note = "used 越界 " + used; return false; }
        if (capacity < used || capacity > 4096) { note = "capacity 异常 " + capacity; return false; }
        if (!memory.IsPointer(entriesPtr)) { note = "条目指针无效 0x" + entriesPtr.ToString("X"); return false; }

        var maskBytes = (used + 7) / 8;
        var mask = new byte[Math.Max(1, maskBytes)];
        for (var i = 0; i < mask.Length; i++) mask[i] = 0xFF;
        if (memory.IsPointer(maskPtr))
        {
            var readMask = new byte[maskBytes];
            if (memory.Read(maskPtr, readMask)) readMask.CopyTo(mask, 0);
        }
        else if (maskPtr == 0 && maskBytes <= 16)
        {
            table.AsSpan(16, maskBytes).CopyTo(mask);
        }

        var layouts = new (string Name, int Stride, int CodeOff, int AddrOff, int UsedOff, int CapOff)[]
        {
            ("32/0/8/16/20", 32, 0, 8, 16, 20),
            ("32/0/16/8/12", 32, 0, 16, 8, 12),
            ("24/0/8/16/20", 24, 0, 8, 16, 20),
            ("40/0/8/16/20", 40, 0, 8, 16, 20),
        };

        var best = new List<ChannelEntry>();
        var bestName = "";
        foreach (var (name, stride, codeOff, addrOff, usedOff, capOff) in layouts)
        {
            var buf = new byte[used * stride];
            if (!memory.Read(entriesPtr, buf)) continue;
            var list = new List<ChannelEntry>();
            if (codeOff + 1 > stride || addrOff + 8 > stride || usedOff + 4 > stride || capOff + 4 > stride) continue;
            for (var i = 0; i < used; i++)
            {
                if ((mask[i / 8] & (1 << (i % 8))) == 0) continue;
                var e = buf.AsSpan(i * stride, stride);
                var code = e[codeOff];
                var address = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(e.Slice(addrOff, 8));
                var recUsed = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(e.Slice(usedOff, 4));
                var recCap = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(e.Slice(capOff, 4));
                if (code < 1 || code > 23) continue;                       // 这条不像频道，跳过
                if (list.Any(x => x.Code == code)) continue;               // 重复频道，跳过
                if (recUsed < 0 || recUsed > recCap || recCap > 8192) continue;
                if (recCap > 0 && !memory.IsPointer(address)) continue;
                list.Add(new ChannelEntry(code, address, recUsed, recCap));
            }
            if (list.Count > best.Count) { best = list; bestName = name; }
        }

        if (best.Count == 0) { note = "没有一种条目布局能解出频道（used=" + used + " cap=" + capacity + "）"; return false; }
        channels = best;
        note = "used=" + used + " cap=" + capacity + " 频道数=" + best.Count + " 非空=" + best.Count(c => c.Capacity > 0) + " 布局=" + bestName;
        return true;
    }

    /// <summary>给一张 80 字节的“频道表”打分：结构越像聊天频道表分越高。</summary>
    public static int ScoreTable(ProcessMemory memory, ReadOnlySpan<byte> table, out string note)
    {
        note = "";
        var entriesPtr = BinaryPrimitives.ReadUInt64LittleEndian(table);
        var maskPtr = BinaryPrimitives.ReadUInt64LittleEndian(table.Slice(32));
        var used = BinaryPrimitives.ReadInt32LittleEndian(table.Slice(8));
        var capacity = BinaryPrimitives.ReadInt32LittleEndian(table.Slice(12));
        var entriesCount = BinaryPrimitives.ReadInt32LittleEndian(table.Slice(40));
        var entriesCapacity = BinaryPrimitives.ReadInt32LittleEndian(table.Slice(44));
        var removed = BinaryPrimitives.ReadInt32LittleEndian(table.Slice(52));

        // 放宽判据：不同客户端把 entriesCount/entriesCapacity/removed 的位置挪过，
        // 这几个字段“看起来不对”不再直接判死，只影响加分；表头（used/cap/条目指针/掩码）才是硬条件。
        if (used < 1 || used > 128) return 0;
        if (capacity < used || capacity > 4096) return 0;
        if (entriesPtr == 0 && used > 0) return 0;
        if (!memory.IsPointer(entriesPtr)) { note = "used=" + used + " cap=" + capacity + "（条目指针无效，弱候选）"; return 22; }

        var headBonus = 0;
        if (entriesCount == used) headBonus += 6;
        if (entriesCapacity >= entriesCount && entriesCapacity <= 4096) headBonus += 3;
        if (removed >= 0 && removed <= used) headBonus += 2;

        // 掩码字段位置各客户端不一致：指针就跟着读、为 0 就用内联、其它情况一律当作“全部频道存在”，
        // 不再因为掩码形态陌生就直接判死（真伪交给后续解析记录去验证）。
        var maskBytes = (used + 7) / 8;
        var mask = new byte[Math.Max(1, maskBytes)];
        for (var i = 0; i < mask.Length; i++) mask[i] = 0xFF;

        if (memory.IsPointer(maskPtr))
        {
            var readMask = new byte[maskBytes];
            if (memory.Read(maskPtr, readMask)) readMask.CopyTo(mask, 0);
        }
        else if (maskPtr == 0 && maskBytes <= 16)
        {
            table.Slice(16, maskBytes).CopyTo(mask);
        }

        // 条目数组的“每条多少字节 + 字段位置”在不同客户端会变：逐个布局试，取最像的一种。
        var layouts = new (string Name, int Stride, int CodeOff, int AddrOff, int UsedOff, int CapOff)[]
        {
            ("32/0/8/16/20", 32, 0, 8, 16, 20),
            ("32/0/8/12/16", 32, 0, 16, 8, 12),
            ("24/0/8/16/20", 24, 0, 8, 16, 20),
            ("40/0/8/16/20", 40, 0, 8, 16, 20),
            ("32/0/16/8/12", 32, 0, 16, 8, 12),
        };

        var bestScore = -1;
        var bestNote = "";
        var bestLayout = "";

        foreach (var (name, stride, codeOff, addrOff, usedOff, capOff) in layouts)
        {
            var entries = new byte[used * stride];
            if (!memory.Read(entriesPtr, entries)) continue;

            var validCodes = 0;
            var nonEmpty = 0;
            var withRecords = 0;
            var bad = 0;

            for (var i = 0; i < used; i++)
            {
                if ((mask[i / 8] & (1 << (i % 8))) == 0) continue;
                var entry = entries.AsSpan(i * stride, stride);
                if (codeOff + 1 > stride || addrOff + 8 > stride || usedOff + 4 > stride || capOff + 4 > stride) { bad++; continue; }

                var code = entry[codeOff];
                var address = BinaryPrimitives.ReadUInt64LittleEndian(entry.Slice(addrOff, 8));
                var recUsed = BinaryPrimitives.ReadInt32LittleEndian(entry.Slice(usedOff, 4));
                var recCapacity = BinaryPrimitives.ReadInt32LittleEndian(entry.Slice(capOff, 4));

                if (code < 1 || code > 23) { bad++; continue; }
                if (recUsed < 0 || recUsed > recCapacity || recCapacity > 8192) { bad++; continue; }
                validCodes++;
                if (recCapacity > 0 && memory.IsPointer(address))
                {
                    nonEmpty++;
                    if (recUsed > 0) withRecords++;
                }
            }

            var score = validCodes * 2 + nonEmpty * 10 + withRecords * 8 + (used <= 32 ? 4 : 0) + headBonus;
            if (validCodes >= 3 && score > bestScore)
            {
                bestScore = score;
                bestNote = "used=" + used + " cap=" + capacity + " validCodes=" + validCodes +
                           " nonEmpty=" + nonEmpty + " withRecords=" + withRecords + " 条目布局=" + name;
                bestLayout = name;
            }
            else if (bad > 0 && validCodes == 0 && bestScore < 0)
            {
                bestNote = "used=" + used + " cap=" + capacity + "（条目字段对不上任何布局）";
            }
        }

        if (bestScore >= 0)
        {
            note = bestNote;
            return bestScore;
        }

        // 一个条目都没解出来：仍给一个“弱候选”分，交给后续读记录去验证，不再直接判死
        note = bestNote.Length > 0 ? bestNote : ("used=" + used + " cap=" + capacity + "（条目解析失败，弱候选）");
        return 18;
    }
}
