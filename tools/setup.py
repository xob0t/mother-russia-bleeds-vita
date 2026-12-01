"""Install what the pipeline needs into the shared tools' folder (%LOCALAPPDATA%\\vita-port-kit), then check it:
vitakit.setup (uv run tools/setup.py --help)."""

import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent / 'downgrade'))
import common

common.normalize_game_cli()

from vitakit.setup import main  # noqa: E402

if __name__ == '__main__':
    main()
