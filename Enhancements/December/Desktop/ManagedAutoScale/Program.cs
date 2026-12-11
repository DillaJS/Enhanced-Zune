using Mono.Cecil;
using System.Buffers.Binary;
using Mono.Cecil.Cil;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

if (args.Length != 3)
    throw new ArgumentException("Expected frozen root, output root, and existing project signing key path.");

var frozen = Path.GetFullPath(args[0]);
var output = Path.GetFullPath(args[1]);
Directory.CreateDirectory(output);
var signingKey = File.ReadAllBytes(args[2]);

var results = new object[]
{
    Patch("Program/ZuneScalingSettings.dll", "DFF690A002B178BCC3CEDD3CD5FCA932E20979468CA582F6A641DE93794BE030", true,
        new Site("ZuneRestoration.DisplaySession", "get_ScalingIndex", 0x1d, Code.Ldc_I4_5, 0x1b, 0x16),
        new Site("ZuneRestoration.DisplaySession", "SetScaling", 0x26, Code.Ldc_I4_5, 0x1b, 0x16),
        new Site("ZuneRestoration.DisplaySession", "Commit", 0x2a, Code.Ldc_I4_5, 0x1b, 0x16)),
    Patch("Program/UIXControls.dll", "5D0CF474B49365877A687BEB272AC1B7069D94B0056244B0CB62BCF72A023D51", false,
        new Site("ZuneRestoration.RestartBatch", "Snapshot", 0x12, Code.Ldc_I4_5, 0x1b, 0x16)),
    Patch("User/Microsoft/Zune/LocalArtistPhotos/ZuneArtistPhotoMenu.dll", "F5F1429AE26E306D4A42E7AC0EF366A47DD9D51EC52CD8AB1C1DBF82819850CE", true,
        new Site("EnhancedZune.ArtistPhotos.QuickplayArtwork", "ReadThumbnailScale", 0x2d, Code.Ldc_I4_5, 0x1b, 0x16),
        new Site("EnhancedZune.ArtistPhotos.QuickplayArtwork", "ReadThumbnailScale", 0x5f, Code.Ldloc_2, 0x08, 0x16))
};
var proof = JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true });
File.WriteAllText(Path.Combine(output, "Managed-Patch-Proof.json"), proof);
Console.WriteLine(proof);

object Patch(string relativePath, string expectedHash, bool reSign, params Site[] sites)
{
    var sourcePath = Path.Combine(frozen, relativePath);
    var candidatePath = Path.Combine(output, relativePath);
    var source = File.ReadAllBytes(sourcePath);
    Require(Sha(source) == expectedHash, "Wrong frozen baseline " + relativePath);
    var candidate = (byte[])source.Clone();

    using var reader = new PEReader(new MemoryStream(source));
    using var old = ModuleDefinition.ReadModule(new MemoryStream(source));
    var signature = reader.PEHeaders.CorHeader!.StrongNameSignatureDirectory;
    Require(reader.PEHeaders.TryGetDirectoryOffset(signature, out int signatureOffset), "Missing signature");
    var approved = new HashSet<int>();
    var changedMethods = new HashSet<string>();
    var positions = new List<int>();

    foreach (var site in sites)
    {
        var method = old.GetType(site.Type).Methods.Single(m => m.Name == site.Method);
        var instruction = method.Body.Instructions.Single(i => i.Offset == site.IlOffset);
        Require(instruction.OpCode.Code == site.Before, "Unexpected IL " + method.FullName);
        var body = reader.PEHeaders.SectionHeaders.Single(s =>
            method.RVA >= s.VirtualAddress && method.RVA - s.VirtualAddress < s.SizeOfRawData);
        var headerPos = body.PointerToRawData + method.RVA - body.VirtualAddress;
        var headerSize = (source[headerPos] & 3) == 2 ? 1 : (source[headerPos + 1] >> 4) * 4;
        var position = headerPos + headerSize + site.IlOffset;
        Require(source[position] == site.OldByte, "Unexpected instruction byte");
        approved.Add(position);
        positions.Add(position);
        candidate[position] = site.NewByte;
        changedMethods.Add(method.FullName);
    }

    var oldMvid = old.Mvid.ToByteArray();
    var mvidOffset = source.AsSpan().IndexOf(oldMvid);
    Require(mvidOffset >= 0 && source.AsSpan(mvidOffset + 1).IndexOf(oldMvid) < 0, "MVID is not unique");
    var versionBytes = SHA256.HashData(Encoding.UTF8.GetBytes(expectedHash + ":use-windows-dpi-when-scale-is-unset"));
    var newMvid = new Guid(versionBytes.AsSpan(0, 16));
    newMvid.TryWriteBytes(candidate.AsSpan(mvidOffset, 16));
    approved.UnionWith(Enumerable.Range(mvidOffset, 16));

