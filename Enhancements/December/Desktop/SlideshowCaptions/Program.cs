using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Mono.Cecil;
using Mono.Cecil.Cil;

const string Expected = "9405FBC13956C65FECAE793E982E81B2B0FA2E7A2535CCFDB4F954304BF527AB";
Require(args.Length == 3 && Hash(args[0]) == Expected && !File.Exists(args[1]), "Supply the exact Auto-scale/theme helper, output path and project signing key.");
using var module = ModuleDefinition.ReadModule(args[0]);
var identity = module.Assembly.Name.FullName;
var mvid = module.Mvid;
var references = module.AssemblyReferences.Select(a => a.FullName).ToArray();
var before = Methods(module);
var text = module.GetType("ZuneRestoration.TextTheme");
var button = module.GetType("ZuneRestoration.ButtonTheme");
var theming = text.Methods.Single(m => m.Name == "ShouldInvert");
var initial = text.Methods.Single(m => m.Name == ".cctor");
var darkFor = button.Methods.Single(m => m.Name == "DarkFor");
var remember = text.Methods.Single(m => m.Name == "Remember");
var experience = text.Methods.Single(m => m.Name == "ExperienceAllowed");
var defaultInstance = From(experience, "get_DefaultInstance");
var currentPage = From(experience, "get_CurrentPage");
var viewType = text.Fields.Single(f => f.Name == "ViewType");
var flags = text.Fields.Single(f => f.Name == "F");
var getProperty = Find("System.Reflection.PropertyInfo System.Type::GetProperty(System.String,System.Reflection.BindingFlags)");
var getValue = Find("System.Object System.Reflection.PropertyInfo::GetValue(System.Object,System.Object[])");
var getType = Find("System.Type System.Object::GetType()");
var typeName = Find("System.String System.Type::get_FullName()");
var equal = Find("System.Boolean System.String::op_Equality(System.String,System.String)");
var instance = Find("System.Boolean System.Type::IsInstanceOfType(System.Object)");

var propertyName = new FieldDefinition("CaptionViewName", FieldAttributes.Static | FieldAttributes.Private | FieldAttributes.InitOnly, getProperty.ReturnType);
var propertyParent = new FieldDefinition("CaptionViewParent", FieldAttributes.Static | FieldAttributes.Private | FieldAttributes.InitOnly, getProperty.ReturnType);
text.Fields.Add(propertyName);
text.Fields.Add(propertyParent);
var initialize = initial.Body.GetILProcessor();
var end = initial.Body.Instructions.Last();
Require(end.OpCode == OpCodes.Ret, "Unexpected TextTheme static initializer.");
foreach (var pair in new[] { (Name: "Name", Field: propertyName), (Name: "Parent", Field: propertyParent) })
{
    foreach (var op in new[] { initialize.Create(OpCodes.Ldsfld, viewType), initialize.Create(OpCodes.Ldstr, pair.Name),
        initialize.Create(OpCodes.Ldsfld, flags), initialize.Create(OpCodes.Ldc_I4_2), initialize.Create(OpCodes.Or), initialize.Create(OpCodes.Callvirt, getProperty),
        initialize.Create(OpCodes.Stsfld, pair.Field) })
        initialize.InsertBefore(end, op);
}

var darkCaption = new MethodDefinition("UseDarkSlideshowSpeedCaption", MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig, module.TypeSystem.Boolean);
button.Methods.Add(darkCaption);
var dark = darkCaption.Body.GetILProcessor();
dark.Emit(OpCodes.Ldstr, "res://ZuneShellResources!Slider.Slideshow.Filled.png");
dark.Emit(OpCodes.Call, darkFor);
dark.Emit(OpCodes.Ret);

var owns = new MethodDefinition("IsSlideshowSpeedCaption", MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig, module.TypeSystem.Boolean);
owns.Parameters.Add(new ParameterDefinition("owner", ParameterAttributes.None, module.TypeSystem.Object));
text.Methods.Add(owns);
owns.Body.InitLocals = true;
foreach (var type in new[] { module.TypeSystem.String, module.TypeSystem.Object, module.TypeSystem.Object })
    owns.Body.Variables.Add(new VariableDefinition(type));
