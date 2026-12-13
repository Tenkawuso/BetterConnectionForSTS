"""An eight-player first-turn series. Each trial uses a native one-energy card."""
from collections import Counter
from datetime import datetime
import re


def verify_settlements(log, actions, seat):
    expected = Counter(actions)
    for event in ('Start', 'Finish'):
        found = Counter(re.findall(rf'PlayCardAction\.{event} actionId=(\d+)\b', log))
        if found != expected:
            raise RuntimeError(f'unexpected {event} actions on {seat}')
import json


def recovery_series(seats, tickets, routes, report, output, wait_for, pulse_until):
    host, *guests = seats
    results = report['trials'] = []
    actions = set()
    # Seven Silent guests have three energy each. Rotate, keeping the same run.
    for index in range(20):
        guest = guests[index % len(guests)]
        net_id, seat_id, _ = tickets[guest]
        offsets = {s:len(s.log()) for s in seats}
        guest.send('disconnect')
        wait_for('original seat disconnected', lambda: host.match(
            rf'HostPauseBarrier\.Engaged playerId={net_id}\b',offsets[host]))
        wait_for('return to menu',lambda:guest.match(r'Client\.RejoinButtonAvailable',offsets[guest]))
        guest.send('press_rejoin_button')
        requested = wait_for('rejoin requested',lambda:guest.match(
            r'\[(\d\d:\d\d:\d\d\.\d+)\] Control\.ClientExec cmd=press_rejoin_button',offsets[guest]))
        port, route = wait_for('relay route refreshed',lambda:guest.match(
            r'M5\.GuestRouteRefreshed port=(\d+) route=(\w+)',offsets[guest]))
        assert route==routes[guest][0]
        routes[guest]=(route,port)
        wait_for('original guest validated',lambda:host.match(
            rf'Host\.ReceivedHydrationReady sender={net_id}\b',offsets[host]))
        release=wait_for('pause released',lambda:host.match(
            r'\[(\d\d:\d\d:\d\d\.\d+)\] HostPauseBarrier\.Released',offsets[host]))
        wait_for('guest input released',lambda:guest.match(
            r'M4\.LanRecoveryStatus paused=False',offsets[guest]))
        energy, hand = pulse_until('restored hand',[guest],'dump_state',lambda:guest.match(
            rf'Snapshot\[ManualDump\].*round=1 side=Player .*\| P\({net_id}\):hp=\d+,e=(\d+),[^|]*?hand=\[([^\]]+)\]',offsets[guest]))
        assert int(energy)==3-index//len(guests)
        names={c.split('#')[0] for c in hand.split(',')}
        card=next(c for c in ('STRIKE_SILENT','DEFEND_SILENT') if c in names)
        guest.send('play_card_ui '+card)
        seq=wait_for('host receives first play',lambda:host.match(
            rf'Host\.HandleRemoteAction sender={net_id} seq=(\d+) kind=PlayCard card=CARD\.{card}\b',offsets[host]))
        ack,action=wait_for('guest receives nonduplicate acknowledgement',lambda:guest.match(
            rf'\[(\d\d:\d\d:\d\d\.\d+)\] Client\.ReceivedActionAck seq={seq} hostActionId=(\d+) .*dup=False energyAfter={int(energy)-1}\b',offsets[guest]))
        assert action not in actions
        actions.add(action)
        for seat in seats:
            wait_for('matching settlement',lambda:seat.match(
                rf'PlayCardAction\.Finish actionId={action}\b .*energyBefore={energy} energyAfter={int(energy)-1}\b',offsets[seat]))
            assert seat.log()[offsets[seat]:].count(f'PlayCardAction.Start actionId={action} ')==1
        def stamp(v):
            return datetime.strptime(v,'%H:%M:%S.%f')
        delta=(stamp(ack)-stamp(requested)).total_seconds()%86400
        post_release=(stamp(ack)-stamp(release)).total_seconds()%86400
        results.append(dict(attempt=index+1,seat=int(seat_id),action=int(action),card=card,
                            requested=requested,release=release,ack=ack,seconds=delta,
                            afterReleaseSeconds=post_release,within15=delta<=15))
        (output/'trials.json').write_text(json.dumps(results,indent=2))
    # Catch late duplicates, even those arriving after another seat's trial began.
    for seat in seats:
        verify_settlements(seat.log(), actions, seat.folder.name)
    report['verifiedSettlements'] = len(actions)*len(seats)
    report['within15']=sum(r['within15'] for r in results)
    assert report['within15']>=19
