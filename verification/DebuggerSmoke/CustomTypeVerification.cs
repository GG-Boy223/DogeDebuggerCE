using System.Globalization;
using DogeDebugger.Core.Search;
using DogeDebugger.Debugger.Session;

internal static class CustomTypeVerification
{
    internal const string BigEndianScript = """
        ct=registerCustomTypeLua('大端 16',2,
          function(b1,b2,address) return (b1<<8)|b2 end,
          function(value,address) return {(value>>8)&255,value&255} end)
        """;
    internal static async Task RunAsync(DebuggerSession session)
    {
        ulong address = session.Target.AllocateMemory(0, 4096, 0x04);
        Check(address != 0, "allocate custom type fixture");
        await using AddressTableRuntime table = new(session.Target, TimeSpan.FromSeconds(60));
        try
        {
            async Task Run(string source, string message)
            {
                var result = await table.ExecuteTableScriptAsync(source);
                Check(result.Succeeded, message + (result.Succeeded ? "" : ": " + result.ErrorText));
            }
            await Run(BigEndianScript + "assert(ct.byteSize==2 and not ct.scriptUsesFloat and ct.CustomTypeType==1); assert(ct:byteTableToValue({0x12,0x34})==4660); local b=ct.valueToByteTable(0xABCD); assert(b[1]==0xAB and b[2]==0xCD)",
                "four-argument Lua registration defaults to Int32 and supports bound dot/colon conversion methods");
            var types = await table.GetCustomTypesAsync();
            Check(types.Count == 1 && types[0].Name == "大端 16" && types[0].ByteSize == 2 && types[0].Kind == MemoryCustomValueKind.Integer,
                "managed custom metadata matches the registered UTF-8 Lua definition");
            await Run("assert(getCustomType('大端 16')==ct); ct.name='Мой 类型'; assert(getCustomType('МОЙ 类型')==ct); ct.preferedAlignment=2; assert(ct.preferredAlignment==2)",
                "custom lookup and rename use case-insensitive Unicode names and preferred alignment");
            await Run("function readCustom(b1,b2,address) return (b1<<8)|b2 end; function writeCustom(value,address) return (value>>8)&255,value&255 end; named=registerCustomTypeLua('named',2,'readCustom','writeCustom'); assert(named.byteTableToValue({0xFE,0xDC})==65244); local b=named:valueToByteTable(257); assert(b[1]==1 and b[2]==1)",
                "named conversion functions preserve their direction and multiple byte returns");
            await Run("local ok=pcall(function() registerCustomTypeLua('named',2,'missing','writeCustom') end); assert(not ok and getCustomType('named')==named); assert(not pcall(function() ct.name='named' end)); assert(ct.name=='Мой 类型')",
                "invalid registration or duplicate rename leaves the prior type available");
            await Run("for _,size in ipairs({0,-1,65537}) do assert(not pcall(function() registerCustomTypeLua('bad',size,function() end,function() end) end)) end; assert(not pcall(function() registerCustomTypeLua('',1,function() end,function() end) end)); assert(getCustomType('missing')==nil)",
                "custom registration validates byte counts and names, and missing lookup returns nil");
            await Run("assert(not pcall(function() named.byteTableToValue({1}) end)); assert(not pcall(function() named.byteTableToValue({1,256}) end)); assert(not pcall(function() named.byteTableToValue({1,1.5}) end))",
                "custom conversion checks complete byte tables and exact byte ranges");
            session.WriteBytes(address, [0x12,0x34]);
            CheatTableEntry entry = new() { VariableType = "Custom", CustomTypeName = "named", AddressExpression = address.ToString("X"), Description = "custom integer" };
            var state = await table.AddAsync(entry);
            Check(state.Records[entry].Value == "4660", "custom address record decodes actual target bytes");
            state = await table.WriteAsync(entry, "43981");
            Check(state.Records[entry].Error is null && state.Records[entry].Value == "43981" && session.ReadBytes(address,2).SequenceEqual(new byte[]{0xAB,0xCD}), "custom record reverse conversion writes the complete encoded value");
            state = await table.UndoValueAsync(entry);
            Check(state.Records[entry].Value == "4660" && session.ReadBytes(address,2).SequenceEqual(new byte[]{0x12,0x34}), "custom record value undo re-encodes the prior logical value");
            entry.IsHexadecimal = true; state = await table.WriteAsync(entry,"0000BEEF");
            Check(state.Records[entry].Value == "0000BEEF", "custom integer hexadecimal display refers to converted Int32 bits");
            entry.IsHexadecimal = false;
            await table.SetFreezeModeAsync(entry, MemoryFreezeMode.AllowIncrease); await table.SetActiveAsync(entry,true);
            session.WriteBytes(address,[0xFF,0xFF]); state = await table.RefreshAsync();
            Check(state.Records[entry].Value == "65535", "ordered custom freeze adopts a larger converted logical value");
            session.WriteBytes(address,[0,1]); state = await table.RefreshAsync();
            Check(state.Records[entry].Value == "65535" && session.ReadBytes(address,2).All(b=>b==255), "ordered custom freeze restores its bound through reverse conversion");
            await Run("oldNamed=named; named=registerCustomTypeLua('NAMED',2,function(a,b,address) return a+b end,writeCustom); assert(not pcall(function() oldNamed.valueToByteTable(1) end))",
                "replacing a type retires old userdata and assigns a new identity");
            session.WriteBytes(address,[0,2]); state = await table.RefreshAsync();
            Check(state.Records[entry].Error?.Contains("changed") == true && session.ReadBytes(address,2).SequenceEqual(new byte[]{0,2}), "active custom freeze stops writing after the conversion definition changes");
            await table.SetActiveAsync(entry,false);
            await Run("named=registerCustomTypeLua('named',2,readCustom,writeCustom)", "replace custom definition after deactivation");
            await table.WriteAsync(entry,"[value+3]");
            Check((await table.ReadValuesAsync()).Records[entry].Value == "5", "custom numeric value expressions use the existing shared Lua state");
            await Run($"r=getAddressList().getMemoryRecordByID({entry.Id}); assert(r.Type==vtCustom and r.CustomTypeName=='named'); r.NumericalValue=258; assert(r.NumericalValue==258 and r.Value=='258'); r.CustomTypeName='missing'; assert(r.Value=='???'); r.CustomTypeName='named'",
                "Lua MemoryRecord custom type name, type id and NumericalValue reach actual conversions");
            await Run("f=registerCustomTypeLua('scaled',2,function(a,b,address) return ((a<<8)|b)/10 end,function(v,address) local n=math.floor(v*10+0.5); return (n>>8)&255,n&255 end,true); assert(f.scriptUsesFloat and f.byteTableToValue({0,15})==1.5)",
                "custom Float conversions expose Single logical values");
            CheatTableEntry floating = new(){VariableType="Custom",CustomTypeName="scaled",AddressExpression=(address+16).ToString("X")};
            await table.AddAsync(floating); state=await table.WriteAsync(floating,"1.5");
            Check(state.Records[floating].Value=="1.5" && session.ReadBytes(address+16,2).SequenceEqual(new byte[]{0,15}), "custom float read/write uses converted Single values");
            await Run($"fr=getAddressList().getMemoryRecordByID({floating.Id}); fr.ShowAsHex=true; fr.NumericalValue=2.5; assert(fr.Value=='40200000' and fr.NumericalValue==2.5); fr.ShowAsHex=false",
                "custom float NumericalValue and hexadecimal bit display agree");
            await Run("s=registerCustomTypeLua('text',4,function(a,b,c,d,address) return string.char(a,b,c,d) end,function(value,address) return string.byte(value,1,4) end); s.scriptUsesString=true; assert(s.scriptUsesString and s.byteTableToValue({65,32,43,66})=='A +B')",
                "custom string mode uses byte arguments and complete returned byte sequences");
            CheatTableEntry textEntry=new(){VariableType="Custom",CustomTypeName="text",AddressExpression=(address+32).ToString("X")};
            await table.AddAsync(textEntry); state=await table.WriteAsync(textEntry," A+B");
            Check(state.Records[textEntry].Value==" A+B", "custom string writes preserve spaces and operator characters without expression parsing");
            state=await table.WriteAsync(textEntry,"x");
            Check(state.Records[textEntry].Error?.Contains("exactly") == true && session.ReadBytes(address+32,4).SequenceEqual(" A+B"u8.ToArray()), "short reverse conversion reports failure without writing partially initialized target bytes");
            state=await table.SetFreezeModeAsync(textEntry,MemoryFreezeMode.AllowIncrease);
            Check(state.Records[textEntry].Error is not null, "custom strings reject numeric ordered freezing");
            await Run("bad=registerCustomTypeLua('bad',2,function(a,b,address) error('decode sentinel') end,function(value,address) return 1,999 end)", "register failing custom conversion fixture");
            CheatTableEntry bad=new(){VariableType="Custom",CustomTypeName="bad",AddressExpression=(address+48).ToString("X")};
            session.WriteBytes(address+48,[0xCC,0xDD]); state=await table.AddAsync(bad);
            Check(state.Records[bad].Error?.Contains("decode sentinel")==true, "custom decode errors reach the record instead of becoming zero");
            state=await table.WriteAsync(bad,"1");
            Check(state.Records[bad].Error?.Contains("0..255")==true && session.ReadBytes(address+48,2).SequenceEqual(new byte[]{0xCC,0xDD}), "invalid reverse byte leaves target memory unchanged");
            await Run("rec=registerCustomTypeLua('recursive',1,function(b,address) return getCustomType('recursive').byteTableToValue({b},address) end,function(v,address) return v end); assert(not pcall(function() rec.byteTableToValue({1}) end))",
                "recursive custom conversion is rejected and unwinds the busy state");
            await Run("mut=registerCustomTypeLua('mutating',1,function(b,address) getCustomType('mutating').destroy(); return b end,function(v,address) return v end); assert(not pcall(function() mut.byteTableToValue({1}) end)); assert(getCustomType('mutating')==mut)",
                "conversion cannot remove its own executing definition");
            await Run("inf=registerCustomTypeLua('infinite',1,function(b,address) while true do end end,function(v,address) return v end)", "register bounded-loop conversion fixture");
            CheatTableEntry infinite=new(){VariableType="Custom",CustomTypeName="infinite",AddressExpression=(address+64).ToString("X")};
            state=await table.AddAsync(infinite);
            Check(state.Records[infinite].Error?.Contains("budget")==true, "custom native conversion obeys the Lua instruction budget");
            await table.RemoveAsync(infinite);
            await Run("assert(named.byteTableToValue({1,2})==258); inf.destroy(); assert(getCustomType('infinite')==nil)", "VM remains reusable after a converter budget failure and removed types disappear");
            await VerifyAddressDependent(table,session,address+128);
            await Run("wide=registerCustomTypeLua('wide',32,function(...) local b={...}; return b[1]+b[32] end,function(v,address) local t={}; for i=1,32 do t[i]=v end; return t end); local b=wide.valueToByteTable(3); assert(#b==32 and wide.byteTableToValue(b)==6)",
                "custom reverse conversion supports byte tables beyond CE's sixteen positional return slots");
            await Run("signed=registerCustomTypeLua('signed',1,function(b,address) return 0xFFFFFFFF end,function(v,address) assert(v==-1); return 255 end); assert(signed.byteTableToValue({0})==-1 and signed.valueToByteTable(0xFFFFFFFF)[1]==255)",
                "custom integer ABI preserves signed Int32 normalization and low-bit values");
            await Run($"local r=getAddressList().getMemoryRecordByID({entry.Id}); registerCustomTypeLua('named',2,function(a,b,address) assert(not pcall(function() r.Type=vtByte end)); assert(not pcall(function() r.destroy() end)); return (a<<8)|b end,function(v,address) assert(not pcall(function() r.Address=address+8 end)); assert(not pcall(function() r.Value='2' end)); return (v>>8)&255,v&255 end)",
                "register definition-mutation regression callbacks");
            state=await table.WriteAsync(entry,"4660");
            Check(state.Records[entry].Error is null && entry.IsCustom && entry.AddressExpression==address.ToString("X") && session.ReadBytes(address,2).SequenceEqual(new byte[]{0x12,0x34}),
                "custom callbacks cannot redefine, destroy or recursively write the record while its conversion is in progress");
            await Run("assert(getCustomType('wide').byteTableToValue(getCustomType('wide').valueToByteTable(3))==6)", "native conversion errors do not leave stale busy markers");
            string xml=await table.ExportAsync();
            var roundtrip=CheatTableDocument.Parse(xml).Entries.First(item=>item.Id==entry.Id);
            Check(roundtrip.IsCustom && roundtrip.CustomTypeName=="named", "CustomType XML field roundtrips with the Custom record type");
            await using AddressTableRuntime independent=new(session.Target);
            Check((await independent.GetCustomTypesAsync()).Count==0, "custom Lua definitions remain isolated by owning table state");
            await table.LoadAsync(new CheatTableDocument());
            Check((await table.GetCustomTypesAsync()).Count==0, "replacing the table retires its native custom definitions");
        }
        finally { session.Target.FreeMemory(address); }
    }
    private static async Task VerifyAddressDependent(AddressTableRuntime table,DebuggerSession session,ulong address)
    {
        var script=await table.ExecuteTableScriptAsync("registerCustomTypeLua('address xor',1,function(b,address) return b~(address&255) end,function(v,address) return (v~(address&255))&255 end)");
        Check(script.Succeeded,"register address-dependent custom type");
        ulong first=address+16, second=address+32;
        session.WriteBytes(address,session.Target.Is64Bit?BitConverter.GetBytes(first):BitConverter.GetBytes((uint)first));
        session.WriteBytes(first,[(byte)(42^(first&255))]); session.WriteBytes(second,[(byte)(7^(second&255))]);
        CheatTableEntry pointer=new(){VariableType="Custom",CustomTypeName="address xor",AddressExpression=address.ToString("X")}; pointer.SetOffsets(["0"]);
        await table.AddAsync(pointer); await table.SetActiveAsync(pointer,true);
        session.WriteBytes(address,session.Target.Is64Bit?BitConverter.GetBytes(second):BitConverter.GetBytes((uint)second));
        var state=await table.RefreshAsync();
        Check(state.Records[pointer].Value=="42" && session.ReadBytes(second,1)[0]==(byte)(42^(second&255)),"custom freeze re-encodes for the new pointee address instead of replaying old encoded bytes");
        await table.SetActiveAsync(pointer,false);
    }
    private static void Check(bool condition,string description)
    {if(!condition)throw new InvalidOperationException("FAIL "+description);Console.WriteLine("PASS "+description);}
}
