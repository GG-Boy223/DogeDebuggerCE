using System.Globalization;
using System.Text;
using DogeDebugger.Core.Memory;
using DogeDebugger.Core.Native;
using DogeDebugger.Core.Process;

namespace DogeDebugger.Core.Search;

public sealed partial class MemoryValueScanner
{
    private const int ChunkSize = 1024 * 1024;

    private readonly MemoryRegionCatalog _regions;

    public MemoryValueScanner(MemoryRegionCatalog regions)
    {
        _regions = regions;
    }

    public MemoryValueScanResult InitialScan(
        ITargetProcess process, MemoryValueScanOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(process); ArgumentNullException.ThrowIfNull(options);
        var captured = options.Snapshot();
        return WithDisplayContext(captured, InitialScanCore(process, captured, cancellationToken));
    }
    private static MemoryValueScanResult WithDisplayContext(MemoryValueScanOptions options, MemoryValueScanResult result)
    {
        int allWidth = MemoryScanDisplayContext.AllWidth(options);
        foreach (var row in result.Matches) row.SetDisplayContext(options.Kind, MemoryScanDisplayContext.Width(options, row, allWidth));
        return result;
    }
    private MemoryValueScanResult InitialScanCore(
        ITargetProcess process, MemoryValueScanOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(process);
        ArgumentNullException.ThrowIfNull(options);
        ValidateOptions(options);
        if (options.Kind == MemoryValueKind.AllTypes && options.IncludeCustomTypes) return InitialAllScan(process, options.Snapshot(), cancellationToken);
        if (options.Kind == MemoryValueKind.Custom) return InitialCustomScan(process, options.Snapshot(), cancellationToken);
        if (options.Kind == MemoryValueKind.Binary) return InitialBitScan(process, options.Snapshot(), cancellationToken);
        if (options.Kind == MemoryValueKind.Grouped) return InitialGroupScan(process, options.Snapshot(), cancellationToken);
        if (options.Percentage || options.Comparison is MemoryValueComparison.Changed or MemoryValueComparison.Unchanged or
            MemoryValueComparison.Increased or MemoryValueComparison.Decreased or MemoryValueComparison.IncreasedBy or MemoryValueComparison.DecreasedBy)
            throw new InvalidOperationException("This comparison requires a previous scan.");
        if (MemoryValueSample.IsString(options.Kind)) return InitialStringScan(process, options, cancellationToken);
        if (options.Kind == MemoryValueKind.ByteArray) return InitialAobScan(process, options, cancellationToken);
        return InitialNumericScan(process, options, cancellationToken);
    }

    public MemoryValueScanResult NextScan(
        ITargetProcess process, IReadOnlyList<MemoryValueMatch> previousMatches,
        MemoryValueScanOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(process); ArgumentNullException.ThrowIfNull(previousMatches); ArgumentNullException.ThrowIfNull(options);
        var captured = options.Snapshot();
        return WithDisplayContext(captured, NextScanCore(process, previousMatches, captured, cancellationToken));
    }
    private MemoryValueScanResult NextScanCore(
        ITargetProcess process, IReadOnlyList<MemoryValueMatch> previousMatches,
        MemoryValueScanOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(process);
        ArgumentNullException.ThrowIfNull(previousMatches);
        ArgumentNullException.ThrowIfNull(options);
        ValidateOptions(options);
        if (options.Kind == MemoryValueKind.AllTypes && options.IncludeCustomTypes) return NextAllScan(process, previousMatches, options.Snapshot(), cancellationToken);
        if (options.Kind == MemoryValueKind.Custom) return NextCustomScan(process, previousMatches, options.Snapshot(), cancellationToken);
        if (options.Kind == MemoryValueKind.Binary) return NextBitScan(process, previousMatches, options.Snapshot(), cancellationToken);
        if (options.Kind == MemoryValueKind.Grouped) return NextGroupScan(process, previousMatches, options.Snapshot(), cancellationToken);
        if (MemoryValueSample.IsString(options.Kind)) return NextStringScan(process, previousMatches, options, cancellationToken);
        if (options.Kind == MemoryValueKind.ByteArray) return NextAobScan(process, previousMatches, options, cancellationToken);
        return NextNumericScan(process, previousMatches, options, cancellationToken);
    }

