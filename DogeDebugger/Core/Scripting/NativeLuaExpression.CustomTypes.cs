using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using DogeDebugger.Core.Search;

namespace DogeDebugger.Core.Scripting;

internal sealed unsafe partial class NativeLuaExpression
{
    private readonly Guid _customOwnerId = Guid.NewGuid();
    [StructLayout(LayoutKind.Sequential)]
    private struct CustomRequest
    {
        public int Operation;
        public long Id, Revision;
        public ulong Address;
        public byte* Input;
        public int InputSize;
        public byte* Output;
        public int Capacity, Written;
    }
    private byte[] CustomOperation(int operation, MemoryCustomTypeInfo? type, ReadOnlyMemory<byte> input, ulong address, int capacity)
    {
        byte[] output = new byte[capacity];
        int written = CustomOperationInto(operation, type, input.Span, address, output);
        return output.AsSpan(0, written).ToArray();
    }
    private int CustomOperationInto(int operation, MemoryCustomTypeInfo? type, ReadOnlySpan<byte> input, ulong address, Span<byte> output)
    {
        ObjectDisposedException.ThrowIf(_handle.IsClosed, this);
        if (operation != 5) _callbacks.Cancellation.ThrowIfCancellationRequested();
        Span<byte> error = stackalloc byte[2048]; error.Clear();
        fixed (byte* errorPointer = error)
        fixed (byte* data = input)
        fixed (byte* result = output)
        {
            CustomRequest request = new() { Operation = operation, Id = type?.Id ?? 0, Revision = type?.Revision ?? 0,
                Address = address, Input = data, InputSize = input.Length, Output = result, Capacity = output.Length };
            if (CustomNative(_handle, ref request, errorPointer, error.Length) == 0)
            {
                _callbacks.Cancellation.ThrowIfCancellationRequested();
                int end = error.IndexOf((byte)0);
                throw new FormatException(Encoding.UTF8.GetString(end < 0 ? error : error[..end]));
            }
            if ((uint)request.Written > (uint)output.Length) throw new FormatException("Invalid custom type transfer length.");
            return request.Written;
        }
    }
    private static IReadOnlyList<MemoryCustomTypeInfo> ReadCustomDescriptions(byte[] bytes)
    {
        List<MemoryCustomTypeInfo> descriptions = [];
        ReadOnlySpan<byte> remaining = bytes;
        while (!remaining.IsEmpty)
        {
            if (remaining.Length < 32) throw new FormatException("Incomplete custom type metadata.");
            long id = BinaryPrimitives.ReadInt64LittleEndian(remaining), revision = BinaryPrimitives.ReadInt64LittleEndian(remaining[8..]);
            int size = BinaryPrimitives.ReadInt32LittleEndian(remaining[16..]);
            var kind = (MemoryCustomValueKind)BinaryPrimitives.ReadInt32LittleEndian(remaining[20..]);
            int alignment = BinaryPrimitives.ReadInt32LittleEndian(remaining[24..]), nameLength = BinaryPrimitives.ReadInt32LittleEndian(remaining[28..]);
            if (id < 1 || revision < 1 || size is < 1 or > 65536 || !Enum.IsDefined(kind) || alignment < 1 || nameLength is < 1 or > 512 || nameLength > remaining.Length - 32)
                throw new FormatException("Invalid custom type metadata.");
            string name = new UTF8Encoding(false, true).GetString(remaining.Slice(32, nameLength));
            descriptions.Add(new(id, revision, name, size, kind, alignment)); remaining = remaining[(32 + nameLength)..];
        }
        return descriptions.OrderBy(type => type.Id).ToArray();
    }
    internal IReadOnlyList<MemoryCustomTypeInfo> GetCustomTypes() => ReadCustomDescriptions(CustomOperation(1, null, ReadOnlyMemory<byte>.Empty, 0, 128 * 544));
    internal MemoryCustomType GetCustomType(string name)
    {
        var info = ReadCustomDescriptions(CustomOperation(0, null, Encoding.UTF8.GetBytes(name), 0, 544)).Single();
        return new(_customOwnerId, info, (bytes, address, output) => CustomOperationInto(2, info, bytes, address, output),
            (value, address) => CustomOperation(3, info, value, address, info.ByteSize));
    }
    internal IDisposable PinCustomScan(MemoryCustomType type, CancellationToken cancellation)
    {
        CustomOperationInto(4, type.Info, [], 0, []);
        var previous = _callbacks.Cancellation; _callbacks.Cancellation = cancellation;
        return new CustomScanLease(this, type.Info, previous);
    }
    private sealed class CustomScanLease(NativeLuaExpression owner, MemoryCustomTypeInfo type, CancellationToken previous) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return; _disposed = true;
            owner._callbacks.Cancellation = previous;
            owner.CustomOperationInto(5, type, [], 0, []);
        }
    }
    [LibraryImport("DogeLua", EntryPoint = "dd_lua_custom")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int CustomNative(LuaHandle host, ref CustomRequest request, byte* error, int errorSize);
}
