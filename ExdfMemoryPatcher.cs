using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;

namespace XivWorldGrouping
{
    internal sealed class WorldRowStatus
    {
        public WorldPatchRule Rule { get; }
        public byte CurrentDataCenter { get; set; }
        public byte CurrentLogicalDataCenter { get; set; }
        public bool IsPatched =>
            CurrentDataCenter == Rule.TargetDataCenter &&
            CurrentLogicalDataCenter == Rule.TargetLogicalDataCenter;
        public string Note { get; set; } = "";

        public WorldRowStatus(WorldPatchRule rule)
        {
            Rule = rule;
        }
    }

    internal sealed class ExdfPatchResult
    {
        public int MatchedPages { get; set; }
        public int UpdatedRows { get; set; }
        public int AlreadyMatchedRows { get; set; }
        public int MismatchedRows { get; set; }
        public int FailedRows { get; set; }
        public List<WorldRowStatus> RowStatuses { get; } = new List<WorldRowStatus>();
        public string Summary { get; set; } = "";
    }

    internal static class ExdfMemoryPatcher
    {
        // "EXDF" + Version(0x0002) + Reserved(0x0000)
        private static readonly byte[] ExdfMagic = { 0x45, 0x58, 0x44, 0x46, 0x00, 0x02, 0x00, 0x00 };
        private const ulong ExdfMagicUInt64 = 0x0000020046445845UL;

        // World.exd 行内定长字段偏移
        private const int InternalNameOffset = 0;
        private const int DisplayNameOffset = 4;
        private const int DataCenterOffset = 8;
        private const int LogicalDataCenterOffset = 9;
        private const int UserTypeOffset = 10;
        private const int Unknown11Offset = 11;
        private const int RegionOffset = 12;
        private const int PackedBool13Offset = 13;

        private const int HeaderSize = 0x20;
        private const int RowHeaderSize = 6;

        public static ExdfPatchResult ScanAndPatch(
            int processId,
            IReadOnlyList<WorldPatchRule> rules)
        {
            return ScanAndPatch(processId, rules, out _, stopOnFirstMatch: false);
        }

        public static ExdfPatchResult ScanAndPatch(
            int processId,
            IReadOnlyList<WorldPatchRule> rules,
            out List<IntPtr> pageAddresses,
            bool stopOnFirstMatch)
        {
            using var mem = new ProcessMemoryAccessor(processId);
            var regions = mem.EnumeratePrivateReadableRegions();
            var pages = FindWorldExdfPages(mem, regions, stopOnFirstMatch);
            pageAddresses = new List<IntPtr>(pages.Count);
            foreach (var page in pages)
            {
                pageAddresses.Add(page.BaseAddress);
            }
            return ApplyRulesToPages(mem, pages, rules);
        }

        public static ExdfPatchResult? TryPatchKnownPages(
            ProcessMemoryAccessor mem,
            IReadOnlyList<IntPtr> pageAddresses,
            IReadOnlyList<WorldPatchRule> rules)
        {
            if (pageAddresses.Count == 0)
            {
                return null;
            }

            var pages = new List<ParsedExdfPage>(pageAddresses.Count);
            foreach (IntPtr addr in pageAddresses)
            {
                TryCollectExdfPage(mem, addr, pages);
            }

            return pages.Count > 0 ? ApplyRulesToPages(mem, pages, rules) : null;
        }

        public static ExdfPatchResult? TryPatchResourceHandle(
            ProcessMemoryAccessor mem,
            IntPtr resourceHandleAddr,
            IReadOnlyList<WorldPatchRule> rules,
            out List<IntPtr> pageAddresses)
        {
            pageAddresses = new List<IntPtr>();
            if (resourceHandleAddr == IntPtr.Zero)
            {
                return null;
            }

            // 在 ResourceHandle 结构体前 0x200 字节内扫描指向 EXDF\x00\x02 的一级与二级数据指针，避免硬编码结构体偏移
            byte[]? handleBytes = mem.ReadBytes(resourceHandleAddr, 0x200);
            if (handleBytes == null)
            {
                return null;
            }

            var pages = new List<ParsedExdfPage>();
            var seen = new HashSet<long>();
            var firstLevelPtrs = new List<IntPtr>();

            for (int off = 0; off <= handleBytes.Length - 8; off += 8)
            {
                long ptrVal = BitConverter.ToInt64(handleBytes, off);
                if (ptrVal <= 0x10000 || ptrVal >= 0x7FFFFFFFFFFF || !seen.Add(ptrVal))
                {
                    continue;
                }

                IntPtr candidate = (IntPtr)ptrVal;
                firstLevelPtrs.Add(candidate);
                TryCollectExdfPage(mem, candidate, pages);
            }

            if (pages.Count == 0)
            {
                foreach (IntPtr ptr in firstLevelPtrs)
                {
                    byte[]? innerBytes = mem.ReadBytes(ptr, 0x100);
                    if (innerBytes == null)
                    {
                        continue;
                    }

                    for (int off = 0; off <= innerBytes.Length - 8; off += 8)
                    {
                        long ptrVal = BitConverter.ToInt64(innerBytes, off);
                        if (ptrVal <= 0x10000 || ptrVal >= 0x7FFFFFFFFFFF || !seen.Add(ptrVal))
                        {
                            continue;
                        }

                        TryCollectExdfPage(mem, (IntPtr)ptrVal, pages);
                    }
                }
            }

            if (pages.Count == 0)
            {
                return null;
            }

            foreach (var page in pages)
            {
                pageAddresses.Add(page.BaseAddress);
            }
            return ApplyRulesToPages(mem, pages, rules);
        }

