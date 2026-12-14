using System;
using System.Collections;
using System.Collections.Generic;
using Y4NGZCompany.Facility.Cameras;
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
            bool IsMainframe(string source) => source != null &&
                source.IndexOf("mainframe", StringComparison.OrdinalIgnoreCase) >= 0;

            result.CamerasTouched = 0;
            if (poses == null || poses.Count == 0)
            {
                onComplete?.Invoke(true);
                yield break;
            }

            bool mainframeCoverageRequested = poses.Exists(pose => pose.Tile != null && IsMainframe(pose.Source));
            bool mainframeCovered = false;
            int added = 0;
            int failed = 0;
            void Collect(object value)
            {
                var entry = (InteriorSupportCameraInjector.SpawnResult)value;
                if (entry.Succeeded)
                {
                    added++;
                    mainframeCovered |= IsMainframe(entry.PoseSource);
                    return;
                }
                failed++;
                CctvModuleConfig.Log?.LogInfo(
                    $"[MoonContracts] Interior support camera injector did not add camera for tile='{entry.Tile?.name ?? "<unknown>"}' reason={entry.FailureReason ?? "unknown"}.");
            }

            IEnumerator routine = InteriorSupportCameraInjector.EnsureCamerasForSupportPosesBudgeted(
                poses, Collect, () => ShouldYieldFrame(perf));
            while (true)
            {
                try
                {
                    if (!routine.MoveNext()) break;
                }
                catch (Exception ex)
                {
                    CctvModuleConfig.Log?.LogWarning($"[MoonContracts] Interior support camera injector failed: {ex.Message}");
                    break;
                }
                yield return routine.Current;
            }

            result.CamerasTouched = added;
            CctvModuleConfig.Log?.LogInfo(
                $"[MoonContracts] Interior support camera injector result: added={added}, failed={failed}, requested={added + failed}.");
            onComplete?.Invoke(!mainframeCoverageRequested || mainframeCovered);
        }
    }
}
