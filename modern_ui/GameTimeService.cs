using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ETS2DayNightModern;

public readonly record struct GameState(
    bool Alive,
    bool Patchable,
    uint Pid,
    nint ExeBase,
    int GameMinute,
    int EnvironmentMinute,
    nuint EnvironmentRefreshRva = 0,
    bool AccessDenied = false)
{
    public static GameState Empty => new(false, false, 0, 0, -1, -1, 0, false);
}

public readonly record struct OperationResult(bool Success, string Message);

public sealed class GameTimeService : IDisposable
{
    public readonly record struct GameLayout(
        nuint GameObjectRva,
        nuint EnvironmentRefreshRva,
        bool RequirePostAnchor);

    private const string TargetProcess = "eurotrucks2.exe";
    private const nuint EnvironmentOffset = 0x998;
    private const nuint WorldTimeOffset = 0x3E80;
    private const int DayMinutes = 1440;
    private const uint ImageScnMemExecute = 0x20000000;
    private const uint MaxScanSectionBytes = 64 * 1024 * 1024;
    private const int ErrorAccessDenied = 5;
    private const uint WaitTimeout = 258;
    private static readonly TimeSpan FailedScanRetryDelay = TimeSpan.FromSeconds(15);

    private static readonly byte[] Original = { 0x44, 0x8B, 0x83, 0x80, 0x3E, 0x00, 0x00 };
    private static readonly byte[] RefreshPostAnchor = { 0x4C, 0x8D, 0x93, 0xAC, 0x3E, 0x00, 0x00 };
    private static readonly byte[] GameObjectAnchor =
    {
        0x48, 0x8B, 0x9B, 0x98, 0x09, 0x00, 0x00,
        0x44, 0x8B, 0x83, 0x80, 0x3E, 0x00, 0x00,
    };

    private static readonly GameLayout[] KnownLayouts =
    {
        // ETS2 1.62.4.2s win_x64 (rev. 25ba9cb527ff)
        new(0x3717168, 0x4F1776, RequirePostAnchor: true),
        // ETS2 1.62.1.0
        new(0x3714F30, 0x4F1526, RequirePostAnchor: true),
        // ETS2 1.61.x
        new(0x36AE6D8, 0x4E5FA6, RequirePostAnchor: false),
    };

    private readonly object _cacheLock = new();
    private readonly object _probeLock = new();
    private readonly TimeProvider _timeProvider;
    private SafeProcessHandle? _processHandle;
    private uint _processPid;
    private nint _processBase;
    private uint _processSize;
    private bool _disposed;
    private uint _cachedPid;
    private nint _cachedBase;
    private uint _cachedSize;
    private GameLayout _cachedLayout;
    private uint _failedPid;
    private nint _failedBase;
    private uint _failedSize;
    private long _failedScanTimestamp;
    private bool _hasFailedScan;

    public GameTimeService() : this(TimeProvider.System) { }

    internal GameTimeService(TimeProvider timeProvider) => _timeProvider = timeProvider;

    public GameState Probe()
    {
        if (!OperatingSystem.IsWindows()) return GameState.Empty;
        // Holding the read-only process handle keeps its identity stable even
        // when Windows later reuses a PID. The executable's module cannot unload
        // while that process is alive, so snapshots are needed only on connect.
        lock (_probeLock)
        {
            if (_disposed) return GameState.Empty;
            if (_processHandle is not null && WaitForSingleObject(_processHandle, 0) != WaitTimeout)
                ResetProcess();
            if (_processHandle is null)
            {
                var pid = FindProcessId();
                if (pid == 0) return GameState.Empty;
                var handle = OpenProcess(ProcessAccess.QueryLimitedInformation | ProcessAccess.VmRead |
                                         ProcessAccess.Synchronize, false, pid);
                if (handle == 0)
                    handle = OpenProcess(ProcessAccess.QueryInformation | ProcessAccess.VmRead |
                                         ProcessAccess.Synchronize, false, pid);
                var canCacheSession = handle != 0;
                // A restrictive game process ACL may allow memory reads but
                // deny SYNCHRONIZE. Retain the original per-probe behavior in
                // that case instead of treating a readable game as inaccessible.
                if (handle == 0)
                    handle = OpenProcess(ProcessAccess.QueryLimitedInformation | ProcessAccess.VmRead, false, pid);
                if (handle == 0)
                    handle = OpenProcess(ProcessAccess.QueryInformation | ProcessAccess.VmRead, false, pid);
                if (handle == 0)
                    return new GameState(true, false, pid, 0, -1, -1, 0,
                        Marshal.GetLastWin32Error() == ErrorAccessDenied);

                var process = new SafeProcessHandle(handle, ownsHandle: true);
                if (!FindModuleInfo(pid, out var baseAddress, out var moduleSize, out var accessDenied) ||
                    baseAddress == 0 || (canCacheSession && WaitForSingleObject(process, 0) != WaitTimeout))
                {
                    process.Dispose();
                    return new GameState(true, false, pid, 0, -1, -1, 0, accessDenied);
                }
                if (!canCacheSession)
                {
                    using (process)
                        return ReadState(handle, pid, baseAddress, moduleSize);
                }
                _processHandle = process;
                _processPid = pid;
                _processBase = baseAddress;
                _processSize = moduleSize;
            }

            return ReadState(_processHandle.DangerousGetHandle(), _processPid, _processBase, _processSize);
        }
    }

