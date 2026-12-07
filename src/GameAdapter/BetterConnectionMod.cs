using System;
using System.Collections.Generic;
using System.Reflection;
using BetterConnection.GameAdapter.Diagnostics;
using HarmonyLib;
using MegaCrit.Sts2.Core.Modding;

namespace BetterConnection.GameAdapter
{
    /// <summary>
    /// Mod entry point registered via STS2 ModInitializerAttribute.
    /// Installs single-owner M0 observation and reconnection hooks without modifying vanilla saves.
    /// </summary>
    [ModInitializer("Initialize")]
    public static class BetterConnectionMod
    {
        public const string HarmonyId = "com.betterconnection.sts2.m0";
        private static Harmony? _harmony;

        public static void Initialize()
        {
            if (_harmony != null) return;

            M0LiveDiagnostics.EnsureInitialized();
            _harmony = new Harmony(HarmonyId);
            _harmony.PatchAll(Assembly.GetExecutingAssembly());
            RecordDiagnostic("Initialized BetterConnection M0 GameAdapter live patches.");
        }

        public static string GetLogFilePath() => M0LiveDiagnostics.LogFilePath;

        internal static void RecordDiagnostic(string message) => M0LiveDiagnostics.WriteLine(message);
    }
}
