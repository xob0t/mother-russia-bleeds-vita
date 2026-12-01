using System.Collections.Generic;
using UnityEngine;

// -mrb-light-tiles <units> (with -mrb-lit list / list8; docs/lighting.md): a lit sprite larger than <units> in
// either direction is drawn as tiles of at most that size instead, children of it made from the same texture
// (Sprite.Create over sub-rectangles, so every texel lands where it did), and the sprite itself stops drawing.
// Each tile is its own object for PerfLightList, so a screen-wide wall gets the best lights of each part of it
// rather than of its whole. The tiles follow the sprite's colour, material and drawing order every frame; if the
// sprite changes (another sprite, a flip), they go and it draws again. Not tiled: animated (Animator), flipped,
// tightly packed or rotated sprites. A script hiding the sprite with renderer.enabled = false isn't seen (it is
// already off); one turning it on again is.
namespace MrbCompat
{
    public static class PerfSpriteTiles
    {
        class Tiled
        {
            public SpriteRenderer original;
            public Sprite sprite;
            public List<SpriteRenderer> tiles = new List<SpriteRenderer>();
            public bool wanted = true;  // whether the game wants the original drawn
        }

        static readonly Dictionary<int, Tiled> tiled = new Dictionary<int, Tiled>();
        static readonly HashSet<int> refused = new HashSet<int>();

        public static void SceneChanged()
        {
            tiled.Clear();
            refused.Clear();
        }

        // Whether any sprite is tiled now.
        public static bool Any
        {
            get { return tiled.Count > 0; }
        }

        public static bool IsTile(SpriteRenderer renderer)
        {
            return renderer != null && renderer.name.EndsWith(" (MRB tile)");
        }

        // Tiles for the renderer if it is large enough and can be split; returns the tiles, or null.
        public static List<SpriteRenderer> Tile(SpriteRenderer renderer, float size)
        {
            int id = renderer.GetInstanceID();
            Tiled entry;
            if (tiled.TryGetValue(id, out entry)) return entry.tiles;
            if (refused.Contains(id) || IsTile(renderer)) return null;
            Sprite sprite = renderer.sprite;
            Vector3 extent = renderer.bounds.size;
            // (packingMode and packingRotation throw "Sprite is not packed" on a sprite that isn't)
            if (sprite == null || (extent.x <= size && extent.y <= size) || renderer.GetComponent<Animator>() != null ||
                renderer.flipX || renderer.flipY ||
                (sprite.packed && (sprite.packingMode == SpritePackingMode.Tight || sprite.packingRotation != SpritePackingRotation.None)))
            {
                refused.Add(id);
                return null;
            }
            Texture2D texture = sprite.texture;
            float ppu = sprite.pixelsPerUnit;
            Rect rect = sprite.packed ? sprite.textureRect : sprite.rect;
            Vector2 origin = sprite.packed ? sprite.textureRectOffset - sprite.pivot : -sprite.pivot;  // pixels, local
            Vector3 scale = renderer.transform.lossyScale;
            float unitsX = Mathf.Max(Mathf.Abs(scale.x), 1e-4f) / ppu, unitsY = Mathf.Max(Mathf.Abs(scale.y), 1e-4f) / ppu;
            int nx = Mathf.Max(1, Mathf.CeilToInt(rect.width * unitsX / size)), ny = Mathf.Max(1, Mathf.CeilToInt(rect.height * unitsY / size));
            if (nx * ny == 1 || nx * ny > 64)
            {
                refused.Add(id);
                return null;
            }
            entry = new Tiled { original = renderer, sprite = sprite };
            float stepX = Mathf.Floor(rect.width / nx), stepY = Mathf.Floor(rect.height / ny);
            for (int j = 0; j < ny; j++)
                for (int i = 0; i < nx; i++)
                {
                    float x0 = i * stepX, y0 = j * stepY;
                    float w = i == nx - 1 ? rect.width - x0 : stepX, h = j == ny - 1 ? rect.height - y0 : stepY;
                    Sprite part = Sprite.Create(texture, new Rect(rect.x + x0, rect.y + y0, w, h), Vector2.zero, ppu, 0, SpriteMeshType.FullRect);
                    part.name = sprite.name + " tile " + i + "," + j;
                    GameObject go = new GameObject(renderer.name + " (MRB tile)");
                    go.layer = renderer.gameObject.layer;
                    Transform t = go.transform;
                    t.SetParent(renderer.transform, false);
                    t.localPosition = new Vector3((origin.x + x0) / ppu, (origin.y + y0) / ppu, 0f);
                    SpriteRenderer tile = go.AddComponent<SpriteRenderer>();
                    tile.sprite = part;
                    entry.tiles.Add(tile);
                }
            tiled[id] = entry;
            Sync(entry);
            return entry.tiles;
        }

        // Every frame: the tiles copy the sprite; the sprite itself stays hidden while it is tiled.
        public static void Sync()
        {
            List<int> gone = null;
            foreach (KeyValuePair<int, Tiled> pair in tiled)
            {
                Tiled entry = pair.Value;
                if (entry.original == null || entry.original.sprite != entry.sprite || entry.original.flipX || entry.original.flipY)
                {
                    (gone = gone ?? new List<int>()).Add(pair.Key);
                    continue;
                }
                Sync(entry);
            }
            if (gone != null)
                foreach (int id in gone)
                {
                    Untile(tiled[id]);
                    tiled.Remove(id);
                    refused.Add(id);
                }
        }

        static void Sync(Tiled entry)
        {
            SpriteRenderer original = entry.original;
            // The game turning the sprite on again (it was off because of the tiles) means it wants it drawn.
            if (original.enabled)
            {
                entry.wanted = true;
                original.enabled = false;
            }
            foreach (SpriteRenderer tile in entry.tiles)
            {
                if (tile == null) continue;
                tile.enabled = entry.wanted;
                tile.sharedMaterial = original.sharedMaterial;
                tile.color = original.color;
                tile.sortingLayerID = original.sortingLayerID;
                tile.sortingOrder = original.sortingOrder;
                tile.gameObject.layer = original.gameObject.layer;
            }
        }

        static void Untile(Tiled entry)
        {
            foreach (SpriteRenderer tile in entry.tiles)
                if (tile != null) Object.Destroy(tile.gameObject);
            if (entry.original != null) entry.original.enabled = entry.wanted;
        }

        public static void Clear()
        {
            foreach (Tiled entry in tiled.Values) Untile(entry);
            tiled.Clear();
            refused.Clear();
        }
    }
}
