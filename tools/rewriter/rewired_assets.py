"""PS Vita joystick maps for the game's Rewired Input Manager, on the exported project's YAML.

The Input Manager is in Assets/Resources/GlobalObject.prefab (resources.assets path ID 2665). Its two
joystick maps (categories 0 and 1, layout 0) are template maps for the Dual Analog Gamepad template, and it
has none for Rewired's "Sony Playstation Vita" controller (resources.assets path ID 2355,
MonoBehaviour/SonyPlaystationVita.asset). Through the template, the PS Vita's pad would get:

    template element (id)     game action      PS Vita button through the template
    Action Bottom Row 1 (4)   Jump             Cross
    Action Bottom Row 2 (5)   Grab             Circle
    Action Bottom Row 3 (6)   Life             -
    Action Top Row 1 (7)      Punch            Square
    Action Top Row 2 (8)      Kick             Triangle
    Action Top Row 3 (9)      Berserk          -
    Left Shoulder 1 (10)      Sample           -
    Left Shoulder 2 (11)      Life             L
    Right Shoulder 1 (12)     Dash             -
    Right Shoulder 2 (13)     Berserk          R
    Center 1 (14)             (none)           Select
    Center 2 (15)             Start            Start
    Right Stick Button (18)   Select (taunt)   -
    D-pad (19-22)             Up/Right/Down/Left

since the template's PS Vita entry (DualAnalogGamepad.asset) puts L and R on Left and Right Shoulder 2. So
Sample (draining a downed enemy's drug, held) and Dash would have no button, nor would the menus' page
switches (GameManager.IsButtonLeftPressed/RightPressed read Sample and Dash). Rewired prefers a controller's own
map to a template's, so each template map gets a PS Vita copy (as huntdown-vita's asset_rules.rewired_vita_maps
does), with:

    L = Sample, R = Dash (the PS4 release's L1 and R1),
    Select = Select (the taunt; the template map leaves Select unmapped),
    Cross, Circle, Square, Triangle, Start, the left stick and the d-pad as through the template.

Life and Berserk (the PS4's L2 and R2) get no PS Vita element: the front touchscreen's left and right halves
press them (MrbCompat TouchZones, rewriter pass PatchTouchZones; docs/code.md).
"""

import re
from pathlib import Path

TEMPLATE = '83b427e4-086f-47f3-bb06-be266abd1ca5'  # Dual Analog Gamepad
VITA = 'd2aef070-7caa-42ff-b2dc-daac7e4a62b4'  # Sony Playstation Vita
INPUT_MANAGER = Path('Assets/Resources/GlobalObject.prefab')

# Rewired's enums: ControllerElementType (Axis 0, Button 1) and AxisRange (Full 0, Positive 1, Negative 2).
AXIS, BUTTON = 0, 1
FULL, POSITIVE, NEGATIVE = 0, 1, 2

# Template element id -> (PS Vita element id, element type, axis range), the PS Vita's ids from
# SonyPlaystationVita.asset; template elements not listed get no PS Vita element: Action Bottom Row 3 (6) and
# Left Shoulder 2 (11), Life; Action Top Row 3 (9) and Right Shoulder 2 (13), Berserk; the unmapped 14, 16, 17.
ELEMENTS = {
    0: (0, AXIS, FULL),  # left stick X
    1: (1, AXIS, FULL),  # left stick Y
    4: (4, BUTTON, FULL),  # Cross
    5: (5, BUTTON, FULL),  # Circle
    7: (6, BUTTON, FULL),  # Square
    8: (7, BUTTON, FULL),  # Triangle
    10: (8, BUTTON, FULL),  # Left Shoulder 1 (Sample): L
    12: (9, BUTTON, FULL),  # Right Shoulder 1 (Dash): R
    15: (11, BUTTON, FULL),  # Center 2 (Start): Start
    18: (10, BUTTON, FULL),  # Right Stick Button (Select, the taunt): Select
    19: (12, BUTTON, FULL),  # d-pad up
    20: (13, BUTTON, FULL),  # d-pad right
    21: (14, BUTTON, FULL),  # d-pad down
    22: (15, BUTTON, FULL),  # d-pad left
}
# The game's actions (the Input Manager's actions list) the PS Vita maps must reach: a template map without
# one of them means the game's layout changed, and the table above with it. Life (11) and Berserk (12) are
# the touchscreen's.
ACTIONS = {
    0: 'Horizontal',
    2: 'Vertical',
    3: 'Punch',
    4: 'Jump',
    5: 'Start',
    6: 'Select',
    7: 'Kick',
    8: 'Grab',
    9: 'Sample',
    10: 'Dash',
    13: 'Down',
    14: 'Up',
    15: 'Right',
    16: 'Left',
}

SECTION = re.compile(r'^    joystickMaps:\n(.*?)(?=^    keyboardMaps:)', re.MULTILINE | re.DOTALL)
MAP = re.compile(r'^    - id: (\d+)\n.*?(?=^    - id: |\Z)', re.MULTILINE | re.DOTALL)
ENTRY = re.compile(r'^      - _actionCategoryId: .*?(?=^      - _actionCategoryId: |\Z)', re.MULTILINE | re.DOTALL)


