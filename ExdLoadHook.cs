using System;
using System.Collections.Generic;
using System.Threading;

namespace XivWorldGrouping
{
    internal sealed class ExdLoadHook : IDisposable
    {
        // 定位 ExdModule 中加载 exd/%s 时调用 GetResourceSync 的唯一指令序列
        // 4C 8D 44 24 70 48 89 7C 24 20 48 8D 54 24 68 48 8B C8 [E8 ?? ?? ?? ??] 48 89 43 20
        private static readonly byte[] SigBytes =
        {
            0x4C, 0x8D, 0x44, 0x24, 0x70,
            0x48, 0x89, 0x7C, 0x24, 0x20,
            0x48, 0x8D, 0x54, 0x24, 0x68,
            0x48, 0x8B, 0xC8,
            0xE8, 0x00, 0x00, 0x00, 0x00,
            0x48, 0x89, 0x43, 0x20
        };

        private static readonly bool[] SigMask =
        {
            true, true, true, true, true,
            true, true, true, true, true,
            true, true, true, true, true,
            true, true, true,
            true, false, false, false, false,
            true, true, true, true
        };

        private const int CallOffsetInSig = 18;
        private const int DataSectionOffset = 0x200;

        // 同步 Hook 数据区
        private const int OffOriginalAddr = DataSectionOffset + 0x00;
        private const int OffSetEventAddr = DataSectionOffset + 0x08;
        private const int OffWaitAddr = DataSectionOffset + 0x10;
        private const int OffNotifyEvent = DataSectionOffset + 0x18;
        private const int OffDoneEvent = DataSectionOffset + 0x20;
        private const int OffCapturedHandle = DataSectionOffset + 0x28;

        // 异步 Hook 数据区（同一页内的第二个槽位，位于 0x300 代码 + 0x400 数据）
        private const int AsyncCodeOffset = 0x300;
        private const int AsyncDataOffset = 0x400;
        private const int OffAsyncOriginalAddr = AsyncDataOffset + 0x00;
        private const int OffAsyncSetEventAddr = AsyncDataOffset + 0x08;
        private const int OffAsyncNotifyEvent = AsyncDataOffset + 0x10;

        private readonly int _processId;
        private readonly IReadOnlyList<WorldPatchRule> _rules;
        private readonly Action<ExdfPatchResult> _onPatched;
        private readonly Action _onError;

        private ProcessMemoryAccessor? _mem;
        private EventWaitHandle? _notifyEvent;
        private EventWaitHandle? _doneEvent;
        private EventWaitHandle? _asyncNotifyEvent;
        private Thread? _listenerThread;
        private Thread? _asyncListenerThread;
        private volatile bool _disposed;

        private IntPtr _syncCallSiteAddr;
        private IntPtr _asyncCallSiteAddr;
        private IntPtr _stubBaseAddr;
        private int _syncOriginalRel32;
        private int _asyncOriginalRel32;
        private bool _hookInstalled;
        private bool _asyncHookInstalled;
        private long _installedTick;
        private long _firstHitRecorded;
        private readonly object _cacheLock = new object();
        private List<IntPtr> _cachedPageAddrs = new List<IntPtr>();

        public bool IsInstalled => _hookInstalled;
        public long ScanElapsedMs { get; private set; }
        public long InstallElapsedMs { get; private set; }
        public long FirstHitAfterInstallMs { get; private set; } = -1;

        public ExdLoadHook(
            int processId,
            IReadOnlyList<WorldPatchRule> rules,
            Action<ExdfPatchResult> onPatched,
            Action onError)
        {
            _processId = processId;
            _rules = rules;
            _onPatched = onPatched;
            _onError = onError;
        }

