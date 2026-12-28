#!/usr/bin/env python3
"""Persistent JSON-lines voice worker for JARVIS: Edge-TTS, Faster-Whisper ASR, and OpenWakeWord."""

from __future__ import annotations

import asyncio
import base64
import io
import json
import os
import re
import sys
import threading
import time
from typing import Any

import numpy as np

_OUT_LOCK = threading.Lock()
_ASR_LOCK = threading.Lock()
_WAKE_LOCK = threading.Lock()

_ASR_MODEL = None
_OWW_MODEL = None
_LOOP = asyncio.new_event_loop()


def _send(obj: dict[str, Any]) -> None:
    line = json.dumps(obj, ensure_ascii=False)
    with _OUT_LOCK:
        sys.stdout.write(line + "\n")
        sys.stdout.flush()


def _run_loop() -> None:
    asyncio.set_event_loop(_LOOP)
    _LOOP.run_forever()


threading.Thread(target=_run_loop, daemon=True, name="edge-tts-loop").start()


async def _edge_tts_pcm(text: str, voice: str, rate: str) -> np.ndarray:
    import av
    import edge_tts

    comm = edge_tts.Communicate(text, voice=voice, rate=rate)
    buf = io.BytesIO()
    async for chunk in comm.stream():
        if chunk.get("type") == "audio":
            buf.write(chunk["data"])
    if buf.tell() == 0:
        return np.zeros(0, dtype=np.float32)
    buf.seek(0)
    container = av.open(buf, format="mp3")
    resampler = av.AudioResampler(format="flt", layout="mono", rate=24000)
    parts: list[np.ndarray] = []
    for frame in container.decode(audio=0):
        for rf in resampler.resample(frame):
            parts.append(rf.to_ndarray()[0].astype(np.float32, copy=False))
    if not parts:
        return np.zeros(0, dtype=np.float32)
    return np.concatenate(parts)


def _get_asr():
    global _ASR_MODEL
    with _ASR_LOCK:
        if _ASR_MODEL is not None:
            return _ASR_MODEL
        from faster_whisper import WhisperModel

        for model_name in ("small", "tiny", "base"):
            try:
                _ASR_MODEL = WhisperModel(model_name, device="cpu", compute_type="int8", local_files_only=True)
                return _ASR_MODEL
            except Exception:
                pass
        _ASR_MODEL = WhisperModel("small", device="cpu", compute_type="int8")
        return _ASR_MODEL


def _get_wake():
    global _OWW_MODEL
    with _WAKE_LOCK:
        if _OWW_MODEL is not None:
            return _OWW_MODEL
        import openwakeword.model

        try:
            _OWW_MODEL = openwakeword.model.Model(wakeword_models=["hey_jarvis"], inference_framework="onnx")
        except Exception:
            _OWW_MODEL = False
        return _OWW_MODEL


def _tidy_text(text: str) -> str:
    text = re.sub(r"\[[^\]]*\]|\([^)]*\)|♪", "", text).replace("\n", " ")
    text = re.sub(r"\s+", " ", text).strip()
    if re.match(
        r"^(thank you( for watching| very much)?|thanks for watching|bye|you|\.+|please subscribe.*|subtitles by.*|धन्यवाद|सब्सक्राइब.*)[.! ।]*$",
        text,
        re.IGNORECASE,
    ):
        return ""
    text = re.sub(
        r"\b(j[aeu]r?[vw][iae]s|jarviz|jarvish|jarvas|javis)\b|जार?्?विस|जार्विस|जारविस|जाविस|जर्विस",
        "Jarvis",
        text,
        flags=re.IGNORECASE,
    )
    return text


def _handle_tts(req: dict[str, Any]) -> dict[str, Any]:
    text = str(req.get("text", "")).strip()
    voice = str(req.get("voice") or "en-GB-RyanNeural")
    rate = str(req.get("rate") or "+0%")
    if not text:
        return {"ok": True, "pcm_b64": "", "samples": 0}
    fut = asyncio.run_coroutine_threadsafe(_edge_tts_pcm(text, voice, rate), _LOOP)
    pcm = fut.result(timeout=25)
    raw = pcm.astype("<f4", copy=False).tobytes()
    return {"ok": True, "pcm_b64": base64.b64encode(raw).decode("ascii"), "samples": int(len(pcm))}


