"""Exercise the acceptance checks without launching a game."""
from pathlib import Path
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch
from continuous import NetworkProfile, drive


class FakeSeat:
    def __init__(self, base, name, lines):
        self.folder = self.data = base / name
        self.role = name
        self.process = SimpleNamespace(pid=1, poll=lambda: None)
        self.path = self.folder / 'logs' / f'm0_{name}_1_log.log'
        self.path.parent.mkdir(parents=True)
        self.path.touch()
        self.lines = iter(lines)

    def send(self, command):
        if command == 'advance_step':
            with self.path.open('ab') as stream:
                stream.write(next(self.lines, b''))


class ContinuousTests(unittest.TestCase):
    def run_fixture(self, *inputs, seconds=14):
        with tempfile.TemporaryDirectory() as root, patch('continuous.time.sleep'), \
                patch('continuous.time.monotonic', side_effect=range(1000)):
            folder = Path(root)
            report = {}
            seats = [FakeSeat(folder, str(i), lines) for i, lines in enumerate(inputs)]
            drive(seats, folder, report, seconds, None)
            return report['continuousRun']

    def test_conflict_before_final_seat(self):
        with self.assertRaisesRegex(RuntimeError, 'outcomes differ'):
            self.run_fixture([b'Run.GameOverReached victory=True node=A\n'],
                             [b'Run.GameOverReached victory=False node=B\n'], [])

    def test_split_record_and_defeat(self):
        end = b'Run.GameOverReached victory=False node=End\r\n'
        result = self.run_fixture([end], [end[:10], end[10:]])
        self.assertEqual(result['outcome'], 'defeat')
        self.assertEqual(result['nativeEndScreens'], 2)

    def test_incomplete_end(self):
        with self.assertRaisesRegex(RuntimeError, 'some seats'):
            self.run_fixture([b'Run.GameOverReached victory=True node=End\n'], [])

    def test_no_observation(self):
        with self.assertRaisesRegex(RuntimeError,'progress'):
            self.run_fixture([b'Run.Progress totalFloor=1\n']*8, [])

    def test_responsive_but_stuck_guest(self):
        host = [f'Run.Progress totalFloor={n}\n'.encode() for n in range(60)]
        with self.assertRaisesRegex(RuntimeError, 'no state change.*on 1'):
            self.run_fixture(host, [host[0]]*60, seconds=180)

    def test_disconnect(self):
        for message in (b'HostPauseBarrier.Engaged', b'Client.TransportDisconnected', b'StateDivergence'):
            with self.subTest(message=message), self.assertRaisesRegex(RuntimeError,'interrupted'):
                self.run_fixture([message+b'\n'], [])

    def test_one_leg_only(self):
        for tier,low,high in [('light',.01,.11),('heavy',.08,.18)]:
            profile = NetworkProfile(tier, 17)
            self.assertEqual(profile.schedule(b'BCR\x01\x02'), 0)
            profile.enabled = True
            self.assertEqual(profile.schedule(b'BCR\x01\x04'), 0)
            self.assertEqual(profile.schedule(b'BCR\x01\x07'), 0)
            for i in range(1000):
                delay = profile.schedule(b'BCR\x01\x02')
                self.assertTrue(delay is None or low <= delay <= high)
            self.assertEqual(profile.count, 1000)
            self.assertTrue(0 < profile.lost < 100)


if __name__ == '__main__':
    unittest.main()
