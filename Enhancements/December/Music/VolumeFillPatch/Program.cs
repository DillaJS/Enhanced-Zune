using Mono.Cecil;
using Mono.Cecil.Cil;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

const string oldHash = "122E72691974960F6A24E89BFB8DF45478C188AE9D634DE564FB1898B1B138A9";
using var transport = ModuleDefinition.ReadModule(args[0]);
var visual = transport.GetType("EnhancedZune.Music.VolumeVisual");
var bridge = transport.GetType("EnhancedZune.Music.MusicBridge");
var gradient = visual.Methods.Single(m => m.Name == "Gradient");
var video = bridge.Methods.Single(m => m.Name == "VideoVolumeContext");
var music = bridge.Methods.Single(m => m.Name == "MusicVolumeContext");
var readout = transport.GetType("EnhancedZune.Music.VolumeDragReadout").NestedTypes.Single(t => t.Name == "Readout");
var themePredicate = readout.Methods.Single(m => m.Name == "GetThemePredicate");
if (args.Length == 1)
{
    foreach (var method in new[] { gradient, video, music, themePredicate })
    {
        Console.WriteLine($"{method.Attributes}: {method.FullName}");
        foreach (var variable in method.Body.Variables)
            Console.WriteLine($"{variable.Index} {variable.VariableType.FullName}");
        foreach (var instruction in method.Body.Instructions)
            Console.WriteLine(instruction);
    }
    return;
}

if (args.Length != 3 || Hash(args[0]) != oldHash)
    throw new InvalidOperationException("Use exact installed transport, candidate path and project signing key.");

var before = Bodies(transport);
var beforeRefs = transport.AssemblyReferences.Select(a => a.FullName).ToArray();
var oldMvid = transport.Mvid;
var oldIdentity = transport.Assembly.Name.FullName;
var getType = (MethodReference)themePredicate.Body.Instructions.Single(i => i.Operand is MethodReference method &&
    method.FullName == "System.Type System.Type::GetType(System.String,System.Boolean)").Operand;
var getMethod = FindReference("System.Reflection.MethodInfo System.Type::GetMethod(System.String,System.Reflection.BindingFlags)");
var invoke = FindReference("System.Object System.Reflection.MethodBase::Invoke(System.Object,System.Object[])");
var methodInfo = getMethod.ReturnType;
var predicate = new FieldDefinition("volumeRegularDarkInk", FieldAttributes.Private | FieldAttributes.Static, methodInfo);
bridge.Fields.Add(predicate);

var palette = new MethodDefinition("VolumeRegularFillInk",
    MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig, transport.TypeSystem.Int32);
bridge.Methods.Add(palette);
palette.Body.InitLocals = true;
var result = new VariableDefinition(transport.TypeSystem.Int32);
var reflectedType = new VariableDefinition(getType.ReturnType);
palette.Body.Variables.Add(result);
palette.Body.Variables.Add(reflectedType);
var emit = palette.Body.GetILProcessor();
var white = emit.Create(OpCodes.Ldc_I4, 255);
var lookup = emit.Create(OpCodes.Ldsfld, predicate);
var ready = emit.Create(OpCodes.Ldsfld, predicate);
var exitTry = emit.Create(OpCodes.Leave_S, white);
var handler = emit.Create(OpCodes.Pop);
var returnColor = emit.Create(OpCodes.Ldloc_0);

emit.Emit(OpCodes.Call, video);
emit.Emit(OpCodes.Brtrue_S, white);
emit.Emit(OpCodes.Call, music);
emit.Emit(OpCodes.Brfalse_S, white);
emit.Append(lookup);
emit.Emit(OpCodes.Brtrue_S, ready);
emit.Emit(OpCodes.Ldstr, "ZuneRestoration.ButtonTheme, ZuneScalingSettings");
emit.Emit(OpCodes.Ldc_I4_0);
emit.Emit(OpCodes.Call, getType);
emit.Emit(OpCodes.Stloc_1);
emit.Emit(OpCodes.Ldloc_1);
emit.Emit(OpCodes.Brfalse_S, exitTry);
emit.Emit(OpCodes.Ldloc_1);
emit.Emit(OpCodes.Ldstr, "DarkFor");
emit.Emit(OpCodes.Ldc_I4_S, (sbyte)40);
emit.Emit(OpCodes.Callvirt, getMethod);
emit.Emit(OpCodes.Stsfld, predicate);
emit.Append(ready);
emit.Emit(OpCodes.Brfalse_S, exitTry);
emit.Emit(OpCodes.Ldsfld, predicate);
emit.Emit(OpCodes.Ldnull);
emit.Emit(OpCodes.Ldc_I4_1);
emit.Emit(OpCodes.Newarr, transport.TypeSystem.Object);
emit.Emit(OpCodes.Dup);
emit.Emit(OpCodes.Ldc_I4_0);
emit.Emit(OpCodes.Ldstr, "res://ZuneShellResources!Slider.Filled.png");
emit.Emit(OpCodes.Stelem_Ref);
emit.Emit(OpCodes.Callvirt, invoke);
emit.Emit(OpCodes.Unbox_Any, transport.TypeSystem.Boolean);
emit.Emit(OpCodes.Brfalse_S, exitTry);
emit.Emit(OpCodes.Ldc_I4_0);
emit.Emit(OpCodes.Stloc_0);
emit.Emit(OpCodes.Leave_S, returnColor);
emit.Append(exitTry);
emit.Append(handler);
emit.Emit(OpCodes.Leave_S, white);
emit.Append(white);
emit.Emit(OpCodes.Ret);
emit.Append(returnColor);
emit.Emit(OpCodes.Ret);
palette.Body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Catch)
{
    CatchType = transport.TypeSystem.Object, TryStart = lookup, TryEnd = handler,
    HandlerStart = handler, HandlerEnd = white
});