    var baselineSignatureValid = ValidSignature(sourcePath);
    Require(reSign == baselineSignatureValid, "Unexpected verification policy for exact baseline " + relativePath);
    Require(!File.Exists(candidatePath), "Choose a fresh staging directory.");
    Directory.CreateDirectory(Path.GetDirectoryName(candidatePath)!);
    if (reSign)
    {
        using var rsa = RSA.Create();
        rsa.ImportParameters(DecodeSigningKey(signingKey));
        byte[] originalSignature = StrongSign(source, reader.PEHeaders, signatureOffset, signature.Size, rsa);
        Require(source.AsSpan(signatureOffset, signature.Size).SequenceEqual(originalSignature),
            "Existing signature did not reproduce with the project key and PE hash rules.");
        StrongSign(candidate, reader.PEHeaders, signatureOffset, signature.Size, rsa).CopyTo(candidate, signatureOffset);
        approved.UnionWith(Enumerable.Range(signatureOffset, signature.Size));
    }
    using (var file = new FileStream(candidatePath, FileMode.CreateNew))
        file.Write(candidate);
    var signedValid = ValidSignature(candidatePath);
    Require(signedValid == baselineSignatureValid, "Strong-name verification behavior changed");
    var final = File.ReadAllBytes(candidatePath);
    Require(final.Length == source.Length, "Binary length changed");
    Require(Enumerable.Range(0, source.Length).All(i => final[i] == source[i] || approved.Contains(i)), "An unapproved byte changed");
    using var after = ModuleDefinition.ReadModule(new MemoryStream(final));
    Require(after.Assembly.FullName == old.Assembly.FullName && after.Mvid == newMvid && newMvid != old.Mvid, "CLR identity mismatch");

    var beforeMethods = old.GetTypes().SelectMany(t => t.Methods).ToDictionary(m => m.FullName, Body);
    var afterMethods = after.GetTypes().SelectMany(t => t.Methods).ToDictionary(m => m.FullName, Body);
    Require(beforeMethods.Keys.ToHashSet().SetEquals(afterMethods.Keys), "Managed method inventory changed");
    Require(beforeMethods.Keys.Where(m => beforeMethods[m] != afterMethods[m]).ToHashSet().SetEquals(changedMethods), "Unapproved IL changed");
    return new
    {
        Relative = relativePath, Candidate = candidatePath, BaselineSHA256 = expectedHash, SHA256 = Sha(final),
        BaselineMvid = old.Mvid, Mvid = after.Mvid, Assembly = old.Assembly.FullName,
        BaselineForceVerification = baselineSignatureValid, CandidateForceVerification = signedValid,
        ChangedMethods = changedMethods, InstructionFileOffsets = positions.Select(i => "0x" + i.ToString("x")).ToArray(),
        OtherMethodsExact = beforeMethods.Count - changedMethods.Count, AllOtherBytesExceptMvidAndProjectSignatureExact = true
    };
}

static RSAParameters DecodeSigningKey(byte[] blob)
{
    Require(blob[0] == 7 && BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan(8)) == 0x32415352,
        "Project key is not a CAPI RSA private key");
    int length = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan(12))) / 8;
    int cursor = 16;
    byte[] Read(int count)
    {
        var value = blob.AsSpan(cursor, count).ToArray();
        Array.Reverse(value);
        cursor += count;
        return value;
    }
    var paddedExponent = Read(4);
    return new RSAParameters
    {
        Exponent = paddedExponent.SkipWhile(b => b == 0).ToArray(),
        Modulus = Read(length), P = Read(length / 2), Q = Read(length / 2),
        DP = Read(length / 2), DQ = Read(length / 2), InverseQ = Read(length / 2), D = Read(length)
    };
}

static byte[] StrongSign(byte[] image, PEHeaders headers, int signatureOffset, int signatureSize, RSA rsa)
{
    int headersEnd = headers.PEHeaderStartOffset + headers.CoffHeader.SizeOfOptionalHeader + 40 * headers.SectionHeaders.Length;
    var peHeaders = image.AsSpan(0, headersEnd).ToArray();
    peHeaders.AsSpan(headers.PEHeaderStartOffset + 64, 4).Clear();
    int directoryOffset = headers.PEHeaderStartOffset + (headers.PEHeader!.Magic == PEMagic.PE32 ? 96 : 112);
    peHeaders.AsSpan(directoryOffset + 4 * 8, 8).Clear();

    using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
    digest.AppendData(peHeaders);
    foreach (var section in headers.SectionHeaders)
    {
        int start = section.PointerToRawData;
        int end = start + section.SizeOfRawData;
        if (signatureOffset >= start && signatureOffset + signatureSize <= end)
        {
            digest.AppendData(image.AsSpan(start, signatureOffset - start));
            int signatureEnd = signatureOffset + signatureSize;
            digest.AppendData(image.AsSpan(signatureEnd, end - signatureEnd));
        }
        else
            digest.AppendData(image.AsSpan(start, section.SizeOfRawData));
    }
    var signature = rsa.SignHash(digest.GetHashAndReset(), HashAlgorithmName.SHA1, RSASignaturePadding.Pkcs1);
    Require(signature.Length == signatureSize, "Unexpected RSA signature length.");
    Array.Reverse(signature);
    return signature;
}
static bool ValidSignature(string path) =>
    Native.StrongNameSignatureVerificationEx(path, true, out var verified) && verified;

static string Body(MethodDefinition method) =>
    method.HasBody ? string.Join("\n", method.Body.Instructions.Select(i => i.ToString())) : "";

static string Sha(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

static void Require(bool valid, string detail)
{
    if (!valid)
        throw new InvalidOperationException(detail);
}

record Site(string Type, string Method, int IlOffset, Code Before, byte OldByte, byte NewByte);
static class Native
{
    [DllImport("mscoree.dll", CharSet = CharSet.Unicode)]
    public static extern bool StrongNameSignatureVerificationEx(string path, bool force, out bool verified);


}
