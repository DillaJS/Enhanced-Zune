using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Mono.Cecil;
using Mono.Cecil.Cil;

const string seriesHash = "5BE915942D125136309E09F68EA6B223FFF1E249688B48A65CE0CB36ECD78BA5";
const string lightModeHash = "1DFD90F00717E1BAC89D6F937B616C1695809EB04034F5450A79BDFF2E56AB35";
const string warmupType = "EnhancedZune.VideoSeries.VideoThumbnailWarmup";
const string thumbnailSettingsType = "EnhancedZune.VideoSeries.ThumbnailSettings";
const string optionsType = "EnhancedZune.LightMode.Options";
if (args.Length != 4 || Hash(args[0]) != seriesHash || Hash(args[1]) != lightModeHash || File.Exists(args[3]))
    throw new ArgumentException("Supply the pinned Series and Light mode binaries, signing key, and a new output path.");

using var previous = ModuleDefinition.ReadModule(args[0]);
using var patched = ModuleDefinition.ReadModule(args[0]);
using var lightMode = ModuleDefinition.ReadModule(args[1]);
var warmup = patched.GetType(warmupType);
var settings = patched.GetType(thumbnailSettingsType);
var options = lightMode.GetType(optionsType);
var disabled = patched.ImportReference(Method(options, "get_OptionalBackgroundTasksDisabled"));
var subscribe = patched.ImportReference(Method(options, "add_Changed"));
var saved = Method(settings, "get_Enabled");
var enabled = warmup.Fields.Single(field => field.Name == "enabled");
var catalog = Method(warmup, "AfterCatalogReady");
var setEnabled = Method(warmup, "SetEnabled");
var start = Method(warmup, "StartIfReady");
var active = Method(warmup, "IsActive");
var initialize = Method(warmup, ".cctor");
var eventHandlerCtor = Types(patched.Types).SelectMany(type => type.Methods)
    .Where(method => method.HasBody)
    .SelectMany(method => method.Body.Instructions)
    .Where(instruction => instruction.OpCode == OpCodes.Newobj)
    .Select(instruction => (MethodReference)instruction.Operand)
    .First(method => method.DeclaringType.FullName == "System.EventHandler");

var effective = new MethodDefinition("EffectiveEnabled", MethodAttributes.Private | MethodAttributes.Static,
    patched.TypeSystem.Boolean);
effective.Parameters.Add(new ParameterDefinition("requested", ParameterAttributes.None, patched.TypeSystem.Boolean));
warmup.Methods.Add(effective);
var check = effective.Body.GetILProcessor();
check.Emit(OpCodes.Ldarg_0);
check.Emit(OpCodes.Call, disabled);
check.Emit(OpCodes.Ldc_I4_0);
check.Emit(OpCodes.Ceq);
check.Emit(OpCodes.And);
check.Emit(OpCodes.Ret);

// Catalog initialization reads the saved Videos preference and then applies the Light mode override.
var readSaved = catalog.Body.Instructions.Single(instruction =>
    instruction.Operand is MethodReference reference && reference.FullName == saved.FullName);
catalog.Body.GetILProcessor().InsertAfter(readSaved, Instruction.Create(OpCodes.Call, effective));

// Option commits reuse the existing worker generation. An unchanged effective preference
// must not cancel or restart a pass when another Light mode checkbox changes.
var setBody = setEnabled.Body.GetILProcessor();
var assignment = setEnabled.Body.Instructions.Single(instruction => instruction.OpCode == OpCodes.Stsfld &&
    instruction.Operand is FieldReference field && field.FullName == enabled.FullName).Previous;
var finish = setEnabled.Body.Instructions.Single(instruction => instruction.OpCode == OpCodes.Leave_S);
var setRegion = setEnabled.Body.ExceptionHandlers.Single();
if (assignment.OpCode != OpCodes.Ldarg_0 || setRegion.TryStart != assignment)
    throw new InvalidOperationException("Unexpected thumbnail worker commit control flow.");
var requested = setBody.Create(OpCodes.Ldarg_0);
foreach (var instruction in new[] {
    requested,
    setBody.Create(OpCodes.Call, effective),
    setBody.Create(OpCodes.Starg_S, setEnabled.Parameters[0]),
    setBody.Create(OpCodes.Ldarg_0),
    setBody.Create(OpCodes.Ldsfld, enabled),
    setBody.Create(OpCodes.Beq_S, finish)
})
    setBody.InsertBefore(assignment, instruction);
setRegion.TryStart = requested;

// Opting out prevents a new worker from starting and prevents an existing worker from
// making its next native extraction request, even if the settings event is still being delivered.
var startBody = start.Body.GetILProcessor();
var startFirst = start.Body.Instructions[0];
var noStart = start.Body.Instructions.Single(instruction =>
    instruction.OpCode == OpCodes.Ret && instruction != start.Body.Instructions.Last());
startBody.InsertBefore(startFirst, startBody.Create(OpCodes.Call, disabled));
startBody.InsertBefore(startFirst, startBody.Create(OpCodes.Brtrue_S, noStart));
var activeRegion = active.Body.ExceptionHandlers.Single();
var activeBody = active.Body.GetILProcessor();
var activeFirst = activeRegion.TryStart;
if (activeFirst.OpCode != OpCodes.Ldsfld || ((FieldReference)activeFirst.Operand).FullName != enabled.FullName)
    throw new InvalidOperationException("Unexpected thumbnail worker continuation control flow.");
var inactive = (Instruction)activeFirst.Next.Operand;
if (inactive.OpCode != OpCodes.Ldc_I4_0)
    throw new InvalidOperationException("Expected the existing worker's false-result branch.");
