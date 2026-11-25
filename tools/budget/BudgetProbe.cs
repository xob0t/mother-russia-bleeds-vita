using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;

// The budget test's player: memory per policy, then the policies side by side (tools/budget/budgettest.py).
public class BudgetProbe : MonoBehaviour
{
    static readonly string[] Policies = { "art", "art-dxt", "half-dxt", "half-npot" };
    static readonly string[] Samples = {
        "Chimiste_Idle1", "Kozli_FatalityNatasha1", "Molotov", "Explosion", "Background_Level_0_Tutorial", "Level4_Frigo1" };
    const float PageSeconds = 6f;
    const string LogPath = "ux0:data/MRBB/budget.txt";

    readonly Dictionary<string, GameObject> shown = new Dictionary<string, GameObject>();
    readonly List<Camera> cameras = new List<Camera>();
    string page = "loading";
    StreamWriter log;

    static string Mem()
    {
#if UNITY_PSP2 && !UNITY_EDITOR
        return string.Format("LPDDR={0:F2} CDRAM={1:F2} PHYSCONT={2:F2} monoUsed={3:F2} monoHeap={4:F2}",
            UnityEngine.PSVita.Diagnostics.GetFreeMemoryLPDDR() / 1048576.0,
            UnityEngine.PSVita.Diagnostics.GetFreeMemoryCDRAM() / 1048576.0,
            UnityEngine.PSVita.Diagnostics.GetFreeMemoryPHYSCONT() / 1048576.0,
            System.GC.GetTotalMemory(false) / 1048576.0, Profiler.GetMonoHeapSize() / 1048576.0);
#else
        return "mono=" + (System.GC.GetTotalMemory(false) / 1048576.0).ToString("F2");
#endif
    }

    void Write(string line)
    {
        line = "BUDGET t=" + Time.realtimeSinceStartup.ToString("F1") + " " + line;
        Debug.Log(line);
        try
        {
            if (log == null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath));
                log = new StreamWriter(LogPath, false);
            }
            log.WriteLine(line);
            log.Flush();
        }
        catch (System.Exception e) { Debug.Log("BUDGET log file: " + e.Message); }
    }

    IEnumerator Start()
    {
        Application.targetFrameRate = 60;
        yield return null;
        yield return null;
        Write("start " + Mem());
        var objects = new Dictionary<string, Sprite[]>();
        foreach (string policy in Policies)
        {
            foreach (string sample in Samples)
            {
                Sprite[] sprites = Resources.LoadAll<Sprite>(policy + "/" + sample);
                objects[policy + "/" + sample] = sprites;
                yield return null;
                Texture2D tex = sprites.Length > 0 ? sprites[0].texture : null;
                Write("loaded " + policy + "/" + sample + " sprites=" + sprites.Length +
                      (tex ? " tex=" + tex.width + "x" + tex.height + " " + tex.format + " runtime=" + (Profiler.GetRuntimeMemorySize(tex) / 1048576.0).ToString("F2") + "MB" : "") +
                      " " + Mem());
            }
            yield return null;
            Write("after " + policy + " " + Mem());
        }

        for (int i = 0; i < Policies.Length; i++)
        {
            var cam = new GameObject("Camera " + Policies[i]).AddComponent<Camera>();
            cam.orthographic = true;
            cam.orthographicSize = 5.4f;  // the game's: 1080 source texels high at 100 per unit
            cam.rect = new Rect(i / (float)Policies.Length, 0, 1f / Policies.Length, 1);
            cam.cullingMask = 1 << (8 + i);
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = new Color(0.25f, 0.25f, 0.3f);
            cam.transform.position = new Vector3(0, 0, -10);
            cameras.Add(cam);
        }

        while (true)
        {
            foreach (string sample in Samples)
            {
                foreach (float zoom in new[] { 1f, 2f })
                {
                    Show(objects, sample, zoom);
                    page = sample + " x" + zoom;
                    Write("page " + page + " " + Mem());
                    yield return new WaitForSeconds(PageSeconds);
                }
            }
        }
    }

    void Show(Dictionary<string, Sprite[]> objects, string sample, float zoom)
    {
        foreach (var go in shown.Values) Destroy(go);
        shown.Clear();
        for (int i = 0; i < Policies.Length; i++)
        {
            Sprite[] sprites;
            if (!objects.TryGetValue(Policies[i] + "/" + sample, out sprites) || sprites.Length == 0) continue;
            // the biggest frame, by its size in the world (the same under every policy); ties by name
            Sprite sprite = sprites.OrderByDescending(s => Mathf.Round(s.bounds.size.x * s.bounds.size.y * 100))
                                   .ThenBy(s => s.name).First();
            var go = new GameObject(Policies[i] + " " + sprite.name);
            go.layer = 8 + i;
            var sr = go.AddComponent<SpriteRenderer>();
            sr.sprite = sprite;
            go.transform.localScale = Vector3.one * zoom;
            go.transform.position = -sprite.bounds.center * zoom;
            shown[Policies[i]] = go;
        }
    }

    void OnGUI()
    {
        GUI.color = Color.yellow;
        for (int i = 0; i < Policies.Length; i++)
            GUI.Label(new Rect(Screen.width * i / Policies.Length + 6, 4, 220, 24), Policies[i]);
        GUI.Label(new Rect(6, Screen.height - 26, 600, 24), page);
    }
}
