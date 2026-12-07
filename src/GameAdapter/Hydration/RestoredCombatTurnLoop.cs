using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Helpers;

namespace BetterConnection.GameAdapter.Hydration
{
    internal static class RestoredCombatTurnLoop
    {
        private static readonly Type TurnStateType =
            typeof(CombatManager).Assembly.GetType("MegaCrit.Sts2.Core.Combat.CombatTurnState", throwOnError: true)!;
        private static readonly AccessTools.FieldRef<CombatManager, Task?> TurnLoopTask =
            AccessTools.FieldRefAccess<CombatManager, Task?>("_turnLoopTask");
        private static readonly PropertyInfo EndTurnSignalSource = AccessTools.Property(TurnStateType, "EndTurnSignalSource");
        private static readonly PropertyInfo BeginEnemyTurnSignalSource = AccessTools.Property(TurnStateType, "BeginEnemyTurnSignalSource");
        private static readonly PropertyInfo IsLive = AccessTools.Property(TurnStateType, "IsLive");
        private static readonly PropertyInfo Cancellation = AccessTools.Property(TurnStateType, "Ct");
        private static readonly MethodInfo AwaitTurnEnd = AccessTools.Method(typeof(CombatManager), "AwaitTurnEndAndSwitchSides");
        private static readonly MethodInfo StartTurn = AccessTools.Method(typeof(CombatManager), "StartTurn");
        private static readonly MethodInfo WaitForPreviousLoop = AccessTools.Method(typeof(CombatManager), "WaitForPreviousTurnLoopToFinish");

        public static void Start(CombatManager manager, CombatState combat, object turnState)
        {
            // The restored turn is already in Play. Install the signals normally created by StartTurn.
            EndTurnSignalSource.SetValue(turnState, Activator.CreateInstance(EndTurnSignalSource.PropertyType));
            BeginEnemyTurnSignalSource.SetValue(turnState, new TaskCompletionSource<Func<Task>>());

            Task loop = RunAsync(manager, combat, turnState, TurnLoopTask(manager));
            TurnLoopTask(manager) = loop;
            _ = TaskHelper.RunSafely(loop);
        }

        private static async Task RunAsync(CombatManager manager, CombatState combat, object turnState, Task? previous)
        {
            var ct = (CancellationToken)Cancellation.GetValue(turnState)!;
            try
            {
                await (Task)WaitForPreviousLoop.Invoke(manager, new[] { previous, turnState })!;

                bool restoredPlayerTurn = true;
                while ((bool)IsLive.GetValue(turnState)!)
                {
                    Func<Task>? enemyTurnAction = null;
                    if (combat.CurrentSide == CombatSide.Player)
                    {
                        if (!restoredPlayerTurn)
                        {
                            await (Task)StartTurn.Invoke(manager, new object?[] { turnState, null })!;
                        }
                        enemyTurnAction = await (Task<Func<Task>?>)AwaitTurnEnd.Invoke(manager, new[] { turnState })!;
                    }

                    ct.ThrowIfCancellationRequested();
                    restoredPlayerTurn = false;
                    await (Task)StartTurn.Invoke(manager, new object?[] { turnState, enemyTurnAction })!;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The run or room was replaced while the native turn signals were pending.
            }
        }
    }
}
