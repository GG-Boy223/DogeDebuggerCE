using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using DogeDebugger.Core.Search;
using DogeDebugger.Core.Settings;
using DogeDebugger.Debugger.Session;
using DogeDebugger.UI.ViewModels.Panels;
using DogeDebugger.UI.Views.Dialogs;

internal static class ManualAddressUiVerification
{
    internal static async Task RunAsync(DebuggerSession session, ulong buffer, string output,
        Action<FrameworkElement, string, int, int> render)
    {
        SettingsStore settings = new(Path.Combine(output, "manual-settings.json"));
        settings.Replace(new AppSettings { ValueLockIntervalMs = 60000, SavedAddressRefreshIntervalMs = 60000 });
        MemorySearchViewModel model = new(session, _ => { }, settings);
        List<ManualAddressDialog> dialogs = [];
        ManualAddressDialog Make(CheatTableEntry entry, CheatTableEntry? parent = null)
        {
            ManualAddressDialog dialog = new(entry, (draft, token) => model.PreviewAddressAsync(draft, parent, token), pointerSize: model.TargetPointerSize);
            dialogs.Add(dialog); return dialog;
        }
        static T Control<T>(ManualAddressDialog dialog, string name) where T : FrameworkElement => (T)dialog.FindName(name);
        static void Click(ManualAddressDialog dialog, string name) => Control<Button>(dialog, name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        static ObservableCollection<ManualPointerOffset> Offsets(ManualAddressDialog dialog) =>
            (ObservableCollection<ManualPointerOffset>)Control<ItemsControl>(dialog, "OffsetsList").ItemsSource;
        try
        {
            ulong direct = buffer + 0x3000, baseSlot = buffer + 0x3040, middle = buffer + 0x3080;
            Check(session.WriteBytes(direct, BitConverter.GetBytes(123456)), "manual dialog fixture value");
            var dialog = Make(model.CreateManualAddressDraft());
            Control<TextBox>(dialog, "AddressBox").Text = direct.ToString("X");
            await dialog.RefreshPreviewAsync();
            Check(Control<TextBlock>(dialog, "ValuePreview").Text == "= 123456", "manual address shows the live value beside its address");
            Check(Control<WrapPanel>(dialog, "LengthPanel").Visibility == Visibility.Collapsed &&
                Control<Border>(dialog, "PointerPanel").Visibility == Visibility.Collapsed && Control<ComboBox>(dialog, "TypeBox").SelectedValue as string == "4 Bytes",
                "ordinary address defaults to four bytes without length or pointer controls");
            Render(dialog, "manual-address.png", 540);
            Check(dialog.TryApply(), "ordinary address can be confirmed after entering only the address");
            await model.AddManualAddressAsync(dialog.Result);
            var row = model.SavedAddresses.OfType<SavedAddressRow>().Single();
            Check(row.Address == direct && row.Value == "123456" && !row.IsFrozen && ReferenceEquals(model.SelectedSavedAddress, row),
                "manual confirmation adds and selects a real unfrozen record without writing memory");
            Check(model.CreateManualAddressDraft().AddressExpression == direct.ToString("X"), "next manual addition remembers the previous address");

            var pointer = Make(new() { Description = "两级指针", AddressExpression = baseSlot.ToString("X") });
            byte[] Pointer(ulong value) => session.Target.Is64Bit ? BitConverter.GetBytes(value) : BitConverter.GetBytes((uint)value);
            session.WriteBytes(baseSlot, Pointer(middle));
            session.WriteBytes(middle, Pointer(direct - 8));
            Control<CheckBox>(pointer, "PointerBox").IsChecked = true;
            Check(Offsets(pointer).Count == 1 && Control<TextBox>(pointer, "AddressBox").IsReadOnly &&
                Control<TextBox>(pointer, "BaseAddressBox").Text == baseSlot.ToString("X"), "pointer checkbox expands an inline base address and one zero offset");
            Click(pointer, "AddOffsetButton");
            Offsets(pointer)[0].Expression = "8";
            await pointer.RefreshPreviewAsync();
            Check(Control<TextBox>(pointer, "AddressBox").Text == direct.ToString("X") && Control<TextBlock>(pointer, "ValuePreview").Text == "= 123456",
                "inline pointer preview resolves base then bottom-to-top offsets");
            Check(Offsets(pointer).All(offset => offset.Preview.Contains('→') && !offset.Preview.Contains('?')), "each pointer level displays its actual resolution");
            Render(pointer, "manual-pointer.png", 540);
            Check(pointer.TryApply() && pointer.Result.Offsets.SequenceEqual(new[] { "8", "0" }), "pointer save preserves CE leaf-to-root offset order");
            await model.AddManualAddressAsync(pointer.Result);
            Check(model.SavedAddresses.OfType<SavedAddressRow>().Single(r => r.Entry.Description == "两级指针").Address == direct,
                "saved pointer reads the same final address as its preview");
            Click(pointer, "RemoveOffsetButton");
            Check(Offsets(pointer).Count == 1 && Offsets(pointer)[0].Expression == "0", "remove offset removes the top level");
            Click(pointer, "RemoveOffsetButton");
            Check(Control<CheckBox>(pointer, "PointerBox").IsChecked == false && !Control<TextBox>(pointer, "AddressBox").IsReadOnly,
                "removing the last offset returns to an ordinary address");

            var types = Make(new() { AddressExpression = direct.ToString("X") });
            Control<ComboBox>(types, "TypeBox").SelectedValue = "String";
            Control<CheckBox>(types, "UnicodeBox").IsChecked = true;
            Control<TextBox>(types, "LengthBox").Text = "4";
            Check(types.TryApply() && types.Result.IsUnicode && types.Result.Length == 4, "text type exposes length and Unicode on the same page");
            Control<CheckBox>(types, "CodePageBox").IsChecked = true;
            Check(types.TryApply() && types.Result.UsesCodePage && !types.Result.IsUnicode, "Unicode and system code page selection are mutually exclusive");
            Control<ComboBox>(types, "TypeBox").SelectedValue = "Array of byte";
            Control<TextBox>(types, "LengthBox").Text = "-1";
            Check(!types.TryApply(), "negative byte length cannot be saved");
            Control<TextBox>(types, "LengthBox").Text = "3";
            Check(types.TryApply() && types.Result.ByteLength == 3, "byte arrays require only their byte count");
            Control<ComboBox>(types, "TypeBox").SelectedValue = "Binary";
            Control<ComboBox>(types, "BitStartBox").SelectedItem = 7;
            Control<TextBox>(types, "BitLengthBox").Text = "9";
            Check(types.TryApply() && MemoryRecordValueCodec.ByteCount(types.Result) == 2, "binary type exposes valid cross-byte bit selection");

            var rich = CheatTableDocument.Parse($"<CheatTable><CheatEntries><CheatEntry Vendor='keep'><ID>40</ID><Description>advanced</Description><VariableType>4 Bytes</VariableType><Address>{baseSlot:X}</Address><Offsets Vendor='keep'><Offset Interval='500' UpdateOnFullRefresh='1' Custom='keep'>8</Offset><Offset>0</Offset></Offsets><Options moRecursiveSetValue='1'/><Future Flag='keep'/></CheatEntry></CheatEntries></CheatTable>").Entries[0];
            var retained = Make(rich);
            Control<TextBox>(retained, "DescriptionBox").Text = "改名";
            Check(retained.TryApply() && retained.Result.OffsetDefinitions[0].IntervalMilliseconds == 500 &&
                retained.Result.OffsetDefinitions[0].UpdateOnFullRefresh && retained.Result.ToXml().Element("Future") is not null &&
                retained.Result.HasOption("moRecursiveSetValue") && rich.Description == "advanced", "simple editing retains advanced options and never mutates the original draft");
            Offsets(retained)[0].Expression = "-8";
            Check(retained.TryApply() && (string?)retained.Result.OffsetDefinitions[0].ToXml().Attribute("Custom") == "keep", "changing a simple offset preserves unknown offset attributes");

            var unavailable = Make(new() { AddressExpression = "missing-module.dll+1234" });
            await unavailable.RefreshPreviewAsync();
            Check(Control<TextBlock>(unavailable, "ValuePreview").Text == "= ???" && unavailable.TryApply(), "unavailable module shows unknown value but can still be saved");
            Control<TextBox>(unavailable, "AddressBox").Text = "";
            Check(!unavailable.TryApply(), "empty address is reported without adding a record");
            var inaccessible = await model.PreviewAddressAsync(new() { AddressExpression = "1" });
            Check(inaccessible.Error is not null && inaccessible.Value == "???", "unreadable memory is never previewed as zero");
            session.WriteBytes(baseSlot, Pointer(0));
            var broken = await model.PreviewAddressAsync(rich);
            Check(broken.Address is null && broken.Steps.Count == 1 && broken.Steps[0].PointerValue == 0, "null pointer stops the preview at its failing level");

            await model.ImportTableXmlAsync($"<CheatTable><CheatEntries><CheatEntry><ID>80</ID><Description>parent</Description><GroupHeader>1</GroupHeader><Address>{direct - 4:X}</Address></CheatEntry></CheatEntries></CheatTable>");
            var parent = model.SavedAddresses.OfType<SavedAddressRow>().Single(r => r.Entry.Id == 80);
            var relative = await model.PreviewAddressAsync(new() { AddressExpression = "+4" }, parent.Entry);
            Check(relative.Address == direct && relative.Value == "123456", "child preview resolves its actual parent-relative address");

            TaskCompletionSource<AddressRecordPreview> delayed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ManualAddressDialog race = new(new() { AddressExpression = "10" }, (_, _) => delayed.Task);
            dialogs.Add(race);
            Task pending = race.RefreshPreviewAsync();
            Control<TextBox>(race, "AddressBox").Text = "20";
            delayed.SetResult(new(0x10, "old", null, []));
            await pending;
            Check(Control<TextBlock>(race, "ValuePreview").Text == "= ???", "old asynchronous preview cannot overwrite newer input");
            TaskCompletionSource<AddressRecordPreview> closing = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ManualAddressDialog close = new(new() { AddressExpression = "10" }, (_, _) => closing.Task);
            Task finishing = close.RefreshPreviewAsync(); close.Close();
            closing.SetResult(new(0x10, "late", null, [])); await finishing;
            Check(Control<TextBlock>(close, "ValuePreview").Text == "= ???", "closing a dialog invalidates its outstanding preview");
            Console.WriteLine("PASS WPF CE-style manual address, inline pointer, live values, simple type controls and advanced preservation");

            void Render(ManualAddressDialog window, string name, int width)
            {
                FrameworkElement content = (FrameworkElement)window.Content;
                content.Measure(new Size(width, double.PositiveInfinity));
                int height = (int)Math.Ceiling(content.DesiredSize.Height);
                if (name == "manual-address.png") Check(height < 380, "ordinary manual address dialog stays compact");
                render(content, Path.Combine(output, name), width, height);
            }
        }
        finally
        {
            foreach (var dialog in dialogs) dialog.Close();
            await model.DisposeAddressTableAsync();
        }
    }
    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException("FAIL " + description);
        Console.WriteLine("PASS " + description);
    }
}