        public bool TryInstall()
        {
            var installSw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                _mem = new ProcessMemoryAccessor(_processId);
                var (moduleBase, moduleSize) = ProcessMemoryAccessor.GetMainModuleInfo(_processId);
                PluginLogger.Info($"开始扫描进程 PID={_processId} 主模块: Base=0x{moduleBase.ToInt64():X}, Size={moduleSize} bytes");

                var scanSw = System.Diagnostics.Stopwatch.StartNew();
                IntPtr sigStart = ScanMainModule(_mem, moduleBase, moduleSize);
                ScanElapsedMs = scanSw.ElapsedMilliseconds;
                if (sigStart == IntPtr.Zero)
                {
                    PluginLogger.Warn($"特征码扫描失败或非唯一匹配，耗时 {ScanElapsedMs}ms");
                    Dispose();
                    return false;
                }
                PluginLogger.Info($"特征码匹配成功: SigStart=0x{sigStart.ToInt64():X}, 扫描耗时 {ScanElapsedMs}ms");

                IntPtr syncCallSite = IntPtr.Add(sigStart, CallOffsetInSig);
                byte[]? origRelBytes = _mem.ReadBytes(IntPtr.Add(syncCallSite, 1), 4);
                if (origRelBytes == null)
                {
                    PluginLogger.Error($"读取同步调用点原偏移失败: 0x{syncCallSite.ToInt64():X}");
                    Dispose();
                    return false;
                }

                _syncCallSiteAddr = syncCallSite;
                _syncOriginalRel32 = BitConverter.ToInt32(origRelBytes, 0);
                long syncOriginalTarget = syncCallSite.ToInt64() + 5 + _syncOriginalRel32;

                // 在同步分支之后 0x40..0x70 范围内查找紧邻的异步分支: E8 ?? ?? ?? ?? 48 89 43 20
                IntPtr asyncCallSite = FindAsyncCallSite(_mem, sigStart);
                long asyncOriginalTarget = 0;
                if (asyncCallSite != IntPtr.Zero)
                {
                    byte[]? asyncRelBytes = _mem.ReadBytes(IntPtr.Add(asyncCallSite, 1), 4);
                    if (asyncRelBytes != null)
                    {
                        _asyncCallSiteAddr = asyncCallSite;
                        _asyncOriginalRel32 = BitConverter.ToInt32(asyncRelBytes, 0);
                        asyncOriginalTarget = asyncCallSite.ToInt64() + 5 + _asyncOriginalRel32;
                    }
                }
                else
                {
                    PluginLogger.Warn("未找到异步加载分支调用点，仅挂载同步 Hook");
                }

                _stubBaseAddr = _mem.AllocateNearExecutableMemory(syncCallSite, 4096);
                if (_stubBaseAddr == IntPtr.Zero)
                {
                    PluginLogger.Error($"分配邻近可执行跳板内存失败: SyncSite=0x{syncCallSite.ToInt64():X}");
                    Dispose();
                    return false;
                }

                long relToSyncStub = _stubBaseAddr.ToInt64() - (syncCallSite.ToInt64() + 5);
                if (relToSyncStub < int.MinValue || relToSyncStub > int.MaxValue)
                {
                    PluginLogger.Error($"同步跳板相对偏移超出 Int32 范围: rel=0x{relToSyncStub:X}");
                    Dispose();
                    return false;
                }

                _notifyEvent = new EventWaitHandle(false, EventResetMode.AutoReset);
                _doneEvent = new EventWaitHandle(false, EventResetMode.AutoReset);
                _asyncNotifyEvent = new EventWaitHandle(false, EventResetMode.AutoReset);

                IntPtr remoteNotify = _mem.DuplicateHandleToTarget(_notifyEvent.SafeWaitHandle.DangerousGetHandle());
                IntPtr remoteDone = _mem.DuplicateHandleToTarget(_doneEvent.SafeWaitHandle.DangerousGetHandle());
                IntPtr remoteAsyncNotify = _mem.DuplicateHandleToTarget(_asyncNotifyEvent.SafeWaitHandle.DangerousGetHandle());

                IntPtr setEventAddr = ProcessMemoryAccessor.GetKernel32ProcAddress("SetEvent");
                IntPtr waitAddr = ProcessMemoryAccessor.GetKernel32ProcAddress("WaitForSingleObject");

                byte[] page = new byte[4096];
                byte[] syncStubCode = BuildSyncStubCode();
                Buffer.BlockCopy(syncStubCode, 0, page, 0, syncStubCode.Length);

                WriteInt64(page, OffOriginalAddr, syncOriginalTarget);
                WriteInt64(page, OffSetEventAddr, setEventAddr.ToInt64());
                WriteInt64(page, OffWaitAddr, waitAddr.ToInt64());
                WriteInt64(page, OffNotifyEvent, remoteNotify.ToInt64());
                WriteInt64(page, OffDoneEvent, remoteDone.ToInt64());
                WriteInt64(page, OffCapturedHandle, 0);

                if (_asyncCallSiteAddr != IntPtr.Zero && asyncOriginalTarget != 0)
                {
                    byte[] asyncStubCode = BuildAsyncStubCode(AsyncCodeOffset);
                    Buffer.BlockCopy(asyncStubCode, 0, page, AsyncCodeOffset, asyncStubCode.Length);
                    WriteInt64(page, OffAsyncOriginalAddr, asyncOriginalTarget);
                    WriteInt64(page, OffAsyncSetEventAddr, setEventAddr.ToInt64());
                    WriteInt64(page, OffAsyncNotifyEvent, remoteAsyncNotify.ToInt64());
                }

                if (!_mem.WriteBytes(_stubBaseAddr, page, out _))
                {
                    Dispose();
                    return false;
                }

                _listenerThread = new Thread(SyncListenerLoop)
                {
                    IsBackground = true,
                    Name = "XivWorldGrouping-SyncHook"
                };
                _listenerThread.Start();

                if (_asyncCallSiteAddr != IntPtr.Zero && asyncOriginalTarget != 0)
                {
                    _asyncListenerThread = new Thread(AsyncListenerLoop)
                    {
                        IsBackground = true,
                        Name = "XivWorldGrouping-AsyncHook"
                    };
                    _asyncListenerThread.Start();
                }

                byte[] newSyncRelBytes = BitConverter.GetBytes((int)relToSyncStub);
                if (!_mem.WriteBytes(IntPtr.Add(_syncCallSiteAddr, 1), newSyncRelBytes, out _))
                {
                    Dispose();
                    return false;
                }
                _hookInstalled = true;

                if (_asyncCallSiteAddr != IntPtr.Zero && asyncOriginalTarget != 0)
                {
                    long relToAsyncStub = (_stubBaseAddr.ToInt64() + AsyncCodeOffset) - (_asyncCallSiteAddr.ToInt64() + 5);
                    if (relToAsyncStub >= int.MinValue && relToAsyncStub <= int.MaxValue)
                    {
                        byte[] newAsyncRelBytes = BitConverter.GetBytes((int)relToAsyncStub);
                        if (_mem.WriteBytes(IntPtr.Add(_asyncCallSiteAddr, 1), newAsyncRelBytes, out _))
                        {
                            _asyncHookInstalled = true;
                        }
                    }
                }

                InstallElapsedMs = installSw.ElapsedMilliseconds;
                _installedTick = System.Diagnostics.Stopwatch.GetTimestamp();
                PluginLogger.Info(
                    $"Hook 安装成功: Stub=0x{_stubBaseAddr.ToInt64():X}, " +
                    $"SyncSite=0x{_syncCallSiteAddr.ToInt64():X} (Orig=0x{syncOriginalTarget:X}), " +
                    $"AsyncInstalled={_asyncHookInstalled} (AsyncSite=0x{_asyncCallSiteAddr.ToInt64():X}, Orig=0x{asyncOriginalTarget:X}), " +
                    $"总耗时 {InstallElapsedMs}ms");
                return true;
            }
            catch (Exception ex)
            {
                PluginLogger.Error("安装 Hook 过程发生异常", ex);
                Dispose();
                return false;
            }
        }

