"""Stand-in for both Gemini Live protocols, used to test Glide.exe end to end without an API key.

It decodes the real screen images Glide sends, finds coloured targets in them, answers with 0-999 coordinates and checks
every message against Google's own SDK types.   pip install google-genai websockets pillow
Usage: mock_gemini.py PORT bidi|duplex RESULT.json
"""
import asyncio, base64, io, json, sys, time
from PIL import Image
from pydantic import TypeAdapter
from websockets.asyncio.server import serve
from google.genai import types
from google.genai._gaos.types.interactions.clientevent import ClientEvent

PORT, KIND, RESULT = int(sys.argv[1]), sys.argv[2], sys.argv[3]
DUPLEX = KIND == "duplex"
checks, state = [], {"conns": 0, "finished": False}
MAGENTA, CYAN, YELLOW, RED = (255, 0, 255), (0, 255, 255), (255, 255, 0), (255, 0, 0)
adapter = TypeAdapter(ClientEvent)


def check(name, ok, detail=""):
    checks.append({"name": name, "ok": bool(ok), "detail": str(detail)[:400]})
    print("GOED" if ok else "FOUT", name, str(detail)[:400], flush=True)
    json.dump(checks, open(RESULT, "w"), indent=1, ensure_ascii=False)


def find(img, color):
    px = img.load(); xs = ys = n = 0
    for y in range(0, img.height, 2):
        for x in range(0, img.width, 2):
            p = px[x, y]
            if all(abs(a - b) < 60 for a, b in zip(p, color)):
                xs += x; ys += y; n += 1
    return (int((xs / n + .5) * 1000 / img.width), int((ys / n + .5) * 1000 / img.height)) if n > 3 else None


class Peer:
    def __init__(self, ws):
        self.ws, self.img, self.frames, self.audio, self.n = ws, None, [], 0, 0
        self.results, self.texts, self.invalid = asyncio.Queue(), asyncio.Queue(), []

    def validate(self, m):
        try:
            if DUPLEX: adapter.validate_python(m)
            elif "setup" in m:
                # The SDK models this one field separately; the API's discovery document lists it inside setup.
                u = dict(m["setup"]); types.RealtimeInputConfig.model_validate(u.pop("realtimeInputConfig", {})); types.LiveClientSetup.model_validate(u)
            elif "realtimeInput" in m: types.LiveClientRealtimeInput.model_validate(m["realtimeInput"])
            elif "toolResponse" in m: types.LiveClientToolResponse.model_validate(m["toolResponse"])
            else: raise ValueError("unknown message " + ",".join(m))
        except Exception as e:
            self.invalid.append(repr(e)[:500])

    async def pump(self):
        async for raw in self.ws:
            m = json.loads(raw); self.validate(m)
            if DUPLEX:
                t = m["event_type"]
                if t == "input.audio.append": self.audio += len(base64.b64decode(m["data"]))
                elif t == "input.video.append": self.image(m["data"])
                elif t == "function_result": await self.results.put([(m["call_id"], m["result"])])
            else:
                r = m.get("realtimeInput", {})
                if "audio" in r: self.audio += len(base64.b64decode(r["audio"]["data"]))
                if "video" in r: self.image(r["video"]["data"])
                if "text" in r: await self.texts.put(r["text"])
                if "toolResponse" in m: await self.results.put([(f["id"], f["response"]) for f in m["toolResponse"]["functionResponses"]])

    def image(self, b64):
        self.img = Image.open(io.BytesIO(base64.b64decode(b64))).convert("RGB"); self.frames.append(time.time())

    async def send(self, o): await self.ws.send(json.dumps(o).encode())  # Google sends binary frames

    async def call(self, *calls, wait=True):
        ids = []
        if DUPLEX:
            for name, args in calls:
                self.n += 1; ids.append(f"d{state['conns']}-{self.n}")
                await self.send({"event_type": "function_call", "call_id": ids[-1], "name": name, "arguments": args})
        else:
            fc = []
            for name, args in calls:
                self.n += 1; ids.append(f"b{state['conns']}-{self.n}"); fc.append({"id": ids[-1], "name": name, "args": args})
            await self.send({"toolCall": {"functionCalls": fc}})
        if not wait: return ids
        got = {}
        while len(got) < len(ids): got.update(await asyncio.wait_for(self.results.get(), 25))
        return [got[i] for i in ids]

    async def see(self, color):
        for _ in range(150):
            if self.img and (p := find(self.img, color)): return p
            await asyncio.sleep(.1)
        raise RuntimeError("target not visible")