def _handle_asr(req: dict[str, Any]) -> dict[str, Any]:
    pcm_b64 = req.get("pcm_b64")
    if not pcm_b64:
        return {"ok": True, "text": "", "lang": "en", "segments": []}
    raw = base64.b64decode(pcm_b64)
    audio = np.frombuffer(raw, dtype="<f4").copy()
    if len(audio) < 800:
        return {"ok": True, "text": "", "lang": "en", "segments": []}

    lang = req.get("lang")
    lang_arg = None if not lang or lang == "auto" else ("hi" if str(lang).startswith("hi") else "en")
    prompt = str(req.get("prompt") or "Jarvis, Hello Jarvis, Hey Jarvis, YouTube, Edge, Ludo, GitHub")

    model = _get_asr()
    with _ASR_LOCK:
        segments, info = model.transcribe(
            audio,
            language=lang_arg,
            initial_prompt=prompt,
            beam_size=1,
            best_of=1,
            temperature=0.0,
            vad_filter=False,
            condition_on_previous_text=False,
        )
        segs = []
        texts = []
        for s in segments:
            t = _tidy_text(s.text)
            if t:
                texts.append(t)
                segs.append({"start": round(float(s.start), 3), "end": round(float(s.end), 3), "text": t})
        detected = getattr(info, "language", "en") or "en"
        if detected not in ("en", "hi"):
            # Re-check Hindi for Devanagari/Hinglish if Whisper guessed Urdu/Nepali/etc.
            segments2, info2 = model.transcribe(
                audio,
                language="hi",
                initial_prompt=prompt,
                beam_size=1,
                temperature=0.0,
                vad_filter=False,
                condition_on_previous_text=False,
            )
            segs2 = []
            texts2 = []
            for s in segments2:
                t = _tidy_text(s.text)
                if t:
                    texts2.append(t)
                    segs2.append({"start": round(float(s.start), 3), "end": round(float(s.end), 3), "text": t})
            if texts2:
                texts, segs, detected = texts2, segs2, "hi"

    full = _tidy_text(" ".join(texts))
    return {"ok": True, "text": full, "lang": "hi" if str(detected).startswith("hi") else "en", "segments": segs}


def _handle_wake(req: dict[str, Any]) -> dict[str, Any]:
    if req.get("reset"):
        m = _get_wake()
        if m and m is not False:
            with _WAKE_LOCK:
                m.reset()
        return {"ok": True, "score": 0.0, "woken": False}

    pcm_b64 = req.get("pcm_b64")
    if not pcm_b64:
        return {"ok": True, "score": 0.0, "woken": False}
    raw = base64.b64decode(pcm_b64)
    audio_f32 = np.frombuffer(raw, dtype="<f4")
    audio_i16 = np.clip(audio_f32 * 32767.0, -32768.0, 32767.0).astype(np.int16)

    m = _get_wake()
    if not m or m is False:
        return {"ok": True, "score": 0.0, "woken": False, "available": False}

    threshold = float(req.get("threshold", 0.35))
    best = 0.0
    with _WAKE_LOCK:
        # Process in 1280-sample (80ms) chunks expected by openwakeword
        for idx in range(0, len(audio_i16), 1280):
            chunk = audio_i16[idx : idx + 1280]
            if len(chunk) < 1280:
                chunk = np.pad(chunk, (0, 1280 - len(chunk)))
            preds = m.predict(chunk)
            for val in preds.values():
                best = max(best, float(val))
        woken = best >= threshold
        if woken:
            m.reset()
    return {"ok": True, "score": round(best, 4), "woken": woken, "available": True}


def _dispatch(req: dict[str, Any]) -> None:
    rid = req.get("id")
    op = req.get("op")
    try:
        if op == "ping":
            res = {"ok": True, "pid": os.getpid()}
        elif op == "warm":
            _get_wake()
            _get_asr()
            res = {"ok": True}
        elif op == "tts":
            res = _handle_tts(req)
        elif op == "asr":
            res = _handle_asr(req)
        elif op == "wake":
            res = _handle_wake(req)
        else:
            res = {"ok": False, "error": f"Unknown op: {op}"}
    except Exception as exc:
        res = {"ok": False, "error": f"{type(exc).__name__}: {exc}"}
    res["id"] = rid
    _send(res)


def main() -> None:
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8", line_buffering=True)
    if hasattr(sys.stdin, "reconfigure"):
        sys.stdin.reconfigure(encoding="utf-8")
    _send({"ready": True})
    workers: list[threading.Thread] = []
    while True:
        line = sys.stdin.readline()
        if not line:
            break
        line = line.strip()
        if not line:
            continue
        try:
            req = json.loads(line)
        except json.JSONDecodeError:
            continue
        if req.get("op") == "quit":
            break
        workers = [w for w in workers if w.is_alive()]
        t = threading.Thread(target=_dispatch, args=(req,), daemon=True)
        t.start()
        workers.append(t)
    for w in workers:
        w.join(timeout=5.0)


if __name__ == "__main__":
    main()
