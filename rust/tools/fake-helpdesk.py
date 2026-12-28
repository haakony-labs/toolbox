"""A stand-in HelpDesk container for the call test: python3 fake-helpdesk.py <log> [speech key] (port 8799).

Answers pairing (POST /api/pair/start and /api/pair/poll, approved on the second poll) and the
ToolBox link (/ws/toolbox) on one port, as HelpDesk does. POST /test/send passes its body on to the
connected ToolBox, for demo-test.py. With a speech key it offers to transcribe
and passes /ws/speech on to the fake-speech example on port 8800. Standard library only."""
import asyncio, base64, hashlib, json, struct, sys

KEY = 'hd_' + 'test' * 8
GLOSSARY = [
    'Strømselskap AS', 'Norgespris', 'spotpris', 'påslag', 'månedsbeløp', 'nettleie', 'strømstøtte', 'Elhub', 'KID-nummer',
    'stipulert', 'AvtaleGiro', 'eFaktura', 'målepunkt', 'målernummer', 'gjennomfakturering', 'leveringspliktig', 'plusskunde',
    'WattMeter', 'HAN-port', 'Elklagenemnda',
]
log = open(sys.argv[1], 'w')
speech = {'speech': {'key': sys.argv[2], 'engines': ['server']}} if len(sys.argv) > 2 else {}
polls = 0
connected = None


def write(entry):
    log.write(json.dumps(entry) + '\n')
    log.flush()


async def answer(writer, status, body):
    data = json.dumps(body).encode()
    writer.write(b'HTTP/1.1 %d X\r\ncontent-type: application/json\r\ncontent-length: %d\r\nconnection: close\r\n\r\n' % (status, len(data)) + data)
    await writer.drain()
    writer.close()


async def pairing(path, body, writer):
    global polls
    if path == '/test/send':
        await send(connected, json.dumps(body))
        return await answer(writer, 200, {})
    write({'type': 'http', 'path': path, 'body': body})
    if path == '/api/pair/start':
        return await answer(writer, 200, {'code': 'TEST-0001', 'device_code': 'hd_dc', 'interval': 1, 'expires_in': 60})
    if path == '/api/pair/poll':
        polls += 1
        if polls < 2:
            return await answer(writer, 200, {'status': 'pending'})
        return await answer(writer, 200, {'status': 'approved', 'token': KEY, 'agent': 'jonas', 'name': 'Jonas Test'})
    await answer(writer, 404, {'error': 'not found'})


async def frames(reader):
    while True:
        head = await reader.readexactly(2)
        opcode, length = head[0] & 0x0F, head[1] & 0x7F
        if length == 126:
            length = struct.unpack('>H', await reader.readexactly(2))[0]
        elif length == 127:
            length = struct.unpack('>Q', await reader.readexactly(8))[0]
        mask = await reader.readexactly(4) if head[1] & 0x80 else b'\0\0\0\0'
        payload = bytes(b ^ mask[i % 4] for i, b in enumerate(await reader.readexactly(length)))
        yield opcode, payload


async def send(writer, text):
    data = text.encode()
    n = len(data)
    head = bytes([0x81, n]) if n < 126 else bytes([0x81, 126]) + struct.pack('>H', n) if n < 65536 else bytes([0x81, 127]) + struct.pack('>Q', n)
    writer.write(head + data)
    await writer.drain()


async def link(headers, reader, writer):
    global connected
    connected = writer
    accept = base64.b64encode(hashlib.sha1((headers['sec-websocket-key'] + '258EAFA5-E914-47DA-95CA-C5AB0DC85B11').encode()).digest())
    writer.write(b'HTTP/1.1 101 Switching Protocols\r\nupgrade: websocket\r\nconnection: Upgrade\r\nsec-websocket-accept: ' + accept + b'\r\n\r\n')
    await writer.drain()
    async for opcode, payload in frames(reader):
        if opcode == 8:
            break
        if opcode == 9:  # ToolBox asks whether anyone is there.
            writer.write(bytes([0x8A, len(payload)]) + payload)
            await writer.drain()
        if opcode != 1:
            continue
        m = json.loads(payload)
        write(m)
        if m.get('type') == 'hello':
            if m.get('token') != KEY:
                await send(writer, json.dumps({'type': 'error', 'code': 'auth', 'message': 'Unknown key.'}))
                continue
            await send(writer, json.dumps({'type': 'welcome', 'agent': 'jonas', **speech}))
        if m.get('type') == 'call.start':
            await send(writer, json.dumps({'type': 'screen', 'call': m['call'], 'url': 'http://127.0.0.1:8799/screen/' + m['call']}))
            await send(writer, json.dumps({'type': 'glossary', 'terms': GLOSSARY}))
        if 'seq' in m:
            await send(writer, json.dumps({'type': 'ack', 'call': m['call'], 'seq': m['seq']}))


async def relay(reader, writer):
    try:
        while data := await reader.read(65536):
            writer.write(data)
            await writer.drain()
    except ConnectionError:
        pass
    writer.close()


async def handle(reader, writer):
    try:
        head = await reader.readuntil(b'\r\n\r\n')
        request = head.decode('latin-1').split('\r\n')
        method, path = request[0].split(' ')[:2]
        headers = {k.strip().lower(): v.strip() for k, v in (line.split(':', 1) for line in request[1:] if ':' in line)}
        if method == 'POST':
            body = await reader.readexactly(int(headers.get('content-length', '0')))
            await pairing(path, json.loads(body or b'null'), writer)
        elif path == '/ws/toolbox' and headers.get('upgrade', '').lower() == 'websocket':
            await link(headers, reader, writer)
        elif path == '/ws/speech' and speech:
            write({'type': 'http', 'path': path})
            back, forward = await asyncio.open_connection('127.0.0.1', 8800)
            forward.write(head)
            await asyncio.gather(relay(reader, forward), relay(back, writer))
        else:
            await answer(writer, 404, {'error': 'not found'})
    except (asyncio.IncompleteReadError, ConnectionError):
        writer.close()  # The app quits without a close frame at the end of the test.


async def main():
    server = await asyncio.start_server(handle, '127.0.0.1', 8799)
    async with server:
        await server.serve_forever()

asyncio.run(main())
