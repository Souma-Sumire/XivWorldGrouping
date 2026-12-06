using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace XivWorldGrouping
{
    internal sealed class ProcessMemoryAccessor : IDisposable
    {
        private const uint ProcessVmOperation = 0x0008;
        private const uint ProcessVmRead = 0x0010;
        private const uint ProcessVmWrite = 0x0020;
        private const uint ProcessDupHandle = 0x0040;
        private const uint ProcessQueryInformation = 0x0400;

        private const uint MemCommit = 0x1000;
        private const uint MemReserve = 0x2000;
        private const uint MemFree = 0x10000;
        private const uint MemPrivate = 0x20000;
        private const uint PageNoAccess = 0x01;
        private const uint PageReadOnly = 0x02;
        private const uint PageReadWrite = 0x04;
        private const uint PageWriteCopy = 0x08;
        private const uint PageExecuteRead = 0x20;
        private const uint PageExecuteReadWrite = 0x40;
        private const uint PageExecuteWriteCopy = 0x80;
        private const uint PageGuard = 0x100;

        private IntPtr _handle;

        public int ProcessId { get; }
        public IntPtr ProcessHandle => _handle;

        public ProcessMemoryAccessor(int processId)
        {
            ProcessId = processId;
            _handle = OpenProcess(
                ProcessQueryInformation | ProcessVmRead | ProcessVmWrite | ProcessVmOperation | ProcessDupHandle,
                false,
                processId);

            if (_handle == IntPtr.Zero)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"无法打开进程 PID={processId}");
            }
        }

        public List<(IntPtr BaseAddress, long Size)> EnumeratePrivateReadableRegions()
        {
            var regions = new List<(IntPtr, long)>();
            long address = 0;
            const long maxUserAddress = 0x7FFFFFFFFFFF;
            int mbiSize = Marshal.SizeOf<MemoryBasicInformation>();

            while (address < maxUserAddress)
            {
                if (VirtualQueryEx(_handle, (IntPtr)address, out var mbi, (UIntPtr)mbiSize) == UIntPtr.Zero)
                {
                    break;
                }

                long regionSize = (long)mbi.RegionSize;
                if (regionSize <= 0)
                {
                    break;
                }

                bool isCommittedPrivate = mbi.State == MemCommit && (mbi.Type & MemPrivate) != 0;
                bool isReadable = (mbi.Protect & (PageNoAccess | PageGuard)) == 0 &&
                                  (mbi.Protect & (PageReadOnly | PageReadWrite | PageWriteCopy |
                                                  PageExecuteRead | PageExecuteReadWrite | PageExecuteWriteCopy)) != 0;

                if (isCommittedPrivate && isReadable && regionSize >= 4096 && regionSize <= 64L * 1024 * 1024)
                {
                    regions.Add((mbi.BaseAddress, regionSize));
                }

                long next = (long)mbi.BaseAddress + regionSize;
                if (next <= address)
                {
                    break;
                }
                address = next;
            }

            return regions;
        }

        public bool TryReadBytes(IntPtr address, byte[] buffer, int length)
        {
            return ReadProcessMemory(_handle, address, buffer, (UIntPtr)length, out var bytesRead)
                   && (long)bytesRead == length;
        }

        public byte[]? ReadBytes(IntPtr address, int length)
        {
            var buffer = new byte[length];
            return TryReadBytes(address, buffer, length) ? buffer : null;
        }

        public bool WriteBytes(IntPtr address, byte[] data, out string? error)
        {
            if (WriteProcessMemory(_handle, address, data, (UIntPtr)data.Length, out var written)
                && (long)written == data.Length)
            {
                error = null;
                return true;
            }

            int lastErr = Marshal.GetLastWin32Error();
            if (VirtualProtectEx(_handle, address, (UIntPtr)data.Length, PageReadWrite, out uint oldProtect))
            {
                bool ok = WriteProcessMemory(_handle, address, data, (UIntPtr)data.Length, out written)
                          && (long)written == data.Length;
                int writeErr = ok ? 0 : Marshal.GetLastWin32Error();
                VirtualProtectEx(_handle, address, (UIntPtr)data.Length, oldProtect, out _);

                if (ok)
                {
                    error = null;
                    return true;
                }
                lastErr = writeErr;
            }

            error = new Win32Exception(lastErr).Message;
            return false;
        }

        public IntPtr AllocateNearExecutableMemory(IntPtr nearAddress, int size)
        {
            long target = nearAddress.ToInt64();
            const long maxRange = 0x70000000L; // 留足 ±2GB 余量确保 rel32 可达
            long minAddr = Math.Max(0x10000L, target - maxRange);
            long maxAddr = target + maxRange;
            int mbiSize = Marshal.SizeOf<MemoryBasicInformation>();

            // 从 nearAddress 往高地址用 VirtualQueryEx 跳跃查找 MEM_FREE 区域
            long address = target;
            while (address < maxAddr)
            {
                if (VirtualQueryEx(_handle, (IntPtr)address, out var mbi, (UIntPtr)mbiSize) == UIntPtr.Zero)
                {
                    break;
                }

                long regionBase = mbi.BaseAddress.ToInt64();
                long regionSize = (long)mbi.RegionSize;
                if (regionSize <= 0)
                {
                    break;
                }

                if (mbi.State == MemFree && regionSize >= size)
                {
                    // 按 64KB 分配粒度向上对齐
                    long aligned = (Math.Max(address, regionBase) + 0xFFFFL) & ~0xFFFFL;
                    if (aligned + size <= regionBase + regionSize && aligned < maxAddr)
                    {
                        IntPtr allocated = VirtualAllocEx(_handle, (IntPtr)aligned, (UIntPtr)size, MemCommit | MemReserve, PageExecuteReadWrite);
                        if (allocated != IntPtr.Zero)
                        {
                            return allocated;
                        }
                    }
                }

                long next = regionBase + regionSize;
                if (next <= address)
                {
                    break;
                }
                address = next;
            }

            // 回退向低地址查找
            for (long probe = target - 0x10000; probe > minAddr; probe -= 0x100000)
            {
                IntPtr allocated = VirtualAllocEx(_handle, (IntPtr)probe, (UIntPtr)size, MemCommit | MemReserve, PageExecuteReadWrite);
                if (allocated != IntPtr.Zero)
                {
                    return allocated;
                }
            }

            return IntPtr.Zero;
        }

        public IntPtr DuplicateHandleToTarget(IntPtr localHandle)
        {
            IntPtr currentProcess = GetCurrentProcess();
            if (!DuplicateHandle(currentProcess, localHandle, _handle, out IntPtr targetHandle, 0, false, 0x00000002))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "复制同步句柄到目标进程失败");
            }
            return targetHandle;
        }

        public static (IntPtr BaseAddress, int Size) GetMainModuleInfo(int processId)
        {
            using var proc = Process.GetProcessById(processId);
            var module = proc.MainModule ?? throw new InvalidOperationException("无法获取游戏主模块信息");
            return (module.BaseAddress, module.ModuleMemorySize);
        }

        public static IntPtr GetKernel32ProcAddress(string procName)
        {
            IntPtr hMod = GetModuleHandle("kernel32.dll");
            if (hMod == IntPtr.Zero)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法获取 kernel32.dll 句柄");
            }
            IntPtr addr = GetProcAddress(hMod, procName);
            if (addr == IntPtr.Zero)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"无法获取 {procName} 地址");
            }
            return addr;
        }

        public void Dispose()
        {
            if (_handle != IntPtr.Zero)
            {
                CloseHandle(_handle);
                _handle = IntPtr.Zero;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryBasicInformation
        {
            public IntPtr BaseAddress;
            public IntPtr AllocationBase;
            public uint AllocationProtect;
            public ushort PartitionId;
            public UIntPtr RegionSize;
            public uint State;
            public uint Protect;
            public uint Type;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern UIntPtr VirtualQueryEx(
            IntPtr hProcess,
            IntPtr lpAddress,
            out MemoryBasicInformation lpBuffer,
            UIntPtr dwLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadProcessMemory(
            IntPtr hProcess,
            IntPtr lpBaseAddress,
            [Out] byte[] lpBuffer,
            UIntPtr nSize,
            out UIntPtr lpNumberOfBytesRead);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool WriteProcessMemory(
            IntPtr hProcess,
            IntPtr lpBaseAddress,
            byte[] lpBuffer,
            UIntPtr nSize,
            out UIntPtr lpNumberOfBytesWritten);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool VirtualProtectEx(
            IntPtr hProcess,
            IntPtr lpAddress,
            UIntPtr dwSize,
            uint flNewProtect,
            out uint lpflOldProtect);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr VirtualAllocEx(
            IntPtr hProcess,
            IntPtr lpAddress,
            UIntPtr dwSize,
            uint flAllocationType,
            uint flProtect);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DuplicateHandle(
            IntPtr hSourceProcessHandle,
            IntPtr hSourceHandle,
            IntPtr hTargetProcessHandle,
            out IntPtr lpTargetHandle,
            uint dwDesiredAccess,
            bool bInheritHandle,
            uint dwOptions);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string lpModuleName);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern IntPtr GetProcAddress(IntPtr hModule, string lpProcName);
    }
}
