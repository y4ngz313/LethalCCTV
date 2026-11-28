using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using DunGen;
using Y4NGZCompany.Facility.Interior.Placement;

using Y4NGZCompany.Bootstrap;
namespace Y4NGZCompany.Facility.Interior
{
    internal static partial class InteriorSupportSpawner
    {
        private static IEnumerator EnsureCamerasCoverSupportPosesBudgeted(
            List<PlacementPose> poses,
            SpawnBudgetContext perf,
            SpawnRoundResult result,
            Action<bool> onComplete)
        {
            result.CamerasTouched = 0;
            if (poses == null || poses.Count == 0)
            {
                onComplete?.Invoke(true);
                yield break;
            }

            var poseObjects = new List<object>(poses.Count);
            var tileObjects = new List<object>(poses.Count);
            var mainframeTiles = new HashSet<Tile>();
            bool mainframeCoverageRequested = false;
            for (int i = 0; i < poses.Count; i++)
            {
                poseObjects.Add(poses[i]);
                if (poses[i].Tile != null && !tileObjects.Contains(poses[i].Tile))
                    tileObjects.Add(poses[i].Tile);
                if (poses[i].Tile != null
                    && !string.IsNullOrEmpty(poses[i].Source)
                    && poses[i].Source.IndexOf("mainframe", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    mainframeCoverageRequested = true;
                    mainframeTiles.Add(poses[i].Tile);
                }
            }

            if (poseObjects.Count == 0 && tileObjects.Count == 0)
            {
                onComplete?.Invoke(!mainframeCoverageRequested);
                yield break;
            }

            var entries = new List<object>();
            IEnumerator reflectedRoutine = null;
            bool completeWithoutInjector = false;
            try
            {
                Type injectorType = Type.GetType("Y4NGZCompany.Facility.Cameras.InteriorSupportCameraInjector, LethalCCTV", throwOnError: false);
                if (injectorType == null)
                {
                    completeWithoutInjector = true;
                }
                else
                {
                    MethodInfo budgeted = injectorType.GetMethod("EnsureCamerasForSupportPosesBudgeted", BindingFlags.Public | BindingFlags.Static);
                    if (budgeted != null)
                    {
                        var collect = new Action<object>(entry =>
                        {
                            if (entry != null)
                                entries.Add(entry);
                        });
                        var shouldYield = new Func<bool>(() => ShouldYieldFrame(perf));
                        object routineObject = budgeted.Invoke(null, new object[] { poseObjects, collect, shouldYield });
                        reflectedRoutine = routineObject as IEnumerator;
                    }
                    else
                    {
                        MethodInfo method = injectorType.GetMethod("EnsureCamerasForSupportPoses", BindingFlags.Public | BindingFlags.Static)
                                            ?? injectorType.GetMethod("EnsureCamerasInTiles", BindingFlags.Public | BindingFlags.Static);
                        if (method == null)
                        {
                            completeWithoutInjector = true;
                        }
                        else
                        {
                            object arg = method.Name == "EnsureCamerasForSupportPoses" ? (object)poseObjects : tileObjects;
                            object syncResult = method.Invoke(null, new object[] { arg });
                            if (syncResult is System.Collections.IEnumerable enumerable)
                            {
                                foreach (object entry in enumerable)
                                {
                                    if (entry != null)
                                        entries.Add(entry);
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                CctvModuleConfig.Log?.LogWarning($"[MoonContracts] Interior support camera injector failed: {ex.Message}");
                onComplete?.Invoke(!mainframeCoverageRequested);
                yield break;
            }

            if (completeWithoutInjector)
            {
                onComplete?.Invoke(!mainframeCoverageRequested);
                yield break;
            }

            if (reflectedRoutine != null)
            {
                while (true)
                {
                    bool moved;
                    try
                    {
                        moved = reflectedRoutine.MoveNext();
                    }
                    catch (Exception ex)
                    {
                        CctvModuleConfig.Log?.LogWarning($"[MoonContracts] Interior support camera injector failed: {ex.Message}");
                        onComplete?.Invoke(!mainframeCoverageRequested);
                        yield break;
                    }

                    if (!moved)
                        break;

                    yield return reflectedRoutine.Current;
                }
            }

            bool mainframeCovered = false;
            int added = 0;
            int failed = 0;
            for (int i = 0; i < entries.Count; i++)
            {
                object entry = entries[i];
                if (entry == null) continue;
                PropertyInfo succeeded = entry.GetType().GetProperty("Succeeded");
                PropertyInfo tileProp = entry.GetType().GetProperty("Tile");
                PropertyInfo reasonProp = entry.GetType().GetProperty("FailureReason");
                PropertyInfo poseSourceProp = entry.GetType().GetProperty("PoseSource");
                bool ok = succeeded != null && succeeded.GetValue(entry) is bool succeededValue && succeededValue;
                object tile = tileProp != null ? tileProp.GetValue(entry) : null;
                string poseSource = poseSourceProp != null ? poseSourceProp.GetValue(entry) as string : null;
                if (ok)
                {
                    added++;
                    bool coversMainframePose = !string.IsNullOrEmpty(poseSource)
                        && poseSource.IndexOf("mainframe", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (coversMainframePose && tile is Tile resultTile && mainframeTiles.Contains(resultTile))
                        mainframeCovered = true;
                }
                else
                {
                    failed++;
                    string tileName = tile is Tile t ? t.name : "<unknown>";
                    string reason = reasonProp != null ? reasonProp.GetValue(entry) as string : null;
                    CctvModuleConfig.Log?.LogInfo(
                        $"[MoonContracts] Interior support camera injector did not add camera for tile='{tileName}' reason={reason ?? "unknown"}.");
                }

                if (ShouldYieldFrame(perf))
                    yield return null;
            }

            result.CamerasTouched = added;
            CctvModuleConfig.Log?.LogInfo(
                $"[MoonContracts] Interior support camera injector result: added={added}, failed={failed}, requested={entries.Count}.");
            onComplete?.Invoke(!mainframeCoverageRequested || mainframeCovered);
        }
    }
}
