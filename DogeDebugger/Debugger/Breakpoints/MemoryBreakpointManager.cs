using System.Runtime.InteropServices;
using DogeDebugger.Core.Native;
using DogeDebugger.Core.Process;

namespace DogeDebugger.Debugger.Breakpoints;

[Flags]
public enum MemoryBreakpointAccess { Read = 1, Write = 2, Execute = 4, ReadWrite = Read | Write, Any = ReadWrite | Execute }

public sealed class MemoryBreakpointEntry
{
    public required ulong Address { get; init; }
    public required int Size { get; init; }
    public required MemoryBreakpointAccess Access { get; init; }
    public ulong PageAddress { get; internal init; }
    public uint OriginalProtection { get; internal init; }
    public long HitCount { get; internal set; }
    public ulong LastInstruction { get; internal set; }
    public ulong LastAccessAddress { get; internal set; }
    public uint LastThreadId { get; internal set; }
    public bool IsArmed { get; internal set; }
    public string AddressText => $"0x{Address:X}";
    public string InstructionText => LastInstruction == 0 ? "—" : $"0x{LastInstruction:X}";
    public string AccessText => Access switch
    {
        MemoryBreakpointAccess.Read => "读取",
        MemoryBreakpointAccess.Write => "写入",
        MemoryBreakpointAccess.Execute => "执行",
        MemoryBreakpointAccess.ReadWrite => "读写",
        _ => "任意访问"
    };
}

/// <summary>
/// Owns PAGE_GUARD watches. Mutations are serialized on the paused debugger
/// thread. One range per page avoids ambiguous ownership of page protection.
/// </summary>
public sealed class MemoryBreakpointManager
{
    private readonly TargetProcess _target;
    private readonly Func<Func<bool>, bool> _mutate;
    private readonly object _gate = new();
    private readonly Dictionary<ulong, MemoryBreakpointEntry> _pages = [];
    private static readonly ulong PageSize = (ulong)Environment.SystemPageSize;

    internal MemoryBreakpointManager(TargetProcess target, Func<Func<bool>, bool> mutate)
    {
        _target = target;
        _mutate = mutate;
    }

    public event Action? Changed;
    public IReadOnlyList<MemoryBreakpointEntry> Entries
    {
        get { lock (_gate) return _pages.Values.OrderBy(e => e.Address).ToArray(); }
    }

    public bool Add(ulong address, int size, MemoryBreakpointAccess access) => _mutate(() => AddCore(address, size, access));
    public bool Remove(ulong address) => _mutate(() => RemoveCore(address));

    private bool AddCore(ulong address, int size, MemoryBreakpointAccess access)
    {
        if (address == 0 || size <= 0 || size > (int)PageSize || access == 0 || (access & ~MemoryBreakpointAccess.Any) != 0 ||
            (!_target.Is64Bit && address > uint.MaxValue)) return false;
        ulong page = address & ~(PageSize - 1);
        if ((ulong)size > PageSize - (address - page)) return false;
        lock (_gate)
        {
            if (_pages.ContainsKey(page) || NativeMethods.VirtualQueryEx(_target.Handle, (UIntPtr)page,
                    out NativeMethods.MemoryBasicInformation64 info, (UIntPtr)Marshal.SizeOf<NativeMethods.MemoryBasicInformation64>()) == UIntPtr.Zero ||
                info.State != NativeMethods.MemCommit || (info.Protect & (NativeMethods.PageGuard | NativeMethods.PageNoAccess)) != 0)
                return false;
            if (!Protect(page, info.Protect | NativeMethods.PageGuard)) return false;
            _pages.Add(page, new MemoryBreakpointEntry
            {
                Address = address,
                Size = size,
                Access = access,
                PageAddress = page,
                OriginalProtection = info.Protect,
                IsArmed = true
            });
        }
        Changed?.Invoke();
        return true;
    }

    private bool RemoveCore(ulong address)
    {
        ulong page = address & ~(PageSize - 1);
        lock (_gate)
        {
            if (!_pages.TryGetValue(page, out var entry) || entry.Address != address || !Protect(page, entry.OriginalProtection))
                return false;
            _pages.Remove(page);
        }
        Changed?.Invoke();
        return true;
    }

    internal bool HandleGuard(ulong address, ulong operation, ulong instruction, uint threadId, out bool matches)
    {
        matches = false;
        lock (_gate)
        {
            if (!_pages.TryGetValue(address & ~(PageSize - 1), out var entry)) return false;
            entry.IsArmed = false;
            MemoryBreakpointAccess access = operation switch { 0 => MemoryBreakpointAccess.Read, 1 => MemoryBreakpointAccess.Write, 8 => MemoryBreakpointAccess.Execute, _ => 0 };
            matches = address >= entry.Address && address - entry.Address < (uint)entry.Size && (entry.Access & access) != 0;
            if (matches)
            {
                entry.HitCount++;
                entry.LastInstruction = instruction;
                entry.LastAccessAddress = address;
                entry.LastThreadId = threadId;
            }
        }
        Changed?.Invoke();
        return true;
    }

    internal bool Rearm()
    {
        lock (_gate)
        {
            foreach (var entry in _pages.Values.Where(e => !e.IsArmed))
            {
                if (!Protect(entry.PageAddress, entry.OriginalProtection | NativeMethods.PageGuard)) return false;
                entry.IsArmed = true;
            }
        }
        return true;
    }

    internal bool Reset(bool restore)
    {
        lock (_gate)
        {
            foreach (var entry in _pages.Values.ToArray())
            {
                if (restore && !Protect(entry.PageAddress, entry.OriginalProtection)) return false;
                _pages.Remove(entry.PageAddress);
            }
        }
        Changed?.Invoke();
        return true;
    }

    private bool Protect(ulong page, uint protection) => NativeMethods.VirtualProtectEx(
        _target.Handle, (UIntPtr)page, (UIntPtr)PageSize, protection, out _);
}