    private GameState ReadState(nint handle, uint pid, nint baseAddress, uint moduleSize)
    {
        if (!TryResolveLayout(handle, (nuint)baseAddress, moduleSize, pid,
                              out var layout, out var environmentMinute))
            return new GameState(true, false, pid, baseAddress, -1, -1, 0, false);

        var gameMinute = layout.GameObjectRva != 0
            ? ReadWorldMinute(handle, (nuint)baseAddress, layout.GameObjectRva)
            : -1;
        return new GameState(true, true, pid, baseAddress, gameMinute, environmentMinute,
                             layout.EnvironmentRefreshRva, false);
    }

    public void Dispose()
    {
        lock (_probeLock)
        {
            _disposed = true;
            ResetProcess();
        }
    }

    private void ResetProcess()
    {
        _processHandle?.Dispose();
        _processHandle = null;
        _processPid = 0;
        _processBase = 0;
        _processSize = 0;
        lock (_cacheLock)
        {
            _cachedPid = 0;
            _cachedLayout = default;
            _hasFailedScan = false;
        }
    }

    public OperationResult Apply(GameState state, int minute) =>
        minute is < 0 or >= DayMinutes
            ? new(false, "时间值超出范围。")
            : ChangeEnvironment(state, minute);

    public OperationResult Restore(GameState state) => ChangeEnvironment(state, -1);

    private OperationResult ChangeEnvironment(GameState state, int minute)
    {
        if (!state.Alive || !state.Patchable || state.ExeBase == 0 || state.EnvironmentRefreshRva == 0)
            return new(false, "当前 ETS2 状态不支持切换环境。");

        // Use the same session and signature requirements as the probe that
        // supplied this state. A timer tick must not replace them mid-operation.
        lock (_probeLock)
        {
            if (_disposed || state.Pid == 0 || _cachedPid != state.Pid || _cachedBase != state.ExeBase ||
                _cachedLayout.EnvironmentRefreshRva != state.EnvironmentRefreshRva)
                return new(false, "游戏已重新连接，请稍后重试。");

            using var process = new SafeProcessHandle(OpenProcess(ProcessAccess.QueryInformation | ProcessAccess.VmRead |
                ProcessAccess.VmWrite | ProcessAccess.VmOperation, false, state.Pid), ownsHandle: true);
            if (process.IsInvalid)
                return new(false, $"无法打开 ETS2 进行切换（Windows 错误 {Marshal.GetLastWin32Error()}）。");
            if (_processHandle is not null && WaitForSingleObject(_processHandle, 0) != WaitTimeout)
                return new(false, "游戏已退出，请重新连接。");

            var handle = process.DangerousGetHandle();
            var address = (nuint)state.ExeBase + state.EnvironmentRefreshRva;
            var requireAnchor = _cachedLayout.RequirePostAnchor;
            if (!TryInspectRefreshSite(handle, address, requireAnchor, out var current))
                return new(false, "无法确认 ETS2 环境位置，未执行切换。");
            if (current == minute)
                return new(true, minute < 0 ? "游戏环境已经恢复。" : $"环境已锁定 {FormatMinute(minute)}。");

            var next = minute < 0 ? Original : MakePatch(minute);
            var threads = SuspendProcessThreads(state.Pid);
            if (threads.Count == 0) return new(false, "无法暂停 ETS2 线程，未执行切换。");
            try
            {
                if (!TryInspectRefreshSite(handle, address, requireAnchor, out var before) || before != current)
                    return new(false, "游戏环境在切换前已改变，请重试。");
                var error = WriteBytes(handle, address, next);
                if (error is not null) return new(false, error);
                return new(true, minute < 0 ? "已恢复原样，天空和光照重新跟随游戏时间。"
                                            : $"环境已切到 {FormatMinute(minute)}。");
            }
            finally { ResumeProcessThreads(threads); }
        }
    }