        private static void TryCollectExdfPage(ProcessMemoryAccessor mem, IntPtr candidate, List<ParsedExdfPage> pages)
        {
            byte[]? header = mem.ReadBytes(candidate, HeaderSize);
            if (header == null || !HasExdfMagic(header, 0))
            {
                return;
            }

            uint indexSize = ReadUInt32BE(header, 8);
            uint dataSize = ReadUInt32BE(header, 12);
            if (indexSize < 800 || indexSize > 200_000 || (indexSize % 8) != 0 || dataSize < 2048 || dataSize > 8_000_000)
            {
                return;
            }

            int totalSize = (int)(HeaderSize + indexSize + dataSize);
            byte[]? pageSlice = mem.ReadBytes(candidate, totalSize);
            if (pageSlice == null)
            {
                return;
            }

            var page = TryBuildExdfPage(candidate, pageSlice, 0, totalSize);
            if (page != null)
            {
                pages.Add(page);
            }
        }

        private static ExdfPatchResult ApplyRulesToPages(
            ProcessMemoryAccessor mem,
            List<ParsedExdfPage> pages,
            IReadOnlyList<WorldPatchRule> rules)
        {
            var result = new ExdfPatchResult();
            result.MatchedPages = pages.Count;

            if (pages.Count == 0)
            {
                result.Summary = "未在游戏进程内存中找到 World EXDF 数据页（请确认已进入游戏或登录界面）。";
                return result;
            }

            var primaryPage = pages[0];
            foreach (var rule in rules)
            {
                var status = new WorldRowStatus(rule);
                if (!primaryPage.RowOffsets.TryGetValue(rule.RowId, out int rowOffset))
                {
                    status.Note = "未找到 RowId，跳过";
                    result.MismatchedRows++;
                    result.RowStatuses.Add(status);
                    continue;
                }

                int fixedStart = rowOffset + RowHeaderSize;
                if (fixedStart + primaryPage.FixedDataSize > primaryPage.Data.Length)
                {
                    status.Note = "行边界越界，跳过";
                    result.MismatchedRows++;
                    result.RowStatuses.Add(status);
                    continue;
                }

                byte currentDc = primaryPage.Data[fixedStart + DataCenterOffset];
                byte currentLdc = primaryPage.Data[fixedStart + LogicalDataCenterOffset];
                status.CurrentDataCenter = currentDc;
                status.CurrentLogicalDataCenter = currentLdc;

                if (!VerifyStaticColumns(primaryPage.Data, fixedStart, primaryPage.FixedDataSize, rule))
                {
                    status.Note = "数据已变更，已跳过";
                    result.MismatchedRows++;
                    result.RowStatuses.Add(status);
                    continue;
                }

                if (currentDc == rule.TargetDataCenter && currentLdc == rule.TargetLogicalDataCenter)
                {
                    status.Note = "已生效";
                    result.AlreadyMatchedRows++;
                    result.RowStatuses.Add(status);
                    continue;
                }

                if (currentDc != rule.ExpectedDataCenter || currentLdc != rule.ExpectedLogicalDataCenter)
                {
                    status.Note = "原值不匹配，已跳过";
                    result.MismatchedRows++;
                    result.RowStatuses.Add(status);
                    continue;
                }

                bool allPagesOk = true;
                bool anyUpdated = false;
                string? lastError = null;

                foreach (var page in pages)
                {
                    if (!page.RowOffsets.TryGetValue(rule.RowId, out int pRowOffset))
                    {
                        continue;
                    }

                    int pFixedStart = pRowOffset + RowHeaderSize;
                    if (!VerifyStaticColumns(page.Data, pFixedStart, page.FixedDataSize, rule))
                    {
                        continue;
                    }

                    byte pDc = page.Data[pFixedStart + DataCenterOffset];
                    byte pLdc = page.Data[pFixedStart + LogicalDataCenterOffset];
                    if (pDc != rule.ExpectedDataCenter || pLdc != rule.ExpectedLogicalDataCenter)
                    {
                        continue;
                    }

                    IntPtr targetAddr = IntPtr.Add(page.BaseAddress, pFixedStart + DataCenterOffset);
                    if (mem.WriteBytes(targetAddr, new[] { rule.TargetDataCenter, rule.TargetLogicalDataCenter }, out string? err))
                    {
                        anyUpdated = true;
                        status.CurrentDataCenter = rule.TargetDataCenter;
                        status.CurrentLogicalDataCenter = rule.TargetLogicalDataCenter;
                    }
                    else
                    {
                        allPagesOk = false;
                        lastError = err;
                    }
                }

                if (!allPagesOk)
                {
                    status.Note = $"写入失败: {lastError}";
                    result.FailedRows++;
                }
                else if (anyUpdated)
                {
                    status.Note = "已修补";
                    result.UpdatedRows++;
                }
                else
                {
                    status.Note = "未匹配到可写入页面，已跳过";
                    result.MismatchedRows++;
                }

                result.RowStatuses.Add(status);
            }

            result.Summary = BuildOperationSummary(result);
            return result;
        }

