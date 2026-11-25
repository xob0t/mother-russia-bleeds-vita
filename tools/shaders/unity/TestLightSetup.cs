using UnityEngine;
using UnityEngine.SceneManagement;

// The lights test scenes' settings at run time: 4 per-pixel lights, as the game's Fantastic quality level;
// with nextScene set, that scene is loaded after 20 seconds.
public class TestLightSetup : MonoBehaviour
{
    public string nextScene;

    void Awake()
    {
        QualitySettings.pixelLightCount = 4;
        Debug.Log("MRB_SHADERS lights pixelLightCount=" + QualitySettings.pixelLightCount);
    }

    void Update()
    {
        if (!string.IsNullOrEmpty(nextScene) && Time.timeSinceLevelLoad > 20f)
        {
            string scene = nextScene;
            nextScene = null;
            SceneManager.LoadScene(scene);
        }
    }
}