    private bool TryResolveLayout(nint handle, nuint baseAddress, uint moduleSize, uint pid,
                                  out GameLayout layout, out int environmentMinute)
    {
        GameLayout cached = default;
        var hasCached = false;
        lock (_cacheLock)
        {
            if (_cachedPid == pid && _cachedBase == (nint)baseAddress &&
                _cachedSize == moduleSize && _cachedLayout.EnvironmentRefreshRva != 0)
            {
                cached = _cachedLayout;
                hasCached = true;
            }
        }

        if (hasCached &&
            TryInspectRefreshSite(handle, baseAddress + cached.EnvironmentRefreshRva,
                                  cached.RequirePostAnchor, out environmentMinute))
        {
            layout = cached;
            return true;
        }

        lock (_cacheLock)
        {
            // Unsupported or temporarily unreadable images must not allocate
            // and rescan tens of megabytes on every timer tick. A validated
            // cached refresh site above still recovers immediately.
            if (_hasFailedScan && _failedPid == pid && _failedBase == (nint)baseAddress &&
                _failedSize == moduleSize &&
                _timeProvider.GetElapsedTime(_failedScanTimestamp) < FailedScanRetryDelay)
            {
                layout = default;
                environmentMinute = -1;
                return false;
            }
        }

        // Minor game updates can move the world-time global while leaving the
        // environment patch at the same RVA. Resolve both from the image before
        // falling back to historical offsets, then cache the resolved addresses.
        // A temporarily empty world pointer must not trigger a scan every tick.
        if (TryScanProcessImage(handle, baseAddress, moduleSize, out var scanned, out environmentMinute))
        {
            CacheLayout(pid, (nint)baseAddress, moduleSize, scanned);
            layout = scanned;
            return true;
        }

        foreach (var candidate in KnownLayouts)
        {
            if (moduleSize != 0 && (candidate.EnvironmentRefreshRva + 14 > moduleSize ||
                                    candidate.GameObjectRva + (nuint)IntPtr.Size > moduleSize))
                continue;
            if (TryInspectRefreshSite(handle, baseAddress + candidate.EnvironmentRefreshRva,
                                      candidate.RequirePostAnchor, out environmentMinute))
            {
                CacheLayout(pid, (nint)baseAddress, moduleSize, candidate);
                layout = candidate;
                return true;
            }
        }

        layout = default;
        environmentMinute = -1;
        lock (_cacheLock)
        {
            _failedPid = pid;
            _failedBase = (nint)baseAddress;
            _failedSize = moduleSize;
            _failedScanTimestamp = _timeProvider.GetTimestamp();
            _hasFailedScan = true;
        }
        return false;
    }

    private static bool TryScanProcessImage(nint handle, nuint baseAddress, uint moduleSize,
        out GameLayout layout, out int environmentMinute)
    {
        layout = default;
        environmentMinute = -1;
        return moduleSize >= 0x1000 && ReadExact(handle, baseAddress, 0x1000, out var header) &&
            TryScanImageLayout(header, moduleSize,
                (rva, size) => ReadExact(handle, baseAddress + rva, size, out var section) ? section : null,
                out layout, out environmentMinute);
    }

    private void CacheLayout(uint pid, nint baseAddress, uint moduleSize, GameLayout layout)
    {
        lock (_cacheLock)
        {
            _cachedPid = pid;
            _cachedBase = baseAddress;
            _cachedSize = moduleSize;
            _cachedLayout = layout;
            _hasFailedScan = false;
        }
    }