        private static string BuildOperationSummary(ExdfPatchResult result)
        {
            var parts = new List<string>();
            if (result.UpdatedRows > 0)
            {
                parts.Add($"已应用 {result.UpdatedRows} 项");
            }
            if (result.AlreadyMatchedRows > 0)
            {
                parts.Add($"已生效 {result.AlreadyMatchedRows} 项");
            }
            if (result.MismatchedRows > 0)
            {
                parts.Add($"跳过 {result.MismatchedRows} 项");
            }
            if (result.FailedRows > 0)
            {
                parts.Add($"失败 {result.FailedRows} 项");
            }
            return parts.Count > 0 ? string.Join(" · ", parts) : "无变更";
        }

        public static ExdfPatchResult InspectOnly(int processId, IReadOnlyList<WorldPatchRule> rules)
        {
            var result = new ExdfPatchResult();
            using var mem = new ProcessMemoryAccessor(processId);
            var regions = mem.EnumeratePrivateReadableRegions();

            var pages = FindWorldExdfPages(mem, regions);
            result.MatchedPages = pages.Count;

            if (pages.Count == 0)
            {
                result.Summary = "未在游戏进程内存中找到 World EXDF 数据页。";
                return result;
            }

            var primaryPage = pages[0];
            foreach (var rule in rules)
            {
                var status = new WorldRowStatus(rule);
                if (!primaryPage.RowOffsets.TryGetValue(rule.RowId, out int rowOffset))
                {
                    status.Note = "未找到 RowId";
                    result.MismatchedRows++;
                    result.RowStatuses.Add(status);
                    continue;
                }

                int fixedStart = rowOffset + RowHeaderSize;
                if (fixedStart + primaryPage.FixedDataSize > primaryPage.Data.Length)
                {
                    status.Note = "行边界越界";
                    result.MismatchedRows++;
                    result.RowStatuses.Add(status);
                    continue;
                }

                status.CurrentDataCenter = primaryPage.Data[fixedStart + DataCenterOffset];
                status.CurrentLogicalDataCenter = primaryPage.Data[fixedStart + LogicalDataCenterOffset];

                if (!VerifyStaticColumns(primaryPage.Data, fixedStart, primaryPage.FixedDataSize, rule))
                {
                    status.Note = "数据已变更";
                    result.MismatchedRows++;
                }
                else if (status.IsPatched)
                {
                    status.Note = "已生效";
                    result.AlreadyMatchedRows++;
                }
                else if (status.CurrentDataCenter == rule.ExpectedDataCenter &&
                         status.CurrentLogicalDataCenter == rule.ExpectedLogicalDataCenter)
                {
                    status.Note = "未应用";
                }
                else
                {
                    status.Note = "数值异常";
                    result.MismatchedRows++;
                }

                result.RowStatuses.Add(status);
            }

            var summaryParts = new List<string>();
            if (result.AlreadyMatchedRows > 0)
            {
                summaryParts.Add($"已生效 {result.AlreadyMatchedRows} 行");
            }
            if (result.MismatchedRows > 0)
            {
                summaryParts.Add($"不匹配 {result.MismatchedRows} 行");
            }
            result.Summary = summaryParts.Count > 0 ? string.Join(" · ", summaryParts) : "待修补";
            return result;
        }

