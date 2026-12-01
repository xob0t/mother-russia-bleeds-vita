"""The editor-free PS Vita build: vitakit.builder.make. Not used while [setup] vita = "editor"."""

import sys

from vitakit.builder.make import main, make  # noqa: F401

if __name__ == '__main__':
    sys.exit(main())
