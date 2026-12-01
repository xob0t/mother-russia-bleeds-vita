"""Install what the pipeline needs into the shared tools' folder (%LOCALAPPDATA%\\vita-port-kit), then check it:
vitakit.setup (uv run tools/setup.py --help)."""

from vitakit.setup import main

if __name__ == '__main__':
    main()
