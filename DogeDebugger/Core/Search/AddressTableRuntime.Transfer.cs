using System.Globalization;
using System.Xml.Linq;

namespace DogeDebugger.Core.Search;

public sealed partial class AddressTableRuntime
{
    private CheatTableEntry[] TransferRoots(IEnumerable<CheatTableEntry> entries)
    {
        var selected = entries.ToHashSet();
        foreach (var entry in selected) RequireEntry(entry);
        List<CheatTableEntry> roots = [];
        void Visit(CheatTableEntry entry, bool selectedAncestor)
        {
            bool chosen = selected.Contains(entry);
            if (chosen && !selectedAncestor) roots.Add(entry);
            foreach (var child in entry.Children) Visit(child, selectedAncestor || chosen);
        }
        foreach (var entry in Document.Entries) Visit(entry, false);
        return roots.ToArray();
    }
    public async Task<AddressEntryTransfer> PrepareEntryCopyAsync(IEnumerable<CheatTableEntry> entries, CancellationToken token = default)
    {
        CheatTableEntry[] requested = entries.Distinct().ToArray();
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return await Task.Run(() =>
            {
                CheatTableEntry[] roots = TransferRoots(requested);
                if (roots.Length == 0) throw new InvalidOperationException("请先选择要复制的条目。");
                return new AddressEntryTransfer(Document.DocumentIdentity, roots);
            }, token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }
    public async Task<AddressTableBatchResult> CutEntriesAsync(AddressEntryTransfer transfer, CancellationToken token = default)
    {
        int removed = 0; List<AddressTableBatchIssue> issues = [];
        var snapshot = await RunAsync(() =>
        {
            if (transfer.SourceDocument != Document.DocumentIdentity) throw new InvalidOperationException("复制后地址表已更换，源条目未删除。");
            void ValidateDefinitions()
            {
                for (int i = 0; i < transfer.Roots.Length; i++)
                {
                    RequireEntry(transfer.Roots[i]);
                    if (!XNode.DeepEquals(transfer.Definitions[i], transfer.Roots[i].ToXml()))
                        throw new InvalidOperationException("复制后条目定义已变化，源条目未删除。请重新剪切。");
                }
            }
            ValidateDefinitions();
            var roots = TransferRoots(transfer.Roots);
            var nodes = roots.SelectMany(Descendants).ToArray();
            ValidateTransferNodes(nodes);
            var containers = roots.Select(entry => LuaParent(entry)?.Children ?? Document.Entries).ToArray();
            int anchor = Array.IndexOf(Document.EnumerateEntries().ToArray(), _selectionFocus);
            var failures = DestroyRecords(nodes, () =>
            {
                for (int i = 0; i < roots.Length; i++) containers[i].Remove(roots[i]);
            }, validateAfterDeactivate: ValidateDefinitions);
            removed = nodes.Length;
            issues.AddRange(failures.Select(error => new AddressTableBatchIssue(roots[0], error, true)));
            SelectionSnapshot();
            var remaining = Document.EnumerateEntries().ToArray();
            if (_selection.Count == 0 && remaining.Length > 0) LuaSelectRecord(remaining[Math.Clamp(anchor, 0, remaining.Length - 1)]);
            return Refresh(false);
        }, token);
        return new(snapshot, removed, issues);
    }
    private void ValidateTransferNodes(IEnumerable<CheatTableEntry> nodes)
    {
        foreach (var entry in nodes)
        {
            if (_luaEditDepths.GetValueOrDefault(entry) > 0) throw new InvalidOperationException($"{entry.Description} 正在由 Lua 编辑，请在 endEdit 后移动或剪切。");
            if (_destructionReserved.Contains(entry) || _luaRecordOperations.Contains(entry) || _luaRecordReads.Contains(entry) ||
                _addresses!.IsEvaluating(entry) || GetRecord(entry).IsChangingActivation || GetRecord(entry).IsConvertingCustom)
                throw new InvalidOperationException($"{entry.Description} 正在执行回调，暂时不能移动或剪切。");
        }
    }
    private static int TreeHeight(CheatTableEntry entry) => entry.Children.Count == 0 ? 0 : 1 + entry.Children.Max(TreeHeight);
    private (List<CheatTableEntry> Siblings, CheatTableEntry? Parent, int Index) TransferDestination(CheatTableEntry? target, AddressEntryPlacement placement)
    {
        if (!Enum.IsDefined(placement)) throw new ArgumentOutOfRangeException(nameof(placement));
        if (placement == AddressEntryPlacement.RootEnd || target is null) return (Document.Entries, null, Document.Entries.Count);
        RequireEntry(target);
        var parent = placement == AddressEntryPlacement.Child ? target : LuaParent(target);
        var siblings = parent?.Children ?? Document.Entries;
        int index = placement == AddressEntryPlacement.Child ? siblings.Count : siblings.IndexOf(target) + (placement == AddressEntryPlacement.After ? 1 : 0);
        return (siblings, parent, index);
    }
    private void ValidateDestinationDepth(IEnumerable<CheatTableEntry> roots, CheatTableEntry? parent)
    {
        int depth = 0;
        for (var ancestor = parent; ancestor is not null; ancestor = LuaParent(ancestor))
        {
            if (_destructionReserved.Contains(ancestor) || _luaEditDepths.GetValueOrDefault(ancestor) > 0)
                throw new InvalidOperationException("目标分组正在被编辑或销毁。");
            depth++;
        }
        if (roots.Any(entry => depth + TreeHeight(entry) > 128)) throw new InvalidOperationException("移动或粘贴后条目层级超过 128 层。");
    }
    public async Task<AddressTableSnapshot> PasteEntriesAsync(string xml, CheatTableEntry? target = null,
        AddressEntryPlacement placement = AddressEntryPlacement.After, AddressEntryPasteOptions? options = null, CancellationToken token = default)
    {
        CheatTableEntry[] roots = (await Task.Run(() => AddressEntryTransferCodec.Parse(xml), token).ConfigureAwait(false)).ToArray();
        return await RunAsync(() =>
        {
            var destination = TransferDestination(target, placement);
            ValidateDestinationDepth(roots, destination.Parent);
            ApplyPasteOptions(roots, options ?? new());
            HashSet<int> ids = Document.EnumerateEntries().Where(entry => entry.Id.HasValue).Select(entry => entry.Id!.Value).ToHashSet();
            int maximum = ids.Count == 0 ? -1 : ids.Max();
            foreach (var entry in roots.SelectMany(Descendants))
            {
                if (entry.Id is not int id || id < 0 || !ids.Add(id))
                {
                    maximum = checked(maximum + 1);
                    entry.Id = maximum; ids.Add(maximum);
                }
                else maximum = Math.Max(maximum, id);
            }
            // No entry becomes active as a result of reading clipboard XML.
            destination.Siblings.InsertRange(destination.Index, roots);
            SetSelectionCore(roots, roots[0], reveal: true);
            RebuildHotkeys();
            return Refresh(false);
        }, token).ConfigureAwait(false);
    }
    public Task<AddressTableSnapshot> MoveEntriesAsync(IEnumerable<CheatTableEntry> entries, CheatTableEntry? target,
        AddressEntryPlacement placement, CancellationToken token = default)
    {
        var requested = entries.Distinct().ToArray();
        return RunAsync(() =>
        {
            var roots = TransferRoots(requested);
            if (roots.Length == 0) return Snapshot();
            var moved = roots.SelectMany(Descendants).ToHashSet();
            ValidateTransferNodes(moved);
            if (target is not null && moved.Contains(target)) throw new InvalidOperationException("不能将条目移动到自身或自己的子项中。");
            var destination = TransferDestination(target, placement);
            ValidateDestinationDepth(roots, destination.Parent);
            // Build every affected sibling list before mutating the live tree.
            var containers = roots.Select(entry => LuaParent(entry)?.Children ?? Document.Entries).Append(destination.Siblings).Distinct().ToArray();
            var rootSet = roots.ToHashSet();
            var planned = containers.ToDictionary(list => list, list => list.Where(entry => !rootSet.Contains(entry)).ToList());
            var output = planned[destination.Siblings];
            int insertion = target is null || placement is AddressEntryPlacement.RootEnd or AddressEntryPlacement.Child ? output.Count
                : output.IndexOf(target) + (placement == AddressEntryPlacement.After ? 1 : 0);
            output.InsertRange(insertion, roots);
            foreach (var list in containers) { list.Clear(); list.AddRange(planned[list]); }
            foreach (var entry in moved) _addresses!.Forget(entry);
            SetSelectionCore(roots, roots[0], reveal: true);
            return Refresh(false);
        }, token);
    }
    private void ApplyPasteOptions(CheatTableEntry[] roots, AddressEntryPasteOptions options)
    {
        IEnumerable<CheatTableEntry> adjusted = options.IncludeChildren ? roots.SelectMany(Descendants) : roots;
        static string Delta(long value) => value < 0 ? "-" + unchecked(0UL - (ulong)value).ToString("X", CultureInfo.InvariantCulture)
            : "+" + value.ToString("X", CultureInfo.InvariantCulture);
        foreach (var entry in adjusted)
        {
            if (options.Find.Length > 0) entry.Description = entry.Description.Replace(options.Find, options.Replace, StringComparison.OrdinalIgnoreCase);
            string address = entry.AddressExpression.Trim();
            if (options.AddressAdjustment != 0 && address.Length > 0)
            {
                bool relative = address[0] is '+' or '-';
                if (!relative && _addresses!.TryResolve(address, out ulong value, out _))
                {
                    ulong changed = unchecked(value + (ulong)options.AddressAdjustment);
                    if (!_boundTarget.Is64Bit) changed = (uint)changed;
                    entry.AddressExpression = changed.ToString("X", CultureInfo.InvariantCulture);
                }
                else if (!relative || options.AdjustRelativeAddresses) entry.AddressExpression += Delta(options.AddressAdjustment);
            }
            if (options.FinalOffsetAdjustment != 0 && entry.Offsets.Count > 0)
            {
                var offsets = entry.OffsetDefinitions.ToArray();
                string text = offsets[0].Expression.Trim();
                try
                {
                    long literal = AddressEntryTransferCodec.ParseAdjustment(text);
                    long changed = unchecked(literal + options.FinalOffsetAdjustment);
                    offsets[0].Expression = changed < 0 ? Delta(changed) : changed.ToString("X", CultureInfo.InvariantCulture);
                }
                catch (Exception exception) when (exception is FormatException or OverflowException)
                { offsets[0].Expression += Delta(options.FinalOffsetAdjustment); }
                entry.SetOffsetDefinitions(offsets);
            }
        }
    }
}
