"""Build Mother Russia Bleeds for the PS Vita and/or Windows from your copy of the game: set up, then run the
pipeline's stages in order (vitakit.build; uv run build.py --help)."""

from vitakit.build import entry

if __name__ == '__main__':
    entry()
