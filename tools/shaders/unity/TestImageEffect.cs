using UnityEngine;

// An image effect on the camera with one of the translated shaders, on every other `period` seconds.
public class TestImageEffect : MonoBehaviour
{
    public Material material;
    public float period = 3f;
    int frames;
    float since;

    void Start()
    {
        Debug.Log("MRB_SHADERS start platform=" + Application.platform + " unity=" + Application.unityVersion);
    }

    void Update()
    {
        frames++;
        since += Time.unscaledDeltaTime;
        if (since >= 5f)
        {
            Debug.Log("MRB_SHADERS fps=" + (frames / since).ToString("F1") + " effect=" + On);
            frames = 0;
            since = 0f;
        }
    }

    bool On
    {
        get { return material != null && ((int)(Time.time / period)) % 2 == 1; }
    }

    void OnRenderImage(RenderTexture source, RenderTexture destination)
    {
        if (On)
            Graphics.Blit(source, destination, material);
        else
            Graphics.Blit(source, destination);
    }
}
