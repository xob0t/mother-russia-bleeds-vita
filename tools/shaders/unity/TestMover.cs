using UnityEngine;

// Moves the test scene's point light in a loop over the sprite grid.
public class TestMover : MonoBehaviour
{
    void Update()
    {
        float t = Time.time * 0.8f;
        transform.position = new Vector3(Mathf.Cos(t) * 5f, 2.2f + Mathf.Sin(t * 1.3f) * 1.5f, -1.5f);
    }
}
