"""Survey the game's data: shaders, textures, audio, scenes. Read-only."""
import collections
import os
import sys

import UnityPy

GAME = sys.argv[1]
DATA = os.path.join(GAME, "Mother Russia Bleeds_Data")

files = ["globalgamemanagers", "globalgamemanagers.assets", "resources.assets"]
files += sorted((f for f in os.listdir(DATA) if f.startswith(("level", "sharedassets")) and "." not in f.replace(".assets", "")),
                key=lambda s: (s.rstrip("0123456789"), int("".join(c for c in s if c.isdigit()) or 0)))

counts = collections.Counter()
tex_fmt = collections.Counter()
tex_bytes = collections.Counter()
tex_big = []
aud_fmt = collections.Counter()
aud_len = 0.0
shaders = {}
for name in files:
    path = os.path.join(DATA, name)
    if not os.path.isfile(path):
        continue
    env = UnityPy.load(path)
    for obj in env.objects:
        t = obj.type.name
        counts[t] += 1
        try:
            if t == "Texture2D":
                d = obj.read()
                fmt = str(d.m_TextureFormat).split(".")[-1]
                tex_fmt[fmt] += 1
                size = d.m_CompleteImageSize
                tex_bytes[fmt] += size
                tex_big.append((size, d.m_Width, d.m_Height, fmt, d.m_Name, name))
            elif t == "AudioClip":
                d = obj.read()
                aud_fmt[(str(d.m_CompressionFormat).split(".")[-1], d.m_LoadType)] += 1
                aud_len += d.m_Length
            elif t == "Shader":
                d = obj.read()
                n = d.m_ParsedForm.m_Name if hasattr(d, "m_ParsedForm") and d.m_ParsedForm else getattr(d, "m_Name", "?")
                plats = getattr(d, "platforms", None)
                shaders.setdefault(n, (name, plats))
        except Exception as e:  # noqa: BLE001
            counts["read-error:" + t] += 1

print("version:", env.objects[0].assets_file.unity_version if env.objects else "?")
print("\nobject counts (top 30):")
for k, v in counts.most_common(30):
    print(f"  {v:7d} {k}")
print("\ntextures by format: count, MB")
for k, v in tex_fmt.most_common():
    print(f"  {k:12s} {v:6d} {tex_bytes[k] / 2**20:9.1f}")
print(f"  total MB: {sum(tex_bytes.values()) / 2**20:.1f}")
print("\nlargest textures:")
for s, w, h, f, n, fn in sorted(tex_big, reverse=True)[:15]:
    print(f"  {s / 2**20:7.1f} MB {w}x{h} {f} {n} ({fn})")
print("\naudio (format, loadType): count; total minutes", round(aud_len / 60, 1))
for k, v in aud_fmt.most_common():
    print(f"  {k} {v}")
print(f"\nshaders ({len(shaders)}):")
for n, (fn, plats) in sorted(shaders.items()):
    print(f"  {n}  [{fn}] platforms={plats}")