    private static bool ShouldScan(MemoryRegionInfo region, MemoryValueScanOptions options)
    {
        if (region.State != NativeMethods.MemCommit)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(options.ModuleName) &&
            !string.Equals(
                region.ModuleName,
                options.ModuleName,
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (options.RequireWritable is bool requireWritable &&
            region.IsWritable != requireWritable)
        {
            return false;
        }

        if (options.RequireExecutable is bool requireExecutable &&
            region.IsExecutable != requireExecutable)
        {
            return false;
        }

        if (options.RequireCopyOnWrite is bool requireCopyOnWrite &&
            region.IsCopyOnWrite != requireCopyOnWrite)
        {
            return false;
        }

        if (options.WritableOnly && !region.IsWritable)
        {
            return false;
        }

        if (options.ExecutableOnly && !region.IsExecutable)
        {
            return false;
        }

        return region.Type switch
        {
            NativeMethods.MemPrivate => options.SearchPrivateMemory,
            NativeMethods.MemImage => options.SearchImageMemory,
            NativeMethods.MemMapped => options.SearchMappedMemory,
            _ => false
        };
    }

    private static void ValidateOptions(MemoryValueScanOptions options)
    {
        if (!Enum.IsDefined(options.Kind) || !Enum.IsDefined(options.Comparison) || !Enum.IsDefined(options.FloatMode))
            throw new ArgumentException("Invalid scan type, comparison or floating-point mode.");
        MemoryScanNumericTypeSelection.Validate(options);
        if (options.EndAddress < options.StartAddress) throw new ArgumentException("End address must not precede start address.");
        if (options.Percentage && (options.Kind is MemoryValueKind.ByteArray or MemoryValueKind.Utf8String or MemoryValueKind.Utf16String ||
            options.Comparison is not (MemoryValueComparison.Between or MemoryValueComparison.IncreasedBy or MemoryValueComparison.DecreasedBy)))
            throw new ArgumentException("Percentage ranges are only valid for numeric between/increased-by/decreased-by rescans.");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaximumResults);
        if (options.Kind != MemoryValueKind.Grouped)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.Alignment);
            _ = MemoryScanAddressFilter.FromOptions(options);
        }
    }

    private static string FormatValue(
        ReadOnlySpan<byte> bytes,
        MemoryValueKind kind,
        bool ignoreCase,
        Encoding textEncoding)
    {
        return kind switch
        {
            MemoryValueKind.Byte => bytes[0].ToString(CultureInfo.InvariantCulture),
            MemoryValueKind.SByte => unchecked((sbyte)bytes[0]).ToString(CultureInfo.InvariantCulture),
            MemoryValueKind.Int16 => BitConverter.ToInt16(bytes).ToString(CultureInfo.InvariantCulture),
            MemoryValueKind.UInt16 => BitConverter.ToUInt16(bytes).ToString(CultureInfo.InvariantCulture),
            MemoryValueKind.Int32 => BitConverter.ToInt32(bytes).ToString(CultureInfo.InvariantCulture),
            MemoryValueKind.UInt32 => BitConverter.ToUInt32(bytes).ToString(CultureInfo.InvariantCulture),
            MemoryValueKind.Int64 => BitConverter.ToInt64(bytes).ToString(CultureInfo.InvariantCulture),
            MemoryValueKind.UInt64 => BitConverter.ToUInt64(bytes).ToString(CultureInfo.InvariantCulture),
            MemoryValueKind.Single => BitConverter.ToSingle(bytes).ToString("R", CultureInfo.InvariantCulture),
            MemoryValueKind.Double => BitConverter.ToDouble(bytes).ToString("R", CultureInfo.InvariantCulture),
            MemoryValueKind.Utf8String => textEncoding.GetString(bytes),
            MemoryValueKind.Utf16String => Encoding.Unicode.GetString(bytes),
            _ => Convert.ToHexString(bytes)
        };
    }

    private MemoryValueScanResult InitialAobScan(
        ITargetProcess process,
        MemoryValueScanOptions options,
        CancellationToken cancellationToken)
    {
        if (options.Comparison is not (MemoryValueComparison.Exact or MemoryValueComparison.NotEqual))
            throw new NotSupportedException("An initial byte-array scan requires an exact or not-equal pattern.");
        if (!BytePattern.TryParse(
                options.Value,
                out BytePattern? pattern,
                out string error) ||
            pattern is null)
        {
            throw new FormatException(error);
        }
        ValidatePatternWidth(pattern.Length);

        List<MemoryValueMatch> matches = [];
        ulong scanned = 0;
        var filter = MemoryScanAddressFilter.FromOptions(options);
        byte[] buffer = new byte[ChunkSize + pattern.Length - 1];
        foreach (var range in ScanRanges(process, options, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            ulong end = range.End;
            ulong cursor = range.Start;
            while (cursor < end)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!filter.TryNext(cursor, end, out cursor)) break;
                MemoryScanWindow window = MemoryScanWindow.Create(end - cursor, ChunkSize, pattern.Length);
                int read = ReadScanWindow(process,
                    cursor,
                    buffer.AsSpan(0, window.ReadLength));
                scanned += (ulong)read;
                if (read < pattern.Length)
                {
                    cursor += (uint)window.Advance(read, pattern.Length, cursor);
                    continue;
                }

                int candidateCount = window.CandidateCount(read, pattern.Length);
                int iteration = 0;
                for (int offset = filter.FirstOffset(cursor, candidateCount);
                     offset < candidateCount; offset = filter.NextOffset(offset, candidateCount))
                {
                    if ((iteration++ & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                    bool equal = pattern.Matches(buffer.AsSpan(offset, pattern.Length));
                    if (options.Comparison == MemoryValueComparison.Exact ? !equal : equal)
                    {
                        continue;
                    }

                    byte[] currentBytes = buffer
                        .AsSpan(offset, pattern.Length)
                        .ToArray();
                    matches.Add(new MemoryValueMatch
                    {
                        Address = cursor + (ulong)offset,
                        Kind = MemoryValueKind.ByteArray,
                        PreviousBytes = currentBytes,
                        CurrentBytes = currentBytes,
                        PreviousValueText = string.Join(' ', currentBytes.Select(static value => value.ToString("X2"))),
                        DisplayValue = string.Join(' ', currentBytes.Select(static value => value.ToString("X2")))
                    });
                    if (matches.Count >= options.MaximumResults)
                    {
                        return new MemoryValueScanResult
                        {
                            Truncated = true,
                            ScannedBytes = scanned,
                            Matches = matches
                        };
                    }
                }

                cursor += (uint)window.Advance(read, pattern.Length, cursor);
            }
        }

        return new MemoryValueScanResult
        {
            ScannedBytes = scanned,
            Matches = matches
        };
    }

    private static MemoryValueScanResult NextAobScan(
        ITargetProcess process,
        IReadOnlyList<MemoryValueMatch> previousMatches,
        MemoryValueScanOptions options,
        CancellationToken cancellationToken)
    {
        if (options.Comparison is not (MemoryValueComparison.Exact or MemoryValueComparison.NotEqual or
            MemoryValueComparison.Changed or MemoryValueComparison.Unchanged or MemoryValueComparison.UnknownInitialValue))
            throw new NotSupportedException("Byte-array rescans support exact, not-equal, changed, unchanged and a new baseline.");
        if (previousMatches.Any(match => match.Kind != MemoryValueKind.ByteArray))
            throw new InvalidOperationException("The value type changed after the first scan.");
        BytePattern? pattern = null;
        if (options.Comparison is MemoryValueComparison.Exact or MemoryValueComparison.NotEqual)
        {
            if (!BytePattern.TryParse(options.Value, out pattern, out string error) || pattern is null) throw new FormatException(error);
            ValidatePatternWidth(pattern.Length);
        }
        List<MemoryValueMatch> matches = [];
        ulong scanned = 0;
        foreach (MemoryValueMatch previous in previousMatches)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int width = pattern?.Length ?? previous.CurrentBytes.Length;
            ValidatePatternWidth(width);
            if (!FitsScanRange(previous.Address, width, options)) continue;
            byte[] currentBytes = process.ReadBytes(
                previous.Address,
                width);
            scanned += (uint)currentBytes.Length;
            if (currentBytes.Length != width) continue;
            bool equal = pattern?.Matches(currentBytes) ?? currentBytes.AsSpan().SequenceEqual(previous.CurrentBytes);
            bool matched = options.Comparison switch
            {
                MemoryValueComparison.Exact or MemoryValueComparison.Unchanged => equal,
                MemoryValueComparison.NotEqual or MemoryValueComparison.Changed => !equal,
                _ => true
            };
            if (!matched) continue;

            matches.Add(new MemoryValueMatch
            {
                Address = previous.Address,
                Kind = MemoryValueKind.ByteArray,
                PreviousBytes = previous.CurrentBytes,
                CurrentBytes = currentBytes,
                PreviousValueText = string.Join(' ', previous.CurrentBytes.Select(static value => value.ToString("X2"))),
                DisplayValue = string.Join(' ', currentBytes.Select(static value => value.ToString("X2")))
            });
            if (matches.Count >= options.MaximumResults) return new() { Matches = matches, ScannedBytes = scanned, Truncated = true };
        }

        return new MemoryValueScanResult
        {
            ScannedBytes = scanned,
            Matches = matches
        };
    }

    private static void ValidatePatternWidth(int width)
    {
        if (width is < 1 or > 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(width), "Byte pattern width must be between 1 byte and 1 MiB.");
    }

}
