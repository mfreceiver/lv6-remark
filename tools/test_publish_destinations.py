"""用替身隔离编译与打包，只验证正式脚本的最终归档落点。"""

import os
from pathlib import Path
import subprocess
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]
NAMES = ["lv6-remark-1.2.3-win-x64.zip",
         "lv6-remark-ftif2tif-1.2.3-linux-x64.zip",
         "lv6-remark-cli-1.2.3-linux-x64.zip",
         "lv6-remark-ftif2tif-1.2.3-win-x64.zip",
         "lv6-remark-cli-1.2.3-win-x64.zip"]


class PublishTests(unittest.TestCase):
    def exercise(self, conflict=False, fail_move=False, fail_rollback=False):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            for tool, body in (
                ("dotnet", 'if [ "$1" = msbuild ]; then echo 1.2.3; fi'),
                ("python3", 'for name in ' + " ".join(NAMES) + '; do echo new > "$2/$name"; done'),
            ):
                path = root / tool
                path.write_text("#!/bin/sh\n" + body + "\n")
                path.chmod(0o755)
            if fail_move:
                wrapper = root / "mv"
                wrapper.write_text('#!/bin/sh\ncase "$3" in *remark-cli*linux-x64.zip) exit 1;; esac\nexec /usr/bin/mv "$@"\n')
                wrapper.chmod(0o755)
            if fail_rollback:
                wrapper = root / "mv"
                wrapper.write_text('#!/bin/sh\ncase "$3" in *ftif2tif*win-x64.zip|*remark-1.2.3-win-x64.zip.previous) exit 1;; esac\nexec /usr/bin/mv "$@"\n')
                wrapper.chmod(0o755)
                (root / NAMES[1]).write_text("previous")
            first = root / NAMES[0]
            first.write_text("old")
            if conflict:
                (root / NAMES[-1]).mkdir()
            result = subprocess.run(["bash", ROOT / "build/publish.sh", "--output", tmp],
                                    env={**os.environ, "PATH": tmp + ":" + os.environ["PATH"]},
                                    capture_output=True, text=True)
            if fail_rollback:
                self.assertNotEqual(0, result.returncode)
                self.assertEqual("previous", (root / NAMES[1]).read_text())
                stage, = root.glob(".publish.*")
                self.assertEqual("old", (stage / (NAMES[0] + ".previous")).read_text())
            elif conflict or fail_move:
                self.assertNotEqual(0, result.returncode)
                self.assertEqual("old", first.read_text())
                self.assertFalse((root / NAMES[1]).exists())
                if conflict:
                    self.assertEqual([], list((root / NAMES[-1]).iterdir()))
                else:
                    self.assertFalse((root / NAMES[-1]).exists())
            else:
                self.assertEqual(0, result.returncode, result.stderr)
                for name in NAMES:
                    self.assertEqual("new\n", (root / name).read_text())

    def test_conflicting_directory(self):
        self.exercise(True)

    def test_failed_move_restores_previous(self):
        self.exercise(fail_move=True)

    def test_rollback_continues_after_error(self):
        self.exercise(fail_rollback=True)

    def test_regular_destination(self):
        self.exercise(False)


if __name__ == "__main__":
    unittest.main()