var checkNow = activeBody.Create(OpCodes.Call, disabled);
activeBody.InsertBefore(activeFirst, checkNow);
activeBody.InsertBefore(activeFirst, activeBody.Create(OpCodes.Brtrue_S, inactive));
activeRegion.TryStart = checkNow;

// A single process-lifetime listener matches the lifetime of the static worker state.
var onChanged = new MethodDefinition("OptionalBackgroundOptionsChanged", MethodAttributes.Private | MethodAttributes.Static,
    patched.TypeSystem.Void);
onChanged.Parameters.Add(new ParameterDefinition("sender", ParameterAttributes.None, patched.TypeSystem.Object));
onChanged.Parameters.Add(new ParameterDefinition("args", ParameterAttributes.None, subscribe.Parameters[0].ParameterType));
onChanged.Parameters[1].ParameterType = eventHandlerCtor.DeclaringType.Module == patched
    ? Types(patched.Types).SelectMany(type => type.Methods).SelectMany(method => method.Parameters)
        .First(parameter => parameter.ParameterType.FullName == "System.EventArgs").ParameterType
    : throw new InvalidOperationException("Expected a CLR2 delegate type in the Series helper.");
warmup.Methods.Add(onChanged);
var eventBody = onChanged.Body.GetILProcessor();
eventBody.Emit(OpCodes.Call, saved);
eventBody.Emit(OpCodes.Call, setEnabled);
eventBody.Emit(OpCodes.Ret);
var initBody = initialize.Body.GetILProcessor();
var initEnd = initialize.Body.Instructions.Single(instruction => instruction.OpCode == OpCodes.Ret);
foreach (var instruction in new[] {
    initBody.Create(OpCodes.Ldnull), initBody.Create(OpCodes.Ldftn, onChanged),
    initBody.Create(OpCodes.Newobj, eventHandlerCtor), initBody.Create(OpCodes.Call, subscribe)
})
    initBody.InsertBefore(initEnd, instruction);

patched.Mvid = Guid.NewGuid();
patched.Write(args[3], new WriterParameters { StrongNameKeyBlob = File.ReadAllBytes(args[2]) });
using var output = ModuleDefinition.ReadModule(args[3]);
var outputMethods = Types(output.Types).SelectMany(type => type.Methods).ToDictionary(method => method.FullName);
var beforeMethods = Types(previous.Types).SelectMany(type => type.Methods).ToArray();
var changed = beforeMethods.Where(method => Body(method) != Body(outputMethods[method.FullName]))
    .Select(method => method.FullName).Order().ToArray();
var expectedChanged = new[] { catalog, setEnabled, start, active, initialize }.Select(method => method.FullName).Order();
var expectedReferences = previous.AssemblyReferences.Select(reference => reference.FullName)
    .Append(lightMode.Assembly.Name.FullName).Order();
if (!changed.SequenceEqual(expectedChanged) || outputMethods.Count != beforeMethods.Length + 2 ||
    output.Mvid == previous.Mvid || output.Assembly.Name.FullName != previous.Assembly.Name.FullName ||
    output.RuntimeVersion != "v2.0.50727" || output.Architecture != TargetArchitecture.AMD64 ||
    !output.AssemblyReferences.Select(reference => reference.FullName).Order().SequenceEqual(expectedReferences) ||
    !Native.StrongNameSignatureVerificationEx(args[3], true, out bool verified) || !verified)
    throw new InvalidOperationException("The signed helper does not match the required change scope.");
var result = JsonSerializer.Serialize(new {
    Baseline = Hash(args[0]), RequiredLightMode = Hash(args[1]), Candidate = Hash(args[3]), Changed = changed,
    NewMethods = new[] { effective.FullName, onChanged.FullName }, UnchangedMethods = beforeMethods.Length - changed.Length,
    ExistingThumbnailWorkAndTvRefreshExact = true,
    StrongNameVerified = verified
}, new JsonSerializerOptions { WriteIndented = true });
File.WriteAllText(Path.Combine(Path.GetDirectoryName(args[3])!, "Build-Audit.json"), result + Environment.NewLine);
Console.WriteLine(result);

static MethodDefinition Method(TypeDefinition type, string name) => type.Methods.Single(method => method.Name == name);
static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
static IEnumerable<TypeDefinition> Types(IEnumerable<TypeDefinition> types) =>
    types.SelectMany(type => new[] { type }.Concat(Types(type.NestedTypes)));
static string Body(MethodDefinition method)
{
    if (!method.HasBody)
        return "";
    var body = method.Body;
    int Index(Instruction? instruction) => instruction == null ? -1 : body.Instructions.IndexOf(instruction);
    string Operand(object? value) => value switch {
        null => "",
        Instruction branch => "B" + Index(branch),
        Instruction[] branches => string.Join(",", branches.Select(Index)),
        VariableDefinition variable => "V" + variable.Index,
        ParameterDefinition parameter => "P" + parameter.Index,
        MemberReference member => member.FullName,
        _ => value.ToString() ?? ""
    };
    return string.Join("\n", body.Instructions.Select(instruction => instruction.OpCode.Code + ":" + Operand(instruction.Operand))) +
        "\nLOCALS:" + body.InitLocals + ":" + string.Join(";", body.Variables.Select(variable => variable.VariableType.FullName)) +
        "\nEH:" + string.Join(";", body.ExceptionHandlers.Select(handler =>
            $"{handler.HandlerType}:{handler.CatchType}:{Index(handler.TryStart)}:{Index(handler.TryEnd)}:" +
            $"{Index(handler.HandlerStart)}:{Index(handler.HandlerEnd)}:{Index(handler.FilterStart)}"));
}
static class Native
{
    [DllImport("mscoree.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool StrongNameSignatureVerificationEx(string path,
        [MarshalAs(UnmanagedType.Bool)] bool force, [MarshalAs(UnmanagedType.Bool)] out bool verified);
}