def _field(entry: str, name: str) -> int:
    return int(re.search(rf'^        {name}: (-?\d+)$', entry, re.MULTILINE)[1])


def _set(entry: str, name: str, value: int) -> str:
    new, count = re.subn(rf'^(        {name}: )-?\d+$', rf'\g<1>{value}', entry, count=1, flags=re.MULTILINE)
    if count != 1:
        raise ValueError(f'action element map without {name}: {entry!r}')
    return new


def rewired_vita_maps(text: str) -> str | None:
    """The Input Manager's text with a PS Vita copy of each template joystick map; None if it has no template
    map or already has PS Vita maps. Raises ValueError if a template map no longer matches ELEMENTS."""
    section = SECTION.search(text)
    if not section or f'hardwareGuidString: {TEMPLATE}\n' not in section[1]:
        return None
    if f'hardwareGuidString: {VITA}\n' in section[1]:
        return None
    maps = [m[0] for m in MAP.finditer(section[1])]
    next_id = max(int(m.split('\n', 1)[0].split(': ')[1]) for m in maps) + 1
    added = []
    for block in maps:
        if f'hardwareGuidString: {TEMPLATE}\n' not in block:
            continue
        head, sep, body = block.partition('      actionElementMaps:\n')
        if not sep:
            raise ValueError('template joystick map without actionElementMaps')
        kept, seen, mapped = [], set(), set()
        for original in ENTRY.findall(body):
            action, element = _field(original, '_actionId'), _field(original, '_elementIdentifierId')
            if action < 0 or element not in ELEMENTS:
                continue
            if _field(original, '_elementType') != ELEMENTS[element][1] and ELEMENTS[element][1] == BUTTON:
                raise ValueError(f'template element {element} is mapped as an axis')
            vita, kind, axis_range = ELEMENTS[element]
            key = (action, vita, kind, axis_range)
            if key in seen:  # one entry per action and PS Vita element
                continue
            seen.add(key)
            mapped.add(action)
            entry = _set(original, '_elementIdentifierId', vita)
            entry = _set(entry, '_elementType', kind)
            if kind == AXIS and _field(entry, '_axisRange') != FULL and axis_range == FULL:
                raise ValueError(f'template axis {element} maps half an axis')
            if axis_range != FULL:
                entry = _set(entry, '_axisRange', axis_range)
                entry = _set(entry, '_axisContribution', 0)
            kept.append(entry)
        missing = sorted(set(ACTIONS) - mapped)
        if missing:
            raise ValueError(f'PS Vita joystick map lacks actions {[ACTIONS[a] for a in missing]}')
        head = re.sub(r'^    - id: \d+', f'    - id: {next_id}', head, count=1)
        head = head.replace(f'hardwareGuidString: {TEMPLATE}\n', f'hardwareGuidString: {VITA}\n')
        added.append(head + sep + ''.join(kept))
        next_id += 1
    return without_vita_keyboard(text[: section.end()] + ''.join(added) + text[section.end() :])


# Rewired's keyboard on the PS Vita. Through Unity's Input, Rewired polls every key code each frame while its
# keyboard is enabled, and the game's configuration leaves it enabled for the PS Vita
# (configVars.platformVars_psVita.disableKeyboard 0). MrbCompat RewiredTrim used to switch it off at run time
# (ReInput.controllers.keyboardEnabled = false), but that setter clears per-update-loop keyboard data in an array
# of three of which the game's Update-only loop fills one: it read through null, and on the console the player
# crashed 6 s into the menu (Vita3K reads 0 there). With disableKeyboard 1 Rewired builds its keyboard disabled from
# the start (ConfigVars.GetPlatformVar_disableKeyboard, by Rewired's platform, PSVita through
# PatchRewiredPlatform): nothing is polled and no setter runs. The keyboard controller and its maps stay, so the
# game's map lookups still work.
VITA_KEYBOARD = re.compile(r'^(      platformVars_psVita:\n        disableKeyboard: )0$', re.MULTILINE)


def without_vita_keyboard(text: str) -> str:
    new, count = VITA_KEYBOARD.subn(r'\g<1>1', text)
    if count != 1 and 'platformVars_psVita:\n        disableKeyboard: 1\n' not in text:
        raise ValueError('Input Manager without platformVars_psVita.disableKeyboard')
    return new


def apply(project: Path) -> Path:
    """Add the PS Vita joystick maps to the exported project's Input Manager (<project>/Assets/Resources/
    GlobalObject.prefab), in place, and disable its PS Vita keyboard. Returns the file; raises if it isn't there or
    has no template maps."""
    path = project / INPUT_MANAGER
    text = path.read_text(encoding='utf-8')
    if f'hardwareGuidString: {VITA}\n' in text:
        new = without_vita_keyboard(text)
        if new != text:
            path.write_text(new, encoding='utf-8', newline='\n')
        return path  # the maps already applied
    new = rewired_vita_maps(text)
    if new is None:
        raise ValueError(f'{path}: no Rewired template joystick maps')
    path.write_text(new, encoding='utf-8', newline='\n')
    return path


if __name__ == '__main__':
    import sys

    print(apply(Path(sys.argv[1])))