var scan = owns.Body.GetILProcessor();
var checkOwner = scan.Create(OpCodes.Ldsfld, viewType);
var staticCheck = scan.Create(OpCodes.Ldloc_0);
var accepted = scan.Create(OpCodes.Ldc_I4_1);
var reject = scan.Create(OpCodes.Ldc_I4_0);

scan.Emit(OpCodes.Call, defaultInstance);
scan.Emit(OpCodes.Isinst, currentPage.DeclaringType);
scan.Emit(OpCodes.Dup);
var noPage = scan.Create(OpCodes.Pop);
scan.Emit(OpCodes.Brfalse, noPage);
scan.Emit(OpCodes.Callvirt, currentPage);
scan.Emit(OpCodes.Dup);
scan.Emit(OpCodes.Brfalse, noPage);
scan.Emit(OpCodes.Callvirt, getType);
scan.Emit(OpCodes.Callvirt, typeName);
scan.Emit(OpCodes.Stloc_0);
NameEquals("ZuneUI.PhotoLibraryPage");
scan.Emit(OpCodes.Brtrue, checkOwner);
NameEquals("ZuneUI.SlideshowLand");
scan.Emit(OpCodes.Brfalse, reject);
scan.Append(checkOwner);
scan.Emit(OpCodes.Ldarg_0);
scan.Emit(OpCodes.Callvirt, instance);
scan.Emit(OpCodes.Brfalse, reject);
ReadProperty(propertyName, OpCodes.Ldarg_0);
scan.Emit(OpCodes.Castclass, module.TypeSystem.String);
scan.Emit(OpCodes.Ldstr, "Label");
scan.Emit(OpCodes.Call, equal);
scan.Emit(OpCodes.Brfalse, reject);
ReadProperty(propertyParent, OpCodes.Ldarg_0);
scan.Emit(OpCodes.Stloc_1);
scan.Emit(OpCodes.Ldloc_1);
scan.Emit(OpCodes.Brfalse, reject);
ReadProperty(propertyParent, OpCodes.Ldloc_1);
scan.Emit(OpCodes.Stloc_2);
scan.Emit(OpCodes.Ldloc_2);
scan.Emit(OpCodes.Brfalse, reject);
ReadProperty(propertyName, OpCodes.Ldloc_2);
scan.Emit(OpCodes.Castclass, module.TypeSystem.String);
scan.Emit(OpCodes.Stloc_0);
ReadProperty(propertyParent, OpCodes.Ldloc_2);
scan.Emit(OpCodes.Stloc_2);
scan.Emit(OpCodes.Ldloc_2);
scan.Emit(OpCodes.Brfalse, reject);
ReadProperty(propertyName, OpCodes.Ldloc_2);
scan.Emit(OpCodes.Castclass, module.TypeSystem.String);
scan.Emit(OpCodes.Ldstr, "SpeedRow");
scan.Emit(OpCodes.Call, equal);
scan.Emit(OpCodes.Brfalse, reject);
NameEquals("SpeedDynamic");
scan.Emit(OpCodes.Brtrue, accepted);
scan.Append(staticCheck);
scan.Emit(OpCodes.Ldstr, "SpeedStatic");
scan.Emit(OpCodes.Call, equal);
scan.Emit(OpCodes.Brfalse, reject);
ReadProperty(propertyName, OpCodes.Ldloc_1);
scan.Emit(OpCodes.Castclass, module.TypeSystem.String);
scan.Emit(OpCodes.Ldstr, "SpeedSummary");
scan.Emit(OpCodes.Call, equal);
scan.Emit(OpCodes.Ret);
scan.Append(accepted);
scan.Emit(OpCodes.Ret);
scan.Append(noPage);
scan.Append(reject);
scan.Emit(OpCodes.Ret);

var paint = theming.Body.GetILProcessor();
var onEntry = theming.Body.ExceptionHandlers.Single().TryStart;
var originalEntry = onEntry.Next;
var tail = theming.Body.Instructions.Last().Previous;
var destination = (Instruction)theming.Body.Instructions.First(i =>
    i.OpCode.Code is Code.Leave or Code.Leave_S).Operand;
