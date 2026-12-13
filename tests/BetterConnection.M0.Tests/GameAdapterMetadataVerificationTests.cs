using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Xunit;

namespace BetterConnection.M0.Tests
{
    public sealed class GameAdapterMetadataVerificationTests
    {
        [Fact]
        public void GameAdapterMetadata_TargetsActualSts2TypesAndMethods_WithoutCopyingGameAssemblies()
        {
            string repoRoot = FindRepoRoot();
            string sts2Dir = Environment.GetEnvironmentVariable("STS2_GAME_DIR")
                ?? @"D:\SteamLibrary\steamapps\common\Slay the Spire 2";
            string sts2DataDir = Path.Combine(sts2Dir, "data_sts2_windows_x86_64");
            string sts2Dll = Path.Combine(sts2DataDir, "sts2.dll");

            Assert.True(File.Exists(sts2Dll), $"Expected Steam sts2.dll at '{sts2Dll}'.");

            string adapterDll = FindBuiltDll(repoRoot, "GameAdapter", "BetterConnection.GameAdapter.dll");
            Assert.True(File.Exists(adapterDll), $"Build src/GameAdapter first; missing '{adapterDll}'.");

            string modEntryDll = FindBuiltDll(repoRoot, "ModEntry", "BetterConnectionForSts.dll");
            Assert.True(File.Exists(modEntryDll), $"Build src/ModEntry first; missing '{modEntryDll}'.");

            string modOutputDir = Path.GetDirectoryName(modEntryDll)!;
            string manifestPath = Path.Combine(modOutputDir, "mod_manifest.json");
            Assert.True(File.Exists(manifestPath), $"Expected mod_manifest.json at '{manifestPath}'.");
            string manifestJson = File.ReadAllText(manifestPath);
            Assert.Contains("\"id\": \"BetterConnectionForSts\"", manifestJson, StringComparison.Ordinal);
            Assert.True(File.Exists(Path.Combine(modOutputDir, "BetterConnection.GameAdapter.dll")), "Companion BetterConnection.GameAdapter.dll must be present in mod output.");
            Assert.True(File.Exists(Path.Combine(modOutputDir, "BetterConnection.Session.dll")), "Companion BetterConnection.Session.dll must be present in mod output.");
            Assert.True(File.Exists(Path.Combine(modOutputDir, "BetterConnection.Transport.dll")), "Companion BetterConnection.Transport.dll must be present in mod output.");
            Assert.True(File.Exists(Path.Combine(modOutputDir, "BetterConnection.Persistence.dll")), "Companion BetterConnection.Persistence.dll must be present in mod output.");
            Assert.True(File.Exists(Path.Combine(modOutputDir, "BetterConnection.Party.dll")), "Companion BetterConnection.Party.dll must be present in mod output.");

            Assert.False(File.Exists(Path.Combine(modOutputDir, "sts2.dll")), "sts2.dll must not be copied to mod output.");
            Assert.False(File.Exists(Path.Combine(modOutputDir, "0Harmony.dll")), "0Harmony.dll must not be copied to mod output.");
            Assert.False(File.Exists(Path.Combine(modOutputDir, "GodotSharp.dll")), "GodotSharp.dll must not be copied to mod output.");
            Assert.False(File.Exists(Path.Combine(modOutputDir, "Steamworks.NET.dll")), "Steamworks.NET.dll must not be copied to mod output.");

            var sts2MethodsByType = ReadTypeMethodMap(sts2Dll, out string sts2Tfm, out string sts2InfoVersion);
            Assert.Contains("v9.0", sts2Tfm, StringComparison.Ordinal);
            Assert.Contains("5b7e59a8", sts2InfoVersion, StringComparison.Ordinal);

            var patchTargets = ReadHarmonyPatchTargets(adapterDll, out Version? coreLibVersion);
            Assert.NotNull(coreLibVersion);
            Assert.Equal(9, coreLibVersion!.Major);
            Assert.NotEmpty(patchTargets);

            var failures = new List<string>();
            foreach (var target in patchTargets)
            {
                if (!sts2MethodsByType.TryGetValue(target.TypeName, out var methods))
                {
                    failures.Add($"HarmonyPatch target type '{target.TypeName}' not found in sts2.dll.");
                    continue;
                }
                if (!methods.TryGetValue(target.MethodName, out var targetParamNames))
                {
                    failures.Add($"HarmonyPatch target method '{target.TypeName}.{target.MethodName}' not found in sts2.dll.");
                    continue;
                }

                foreach (string boundParam in target.BoundParameterNames)
                {
                    if (!targetParamNames.Contains(boundParam))
                    {
                        failures.Add($"Harmony patch parameter '{boundParam}' not found on '{target.TypeName}.{target.MethodName}'. Available: [{string.Join(", ", targetParamNames)}]");
                    }
                }
            }
            Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
        }

