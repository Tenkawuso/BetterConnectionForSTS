using System;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;

namespace BetterConnection.ModEntry
{
    /// <summary>
    /// Lightweight STS2 mod entry shim matching mod_manifest.json ("BetterConnectionForSts.dll").
    /// Registers companion assembly resolution before loading BetterConnection.GameAdapter.dll,
    /// avoiding ReflectionTypeLoadException during ModManager.TryLoadMod.GetTypes().
    /// </summary>
    [ModInitializer("Initialize")]
    public static class BetterConnectionModEntry
    {
        private static int _initialized;

        public static void Initialize()
        {
            if (System.Threading.Interlocked.Exchange(ref _initialized, 1) != 0)
            {
                return;
            }

            Assembly entryAssembly = typeof(BetterConnectionModEntry).Assembly;
            string? modDir = Path.GetDirectoryName(entryAssembly.Location);
            if (string.IsNullOrEmpty(modDir))
            {
                return;
            }

            AssemblyLoadContext alc = AssemblyLoadContext.GetLoadContext(entryAssembly) ?? AssemblyLoadContext.Default;
            alc.Resolving += (context, name) => ResolveCompanion(modDir, name, context.LoadFromAssemblyPath);
            AppDomain.CurrentDomain.AssemblyResolve += (_, args) =>
                ResolveCompanion(modDir, new AssemblyName(args.Name), Assembly.LoadFrom);

            string gameAdapterPath = Path.Combine(modDir, "BetterConnection.GameAdapter.dll");
            Assembly gameAdapter = alc.LoadFromAssemblyPath(gameAdapterPath);
            Type? modType = gameAdapter.GetType("BetterConnection.GameAdapter.BetterConnectionMod", throwOnError: true);
            MethodInfo? initMethod = modType?.GetMethod("Initialize", BindingFlags.Public | BindingFlags.Static);
            initMethod?.Invoke(null, null);

            Log.Info($"[BetterConnectionForSts] Loaded BetterConnection.GameAdapter from '{modDir}'.", 2);
        }

        private static Assembly? ResolveCompanion(
            string modDir,
            AssemblyName requestedName,
            Func<string, Assembly> loader)
        {
            if (string.IsNullOrEmpty(requestedName.Name) ||
                !requestedName.Name.StartsWith("BetterConnection.", StringComparison.Ordinal))
            {
                return null;
            }

            foreach (Assembly loaded in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (string.Equals(loaded.GetName().Name, requestedName.Name, StringComparison.Ordinal))
                {
                    return loaded;
                }
            }

            string candidate = Path.Combine(modDir, requestedName.Name + ".dll");
            return File.Exists(candidate) ? loader(candidate) : null;
        }
    }
}
