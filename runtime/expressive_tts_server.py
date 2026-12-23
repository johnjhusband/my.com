"""myDot local expressive TTS server (Chatterbox, MIT). Long-lived so the model stays warm.

Protocol: JSON lines. stdin requests, stdout replies (everything else is routed to stderr).
  start-up   -> {"event":"ready","sr":24000,"loadSeconds":..}  (after a warm-up generation)
  request    <- {"id":"..","text":"..","exaggeration":0.5,"cfg":0.5,"outPrefix":"C:\\..\\reply"}
  reply      -> {"event":"chunk","id":"..","index":0,"path":"..wav","seconds":..,"elapsed":..}   one per sentence
             -> {"event":"done","id":".."} | {"event":"error","id":"..","message":".."}
  cancel     <- {"cancel":"<id>"}   (checked between sentences)
  exit       <- {"exit":true}
Runs fully offline once the model is cached under HF_HOME; never sends text anywhere.
"""
import json
import os
import queue
import re
import sys
import threading
import time

REAL_OUT = sys.stdout
sys.stdout = sys.stderr


def emit(obj) -> None:
    REAL_OUT.write(json.dumps(obj) + "\n")
    REAL_OUT.flush()


def split_sentences(text: str):
    parts = re.split(r"(?<=[.!?])\s+", text.strip())
    merged, buf = [], ""
    for part in parts:
        buf = (buf + " " + part).strip()
        if len(buf) >= 24:
            merged.append(buf)
            buf = ""
    if buf:
        if merged and len(buf) < 24:
            merged[-1] += " " + buf
        else:
            merged.append(buf)
    return merged


def main() -> int:
    os.environ.setdefault("HF_HUB_OFFLINE", "1")
    import torch
    import torchaudio
    from chatterbox.tts import ChatterboxTTS
    from huggingface_hub import snapshot_download

    started = time.time()
    path = snapshot_download("ResembleAI/chatterbox", allow_patterns=["ve.safetensors", "t3_cfg.safetensors", "s3gen.safetensors", "tokenizer.json", "conds.pt"])
    device = "cuda" if torch.cuda.is_available() else "cpu"
    model = ChatterboxTTS.from_local(path, device)
    model.generate("Ready.", exaggeration=0.5, cfg_weight=0.5)  # warm-up (first call compiles kernels)
    emit({"event": "ready", "sr": model.sr, "device": device, "loadSeconds": round(time.time() - started, 1)})

    inbox: "queue.Queue[dict]" = queue.Queue()
    cancelled: set = set()

    def reader() -> None:
        for line in sys.stdin:
            try:
                msg = json.loads(line)
            except ValueError:
                continue
            if "cancel" in msg:
                cancelled.add(msg["cancel"])
            else:
                inbox.put(msg)
        inbox.put({"exit": True})

    threading.Thread(target=reader, daemon=True).start()
    while True:
        msg = inbox.get()
        if msg.get("exit"):
            return 0
        rid = msg.get("id", "")
        try:
            t0 = time.time()
            for index, sentence in enumerate(split_sentences(msg.get("text", ""))):
                if rid in cancelled:
                    break
                wav = model.generate(sentence, exaggeration=float(msg.get("exaggeration", 0.5)), cfg_weight=float(msg.get("cfg", 0.5)))
                if rid in cancelled:
                    break
                out = f"{msg['outPrefix']}-{index}.wav"
                torchaudio.save(out, wav.cpu(), model.sr)
                emit({"event": "chunk", "id": rid, "index": index, "path": out, "seconds": round(wav.shape[-1] / model.sr, 2), "elapsed": round(time.time() - t0, 2)})
            emit({"event": "done", "id": rid})
        except Exception as e:  # report, keep serving
            emit({"event": "error", "id": rid, "message": f"{type(e).__name__}: {e}"})
        cancelled.discard(rid)


if __name__ == "__main__":
    sys.exit(main())
