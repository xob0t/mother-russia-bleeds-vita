"""Build Mother Russia Bleeds for the PS Vita and/or Windows from your copy of the game: set up, then run the
pipeline's stages in order (vitakit.build; uv run build.py --help)."""

import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent / 'tools' / 'downgrade'))
import common

common.normalize_game_cli()

from vitakit.build import entry  # noqa: E402

if __name__ == '__main__':
    entry()
