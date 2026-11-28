using System.IO;
using System.Windows;
using System.Windows.Controls;
using DogeDebugger.Core.Search;
using DogeDebugger.Core.Settings;
using DogeDebugger.Debugger.Session;
using DogeDebugger.UI.ViewModels.Panels;
using DogeDebugger.UI.Views.Dialogs;
using DogeDebugger.UI.Views.Panels;

internal static class CustomTypeUiVerification
{
    internal static async Task RunAsync(DebuggerSession session, string directory, Action<FrameworkElement,string,int,int> render)
    {
        ulong address=session.Target.AllocateMemory(0,4096,0x04);
        if(address==0)throw new InvalidOperationException("Cannot allocate custom UI fixture.");
        session.WriteBytes(address,[0x12,0x34]);
        MemorySearchViewModel model=new(session,_=>{},new SettingsStore(Path.Combine(directory,"custom-type-settings.json")));
        MemorySearchView view=new(){DataContext=model};
        try
        {
            TableLuaEditor script=new("-- existing script\n",model.ExecuteTableScriptAsync,model.SaveTableScriptAsync);
            try
            {
                ((Button)script.FindName("CustomTypeExampleButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(((TextBox)script.FindName("SourceBox")).Text.StartsWith("-- existing script") && ((TextBox)script.FindName("SourceBox")).Text.Contains("registerCustomTypeLua"),
                    "custom type example button appends a runnable example without replacing the table source");
                await script.ExecuteScriptAsync(); await script.SaveScriptAsync();
                Check(((TextBox)script.FindName("OutputBox")).Text.Contains("Registered Big Endian 16"),"custom template executes through the actual table Lua editor");
                render((FrameworkElement)script.Content,Path.Combine(directory,"custom-type-script.png"),860,640);
            }
            finally{script.Close();}
            var choices=await model.GetCustomTypesAsync();
            Check(choices.Count==1 && choices[0].Name=="Big Endian 16", "registered native custom type reaches address-editor choices");
            ManualAddressDialog editor=new(new(){AddressExpression=address.ToString("X"),Description="大端数值"},
                (draft,token)=>model.PreviewAddressAsync(draft,token:token),customTypes:choices);
            CheatTableEntry entry;
            try
            {
                async Task PreviewUntil(Func<bool> completed)
                {
                    var wait=System.Diagnostics.Stopwatch.StartNew();
                    while(!completed())
                    {
                        if(wait.Elapsed>TimeSpan.FromSeconds(3))throw new TimeoutException("Custom editor preview: "+((TextBlock)editor.FindName("PreviewError")).Text);
                        await editor.RefreshPreviewAsync();
                        await Task.Delay(10);
                    }
                }
                render((FrameworkElement)editor.Content,Path.Combine(directory,"custom-type-address-editor.png"),540,500);
                ((ComboBox)editor.FindName("TypeBox")).SelectedValue="Custom";
                ((ComboBox)editor.FindName("CustomTypeBox")).SelectedValue="Big Endian 16";
                Check(editor.TryApply() && editor.Result.IsCustom && editor.Result.CustomTypeName=="Big Endian 16", "ordinary address editor selects the registered custom type by name");
                await PreviewUntil(()=>((TextBlock)editor.FindName("ValuePreview")).Text=="= 4660");
                Check(((TextBlock)editor.FindName("ValuePreview")).Text=="= 4660", "custom address preview runs the real conversion against target bytes");
                ((ComboBox)editor.FindName("CustomTypeBox")).Text="missing";
                await PreviewUntil(()=>((TextBlock)editor.FindName("PreviewError")).Text.Contains("not registered"));
                Check(((TextBlock)editor.FindName("PreviewError")).Text.Contains("not registered"),"unregistered custom names show an explicit preview error");
                ((ComboBox)editor.FindName("CustomTypeBox")).Text="Big Endian 16";
                Check(editor.TryApply(),"custom editor recovers after a missing-name error");
                await PreviewUntil(()=>((TextBlock)editor.FindName("ValuePreview")).Text=="= 4660");
                render((FrameworkElement)editor.Content,Path.Combine(directory,"custom-type-address-editor.png"),540,500);
                Check(((TextBlock)editor.FindName("ValuePreview")).Text=="= 4660", "rendered custom editor retains its resolved live value after layout");
                entry=editor.Result;
            }
            finally{editor.Close();}
            await model.AddManualAddressAsync(entry);
            var row=model.SavedAddresses.OfType<SavedAddressRow>().Single();
            Check(row.TypeText=="自定义 · Big Endian 16" && row.Value=="4660" && model.CreateManualAddressDraft().CustomTypeName=="Big Endian 16",
                "custom row shows its name and repeated manual add remembers the selected custom type");
            await model.WriteRecordValueAsync(row,"258");
            Check(row.Value=="258" && session.ReadBytes(address,2).SequenceEqual(new byte[]{1,2}),"WPF custom value edit writes converted target bytes");
            await model.ToggleRecordAsync(row); session.WriteBytes(address,[0,1]);
            // Bounded wait for the existing freeze worker and UI refresh.
            var timeout=System.Diagnostics.Stopwatch.StartNew();
            while(!session.ReadBytes(address,2).SequenceEqual(new byte[]{1,2}))
            {if(timeout.Elapsed>TimeSpan.FromSeconds(3))throw new TimeoutException("Custom UI freeze");await Task.Delay(10);}
            await model.ToggleRecordAsync(row);
            Check(!row.IsFrozen && row.Value=="258","WPF activation and deactivation use the custom reverse conversion");
            AddressRecordEditor advanced=new(row.Entry);
            try
            {
                Check(((TextBox)advanced.FindName("CustomTypeNameBox")).Text=="Big Endian 16" && advanced.TryApply() && advanced.Result.CustomTypeName=="Big Endian 16",
                    "advanced address editor retains the custom type field");
            }
            finally{advanced.Close();}
            var exported=CheatTableDocument.Parse(await model.ExportTableXmlAsync());
            Check(exported.Entries.Single().CustomTypeName=="Big Endian 16" && exported.LuaScript.Contains("registerCustomTypeLua"),
                "exported CT keeps both custom record metadata and its saved registration script");
            var missing=await model.ExecuteTableScriptAsync("getCustomType('Big Endian 16').destroy()");
            Check(missing.Succeeded && (await model.GetCustomTypesAsync()).Count==0 && row.Error?.Contains("not registered")==true,
                "removing a type updates the UI row with an explicit unresolved conversion error");
            await model.ExecuteTableScriptAsync("registerCustomTypeLua('Big Endian 16',2,function(a,b,address) return (a<<8)|b end,function(v,address) return (v>>8)&255,v&255 end)");
            Check(row.Value=="258" && row.Error is null,"re-registering a missing conversion restores the existing record");
            render(view,Path.Combine(directory,"custom-type-table.png"),1060,900);
            Console.WriteLine("PASS WPF custom type template, native registration, preview, edit, freeze, export and missing-type recovery");
        }
        finally{await model.DisposeAddressTableAsync();view.DataContext=null;session.Target.FreeMemory(address);}
    }
    private static void Check(bool condition,string description)
    {if(!condition)throw new InvalidOperationException("FAIL "+description);Console.WriteLine("PASS "+description);}
}
