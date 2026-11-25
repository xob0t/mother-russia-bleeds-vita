using UnityEngine;

namespace Colorful
{
    // ShaderTest -scene gpu: a copy of the game's Colorful.BrightnessContrastGamma (decompiled), so that MrbCompat's
    // PerfGpu finds it by name in the test player as it does in the game.
    public class BrightnessContrastGamma : MonoBehaviour
    {
        public float Brightness;
        public float Contrast;
        public Vector3 ContrastCoeff = new Vector3(0.5f, 0.5f, 0.5f);
        public float Gamma = 1f;
        Material material;

        void OnRenderImage(RenderTexture source, RenderTexture destination)
        {
            if (Brightness == 0f && Contrast == 0f && Gamma == 1f)
            {
                Graphics.Blit(source, destination);
                return;
            }
            if (material == null) material = new Material(Shader.Find("Hidden/Colorful/Brightness Contrast Gamma"));
            material.SetVector("_BCG", new Vector4((Brightness + 100f) * 0.01f, (Contrast + 100f) * 0.01f, 1f / Gamma));
            material.SetVector("_Coeffs", ContrastCoeff);
            Graphics.Blit(source, destination, material);
        }
    }
}
