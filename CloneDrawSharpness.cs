using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace PHLPracticeModPack
{
    /// <summary>
    /// Clone ice is Graphics.DrawMesh of rink-1's static batch. That path writes no
    /// motion vectors, so URP TAA (and motion blur) smear painted lines into an
    /// astigmatism ghost. Stick/net MeshRenderers stay sharp. Force AA off every
    /// frame while proxies exist — Puck's graphics settings can turn TAA back on.
    /// </summary>
    internal static class CloneDrawSharpness
    {
        private static bool applied;
        private static bool logged;
        private static UniversalAdditionalCameraData cameraData;
        private static AntialiasingMode previousAa;
        private static Camera boundCamera;
        private static AnisotropicFiltering previousAniso;
        private static VolumeComponent disabledMotionBlur;
        private static bool motionBlurWasActive;

        internal static void Tick(Camera camera)
        {
            if (camera == null) return;
            if (!applied)
                Apply(camera);
            else if (boundCamera != camera)
            {
                Restore();
                Apply(camera);
            }

            Enforce(camera);
        }

        internal static void Restore()
        {
            if (!applied) return;
            applied = false;

            if (cameraData != null)
                cameraData.antialiasing = previousAa;
            cameraData = null;
            boundCamera = null;

            QualitySettings.anisotropicFiltering = previousAniso;

            if (disabledMotionBlur != null)
            {
                disabledMotionBlur.active = motionBlurWasActive;
                disabledMotionBlur = null;
            }
        }

        private static void Apply(Camera camera)
        {
            applied = true;
            boundCamera = camera;

            previousAniso = QualitySettings.anisotropicFiltering;
            QualitySettings.anisotropicFiltering = AnisotropicFiltering.ForceEnable;

            cameraData = camera.GetComponent<UniversalAdditionalCameraData>();
            if (cameraData != null)
                previousAa = cameraData.antialiasing;

            DisableMotionBlur();
        }

        private static void Enforce(Camera camera)
        {
            UniversalAdditionalCameraData data = cameraData;
            if (data == null || boundCamera != camera)
                data = camera.GetComponent<UniversalAdditionalCameraData>();
            if (data == null) return;
            cameraData = data;
            if (data.antialiasing != AntialiasingMode.None)
                data.antialiasing = AntialiasingMode.None;

            if (logged) return;
            logged = true;
            Debug.Log("[PHLPractice] Clone sharpness: TAA/AA forced off (DrawMesh has no motion vectors; was "
                      + previousAa + ")");
        }

        private static void DisableMotionBlur()
        {
            Volume[] volumes = Object.FindObjectsByType<Volume>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            for (int i = 0; i < volumes.Length; i++)
            {
                VolumeProfile profile = volumes[i] != null ? volumes[i].profile : null;
                if (profile == null || profile.components == null) continue;
                for (int c = 0; c < profile.components.Count; c++)
                {
                    VolumeComponent component = profile.components[c];
                    if (component == null) continue;
                    if (component.GetType().Name != "MotionBlur") continue;
                    disabledMotionBlur = component;
                    motionBlurWasActive = component.active;
                    component.active = false;
                    return;
                }
            }
        }
    }
}