        private sealed record HarmonyPatchTargetInfo(string TypeName, string MethodName, List<string> BoundParameterNames);

        private static string FindRepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "BetterConnectionForSts.sln")))
                    return dir.FullName;
                dir = dir.Parent;
            }
            throw new DirectoryNotFoundException("Could not locate BetterConnectionForSts.sln from test base directory.");
        }

        private static string FindBuiltDll(string repoRoot, string project, string assembly)
        {
            string configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
            return Path.Combine(repoRoot, "src", project, "bin", configuration, "net8.0", assembly);
        }

        private static Dictionary<string, Dictionary<string, HashSet<string>>> ReadTypeMethodMap(string dllPath, out string tfm, out string infoVersion)
        {
            tfm = string.Empty;
            infoVersion = string.Empty;
            using var fs = File.OpenRead(dllPath);
            using var pe = new PEReader(fs);
            var md = pe.GetMetadataReader();

            var asm = md.GetAssemblyDefinition();
            foreach (var caHandle in asm.GetCustomAttributes())
            {
                var ca = md.GetCustomAttribute(caHandle);
                string ctorType = ResolveAttrParent(md, ca.Constructor);
                if (ctorType.EndsWith("TargetFrameworkAttribute", StringComparison.Ordinal))
                    tfm = ReadFirstSerializedString(md, ca.Value) ?? string.Empty;
                else if (ctorType.EndsWith("AssemblyInformationalVersionAttribute", StringComparison.Ordinal))
                    infoVersion = ReadFirstSerializedString(md, ca.Value) ?? string.Empty;
            }

            var map = new Dictionary<string, Dictionary<string, HashSet<string>>>(StringComparer.Ordinal);
            foreach (var th in md.TypeDefinitions)
            {
                var td = md.GetTypeDefinition(th);
                string fullName = GetFullTypeName(md, td);
                var methods = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
                foreach (var mh in td.GetMethods())
                {
                    var meth = md.GetMethodDefinition(mh);
                    string mName = md.GetString(meth.Name);
                    if (!methods.TryGetValue(mName, out var pNames))
                    {
                        pNames = new HashSet<string>(StringComparer.Ordinal);
                        methods[mName] = pNames;
                    }
                    foreach (var ph in meth.GetParameters())
                    {
                        var pr = md.GetParameter(ph);
                        string pName = md.GetString(pr.Name);
                        if (!string.IsNullOrEmpty(pName)) pNames.Add(pName);
                    }
                }
                map[fullName] = methods;
            }
            return map;
        }

        private static List<HarmonyPatchTargetInfo> ReadHarmonyPatchTargets(string adapterDll, out Version? coreLibVersion)
        {
            coreLibVersion = null;
            using var fs = File.OpenRead(adapterDll);
            using var pe = new PEReader(fs);
            var md = pe.GetMetadataReader();

            foreach (var refHandle in md.AssemblyReferences)
            {
                var r = md.GetAssemblyReference(refHandle);
                string refName = md.GetString(r.Name);
                if (string.Equals(refName, "System.Runtime", StringComparison.Ordinal) ||
                    string.Equals(refName, "System.Private.CoreLib", StringComparison.Ordinal))
                {
                    coreLibVersion = r.Version;
                }
            }

            var targets = new List<HarmonyPatchTargetInfo>();
            foreach (var th in md.TypeDefinitions)
            {
                var td = md.GetTypeDefinition(th);
                foreach (var caHandle in td.GetCustomAttributes())
                {
                    var ca = md.GetCustomAttribute(caHandle);
                    string ctorType = ResolveAttrParent(md, ca.Constructor);
                    if (!string.Equals(ctorType, "HarmonyLib.HarmonyPatch", StringComparison.Ordinal))
                        continue;

                    var ctor = md.GetMemberReference((MemberReferenceHandle)ca.Constructor);
                    var signature = md.GetBlobReader(ctor.Signature);
                    signature.ReadSignatureHeader();
                    int parameterCount = signature.ReadCompressedInteger();
                    signature.ReadSignatureTypeCode(); // void return type
                    if (parameterCount < 2 || signature.ReadSignatureTypeCode() != SignatureTypeCode.TypeHandle)
                        continue;
                    signature.ReadTypeHandle();
                    var memberArgument = signature.ReadSignatureTypeCode();

                    var value = md.GetBlobReader(ca.Value);
                    if (value.ReadUInt16() != 1) continue;
                    string? rawType = value.ReadSerializedString();
                    string? methodName = memberArgument switch
                    {
                        SignatureTypeCode.String => value.ReadSerializedString(),
                        SignatureTypeCode.TypeHandle => ReadHarmonyConstructorName(md, signature.ReadTypeHandle(), ref value),
                        _ => null
                    };
                    if (string.IsNullOrEmpty(rawType) || string.IsNullOrEmpty(methodName))
                        continue;

                    var boundParams = new List<string>();
                    foreach (var mh in td.GetMethods())
                    {
                        var pm = md.GetMethodDefinition(mh);
                        string pmName = md.GetString(pm.Name);
                        if (pmName is not ("Prefix" or "Postfix")) continue;
                        foreach (var ph in pm.GetParameters())
                        {
                            string pName = md.GetString(md.GetParameter(ph).Name);
                            if (!string.IsNullOrEmpty(pName) && !pName.StartsWith("__", StringComparison.Ordinal))
                            {
                                boundParams.Add(pName);
                            }
                        }
                    }

                    string cleanType = rawType.Split(',')[0].Trim();
                    targets.Add(new HarmonyPatchTargetInfo(cleanType, methodName, boundParams));
                }
            }
            return targets;
        }

        private static string? ReadHarmonyConstructorName(MetadataReader md, EntityHandle handle, ref BlobReader value)
        {
            if (handle.Kind != HandleKind.TypeReference) return null;
            var type = md.GetTypeReference((TypeReferenceHandle)handle);
            if (md.GetString(type.Namespace) != "HarmonyLib" || md.GetString(type.Name) != "MethodType") return null;

            return value.ReadInt32() switch
            {
                3 => ".ctor",  // HarmonyLib.MethodType.Constructor
                4 => ".cctor", // HarmonyLib.MethodType.StaticConstructor
                _ => null
            };
        }

        private static string? ReadFirstSerializedString(MetadataReader md, BlobHandle handle)
        {
            var br = md.GetBlobReader(handle);
            if (br.Length < 3 || br.ReadUInt16() != 1) return null;
            return br.ReadSerializedString();
        }

        private static string ResolveAttrParent(MetadataReader md, EntityHandle handle)
        {
            if (handle.Kind == HandleKind.MemberReference)
            {
                var mr = md.GetMemberReference((MemberReferenceHandle)handle);
                if (mr.Parent.Kind == HandleKind.TypeReference)
                {
                    var tr = md.GetTypeReference((TypeReferenceHandle)mr.Parent);
                    string ns = md.GetString(tr.Namespace);
                    string name = md.GetString(tr.Name);
                    return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
                }
            }
            return string.Empty;
        }

        private static string GetFullTypeName(MetadataReader md, TypeDefinition td)
        {
            string name = md.GetString(td.Name);
            var decl = td.GetDeclaringType();
            if (!decl.IsNil)
                return GetFullTypeName(md, md.GetTypeDefinition(decl)) + "+" + name;
            string ns = md.GetString(td.Namespace);
            return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
        }
    }
}