Require(onEntry.OpCode == OpCodes.Nop && tail.OpCode == OpCodes.Ldloc_0,
    "Unexpected early/return structure in authenticated helper.");
foreach (var op in new[] { paint.Create(OpCodes.Ldarg_1), paint.Create(OpCodes.Ldc_I4_S, (sbyte)24),
    paint.Create(OpCodes.Shr_Un), paint.Create(OpCodes.Brfalse_S, originalEntry),
    paint.Create(OpCodes.Ldarg_0), paint.Create(OpCodes.Call, owns), paint.Create(OpCodes.Brfalse_S, originalEntry),
    paint.Create(OpCodes.Ldarg_0), paint.Create(OpCodes.Call, remember), paint.Create(OpCodes.Call, darkCaption),
    paint.Create(OpCodes.Stloc_0), paint.Create(OpCodes.Leave, destination) })
    paint.InsertBefore(originalEntry, op);

var output = Path.GetFullPath(args[1]);
Directory.CreateDirectory(Path.GetDirectoryName(output)!);
module.Write(output, new WriterParameters { StrongNameKeyBlob = File.ReadAllBytes(args[2]), DeterministicMvid = true });
using var result = ModuleDefinition.ReadModule(output);
var after = Methods(result);
var scoped = before.Keys.Where(k => before[k] != after[k]).Order().ToArray();
var want = new[]{theming.FullName, initial.FullName}.Order().ToArray();
var added = after.Keys.Except(before.Keys).Order().ToArray();
Require(scoped.SequenceEqual(want) && added.SequenceEqual(new[]{owns.FullName, darkCaption.FullName}.Order()),
    "Unrelated method edits.");
Require(result.Assembly.Name.FullName == identity && result.Mvid != mvid &&
    result.AssemblyReferences.Select(a => a.FullName).SequenceEqual(references) &&
    Native.Signature(output, true, out bool verified) && verified, "Identity, fresh MVID or signature check failed.");
var proof = JsonSerializer.Serialize(new
{
    Baseline = Expected, Candidate = Hash(output), BeforeMvid = mvid, AfterMvid = result.Mvid,
    ChangedMethods = scoped, AddedMethods = added, OtherMethodsExact = before.Count - scoped.Length,
    ResourceDllChanges = false, VerifiedStrongName = true
}, new JsonSerializerOptions { WriteIndented = true });
File.WriteAllText(output + ".json", proof);
Console.WriteLine(proof);

void ReadProperty(FieldDefinition property, OpCode owner)
{
    scan.Emit(OpCodes.Ldsfld, property);
    scan.Emit(owner);
    scan.Emit(OpCodes.Ldnull);
    scan.Emit(OpCodes.Callvirt, getValue);
}
void NameEquals(string name)
{
    scan.Emit(OpCodes.Ldloc_0);
    scan.Emit(OpCodes.Ldstr, name);
    scan.Emit(OpCodes.Call, equal);
}
static MethodReference From(MethodDefinition definition, string name) => definition.Body.Instructions.Select(i => i.Operand)
    .OfType<MethodReference>().First(m => m.Name == name);
MethodReference Find(string fullName) => module.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody)
    .SelectMany(m => m.Body.Instructions).Select(i => i.Operand).OfType<MethodReference>().First(m => m.FullName == fullName);
static Dictionary<string, string> Methods(ModuleDefinition image) => image.GetTypes().SelectMany(t => t.Methods)
    .ToDictionary(m => m.FullName, m => m.HasBody ? string.Join("\n", m.Body.Instructions.Select(i => i.ToString())) : "");
static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
static void Require(bool yes, string reason)
{
    if (!yes)
        throw new InvalidOperationException(reason);
}

static class Native
{
    [DllImport("mscoree.dll", EntryPoint = "StrongNameSignatureVerificationEx", CharSet = CharSet.Unicode)]
    public static extern bool Signature(string file, bool force, out bool verified);
}
