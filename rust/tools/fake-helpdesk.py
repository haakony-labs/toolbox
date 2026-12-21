"""A stand-in HelpDesk container for the call test: python3 fake-helpdesk.py <log> (port 8799)."""
import asyncio, json, sys, websockets
log = open(sys.argv[1], 'w')
async def handle(ws):
    try:
        await serve_one(ws)
    except websockets.ConnectionClosed:
        pass  # The app quits without a close frame at the end of the test.
async def serve_one(ws):
    async for raw in ws:
        m = json.loads(raw)
        log.write(raw + '\n'); log.flush()
        if m.get('type') == 'hello':
            await ws.send(json.dumps({'type': 'welcome', 'agent': 'jonas'}))
            await ws.send(json.dumps({'type': 'glossary', 'terms': ['Norgespris', 'nettleie', 'Strømselskap']}))
        elif 'seq' in m:
            await ws.send(json.dumps({'type': 'ack', 'call': m['call'], 'seq': m['seq']}))
        if m.get('type') == 'call.start':
            await ws.send(json.dumps({'type': 'screen', 'call': m['call'], 'url': 'http://127.0.0.1:8799/screen/' + m['call']}))
async def main():
    async with websockets.serve(handle, '127.0.0.1', 8799):
        await asyncio.Future()
asyncio.run(main())