var il = gradient.Body.GetILProcessor();
var normal = new VariableDefinition(transport.TypeSystem.Int32);
var identity = new VariableDefinition(transport.TypeSystem.Int32);
gradient.Body.Variables.Add(normal);
gradient.Body.Variables.Add(identity);
var at = gradient.Body.Instructions.ToDictionary(i => i.Offset);
void Insert(int offset, params Instruction[] instructions)
{
    foreach (var instruction in instructions)
        il.InsertBefore(at[offset], instruction);
}
Insert(1, il.Create(OpCodes.Call, palette), il.Create(OpCodes.Stloc, normal),
    il.Create(OpCodes.Ldarg_2), il.Create(OpCodes.Ldc_I4_1), il.Create(OpCodes.Shl),
    il.Create(OpCodes.Ldloc, normal), il.Create(OpCodes.Ldc_I4_1), il.Create(OpCodes.And),
    il.Create(OpCodes.Or), il.Create(OpCodes.Stloc, identity));
foreach (var offset in new[] { 0x3, 0x19, 0x28d })
{
    Require(at[offset].OpCode == OpCodes.Ldarg_2 && at[offset].Next.OpCode == OpCodes.Box,
        "Expected exact fill cache lookup/store");
    at[offset].OpCode = OpCodes.Ldloc;
    at[offset].Operand = identity;
}
foreach (var offset in new[] { 0x53, 0x59, 0x60 })
{
    Require(at[offset].OpCode == OpCodes.Ldc_I4 && (int)at[offset].Operand == 255,
        "Expected exact neutral RGB channel initializer");
    at[offset].OpCode = OpCodes.Ldloc;
    at[offset].Operand = normal;
}

// Select color-specific renderer image identity. Keep the original white identity, including Video.
var whiteName = at[0x1cd];
Require(whiteName.OpCode == OpCodes.Ldstr && (string)whiteName.Operand == "EnhancedZuneMusicVolumeFill2-",
    "Unexpected original raster identity");
var storeName = whiteName.Next;
Insert(0x1cd, il.Create(OpCodes.Ldloc, normal), il.Create(OpCodes.Brtrue_S, whiteName),
    il.Create(OpCodes.Ldstr, "EnhancedZuneMusicVolumeFill2-DarkInk-"), il.Create(OpCodes.Br_S, storeName));

// No branch grows beyond a short offset. The new color initializers are shorter than the old ones.
var key = File.ReadAllBytes(args[2]);
var path = Path.GetFullPath(args[1]);
Directory.CreateDirectory(Path.GetDirectoryName(path)!);
transport.Write(path, new WriterParameters { StrongNameKeyBlob = key, DeterministicMvid = true });
using var rebuilt = ModuleDefinition.ReadModule(path);
var after = Bodies(rebuilt);
var changes = before.Keys.Where(k => before[k] != after[k]).ToArray();
Require(changes.SequenceEqual(new[]{gradient.FullName}) && after.Keys.Except(before.Keys).SequenceEqual(new[]{palette.FullName}),
    "Unrelated method edits");
Require(rebuilt.Assembly.Name.FullName == oldIdentity && rebuilt.Mvid != oldMvid &&
    rebuilt.AssemblyReferences.Select(a => a.FullName).SequenceEqual(beforeRefs), "Assembly identity/reference impact");
Require(Native.Signature(path, true, out bool verified) && verified, "Project strong name failed");
var report = new
{
    Baseline = oldHash, Candidate = Hash(path), Assembly = oldIdentity, BeforeMvid = oldMvid, AfterMvid = rebuilt.Mvid,
    ChangedMethods = changes, AddedMethods = new[]{palette.FullName}, ExactOtherMethods = before.Count - 1,
    ForceVerified = verified, ResourceFilesChanged = false
};
var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
File.WriteAllText(path + ".json", json);
Console.WriteLine(json);

MethodReference FindReference(string signature) => transport.GetTypes().SelectMany(t => t.Methods)
    .Where(m => m.HasBody).SelectMany(m => m.Body.Instructions).Select(i => i.Operand)
    .OfType<MethodReference>().First(m => m.FullName == signature);
static Dictionary<string, string> Bodies(ModuleDefinition module) => module.GetTypes().SelectMany(t => t.Methods)
    .ToDictionary(m => m.FullName, m => m.HasBody ? string.Join("\n", m.Body.Instructions.Select(i => i.ToString())) : "");
static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
static void Require(bool valid, string reason)
{
    if (!valid) throw new InvalidOperationException(reason);
}

static class Native
{
    [DllImport("mscoree.dll", EntryPoint = "StrongNameSignatureVerificationEx", CharSet = CharSet.Unicode)]
    public static extern bool Signature(string file, bool force, out bool verified);
}
