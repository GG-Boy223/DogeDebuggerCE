using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DogeDebugger.Core.Search;
using DogeDebugger.Core.AI;
using DogeDebugger.Core.Settings;
using DogeDebugger.Core.Shortcuts;
using DogeDebugger.Debugger.Session;
using DogeDebugger.Debugger.Plugins;
using DogeDebugger.Debugger.UserMode;
using DogeDebugger.UI.ViewModels.Panels;
using DogeDebugger.UI.Views.Dialogs;
using DogeDebugger.UI.Views.Panels;

internal static class AddressTableUiVerification
{
    internal static Task RunAsync(string fixture, string outputDirectory)
    {
        TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Thread thread = new(() =>
        {
            Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(async () =>
            {
                try { await VerifyAsync(fixture, outputDirectory); completion.SetResult(); }
                catch (Exception exception) { completion.SetException(exception); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private static async Task VerifyAsync(string fixture, string outputDirectory)
    {
        Directory.CreateDirectory(outputDirectory);
        DogeDebugger.App app = new();
        app.InitializeComponent();
        app.Resources["AppUiFontFamily"] = new FontFamily("Microsoft YaHei UI");
        app.Resources["AppUiFontSize"] = 13d;
        app.Resources["AppCodeFontFamily"] = new FontFamily("Consolas");
        app.Resources["AppCodeFontSize"] = 13d;
        using StringWriter bindingLog = new();
        TextWriterTraceListener listener = new(bindingLog);
        PresentationTraceSources.DataBindingSource.Listeners.Add(listener);
        await using DebuggerSession session = new();
        SettingsStore settings = new(Path.Combine(outputDirectory, "test-settings.json"));
        settings.Replace(new AppSettings { ValueLockIntervalMs = 60000, SavedAddressRefreshIntervalMs = 20 });
        await using McpServer mcpServer = new(new McpToolRegistry());
        await using PluginRuntime pluginRuntime = new(session);
        DogeDebugger.MainViewModel mainModel = new(session, settings, mcpServer, pluginRuntime);
        if (!await session.LaunchAsync($"\"{fixture}\"")) throw new InvalidOperationException("UI fixture launch failed.");
        MemorySearchViewModel model = new(session, _ => { }, settings);
        int pid = session.Target.ProcessId;
        try
        {
            ExtendedRegistersViewModel registerModel = mainModel.ExtendedRegisters;
            await Until(() => registerModel.Registers.Count > 0, "main view model receives paused extended registers");
            var xmm = registerModel.Registers.Single(r => r.Name == "XMM0");
            byte[] originalXmm = xmm.Register.Bytes.ToArray();
            ExtendedRegisterEditor registerEditor = new(xmm.Register);
            ((ComboBox)registerEditor.FindName("FormatBox")).SelectedValue = RegisterElementFormat.Float32;
            ((TextBox)registerEditor.FindName("ValueBox")).Text = "1.25 -2.5 3.75 4";
            if (!registerEditor.TryApply() || !registerModel.Write(xmm, registerEditor.Bytes)) throw new InvalidOperationException("Register editor did not write vector lanes.");
            var editedXmm = registerModel.Registers.Single(r => r.Name == "XMM0");
            if (!editedXmm.IsChanged || editedXmm.Lanes != "1.25  -2.5  3.75  4") throw new InvalidOperationException("Vector lane display/change highlighting failed.");
            ((TextBox)registerEditor.FindName("ValueBox")).Text = "1 2";
            if (registerEditor.TryApply()) throw new InvalidOperationException("Vector editor accepted incomplete lanes.");
            ((TextBox)registerEditor.FindName("ValueBox")).Text = "1.25 -2.5 3.75 4";
            registerEditor.TryApply();
            Render((FrameworkElement)registerEditor.Content, Path.Combine(outputDirectory, "extended-register-editor.png"), 700, 350);
            registerEditor.Close();
            byte[] nanPayload = ExtendedRegisterCodec.Parse("7FC12345FFC234567FA345677FC45678", 16, RegisterElementFormat.Hexadecimal);
            var nanRegister = new ExtendedRegister("XMM0", System.Collections.Immutable.ImmutableArray.Create(nanPayload), 2);
            ExtendedRegisterEditor nanEditor = new(nanRegister);
            var nanFormat = (ComboBox)nanEditor.FindName("FormatBox");
            nanFormat.SelectedValue = RegisterElementFormat.Float32;
            nanFormat.SelectedValue = RegisterElementFormat.HexWords;
            nanFormat.SelectedValue = RegisterElementFormat.Hexadecimal;
            if (!nanEditor.TryApply() || !nanEditor.Bytes.SequenceEqual(nanPayload)) throw new InvalidOperationException("Changing register display format modified NaN payload bits.");
            nanFormat.SelectedValue = RegisterElementFormat.Float32;
            ((TextBox)nanEditor.FindName("ValueBox")).Text = "1 NaN NaN NaN";
            if (!nanEditor.TryApply() || BitConverter.ToSingle(nanEditor.Bytes) != 1 || !nanEditor.Bytes.AsSpan(4).SequenceEqual(nanPayload.AsSpan(4)))
                throw new InvalidOperationException("Editing one float lane canonicalized an untouched NaN payload.");
            nanEditor.Close();
            registerModel.SelectedGroup = "SSE";
            ExtendedRegistersView registerView = new() { DataContext = registerModel };
            Render(registerView, Path.Combine(outputDirectory, "extended-registers.png"), 1030, 650);
            if (registerModel.Registers.Any(r => r.Kind != "SSE")) throw new InvalidOperationException("Register group filter failed.");
            if (!registerModel.Write(editedXmm, originalXmm)) throw new InvalidOperationException("Cannot restore UI fixture vector register.");
            Console.WriteLine("PASS WPF SIMD panel, group filter, typed lane editor, validation and live readback");
            registerModel.SelectedGroup = registerModel.Groups.Contains("AVX-512") && session.Debugger.GetExtendedRegisters().Registers.Any(r => r.Name == "ZMM0") ? "AVX-512" : "SSE";
            RegisterView integratedRegisters = new() { DataContext = mainModel };
            ((TabControl)integratedRegisters.FindName("RegisterTabs")).SelectedIndex = 1;
            Render(integratedRegisters, Path.Combine(outputDirectory, "register-sidebar.png"), 360, 650);
            var grid = VisualDescendants<DataGrid>(integratedRegisters).Single(g => ReferenceEquals(g.ItemsSource, registerModel.Registers));
            if (grid.Columns.Sum(c => c.ActualWidth) > grid.ActualWidth || grid.Columns[1].ActualWidth < 200)
                throw new InvalidOperationException("Register values overflow the narrow dock panel.");
            if (registerModel.SelectedGroup == "AVX-512" &&
                (!VisualDescendants<TextBlock>(grid).Any(t => t.Text.Length == 128 && t.ActualHeight > 30) ||
                 !VisualDescendants<DataGridRow>(grid).Any(r => r.ActualHeight > 90)))
                throw new InvalidOperationException("512-bit register hex text did not wrap in the narrow panel.");
            long originalPause = registerModel.Registers[0].PauseId;
            if (!await session.Debugger.StepIntoAsync()) throw new InvalidOperationException("Main register integration step failed.");
            await Until(() => registerModel.Registers.Count > 0 && registerModel.Registers[0].PauseId != originalPause, "main register pane follows the next debug pause");
            Console.WriteLine("PASS main register tab, narrow SIMD wrapping and live pause event integration");
            var module = session.EnumerateModules().Single(m => m.IsMainModule);
            var exports = session.AnalyzeModule(module).Exports.ToDictionary(e => e.Name.TrimStart('_'), e => module.BaseAddress + e.FunctionRva);
            ulong address = exports["ScanBytes"];
            await ManualAddressUiVerification.RunAsync(session, address, outputDirectory, Render);
            await SelectionUiVerification.RunAsync(session, address + 0x9000, outputDirectory, Render);
            await EntryTransferUiVerification.RunAsync(session, address + 0xB000, outputDirectory, Render);
            await NumericScanUiVerification.RunAsync(session, address + 0xD000, outputDirectory, Render);
            await FastScanUiVerification.RunAsync(session, address + 0xE000, outputDirectory, Render);
            await DiskScanUiVerification.RunAsync(session, outputDirectory, Render);
            await VariableDiskScanUiVerification.RunAsync(session, outputDirectory, Render);
            await SavedScanUiVerification.RunAsync(session, outputDirectory, Render);
            await AllTypesScanUiVerification.RunAsync(session, outputDirectory, Render);
            await GroupScanUiVerification.RunAsync(session, outputDirectory, Render);
            await BitScanUiVerification.RunAsync(session, outputDirectory, Render);
            await CustomTypeUiVerification.RunAsync(session, outputDirectory, Render);
            await CustomScanUiVerification.RunAsync(session, outputDirectory, Render);
            await AllCustomScanUiVerification.RunAsync(session, outputDirectory, Render);
            await ScanSettingsUiVerification.RunAsync(session, outputDirectory, Render);
            await LiveScanResultsUiVerification.RunAsync(session, outputDirectory, Render);
            await ResultRadixUiVerification.RunAsync(session, outputDirectory, Render);
            await ResultDisplayTypeUiVerification.RunAsync(session, outputDirectory, Render);
            await SignedDisplayUiVerification.RunAsync(session, outputDirectory, Render);
            session.WriteBytes(address, BitConverter.GetBytes(1250));
            string xml = $$"""
                <CheatTable CheatEngineTableVersion="46"><CheatEntries>
                  <CheatEntry><ID>1</ID><Description>"角色属性"</Description><GroupHeader>1</GroupHeader><Options moManualExpandCollapse="1"/><Address>{{address:X}}</Address><CheatEntries>
                    <CheatEntry><ID>2</ID><Description>"生命值 · 实时冻结"</Description><VariableType>4 Bytes</VariableType><Address>+0</Address></CheatEntry>
                    <CheatEntry><ID>3</ID><Description>"未知模块 · 保留表达式"</Description><VariableType>4 Bytes</VariableType><Address>"missing.dll"+1234</Address></CheatEntry>
                  </CheatEntries></CheatEntry>
                  <CheatEntry><ID>4</ID><Description>"示例脚本（未激活）"</Description><VariableType>Auto Assembler Script</VariableType><AssemblerScript>[ENABLE]
                [DISABLE]</AssemblerScript></CheatEntry>
                </CheatEntries></CheatTable>
                """;
            await model.ImportTableXmlAsync(xml);
            var group = (SavedAddressRow)model.SavedAddresses[0];
            var row = (SavedAddressRow)model.SavedAddresses[1];
            if (model.SavedAddresses.Count != 4 || row.Value != "1250") throw new InvalidOperationException("UI table hierarchy/value binding failed.");
            model.ToggleRecordExpanded(group);
            if (model.SavedAddresses.Count != 2) throw new InvalidOperationException("Collapse did not hide child rows.");
            model.ToggleRecordExpanded(group);
            await model.ToggleRecordAsync(row);
            if (!row.IsFrozen) throw new InvalidOperationException("UI activation state did not update.");
            await model.WriteRecordValueAsync(row, "1500");
            if (row.Value != "1500") throw new InvalidOperationException("UI value did not update.");
            if (CheatTableDocument.Parse(await model.ExportTableXmlAsync()).EnumerateEntries().Count() != 4)
                throw new InvalidOperationException("UI export lost table records.");

            session.WriteBytes(address, BitConverter.GetBytes(1600));
            await Task.Delay(120);
            if (BitConverter.ToInt32(session.ReadBytes(address, 4)) != 1600 || row.Value != "1600")
                throw new InvalidOperationException("UI refresh changed the freeze interval or failed to refresh values.");
            settings.Replace(new AppSettings { ValueLockIntervalMs = 1, SavedAddressRefreshIntervalMs = 20 });
            await Until(() => BitConverter.ToInt32(session.ReadBytes(address, 4)) == 1500 && row.Value == "1500", "settings change reaches live freeze timer");
            Console.WriteLine("PASS independent UI refresh and live freeze interval settings");

            CheatTableEntry replacementGroup = group.Entry.Clone();
            replacementGroup.Description = "角色属性 · 已编辑";
            model.SelectedSavedAddress = group;
            await model.EditRecordAsync(group, replacementGroup);
            group = model.SavedAddresses.OfType<SavedAddressRow>().Single(r => r.Entry.Id == 1);
            row = model.SavedAddresses.OfType<SavedAddressRow>().Single(r => r.Entry.Id == 2);
            if (!ReferenceEquals(row.Parent, group) || row.Value != "1500" || !row.IsFrozen || model.StatusText != "条目已更新")
                throw new InvalidOperationException("Editing a group corrupted its existing child row or active state.");
            if (!ReferenceEquals(model.SelectedSavedAddress, group)) throw new InvalidOperationException("Editing a selected group lost its selection.");
            replacementGroup = group.Entry.Clone();
            replacementGroup.SetOption("moHideChildren", true);
            await model.EditRecordAsync(group, replacementGroup);
            group = model.SavedAddresses.OfType<SavedAddressRow>().Single(r => r.Entry.Id == 1);
            if (model.SavedAddresses.Count != 2) throw new InvalidOperationException("Inactive hidden group remained expanded.");
            model.ToggleRecordExpanded(group);
            if (model.SavedAddresses.Count != 2) throw new InvalidOperationException("Hidden group allowed expansion without its CE override.");
            await model.ToggleRecordAsync(group);
            if (model.SavedAddresses.Count != 4) throw new InvalidOperationException("Group activation did not reveal its children.");
            replacementGroup = group.Entry.Clone();
            replacementGroup.SetOption("moAllowManualCollapseAndExpand", true);
            await model.EditRecordAsync(group, replacementGroup);
            group = model.SavedAddresses.OfType<SavedAddressRow>().Single(r => r.Entry.Id == 1);
            model.ToggleRecordExpanded(group);
            if (model.SavedAddresses.Count != 4) throw new InvalidOperationException("Manual expansion override did not reveal inactive children.");
            row = model.SavedAddresses.OfType<SavedAddressRow>().Single(r => r.Entry.Id == 2);
            Console.WriteLine("PASS editing groups preserves children and CE activation/manual expansion options");

            AddressRecordEditor behaviorEditor = new(row.Entry);
            ((TextBox)behaviorEditor.FindName("DropDownBox")).Text = "1500:生命充足\n1700:强化\n*:未知";
            ((CheckBox)behaviorEditor.FindName("DropDownReadOnlyBox")).IsChecked = true;
            ((CheckBox)behaviorEditor.FindName("DropDownDescriptionOnlyBox")).IsChecked = true;
            ((CheckBox)behaviorEditor.FindName("DropDownDisplayBox")).IsChecked = true;
            ((CheckBox)behaviorEditor.FindName("RecursiveWriteBox")).IsChecked = true;
            var keyRows = (System.Collections.ObjectModel.ObservableCollection<MemoryRecordHotkey>)((DataGrid)behaviorEditor.FindName("HotkeysGrid")).ItemsSource;
            keyRows.Add(new());
            if (behaviorEditor.TryApply()) throw new InvalidOperationException("Record editor accepted a hotkey with no keys.");
            keyRows.Clear();
            keyRows.Add(new() { KeysText = "17 + 117", Action = MemoryRecordHotkeyAction.SetValue, Value = "1700", Enabled = false, OnlyWhileDown = true });
            if (!behaviorEditor.TryApply()) throw new InvalidOperationException("Record editor rejected valid dropdown/hotkey options.");
            await model.EditRecordAsync(row, behaviorEditor.Result);
            behaviorEditor.Close();
            row = model.SavedAddresses.OfType<SavedAddressRow>().Single(r => r.Entry.Id == 2);
            if (row.DisplayValue != "生命充足" || row.Entry.Hotkeys.Single().Keys.Count != 2 || !row.Entry.HasOption("moRecursiveSetValue"))
                throw new InvalidOperationException("Record editor did not persist or apply dropdown/hotkey options.");
            MemoryRecordValueDialog valueDialog = new(row.Description, row.Value, model.GetRecordDropDown(row));
            var choices = (ComboBox)valueDialog.FindName("ChoicesBox");
            if (choices.IsEditable) throw new InvalidOperationException("Readonly dropdown allowed arbitrary input.");
            choices.SelectedIndex = 2;
            if (valueDialog.TryAccept()) throw new InvalidOperationException("Wildcard fallback was accepted as a writable value.");
            choices.SelectedIndex = 1;
            if (!valueDialog.TryAccept() || valueDialog.Value != "1700") throw new InvalidOperationException("Dropdown selected description did not map to its raw value.");
            await model.WriteRecordValueAsync(row, valueDialog.Value);
            Render((FrameworkElement)valueDialog.Content, Path.Combine(outputDirectory, "address-value-dropdown.png"), 480, 270);
            valueDialog.Close();
            if (row.Value != "1700" || row.DisplayValue != "强化" || BitConverter.ToInt32(session.ReadBytes(address, 4)) != 1700)
                throw new InvalidOperationException("Dropdown write did not reach target and display.");
            await model.SetRecordFreezeModeAsync(row, MemoryFreezeMode.AllowIncrease);
            if (!row.IsFrozen || row.FreezeMode != MemoryFreezeMode.AllowIncrease) throw new InvalidOperationException("UI ordered-freeze command did not activate the mode.");
            Console.WriteLine("PASS WPF record editor, hotkey persistence, readonly dropdown mapping and ordered freeze command");
            await model.UndoRecordValueAsync(row);
            if (row.Value != "1500" || row.DisplayValue != "生命充足" || !row.IsFrozen || !row.CanUndoValue)
                throw new InvalidOperationException("UI undo did not restore the displayed value and active freeze.");
            await model.UndoRecordValueAsync(row);
            if (row.Value != "1700") throw new InvalidOperationException("UI repeated undo did not swap the values.");
            Console.WriteLine("PASS WPF previous-value undo swaps values and retains active freeze");

            ulong stringAddress = address + 0x2000;
            await model.ImportTableXmlAsync($"<CheatTable><CheatEntries><CheatEntry><ID>20</ID><Description>UTF-8 string</Description><VariableType>String</VariableType><Length>1</Length><Address>{stringAddress:X}</Address></CheatEntry></CheatEntries></CheatTable>");
            var stringRow = model.SavedAddresses.OfType<SavedAddressRow>().Single(r => r.Entry.Id == 20);
            await model.WriteRecordValueAsync(stringRow, "中文");
            if (stringRow.Value != "中文" || stringRow.TypeText != "UTF-8 [6]") throw new InvalidOperationException("UI did not show expanded string length.");
            AddressRecordEditor encodingEditor = new(stringRow.Entry);
            ((ComboBox)encodingEditor.FindName("StringEncodingBox")).SelectedValue = StringEncodingKind.SystemAnsi;
            if (!encodingEditor.TryApply() || !encodingEditor.Result.UsesCodePage) throw new InvalidOperationException("String encoding editor failed.");
            encodingEditor.Close();
            AddressRecordEditor binaryEditor = new(new CheatTableEntry { VariableType = "Binary", BitLength = 7 });
            ((CheckBox)binaryEditor.FindName("BinaryDisplayBox")).IsChecked = true;
            if (!binaryEditor.TryApply() || !binaryEditor.Result.ShowAsBinary) throw new InvalidOperationException("Binary display editor failed.");
            binaryEditor.Close();
            Console.WriteLine("PASS WPF string length growth and code-page/binary display editing");
            ulong scannedAddress = address + 0x2100;
            session.WriteBytes(scannedAddress, new byte[] { 0xAB, 0xCD, 0xEF, 0x12 });
            model.SelectedResult = new MemoryValueMatch { Address = scannedAddress, Kind = MemoryValueKind.ByteArray,
                CurrentBytes = [0xAB, 0xCD, 0xEF, 0x12], PreviousBytes = [0xAB, 0xCD, 0xEF, 0x12], DisplayValue = "AB CD EF 12" };
            model.AddSelectedToAddressListCommand.Execute(null);
            await Until(() => model.SavedAddresses.OfType<SavedAddressRow>().Any(r => r.Address == scannedAddress), "scan result transfer");
            var scannedRow = model.SavedAddresses.OfType<SavedAddressRow>().Single(r => r.Address == scannedAddress);
            if (scannedRow.Entry.ByteLength != 4 || !scannedRow.IsHexadecimal || scannedRow.Value != "AB CD EF 12")
                throw new InvalidOperationException("Adding AOB scan result lost byte count or display mode.");
            Console.WriteLine("PASS WPF AOB result transfer preserves all bytes and hexadecimal display");

            ulong offsetPointer = address + 0x2200, offsetBase = address + 0x2240;
            session.WriteBytes(offsetPointer, session.Target.Is64Bit ? BitConverter.GetBytes(offsetBase) : BitConverter.GetBytes((uint)offsetBase));
            session.WriteBytes(offsetBase, BitConverter.GetBytes(8));
            session.WriteBytes(offsetBase + 8, BitConverter.GetBytes(211));
            session.WriteBytes(offsetBase + 12, BitConverter.GetBytes(233));
            await model.ImportTableXmlAsync($"<CheatTable><CheatEntries><CheatEntry><ID>30</ID><Description>动态偏移 · 完整刷新</Description><VariableType>4 Bytes</VariableType><Address>{offsetPointer:X}</Address><Offsets Vendor='keep'><Offset Interval='500' UpdateOnFullRefresh='1' Custom='keep'>readInteger(address)</Offset></Offsets></CheatEntry></CheatEntries></CheatTable>");
            var offsetRow = model.SavedAddresses.OfType<SavedAddressRow>().Single(r => r.Entry.Id == 30);
            if (offsetRow.Value != "211") throw new InvalidOperationException("Dynamic offset table import did not evaluate.");
            AddressRecordEditor offsetEditor = new(offsetRow.Entry);
            var offsetGrid = (DataGrid)offsetEditor.FindName("OffsetsGrid");
            var offsetDefinitions = (System.Collections.ObjectModel.ObservableCollection<MemoryRecordOffset>)offsetGrid.ItemsSource;
            if (offsetDefinitions.Single().IntervalMilliseconds != 500 || !offsetDefinitions.Single().UpdateOnFullRefresh)
                throw new InvalidOperationException("Offset editor lost update metadata.");
            offsetDefinitions.Single().IntervalMilliseconds = -1;
            if (offsetEditor.TryApply()) throw new InvalidOperationException("Offset editor accepted a negative interval.");
            offsetDefinitions.Single().IntervalMilliseconds = 250;
            if (!offsetEditor.TryApply() || (string?)offsetEditor.Result.ToXml().Element("Offsets")?.Element("Offset")?.Attribute("Custom") != "keep")
                throw new InvalidOperationException("Offset editing lost unrecognized XML attributes.");
            ((TabControl)offsetEditor.FindName("EditorTabs")).SelectedItem = offsetEditor.FindName("OffsetsTab");
            Render((FrameworkElement)offsetEditor.Content, Path.Combine(outputDirectory, "address-record-offsets.png"), 732, 640);
            await model.EditRecordAsync(offsetRow, offsetEditor.Result);
            offsetEditor.Close();
            offsetRow = model.SavedAddresses.OfType<SavedAddressRow>().Single(r => r.Entry.Id == 30);
            session.WriteBytes(offsetBase, BitConverter.GetBytes(12));
            await Task.Delay(80);
            if (offsetRow.Value != "211") throw new InvalidOperationException("UI refresh bypassed full-refresh offset caching.");
            await model.ReinterpretAddressTableAsync();
            if (offsetRow.Value != "233" || offsetRow.Address != offsetBase + 12) throw new InvalidOperationException("UI complete refresh did not re-evaluate dynamic offset.");
            Console.WriteLine("PASS WPF dynamic offset metadata editor, validation, preservation and explicit refresh");

            var fileDocument = CheatTableDocument.Parse(await model.ExportTableXmlAsync());
            TableFilesWindow filesDialog = new(fileDocument);
            byte[] silentWave = WaveAudio.CreateTone(true, silent: true);
            filesDialog.AddFile("自定义提示.wav", silentWave);
            filesDialog.AddFile("说明.txt", System.Text.Encoding.UTF8.GetBytes("表内附件"));
            if (!filesDialog.ExportFile("自定义提示.wav").SequenceEqual(silentWave)) throw new InvalidOperationException("Attachment UI export lost bytes.");
            filesDialog.RemoveFile("说明.txt");
            filesDialog.AddFile("说明.txt", System.Text.Encoding.UTF8.GetBytes("已替换"));
            await model.ReplaceTableFilesAsync(filesDialog.Result);
            Render((FrameworkElement)filesDialog.Content, Path.Combine(outputDirectory, "table-files.png"), 700, 490);
            filesDialog.Close();
            var savedFiles = CheatTableDocument.Parse(await model.ExportTableXmlAsync());
            if (savedFiles.Files.Count != 2 || !savedFiles.ReadFile("自定义提示.wav").SequenceEqual(silentWave) || !row.IsFrozen)
                throw new InvalidOperationException("Applying attachments changed table activation or lost file bytes.");
            MemoryRecordHotkey soundKey = row.Entry.Hotkeys.Single();
            HotkeySoundEditor soundEditor = new(soundKey, (key, activate) => model.PreviewHotkeySoundAsync(row.Entry, key, activate));
            ((TextBox)soundEditor.FindName("ActivateText")).Text = "{MRDescription}：{MRValue}";
            ((ComboBox)soundEditor.FindName("ActivateMode")).SelectedValue = MemoryRecordSoundMode.Speech;
            ((TextBox)soundEditor.FindName("DeactivateText")).Text = "自定义提示.wav";
            ((ComboBox)soundEditor.FindName("DeactivateMode")).SelectedValue = MemoryRecordSoundMode.TableFile;
            if (!soundEditor.TryApply() || soundEditor.Result.ActivateSpeech != "" || soundEditor.Result.DeactivateSpeech is not null)
                throw new InvalidOperationException("Sound editor did not preserve CE TTS attribute semantics.");
            CheatTableEntry soundEntry = row.Entry.Clone();
            soundEntry.SetHotkeys([soundEditor.Result]);
            await model.EditRecordAsync(row, soundEntry);
            row = model.SavedAddresses.OfType<SavedAddressRow>().Single(r => r.Entry.Id == 2);
            await model.ToggleRecordAsync(row);
            Render((FrameworkElement)soundEditor.Content, Path.Combine(outputDirectory, "hotkey-sound-editor.png"), 600, 530);
            soundEditor.Close();
            await model.PreviewHotkeySoundAsync(row.Entry, row.Entry.Hotkeys.Single(), false);
            Console.WriteLine("PASS WPF attachment add/remove/export/save, sound modes and real silent WAV preview");

            TableLuaEditor tableLua = new("", model.ExecuteTableScriptAsync, model.SaveTableScriptAsync);
            ((TextBox)tableLua.FindName("SourceBox")).Text = "function uiValue(n) return n+3 end\nuiFile=createTableFile('临时资源.bin')\nuiFile.doNotSave=true\nuiFile.Stream.write({17,34})\nprint('表内资源已创建', uiFile.Stream.Size)";
            await tableLua.SaveScriptAsync();
            if (!(await model.CloneTableDocumentAsync()).LuaScript.Contains("uiValue")) throw new InvalidOperationException("Table Lua editor did not save its source.");
            await tableLua.ExecuteScriptAsync();
            if (!((TextBox)tableLua.FindName("OutputBox")).Text.Contains("表内资源已创建\t2")) throw new InvalidOperationException("Table Lua editor did not execute native file APIs.");
            Render((FrameworkElement)tableLua.Content, Path.Combine(outputDirectory, "table-lua-editor.png"), 860, 610);
            tableLua.Close();
            var liveTable = await model.CloneTableDocumentAsync();
            if (liveTable.FindFile("临时资源.bin")?.DoNotSave != true || (await model.ExportTableXmlAsync()).Contains("临时资源.bin\" Encoding"))
                throw new InvalidOperationException("Temporary Lua attachment persistence failed.");
            TableFilesWindow temporaryFiles = new(liveTable);
            if (!temporaryFiles.ExportFile("临时资源.bin").SequenceEqual(new byte[] { 17, 34 })) throw new InvalidOperationException("Attachment UI lost temporary Lua resources.");
            Render((FrameworkElement)temporaryFiles.Content, Path.Combine(outputDirectory, "table-files-temporary.png"), 700, 490);
            await model.ReplaceTableFilesAsync(temporaryFiles.Result);
            temporaryFiles.Close();
            var identity = await model.ExecuteTableScriptAsync("assert(uiFile.Stream.Size==2)");
            if (!identity.Succeeded) throw new InvalidOperationException("Attachment UI save invalidated an unchanged Lua object: " + identity.ErrorText);
            ulong luaAddress = address + 0x2E00;
            session.WriteBytes(luaAddress, BitConverter.GetBytes(10));
            await model.ImportTableXmlAsync($"<CheatTable><CheatEntries><CheatEntry><ID>90</ID><Description>表脚本函数</Description><VariableType>4 Bytes</VariableType><Address>{luaAddress:X}</Address></CheatEntry></CheatEntries></CheatTable>");
            var luaRow = model.SavedAddresses.OfType<SavedAddressRow>().Single(r => r.Entry.Id == 90);
            await model.WriteRecordValueAsync(luaRow, "[uiValue(value)]");
            if (luaRow.Value != "13" || BitConverter.ToInt32(session.ReadBytes(luaAddress, 4)) != 13) throw new InvalidOperationException("Table editor functions were not shared with address expressions.");
            Console.WriteLine("PASS WPF native table Lua editor, source save, shared functions and temporary attachment management");
            ulong recordAddress = address + 0x2F00;
            session.WriteBytes(recordAddress, BitConverter.GetBytes(50));
            var createRecords = await model.ExecuteTableScriptAsync($"uiList=getAddressList(); uiGroup=uiList.createMemoryRecord(); uiGroup.Description='Lua 创建的分组'; uiGroup.IsGroupHeader=true; uiRecord=uiList.createMemoryRecord(); uiRecord.ID=900; uiRecord.Description='Lua 实时数值'; uiRecord.Address=0x{recordAddress:X}; uiRecord.Parent=uiGroup; uiRecord.Color=0x0080FF; uiRecord.Value='[value+2]'; uiRecord.OnActivate=function(m,before,current) if before then m.Value='77' end return true end");
            if (!createRecords.Succeeded) throw new InvalidOperationException(createRecords.ErrorText);
            TableLuaEditor eventLog = new("-- 当前表的回调输出会保留在下方", model.ExecuteTableScriptAsync, model.SaveTableScriptAsync);
            eventLog.AttachOutput(model.TableLuaOutput);
            await model.ExecuteTableScriptAsync("uiRecord.OnActivate=function(m,before,current) print('界面激活',before,current,m.Description); if before then m.Value='77' end return true end; uiRecord.OnDestroy=function(m) print('销毁条目',m.Description) end");
            var scriptRow = model.SavedAddresses.OfType<SavedAddressRow>().Single(r => r.Entry.Id == 900);
            if (scriptRow.Value != "52" || scriptRow.Parent?.Description != "Lua 创建的分组" || scriptRow.DescriptionBrush is not SolidColorBrush { Color.R: 255, Color.G: 128, Color.B: 0 })
                throw new InvalidOperationException("Lua-created record hierarchy, values or color did not reach WPF.");
            await model.ToggleRecordAsync(scriptRow);
            if (!scriptRow.IsFrozen || scriptRow.Value != "77") throw new InvalidOperationException("UI activation did not invoke Lua callback.");
            await Until(() => ((TextBox)eventLog.FindName("OutputBox")).Text.Contains("界面激活\tfalse\ttrue"), "native callback output reaches the open editor without executing another script");
            await model.ExecuteTableScriptAsync("uiRecord.Description='Lua 修改后的描述'; uiRecord.beginEdit()");
            if (scriptRow.Description != "Lua 修改后的描述" || !scriptRow.IsBeingEdited) throw new InvalidOperationException("Lua updates did not invalidate visible row properties.");
            MemorySearchView luaView = new() { DataContext = model };
            Render(luaView, Path.Combine(outputDirectory, "lua-record-hierarchy.png"), 1060, 760);
            var recordPanel = (FrameworkElement)luaView.FindName("AddressTablePanel");
            ((Panel)recordPanel.Parent).Children.Remove(recordPanel);
            recordPanel.DataContext = model;
            Grid recordCapture = new() { Resources = luaView.Resources }; recordCapture.Children.Add(recordPanel);
            Render(recordCapture, Path.Combine(outputDirectory, "lua-record-hierarchy.png"), 1060, 500);
            await model.ExecuteTableScriptAsync("uiRecord.endEdit(); uiGroup.delete()");
            if (model.SavedAddresses.OfType<SavedAddressRow>().Any(r => r.Entry.Id == 900)) throw new InvalidOperationException("Lua deletion left stale WPF child rows.");
            eventLog.RefreshOutput(); eventLog.Close();
            TableLuaEditor reopenedLog = new("-- 重新打开后仍可查看界面和热键触发的回调输出", model.ExecuteTableScriptAsync, model.SaveTableScriptAsync);
            reopenedLog.AttachOutput(model.TableLuaOutput);
            if (!((TextBox)reopenedLog.FindName("OutputBox")).Text.Contains("销毁条目\tLua 修改后的描述")) throw new InvalidOperationException("Closing the script window discarded callback history.");
            Render((FrameworkElement)reopenedLog.Content, Path.Combine(outputDirectory, "lua-callback-output.png"), 860, 610);
            reopenedLog.Close();
            var doomed = await model.ExecuteTableScriptAsync("doomed=getAddressList().createMemoryRecord(); doomed.ID=901; doomed.Description='销毁错误可见'; doomed.OnDestroy=function() error('ui-destroy-error') end");
            if (!doomed.Succeeded) throw new InvalidOperationException(doomed.ErrorText);
            model.SelectedSavedAddress = model.SavedAddresses.OfType<SavedAddressRow>().Single(r => r.Entry.Id == 901);
            await model.DeleteSelectedSavedAddressCommand.ExecuteAsync(null);
            if (model.SavedAddresses.OfType<SavedAddressRow>().Any(r => r.Entry.Id == 901) || !model.StatusText.Contains("ui-destroy-error"))
                throw new InvalidOperationException("UI did not reconcile completed deletion with its OnDestroy error.");
            Console.WriteLine("PASS WPF Lua record creation, hierarchy, color, callbacks, edit marker and live deletion");
            Console.WriteLine("PASS WPF persistent callback output, reopened history and completed destruction error reporting");

            ulong encodedAddress = address + 0x2600;
            MemoryStringFormat beFormat = new(1201, true);
            byte[] encoded = beFormat.EncodeSearch("字节😀");
            session.WriteBytes(encodedAddress, new byte[128]);
            session.WriteBytes(encodedAddress, encoded);
            model.SelectedValueType = model.ValueTypes.Single(type => type.Value == MemoryValueKind.Utf8String);
            model.SelectedStringEncoding = model.StringEncodingOptions.Single(option => option.Value == StringEncodingKind.Utf16BigEndian);
            model.ZeroTerminate = true;
            model.IsFastScanEnabled = false;
            model.SearchValue = "字节😀";
            model.StartAddress = encodedAddress.ToString("X");
            model.EndAddress = (encodedAddress + (ulong)encoded.Length).ToString("X");
            await model.FirstScanCommand.ExecuteAsync(null);
            if (model.Results.Count != 1 || model.Results[0].StringFormat != beFormat) throw new InvalidOperationException("WPF string scan did not capture its selected encoding.");
            model.SelectedResult = model.Results[0];
            model.SelectedStringEncoding = model.StringEncodingOptions.Single(option => option.Value == StringEncodingKind.Utf8);
            model.ZeroTerminate = false;
            model.AddSelectedToAddressListCommand.Execute(null);
            await Until(() => model.SavedAddresses.OfType<SavedAddressRow>().Any(r => r.Address == encodedAddress), "encoded scan transfer");
            var encodedRow = model.SavedAddresses.OfType<SavedAddressRow>().Single(r => r.Address == encodedAddress);
            if (encodedRow.Value != "字节😀" || encodedRow.Entry.StringCodePage != 1201 || !encodedRow.Entry.ZeroTerminate ||
                encodedRow.TypeText != "UTF-16 BE [4]" || !model.ResultStringEncodingText.Contains("UTF-16 BE"))
                throw new InvalidOperationException("Later scan controls reinterpreted the saved match.");
            model.AddSelectedToAddressListCommand.Execute(null);
            if (model.SavedAddresses.OfType<SavedAddressRow>().Count(r => r.Address == encodedAddress) != 1)
                throw new InvalidOperationException("Same encoding record was duplicated.");
            await model.WriteRecordValueAsync(encodedRow, "重构😀");
            await model.ToggleRecordAsync(encodedRow);
            if (!session.ReadBytes(encodedAddress, encoded.Length).SequenceEqual(beFormat.EncodeSearch("重构😀")))
                throw new InvalidOperationException("WPF string write lost byte order.");
            AddressRecordEditor encodingDetail = new(encodedRow.Entry);
            var encodingChoice = (ComboBox)encodingDetail.FindName("StringEncodingBox");
            if ((StringEncodingKind)encodingChoice.SelectedValue != StringEncodingKind.Utf16BigEndian)
                throw new InvalidOperationException("Editor did not select persisted extension encoding.");
            encodingChoice.SelectedValue = StringEncodingKind.Custom;
            ((TextBox)encodingDetail.FindName("StringCodePageBox")).Text = "0";
            if (encodingDetail.TryApply()) throw new InvalidOperationException("Editor accepted an ambiguous custom code page.");
            encodingChoice.SelectedValue = StringEncodingKind.Utf16BigEndian;
            if (!encodingDetail.TryApply()) throw new InvalidOperationException("Editor did not recover after invalid custom code page.");
            Render((FrameworkElement)encodingDetail.Content, Path.Combine(outputDirectory, "string-encoding-editor.png"), 732, 640);
            encodingDetail.Close();
            var encodedExport = CheatTableDocument.Parse(await model.ExportTableXmlAsync()).EnumerateEntries().Single(entry => entry.Id == encodedRow.Entry.Id);
            if (MemoryStringFormat.FromEntry(encodedExport) != beFormat) throw new InvalidOperationException("WPF export lost encoding metadata.");
            await model.ToggleRecordAsync(encodedRow);
            Console.WriteLine("PASS WPF encoded scan, immutable result transfer, write/freeze, editor validation and CT export");
            ulong whitespaceAddress = encodedAddress + 0x40;
            session.WriteBytes(whitespaceAddress, new byte[] { 0x20, 0x41, 0x20, 0 });
            model.ZeroTerminate = true;
            model.SearchValue = " A ";
            model.StartAddress = whitespaceAddress.ToString("X");
            model.EndAddress = (whitespaceAddress + 4).ToString("X");
            await model.FirstScanCommand.ExecuteAsync(null);
            if (model.Results.Count != 1 || model.Results[0].DisplayValue != " A " || model.Results[0].Address != whitespaceAddress)
                throw new InvalidOperationException("String input was trimmed before scanning.");
            Console.WriteLine("PASS WPF string search preserves leading and trailing spaces");

            ulong expressionAddress = address + 0x2900;
            session.WriteBytes(expressionAddress, BitConverter.GetBytes(10));
            await model.ImportTableXmlAsync($"<CheatTable><CheatEntries><CheatEntry><ID>40</ID><Description>表达式冻结</Description><VariableType>4 Bytes</VariableType><Address>{expressionAddress:X}</Address></CheatEntry></CheatEntries></CheatTable>");
            var expressionRow = model.SavedAddresses.OfType<SavedAddressRow>().Single(r => r.Entry.Id == 40);
            await model.ToggleRecordAsync(expressionRow);
            await model.WriteRecordValueAsync(expressionRow, "[math.min(value+1,20)]");
            await Until(() => BitConverter.ToInt32(session.ReadBytes(expressionAddress, 4)) == 20, "expression freeze reaches bounded value");
            if (!expressionRow.HasFrozenExpression || expressionRow.FrozenExpression != "[math.min(value+1,20)]" ||
                expressionRow.ValueToolTip?.Contains("[math.min") != true) throw new InvalidOperationException("Expression state did not reach the WPF row.");
            MemoryRecordValueDialog expressionDialog = new(expressionRow.Description, expressionRow.FrozenExpression!, model.GetRecordDropDown(expressionRow),
                "可用 2+3*4、(条目描述) 或 [value+1]。活动条目每次冻结会重新计算表达式。");
            var expressionBox = (ComboBox)expressionDialog.FindName("ChoicesBox");
            if (expressionBox.Text != expressionRow.FrozenExpression) throw new InvalidOperationException("Value editor lost the original freeze expression.");
            expressionBox.Text = "[math.max(oldvalue,30)]";
            if (!expressionDialog.TryAccept()) throw new InvalidOperationException("Value dialog rejected an expression.");
            await model.WriteRecordValueAsync(expressionRow, expressionDialog.Value);
            if (expressionRow.Value != "30" || expressionRow.FrozenExpression != expressionDialog.Value)
                throw new InvalidOperationException("Edited expression did not reach real target memory.");
            Render((FrameworkElement)expressionDialog.Content, Path.Combine(outputDirectory, "value-expression-editor.png"), 490, 310);
            expressionDialog.Close();
            Console.WriteLine("PASS WPF bounded expression freeze, source retention, edit and real value update");

            MemorySearchView view = new() { DataContext = model, Width = 1060, Height = 760 };
            Render(view, Path.Combine(outputDirectory, "address-table.png"), 1060, 760);
            AddressRecordEditor editor = new(row.Entry);
            FrameworkElement content = (FrameworkElement)editor.Content;
            Render(content, Path.Combine(outputDirectory, "address-record-editor.png"), 732, 640);
            var tabs = (TabControl)editor.FindName("EditorTabs");
            tabs.SelectedIndex = 2;
            Render(content, Path.Combine(outputDirectory, "address-record-dropdown.png"), 732, 640);
            tabs.SelectedIndex = 3;
            Render(content, Path.Combine(outputDirectory, "address-record-hotkeys.png"), 732, 640);
            editor.Close();
            await model.ToggleRecordAsync(expressionRow);
            await model.ToggleRecordAsync(row);
            listener.Flush();
            string errors = bindingLog.ToString();
            await File.WriteAllTextAsync(Path.Combine(outputDirectory, "binding-errors.log"), errors, new System.Text.UTF8Encoding(false));
            if (errors.Contains("Error:", StringComparison.Ordinal)) throw new InvalidOperationException("WPF binding errors: " + errors);
            Console.WriteLine("PASS WPF hierarchy, collapse/expand, activation, write, export and render without binding errors");

            ulong patch = address + 0xD00;
            await model.ImportTableXmlAsync($"<CheatTable><CheatEntries><CheatEntry><ID>9</ID><VariableType>Auto Assembler Script</VariableType><AssemblerScript>[ENABLE]\n{patch:X}:\ndb 11 22 33 44\n[DISABLE]\n{patch:X}:\ndb 00 00 00 00</AssemblerScript></CheatEntry></CheatEntries></CheatTable>");
            var activeScript = model.SavedAddresses.OfType<SavedAddressRow>().Single(r => r.Entry.Id == 9);
            await model.ToggleRecordAsync(activeScript);
            using DogeDebugger.Core.Process.TargetProcess witness = new();
            if (!witness.Open(pid, session.Target.ProcessName, session.Target.FilePath)) throw new InvalidOperationException("Cannot verify target close.");
            await session.CloseAsync();
            await Until(() => mainModel.ExtendedRegisters.Registers.Count == 0, "detached main register panel is cleared");
            if (!witness.ReadBytes(patch, 4).All(b => b == 0)) throw new InvalidOperationException("Closing target did not disable the active table script.");
            Console.WriteLine("PASS closing target awaits active table script restoration");
        }
        finally
        {
            await model.DisposeAddressTableAsync();
            await mainModel.MemorySearchWorkspace.CloseAddressTablesAsync();
            await session.Debugger.TerminateAsync();
            try
            {
                using var fixtureProcess = Process.GetProcessById(pid);
                if (!fixtureProcess.HasExited) { fixtureProcess.Kill(); await fixtureProcess.WaitForExitAsync(); }
            }
            catch (ArgumentException) { }
            PresentationTraceSources.DataBindingSource.Listeners.Remove(listener);
        }
    }

    private static async Task Until(Func<bool> condition, string description)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > TimeSpan.FromSeconds(3)) throw new TimeoutException(description);
            await Task.Delay(10);
        }
    }

    private static IEnumerable<T> VisualDescendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typed) yield return typed;
            foreach (T nested in VisualDescendants<T>(child)) yield return nested;
        }
    }

    private static void Render(FrameworkElement element, string path, int width, int height)
    {
        element.Measure(new Size(width, height));
        element.Arrange(new Rect(0, 0, width, height));
        element.UpdateLayout();
        // DataGrid computes star columns through a queued render-priority
        // callback. Drain it before measuring wrapped text and taking a bitmap.
        element.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
        element.UpdateLayout();
        RenderTargetBitmap bitmap = new(width, height, 96, 96, PixelFormats.Pbgra32);
        DrawingVisual visual = new();
        using (DrawingContext drawing = visual.RenderOpen())
        {
            drawing.DrawRectangle(new SolidColorBrush(Color.FromRgb(244, 246, 250)), null, new Rect(0, 0, width, height));
        }
        bitmap.Render(visual);
        bitmap.Render(element);
        PngBitmapEncoder encoder = new();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }
}