        private void SyncListenerLoop()
        {
            while (!_disposed && _notifyEvent != null && _doneEvent != null && _mem != null)
            {
                bool signaled = _notifyEvent.WaitOne(500);
                if (!signaled || _disposed)
                {
                    continue;
                }

                RecordFirstHitIfNeeded();
                var handleSw = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    byte[]? ptrBytes = _mem.ReadBytes(IntPtr.Add(_stubBaseAddr, OffCapturedHandle), 8);
                    if (ptrBytes != null)
                    {
                        IntPtr resourceHandle = (IntPtr)BitConverter.ToInt64(ptrBytes, 0);
                        string pathMode = "CachedPage";
                        ExdfPatchResult? result = TryPatchCachedPages(_mem);
                        if (result == null)
                        {
                            pathMode = "ResourceHandle";
                            result = ExdfMemoryPatcher.TryPatchResourceHandle(
                                _mem,
                                resourceHandle,
                                _rules,
                                out var foundAddrs);
                            if (result != null && foundAddrs.Count > 0)
                            {
                                UpdateCachedPageAddrs(foundAddrs);
                            }
                        }

                        if (result == null)
                        {
                            pathMode = "ScanFallback";
                            ExdfPatchResult scanResult = ExdfMemoryPatcher.ScanAndPatch(
                                _processId,
                                _rules,
                                out var foundAddrs,
                                stopOnFirstMatch: true);
                            if (scanResult.MatchedPages > 0)
                            {
                                result = scanResult;
                                UpdateCachedPageAddrs(foundAddrs);
                            }
                        }

                        if (result != null)
                        {
                            PluginLogger.Info(
                                $"[Sync拦截] Handle=0x{resourceHandle.ToInt64():X}, 路径={pathMode}, " +
                                $"匹配页={result.MatchedPages}, 更新={result.UpdatedRows}, 已生效={result.AlreadyMatchedRows}, " +
                                $"跳过={result.MismatchedRows}, 失败={result.FailedRows}, 处理耗时={handleSw.ElapsedMilliseconds}ms, 距挂载={FirstHitAfterInstallMs}ms");
                            _onPatched(result);
                        }
                        else
                        {
                            PluginLogger.Warn($"[Sync拦截] Handle=0x{resourceHandle.ToInt64():X} 未定位到有效 EXDF 页，耗时={handleSw.ElapsedMilliseconds}ms");
                        }
                    }
                }
                catch (Exception ex)
                {
                    PluginLogger.Error("[Sync拦截] 处理异常", ex);
                    _onError();
                }
                finally
                {
                    try
                    {
                        _doneEvent.Set();
                    }
                    catch
                    {
                        // 忽略卸载竞态
                    }
                }
            }
        }

        private void AsyncListenerLoop()
        {
            while (!_disposed && _asyncNotifyEvent != null)
            {
                bool signaled = _asyncNotifyEvent.WaitOne(500);
                if (!signaled || _disposed)
                {
                    continue;
                }

                RecordFirstHitIfNeeded();
                var asyncSw = System.Diagnostics.Stopwatch.StartNew();
                PluginLogger.Info($"[Async拦截] 触发异步 World.exd 加载通知，距挂载={FirstHitAfterInstallMs}ms");
                // 异步加载后等待解压完成（最多轮询 1500ms），出现未修补的 World 页立即改写
                try
                {
                    for (int attempt = 0; attempt < 60 && !_disposed; attempt++)
                    {
                        ExdfPatchResult scanResult = ExdfMemoryPatcher.ScanAndPatch(
                            _processId,
                            _rules);

                        if (scanResult.MatchedPages > 0)
                        {
                            PluginLogger.Info(
                                $"[Async拦截] 第 {attempt + 1} 次探测命中: 匹配页={scanResult.MatchedPages}, " +
                                $"更新={scanResult.UpdatedRows}, 已生效={scanResult.AlreadyMatchedRows}, " +
                                $"跳过={scanResult.MismatchedRows}, 失败={scanResult.FailedRows}, 累计耗时={asyncSw.ElapsedMilliseconds}ms");
                            _onPatched(scanResult);
                            if (scanResult.UpdatedRows > 0 || scanResult.AlreadyMatchedRows == _rules.Count)
                            {
                                break;
                            }
                        }
                        Thread.Sleep(25);
                    }
                }
                catch (Exception ex)
                {
                    PluginLogger.Error("[Async拦截] 轮询处理异常", ex);
                }
            }
        }

        private ExdfPatchResult? TryPatchCachedPages(ProcessMemoryAccessor mem)
        {
            List<IntPtr> snapshot;
            lock (_cacheLock)
            {
                if (_cachedPageAddrs.Count == 0)
                {
                    return null;
                }
                snapshot = new List<IntPtr>(_cachedPageAddrs);
            }

            return ExdfMemoryPatcher.TryPatchKnownPages(mem, snapshot, _rules);
        }

        private void UpdateCachedPageAddrs(List<IntPtr> addrs)
        {
            if (addrs.Count == 0)
            {
                return;
            }
            lock (_cacheLock)
            {
                _cachedPageAddrs = addrs;
            }
        }

        private void RecordFirstHitIfNeeded()
        {
            if (Interlocked.CompareExchange(ref _firstHitRecorded, 1, 0) == 0 && _installedTick > 0)
            {
                long deltaTicks = System.Diagnostics.Stopwatch.GetTimestamp() - _installedTick;
                FirstHitAfterInstallMs = (long)(deltaTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;

            if (_hookInstalled && _mem != null && _syncCallSiteAddr != IntPtr.Zero)
            {
                try
                {
                    _mem.WriteBytes(IntPtr.Add(_syncCallSiteAddr, 1), BitConverter.GetBytes(_syncOriginalRel32), out _);
                }
                catch (Exception ex)
                {
                    PluginLogger.Error("卸载恢复同步 Hook 指令失败", ex);
                }
                _hookInstalled = false;
            }

            if (_asyncHookInstalled && _mem != null && _asyncCallSiteAddr != IntPtr.Zero)
            {
                try
                {
                    _mem.WriteBytes(IntPtr.Add(_asyncCallSiteAddr, 1), BitConverter.GetBytes(_asyncOriginalRel32), out _);
                }
                catch (Exception ex)
                {
                    PluginLogger.Error("卸载恢复异步 Hook 指令失败", ex);
                }
                _asyncHookInstalled = false;
            }

            PluginLogger.Info($"已释放进程 PID={_processId} 的 Hook 资源");

            try
            {
                _doneEvent?.Set();
                _notifyEvent?.Set();
                _asyncNotifyEvent?.Set();
            }
            catch
            {
            }

            _notifyEvent?.Dispose();
            _doneEvent?.Dispose();
            _asyncNotifyEvent?.Dispose();
            _mem?.Dispose();
        }

        private static IntPtr FindAsyncCallSite(ProcessMemoryAccessor mem, IntPtr sigStart)
        {
            byte[]? window = mem.ReadBytes(IntPtr.Add(sigStart, 0x30), 0x60);
            if (window == null)
            {
                return IntPtr.Zero;
            }

            for (int i = 0; i <= window.Length - 9; i++)
            {
                if (window[i] == 0xE8 &&
                    window[i + 5] == 0x48 &&
                    window[i + 6] == 0x89 &&
                    window[i + 7] == 0x43 &&
                    window[i + 8] == 0x20)
                {
                    return IntPtr.Add(sigStart, 0x30 + i);
                }
            }
            return IntPtr.Zero;
        }

        private static IntPtr ScanMainModule(ProcessMemoryAccessor mem, IntPtr baseAddr, int moduleSize)
        {
            const int chunkSize = 2 * 1024 * 1024;
            int overlap = SigBytes.Length - 1;
            int offset = 0;
            IntPtr matchedAddr = IntPtr.Zero;

            while (offset < moduleSize)
            {
                int readLen = Math.Min(chunkSize, moduleSize - offset);
                byte[]? buf = mem.ReadBytes(IntPtr.Add(baseAddr, offset), readLen);
                if (buf != null && buf.Length >= SigBytes.Length)
                {
                    int limit = buf.Length - SigBytes.Length;
                    for (int i = 0; i <= limit; i++)
                    {
                        if (IsSigMatch(buf, i))
                        {
                            IntPtr candidate = IntPtr.Add(baseAddr, offset + i);
                            if (matchedAddr != IntPtr.Zero && matchedAddr != candidate)
                            {
                                // 出现多处匹配时放弃挂载，避免挂错位置
                                return IntPtr.Zero;
                            }
                            matchedAddr = candidate;
                        }
                    }
                }

                if (offset + readLen >= moduleSize)
                {
                    break;
                }
                offset += readLen - overlap;
            }

            return matchedAddr;
        }

        private static bool IsSigMatch(byte[] buf, int index)
        {
            if (buf[index] != SigBytes[0])
            {
                return false;
            }

            for (int j = 1; j < SigBytes.Length; j++)
            {
                if (SigMask[j] && buf[index + j] != SigBytes[j])
                {
                    return false;
                }
            }

            return true;
        }

        private static byte[] BuildSyncStubCode()
        {
            var asm = new X64StubBuilder(0);
            int lblFastJmp = asm.DefineLabel();
            int lblSlowPath = asm.DefineLabel();
            int lblDoneRestore = asm.DefineLabel();

            EmitWorldPathCheck(asm, lblFastJmp, lblSlowPath);

            asm.MarkLabel(lblFastJmp);
            asm.EmitMovRaxRip(OffOriginalAddr);
            asm.Emit(0xFF, 0xE0);

            asm.MarkLabel(lblSlowPath);
            asm.Emit(0x53);
            asm.Emit(0x48, 0x83, 0xEC, 0x40);

            asm.Emit(0x48, 0x8B, 0x44, 0x24, 0x70);
            asm.Emit(0x48, 0x89, 0x44, 0x24, 0x20);
            asm.Emit(0x48, 0x8B, 0x44, 0x24, 0x78);
            asm.Emit(0x48, 0x89, 0x44, 0x24, 0x28);

            asm.EmitMovRaxRip(OffOriginalAddr);
            asm.Emit(0xFF, 0xD0);
            asm.Emit(0x48, 0x85, 0xC0);
            asm.EmitJzRel32(lblDoneRestore);

            asm.Emit(0x48, 0x89, 0xC3);
            asm.EmitMovRipRbx(OffCapturedHandle);

            asm.EmitMovRcxRip(OffNotifyEvent);
            asm.EmitMovRaxRip(OffSetEventAddr);
            asm.Emit(0xFF, 0xD0);

            asm.EmitMovRcxRip(OffDoneEvent);
            asm.Emit(0xBA, 0x20, 0x4E, 0x00, 0x00); // WaitForSingleObject 超时 20000ms，避免全内存扫描未完成前提前放行
            asm.EmitMovRaxRip(OffWaitAddr);
            asm.Emit(0xFF, 0xD0);

            asm.Emit(0x48, 0x89, 0xD8);

            asm.MarkLabel(lblDoneRestore);
            asm.Emit(0x48, 0x83, 0xC4, 0x40);
            asm.Emit(0x5B);
            asm.Emit(0xC3);

            return asm.Finalize();
        }

        private static byte[] BuildAsyncStubCode(int baseOffsetInPage)
        {
            // 非阻塞通知：仅在 r8 匹配 "exd/world" 时先通知 ACT 异步轮询，再立即尾调用原 GetResourceAsync
            var asm = new X64StubBuilder(baseOffsetInPage);
            int lblFastJmp = asm.DefineLabel();
            int lblNotify = asm.DefineLabel();

            EmitWorldPathCheck(asm, lblFastJmp, lblNotify);

            asm.MarkLabel(lblNotify);
            // 保存易失参数寄存器 RCX, RDX, R8, R9 以及栈上的第 5 个参数，并保持 16 字节对齐
            asm.Emit(0x48, 0x83, 0xEC, 0x48); // sub rsp, 0x48 (原 rsp=16n+8 -> 16n)
            asm.Emit(0x48, 0x89, 0x4C, 0x24, 0x20); // [rsp+20] = rcx
            asm.Emit(0x48, 0x89, 0x54, 0x24, 0x28); // [rsp+28] = rdx
            asm.Emit(0x4C, 0x89, 0x44, 0x24, 0x30); // [rsp+30] = r8
            asm.Emit(0x4C, 0x89, 0x4C, 0x24, 0x38); // [rsp+38] = r9

            asm.EmitMovRcxRip(OffAsyncNotifyEvent);
            asm.EmitMovRaxRip(OffAsyncSetEventAddr);
            asm.Emit(0xFF, 0xD0);

            asm.Emit(0x48, 0x8B, 0x4C, 0x24, 0x20);
            asm.Emit(0x48, 0x8B, 0x54, 0x24, 0x28);
            asm.Emit(0x4C, 0x8B, 0x44, 0x24, 0x30);
            asm.Emit(0x4C, 0x8B, 0x4C, 0x24, 0x38);
            asm.Emit(0x48, 0x83, 0xC4, 0x48);

            asm.MarkLabel(lblFastJmp);
            asm.EmitMovRaxRip(OffAsyncOriginalAddr);
            asm.Emit(0xFF, 0xE0);

            return asm.Finalize();
        }

        private static void EmitWorldPathCheck(X64StubBuilder asm, int lblFastJmp, int lblMatch)
        {
            asm.Emit(0x4D, 0x85, 0xC0);
            asm.EmitJzRel32(lblFastJmp);

            asm.Emit(0x49, 0x8B, 0x00);
            asm.Emit(0x49, 0xBA);
            asm.EmitInt64(0x2020202020202020L);
            asm.Emit(0x4C, 0x09, 0xD0);

            asm.Emit(0x49, 0xBA);
            asm.EmitInt64(0x6C726F772F647865L);
            asm.Emit(0x4C, 0x39, 0xD0);
            asm.EmitJneRel32(lblFastJmp);

            asm.Emit(0x41, 0x8A, 0x40, 0x08);
            asm.Emit(0x0C, 0x20);
            asm.Emit(0x3C, 0x64);
            asm.EmitJneRel32(lblFastJmp);

            // 仅匹配 exd/world_xxx.exd，直接放行 exd/world.exh 表头加载
            asm.Emit(0x41, 0x8A, 0x40, 0x09);
            asm.Emit(0x3C, 0x5F);
            asm.EmitJzRel32(lblMatch);
        }

        private static void WriteInt64(byte[] buffer, int offset, long value)
        {
            byte[] bytes = BitConverter.GetBytes(value);
            Buffer.BlockCopy(bytes, 0, buffer, offset, 8);
        }

        private sealed class X64StubBuilder
        {
            private readonly int _baseOffset;
            private readonly List<byte> _code = new List<byte>(256);
            private readonly List<int> _labels = new List<int>();
            private readonly List<(int PatchOffset, int LabelId)> _rel32Fixups = new List<(int, int)>();

            public X64StubBuilder(int baseOffset)
            {
                _baseOffset = baseOffset;
            }

            public int DefineLabel()
            {
                _labels.Add(-1);
                return _labels.Count - 1;
            }

            public void MarkLabel(int labelId)
            {
                _labels[labelId] = _code.Count;
            }

            public void Emit(params byte[] bytes)
            {
                _code.AddRange(bytes);
            }

            public void EmitInt64(long value)
            {
                _code.AddRange(BitConverter.GetBytes(value));
            }

            public void EmitJzRel32(int labelId)
            {
                _code.Add(0x0F);
                _code.Add(0x84);
                _rel32Fixups.Add((_code.Count, labelId));
                _code.AddRange(new byte[4]);
            }

            public void EmitJneRel32(int labelId)
            {
                _code.Add(0x0F);
                _code.Add(0x85);
                _rel32Fixups.Add((_code.Count, labelId));
                _code.AddRange(new byte[4]);
            }

            public void EmitMovRaxRip(int targetOffsetInPage)
            {
                _code.Add(0x48);
                _code.Add(0x8B);
                _code.Add(0x05);
                int nextIp = _baseOffset + _code.Count + 4;
                _code.AddRange(BitConverter.GetBytes(targetOffsetInPage - nextIp));
            }

            public void EmitMovRcxRip(int targetOffsetInPage)
            {
                _code.Add(0x48);
                _code.Add(0x8B);
                _code.Add(0x0D);
                int nextIp = _baseOffset + _code.Count + 4;
                _code.AddRange(BitConverter.GetBytes(targetOffsetInPage - nextIp));
            }

            public void EmitMovRipRbx(int targetOffsetInPage)
            {
                _code.Add(0x48);
                _code.Add(0x89);
                _code.Add(0x1D);
                int nextIp = _baseOffset + _code.Count + 4;
                _code.AddRange(BitConverter.GetBytes(targetOffsetInPage - nextIp));
            }

            public byte[] Finalize()
            {
                byte[] result = _code.ToArray();
                foreach (var (patchOffset, labelId) in _rel32Fixups)
                {
                    int target = _labels[labelId];
                    if (target < 0)
                    {
                        throw new InvalidOperationException("存在未标记的跳转标签");
                    }
                    int rel = target - (patchOffset + 4);
                    byte[] relBytes = BitConverter.GetBytes(rel);
                    Buffer.BlockCopy(relBytes, 0, result, patchOffset, 4);
                }
                return result;
            }
        }
    }
}
