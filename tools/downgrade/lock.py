"""The vita-device, vita-build and pc-build locks: vitakit.downgrade.lock."""

import sys

from vitakit.downgrade.lock import main

if __name__ == '__main__':
    sys.exit(main(sys.argv[1:]))
