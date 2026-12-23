"""One-shot Microsoft Edge Read Aloud synthesis for myDot (unofficial, no key).

Usage: edge_tts_speak.py --voice en-US-AriaNeural --rate -5 --out reply.mp3   (reply text on stdin, UTF-8)
Writes an MP3 to --out. Exit 0 = ok. Other exits print one line "KIND: message" on stderr:
  OFFLINE  - network unreachable / DNS / timeout
  REJECTED - the service refused or changed the unofficial endpoint (HTTP 4xx/5xx, bad protocol)
  FAILED   - anything else
Only spoken reply text is sent; no other data. Never used for listening or microphone audio.
"""
import argparse
import asyncio
import sys


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--voice", required=True)
    parser.add_argument("--rate", type=int, default=0, help="percent, e.g. -5")
    parser.add_argument("--out", required=True)
    args = parser.parse_args()
    text = sys.stdin.buffer.read().decode("utf-8", errors="replace").strip()
    if not text:
        print("FAILED: no text", file=sys.stderr)
        return 5
    try:
        import aiohttp
        import edge_tts
    except Exception as e:  # missing package
        print(f"FAILED: edge-tts is not installed ({e})", file=sys.stderr)
        return 5

    async def run() -> None:
        rate = max(-50, min(100, args.rate))
        communicate = edge_tts.Communicate(text, args.voice, rate=f"{rate:+d}%", connect_timeout=10, receive_timeout=30)
        await asyncio.wait_for(communicate.save(args.out), timeout=60)

    try:
        asyncio.run(run())
        return 0
    except aiohttp.WSServerHandshakeError as e:
        print(f"REJECTED: Microsoft refused the connection (HTTP {e.status}). The unofficial Edge voice service may have changed or blocked this use.", file=sys.stderr)
        return 3
    except (aiohttp.ClientConnectorError, aiohttp.ServerTimeoutError, asyncio.TimeoutError, TimeoutError, OSError) as e:
        print(f"OFFLINE: could not reach the Microsoft voice service ({type(e).__name__}).", file=sys.stderr)
        return 2
    except aiohttp.ClientResponseError as e:
        print(f"REJECTED: Microsoft refused the request (HTTP {e.status}).", file=sys.stderr)
        return 3
    except Exception as e:  # protocol changes surface as edge_tts exceptions
        kind = "REJECTED" if type(e).__module__.startswith("edge_tts") else "FAILED"
        print(f"{kind}: {type(e).__name__}: {e}", file=sys.stderr)
        return 3 if kind == "REJECTED" else 4


if __name__ == "__main__":
    sys.exit(main())
