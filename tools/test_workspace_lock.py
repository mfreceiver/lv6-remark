"""真实祖先持锁，模拟全局 /proc/locks 快照漏项及不可信的重入。"""
from pathlib import Path
import os
import subprocess
import sys
import tempfile
import unittest

REPORT = Path(__file__).resolve().parents[1] / 'build/check-report.py'
PROBE = """
import io, os, runpy, sys
from unittest.mock import patch
probe = runpy.run_path(sys.argv[1])['command_lock_held']
if sys.argv[3] == 'bad-token':
    os.environ['LV6_WORKSPACE_LOCK_TOKEN'] += 'x'
original = open
def read(path, *args, **kwargs):
    if path == '/proc/locks':
        return io.StringIO('')
    return original(path, *args, **kwargs)
with patch('builtins.open', read):
    probe(sys.argv[2])
"""


class WorkspaceLock(unittest.TestCase):
    def test_missing_global_record(self):
        with tempfile.TemporaryDirectory() as tmp:
            lock = str(Path(tmp) / 'test.lock')
            wrapper = [sys.executable, str(REPORT), 'lock', '--wait', '--owner', 'check', lock, '--']
            for mode, expected in [('valid', 0), ('bad-token', 1)]:
                with self.subTest(mode=mode):
                    p = subprocess.run(wrapper + [sys.executable, '-c', PROBE, str(REPORT), lock, mode],
                                       timeout=5, capture_output=True)
                    self.assertEqual(expected, p.returncode, p.stderr)

    def test_unrelated_holder_with_stale_ancestor_record(self):
        with tempfile.TemporaryDirectory() as tmp:
            lock = Path(tmp, 'test.lock')
            lock.write_text(f'{os.getpid()}:check:stale')
            with subprocess.Popen([sys.executable, '-c', """
import fcntl, sys
with open(sys.argv[1]) as f:
    fcntl.flock(f, fcntl.LOCK_EX)
    print('locked', flush=True)
    sys.stdin.readline()
""", str(lock)], stdin=subprocess.PIPE, stdout=subprocess.PIPE) as holder:
                try:
                    self.assertEqual(holder.stdout.readline(), b'locked\n')
                    env = dict(os.environ, LV6_WORKSPACE_LOCK_TOKEN=f'{lock}:{os.getpid()}:stale')
                    p = subprocess.run([sys.executable, REPORT, 'lock-held', lock], env=env, timeout=5)
                    self.assertEqual(1, p.returncode)
                    with subprocess.Popen([sys.executable, REPORT, 'lock', '--wait', '--owner', 'test',
                                           lock, '--', sys.executable, '-c', 'pass'],
                                          stderr=subprocess.PIPE) as waiter:
                        message = waiter.stderr.readline()
                        holder.stdin.close()
                        self.assertEqual(0, waiter.wait(timeout=5), message)
                finally:
                    holder.stdin.close()

    def test_wait_on_own_ancestor_is_rejected(self):
        with tempfile.TemporaryDirectory() as tmp:
            lock = str(Path(tmp) / 'test.lock')
            wrapper = [sys.executable, str(REPORT), 'lock', '--wait', '--owner', 'check', lock, '--']
            p = subprocess.run(wrapper + [sys.executable, '-c', """
import subprocess, sys
try:
    sys.exit(subprocess.run(sys.argv[1:], timeout=2).returncode)
except subprocess.TimeoutExpired:
    sys.exit(99)
""", *wrapper, sys.executable, '-c', 'pass'], timeout=6, capture_output=True)
            self.assertEqual(1, p.returncode, p.stderr)


if __name__ == '__main__':
    unittest.main()