        private static bool VerifyStaticColumns(
            byte[] pageData,
            int fixedStart,
            int fixedDataSize,
            WorldPatchRule rule)
        {
            if (fixedStart + fixedDataSize > pageData.Length)
            {
                return false;
            }

            if (!VerifyStringAt(pageData, fixedStart, fixedDataSize, InternalNameOffset, rule.InternalName))
            {
                return false;
            }

            if (!VerifyStringAt(pageData, fixedStart, fixedDataSize, DisplayNameOffset, rule.DisplayName))
            {
                return false;
            }

            if (pageData[fixedStart + UserTypeOffset] != rule.ExpectedUserType)
            {
                return false;
            }

            if (pageData[fixedStart + Unknown11Offset] != rule.ExpectedUnknown11)
            {
                return false;
            }

            if (pageData[fixedStart + RegionOffset] != rule.ExpectedRegion)
            {
                return false;
            }

            return (pageData[fixedStart + PackedBool13Offset] & 0x03) == (rule.ExpectedPackedBool13 & 0x03);
        }

        private sealed class ParsedExdfPage
        {
            public IntPtr BaseAddress { get; }
            public byte[] Data { get; }
            public int FixedDataSize { get; }
            public Dictionary<uint, int> RowOffsets { get; }

            public ParsedExdfPage(IntPtr baseAddress, byte[] data, int fixedDataSize, Dictionary<uint, int> rowOffsets)
            {
                BaseAddress = baseAddress;
                Data = data;
                FixedDataSize = fixedDataSize;
                RowOffsets = rowOffsets;
            }
        }

        private static List<ParsedExdfPage> FindWorldExdfPages(
            ProcessMemoryAccessor mem,
            List<(IntPtr BaseAddress, long Size)> regions,
            bool stopOnFirstMatch = false)
        {
            // World.exd 约 20KB，优先扫描中小块私有堆内存，命中后可提前中止
            regions.Sort((a, b) => a.Size.CompareTo(b.Size));

            const int chunkSize = 4 * 1024 * 1024;
            const int overlap = HeaderSize - 4;
            var bag = new ConcurrentBag<ParsedExdfPage>();
            var options = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Max(2, Math.Min(Environment.ProcessorCount, 8))
            };

            Parallel.ForEach(
                regions,
                options,
                () => new byte[chunkSize + overlap],
                (region, loopState, buffer) =>
                {
                    if (stopOnFirstMatch && !bag.IsEmpty)
                    {
                        loopState.Stop();
                        return buffer;
                    }

                    long baseLong = region.BaseAddress.ToInt64();
                    long totalRegionSize = region.Size;
                    long offset = 0;

                    while (offset < totalRegionSize)
                    {
                        if (stopOnFirstMatch && !bag.IsEmpty)
                        {
                            loopState.Stop();
                            break;
                        }

                        int readLen = (int)Math.Min(chunkSize + overlap, totalRegionSize - offset);
                        if (readLen < HeaderSize)
                        {
                            break;
                        }

                        if (mem.TryReadBytes((IntPtr)(baseLong + offset), buffer, readLen))
                        {
                            ScanBufferForExdfPages(
                                (IntPtr)(baseLong + offset),
                                buffer,
                                readLen,
                                mem,
                                bag);
                            if (stopOnFirstMatch && !bag.IsEmpty)
                            {
                                loopState.Stop();
                                break;
                            }
                        }

                        if (offset + readLen >= totalRegionSize)
                        {
                            break;
                        }
                        offset += chunkSize;
                    }

                    return buffer;
                },
                _ => { });

            return new List<ParsedExdfPage>(bag);
        }

