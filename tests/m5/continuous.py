"""Drive an uninterrupted native run and measure relay impairment without debug room jumps."""
from pathlib import Path
import json
import random
import re
import time


class NetworkProfile:
    def __init__(self, tier, seed):
        self.tier = tier
        self.delay_ms, self.loss = {'light': (60, .01), 'heavy': (130, .03)}[tier]
        self.seed = seed
        self.random = random.Random(seed)
        self.enabled = False
        self.count = self.lost = 0

    def schedule(self, packet):
        # Delay once per path, on the bridge -> server leg in either direction.
        # Do not impair the same packet again on the server -> bridge leg.
        if not self.enabled or packet[:5] != b'BCR\x01\x02':
            return 0
        self.count += 1
        if self.random.random() < self.loss:
            self.lost += 1
            return None
        return self.random.uniform(self.delay_ms-50, self.delay_ms+50)/1000

    def summary(self):
        return dict(tier=self.tier, seed=self.seed, delayMs=self.delay_ms, jitterMs=50,
                    targetLoss=self.loss, dataPackets=self.count, dropped=self.lost)


def drive(seats, folder: Path, report, seconds, profile, input_interval=0):
    start = time.monotonic()
    changed = dict.fromkeys(seats, start)
    longest = dict.fromkeys(seats, 0.)
    next_input = start
    cursor = 0
    current = {}
    observed = {}
    results = {}
    paths = {s: next((s.data/'logs').glob(f'm0_{s.role}_{s.process.pid}_*.log')) for s in seats}
    offsets = {s:path.stat().st_size for s,path in paths.items()}
    fragments = {s:b'' for s in seats}
    peak = 0
    if profile:
        profile.enabled = True
    status = report['continuousRun'] = {'outcome':'running', 'limitSeconds':seconds}
    try:
        terminal = set()
        end_deadline = None
        while time.monotonic()-start < seconds or terminal:
            active = [seat for seat in seats if seat not in results]
            if terminal:
                # DumpProgress sees the native overlay on every poll. AdvanceStep
                # reads its victory flag without interacting with the screen.
                if time.monotonic() > end_deadline:
                    raise RuntimeError('incomplete native end screens')
                for seat in terminal.difference(results):
                    seat.send('advance_step')
            elif input_interval:
                # Alternate independent player decisions. Keep polling every seat
                # at the usual frequency; game speed and networking never pause.
                if time.monotonic() >= next_input:
                    active[cursor % len(active)].send('advance_step')
                    cursor += 1
                    next_input += input_interval
                    status.update(inputIntervalSeconds=input_interval, inputAttempts=cursor)
            else:
                for seat in active:
                    seat.send('advance_step')
            for seat in active:
                seat.send('dump_run_progress')
            time.sleep(.8)
            for seat in seats:
                if seat.process.poll() is not None:
                    raise RuntimeError(f'{seat.folder.name} stopped')
                with paths[seat].open('rb') as stream:
                    stream.seek(offsets[seat])
                    data = fragments[seat] + stream.read()
                    offsets[seat] = stream.tell()
                complete, _, fragments[seat] = data.rpartition(b'\n')
                chunk = complete.decode('utf-8',errors='replace').replace('\r','')
                if any(flag in chunk for flag in ('StateDivergence','[ERROR]','TransportDisconnected',
                                                   'HostPauseBarrier.Engaged')):
                    raise RuntimeError(f'{seat.folder.name} run interrupted; inspect its log')
                progress = re.findall(r'Run\.Progress (.*)',chunk)
                if progress:
                    if seat not in results and any(re.search(r'\b(?:act|totalFloor)=-1\b', p) for p in progress):
                        raise RuntimeError(f'no active run on {seat.folder.name}')
                    line = progress[-1]
                    observed[seat] = time.monotonic()
                    if line != current.get(seat):
                        changed[seat] = observed[seat]
                    current[seat] = line
                    if 'overlay=NGameOverScreen ' in line:
                        terminal.add(seat)
                        if end_deadline is None:
                            end_deadline = time.monotonic() + 15
                    peak = max(peak,int(re.search(r'totalFloor=(-?\d+)',line)[1]))
                over = re.search(r'Run\.GameOverReached victory=(True|False) node=(\w+)',chunk)
                if over:
                    if any(result != over[1] for result in results.values()):
                        raise RuntimeError('game over outcomes differ')
                    results[seat] = over[1]
            status.update(seconds=time.monotonic()-start,highestFloor=peak,
                          progress={s.folder.name:p for s,p in current.items()})
            if profile:
                status['network'] = profile.summary()
            (folder/'progress.json').write_text(json.dumps(status,indent=2),encoding='utf-8')
            if len(results) == len(seats):
                status['outcome'] = 'victory' if results[seats[0]] == 'True' else 'defeat'
                return
            now = time.monotonic()
            for seat in seats:
                if seat not in results and now-observed.get(seat,start) > 15:
                    raise RuntimeError(f'no fresh progress from {seat.folder.name}')
                if seat not in results:
                    longest[seat] = max(longest[seat], now-changed[seat])
                    if longest[seat] > 120:
                        status['outcome'] = 'stalled'
                        raise RuntimeError(f'no state change for 120 seconds on {seat.folder.name}')
        if results:
            raise RuntimeError('only some seats reached the end screen')
        now = time.monotonic()
        if any(seat not in observed or now-observed[seat] > 15 for seat in seats):
            raise RuntimeError('missing or stale seat progress at time limit')
        status['outcome'] = 'time-limit'
    finally:
        if profile:
            profile.enabled = False
        if status['outcome'] == 'running':
            status['outcome'] = 'interrupted'
        status['maxUnchangedSeconds'] = {s.folder.name:v for s,v in longest.items()}
        status['nativeEndScreens'] = len(results)
        status['seconds'] = time.monotonic()-start
        if profile:
            status['network'] = profile.summary()
        (folder/'progress.json').write_text(json.dumps(status,indent=2),encoding='utf-8')
