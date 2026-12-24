"""Standalone word-error-rate scorer for the Whisper baseline test. Not part of the myDot app; reads text files only.

Usage: python tools/score_speech.py [--sentences tests/speech-test-sentences.txt] dictation=<heard-dictation.txt> listen=<heard-listen.txt>

Each heard file has one line per sentence: "N: what was heard" (N = sentence number, 1-based). Missing numbers count as nothing heard.
Normalisation matches the app's harness: lower case, punctuation removed. In listen mode the spoken wake word
("Cortana", "Hey Cortana", or the misheard "Court Anna") is removed from both sides, and sentences that are only a wake word are not scored.
"""
import re, sys

WAKE = re.compile(r"^(?:hey\s+)?(?:cortana|court\s*anna|cortona|kortana)\b[\s,.:;!?-]*", re.I)


def tokens(text):
    t = text.lower().replace("\u2019", "'")
    t = re.sub(r"[^\w']+", " ", t)
    t = re.sub(r"(?<!\w)'|'(?!\w)", " ", t)
    return t.split()


def edits(ref, hyp):
    d = list(range(len(hyp) + 1))
    for i in range(1, len(ref) + 1):
        prev, d[0] = d[0], i
        for j in range(1, len(hyp) + 1):
            cur = min(d[j] + 1, d[j - 1] + 1, prev + (ref[i - 1] != hyp[j - 1]))
            prev, d[j] = d[j], cur
    return d[len(hyp)]


def load_heard(path):
    heard = {}
    for line in open(path, encoding="utf-8"):
        m = re.match(r"\s*(\d+)\s*[:.)-]\s*(.*)", line)
        if m:
            heard[int(m.group(1))] = m.group(2).strip()
    return heard


def score(mode, sentences, heard):
    rows, errors, words = [], 0, 0
    wake_e = wake_w = 0
    for n, ref_text in enumerate(sentences, 1):
        is_wake = bool(WAKE.match(ref_text))
        ref_t, hyp_t = ref_text, heard.get(n, "")
        if mode == "listen":
            ref_t = WAKE.sub("", ref_t); hyp_t = WAKE.sub("", hyp_t)
        ref, hyp = tokens(ref_t), tokens(hyp_t)
        if not ref:
            continue
        e = edits(ref, hyp)
        errors += e; words += len(ref)
        if is_wake: wake_e += e; wake_w += len(ref)
        rows.append((n, e, len(ref), hyp_t))
    return rows, errors, words, wake_e, wake_w


def main(argv):
    path = "tests/speech-test-sentences.txt"
    modes = {}
    i = 0
    while i < len(argv):
        if argv[i] == "--sentences": path = argv[i + 1]; i += 2
        elif "=" in argv[i]: k, v = argv[i].split("=", 1); modes[k] = v; i += 1
        else: i += 1
    if not modes:
        print(__doc__); return 2
    sentences = [l.strip() for l in open(path, encoding="utf-8") if l.strip() and not l.startswith("#")]
    for mode, file in modes.items():
        rows, errors, words, we, ww = score(mode, sentences, load_heard(file))
        print(f"\n== {mode}: WER {errors / words:.1%} ({errors} errors / {words} words, {len(rows)} sentences)")
        if ww: print(f"   wake-phrase sentences only: WER {we / ww:.1%} ({we}/{ww})")
        for n, e, w, h in rows:
            if e: print(f"   #{n}: {e}/{w} wrong -> {h}")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