        private static unsafe void ScanBufferForExdfPages(
            IntPtr chunkBaseAddr,
            byte[] buffer,
            int validLength,
            ProcessMemoryAccessor mem,
            ConcurrentBag<ParsedExdfPage> results)
        {
            int limit = validLength - HeaderSize;
            fixed (byte* pBuf = buffer)
            {
                for (int pos = 0; pos <= limit; pos += 4)
                {
                    if (*(ulong*)(pBuf + pos) != ExdfMagicUInt64)
                    {
                        continue;
                    }

                    uint indexSize = ReadUInt32BE(buffer, pos + 8);
                    uint dataSize = ReadUInt32BE(buffer, pos + 12);

                    if (indexSize < 800 || indexSize > 200_000 || (indexSize % 8) != 0)
                    {
                        continue;
                    }
                    if (dataSize < 2048 || dataSize > 8_000_000)
                    {
                        continue;
                    }

                    long totalSize = HeaderSize + (long)indexSize + dataSize;
                    if (totalSize > int.MaxValue)
                    {
                        continue;
                    }

                    IntPtr pageAddr = IntPtr.Add(chunkBaseAddr, pos);
                    byte[]? pageSlice;
                    if (pos + totalSize <= validLength)
                    {
                        pageSlice = new byte[totalSize];
                        Buffer.BlockCopy(buffer, pos, pageSlice, 0, (int)totalSize);
                    }
                    else
                    {
                        // 跨 4MB 分块边界时直接按完整页大小补读一次
                        pageSlice = mem.ReadBytes(pageAddr, (int)totalSize);
                        if (pageSlice == null)
                        {
                            continue;
                        }
                    }

                    var page = TryBuildExdfPage(pageAddr, pageSlice, 0, (int)totalSize);
                    if (page != null)
                    {
                        results.Add(page);
                    }
                }
            }
        }

        private static ParsedExdfPage? TryBuildExdfPage(IntPtr baseAddr, byte[] pageSlice, int baseOffset, int totalSize)
        {
            uint indexSize = ReadUInt32BE(pageSlice, baseOffset + 8);
            var rowOffsets = ParseIndexTable(pageSlice, baseOffset, (int)indexSize, totalSize);
            if (!rowOffsets.TryGetValue(0, out int row0Offset) ||
                !rowOffsets.TryGetValue(168, out int row168Offset))
            {
                return null;
            }

            int fixedDataSize = DetectFixedDataSize(pageSlice, row0Offset, row168Offset);
            return fixedDataSize > 0
                ? new ParsedExdfPage(baseAddr, pageSlice, fixedDataSize, rowOffsets)
                : null;
        }

        private static Dictionary<uint, int> ParseIndexTable(byte[] buffer, int baseOffset, int indexSize, int totalSize)
        {
            int count = indexSize / 8;
            var dict = new Dictionary<uint, int>(count);
            int tableStart = baseOffset + HeaderSize;

            for (int i = 0; i < count; i++)
            {
                int entry = tableStart + i * 8;
                uint rowId = ReadUInt32BE(buffer, entry);
                uint dataOffset = ReadUInt32BE(buffer, entry + 4);
                if (dataOffset >= HeaderSize + indexSize && dataOffset + RowHeaderSize + 14 <= totalSize)
                {
                    dict[rowId] = (int)dataOffset;
                }
            }

            return dict;
        }

        private static int DetectFixedDataSize(byte[] pageData, int row0Offset, int row168Offset)
        {
            int[] candidateSizes = { 16, 14, 18, 20 };
            foreach (int candidate in candidateSizes)
            {
                if (VerifyStringAt(pageData, row0Offset + RowHeaderSize, candidate, InternalNameOffset, "crossworld") &&
                    VerifyStringAt(pageData, row168Offset + RowHeaderSize, candidate, InternalNameOffset, "Namazu"))
                {
                    return candidate;
                }
            }
            return -1;
        }

        private static bool VerifyStringAt(
            byte[] pageData,
            int fixedStart,
            int fixedDataSize,
            int fieldOffset,
            string expectedText)
        {
            if (fixedStart + fixedDataSize > pageData.Length)
            {
                return false;
            }

            int strRelOffset = (int)ReadUInt32BE(pageData, fixedStart + fieldOffset);
            if (strRelOffset < 0)
            {
                return false;
            }

            int strAbsStart = fixedStart + fixedDataSize + strRelOffset;
            byte[] expectedBytes = Encoding.UTF8.GetBytes(expectedText);
            if (strAbsStart + expectedBytes.Length + 1 > pageData.Length)
            {
                return false;
            }

            for (int i = 0; i < expectedBytes.Length; i++)
            {
                if (pageData[strAbsStart + i] != expectedBytes[i])
                {
                    return false;
                }
            }

            return pageData[strAbsStart + expectedBytes.Length] == 0;
        }

        private static bool HasExdfMagic(byte[] data, int offset)
        {
            return BitConverter.ToUInt64(data, offset) == ExdfMagicUInt64;
        }

        private static uint ReadUInt32BE(byte[] data, int offset)
        {
            return ((uint)data[offset] << 24)
                 | ((uint)data[offset + 1] << 16)
                 | ((uint)data[offset + 2] << 8)
                 | data[offset + 3];
        }
    }
}
