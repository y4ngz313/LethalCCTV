using System;
using System.Globalization;
using System.Text;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// Minimal camera port used by <see cref="MainframeCameraFeedModel.RenderSnapshot{TCamera,TTexture}"/>
    /// so the exact targetTexture swap-and-restore protocol runs identically in Unity and in unit tests.
    /// </summary>
    internal interface IMainframeSnapshotCamera<TTexture>
    {
        TTexture TargetTexture { get; set; }
        bool Enabled { get; set; }
        float Aspect { get; set; }
        void Render();
    }

    /// <summary>
    /// Pure, UnityEngine-free model for the physical Facility Mainframe post-login CAMERAS page (#2226 D5):
    /// 512x384 lazy RenderTexture sizing, 15 FPS snapshot cadence, camera index cycling, room/header formatting,
    /// snapshot targetTexture swap-and-restore, and CCTVCameraThrottle non-starvation interval resolution.
    /// </summary>
    internal static class MainframeCameraFeedModel
    {
        internal const int TextureWidth = 512;
        internal const int TextureHeight = 384;
        internal const float Aspect = (float)TextureWidth / TextureHeight;
        internal const float TargetFps = 15f;
        internal const float SampleIntervalSeconds = 1f / TargetFps;

        internal const string EmptyStateText = "NO FACILITY CAMERAS";
        internal const string SignalLostText = "SIGNAL LOST - CAMERA OFFLINE";

        internal static int ClampIndex(int currentIndex, int cameraCount)
        {
            if (cameraCount <= 0)
                return 0;
            if (currentIndex < 0)
                return 0;
            if (currentIndex >= cameraCount)
                return cameraCount - 1;
            return currentIndex;
        }

        internal static int CycleIndex(int currentIndex, int cameraCount, int delta)
        {
            if (cameraCount <= 0)
                return 0;

            int clamped = ClampIndex(currentIndex, cameraCount);
            int next = (clamped + delta) % cameraCount;
            return next < 0 ? next + cameraCount : next;
        }

        internal static bool ShouldSample(float now, float nextSampleAt, bool force) =>
            force || now >= nextSampleAt;

        internal static float NextSampleTime(float now) =>
            now + SampleIntervalSeconds;

        /// <summary>
        /// Ensures <c>CCTVCameraThrottle</c> never starves the camera currently viewed on the physical Mainframe:
        /// even if the ship station is unfocused, unmanned, on bodycam, or viewing another slot (interval &lt;= 0
        /// or slower than 15 FPS), a camera bound to a ship monitor slot keeps ticking at &gt;= 15 FPS while viewed
        /// on the Mainframe.
        /// </summary>
        internal static float ResolveThrottleInterval(float stationInterval, bool isMainframeViewed)
        {
            if (!isMainframeViewed)
                return stationInterval;

            if (stationInterval <= 0f)
                return SampleIntervalSeconds;

            return stationInterval < SampleIntervalSeconds ? stationInterval : SampleIntervalSeconds;
        }

        /// <summary>
        /// Swaps <see cref="IMainframeSnapshotCamera{TTexture}.TargetTexture"/> to <paramref name="snapshotTarget"/>
        /// for a single explicit <c>Render()</c> call and unconditionally restores the previous targetTexture,
        /// aspect, and enabled flag afterwards so simultaneous Ship CCTV operation never flickers or loses its feed.
        /// </summary>
        internal static void RenderSnapshot<TCamera, TTexture>(
            ref TCamera camera,
            TTexture snapshotTarget,
            float snapshotAspect = Aspect)
            where TCamera : IMainframeSnapshotCamera<TTexture>
        {
            TTexture previousTarget = camera.TargetTexture;
            bool previousEnabled = camera.Enabled;
            float previousAspect = camera.Aspect;
            try
            {
                camera.Enabled = false;
                camera.TargetTexture = snapshotTarget;
                camera.Aspect = snapshotAspect;
                camera.Render();
            }
            finally
            {
                camera.TargetTexture = previousTarget;
                camera.Aspect = previousAspect;
                camera.Enabled = previousEnabled;
            }
        }

        internal static string FormatRoomLabel(string rawTileName, bool isExteriorEntrance)
        {
            if (isExteriorEntrance)
                return "EXTERIOR ENTRANCE";

            if (string.IsNullOrWhiteSpace(rawTileName))
                return "FACILITY";

            string clean = rawTileName.Trim();
            int cloneIdx = clean.IndexOf("(Clone)", StringComparison.OrdinalIgnoreCase);
            if (cloneIdx >= 0)
                clean = clean.Substring(0, cloneIdx).Trim();

            var sb = new StringBuilder(clean.Length + 8);
            char prev = '\0';
            for (int i = 0; i < clean.Length; i++)
            {
                char c = clean[i];
                if (c == '_' || c == '-')
                {
                    if (sb.Length > 0 && sb[sb.Length - 1] != ' ')
                        sb.Append(' ');
                    prev = c;
                    continue;
                }

                if (sb.Length > 0 && sb[sb.Length - 1] != ' ')
                {
                    bool camelBoundary = char.IsLower(prev) && char.IsUpper(c);
                    bool digitBoundary = (char.IsLetter(prev) && char.IsDigit(c)) ||
                                         (char.IsDigit(prev) && char.IsLetter(c));
                    if (camelBoundary || digitBoundary)
                        sb.Append(' ');
                }

                sb.Append(char.ToUpperInvariant(c));
                prev = c;
            }

            string result = sb.ToString().Trim();
            return result.Length == 0 ? "FACILITY" : result;
        }

        internal static string FormatCameraHeaderLine(
            string cameraLabel,
            string roomLabel,
            int zeroBasedIndex,
            int totalCount,
            bool signalLost,
            int maxWidth)
        {
            if (totalCount <= 0)
                return EmptyStateText;

            int oneBased = ClampIndex(zeroBasedIndex, totalCount) + 1;
            string cam = string.IsNullOrWhiteSpace(cameraLabel)
                ? "CAM_" + oneBased.ToString("D2", CultureInfo.InvariantCulture)
                : cameraLabel.Trim().ToUpperInvariant();
            string room = string.IsNullOrWhiteSpace(roomLabel)
                ? "FACILITY"
                : roomLabel.Trim().ToUpperInvariant();
            string status = "[" + oneBased.ToString(CultureInfo.InvariantCulture) + "/" +
                            totalCount.ToString(CultureInfo.InvariantCulture) + "] " +
                            (signalLost ? "OFFLINE" : "LIVE");

            string left = cam + " - " + room;
            int maxLeft = Math.Max(6, maxWidth - status.Length - 2);
            if (left.Length > maxLeft)
                left = left.Substring(0, maxLeft).TrimEnd();

            int pad = Math.Max(2, maxWidth - left.Length - status.Length);
            return left + new string(' ', pad) + status;
        }
    }
}
