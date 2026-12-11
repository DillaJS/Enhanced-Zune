using System.Security.Cryptography;
using System.Text.Json;
using Mono.Cecil;
using Mono.Cecil.Cil;

if (args.Length != 4)
    throw new ArgumentException("Specify the pinned photos assembly, downloader, project key and owned candidate directory.");

Directory.CreateDirectory(args[3]);
Patch(args[0], "3E811F290E23086A7C0DF3024130901908D324CB983DADFB7599254AA09CBE78", true);
Patch(args[1], "471919B94FABB3EFE3FF475623B18973FF7A8BD656F826A4E958410852CEA404", false);

void Patch(string path, string expectedHash, bool display)
{
    string inputHash = Hash(path);
    if (inputHash != expectedHash)
        throw new InvalidOperationException("Installed source pin differs: " + Path.GetFileName(path));

    string output = Path.Combine(args[3], Path.GetFileName(path));
    if (string.Equals(Path.GetFullPath(output), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException("The output must be an owned copy.");

    using var module = ModuleDefinition.ReadModule(path);
    var methods = module.GetTypes().SelectMany(t => t.Methods).ToDictionary(m => m.FullName, Body);
    var fields = Fields(module);
    var dependencies = module.AssemblyReferences.Select(r => r.FullName).ToArray();
    var assets = Assets(module);
    MethodReference trim = ExistingReference(module, "System.String System.String::Trim()");
    MethodReference equals = ExistingReference(module, "System.Boolean System.String::Equals(System.String,System.String,System.StringComparison)");

    TypeDefinition type = module.GetType(display ? "ZuneLocalTest.Photos" : "EnhancedZune.ArtistPhotos.PhotoFetcher");
    var excluded = new MethodDefinition("IsCompilationArtist", MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig, module.TypeSystem.Boolean);
    excluded.Parameters.Add(new ParameterDefinition("artist", ParameterAttributes.None, module.TypeSystem.String));
    var no = Instruction.Create(OpCodes.Ldc_I4_0);
    foreach (var instruction in new[]
    {
        Instruction.Create(OpCodes.Ldarg_0),
        Instruction.Create(OpCodes.Brfalse_S, no),
        Instruction.Create(OpCodes.Ldarg_0),
        Instruction.Create(OpCodes.Callvirt, trim),
        Instruction.Create(OpCodes.Ldstr, "Various Artists"),
        Instruction.Create(OpCodes.Ldc_I4_5), // StringComparison.OrdinalIgnoreCase
        Instruction.Create(OpCodes.Call, equals),
        Instruction.Create(OpCodes.Ret),
        no,
        Instruction.Create(OpCodes.Ret)
    })
        excluded.Body.Instructions.Add(instruction);
    type.Methods.Add(excluded);

    var changed = new List<MethodDefinition>();
    if (display)
    {
        var folder = type.Methods.Single(m => m.Name == "FolderName");
        var original = folder.Body.Instructions[0];
        InsertBefore(folder, original, Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Call, excluded),
            Instruction.Create(OpCodes.Brfalse_S, original), Instruction.Create(OpCodes.Ldnull), Instruction.Create(OpCodes.Ret));
        changed.Add(folder);
    }
    else
    {
        var count = type.Methods.Single(m => m.Name == "CompleteTrackedPhotoCount");
        var originalCount = AfterCancellation(count);
        InsertBefore(count, originalCount, Instruction.Create(OpCodes.Ldarg_2), Instruction.Create(OpCodes.Call, excluded),
            Instruction.Create(OpCodes.Brfalse_S, originalCount), Instruction.Create(OpCodes.Ldc_I4_0), Instruction.Create(OpCodes.Ret));
        changed.Add(count);

        var fetch = type.Methods.Single(m => m.Name == "Fetch" && m.Parameters.Count == 5);
        var originalFetch = AfterCancellation(fetch);
        var result = module.GetType("EnhancedZune.ArtistPhotos.FetchResult");
        var constructor = result.Methods.Single(m => m.IsConstructor && !m.IsStatic);
        InsertBefore(fetch, originalFetch,
            Instruction.Create(OpCodes.Ldarg_2), Instruction.Create(OpCodes.Call, excluded), Instruction.Create(OpCodes.Brfalse_S, originalFetch),
            Instruction.Create(OpCodes.Newobj, constructor),
            Instruction.Create(OpCodes.Dup), Instruction.Create(OpCodes.Ldarg_2),
            Instruction.Create(OpCodes.Stfld, result.Fields.Single(f => f.Name == "Artist")),
            Instruction.Create(OpCodes.Dup), Instruction.Create(OpCodes.Ldstr, "No photos found"),
            Instruction.Create(OpCodes.Stfld, result.Fields.Single(f => f.Name == "Status")),
            Instruction.Create(OpCodes.Dup), Instruction.Create(OpCodes.Ldstr, "No photos downloaded. Your existing pictures were preserved."),
            Instruction.Create(OpCodes.Stfld, result.Fields.Single(f => f.Name == "Detail")),
            Instruction.Create(OpCodes.Ret));
        changed.Add(fetch);
    }

    var writer = new WriterParameters();
    if (display)
        writer.StrongNameKeyBlob = File.ReadAllBytes(args[2]);
    module.Write(output, writer);

    using var verified = ModuleDefinition.ReadModule(output);
    var verifiedMethods = verified.GetTypes().SelectMany(t => t.Methods).ToDictionary(m => m.FullName, Body);
    var actualChanges = methods.Keys.Where(name => !verifiedMethods.TryGetValue(name, out var body) || body != methods[name]).ToArray();
    if (!actualChanges.ToHashSet().SetEquals(changed.Select(m => m.FullName)) ||
        !verifiedMethods.Keys.Except(methods.Keys).SequenceEqual(new[] { excluded.FullName }) ||
        !fields.SequenceEqual(Fields(verified)) || !assets.SequenceEqual(Assets(verified)) ||
        !dependencies.SequenceEqual(verified.AssemblyReferences.Select(r => r.FullName)) ||
        verified.Assembly.Name.FullName != module.Assembly.Name.FullName ||
        verified.RuntimeVersion != module.RuntimeVersion || verified.Architecture != module.Architecture ||
        verified.Kind != module.Kind || verified.Attributes != module.Attributes)
        throw new InvalidOperationException("Binary scope audit failed for " + output);

    var receipt = new
    {
        File = Path.GetFileName(path),
        BeforeSHA256 = inputHash,
        SHA256 = Hash(output),
        ChangedMethods = actualChanges,
        AddedMethod = excluded.FullName,
        OtherMethodsExact = methods.Count - actualChanges.Length,
        OriginalFields = fields.Length,
        ExactReferences = dependencies.Length,
        ExactAssets = assets.Length,
        verified.RuntimeVersion
    };
    string json = JsonSerializer.Serialize(receipt, new JsonSerializerOptions { WriteIndented = true });
    File.WriteAllText(output + ".audit.json", json);
    Console.WriteLine(json);
}

static Instruction AfterCancellation(MethodDefinition method)
{
    var first = method.Body.Instructions.Where(i => i.OpCode != OpCodes.Nop).Take(2).ToArray();
    if (first[0].OpCode != OpCodes.Ldarg_3 || first[1].Operand is not MethodReference m ||
        m.FullName != "System.Void EnhancedZune.ArtistPhotos.FetchCancellation::Check()")
        throw new InvalidOperationException("Downloader cancellation entry changed.");
    var call = first[1];
    return call.Next;
}

static void InsertBefore(MethodDefinition target, Instruction original, params Instruction[] prefix)
{
    var il = target.Body.GetILProcessor();
    foreach (var instruction in prefix)
        il.InsertBefore(original, instruction);
}

static MethodReference ExistingReference(ModuleDefinition module, string name) =>
    module.GetMemberReferences().OfType<MethodReference>().Single(m => m.FullName == name);

static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

static string[] Fields(ModuleDefinition module) => module.GetTypes().SelectMany(t => t.Fields)
    .Select(f => f.FullName + "|" + f.Attributes + "|" + f.FieldType.Scope + "|" + f.Constant).ToArray();

static string[] Assets(ModuleDefinition module) => module.Resources.Select(r => r is EmbeddedResource embedded
    ? r.Name + "|" + r.Attributes + "|" + Convert.ToHexString(SHA256.HashData(embedded.GetResourceData()))
    : r.Name + "|" + r.Attributes).ToArray();

static string Body(MethodDefinition method)
{
    if (!method.HasBody)
        return "No IL";
    var instructions = method.Body.Instructions;
    int Index(Instruction? i) => i == null ? -1 : instructions.IndexOf(i);
    string Operand(object? operand) => operand switch
    {
        null => "",
        Instruction i => "IL:" + Index(i),
        Instruction[] targets => string.Join(",", targets.Select(Index)),
        TypeReference t => t.GetType().Name + "|" + t.FullName + "|" + t.Scope,
        MethodReference m => m.GetType().Name + "|" + m.FullName + "|" + m.DeclaringType.Scope,
        FieldReference field => field.GetType().Name + "|" + field.FullName + "|" + field.DeclaringType.Scope,
        VariableDefinition v => "Local:" + v.Index,
        ParameterDefinition p => "Argument:" + p.Index,
        _ => Convert.ToString(operand, System.Globalization.CultureInfo.InvariantCulture) ?? ""
    };
    return string.Join("\n", instructions.Select(i => i.OpCode.ToString() + "|" + Operand(i.Operand))) +
        "\n" + method.Body.InitLocals + "|" + string.Join("|", method.Body.Variables.Select(v => Operand(v.VariableType))) +
        "\n" + string.Join("|", method.Body.ExceptionHandlers.Select(e => string.Join(",", e.HandlerType,
            Index(e.TryStart), Index(e.TryEnd), Index(e.HandlerStart), Index(e.HandlerEnd), Index(e.FilterStart), Operand(e.CatchType))));
}