async def handler(ws):
    path, key = ws.request.path, ws.request.headers.get("x-goog-api-key")
    first = json.loads(await ws.recv())
    if state["finished"] or state["conns"] >= 2: return
    if not DUPLEX and state["conns"] == 0 and not state.get("rejected"):
        state["rejected"] = True
        await ws.close(1007, "Unsupported field for this model"); return
    state["conns"] += 1
    p = Peer(ws); p.validate(first)
    if DUPLEX:
        await p.send({"event_type": "interaction.created" if first["event_type"] == "interaction.create" else "interaction.connected", "interaction_id": "int_1"})
    else:
        await p.send({"setupComplete": {}}); await p.send({"sessionResumptionUpdate": {"newHandle": "H1", "resumable": True}})
    pump = asyncio.create_task(p.pump())
    try:
        if state["conns"] == 1:
            check("adres en sleutel in header, niet in URL", key == "test-key" and "key" not in path, path)
            check("model", (first.get("model") or first["setup"]["model"]).endswith("gemini-live-duplex-1" if DUPLEX else "gemini-4-live"))
            await scenario(p)
            if DUPLEX: await p.send({"events": [{"event_type": "interaction.requires_reconnection"}]})
            else: await p.send({"goAway": {"timeLeft": "5s"}})
            await asyncio.wait_for(ws.wait_closed(), 10)
            check("opnieuw verbinden op verzoek van server", True)
        else:
            ok = first == {"event_type": "interaction.connect", "id": "int_1"} if DUPLEX else first["setup"].get("sessionResumption", {}).get("handle") == "H1"
            check("sessie wordt hervat", ok)
            r = (await p.call(("click", dict(zip("xy", await p.see(CYAN))))))[0]
            check("klik na opnieuw verbinden", r.get("clicks_confirmed_by_windows") == 1, r)
            # The Glide bar itself floats at the bottom centre; what lies below it must still be clickable.
            r = (await p.call(("click", {"x": 500, "y": 925})))[0]
            check("klik onder de Glide-balk", r.get("ok") and str(r.get("window", "")).startswith("Glide test"), r)
            # A failed step must also stop what was already queued behind it.
            f, t = await p.call(("click", {"x": 5000, "y": 1}), ("type_text", {"text": "FOUT"}))
            check("vervolgstap overgeslagen na fout", f.get("code") == "bad_coordinates" and t.get("code") == "skipped", t)
            r = (await p.call(("open_app", {"name": "Kladblok"})))[0]
            check("echte app openen", "otepad" in str(r.get("window")) or "ladblok" in str(r.get("window")), r)
            r = (await p.call(("type_text", {"text": "Hallo uit Glide"})))[0]
            check("typen in Kladblok", r.get("app", "").lower() == "notepad.exe" and r.get("confirmed_by_windows"), r)
            check("alle berichten geldig volgens Google SDK", not p.invalid, p.invalid[:2])
            state["finished"] = True
    except Exception as e:
        check("scenario zonder fouten", False, repr(e)); state["finished"] = True
    finally:
        pump.cancel()


async def scenario(p):
    m = await p.see(MAGENTA)
    r = (await p.call(("click", {"x": m[0], "y": m[1], "target": "roze vlak"})))[0]
    check("klik uit echt videobeeld", r.get("ok") and r.get("clicks_confirmed_by_windows") == 1, r)
    c = await p.see(CYAN)
    # The model asks for the same click twice before it has seen the outcome.
    a = await p.call(("click", {"x": c[0], "y": c[1]}), ("click", {"x": c[0], "y": c[1]}))
    check("dubbele klik tegengehouden", a[0].get("ok") and a[1].get("code") == "duplicate_click", a)
    r = (await p.call(("type_text", {"text": "van Gemini", "x": 700, "y": 380})))[0]
    check("typen", r.get("typed_characters") == 10, r)
    silence = base64.b64encode(bytes(24000)).decode()
    if DUPLEX:
        await p.send({"event_type": "output.audio.start", "mime_type": "audio/pcm;rate=24000"}); await p.send({"event_type": "output.audio.append", "data": silence})
        await p.send({"events": [{"event_type": "output.transcript.start", "transcript_id": "t1", "source": "user"}, {"event_type": "output.transcript.delta", "transcript_id": "t1", "text": "Schrijf mijn naam", "transcription_type": "interim"}]})
    else:
        await p.send({"serverContent": {"modelTurn": {"parts": [{"inlineData": {"mimeType": "audio/pcm;rate=24000", "data": silence}}]}}})
        await p.send({"serverContent": {"inputTranscription": {"text": "Schrijf mijn naam"}}})
        await p.call(("task_update", {"status": "working", "goal": "Naam schrijven", "next": "Pen kiezen"}))
        await p.send({"serverContent": {"turnComplete": True, "interactionStatus": "IDLE"}})
        t = await asyncio.wait_for(p.texts.get(), 12)
        check("lange taak gaat vanzelf door", "volgende stap" in t, t)
        await p.call(("task_update", {"status": "done"}))
    y = await p.see(YELLOW)
    print("CONFIRM", flush=True)  # the test script now presses "Toestaan" like a person would
    r = (await p.call(("click", {"x": y[0], "y": y[1], "risk": "risky", "target": "Betalen"})))[0]
    check("risicovolle klik na echte toestemming", r.get("ok") and r.get("clicks_confirmed_by_windows") == 1, r)
    gaps = [b - a for a, b in zip(p.frames, p.frames[1:])]
    check("beeldstroom maximaal 1 per seconde", len(gaps) > 4 and min(gaps) > .85, f"{len(p.frames)} beelden, kortste tussenruimte {min(gaps):.2f}s, {p.img.size}")
    check("geluid loopt continu", p.audio > 32000 * 3, f"{p.audio} bytes")
    check("alle berichten geldig volgens Google SDK (1)", not p.invalid, p.invalid[:2])


async def main():
    async with serve(handler, "127.0.0.1", PORT, max_size=None):
        while not state["finished"]: await asyncio.sleep(.2)
        await asyncio.sleep(1)
    sys.exit(0 if all(c["ok"] for c in checks) else 1)

asyncio.run(main())
