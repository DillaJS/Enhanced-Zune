using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static class Patch
{
    const string TransportHash = "B2CA5DB2FB200D6F30DD486E9727E08316E114B680964AD4F9974A5D096AD0BA";
    const string ThemeHash = "6AB01E754EE06925665F38C8CB6CA15721738A3C867FE08ACFDAAD2215F12BA1";
    const string PredicateName = "DragCaptionUsesDarkInk";
    static readonly string[] Families = { "BassBoost", "Podcast.Speed.Down", "Podcast.Speed.Up" };
    static readonly string[] States = { "Off", "Hover", "Pressed", "Disabled" };

    static void Main(string[] args)
    {
        if (args.Length != 3) throw new ArgumentException("Installed program path, private output folder, signed key.");
        string installed = Path.GetFullPath(args[0]);
        string output = Path.GetFullPath(args[1]);
        Directory.CreateDirectory(output);
        byte[] signingKey = File.ReadAllBytes(args[2]);
        Save(installed,output,signingKey,"ZuneScalingSettings.dll",ThemeHash,PatchTheme);
        Save(installed,output,signingKey,"ZuneModernMusicTransport.dll",TransportHash,PatchTransport);
    }

    static string[] PatchTheme(ModuleDefinition module)
    {
        TypeDefinition button = module.GetType("ZuneRestoration.ButtonTheme");
        MethodDefinition pair = button.Methods.Single(m => m.Name == "NativePair");
        MethodReference equals = pair.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>()
            .First(m => m.FullName == "System.Boolean System.String::Equals(System.String,System.String,System.StringComparison)");
        var il = pair.Body.GetILProcessor();
        Instruction original = pair.Body.Instructions[0];
        foreach (string name in Families.SelectMany(family => States.Select(state => $"{family}.{state}.png"))
            .Concat(new[] { "Slider.Slideshow.Filled.png", "Slider.Slideshow.Tinkerbell.png", "Slider.Slideshow.Tinkerbell.Hover.png" }))
            {
                var next = il.Create(OpCodes.Nop);
                il.InsertBefore(original,il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(original,il.Create(OpCodes.Ldstr,$"res://ZuneShellResources!{name}"));
                il.InsertBefore(original,il.Create(OpCodes.Ldc_I4_5)); // OrdinalIgnoreCase
                il.InsertBefore(original,il.Create(OpCodes.Call,equals));
                il.InsertBefore(original,il.Create(OpCodes.Brfalse_S,next));
                il.InsertBefore(original,il.Create(OpCodes.Ldc_I4_1));
                il.InsertBefore(original,il.Create(OpCodes.Ret));
                il.InsertBefore(original,next);
            }

        TypeDefinition theme = module.GetType("ZuneRestoration.TextTheme");
        MethodDefinition scope = theme.Methods.Single(m => m.Name == "InScope");
        TypeReference systemException = theme.Methods.SelectMany(m => m.HasBody ? m.Body.ExceptionHandlers
            : Enumerable.Empty<ExceptionHandler>()).Select(h => h.CatchType)
            .First(t => t?.FullName == "System.Object");
        var pred = new MethodDefinition(PredicateName,MethodAttributes.Public | MethodAttributes.Static |
            MethodAttributes.HideBySig,module.TypeSystem.Boolean);
        pred.Parameters.Add(new ParameterDefinition("owner",ParameterAttributes.None,module.TypeSystem.Object));
        pred.Parameters.Add(new ParameterDefinition("argb",ParameterAttributes.None,module.TypeSystem.UInt32));
        theme.Methods.Add(pred);
        pred.Body.InitLocals = true;
        pred.Body.Variables.Add(new VariableDefinition(module.TypeSystem.Boolean));
        var body = pred.Body.GetILProcessor();
        Instruction begin = body.Create(OpCodes.Ldarg_0);
        Instruction handler = body.Create(OpCodes.Pop);
        Instruction finish = body.Create(OpCodes.Ldloc_0);
        body.Append(begin);
        body.Emit(OpCodes.Call,scope);
        body.Emit(OpCodes.Stloc_0);
        body.Emit(OpCodes.Leave_S,finish);
        body.Append(handler);
        body.Emit(OpCodes.Ldc_I4_0);
        body.Emit(OpCodes.Stloc_0);
        body.Emit(OpCodes.Leave_S,finish);
        body.Append(finish);
        body.Emit(OpCodes.Ret);
        pred.Body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Catch)
        {
            CatchType = systemException, TryStart = begin, TryEnd = handler,
            HandlerStart = handler, HandlerEnd = finish
        });
        return new[] { pair.FullName };
    }

    static string[] PatchTransport(ModuleDefinition module)
    {
        TypeDefinition readout = module.GetType("EnhancedZune.Music.VolumeDragReadout/Readout");
        MethodDefinition lookup = readout.Methods.Single(m => m.Name == "GetThemePredicate");
        Instruction key = lookup.Body.Instructions.Single(i => i.OpCode == OpCodes.Ldstr &&
            (string)i.Operand == "ShouldInvert");
        key.Operand = PredicateName;
        return new[] { lookup.FullName };
    }

    static void Save(string installed,string output,byte[] key,string name,string expected,
        Func<ModuleDefinition,string[]> edit)
    {
        string input = Path.Combine(installed,name);
        string target = Path.Combine(output,name);
        if (File.Exists(target)) throw new IOException("Choose a fresh staging directory.");
        if (Hash(input) != expected) throw new InvalidDataException("Installed input changed: " + name);
        using var before = ModuleDefinition.ReadModule(input);
        using var changed = ModuleDefinition.ReadModule(input);
        string[] wanted = edit(changed);
        changed.Write(target,new WriterParameters { StrongNameKeyBlob=key, DeterministicMvid=true });
        using var after = ModuleDefinition.ReadModule(target);
        var first = Methods(before).ToDictionary(m => m.FullName, IL);
        var last = Methods(after).ToDictionary(m => m.FullName, IL);
        string[] differences = first.Keys.Where(k => first[k] != last[k]).Order().ToArray();
        if (!differences.SequenceEqual(wanted.Order()) || before.Assembly.Name.FullName != after.Assembly.Name.FullName
            || before.Mvid == after.Mvid || !before.AssemblyReferences.Select(x=>x.FullName).SequenceEqual(after.AssemblyReferences.Select(x=>x.FullName))
            || !Signature(target,true,out bool verified) || !verified)
            throw new InvalidDataException("Scope / identity / signature check failed for " + name);
        var manifest = new
        {
            Baseline=expected, Candidate=Hash(target), Identity=after.Assembly.Name.FullName,
            BaselineMvid=before.Mvid, Mvid=after.Mvid, ChangedMethods=differences,
            AddedMethods=last.Keys.Except(first.Keys).Order(),
            AllOtherMethodsExact=first.Count-differences.Length, StrongNameVerified=true
        };
        File.WriteAllText(target+".json",JsonSerializer.Serialize(manifest,new JsonSerializerOptions { WriteIndented=true }));
        Console.WriteLine(name+" "+manifest.Candidate);
    }

    static string Hash(string file)=>Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));

    static IEnumerable<MethodDefinition> Methods(ModuleDefinition m)
    {
        static IEnumerable<TypeDefinition> Types(IEnumerable<TypeDefinition> roots)
        {
            foreach (TypeDefinition type in roots)
            {
                yield return type;
                foreach (TypeDefinition nested in Types(type.NestedTypes)) yield return nested;
            }
        }
        return Types(m.Types).SelectMany(t=>t.Methods);
    }

    static string IL(MethodDefinition method)
    {
        if (!method.HasBody) return "";
        var body = method.Body;
        int Index(Instruction? instruction) => instruction == null ? -1 : body.Instructions.IndexOf(instruction);
        string Print(object? operand) => operand switch
        {
            Instruction i => "L"+Index(i),
            Instruction[] list => String.Join(",",list.Select(Index)),
            ParameterDefinition p => "P"+p.Index,
            VariableDefinition v => "V"+v.Index,
            MemberReference m => m.FullName,
            _ => operand?.ToString() ?? ""
        };
        return String.Join("\n",body.Instructions.Select(i=>i.OpCode+":"+Print(i.Operand)))
            +"|"+String.Join(";",body.ExceptionHandlers.Select(e=>$"{e.HandlerType}:{Index(e.TryStart)}:{Index(e.TryEnd)}:{Index(e.HandlerStart)}:{Index(e.HandlerEnd)}:{Index(e.FilterStart)}:{e.CatchType?.FullName}"))
            +"|"+String.Join(";",body.Variables.Select(v=>v.VariableType.FullName));
    }

    [DllImport("mscoree.dll",EntryPoint="StrongNameSignatureVerificationEx",CharSet=CharSet.Unicode)]
    static extern bool Signature(string file,bool force,out bool verified);
}