    private static bool TryInspectRefreshSite(nint handle, nuint address, bool requirePostAnchor,
                                              out int environmentMinute)
    {
        environmentMinute = -1;
        var readLength = requirePostAnchor ? 14 : 7;
        Span<byte> bytes = stackalloc byte[14];
        if (!ReadInto(handle, address, bytes[..readLength])) return false;
        if (!TryParseRefreshCode(bytes[..7], out environmentMinute)) return false;
        return !requirePostAnchor || bytes.Slice(7, 7).SequenceEqual(RefreshPostAnchor);
    }

    public static bool TryScanImageLayout(
        ReadOnlySpan<byte> header,
        uint moduleSize,
        Func<uint, int, byte[]?> readSection,
        out GameLayout layout,
        out int environmentMinute)
    {
        layout = default;
        environmentMinute = -1;

        if (header.Length < 0x100 || header[0] != (byte)'M' || header[1] != (byte)'Z')
            return false;
        var peOffset = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(0x3C, 4));
        if (peOffset < 0x40 || peOffset > header.Length - 24)
            return false;
        if (header[peOffset] != (byte)'P' || header[peOffset + 1] != (byte)'E' ||
            header[peOffset + 2] != 0 || header[peOffset + 3] != 0)
            return false;

        var sectionCount = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(peOffset + 6, 2));
        var optionalSize = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(peOffset + 20, 2));
        var sectionTable = peOffset + 24 + optionalSize;
        if (sectionCount == 0 || sectionCount > 32 ||
            sectionTable < 0 || sectionTable + sectionCount * 40 > header.Length)
            return false;

        nuint foundRefreshRva = 0;
        var foundEnvMinute = -1;
        var refreshHits = 0;
        nuint foundGameObjectRva = 0;
        var gameObjectConflict = false;

        for (var i = 0; i < sectionCount; i++)
        {
            var sec = header.Slice(sectionTable + i * 40, 40);
            var virtualSize = BinaryPrimitives.ReadUInt32LittleEndian(sec.Slice(8, 4));
            var rva = BinaryPrimitives.ReadUInt32LittleEndian(sec.Slice(12, 4));
            var characteristics = BinaryPrimitives.ReadUInt32LittleEndian(sec.Slice(36, 4));

            if ((characteristics & ImageScnMemExecute) == 0 || rva >= moduleSize)
                continue;
            var maxRemaining = moduleSize - rva;
            if (virtualSize == 0 || virtualSize > maxRemaining)
                virtualSize = maxRemaining;
            if (virtualSize < 32 || virtualSize > MaxScanSectionBytes)
                continue;

            var code = readSection(rva, (int)virtualSize);
            if (code is null) continue;
            var span = code.AsSpan();

            var searchOffset = 0;
            while (searchOffset <= span.Length - 7)
            {
                var rel = span.Slice(searchOffset).IndexOf(RefreshPostAnchor);
                if (rel < 0) break;
                var pos = searchOffset + rel;
                if (pos >= 7 && TryParseRefreshCode(span.Slice(pos - 7, 7), out var candidateMinute))
                {
                    refreshHits++;
                    if (refreshHits > 1) return false;
                    foundRefreshRva = rva + (uint)(pos - 7);
                    foundEnvMinute = candidateMinute;
                }
                searchOffset = pos + 1;
            }

            var objOffset = 0;
            while (objOffset <= span.Length - GameObjectAnchor.Length)
            {
                var rel = span.Slice(objOffset).IndexOf(GameObjectAnchor);
                if (rel < 0) break;
                var pos = objOffset + rel;
                for (var back = 7; back <= 32 && back <= pos; back++)
                {
                    var movPos = pos - back;
                    if (span[movPos] == 0x48 && span[movPos + 1] == 0x8B && span[movPos + 2] == 0x1D)
                    {
                        var disp = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(movPos + 3, 4));
                        var targetRva = (long)rva + movPos + 7 + disp;
                        if (targetRva > 0 && targetRva < moduleSize)
                        {
                            var candidateObj = (nuint)targetRva;
                            if (foundGameObjectRva == 0) foundGameObjectRva = candidateObj;
                            else if (foundGameObjectRva != candidateObj) gameObjectConflict = true;
                        }
                        break;
                    }
                }
                objOffset = pos + 1;
            }
        }

        if (refreshHits != 1 || foundRefreshRva == 0)
            return false;

        layout = new GameLayout(
            gameObjectConflict ? 0 : foundGameObjectRva,
            foundRefreshRva,
            RequirePostAnchor: true);
        environmentMinute = foundEnvMinute;
        return true;
    }

    private static int ReadWorldMinute(nint handle, nuint baseAddress, nuint gameObjectRva)
    {
        Span<byte> bytes = stackalloc byte[IntPtr.Size];
        if (!ReadInto(handle, baseAddress + gameObjectRva, bytes)) return -1;
        var objectAddress = IntPtr.Size == 8 ? BinaryPrimitives.ReadUInt64LittleEndian(bytes)
                                          : BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        if (objectAddress == 0 || !ReadInto(handle, (nuint)objectAddress + EnvironmentOffset, bytes)) return -1;
        var environmentAddress = IntPtr.Size == 8 ? BinaryPrimitives.ReadUInt64LittleEndian(bytes)
                                               : BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        if (environmentAddress == 0 ||
            !ReadInto(handle, (nuint)environmentAddress + WorldTimeOffset, bytes[..4])) return -1;
        return (int)(BinaryPrimitives.ReadUInt32LittleEndian(bytes) % DayMinutes);
    }

    private static byte[] MakePatch(int minute)
    {
        var bytes = new byte[7] { 0x41, 0xB8, 0, 0, 0, 0, 0x90 };
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(2, 4), minute);
        return bytes;
    }

    private static bool TryParseRefreshCode(ReadOnlySpan<byte> bytes, out int environmentMinute)
    {
        environmentMinute = -1;
        if (bytes.Length != 7) return false;
        if (bytes.SequenceEqual(Original)) return true;
        if (bytes[0] == 0x41 && bytes[1] == 0xB8 && bytes[6] == 0x90)
        {
            var minute = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(2, 4));
            if (minute is >= 0 and < DayMinutes)
            {
                environmentMinute = minute;
                return true;
            }
        }
        return false;
    }

    private static string FormatMinute(int minute) => $"{minute / 60:00}:{minute % 60:00}";

    private static uint FindProcessId()
    {
        var snapshot = CreateToolhelp32Snapshot(SnapshotFlags.Process, 0);
        if (snapshot == InvalidHandleValue) return 0;
        try
        {
            var entry = new ProcessEntry32 { Size = (uint)Marshal.SizeOf<ProcessEntry32>() };
            if (!Process32First(snapshot, ref entry)) return 0;
            do
            {
                if (string.Equals(entry.ExeFile, TargetProcess, StringComparison.OrdinalIgnoreCase))
                    return entry.ProcessId;
            } while (Process32Next(snapshot, ref entry));
            return 0;
        }
        finally { CloseHandle(snapshot); }
    }

    private static bool FindModuleInfo(uint pid, out nint baseAddress, out uint baseSize, out bool accessDenied)
    {
        baseAddress = 0;
        baseSize = 0;
        var snapshot = CreateToolhelp32Snapshot(SnapshotFlags.Module | SnapshotFlags.Module32, pid);
        if (snapshot == InvalidHandleValue)
        {
            accessDenied = Marshal.GetLastWin32Error() == ErrorAccessDenied;
            return false;
        }
        accessDenied = false;
        try
        {
            var entry = new ModuleEntry32 { Size = (uint)Marshal.SizeOf<ModuleEntry32>() };
            if (!Module32First(snapshot, ref entry)) return false;
            baseAddress = entry.BaseAddress;
            baseSize = entry.BaseSize;
            return baseAddress != 0;
        }
        finally { CloseHandle(snapshot); }
    }

    private static bool ReadExact(nint process, nuint address, int size, out byte[] bytes)
    {
        bytes = new byte[size];
        return ReadInto(process, address, bytes);
    }

    private static bool ReadInto(nint process, nuint address, Span<byte> bytes) =>
        !bytes.IsEmpty && ReadProcessMemory(process, (nint)address,
            ref MemoryMarshal.GetReference(bytes), (nuint)bytes.Length, out var read) && read == (nuint)bytes.Length;

    private static string? WriteBytes(nint process, nuint address, byte[] bytes)
    {
        var length = (nuint)bytes.Length;
        if (!VirtualProtectEx(process, (nint)address, length, PageExecuteReadWrite, out var oldProtect))
            return $"无法修改 ETS2 环境（Windows 错误 {Marshal.GetLastWin32Error()}）。";
        string? error = null;
        try
        {
            if (!WriteProcessMemory(process, (nint)address, bytes, length, out var written))
                error = $"环境写入失败（Windows 错误 {Marshal.GetLastWin32Error()}）。";
            else if (written != length)
                error = "环境写入不完整，请重启 ETS2。";
            else if (!FlushInstructionCache(process, (nint)address, length))
                error = $"环境刷新失败（Windows 错误 {Marshal.GetLastWin32Error()}）。";
        }
        finally
        {
            if (!VirtualProtectEx(process, (nint)address, length, oldProtect, out _))
                error = $"无法还原内存保护（Windows 错误 {Marshal.GetLastWin32Error()}），请重启 ETS2。";
        }
        if (error is not null) return error;
        return ReadExact(process, address, bytes.Length, out var verify) && verify.SequenceEqual(bytes)
            ? null : "环境写入后校验失败，请检查游戏状态。";
    }

    private static List<nint> SuspendProcessThreads(uint pid)
    {
        var handles = new List<nint>();
        var snapshot = CreateToolhelp32Snapshot(SnapshotFlags.Thread, 0);
        if (snapshot == InvalidHandleValue) return handles;
        try
        {
            var entry = new ThreadEntry32 { Size = (uint)Marshal.SizeOf<ThreadEntry32>() };
            if (!Thread32First(snapshot, ref entry)) return handles;
            do
            {
                if (entry.OwnerProcessId != pid) continue;
                var thread = OpenThread(ThreadSuspendResume | ThreadQueryInformation, false, entry.ThreadId);
                if (thread == 0) continue;
                if (SuspendThread(thread) == uint.MaxValue) CloseHandle(thread);
                else handles.Add(thread);
            } while (Thread32Next(snapshot, ref entry));
        }
        finally { CloseHandle(snapshot); }
        return handles;
    }

    private static void ResumeProcessThreads(List<nint> handles)
    {
        for (var i = handles.Count - 1; i >= 0; i--)
        {
            ResumeThread(handles[i]);
            CloseHandle(handles[i]);
        }
    }

    private const nint InvalidHandleValue = -1;
    private const uint PageExecuteReadWrite = 0x40;
    private const uint ThreadSuspendResume = 0x0002;
    private const uint ThreadQueryInformation = 0x0040;

    [Flags] private enum ProcessAccess : uint
    {
        QueryInformation = 0x0400,
        QueryLimitedInformation = 0x1000,
        VmRead = 0x0010,
        VmWrite = 0x0020,
        VmOperation = 0x0008,
        Synchronize = 0x00100000,
    }
    [Flags] private enum SnapshotFlags : uint { Process = 0x2, Thread = 0x4, Module = 0x8, Module32 = 0x10 }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32
    {
        public uint Size, Usage, ProcessId;
        public nint DefaultHeapId;
        public uint ModuleId, Threads, ParentProcessId;
        public int Priority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string? ExeFile;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ModuleEntry32
    {
        public uint Size, ModuleId, ProcessId, GlobalUsage, ProcessUsage;
        public nint BaseAddress;
        public uint BaseSize;
        public nint ModuleHandle;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string? ModuleName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string? Path;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ThreadEntry32
    {
        public uint Size, Usage, ThreadId, OwnerProcessId;
        public int BasePriority;
        public int DeltaPriority;
        public uint Flags;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateToolhelp32Snapshot(SnapshotFlags flags, uint processId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32First(nint snapshot, ref ProcessEntry32 entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32Next(nint snapshot, ref ProcessEntry32 entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Module32First(nint snapshot, ref ModuleEntry32 entry);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool Thread32First(nint snapshot, ref ThreadEntry32 entry);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool Thread32Next(nint snapshot, ref ThreadEntry32 entry);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(ProcessAccess access, bool inherit, uint processId);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenThread(uint access, bool inherit, uint threadId);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint SuspendThread(nint thread);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(nint thread);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(nint process, nint address, ref byte buffer, nuint size, out nuint read);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteProcessMemory(nint process, nint address, byte[] buffer, nuint size, out nuint written);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualProtectEx(nint process, nint address, nuint size,
                                                uint protection, out uint oldProtection);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FlushInstructionCache(nint process, nint address, nuint size);
}
