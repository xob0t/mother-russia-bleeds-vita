"""The four playable characters loaded on demand: the asset side (the code side is MrbCompat Characters,
tools/compat/Characters.cs, and the rewriter pass LoadCharactersOnDemand; docs/code.md).

Every level's GameManager (its _Game object, in all 45 playable scenes) references the four characters' prefabs and
their spawn prefabs (player_prefabs, player_spawn_prefabs), and a static copy (current_player_prefabs, ...) keeps
them past the level: loading a level loads all four (about 290 textures with their sprites and clips), and a solo
game holds three it never draws. Here:
- the eight prefabs move from Assets/GameObject to Assets/Resources/MrbPlayers (with their .meta files: their GUIDs,
  and so every reference to them, hold), where MrbCompat Characters loads them by name, on first use;
- each scene's GameManager.player_prefabs and player_spawn_prefabs keep their four entries, set to {fileID: 0}.
The order of the entries is the characters' index in the game (0 Sergei, 1 Ivan, 2 Natasha, 3 Boris): every scene is
checked against CHARACTERS, which Characters.cs has too.

    add_to(exported, overlay, excluded)   the pipeline's hook: the same as overlay entries and excluded paths for its
                                          sync, so the project's files don't change from one run to the next
    apply(project)                        in place, in an assembled project (a sync restores the export's files)
    overlay(exported, current)            (overlay entries, excluded paths), for add_to
"""

import re
import sys
from pathlib import Path

# (prefab, spawn prefab) per character index, as GameManager.player_prefabs / player_spawn_prefabs list them.
CHARACTERS = [
    ('SergueiPrefab', 'SergeiSpawnPrefab'),
    ('IvanPrefab', 'IvanSpawnPrefab'),
    ('NatashaPrefab', 'NatashaSpawnPrefab'),
    ('BorisPrefab', 'BorisSpawnPrefab'),
]
SOURCE = Path('Assets') / 'GameObject'
TARGET = Path('Assets') / 'Resources' / 'MrbPlayers'
SCENES = Path('Assets') / 'Scenes'
FIELDS = ('player_prefabs', 'player_spawn_prefabs')
EXPECTED_SCENES = 45  # every playable scene (Tutorial .. Survival 9)

GUID = re.compile(r'^guid: ([0-9a-f]{32})$', re.MULTILINE)


def prefab_guids(root: Path):
    """{prefab name: GUID} of the eight prefabs, from their .meta files under root (at either place)."""
    guids = {}
    for names in CHARACTERS:
        for name in names:
            for folder in (SOURCE, TARGET):
                meta = root / folder / f'{name}.prefab.meta'
                if meta.exists():
                    guids[name] = GUID.search(meta.read_text(encoding='utf-8'))[1]
                    break
            else:
                raise ValueError(f'{name}.prefab.meta is in neither {SOURCE} nor {TARGET} under {root}')
    return guids


def field_block(field: str):
    return re.compile(rf'^(  {field}:\n)((?:  - \{{[^\n]*\}}\n)*)', re.MULTILINE)


def cleared_scene(text: str, guids: dict, name: str):
    """A scene's text with its GameManager's eight character references cleared; None if it has no GameManager
    arrays. Raises ValueError if the entries aren't the eight prefabs in CHARACTERS' order (or already cleared)."""
    found = 0
    for column, field in enumerate(FIELDS):
        expected = [guids[names[column]] for names in CHARACTERS]
        match = field_block(field).search(text)
        if not match:
            continue
        found += 1
        entries = match[2].splitlines(keepends=True)
        if len(entries) != 4:
            raise ValueError(f'{name}: {field} has {len(entries)} entries, not 4')
        if all(entry == '  - {fileID: 0}\n' for entry in entries):
            continue  # already cleared
        got = [re.search(r'guid: ([0-9a-f]{32})', entry)[1] if 'guid:' in entry else None for entry in entries]
        if got != expected:
            raise ValueError(f'{name}: {field} is {got}, not the characters in CHARACTERS order')
        text = text[: match.start(2)] + '  - {fileID: 0}\n' * 4 + text[match.end(2) :]
    if found == 0:
        return None
    if found != 2:
        raise ValueError(f'{name}: only one of {FIELDS}')
    return text


def overlay(exported: Path, current: dict | None = None):
    """(overlay entries, excluded paths) for the pipeline's sync of exported into the project: the eight prefabs and
    their .meta at TARGET instead of SOURCE, and each scene with a GameManager cleared (from current's text for a
    scene another rule already changed)."""
    current = current or {}
    guids = prefab_guids(exported)
    entries, excluded = {}, set()
    for names in CHARACTERS:
        for name in names:
            for suffix in ('.prefab', '.prefab.meta'):
                source, target = SOURCE / f'{name}{suffix}', TARGET / f'{name}{suffix}'
                data = current.get(source)
                if isinstance(data, Path):
                    data = data.read_bytes()
                entries[target] = data if data is not None else (exported / source).read_bytes()
                excluded.add(source)
    scenes = 0
    for path in sorted((exported / SCENES).glob('*.unity')):
        relative = path.relative_to(exported)
        data = current.get(relative)
        if isinstance(data, Path):
            data = data.read_bytes()
        text = data.decode('utf-8') if isinstance(data, bytes) else path.read_text(encoding='utf-8')
        new = cleared_scene(text, guids, relative.name)
        if new is None:
            continue
        scenes += 1
        entries[relative] = new.encode('utf-8')
    if scenes != EXPECTED_SCENES:
        raise ValueError(f'{scenes} scenes with a GameManager, expected {EXPECTED_SCENES}')
    return entries, excluded


def add_to(exported: Path, overlay: dict, excluded: set):
    """The pipeline's hook: overlay() merged into the sync's overlay and excluded set, in place, after the other
    rules (it takes their text of a scene or prefab), with the prefabs' old paths dropped from the overlay too (another
    rule's copy there would put a second file with the same GUID back). Returns the number of scenes cleared."""
    entries, moved = globals()['overlay'](exported, overlay)
    for path in moved:
        overlay.pop(path, None)
    overlay.update(entries)
    excluded |= moved
    return sum(1 for path in entries if path.suffix == '.unity')


def apply(project: Path):
    """Move the eight prefabs to TARGET and clear every scene's GameManager references, in place. Returns the number
    of scenes cleared (EXPECTED_SCENES, also when it ran before)."""
    project = Path(project)
    guids = prefab_guids(project)
    (project / TARGET).mkdir(parents=True, exist_ok=True)
    for names in CHARACTERS:
        for name in names:
            for suffix in ('.prefab', '.prefab.meta'):
                source, target = project / SOURCE / f'{name}{suffix}', project / TARGET / f'{name}{suffix}'
                if source.exists():
                    if target.exists():
                        target.unlink()  # a sync put the export's back: take that one
                    source.replace(target)
    scenes = 0
    for path in sorted((project / SCENES).glob('*.unity')):
        text = path.read_text(encoding='utf-8')
        new = cleared_scene(text, guids, path.name)
        if new is None:
            continue
        scenes += 1
        if new != text:
            path.write_text(new, encoding='utf-8', newline='\n')
    if scenes != EXPECTED_SCENES:
        raise ValueError(f'{scenes} scenes with a GameManager, expected {EXPECTED_SCENES}')
    return scenes


if __name__ == '__main__':
    print(apply(Path(sys.argv[1])))
