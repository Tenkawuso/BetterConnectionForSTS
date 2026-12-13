"""Exercise 32 reserved UDP routes on an isolated packaged TLS lobby. No game state."""
from contextlib import ExitStack
import argparse
import json
from pathlib import Path
from tempfile import TemporaryDirectory
import time
import uuid
from urllib.error import HTTPError

from test_lobby import COMPAT, publisher, request, wire_ticket
from test_private_invite import export_invitation, launch_private
from test_relay import encode, new_socket, register


def require_status(expected, fn):
    try:
        fn()
    except HTTPError as exc:
        if exc.code == expected:
            return
        raise
    raise AssertionError(f'expected HTTP {expected}')


def run(binary, output, seconds):
    with TemporaryDirectory(prefix='m5-capacity-') as tmp, ExitStack() as stack:
        folder = Path(tmp)
        service, port, udp, context = launch_private(binary, folder)
        stack.enter_context(service)
        (output/'pid').write_text(str(service.process.pid))
        access = export_invitation(binary, folder/'private', folder/'local.m5invite',port)['accessKey']
        mode = {**COMPAT, 'protocol': 'm5-c3'}

        def post(path, payload=None):
            return request(f'https://127.0.0.1:{port}', path, payload, context=context, access=access)

        live = []
        active = {}
        heartbeat = time.monotonic()
        seq = 3

        def maintain():
            nonlocal heartbeat, seq
            if time.monotonic() - heartbeat < 1.5:
                return
            heartbeat = time.monotonic()
            # Probe frames do not renew an endpoint. Use authenticated Hello/Ready.
            for sock, key in live:
                if sock.fileno() == -1:
                    continue
                sock.send(encode(key, 1, seq, bytes(16)))
                reply = sock.recv(4096)
                assert reply == encode(key, 3, int.from_bytes(reply[22:30], 'big'))
            seq += 1
            for rid, host in active.items():
                assert post('/rooms/publish',host)['id'] == rid

        def peer(route):
            maintain()
            s = stack.enter_context(new_socket())
            s.connect(('127.0.0.1',udp))
            ticket = wire_ticket(route)
            register(s,ticket)
            live.append((s,ticket))
            return s,ticket

        def payload(n):
            return {**publisher(folder/'private', f'Capacity {n}'), **mode,'capacity':n,'roster':[]}

        def create(n):
            maintain()
            host = payload(n)
            room = post('/rooms/publish',host)
            pairs = {r['room']:peer(r) for r in room['routes']}
            assert len(pairs)==n-1
            assert post('/rooms/publish',host)['listed']
            join = f"/routes/{room['id']}/join"
            host['open'] = False
            active[room['id']] = host
            seats = {}
            for i in range(1,n):
                maintain()
                guest = post(join,{**mode,'peerId':i+100})
                route = guest['route']
                assert route['room'] not in seats
                seats[route['room']] = [pairs[route['room']], peer(route), guest['recovery'], i+100]
                host['players'] = i+1
                host['roster'].append(i+100)
            require_status(409,lambda:post(join,{**mode,'peerId':999}))
            assert post('/rooms/publish',host)['listed']
            return room['id'],host,seats

        def withdraw(room):
            rid,h,seats = room
            active.pop(rid)
            post(f'/rooms/{rid}/withdraw',dict(hostKey=h['hostKey'],instance=h['instance']))
            for route in seats:
                service.wait(rf'Relay room ended route={uuid.UUID(route).hex} reason=host-ended')

        rooms = [create(n) for n in (3,5,8,8,8,6)]
        routes = [k for _,_,seats in rooms for k in seats]
        assert len(set(routes))==len(routes)==32
        require_status(503,lambda:post('/rooms/publish',payload(3)))
        assert len(post('/rooms'))==len(rooms)
        first, second = rooms[:2]
        _, _, token, owner = next(iter(first[2].values()))
        require_status(410,lambda:post(f'/routes/{second[0]}/join',{**mode,'peerId':owner,'recovery':token}))
        for route,entry in reversed(list(first[2].items())):
            maintain()
            change = post(f'/routes/{first[0]}/join',{**mode,'recovery':entry[2],'peerId':entry[3]})
            assert change['route']['room']==route
            entry[1][0].close()
            entry[1]=peer(change['route'])
        start = last = time.monotonic()
        first_seq = seq
        totals = [0]*len(rooms)
        while time.monotonic()-start < seconds:
            if time.monotonic()-last > 8:
                for rid,h,_ in rooms:
                    assert post('/rooms/publish',h)['id']==rid
                last=time.monotonic()
            pending = []
            for ix,(_,_,seats) in enumerate(rooms):
                for route,(host,guest,_,_) in seats.items():
                    for direction,(src,dst) in enumerate(((host,guest),(guest,host))):
                        data = f'{route}-{seq}-{direction}'.encode().ljust(256,b'.')
                        src[0].send(encode(src[1],2,seq,data))
                        pending.append((ix,dst,data))
            for ix,(s,key),data in pending:
                packet=s.recv(4096)
                assert packet==encode(key,4,int.from_bytes(packet[22:30],'big'),data)
                totals[ix]+=len(data)
            seq+=1
            time.sleep(max(0,start+(seq-first_seq)*.05-time.monotonic()))
        elapsed=time.monotonic()-start
        for room in rooms:
            withdraw(room)
        assert not post('/rooms')
        live.clear()
        replacement=create(8)
        assert not set(routes).intersection(replacement[2])
        withdraw(replacement)
        assert not post('/rooms')
        return dict(loopback=True,syntheticUdp=True,seconds=elapsed,routes=len(routes),fullRejected=True,
                    overloadRejected=True,crossRoomDenied=True,reverseRefresh=True,withdrawAndReuse=True,
                    rooms=[dict(capacity=h['capacity'],payloadBytes=b,bytesPerSecond=b/elapsed)
                           for (_,h,_),b in zip(rooms,totals)])


if __name__=='__main__':
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument('--relay',type=Path,required=True)
    p.add_argument('--out',type=Path,required=True)
    p.add_argument('--seconds',type=int,default=60)
    args=p.parse_args()
    if args.seconds<1 or not __debug__:
        p.error('positive duration and assertions required')
    args.out.mkdir(parents=True)
    report=run(args.relay.resolve(),args.out,args.seconds)
    (args.out/'report.json').write_text(json.dumps(report,indent=2))
